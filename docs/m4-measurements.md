# M4 ölçüm kaydı

Durum: **iskelet** (`m4-measure-tools`, 2026-12-06). Bu belgede henüz hiçbir sonuç yoktur. Ölçümü alacak komutlar, koşulların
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
| Dosya payı | (sistem diskinde kümenin klasöründe aracın kendi klasörü, her koşudan sonra silinir; koşu başında boş alan, en az 80 GB ve planlanan yazmanın iki katı: varsayılanlarla ~81 GB) |
| Tarayıcı | (gerçek sağlayıcı mı yedek mi; sağlayıcının kimliği ve sürümü `scanner_proofs`'tan; Defender'ın durumu yalnız ürünün okuduğu kadar) |
| Arama süreçleri | (çalışıyor mu, dizin biçimi, hazır mı; bölüm 3.1'deki soru) |
| Yanında çalışan | (pilotun durumu; laboratuvar sanal makineleri; başka paket; `machine-reserved.flag`) |
| Güç planı | (okunur, değiştirilmez) |
| Günlük düzeyi | (`Information`) |

## 2. Geçerlilik ve başarısızlık

M3 kaydının 8.1'indeki kurallar (yabancı süreç kuralı evre başına, diskin tek yönlü kuralı, üretecin doygunluğu, kayıt dışı
ilk koşu) aynen geçerlidir. Satır 8'in kendi kuralları araçtadır (`docs/load-tools.md` "M4 eklemeleri"). Ayrım şudur:

- **Geçersiz** (yük uygulanmadı ya da ölçülemedi): yükleme evresinde bir an bile yapılandırılan sayıda yükleme uçuşta
  değildi; yuvaların birlikte telde ulaştığı hız hedefin ±%1'inin dışında; bir yükleme evrenin penceresinden sonra bağlandı;
  dosya mesajlarının hızı ±%1'in dışında; bir ek "taranmadı" bitti (tarama koşmadı: kanıt yok ya da tarama kapalı); temiz
  sonuç sayısından az tarama ölçüldü; sınama düğümü dosya ölçülerini yazmadı. M3'ün geçersizlik nedenleri de geçerlidir.
- **Başarısız** (ürün tutmadı): taban akışların sınırı yükleme evresinde ya da dışında aşıldı (her biri ayrı denetim; içinde
  hiç örnek olmayan evre de kalır); bir yükleme ya da dosya mesajı başarısız oldu ya da bitmedi; dosya akışlarında hata, zaman
  aşımı ya da atlanan gönderim var; bir ek boşaltma beklemesinden sonra hâlâ taranıyor, ya da taranamadı ya da zararlı bitti;
  durgun parça sayısı 0 değil; koşunun bir dosyası hiçbir mesaja bağlanmadı. M3'ün başarısızlık nedenleri de geçerlidir.
- **Açık soru (liderin): iki sınıflama liderin metninden ayrılıyor; araç bugün yukarıdaki gibi karar verir.**
  (a) Liderin tanımı başarısız ya da kaybolan dosya mesajının koşuyu "her akış gibi" geçersiz yaptığını söyler. Araç onu
  sunulmuş sayar ve koşuyu **başarısız** yapar (hız kuralı düşmez; ürün aleyhine daha katı). (b) Tersine, yuvaların telde
  ulaştığı hız ±%1 dışında kalırsa ya da bir yükleme evre penceresinden sonra bağlanırsa koşu **geçersizdir**; oysa düğüm
  yüklemeleri bir gigabitten yavaş okuduğunda bu ürünün sonucudur. Önerilen ayrım: üretecin doymadığı gösterildiğinde
  (saat gecikmesi düşük, `clockShortfallBytes` yalnız ürünün yanıtlarından) bu ikisi başarısızlık, yalnız üreteç geç
  kaldığında geçersizlik. Lider karar verene kadar kayıtlı koşuda bu iki durumdan biri görülürse "ölçülemedi" diye kapatılmaz,
  nedeni ayrıca yazılır.

## 3. Satır 8: sıcak yol, dosya yükü altında

### 3.1 Yükün tanımı (liderin kararı, 2026-12-06)

- **Taban.** M3 kaydının 5. bölümündeki madde 3 yükü: 15.000 istemci, `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s,
  ısınma 2 dk, kararlı pencere 20 dk. İşlemci düzeni ve geçerlilik kuralları M3'teki gibidir. Düğüm `api,worker` rollerinde
  koşar, dosyalar açık, düzey 4.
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
- **Açık soru (liderin).** M3'ün 5. bölümü arama rolü çalışırken koştu (`load --search`). M4'ün dizin biçimi 5'tir ve
  `m3pair`'in iki dizini biçim 4'tür. Arama süreçleri o koşulla ancak dizinleri yeniden kurduktan sonra çalışır (50M mesaj).
  Taban "arama rolü çalışırken" mi olacak, yoksa onsuz mu (sapma olarak yazılır), bu liderin kararıdır.

### 3.2 Komut

```powershell
$env:YANKILOAD_RUN_SECRET = '<koşunun sırrı>'
$c = 'server\tools\Yanki.Cluster\bin\Release\net10.0\yanki-cluster.exe'
& $c load --name m3pair --root <küme klasörü> --files [--search]
```

Varsayılanlar satır 8'inkilerdir. Bunlar: `--users` 15.000 (en çok), `--fanout-rate 200`, `--chat-rate 500`, `--warmup 2m`,
`--duration 20m`, `--file-rate 5`, `--upload-duration 5m`, `--upload-at 7m30s` (kararlı pencerenin ortası),
`--upload-concurrency 10`, `--upload-bytes 104857600`, `--upload-rate 12500000`, `--scanner amsi`, `--min-free-gb 80`.

### 3.3 Raporun alanları

`load-report.json` (`yanki-e2e-load/2`) M3'ünkilere ek olarak şunları taşır:

- `generator.files`: dosya mesajları (başarısız, bitmemiş, gönderilen gövde baytı, yükleme süresi), yükleme evresi (nominal
  ve kesim pencereleri, başlayan, bağlanan, başarısız, pencereden sonra bağlanan yükleme, gövde baytları, nominal penceredeki
  bayt ve ulaşılan hız, gönderilen ve yeniden gönderilen parça, en az uçuştaki yükleme ve saniye başına, yerine koyma
  aralığının en büyüğü, yuva saatlerinin 100 ms'yi aşan gerilemede bıraktığı açık (`clockSkips`, `clockShortfallBytes`),
  yükleme süresi, saat gecikmesi, yükleme başına hız), evrenin içinde ve dışında taban akışların ack ve
  canlı teslim dağılımları, başarısızlıklar aşamalarına göre.
- `generator.streams.fileFanout`, `fileChat`, `upload`: dosya akışlarının hedef ve ulaşılan hızı, ack ve canlı teslim
  dağılımları.
- `files`: tarayıcı ve kanıtlanmış sağlayıcı, boşaltma süresi, koşunun bütün ekleri türe, duruma, ayrıntıya, bağlanmışlığa
  göre, taramalar (sayı, p50, p99, en büyük; evrenin içinde ve dışında), sonuçlar, durgun parçalar, düğümün çalışma kümesi
  ve özel belleği, tarama kuyruğunun derinliği, çöp toplama (iki evrede), saniyelik zaman çizelgesi, payın sondaki boyutu
  ve silindiği.

### 3.4 Sonuçlar

Henüz kaydedilmedi.

| Koşu | Başlangıç (UTC) | Karar | Fan-out ack p99 içinde / dışında (ms) | Sohbet ack p99 içinde / dışında (ms) | Canlı fan-out p99 içinde / dışında (ms) | Yükleme bağlanan / başarısız | Telde hız (MB/sn) | En az uçuşta | Tarama p50 / p99 (ms) | Durgun parça | Not |
|---|---|---|---|---|---|---|---|---|---|---|---|
| | | | | | | | | | | | |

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
| 7 | Arama dizinleri (bölüm 3.1'deki soru; seçilirse `search up`, biçim 5'e yeniden kurma) | ~30–45 dk | Dizin başına ~1 kez dizin boyutu |
| 8 | `load --files` × 4 (ilki kayıt dışı; üç geçerli gerekir, en çok sekiz) | Koşu başına ~25 dk | Koşu başına ~38 GB geçici, en çok ~40 GB (silinir; ≥ ~81 GB boş), veritabanına koşu başına ~0,93M mesaj |
| 9 | Masaüstü `measure.ts --recorded` | ~5 dk | — |
| 10 | `cut-desktop` × 5, `cut-web` × 5, sessiz birer | Koşu başına ~3–5 dk | Koşu başına ~0,2 GB geçici |
