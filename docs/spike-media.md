# Medya ön çalışması (`m5-media-spike`): M5'in medya yolunun dayandığı olgular

**Soru:** M5 planının T5, T6, T7, T13 ve T17 kararları ile sahibin K3 yanıtı, LiveKit'in, tarayıcı
kitaplığının, Edge'in ve ikilinin içindeki bir ters vekilin bu projede kimsenin çalışırken görmediği
davranışlarına dayanır. Bu belge her birini bu geliştirme makinesinde en küçük düzenekle sınar ve
"tutar", "tutmaz" ya da "burada karara bağlanamaz" diye yazar.

**Durum:** 2026-12-14'te, atılır `wp/m5-media-spike` dalında koşuldu. Daldan `main`'e yalnız bu
belge alınır; düzenek (vekil, sınama sayfası, deney betikleri) dalda kalır ve oradan yeniden
koşulabilir (§10). Sayılar tanılama amaçlıdır: paylaşılan bir geliştirme makinesinde, loopback
üzerinde, sahte aygıtlarla ölçüldü; hiçbir çıkış satırını kapatmaz.

## 0. Sürümler ve koşullar

| Parça | Sürüm | Kaynak |
|---|---|---|
| LiveKit sunucusu | 1.14.0, resmî `livekit_1.14.0_windows_amd64.zip` | GitHub sürüm sayfası; SHA-256 `9cb90138…842d1e`, sürümün `checksums.txt` dosyasıyla ve GitHub'ın varlık özetiyle **eşleşti** |
| Tarayıcı kitaplığı | `livekit-client` 2.26.3 (npm'deki son kararlı 2.x; tam sürüme sabit) | npm kayıt dizini |
| Ters vekil | `Yarp.ReverseProxy` 2.3.0 (NuGet'teki son kararlı) | NuGet |
| Tarayıcı | Microsoft Edge 159.0.4402.55, Playwright 1.65.1 (deponun sabitlediği) | kurulu Edge, `channel: msedge` |
| Makine | Windows 11 Pro, 32 mantıksal işlemci; düğüm Debug derlemesi, `--environment Production` | — |

Her koşuda: düğüm akış düzeneğinin yoluyla başlatıldı (kendi LocalDB örneği, tohumlanmış
kullanıcılar, üretim içerik güvenlik politikası, yalnız `127.0.0.1`), LiveKit düz bir alt süreçti
(hizmet değil), anahtarı ve sırrı koşu başına bellekte üretilip LiveKit'e ortam değişkeniyle
verildi, tarayıcılar sahte aygıtlarla ve sessiz (`--mute-audio`) koştu. Hiçbir koşuda ekran,
başka bir pencere ya da gerçek kamera ve mikrofon kullanılmadı; bildirim gösterilmedi.

## 1. K3: LiveKit bu makinede yalnız loopback'te çalışabilir mi? — **Evet, bir koşulla**

**Okuma (1.14.0 kaynağı ve bağımlılığı `livekit/mediatransportutil`):** sunucunun açtığı soketler
ve her birini bağlayan ayar:

| Soket | Varsayılan | Bağlayan ayar | Kaynak |
|---|---|---|---|
| Sinyal ve HTTP (7880/TCP) | bütün arayüzler | `bind_addresses` | `pkg/service/server.go` (`net.Listen` her adres için) |
| RTC UDP mux (`rtc.udp_port`) | yerel her IP'de bir soket | `rtc.ips.includes` + `rtc.enable_loopback_candidate` (geri döngü arayüzü yalnız bununla katılır) | `pkg/transport/createmux.go`, `ip.go` |
| RTC ICE/TCP (`rtc.tcp_port`, varsayılan 7881) | **bütün arayüzler** | **yok**: `net.ListenTCP("tcp", {Port})` adres almaz; tek yol `tcp_port: 0` (ICE/TCP kapalı) | `pkg/rtcconfig/webrtc_config.go` |
| TURN (UDP 3478, TLS) | kapalı | `turn.enabled`, `turn.bind_addresses` | `pkg/config/config.go`, `pkg/service/turn.go` |
| Prometheus, hata ayıklama, WebTransport | kapalı (kapı 0) | kendi kapı ayarları, açılırsa `bind_addresses` | `pkg/service/server.go` |
| Dışarıya STUN (giden; dinleyici değil) | `node_ip` boşsa sunucu adresini kendi bulur ve ICE'a Google ile Twilio STUN sunucularını ekler | `rtc.node_ip` açıkça yazılırsa ikisi de olmaz | `pkg/rtcconfig/config.go`, `webrtc_config.go` |

Yani her şey loopback'e bağlanabilir, **yalnız ICE/TCP bağlanamaz ve kapatılmalıdır.** (2026-09'daki
ilk ön çalışma `--dev --bind 127.0.0.1` ile koşmuştu; o kipte 7881/TCP yine bütün arayüzlerde açılır.)

**Yapılandırma** (anahtarlar dosyada değil, `LIVEKIT_KEYS` ortam değişkeninde; webhook satırları
yalnız webhook isteyen koşularda):

```yaml
port: 17880
bind_addresses:
  - 127.0.0.1
rtc:
  udp_port: 17882
  tcp_port: 0                    # ICE/TCP kapalı: adres almadan bütün arayüzlerde dinlerdi
  node_ip: 127.0.0.1             # istemcilere duyurulan adres; STUN ile dış adres aranmaz
  use_external_ip: false
  enable_loopback_candidate: true
  ips:
    includes:
      - 127.0.0.1/32
turn:
  enabled: false
webhook:
  api_key: <koşunun anahtarı>
  urls:
    - http://127.0.0.1:<alıcı kapısı>/hook
logging:
  level: info
```

**Görülen:** özet doğrulandıktan sonra, ilk başlatmadan önce güvenlik duvarında bu çalışmanın
klasörlerini anan kural sayısı **0**'dı. Başlatmadan hemen sonra (0,4–1,5 sn) sürecin soketleri
süreç kimliğiyle okundu: yalnız `TCP 127.0.0.1:17880` dinliyor, `UDP 127.0.0.1:17882` bağlı; iki
katılımcı ses ve görüntü alışverişindeyken aynı okuma değişmedi (yeni dinleyici yok; webhook
alıcısına giden bağlantılar yalnız giden ve loopback). Çalışma boyunca LiveKit on beşi aşkın kez
bu yapılandırmayla başlatıldı ve her seferinde aynı okuma alındı. Hiçbir Windows Güvenliği penceresi
görülmedi. Çalışmanın sonunda, son koşudan sonra kural sayısı yine **0**'dı (toplam kural sayısı
başta ve sonda aynı). Bu sayım yalnız bu çalışmanın klasörlerini kapsar; makinedeki başka kurallar
için hüküm vermez.

**Tarayıcı tarafında bir koşul daha:** Chromium geri döngü arayüzünü ICE'a katmaz; yalnız
`127.0.0.1`'de duyurulan bir sunucuya Edge ancak `--allow-loopback-in-peer-connection` anahtarıyla
bağlanır. Anahtarsız ilk denemede sinyalleşme kuruldu, eş bağlantısı kurulamadı ("could not
establish pc connection"). Akış düzeneği (`m5-e2e-rig`) bu anahtarı koymalıdır.

**K3 hükmü:** LiveKit 1.14.0 bu makinede yukarıdaki yapılandırmayla yalnız loopback'te çalışır.
`m5-e2e-rig` onu tam bu yapılandırmayla, `--allow-loopback-in-peer-connection` ile başlatır;
ICE/TCP bu makinede sınanamaz (kısıtlı ağın TCP yolu laboratuvarındır, 7. satır).

## 2. Nokta 1 — T7: sinyalleşme ikilinin kendi kökeninden — **tutar**

**Düzenek:** düğüme dalda en küçük bir vekil eklendi (`Spike/SpikeMedia.cs`, YARP'ın doğrudan
iletimi, `IHttpForwarder`): `/media/{node}/rtc` ve altı, yapılandırılmış tek düğüm adı (`n1`) için
LiveKit'e iletilir, sorgu korunur; başka ad 404 alır. Sınama sayfası düğümün kendi kökeninden
(`/spike/index.html`) üretim politikasıyla sunuldu (yanıt başlığı her koşuda okundu:
`connect-src 'self' ws://127.0.0.1:<kapı>`, `script-src 'self'`). Medya parçası uygulamanın kendi
tembel modülüdür (§4).

**Görülen:**
- İki ayrı Edge (başsız, sahte aygıt) vekil üzerinden aynı odaya katıldı ve her biri ötekinin sesini
  ve görüntüsünü çözdü (kitaplığın `connect` çağrısından 2,1 sn içinde iki yanda da ilk çözülen
  kare; çözücü `libvpx`, 640×360).
- **Politika ihlali yok:** üç sayfada `securitypolicyviolation` olayı sıfır; sunucunun hata
  bildirimi ucuna giden `csp_violation` satırı sıfır (`client_errors` tablosu sayıldı).
- **Kitaplığın istekleri (2.26.3, gerçek liste; hepsi belirteci sorguda taşır):**

| Ne zaman | Yöntem, yol (vekilin önekinden sonra) | Sorgu parametreleri |
|---|---|---|
| Katılım ve yeniden bağlanma (devam) | WebSocket `GET /rtc/v1` | `access_token`, `join_request` |
| Bağlantı kurulamayınca, nedenini okumak için | `GET /rtc/v1/validate` (fetch) | `access_token`, `join_request` |
| `/rtc/v1` ve doğrulaması 404 verirse (eski sunucu varsayımı) | WebSocket `GET /rtc`, sonra `GET /rtc/validate` | `access_token`, `auto_subscribe`, `sdk`, `version`, `protocol`, `client_protocol`, `adaptive_stream` (+ yeniden bağlanmada `reconnect`, `sid`) |
| Tarayıcı çevrimdışı/çevrimiçi olunca (yalnız kaynaktan; burada tetiklenmedi) | `HEAD` önekin kendisi (`/media/n1`) | yok |

  `join_request` base64 bir protobuf'tır ve istemcinin SDP teklifini taşır (ICE kimlik bilgileri ve
  adayları): o da belirteç gibi günlüğe girmemelidir. LiveKit tarafında yollar
  `pkg/service/rtcservice.go`'da sayılıdır (`/rtc`, `/rtc/validate`, `/rtc/v1`, `/rtc/v1/validate`);
  vekilin sayacağı liste tam bu dördüdür, `HEAD` öneki de vekilde 200 ya da 404 ile yanıtlanmalıdır
  (yanıtlanmazsa SPA geri dönüşü `index.html` döner). Bu yalnız `HEAD`'e özgü değildir: `/media`
  sunucu öneklerinden biri olmadığı için altındaki eşleşmeyen her `GET` ve `HEAD` aynı yola düşer,
  başka bir kökenden gelirse sorgusuyla `PublicUrl`'e yönlendirilir (kaynak okuması; §9).
- **Yanlış belirteç:** vekil üzerinden 401 ve LiveKit'in iletisi istemciye ulaştı ("token signature
  is invalid"); kitaplık nedeni `validate` ile okudu.
- **Yapılandırılmamış düğüm adı:** vekil 404 verdi; kitaplık bunu "v1 yolu yok" sayıp eski yola
  düştü ve **pes etmedi**: 20 saniyede 43–45 istek, yine deniyordu (ilk koşuda 75 saniyeyi aştı).
  İstemci kendi süre sınırını koymalıdır (§9).
- **Başlıklar:** tarayıcı WebSocket isteğinde `Connection, Host, User-Agent, Accept-Encoding,
  Accept-Language, Cache-Control, Cookie, Origin, Pragma, Upgrade, Sec-WebSocket-*`, `validate`
  isteğinde `Accept, Cookie, Referer, sec-ch-ua*` gönderir (vekilin satırları; yalnız adlar
  yazıldı). LiveKit'in el sıkışmadan başka bir başlığa ihtiyacı yoktur: kökeni denetlemez
  (`CheckOrigin` her zaman doğru), belirteci `Authorization` başlığından, yoksa sorgudan alır
  (`pkg/service/auth.go`). Vekilin **geçirmemesi gerekenler:** `Cookie` (oturum çerezimiz medya
  düğümüne gitmez; katılım çerez atılarak çalıştı), istemcinin `X-Forwarded-For`, `X-Real-IP`,
  `Forwarded` ve `CF-Connecting-IP` başlıkları (LiveKit istemci adresini önce `CF-Connecting-IP`'den,
  sonra `X-Forwarded-For`'un **ilk** girdisinden okur: `pkg/service/utils.go` `GetClientIP`) ve
  `Authorization` (sorgudaki belirtecin önüne geçer). Vekil kendi `X-Forwarded-For`'unu yazar.
- **Bir vekilli WebSocket'in düğüme bedeli:** 50 ek vekilli sinyal bağlantısı açıkken düğümün özel
  belleği 114,0 → 123,6 MB ve ikinci koşuda 117,4 → 124,7 MB (bağlantı başına ~150–190 kB, çöp
  toplayıcı gürültüsüyle), iş parçacığı 56 → 67/68, tutamaç 861 → 1015 (bağlantı başına ~3: istemci
  ve üst akış soketi). Bağlantı başına iş parçacığı yoktur (YARP eşzamansız kopyalar; iş parçacığı sayısı havuzun büyümesidir, bağlantılar
  kapanınca 88–97'ye çıktı). Ölçüm süreç sayaçlarından (PowerShell `Get-Process`), Debug derlemesi.
- **Düğüm arama sürerken öldürüldü ve yeniden başlatıldı** (süreç sonlandırma; 6,0 sn sonra yeniden
  başlatıldı): medya kesilmedi (A'nın B'den çözdüğü kare sayısı kesinti boyunca 825 → 926 → 1341 diye
  arttı). İki koşuda kitaplık dört sayfada da `+15–312 ms`'de `signalReconnecting`, `+7,1–9,2 sn`'de
  (düğümün yeniden hazır olmasından hemen sonra) `reconnected` dedi; `reconnecting` (tam yeniden
  bağlanma) **demedi**. Kişi bir şey görmez (arayüz `signalReconnecting`'i göstermezse).
- **Düğümün düzenli durdurulması ölçülmedi.** Sert öldürmeyle aynı olacağı varsayılamaz: düğüm
  `HostOptions.ShutdownTimeout`'u boşaltma süresi + 15 sn'ye kurar (`YankiHostFactory`); gerçek zamanlı
  boşaltma yalnız kendi istemci bağlantılarımızı kapatır, vekilli WebSocket'leri değil. Kestrel açık
  istekleri (YARP'ın yükseltilmiş uzun ömürlü soketleri dahil) bu süre dolana kadar bekler, sonra
  keser (kaynak okuması). Yani güncelleme ya da sıralı yeniden başlatmada her aramanın sinyal soketi
  durdurmayı boşaltma + 15 sn tutabilir ve istemci `signalReconnecting`'i ancak sonunda görür (§9).

**T7 hükmü: tutar.** Vekil yolu üretim politikası değişmeden çalışır.

## 3. Nokta 2 — T7'nin zamanda bedeli — **2. satırı tehdit etmez**

**Yöntem:** A odada kalıp yayınlar; B katılır, kamera ve mikrofonu yayınlar, iki yanda da ilk
çözülen kareyi bekler, ayrılır; vekilli ve doğrudan kipler sırayla değişir. Süre: B'nin `connect`
çağrısından ilk çözülen görüntü karesine ve ilk çözülen ses örneklerine kadar, iki yanda,
tarayıcının kendi istatistiğinden (`inbound-rtp` `framesDecoded`, `totalSamplesReceived`; 10 ms'de
bir yoklandı). Tek saat (iki tarayıcı aynı makinede). Kip başına 35 katılım, ilk 5'i atıldı.
Koşullar: loopback, sahte aygıtlar (Chromium'un sahte kamerası 1280×720 istendi), yazılım çözücü
(`libvpx`), başsız Edge. Doğrudan kipte sayfa LiveKit'in kendi kökenine üretim politikasıyla
bağlanamayacağı için o bağlamda politika atlandı (vekilli kipte atlanmadı).

| Kip | Yan | n | p50 | p95 | en kötü |
|---|---|---|---|---|---|
| Vekilli | katılan, odadakini çözer | 30 | 201 ms | 218 ms | 220 ms |
| Vekilli | odadaki, katılanı çözer | 30 | 300 ms | 472 ms | 514 ms |
| Doğrudan | katılan, odadakini çözer | 30 | 200 ms | 222 ms | 231 ms |
| Doğrudan | odadaki, katılanı çözer | 30 | 297 ms | 325 ms | 325 ms |

"Odadaki" yanı, katılanın bağlandıktan sonra yayına başlamasını da içerir. Vekil p50'ye bir şey
eklemez; p95'teki fark vekilli kipte görülen üç-dört ~470–510 ms'lik katılımdan gelir ve bu
koşullarda 2 sn sınırının çok altındadır. Laboratuvarda ve gerçek ağda planın §6'sındaki kurallarla yeniden ölçülür (2. satır).

## 4. Nokta 3 — T13: medya parçasının boyutu — **tutar; bütçe önerisi 150 kB**

**Yöntem:** kitaplık M5'in kullanacağı biçimde, uygulamanın kendi üretim derlemesinde tembel bir
parça olarak içe aktarıldı (`src/features/calls/room/media.ts`: oda, yerel ve uzak izler, aygıt
listesi ve değiştirme, ekran paylaşımı, T17 ayarları; uçtan uca şifreleme ve bileşen paketi yok).
İlk yükte ona yalnız bir yükleyici (`import()`) başvurur. Ölçü deponun aracıyla
(`node scripts/measure-size.mjs`, `vite build`'den sonra; gzip düzey 9).

| | ham | gzip | brotli |
|---|---|---|---|
| Tembel parça (`assets/media-*.js`, tek parça) | 558,68 kB | **145,59 kB** | 120,56 kB |
| Karşılaştırma: kitaplığın tamamı (`export *`) | 599,49 kB | 155,79 kB | 128,75 kB |
| İlk yük, değişiklik öncesi / sonrası | — | 247,08 / 247,12 kB | — |

- **İlk yüke girmeyen:** ilk yük 0,04 kB büyüdü; bu, yükleyicinin kendisidir. İlk yükün dosya
  sayısı aynı (18); medya parçası `index.html`'in hiçbir `script` ya da `modulepreload`
  başvurusunda değildir.
- **Dışarıda kalabilen:** uçtan uca şifreleme işçisi ve gürültü süzgeci işçisi ayrı dosyalardır ve
  derlemeye hiç girmedi; bileşen paketi alınmadı. Ağaç sarsma kitaplığın tamamına göre yalnız
  ~10 kB kazandırır.
- **Dışarıda kalamayan:** kitaplık tek bir önceden paketlenmiş ESM dosyasıdır (kaynak haritası
  baytların %99,8'ini o dosyaya bağlar); `Room` sınıfı motoru, LiveKit protokolünün protobuf
  tanımlarını ve çalışma zamanını, `webrtc-adapter` uyumluluk katmanını, veri akışlarını, veri
  izlerini ve RPC'yi kendi grafiğine çeker. Bunlar `Room` kullanıldıkça ayrılamaz.
- **Öneri:** `LAZY_BUDGETS`'a "calls: media library" satırı, **150 kB gzip** (ölçülen 145,59 kB +
  sarmalayıcının büyümesi için ~4 kB). Arama penceresinin arayüzü ayrı bir satır taşısın
  (`m5-web-call` ölçer); kitaplığın sürüm yükseltmesi bu satırı yeniden ölçtürür.

## 5. Nokta 4 — T13 ve T17: tarayıcı

**Aygıtlar (başsız Edge, sahte aygıtlar):** `getUserMedia` ses ve görüntü verdi (`Fake Default
Audio Input`, `fake_device_0`, 1280×720). Listede 3 ses girişi, **1** kamera, 3 ses çıkışı var.
Mikrofon değiştirme çalıştı (`switchActiveDevice` doğru döndü, iz etiketi `Fake Audio Input 2`
oldu); sahte aygıtta tek kamera olduğu için kamera değiştirme yalnız aynı aygıta yapılabildi
(gerçek bir değiştirme gösterilmedi). Ses çıkışı listelenir (`setSinkId` yolu).

**Yayın ayarları:**
- VP8, **üç eşzamanlı katman** kabul edildi: `q` 320×180 (160 kbps), `h` 640×360 (450 kbps),
  `f` 1280×720 (1,7 Mbps); kodlayıcı `SimulcastEncoderAdapter (libvpx ×3)`, yazılım. Bozulma tercihi
  `maintain-resolution` (sarmalayıcıda yayın varsayılanı olarak yazıldığı için kamerada da; üründe
  yalnız ekran paylaşımına yazılmalı).
- Opus **DTX kabul edildi** (gönderenin codec satırı `usedtx=1`).
- **RED etkin görülmedi:** `red: true` hata vermedi, ama gönderenin ve alıcının istatistiğinde codec
  `audio/opus`tu, `audio/red` hiç görünmedi. Kitaplık RED'i yalnız izin verilen codec'ler listesine
  ekliyor (`setCodecPreferences`, Opus önce); nedenini bu çalışma bulmadı.
- **Görünmeyene abone olmama ve uyarlanır akış** (abonenin görüntü öğesi değiştirildi; saniyede bir
  okundu): 640×360'lık öğe `h` katmanını aldı (~330 kbps) ve yayıncı **1 sn içinde** `f`'yi
  durdurdu. Öğe 160×90'a küçülünce abone 1 sn içinde `q`'ya (320×180, ~140 kbps) geçti, yayıncı
  `h`'yi ~6 sn sonra durdurdu. Öğe gizlenince (`display: none`) abone **1–2 sn içinde** hiç veri
  almadı (0 kbps) ve yayıncı ~6–7 sn sonra `q`'yu da durdurdu: hiçbir katman gönderilmez. Öğe ekran
  dışındayken de 0 kbps. Geri gösterilince 1 sn'de `q`, 2 sn'de `h` geri geldi. Yayıncının 5–6 sn'lik
  gecikmesi LiveKit'in `video.dynacast_pause_delay` varsayılanıdır (5 sn).

**Ekran paylaşımı (`getDisplayMedia`):** yalnız sınamanın kendi sekmesi paylaşıldı:
`--use-fake-ui-for-media-stream` **olmayan** ayrı bir başsız Edge, `--auto-accept-this-tab-capture`
ve `preferCurrentTab: true` ile. Sonuç `displaySurface: "browser"` (sayfa bunu denetler; başka bir
yüzey gelseydi izi hemen durdururdu), 1500×1050, iki katman (`q` 750×525, `h`; 2,5 Mbps),
`maintain-resolution`, `libvpx`. Başsız kipte çalışır.

**Zil ve kendiliğinden çalma (`--mute-audio`; önemli olan `play()`'in kabulü):** sayfa zil
WebSocket'ini kendisi açar, sürücü yalnız düğümden çerçeveyi gönderir ve sonucu sonra okur
(Playwright betik değerlendirmesini kullanıcı hareketiyle yapar; o yüzden her durum yeni bir sayfa
yüklemesidir ve sonuç ancak çerçeveden sonra okunur).

| Durum | Yeni `Audio().play()` | İlk tıklamada başlatılıp tutulan öğe | Web Audio `AudioContext` |
|---|---|---|---|
| Tıklama yok, ön sekme (başsız ve başlı) | `NotAllowedError` | — | `suspended` |
| Tıklama yok, arka sekme (tarayıcının açtığı arka plan sekmesi)¹ | `NotAllowedError` | — | `suspended` |
| Tıklama yok, simge durumundaki pencere (başlı)¹ | `NotAllowedError` | — | `suspended` |
| Önceki oturumda tıklayıp zil duymuş profil, bu oturumda tıklama yok | `NotAllowedError` | — | `suspended` |
| Yüklemeden beri bir gerçek tıklama | çaldı | çaldı | `running` |

¹ Odak öykünmesi altında ölçüldü, gerçek bir arka plan durumu değil: Playwright her sayfayı görünür
ve odaklı gösterdi (aşağıda). Bu iki satır arka sekmenin ya da simge durumunun davranışını göstermez;
gösterdikleri, ön sekmedeki tıklamasız sonucun aynısıdır.

Bütün satırlar **yeni bir profille ve sessiz** koşuldu; yönetilen bir kurulumda yöneticinin Edge
ilkeleri (`AutoplayAllowed`, `AutoplayAllowlist`; Yankı'nın kökeni için) bu sonucu değiştirebilir.
Bu ilkeler burada sınanmadı (makinenin ilkelerine dokunulmaz): laboratuvarda ya da pilotta denenecek.

Edge'in kuralı belge düzeyindeki kullanıcı etkinleşmesidir: sayfa yüklendiğinden beri bir tıklama
yoksa ne yeni öğe, ne önceden hazırlanmış öğe, ne Web Audio ses çıkarır; bir tıklamadan sonra her
yol çalışır ("ilk tıklamada başlatıp tutmak" ek bir şey kazandırmaz, tıklamanın kendisi yeter).
Kullanılmış profil (bir önceki oturumdaki tıklama ve ses) bu ölçümde bir şey değiştirmedi; Chromium'un belgesine
göre medya katılım puanı oturumlar boyunca biriken sesli oynatmaya dayanır; sessiz koşan bir
sınamada oluşmaz: gerçek bir kullanıcının profili bu konuda **burada karara bağlanamaz.** Görünürlük
burada ölçülemedi: Playwright sayfalara odak öykünmesi uyguladığı için her durumda sayfa kendini
`visible` ve odaklı gördü; tıklamasız ön sekmede bile ses reddedildiğinden arka sekme ve simge
durumu için sonuç en az bu kadar kötüdür, tıklamadan sonra arka plandaki davranış ise
**burada karara bağlanamaz.**

**Arka sekmenin zamanlayıcıları ve WebSocket'i, uyuyan sekme: burada karara bağlanamaz.** Başlı
Edge'de (simge durumunda, ekran dışında), Playwright'ın kısma önleyici anahtarları kaldırılarak,
tarayıcının kendisinin açtığı bir arka plan sekmesinde yedi dakika ölçüldü: sayfa kendini her an
`visible` gördü, 1 sn'lik zamanlayıcı dakikada 60 kez çalıştı (en büyük boşluk 1014 ms), dakikada bir
gönderilen zil çerçevesi 3–5 ms içinde işlendi, soket açık kaldı; `Page.setWebLifecycleState` ile
"donduruldu" denen sayfada da zamanlayıcı 22 sn boyunca çalıştı. Yani Playwright'ın odak ve
görünürlük öykünmesi altında sayfa hiç arka plana geçmedi; bu sayılar arka sekmeyi değil görünür
sekmeyi anlatır. Edge'in kısmasını ve uyuyan sekmesinin neyi kaybettirdiğini görmek Playwright'sız,
gerçek bir kullanıcı oturumunda bir el denemesi ister (laboratuvar ya da pilot; §9). K5'in
işletim belgesindeki cümlesi o güne kadar "uyuyan sekme çalmaz" diye kalır.

## 6. Nokta 5 — T5 ve T6: arka ucun yaslanacağı sunucu davranışı

Bütün katılımlar vekil üzerinden, üretim politikasıyla; webhook'lar düzeneğin `127.0.0.1`'deki
alıcısına.

**(a) RoomService ile çıkarılan, elindeki belirteçle dönerse.**
- Kitaplık katılır katılmaz sunucudan yenilenmiş bir belirteç alır (sunucu katılımda bir kez,
  sonra beş dakikada bir yeniler: `pkg/service/roommanager.go`); istemcide iki belirteç vardır.
- Çıkarılan `PARTICIPANT_REMOVED` (neden 4) ile 6 ms içinde düşer.
- **Varsayılan kurulumda (`token_revocation` kapalı):** asıl belirteçle de yenilenmiş belirteçle de
  **hemen geri katıldı.**
- **1.14.0'ın iptal listesi kendi kurulumumuzda çalışır** (`token_revocation: { enabled: true }`,
  yerel depo; Redis gerekmez). İptal, belirtecin `nbf`'ine bakar ve **bir dakikalık pay** bırakır
  (`pkg/service/auth.go` `isTokenRevoked`):

| Çıkarma isteği | Asıl belirteç | Yenilenmiş belirteç | Çıkarmadan sonra üretilen belirteç |
|---|---|---|---|
| 5 sn'lik belirteç, `revoke_token_ts` yok | **katıldı** | **katıldı** | katıldı |
| 5 sn'lik belirteç, `revoke_token_ts` = şimdi | 401 "revoked" | 401 "revoked" | katıldı |
| 120 sn'lik belirteç, `revoke_token_ts` yok | 401 | **katıldı** | katıldı |

  Yani payı kapatan, çıkarma isteğinde `revoke_token_ts`'nin (şimdi; ±60 sn içinde olmalı) yazılmasıdır.
  İptal kaydının ömrü `token_revocation.ttl`'dir (varsayılan 11 dk 10 sn; verilen belirteçlerin
  ömründen uzun tutulmalı).

**(b) İzinlerini yazmayan belirteç** (yalnız `roomJoin` ve `room`): sunucu `canSubscribe`,
`canPublish`, `canPublishData` **verdi** (`canPublishSources` boş = hepsi), mikrofon yayını kabul
edildi; `hidden`, `recorder`, `canUpdateMetadata` **verilmedi** (yanlış). Plan T5'in "yazılmayan
verilmiş sayılır" cümlesi yayın, abonelik ve veri için doğrudur; gizli ve kaydedici bayrakları
yazılmazsa verilmez.

**(c) Süresi geçmiş belirteç:** ilk bağlantıda süre **60 saniyelik payla** denetlenir: süresi 30 ve
59 sn önce dolmuş belirteçler katıldı, 61 ve 120 sn önce dolmuşlar 401 "token is expired" aldı.
Bağlı istemci belirtecinin süresi (ve payı) geçtikten 90 sn sonra hâlâ bağlıydı; o anda zorlanan
tam yeniden bağlanma da başarılı oldu (kitaplık yenilenmiş belirteci kullanır).

**(d) Aynı kimlikle ikinci bağlantı:** ilk bağlantı 61 ms içinde `DUPLICATE_IDENTITY` (neden 2) ile
düştü; istemci bu nedeni okuyabilir. Webhook sırası: `participant_joined` (eski oturum kimliği),
`participant_left` (eski kimlik), sonra `participant_joined` (yeni kimlik): ayrılış yenisinin
katılışından **önce** gelir ve iki olay farklı `participant.sid` taşır.

**(e) Webhook'lar.** Bir odanın yaşamındaki olaylar: `room_started`, `participant_joined`,
`track_published` (iz başına), `track_unpublished`, `participant_left`, `room_finished`.
Kimlik doğrulama: `Authorization` başlığında, API sırrıyla HS256 imzalı bir JWT; `iss` API
anahtarıdır, `sha256` iddiası gövdenin SHA-256 özetidir (base64): imza ve ham gövdenin özeti
denetlenir; düzeneğin denetimi her olayda geçti. **Alıcı 65 sn kapalıyken:** odanın dört olayı
(`room_started`, `participant_joined`, `participant_left`, `room_finished`) LiveKit günlüğünde
"failed to send webhook" ile **15'er saniye arayla** birer birer düştü; alıcı geri geldikten sonra
**hiçbiri gelmedi.** Kaynak bunu doğrular (`livekit/protocol` `webhook/resource_url_notifier.go`):
olaylar kaynak başına sırayla kuyruğa girer, her gönderim `go-retryablehttp`'in varsayılanıyla
dört kez yeniden denenir (1, 2, 4, 8 sn bekleme; deneme başına 10 sn zaman aşımı), kuyrukta 30 sn'den
uzun bekleyen olay atılır, kuyruk 200 olayda doludur. Kaybolan olay **kalıcı olarak kaybolur**: T4'ün
mutabakatı zorunludur.

**(f) Sunucu süreci iki katılımcı odadayken öldürüldü ve hemen yeniden başlatıldı** (üç koşu;
düzenek ilk `signalReconnecting`'i görür görmez aynı adreste yeni süreci başlattı): kitaplık `+29–500 ms`'de
`signalReconnecting`, `+1,0–1,7 sn`'de `reconnecting` (tam yeniden bağlanma; önce "Received leave
request while trying to (re)connect": yeni süreç eski oturumu tanımaz) dedi. Aynı adreste yeni bir
süreç ayağa kalkınca kitaplık kendi başına `+1,2–1,8 sn`'de `reconnected` dedi (oda otomatik yeniden
kuruldu, katılımcılar yeni oturum kimlikleriyle). T6'nın kuralıyla yapılan (yeniden bağlanma
görülünce ayrıl, yeni belirteçle katıl) katılım çağrıdan 130–140 ms sonra bağlandı; bir koşuda
karşı tarafın görüntüsü kesintiden 3,7 sn sonra yeniden çözüldü. **Ancak üç koşunun ikisinde yeni
sürece yalnız ses geri geldi:** her iki yöntemde de kamera yeniden yayımlanmadı (sunucuda katılımcı
başına tek `track_published`; yayıncının kendi listesinde kamera yayımlı görünüyordu). Nedeni bu
çalışmada bulunmadı (iki başarısız koşuda aynı tarayıcıda önceden başka sayfalar sahte kamerayı
kullanmıştı). Ayrıca: **düğümün** yeniden başlaması yalnız `signalReconnecting` üretir, medya
akmaya devam eder (§2).

**Dikkat: yukarıdaki üç koşuda `reconnecting`'i üreten, aynı adreste hemen ayağa kalkan yeni
süreçti** (devam isteğini bir ayrılma isteğiyle yanıtladı; o ayrılma tam yeniden bağlanmayı
zorladı). T6'nın asıl durumu, canlı bir düğümün (vekilin) arkasında **ölü kalan** medya düğümü,
ayrıca bir kez koşuldu (`SPIKE_ONLY=h`; LiveKit öldürüldü, yeniden başlatılmadı, iki katılımcı
vekil üzerinden):
- Kitaplık iki sayfada da `+119` ve `+148 ms`'de `signalReconnecting` dedi. Devam denemeleri vekilde
  502 aldı (düğümün istek günlüğünde `GET /rtc/v1` 502 ×20, `GET /rtc/v1/validate` 502 ×20); kitaplık
  her başarısız devamı yine devam saydı.
- `reconnecting` (tam yeniden bağlanma) ancak `+15,9` ve `+16,2 sn`'de geldi: sinyal değil, eş
  bağlantısının ICE'ı "failed"a düşünce ("peerconnection failed", `+15,8` ve `+16,2 sn`). Ardından
  `+17,6` ve `+19,7 sn`'de yeniden `signalReconnecting`.
- Kitaplık on denemeden sonra `+86,3` ve `+87,3 sn`'de pes etti (`disconnected`, "could not recover
  connection after 10 attempts").
- Gelen medya öldürmeyle birlikte durdu: A'nın B'den çözdüğü görüntü karesi sayısı öldürme anından
  pes edene kadar hiç artmadı. (Düğüm yeniden başlarken ise medya akmaya devam etmişti, §2.)

Yani bu sürümde ölü bir medya düğümünü sinyal olaylarından ayırt eden tek erken işaret
`signalReconnecting`'tir ve düğümün kendi yeniden başlamasında da aynı olay gelir; ikisini ayıran
gözlenen fark, gelen medyanın durup durmadığıdır. `reconnecting`'i beklemek, ölü medya düğümünde
~16 sn bekletir (tek koşu, loopback; süre Chromium'un ICE zaman aşımına bağlıdır).

**(g) Katılımcılar içerideyken `DeleteRoom`:** katılımcı 5 ms içinde `ROOM_DELETED` (neden 5) ile
düştü; webhook'lar `participant_left` ve hemen ardından `room_finished`. Son katılımcının ayrıldığı
oda `room_finished`'ı **20,1 sn** sonra verdi (`departure_timeout` varsayılanı 20 sn). Kimse katılmadan
`CreateRoom` ile açılan oda 258 sn içinde kapanmadı; varsayılan `empty_timeout` 300 sn'dir
(yapılandırma ve RoomService belgesi; kapanışın kendisi burada beklenmedi).

## 7. Nokta 6 — adresteki belirteç

**Bugün adresi (sorgusuyla) yazabilecek her yer** (düğümün günlük yapılandırması: Serilog, en az
düzey `Yanki:Logging:MinimumLevel`, `Microsoft.AspNetCore` **sabit** Warning'e,
`Microsoft.EntityFrameworkCore` Warning'e ezilir: `Logging/YankiLogging.cs`):

| Yer (günlük kategorisi) | Düzey | Adresi yazar mı | Bu çalışmada görülen |
|---|---|---|---|
| `Yarp.ReverseProxy.Forwarder.HttpForwarder`, olay 9 "Forwarding": "Proxying to {targetUrl}" | **Information** | **Evet, sorgu dahil tam üst akış adresi** | Information düzeyinde (ürünün varsayılanı) vekilli her istekte bir satır; Debug koşusunda da aynı. **Belirteç ve `join_request` düğümün günlüğünde bulundu.** |
| Aynı kategori, "Received HTTP/1.1 response {statusCode}" ve hata satırları | Information / Warning | Hayır (durum ve hata türü) | — |
| İstek günlüğü (`Serilog.AspNetCore` `RequestLoggingMiddleware`, "HTTP {RequestMethod} {RequestPath} ...") | Information | Hayır: `RequestPath` sorgusuzdur | `/media` satırlarının hiçbirinde sorgu yok |
| `Microsoft.AspNetCore.Hosting.Diagnostics` "Request starting ... {QueryString}" | Information | Evet | Yazılmadı: kategori Warning'e ezili; ezme kaldırılırsa yazar |
| `Microsoft.AspNetCore.Server.Kestrel*` (bozuk istek hedefi Debug'da) | Debug | Bozuk hedefte evet (okuma) | Yazılmadı: Warning'e ezili |
| `Microsoft.AspNetCore.Routing`, `...WebSockets` | Debug | Hayır, rota şablonu (okuma) | Ezili |
| Ölçüler (`http.server.request.duration` `http.route`; YARP ve Kestrel sayaçları) | — | Hayır: rota şablonu ya da hedef önek (okuma) | — |
| İstemcide: tarayıcı konsolu, başarısız WebSocket'te | — | **Evet, tam adres** ("WebSocket connection to 'ws://…?access_token=…' failed") | Görüldü; akış düzeneğinin konsol kaydı ve izleri bunu taşır |
| LiveKit'in kendi günlüğü (info) | — | Hayır | Aranıp bulunmadı |

Düzeltmeden önce: vekilli bir katılımdan sonra düğümün Debug düzeyindeki günlüğünde belirteç
arandı ve **bulundu**; yazan yalnız `Yarp.ReverseProxy.Forwarder.HttpForwarder`'dı (bu çalışmanın
vekilinin kendi satırı yalnız parametre adlarını yazar). Aynı arama Verbose düzeyindeki bir
koşuda tekrarlandı: belirteci yine
yalnız `Yarp.ReverseProxy.Forwarder.HttpForwarder` "Forwarding" yazdı (vekilli her istekte bir
satır); `Microsoft.AspNetCore.*` kategorileri Verbose'da da Warning'e ezili kaldı, istek günlüğünün
318 `/media` satırının hiçbiri sorgu taşımadı. Tablodaki "okuma" satırları (Kestrel, Routing,
WebSockets, ölçüler) bu koşularda yazılmadıkları için kaynağa ve çerçevenin belgesine dayanır.

## 8. Plan kararlarına hüküm

- **T5: değişiklikle tutar.** (1) "Yazılmayan izin verilmiş sayılır" yayın, abonelik ve veri için
  doğrudur; `hidden` ve `recorder` yazılmazsa verilmez (belirteç yine her izni açıkça yazsın).
  (2) 1.14.0'ın iptal listesi kendi kurulumumuzda çalışır: `token_revocation.enabled: true` açılsın
  ve **çıkarma isteği her zaman `revoke_token_ts`'yi yazsın** (yazılmazsa son bir dakikada üretilen
  ya da yenilenen belirteç iptale takılmaz). Sunucunun çıkarılanlar listesi ve yeniden çıkarma ikinci
  kalkan olarak kalır (iptal kaydı süreç belleğindedir; LiveKit yeniden başlarsa kaybolur). (3) Bir
  kimliğe tek bağlantı ve webhook'ların oturum kimliğiyle eşleştirilmesi gözlenen sırayla tutarlıdır.
  (4) Belirteç süresi ilk bağlantıda **60 sn payla** denetlenir: kısa ömür bu kadar uzar.
- **T6: tetiğin cümlesi liderin kararıdır; gözlenen:** düğümün (vekilin) yeniden başlaması yalnız
  `signalReconnecting` üretir ve medya akmaya devam eder. Ölü kalan medya düğümü de önce yalnız
  `signalReconnecting` üretir (~0,1 sn); `reconnecting` ancak ~16 sn'de (ICE zaman aşımı), kitaplığın
  pes etmesi ~86 sn'de gelir (§6 f). Dolayısıyla "tetik `reconnecting`" tek başına T6'nın yasakladığı
  beklemeyi getirir, "tetik `signalReconnecting`" ise her düğüm yeniden başlamasında gereksiz bir
  yer sorusu (ve taşıma) doğurur. Önerilen biçim (sınanmadı): `reconnecting`, **ya da** kısa bir
  sınırı (ör. 2–3 sn) aşan `signalReconnecting`, **ya da** gelen medyanın durduğu bir
  `signalReconnecting`. Yeni adres ve belirteçle katılım ~0,13 sn'de bağlanır. Kamera yeniden
  yayınının üç koşunun ikisinde gelmemesi açık bir sorundur (§9).
- **T7: tutar.** Vekilin yolları `/rtc`, `/rtc/validate`, `/rtc/v1`, `/rtc/v1/validate` (artı önekin
  `HEAD`'i); hepsi belirteci sorguda taşır; zaman bedeli 2. satırı tehdit etmez; `Cookie` ve
  istemcinin iletim başlıkları geçirilmez. YARP'ın kendi `HttpForwarder` kategorisi bugün adresi
  belirteçle yazar: kapatılmadan vekil açılmaz. `/media` altında hiçbir istek SPA geri dönüşüne ya
  da `PublicUrl` yönlendirmesine düşmez (§9).
- **T13: değişiklikle tutar.** Medya parçası 145,59 kB gzip, ilk yüke girmez; bütçe 150 kB önerilir.
  Zil için önerilen cümle (planın cümlesini lider belirler): "Yeni bir profilde, sayfa
  yüklendiğinden beri tıklama yoksa Edge her ses yolunu reddeder (ön sekmede bile; ilk tıklamada
  başlatıp tutmak ve Web Audio bunu değiştirmez); görsel zil ve bildirim her zaman kalır; BT, Yankı
  kökeni için `AutoplayAllowlist` ilkesiyle sese izin verebilir, laboratuvarda ya da pilotta
  doğrulanacak." Kullanılmış gerçek bir profil, arka sekme ve simge durumu burada ölçülemedi (§5).
- **T17: değişiklikle tutar.** VP8 üç katman, uyarlanır akış, görünmeyene abone olmama ve Opus DTX
  açık ve etkilidir; ekran paylaşımı `maintain-resolution` ile çalışır. **RED etkin görülmedi**:
  `m5-web-call` RED'in gerçekten seçildiğini istatistikten doğrular (codec sırası ya da sunucu
  ayarı) ya da planın cümlesi "RED istenir" diye yumuşar.

## 9. Sonraki paketler için

- **`m5-media-proxy`:** dört yolu ve önekin `HEAD`'ini say, başkasını reddet. `Cookie`, istemcinin
  `X-Forwarded-For`, `X-Real-IP`, `Forwarded`, `CF-Connecting-IP` ve `Authorization` başlıklarını at,
  kendi `X-Forwarded-For`'unu yaz. `Yarp.ReverseProxy.Forwarder.HttpForwarder` kategorisini
  Information'da susturmak yetmez: o kategoride "Forwarding" olayı adresi yazar; kategori için
  Warning'in altı kapatılsın ve testi Verbose düzeyinde koşsun (belirteç ve `join_request` aranır).
  `IHttpForwarder` doğrudan iletimi yeterli, rota yapılandırması gerekmez; bağlantı başına iş
  parçacığı yoktur. `Microsoft.AspNetCore` ezmesi bir gün yapılandırılabilir olursa
  `Hosting.Diagnostics` sorguyu yazar: o kategori ayrıca kapalı tutulmalı.
  Vekilli soketler boşaltma başlayınca kapatılsın (`ApplicationStopping` ya da boşaltma sinyali):
  kitaplık başka bir düğüm üzerinden devam eder ve kapanış süresini (boşaltma + 15 sn) beklemez (§2).
  `/media` düğümün sunucu önekleri arasında değildir (`WebAppHosting.ServerPrefixes`: `/api`, `/ws`,
  `/healthz`, `/readyz`, `/openapi`): hiçbir uca uymayan her `GET` ya da `HEAD` (dört yolun dışındaki
  bir yol, kitaplığın gelecekteki bir yolu, bilinmeyen bir düğüm adı) uygulama dalına düşer ve 200
  ile `index.html` alır; isteğin kökeni `PublicUrl`'den farklıysa sorgunun tamamıyla (`access_token`,
  `join_request`) bir yönlendirme alır ve belirteç `Location` başlığında düğümden çıkar. `/media`
  sunucu öneklerine eklensin ya da altında gövdesiz 404 veren bir yakalayıcı eşlensin; bir sınama
  `access_token` sorgulu, listede olmayan bir `/media` yolunun asla 200 HTML ya da 3xx almadığını
  denetlesin.
- **`m5-livekit`:** çıkarma `revoke_token_ts` ile ve `token_revocation.enabled: true` ile; kimliğe
  tek bağlantı, webhook'ta `participant.sid` eşlemesi; belirteçte `hidden: false`, `recorder:
  false` da açık yazılsın; 60 sn'lik süre payı hesaba katılsın; webhook kaybı kalıcıdır (mutabakat).
  Webhook doğrulaması: HS256, `iss` = anahtar, `sha256` = ham gövdenin base64 özeti.
- **`m5-client-core-calls` ve `m5-web-call`:** T6'nın tetiğini lider yazar (§8); yalnız `reconnecting`'i
  beklemeyin: ölü medya düğümünde o olay ~16 sn sonra gelir, önce yalnız `signalReconnecting` gelir
  (§6 f). Katılıma kendi süre
  sınırını koy: yanlış adreste kitaplık durmadan yeniden dener. Tam yeniden bağlanmadan sonra
  kameranın sunucuda yeniden yayımlandığını doğrula (iki koşuda gelmedi); gelmezse kamerayı yeniden
  yayımla. Zil: yeni profilde tıklama yoksa ses yoktur; görsel zil ve bildirim her zaman; zil
  sesi çalınamadığında da arayüz aynı kalmalı (BT'nin `AutoplayAllowlist` ilkesi sesi açabilir;
  sınanmadı). §5'in arka sekme ve simge durumu satırları kanıt değildir. RED'i istatistikten
  doğrula. Arka sekmenin ve uyuyan sekmenin zile ve sokete etkisi Playwright'la ölçülemedi: laboratuvar
  ya da pilot günü gerçek bir oturumda elle denenmeli (§5). Kitaplık katılımda yenilenmiş belirteç alır; istemci kendi belirtecini saklamasın,
  kitaplığınkine güvensin.
- **`m5-e2e-rig`:** LiveKit'i §1'deki yapılandırmayla (ICE/TCP kapalı), Edge'i
  `--use-fake-device-for-media-stream --use-fake-ui-for-media-stream --mute-audio
  --allow-loopback-in-peer-connection` ile başlat. Ekran paylaşımı akışı `--use-fake-ui-for-media-stream`
  **olmayan** ayrı bir tarayıcıda, `--auto-accept-this-tab-capture` ve `preferCurrentTab` ile;
  sayfa `displaySurface === "browser"` değilse izi durdursun. Playwright betik değerlendirmesini
  kullanıcı hareketiyle yapar: kendiliğinden çalma sınaması `evaluate` çağırmadan kurulmalı; ayrıca
  sayfalara odak öykünmesi uyguladığı için görünürlük ve arka sekme davranışı Playwright'la
  ölçülemez. Başarısız WebSocket'te tarayıcı konsolu belirteçli adresi yazar: düzenek konsolu kaydederken
  `access_token=`'ı kesmeli, izler yalnız istekle tutulmalı. Doğrudan LiveKit'e bağlanan bir sınama
  sayfası üretim politikasında çalışmaz.
- **Ne farklı yapardım:** ilk günden düğümü Verbose düzeyinde ve tarayıcı konsolunu kesilmiş olarak
  kaydederdim; kamera yeniden yayını sorununu ayrı, yalıtılmış bir koşuyla (her sayfa kendi
  tarayıcısında) yeniden denerdim.

## 10. Nasıl tekrarlanır (dal `wp/m5-media-spike`)

Ön koşul: LiveKit 1.14.0 Windows ikilisi çalışmanın karalama klasöründe, özeti sürümün
`checksums.txt` dosyasıyla doğrulanmış; PowerShell soket okuyucusu (`sockets.ps1`: süreç kimliğine
göre dinleyen TCP ve bağlı UDP soketlerini yazar, loopback dışını görürse süreci durdurur).
`clients/` altında `pnpm install`. Ortam (yollar karalama klasörünün altında, deponun dışında):
`YANKIE2E_WORK` (koşuların klasörü; akışların varsayılanı değil), `SPIKE_LIVEKIT`,
`SPIKE_SOCKETS`; isteğe bağlı `SPIKE_SKIP_BUILD=1`.

```bash
cd clients/apps/web
node spike-media/exp-join.ts      # nokta 1, 6 ve K3'ün katılımdan sonraki okuması (SPIKE_NODE_LEVEL=Verbose)
node spike-media/exp-timing.ts    # nokta 2 (SPIKE_JOINS=35)
node spike-media/exp-server.ts    # nokta 5 (SPIKE_ONLY=a,b,c,d,e,f,g,h; h: ölü kalan medya düğümü)
node spike-media/exp-browser.ts   # nokta 4: aygıtlar, yayın ayarları, ekran paylaşımı (SPIKE_PARTS=media,share; SPIKE_PROFILES)
node spike-media/exp-ring.ts      # nokta 4: zil ve arka sekme (SPIKE_PARTS=ring,background; SPIKE_PROFILES)
pnpm run build && node scripts/measure-size.mjs   # nokta 3
node spike-media/chunk-sources.mjs dist/assets/media-<hash>.js sourcemaps/assets/media-<hash>.js.map
```

Her betik düzeneği kurar ve her çıkışta kaldırır (düğüm, LiveKit, LocalDB örneği, koşu klasörü,
tarayıcılar); tek seferde bir betik koşar (LiveKit'in kapıları sabittir). Belirteç hiçbir çıktıya
yazılmaz; LiveKit'in günlükleri koşu klasöründedir ve onunla silinir.
