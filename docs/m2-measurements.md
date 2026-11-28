# M2 ölçüm kaydı

Bu belge M2'nin her sayısını ölçüm koşullarıyla birlikte tutar (`docs/m2-plan.md` §1.3 madde 6, §6). İlk bölüm `m2-schema-spike`
paketinindir: 500M satırlık tohumlamadan önce dondurulacak üç fiziksel kararın ölçümü. Sonraki bölümleri `m2-data` ve `m2-e2e` ekler.

## 1. Şema spike'ı (2026-11-28)

Amaç: lider üç kararı bu sayılardan verecek: (a) mesaj gövdesinin saklama biçimi, (b) T13 için zaman sıralı `messages.id`
gösteriminin hangisi olacağı, (c) T4'ün üyelik denetimi ve gönderen okuma imlecinin yazma partisinde neye mal olduğu. Sahip kararı
bekliyor: K3 (Developer sürümü kurulumu); bu yüzden ölçüm yalnız LocalDB'de yapıldı ve her sonucun yanında bu ölçeğin neyi
gösteremediği yazılıdır (§1.7).

### 1.1 Ortam

| Kalem | Değer |
|---|---|
| Makine | 16 çekirdek / 32 iş parçacığı masaüstü işlemci, 127 GB RAM, NVMe SSD; güç planı "Yüksek performans"; laboratuvar VM'leri açık (K2 seçenek a; boş bellek ~19 GB) |
| SQL | SQL Server 2025 Express LocalDB 17.0.4025.3 (RTM-CU3), uyumluluk düzeyi 170, `RECOVERY SIMPLE`, RCSI açık |
| SQL'in gördüğü işlemci | 8 zamanlayıcı (Express sınırı: 4 çekirdek, SMT ile 8 mantıksal); işlemci maskesi verilmedi |
| Bellek sınırı | `max server memory` değiştirilmedi (örnek paylaşımlı); sınırı sürüm koyar, aşağıda ölçülen değer |
| Örnek | Aynı LocalDB örneği eşzamanlı çalışan başka bir paketle paylaşıldı; bütün sayaçlar veritabanı kapsamlıdır (aşağıda) |
| Sürücü | Microsoft.Data.SqlClient (deponun sürümü), havuzlu bağlantı, istemci aynı makinede, paylaşımlı bellek protokolü |

**LocalDB'nin bu makinedeki sınırları (ölçüldü; elle koşulan yoklamalar, test düzeneğinde değildir).** Ham çıktıları
saklanmadı; yeniden koşmak için ifadeler her maddenin sonundadır (kendi `yanki_spike_` veritabanında, sonra düşürülerek).

- **Veritabanı boyutu: veri dosyaları toplamı 51.200 MB (50 GB).** `ALTER DATABASE … MODIFY FILE (SIZE = 51200MB)` kabul edildi;
  51.201 MB ve üstü, ve 50 GB'lık dosyanın yanına ikinci veri dosyası eklemek hata 1827 ile reddedildi ("licensed limit of 51200 MB
  per database"). Günlük dosyası sınıra sayılmıyor (2 GB'a büyütüldü, kabul edildi). 50 GB'lık dosya ~1 sn'de oluştu, yani dosya
  büyütmesi bu kurulumda sıfırla doldurma beklemiyor. Yoklama: `ALTER DATABASE yanki_spike_x MODIFY FILE (NAME = …, SIZE = 51200MB)`,
  sonra `SIZE = 51201MB` ve `ADD FILE (… SIZE = 64MB)` (ikisi 1827 döner), günlük için `MODIFY FILE (NAME = …_log, SIZE = 2048MB)`.
- **Arabellek havuzu: kararlı durumda ~1,4 GB.** 13 GB'lık bir tabloda 3 × 200.000 rastgele anahtar okumasından sonra havuzdaki sayfa
  sayısı 1.473 / 1.477 / 1.486 MB'ta durdu (Express'in 1.410 MB'lık havuz sınırıyla uyumlu). Büyük taramalarda ileri okuma geçici olarak
  2–4 GB'a çıkabildi; kararlı değer 1,4 GB'tır ve aşağıdaki "veri:bellek" oranları buna göredir. Yoklama: her 200.000'lik turdan
  sonra `SELECT COUNT_BIG(*) * 8 / 1024 FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID()` (MB).
- **`SYSDATETIME()` çözünürlüğü: ~1,1 ms** (§1.2 kilit süresi yönteminin gerekçesi). Yoklama: tek bağlantıda art arda 20.000
  `SELECT SYSDATETIME()`, istemcide toplanıp farklı değer sayısı ile toplam süreye bölündü (164 ms'de 143 farklı değer).
- **Sonuç.** `docs/m2-plan.md` K3'teki "LocalDB 500M satırı tutamaz (veritabanı boyutu sınırlı)" cümlesi doğru ama eksik: sınır
  veritabanı başına 50 GB veridir. Bu spike'ın satır boyutlarıyla (`messages` + üç kümelenmemiş indeks ≈ 385 B/satır) bu, tek
  veritabanında en çok ~130M mesaj eder; 500M satır ~190 GB'tır. Önerilen düzeltme (belge `m2-plan.md` bu paketin dosyası değil;
  lidere): "LocalDB veritabanı başına 50 GB veri tutar (SQL Server 2025 Express; ölçüldü) ve arabellek havuzu ~1,4 GB'tır: bu ölçümde
  ~130M satıra kadar çıkılabilir, 500M satır sığmaz."

### 1.2 Ortak yöntem

- **Kod**: `server/tests/Yanki.IntegrationTests/Benchmarks/**`. Yalnız `YANKI_SPIKE=1` ile koşar; olağan test koşusunda atlanır.
  Ölçek ve süreler `YANKI_SPIKE_<AD>` değişkenleriyle değişir (varsayılanlar bu kaydın değerleridir). Yeniden koşmak için:
  `YANKI_SPIKE=1 dotnet test tests/Yanki.IntegrationTests --filter "FullyQualifiedName~BodyStorageSpike"` (sonra `MessageIdSpike`,
  `WriteBatchSpike`; **ayrı ayrı**, çünkü xunit test sınıflarını paralel koşar). Sonuç satırları `YANKI_SPIKE_OUT` dosyasına da yazılır.
- **Veritabanları**: `yanki_spike_<ad>`, dosyaları kullanıcının geçici dizininde `yanki_spike` klasöründe; her test kendi
  veritabanını kurar ve sonunda düşürüp dosyalarını siler (koşudan sonra denetlendi: kalan veritabanı ve dosya yok).
- **Şema**: üretimdeki `messages`, `conversations`, `conversation_members` tablolarının ve indekslerinin aynısı, sayfa sıkıştırmalı;
  M2 sütunları (`members_rev`, `last_rev`, `visible_from_seq`) eklenmiş. Farklar: `users` tablosu yok, dolayısıyla üyelikten
  kullanıcıya FK yok (FK gönderim yolunda değildir); `conversations`'ta nadir kullanılan `topic` ve `created_by` yok.
- **Nüfus** (20k kullanıcı için): 150k DM, 45k grup (3–50 üye), 5k kanal (20–400 üye; 20'si 1.000, 2'si 5.000 üyeli); 2,55M üyelik
  satırı, kullanıcı başına ~128 üyelik. Etkinlik çarpık: konuşma başına log-normal ağırlık (σ = 1,5; kanallar ×3), sıcak kanal
  (1.000 üye) en büyük ağırlığın iki katı. Tohumlanan mesaj sayıları ve sonraki her gönderimin hedefi bu ağırlıklardan çekilir.
- **Tohumlama**: `SqlBulkCopy`, kümelenmiş anahtar sırasında (`ORDER` ipucuyla), `TABLOCK`; zaman damgaları 730 güne yayılmış ve
  konuşma içinde `seq` ile artan; kimlik o damgadan UUIDv7. Kümelenmemiş indeksler yüklemeden sonra kurulur. Rastgele sırayla
  eklenen indeksler (`(sender_id, client_msg_id)` ve rastgele `id`) %70 doluluk ile kurulur: düzgün rastgele eklemede B-ağacı
  ~ln 2 ≈ %69 doluluğa oturur, yani uzun yaşamış bir üretim indeksinin hâlidir, taze sıralamanın %100'ü değil. Yalnız sona eklenen
  indeksler %100 ile kurulur. Koşu sonunda bu kümelenmemiş indekslerin doluluğu yeniden ölçüldü (aşağıda). Kümelenmiş indeks de %100
  ile yüklendi ve son günler araya karışık yazılmadı; bu §6'dan sapmadır ve sonuçları §1.4'te yazılıdır.
- **Gövde üreteci** (`TurkishText`): elle yazılmış ~420 sözcüklük gündelik ve iş Türkçesi sözlüğünden Zipf ağırlıklı (sıra^-1)
  sözcük dizileri; Unicode sıkıştırması karakter pencereleri arasında geçiş yaptığı için harf sıklığı kadar sözcük içindeki dizilim de
  önemlidir, bu yüzden gerçek sözcükler kullanıldı. Karışım: belirteçlerin %4'ü ASCII teknik/İngilizce sözcük, %2'si sayı; mesajların
  %1'inde URL, %4'ünde sonda emoji (çoğu BMP dışında, yani vekil çift). Uzunluk (UTF-16 birimi): medyan 40, σ = 1,0 log-normal,
  [1, 4000]'e kırpılmış; mesajların %1'i [400, 4000] arasında düzgün dağılımlı uzun yapıştırma. **Gerçek bir derlem yoktu; dağılım
  varsayımdır**, bu yüzden boyut ayrıca uzunluk dilimlerine göre de verildi (başka bir dağılım için yeniden ağırlıklandırılabilir).
  Üretecin ölçülen çıktısı (200.000 mesaj): uzunluk p50 40, p90 152, p99 854, ortalama 87,2 birim; UTF-8'de 1,092 bayt/birim; harflerin
  %11,67'si ASCII dışı. Türkçeye özgü harflerin harfler içindeki payı (üreteç / başvuru Türkçe metin sıklığı; büyük ve küçük harf
  toplamı, ancak ı yalnız küçük harf: büyüğü ASCII I'dır ve İngilizce sözcüklerin I'sından ayrılamaz; İ, i'nin büyüğü olduğu için ı'ya
  sayılmaz ve ayrıca %0,16'dır): ç 1,59 / 1,16; ğ 0,97 / 1,13; ı 4,92 / 5,11; ö 0,73 / 0,78; ş 1,71 / 1,78; ü 1,56 / 1,85; altısının
  toplamı 11,48 / 11,8 (İ ile 11,64; ASCII dışı harf payı 11,67).
- **Soğuk önbellek**: yalnız spike veritabanı için `ALTER DATABASE … SET OFFLINE` ve `ONLINE` (denetim noktası alır ve o veritabanının
  bütün arabelleklerini düşürür; ardından havuzda o veritabanından 80–95 sistem sayfası kalır, her satırda kayıtlı). Örnek geneli
  `DBCC DROPCLEANBUFFERS` paylaşımlı örnekte başkasının önbelleğini de boşaltacağı için kullanılmadı. Sınır: OFFLINE/ONLINE başka
  veritabanlarının arabelleklerine dokunmaz, ama SQL Server belgelerine göre örneğin bütün plan önbelleğini temizler; örneği paylaşan
  eşzamanlı iş her soğutmadan sonra planlarını yeniden derler (burada doğrulanmadı: doğrulamak örneğin önbelleğini yeniden boşaltırdı). Gövde okumasında ilk istek
  örneklem dışındaki bir konuşmaya gider (veritabanı açılışını ve kök/ara indeks sayfalarını, üretimde hep sıcak olanları, öder).
- **Sayaçlar** hep veritabanı kapsamlıdır, örneği paylaşan başka işin sızmaması için: `sys.dm_io_virtual_file_stats(DB_ID())` (veri
  dosyası okumaları, günlük yazma bekleme süresi), `sys.dm_db_index_operational_stats(DB_ID())` (indeks başına G/Ç mandalı bekleyişi,
  sayfa mandalı, satır kilidi bekleyişi, yaprak tahsisi), `sys.dm_exec_query_stats` (ifadenin kendi metniyle eşlenen CPU, mantıksal ve
  fiziksel okuma; spike tablo adları tekildir).
- **Zamanlama**: istemcide `Stopwatch`. Açık döngü: k'nci işlem `başlangıç + k/hız` anında başlatılır, önceki bitmiş olsun olmasın;
  gecikme planlanan andan ölçülür (koordineli ihmal yok); üretecin gecikmesi (planlanan ile gerçek başlangıç farkı) her satırda
  raporlanır ve bütün koşularda p99 = 0,00 ms, en çok 7,6 ms'dir (üreteç doymadı). Yüzdelikler en yakın sıra yöntemiyle, her işlemin
  ham değerinden hesaplanır. Kayıttaki bütün koşularda (94 sonuç satırı) hata sayısı 0'dır; hata işlem sayısına girdiği için
  aksi halde kapalı döngü iş hacmini şişirirdi. Ham sonuç dosyası depoya alınmadı; lider raporuyla ayrıca verildi.
- **Sıralama**: gövde (§1.3) ve T4 (§1.5) varyantları her turda sırayla koşar (ABC ABC ABC); kaymanın bir varyanta yüklenmemesi
  içindir. **T13 (§1.4) böyle değildir**: her varyant kendi veritabanında üç açık döngü koşusunu art arda koştu (AAA BBB CCC; varyantlar
  arası ~12 dk, paylaşımlı örnekte); dolayısıyla T13 gecikme karşılaştırması kayma denetimli değildir. Varyant içinde koşudan
  koşuya düşen veri dosyası okumasının (2,93 → 2,49; 1,93 → 1,46) nedeni kayma değil, azalan sayfa bölünmesidir ve üç varyantta
  aynıdır (§1.4, "Kümelenmiş indeks").
- **Kilit tutma süresi ölçümü**: `SYSDATETIME()` farkı kullanılmadı: bu makinede çözünürlüğü ~1,1 ms ölçüldü (164 ms'de 20.000
  okumada 143 farklı değer), ölçülecek süreden büyük. Bunun yerine konuşma satırı kilidi tek bir sıcak konuşmada darboğazken
  (16 yazar, kapalı döngü) **serileşen bölüm = 1 / iş hacmi** alındı; bu, `UPDATE conversations`'tan COMMIT'in günlük yazması
  bitene kadarki süredir ve kilidin gerçekte tutulduğu aralığı (günlük yazma dahil) içerir. Eşlik eden kanıt: aynı aralıkta
  `PK_conversations` üzerindeki satır kilidi bekleyiş sayısı ve süresi.

### 1.3 Gövde saklama

Aynı 5.000.003 satır (aynı tohum: aynı gövde, anahtar ve gönderen) dört tabloya yüklendi; tablolar yalnız `body` sütununun tipinde
farklıdır. UTF-8 sütunları `Turkish_100_CI_AS_SC_UTF8` harmanlamasıyla. 4 sütun × 300 rastgele satırın gövdeleri birebir aynı döndü
(UTF-8 kayıpsız, kırpma yok). Gönderim parametresi her durumda `nvarchar`; UTF-8 sütununa dönüşümü sunucu yapar (istemci sürücüsü
`varchar` parametresini veritabanının kod sayfasıyla kodlar, UTF-8 sütun için güvenli değildir).

**Boyut, tam dağılım** (kümelenmiş indeks; kümelenmemiş indeksler dört tabloda da aynıdır):

| Gövde tipi | Kümelenmiş indeks | Bayt/satır | LOB sayfası |
|---|---|---|---|
| `nvarchar(max)` | 1.360,6 MB | 285,3 | 250 |
| `varchar(max)` UTF-8 | 892,8 MB | 187,2 | 0 |
| `nvarchar(4000)` (sayfa sıkıştırmasıyla Unicode sıkıştırması) | **875,2 MB** | **183,5** | 0 |
| `varchar(8000)` UTF-8 | 892,8 MB | 187,2 | 0 |

**Boyut, uzunluk dilimine göre** (her dilim 200.000 satır, yalnız kümelenmiş indeks, bayt/satır):

| Dilim | Ortalama birim | Ham UTF-16 / UTF-8 | `nvarchar(max)` | `varchar(max)` UTF-8 | `nvarchar(4000)` | `varchar(8000)` UTF-8 |
|---|---|---|---|---|---|---|
| kısa 1–60 | 30 | 61 / 33 B | 149 | 121 | 120 | 121 |
| orta 61–400 | 230 | 461 / 251 B | 603 | 375 | 367 | 375 |
| uzun 401–4000 | 2.203 | 4.406 / 2.401 B | 6.129 | 3.114 | 2.935 | 3.114 |

Okuma: `nvarchar(max)` sayfa sıkıştırmasından Unicode sıkıştırması almaz (Unicode sıkıştırması yalnız `nvarchar(n)`'e uygulanır);
satır içinde UTF-16 olarak kalır. Uzun dilimde satır ham UTF-16'dan da büyüktür, çünkü 4 KB'ı aşan satırlardan bir sayfaya bir
tane sığar ve sayfanın geri kalanı boş kalır. Türkçe metinde Unicode sıkıştırması UTF-8'den biraz daha iyidir (tam dağılımda %2;
uzun dilimde %6) ve ikisi de `nvarchar(max)`'in ~2/3'üdür. `varchar(max)` ile `varchar(8000)` bu uzunluklarda aynıdır (hepsi satır içi).

**Yazma maliyeti** (bugünkü ekleyici partisi, tek yazar, koşu başına 1.000 ısınma eklemesinden sonra 5.000 ölçülen, 3 tur; istemci
gecikmesi ve sunucuda INSERT ifadesi başına CPU). Önbellek sıcak değildir: veritabanı (dört tablo, her biri kümelenmemiş indeksleriyle
~1,4–1,9 GB, toplam ~6,8 GB) arabellek havuzunun ~5 katıdır, dolayısıyla kümelenmemiş indekslere eklemeler hâlâ diskten okur ve mutlak sayılar fiziksel
G/Ç içerir. Karşılaştırma bundan etkilenmez: varyantlar araya karışık koşar ve kümelenmemiş indeksler dördünde aynıdır.

| Gövde tipi | p50 (tur 1/2/3) | p99 (tur 1/2/3) | INSERT CPU µs (tur 1/2/3) |
|---|---|---|---|
| `nvarchar(max)` | 0,99 / 0,93 / 0,89 ms | 1,37 / 1,35 / 1,32 ms | 57,9 / 50,3 / 46,1 |
| `varchar(max)` UTF-8 | 1,03 / 0,92 / 0,89 ms | 1,40 / 1,32 / 1,33 ms | 61,7 / 52,4 / 49,0 |
| `nvarchar(4000)` | 1,00 / 0,93 / 0,89 ms | 1,36 / 1,33 / 1,33 ms | 58,0 / 49,5 / 46,2 |
| `varchar(8000)` UTF-8 | 1,02 / 0,92 / 0,93 ms | 1,37 / 1,35 / 1,42 ms | 57,7 / 49,5 / 48,7 |

Fark ölçüm gürültüsünün içindedir (tur turdan değişim varyantlar arası farktan büyük). UTF-8 dönüşümü INSERT başına ~2–4 µs CPU
ekliyor görünür; gönderimin toplamında görünmez.

**Okuma maliyeti** (geçmiş sayfası: bir konuşmada rastgele bir `seq`'in altındaki 50 mesaj, bütün sütunlar, gövde `GetString` ile
okunur; ≥ 50 mesajlı 400 farklı konuşma; 3 tur):

| Gövde tipi | Soğuk p50 / p99 (en kötü tur) | Soğuk fiziksel okuma / istek | Sıcak p50 / p99 (en kötü tur) | Sıcak mantıksal okuma / istek |
|---|---|---|---|---|
| `nvarchar(max)` | 0,45 / 0,75 ms | 5,46 | 0,16 / 0,31 ms | 6,36 |
| `varchar(max)` UTF-8 | 0,38 / 0,59 ms | 5,23 | 0,18 / 0,25 ms | 6,22 |
| `nvarchar(4000)` | 0,38 / 0,74 ms | 5,06 | 0,16 / 0,27 ms | 6,12 |
| `varchar(8000)` UTF-8 | 0,36 / 0,54 ms | 5,23 | 0,19 / 0,26 ms | 6,22 |

Soğukta `nvarchar(max)` istek başına ~%8 daha çok sayfa okur ve sunucuda %30 daha uzun sürer (341 µs'e karşı 240–270 µs); sıcakta
fark yoktur. UTF-8, sıcakta istemci çözümlemesi yüzünden ~0,02 ms daha yavaştır (gürültü sınırında).

**Bu ölçeğin gösterdiği / gösteremediği.** Boyut sonuçları satır başına ve dilim başınadır, ölçekten bağımsızdır; sabit ağırlıkla
500M'e doğrusal taşınır (gövde kararı tek başına 500M satırda ~50 GB kümelenmiş indeks farkı demektir: 285 − 184 = 101 B/satır).
Gösteremediği: gerçek kullanıcı metninin uzunluk dağılımı ve karakter karışımı (üreteç varsayımdır; dilim tablosu yeniden
ağırlıklandırmaya izin verir), 4.000 birimden uzun gövdeler (üreteç bunları hiç üretmez), sunucu donanımında G/Ç.

### 1.4 Mesaj kimliği (T13)

Üç veritabanı, her biri aynı nüfusla (200.000 konuşma, 2,57M üyelik) ve 49.999.763 tohumlanmış mesajla; yalnız `id` (ve aynı tipteki
`parent_id`) farklı. Veritabanı başına ~18,5–19,6 GB kullanılan veri, yani arabellek havuzunun ~13 katı. Sıralama denetimi (20.000
UUIDv7, dörtte biri ortak milisaniyelerde; sunucuda `ORDER BY` ile): zaman sırası dışında kalan satır sayısı bugünkü gösterimde
20.000, SQL sıralı `uniqueidentifier`'da 0, `binary(16)`'da 0.

Gösterimler:
- **GuidAsIs** (bugün): UUIDv7 olduğu gibi `uniqueidentifier`; SQL Server'ın sıralamasında rastgele.
- **GuidSqlOrdered**: `uniqueidentifier`; RFC baytları SQL Server'ın karşılaştırdığı sıraya (bayt 10–15, 8–9, 6–7, 4–5, 0–3) yazılır;
  tel kimliğine dönüşüm 16 baytlık bir permütasyondur (`MessageIds.ToSqlOrderedGuid`).
- **Binary16**: RFC 9562 bayt sırasıyla `binary(16)` (`Guid.ToByteArray(bigEndian: true)`); bayt bayt karşılaştırma zaman sırasıdır.

Yöntem: yükleme ve indeks kurulumu → kimliğe göre nokta okuması (soğuk, sonra sıcak; 2.000 rastgele var olan kimlik) → soğuk
önbellekten 30 sn ısınma (1.000/sn, sonuç değil) → 3 × 60 sn açık döngü 1.000 gönderim/sn (ağırlıklı konuşmalar, gerçek gönderim
partisi, istek başına havuzdan bağlantı) → 30 sn kapalı döngü 32 yazar → son 10 sn'lik pencere okuması (T3 i), sıcak ve soğuk.

| | GuidAsIs | GuidSqlOrdered | Binary16 |
|---|---|---|---|
| `IX_messages_id` boyutu (kurulumda) | 3.214 MB (doluluk %70) | 2.269 MB (%99,7) | **2.159 MB** (%99,7) |
| `IX_messages_id` ekleme başına G/Ç bekleyişi | **0,90** | 0 | 0 |
| Veri dosyası okuması / ekleme (koşu 1/2/3) | 2,93 / 2,63 / 2,49 | 1,93 / 1,61 / 1,46 | 1,93 / 1,60 / 1,46 |
| Açık döngü p50 (koşu 1/2/3) | 1,03 / 0,98 / 0,96 ms | 0,94 / 0,91 / 0,93 ms | 0,92 / 0,89 / 0,89 ms |
| Açık döngü p99 (koşu 1/2/3) | 1,64 / 1,56 / 1,70 ms | 1,63 / 1,47 / **49,6** ms | 1,50 / 1,47 / 1,44 ms |
| Açık döngü p99,9 (koşu 1/2/3) | 17,3 / 9,4 / 16,7 ms | 5,1 / 2,2 / 272 ms | 5,4 / 2,7 / 4,1 ms |
| Kapalı döngü, 32 yazar (tek koşu) | 3.074/sn, p99 48,3 ms | 3.277/sn, p99 32,0 ms | 3.393/sn, p99 31,4 ms |
| Son sayfada sayfa mandalı (kapalı döngü, tek koşu) | — | 4.146 bekleyiş, toplam 303 ms | 5.325 bekleyiş, toplam 391 ms |
| Nokta okuması soğuk p50 / p99 (tek koşu) | 0,36 / 0,55 ms | 0,33 / 0,50 ms | 0,33 / 0,62 ms |
| Nokta okuması sıcak p50 / p99 (tek koşu) | 0,07 / 0,13 ms | 0,08 / 0,13 ms | 0,07 / 0,12 ms |
| Pencere okuması (son 10 sn, ~31–34k satır), sıcak / soğuk (tek koşu) | 9.456 / 9.134 ms | 529 / 586 ms | 624 / 595 ms |
| Pencere okuması mantıksal okuma (soğuk) | 1.811.872 (tam tarama) | 357.233 | 367.391 |
| Koşudan sonra `IX_messages_id` doluluğu | %70,9 | %99,5 | %99,6 |

Okuma:
- Rastgele kimlik, tablo bellek dışına taşınca ekleme başına ~1 rastgele sayfa okuması ekler (indeks başına G/Ç bekleyişi 0,90/ekleme;
  toplam veri okuması ekleme başına ~1 fazla). Zaman sıralı iki gösterimde o indeksin G/Ç'si sıfırdır. Bu NVMe'de bir okuma ~0,1 ms
  sürdüğü için fark p50'de yalnız ~0,05–0,1 ms'dir; sunucu depolamasında okuma süresi büyüdükçe fark onunla çarpılarak büyür.
- Zaman sıralı kimliğin bilinen riski, sıcak son sayfada mandal yarışıdır: 32 yazarda 100k eklemede toplam 0,3–0,4 sn bekleme
  (ekleme başına ~3–4 µs). 3.300/sn'de darboğaz değildir; `OPTIMIZE_FOR_SEQUENTIAL_KEY` gerekmedi. Bu sonuç tek bir 30 sn'lik
  kapalı döngü koşusuna dayanır (§6 en az üç koşu ister); ekleme başına maliyet sınırın çok altında olduğu için yön değişmez.
- T3 (i) pencere okuması rastgele kimlikte ek bir zaman indeksi ister. Spike şemasında `created_at` üzerinde indeks yoktur; onsuz okuma
  kümelenmiş indeksin tam taramasıdır (50M satırda 9 sn; 500M'de orantılı olarak ~90 sn ve 14 GB yerine ~140 GB okuma). `created_at`
  üzerindeki bir indeks zaman sırasında (sona) eklendiği için pencereyi sıralı gösterimlerdeki `IX_messages_id` gibi karşılardı; boyutu
  ve ekleme maliyeti ölçülmedi. Zaman sıralı gösterimlerde ek indeks gerekmez: ~0,6 sn ve mantıksal okumanın beşte biri. Yani bu satır
  "T3 (i) zaman sıralı kimlik gerektirir"i değil, "rastgele kimlik bir indeks daha gerektirir"i gösterir; T13'ün dayanağı ekleme G/Ç'si
  ve boyut farkıdır.
  (Koşu satırlarındaki "plan uses IX_messages_id: False" bilgisi hatalı bir denetimden geldi: sorgu plan önbelleğinde `dbid` NULL
  olan satırı süzüyordu; denetim sonradan düzeltildi ve 3M satırlık bir binary(16) doğrulama koşusunda plan indeksi kullandı (True). Ayrımı mantıksal okumalar kesin gösterir: tam tarama 1,81M, sıralı
  gösterimlerde 0,36M sayfa, yani indeks aralığı + anahtar aramaları.)
- **Aykırı değer**: GuidSqlOrdered'in 3. koşusunda p99 49,6 ms, p99,9 272 ms. Aynı aralıkta bekleme `IX_messages_sender_id_client_msg_id`
  üzerindedir (G/Ç mandalı toplamı 27 sn; o indeks üç varyantta aynıdır), `IX_messages_id`'de değil. Makine paylaşımlı olduğu ve kaynak
  belirlenemediği için §6 gereği en kötü koşu olarak kayıttadır; gösterim farkına bağlanmamalıdır.
- `binary(16)` sayfa sıkıştırmasında ~%5 küçüktür (2.159 MB'a karşı 2.269 MB; ortalama kayıt 42,3 B'a karşı 44,7 B): sıkıştırma
  önek sıkıştırmasını ikili değerde kullanabiliyor, `uniqueidentifier`'da daha az.
- Rastgele indeks %70 doluluğuyla kurulduğu için koşu boyunca bölünme yok (yaprak tahsisi 0); yükleme %100 ile yapılsaydı ilk
  eklemeler bölünme yaşardı (bu ölçülmedi).
- **Kümelenmiş indeks (§6 sapması)**: `(conversation_id, seq)` anahtar sırasında %100 ile toplu yüklendi ve son günler araya karışık
  yazılmadı. Her gönderim bir konuşmanın sonuna, yani dolu bir indeksin ortasına ekler; bir konuşmaya ilk ekleme o sayfayı böler.
  Doluluğu bu koşuda kaydedilmedi (düzenek artık yüklemeden önce ve koşudan sonra raporluyor); kanıt yaprak tahsisidir:
  `PK_messages`'ta 1.000 eklemede 320 / 233 / 188 (koşu 1/2/3, üç varyantta aynı), sıcak tek konuşmanın düz sona eklemesinde (§1.5 S2)
  ~37, satır/sayfa oranından beklenen ~35. Fark bölünmedir ve koşudan koşuya düşüşü yukarıdaki veri okuması düşüşünü de açıklar.
  Etki üç varyantta aynıdır (karşılaştırma yanlı değildir), ama ekleme başına mutlak veri okuması (1,5–2,9) ve geçmiş sayfası sayfa
  sayıları üretim biçimli bir indeksi temsil etmez.

**Bu ölçeğin gösterdiği / gösteremediği.** Gösterdiği: indeks bellek dışındayken ekleme başına G/Ç farkı (mekanizma), boyut farkı,
zaman indeksi olmadan ve sıralı kimlikle pencere okumasının maliyeti, son sayfa mandalının 3.300/sn'de önemsiz olduğu (tek koşu). Gösteremediği: 500M
satırda ve sunucu belleğinde oranlar (üretimde 500M satırlık rastgele `IX_messages_id` ~34 GB olur (67 B/satır); sunucunun belleğine sığıp
sığmaması rastgele G/Ç'yi belirler), sunucu depolamasının okuma gecikmesi, AG'li senkron commit, 3.300/sn'nin üstünde son sayfa
yarışı (8 zamanlayıcıyla sınırlı), çok yıllık rastgele eklemeden sonraki gerçek doluluk.

### 1.5 Yazma partisi (T4)

20.000.074 tohumlanmış mesaj (GuidSqlOrdered; T4'ün maliyeti kimlik gösteriminden bağımsızdır), 2,55M üyelik; sıcak kanal 1.000 üyeli.
Üç parti, her biri bugünkü ekleyici partisi + şunlar, hepsi `UPDATE conversations … OUTPUT` sonrasında, aynı transaction'da, kilit
tutulurken (T4'ün sırası); iki denetimli varyantta konuşma UPDATE'i `AND archived = 0` alır ve `members_rev`'i OUTPUT eder:
- **None**: bugünkü parti, denetim yok.
- **ExistsCheck**: `IF NOT EXISTS (SELECT 1 FROM conversation_members WHERE …) ROLLBACK; THROW`.
- **CursorUpdate**: `UPDATE conversation_members SET last_read_seq = @seq, last_read_at = … WHERE …; IF @@ROWCOUNT = 0 ROLLBACK; THROW`
  (üyelik denetimi ile gönderen imleci tek ifadede; `IX_conversation_members_user_id` `last_read_seq`'i taşıdığı için o indeks de güncellenir).

Doğruluk denetimi: üye olmayanın gönderimi iki denetimli varyantta da 50403 ile reddedildi ve `last_seq` değişmedi (`seq` harcanmadı).

| | None | ExistsCheck | CursorUpdate |
|---|---|---|---|
| S1 tek yazar p50 (tur 1/2/3) | 0,90 / 0,86 / 0,83 ms | 0,96 / 0,88 / 0,86 ms | 0,99 / 0,94 / 0,92 ms |
| S1 tek yazar p99 (tur 1/2/3) | 1,43 / 1,30 / 1,26 ms | 1,38 / 1,35 / 1,31 ms | 1,49 / 1,41 / 1,42 ms |
| S2 sıcak konuşma, 16 yazar: iş hacmi (tur 1/2/3) | 3.726 / 3.740 / 3.623 /sn | 3.556 / 3.494 / 3.449 /sn | 3.407 / 3.396 / 3.394 /sn |
| S2 serileşen bölüm (tur 1/2/3) | 0,268 / 0,267 / 0,276 ms | 0,281 / 0,286 / 0,290 ms | 0,293 / 0,294 / 0,295 ms |
| S2 p99 (en kötü tur) | 5,61 ms | 6,01 ms | 6,36 ms |
| S3 karışım, sıcak kanal 200/sn: p99 (tur 1/2/3) | 1,63 / 1,62 / 1,63 ms | 1,57 / 1,56 / 1,73 ms | 1,61 / 1,59 / 1,68 ms |
| S3 karışım, arka plan 800/sn: p99 (tur 1/2/3) | 1,31 / 1,27 / 1,23 ms | 1,33 / 1,31 / 1,29 ms | 1,47 / 1,39 / 1,36 ms |
| S3 arka plan p99,9 (en kötü tur) | 7,97 ms | 3,66 ms | 10,52 ms |

S1: 1 yazar, sıralı, ağırlıklı konuşmalar, koşu başına 1.000 ısınma + 10.000 ölçülen. S2: 16 yazar, her gönderimde gönderen sıcak
kanalın 1.000 üyesinden rastgele çekilir (aynı anda iki yazar aynı üye olabilir), kapalı döngü,
20 sn; serileşen bölüm = 1 / iş hacmi. Günlük: her gönderim tam bir günlük yazması (1,00/gönderim), ortalama günlük yazma beklemesi
0,049–0,050 ms. Sıcak satırdaki satır kilidi bekleyişi her S2 koşusunda ~15.500–15.900 bekleyiş, toplam ~243–249 sn (16 yazar × 20 sn
= 320 yazar-sn'nin ~%77'si kilit beklemekle geçer: darboğaz gerçekten konuşma satırı kilididir). S3: iki açık döngü aynı anda
(200/sn sıcak kanal, 800/sn ağırlıklı arka plan), 60 sn.

Okuma:
- Kilit içindeki ek iş: ExistsCheck serileşen bölüme ~14 µs (+%5), CursorUpdate ~25 µs (+%9) ekler. Tek sıcak konuşmanın üst sınırı
  bu makinede ~3.700/sn'den ~3.400/sn'ye iner; hedef 200/sn'nin ~17 katı.
- Tek yazar ve karışık yükte fark p50'de 0,03–0,09 ms, p99'da ~0,1 ms; kuyruk (p99,9) gürültüsü varyant farkından büyüktür.
- Ölçülmeyen dördüncü biçim: ExistsCheck kilit içinde, gönderen imleci UPDATE'i COMMIT'ten sonra (aynı partide ya da ayrı ifade).
  Bu biçimin serileşen bölümü ExistsCheck'inkiyle aynı kalması beklenir (+14 µs; imleç yazması kilidin dışındadır); bedeli gönderim
  başına bir ifade daha ve büyük olasılıkla ikinci bir günlük yazmasıdır (imleç kendi transaction'ında commit edilir). Sıcak konuşma
  üst sınırı ölçüt alınırsa bu biçim CursorUpdate'ten (+25 µs) ucuz olabilir; tek yazar gecikmesi ve günlük yükü ölçüt alınırsa
  CursorUpdate. Sayısı yoktur.
- **Kilit sırası**: CursorUpdate önce `conversations` satır kilidini (UPDATE … OUTPUT), sonra gönderenin `conversation_members` satır
  kilidini alır. İkisine birden dokunan her yazar (üye ekleme/çıkarma, okuma imleci yazması) aynı sırayı izlemelidir; aksi halde
  kilitlenme (deadlock) olur. Bu kısıt `m2-data`'ya geçer.

**Bu ölçeğin gösterdiği / gösteremediği.** Gösterdiği: ek işin kilit içindeki mutlak maliyeti (µs mertebesi) ve göreli payı, reddin
`seq` harcamadığı. Gösteremediği: **AG'li senkron commit**: serileşen bölüm commit'in günlük sertleşmesini içerir; burada günlük
yazması 0,05 ms'dir. Senkron ikincil replika ağ gidiş-dönüşü ve uzak günlük yazmasını her commit'e ekler (tipik olarak 0,3–2 ms;
bu ölçülmedi), yani sıcak konuşmanın üst sınırı üretimde yüzlerce/sn'ye inebilir ve T4'ün ek ~25 µs'i o durumda göreli olarak
küçülür. Ayrıca: 8 zamanlayıcıdan fazla çekirdek, sunucu depolaması, konuşma başına 5k üyeli kanallarda imleç satırının önbellekte
olmaması (burada gönderen satırları sıcaktı: G/Ç bekleyişi ~0).

### 1.6 Öneri (lidere)

1. **Gövde: `nvarchar(4000)`, sayfa sıkıştırmasıyla (Unicode sıkıştırması).** En küçük (`nvarchar(max)`'e göre satır başına %36 küçük
   kümelenmiş indeks; uzun gövdelerde yarıdan az), yazmada ve sıcak okumada fark yok, soğuk okumada en az sayfa. Yan etkisi: gövde
   üst sınırı 4.000 UTF-16 birimi olur (T7'nin karakter sınırı); JavaScript dizgesinin `length`'i de UTF-16 birimi saydığı için istemci
   denetimi birebir aynı ölçüyü kullanır. Daha uzun bir sınır istenirse ikinci en iyi `varchar(8000)` UTF-8'dir (~%2 büyük), ama sınırı
   bayt cinsindendir (Türkçe harf 2, emoji 4 bayt) ve istemcide aynı ölçüyle denetlemek zorlaşır. `nvarchar(max)` önerilmez.
2. **T13: `binary(16)`, RFC bayt sırası.** İki sıralı gösterim hız ve G/Ç'de eşittir; `binary(16)` ~%5 küçük, sıralaması düz bayt
   karşılaştırmasıdır (permütasyon tablosu gerektirmez) ve onaltılık gösterimi tel kimliğinin yazımıyla aynıdır (işletimde okunurluk).
   Karşı gerekçe: `uniqueidentifier` tipini ve sürücünün `Guid` eşlemesini korumak (EF eşlemesi bir dönüştürücü ister). Hangi gösterim
   seçilirse seçilsin, `messages.id`'ye başvuran sütunlar (`parent_id`, `reactions.message_id`, `attachments.message_id`,
   `thread_meta.root_message_id`) aynı gösterime geçmelidir; aksi halde birleştirmeler sessizce eşleşmez.
3. **T4: CursorUpdate biçimi** (üyelik denetimi ile gönderen imleci tek `UPDATE conversation_members`, `@@ROWCOUNT = 0` → geri al).
   Maliyeti kilit içinde ~25 µs; sıcak konuşma üst sınırını ~%9 düşürür; hedefin çok üstünde kalır. AG'li ortamda yeniden ölçülmelidir.
   Ölçülen üç biçim arasında yapılmış bir öneridir: imleci COMMIT'ten sonra yazan biçim (ExistsCheck kilit içinde, +14 µs beklenir,
   bir ifade ve muhtemelen bir günlük yazması fazla) ölçülmedi (§1.5); sıcak konuşma üst sınırı belirleyici ölçütse önce o ölçülmelidir.
   CursorUpdate seçilirse kilit sırası `conversations` → `conversation_members` olur ve bu satırlara dokunan bütün yazarlar bunu izler.

### 1.7 Bu ölçümün sınırları (özet)

- Sahip kararı bekliyor: K3. Bütün sayılar LocalDB'dedir: 50 GB/veritabanı, ~1,4 GB arabellek havuzu, 8 zamanlayıcı. En büyük tablo
  50M satırdır (veri:bellek ~13:1); "500M" ölçümü değildir.
- Tek makine: istemci, SQL ve laboratuvar VM'leri aynı kutuda; işlemci maskesi verilmedi; örnek başka bir paketle paylaşıldı (sayaçlar
  veritabanı kapsamlı, ama işlemci ve disk paylaşımı süreleri etkileyebilir; GuidSqlOrdered 3. koşusundaki aykırı değer buna benzer).
- Depolama NVMe'dir; sunucu depolamasında rastgele okumanın bedeli burada ölçülenden büyüktür. Senkron AG commit'i yoktur.
- Gövde üreteci varsayımdır (gerçek derlem yok); boyutlar dilimlere göre verildi.
- Açık döngü koşuları, S1–S3 ve gövde yazma/okuma üç koşuludur ve koşuların hepsi verilmiştir. T13'te tek koşulu olanlar (kapalı
  döngü 32 yazar, son sayfa mandalı, soğuk ve sıcak nokta okuması, pencere okuması) öyle işaretlidir; bu, §6'nın en az üç koşu
  şartından sapmadır. T13 varyantları araya karışık değil, art arda koştu (§1.2).
- `messages`'ın kümelenmiş indeksi %100 ile anahtar sırasında toplu yüklendi, son günler araya karışık yazılmadı (§6 sapması); ekleme
  başına mutlak G/Ç ve bölünme bu yüzden üretimi temsil etmez (§1.4), varyant karşılaştırmaları etkilenmez.
- Soğutma (OFFLINE/ONLINE) başka veritabanlarının arabelleğine dokunmaz ama örneğin plan önbelleğini temizler (§1.2).

**Liderin kararları** (2026-11-28, §1.6'dan sonra). Gövde `nvarchar(4000)`'dir; sınırı 4.000 UTF-16 kod birimidir (Sahip kararı
bekliyor: K10; başka bir yanıt saklama biçimini yeniden açar). Mesaj kimliği zaman sıralı `binary(16)` olarak saklanır; ona başvuran
sütunlar aynı biçime geçer. Gönderimin üyelik denetimi ile gönderenin okuma imleci, konuşma satırının kilidi içinde tek `UPDATE`'tedir
(CursorUpdate biçimi).
