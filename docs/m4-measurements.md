# M4 ölçüm kaydı

Durum: **iskelet** (`m4-measure-tools`, 2026-12-06); tek sonuç bölüm 9'dur (laboratuvar, 2026-12-08). Bölüm 3–7'de henüz hiçbir sonuç yoktur. Ölçümü alacak komutlar, koşulların
yazılacağı tablolar, geçerlilik kuralları ve boş sonuç tabloları buradadır. Kayıtlı koşular pilot haftası bittikten sonra
`m4-measure` paketinde yapılır (pilot 2026-12-10'a kadar sürer). Her bölüm, sonucu yazılana kadar "henüz kaydedilmedi" der.
Araçların ayrıntısı `docs/load-tools.md` "M4 eklemeleri" bölümündedir. Küçük ölçekteki tanı koşuları da oradadır, kayda
girmez.

Ortak kurallar M3 kaydının 8.1'indeki gibidir (`docs/m4-plan.md` §6). Bir satır ancak en az üç **geçerli** koşunun en
kötüsüyle "sağlandı" olur. Durum değişikliğinden sonraki ilk koşu kayda girmez. Geçersiz koşuda görülen sayı sonuç değildir.
Yapılamayan ölçüm "yapılamadı" diye nedeniyle yazılır.

## 1. Ortak koşullar

Her kayıtlı kümeden önce doldurulur. Küme boyunca değişen olursa yeni küme başlar.

| Kalem | Değer |
|---|---|
| Yapı | (commit, Release, `server/Yanki.slnx` 0 uyarı; "önce" ölçümünün yapısı ayrıca, bölüm 4) |
| Makine | (mantıksal işlemci ve fiziksel çekirdek sayısı, bellek; model adı yazılmaz) |
| İşlemci düzeni | (M3 kaydının 5.1'indeki gibi: üreteç 0-7, SQL 8-15 iş nesnesiyle, düğüm ve arama süreçleri 16-31; koşu başında ve sonunda geri okunur) |
| Yazılım | (Windows yapısı, .NET SDK ve çalışma zamanı, SQL Server LocalDB sürümü ve baskısı, WebView2 sürümü (bölüm 7), Edge sürümü (bölüm 6)) |
| Veritabanı | (K9: `m3pair`, 15.050 kullanıcı; koşu başındaki mesaj sayısı; veri ve günlük dosyalarının diski ve boyutları; `AUTO_CLOSE`, kurtarma modeli) |
| Oturumlar | (tohum oturumlarının geçerlilik sonu; gerekirse koşulardan önce `yanki-seed sessions`) |
| Dosya payı | (sistem diskinde kümenin klasöründe aracın kendi klasörü, her koşudan sonra silinir; kayıtlı koşu varsayılan tabanla başlar, `--min-free-gb` verilmez: koşu başında boş alan en az 80 GB ve planlanan yazmanın iki katı, varsayılanlarla ~81 GB; rapor planlanan yazmayı ve tabanı yazar: `files.config.plannedWriteGb`, `requiredFreeGb`) |
| Tarayıcı | (gerçek sağlayıcı mı yedek mi; sağlayıcının kimliği ve sürümü `scanner_proofs`'tan; Defender'ın durumu yalnız ürünün okuduğu kadar) |
| Arama süreçleri | (iki `search` süreci çalışıyor, dizinleri biçim 5'e yeniden kuruldu ve hazır; bölüm 3.1 ve 8, adım 7) |
| Yanında çalışan | (pilotun durumu; laboratuvar sanal makineleri; başka paket; `machine-reserved.flag`) |
| Güç planı | (okunur, değiştirilmez) |
| Günlük düzeyi | (`Information`) |

## 2. Geçerlilik ve başarısızlık

M3 kaydının 8.1'indeki kurallar (yabancı süreç kuralı evre başına, diskin tek yönlü kuralı, üretecin doygunluğu, kayıt dışı
ilk koşu) aynen geçerlidir. Satır 8'in kendi kuralları araçtadır (`docs/load-tools.md` "M4 eklemeleri"). Liderin ilkesi
(2026-12-06): koşu **yalnız** yük üretecin ya da makinenin bir nedeniyle uygulanmadığında geçersizdir; düğüm yükü almadığında
ya da taşımadığında koşu başarısızdır. Kayıt "ölçülemedi"yi "tutmadı"nın yerine yazmaz ve bir şeyi dışarıda bırakarak geçmez.
Ayrım şudur:

- **Geçersiz** (yük üretecin ya da makinenin nedeniyle uygulanmadı, ya da ölçülemedi): üreteç geç kaldı, yani M3'ün doygunluk
  kuralı düştü (zamanlayıcı gecikmesi p99 ya da işlemci), yükleme saatinin kendi gecikmesinin evredeki p99'u 50 ms'yi aştı,
  ya da üretecin kendi duraklamaları kaçan bir hızı açıklayabilecek kadar uzundu: evre penceresinde yükleme saatinin
  tıklarının 100 ms'yi aşan gecikmesinin toplamı, M3'ün zamanlayıcı gecikmesi yoklamasının aynı toplamı, ya da iş
  parçacığı havuzu yoklamasının aynı toplamı, nominal pencerenin %0,5'ini (beş dakikada 1,5 sn) aştı (liderin ikinci
  kararları, 2026-12-06; üçüncü toplam liderin aynı günkü kararıdır: yükleme yuvaları üretecin iş parçacığı havuzunda
  koşar, havuzun kuyruğu tıkandığında diğer iki toplam bunu görmez); iş parçacığı havuzu yoklaması evrede hiç örnek almadı (`threadPoolStallMs` `null`: üretecin duraklayıp duraklamadığı bilinmiyor); dosya mesajlarının hızı ±%1'in dışında (başarısız mesaj sunulmuş sayılır, bu kural onunla düşmez); bir ek "taranmadı"
  bitti (tarama koşmadı: kanıt yok ya da tarama kapalı); temiz sonuç sayısından az tarama ölçüldü; sınama düğümü dosya
  ölçülerini ya da payın durumunu yazmadı. M3'ün geçersizlik nedenleri de geçerlidir. Üreteç geç kaldıysa yükleme evresinin
  belirtileri (aşağıdaki ilk madde) de geçersizlik nedeni olarak yazılır, denetim olarak yazılmaz: geç kalmış üreteç ne geçen
  ne kalan bir karar verir.
- **Başarısız** (ürün tutmadı):
  - Üreteç zamanındayken yükleme evresinin yükü tutmadı: bir an bile yapılandırılan sayıda yükleme uçuşta değildi
    (`files.upload.inFlight`), yuvaların birlikte telde ulaştığı hız hedefin ±%1'inin dışında (`files.upload.pace`), bir
    yükleme evrenin penceresinden sonra bağlandı (`files.upload.boundInWindow`). Düğüm saniyede bir gigabiti taban yükün
    yanında almadı demektir. Yuva saatlerinin bıraktığı açık bir denetim değildir, raporlanır (atlama sayısı, bayt, en büyük
    tek atlama): üretecin 150 ms'lik tek bir duraklaması birkaç megabayt bıraktırır, hız yine tutar. Yüklemeler başarısız
    olup beklemeleri hızı düşürdüyse koşu başarısız yüklemelerle başarısızdır; hız onu geçersiz yapmaz. Hangi kuralın karar
    verdiği raporda yazar (`generator.files.uploadPhase.loadDecision`).
  - Uçuştaki yükleme yalnız bir yuva hoş gelmiş ve serbest bir sohbet göndereni bulamadığında plandan aşağı düşer. Üreteç,
    başta hoş gelmiş sohbet gönderenleri `--upload-concurrency`'nin iki katından azsa trafiği başlatmadan reddeder (yükü
    uygulayamayan yapılandırma koşu değildir). Bu yüzden koşu sırasında boşta kalan yuva yalnız bağlantısını yitiren
    göndericilerden olabilir; bu düğümündür ve üreteç zamanındaysa `files.upload.inFlight` başarısız kalır. Boşta kalış
    sayılır ve raporlanır (kaç kez, toplam ve en uzun süre), özet satırı onu adıyla söyler.
  - Bir yükleme başarısız oldu ya da bitmedi; bir dosya mesajı başarısız oldu ya da kayboldu (bitmedi): bu bir denetimdir,
    koşuyu geçersiz yapmaz.
  - Taban akışların sınırı yükleme evresinde ya da dışında aşıldı (her biri ayrı denetim; içinde hiç örnek olmayan evre de
    kalır); dosya akışlarında hata, zaman aşımı ya da atlanan gönderim var; bir ek boşaltma beklemesinden sonra hâlâ
    taranıyor, ya da taranamadı ya da zararlı bitti; durgun parça sayısı 0 değil; koşunun bir dosyası hiçbir mesaja
    bağlanmadı. M3'ün başarısızlık nedenleri de geçerlidir.
- **Pay.** Koşunun özet satırı, düğüm payı koşu içinde kullanılamaz saydığında ya da üreteç 503 aldığında bunu her kararda
  yazar: kaç kez, toplam ve en uzun kaç saniye, üretecin adım adım (`open`, `part`, `state`, `complete`, `bind`, `cancel`)
  aldığı 503'ler. Kaynak düğümün kendi pay durumudur (uç noktaların 503 vermeden önce sorduğu nesne), sınama düğümünün içinden
  10 ms'de bir okunur; pencere üretecin trafiğinin başından sonuna kadardır, kararlı pencere ve yükleme evresi ayrıca yazılır
  (`files.share`). Yüklemede hangi adımda gelirse gelsin 503 başarısız yüklemedir.
- **Değişmeyen (yeniden açılmasın diye).** Ürünün pay yoklaması değişmez: beş saniyelik tek bir zaman aşımı payı, bir
  yoklama geçene kadar kullanılamaz sayar. Sohbeti korur: en küçük işlemi beş saniyeyi aşan bir pay dosya sisteminde iş
  parçacıklarını bloklar, 503 alan dosya trafiği yeniden gönderilir. Tam ölçekte olup olmadığını kayıtlı koşular gösterir ve
  yukarıdaki satırla adını koyar.

## 3. Satır 8: sıcak yol, dosya yükü altında

### 3.1 Yükün tanımı (liderin kararı, 2026-12-06)

- **Taban.** M3 kaydının 5. bölümündeki madde 3 yükü: 15.000 istemci, `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s,
  ısınma 2 dk, kararlı pencere 20 dk. İşlemci düzeni ve geçerlilik kuralları M3'teki gibidir. Düğüm `api,worker` rollerinde
  koşar, dosyalar açık, düzey 4. M3'ün 5. bölümü gibi **arama rolü çalışırken** koşar (liderin kararı, 2026-12-06): iki `search`
  süreci canlı beslemeyi uygular, sorgu almaz (`load --files --search`). `m3pair`'in iki dizini biçim 4'tür, M4'ün yapısı
  biçim 5 okur: dizinler ilk yük koşusundan önce biçim 5'e yeniden kurulur. Bu, kayıtlı sıranın sabit bir adımıdır, isteğe
  bağlı değildir (bölüm 8, adım 7).
- **Dosya mesajları.** Bütün kararlı pencere boyunca saniyede beş dosya mesajı, metin mesajlarının kanal ve sohbet oranında
  (200 : 500). Her biri bir istemcinin yaptığı gibi gider: 256 KiB'lık sıkıştırılamayan bir dosya ve birkaç KiB'lık küçük
  resim açılır, parçaları gönderilir, tamamlanır, ardından eki bağlayan mesaj gider. Gönderimden onaya süresi ve canlı teslimi
  kendi akışları olarak kaydedilir. Bu akışların kendi sınırı yoktur.
- **Yükleme evresi.** Kararlı pencerenin içinde beş dakika, her an on adet 100 MiB yükleme uçuştadır. Biten yükleme aynı
  adımda yenisiyle değişir. Her biri telde 12,5 MB/sn hızındadır, onu birlikte saniyede bir gigabittir. Her yükleme tamamlanır
  ve bir mesaja bağlanır. Evre, kararlı pencerenin geri kalanından ayrı değerlendirilir: taban akışların p99 sınırları
  (send→ack < 30 ms, canlı fan-out teslimi < 150 ms) evrenin içinde ve dışında ayrı denetimlerdir. Evrenin penceresi nominal
  başlangıçtan nominal sona, artı bir yüklemenin kendi hızındaki süresi ve 5 sn'dir. Koşu başına yaklaşık 38 GB yazılır.
- **Tarama.** Ürünün tarama yolu kendi gerçek arabelleğiyle çalışır. Bu makinede gerçek sağlayıcı kullanılır ve kayıt onun
  adını yazar. Ürünün kanıtı standart sınama metnini ister. Bu metin bu makinede oluşturulmaz (K8). Bu yüzden ölçüm,
  araçtaki sınama düğümünün ölçüm tarayıcısıyla koşar. Her dosyanın bütün arabelleği ürünün `AmsiScanner`'ından gerçek
  sağlayıcıya gider ve yanıtı değiştirilmez. Kanıtı yalnız arabelleğinin sonunda zararsız işaret olan tarama yapar (sapma,
  `docs/load-tools.md`). Gerçek sağlayıcı kullanılamazsa koşu `--scanner stand-in` ile yapılır. Bu yedek her baytı okur,
  hiçbir sağlayıcıyı çağırmaz ve sapma olarak adıyla yazılır.
### 3.2 Komut

```powershell
$env:YANKILOAD_RUN_SECRET = '<koşunun sırrı>'
$c = 'server\tools\Yanki.Cluster\bin\Release\net10.0\yanki-cluster.exe'
& $c load --name m3pair --root <küme klasörü> --files --search
```

Varsayılanlar satır 8'inkilerdir. Bunlar: `--users` 15.000 (en çok), `--fanout-rate 200`, `--chat-rate 500`, `--warmup 2m`,
`--duration 20m`, `--file-rate 5`, `--upload-duration 5m`, `--upload-at 7m30s` (kararlı pencerenin ortası),
`--upload-concurrency 10`, `--upload-bytes 104857600`, `--upload-rate 12500000`, `--scanner amsi`, boş alan tabanı 80 GB.
Kayıtlı koşu varsayılan tabanla başlar: `--min-free-gb` verilmez (taban 80 GB ile planlanan yazmanın iki katının büyüğüdür;
rapor ikisini de yazar). Üretecin saat sınırı varsayılanındadır (`--wsload:max-clock-lateness-ms` verilmez, 50 ms).

### 3.3 Raporun alanları

`load-report.json` (`yanki-e2e-load/2`) M3'ünkilere ek olarak şunları taşır:

- `generator.files`: dosya mesajları (başarısız, bitmemiş, gönderilen gövde baytı, yükleme süresi), yükleme evresi (nominal
  ve kesim pencereleri, başlayan, bağlanan, başarısız, pencereden sonra bağlanan yükleme, gövde baytları, nominal penceredeki
  bayt ve ulaşılan hız, gönderilen ve yeniden gönderilen parça, en az uçuştaki yükleme ve saniye başına, yerine koyma
  aralığının en büyüğü, yuva saatlerinin 100 ms'yi aşan gerilemede bıraktığı açık (`clockSkips`, `clockShortfallBytes`, en
  büyük tek atlama `maxClockSkipBytes`; denetim değil), serbest gönderen bulamayan yuva (`noFreeSender`: kaç kez, saniye, en
  uzun), yükleme süresi, blok başına gecikme (`pacerLatenessMs`) ve saatin kendi gecikmesi evrede (`releaseClockLatenessMs`),
  yükleme başına hız, yükün kararını veren kural (`loadDecision`: `rule`, üretecin gecikmesi `generator`, saatin p99'u, üç
  duraklama toplamı `releaseClockStallMs`, `schedulerLagStallMs` ve `threadPoolStallMs`, havuz yoklamasının gecikmesinin
  p99'u ve en büyüğü `threadPoolLatenessP99Ms`, `threadPoolLatenessMaxMs`, sınırları `stallBoundMs`)), evrenin içinde
  ve dışında taban akışların ack ve canlı teslim dağılımları, başarısızlıklar aşamalarına göre, üretecin aldığı 503'ler
  adıma göre (`unavailableAnswers`).
- `generator.streams.fileFanout`, `fileChat`, `upload`: dosya akışlarının hedef ve ulaşılan hızı, ack ve canlı teslim
  dağılımları.
- `files`: tarayıcı ve kanıtlanmış sağlayıcı, boşaltma süresi, koşunun bütün ekleri türe, duruma, ayrıntıya, bağlanmışlığa
  göre, taramalar (sayı, p50, p99, en büyük; evrenin içinde ve dışında), sonuçlar, durgun parçalar, düğümün çalışma kümesi
  ve özel belleği, tarama kuyruğunun derinliği, çöp toplama (iki evrede), saniyelik zaman çizelgesi, payın sondaki boyutu
  ve silindiği; `files.share`: düğümün payı kullanılamaz saydığı aralıklar (koşu, kararlı pencere, yükleme evresi: kaç kez,
  toplam ve en uzun saniye), koşu içindeki durum değişiklikleri, üretecin 503'leri adıma göre.
- Raporun başında `summary`: karar ve, pay kullanılamaz sayıldıysa ya da 503 alındıysa, bunu söyleyen cümle; bir yuva serbest
  sohbet göndereni bulamadıysa onu söyleyen cümle (konsoldaki özet satırı da aynıdır).

### 3.4 Sonuçlar

Henüz kaydedilmedi.

| Koşu | Başlangıç (UTC) | Karar | Yükün kuralı | Fan-out ack p99 içinde / dışında (ms) | Sohbet ack p99 içinde / dışında (ms) | Canlı fan-out p99 içinde / dışında (ms) | Yükleme bağlanan / başarısız | Telde hız (MB/sn) | En az uçuşta | Saat gecikmesi p99 (ms) | Pay kullanılamaz (kez / sn), 503 | Tarama p50 / p99 (ms) | Durgun parça | Not |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| | | | | | | | | | | | | | | |

## 4. Eklerin mesaja girmesiyle değişen okumalar, önce ve sonra

### 4.1 Yöntem

`m4-files-message`'ın tanı ölçümünün yöntemi (`HotPathBenchmark`) komut olarak `yanki-seed reads`'tedir. Ölçüm süreç içinde,
ürünün veri katmanından (`IChatMessageWriter`, `IConversationReader`, `IDeliveryReader`) yapılır. Her adımda önce ısınma
gelir, sonra ölçülen çağrılar tek tek koşar. Adımlar şunlardır: en çok mesajlı gruba metin gönderimi, en çok üyelikli
kullanıcının `/sync` satırları, o grubun son geçmiş sayfası, 500 mesajlık yakalama okuması ve 500 dosya mesajlık (her biri on
ekli) yakalama okuması. Sonuncusu yalnız sonra ölçülür. Yakalama okumalarının mantıksal okumaları da kaydedilir. "Önce"
ölçümü M3'ün yapısıyla, göç edilmemiş veritabanında yapılır. "Sonra" ölçümü M4'ün yapısıyla, göçten sonra yapılır.
Komut veritabanına yazar: her turda gönderimler grubun sonuna eklenir, dosya adımı 5.000 temiz ek satırı ve 500 dosya mesajı
ekler. Rapor bunların sayısını yazar.

### 4.2 Komutlar

```powershell
# Önce: M3'ün yapısı (6dae480 ya da liderin seçtiği M3 commit'i), aracın bu komutuyla.
git archive -o m3.tar 6dae480 .editorconfig global.json api server      # kendi klasöründe açılır
git show <bu dal>:server/tools/Yanki.Seed/ReadsBench.cs > server\tools\Yanki.Seed\ReadsBench.cs
git diff 85bb01b~1 85bb01b -- server/tools/Yanki.Seed/SeedProgram.cs | git apply   # yalnız 'reads' satırı
dotnet build server\tools\Yanki.Seed\Yanki.Seed.csproj -c Release -m:1 -p:NodeReuse=false
$env:YANKILOAD_CONNECTION = '<m3pair bağlantı dizesi>'
<o klasör>\server\tools\Yanki.Seed\bin\Release\net10.0\yanki-seed.exe reads --report reads-before.json

# Sonra: M4'ün yapısı, bölüm 5'teki göçten sonra.
server\tools\Yanki.Seed\bin\Release\net10.0\yanki-seed.exe reads --report reads-after.json
```

### 4.3 Sonuçlar

Henüz kaydedilmedi.

| Okuma | Önce p50 / p99 (ms) | Sonra p50 / p99 (ms) | Mantıksal okuma önce / sonra | Not |
|---|---|---|---|---|
| Metin gönderimi | | | — | |
| `/sync` satırları | | | — | |
| Geçmiş sayfası (son 50) | | | — | |
| Yakalama, 500 mesaj | | | | |
| Yakalama, 500 dosya mesajı × 10 ek | — | | — / | yalnız sonra |

## 5. M4 göçünün süresi

Göç `20261205190737_M4Files`'tır. Yeni tabloları kurar ve `IX_conversation_members_user_id`'yi `joined_at` ile yeniden
kurar. Büyük tablo göçleri listesindedir. 100.000 üyelik satırının üstünde düğüm onu açılışta uygulamaz, `yanki migrate`
ister. Kayıtlı koşu tutulan tek kopyayı değiştirir. Bu yüzden bir kez yapılır, yedek kararından sonra ve liderce.

```powershell
& $c migration --name m3pair --root <küme klasörü> --report migration.json
```

Komut düğümleri durdurur, bu yapının bekleyen göçünün tam olarak M4'ünki olduğunu denetler (değilse hiçbir şey uygulamaz) ve
ürünün kendi `yanki migrate`'ini çalıştırır. Kaydettikleri şunlardır: toplam süre, adımlar (`master`'dan 250 ms'de bir okunan
`sys.dm_exec_requests`; her deyim için görüldüğü ilk ve son an, işlemci, okuma, yazma, işleminin kullandığı günlük), önce ve
sonra günlük ve veri dosyalarına yazılan bayt (`sys.dm_io_virtual_file_stats`), günlüğün boyutu ve kullanımı, dosya boyutları,
yeniden yazılan tabloların satırları.

Henüz kaydedilmedi.

| Kalem | Değer |
|---|---|
| Toplam süre | |
| Üyelik dizininin yeniden kurulması | |
| Günlüğe yazılan | |
| Veri dosyalarına yazılan | |
| Günlüğün büyümesi | |
| Kurtarma modeli | |

## 6. Satır 2: yükleme kesintiden kurtulur (web ve masaüstü)

Masaüstü düzeneğinin kesinti akışları (`clients/apps/desktop/README.md` "Kesinti akışı"): 100 MB'lık dosya yüklenirken
sınama proxy'si ağı üç kez 30 sn keser. Kesintiler parçanın ortasında, iki parça arasında ve tamamlama isteğinde olur. Ölçüt
her yüzeyde art arda beş geçen koşudur. Sessiz kesinti her yüzeyde en az bir koşudur.

```bash
cd clients/apps/desktop
DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-desktop        # beş kez
DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-web            # beş kez
CUT_MODE=silent DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-desktop cut-web
```

Henüz kaydedilmedi.

| Yüzey | Koşu | Tür | Sonuç | Parça baytları (MB) | Her parça bir kez | SHA-256 aynı | Tarama | Not |
|---|---|---|---|---|---|---|---|---|
| | | | | | | | | |

## 7. Satır 7: masaüstü bütçeleri

`clients/apps/desktop/README.md` "Masaüstü bütçeleri". Kabuğun sınama derlemesiyle ölçülür. Açılış ≤ 1,0 sn'dir (ılık açılış,
beş koşunun ortancası). Bellek ≤ 300 MB'dır (süreç ağacının özel çalışma kümeleri toplamı, beş konuşmadan sonra). Çalışma
kümesi toplamı ve özel bayt yanında yazılır, çizim kipi de yazılır.

```bash
cd clients/apps/desktop
DESKTOP_OUT=<kısa geçici klasör> node harness/measure.ts --recorded
```

Henüz kaydedilmedi.

| Koşu | Açılış ortancası (sn) | Özel çalışma kümeleri (MB) | Çalışma kümesi toplamı (MB) | Özel bayt (MB) | Çizim | Not |
|---|---|---|---|---|---|---|
| | | | | | | |

## 8. Kayıtlı koşuların sırası

Sıra şudur: önce yapı ve "önce" ölçümünün aracı, sonra okumalar, göç, okumalar, satır 8 ve masaüstü satırları. Süreler ve disk
kullanımı tahmindir. Küçük ölçekteki tanı ve M3'ün kaydı bunlara dayanır.

| Adım | Komut | Süre | Disk |
|---|---|---|---|
| 1 | Pilotun bittiğini ve durduğunu denetlemek; `machine-reserved.flag` (liderin) | — | — |
| 2 | `dotnet build server/Yanki.slnx -c Release -m:1 -p:NodeReuse=false` (main) ve bölüm 4.2'deki M3 aracı | ~10 dk | ~1 GB (sistem diski) |
| 3 | `m3pair`'in örneğini başlatmak, oturumların süresini okumak, gerekirse `yanki-seed sessions` | ~2 dk | — |
| 4 | `reads` (önce, M3 yapısı) | ~2 dk | ~6.600 mesaj |
| 5 | Yedek kararı (liderin), sonra `migration` | ~1–10 dk | Günlükte geçici büyüme (rapor yazar) |
| 6 | `reads` (sonra) | ~3 dk | ~7.600 mesaj, 10.000 ek satırı |
| 7 | **Sabit adım** (liderin başlattığı): arama dizinlerini biçim 5'e yeniden kurmak, M4'ün yapısıyla `& $c search up --name m3pair --root <küme klasörü> --count 2` (süreçler biçim 4 dizini reddeder, SQL'den yeniden kurar; `up` ikisi de hazır olana kadar bekler). İlk yük koşusundan önce | ~30–45 dk | Dizin başına ~1 kez dizin boyutu |
| 8 | `load --name m3pair --root <küme klasörü> --files --search` × 4 (`--min-free-gb` verilmez; ilki kayıt dışı; üç geçerli gerekir, en çok sekiz) | Koşu başına ~25 dk | Koşu başına ~38 GB geçici, en çok ~40 GB (silinir; ≥ ~81 GB boş), veritabanına koşu başına ~0,93M mesaj |
| 9 | Masaüstü `measure.ts --recorded` | ~5 dk | — |
| 10 | `cut-desktop` × 5, `cut-web` × 5, sessiz birer | Koşu başına ~3–5 dk | Koşu başına ~0,2 GB geçici |

## 9. Laboratuvar: devreden beş denetim (K2a)

`docs/m4-plan.md` çıkış kriterinin 11. satırı ve K2a: M3'ten devreden beş denetim, sahibin açtığı laboratuvar penceresinde
(2026-12-08, 07:36–08:05 UTC), laboratuvarın var olan sınama düğümünde koşuldu. Ham günlükler ve yardımcı betikler
laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir; bu bölüm onların özetidir. Laboratuvar iş
bitince bulunduğu gibi bırakıldı (laboratuvarın kendi "kalan yok" denetimi ve paketin durum denetimi, ikisi de temiz).

### 9.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` d0b2d18; `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish` (yayın `Build-Msi.ps1`'in yaptığı `dotnet publish`'tir: aynı argümanlar, ek olarak `-p:Version` ve `-m:1`), MSI 0.1.0 ve yükseltme alt adımı için 0.1.1; derleme bu makinede işlemci 0-23'te |
| Düğüm | Tek sanal makine: Windows Server 2025 Datacenter (değerlendirme), etki alanı üyesi, 2 sanal işlemci, 4 GB bellek, tek disk (C:); aynı makinede başka bir projenin IIS sitesi çalışıyor (dokunulmadı, iş boyunca çalışır kaldı) |
| SQL | Ayrı sanal makinede SQL Server 2022 Developer (16.0.1000.6), yalnız Windows kimlik doğrulaması; veritabanı yalnız bu iş için açıldı ve sonunda kaldırıldı |
| Dizin | Tek forest; etki alanının kökünde bu iş için açılan tek bir birim, içinde üç deneme kullanıcısı ve bir grup (sonunda kaldırıldı); kaynağın arama tabanı bu birimdi |
| İstemci | Bu makinenin kurulu Edge'i (158.0.4370.45), başsız, her bağlam için atılan profil, laboratuvar anahtarı üzerinden; düğüm adı tarayıcının kendi çözümleyici anahtarıyla düğümün adresine eşlendi, sertifika yalnız deneme bağlamınca kabul edildi |
| Sapma: hizmet hesabı | LocalSystem (kılavuz laboratuvar için izin verir). gMSA, SPN'i ve anahtar halkasının `SID=` tanımlayıcısı gösterilmedi; anahtar halkası `LOCAL=machine` |
| Sapma: şifreli birim | Yok. Veri klasörü `C:\YankiData` (kılavuzun `D:\YankiData`'sının yerine; düğümün ikinci diski yok), BitLocker yok |
| Sapma: SQL Server | 2022 (kılavuz 2025 önerir); SQL sunucusunun sertifikası düğümün güvendiği bir CA'dan değil: bağlantı dizesine `TrustServerCertificate=true` eklendi (9.2) |
| Sapma: sertifika | Düğümün kendi DNS adı için kendinden imzalı, iki günlük, yalnız `LocalMachine\My`'de; istemciler onu kendi süreçleri için sabitledi. `New-SelfSignedCertificate` aynı sertifikanın bir kopyasını `LocalMachine\CA`'ya (ara CA deposu) da koydu: hemen silindi (9.2) |
| Sapma: ölçek | Tek düğüm, tek forest; dosya payı yok (dosyalar kapalı), tarayıcı kanıtı alınmadı (sonraki paket) |

### 9.2 Denetim 1: kurulum

**(a) Deponun kurulum sınaması** (`deploy\windows\Test-YankiInstall.ps1`, betik yolu, MSI yolu ve yükseltme alt adımı
0.1.0 → 0.1.1, sınama düğümünde yükseltilmiş oturumda): **bütün denetimler geçti** (`Install smoke PASSED`, 0 başarısız).
M3'te eklenip bir sanal makinede hiç koşmamış olanlar ilk kez geçti: iki yolda gecikmeli otomatik başlatma, 5/10/30 sn
kurtarma ve hata bayrağı (`FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE`); `Stop-Service` 0 ile bitti ve 15 sn sonra hâlâ
durmuştu (iki yolda); arıza tatbikatında SCM 1067'yi kaydetti, hizmet yeni bir süreçte yeniden çalıştı, düğüm logu tatbikatı
adlandırdı (3853, 3851), yeniden başlayan düğümün istenen durdurması 0 ile bitti; indeks klasörünün ACL'i korumalı ve
`BUILTIN\Users`'sız; `msalruntime.dll` kurulmadı; `LICENSE.txt` ve `THIRD-PARTY-NOTICES.md` kuruldu. Ardından
`msi\Test-Msi.ps1 -RehearseService` (`main`'in ilk CI koşusunda MSI işi koşmaz: yalnız etiket ve elle tetikleme) aynı düğümde
geçti (0 başarısız; tablo denetimleri, gerçek kurulum, bayrak, temiz durdurma, tatbikatla yeniden başlatma, `msiexec /x`).

**(b) Kılavuzun yolu** (`docs/pilot.md` 2–3.5, yönetici gibi, sırayla). Komutların sonuçları:

| Adım | Sonuç |
|---|---|
| 2, `Test-YankiPrerequisites.ps1` (kılavuzdaki bağlantı dizesiyle) | `Sql` **Fail**: SQL sunucusunun sertifikası güvenilen bir CA'dan değil. `TrustServerCertificate=true` ile yine **Fail**: veritabanı henüz yok (kılavuza göre onu `yanki migrate` kurar), betik bunu bağlanamama sayıyordu. Betik düzeltildi (9.7); düzeltmeden sonra 15 denetim, 0 Fail: `ServiceAccount` Warn (LocalSystem), `Sql` Warn (SQL Server 2022, "Yankı 2025'i hedefler"; veritabanının henüz olmadığı ve `migrate`'in kuracağı yazılır), `Certificate` Warn (30 günden kısa). Betik şifreli birimi denetlemez: eksikliği hiçbir satırda görünmedi |
| 3.2, `Install-Yanki.ps1 -WhatIf` | Beklenen adımlar; değişiklik yok. Gürültü: başta 12 satır "Set Alias" (`CimCmdlets` modülünün yüklenmesi) ve sonda "Install complete." (kuru çalıştırmada da) |
| 3.2, aynı komut gerçekten | 10 sn; `migrate` veritabanını kurup 7 göçü uyguladı, hizmet kaydedildi, güvenlik duvarı kuralı (8443, Domain), hizmet başladı, `doctor`, "Install complete." **Ama hizmetin kimliği veritabanına giremiyordu**: kılavuzun hizmet hesabına verdiği roller ancak veritabanı varken verilebilir, veritabanını ise bu komut kurar ve hemen ardından hizmeti başlatır. Düğüm logunda `Login failed for user '<etki alanı>\<düğüm>$'`, `/readyz` 503 (`sql`: "SQL Server did not answer within 2 s; if the database has not been created yet, run 'yanki migrate'"); `doctor`'ın `sql` satırı OK, çünkü `doctor` yöneticinin kimliğiyle bağlanır |
| SQL izinleri (pilot.md 2, operations.md 4.1) | Kurulumdan sonra düğümün makine hesabına veritabanında yalnız `db_datareader` + `db_datawriter`; `Restart-Service` 31 sn (30 sn boşaltma), `/readyz` 200. Belgenin rolleri yeterli çıktı: sonraki bütün denetimler bu rollerle koştu |
| 3.4, `appsettings.Local.json` (kılavuzdaki metin) | `config validate` çıkış 0 (`LossAuditEnabled true`, `ProtectionDescriptor LOCAL=machine` görünür); yeniden başlatmadan sonra 3805 satırı ("The loss audit is on") logda |
| 3.5 adım 1, `yanki identity-source add --file` (operations.md 11.3) | Çıkış 0, 449 ms; arama tabanı deneme birimi, yönetici grubu deneme grubu, taşıma `ldaps`, ek olarak `userFilter` üçüncü deneme kullanıcısını kapsam dışında tuttu (denetim 4) |
| 3.5 adım 2 | Yönetici grubundaki deneme kullanıcısı LDAP formuyla girdi (200), oturumu `isOrgAdmin=true`, admin ucu 200 |
| 3.5 adım 3, `doctor` | 18 denetim, **1 Error, 2 Warning**: `files-scanner` Error ("No valid scanner proof on this node … Run 'yanki doctor --prove-scanner'"), `files-share` Warning (pay yazılmamış: dosyalar kapalı), `certificate` Warning (süre). `keyring` OK (DPAPI-NG), `ad` OK, `oidc` OK ("not verified against a real ADFS"), `sql` OK |
| 3.5 adım 3, `/readyz` ve `sc.exe qfailureflag Yanki` | 200; `FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE` |

Kılavuzun yazıldığı gibi çalışmayan, belirsiz kalan ya da söylemediği yerler (bu denetimin asıl ürünü):

1. **M4 yapısıyla `doctor` dosyalar kapalıyken de Error verir** (`files-scanner`, kanıt yok). Kılavuz (M3 için yazıldı)
   "Error satırı olmamalı" der ve dosyalardan söz etmez. Satırı temizleyen adım `docs/operations.md` 14.2'dir (her
   `worker` düğümünde `doctor --prove-scanner`); laboratuvarda gerçek tarayıcıyla ilgili her şey sonraki pakete kaldığı için
   koşulmadı. `pilot.md` 3.5'e bu durum yazıldı; pilotun dosyalı mı dosyasız mı koşacağı ve dosyasızsa ne yapılacağı
   liderin kararıdır.
2. **Hizmet hesabının veritabanı kullanıcısının zamanı** (yukarıda): kılavuz sırası, hizmetin ilk açılışını veritabanına
   giremeden yapar ve kurulum "complete" der. `pilot.md` 3.2'ye kullanıcının kurulumdan hemen sonra eklenip hizmetin yeniden
   başlatılacağı yazıldı.
3. **SQL sunucusunun sertifikası** güvenilmeyen bir CA'dansa kılavuzun bağlantı dizesi (`Encrypt=true`) bağlanamaz.
   `pilot.md` 2'ye yazıldı.
4. `Test-YankiPrerequisites.ps1` yeni kurulumda (veritabanı yokken) `Sql`'i Fail sayıyordu: düzeltildi (9.7).
5. Kılavuzun `Invoke-WebRequest https://…/readyz` satırı kendinden imzalı sertifikada çalışmaz (beklenen; laboratuvarda
   sertifika sabitlenerek okundu).

### 9.3 Denetim 2: hizmet arızadan sonra geri gelir, istenen durdurma yeniden başlatılmaz

Kurulu hizmette (kılavuzun yolu, bütün roller, gerçek SQL ve dizin kaynağıyla) `deploy\windows\Invoke-YankiFaultDrill.ps1`
iki kez koşuldu; ayrıca tam açılmış hizmet bir kez `Stop-Service` ile durduruldu.

- Arıza: tatbikat 10 sn sonra düğümü düşürdü; SCM 1067'yi kaydetti, kurtarma eylemi hizmeti 5 sn sonra yeni bir süreçte
  başlattı; düğüm logu ve Uygulama günlüğü tatbikatı adlandırdı. Gerçek satırlar (`docs/pilot.md` 3.6 ve
  `docs/operations.md` 12.5'e "şuna benzer"in yerine yazıldı):
  - Sistem günlüğü, Service Control Manager, **7023**: *"The Yanki service terminated with the following error: The process
    terminated unexpectedly."* ve aynı saniyede **7031**: *"The Yanki service terminated unexpectedly. It has done this 1
    time(s). The following corrective action will be taken in 5000 milliseconds: Restart the service."*
  - Düğüm logu **3851** (Fatal): `The host stops because "FaultDrillService" failed; the process ends with exit code 4 so
    that the service manager restarts it.`; önce 3852 (açılışta) ve 3853 (tatbikat düşürüyor).
  - Uygulama günlüğünde (kaynak `Yanki`) aynı metin, ama **olay numarası 3851 değil** (bu düğümde 62525; 3852'nin satırı
    154, 3853'ünkü 10081): Uygulama günlüğünün olay numarası düğümün olay numarası değildir.
- Tam açılmış hizmetin istenen durdurması: 30 sn (boşaltma) sonra durdu, çıkış kodu 0, 20 sn sonra hâlâ durmuş, yeni
  olay yalnız 7036 ("entered the stopped state"). Kurulum sınaması ve MSI provası da bunu iki yolda gösterdi (9.2).
- **Görülen kusur (lidere bildirildi):** iki tatbikat koşusunda da betiğin "yeniden başlayan düğümü durdur" adımı düğümün
  açılışının ilk saniyesine denk geldi. Açılırken istenen durdurma düğümü **hata koduyla** bitirdi: Kestrel bağlanırken
  iptal edildi ("Hosting failed to start … TaskCanceledException"), bir arka plan hizmeti (`SessionEndPoller`) "failed"
  sayıldı, süreç 4 ile çıktı, SCM 7023 + 7031 yazdı ve hizmeti 10 sn (ikinci koşuda 30 sn) sonra yeniden başlattı.
  Tatbikatın `CleanStopExitCode` değeri iki koşuda da 1067'ydi. Kurulum sınamasında ve MSI provasında (yalnız http,
  SQL'siz ya da küçük yapılandırma) aynı adım geçti; burada düğümün açılışı daha uzundu. Yani "istenen durdurma 0 ile
  biter" tam açılmış düğüm için gösterildi, açılmakta olan düğüm için tutmadı.

### 9.4 Denetim 3: yedek ve geri yükleme

Sıra `docs/pilot.md` 8 ve `docs/operations.md` 7 (ve 13.4'ün veritabanı kısmı). İçerik gerçek tarayıcıdan, ürünün kendi
yolundan yazıldı (denetim 4'ün iki deneme kullanıcısı, bir doğrudan sohbet).

| Adım | Sonuç |
|---|---|
| Yedekten önce | 3 mesaj (yönetici iki, kullanıcı bir), arama üçünü de buluyor |
| `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM, INIT` (örneğin varsayılan yedek klasörüne tek dosya) | 480 ms; 7,4 MB, sıkıştırılmış 0,63 MB; `RESTORE VERIFYONLY … WITH CHECKSUM` geçti |
| Yedekten sonra | 1 mesaj daha (4); arama onu da buluyor |
| 1. `Stop-Service Yanki` | 30 sn (boşaltma), çıkış kodu 0 |
| 2. `RESTORE DATABASE … WITH REPLACE, RECOVERY` (yalnız bizim veritabanımız; önce `SINGLE_USER WITH ROLLBACK IMMEDIATE`, sonra `MULTI_USER`) | 753 ms; mesaj sayısı 4 → 3 |
| 3. Pay | Dosya payı yok (sonraki paket): 13.4'ün payla ilgili sırası gösterilmedi |
| 4. İndeks klasörünün içini silmek | 6 girdi (9,6 KB) silindi; klasörün korumalı ACL'i kaldı |
| 5. `Start-Service`, `doctor` | `/readyz` 200 3 sn sonra; düğüm logunda yeni bir kuşağa yeniden kurma (3603 → 3605, 3 belge, 0,48 sn); `doctor` 1 Error (`files-scanner`, 9.2), 3 Warning (o an `search-retention`: arama düğümü henüz sorgu almıyordu; 20 sn sonra `yanki search status` "ready") |
| Sonra, gerçek tarayıcıda | Oturum açma aynı makinede çalıştı (anahtar halkası `LOCAL=machine`); geçmiş 3 mesaj: yedekten öncekilerin hepsi var, sonraki yok; arama yedekten önceki sözcüğü buldu (1 sonuç), sonrakini bulmadı (0) |

Gösterilemeyen: log yedeği zinciri (`NORECOVERY` + log) koşulmadı, tek tam yedek geri yüklendi; payın yedek sırasındaki
yeri ve dosyalı mesajların geri yüklemeden sonraki hâli dosya payı olmadan gösterilemez (sonraki paket).

### 9.5 Denetim 4: gerçek dizinle oturum açma

**(a) API, `deploy\lab\Test-YankiSignIn.ps1`** (sınama düğümünün içinden; Negotiate açık bir deneme hesabıyla, M1'deki
gibi): **9 geçti, 0 başarısız**. `negotiate-sign-in` 200; `session-auth-method` admin listesinde `kerberos`; `ntlm-refused`
adresle giriş 403 `sign_in_refused`, bu isteğin audit satırı `ntlm_not_allowed`; `ldap-sign-in` 200; `non-admin-forbidden`
403; `sign-out` 204 ve token sonra 401; `revoke-one-node` 3/3, iptalden kapanışa ortanca 5,6 ms, en çok 13,6 ms (sınır
1000). `kerberos-ticket` açık kimlik bilgisiyle beklendiği gibi atlandı (kanıt oturumun yöntemi ve audit). İki düğümlü
iptal koşulmadı (tek düğüm).

**Arama kapsamı dışındaki kullanıcı reddedilir.** Birimin dışında hesap açılmadığı ve başka bir hesabın parolası
kullanılmadığı için kapsam dışı kullanıcı, birimdeki üçüncü deneme kullanıcısıdır ve kaynağın `userFilter`'ı onu dışarıda
tutar (adlı sapma: arama tabanının dışında değil, kaynağın kapsamının dışında; oturum açmanın dizinde bulamama yolu
aynıdır). Doğru parolayla LDAP formu 401 `sign_in_failed` (yanlış parolanın gövdesiyle aynı; audit `invalid_credentials`);
açık kimlik bilgisiyle Negotiate 403 `sign_in_refused` (audit `unknown_user`, yöntem `kerberos`). Düğüm o an yalnız iki kullanıcıyı
tanıyordu.

**(b) Gerçek tarayıcıda LDAP formu** (`clients/apps/web/e2e/lab-signin.md` bölüm 3 ve "Her yöntemden sonra"). Tarayıcı bu
makinenin kurulu Edge'i (başsız), istemci yine bu makine; Windows girişi bu tarayıcıdan denenmedi (Negotiate isteği
tarayıcıda kesildi, bu makinenin kimliğiyle hiçbir el sıkışma olmadı). Görülenler:

- Form doğru parolayla açıldı: sohbet listesi sayfayı açmaktan 0,3–1,4 sn sonra görünür (yedi giriş).
- Yanlış parola, bilinmeyen kullanıcı, kapsam dışı kullanıcı ve (denetim 5'ten sonra) devre dışı hesap: dördünde de aynı
  ileti, "Kullanıcı adı ya da parola yanlış.".
- Aynı ada dört yanlış denemeden sonra "Çok fazla deneme yapıldı. 899 saniye sonra yeniden deneyin." (bilinmeyen bir adla;
  gerçek bir deneme hesabına tek yanlış deneme yapıldı, `badPwdCount` okunmadı).
- `DOMAIN\ad` biçimi için istek gitmedi; parola alanı `type="password"`, `autocomplete="current-password"`; adreste parola yok.
- Yöneticinin bağlamında başlatılan doğrudan sohbetin ilk mesajı kullanıcının bağlamında göründü (Enter'dan, sohbeti
  açmak dahil 954 ms); kullanıcının yanıtı yöneticinin açık sohbetine canlı geldi (106 ms).
- Hesap menüsünden "Oturumu kapat": giriş sayfası "Oturum kapatıldı." der, oturum ucu sonra 401.

**(c) Gösterilemeyenler (denenmedi):** tarayıcıdan sessiz Windows girişi (etki alanı üyesi ikinci bir makinede bir kişinin
oturumu ister: K2b'nin istemci makineleri); OIDC (laboratuvarda ADFS yok, adlı istisna).

### 9.6 Denetim 5: admin panelinden dizin eşitlemesi

Önce kaynağın `userFilter`'ı admin API'siyle kaldırıldı ve bir eşitleme üçüncü kullanıcıyı açtı (`created 1`). Sonra gerçek
tarayıcıda: üçüncü kullanıcı bir bağlamda oturum açtı; yönetici grubundaki kullanıcı öbür bağlamda **Yönetim → Kimlik
kaynakları**'nı açtı. Hemen önce dizinde üç değişiklik yapıldı (dördüncü hesap yok): bir kullanıcının görünen adı
değiştirildi, aynı kullanıcı yönetici grubuna eklendi, üçüncü kullanıcı devre dışı bırakıldı.

| Panelde | Görülen |
|---|---|
| "Şimdi eşitle" | Bant: "… için eşitleme istendi (iş …); … Durumu Arka plan işleri ekranındadır." |
| Arka plan işleri | En yeni `ad-sync` satırı "Başarılı", deneme 1 / 3 |
| Denetim kaydı (`directory.sync`) | `"status":"succeeded"`, `"seen":3`, `"updated":2`, `"disabled":1`, `"adminMembers":2` (önceki eşitlemede 1), `"errorCount":0`, süre 25 ms |
| Oturumlar ekranının kullanıcı araması | Yeni görünen ad |
| Devre dışı kullanıcının açık sayfası | Düğmeden 9,1 sn sonra giriş sayfası, "Oturumunuz kapatıldı. Devam etmek için yeniden giriş yapın." (iş, işçinin 10 sn'lik yoklamasıyla 8 sn sonra koştu; rapordan sayfanın dönüşüne 0,6 sn) |
| Gruba eklenen kullanıcı | Yeniden girişte `isOrgAdmin=true`, Yönetim bağlantısı görünür |

### 9.7 Laboratuvarın düzelttiği belge ve betikler

- `deploy/windows/Test-YankiPrerequisites.ps1`: veritabanı henüz yokken (SQL 4060) `Sql`'i Fail sayıyordu; şimdi sunucuyu
  `master` üzerinden denetler ve veritabanını `migrate`'in kuracağını yazar. Düzeltme sınama düğümünde koşuldu: önce Fail,
  sonra Warn (yalnız SQL Server 2022 için).
  SQL Server 4060'ı veritabanı var ama hesabın orada kullanıcısı yokken de verir; bu yüzden betik sonradan `master`'da
  `DB_ID` ile bakar: veritabanı yoksa yukarıdaki satır, varsa **Fail** (hesap onu açamıyor). Bu ikinci hâl laboratuvarda
  değil, geliştirme makinesinin LocalDB'sinde (çevrimdışı bırakılmış bir deneme veritabanıyla, 4060) görüldü.
- `deploy/windows/Test-YankiInstall.ps1`'in başlığı: M3 denetimlerinin bir sanal makinede koştuğu yazıldı.
- `docs/pilot.md` (0, A2; 2; 3.2; 3.5; 3.6), `docs/operations.md` (4.1 "Kabul testi" ve "Bilinen açıklar", 10, 11.2, 12.5),
  `clients/apps/web/e2e/lab-signin.md` (bölüm 3 ve iptalden sonraki ileti).
