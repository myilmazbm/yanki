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

**Liderin kararları** (2026-11-28, §1.6'dan sonra). Gövde `nvarchar(4000)`'dir; sınırı 4.000 UTF-16 kod birimidir (sahip
2026-11-29'da K10'u böyle yanıtladı). Mesaj kimliği zaman sıralı `binary(16)` olarak saklanır; ona başvuran
sütunlar aynı biçime geçer. Gönderimin üyelik denetimi ile gönderenin okuma imleci, konuşma satırının kilidi içinde tek `UPDATE`'tedir
(CursorUpdate biçimi).

## Madde 3: yük, tek düğüm, üçüncü küme (2026-11-30, `m2-step3` yapısı)

Dördüncü blok kararı 6'ya göre (`docs/m2-plan.md` §4, "Üçüncü adımın sonucu ve lider kararları") madde 3'ün satırlarını bu küme
kapatır; ikinci küme ve ilk küme aşağıda tarih olarak durur ve hiçbir satırı kapatmaz. Ölçüt, tanımlar ve sürücü ikinci kümeninkiyle
aynıdır (`docs/load-tools.md` "§1.3 madde 3"; `yanki-cluster load`). Raporlar `docs/m2-runs/item3/set3-load-N.json` (sürücü raporu),
`set3-load-N.cpu.json` (işlemci örnekleyicisi), `set3-load-N.node.json` (düğüm dökümünden alınan ölçüler) ve `set3-sql-snapshots.json`.

### Koşullar

İkinci kümenin koşulları aynen tekrarlandı (aşağıda, "Madde 3: yük, tek düğüm, ikinci küme", Koşullar); bu kümenin sayıları:

| Kalem | Değer |
|---|---|
| Yapı | Ürün kodu yerel etiket `m2-step3` (`3b05739`): Bulgu 3'ün düzeltmesi (gönderim partisinde tablo değişkeni yok), `Pool Blocking Period=NeverBlock` varsayılanı, olay 1091 ve 1092, yavaş ack listesi. Release, dalın `5d33f18` koduyla derlendi (`server/src` `m2-step3` ile aynı; fark yalnız kaos kararının `RateLimitRule`'u ve testidir, `yanki-cluster load`'a dokunmaz); koşular sırasında dalın ucu `9591616` (yalnız belge farkı) |
| Makine | İkinci kümeninkiyle aynı makine; paylaşılan laboratuvarın VM'leri açık (7 VM işçi süreci), boş bellek ~32 GB; güç planı koşular sırasında denetlenmedi (bu adımda sistem ayarına dokunulmadı; ilk kümede "Yüksek performans", koşulardan sonra düzeltme turunda okunan da "Yüksek performans") |
| Makinenin başka yükü | Her koşudan önce bir dakikalık toplam işlemci: ortalama %4,1 / %3,4 / %6,2, en çok %14,6 / %10,4 / %15,4 (bizden süreç yok; en çok işlemci alanlar masaüstü yardımcı süreçleri). Koşu boyunca toplam işlemci (5 sn'lik örnekler) ortalama %33,1–34,2, en çok %45,2–51,6 (32 mantıksal işlemcinin; bizim süreçlerimiz ~9,1 mantıksal) |
| Düğüm, üreteç, SQL, maskeler | İkinci kümeninkiyle aynı: tek `yanki.exe`, `Production`, `api`, mesh kapalı, `ws`, `DrainSeconds=0`, ölçü aleti dökümü açık; maskeler düğüm `0xFFFF0000` (fiziksel 8–15), üreteç `0xFFF` (0–5), SQL `0xF000` (6–7); `yanki-wsload` sunucu GC, 15.000 istemci, rampa 500/sn (30,0–30,5 sn), 16 kaynak adresi, port `20000-44999`. SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI, `SIMPLE`, `AUTO_UPDATE_STATISTICS_ASYNC` açık; `max server memory` değiştirilmedi (raporların `maxServerMemoryMb` 2.147.483.647, varsayılan; sınırı sürüm koyar, ~1,4 GB arabellek havuzu) |
| Veri | Yeni tohum, ikinci kümenin parametreleriyle (`yanki-seed`, tohum 1; 10,7 dk): 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, **50.000.000 mesaj**; `messages` 12.974 MB kullanılan (`PK_messages` derinlik 4, %84,1 dolu, %31,2 parçalanma). Her koşu ~0,92M gönderim ekler (load-3'ten sonra ~51,9M) |
| Trafik ve süreler | İkinci kümeninki: `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s; ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn; komut `yanki-cluster load --users 15000 --fanout-channel load-1k-0` |
| Önbellek | Koşular arasında soğutma yapılmadı, ama veritabanı koşular arasında kapanıp yeniden açıldı: koşudan sonraki üç SQL okumasında ve load-2 ile load-3'ün önceki okumasında veritabanının dosya sayaçları açılıştan beri yalnız 103–366 okuma gösterir ve plan önbelleğinde koşunun hiçbir ifadesi yoktur, yalnız okumanın kendi ifadeleri (ham `sql-before.txt` / `sql-after.txt`, commit'lenmedi; load-1'in önceki okumasında `up`'ın ifadeleri vardı). Yani her koşu veritabanının planları boş başlar; arabellek sayfaları da kapanışla düşer (arabellek ayrıca okunmadı). Kapanışın nedeni olarak `AUTO_CLOSE` (Express'in varsayılanı) düşünülür, denetlenmedi. Sürücünün başındaki açılış madde 3'te kaydedilmedi (yük sürücüsü `sql-connectivity.txt` yazmaz); madde 4'te her koşuda hata günlüğünde görüldü. Fiziksel okuma: koşunun önceki ve sonraki okuması arasında `PAGEIOLATCH_SH` 621.563 / 632.192 / 650.268 bekleme (70,6 / 87,7 / 95,1 sn), `PAGEIOLATCH_EX` 857.148 / 894.409 / 1.114.861 (57,7 / 60,4 / 75,1 sn) (`set3-sql-snapshots.json`; `messages` ~13 GB, arabellek havuzu ~1,4 GB); koşu içindeki dağılımı ölçülmedi. Rampanın ve ısınmanın başının sayıları (ilk `/sync` en çok 574 / 453 / 439 ms, load-1'in ilk saniyesindeki 311 ms'lik parti) bu soğuk başlangıçta alınmıştır; ölçüt satırları ısınmadan sonraki kararlı pencereden gelir. load-1 tohumlamadan sonraki ilk koşudur (arada yalnız iki kısa `chaos-verdict`, load-1'in bir dakikalık yük ölçümünden önce bitti; aşağıda "Kurallar") |
| Ek kayıt (ürün ayarı değil) | Her koşunun başında (bir dakikalık makine yükü ölçümünden önce) ve sürücü bittikten sonra SQL'in bekleme ve istatistik DMV'leri `sqlcmd` ile bir kez okundu (~0,1 sn; ikinci kümede düzensizdi, bu kümede her koşuda aynı); iz, örnekleyici ya da kışkırtma yok. Yük sürücüsü `sql-connectivity.txt` yazmaz (onu kaos sürücüsü yazar) |

**Not (2026-12-01, `m3-measure`): SQL'in maskesi tutmadı.** Küme aracı SQL Server'ın işlemci maskesini süreç üzerinde dışarıdan
koyuyordu (`ProcessorAffinity`); SQL Server bunu yaklaşık bir dakika içinde geri alır (M3'ün önce/sonra çiftinde işlemci
örnekleyicisiyle görüldü: süreç ilk dakikadan sonra bütün mantıksal işlemcilerdeydi). Madde 3'ün ve madde 4'ün kayıtlı
kümelerinde SQL de aynı araçla maskelendiği için kendi çekirdeklerine bağlı değildi; bu bölümlerde yazılan SQL maskesi
(`0xF000` ve varsayılan düzenin SQL maskesi) koşunun durumunu anlatmaz. Sayılar ölçüldüğü gibi durur; yanlış olan yalnız düzenin
tarifidir. Araç artık SQL sürecini yakınlık sınırı olan bir iş nesnesine koyar ve süreç maskesini ile SQL Server'ın kendi
görüşünü koşunun başında ve sonunda geri okur (SQL Server'ın içinden bağlama LocalDB'de etkisiz kaldı: `m3-measurements.md` 4.1,
`load-tools.md` "SQL'in işlemci sınırı").

### Sonuçlar

Süreler ms; sütunlar ikinci kümeninki gibi (işlemci 5 sn'lik örneklerin ortalaması / p95'i, bir mantıksal işlemcinin yüzdesi).

| Koşu | Karar | Bağlantı (en az) | Fan-out p50 / p99 / p99,9 / en çok | En yavaş alıcı p99 | Ack p99 fan-out / sohbet (en çok) | Sohbet teslim p99 | Hız fan-out / sohbet | Canlı dışı ilk geliş | Üreteç gecikme p99 / işlemci | Düğüm işlemci | SQL işlemci |
|---|---|---|---|---|---|---|---|---|---|---|---|
| load-1 (`load20261130133030`) | geçti | 15.000 | 1,53 / 6,64 / 54,1 / 92,1 | 9,71 | 4,34 / 6,29 (88,8 / 87,5) | 6,77 | 200,00 / 500,00 | 0 | 1,11 / %30,8 / 12 | %534 / %593 | %26 / %30 |
| load-2 (`load20261130135433`) | geçti | 15.000 | 1,61 / **7,28** / 58,0 / 118,4 | **10,90** | **4,92** / **6,67** (115,9 / 105,8) | 8,31 | 200,00 / 500,00 | 0 | 1,19 / %29,1 / 12 | %527 / %593 | %27 / %31 |
| load-3 (`load20261130141830`) | geçti | 15.000 | 1,59 / 6,26 / 56,7 / 91,8 | 9,69 | 4,18 / 5,83 (85,1 / 90,5) | 7,27 | 200,00 / 500,00 | 0 | 1,08 / %30,1 / 12 | %531 / %578 | %25 / %28 |

Her koşuda: 0 `ResyncRequired`, 0 `RATE_LIMITED` (WS ve HTTP), 0 gönderim hatası, zaman aşımı ve atlanmış gönderim (fan-out 240.000,
sohbet 600.000 gönderimin hepsi ack aldı), 0 tel çifti, 0 port tükenmesi (en çok 15.256 açık soket; bağlanma hatası 0, load-3'te bir
`AddressAlreadyInUse` yeniden denemesi); bütün istemciler karşılandı ve ilk `/sync`'ini okudu (geri çevrilen ya da yanıtsız `Hello` 0,
hata alan ilk `/sync` 0; ilk `/sync` en çok 574 / 453 / 439 ms); düğüm dökümünde 0 kuyruk taşması, 0 atılan çerçeve, 0
`ResyncRequired`; kararlı pencerede bütün ilk gelişler canlı yoldandır (241,4–241,6M). `yanki-wsload` ve `yanki-cluster load` kararı
**geçti**. Üreteç doymadı (gecikme p99 1,08–1,19 ms, işlemci %29–31), hız hedefin %1'i içinde. Geçerlilik: üç koşu da geçerlidir.

**Üçüncü adımın düzeltmeleri kayıtlı koşullarda** (raporlardan; yavaş ack = 100 ms ve üstü, `streams.<akış>.slowAcks`, ısınma dahil;
olay sayıları düğüm logunun koşu penceresinden):

| Koşu | Yavaş ack fan-out / sohbet (kararlı pencerede) | En uzun ack, kararlı pencere (fan-out / sohbet) | En uzun ack, ısınma dahil | Olay 1092 | Olay 1091 | Canlı dışı pay | Boşluk doldurma | Başarısız ilk `/sync` / `Hello` |
|---|---|---|---|---|---|---|---|---|
| load-1 | 5 / 10 (0 / 0) | 88,8 / 87,5 | 315 (sohbet, ısınmanın ilk saniyesi) | 1 (ısınma) | 0 | 0 | 0 | 0 / 0 |
| load-2 | 11 / 15 (2 / 2) | 115,9 / 105,8 | 127,7 | 0 | 0 | 0 | 0 | 0 / 0 |
| load-3 | 0 / 0 (0 / 0) | 85,1 / 90,5 | < 100 | 0 | 0 | 0 | 0 | 0 / 0 |

- **Yavaş ack'lerin hepsi düğümün GC duraklamalarıyla ya da trafiğin ilk saniyesiyle aynı andadır** (gösterildi, zaman damgalarıyla).
  load-1'in sohbetteki 315 ms'lik ack'i trafiğin ilk gönderimlerindendir (amaçlanan an 13:31:03,247; trafik 13:31:03,240'ta başladı)
  ve kümenin tek 1092 satırıdır: 13:31:03,250'de başlayan parti 311 ms, bağlantı beklemesi 0,05 ms, oturumun beklemeleri
  `SOS_SCHEDULER_YIELD` 37 ms (65 bekleme), `MEMORY_ALLOCATION_EXT` 2 ms (2.889 bekleme), `LCK_M_SCH_M` 1 ms (2 bekleme; düğüm
  logu); sürenin geri kalanı (~271 ms) oturumun bekleme sayaçlarında yoktur ve nerede geçtiği gösterilmedi (`LCK_M_SCH_M` ve çok
  sayıda `MEMORY_ALLOCATION_EXT` derlemeyle uyumludur, veritabanının planları koşu başında boştur: Koşullar, "Önbellek"; derleme
  olduğu gösterilmedi). load-1'in öteki 14 yavaş ack'i 13:31:13,72–13:31:13,74'tedir, düğümün 13:31:13,722'deki
  114,7 ms'lik 1. kuşak GC duraklamasıyla aynı an; load-2'nin ısınmasındaki 22'si 13:55:15,732–15,772'dedir, 13:55:15,734'teki 115,3 ms'lik
  duraklamayla aynı an. load-2'nin kararlı penceredeki dört yavaş ack'i (101,7–115,9 ms) 14:16:02,524–528 ve 14:17:03,117'dedir,
  düğümün 14:16:02,523'teki 84,5 ms'lik ve 14:17:03,118'deki 88,4 ms'lik duraklamalarıyla aynı an (ack'ler duraklamadan 17–28 ms
  uzundur; fark gösterilmedi). Bulgu 3'ün duraksama eşiği (150 ms
  ve üstü gönderim isteği, ya da bir saniyede 100 ms ve üstü on ack) kararlı pencerede hiçbir koşuda aşılmadı. Isınmada üç kez
  aşıldı: load-1'in ilk saniyesindeki 311 ms'lik parti (gönderim isteği 315 ms), load-1'de 13:31:13,7'de 14 ve load-2'de 13:55:15,7'de
  22 yavaş ack; son ikisi 115 ms'lik birer GC duraklamasıdır (en uzun ack 118 ve 128 ms; boşluk doldurma yok, 150 ms'yi aşan
  gönderim isteği yok: load-1'in tek 1092 satırı ilk saniyenin partisidir ve aradakilerin sayısı 0'dır, load-2'de 1092 yoktur).
- **Düğümün gönderim isteği** (çerçevenin okunmasından ack'in kuyruğa yazılışına) en çok 314,8 / 115,9 / 87,7 ms (load-1'inki ısınmadaki
  1092'dir); ikinci kümede 696 / 245 / 496 ms idi. Bağlantı beklemesi p99 0,04 ms, en çok 74–86 ms.
- **SQL'in bekleme sayaçları** (koşunun önceki ve sonraki okuması arasındaki fark; `set3-sql-snapshots.json`): `PAGELATCH_EX` load-2'de
  4.330 bekleme (1,6 sn), load-3'te 4.517 (1,9 sn); load-1'de önceki okumanın ilk 25'inde yoktu, sonraki okumada 3.584 (1,7 sn; üst
  sınır). İkinci kümede koşu başına ~1,3–1,4 milyon idi. `LCK_M_X` 2.220 (≤ 4,0 sn) / 2.359 (4,5 sn) / 2.295 (5,6 sn); `WRITELOG` ~924
  bin bekleme, 51–54 sn (gönderim başına bir log yazımı, ikinci kümeyle aynı). SQL işlemcisi 4 mantıksal işlemcinin ~0,26'sı (ikinci
  kümede ~0,65).
- **Zaman uyumsuz istatistik güncellemesi** üç koşuda da ısınmanın ilk ~15 sn'sindedir (`messages`'ın beş istatistiği; eşiği load-1'de
  tohumlamanın, sonrakilerde önceki koşunun ~0,92M değişikliği aşmıştı), kararlı pencerede yoktur. load-1'in ilk saniyesindeki 311 ms'lik
  partiyle aynı saniyede başladı (istatistiklerin `last_updated`'i 13:31:03,9–15,9; parti 13:31:03,25); partinin ona bağlı olduğu gösterilmedi (partinin
  beklemelerinde istatistik ya da kilit yoktur). 1 sn'yi aşan `LCK_M_S` beklemesi yine görüldü (ikinci kümedeki açık nokta): load-1'de bir tane, 1.142 ms; load-2'de bir tane, 1.151 ms (koşuda 2 bekleme, toplam 1.214 ms); load-3'te 73 bekleme, toplam
  1.438 ms, en büyüğü sayaçtan okunamaz (sayaç örneğin başından beri en büyüğü tutar). Hangi ifadenin beklediği sayaçta yoktur; ölçülen
  yollarda görünmedi (kararlı pencerede en uzun ack 116 ms, gönderim isteği en çok 116 ms).

Düğümün kendi ölçüleri (döküm; süreler ms; `set3-load-N.node.json` ve raporun `server.runtime`'ı):

| Koşu | Gönderim isteği p99 / en çok | Parti (`statement_duration`, `append`) p99 / en çok | Fan-out süresi p99 / en çok | Boşluk doldurma | Üye listesi yüklemesi en çok | En uzun GC duraklaması (5) | GC toplam duraklama | Duruş algılayıcı |
|---|---|---|---|---|---|---|---|---|
| load-1 | 1,83 / 314,8 | 1,83 / 311,5 | 1,54 / 115,0 | 0 | 114,9 | 114,7 / 83,8 / 82,1 / 79,7 / 77,4 | 9,18 sn | 1 (127 ms geç; 115 ms'lik GC, ısınma, 13:31:13,71) |
| load-2 | 2,00 / 115,9 | 1,83 / 115,9 | 1,68 / 116,7 | 0 | 88,7 | 115,3 / 88,4 / 85,8 / 84,5 / 79,9 | 10,76 sn | 1 (103 ms geç; 115 ms'lik GC, ısınma, 13:55:15,73) |
| load-3 | 2,00 / 87,7 | 1,83 / 87,2 | 1,54 / 80,0 | 0 | 76,6 | 91,2 / 88,4 / 84,7 / 82,4 / 80,6 | 10,54 sn | 0 |

Düğüm GC'si her koşuda sunucu GC'si, 16 yığın; 1. kuşak 55–61, 2. kuşak 8–9 toplama. 100 ms'yi aşan iki duraklama (114,7 ve 115,3 ms)
ısınmadadır ve duruş algılayıcının tek kaydıdır (tür `gc`); kararlı pencerede en uzunu 88,4 ms.

### Karar

Üçüncü blok kararı 1 ve dördüncü blok kararları 3–4'e göre önce ölçümün kendi koşulları (ulaşılan hız, üretecin doygunluğu, port
tükenmesi, aracın kusuru) yargılanır, üçü de her koşuda sağlandı; ürün koşulları (canlı yol dışı pay, kuyruk taşması,
`ResyncRequired`, `RATE_LIMITED` ve HTTP 429, geri çevrilen ya da yanıtsız `Hello` ve ilk `/sync`) her koşuda sağlandı. Küme üç
denemede kapandı: 3 geçerli, 0 başarısız, 0 geçersiz.

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / başarısız / geçersiz |
|---|---|---|---|
| 15k bağlantı, ≥ 20 dk kararlı durum, tohumlanmış veritabanı (50M mesaj) | **sağlandı** | her koşuda kararlı durumda en az 15.000, 1.200 sn | 3 / 0 / 0 |
| 1k üyeli kanala 200 msg/s ve arka planda sohbet | **sağlandı** | 200,00 / 500,00 msg/s, her koşu | 3 / 0 / 0 |
| Fan-out p99 < 150 ms | **sağlandı** | load-2: 7,28 ms (en yavaş alıcı p99 10,90 ms) | 3 / 0 / 0 |
| send→ack p99 < 30 ms | **sağlandı** | load-2: fan-out 4,92 ms, sohbet 6,67 ms | 3 / 0 / 0 |
| Ürün koşulları (0 `ResyncRequired`, 0 kuyruk taşması, canlı dışı ≤ %0,01, 0 `RATE_LIMITED` ve HTTP 429; dördüncü blok kararı 4) | **sağlandı** | her koşuda hepsi 0 (canlı dışı ilk geliş 0) | 3 / 0 / 0 |

Ölçüm koşulları (hız ±%1, üreteç doymamış, port tükenmesi 0, kararlı durum ≥ 20 dk) satır değil, geçerliliktir: üç koşuda da sağlandı.

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üreteç doymadı.** Gecikme p99 1,08–1,19 ms, işlemci ayrılan 12 mantıksal işlemcinin %29–31'i; zamanlayıcı gecikmesinin en büyüğü
  53–80 ms (ack süresi amaçlanan andan ölçülür, bu gecikmeyi içerir).
- **Düğüm ve SQL doymadı.** Düğüm 16 mantıksal işlemcinin ~5,3'ünü (p95 ~5,8–5,9), SQL 4 mantıksal işlemcinin ~0,26'sını (en çok 0,95)
  kullandı.
- **Kalan uç: büyük olasılıkla düğümün GC'si (kısmen yerleştirildi).** load-2'nin kararlı penceredeki dört yavaş ack'i (101,7–115,9
  ms) düğümün 84,5 ve 88,4 ms'lik 1. kuşak GC duraklamalarıyla aynı andadır; ack'ler duraklamadan 17–28 ms uzundur ve farkı
  gösterilmedi. load-1 ve load-3'ün kararlı penceredeki en büyük ack'leri (85–91 ms) zamana yerleştirilmedi (yavaş ack listesi
  100 ms'den başlar); teslimin en büyükleri (fan-out en çok 91,8–118,4 ms) de yerleştirilmedi (raporda teslim için zaman listesi
  yoktur). p99'lar bunun çok altındadır (ack 4–7 ms, fan-out 6–7 ms).
- **Yol.** İkinci kümeninki gibi: geri döngü üzerinden `ws`, ağ ve TLS maliyeti yok (M7 istisnası, K2).

### M7'ye taşınan gözlemler (dördüncü blok kararı 7; yalnız sayı)

- GC duraklamaları: en uzunu 114,7 / 115,3 / 91,2 ms (100 ms'yi aşan ikisi ısınmada), koşu başına toplam 9,2–10,8 sn.
- Dalga başına havuz büyümesi: madde 3'te dalga yoktur (uygulanmaz; madde 4'ün kaydı).
- Düğüm başına en uzun dalga (2 çekirdekli düğüm ayrı): madde 3'te dalga ve 2 çekirdekli düğüm yoktur (uygulanmaz; madde 4'ün kaydı).
- En uzun üye listesi yüklemesi: 114,9 / 88,7 / 76,6 ms.

### Kurallar (dördüncü blok kararları 3 ve 4) ve kayıttaki kararlar

Kaos aracı dördüncü bloğun başında karar 4'e uyduruldu (`RateLimitRule`, `5d33f18`): aralık dışındaki WS `RATE_LIMITED`, her HTTP 429
ve zamanı yerleştirilemeyen her `RATE_LIMITED` (olay dosyasının eşleyemediği WS yanıtı, yolcunun) artık koşuyu başarısız yapar, geçersiz
değil; aralık içindekiler sayılır, yargılanmaz. Bir kez gösterildi: ikinci kümenin chaos-1'inin (`chaos20261130071649`, geçti)
dosyalarının bir kopyasına kararlı durumda, son yuvaya dönüşten ~3 dk sonra tek bir `RATE_LIMITED` gönderimi eklendi (olay dosyası ve
rapor sayacı); `chaos-verdict --run` kopyayı **başarısız** buldu (tek neden: aralık dışında 1 `RATE_LIMITED`), değiştirilmemiş kopyayı
**geçti**. Karar 3 (yanıtsız `Hello` ve ilk `/sync` başarısızlıktır) araçta zaten böyleydi, kod değişmedi. Ham klasörü duran on bir
kaos koşusunun (ilk ve ikinci küme, provalar dahil) dosyaları bu araçla yeniden yargılandı: hiçbirinin raporunda `RATE_LIMITED` ya da
HTTP 429 satırı yoktur (`RATE_LIMITED` alan tek koşu, ilk kümenin `chaos20261129204901`'i, 216 WS yanıtının hepsini aralık içine
yerleştirir ve zaten başarısızdır); bu iki kuralla kayıttaki hiçbir karar değişmez. Madde 3'ün kayıtlı koşularında `RATE_LIMITED` hiç
olmadı.

## Madde 3: yük, tek düğüm, ikinci küme (2026-11-30, `m2-step3`'ten önceki yapı)

Bu küme Bulgu 3'ün ve Bulgu 4'ün düzeltmelerinden (`m2-step3`) önceki yapıyla koştu; dördüncü blok kararı 6'ya göre hiçbir satırı
kapatmaz, tarih olarak durur (üçüncü küme yukarıda). Koştuğu sırada ikinci blok kararı 5'e göre satırları kapatan kümeydi; ilk küme
aşağıda tarih olarak durur ("ilk küme, önceki yapı"). Ölçüt, tanımlar ve sürücü ilk kümeninkiyle aynıdır
(`docs/load-tools.md` "§1.3 madde 3"; `yanki-cluster load`). Raporlar `docs/m2-runs/item3/set2-load-N.json` ve
`set2-load-N.cpu.json`.

### Koşullar

İlk kümenin koşulları aynen tekrarlandı (aşağıda, "Madde 3, ilk küme", Koşullar); farklar ve bu kümenin sayıları:

| Kalem | Değer |
|---|---|
| Yapı | Dalın `ec29b3e` kodu (Release; ürün kodu `main`'in `6a4d582`'siyle aynı, fark yalnız `yanki-cluster`'ın kaos kararıdır); koşular sırasında dalın ucu `c6cf0ba` (yalnız belge farkı) |
| Makine | İlk kümeninkiyle aynı makine; paylaşılan laboratuvarın VM'leri açık (7 VM işçi süreci; ilk kümede 13–14), boş bellek ~31 GB |
| Makinenin başka yükü | Her koşudan önce bir dakikalık toplam işlemci: ortalama %3,1 / %3,6 / %5,7, en çok %9,8 / %9,1 / %12,9 (bizden süreç yok; en çok işlemci alanlar masaüstü yardımcı süreçleri). Koşu boyunca toplam işlemci (5 sn'lik örnekler) ortalama %34,0–35,7 (32 mantıksal işlemcinin; bizim süreçlerimiz ~9,5 mantıksal); load-3'te kararlı durumun ~70–105. saniyesinde bir kez %72,7'ye çıktı (başka bir iş ~12 mantıksal işlemci; hangi süreç olduğu örnekleyicide yoktur) |
| Düğüm, üreteç, SQL, maskeler | İlk kümeninkiyle aynı: tek `yanki.exe`, `Production`, `api`, mesh kapalı, `ws`, `DrainSeconds=0`, ölçü aleti dökümü açık; maskeler düğüm `0xFFFF0000` (fiziksel 8–15), üreteç `0xFFF` (0–5), SQL `0xF000` (6–7); `yanki-wsload` sunucu GC, 15.000 istemci, rampa 500/sn, 16 kaynak adresi, port `20000-44999`. SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI, `SIMPLE`, `AUTO_UPDATE_STATISTICS_ASYNC` açık (göç `M2AsyncStatistics`) |
| Veri | Yeni tohum, ilk kümenin parametreleriyle (`yanki-seed`, tohum 1; 10,6 dk): 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, **50.000.000 mesaj**; `messages` 12.973 MB kullanılan (`PK_messages` derinlik 4, %84,4 dolu, %31,2 parçalanma). Her koşu ~0,92M gönderim ekler (load-3'ten sonra ~52,3M) |
| Trafik ve süreler | İlk kümeninki: `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s; ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn; komut `yanki-cluster load --users 15000 --fanout-channel load-1k-0` |
| Önbellek | Sıcak: koşular arasında soğutma yok; load-1 tohumlamadan hemen sonraki ilk koşudur |
| Ek kayıt (ürün ayarı değil) | SQL'in bekleme, dosya ve istatistik DMV'leri `sqlcmd` ile okundu (~0,2 sn), ama her koşuda aynı düzenle değil: load-1'den önce okuma yok; bir okuma load-2'nin 32. saniyesinde (rampa; load-1'den sonrası); load-3'ten önce ve sonra birer okuma. Okumalar `set2-sql-snapshots.json`'dadır. load-1'in önceki dakikasında bizden iki iş daha vardı: bu adımın `chaos-verdict`'i (birkaç saniye) ve load-1'in başlamasından 2 sn önce yapılan `c6cf0ba` commit'i |

### Sonuçlar

Süreler ms; sütunlar ilk kümeninki gibi (işlemci 5 sn'lik örneklerin ortalaması / p95'i, bir mantıksal işlemcinin yüzdesi).

| Koşu | Karar | Bağlantı (en az) | Fan-out p50 / p99 / p99,9 / en çok | En yavaş alıcı p99 | Ack p99 fan-out / sohbet (en çok) | Sohbet teslim p99 | Hız fan-out / sohbet | Canlı dışı ilk geliş | Üreteç gecikme p99 / işlemci | Düğüm işlemci | SQL işlemci |
|---|---|---|---|---|---|---|---|---|---|---|---|
| load-1 (`load20261130052146`) | **kaldı** | 15.000 | 2,18 / 35,07 / 361,0 / 896,9 | 37,95 | **35,87** / **34,85** (676 / 701) | 33,12 | 200,00 / 500,00 | **108.891 (%0,0451; boşluk doldurma)** | 0,96 / %31,0 / 12 | %523 / %566 | %66 / %73 |
| load-2 (`load20261130054543`) | geçti | 15.000 | 2,15 / 12,34 / 70,8 / 125,0 | 15,46 | 10,49 / 10,02 (121 / 172) | 11,07 | 200,00 / 500,00 | 0 | 0,92 / %31,4 / 12 | %534 / %574 | %63 / %69 |
| load-3 (`load20261130060945`) | geçti | 15.000 | 2,20 / 25,90 / 93,2 / 377,6 | 30,83 | 23,70 / 23,07 (375 / 249) | 23,66 | 200,00 / 500,00 | 999 (%0,0004; boşluk doldurma) | 1,57 / %30,0 / 12 | %537 / %607 | %64 / %73 |

Her koşuda: 0 `ResyncRequired`, 0 `RATE_LIMITED`, 0 gönderim hatası, zaman aşımı ve atlanmış gönderim (fan-out 240.000, sohbet
600.000 gönderimin hepsi ack aldı), 0 tel çifti, 0 port tükenmesi (en çok 15.242–15.256 açık soket); düğüm dökümünde 0 kuyruk
taşması, 0 atılan çerçeve, 0 `ResyncRequired`. load-2'nin rampasının 6,2. saniyesinde iki bağlanma düğüm tarafından geri çevrildi
(`generator.ports.connectFailuresByError`: `ConnectionRefused` 2; kararlı durumda bağlantı yine en az 15.000); düğüm logunda o
dakikada uyarı ya da hata yoktur (geri çevirme TCP düzeyindedir, örneğin dolu bir dinleme kuyruğu; gösterilmedi). load-1'in kararı `yanki-wsload`'ın üç denetimidir: `fanout.ack.p99Ms` 35,871 > 30, `chat.ack.p99Ms` 34,847 > 30,
`delivery.steadyOffLiveShare` %0,0451 > %0,01. Raporun `checks`'i bu payı `"value": 0` yazar: araç denetim değerini üç ondalığa
yuvarlıyordu (0,000451 → 0; araç kusuru, `1e52d65` ile düzeltildi, karar değişmez); pay aynı raporun `delivery.steadyFirstArrivals`'ından
hesaplanır: 108.891 / (241.269.297 + 108.891). Üreteç doymadı (gecikme p99 0,92–1,57 ms, işlemci %30–31), hız hedefin %1'i içinde.
Geçerlilik: üç koşu da geçerlidir; load-1 geçerli ve **başarısızdır** (üçüncü blok kararı 1; aşağıda, Karar).

Düğümün kendi ölçüleri (döküm; süreler ms). GC ve duruş algılayıcı raporun `server.runtime`'ındadır; gönderim isteği, fan-out
süresi, boşluk doldurma ve üye listesi yüklemesi dökümden aynen alınıp `set2-load-N.node.json`'a, istatistik güncellemesinin
zamanı ve SQL bekleme sayaçları `set2-sql-snapshots.json`'a yazıldı:

| Koşu | Gönderim isteği p99 / en çok | Fan-out süresi p99 / en çok | Boşluk doldurma | Üye listesi yüklemesi en çok | En uzun GC duraklaması (5) | GC toplam duraklama | Duruş algılayıcı | Kararlı durumda zaman uyumsuz istatistik güncellemesi |
|---|---|---|---|---|---|---|---|---|
| load-1 | 14,67 / 696,2 | 1,54 / 317,0 | 14 (112 `seq`) | 152,7 | 102,2 / 91,9 / 88,0 / 84,7 / 83,8 | 10,65 sn | 0 (eşik 100 ms) | var: `messages`'ın beş istatistiği, kararlı durumun ~961–977. saniyesi |
| load-2 | 7,34 / 245,3 | 1,54 / 80,8 | 0 | 80,7 | 85,2 / 80,2 / 79,9 / 79,5 / 79,4 | 10,76 sn | 0 | yok (eşik aşıldı, ~1,08M değişiklik; tetikleyen derleme olmadı) |
| load-3 | 12,34 / 495,6 | 1,68 / 101,9 | 2 (1 `seq` kararlı pencerede) | 95,9 | 98,5 / 89,0 / 88,7 / 87,0 / 85,4 | 10,93 sn | 0 | var: beş istatistik, ~578–596. saniye |

Düğüm GC'si her koşuda sunucu GC'si, 16 yığın; 1. kuşak 62, 2. kuşak 8–9 toplama; 100 ms'yi aşan tek duraklama load-1'de kararlı
durum bittikten sonradır (102 ms, kapanışta). SQL'in bekleme sayaçları (iki okuma arasındaki fark): load-1 için **yapılamadı**
(koşudan önce okuma yok; ilk okumanın sayaçları tohumlamayı, load-1'i ve load-2'nin ilk 32 sn'sini birlikte taşır); load-2 (32.
saniyesinden sonuna kadar, artı sonraki ~1 dk) `LCK_M_X` 9,7 sn (1.927 bekleme), `PAGELATCH_EX` 120 sn, `WRITELOG` 58 sn; load-3 `LCK_M_X`
25,3 sn (2.650), `PAGELATCH_EX` 216 sn, `WRITELOG` 58 sn. 1 sn'yi aşan iki `LCK_M_S` beklemesi vardır: 1.166 ms, ilk okumadan önce
(tohumlama, load-1 ya da load-2'nin ilk 32 sn'si; ayrılamaz), ve 1.171 ms, load-2'nin 32. saniyesiyle load-3'ün başı arasında (sayaç
örneğin başından beri en büyüğü tutar, bu yüzden ikincisi ancak birinciyi aştığı için görünür; arada 1.166 ms'yi aşmayan başka
beklemeler görünmez). Hangi ifadenin beklediği sayaçta yoktur ve ölçülen yollarda görünmedi (load-2'de gönderim isteği en çok 245 ms,
fan-out süresi en çok 81 ms; load-1'de 696 ve 317 ms).

### Karar

Lider kararı 1'e göre (`docs/m2-plan.md` §4, "İkinci adımın sonucu ve lider kararları (üçüncü blok)"): önce ölçümün kendi koşulları
(ulaşılan hız, üretecin doygunluğu, port tükenmesi, aracın kusuru) yargılanır, üçü de her koşuda sağlandı; ürünün davranışına ait bir
koşulun (canlı yol dışı pay, kuyruk taşması, `ResyncRequired`) aşılması koşuyu geçersiz değil **başarısız** yapar. load-1 bu yüzden
geçerli ve başarısızdır; küme 3 geçerli / 0 geçersizdir.

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / geçersiz |
|---|---|---|---|
| 15k bağlantı, ≥ 20 dk kararlı durum, tohumlanmış veritabanı (50M mesaj) | **sağlandı** | her koşuda kararlı durumda en az 15.000, 1.200 sn | 3 / 0 |
| 1k üyeli kanala 200 msg/s ve arka planda sohbet | **sağlandı** | 200,00 / 500,00 msg/s, her koşu | 3 / 0 |
| Fan-out p99 < 150 ms | **sağlandı** | load-1: 35,07 ms (en yavaş alıcı p99 37,95 ms) | 3 / 0 |
| send→ack p99 < 30 ms | **sağlanmadı** | load-1: fan-out 35,87 ms, sohbet 34,85 ms (Bulgu 3) | 3 / 0 |
| Ürün koşulları (karar 1: 0 `ResyncRequired`, 0 kuyruk taşması, canlı dışı ≤ %0,01; `RATE_LIMITED` 0, aracın denetimi, yeri lidere açık, Bulgu 4 "Açık kalan" (6)) | **sağlanmadı** | load-1: canlı dışı ilk geliş %0,0451 (Bulgu 3); öteki koşullar her koşuda sağlandı | 3 / 0 |

Ölçüm koşulları (hız ±%1, üreteç doymamış, port tükenmesi 0, kararlı durum ≥ 20 dk) satır değil, geçerliliktir: üç koşuda da
sağlandı. Küme üç denemede kapandı (üç geçerli koşu); üçüncü blok kararı 4'e göre bir ürün bulgusu kümeyi durdurmaz.

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üreteç doymadı.** Gecikme p99 0,92–1,57 ms, işlemci ayrılan 12 mantıksal işlemcinin %30–31'i; kararlı durumda hiçbir saniyenin
  en büyük gecikmesi 100 ms'ye ulaşmadı (en çok 65–69 ms). Ack süresi üretecin amaçlanan anından ölçülür; üretecin GC'si (sunucu GC)
  en çok 29–41 ms durdu.
- **Düğüm durmadı.** Duruş algılayıcı üç koşuda 0 (ayrı iş parçacığı ve iş parçacığı havuzu zamanlayıcısı hiç geç kalmadı); GC
  duraklamaları ilk kümeninkiyle aynı boyda (en uzunu 85–102 ms, 24 dk'da ~10,7–10,9 sn toplam). Düğüm 16 mantıksal işlemcinin ~5,3'ünü
  kullandı (p95 ~5,7–6,1); SQL 4 mantıksal işlemcinin ~0,65'ini, en çok 1,16'sını.
- **load-1'in aşımı nerede: gönderim yolunda, düğümün beklediği yerde; neden gösterilmedi.** Düğümün gönderim isteği süresi (çerçevenin
  okunmasından ack'in kuyruğa yazılışına; SQL yazımı dahil) load-1'de p99 14,67 ms, en çok 696 ms; load-2'de 7,34 / 245 ms. Fan-out
  süresi (olayın kabulünden son kuyruğa yazılışına) en çok 317 ms'dir: teslim hattının beklediği uçlar vardır, ama düğüm işlemcisi
  ve GC'si bunları açıklamaz. Gönderimler sırasız bitince sıcak kanalda `seq` boşluğu açıldı ve düğüm 14 kez SQL'den doldurdu (112
  `seq`; kararlı pencerede 109 × 999 alıcı = 108.891 canlı dışı ilk geliş). Koşular arasında görünen örüntü (gösterilmedi, üç
  koşudur): zaman uyumsuz istatistik güncellemesinin kararlı durumda koştuğu iki koşu (load-1, -3) gönderim p99'u 23–36 ms ve boşluk
  doldurmalı, koşmadığı tek koşu (load-2) 10 ms ve boşluk doldurmasız; SQL'in bekleme sayaçları yalnız load-3'ü load-2'yle
  karşılaştırabilir (load-1'inki ölçülmedi, yukarıda): load-3'te kilit beklemesi (`LCK_M_X`; hangi satırda beklendiği sayaçta
  yoktur) load-2'ninkinin 2,6 katı, sayfa mandalı beklemesi (`PAGELATCH_EX`) 1,8 katıdır. load-1'de güncellemenin saniyesinde
  SQL'in işlemcisi bir 5 sn'lik örnekte %107'ye çıktı (öteki örnekler ~%65); ama gönderim uçlarının zamanı raporlarda yoktur (ack
  ve teslim dağılım olarak tutulur, zaman çizelgesi olarak değil), bu yüzden uçların güncellemeyle ya da tohumlamadan hemen sonraki
  ilk koşu olmayla (load-1) örtüştüğü **gösterilemedi**. load-3'teki makine yükü patlaması (kararlı durumun ~70–105. saniyesi) üretecin
  en büyük gecikmelerinin saniyeleriyle örtüşür (40–47 ms), kararı değiştirmedi.
- **Yol.** İlk kümeninki gibi: geri döngü üzerinden `ws`, ağ ve TLS maliyeti yok (M7 istisnası, K2).

### Açık gözlemler (karar 6) bu kümede

- **Sıcak kanalda 0,3 sn türü gönderim sıçraması: oldu ve bu kez bir sınırı aştı.** load-1'de ack p99,9 350 ms, en çok 676 / 701 ms,
  14 boşluk doldurma; load-3'te ack en çok 375 ms, 2 boşluk doldurma; load-2'de yok (en çok 121–172 ms). load-1'de send→ack p99'u ve
  canlı dışı payını aştığı için karar 6'nın sözüyle **bulgu olarak geri gelir** (Bulgu 3: gönderim duraksaması); nedeni bulunmadı
  (yukarıda). Ürün değiştirilmedi.
- **GC duraklamaları.** 16 yığınlı sunucu GC'sinde 1. kuşak bloklayan duraklamalar, en uzunu 85–102 ms, toplam ~10,7–10,9 sn; sınırların
  altında, ilk kümedekiyle aynı.
- **Düğüm ya da ifade duraklaması.** Düğüm duruşu yok (algılayıcı 0); fan-out süresi ≥ 1 sn yok (en çok 317 ms). SQL'de iki kilit
  beklemesi 1 sn'yi aştı (`LCK_M_S`, ifadeleri bilinmiyor; ölçülen yollarda görünmedi): 1.166 ms (tohumlama, load-1 ya da load-2'nin
  ilk 32 sn'si) ve 1.171 ms (load-2'nin penceresi); kayıtta açık nokta.
- **Ack p99 düşüşü (önce/sonra çiftinde 25,6 → 13 ms).** Bu küme sayıyı tek bir değer olarak vermez: 10,5 / 23,7 / 35,9 ms
  (fan-out); düşüş kararlı değildir.

## Madde 3, ilk küme, önceki yapı (2026-11-29, geliştirme makinesi)

Bu küme `M2AsyncStatistics` göçünden ve birleştirilmiş oturum aramasından önceki yapıyla koştu; lider kararı 5'e göre hiçbir satırı
kapatmaz, tarih olarak durur (yeni küme yukarıda).

Ölçüt (`docs/m2-plan.md` §1.3 madde 3): 15k bağlantı, ısınma hariç en az 20 dk kararlı durum, tohumlanmış veritabanı; 1k üyeli
kanala 200 msg/s ve arka planda sohbet; fan-out p99 < 150 ms, send→ack p99 < 30 ms; geçerlilik için 0 `ResyncRequired`, 0 kuyruk
taşması, 0 `RATE_LIMITED`, ulaşılan hız hedefin %1'i içinde, üreteç doymamış, kararlı pencerede canlı yol dışı ilk gelişler
≤ %0,01. Tanımlar `docs/load-tools.md` "§1.3 madde 3"; sürücü `yanki-cluster load`. Raporlar `docs/m2-runs/item3/`.

### Koşullar

| Kalem | Değer |
|---|---|
| Makine | 16 çekirdek / 32 iş parçacığı masaüstü işlemci, 127 GB RAM, NVMe; güç planı "Yüksek performans"; paylaşılan laboratuvarın Hyper-V VM'leri açık (13–14 VM işçi süreci), boş bellek ~39 GB; makinenin sahibi makineyi kullanıyor olabilir |
| Makinenin başka yükü | Her kayıtlı koşudan önce bir dakikalık toplam işlemci: ortalama %3,3–3,7, en çok %8,3–9,7 (bizden hiçbir süreç çalışmıyorken; en çok işlemci alanlar masaüstü yardımcı süreçleri) |
| Düğüm | Tek `yanki.exe` (Release), `Production`, `api` rolü, mesh kapalı, `ws` (geri döngü, TLS yok), `DrainSeconds=0`, ölçü aleti dökümü açık; işlemci maskesi fiziksel çekirdek 8–15 (16 mantıksal) |
| Üreteç | `yanki-wsload` (Release, sunucu GC), fiziksel çekirdek 0–5 (12 mantıksal); 15.000 istemci, rampa 500/sn, 16 kaynak adresi, adres başına açık port seçimi (`20000-44999`, aşağıda) |
| SQL | SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI açık, `SIMPLE`; `max server memory` değiştirilmedi (Express sınırı: ~1,4 GB arabellek havuzu, en çok 4 çekirdek); işlemci maskesi fiziksel çekirdek 6–7 (4 mantıksal); veri ve günlük dosyaları 64 MB'lık otomatik büyümeyle (koşu boyunca birkaç dakikada bir 7–13 ms'lik büyüme olayı, varsayılan iz) |
| Maskelerin dağılımı | Aracın varsayılanı üreteç 0–3 / SQL 4–7'dir. Provalarda üreteç zamanlayıcı gecikmesiyle doyunca (nedeni sonradan iş istasyonu GC'si çıktı, aşağıda) ve SQL bir düğümlü koşuda tek çekirdeğin altında kaldığı için (ortalama %62, en çok %101 mantıksal çekirdek) kayıtlı koşulardan önce üretece 6, SQL'e 2 çekirdek verildi; düğümün 8 çekirdeği değişmedi. Madde 4'te chaos-2'den sonra varsayılana dönüldü; bu kayıtlı koşular arasında bir koşul değişikliğidir, chaos-2'nin aşımının nedeni olduğu gösterilmedi ("Madde 4, ilk küme"). Maskeler çekirdek ayırmaz; makinedeki başka iş de orada koşabilir |
| Veri | 15.050 kullanıcı, 2.194.962 konuşma (2.179.759 DM, 15.000 grup, 203 kanal), 4.492.963 üyelik (kullanıcı başına en az 169 / p50 245 / p90 462 / p99 946 / en çok 1.138), **50.000.000 mesaj** (konuşma başına p50 5 / p99 204 / en çok 200.000; 180 gün, son iki günün 555.124 mesajı araya karışık). `messages` 12.976 MB kullanılan (`PK_messages` derinlik 4, %84,0 dolu, %31,3 parçalanma; gönderici indeksi %52,7 dolu); veritabanı ~14,9 GB, veri:arabellek ~10:1. Tohumlama 11,0 dk (`yanki-seed`, tohum 1). Boyut, LocalDB'nin 50 GB sınırının ve madde 4'ün aynı veritabanını kullanmasının içinde, ama boş bir tablonun sonucu olmayacak kadar büyüktür |
| Trafik | `load-1k-0` (1.000 üye, hepsi üreteç istemcisi: mesaj başına 999 canlı alıcı) 200 msg/s, 50 gönderen sırayla; sohbet 500 msg/s (istemcilerin en son etkin DM ve gruplarına, rastgele); ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn |
| Önbellek | Sıcak: önceki koşulardan sonra soğutma yapılmadı (madde 3'te SQL'den okuma yalnız rampa `/sync`'leri ve gönderim yoludur) |
| Koşu süresi | Koşu başına ~24 dk (rampa 30 sn, ısınma, kararlı durum, durulma, kapanış) |

### Sonuçlar (geçerli koşular)

Süreler ms. "Fan-out" canlı yoldaki bütün teslimlerdir (koşu başına ~240M); "en yavaş alıcı" mesaj başına en yavaş canlı alıcının
dağılımıdır. Düğüm ve SQL işlemcisi, ayrı bir örnekleyicinin 5 sn'lik örneklerinin ortalaması / p95'idir (bir mantıksal çekirdeğin
yüzdesi; rampadan kapanışa bütün pencere); koşu başına özeti, koşudan önceki dakikanın makine yüküyle birlikte
`docs/m2-runs/item3/load-N.cpu.json`'dadır (mantıksal çekirdek biriminde).

| Koşu | Bağlantı (en az) | Fan-out p50 / p99 / p99,9 / en çok | En yavaş alıcı p99 | Ack p99 fan-out / sohbet | Sohbet teslim p99 | Hız fan-out / sohbet | Canlı dışı ilk geliş | Üreteç gecikme p99 / işlemci | Düğüm işlemci | SQL işlemci |
|---|---|---|---|---|---|---|---|---|---|---|
| load-1 | 15.000 | 2,15 / **21,89** / 536,1 / 1.699 | 24,53 | **18,14** / 17,22 | 18,58 | 200,00 / 500,00 | 7.992 (%0,0033; boşluk doldurma) | 0,83 / %30,2 / 12 | %518 / %568 | %62 / %69 |
| load-2 | 15.000 | 2,15 / 10,76 / 67,2 / 105,9 | 13,74 | 8,86 / 9,35 | 11,31 | 200,00 / 500,00 | 0 | 0,92 / %30,5 / 12 | %517 / %561 | %62 / %69 |
| load-3 | 15.000 | 2,15 / 11,86 / 67,1 / 106,2 | 15,05 | 9,88 / 9,67 | 11,98 | 200,00 / 500,00 | 0 | 0,80 / %31,6 / 12 | %527 / %563 | %64 / %69 |

Her koşuda: 0 `ResyncRequired`, 0 `RATE_LIMITED`, 0 gönderim hatası, zaman aşımı ve atlanmış gönderim (fan-out 240.000, sohbet 600.000
gönderimin hepsi ack aldı), 0 kimlik uyuşmazlığı, 0 tel çifti, 0 port tükenmesi (en çok 15.230–15.256 açık soket); düğüm dökümünde 0
kuyruk taşması, 0 atılan çerçeve, 0 `ResyncRequired`; `yanki-wsload` ve `yanki-cluster load` kararı **geçti**.

### Prova ve tanı koşuları (kayda sayılmaz)

| Koşu | Ne gösterdi |
|---|---|
| Prova 1 (15k, kararlı 5 dk, araç varsayılanları) | **Araç 15k'yı tutmadı.** 16 kaynak adresiyle `SO_REUSE_UNICASTPORT` portu yine sistemin geçici aralığından alıyor; bu makinede aralığın 16.384 portunun ~2.260'ı Hyper-V'nin dışlama bloklarında olduğundan bağlanmalar ~14.070 açık sokette `NoBufferSpaceAvailable` ile durdu (24.587 hata; laboratuvardaki madde 5 aynı tavanı gördü). Düzeltme: araç portu kendisi seçer (`--source-ports`, sistem ayarı değişmez; `docs/load-tools.md` "Portlar") |
| Prova 2 (aynı, port düzeltmesiyle) | 15.000/15.000 bağlantı, port hatası 0; ama üreteç geçersiz: zamanlayıcı gecikmesi p99 7,46 ms (> 5 ms) %37 işlemcide. Fan-out p99 36,3 ms, ack p99 28,7 ms |
| Tanı (aynı, üretece sunucu GC ortam değişkeniyle, kararlı 3 dk) | Gecikme p99 0,67 ms, ack p99 5,1 ms, fan-out p99 7,5 ms: provadaki gecikme ve gecikme sayılarının büyük kısmı üretecin iş istasyonu GC duraklamalarıydı. Düzeltme: `yanki-wsload` sunucu GC ile derlenir |

Üç kayıtlı koşudan geçersiz olan yoktur.

### Karar

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / geçersiz |
|---|---|---|---|
| 15k bağlantı, ≥ 20 dk kararlı durum, tohumlanmış veritabanı (50M mesaj) | **sağlandı** | her koşuda kararlı durumda en az 15.000 | 3 / 0 |
| Fan-out p99 < 150 ms | **sağlandı** | load-1: 21,89 ms (en yavaş alıcı p99 24,53 ms) | 3 / 0 |
| send→ack p99 < 30 ms | **sağlandı** | load-1: fan-out 18,14 ms, sohbet 17,22 ms | 3 / 0 |
| Geçerlilik koşulları (0 `ResyncRequired`, 0 kuyruk taşması, 0 `RATE_LIMITED`, hız ±%1, üreteç doymamış, canlı dışı ≤ %0,01) | **sağlandı** | load-1: canlı dışı ilk geliş %0,0033 | 3 / 0 |

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üreteç doymadı** (sunucu GC ile): gecikme p99 0,80–0,92 ms, işlemci ayrılan 12 mantıksal çekirdeğin %30–32'si. Doygunluk provada
  gerçekti ve ürünle ilgisizdi: iş istasyonu GC'siyle aynı trafikte gecikme p99 7,46 ms, ack p99 28,7 ms idi (yukarıda).
- **Düğüm ve SQL doymadı.** Düğüm 16 mantıksal çekirdeğin ortalama ~5,2'sini (p95 ~5,7) kullandı; SQL (LocalDB) 4 mantıksal
  çekirdeğin ortalama ~0,6'sını, en çok 1'ini. LocalDB'nin 4 çekirdek ve ~1,4 GB arabellek sınırı bu yükte bağlamadı: madde 3'ün SQL
  işi gönderim yazımı (700 satır/sn) ve rampanın `/sync`'leridir, yazım yolu tablonun boyutundan çok az etkilenir.
- **load-1'in uç değeri ve load-3'ün boşluk doldurması.** load-1'de kararlı pencerede bir kez ~1,7 sn'lik bir duraklama oldu: canlı
  teslimin en çoğu 1.699 ms, p99,9'u 536 ms, düğüm bir kez boşluk doldurdu (`server.gapFills` 1; 7.992 ilk geliş = 8 `seq` × 999 alıcı;
  doldurulanların gecikmesi ~1,7 sn). load-3'te de düğüm bir kez boşluk doldurdu (`server.gapFills` 1; 6.993 ilk geliş = 7 `seq` × 999
  alıcı), ama bu kararlı pencerenin dışına düştü (`steadyFirstArrivals.gapFill` 0; kararlı pencerede canlı teslimin en çoğu 106 ms).
  Yalnız load-2'de boşluk doldurma yoktur. Duraklamanın yeri (düğüm, SQL, makine) bu kayıtlardan belirlenemedi: düğüm logunda uyarı
  yok, SQL'in varsayılan izinde o aralıkta yalnız 7–13 ms'lik dosya büyümeleri var, 5 sn'lik işlemci örneklerinde sıçrama yok. p99
  ölçütü bunu taşır (21,9 ms); ama imza üç koşunun ikisinde vardır ve madde 4'te aynı ~1,7 sn'lik duraklama yeniden görülür (prova,
  chaos-5). **Açık ürün bulgusudur** (madde 4, "Düğüm duraklaması"); nedeni doğrulanmadı.
- **Yol.** Üreteç ve düğüm aynı makinede, geri döngü üzerinden `ws`'dir: ağ gecikmesi ve TLS maliyeti sayılarda yoktur (M7'nin sunucu
  donanımı istisnası, K2).

## Madde 4: kaos, üç düğüm, üçüncü küme (2026-11-30, `m2-step3` yapısı)

Dördüncü blok kararı 6'ya göre (`docs/m2-plan.md` §4, "Üçüncü adımın sonucu ve lider kararları") madde 4'ün satırlarını bu küme
kapatır; ikinci küme ve ilk küme aşağıda tarih olarak durur ve hiçbir satırı kapatmaz. Ölçüt, tanımlar ve sürücü ikinci kümeninkiyle
aynıdır (`docs/load-tools.md` "§1.3 madde 4" ve "`chaos`"; `yanki-cluster chaos`); karar yerleşik kurallarla verilir: üretecin
duruşu (ikinci blok kararları 2 ve 4), başlayamayan istemcinin nedene göre yargılanması (üçüncü blok kararı 2, dördüncü blok kararı 3)
ve `RATE_LIMITED`'in ürün koşulu olması (dördüncü blok kararı 4, `RateLimitRule`). Raporlar `docs/m2-runs/item4/set3-chaos-N.json`
(sürücü raporu), `set3-chaos-N.cpu.json` (işlemci örnekleyicisi), `set3-chaos-N.node.json` (koşunun düzgün duran her düğüm
başlatmasının dökümünden ölçüler ve çalışma zamanı bölümü), provalar `set3-rehearsal-1.json` ve `set3-rehearsal-2.json`.

### Provalar (kayda sayılmaz) ve araç düzeltmeleri

Aşağıdaki koşullar, yalnız kararlı durum 10 dk.

- **Prova 1** (`chaos20261130150446`, dalın `346a544` yapısı): sürücü, öldürmeler (3 sayılan, her birinde 5.000/5.000/5.000), yuvaya
  dönüşler (67,9–68,5 sn), kanaryalar, yolcular (geçti), kayıp denetimi (144,7M beklenen teslim; eksik, uyuşmazlık, hayalet, geç 0;
  denetim 15.030 / 15.030 istemci) ve karar taşındı; pencere dışı boşluk doldurma payı %0,0009, yeniden bağlanma en geç 4,29 sn, `/sync`
  en geç 10,78 sn. Ürünün davranışı, yalnız logda görülen: öldürme 1'in aralığında (n1 öldürüldü 15:08:35,47, dalga n2'ye) n2'de
  15:08:38,79–38,82'de 5 kuyruk taşması (olay 1100; her birinde bir bağlantının bir konuşması için 256, toplam 1.280 çerçeve atıldı
  ve konuşma resync'i istendi). n2'nin o başlatması öldürme 3'te öldürüldü, dökümü yoktur; raporun `queueOverflows`'u bu yüzden 0
  gösterir. Üreteç 391 kapsamlı resync aldı. Karar yine de **geçersiz**: tek neden "SQL connectivity not saved: SqlException". İki araç kusuru:
  (1) `sql-connectivity.txt` SQL'in hata günlüğünü `xp_readerrorlog` ile okuyordu; LocalDB bunu reddeder ("Failed to open loopback
  connection", "Error log location not found"; elle yeniden üretildi), dosya halka tamponu bölümünden sonra kesildi. Düzeltme
  (`6f56967`): hata günlüğü örneğin adlandırdığı dosyadan (`SERVERPROPERTY('ErrorLogFileName')`) okunur. (2) Kaydedilemeyen bu dosya
  sürücünün notlarına yazılıyordu ve her not geçersizlik nedenidir; oysa dosya en iyi çabadır ve karar onu okumaz
  (`docs/load-tools.md`). Düzeltme (`3d14d27`): böyle bir adım raporda `remarks`'a yazılır, yargılanmaz. Bu ikincisi bir kusur
  düzeltmesinden çoktur, bir geçerlilik kuralını değiştirir; lider onayladı ("Liderin kararları" 2, aşağıda). İkisi de yalnız araçtadır;
  `server/src`'ye dokunulmadı.
- **Prova 2** (`chaos20261130152058`, dalın `3d14d27` yapısı): iki düzeltme bir kez gösterildi (`sql-connectivity.txt` iki bölümüyle
  yazıldı, `remarks` boş). Karar **geçti**: pencere dışı boşluk doldurma payı %0,0043, yeniden bağlanma en geç 4,05 sn, `/sync` en geç
  10,76 sn, kayıp denetimi 144,8M beklenen teslimde 0 / 0 / 0 / 0 (15.030 / 15.030 istemci), yolcular geçti. Düzeltmelerden önce
  kayıtlı koşu yapılmadı; yeniden yargılanacak karar yoktur.

### Koşullar

İkinci kümenin koşulları aynen tekrarlandı (aşağıda, "Madde 4: kaos, üç düğüm, ikinci küme", Koşullar); koşullar ilk kayıtlı koşudan
önce yazıldı ve küme boyunca değişmedi. Bu kümenin sayıları:

| Kalem | Değer |
|---|---|
| Yapı | Ürün kodu yerel etiket `m2-step3` (`3b05739`; `server/src` aynı): Bulgu 3'ün düzeltmesi, `Pool Blocking Period=NeverBlock` varsayılanı, olay 1091 ve 1092, yavaş ack listesi, `sql-connectivity.txt`. Release, dalın ucu `3d14d27` ile derlendi (`m2-step3`'ten fark: `RateLimitRule` `5d33f18` ve yukarıdaki iki araç düzeltmesi, ayrıca belgeler); `chat-probe` aynı ağaçtan derlendi |
| Makine | Madde 3'ün makinesi; paylaşılan laboratuvarın VM'leri açık (7 VM işçi süreci), boş bellek ~32,6 GB; güç planı koşular sırasında denetlenmedi (bu adımda sistem ayarına dokunulmadı; ilk kümede "Yüksek performans", koşulardan sonra düzeltme turunda okunan da "Yüksek performans") |
| Makinenin başka yükü | Her koşudan önce bir dakikalık toplam işlemci ortalama %3,4 / %3,8 / %3,9, en çok %9,8 / %8,7 / %13,9 (bizden süreç yok; en çok işlemci alanlar masaüstü yardımcı süreçleri). Koşu boyunca toplam işlemci (5 sn'lik örnekler) ortalama %35,8 / %35,8 / %35,5, en çok %52,0 / %53,8 / %54,4 |
| Düğümler | Üç `yanki.exe`, `Production`, `api`, mesh açık (mTLS, parmak izi sabitleme), `ws`, `DrainSeconds=0`, ölçü aleti dökümü açık |
| Maskeler | Aracın varsayılanı, her koşuda: üreteç fiziksel 0–3 (`0xFF`), SQL 4–7 (`0xFF00`), düğümler 8–10 / 11–13 / 14–15 (`0x3F0000` / `0xFC00000` / `0xF0000000`); kanaryalar ve yolcular üretecin maskesinde |
| SQL | SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI, `SIMPLE`, `AUTO_UPDATE_STATISTICS_ASYNC` açık; `max server memory` değiştirilmedi (raporların `maxServerMemoryMb` 2.147.483.647, varsayılan; sınırı sürüm koyar, ~1,4 GB arabellek havuzu) |
| Veri | Yeni tohum, ikinci kümenin parametreleriyle (`yanki-seed`, tohum 1; 10,9 dk): 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, **50.000.000 mesaj**; `messages` 12.977 MB kullanılan (`PK_messages` derinlik 4, %84,4 dolu, %31,3 parçalanma). Her prova ve koşu ~0,5–0,94M mesaj ekler |
| İstemciler | `yanki-wsload` (sunucu GC): 15.000 üreteç istemcisi (ilk uç `sıra mod 3`), 30 kanarya (ayrı süreç, 2 msg/s sohbet), 16 kaynak adresi, açık port seçimi (üreteç `20000-44999`, kanaryalar `45000-46999`); `chat-probe` yolcu kipi, 20 gerçek `@yanki/core` istemcisi (10 çift, çift başına 1 msg/s) |
| Trafik | Madde 3'ünki: `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s; ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn |
| Öldürmeler | `--kills 3`, `--min-gap 10s`, `--restart-delay 0`, `--recover-timeout 120s`, `--rehome-spread 60s` (aracın varsayılanları); tohum koşu başına rastgele (raporda) |
| Komut | `yanki-cluster chaos --users 15000 --fanout-channel load-1k-0 --probe <chat-probe.mjs>`; kayıp denetimi sürücünün içinde (`--deadline-seconds 10`, her öldürme ve yuvaya dönüş) |
| Önbellek | Koşular arasında soğutma yapılmadı, ama veritabanı koşular arasında kapandı: SQL'in hata günlüğü her koşuda sürücünün başladığı saniyede "Starting up database" yazar (`sql-connectivity.txt`; pencerede örneğin kendi açılış satırları yoktur, yani örnek açıktı, veritabanı kapalıydı). Koşudan önceki ve sonraki SQL okumalarının hepsinde veritabanının dosya sayaçları açılıştan beri 105–107 okuma gösterir ve plan önbelleğinde koşunun hiçbir ifadesi yoktur (ham dosyalar, commit'lenmedi). Yani her koşu veritabanının planları boş başlar; arabellek sayfaları da kapanışla düşer (arabellek ayrıca okunmadı). Neden olarak `AUTO_CLOSE` (Express'in varsayılanı) düşünülür, denetlenmedi. İkinci kümede bu kayıt yoktu (`sql-connectivity.txt` yoktu); orada da böyle olup olmadığı gösterilmedi. Fiziksel okuma: koşunun önceki ve sonraki okuması arasında `PAGEIOLATCH_SH` 793.032 / 799.968 / 807.859 bekleme (106,1 / 100,9 / 101,7 sn; ham dosyalar). Rampanın sayıları (ilk `/sync` en çok 349,8 / 317,2 / 333,2 ms) bu soğuk başlangıçta alınmıştır; öldürmeler ısınmadan sonradır. chaos-1 tohumlamadan ve iki provadan sonraki ilk kayıtlı koşudur |
| Ek kayıt (ürün ayarı değil) | İkinci kümeninki: 5 sn'lik süreç başına işlemci örnekleyicisi; saniyede bir SQL oturumlarının istemci süreci başına sayısı (ayrı, havuzsuz tek bağlantı, tek DMV sorgusu); sürücüden önce (bir dakikalık makine yükü ölçümünden önce) ve sonra SQL'in bekleme, dosya ve istatistik DMV'leri (~0,1 sn); her koşudan sonra bütün düğüm dökümleri ve logları. İz, örnekleyici ya da kışkırtma yok. Sürücü `sql-connectivity.txt`'yi ve yavaş ack listesini kendisi yazar |

### Sonuçlar

Üç kayıtlı denemenin üçü de aracın kurallarıyla geçerlidir ve **geçti** (geçersiz 0, başarısız 0): her koşuda 3 sayılan öldürme,
dağılım her öldürmede 5.000/5.000/5.000, yerleşim şartı her öldürmede sağlandı, üretecin aralık dışında duruşu yok, port tükenmesi,
kırpılmış doldurma, yuvaya dönüş istisnası ve `remarks` 0, hız hedefin %1'i içinde (fan-out 199,99–200,00, sohbet 499,96–499,97 msg/s,
`ackedPlusSkippedPerSecond`), yolcular geçti. Küme üç denemede kapandı; ek deneme yapılmadı.

| Koşu | Tohum | Karar | Öldürülen düğümler | Pencere dışı boşluk doldurma payı (ilk geliş; yakalama, HTTP) | Kayıp denetimi (beklenen teslim; eksik, uyuşmazlık, hayalet, geç; kapsam) | Üreteç kararlı durum en büyük gecikmesi / p99 (raporlanır) |
|---|---|---|---|---|---|---|
| chaos-1 (`chaos20261130153536`) | 663290463 | geçti | n1, n2, n1 | %0,0003 (654 / 228,0M; 0, 0) | 265.737.981; 0, 0, 0, 0; 15.030 / 15.030 | 235,0 ms (öldürme 1) / 6,31 ms |
| chaos-2 (`chaos20261130160000`) | 754998083 | geçti | n1, n2, n1 | **%0,0016** (3.671 / 227,9M; 0, 0) | 265.809.947; 0, 0, 0, 0; 15.030 / 15.030 | 260,9 ms (öldürme 1) / 7,89 ms |
| chaos-3 (`chaos20261130162423`) | 580828280 | geçti | n2, n2, n1 | %0,0012 (2.641 / 227,9M; 0, 0) | 265.782.093; 0, 0, 0, 0; 15.030 / 15.030 | 561,0 ms (öldürme 2) / 10,50 ms |

Öldürme başına (süreler `t_kill`'den saniye; "yeniden bağlanma" `Welcome` + `ReplayComplete`; üreteç / kanarya; dalgayı alan düğüm
öldürülenin sıradaki ucudur; "gönderim zaman aşımı / tel çifti" aralık içinde, ölçüt değil):

| Koşu, öldürme (öldürülen → dalgayı alan) | `Welcome` en geç | Yeniden bağlanma en geç (üreteç p99) | `/sync` en geç | Geri çevrilen `Hello` | Başarısız kurtarma `/sync`'i | `RATE_LIMITED` aralıkta | `t_recovered` | Sıcak gönderen / yolcu öldürülende | Gönderim zaman aşımı / tel çifti |
|---|---|---|---|---|---|---|---|---|---|
| chaos-1, 1 (n1 → n2) | 2,52 / 2,52 | **4,15** (4,11) / 3,90 | 10,52 / 9,49 | 0 | 0 | 0 | 11,32 | 14 / 7 | 11 / 35 |
| chaos-1, 2 (n2 → n0) | 2,59 / 2,49 | 2,63 (2,58) / 2,55 | 10,49 / 7,50 | 0 | 0 | 0 | 11,53 | 18 / 12 | 13 / 0 |
| chaos-1, 3 (n1 → n2) | 2,89 / 2,42 | 3,35 (3,33) / 2,97 | **10,86** / 9,28 | 0 | 0 | 0 | 11,26 | 14 / 1 | 18 / 135 |
| chaos-2, 1 (n1 → n2) | 2,80 / 2,46 | 3,97 (3,92) / 3,82 | 10,74 / 7,96 | 0 | 0 | 0 | 11,39 | 14 / 7 | 7 / 80 |
| chaos-2, 2 (n2 → n0) | 2,72 / 2,03 | 2,75 (2,72) / 2,04 | 10,70 / 6,95 | 0 | 0 | 0 | 11,49 | 18 / 13 | 13 / 1 |
| chaos-2, 3 (n1 → n2) | 2,56 / 1,71 | 3,17 (3,12) / 2,57 | 10,56 / 8,17 | 0 | 0 | 0 | 11,37 | 14 / 1 | 18 / 62 |
| chaos-3, 1 (n2 → n0) | 2,64 / 2,61 | 2,64 (2,61) / 2,62 | 10,52 / 9,34 | 0 | 0 | 0 | 11,29 | 17 / 6 | 13 / 3 |
| chaos-3, 2 (n2 → n0) | 2,69 / 1,97 | 2,70 (2,59) / 2,01 | 10,52 / 8,48 | 0 | 0 | 0 | 11,57 | 17 / 0 | 23 / 0 |
| chaos-3, 3 (n1 → n2) | 2,63 / 2,23 | 3,02 (2,91) / 2,65 | 10,61 / 9,54 | 0 | 0 | 0 | 11,27 | 16 / 8 | 14 / 95 |

Her öldürmede 5.000 üreteç ve 10 kanarya istemcisi etkilendi (kanaryaların üçte biri öldürülende), eksik `Welcome`, `ReplayComplete`
ve `/sync` 0 (`ReplayComplete` her öldürmede 5.000 istemcinin 5.000'inde ölçüldü), 10 sn kuralına göre geç teslim 0, aralık içi
gönderim hatası 0. "Geri çevrilen `Hello`" ikinci kümedeki gibi olay dosyasından çıkarılır (etkilenen istemcinin sonraki `Welcome`'ının
sıradaki uçtan başka bir uçta olması); hiçbir istemcide yoktur. Yuvaya dönüşler (9): her birinde 5.000 istemci, süre 67,8–68,5 sn,
geri gelmeyen 0, yeniden bağlanma en geç 0,19 sn, `/sync` en geç 8,04 sn, eksik `ReplayComplete` ve `/sync` 0, aralıkta
`RATE_LIMITED` ve başarısız `/sync` 0; tel çifti yuvaya dönüş başına 15–54 (koşu başına 93 / 75 / 75; öldürmelerinkiyle toplam
263 / 218 / 173, raporların `serverDuplicates`'ı; aralık dışında 0).

**Başlayamayan istemci, `RATE_LIMITED`, kayıp denetiminin kapsamı** (her koşuda aynı; raporun `generator.connections`, `errors`,
`outsideIntervals`, `generatorChecks`, `passengers.rateLimited` ve `lossAuditCoverage`'ı):

- Karşılanan ve ilk `/sync`'ini okuyan istemci: üreteç 15.000 / 15.000, kanaryalar 30 / 30. Geri çevrilen ya da yanıtsız `Hello`
  (`helloFailures`, `neverWelcomedBy`) 0; hata alan ya da yanıtsız ilk `/sync` (`errors.initialSync:*`) 0; nedeni geçersizlik olan
  başlayamama (bağlanamama, kapanan soket, `UNAUTHENTICATED`) 0. İlk `/sync` en çok 349,8 / 317,2 / 333,2 ms (üreteç).
- `RATE_LIMITED`: her öldürme ve yuvaya dönüş aralığında 0; aralık dışında WS 0, yerleştirilemeyen WS yanıtı 0, HTTP 429 0, yolcuların 0.
- Aralık dışında gönderim hatası, zaman aşımı, kurtarma `/sync` hatası (yuvaya dönenlerinki dahil), tel çifti ve kendiliğinden kopma
  (`strayDrops`) 0.
- Kayıp denetimi her koşuda 15.030 istemcinin hepsini kapsar (`lossAuditCoverage.complete` true, `lossLineMet` ve `deadlineLineMet`
  true). 10 sn kuralından muaf ilk geliş (resume kümesi dışı) 1 / 0 / 0, en geç 0,11 sn.

**Üçüncü adımın düzeltmeleri kayıtlı koşullarda** (yavaş ack = 100 ms ve üstü, `streams.<akış>.slowAcks`, amaçlanan ana göre bir aralığa
yerleştirildi; olay sayıları üç düğüm logunun koşu penceresinden, bütün başlatmalar):

| Koşu | Yavaş ack fan-out / sohbet / kanarya (öldürme aralığında; ısınmada ve aralık dışında) | En uzun ack (öldürme aralığı) | En uzun ack aralık dışında | Olay 1092 (n0 / n1 / n2) | Olay 1091 (n0 / n1 / n2) | `sql-connectivity.txt` | Boşluk doldurma (düğüm dökümleri, son başlatmalar) |
|---|---|---|---|---|---|---|---|
| chaos-1 | 436 / 1.057 / 1 (hepsi; 0) | 332,9 ms (öldürme 3) | < 100 ms | 0 / 0 / 2 (öldürme 3'ün aralığı) | 0 / 0 / 0 | halka tamponunda kayıt yok; hata günlüğünde yalnız veritabanının açılış satırları | 60 / 0 / 3 |
| chaos-2 | 411 / 1.006 / 3 (hepsi; 0) | 281,5 ms (öldürme 1) | < 100 ms | 0 / 0 / 0 | 0 / 0 / 0 | aynı | 67 / 0 / 5 |
| chaos-3 | 233 / 641 / 0 (hepsi; 0) | 563,4 ms (öldürme 2) | < 100 ms | 0 / 0 / 0 | 0 / 0 / 0 | aynı | 23 / 0 / 1 |

- **Kararlı durumda öldürme aralıkları dışında 100 ms'yi aşan ack yoktur**; ısınmada da yoktur. Bütün yavaş ack'ler öldürme
  aralıklarındadır (dalga, oynatma ve öldürülen düğüme gönderilenler); yuvaya dönüş aralıklarında 0. Koşu boyunca ack p99 fan-out /
  sohbet 18,6 / 20,5, 18,5 / 20,8, 19,6 / 21,6 ms (dalgalar dahil; madde 4'ün satırı değildir). İkinci kümede ack p99,9 230–1.031 ms,
  en çok 0,72–1,52 sn idi; bu kümede p99,9 99–137 ms, en çok 0,28–0,56 sn.
- **Olay 1092** kümede iki satırdır, ikisi de chaos-1'de n2'de, öldürme 3'ün dalgasında (n1'in 5.000 istemcisi n2'ye geliyor;
  öldürme 15:52:05,317, satırlar 15:52:05,919 ve 15:52:07,848'de başlayan gönderimler): 207,9 ms (bağlantı beklemesi 82,9 ms, parti
  124,9 ms, oturumun beklemeleri `PAGEIOLATCH_SH` 2 ms) ve 161,7 ms (bağlantı 30,7 ms, parti 131,0 ms, bekleme yok; aradaki 15 satır
  bastırıldı, en yavaşı 236,4 ms). Aralık dışında 1092 yoktur.
- **Olay 1091 ve `sql-connectivity.txt`.** Hiçbir koşuda 503, `UNAVAILABLE` ya da oynatma okuması hatası olmadı (1091 0); SQL'in
  bağlantı halka tamponunda koşu başından beri kayıt yoktur, hata günlüğünde yalnız sürücünün başladığı saniyede veritabanının açılış
  satırları (`Starting up database`, paralel yineleme başladı/bitti) vardır, hata yoktur.
- **Canlı yol dışı.** Pencere dışında yakalama ve HTTP doldurma 0; boşluk doldurma payı %0,0003 / %0,0016 / %0,0012 (sınır %0,01). Yuvaya
  dönüş aralıklarında taşınmayan istemcilerin boşluk doldurması 0 / 1.991 / 0 ilk geliştir (paydaki sayıya dahil). İkinci kümede
  %0,0050 / %0,0109 / %0,0033 idi.

Düğümlerin kendi ölçüleri. Döküm düğüm düzgün dururken yazılır; öldürülen bir başlatmanın dökümü yoktur. Her koşuda üç döküm vardır
(öldürülmeyen düğümün tek başlatması ve öldürülen iki düğümün son başlatmaları; `set3-chaos-N.node.json`); loglar bütün başlatmaları
taşır.

| Koşu | Oturum araması en uzun (düğüm; arama sayısı) | Arama zaman aşımı | Bağlantı beklemesi en çok | SQL oturumu, en çok artan süreç (öldürme 1 / 2 / 3) | Duruş algılayıcı (dökümler; loglar) | En uzun GC duraklaması (dökümler) | Kuyruk taşması / `ResyncRequired` (dökümler; log olayı 1100) |
|---|---|---|---|---|---|---|---|
| chaos-1 | 273,0 ms (n2, öldürme 2'den sonraki başlatma; 10.020) | 0 | 223,5 ms (n2) | 66 → 228 (+162) / 37 → 84 (+47) / 37 → 153 (+116) | 0 ms; n2'de 104 ms (`thread_pool`, öldürme 1'in aralığı) | 95,5 ms | 0 / 0; 0 |
| chaos-2 | 173,3 ms (n2, öldürme 2'den sonraki başlatma; 10.021) | 0 | 78,5 ms | 65 → 188 (+123) / 36 → 78 (+42) / 30 → 152 (+122) | 0 ms; yok | 82,7 ms | 0 / 5 (`replay_buffer`, n2'nin öldürme 2'den sonraki başlatması); 0 |
| chaos-3 | 150,5 ms (n2, öldürme 2'den sonraki başlatma; 10.026) | 0 | 68,8 ms | 67 → 102 (+35) / 0 → 2 (+2) / 34 → 137 (+103) | 0 ms; yok | 85,0 ms | 0 / 0; 0 |

Tablonun döküm sütunları yalnız düzgün duran başlatmaları kapsar; her koşuda öldürülen üç başlatmanın dökümü yoktur. Bu başlatmalar
için kuyruk taşması yalnız logdan (olay 1100; üç koşuda bütün başlatmalarda 0) görünür; `ResyncRequired`'ın öteki nedenleri
(`replay_buffer`, `replay_budget`, `resume_limit` vb.) loga yazılmaz, onların resync'leri hiçbir dosyada görünmez. Sütundaki "0 / 0"
bu yüzden "koşuda resync yok" demek değildir.

Düğümlerin GC'si sunucu GC'si; döküm başına toplam duraklama 1,97–6,02 sn, en uzunu 67,8–95,5 ms, 100 ms'yi aşan yok.

- **`ResyncRequired`, üretecin saydığı:** 365 / 344 / 0 konuşma kapsamlı resync (tam 0; kanaryalar 0; provalarda 391 ve 250).
  Üreteç resync'in anını kaydetmez ve nedenlerin çoğu sayılmaz; yine de dosyalar bunları büyük ölçüde yerleştirir (inceleme turundan
  sonra liderin isteğiyle yapılan okuma: ürün kodundaki bütün gönderim yolları, öldürülen başlatmalarınkiler dahil bütün düğüm
  logları, olay dosyaları):
  - *Yalnız yeniden bağlanırken doğan nedenler* (oynatma planının sınırı, kapı tamponu, terk, oynatma bütçesi) `since` taşıyan bir
    `Hello` ister. Olay dosyalarına göre her yeniden bağlanmanın `Welcome`'u bir öldürme ya da yuvaya dönüş aralığındadır (koşu başına
    30.060); aralık dışında bağlanma ve kopma 0'dır. Bu nedenler aralık dışında doğamaz.
  - *Her an doğabilen nedenlerden* kuyruk taşması (olay 1100), boşluk doldurma hatası (1101) ve üye listesi hatası (1102) loga
    yazılır: bütün başlatmalarda tek satırlar prova 1'in öldürme 1'indeki 5 taşmadır. Bin `seq`'i aşan boşluk (düğüm doldurmaktan
    vazgeçer ve konuşmanın yerel üyelerine resync yollar) loga yalnız Debug düzeyinde yazılır (olay 1106) ve dosyalarda yoktur;
    sayacı var olan dökümlerde 0'dır, öldürülen başlatmalarda bilinmez. **Bu neden doğrudan gösterilemez.**
  - *Nedenden bağımsız iz:* resync alan istemci 1 sn içinde bir `/sync` yapar ve düğüm logu her isteği yazar. Aralıkların içindeki
    `/sync` sayısı yeniden bağlanmalarınkinden (30.060) 391 / 369 / 16 fazladır (provalarda 417 / 270); resync sayısını aşan 26 / 25 /
    16 (provalarda 26 / 20) yolcuların istekleridir. Fazlalık, öldürme başına, dalgayı alan düğümdedir (chaos-1: +249 / +11 / +122;
    chaos-2: +243 / +12 / +109; chaos-3: +5 / 0 / +6); yuvaya dönüş aralıklarında 0–6'dır. Aralıkların dışında, trafik başladıktan
    sonra 20 / 24 / 26 `/sync` satırı vardır (provalarda 2 ve 7).
  Gösterilen: aralık dışına düşmüş olabilecek resync en çok 20 (chaos-1) ve 24'tür (chaos-2). Çıkarım: 0'dır; resync'in hiç olmadığı
  chaos-3'te de aralık dışında 26 `/sync` vardır ve hepsi aynı biçimdedir (yeni bir HTTP bağlantısından gelen tekil istek; üreteç
  bağlantılarını havuzda tutar), yani yolcuların trafiğidir. Öteki dolaylı kanıt aynı yöndedir: aralıklar dışında HTTP doldurma ve
  yakalama her koşuda 0, kurtarma `/sync` hatası 0. Resync'lerin çoğu büyük olasılıkla oynatma planının sınırındandır (çıkarım):
  yalnız bazı istemcilerin 3 sn'den geç bağlandığı öldürmelerde görülür (200 msg/s'de 2,5 sn, 500 çerçevelik oynatma sınırıdır); üç
  öldürmesinde de herkesin 3,0 sn içinde bağlandığı chaos-3'te 0'dır. Dökümdeki "resync 0" resync olmadığını göstermez: oynatma
  planı sınırından, terkten ve gelen çerçeve yolundan doğan resync'ler sayılmaz ve loga yazılmaz (chaos-1'de öldürme 3'ün dalgasını
  alan başlatmanın dökümü 0 gösterir, o aralıkta +122 istek vardır). Kararda yargılanmadı; gerekçesi ve sonraki kümelerin kuralı
  "Liderin kararları" 1'dedir (aşağıda).
- **Mesh çerçevesi atılması:** `meshFramesDropped` 0 / 1 / 0: chaos-2'de n2'nin öldürme 2'den sonraki başlatmasında 1 (tür
  `message_appended`; peer kuyruğunun geri basıncıyla atılan çerçeve). Döküm zaman taşımadığı için zamana yerleştirilmedi. İkinci
  kümenin üç koşusunda ve provasında 0'dı. Aynı başlatmanın dökümü 5 boşluk doldurma ve 5 `replay_buffer` resync'i de gösterir;
  aralarında bağ olup olmadığı gösterilmedi.

Dalgayı alan sürecin oynatma süresi (dökümler) en çok 1.033 / 1.255 / 905 ms (n2, öldürme 2'den sonraki başlatma), `Hello` sınırında bekleme en çok 560 / 637 / 473 ms.

### Karar

Önce ölçümün kendi koşulları (sayılan öldürme, yerleşim, port tükenmesi, üretecin aralık dışı duruşu, hız, kırpılma, yolcular) yargılandı:
üç koşuda da sağlandı. Ürün koşulları (pencere dışı canlılık, aralık dışı `RATE_LIMITED` ve HTTP 429, geri çevrilen ya da yanıtsız
`Hello` ve ilk `/sync`, büyüklüğü olmayan sayımlar) her koşuda sağlandı. Küme üç denemede kapandı: 3 geçerli, 0 başarısız, 0 geçersiz;
kayıp denetimi üç koşuda da bütün istemcileri kapsar. Üretecin aldığı `ResyncRequired` (365 / 344 / 0) bu kararda yargılanmaz:
§1.3 madde 4 pencere dışını teslim yoluyla yargılar ve araç kaosta `ResyncRequired`'ı yargılamaz ("Liderin kararları" 1, aşağıda).
Dosyalar bunları aralıkların içine yerleştirir; doğrudan gösterilemeyen tek neden için üst sınır 20 / 24'tür (yukarıda).

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / başarısız / geçersiz |
|---|---|---|---|
| Üç düğüm, 15k bağlantı üçe dağılmış, madde 3'ün trafiği, ≥ 3 sayılan öldürme, kanarya ve sıcak gönderen yerleşimi | **sağlandı** | her koşuda 3 sayılan öldürme, dağılım 5.000/5.000/5.000, 10/30 kanarya ve 14–18 sıcak gönderen öldürülende | 3 / 0 / 0 |
| Her öldürmede yeniden bağlanma (`Welcome` + oynatma) ≤ 5 sn | **sağlandı** | chaos-1 öldürme 1: 4,15 sn (üreteç; kanaryalarda en çok 3,90 sn); geri çevrilen ya da yanıtsız `Hello` 0 | 3 / 0 / 0 |
| `/sync` uzlaşması ≤ 15 sn | **sağlandı** | chaos-1 öldürme 3: 10,86 sn; başarısız kurtarma `/sync`'i 0; hata alan ya da yanıtsız ilk `/sync` 0 | 3 / 0 / 0 |
| 10 sn teslim (hayatta kalanlar ve resume kümesi) | **sağlandı** | dokuz öldürmede 0 geç teslim; denetim her koşuda 15.030 / 15.030 istemci | 3 / 0 / 0; denetimi tam 3 |
| Kayıp ölçütü (eksik, uyuşmazlık, hayalet, çift 0) | **sağlandı** | her koşuda 0 eksik, 0 kimlik uyuşmazlığı, 0 hayalet (265,7–265,8M beklenen teslim, 15.030 / 15.030 istemci); ölçütün "çift"i (alıcıda aynı `seq`'te ikinci `id`) uyuşmazlıkta sayılır, 0. Tel çiftleri (sunucunun aynı `seq`'i iki kez yollaması; ölçüt değil, aralık dışında 0 olmalı) 263 / 218 / 173, hepsi öldürme ve yuvaya dönüş aralıklarında, aralık dışında 0 | 3 / 0 / 0; denetimi tam 3 |
| Pencere dışı canlılık (yakalama 0, HTTP 0, boşluk doldurma ≤ %0,01) | **sağlandı** | chaos-2: boşluk doldurma payı %0,0016 (3.671 / 227,9M ilk geliş); yakalama ve HTTP her koşuda 0 | 3 / 0 / 0 |

### İnceleme turundan çıkan noktalar: liderin kararları (2026-11-30)

1. **`ResyncRequired` kaosta bu kümede raporlanır, yargılanmaz; sonraki kümelerde yargılanır.** §1.3 madde 4 öldürme pencerelerinin
   dışını teslim yoluyla tanımlar (yakalama 0, HTTP doldurma 0, boşluk doldurma ≤ %0,01); o satır ölçüldü ve sağlandı. Aralıkların
   içinde konuşma kapsamlı resync tasarlanmış kurtarma yoludur (oynatma sınırını aşan konuşma HTTP ile doldurulur). Yerleştirilemeyen
   `RATE_LIMITED`'den farkı: orada çerçevenin kendisi ürün koşuludur ve yerini gösterecek başka ölçü yoktur; burada resync'in aralık
   dışındaki sonucu (HTTP doldurma) ölçütün kendi satırıdır ve 0'dır, ayrıca dosyalar resync'leri aralıklara yerleştirir (yukarıda:
   doğrudan gösterilemeyen tek neden için üst sınır 20 / 24, çıkarım 0). Üç koşunun kararı değişmez. **Kural (sonraki kayıtlı kaos
   kümeleri):** öldürme ve yuvaya dönüş aralıklarının dışındaki her `ResyncRequired` geçerli koşuyu başarısız yapar (madde 3'teki
   0 `ResyncRequired` koşulunun kaostaki karşılığı). Gereken alet M3'te yapılır (`docs/m3-plan.md`, P14): üreteç her resync'in anını
   olay dosyasına yazar; düğüm her resync gönderimini nedeniyle sayar ve bin `seq`'i aşan boşluğu loga yazar. M2 için yeni koşu
   yapılmaz.
2. **SQL bağlantı kaydı en iyi çabadır; yazılamaması koşuyu geçersiz yapmaz** (`3d14d27`'nin kuralı onaylandı). Karar bu dosyayı
   okumaz. Yazılamadı diye koşuyu geçersiz saymak, başarısız bir koşunun tekrarlanıp kusurun gizlenmesine yol açabilirdi (üçüncü blok
   kararı 1'in gerekçesi). Bir açılış hatasını düğümün olay 1091'i adlandırır; bu dosya sunucu tarafındaki ikinci tanıktır. Kayıtlı
   bir kümede dosyası yazılamayan koşu kayıtta adıyla belirtilir (dördüncü blok kararı 6'nın "her koşu için yazılır" sözü kaydı
   yazanın görevidir, geçerlilik koşulu değildir).
3. **Önbellek koşulu.** Kümenin LocalDB veritabanı koşular arasında kapanıyor (büyük olasılıkla Express'in `AUTO_CLOSE`
   varsayılanı): her koşu boş plan önbelleğiyle ve atılmış sayfalarla başladı. Ölçüt satırlarını etkilemez (kararlı pencere rampadan
   ve 2 dk'lık ısınmadan sonradır) ve koşulu kolaylaştırmaz, zorlaştırır. Sonraki kümelerde küme aracı veritabanını `AUTO_CLOSE OFF`
   ile kurar ve kayıt önbellek durumunu dosyadan yazar (P14).

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üretecin duruşu yok.** Kararlı durumda aralıklar dışında 1 sn'ye ulaşan saniye yok (`stopsOutsideIntervals` boş); en büyük
  gecikmeler öldürme aralıklarındadır (235 / 261 / 561 ms) ve hiçbir sınır aşılmadığı için (c) uygulanmadı. Doygunluk raporlanır,
  yargılanmaz: gecikme p99 6,31 / 7,89 / 10,50 ms (> 5 ms), işlemci ayrılan 8 mantıksal işlemcinin %43,7–44,8'i (ortalama ~3,4, en çok
  5,06 mantıksal; `set3-chaos-N.cpu.json`). Kanaryalarda en büyük gecikme 14,6 ms.
- **SQL ve düğümler doymadı.** SQL 4 mantıksal işlemcinin ortalama 0,40–0,41'ini kullandı (ikinci kümede 0,71–0,93), öldürmeden sonraki
  30 sn'de en çok 1,84–2,73; düğümler ortalama ~2 mantıksal işlemci (en çok 2,3–4,9).
- **Kalan uçlar dalgadadır.** Yeniden bağlanmanın ve ack'in en büyükleri öldürme aralıklarındadır; 4 sn'yi aşan tek dalga 2 çekirdekli
  n2'nin aldığı bir dalgadır (4,15 sn; n2'nin öteki dalgaları 3,02–3,97 sn, 3 çekirdekli n0'ın aldığı dalgalar 2,63–2,75 sn). n2'nin dalgayı aldığı başlatmalarda
  oynatma süresi en çok 0,9–1,3 sn, `Hello` sınırında bekleme en çok 0,47–0,64 sn (dökümler).
- **Yol ve donanım.** Üç düğüm, SQL, üreteç, kanaryalar ve yolcular tek makinede, geri döngü üzerinden `ws`'dir; düğümlerin 3/3/2
  çekirdeği sunucu donanımı değildir (M7 istisnası, K2).

### M7'ye taşınan gözlemler (dördüncü blok kararı 7; yalnız sayı)

- GC duraklamaları (dökümlerin çalışma zamanı bölümü): en uzunu 95,5 / 82,7 / 85,0 ms, 100 ms'yi aşan yok; döküm başına toplam 1,97–6,02 sn.
- Dalga başına havuz büyümesi (en çok artan sürecin SQL oturumları, öldürmeden sonraki 12 sn): +162 / +47 / +116, +123 / +42 / +122, +35 / +2 / +103.
- Düğüm başına en uzun dalga: 2 çekirdekli n2 4,15 sn (chaos-1 öldürme 1; n2'nin beş dalgası 3,02–4,15 sn); n0 2,75 sn (chaos-2
  öldürme 2; dört dalga 2,63–2,75 sn); n1 dalga almadı (n0 hiç öldürülmedi).
- En uzun üye listesi yüklemesi: dökümlerde 224,0 ms (chaos-1, n2), 116,2 ms (chaos-2), 99,0 ms (chaos-3); loglarda 250 ms'yi aşan
  yükleme (olay 1108) bütün başlatmalarda 0. İkinci kümede en çok 1.094 ms idi.

## Madde 4: kaos, üç düğüm, ikinci küme (2026-11-30, `m2-step3`'ten önceki yapı)

Bu küme Bulgu 3'ün ve Bulgu 4'ün düzeltmelerinden (`m2-step3`) önceki yapıyla koştu; dördüncü blok kararı 6'ya göre hiçbir satırı
kapatmaz, tarih olarak durur (üçüncü küme yukarıda). Koştuğu sırada ikinci blok kararı 5'e göre satırları kapatan kümeydi; ilk kümenin
beş koşusu ve provası aşağıda tarih olarak durur ("Madde 4, ilk küme, önceki yapı"). Aşağıdaki "Karar" o günün okumasıdır.
Ölçüt, tanımlar ve sürücü ilk kümeninkiyle aynıdır (`docs/load-tools.md` "§1.3 madde 4" ve "`chaos`"; `yanki-cluster chaos`); karar
yerleşik kurallarla verilir: üretecin duruşu (karar 2 ve 4) ve aralık içindeki `RATE_LIMITED`'in sayılıp yargılanmaması (ikinci
blok kararı 3). Raporlar `docs/m2-runs/item4/set2-chaos-N.json` ve `set2-chaos-N.cpu.json`, prova `set2-rehearsal.json`.

### Prova (kayda sayılmaz)

`chaos20261130070209`: aşağıdaki koşullar, yalnız kararlı durum 10 dk. Sürücü, öldürmeler (3 sayılan, dağılım her öldürmede
5.000/5.000/5.000), yuvaya dönüşler (67,9–68,5 sn), kanaryalar, yolcular (20 istemci, yakınsadı, denetim geçti), kayıp denetimi
(144,7M beklenen teslim, 0 eksik) ve karar bu yapıda taşındı; araç kusuru görülmedi, ikinci prova gerekmedi. Karar **başarısız**:
pencere dışı boşluk doldurma payı %0,0123 (> %0,01; yakalama 0, HTTP 0). Yeniden bağlanma en geç 3,21 sn, `/sync` en geç 10,98 sn;
geri çevrilen `Hello`, 503 alan `/sync` ve `RATE_LIMITED` 0.

### Koşullar

Küme koşulları ilk koşudan önce yazıldı ve küme boyunca değişmedi; ilk kümenin koşullarından farkı yalnız yapı, maske düzeninin
her koşuda aracın varsayılanı olması ve yeni tohumdur.

| Kalem | Değer |
|---|---|
| Yapı | Dalın ucu `241e7f9` (Release; ürün kodu `main`'in `6a4d582`'siyle aynı, `yanki-cluster`'ın kaos kararı `ec29b3e`); `chat-probe` aynı ağaçtan derlendi |
| Makine | Madde 3'ün makinesi; paylaşılan laboratuvarın VM'leri açık (7 VM işçi süreci), boş bellek 32,8–36,9 GB |
| Makinenin başka yükü | Her koşudan önce bir dakikalık toplam işlemci ortalama %3,3 / %4,1 / %3,6, en çok %10,1 / %10,5 / %8,5 (bizden süreç yok; en çok işlemci alanlar masaüstü yardımcı süreçleri). Koşu boyunca toplam işlemci (5 sn'lik örnekler) ortalama %36,5 / %38,6 / %36,8, en çok %52,3 / %60,9 / %54,7 |
| Düğümler | Üç `yanki.exe`, `Production`, `api`, mesh açık (mTLS, parmak izi sabitleme), `ws`, `DrainSeconds=0`, ölçü aleti dökümü açık |
| Maskeler | Aracın varsayılanı, her koşuda: üreteç fiziksel 0–3 (`0xFF`), SQL 4–7 (`0xFF00`), düğümler 8–10 / 11–13 / 14–15 (`0x3F0000` / `0xFC00000` / `0xF0000000`); kanaryalar ve yolcular üretecin maskesinde |
| SQL | SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI, `SIMPLE`, `AUTO_UPDATE_STATISTICS_ASYNC` açık (göç `M2AsyncStatistics`) |
| Veri | Yeni tohum, ilk kümenin parametreleriyle (`yanki-seed`, tohum 1; 9,5 dk): 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, **50.000.000 mesaj**; `messages` 12.967 MB kullanılan (`PK_messages` derinlik 4, %84,3 dolu, %31,3 parçalanma). Prova ve her koşu ~0,9M mesaj ekler |
| İstemciler | `yanki-wsload` (sunucu GC): 15.000 üreteç istemcisi (ilk uç `sıra mod 3`), 30 kanarya (ayrı süreç, 2 msg/s sohbet), 16 kaynak adresi, açık port seçimi (üreteç `20000-44999`, kanaryalar `45000-46999`); `chat-probe` yolcu kipi, 20 gerçek `@yanki/core` istemcisi (10 çift, çift başına 1 msg/s) |
| Trafik | Madde 3'ünki: `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s; ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn |
| Öldürmeler | `--kills 3`, `--min-gap 10s`, `--restart-delay 0`, `--recover-timeout 120s`, `--rehome-spread 60s`; tohum koşu başına rastgele (raporda) |
| Komut | `yanki-cluster chaos --users 15000 --fanout-channel load-1k-0 --probe <chat-probe.mjs>`; kayıp denetimi sürücünün içinde (`--deadline-seconds 10`, her öldürme ve yuvaya dönüş) |
| Önbellek | Sıcak: koşular arasında soğutma yok; chaos-1 tohumlamadan ve provadan sonraki ilk kayıtlı koşudur |
| Ek kayıt (ürün ayarı değil) | 5 sn'lik süreç başına işlemci örnekleyicisi; saniyede bir SQL oturumlarının istemci süreci başına sayısı (ayrı, havuzsuz tek bağlantı, tek DMV sorgusu); sürücüden önce ve sonra SQL'in bekleme, dosya ve istatistik DMV'leri (~0,2 sn); her koşudan sonra bütün düğüm dökümleri ve logları |

### Sonuçlar

Üç kayıtlı denemenin üçü de aracın kurallarıyla geçerlidir (geçersiz 0): her koşuda 3 sayılan öldürme, dağılım her öldürmede
5.000/5.000/5.000, yerleşim şartı her öldürmede sağlandı, üretecin aralık dışında duruşu yok, aralık dışında `RATE_LIMITED`, HTTP 429,
kırpılmış doldurma, port tükenmesi ve yuvaya dönüş istisnası 0, hız hedefin %1'i içinde (fan-out 199,99, sohbet 499,97 msg/s),
yolcular geçti. Küme üç koşuda kapandı; ek deneme yapılmadı.

**chaos-3 yeniden yargılandı: başarısız** (üçüncü blok kararı 2). Rampada 97 üreteç istemcisinin ilk `/sync`'i sunucunun 503'üyle
bitti (`generator.connections.synced` 14.903, `errors.initialSync:503` 97; Bulgu 4). Sunucunun hata yanıtıyla biten ilk `/sync` artık
büyüklüğü olmayan bir sayım olarak başarısızlıktır; araç bunu uygular (`docs/load-tools.md`, "`chaos`") ve koşu kayıt dosyalarından
yeniden yargılandı: karar **başarısız**, tek neden bu 97 `/sync`'tir (`set2-chaos-3.rejudged.json`; kayıtlı rapor `set2-chaos-3.json`
değişmedi). Kayıt defteri bir istemciyi ancak karşılanmış **ve** ilk `/sync`'ini okumuşsa denetime alır, bu yüzden chaos-3'ün kayıp
denetimi ve 10 sn kuralı 15.030 istemcinin (üreteç ve kanaryalar) 14.933'ünü kapsar (`lossAuditCoverage.complete` false; 97
istemcinin 71'i öldürme 1'in, 26'sı öldürme 2'nin etkilenen kümesindedir). Kayıp ve 10 sn satırlarını yalnız denetimi bütün
istemcileri kapsayan koşu kapatır: bu kümede bunlar chaos-1 ve chaos-2'dir (ikisinde de 15.030 / 15.030). Aynı kural kümenin öteki
üç koşusunun kararını değiştirmez (aynı dosya, `otherRunsOfTheSet`): prova **başarısız** (pencere dışı boşluk doldurma payı %0,0123),
chaos-1 **geçti**, chaos-2 **başarısız** (%0,0109); üçünde de başarısız ilk `/sync` 0 ve denetim 15.030 istemcinin hepsini kapsar.
Dördüncü deneme yapılmaz (karar 2): küme bir satırda zaten kaldı ve düzeltmeden sonra yeniden koşacak.

| Koşu | Tohum | Karar | Neden | Öldürülen düğümler | Pencere dışı boşluk doldurma payı (yakalama / HTTP) | Kayıp denetimi (beklenen teslim; eksik, uyuşmazlık, hayalet, geç) | Üreteç kararlı durum en büyük gecikmesi / p99 (raporlanır) |
|---|---|---|---|---|---|---|---|
| chaos-1 (`chaos20261130071649`) | 841571688 | geçti | — | n0, n2, n2 | %0,0050 (0 / 0) | 265.735.734; 0, 0, 0, 0 | 548,7 ms (öldürme 3) / 5,34 ms |
| chaos-2 (`chaos20261130074120`) | 615682772 | **başarısız** | pencere dışı boşluk doldurma payı %0,0109 > %0,01 | n1, n2, n1 | **%0,0109** (0 / 0) | 265.768.779; 0, 0, 0, 0 | 259,1 ms (öldürme 1) / 10,58 ms |
| chaos-3 (`chaos20261130080604`) | 1937819321 | **başarısız** (yeniden yargı, karar 2; kayıtta "geçti") | rampada 97 ilk `/sync` 503 (Bulgu 4) | n0, n1, n2 | %0,0033 (0 / 0) | 264.162.130; 0, 0, 0, 0 (15.030 istemcinin 14.933'ü; ilk `/sync`'i 503 alan 97 istemci denetim dışı) | 280,2 ms (öldürme 1) / 8,59 ms |

Öldürme başına (süreler `t_kill`'den saniye; "yeniden bağlanma" `Welcome` + `ReplayComplete`; üreteç / kanarya; dalgayı alan düğüm
öldürülenin sıradaki ucudur):

| Koşu, öldürme (öldürülen → dalgayı alan) | `Welcome` en geç | Yeniden bağlanma en geç (üreteç p99) | `/sync` en geç | Geri çevrilen `Hello` | Başarısız kurtarma `/sync`'i | `RATE_LIMITED` aralıkta | `t_recovered` | Sıcak gönderen / yolcu öldürülende |
|---|---|---|---|---|---|---|---|---|
| chaos-1, 1 (n0 → n1) | 2,41 / 2,06 | 2,48 (2,43) / 2,17 | 10,38 / 8,72 | 0 | 0 | 0 | 11,43 | 19 / 7 |
| chaos-1, 2 (n2 → n0) | 2,23 / 1,81 | 2,34 (2,28) / 1,87 | 10,22 / 7,99 | 0 | 0 | 0 | 11,36 | 17 / 7 |
| chaos-1, 3 (n2 → n0) | 2,67 / 1,92 | 2,74 (2,69) / 1,93 | 10,63 / 7,37 | 0 | 0 | 0 | 11,47 | 17 / 0 |
| chaos-2, 1 (n1 → n2) | 2,68 / 2,11 | **4,41** (4,34) / 3,65 | 10,66 / 9,07 | 0 | 0 | 0 | 11,53 | 15 / 7 |
| chaos-2, 2 (n2 → n0) | 2,46 / 2,40 | 2,50 (2,47) / 2,40 | 10,45 / 9,92 | 0 | 0 | 0 | 11,50 | 17 / 13 |
| chaos-2, 3 (n1 → n2) | 2,74 / 2,21 | 4,09 (4,02) / 3,26 | **10,73** / 9,43 | 0 | 0 | 0 | 11,40 | 15 / 1 |
| chaos-3, 1 (n0 → n1) | 2,39 / 1,98 | 3,56 (3,36) / 3,20 | 10,36 / 6,63 | 0 | 0 | 0 | 11,54 | 18 / 7 |
| chaos-3, 2 (n1 → n2) | 2,78 / 2,30 | 4,17 (4,14) / 3,64 | 10,70 / 7,43 | 0 | 0 | 0 | 11,45 | 15 / 13 |
| chaos-3, 3 (n2 → n0) | 2,73 / 2,02 | 2,94 (2,79) / 2,06 | 10,64 / 9,51 | 0 | 0 | 0 | 11,26 | 17 / 18 |

Her öldürmede 5.000 üreteç ve 10 kanarya istemcisi etkilendi (kanaryaların üçte biri öldürülende), eksik `Welcome`, `ReplayComplete`
ve `/sync` 0, 10 sn kuralına göre geç teslim 0; aralık içi gönderim zaman aşımı 9–18 (hata 0), tel çiftleri 849–7.620 (ölçüt
değil). "Geri çevrilen `Hello`": olay dosyasında etkilenen istemcinin sonraki `Welcome`'ının sıradaki uçtan başka bir uçta olması
(çerçevesiz kapanan bir `Hello` istemciyi bir sonraki uca iter, bulgu 2); hiçbir istemcide yoktur. Bütün düğüm loglarında "The session
lookup did not complete" 0. Yuvaya dönüşler (9): her birinde 5.000 istemci, süre 67,8–68,5 sn, geri gelmeyen 0, yeniden bağlanma en geç
0,22 sn, `/sync` en geç 8,05 sn (istemci kuralı `/sync`'i 0–8 sn geciktirir), aralıkta `RATE_LIMITED` ve başarısız `/sync` 0.
chaos-3'ün öldürme 1'inde `ReplayComplete` 5.000 istemcinin 4.998'inde ölçüldü (`missingReplayComplete` 0): kalan ikisinin `Hello`'su
resume kümesi taşımadı, araç bu durumda yeniden bağlanmayı `Welcome`'la ölçer; ikisi de ilk `/sync`'ini bitirmeyen 97 istemcidendir
(yukarıda). Bu 97 istemci (öldürme 1'de 71, öldürme 2'de 26) kayıp ve 10 sn denetiminin dışındadır.

Düğümlerin kendi ölçüleri. Döküm düğüm düzgün dururken yazılır; öldürülen bir başlatmanın dökümü yoktur. Bu yüzden her düğümün
yalnız son başlatması sayılır (raporun `servers`'ı); dalgaların bir kısmı öldürülen başlatmalara düşer. Loglar bütün başlatmaları
taşır.

| Koşu | Oturum araması en uzun (düğüm; arama sayısı) | Arama zaman aşımı (sıra / bağlantı / ifade) | Bağlantı beklemesi en çok | SQL oturumu, dalgayı alan sürecin artışı (öldürme 1 / 2 / 3) | Duruş algılayıcı en büyük gecikme | En uzun GC duraklaması (son başlatmalar) | Kuyruk taşması / `ResyncRequired` (dökümler) |
|---|---|---|---|---|---|---|---|
| chaos-1 | 88,6 ms (n0; 15.054) | 0 / 0 / 0 | 33,6 ms | 68 → 122 (+54) / 42 → 151 (+109) / 73 → 77 (+4) | 0 ms (log: duraklama yok) | 81,0 ms | 0 / 0 |
| chaos-2 | 233,6 ms (n2; 10.021) | 0 / 0 / 0 | 25,5 ms | 74 → 205 (+131) / 72 → 115 (+43) / 43 → 213 (+170) | 0 ms (log: n2'nin ilk başlatmasında 101 ms, GC, öldürme 1'in dalgası) | 82,9 ms | 1 taşma (log; öldürme 1'in aralığı) / 56 (`replay_buffer`) |
| chaos-3 | 128,5 ms (n0; 10.051) | 0 / 0 / 0 | 52,1 ms | 72 → 183 (+111) / 52 → 205 (+153) / 50 → 165 (+115) | 0 ms (log: n2'de 118 ve 107 ms, GC, öldürme 2'nin aralığı) | 87,9 ms | 0 / 0 |

Sayılan GC duraklaması düğüm başlatması başına 1,4–7,2 sn (en uzun 81–88 ms'lik 1. kuşak bloklayan duraklamalar, 100 ms'yi aşan yok);
oturum sonu yoklaması en çok 79 ms; önbelleği güvensiz olduğu için kaçırılan arama (`untrusted`) 0. chaos-2'nin taşması bir aralığın
içindedir: 07:45:37,96'da n2'de (log; öldürme 1'in dalgası, n1'in 5.000 istemcisi n2'ye geliyor; bir bağlantının bir konuşması için
256 çerçeve atıldı ve konuşma resync'i istendi). 56 `replay_buffer` resync'i ise yalnız n2'nin öldürme 2'den sonraki başlatmasının
dökümündedir; döküm zaman taşımaz ve bu başlatma yuvaya dönüş 2'yi, kararlı durumu ve öldürme 3'ün dalgasını kapsar, bu yüzden
resync'lerin bir aralığın içinde olduğu **gösterilmedi** (logda bu olayın satırı yoktur). Üreteç bu iki koşuda 270 ve 124 kapsamlı resync aldı (chaos-2 ve chaos-3); HTTP
doldurmaların hepsi öldürme ve yuvaya dönüş aralıklarındadır (olay dosyasının zaman çizelgesi), aralık dışında HTTP ve yakalama 0.

### Karar

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / geçersiz |
|---|---|---|---|
| Üç düğüm, 15k bağlantı üçe dağılmış, madde 3'ün trafiği, ≥ 3 sayılan öldürme, kanarya ve sıcak gönderen yerleşimi | **sağlandı** | her koşuda 3 sayılan öldürme, dağılım 5.000/5.000/5.000, 10/30 kanarya ve 15–19 sıcak gönderen öldürülende | 3 / 0 |
| Her öldürmede yeniden bağlanma (`Welcome` + oynatma) ≤ 5 sn | **sağlandı** | chaos-2 öldürme 1: 4,41 sn (üreteç; kanaryalarda en çok 3,65 sn); geri çevrilen `Hello` 0; chaos-3 öldürme 1'de iki istemci resume kümesi taşımadığı için `Welcome`'la ölçüldü | 3 / 0 |
| `/sync` uzlaşması ≤ 15 sn | **sağlandı** | chaos-2 öldürme 3: 10,73 sn; başarısız kurtarma `/sync`'i 0 (rampadaki ilk `/sync` 503'leri bu satırın değil, chaos-3'ün başarısızlığının nedenidir) | 3 / 0 |
| 10 sn teslim (hayatta kalanlar ve resume kümesi) | **açık** (iki koşu) | chaos-1, chaos-2: 0 geç teslim, denetim 15.030 / 15.030 istemci; chaos-3'te de 0 geç teslim, ama denetim 14.933 / 15.030 (satırı kapatmaz, karar 2) | 3 / 0; denetimi tam 2 |
| Kayıp ölçütü (eksik, uyuşmazlık, hayalet, çift 0) | **açık** (iki koşu) | chaos-1, chaos-2: 0 eksik, 0 kimlik uyuşmazlığı, 0 hayalet (265,7 ve 265,8M beklenen teslim, 15.030 / 15.030 istemci); chaos-3'te de 0, denetim 14.933 / 15.030 | 3 / 0; denetimi tam 2 |
| Pencere dışı canlılık (yakalama 0, HTTP 0, boşluk doldurma ≤ %0,01) | **sağlanmadı** | chaos-2: boşluk doldurma payı %0,0109 (24.757 / 227,9M ilk geliş); yakalama ve HTTP her koşuda 0 | 3 / 0 |

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üretecin duruşu yok.** Kararlı durumda bir saniyenin en büyük gecikmesi aralıklar dışında 1 sn'ye ulaşmadı (aralık dışı en büyük
  dilim 62,6–71,8 ms); en büyükleri öldürme aralıklarındadır (259–549 ms) ve hiçbir sınır aşılmadığı için (c) uygulanmadı. Doygunluk
  raporlanır: gecikme p99 5,34–10,58 ms, 5 ms üstündeki pay aralıklarda %2,08–2,27, dışında %0,77–1,37; işlemci ayrılan 8 mantıksal
  işlemcinin %41,5–42,9'u (`set2-chaos-N.cpu.json`: ortalama ~3,3, en çok 4,75 mantıksal). Kanaryalarda en büyük gecikme 10,2 ms.
- **SQL ve düğümler doymadı.** SQL 4 mantıksal işlemcinin ortalama 0,71–0,93'ünü kullandı, öldürmeden sonraki 30 sn'de en çok 2,40–3,76;
  düğümler ortalama ~2 mantıksal işlemci (en çok 3,7–4,4).
- **chaos-2'nin aşımı ürünün canlı yolundadır, bir aralıktan ya da üreteçten değil.** Aralık dışındaki 23.604 boşluk doldurma ilk gelişi
  (paydaki 24.757'nin geri kalanı 1.153, yuvaya dönüş aralıklarında taşınmayan istemcilerindir) olay dosyasının 100 ms'lik zaman
  çizelgesinde 10 kümedir; biri 17.000 ilk geliştir (kararlı durumun 978. saniyesi, 0,7 sn; sıcak kanalda ~17 `seq` × ~1.000 alıcı), öteki
  dokuzu 333–1.308'dir. Bu, madde 3'teki imzadır: sıcak kanalın gönderimleri sırasız bitince `seq` boşluğu açılır ve düğüm boşluğu
  SQL'den doldurur. chaos-1'de aynı türden bir küme 10.000 ilk geliştir (588. saniye) ve pay %0,0050'de kaldı; chaos-3'te en büyüğü
  1.679'dur. O anlarda düğüm loglarında uyarı yoktur, duruş algılayıcı ve GC bunu açıklamaz (en uzun GC 88 ms). Gönderim uçlarının
  zamanı raporlarda yoktur (ack dağılım olarak tutulur), bu yüzden nedeni **gösterilmedi**. Gözlem (gösterilmedi): `messages`'ın zaman
  uyumsuz istatistik güncellemelerinden kararlı durumda görünen sonuncusunun ilk istatistiği üç koşuda da küçük bir kümenin
  0,2–0,3 sn sonrasındadır (chaos-1 1.151,5 sn / küme 1.151,2; chaos-2 942,4 / 942,2; chaos-3 923,6 / 923,3; 346–667 ilk geliş); büyük
  kümeler (588 ve 978. saniye) görünen güncellemelerle örtüşmez. DMV her istatistiğin yalnız son güncellemesini tutar, öncekiler
  görünmez.
- **Yol ve donanım.** Üç düğüm, SQL, üreteç, kanaryalar ve yolcular tek makinede, geri döngü üzerinden `ws`'dir; düğümlerin 3/3/2
  çekirdeği sunucu donanımı değildir (M7 istisnası, K2).

### Açık gözlemler (karar 6) bu kümede

- **Sıcak kanalda gönderim sıçraması: oldu ve bu kez pencere dışı canlılık satırını aştı** (chaos-2, yukarıda); karar 6'nın sözüyle
  **bulgu olarak geri gelir**. Ack (bütün koşu, dalgalar dahil) p99,9 230–1.031 ms, en çok 0,72–1,52 sn; düğümlerin gönderim isteği
  süresi (son başlatmalar) en çok 1,11 / 1,43 / 1,21 sn (dalgaları da içerir, ayrılamaz). Aralık dışında 0,3 sn türü sıçramanın izi
  boşluk doldurma kümeleridir: chaos-1'de 3, chaos-2'de 10, chaos-3'te 6. Nedeni bulunmadı; ürün değiştirilmedi.
- **GC duraklamaları.** Son başlatmaların dökümlerinde 1. kuşak bloklayan duraklamalar en uzun 81–88 ms, 100 ms'yi aşan yok; loglar
  (bütün başlatmalar) üç duraklama daha gösterir, 101–118 ms (GC), üçü de dalgayı alan n2'de bir öldürme aralığında. Sınırların
  altında, ilk kümedekiyle aynı boyda.
- **Dalgada ana havuzun büyümesi.** Dalgayı alan düğümün SQL oturumları +4 … +170 arttı (dokuz dalgada; m2-stab'ın ölçüsünde +3 …
  +138); arama ayrı havuzdadır ve bağlantı beklemesi en çok 52 ms'dir, yani büyüme oynatma ve `/sync`'tendir. Ölçütü bozmadı.
- **En uzun dalga ve süresinin yeri.** 4 sn'yi aşan üç dalganın üçü de 2 çekirdekli n2'nin aldığı dalgadır (4,41 / 4,09 / 4,17 sn;
  öteki altı dalga 2,34–3,56 sn). chaos-2 öldürme 1'de `Welcome` en geç 2,68 sn, yeniden bağlanma 4,41 sn: fark oynatmadadır. n2'nin
  öldürme 2'den sonraki başlatmasının dökümünde (chaos-2; yuvaya dönüş 2'yi, kararlı durumu ve öldürme 3'ün dalgasını kapsar, döküm
  zaman taşımaz, bu yüzden değerler o başlatmaya yerleşir, bir dalgaya değil) `Hello` sınırında bekleme en çok 928 ms, oynatma süresi
  p99 1,72 / en çok 2,00 sn, oturum araması en çok 234 ms (ifade en çok 135 ms, 212 token), el sıkışma en çok 299 ms. m2-stab'ın 4,00
  sn'lik dalgası tek örnek değildir: 2 çekirdekli düğümün aldığı dalga bu kümede 4,1–4,4 sn'dir, 5 sn'nin altındadır.
  Dalgalarda üye listesi yüklemeleri de uzar (düğüm loglarının olay 1108'i, 250 ms'den uzun yüklemeleri yazar; bütün başlatmalar):
  500 ms'yi aşan yükleme chaos-1'de 0 (en çok 349 ms), chaos-2'de 139 (en çok 831 ms; n2, öldürme 3'ün dalgası, 08:01:42–45),
  chaos-3'te 503 (öldürme 1'in dalgasında n1'de 170, en çok **1.094 ms**: dört yükleme 1.023–1.094 ms, iki üyeli
  konuşmalar, 08:10:24,82–24,83'te biten; öldürme 2'nin dalgasında n2'de 213, en çok 832 ms; öldürme 3'ün dalgasında n0'da 120, en çok 839 ms); provada
  53 (en çok 737 ms). Yükleme süresi konuşmanın sonraki olaylarını bekletir. Dökümlerin fan-out süresi (son başlatmalar, dalgaları
  da içerir) en çok chaos-1'de 350 ms (n0), chaos-2'de 831 ms (n2, öldürme 2'den sonraki başlatma), chaos-3'te 845 ms (n0, öldürme
  1'den sonraki başlatma). Bu sayılar ham dosyalardandır (düğüm logları ve dökümleri; commit'lenmedi). Oynatmanın dalgadaki payının ne
  kadarının bu yüklemelerden geldiği ölçülmedi.
- **Rampada `/sync` 503'leri: açık ürün bulgusu.** chaos-3'ün rampasında 97 ilk `/sync` 503 döndü (n0 71, n1 26), rampa "14.903
  synced" ile bitti; chaos-1/2'de ve provada 0. 503'ler bağımsız zaman aşımları gibi dağılmaz, aynı milisaniyede patlamalar hâlinde
  gelir: n0'da 08:06:31,719'da 32 (her biri ~21 ms), 32,760'ta 15, 34,800'de 13, 35,722–35,723'te 11; n1'de 31,708'de 12, 32,738–32,739'da
  14; ilk patlamadan sonrakilerin çoğu 0,07–0,6 ms'de yanıtlandı (düğüm logunun istek satırları). Bu, istek başına ayrı bir yavaşlığa
  değil, birden çok isteği birlikte düşüren ortak bir hataya işaret eder (gösterilmedi). Karar 6(b) aşırı yükte 503 alan `/sync`
  olmamalı der; bu 503'ler, 5.000 istemcilik bir dalgadan hafif olan 500 bağlantı/sn'lik rampada geldi. Uç noktası
  `DataUnavailableException`'ı loglamadan 503'e çevirir, oturum araması zaman aşımı logu (2109) yoktur ve SQL'in `system_health` izinde
  o aralıkta kilitlenme ya da hata olayı yoktur: nedeni bu kayıtlardan **belirlenemedi**. Bu 97 istemci chaos-3'ün kayıp ve 10 sn
  denetiminin dışında kaldı ve chaos-3'ü başarısız yapar (yukarıda, Sonuçlar). Tanısı ve düzeltmesi: "Bulgu 4: rampada `/sync` 503".

## Madde 4, ilk küme, önceki yapı (2026-11-29/30, geliştirme makinesi)

Bu beş koşu ve prova `M2AsyncStatistics` göçünden ve birleştirilmiş oturum aramasından önceki yapıyla koştu; lider kararı 5'e göre
(ikinci blok) hiçbir satırı kapatmaz, tarih olarak durur (yeni küme yukarıda). Aşağıdaki "Karar" ve satırlar o günün okumasıdır.

Ölçüt (`docs/m2-plan.md` §1.3 madde 4): üç düğüm süreci, 15k bağlantı üçe dağılmış, madde 3'ün trafiği sürerken rastgele anlarda en az
üç öldürme; her öldürmede istemcilerin tümü ≤ 5 sn'de `Welcome` ve oynatma, `/sync` ≤ 15 sn, 10 sn teslim; kanaryaların en az üçte biri
ve sıcak kanalın gönderenlerinden bir kısmı öldürülen düğümde; pencere dışında canlılık; kayıp ölçütü. Lider kararları (öldürme
dengeli dağılımda, yuvaya dönüş, üretecin denetimleri, tel çiftleri, yolcular, kural paketinin incelemesinden çıkan R2/R3/R6 ve hız
kuralı) `docs/load-tools.md` "§1.3 madde 4" ve "`chaos`"tadır; sürücü `yanki-cluster chaos`. Raporlar `docs/m2-runs/item4/`.

### Koşullar

| Kalem | Değer |
|---|---|
| Makine, başka yük, SQL, veri | Madde 3 ile aynı makine ve aynı veritabanı (50M mesaj, 15.050 kullanıcı); her koşudan önce bir dakikalık toplam işlemci ortalama %2,8–3,7, en çok %7,0–14,8; laboratuvar VM'leri açık |
| Düğümler | Üç `yanki.exe` (Release), `Production`, `api`, mesh açık (mTLS, parmak izi sabitleme), `ws`, `DrainSeconds=0`, ölçü aleti dökümü açık; işlemci maskeleri fiziksel çekirdek 8–10 / 11–13 / 14–15 (3 / 3 / 2 çekirdek) |
| Üreteç ve kanaryalar | `yanki-wsload` (sunucu GC): 15.000 üreteç istemcisi (ilk uç `sıra mod 3`), 30 kanarya (ayrı süreç, 2 msg/s sohbet), 16 kaynak adresi, açık port seçimi (üreteç `20000-44999`, kanaryalar `45000-46999`) |
| Yolcular | `chat-probe` yolcu kipi, 20 gerçek `@yanki/core` istemcisi (10 çift, çift başına 1 msg/s), Node.js, üretecin maskesinde |
| Maskeler (üreteç / SQL) | chaos-1 ve chaos-2: fiziksel 0–5 / 6–7 (madde 3'ün dağılımı); chaos-3, -4, -5 ve prova: aracın varsayılanı 0–3 / 4–7. Bu, kayıtlı koşular arasında bir koşul değişikliğidir; lider kararı 5'e göre iki ayrı kümedir; neden yapıldığı ve neyi göstermediği aşağıda ("chaos-2") |
| İşlemci örnekleri | Ayrı bir örnekleyici, 5 sn'de bir süreç başına işlemci; koşu başına özet (SQL, üreteç, kanaryalar, düğüm yuvası başına; her öldürmeden sonraki 30 sn'de SQL'in en çoğu; koşudan önceki dakikanın makine yükü) `docs/m2-runs/item4/chaos-N.cpu.json`'dadır |
| Trafik | Madde 3'ünki: `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s; ısınma 2 dk, kararlı durum 20 dk, `--settle` 10 sn |
| Öldürmeler | `--kills 3`, `--min-gap 10s`, `--restart-delay 0`, `--recover-timeout 120s`, `--rehome-spread 60s`; tohum koşu başına rastgele seçildi ve raporda |
| Koşu süresi | Koşu başına ~25 dk; denetim (`yanki-seed audit`) koşu başına ~265,7M beklenen teslim |

### Sonuçlar

Koşular 2026-11-29/30'da araçların o günkü kuralıyla değerlendirildi ve beşi de geçersiz çıktı (dördü yalnız üreteç doygunluğuyla).
2026-11-30'da lider kaosta doygunluğu yargılamayıp üretecin duruşunu yargılamaya karar verdi (`docs/m2-plan.md` §4, 2026-11-30
kararı 2; tanım `docs/load-tools.md` "Üretecin duruşu"). Beş koşu ham klasörlerinden `yanki-cluster chaos-verdict --run` ile bu
yerleşik kurallarla **yeniden yargılandı**; aşağıdaki tablo o kararı yazar. Raporlar `docs/m2-runs/item4/` (ilk değerlendirme
`chaos-N.json`, yeniden yargılama `chaos-N.rejudged.json`).

| Koşu | Maske üreteç / SQL | Karar (yerleşik kurallarla) | Neden | Raporlanan doygunluk (yargılanmaz) |
|---|---|---|---|---|
| chaos-1 (`chaos20261129202226`) | 0–5 / 6–7 | **geçti** | — | gecikme p99 10,18 ms, işlemci %32 / 12 |
| chaos-2 (`chaos20261129204901`) | 0–5 / 6–7 | **başarısız** | öldürme 1'de 1.574 üreteç ve 6 kanarya yeniden bağlanması 5 sn'yi aştı (en çok 7.041 ve 6.814 ms; aşım 2.041 ve 1.814 ms, sürecin o aralıktaki en büyük gecikmesi 237,1 ve 1,7 ms); 181 üreteç istemcisinin kurtarma `/sync`'i 503 aldı. 216 WS `RATE_LIMITED`'in 215'i öldürme 1'in, biri öldürme 3'ün aralığındadır, aralık dışında 0, HTTP 0: karar 3'e göre sayılır, yargılanmaz | gecikme p99 7,34 ms, işlemci %32 / 12 |
| chaos-3 (`chaos20261129211531`) | 0–3 / 4–7 | **geçti** | — | gecikme p99 5,84 ms, işlemci %44 / 8 |
| chaos-4 (`chaos20261129214028`) | 0–3 / 4–7 | **geçti** | — | gecikme p99 6,21 ms, işlemci %43 / 8 |
| chaos-5 (`chaos20261129220451`) | 0–3 / 4–7 | **başarısız** | pencere dışında 257 HTTP doldurma (bir bağlantının kuyruk taşması, aşağıda "Düğüm duraklamaları") | gecikme p99 9,40 ms, işlemci %44 / 8 |

Üretecin duruşu her koşuda şöyle yargılandı. Beş koşunun olay dosyası 100 ms'lik dilim başına en büyük gecikmeyi taşımaz (alan
bu paketle eklendi); araç kuralı bu yüzden her sürecin kararlı durum en büyük gecikmesiyle (raporun `schedulerLagMs.max`'ı, her saniyenin
ve her aralığın üst sınırı) uygulandı: üreteçte 238,7 / 237,1 / 515,5 / 559,9 / 569,8 ms, kanaryalarda 1,2–11,1 ms. Hiçbiri 1 sn'ye
ulaşmadığı için (b)'ye göre hiçbir koşuda aralık dışında duruş yoktur. (c)'ye göre aralık içinde aşılan tek sınır chaos-2'nin öldürme
1'idir: üreteçte aşım 2.041 ms, kanaryalarda 1.814 ms; süreçlerin en büyük gecikmesi (237,1 ve 1,7 ms) aşımdan küçüktür, aşım
**başarısızlıktır**, üretecin duruşu onu açıklamaz. 181 başarısız `/sync` büyüklüğü olmayan aşımdır ve başarısızlıktır (süreç
başına yargı, aşımın ölçülüşü, büyüklüğü olmayan sayımlar ve eski dosyanın kuralı lider kararı 4 ile kuraldır; `docs/load-tools.md`
"Kuralın uygulaması"). chaos-2 **başarısızdır**; karar 2'nin beklediği de budur (chaos-2 ve chaos-5 başarısız). İlk yeniden
yargılamada (2026-11-30) chaos-2 eski `RATE_LIMITED` kuralıyla geçersiz çıkmıştı: 216 WS `RATE_LIMITED`'in 215'i aşımın
yargılandığı öldürme 1'in aralığındaydı (dalgada biriken gönderimlerini yollayan sıcak kanal göndericileri), biri öldürme 3'ün,
aralık dışında hiçbiri. Lider kararı 3 (`docs/m2-plan.md` §4, "`m2-stab` ilk adımının sonucu ve lider kararları") aralık içindeki
`RATE_LIMITED`'i sayılan ve yargılanmayan yaptı, aralık dışındakini geçersizlikte bıraktı (`docs/load-tools.md` "Aralık içindeki
`RATE_LIMITED`"). Araç buna göre değişti (`yanki-cluster`, tek değişiklik; sürücü ve `chaos-verdict --run` aynı kodu kullanır) ve
chaos-2 ham klasöründen yeniden yargılandı: **başarısız**, nedenleri yukarıdaki tablodaki üç aşım; `RATE_LIMITED` öldürme 1'de 215,
öldürme 3'te 1, aralık dışında 0 (`chaos-2.rejudged.json`, bu yargıyla değiştirildi). Kuralın ısırdığı (kopya üzerinde, kayda geçmez):
aynı klasörün bir kopyasında tek bir `RATE_LIMITED` gönderiminin anı kararlı durumun 2. saniyesine, her aralığın dışına taşınınca
koşu **geçersiz** çıktı ("outside the kill intervals and the moved clients of the rehome intervals: 1 sends answered RATE_LIMITED").
chaos-2'nin 7,04 sn'si ve 181 `/sync`'i önceki yapının sonucudur ve bulgu 2 olarak ele alındı (aşağıda, "Bulgu 2"); karar 5'e göre
bu beş koşu hiçbir satırı kapatmaz.

Gecikmenin 5 ms üstündeki payı aralıklara göre (`schedulerLagByInterval`, raporlanır): chaos-2 içeride %1,95 / dışarıda %1,01;
chaos-3 %1,90 / %0,85; chaos-4 %1,74 / %0,94; chaos-5 %2,13 / %1,20. chaos-1'in bölünmesi **yapılamadı**: olay dosyası gecikme
zaman çizelgesini taşımaz (alan chaos-2'den önce eklendi), bölme ondan hesaplanamaz; chaos-1'in kararı için gerekli olan yalnız
kararlı durum en büyüğüdür (238,7 ms) ve o rapordadır.

Kuralın ısırdığı ve geçirdiği (kopyalar üzerinde, kayda geçmez): chaos-3'ün klasörünün bir kopyasında olay dosyasına dilim başına en
büyük gecikme yazıldı (her dilimde 1 ms). Kararlı durumun 28. saniyesinde, hiçbir aralığa dokunmayan bir dilime 1,2 sn yazılınca koşu
**geçersiz** ("generator stopped outside the kill and rehome intervals: steady second 28 … 1200 ms"); aynı 1,5 sn öldürme 1'in
aralığına yazılınca **geçti**. Öldürme 1'de bir üreteç istemcisinin yeniden bağlanması 6,0 sn yapılınca, o aralıkta gecikme 0,9 sn
iken **kaldı**, 1,1 sn iken (aşım 1,0 sn'den büyük) **geçersiz**. chaos-3 kopyasız, kendi dosyalarıyla, eski kuralda geçersiz kılan
p99 5,84 ms'ye rağmen **geçti**.

Prova (`chaos20261129185236`, kararlı 10 dk, maskeler 0–3 / 4–7, `docs/m2-runs/item4/rehearsal.json`): araç 15k'yı ve üç öldürmeyi
taşıdı (dağılım her öldürmede 5.000/5.000/5.000, her yuvaya dönüş ~68 sn); geçersizdi (üreteç gecikmesi p99 8,34 ms; kanaryalarda bir
`AddressAlreadyInUse`: üretecin TIME_WAIT'te bıraktığı bir porta düşmüştü, kanaryalar artık ayrı port aralığı kullanır) ve pencere dışı
boşluk doldurma payı %0,032 idi (> %0,01). Provadan sonra üretecin port seçimi ve kanaryaların aralığı düzeltildi; ölçüt tanımlarına
dokunulmadı.

**Gözlemler.** Beş koşunun hepsinde kayıp denetimi ~265,5–265,8M beklenen teslimde 0 eksik, 0 kimlik uyuşmazlığı, 0 hayalet ve 0
geç teslim verdi (lider kararı 1: kayıp denetimi üretecin zamanlamasına dayanmadığı için geçersiz koşulardaki sıfırlar gözlem olarak
yazılır; satır geçerli koşularla kapanır); her öldürme dengeli
dağılımda sayıldı (15 sayılan öldürme), yerleşim şartı her öldürmede sağlandı (10/30 kanarya, 15–18 sıcak gönderen; öldürülen düğümde
yolcu 0–14), yolcuların hepsi yakınsadı; `t_recovered` 11,2–13,1 sn, yuvaya dönüşler 67,5–68,5 sn. chaos-2 dışındaki dört koşuda en
geç yeniden bağlanma 3,6–4,4 sn ve en geç `/sync` 10,6–11,1 sn idi; pencere dışı boşluk doldurma payı %0,0018–0,0074 (chaos-2'de
%0,0009).

### Karar

Satırlar lider kararı 1'e (2026-11-30) göre yazılır: bir satır ancak bir koşu kümesinin en az üç geçerli koşusunun en kötüsüyle
"sağlandı" olur; geçersiz koşudaki aşım sonuç değildir ve nedeni bulunmadan kapatılmaz; kümenin koşulu sabittir (karar 5), bu
yüzden beş koşu iki kümedir: 0–5 / 6–7 (chaos-1, -2; 2 geçerli, chaos-2 başarısız; 2026-11-30 ikinci blok kararı 3'ten sonraki yargı) ve 0–3 / 4–7 (chaos-3, -4, -5; 3 geçerli). **Madde 4
sağlanmadı:** pencere dışı canlılık satırı geçerli chaos-5'te kaldı. Öteki satırlar bu kayıtta "açık" yazılır; bunu söyleyen bir
lider kararı yazılı değildir, okuma kaydındır ve **lidere bırakıldı**. Karar 1'in sözüyle 0–3 / 4–7 kümesinin üç geçerli koşusu
(chaos-3, -4, -5) ilk satırı, yeniden bağlanmayı (en geç 3,79 sn), `/sync`'i (en geç 11,13 sn), 10 sn teslimi ve kayıp ölçütünü
"sağlandı" yapardı. Kayıt onları açık tutar, çünkü §4'ün durum yazısı M2'nin kapanması için iki bulgunun düzeltilmesini ve madde 4'ün
yeni bir kümesini ister (karar 5 ve 6) ve düğüm duraklamasının düzeltmesi (`M2AsyncStatistics`) SQL'in her yolunu etkiler, yani
önceki koşuların koşulu artık ürünün koşulu değildir. Bu okumanın `docs/m2-plan.md`'ye karar olarak yazılması ya da satırların
"sağlandı" yapılması liderindir.

| Ölçüt satırı | Karar | Bu beş koşuda en kötüsü | Geçerli / geçersiz |
|---|---|---|---|
| Üç düğüm, 15k bağlantı üçe dağılmış, madde 3'ün trafiği, ≥ 3 sayılan öldürme, kanarya ve sıcak gönderen yerleşimi | **açık** (lidere, yukarıda) | her koşuda 3 sayılan öldürme, yerleşim her öldürmede sağlandı | 5 / 0 |
| Her öldürmede yeniden bağlanma (`Welcome` + oynatma) ≤ 5 sn | **açık** (lidere, yukarıda; chaos-2'nin aşımı bulgu 2) | chaos-2 (0–5 / 6–7 kümesi): öldürme 1'de 7,04 sn (1.574 üreteç ve 6 kanarya istemcisi > 5 sn; aşım üretecin duruşuyla açıklanmaz, başarısızlıktır); öteki koşularda en çok 4,44 sn (chaos-1) | 5 / 0 |
| `/sync` uzlaşması ≤ 15 sn | **açık** (lidere, yukarıda; chaos-2'nin 503'leri bulgu 2) | chaos-2: öldürme 1'de 181 kurtarma `/sync`'i 503 (başarısızlık), başarılıların en geci 12,96 sn; öteki koşularda en geç 11,13 sn, başarısız 0 | 5 / 0 |
| 10 sn teslim (hayatta kalanlar ve resume kümesi) | **açık** (lidere, yukarıda) | beş koşuda 0 geç teslim | 5 / 0 |
| Kayıp ölçütü (eksik, uyuşmazlık, hayalet, çift 0) | **açık** (lidere, yukarıda) | beş koşunun hepsinde 0 eksik, 0 kimlik uyuşmazlığı (çift), 0 hayalet, ~265,5–265,8M beklenen teslim (en azı chaos-2: 265.543.937) | 5 / 0 |
| Pencere dışı canlılık (yakalama 0, HTTP 0, boşluk doldurma ≤ %0,01) | **sağlanmadı** | chaos-5 (geçerli): pencere dışında 257 HTTP doldurma (karar 6a); öteki koşularda yakalama ve HTTP 0, boşluk doldurma payı %0,0009–0,0074 | 5 / 0 |

Onarım döngüleri: (1) chaos-2'den sonra SQL'in maskesi 2 fiziksel çekirdekten aracın varsayılanı olan 4'e döndürüldü. Bu, kayıtlı
koşular arasında bir **koşul değişikliğidir**, aşımın nedeninin düzeltilmesi değildir: aynı maskeyle koşan altı öldürmenin beşi 5 sn'nin
altında kaldı ve maskenin neden olduğu gösterilemedi (aşağıda). Lider kararı 5'e göre bu değişiklik yeni bir küme başlattı. Ürün
kodunda değişiklik yapılmadı. (2) Üreteç doygunluğu için lider kuralı değiştirdi (karar 2, yukarıda); düğüm duraklaması ve dalgada
oturum araması `m2-stab` paketinin işidir (karar 6).

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **Üreteç doygunluğu: yargılanmaz (karar 2); kaynağı bu koşulardan ayrılamaz.** Üreteç kendisine ayrılan çekirdeklerin %32–44'ünü
  kullandı (5 sn'lik örneklerde en çok 12 mantıksal çekirdeğin 5,07'si, chaos-1; 8'in 5,03'ü, chaos-5; `chaos-N.cpu.json`); madde
  3'te aynı trafikte gecikme p99 0,80–0,92 ms'dir. Gecikmenin 5 ms'yi aşan payı aralıklara dokunan dilimlerde %1,74–2,13, dışında
  %0,85–1,20'dir (yukarıda); pay koşu boyunca büyür ve bir düğüm öldürülüp yeniden başlayınca düşer (chaos-2, ham olay dosyasından:
  30 sn'lik pencerelerde %0,3'ten %1,6–2,1'e, öldürme 3'ten sonra %0,2). Bir düğüm duraklamasına bağlanabilen tek patlama
  chaos-5'tedir (kararlı durumun 1.184–1.186. saniyesi: bir düğümün 5.000 istemcisine teslim ~1,7 sn durdu, sonra 100 ms'de 117.785
  teslim geldi ve gecikme aşımları o dilimde toplandı). Üretecin kendi duraklamaları bu koşulardan dışlanamaz: raporlarında çalışma
  zamanı ölçüleri yoktur. Lider kararı 2 ile bu ölçüler üretecin ve kanaryaların raporuna eklendi (`runtime`, `docs/load-tools.md`
  "Çalışma zamanı"); karar bundan sonra üretecin duruşuna (≥ 1 sn) bakar, beş koşuda kararlı durumun en büyük gecikmesi 0,57 sn'yi
  geçmedi.
- **Düğüm duraklamaları.** Üç ayrı yerde ~1,7 sn'lik duraklama görüldü (madde 3'ün load-3'ünde de kararlı pencere dışında bir boşluk
  doldurma vardır; süresi raporda yoktur): madde 3'ün load-1'inde (canlı teslimin en çoğu 1.699 ms),
  provada (boşluk doldurma patlamaları, mesh ping gidiş-dönüşü en çok 385–528 ms) ve chaos-5'te (2 çekirdekli düğüm n2: teslimler
  ~1,7 sn durdu; aynı anda bir bağlantının konuşma kuyruğu taştı, düğüm 257 çerçeve attı ve konuşma resync'i istedi; istemci bunu HTTP
  ile doldurdu, pencere dışı HTTP ölçütü bu yüzden kaldı). O düğüm koşu boyunca yeniden başlamadı ve çalışma kümesi 261 MB'tan 1,1 GB'a
  büyüdü (yeniden başlayanlar 15 dk'da ~590 MB); duraklamada işlemcisi düştü (5 sn'lik örnekte %200'den %137'ye). Bu bir çöp toplama
  duraklamasına benziyor ama düğümün dökümünde .NET çalışma zamanı ölçüleri olmadığı için **doğrulanamadı**; kaynağı (düğümün kendi
  belleği, 2–3 çekirdekli maske, makinedeki VM'ler) bu kayıtlardan ayrılamaz.
- **chaos-2'nin yeniden bağlanma aşımı: ürün sonucu; SQL maskesinin nedeni olduğu gösterilmedi.** chaos-1/2'de SQL'e 2 fiziksel
  çekirdek (4 mantıksal) verilmişti (madde 3'te SQL tek çekirdeğin altında kaldığı için). chaos-2'nin öldürme 1'inde 5.000 istemcinin
  dalgasında hayatta kalan düğümde oturum araması 2.000 ms'de bitmedi (düğüm logu: "The session lookup did not complete within 2000
  ms"; log depoda değildir); bağlantıları reddedilen istemciler sıradaki uca geçti ve yeniden bağlanma 7,04 sn'ye çıktı, 181 istemcinin
  kurtarma `/sync`'i 503 aldı (rapor: `reconnectSync:503` 181), göndericilerin birikmiş gönderimleri de `RATE_LIMITED` aldı. O
  öldürmeden sonraki 30 sn'de SQL 4 mantıksal çekirdeğin 3,98'ine çıktı, yani maskenin tavanına değdi. Ama bu tek bir olaydır ve
  maskenin neden olduğunu göstermez: aynı maskeyle chaos-1'de SQL öldürme 1'den sonra 3,35'e çıktı ve üç öldürmenin hepsi geçti (en
  çok 4,44 sn); chaos-2'nin öldürme 2 ve 3'ü de geçti (4,11 ve 4,40 sn; SQL 3,22 ve 3,05). Altı öldürmenin beşi bu maskeyle 5 sn'nin
  altındadır. Varsayılan maskeyle (chaos-3–5, SQL'e 8 mantıksal) SQL'in en çoğu 3,08–3,30'du, yani 2 çekirdeklik maskenin izin
  verdiğinin de altında kaldı; yeniden bağlanma her öldürmede ≤ 3,8 sn. Maske değişikliği bu yüzden bir koşul değişikliğidir. Lidere
  bulgu: 5.000 istemcilik bir dalgada 2 sn'lik oturum arama süresi aşılabiliyor ve aşılınca istemcinin uç değiştirmesi yeniden bağlanmayı
  5 sn'nin üstüne taşıyor; nedeni (SQL'in o anki yükü, bağlantı havuzu, düğümün kendisi) bu kayıtlardan ayrılamaz. Varsayılan
  değiştirilmedi. Sonradan çıkarılan neden (bağlantı havuzunun dalgadaki büyümesi; chaos-2'de gösterilmedi) ve düzeltmesi aşağıda,
"Bulgu 2".
- **LocalDB'nin sınırları.** 4 çekirdek ve ~1,4 GB arabellek: dalga anlarında SQL'in işlemcisi 5 sn'lik örneklerde en çok 3,08–3,98
  mantıksal çekirdeğe çıktı (yukarıda); bütün pencerede ortalama 0,78–0,82 mantıksal çekirdek. Üç düğüm, SQL, üreteç ve kanaryalar tek makinededir; düğümlerin 3/3/2 çekirdeği sunucu
  donanımı değildir (M7 istisnası, K2).

### Kurallardan sapma ve açık noktalar: liderin kararları (2026-11-30)

Bu kaydın lidere bıraktığı noktalar karara bağlandı (`docs/m2-plan.md` §4, "İkinci parçanın sonucu, lider kararları ve M2'nin
durumu"):

- **K1'in "her koşulda"sı ile geçerlilik kuralı** (karar 1). K1'in "her koşulda"sı makine sınıfını söyler, ölçüm aracının
  geçerlilik kurallarını kaldırmaz. Bir satır ancak en az üç geçerli koşunun en kötüsüyle "sağlandı" olur; geçersiz koşuda görülen
  aşım sonuç sayılmaz, nedeni bulunmadan da kapatılmaz. Kayıp denetimi üretecin zamanlamasına dayanmadığı için geçersiz koşulardaki
  sıfırlar gözlem olarak yazılır; satır geçerli koşularla kapanır. K1'in "yeniden bağlanma süresi" `Welcome` + oynatmadır; `/sync`
  ≤ 15 sn kriterin ayrı satırıdır ve çıkış için o da sağlanmalıdır. Karar tablosu buna göre yazıldı.
- **Üretecin doygunluk kuralı kaosta** (karar 2). Kaosta doygunluk yargılanmaz, üretecin duruşu yargılanır (aralık dışında bir
  saniyenin en büyük gecikmesi ≥ 1 sn ⇒ geçersiz; aralık içinde aşılan sınır başarısızlıktır, o aralıkta gecikme aşım kadar ya da
  daha büyükse geçersizliktir); üretecin raporuna çalışma zamanı ölçüleri eklenir. Beş koşu bu kuralla yeniden yargılandı (yukarıda).
- **Düğüm duraklaması (~1,7 sn) ve konuşma kuyruğu taşması** (karar 6a). Ürün bulgusudur; önce neden bulunur (düğümün dökümüne
  çalışma zamanı ölçüleri, duruş algılayıcı; eklendi, `docs/realtime.md` "Ölçü aleti dökümü"), sonra kaynağında düzeltilir.
- **Dalgada oturum araması** (karar 6b). Aşırı yükte dalga yavaşlamalı, kırılmamalıdır: geri çevrilen `Hello` ve 503 alan `/sync`
  olmamalı; zaman aşımını ya da havuzu büyütmek düzeltme değildir. Oturum aramasının süresi, bağlantı bekleme süresi, aşımları ve
  eşzamanlılığı düğümün dökümüne eklendi.
- **Maskeler** (karar 5). Kayıtlı bir koşu kümesinin koşulu sabittir; madde 3 ve chaos-1/2 üretece 6, SQL'e 2 çekirdek verdi,
  chaos-3–5 aracın varsayılanıdır: bunlar iki ayrı kümedir. Madde 4'ün yeni kümesi aracın varsayılan düzeniyle koşar. Düğümlerin
  çekirdekleri hiçbir koşuda değişmedi.
- **Madde 4 iki bulgu düzeltilmeden yeniden koşulmaz** (karar 6).

## Madde 4'ten önce: bulguların nedeni ve düzeltmesi

Bu bölümün sayıları tanı sayılarıdır, çıkış kriterinin sonucu değildir (`docs/m2-plan.md` §4, karar 6; kayda geçen koşular liderin
okumasından sonradır).

### Bulgu 1: düğüm duraklaması (~1,7 sn) (2026-11-30)

**Gözlenen.** Madde 3'ün load-1'inde canlı teslimin en çoğu 1.699 ms (gönderim→ack en çok 304 ms; düğüm bir kez boşluk doldurdu,
doldurulanların gecikmesi ~1,7 sn), provada boşluk doldurma patlamaları, chaos-5'te bir düğümün 5.000 istemcisine teslim ~1,7 sn
durdu, sonra 100 ms'de 117.785 teslim geldi ve bir bağlantının konuşma kuyruğu taştı (yukarıda). Duraklamada düğümün işlemcisi düştü.

**Koşullar (tanı koşuları).** Madde 3'ün kayıtlı koşulları: tek düğüm (Release, `api`, mesh kapalı, `ws`, ölçü aleti dökümü açık),
maskeler üreteç fiziksel 0–5 / SQL 6–7 / düğüm 8–15 (düğüm 16 mantıksal işlemci görür), 15.000 bağlantı, `load-1k-0`'a 200 msg/s
ve sohbet 500 msg/s, ısınma 2 dk, kararlı durum 20 dk; veritabanı madde 3'ünkiyle aynı parametrelerle yeniden tohumlandı (50M mesaj,
15.050 kullanıcı, 11,4 dk), her koşu ~0,92M gönderim ekler (son koşuda ~53,7M). SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin
kendi örneği. Her koşudan önce bir dakikalık toplam işlemci ortalama %2,9–3,9, en çok %9,3–12,2 (bizden süreç yok; en çok işlemci
alan masaüstü yardımcı süreçleri); laboratuvar VM'leri açık. SQL'de ek olarak bir Genişletilmiş Olaylar oturumu çalıştı (150 ms ve
üstü ifadeler, istatistik olayları, yeniden derlemeler, dosya büyümesi); before-1'de buna her bekleme olayı da eklenmişti ve SQL'i
yavaşlattı, o koşunun gecikme sayıları karşılaştırmaya alınmaz.

**Kanıt: duraklama süreç ya da GC değil.** Yeni çalışma zamanı ölçüleri dört koşunun hiçbirinde süreç duruşu göstermedi: ayrı iş
parçacığının en büyük gecikmesi 0–110 ms, en uzun GC duraklaması 93–115 ms (1. kuşak, bloklayan; sunucu GC, 16 yığın, yığın
~0,94–1,0 GB). İş parçacığı havuzu zamanlayıcısı bir kez 106–126 ms geç kaldı, o da bir GC'nin içindeydi. Üye listesi yüklemeleri
(yeni ölçü, `member_load_duration`) en çok 216 ms sürdü. Oysa düğümün kendi ölçüsünde fan-out süresinin (olayın kabulünden son
kuyruğa yazılışına) en çoğu 1.960–1.987 ms'ydi: düğüm çalışıyordu, bir konuşmanın teslimi bir şeyi bekliyordu.

**Kanıt: bekleyen şey SQL'in eşzamanlı istatistik güncellemesi.** SQL izi her duraklamada aynı sırayı gösterdi: `messages`'ın beş
istatistiği (`PK_messages`, `IX_messages_id`, `IX_messages_sender_id_client_msg_id` ve iki otomatik istatistik) eşzamanlı (`async =
false`) ve art arda güncellendi, her biri 193–636 ms, toplam 1,4–2,1 sn; güncellemeyi tetikleyen ifade bitene kadar bekledi. Tetikleyen
ifade dört duraklamanın dördünde (kararlı durumda) sıralayıcının boşluk doldurma okumasıydı (`ReadForwardAsync`: 1.447, 1.928, 1.614
ve 1.815 ms), ısınmadaki birinde düğümün ilk gönderim derlemesiydi (2.077 ms). Aynı anlarda yüzlerce gönderim 0,15–0,56 sn bekledi;
gönderimler farklı sırayla bitince sıcak kanalda `seq` boşluğu açıldı, 50 ms sonra boşluk doldurma okuması derlendi, güncellemeye
takıldı ve konuşmanın hattı (T2, konuşma başına seri) okumanın sonuna kadar her olayı tuttu; sonra biriken olaylar bir anda
yollandı. Eşik `sqrt(1000 × satır)` değişikliktir (50M satırda ~224 bin ekleme, bu trafikte ~5,3 dk); güncelleme ancak eşikten sonra
bir ifade derlenince olur, bu yüzden duraklama her eşikte değil, eşikten sonraki ilk boşluk doldurmada (ya da ilk derlemede) görülür:
before-1'de 4 kez (ısınmada 1, kararlı durumda 3; 00:10:11, 00:15:37, 00:21:27, aralar 5,4–5,8 dk), before-2'de 1 kez. Bu da kayıttaki
seyrekliği açıklar (load-1'de bir boşluk doldurma, load-2/3'te boşluk doldurma kararlı pencerede yok). Düğümün işlemcisinin düşmesi
de buna uyar: düğüm SQL'i bekliyordu.

Aynı ölçüm doğrudan da yapıldı (koşulardan sonra, aynı veritabanında, istatistikler ~980 bin değişiklikle eskiyken): eşzamanlı
ayarda bir gönderim aramasının derlenmesi tek bir istatistiğin güncellemesini 384 ms bekledi; zaman uyumsuz ayarda iki eski
istatistiğe ihtiyaç duyan bir boşluk doldurma okuması 3 ms'de döndü ve iki istatistik arka planda 5 sn içinde güncellendi.

Kayıttaki koşular için (iz yoktu): load-1'in imzası (gönderim en çok 304 ms, teslim 1.699 ms, tek boşluk doldurma ~1,7 sn) ve chaos-5'in
düğüm dökümü (gönderim isteği en çok 568 ms, fan-out en çok 1.515 ms, 33 boşluk doldurma) aynı mekanizmayla tutarlıdır; üç düğüm aynı
veritabanını paylaştığı için chaos-5'te hangi düğümlerin aynı anda beklediği o kayıtlardan ayrılamaz.

**Düzeltme.** Göç `M2AsyncStatistics`: `AUTO_UPDATE_STATISTICS_ASYNC ON` ve `ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = ON`
(`docs/data-model.md` "İstatistikler"). Eşiği aşmış istatistiğe ihtiyaç duyan ifade elindeki istatistikle derlenir; güncelleme arka
plan işidir. `yanki doctor` ayar kapalıysa uyarır. Uygulama kodu değişmedi; teslim yolundaki yeni ölçü (`member_load_duration`,
olay 1108) tanı içindir.

**Önce ve sonra** (madde 3'ün koşulları, yukarıda; süreler ms; işlemci 5 sn'lik örneklerin ortalaması / p95'i, bir mantıksal
çekirdeğin yüzdesi; bellek düğümün çalışma kümesi, kararlı pencerenin başı → sonu):

| Koşu | Ayar | Canlı teslim p99 / p99,9 / en çok | En yavaş alıcı p99 | Ack p99 fan-out / sohbet, en çok | Kararlı pencerede canlı dışı | Düğüm fan-out süresi en çok | Eşzamanlı güncelleme zinciri (en uzun bekleme) | Düğüm işlemci | Düğüm bellek | Karar |
|---|---|---|---|---|---|---|---|---|---|---|
| before-1 (ağır iz) | eşzamanlı | 45,44 / 1.592 / 2.352 | 47,94 | 42,66 / 39,84, 642 | 41.958 (%0,017) | 1.987 | 4 (2.077) | %537 / %569 | 1.053 → 1.241 MB | kaldı (ack p99, canlı dışı) |
| before-2 | eşzamanlı | 28,32 / 1.090 / 2.260 | 31,46 | 25,63 / 24,53, 334 | 3.996 (%0,0017) | 1.960 | 1 (1.815) | %531 / %564 | 1.042 → 1.221 MB | geçti |
| after-1 | zaman uyumsuz | 15,21 / 105,3 / 410,5 | 18,03 | 13,54 / 12,96, 401 | 11.988 (%0,0050) | 95 | 0 (2 arka plan güncellemesi, ifade beklemedi) | %544 / %578 | 1.045 → 1.260 MB | geçti |
| after-2 | zaman uyumsuz | 14,78 / 72,8 / 114,1 | 17,95 | 12,98 / 12,53, 111 | 0 | 91 | 0 (güncelleme tetiklenmedi) | %529 / %562 | 989 → 1.266 MB | geçti |

Dört koşuda da 0 kuyruk taşması, 0 atılan çerçeve, 0 `ResyncRequired`, 0 `RATE_LIMITED`, 0 gönderim hatası; üreteç gecikmesi p99
0,88–1,10 ms (%30–31 işlemci). SQL ortalama 0,67–0,70 mantıksal çekirdek. Düğüm boşluk doldurmaları: 8, 1, 4, 0.

**Eşik ve sonuç.** Duraklama için eşik: düğümün fan-out süresi ≥ 1 sn ya da duruş algılayıcının ≥ 100 ms'lik bir süreç duruşu.
Düzeltmeden sonra iki koşuda (40 dk kararlı durum) fan-out süresi en çok 95 ms, ayrı iş parçacığı hiç geç kalmadı; after-1'de iki
istatistik güncellemesi (ısınmada ve kararlı durumda) zaman uyumsuz yapıldı ve tetikleyen ifadeler beklemedi; after-2'de eşik
geçildiği halde (sonradan ~980 bin değişiklik) güncellemeyi tetikleyen bir derleme olmadı. Düzeltmeden önce iki koşuda beş duraklama
vardı, beşi de eşzamanlı güncelleme zinciriydi. Düzeltmenin gösterilen etkisi fan-out süresinin 1–2 sn'lik en çoklarının
kalkmasıdır. Önce/sonra farkının p99'lardaki kısmı (ack p99 25,6 → 13,0–13,5 ms, canlı teslim p99 28,3 → 14,8–15,2 ms; before-2
ile after-1/2) gözlemdir, nedeni **gösterilmedi**: before-2'nin kararlı durumunda tek bir eşzamanlı güncelleme zinciri vardı (~1,8 sn;
izdeki bütün `auto_stats` olayları 50 ms süzgeci olmadan sayıldı, eşzamanlı güncellemelerin öteki 23'ü koşunun ilk ~30 sn'sinde,
ısınmada, toplam 40 ms'dir). ~700 gönderim/sn'de 1,8 sn kararlı durumun ~840 bin gönderiminin ~%0,15'ine (~1,3 bin) dokunur; p99'u en
yavaş %1 belirler ve before-2'nin izinde 300 ms ve üstü bir gönderim yoktur. İz oturumu üç koşuda aynıydı (yalnız dosya yolu farklı).
Koşu sırası, ısınma ve veritabanının koşudan koşuya büyümesi (her koşu ~0,92M gönderim ekler) dışlanmadı.

**16 ve üstü mantıksal işlemci.** Düğüm bu koşularda 16 mantıksal işlemci gördü (ölçüldü). Düzeltme SQL'in bir veritabanı ayarıdır ve
düğümün işlemci sayısına bağlı değildir; SQL tarafında davranış belgelenmiş davranıştır (ölçülmedi): zaman uyumsuz ayarda sorgu
güncellemeyi beklemez, eşik satır sayısından gelir, güncellemenin süresi örneklenen satırla büyür (500M satırda daha uzun), yani
gerçek bir sunucuda eşzamanlı ayarın beklemesi kısalmaz, büyük tabloda uzar.

**Açık kalan.** (1) after-1'de bir kez ~1 sn boyunca sıcak kanalın gönderimleri 0,25–0,39 sn sürdü (izde 300 ms ve üstü 17 gönderim,
bitişleri 01:17:16,711–17,276; before-2'de 300 ms ve üstü gönderim yok). `messages`'ın zaman uyumsuz istatistik işi 17,155'te
kuyruğa girdi ve 17,457'ye kadar sürdü (301 ms): uç işten ~0,3–0,75 sn önce başladı ve işle örtüştü. İz, işi kuyruğa koyan derlemenin
ne zaman başladığını göstermez (17,153'te "Statistics changed" nedenli bir yeniden derleme var; ilk derlemeler izde yok), bu yüzden
istatistikle bağı **ne gösterildi ne dışlandı**; o anda düğümde GC duraklaması yok, 16,175'te 12 ms'lik bir dosya büyümesi var. Canlı
teslimin en çoğu 410 ms bundandır. Benzer gönderim uçları düzeltmeden önce de vardı (kayıtta ack en çok 304 ms). Nedeni bulunmadı. (2) Düğümde her
~30 sn'de bir 74–115 ms'lik bloklayan 1. kuşak GC duraklaması var (24 dk'da ~9–11 sn toplam duraklama); canlı teslimin ~100 ms'lik
uçlarını (kayıttaki load-2/3'ün en çoğu ~106 ms) bu açıklar, ölçütlerin altındadır, düzeltilmedi. (3) Kaos kümesinde (üç düğüm,
dalgalar, yakalama okumaları da `messages` üzerinde derlenir) etki madde 4'ün yeni kümesinde görülecek.

### `MultiNodeSeamTests` yüz gönderen testi (karar 7)

**Gözlenen.** Bir tam tümleşik test koşusunda (341 test, 30 sn, test sınıfları paralel) bir gözlemci bağlantısı 500 mesajı toplarken
`ResyncRequired` aldı; gönderimlerin ack'leri boşluksuzdu. Logu yoktur (test kümesinin klasörü test sonunda silinir).

**Yeniden üretme: yapılamadı.** Aynı test tek başına 30 kez, tek başına 2 mantıksal işlemciye sıkıştırılmış süreçte 10 kez, tam tümleşik
koşuda 15 kez ve tam tümleşik koşu 4 mantıksal işlemciye sıkıştırılmışken 10 kez koştu (toplam 65): hiç düşmedi. Son durumda başka
zamanlamaya duyarlı testler düştü (4 koşuda birer test), bu test düşmedi. Bilgi düzeyinde loglanan tek başına iki koşuda hiçbir
düğümde kuyruk taşması ya da boşluk doldurma uyarısı yoktu.

**Bulgu 1 ile aynı neden mi: gösterilemedi, olası değil.** Test sınıfı kendi boş veritabanını kurar; `messages` test boyunca birkaç
yüz satırdır, eşzamanlı bir istatistik güncellemesi orada tabloyu saniyelerce taramaz (ölçülmedi). Gözlemcinin `ResyncRequired`
alabileceği yollar üçtür: gözlemcinin kendi kuyruğunun taşması (256 çerçeve; okuyucusu ya da düğümün yazıcısı durmalı), boşluk
doldurmanın başarısızlığı ya da sınırı aşması, üye listesinin okunamaması (bu testte bağlantı zaman aşımı 3 sn, yeniden deneme yok,
komut zaman aşımı 5 sn; paralel bir test koşusu aynı LocalDB örneğini yüklerken). Hangisinin olduğu elimizdeki tek kayıttan
ayrılamaz. Testin bir özelliği not edilir: gönderen bağlantılar beşinci ack'ten sonra okumayı bırakır, konuşmanın kalan çerçeveleri
onların kuyruğunda birikir; bu yalnız o bağlantının kendi kuyruğunu taşırabilir, gözlemcileri etkilemez. Testin hata iletisi artık
gelen çerçeveyi (kapsamlı ya da tam resync) ve zamanı yazar; bir sonraki düşüşte yol oradan ayrılır. Ürün değiştirilmedi.

### Bulgu 2: yeniden bağlanma dalgasında oturum araması (2026-11-30)

**Gözlenen.** chaos-2'nin öldürme 1'inde (SQL fiziksel çekirdek 6–7'de, 4 mantıksal) n0'ın 5.000 istemcisi sıradaki uca, n1'e
döndü. Olay dosyasından yeniden kuruldu: 4.796'sı n1'de `Welcome` aldı (0,07–3,50 sn), 204'ünün `Hello`'su n1'de oturum araması
2.000 ms'de bitmediği için çerçevesiz kapandı, bu istemciler geri çekilmeyle n2'ye gitti ve `Welcome`'ı 3,81–5,29 sn'de aldı (40'ı
5 sn'nin üstünde). n1'de `Welcome` almış 181 istemcinin kurtarma `/sync`'i 3,99–4,93 sn'de 503 döndü. 5 sn'yi aşan 1.574 üreteç
istemcisinin 1.534'ü n1'de zamanında `Welcome` alıp oynatmayı geç bitirenlerdi (en geç 7,04 sn), 40'ı n2'ye geçenlerdi.

**Koşullar (tanı koşuları).** chaos-2'ninkiler: üç düğüm (Release, `api`, mesh açık, `ws`, ölçü aleti dökümü açık), maskeler
üreteç fiziksel 0–5 / SQL 6–7 / düğümler 8–10, 11–13, 14–15; 15.000 üreteç istemcisi ve 30 kanarya, madde 3'ün trafiği; ısınma 2 dk,
kararlı durum 20 dk, `--kills 6`, öteki seçenekler aracın varsayılanı. Yolcular koşmadı (`chat-probe` bu çalışma ağacında
derlenmemişti; 20 istemcidir). Veritabanı yeniden tohumlandı (50M mesaj, 15.050 kullanıcı, 10,7 dk). Her koşudan önce bir dakikalık
toplam işlemci ortalama %3,3–3,6, en çok %9,3–13,6 (bizden süreç yok; en çok işlemci alan masaüstü yardımcı süreçleri);
laboratuvar VM'leri açık. Üreteç her iki koşuda da madde 4'ün kayıtlı koşularındaki gibi doydu (gecikme p99 9,57 ve 8,15 ms);
koşular tanı içindir, kayda geçmez. SQL tarafında ayrı bir örnekleyici saniyede bir süreç başına SQL oturumlarını, çalışan ve
bekleyen istekleri, 5 sn'de bir `sys.dm_exec_query_stats`'ı okudu.

**Yeniden üretme: altı öldürmede olmadı.** Düzeltmeden önceki koşuda (before) altı öldürmenin hiçbirinde `Hello` geri çevrilmedi,
`/sync` 503 almadı, `RATE_LIMITED` yoktu; yeniden bağlanma en çok 4,38 sn, `/sync` en çok 10,98 sn. Ölçü aletleri en kötüsünde
şunu gösterdi (iki dalga alan, 2 çekirdekli n2; dökümü son başlatmasından, öldürme 3 ve 6'nın dalgaları):

- **İki saniye nereye gidiyor: bağlantı beklemesine.** Oturum araması p99 362 ms, en çok 410 ms; bunun bağlantıyı almak olan kısmı
  p99 332 ms, en çok 346 ms. Uçuşta en çok 256 arama (Hello sınırının kendisi). SQL'de aramanın ifadesi dalga başına 5.010 kez koştu,
  ortalama 0,03 ms CPU ve 0,03–0,09 ms süre: ifade ve SQL içindeki bekleme aramanın binde birini bile tutmuyor; düğüm durmadı (duruş algılayıcının
  dalgalardaki en uzun duruşu 102–135 ms).
- **Bağlantı neden bekletiyor: havuz dalgada yüzlerce yeni fiziksel bağlantı açıyor.** Dalgayı alan düğümün SQL oturumları öldürmeden
  sonraki birkaç saniyede 79 → 336, 28 → 386, 26 → 211, 34 → 270 (+185…+358) oldu; her yeni fiziksel bağlantı bir SQL girişidir. Tek
  istisna öldürme 5'tir: aynı düğüm bir önceki dalgadan kalan 211 boşta bağlantıyla dalgayı aldı (+2) ve en geç yeniden bağlanma
  3,04 sn oldu. Aynı mekanizma ayrıca ölçüldü (koşulardan sonra, aynı LocalDB örneği, kendi havuzuyla, `SELECT 1`): soğuk bir havuzda
  aynı anda 256 açılış SQL boştayken en geç 329 ms'de, SQL'in işlemcisi on iki işçiyle doldurulmuşken en geç 1.376 ms'de bitti; havuzda
  256 boşta bağlantı varken aynı 256 açılış SQL doluyken de 27 ms'de bitti. Yani bu koşuda aramanın süresi SQL'in yüküyle büyüyen
  giriş maliyetiydi, ifade değil. Ölçülen en kötüsü SQL doluyken 1.376 ms'dir, 2 sn'yi aşmadı; chaos-2'nin koşulunda (öldürmeden
  sonraki 30 sn'de SQL 4 mantıksal çekirdeğin 3,98'i) **ölçülemedi**: chaos-2'de arama ölçüleri yoktu.
- **Öldürmeden sonra SQL'i ne dolduruyor** (öldürmeden sonraki 10–12 sn, `sys.dm_exec_query_stats`; girişler bu sayıda yoktur): ifadeler
  toplam 14,0–16,0 sn CPU (öldürmeden önceki aynı süre 2,0–3,1 sn). Bunun 6,2–8,3 sn'si kurtarma `/sync`'i (4.010–5.263 çalışma, ortalama
  1,5 ms CPU), 2,3–5,3 sn'si oynatma okuması (1.421–6.125 çalışma, 0,9–1,6 ms), 0,14–0,18 sn'si oturum araması (5.010 çalışma). SQL
  sürecinin işlemcisi (5 sn'lik örnekler) dalgada 2,43–3,33 mantıksal çekirdeğe çıktı (maskenin izni 4); ifadelerin CPU'su ile süreçinki
  arasındaki fark girişleri de içerir, ayrı ölçülemedi.
- **Geri çevrilen istemci ne yapıyor, ne pahalıya geliyor** (chaos-2'den, yukarıda). Aramanın 2 sn'si dolunca bağlantı çerçevesiz
  kapanır (`internal error`, 1001); istemci olağan geri çekilmeyle (0,5 sn ±%20) listedeki sonraki uca gider, orada da önbelleği soğuk
  olduğundan yeni bir arama, yeni bir WS bağlantısı ve yeni bir oynatma yapar. İlk düğümde SQL'in işi (bağlantının girişi dahil)
  yapılmış ve boşa gitmiştir; ikinci deneme aynı dalganın daha yüklü anına düşer. 204 istemci 3,81–5,29 sn'de geri geldi. 181 `/sync`
  503'ü ise `Hello`'su aynı düğümde başarılı olmuş istemcilerdedir: o oturum önbellektedir, `/sync`'in SQL'e gitmesinin bu koşuda tek
  yolu önbelleğe güvenin düşmesidir (son başarılı oturum sonu yoklamasının başlangıcı 1 sn'den eski; yoklama ~750 ms'yi aşınca olur).
  Yoklama aynı havuzdan bağlantı alıyordu. chaos-2'de bunu doğrudan gösteren ölçü yoktu; bu nedenle önbelleğin neden kaçırıldığı
  (`absent`, `untrusted`) ve yoklamanın süresi düğümün dökümüne eklendi (`docs/realtime.md`). Bu bir döngüdür: dalga havuzu yığar,
  yığılma yoklamayı geciktirir, önbellek kullanılmaz olur, bağlı istemcilerin istekleri de SQL'e gider ve yığılmayı büyütür.

**Neden (çıkarılan mekanizma; chaos-2'nin aşımında gösterilmedi).** Önbelleği kaçıran her oturum araması kendi bağlantısını ana
havuzdan istiyordu. Dalgada bir düğüme saniyeler içinde 5.000 `Hello` gelir, aynı anda 256'sı arama yapar (Hello sınırı); havuzda o
kadar boşta bağlantı yoksa havuz eksik kalanları yeni fiziksel bağlantıyla, yani SQL girişleriyle açar. Girişin maliyeti SQL'in
işlemcisinden gelir ve dalgada SQL `/sync` ve oynatmayla zaten doludur; bekleme böylece ifadenin yüz katlarına çıkar. Gösterilen:
önce koşusunda bu bekleme aramanın en çok 410 ms'sinin 346 ms'siydi, ayrı açılış ölçümünde SQL doluyken 256 açılış en geç 1.376 ms
sürdü. İkisi de 2 sn'nin altındadır. chaos-2'de beklemenin `LookupTimeoutMs`'i bu yoldan aştığı **çıkarımdır**: o koşunun olay
dosyası 204 geri çevrilen `Hello`'yu, düğüm logu zaman aşımını gösterir; aramanın hangi aşamada beklediğini gösteren ölçü o koşuda
yoktu ve aşım bu oturumda yeniden üretilmedi (aşağıda, "Açık kalan"). Bu kayıtlarla dışlanmayan öteki adaylar: ifadenin SQL içinde
beklemesi (önce koşusunda aramanın binde birinden azını tuttu, ama SQL o koşuda 4 mantıksal çekirdeğin 3,33'ünü geçmedi, chaos-2'de
3,98'e çıktı) ve düğümün kendisi (önce koşusunda dalgalardaki en uzun duruş 102–135 ms; chaos-2'de duruş algılayıcı yoktu). Aynı
havuzda bekleyen oturum sonu yoklaması gecikince önbellek kullanılmaz olur; chaos-2'de yoklamanın süresi de ölçülmedi.

**Düzeltme** (`docs/identity-sessions.md` "Doğrulama"). (1) Önbelleği kaçıran aramalar o an bekleyen öteki aramalarla tek ifadede
toplanır (`SessionLookupBatcher`, `OPENJSON` ile token özeti başına bir indeks araması): tek arama beklemeden kendi ifadesini koşar,
düğümde en çok iki ifade aynı anda uçar, uçarken gelenler bellekte bekler ve sıradaki ifade hepsini alır (en çok 256). Dalganın
aramaları böylece düğüm başına en çok iki bağlantı ister, havuzu büyütmez. (2) Arama ifadeleri ve oturum sonu yoklaması ayrı bir
havuzdan açılır (aynı bağlantı dizesi, farklı `Application Name`): ana havuzdaki bir yığılma ne aramayı ne yoklamayı bekletir, önbelleğe
güven dalgada düşmez. Zaman aşımı, havuz boyutu ve Hello sınırı değişmedi; her arama yine çağrısından itibaren 2 sn ile sınırlıdır ve
aşan arama yine geçici hatadır. Ama aramanın dayanabildiği ifade süresi değişti: sınır bellekteki beklemeyi de içerir, iki ifade
uçarken gelen bir arama önündekini ve kendi ifadesini bekler, yani SQL'in bir ifadeyi en kötü ~1 sn'de yanıtlaması gerekir (eskiden
2 sn); hata alan bir ifade de içindeki bütün aramaları düşürür ("Açık kalan" (4)). Protokol ve istemci kuralları değişmedi.

**Önce ve sonra, aynı maske (üreteç 0–5 / SQL 6–7), altışar öldürme.** Süreler `t_kill`'den saniye; "yeniden bağlanma" `Welcome` +
`ReplayComplete`; "SQL oturumu" dalgayı alan düğüm sürecinin SQL oturumları, öldürmeden hemen önce → sonraki 12 sn'de en çok.

| Koşu | Geri çevrilen `Hello` / 503 `/sync` / `RATE_LIMITED` | Yeniden bağlanma p99 / en geç | `/sync` en geç | Arama en çok (bağlantı beklemesi) | Arama ifadesi dalga başına | SQL oturumu artışı | SQL işlemci tepe |
|---|---|---|---|---|---|---|---|
| before | 0 / 0 / 0 | 2,63–4,33 / 4,38 | 10,98 | 410 ms (346 ms) | 5.010 | +2 … +358 (en çok 28 → 386) | 2,43–3,33 |
| after | 0 / 0 / 0 | 2,35–3,45 / 3,49 | 10,74 | 97 ms (10,5 ms) | 154–543 | +3 … +87 (en çok 67 → 154) | 2,50–3,03 |

Çift dalgada daha kısa bir bağlantı beklemesini gösterir (bağlantı beklemesi en çok 346 → 10,5 ms, arama 410 → 97 ms, yeniden
bağlanma en geç 4,38 → 3,49 sn). Önce koşusu chaos-2'nin başarısızlığını üretmediği için çift, o başarısızlığın giderildiğini
göstermez; bu ancak aynı dalga yeniden üretilip düzeltmeyle ölçülürse gösterilir. Sonraki koşuda (after) her öldürmede 5.000
istemcinin hepsi ilk denemede geri geldi; önbelleğin güvensiz olduğu için kaçırılan arama 0
(`untrusted` 0), oturum sonu yoklaması en çok 92 ms. Dalga başına arama ifadesi 5.010'dan 154–543'e indi (CPU 0,14–0,18 sn'den
0,06–0,10 sn'ye); bir ifade en çok 161 token aldı, en uzunu 72 ms sürdü. n2'de arama p99 90,5 ms'dir ve bunun çoğu bellekteki
beklemedir (ifade p99 19 ms). Sayılar 5 ve 15 sn'nin altında kaldığı için SQL tavanının sınır olup olmadığı bu maskede sorulmadı;
SQL'in 5 sn'lik tepesi 4 mantıksal çekirdeğin en çok 3,03'üdür. İki koşunun öteki sonuçları: before `chaos-verdict`'te pencere dışı
boşluk doldurma payıyla (%0,0146 > %0,01) kaldı, after geçti (ikisi de yolcusuz, üreteç doymuş; kayda geçmez).

**Varsayılan maske (üreteç 0–3 / SQL 4–7), düzeltmeden sonra, iki koşuda altı öldürme** (aynı küme ve veritabanı, `--kills 3`,
kararlı 12 dk; önceki dakikanın toplam işlemcisi ortalama %3,4–3,5). Karşılaştırma madde 4'ün aynı maskedeki dokuz kayıtlı
öldürmesidir (chaos-3–5): yeniden bağlanma en geç 2,40–3,79 sn, `/sync` en geç 10,6–11,1 sn.

| Öldürme (dalgayı alan düğüm) | 1 (n2) | 2 (n0) | 3 (n1) | 4 (n0) | 5 (n2) | 6 (n1) |
|---|---|---|---|---|---|---|
| `Welcome` en geç | 2,78 | 2,33 | 2,62 | 2,35 | 2,68 | 2,29 |
| Yeniden bağlanma p99 / en geç | 3,96 / **4,00** | 2,41 / 2,49 | 2,48 / 2,63 | 2,60 / 2,72 | 3,04 / 3,14 | 2,20 / 2,31 |
| `/sync` en geç | 10,76 | 10,31 | 10,41 | 10,27 | 10,66 | 10,19 |

Geri çevrilen `Hello` 0, 503 `/sync` 0, `RATE_LIMITED` 0; `/sync` kayıttakinden kötü değil. Yeniden bağlanmada bir öldürme kaydın en
kötüsünü 0,21 sn aştı (4,00 > 3,79 sn; ikisi de 2 çekirdekli n2'nin aldığı dalga, kayıtta n2 dalgaları 3,30–3,79 sn). Aşım oynatma
kısmındadır: o dalgada `Welcome` en geç 2,78 sn'dir (kayıtta 2,32–3,21), arama bu kısımdadır; SQL'de o saniyelerde bekleyen isteklerin
çoğu `ASYNC_NETWORK_IO` (84 istek, SQL sonucu düğümün okumasını bekliyor) ve `LATCH_SH` (88) idi, yani 2 çekirdekli düğüm ve SQL içi
bekleme; ana havuz +138 büyüdü (oynatma ve `/sync`). Değişiklik oynatma yoluna dokunmadığı ve aynı düğümün öteki dalgası 3,14 sn olduğu için bu,
düzeltmenin sonucu sayılmadı; ama "kötü değil" de denemez: tek örnektir, nedeni ayrılamadı.

**HTTP: `/sync` ve geçmiş yavaşlamadı.** Her HTTP isteği aynı aramadan geçer. Tek düğüm (n0, aynı veritabanı), 15.000 bağlantı,
`yanki-cluster data` ile ısınma 30 sn, kararlı 2 dk, 16 kaynak adresi; önce ve sonra aynı komut (ms):

| Koşu | Geçmiş (500 istek/sn) p50 / p99 / p99,9 / en çok | `/sync` (625 istek/sn) p50 / p99 / p99,9 / en çok | Arama p50 / p99 (SQL'e giden 78,6 bin arama) |
|---|---|---|---|
| before | 0,764 / 2,405 / 15,98 / 45,9 | 1,420 / 4,511 / 7,16 / 32,1 | 0,16 / 32 |
| after | 0,786 / 2,099 / 5,40 / 27,3 | 1,452 / 4,515 / 7,53 / 31,2 | 0,25 / 35 |

İki koşu da geçti, hata 0. Önbelleği kaçıran tek bir arama ~0,09 ms uzadı (ifadeye bir iş parçacığı geçişi ve `OPENJSON`); istek
süresinde fark gürültünün içindedir. **Değişikliğin yolları:** `Hello` ve her HTTP isteğinin önbellek kaçağı, oturum sonu yoklaması.
Gönderim, fan-out, tarihçe okuması ve oynatma bu yolda değildir (WS isteği oturumu bağlantıda bir kez doğrular); madde 3'ün çifti
bu yüzden koşulmadı.

**Gerçek bir sunucuda.** Mekanizma çekirdek sayısına bağlı değildir: dalgada bağlantı ihtiyacı Hello sınırından (256) gelir, giriş
maliyeti SQL'in yükünden ve uzaklığından (ayrı makinede ağ gidiş-dönüşü, TLS ve Kerberos ile daha pahalıdır, ölçülmedi). Toplu ifade bu
ihtiyacı düğüm başına iki bağlantıya indirir. Ayrı havuz düğüm başına en çok üç bağlantı ekler (sunucuda üç oturum; boşta bağlantı iş
parçacığı tutmaz). Ürün varsayılanı değişmedi.

**Açık kalan.** (1) chaos-2'nin 2 sn'yi aşması bu oturumda yeniden üretilmedi; çıkarılan nedenin dayanağı önce koşusunun ölçüleri,
chaos-2'nin olay dosyası ve ayrı açılış ölçümüdür, düzeltmenin o aşımı kaldırdığı gösterilmedi. (2) chaos-2'nin 1.534 geç oynatmasının aynı havuz yığılmasından gelmesi olasıdır (oynatma
okuması da ana havuzdan bağlantı alır), gösterilmedi; bu oturumun dört koşusunda yeniden bağlanma en çok 4,00 sn oldu. Oynatma ve
`/sync` dalgada ana havuzu hâlâ +3…+138 bağlantı büyütüyor; ölçütü bozduğu görülmedi, düzeltilmedi. (3) Hello sınırı doluyken bekleme (`inbound.concurrency_wait`)
2 çekirdekli düğümde en çok 362 ms'dir; ölçütün altındadır. (4) **Lidere:** SQL yavaş ama ayaktayken (ifade 1–2 sn) toplu arama tek tek
aramadan önce zaman aşımına düşer ve düğüm geri çevirip istemciyi uç değiştirmeye iter, karar 6b'nin istemediği döngü; tek bir
ifadenin hatası en çok 256 `Hello`'yu birlikte düşürür. Bu durum hiçbir koşuda ölçülmedi. Önerilen değişiklik: sıradaki aramaların
kalan süresi uçan ifadelerin arkasında dolacaksa yeni bir ifade başlatmak (düğüm başına bağlantı sayısı o an ikiyi aşar) ya da her
ifadeyi üyelerinin en erken kalan süresiyle sınırlamak; ikisi de `Hello` yolunu değiştirir ve önce/sonra çifti ister. Kod
değiştirilmedi; bedel `docs/identity-sessions.md` "Doğrulama" 5'te yazılı.

### Açık kalanlar: madde 4'ün ikinci kümesi ne gösterdi (2026-11-30)

Sayılar "Madde 4: kaos, üç düğüm, ikinci küme"den (aracın kurallarıyla üç geçerli koşu, dokuz öldürme, varsayılan maskeler; chaos-3
rampadaki 503'lerle başarısız, denetimi 14.933 / 15.030 istemci) ve madde 3'ün ikinci kümesindendir.

- **Bulgu 1, açık kalan (1) ve (3): sıcak kanal sıçraması.** Düğüm duraklaması (fan-out ≥ 1 sn ya da duruş algılayıcıda ≥ 100 ms'lik
  süreç duruşu) aralıkların dışında görülmedi: duruş algılayıcı dökümlerde 0, loglardaki üç 101–118 ms'lik GC duraklaması dalgalarda.
  Ama 0,3 sn türü gönderim sıçraması iki kümede de vardır ve iki sınırı aştı: madde 3'ün load-1'inde send→ack p99 ve canlı dışı pay
  (load-1 geçerli ve başarısız, "Madde 3: yük, tek düğüm, ikinci küme"), madde 4'ün chaos-2'sinde pencere dışı boşluk doldurma payı (%0,0109; tek kümesi 17.000 ilk geliş). Eşzamanlı istatistik zinciri artık
  yoktur (göç); nedeni bulunmadı. Karar 6'ya göre **bulgu olarak geri gelir**.
- **Bulgu 1, açık kalan (2): GC.** Dökümlerde en uzun 81–88 ms, 100 ms'yi aşan yok; sınırların altında, değişmedi.
- **Bulgu 2, açık kalan (1): dalga kırılmadı; ama rampada `/sync` 503 aldı.** Dokuz dalgada geri çevrilen `Hello` 0, 503 alan
  kurtarma `/sync`'i 0, aralıkta `RATE_LIMITED` 0, arama zaman aşımı (sıra, bağlantı, ifade) 0; oturum araması en çok 234 ms.
  chaos-2'nin kırılması yeniden üretilmedi (bu kümenin SQL maskesi chaos-2'ninkinin iki katıdır, karar 5). Buna karşılık chaos-3'ün
  rampasında (500 bağlantı/sn, dalgadan hafif) 97 ilk `/sync` 503 aldı, aynı milisaniyede 32'ye varan patlamalar hâlinde, ikisi n1'de
  dördü n0'da altı anda ("Madde 4: kaos, üç düğüm, ikinci küme", Açık gözlemler). Lider kararı 3 (üçüncü blok): Bulgu 2 dalga için
  kapalıdır, rampadaki 503 ayrı bir bulgudur ("Bulgu 4: rampada `/sync` 503", aşağıda).
- **Bulgu 2, açık kalan (2): ana havuz.** Dalgayı alan sürecin SQL oturumları +4 … +170 arttı; ölçütü bozmadı, düzeltilmedi.
- **Bulgu 2, açık kalan (3): `Hello` sınırında bekleme.** 2 çekirdekli n2'de en çok 928 ms (chaos-2, n2'nin öldürme 2'den sonraki
  başlatması: yuvaya dönüş 2, kararlı durum ve öldürme 3'ün dalgası; döküm hangisinde olduğunu söylemez; m2-stab'ın ölçüsünde 362 ms);
  o başlatmanın aldığı dalgada (öldürme 3) yeniden bağlanma 4,09 sn, sınırın altında.
- **Bulgu 2, açık kalan (4): yavaş arama ifadesi.** Bir oturum araması ifadesi en çok 135 ms sürdü (212 token); 1 sn'ye yaklaşan bir
  arama ifadesi görülmedi, durum yine ölçülmedi. Dalgalarda başka bir yükleme 1 sn'yi aştı: üye listesi yüklemesi chaos-3'ün öldürme
  1'inin dalgasında en çok 1.094 ms (dört yükleme ≥ 1 sn; "En uzun dalga", yukarıda).
- **4,00 sn'lik dalga.** Tek örnek değildir: 2 çekirdekli n2'nin aldığı üç dalga 4,09–4,41 sn, öteki altısı 2,34–3,56 sn; fark
  oynatmadadır.

### Bulgu 3: gönderim duraksaması (2026-11-30, üçüncü adım)

**Gözlenen.** Madde 3'ün ikinci kümesinde gönderim yolu ara sıra 0,3–0,7 sn bekledi (load-1: düğümün gönderim isteği en çok 696 ms,
ack en çok 676 / 701 ms, 14 boşluk doldurma; load-3: en çok 496 ms), sohbet gönderimleri de sıcak kanal da; düğüm durmadı. Kayıtlar
ack ve teslimi yalnız dağılım olarak tuttuğu için yavaş bir gönderim zamana yerleştirilemiyordu.

**Ölçü aleti (kalır).** Düğüm her gönderimde bağlantı ve parti süresini ayrı ölçer (`yanki.data.connection_wait`,
`yanki.data.statement_duration`, `operation = append`); 150 ms'yi bulan gönderim olay **1092** ile loglanır: başlangıcı (UTC), iki
aşama ve partinin kendi SQL oturumunun beklemeleri (`sys.dm_exec_session_wait_stats`), saniyede en çok bir satır, aradakilerin sayısı
ve en yavaşının başlangıcıyla (`docs/realtime.md`). Üreteç raporu her akışta 100 ms ve üstü her ack'i amaçlanan anıyla yazar
(`streams.<akış>.slowAcks`, `docs/load-tools.md`). Sıcak yolun bedeli: gönderim başına bir zaman damgası (öteki ikisini `ChatSql`
zaten alır) ve iki histogram kaydı (dinleyici yoksa kayıt yok); bekleme okuması aynı bağlantıda bir gidiş-dönüştür, yalnız zaten
yavaş olan ve loglanan gönderimde (saniyede en çok bir) ve gönderimin sonucu döndükten sonra yapılır, yanıtı geciktirmez.

*Aşağıdaki koşular bu ölçü aletinin ilk hâliyle koştu* (inceleme bulguları F3 ve F6, düzeltme turu): eşik 100 ms idi ve bekleme
okuması sonuç dönmeden, yanıtın yolunda yapılıyordu (komut zaman aşımı 2 sn); gönderimin gövdesi ayrıca bir `async` sarmalayıcı ve
bir kapanış taşıyordu. Düzeltmeden sonra eşik 150 ms (aşağıdaki "Eşik"in duraksama tanımı; 100 ms düğümün kendi GC duraklamalarının
altındaydı ve olağan işletmede Warning satırı üretirdi), okuma yanıtın yolunun dışında (1 sn), sarmalayıcı kalktı. Bu yüzden b1 ve
a1'in 1092 satırları 100 ms eşiğiyle yazıldı ve ack'lerin en büyükleri, okumanın yapıldığı saniyelerde, okumanın bir gidiş-dönüşünü
içerebilir (a1'de 1092 satırı yoktur, okuma hiç yapılmadı; b1'de saniyede en çok bir gönderim). Ölçü aletinin gönderim başına payı
ne ilk ne son hâliyle ayrı ölçüldü: b1 de a1 de onu taşır, dalın öncesiyle karşılaştırma koşusu **yapılamadı** (bu turda yeni koşu
yok); son hâlinin payı ilkinden azdır (sarmalayıcı ve kapanış yok, bir zaman damgası az). Dördüncü adımın kümeleri son hâliyle koşar.

**Koşullar (tanı koşuları).** Kümenin kendi örneği (SQL Server 2025 Express LocalDB 17.0.4025.3), madde 3'ün koşulları: tek düğüm
(Release, `api`, mesh kapalı, `ws`, ölçü aleti dökümü açık), maskeler üreteç fiziksel 0–5 / SQL 6–7 / düğüm 8–15, 15.000 bağlantı,
`load-1k-0`'a 200 msg/s (50 gönderen) ve sohbet 500 msg/s, ısınma 2 dk; veritabanı madde 3'ün parametreleriyle yeniden tohumlandı
(50M mesaj, 15.050 kullanıcı, 12 dk), her koşu ~0,9M gönderim ekler. Dört koşu: **d1** (kararlı 20 dk, SQL izi ve engelleme
örnekleyicisi açık, kışkırtma yok), **p1** (kararlı 8 dk, iz açık, sekiz kışkırtma), **b1** ve **a1** (önce ve sonra: kararlı 20 dk,
iz yok, aynı sekiz kışkırtma). İz: Genişletilmiş Olaylar (40 ms ve üstü beklemeler kaynaklarıyla, 40 ms ve üstü kilit ve mandal
beklemeleri sayfa numarasıyla, 100 ms ve üstü ifadeler, istatistik, yeniden derleme, dosya büyümesi, denetim noktası); engelleme
örnekleyicisi 50 ms'de bir 30 ms ve üstü bekleyen görevleri, bekledikleri kaynağı, engelleyeni ve onun ifadesini okudu. Kışkırtma
kümenin örneğinde ayrı bir oturumdan, sabit anlarda: `CHECKPOINT` (1,2–1,6 sn sürdü), `UPDATE STATISTICS dbo.messages` (varsayılan
örnekleme, zaman uyumsuz işin yaptığının aynısı, sonra planlar geçersizleşir; 1,3–1,7 sn), p1'de ayrıca log dosyasının 64 MB
büyütülmesi (otomatik büyüme adımı). Her koşudan önce 30 sn'lik toplam işlemci ortalama %3,8–5,1, en çok %7,6–11,8 (bizden süreç
yok; en çok işlemci alan masaüstü yardımcı süreçleri); laboratuvar VM'leri açık (7 işçi süreci), boş bellek ~31–32 GB.

**Neden: gönderim partisinin her çalışmada tempdb'de oluşturduğu tablo değişkeni (gösterildi).** Parti `DECLARE @alloc TABLE (…)`
ile başlıyor ve konuşma satırını `UPDATE … OUTPUT inserted.last_seq, inserted.members_rev INTO @alloc` ile güncelliyordu. Tablo
değişkeni bir tempdb nesnesidir: parametreli bir partide (`sp_executesql`) her çalışmada tempdb'nin sistem tablolarına yazılarak
oluşturulur ve silinir, ilk satırı yazılınca ona bir sayfa ayrılır; burada saniyede ~700 kez, ve `OUTPUT … INTO` konuşma satırının
kilidi alındıktan sonra, transaction'ın içinde. Olağan anda bunların her biri mikrosaniyelerdir. SQL bir an yavaşlayınca (bir
denetim noktasının yazma patlaması, bir istatistik güncellemesi ve ardından gelen yeniden derlemeler) aynı anda uçan parti sayısı
artar, hepsi tempdb'nin aynı meta veri sayfalarının mandalında sıraya girer; sıcak kanalın satır kilidini tutan gönderim de onların
arasındadır, kanalın öteki gönderenleri bu kilidin arkasında bekler. Böylece birkaç milisaniyelik bir yavaşlama 0,2–0,5 sn'lik bir
duraksamaya büyür, sohbet gönderimleri de mandal sırasında etkilenir. Kanıt, standardın üç adımıyla:

- *Zamana yerleştirildi ve adlandırıldı* (d1, kışkırtma yok). 11:03:57,716–58,871'de 474 ack 100 ms'yi aştı (178 fan-out, 296
  sohbet; en çok 484,5 ms). Aynı aralıkta engelleme örnekleyicisi sıcak kanalın konuşma satırında (`keylock`, aynı satır) bir örnekte 46'ya varan
  `LCK_M_X` bekleyeni (30 ms ve üstü) gösterdi; sıranın başındaki oturum her örnekte `UPDATE dbo.conversations` ifadesinde, çalışıyor ve
  `PAGELATCH_EX` bekliyordu, baş her ~50 ms'de değişiyordu (her kilit sahibi ~40–60 ms tuttu). İz, 11:03:58,56–58,72'de 48 `PAGELATCH_EX`
  beklemesini (en uzunu 184 ms) aynı sayfada gösterdi: tempdb `2:1:189`, `sys.dm_db_page_info`'ya göre tempdb'nin `sysallocunits`
  sistem tablosu; bekleyenler partinin başındaydı (tablo değişkeninin oluşturulması) ya da `UPDATE … OUTPUT INTO @alloc`'taydı.
  Düğümün iki 1092 satırı aynı şeyi söyler: parti 130 ve 409 ms; oturumun beklemeleri `PAGELATCH_EX` 85 ms (10 bekleme) ve 149 ms
  (15), `LCK_M_X` 37 ve 223 ms. Isınmadaki daha büyük duraksama (10:56:24,9–25,5; 302 ack, en çok 716 ms) bir istatistik
  güncellemesiyle aynı anda başladı ve partinin başındaki oturumların tek bir `ACCESS_METHODS_HOBT_VIRTUAL_ROOT` mandalında ~0,5 sn
  beklemesiydi (76 bekleme ≥ 40 ms, en uzunu 495 ms); o mandalın hangi B-ağacına ait olduğu izde yoktur (gösterilmedi). d1'in kararlı
  durumunda zaman uyumsuz istatistik güncellemesi olmadı; 11:03:57,61'de bir denetim noktası ve 12 ms'lik bir log büyümesi vardı.
- *Kışkırtıldı.* b1'de (önce, iz yok) sekiz kışkırtmanın altısından hemen sonra bir yavaş ack kümesi başladı: dört `CHECKPOINT`'in
  üçü (391, 437, 410 ack; en çok 325, 307, 329 ms; küme kışkırtmanın başlangıcından 0,1–0,4 sn sonra), dört istatistik
  güncellemesinin üçü (40, 176, 46 ack; en çok 164, 220, 184 ms; güncellemenin bitişine doğru). Kışkırtmasız kümeler küçüktür (9, 3
  ve 4 ack; en çok 144 ms). p1'de (iz açık) iki `CHECKPOINT`'ten biri (768 ack, en çok 424 ms), üç istatistik güncellemesinden ikisi
  (29 ve 489 ack, en çok 177 ve 227 ms) küme verdi; üç log büyütmesi vermedi. Kümelerin izdeki imzası d1'inkidir: sıcak satırda
  `LCK_M_X` kuyruğu, başı `UPDATE dbo.conversations`'ta `PAGELATCH_EX`; partinin başında tempdb sayfaları (`2:1:116`, `2:1:97`) ve
  `HOBT_VIRTUAL_ROOT` mandalı. Tek bir dosyadan (b1'in olay 1092'si ve raporu, iz yok) okunan örnek: 11:45:56,990 `CHECKPOINT`;
  11:45:57,095–58,261 437 yavaş ack (en çok 307 ms); 1092 11:45:57,148'de başlayan 109 ms'lik parti, `PAGELATCH_EX` 99 ms (11 bekleme),
  11:45:58,168'de 103 ms, `LCK_M_X` 52 ms; aradaki en yavaşı 268 ms, 11:45:57,658'de başlamış.
- *Kaldırıldı.* Aynı kışkırtmalar (sekizi de çalıştı, süreleri öncekiyle aynı) düzeltmeden sonra a1'de **hiçbir** yavaş ack üretmedi:
  100 ms'yi aşan ack 0 (ısınma dahil), olay 1092 satırı 0, boşluk doldurma 0. SQL'in bekleme sayaçlarında koşu boyunca
  `PAGELATCH_EX` 1.361.403 beklemeden (310 sn) 4.624'e (1,5 sn), `PAGELATCH_SH` 990.503'ten (99,6 sn) 261'e indi: önce gönderim başına
  ~1,5 sayfa mandalı beklemesi vardı, tablo değişkeniyle birlikte gitti.

**Düzeltme.** Konuşma satırının güncellenmesi yeni `seq` ve `members_rev`'i aynı ifadede değişkenlere yazar (`SET @seq = last_seq =
last_seq + 1, @members_rev = members_rev`; tek satır, birincil anahtarla); tablo değişkeni ve `OUTPUT … INTO` kalktı
(`SqlChatMessageWriter`, `docs/data-model.md` "Gönderim partisi"). Partinin sırası, kilidi, transaction'ı ve sonuçları aynıdır:
`seq` yine konuşma satırının kilidi altında `last_seq + 1`'dir, üye olmayanda geri alınır (seq harcanmaz), tekrar gönderim özgün
`id` ve `seq`'i alır; bunları koruyan testler değişmeden geçer. Varsayılan, şema, protokol ya da ayar değişmedi. Yeni bir birim testi
partide tablo değişkeni, geçici tablo ve `OUTPUT … INTO` olmadığını sabitler (işlevsel testler bunu göremez).

**Önce ve sonra** (madde 3'ün koşulları, yukarıda; ikisi de aynı sekiz kışkırtmayla; süreler ms; işlemci 5 sn'lik örneklerin
ortalaması / p95'i, bir mantıksal işlemcinin yüzdesi; SQL beklemeleri koşudan önceki ve sonraki okuma arasındaki fark):

| Koşu | Ack p99 fan-out / sohbet | Ack p99,9 / en çok (fan-out) | 100 ms ve üstü ack | Canlı teslim p99 / p99,9 / en çok | En yavaş alıcı p99 | Canlı dışı ilk geliş | Düğüm gönderim isteği p99 / en çok | Parti p99 / en çok | Boşluk doldurma | Kışkırtmadan sonra küme | `PAGELATCH_EX` beklemesi | `LCK_M_X` beklemesi | Düğüm işlemci | SQL işlemci | Karar |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| b1 (önce) | 29,61 / 27,52 | 159,1 / 328,8 | 1.516 | 31,15 / 164,0 / 329,5 | 33,98 | 18.981 (%0,0079) | 13,45 / 328,1 | 12,34 / 327,1 | 7 | 6 / 8 | 1.361.403 (310,1 sn) | 2.674 (32,5 sn) | %537 / %580 | %63 / %70 | geçti |
| a1 (sonra) | 4,04 / 5,73 | 53,5 / 81,4 | 0 | 6,04 / 55,7 / 90,0 | 8,94 | 0 | 1,83 / 96,5 | 1,83 / 96,5 | 0 | 0 / 8 | 4.624 (1,5 sn) | 2.192 (6,4 sn) | %497 / %538 | %28 / %37 | geçti |

İki koşuda da 15.000 bağlantı, 200,00 / 500,00 msg/s, 0 hata, 0 zaman aşımı, 0 `RATE_LIMITED`, 0 `ResyncRequired`, 0 kuyruk taşması;
üreteç gecikmesi p99 1,14 / 0,98 ms, işlemcisi %30,3 / %29,5. `WRITELOG` iki koşuda aynıdır (~924 bin bekleme, 58 / 54 sn). Bağlantı
beklemesi en çok 85 / 77 ms. Düğümde en uzun GC duraklaması 86 / 87 ms, ayrı iş parçacığı hiç geç kalmadı. b1 sınırların altında
kaldı (ack p99 29,6 ms, sınır 30); kayıttaki load-1 aynı mekanizmayla 35,9 ms'ye çıkmıştı.

**Eşik.** Duraksama sayılan: düğümde 150 ms ve üstü bir gönderim isteği, ya da bir saniye içinde 100 ms ve üstü on ack. Gerekçe:
düğümün 16 yığınlı sunucu GC'si ~30 sn'de bir 73–102 ms'lik bloklayan duraklama yapar ve o an uçan her gönderimi sırasını
bozmadan bu kadar geciktirir (a1'deki en büyük gönderim isteği 96,5 ms ve ack 84 ms budur); 150 ms onun üstünde, b1'in en küçük
kışkırtılmış kümesinin en büyüğünün (164 ms) altındadır. Ack ve teslim p99'u bu eşikten bağımsız olarak yukarıdadır.

**Ortam mı, ürün mü.** Neden üründedir (partinin kendisi); kışkırtıcılar her SQL Server'da olur (denetim noktası, istatistik
güncellemesi). tempdb meta verisinin mandal sırası her baskıda vardır; üretimde tempdb'nin birden çok veri dosyası ayırma sayfalarının
(PFS, GAM, SGAM) sırasını azaltır, `sysallocunits` gibi sistem tablosu sayfalarınınkini azaltmaz; SQL Server 2019+'un bellek için
iyileştirilmiş tempdb meta verisi varsayılan olarak kapalıdır. Tam bir SQL Server'da ölçülmedi. LocalDB'nin 4 çekirdeği ve aynı
NVMe'yi paylaşan denetim noktası tetiği büyütmüş olabilir (gösterilmedi). Düzeltme ürünü tempdb'den bağımsız kıldığı için işletmeciye
bir ayar, bir `doctor` denetimi ya da önkoşul gerekmez.

**Kayıttaki koşular için** (izsiz): load-1 ve load-3'ün duraksamaları zaman uyumsuz istatistik güncellemesiyle aynı koşulardadır
ve ikinci kümenin SQL sayaçları (load-2/3'te koşu başına 1,3–1,4 milyon `PAGELATCH_EX`, `LATCH_SH`/`LATCH_EX` en uzun 165–180 ms)
bu mekanizmayla tutarlıdır; o koşuların her duraksaması için **gösterilmedi**. Bulgu 1'in açık kalanı (1) (after-1'de zaman uyumsuz
istatistik işiyle örtüşen 0,25–0,39 sn'lik gönderimler) de aynı imzadır, o da gösterilmedi.

**Açık kalan.** (1) Isınmadaki `HOBT_VIRTUAL_ROOT` mandalının sahibi bulunmadı; a1'in ısınmasında 100 ms'yi aşan ack yoktur.
(2) Silme partisi (`DeleteAsync`) ve üye ekleme (`SqlConversationWriter`) hâlâ tablo değişkeni kullanır; ikisi de seyrek yollardır,
değiştirilmedi. (3) GC duraklamaları (73–102 ms) M7'ye taşınmış gözlemdir; a1'deki en büyük ack'ler (81–84 ms) onlardır. (4) Önce/sonra
çifti birer koşudur; dördüncü adımın kümeleri sayıyı kışkırtmasız verir. (5) Ölçü aletinin gönderim başına payı ölçülmedi (yukarıda).

**Sözleşme testi `resume_live_gate_after_bound`** (inceleme bulgusu F8). Bu adımın ilk tam test koşusunda bir kez düşmüştü, iletisi
alınmamıştı. Düzeltme turunda iletisiyle yeniden üretildi, ve dalın da kusuru değildir: dalın tabanında (`0cdc223`, `main`) dört
koşuda dört, dalın ucunda altı koşuda altı kez düştü. İleti iki biçimdedir: bob'un oynatması c1'in `seq` 4'ünü oynatma yoluyla
getirdi (beklenen: canlı yol), ya da c2'nin `seq` 2'si c1'in `seq` 3'ünden önce geldi. İkisi de oynatmanın plan okumasının alice'in
`seq` 4'ü yazıldıktan sonra yapıldığını söyler (c1 için n = 2, c2 ile eşit, sıra kimliğe kalır). Neden testin eşzamanlamasıdır: bob'un
`barrier`'ı yalnız okuma döngüsünün `Hello`'yu geçtiğini söyler (`Pong`), oynatma ise ayrı koşar ve okumalarını henüz yapmamış
olabilir; fikstür alice'in gönderiminden önce sınırların okunduğunu varsayıyordu. Ürünün iki davranışı da protokole uygundur (sınırdan
önce yazılan oynatılır, sonra yazılan kapıdan canlı geçer). Düzeltme yalnız test koşucusundadır: bir oynatması duraklatılmış aktörün
`barrier`'ı oynatma duraklama noktasına varana kadar (en çok 10 sn) bekler (`FlowReplayPauses.WaitAtPausePointAsync`); fikstür ve ürün
değişmedi. Sonra: üç duraklatma fikstürü üç kez birlikte (3 / 3 geçti) ve `resume_live_gate_after_bound` 50 kez tek başına koştu,
50 / 50 geçti; tam test koşusu da geçti.

### Bulgu 4: rampada `/sync` 503 (2026-11-30, üçüncü adım)

**Gözlenen.** Madde 4'ün ikinci kümesinin chaos-3'ünde rampada (15.000 istemci, 500 bağlantı/sn, üç taze düğüm) 97 ilk `/sync`
503 aldı, aynı milisaniyede patlamalar hâlinde: n0'da 08:06:31,719'da 32 (her biri ~21 ms sürdü), 32,760'ta 15, 34,800'de 13,
35,722–35,723'te 11; n1'de 31,708'de 12, 32,738–32,739'da 14. İlk patlamadan sonrakiler 0,07–0,6 ms'de yanıtlandı; hepsi ilk
patlamadan sonraki 5 sn'nin içindedir ve sonra, istekler her saniye 167'lik patlamalarla gelmeyi sürdürdüğü hâlde, 503 yoktur.
Düğümün havuzu o anda hâlâ büyüyordu (n0'ın SQL oturumları 78 → 79 → 82).

**Elenen adaylar.** (b) Oturum araması partisinin düşmesi: arama hatası 503'ü kimlik doğrulama katmanında verir ve olay 2109'u
(Warning) yazar; chaos-3'ün üç düğüm logunda 2109 yoktur, ve rampada `/sync` aynı düğümde `Hello`'dan sonra geldiği için oturumu
önbellekten alır. (c) `/sync` yolunda paylaşılan bir yükleme: yoktur; `/sync` istek başına tek ifadedir (`ReadSyncAsync` →
`ChatSql.RunAsync`), istekler arasında paylaşılan tek şey düğümün ana bağlantı havuzudur. SQL'de o aralıkta kilitlenme ya da hata
olayı yoktur (`system_health`, inceleme). Kalan aday (a): havuzun hatası.

**Neden, ne kadarı gösterildi.** Üç parça vardır ve kanıtları farklıdır (düzeltme turunda, inceleme bulgusu F2 ile yeniden yazıldı):
(i) *Yükseltici, SqlClient havuzunun engelleme süresi: kışkırtmada gösterildi ve kaldırıldı.* (ii) *chaos-3'teki rolü: imzadan
çıkarıldı, gösterilmedi*; o koşuda hiçbir neden loglanmadı. (iii) *Onu tetikleyen ilk başarısız açılış: bulunamadı.* SqlClient
(`Pool Blocking Period=Auto`, Azure SQL dışındaki sunucuda engelleme açık) bir fiziksel bağlantı açılışı başarısız olunca hatayı
havuzda tutar: o an yeni bağlantı bekleyen her istek aynı hatayı birlikte alır ve sonraki 5 sn (art arda hatalarda 60 sn'ye kadar
ikiye katlanır) yeni bağlantı gereken her istek SQL'e gitmeden aynı hatayla döner; boşta bağlantı bulan istek etkilenmez. chaos-3'ün
zaman imzası buna uyar: bekleyenlerin ortak patlaması (~21 ms), sonra 5 sn boyunca milisaniyenin altında dönen patlamalar ve ardından
hiçbir şey; ama uyum bir zaman imzasıdır, chaos-3'ün kendi kaydı değil. **İki düğümlü rastlantı:** n0 ve n1 ayrı süreçlerdir, ayrı
havuzları vardır; ikisinin ilk hatası 11 ms arayla geldi (n1 31,708, n0 31,719). Havuzun engellemesi bir düğümün içinde yayar, iki
düğümü birlikte düşüremez: iki havuzda neredeyse aynı anda bir açılış başarısız oldu. Bu, istemcinin değil sunucunun (SQL ya da
makine) tarafında ortak bir olayı gösterir, ve böyle bir olay `NeverBlock`'ta da her düğümde aynı anda birden çok açılışı
düşürebilirdi. Kışkırtma kanıtı, kümenin kendi LocalDB örneğinde tek bir yeni fiziksel girişi reddeden bir oturum açma
tetikleyicisiyle (havuzdan yeniden kullanılan bağlantıların girişi sayılmaz, `EVENTDATA` `IsPooled`; tetikleyici her denemeden sonra
kaldırıldı):

- *Tek başına havuz* (ayrı bir istemci süreci, aynı SqlClient 6.1.7, saniyede bir 167 eşzamanlı istek, soğuk havuz, ilk yeni giriş
  reddedildi): `Auto`'da beş denemede de ilk saniyenin 166–167 isteği aynı hatayı 7–68 ms'de birlikte aldı ve sonraki dört saniyenin
  her birinde 166–167 istek 0,02–0,9 ms'de düştü (deneme başına 830–1.002 hata); `NeverBlock`'ta beş denemede de 1 hata (reddedilen
  isteğin kendisi), öteki istekler kendi bağlantılarını açtı.
- *Düğümde, rampada* (`yanki-cluster chaos --kills 0`, aşağıdaki koşullar, rampanın 12. saniyesinde ana havuzların ilk yeni girişi
  reddedildi): düzeltmeden önce üç denemede tek düğümde 224, 243 ve 133 ilk `/sync` düştü; ilki 47–65 ms'de, kalanlar 0,07–1 ms'de,
  aynı milisaniyede patlamalar hâlinde, ilk hatadan sonraki 4,0–5,0 sn içinde. Düzeltmeden sonra beş denemede her seferinde 1
  (reddedilen isteğin kendisi). Tetikleyicinin reddi SQL 17892 (sınıf 14) olarak gelir; bu geçici sayılmadığı için deneylerde
  yanıt 503 değil 500'dür. chaos-3'teki ilk hata geçici sınıftaydı (503); numarası o koşuda loglanmadı.

**Bulunamayan: ilk başarısız açılış.** chaos-3 koşullarına yakın 30 rampada (aşağıda) yeniden üretilmedi: 29 geçerli rampada 0
`/sync` 5xx, 0 olay 1091, SQL'in bağlantı halka tamponunda (`RING_BUFFER_CONNECTIVITY`) hata kaydı 0 (bir rampa aracın port
çakışmasıyla geçersizdir, ürünle ilgisi yoktur). İlk hatanın ne olduğu (adlandırılmış kanal, giriş, sunucu) **gösterilmedi**;
bir sonraki seferde düğüm onu adlandırır: 503 veren her uç nokta, WebSocket isteği ve oynatma okuması nedeni olay 1091 ile loglar
(aşama `connection`/`statement`, tür, SQL hata numarası ve sınıfı, süre; saniyede bir satır, aradakilerin sayısı;
`docs/operations.md` "Sorun giderme"). Bağlantı aşamasında 1 ms'nin altında süren hata havuzun tuttuğu hatadır. Sunucu tarafını
düzeltme turundan beri kaos aracının kendisi saklar: kümenin kendi LocalDB örneğindeki her kaos koşusu SQL'in bağlantı halka
tamponunu ve hata günlüğünü koşu klasörüne yazar (`sql-connectivity.txt`, `docs/load-tools.md`); ilk turun rampalarında bunu yalnız
ayrı bir betik okuyordu. Bir sonraki sefer iki tarafta da adlandırılır.

**Düzeltme.** Host, bağlantı dizesinde yazılı değilse `Pool Blocking Period=NeverBlock` koyar (`SqlConnectionPoolDefaults`; ana
havuz ve oturum denetimi havuzu ikisi de; `docs/configuration.md`). Bir açılış hatası artık yalnız kendi isteğini düşürür:
kışkırtmada 224 / 243 / 133 → 1 / 1 / 1 / 1 / 1. chaos-3'te bunun ne kadarını kaldırdığı **gösterilmedi**: yükselticinin orada
çalıştığı çıkarımdır, ve iki düğüm kendi ilk hatasını aldığı için düzeltmeyle en az iki istek kalırdı; yukarıdaki ortak olay her
düğümde birden çok açılışı düşürdüyse daha fazlası. Bulgu 4 bu yüzden **açıktır** ve karar 6(b)'nin "503 alan `/sync` olmamalı"
sözü sağlanmadı; üçüncü kümeler 503'ü yeniden görürse olay 1091 ve `sql-connectivity.txt` nedeni adlandırır. Oturum denetimi havuzu
için de önemlidir: orada tek bir başarısız açılış 5 sn boyunca her toplu aramayı, yani dalgadaki her `Hello`'yu düşürebilirdi (ikinci
blok kararı 2'nin aradığı kırılma); bu ölçülmedi. Zaman aşımı, havuz boyutu ve yeniden deneme değişmedi. **Bedel** (lider kararı;
ölçülmedi, düzeltme turunda yeni koşu yapılmadı): SQL gerçekten erişilemezken her istek kendi açılışını dener ve hatayı
`Connect Timeout` içinde alır, engellemede hemen alırdı: mesh düğümünde 4 sn, **tek düğümde SqlClient'ın 15 sn'si** (tek düğüm
`Connect Timeout`'u doldurmaz). SqlClient bir havuzun yeni bağlantılarını birer birer açar: yeni bağlantı gereken istekler bu
açılışların arkasında sıraya girer ve her biri en çok `Connect Timeout` bekleyip 503 alır; düğüm başına bekleyen istek sayısı bu
sürede birikir, oturum denetimi havuzunun `Hello` aramaları da aynı sırada bekler. Bunun "yavaşlar, kırılmaz" sayılıp sayılmadığı
ölçülmedi (SQL durdurulmuş tek ve mesh düğümünde bekleyen istek ve `Hello` davranışı). Sıcak yol: ayar yalnız SqlClient'ın açılış
hatası yolunda okunur, hatasız çalışmada davranış aynıdır; bu yüzden madde 3'ün önce/sonra çifti **koşulmadı** (gerekirse dördüncü
adımın kümesi sayıyı verir).

**Koşullar.** Kendi küme örneği (SQL Server 2025 Express LocalDB 17.0.4025.3), üç düğüm (Release, `api`, mesh açık, `ws`, ölçü
aleti dökümü açık), aracın varsayılan maskeleri; madde 4'ün tohum parametreleri ama **5.000.000 mesaj** (`/sync` mesajlara
dokunmaz; tohumlama 1,2 dk). Veritabanı küçük olduğu için arabellek baskısı chaos-3'ünkinden azdır (orada 15 GB'lık veritabanı, ~1,4
GB arabellek); ilk hatayı yeniden üretmemenin nedeni bu olabilir, **gösterilmedi**. Rampa başına: taze düğümler, 15.000 üreteç
istemcisi 500/sn (rampa 29,5–29,6 sn), 30 kanarya, ısınma 5 sn, kararlı 20 sn, öldürme yok; komut
`yanki-cluster chaos --kills 0 --required-kills 0 --warmup 5s --duration 20s` (arka arkaya rampalarda açık port aralıkları dört
aralık arasında döndü). Her rampadan önce 15 sn'lik toplam işlemci ortalama %2,3–7,3, en çok %13,2 (bizden süreç yok); laboratuvar
VM'leri açık.

**Açık kalan.** (1) **Bulgu 4 açıktır** (liderin listesinde kalır): ilk başarısız açılışın nedeni ve iki düğümü 11 ms arayla
düşüren ortak olay bulunamadı (olay 1091 ve `sql-connectivity.txt` bir sonraki seferde adlandırır). (2) `/sync`, açılışında geçici
olmayan bir SQL hatası alırsa 500 döner (deneylerdeki 17892); ürün davranışı değişmedi. (3) Bir koşunun her başarısız açılışı yine
bir `/sync`'i düşürür; karar 6(b)'nin "503 alan `/sync` olmamalı" sözü sağlanmadı, kalkması ilk hatanın nedenine bağlıdır.
(4) *Lider kararı:* `NeverBlock` varsayılanı ve yukarıdaki bedeli (tek düğümde 15 sn'lik sıra). (5) *Kaos aracının kuralı, karara
bağlandı* (inceleme bulgusu F1; `docs/m2-plan.md` §4, dördüncü blok kararı 3): araç ilk turda karşılanmayan her istemciyi ve yanıtsız her ilk `/sync`'i geçersiz sayıyordu; bu,
sunucunun geri çevirdiği ya da yanıtlamadığı `Hello` ve ilk `/sync`'i de geçersizliğe koyuyor, geçersizlik de aynı koşudaki gerçek
bir başarısızlığın önüne geçiyordu. Düzeltme turunda üreteç nedeni yazar ve araç nedene göre yargılar (`docs/load-tools.md`, "İlk
`/sync` ve denetimin kapsamı"): sunucunun hata yanıtı başarısızlık, bağlanma, taşıma ve `UNAUTHENTICATED` geçersizlik. İstemcinin
30 sn'si içinde yanıtlanmayan `Hello` ve ilk `/sync` **başarısızlıktır**: öneri olarak yazılmıştı, lider dördüncü blok kararı 3 ile
kural yaptı (gerekçe: düğüm bağlantıyı kabul etti ve 30 sn, 5 sn'lik yeniden bağlanma ve 15 sn'lik `/sync` sınırlarının üstündedir;
üretecin kendi duruşu ayrıca geçersizliktir); araç bunu zaten böyle yargılıyordu, kod değişmedi. Reddedilen seçenekler: hepsini geçersiz saymak (ilk tur; ürünün kırılmasını tekrarla gizler), hepsini başarısız
saymak (üretecin port çakışmasını ürüne yazar; m2-stab3'ün bir rampasında 13 ilk `/sync` böyle bitti). Kayıttaki dört kaos koşusunun
kararı değişmez: hiçbirinde karşılanmayan istemci, geri çevrilen `Hello` ya da yanıtsız ilk `/sync` yoktur; chaos-3'ün 97 503'ü iki
kuralda da başarısızlıktır. (6) *`RATE_LIMITED`'in yeri, karara bağlandı* (inceleme bulgusu F4; `docs/m2-plan.md` §4, dördüncü
blok kararı 4). Önceki durum: üçüncü blok kararı 1 ürün koşulu olarak
canlı yol dışı payı, kuyruk taşmasını ve `ResyncRequired`'ı sayar; `RATE_LIMITED`'i saymaz. Araçlar onu farklı yargılar: madde 3'te
(`yanki-wsload`) başarısız denetim, kaosta aralık dışındaysa ya da HTTP 429 ise geçersizlik (ikinci blok kararı 3). `docs/load-tools.md`
genel kuralı düzeltme turunda kararın listesine döndü ve bu farkı yazar. Öneri: `RATE_LIMITED`'i ürün tarafına almak (aşırı yükte
sunucunun bir isteği geri çevirmesidir) ve kaos aracını buna uydurmak. Karar öneriyi aldı: öldürme ve yuvaya dönüş aralıklarının
dışındaki WS `RATE_LIMITED` ve HTTP 429 iki araçta da geçerli koşuyu başarısız yapar, aralık içindeki sayım kuralı durur. Dördüncü
adımın başında kaos aracı buna uyduruldu (`RateLimitRule`; zamanı yerleştirilemeyen yanıtlar da, HTTP 429 gibi, aralık içinde
gösterilemediği için başarısızlıktır; `docs/load-tools.md` "Aralık içindeki `RATE_LIMITED`"); `yanki-wsload` zaten başarısız denetim
sayıyordu. İki kümede de aralık dışı, yerleştirilemeyen ya da HTTP `RATE_LIMITED` 0 olduğu için kayıttaki hiçbir karar değişmez.

**Dördüncü adımda (madde 4'ün üçüncü kümesi, `m2-step3` yapısı).** Üç kayıtlı koşunun ve iki provanın rampasında (her birinde 15.000
üreteç istemcisi ve 30 kanarya, 500 bağlantı/sn) ve dokuz öldürmenin dalgasında hata alan, yanıtsız kalan ya da geri çevrilen ilk
`/sync` ve `Hello` 0; üç düğüm logunda olay 1091 0; `sql-connectivity.txt`'de (ilk provada yazılamadı, araç düzeltildi: "Madde 4: kaos,
üç düğüm, üçüncü küme", Provalar) SQL'in bağlantı halka tamponunda koşu başından beri kayıt yok, hata günlüğünde yalnız veritabanının
açılış satırları. İlk başarısız açılış bu kümede görülmedi; adlandırılacak bir neden yoktur (dördüncü blok kararı 5'in "hiç görülmezse"
yolu). Lider 2026-11-30'da kapattı: "yükseltici kaldırıldı, ilk hata yeniden üretilemedi"; M7'nin izleme listesindedir
(`docs/m2-plan.md` §4, "Dördüncü adımın sonucu ve M2'nin kapanışı", karar 2).

## 500M tohumlama (2026-11-29, laboratuvar)

Madde 5'in veritabanı bir kez tohumlandı ve yedeklendi (`m2-e2e-seed`); madde 5'in bütün koşuları bu veritabanındadır (aşağıda).

- **Yer.** Laboratuvarın SQL Server 2022 Developer'ı (8 vCPU, 16 GB VM, `max server memory` 12.288 MB, başka projelerin sekiz
  veritabanıyla paylaşılan örnek; sahip birkaç saatlik yavaşlamayı kabul etti). Sunucu yalnız Windows kimlik doğrulaması kabul ettiği
  için `yanki-seed` test düğümü VM'inde makine hesabıyla koştu. Veritabanı: `RECOVERY SIMPLE`, uyumluluk düzeyi 160 (SQL Server
  2022'nin düzeyi; ürün SQL Server 2025'i, yani 170'i hedefler), RCSI açık, Query Store açık, veritabanı kapsamlı `MAXDOP = 4`; veri
  dosyası 140 GB, günlük 8 GB önceden boyutlandırıldı (tohumlama boyunca dosya büyümesi olmadı).
- **Plan** (`docs/load-tools.md`'deki 500M örneği, tohum 1): 20.000 kullanıcı, 2.948.461 konuşma (2.928.258 DM, 20.000 grup, 203
  kanal), 6.028.909 üyelik, kullanıcı başına üyelik en az 167 / p50 247 / p90 467 / p99 952 / en çok 1.146; 500.000.000 mesaj,
  konuşma başına p50 42 / p99 1.446 / en çok 2.000.000; 180 günlük geçmiş, son iki günün 5.557.159 mesajı araya karışık.
- **Süre: 114,6 dk, tek deneme, kesinti yok.** Kimlik, oturum, konuşma ve üyelik aşamaları ~45 sn; toplu mesaj yüklemesi
  494.442.841 satır ~50 dk (ortalama 164.694 satır/sn); gönderici indeksinin (`IX_messages_sender_id_client_msg_id`) sayfa
  sıkıştırmalı yeniden kurulumu 475 sn; son günlerin araya karışık eklemesi 5.557.159 satır ~55 dk (~1.650 satır/sn, satır başına
  bir rastgele konum); rapor.
- **Boyut** (tohumlama raporu; madde 5'in koşularından sonra aynı): `messages` 125.353 MB kullanılan (satır başına 263 B, bütün
  indeksleriyle). İndeks başına:

| İndeks | MB | B/satır | Derinlik | Yaprak sayfa | Doluluk | Parçalanma |
|---|---|---|---|---|---|---|
| `PK_messages` (`conversation_id, seq`) | 78.139 | 164 | 5 | 9.920.522 | %88,8 | %21,9 |
| `IX_messages_sender_id_client_msg_id` | 28.864 | 61 | 5 | 3.661.529 | %52,7 | %96,5 |
| `IX_messages_id` | 18.350 | 38 | 4 | 2.328.986 | %99,8 | %0,2 |
| `conversation_members` (iki indeks) | 987 | — | 4 | 125.643 | %99,1–99,9 | 0 |
| `conversations` | 503 | — | 3 | 64.183 | %98,3 | 0 |

  Veri dosyasının kullanılan kısmı 128.134 MB; veri:bellek oranı ~10:1 (12 GB'lık örnek sınırına göre). Kümelenmiş indeksin
  %88,8 doluluğu ve %21,9 parçalanması son günlerin araya karışık eklemesindendir (§6); gönderici indeksi rastgele konumlu
  eklemelerle %52,7'ye inmiştir.
- **Yedek.** `COPY_ONLY`, `CHECKSUM`, sıkıştırmalı: 128.268 MB veri 2,8 dk'da 78.826 MB'lık dosyaya. SQL veri biriminde boş alan
  tohumlama boyunca 141,9 GB, yedekten sonra 64,9 GB'tır (alt sınır 60 GB).

## Madde 5: veri (500M satır, 2026-11-29)

Ölçüt (`docs/m2-plan.md` §1.3 madde 5): geçmiş, açık döngü 500 istek/sn, p99 < 50 ms, soğuk ve sıcak önbellek ayrı; `/sync`
periyodik uzlaşma hızında ve madde 4'ün yeniden bağlanma dalgasının hızında p99 < 100 ms, üyelik sayısı en yüksek onda birlik
kullanıcı dilimi ayrıca. Tanımlar `docs/load-tools.md` "§1.3 madde 5"tedir; sürücü `yanki-cluster data`.

### Koşullar

| Kalem | Değer |
|---|---|
| Üreteç makinesi | 16 çekirdek / 32 iş parçacığı masaüstü işlemci, 127 GB RAM, NVMe; güç planı "Yüksek performans"; laboratuvar VM'leri açık (paylaşılan laboratuvar); işlemci maskesi verilmedi; üretecin işlemcisi koşularda tek çekirdeğin altında (%0,6–1,3 / 32), zamanlayıcı gecikmesi p99 0,40–3,39 ms |
| Makinenin başka yükü | Her koşudan önce bir dakikalık toplam işlemci: %2,3–4,6 ortalama; koşu sırasında %5,1–10,6 (üreteç ve VM'ler dahil) |
| Düğüm | Tek `yanki.exe` (Release, kendi içinde çalışan tek dosya), `Production`, `api` rolü, mesh kapalı, laboratuvarın test düğümü VM'inde: **2 vCPU, 4 GB**, Windows Server 2025, VM içinde güç planı "Dengeli"; makine hesabıyla (SYSTEM olarak zamanlanmış görev, normal öncelik) Windows kimlik doğrulamasıyla SQL'e bağlanır; düğümün işlemcisi VM içinde saniyede bir örneklendi. İşlemci maskesi verilemez (VM) |
| SQL | SQL Server 2022 Developer 16.0.1000.6 (RTM, CU yok), 8 vCPU / 16 GB VM, `max server memory` 12.288 MB; veritabanı uyumluluk düzeyi **160**, Query Store açık (`READ_WRITE`), RCSI açık, `MAXDOP = 4` (veritabanı kapsamlı), `SIMPLE`. **Ürün SQL Server 2025'i hedefler** (uyumluluk 170); bu sürüm ve düzey burada ölçülmedi |
| SQL örneğinin başka işi | Örnek başka projelerin sekiz veritabanını taşır. Koşular boyunca: başka veritabanlarında 6–16 kullanıcı oturumu (çoğu boşta), başka veritabanlarının dosya okuması koşu başına 0–103; SQL Server'ın işlemcisi (zamanlayıcı halka arabelleği, dakikalık) en çok %3 (geçmiş, periyodik) ve %10 (dalga), sistem boşta en az %88 |
| İşlemci maskeleri (§6) | Üreteç: **verilmedi**; laboratuvar koşularında üretece maske verilmedi ve üreteç 32 mantıksal çekirdeğin hepsini gördü (raporda `allottedCores` 32); işlemcisi tek çekirdeğin altında kaldı (yukarıda). Düğüm ve SQL: maske **verilemez** (ikisi de VM içinde koşar; lider kararı 3'ün kayıtlı sapması). Host'ta okunan işlemci düzeni (2026-11-30): SQL VM'i 8, düğüm VM'i 2 sanal işlemcili; ikisinde de rezerv %0, sınır %100, göreli ağırlık 100; NUMA ya da benzeşim sabitlemesi yok (host'ta 32 mantıksal işlemcili tek NUMA düğümü; hipervizörde VM başına benzeşim ayarı yoktur). Sanal işlemciler host'un bütün mantıksal işlemcilerinde laboratuvarın öteki VM'leriyle paylaşılır |
| Disk sınıfı (§6) | SQL VM'i ve düğüm VM'i 2. kuşak VM'lerdir; diskleri host'un NVMe SSD'sinde (tüketici sınıfı bir model) dinamik genişleyen VHDX dosyalarıdır ve aynı SSD'yi laboratuvarın öteki VM'leri de kullanır (host'ta okundu, 2026-11-30) |
| Yol | Üreteç → düğüm: aynı Hyper-V host'unda NAT'lı bir sanal anahtar, **`http` / `ws`** (TLS yok); tek kaynak adresi. Düğüm → SQL: aynı sanal anahtar, TDS şifreli |
| Veri | Yukarıdaki 500M tohumlama: 500M mesaj, 2,95M konuşma, 6,03M üyelik; indeks boyutu, derinliği ve doluluğu yukarıdaki tabloda (koşulardan sonra `yanki-seed report` aynı değerleri verdi) |
| Oturumlar | Koşu başına bir kez, bellekteki yeni bir koşu sırrıyla `yanki-seed sessions` (20.000 oturum) |
| Bağlantılar | Koşu boyunca üretecin tuttuğu boşta WS bağlantısı: sıcak geçmişte **12.000**, diğerlerinde **10.000** (aşağıda "Sınırlar"); HTTP istekleri bu istemcilerin belirteçleriyle |
| Hızlar | Geçmiş 500 istek/sn (yalnız geçmiş; imleçsiz son sayfa ve `beforeSeq` yarı yarıya, limit 50). `/sync` hızları 15k bağlantılı ölçüte göre `--rate` ile verildi: periyodik **25 istek/sn** (15.000 / 600 sn), dalga **625 istek/sn** (madde 4: 15.000 / 3 = 5.000 istemci / 8 sn) |
| Süre | Rampa 200 bağlantı/sn, ısınma 1 dk, kararlı durum 5 dk (geçmiş, dalga) ve 10 dk (periyodik) |
| Sıcak önbellek | Soğutma yok; istek rastgele istemcinin `/sync` listesindeki rastgele bir konuşmaya. Koşudan önce veritabanının arabellekteki sayfası ~1,2M (~9,4 GB) |
| Soğuk önbellek | Düğüm durmuşken veritabanı kapsamlı adım (`deploy/lab/Clear-YankiSqlCache.ps1`: `CHECKPOINT`, `OFFLINE`, `ONLINE`); her koşudan önce sayfa sayısı ~0,94–1,2M'den 82–290'a indi, düğüm başladıktan sonra koşudan hemen önce 409–586. Her geçmiş isteği başka bir konuşmaya (`--http-distinct`; ısınma dahil 198.100 farklı konuşma hazırlanır, 180.000'i kullanılır) |
| Ölçü aletleri | Düğümün dökümü her durdurmada alındı. Düğümde HTTP için SQL süre aleti yoktur; SQL tarafı bu veritabanının ifade istatistiklerinden (`sys.dm_exec_query_stats`, koşu öncesi ve sonrası farkı; rampanın ilk `/sync`'leri dahil), dosya okuma sayacından ve arabellek sayfa sayısından okundu |

### Sonuçlar (geçerli koşular)

Geçmiş (süreler ms; "SQL" sütunları geçmiş ifadesinin koşu boyunca ortalamasıdır; "fiziksel" ifadenin fiziksel okuduğu sayfa,
"dosya okuması" veritabanı dosyalarının G/Ç işlemi sayısıdır ve rampanın 10–12 bin `/sync`'ini de içerir):

| Koşu | Önbellek / bağlantı | p50 | p99 | p99,9 | en çok | VM işlemcisi ort. / p95 | düğüm süreci | SQL süre / işlemci | fiziksel sayfa / istek | mantıksal / istek | dosya okuması | okuma başına bekleme | sayfa (koşu öncesi) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| history-warm-1 | sıcak / 12.000 | 1,38 | **11,04** | 35,36 | 48,24 | %19,2 / %30,5 | %13,4 | 0,448 / 0,127 | 2,90 | 14,3 | 296.884 | 0,23 ms | 1.198.769 |
| history-warm-2 | sıcak / 12.000 | 1,32 | 4,23 | 22,50 | 37,30 | %19,2 / %30,5 | %13,5 | 0,384 / 0,121 | 2,73 | 14,2 | 252.471 | 0,23 ms | 1.198.682 |
| history-warm-3 | sıcak / 12.000 | 1,32 | 8,17 | 34,14 | 49,31 | %19,4 / %32,3 | %13,2 | 0,377 / 0,121 | 2,75 | 14,2 | 245.864 | 0,23 ms | 1.200.215 |
| history-cold-6 | soğuk / 10.000 | 1,16 | **3,81** | 16,08 | 26,70 | %19,0 / %30,6 | %12,8 | 0,235 / 0,101 | 4,92 | 13,9 | 129.224 | 0,55 ms | 409 |
| history-cold-7 | soğuk / 10.000 | 1,17 | 3,68 | 15,94 | 43,68 | %18,9 / %32,2 | %13,5 | 0,238 / 0,103 | 4,88 | 13,9 | 129.112 | 0,56 ms | 409 |
| history-cold-10 | soğuk / 10.000 | 1,16 | 3,67 | 15,78 | 37,49 | %19,1 / %30,5 | %13,4 | 0,236 / 0,100 | 4,89 | 13,9 | 129.278 | 0,70 ms | 586 |

Her geçerli geçmiş koşusunda ulaşılan hız 500,0/sn, 150.000 başarılı istek, 0 hata, 0 `RATE_LIMITED`. Soğuk koşularda okuma sayacı
(betiğin `-ReadsOnly` adımı, düğüm başladıktan sonra ve koşudan sonra) 108'den ~129.300'e çıktı: 180.000 geçmiş isteğine istek başına
0,72 G/Ç işlemi (ileri okuma; okuma başına ~65 KB) ve ifade düzeyinde istek başına 4,9 fiziksel sayfa; koşudan sonra veritabanının
~1,0M sayfası (7,8 GB) arabellekteydi.

`/sync` (süreler ms; "üst onda bir" üyelik sayısı 467 ve üstü olan istemcilerin isteği, adet ikinci sayıdır):

| Koşu | Hız | p50 | p99 | p99,9 | en çok | üst onda bir p99 / en çok (adet) | VM işlemcisi ort. / p95 | düğüm süreci | SQL süre / işlemci | mantıksal / istek | fiziksel / istek | SQL işlemcisi (dk, en çok) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| sync-periodic-1 | 25,00 | 3,49 | **11,94** | 30,62 | 38,97 | 14,07 / 32,63 (1.491) | %8,1 / %19,2 | %3,9 | 1,452 / 1,436 | 1.905 | 0 | %1 |
| sync-periodic-2 | 25,00 | 3,50 | 11,92 | 31,12 | 41,93 | **14,97** / 30,25 (1.458) | %7,5 / %19,2 | %3,3 | 1,453 / 1,437 | 1.907 | 0 | %3 |
| sync-periodic-3 | 25,00 | 3,55 | 11,88 | 32,37 | 35,85 | 14,36 / 22,52 (1.468) | %8,4 / %22,2 | %4,0 | 1,485 / 1,465 | 1.905 | 0 | %1 |
| sync-wave-3 | 625,00 | 2,10 | **5,03** | 10,31 | 65,84 | **6,36** / 53,70 (18.780) | %39,5 / %51,2 | %31,8 | 1,198 / 1,196 | 1.909 | 0 | %10 |
| sync-wave-4 | 625,00 | 2,08 | 4,95 | 8,68 | 46,88 | 6,29 / 41,43 (18.727) | %39,0 / %49,0 | %31,4 | 1,183 / 1,182 | 1.910 | 0 | %10 |
| sync-wave-7 | 625,00 | 2,07 | 4,96 | 9,02 | 34,08 | 6,29 / 34,08 (18.773) | %38,1 / %47,5 | %31,1 | 1,185 / 1,184 | 1.910 | 0 | %10 |

Her geçerli `/sync` koşusunda 0 hata, 0 `RATE_LIMITED`, kararlı durumda bağlı en az bağlantı = hedef. Düğümün dökümlerinde (her
koşu) gerçek zamanlı hata, kuyruk taşması ve atılan çerçeve yoktur (bu koşularda teslim yoktur); düğüm logunda uyarı olarak yalnız
TLS'siz uçta HTTP/2'nin kapalı olduğu ve kimlik anahtar halkasının yapılandırılmadığı (bu koşularda kullanılmaz) vardır. VM'de
boş bellek koşularda en az 1.602 MB, düğümün çalışma kümesi en çok 685 MB.

### Geçersiz koşular

Kayıtta 23 koşu vardır: 12 geçerli, 11 geçersiz. Geçersizlerin sayıları kaydedilmez; raporları `docs/m2-runs/item5/`'tedir.

| Koşu | Neden |
|---|---|
| history-cold-1 (12.000) | Soğuk adım çalışmadı: `Clear-YankiSqlCache.ps1` konsolsuz oturumda onay isteyip durdu (adım sonra `-Confirm:$false` ile çağrıldı; `-ReadsOnly`'nin de sorması düzeltildi); koşu sıcak önbellekle koştu. Ayrıca port tükenmesi: 2 bağlanma hatası (raporun geçersizlik nedeni budur) |
| history-cold-2, -3, -4 (12.000 bağlantı), -5, -8, -9 (10.000) | Port tükenmesi: koşu başına 1–8 bağlanma hatası |
| sync-wave-1, -2, -5, -6 (10.000) | Port tükenmesi: koşu başına 1–3 bağlanma hatası |

Ayrıca 12.000 bağlantılı ilk periyodik koşu, port koşulu yüzünden bağlantı sayısını düşürmek için **başlamadan** (düğüm ve üreteç
çalışmadan, ön dakika ölçülürken) durduruldu; sayısı yoktur. Port hatalarının türü, üretecin raporuna bu iş sırasında eklenen alanla (ölçümü değiştirmez) history-cold-8'den ve sync-wave-4'ten itibaren raporlandı
(`ports.connectFailuresByError`): hepsi `NoBufferSpaceAvailable` (WSAENOBUFS), her koşuda tek bir anda toplu (ör. rampanın 0,3., 4,1.,
19,2., 24,3. saniyesi), `AddressAlreadyInUse` yeniden denemesi 0. Koşu öncesinde host'tan düğüme hiçbir soket kalmayana kadar
beklemek (soğuk 10'dan itibaren; 105 sn) hatayı gidermedi.

### Karar

| Ölçüt satırı | Karar | En kötü geçerli koşu | Geçerli / geçersiz |
|---|---|---|---|
| Geçmiş, sıcak önbellek, 500/sn, p99 < 50 ms | **sağlandı** (kararlı durum 5 dk, 150.000 istek) | history-warm-1: p99 11,04 ms | 3 / 0 |
| Geçmiş, soğuk önbellek, 500/sn, p99 < 50 ms | **sağlandı** (kararlı durum 5 dk, 150.000 istek) | history-cold-6: p99 3,81 ms (istek başına 4,9 fiziksel sayfa, 0,72 G/Ç) | 3 / 7 |
| `/sync`, periyodik hız (25/sn), p99 < 100 ms | **sağlandı** (kararlı durum 10 dk, 15.000 istek) | sync-periodic-1: p99 11,94 ms; üst onda bir en kötüsü sync-periodic-2: 14,97 ms | 3 / 0 |
| `/sync`, dalga hızı (625/sn), p99 < 100 ms | **sağlandı** (kararlı durum 5 dk, 187.500 istek) | sync-wave-3: p99 5,03 ms; üst onda bir 6,36 ms | 3 / 4 |

Lider kararı 3'e (2026-11-30) göre madde 5'te kararlı durum veri sürücüsünün kuralıdır: 20 dk kuralı madde 3 ve 4'ün (WebSocket
yükü) kuralıdır, madde 5'in ölçütünde süre yoktur; geçmiş ve dalga hızı en az 5 dk, periyodik hız en az 10 dk koşar (`docs/load-tools.md`
"§1.3 madde 5"). 23 koşunun 12'si geçerlidir (11 geçersizin 10'u üreteç makinesindeki port tükenmesi, biri çalışmayan soğuk adım).
Sıcak ve soğuk geçmiş iki ayrı sınırdır (karar 4; aşağıda). Kayıtlı sapmalar (karar 3): SQL Server 2022, uyumluluk 160 (hedef 2025 /
170); 10.000–12.000 boşta bağlantı (hızlar 15 binin hızlarıdır; ölçüt bağlantı sayısı vermez); düğüm ve SQL sanal makinede olduğu için
maske verilemez (işlemci ve disk düzeni Koşullar'da). Sayılar sınırların 4–20 kat altındadır; sunucu donanımındaki sayılar M7'nin
istisnasıdır.

### Sayıyı ürün dışında ne sınırlıyor, ne sınırlamıyor

- **2 vCPU'luk düğüm doymadı.** VM'in toplam işlemcisi geçmişte ortalama %19, dalgada %38–40 (p95 en çok %51); hiçbir koşuda bir
  saniye bile %95'e ulaşmadı. Gecikme düğümün işlemcisiyle sınırlı değildir. SQL tarafı aynı ifadeler için: geçmiş ifadesi ortalama
  0,38–0,45 ms (sıcak) ve 0,24 ms (soğuk), `/sync` ifadesi 1,2–1,5 ms ve neredeyse tamamı işlemci (istek başına ~1.900 mantıksal okuma,
  fiziksel 0: üyelik ve konuşma tabloları ~1,5 GB'tır ve bellektedir). 500M satırın maliyeti geçmiş ifadesinde istek başına 2,7–4,9
  fiziksel sayfa ve 0,23–0,70 ms okuma beklemesi olarak görünür; istemcinin gördüğü p50 1,2–1,4 ms'nin geri kalanı düğüm ve yoldur.
- **Sıcak ile soğuk saf bir önbellek karşılaştırması değildir** (lider kararı 4: ikisi ayrı ayrı sınırın altında kalmalıdır, birbirinin
  önbellek karşılaştırması değildir; tanım bunu söyler, yeniden ölçülmez). İki evre konuşmayı farklı seçer: sıcakta istek rastgele istemcinin
  `/sync` listesinden rastgele bir konuşmaya gider; soğukta (`--http-distinct`) hazırlanan liste istemcileri sırayla dolaşıp her
  birinin listesinden sıradaki konuşmayı alır. Soğuk koşular istek başına daha çok fiziksel sayfa okuduğu hâlde (4,9'a karşı 2,7–2,9)
  SQL'de daha kısa sürdü (0,24'e karşı 0,38–0,45 ms) ve p99'u daha düşüktür. Ayrıca sıcak koşular 12.000, soğuklar 10.000 bağlantıyla
  koştu. "Sıcak" burada soğutma yapılmamış demektir: veri:bellek ~10:1 olduğu için sıcakta da istek başına ~2,8 fiziksel sayfa okunur.
- **Bağlantı sayısı 15.000 değil.** Üreteç tek kaynak adresinden tek uzak uca bağlanır (laboratuvarın sanal anahtarında host'un tek
  adresi; sistem ayarı ve adres eklenmez). Bu host'ta dinamik aralığın 16.384 portunun 2.260'ı Hyper-V ve başka bileşenlere ayrılmış
  durumdadır; 15.000 bağlantılı deneme koşusu 14.070 açık sokette 13.850 bağlanma hatası verdi. Bu yüzden bağlantılar 12.000, port
  hataları görülünce 10.000 oldu; hızlar 15k bağlantının hızlarıdır. Bağlantılar yalnız düğümün arka plan yüküdür (boşta, ping);
  `/sync`'in maliyeti üyelik dağılımından gelir ve üst onda birlik dilim tohumlama planındaki 467'den başlar.
- **Port hataları üretecin tarafındadır.** WSAENOBUFS bu host'ta ara ara, her seferinde birkaç bağlanmada birlikte görülür; geçersiz
  koşuların gecikmeleri geçerlilerle aynı aralıktadır ama kurala göre kayda girmez.
- **Yol ve sunucu.** Üreteç ile düğüm aynı host'un sanal anahtarındadır (ağ gecikmesi alt milisaniye; gerçek bir ağ yoktur) ve
  `http`'dir, TLS maliyeti yoktur. SQL Server 2022 / uyumluluk 160'tır, ürünün hedefi olan 2025 / 170 değil; örnek paylaşımlıdır ama
  koşular sırasında başka işi düşüktü (yukarıda).

### Kurallardan sapma ve açık noktalar

- **Kararlı durum 5 ve 10 dk'dır.** Lider kararı 3 ile bağlayan budur (yukarıda, Karar); `docs/load-tools.md` "Ortak kurallar" ve
  "§1.3 madde 5" buna göre yazıldı.
- Soğuk adımın `OFFLINE`/`ONLINE`'ı SQL Server belgelerine göre örneğin plan önbelleğini de temizler (§1.2); başka veritabanlarının
  arabelleğine dokunmaz. Paylaşılan örnekte bu doğrulanmadı.

## Çıkış kriteri §1.3 madde 3–5: satır başına durum (2026-11-30)

Kilometre taşı kararı liderindir (kapanış kuralı üçüncü blok kararı 8, dördüncü blok kararı 5'teki eklemeyle): **lider 2026-11-30'da bu
tabloyla M2'yi kapattı** (`docs/m2-plan.md` §4, "Dördüncü adımın sonucu ve M2'nin kapanışı"). Madde 3 ve
4'ün satırlarını `m2-step3` yapısının üçüncü kümeleri kapatır (dördüncü blok kararı 6); ikinci ve ilk kümeler tarih olarak yukarıda
durur. "En kötü" bir koşu kümesinin geçerli koşularının en kötüsüdür (lider kararı 1). Satır başına tek karar, üçüncü blok kararı 1 ve
2'ye ve dördüncü blok kararları 3 ve 4'e göre: ürün koşulunun aşılması geçerli bir koşuyu başarısız yapar, geçersiz yapmaz; kayıp ve
10 sn satırlarını yalnız denetimi bütün istemcileri kapsayan koşular kapatır. Ayrıntı ilgili bölümlerin "Karar"ındadır.

| Madde | Ölçüt satırı | Durum | En kötü sayı | Koşular (geçerli / başarısız / geçersiz; madde 5: geçerli / geçersiz) | Yer |
|---|---|---|---|---|---|
| 3 | 15k bağlantı, ≥ 20 dk kararlı durum, tohumlanmış veritabanı (boyutu kayıtlı) | sağlandı | kararlı durumda en az 15.000 bağlantı, 1.200 sn; 50M mesaj | 3 / 0 / 0 | "Madde 3: yük, tek düğüm, üçüncü küme", Karar |
| 3 | 1k üyeli kanala 200 msg/s ve arka planda sohbet | sağlandı | 200,00 / 500,00 msg/s, her koşu | 3 / 0 / 0 | aynı yer |
| 3 | Fan-out p99 < 150 ms | sağlandı | 7,28 ms (load-2; en yavaş alıcı p99 10,90 ms) | 3 / 0 / 0 | aynı yer |
| 3 | send→ack p99 < 30 ms | sağlandı | 4,92 ms (load-2, fan-out; sohbet 6,67 ms) | 3 / 0 / 0 | aynı yer |
| 3 | Ürün koşulları: 0 `ResyncRequired`, 0 kuyruk taşması, canlı yol dışı ilk geliş ≤ %0,01, 0 `RATE_LIMITED` ve HTTP 429 (dördüncü blok kararı 4) (ölçüm koşulları, hız ±%1 ve üreteç doymamış, geçerliliktir: her koşuda sağlandı) | sağlandı | her koşuda hepsi 0 (canlı dışı ilk geliş 0) | 3 / 0 / 0 | aynı yer |
| 4 | Üç düğüm, 15k bağlantı üçe dağılmış, madde 3'ün trafiği, ≥ 3 öldürme, kanarya ve sıcak gönderen yerleşimi | sağlandı | her koşuda 3 sayılan öldürme, dağılım 5.000/5.000/5.000, yerleşim sağlandı | 3 / 0 / 0 | "Madde 4: kaos, üç düğüm, üçüncü küme", Karar |
| 4 | Her öldürmede `Welcome` + oynatma ≤ 5 sn | sağlandı | 4,15 sn (chaos-1, öldürme 1); geri çevrilen ya da yanıtsız `Hello` 0 | 3 / 0 / 0 | aynı yer |
| 4 | `/sync` uzlaşması ≤ 15 sn | sağlandı | 10,86 sn (chaos-1, öldürme 3); başarısız kurtarma `/sync`'i 0, hata alan ya da yanıtsız ilk `/sync` 0 | 3 / 0 / 0 | aynı yer |
| 4 | Öldürmeden sonraki 10 sn içinde her `seq` her alıcıya | sağlandı | 0 geç teslim (dokuz öldürme; denetim her koşuda 15.030 / 15.030 istemci) | 3 / 0 / 0; denetimi tam 3 | aynı yer |
| 4 | Kayıp ölçütü (SQL'e karşı eksik, uyuşmazlık, hayalet, çift 0) | sağlandı | 0 eksik, 0 uyuşmazlık (ölçütün "çift"i dahil), 0 hayalet (265,7–265,8M beklenen teslim, 15.030 / 15.030 istemci); tel çiftleri 263 / 218 / 173, hepsi aralıklarda, aralık dışında 0 | 3 / 0 / 0; denetimi tam 3 | aynı yer |
| 4 | Pencere dışı canlılık (yakalama 0, HTTP 0, boşluk doldurma ≤ %0,01) | sağlandı | chaos-2: boşluk doldurma payı %0,0016; yakalama ve HTTP 0 | 3 / 0 / 0 | aynı yer |
| 5 | 500M satırlık sentetik `messages` | sağlandı | 500.000.000 mesaj (laboratuvarın SQL Server 2022'si, uyumluluk 160) | — | "500M tohumlama" |
| 5 | Geçmiş, sıcak önbellek, 500 istek/sn, p99 < 50 ms | sağlandı (kararlı 5 dk, karar 3) | 11,04 ms (history-warm-1) | 3 / 0 | "Madde 5", Karar |
| 5 | Geçmiş, soğuk önbellek, 500 istek/sn, p99 < 50 ms | sağlandı (kararlı 5 dk, karar 3) | 3,81 ms (history-cold-6) | 3 / 7 | "Madde 5", Karar |
| 5 | `/sync`, periyodik uzlaşma hızı, p99 < 100 ms (üst onda bir ayrıca) | sağlandı (kararlı 10 dk, karar 3) | 11,94 ms; üst onda bir 14,97 ms | 3 / 0 | "Madde 5", Karar |
| 5 | `/sync`, madde 4'ün dalga hızı, p99 < 100 ms (üst onda bir ayrıca) | sağlandı (kararlı 5 dk, karar 3) | 5,03 ms; üst onda bir 6,36 ms | 3 / 4 | "Madde 5", Karar |

Madde 5'in satırları laboratuvar mühendisinin bölümündendir ve onun koşullarıyla durur (kararlı durum 5 ve 10 dk, 10.000–12.000
bağlantı); lider kararı 3 ile sağlandı, kayıtlı sapmalarıyla: SQL Server 2022 / uyumluluk 160 (hedef 2025 / 170), 10.000–12.000
boşta bağlantı, düğüm ve SQL VM içinde olduğu için maske verilemez (VM'lerin işlemci ve disk düzeni "Madde 5", Koşullar). Madde 5
yeniden ölçülmedi (ikinci blok kararı 5): sürücüleri yalnız okur, istatistik eşiği aşılmaz; oturum yolu yalnız önbellek kaçırmada
değişti ve tek düğümdeki önce/sonra çifti fark göstermedi (geçmiş p99 2,41 → 2,10 ms, `/sync` p99 4,51 → 4,52 ms).
