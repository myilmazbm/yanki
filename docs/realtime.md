# Yanki.Realtime — WebSocket çekirdeği

`Yanki.Realtime`, `yanki.exe`'nin gerçek zamanlı ön kapısıdır: bir düğümde 10–15 bin WebSocket
bağlantısını taşır, `docs/protocol.md`'deki v1 el sıkışmasını uygular, geri basınç uygular ve
dolamalı (rolling) yükseltmede bağlantıları düzgünce boşaltır.

Tel formatı ve çerçeve anlamları **`docs/protocol.md`** ile `api/proto/yanki/v1/frames.proto`
tarafından tanımlanır; burada yalnızca sunucu tarafı iç işleyiş, ayar düğmeleri ve ölçümler yer alır.

## Ana hattı bağlama

```csharp
builder.Services.AddYankiRealtime(builder.Configuration);   // Yanki:Realtime bölümünü bağlar

var app = builder.Build();
app.UseWebSockets();          // ZORUNLU ve endpoint middleware'inden önce olmalı
app.MapYankiRealtime();       // Yanki:Realtime:Path üzerine haritalar, varsayılan /ws
```

- `AddYankiRealtime(IServiceCollection, IConfiguration)` — seçenekleri bağlar ve
  `ValidateDataAnnotations().ValidateOnStart()` ile açılışta doğrular. Test ve sabitleme için
  `AddYankiRealtime(services, configuration, Action<RealtimeOptions>)` aşırı yüklemesi vardır.
- `MapYankiRealtime(IEndpointRouteBuilder)` — `IEndpointConventionBuilder` döndürür, böylece
  `.AllowAnonymous()`, `.RequireHost(...)` gibi kurallar zincirlenebilir. Endpoint adı
  `YankiRealtime`.
- `UseWebSockets()` çağrılmazsa her istek 400 ile yanıtlanır. WebSocket yükseltmesi olmayan her
  istek 400 alır ve yalnızca `Debug` düzeyinde loglanır (olay 1016).
- Kimlik doğrulama HTTP değil **`Hello` çerçevesi** üzerinden yapılır. Ana hatta genel bir
  authorization fallback politikası varsa endpoint'te `.AllowAnonymous()` çağırın.
- Gerçek bir `ISessionAuthenticator` kayıtlı değilse ve geliştirme jetonları kapalıysa modül
  **kapalı-güvenli** (fail-closed) bir doğrulayıcı kaydeder: düğüm açılır, açılışta tek bir uyarı
  (olay 1017) loglanır ve her `Hello` `Error{UNAUTHENTICATED}` + 1008 ile yanıtlanır. Yanki.Identity
  (M1) kendi doğrulayıcısını düz `AddSingleton` ile kaydeder; `AddYankiRealtime`'dan önce kaydederse
  `TryAdd` hiçbir şey yapmaz, sonra kaydederse son kayıt olarak o çözülür — sıra fark etmez.

Modülün ana hattan beklediği kayıtlar: `INodeInfo`, `IDrainCoordinator` ve (M1'den itibaren)
gerçek bir `ISessionAuthenticator`. `TimeProvider` kayıtlı değilse `TimeProvider.System` eklenir.

## Bağlantı yaşam döngüsü

```
  HTTP GET /ws (Upgrade)
        │
        ├─ düğüm drain ediyorsa → yalnızca kapatma 1013 (Reconnect çerçevesi yok)
        │
        ▼
  AcceptWebSocketAsync(KeepAliveInterval, KeepAliveTimeout)
        │  ClientConnection (UUIDv7 id) oluşturulur, registry'ye eklenir,
        │  yazıcı döngüsü (writer loop) başlatılır
        ▼
  okuma döngüsü (istek thread'i)          yazıcı döngüsü (ayrı Task)
        │                                      │
        │ Hello ────► kimlik doğrulama ────────┤ Welcome
        │                                      │
        │ Ping  ────────────────────────────── ┤ Pong
        │ Hello (ikinci) ────────────────────  ┤ Error{ALREADY_AUTHENTICATED} (açık kalır)
        │ Bye   ──────────────────────────────►│ kapatma 1000
        │ bilinmeyen/boş gövde ───────────────  ┤ Error{INVALID_FRAME, rid} (açık kalır)
        │ bozuk JSON/ikili çerçeve ───────────►│ Error{INVALID_FRAME} + 1003
        │ büyük çerçeve ──────────────────────►│ Error{INVALID_FRAME} + 1009
        ▼                                      ▼
  registry'den çıkarılır ◄──────────── kuyruk boşaltılır, CloseOutputAsync
```

Bir WebSocket aynı anda **bir gönderim ve bir alım** destekler; bu yüzden okuma döngüsü istek
thread'inde, yazma döngüsü ayrı bir `Task`'ta çalışır ve ikisi çakışmaz.

Kapatma **idempotenttir**: `RequestClose(status, description)` ilk çağrıda kazanır, sonrakiler yok
sayılır. Böylece drain, bağlantı bütçesi tahliyesi ve protokol hatası aynı anda tetiklense bile
istemci tek ve doğru bir kapatma nedeni görür. `RequestClose` kuyruğu tamamlar; yazıcı döngüsü
bekleyen çerçeveleri gönderdikten **sonra** kapatma çerçevesini yollar — yani hata çerçevesi her
zaman kapatmadan önce ulaşır.

### Alım tamponları

Bağlantı başına `ArrayPool`'dan 4 KiB'lik tek bir tampon kiralanır. v1'in tüm kontrol çerçeveleri
buna sığar, yani sık yol tek `ReceiveAsync` + sıfır ek kiralamadır. Parçalı (fragmented) veya daha
büyük mesajlar geçici olarak `MaxFrameBytes` boyutlu havuz tamponuna taşar ve hemen iade edilir.
Bağlantı başına 64 KiB ayırmak 15 bin bağlantıda ~1 GB olurdu; bu yüzden büyük tampon asla kalıcı
değildir.

## Canlılık (heartbeat)

`docs/protocol.md`'deki iki yönlü model birebir uygulanır:

| Yön | Mekanizma | Uygulama |
|---|---|---|
| Sunucu → istemci ölü mü? | RFC 6455 protokol ping/pong | `WebSocketAcceptContext.KeepAliveInterval = HeartbeatInterval`, `KeepAliveTimeout = 2 × HeartbeatInterval` (.NET 9+). Taşıma katmanı ölü eşi kendi kapatır; uygulama kodu çalışmaz, tarayıcı istemcisi hiçbir şey yazmaz. |
| İstemci → sunucu ölü mü? | Uygulama `Ping`/`Pong` | İstemci `Welcome.heartbeatIntervalMs` aralığıyla `Ping{ts}` yollar; sunucu `Pong{ts, serverTime}` ile `ts`'i **birebir** geri döndürür. |

**Bağlantı başına zamanlayıcı yoktur.** Tüm zamana bağlı işleri tek bir `PeriodicTimer` süpürmesi
yapar (`RealtimeSweepService`):

- `Hello` göndermeyen bağlantıları `Error{HELLO_REQUIRED}` + 1008 ile kapatır. Zaman aşımı yalnızca
  `Hello` çerçevesinin **alınmasını** kapsar: `Hello` gelmişse kimlik doğrulama sürerken bağlantı
  süpürülmez; süreyi sınırlamak `ISessionAuthenticator` uygulamasının sorumluluğudur;
- kapatma isteği üzerinden `CloseGrace` (2 sn) geçmiş, hâlâ kapanmamış soketleri `Abort()` eder.

Süpürme aralığı `min(HelloTimeoutMs, 5 sn)`'dir: varsayılanda tam 5 saniye, testler veya sıkı bir
`HelloTimeoutMs` yapılandırıldığında tespit gecikmesi hiçbir zaman zaman aşımının iki katını geçmez.

## Geri basınç (backpressure)

Her bağlantının kapasitesi `OutboundQueueCapacity` olan sınırlı bir `Channel<ServerFrame>` kuyruğu
ve onu boşaltan tek bir yazıcı döngüsü vardır.

- `Enqueue(frame, ephemeral: false)` **asla bloke etmez ve asla istisna atmaz**; kuyruğa
  girildiyse `true` döner.
- Kuyruk doluysa ve sığmayan kalıcı çerçeve bir C konuşmasına aitse ve kuyrukta C çerçevesi varsa, yalnız C
  çerçeveleri atılır ve atılan **ilk** C çerçevesinin yerine tek bir `ResyncRequired{conversationIds:[C]}` konur
  (ondan sonra kuyruğa konan her şeyden, `ReplayComplete` dahil, önce yazılır; `docs/protocol.md` "Sınırlar ve hız").
- Aksi halde kuyruğun tamamı atılır (yanıtlar ve `ReplayComplete` dahil; `docs/protocol.md` "Sınırlar ve hız") ve yerine tek
  bir `ResyncRequired{full:true}` konur.
  Gerekçe: kuyruk dolduysa içindeki her çerçeve sunucunun mevcut durumuna göre zaten eskimiştir;
  istemciyi `GET /api/v1/sync` ile yeniden senkronize etmek, eskimiş bir kuyruğu yavaşça
  boşaltmaktan hem daha hızlı hem daha doğrudur. Üretici tarafı bundan etkilenmez.
- `Enqueue(frame, ephemeral: true)` — yazarken/çevrimiçi gibi geciktiğinde değerini yitiren
  çerçeveler içindir. Kuyruk **%75** doluluğa ulaştığında bunlar önce düşürülür, böylece kalıcı
  çerçeveler için yer kalır.
- Düşen her çerçeve `yanki.realtime.frames{direction="dropped"}` ile sayılır ve taşma bir uyarı
  logu üretir.

`Channel` `BoundedChannelFullMode.Wait` ile kurulur; amaç beklemek değil, `TryWrite`'ın taşmayı
sessizce yutmak yerine `false` döndürmesidir. Politika tek bir yerde, `HandleOverflow` içindedir.

## Drain (dolamalı yükseltme)

`RealtimeDrainService`, `IDrainCoordinator.DrainToken`'ı izler. Token iptal edildiğinde:

1. Her bağlantıya **aynı üst sınırla** `Reconnect{delayMs, reason:"draining"}` yollanır:
   `delayMs = 10000` (sabit). Rastgele
   gecikmeyi **istemci** `[0, delayMs]` aralığında çeker — jitter yalnızca bir tarafta uygulanır.
   Amaç 15 bin istemcinin aynı milisaniyede bir sonraki düğüme yığılmasını engellemektir.
2. `CloseGrace` (2 sn) sonra tüm bağlantılar **1001** ile kapatılır.
3. Drain sırasında gelen **yeni** bağlantılar `Reconnect` çerçevesi **olmadan** yalnızca **1013**
   (“try again later”) ile kapatılır; istemci normal üstel geri çekilmesini uygular. İstemci
   `Reconnect` gecikmesine yalnızca bağlantı `open` durumundayken uyar.

## Kullanıcı başına bağlantı bütçesi

`MaxConnectionsPerUser` (varsayılan 16) aşıldığında o kullanıcının **en eski** bağlantıları
tahliye edilir: önce `Reconnect{reason:"too_many_connections"}`, ardından **1001**. Sıralama
`ConnectedAt`, eşitlikte bağlantı id'si ile belirlenir; kapanmakta olan bağlantılar aday değildir,
bu yüzden tekrar tekrar çağrılması güvenlidir.

> **İstemcinin uyması gereken kural:** `reason` alanı sözleşmenin parçasıdır.
> `"draining"` → `[0, delayMs]` aralığında rastgele bekleyip yeniden bağlan.
> `"too_many_connections"` → **otomatik yeniden bağlanma.** Aynı kullanıcının daha yeni bir
> bağlantısı zaten canlıdır; yeniden bağlanmak onu tahliye eder ve iki cihaz birbirini sonsuza
> kadar atar. Bunu “başka bir cihazda oturum açıldı” olarak gösterin.

## Ayar düğmeleri (`Yanki:Realtime`)

| Anahtar | Varsayılan | Anlamı |
|---|---|---|
| `Path` | `/ws` | Endpoint yolu; `/` ile başlamalı. |
| `HeartbeatIntervalMs` | `25000` | `Welcome`'da duyurulan aralık **ve** protokol keep-alive ping aralığı. Keep-alive zaman aşımı bunun 2 katıdır. |
| `HelloTimeoutMs` | `5000` | `Hello` için son tarih. Süpürme aralığını da belirler (`min(bu, 5 sn)`). |
| `MaxFrameBytes` | `65536` | Kabul edilen en büyük gelen çerçeve; aşılırsa 1009. |
| `OutboundQueueCapacity` | `256` | Bağlantı başına giden kuyruk. %75'i geçici çerçeve eşiğidir. |
| `InstrumentDumpPath` | yok (kapalı) | Yük ve kaos koşuları için ölçü aleti dökümü: verilirse düğüm açılıştan itibaren bütün Yankı ölçü aletlerini dinler ve dururken toplamları JSON olarak bu tam yollu dosyaya yazar (`docs/m2-plan.md` §6, `docs/load-tools.md`). Yalnız tanı içindir; döküm kimlik taşımaz. Verilmezse dinleyici yoktur. Açıkken çalışma zamanı izleyicisi de çalışır ve her duraklamayı loglar ("Ölçü aleti dökümü", aşağıda). |
| `AllowDevTokens` | `false` | `dev:<kullanıcı>` jetonlarını kabul eden geliştirme kimlik doğrulayıcısını kaydeder. **Üretimde asla açmayın.** Açıkken açılışta uyarı loglanır; `Development` ortamı dışında ana hat (`yanki.exe`) bunu açılışta reddeder, `Yanki:Server:AllowInsecureHttp=true` olan laboratuvar düğümleri hariç. Kapalıyken ve gerçek doğrulayıcı yokken her `Hello` reddedilir. |
| `MaxConnectionsPerUser` | `16` | Kullanıcı başına eşzamanlı bağlantı tavanı. |
| `RequestQueueCapacity` | `8` | Yanıt bekleyen isteklerin bağlantı başına sıralı kuyruğu (1–1.024); dolu kuyruğa gelen istek `RATE_LIMITED` alır ("İstek kuyruğu" aşağıda). |
| `UserSendPerSecond`, `UserSendBurst` | `10`, `30` | Kullanıcı başına gönderim kovası: `SendMessage`, `DeleteMessage` (M3'te `EditMessage` de); 0,01–10.000 / sn, 1–100.000. |
| `UserMarkReadPerSecond`, `UserMarkReadBurst` | `5`, `20` | Kullanıcı başına `MarkRead` kovası; 0,01–10.000 / sn, 1–100.000. |
| `UserFocusPerSecond`, `UserFocusBurst` | `2`, `10` | Kullanıcı başına `Focus` kovası; 0,01–10.000 / sn, 1–100.000. |
| `UserPresenceSubscribePerSecond`, `UserPresenceSubscribeBurst` | `1`, `5` | Kullanıcı başına `PresenceSubscribe` kovası; 0,01–10.000 / sn, 1–100.000. |
| `ReplayHellosPerMinute`, `ReplayHelloBurst` | `10`, `10` | Oynatma planı üreten Hello'ların kullanıcı başına kovası (dakikada); 1–10.000, 1–10.000. Boşsa konuşmalar oynatılmadan `ResyncRequired` alır. |
| `CatchUpMaxConcurrentReads`, `CatchUpMaxQueuedReads` | `16`, `10000` | M3 (`m3-wave`): düğümün yakalama kabulü: aynı anda çalışan resume okuması, `/sync` ve `/changes`; kabulü bekleyebilen HTTP okumaları (fazlası `429`; kullanıcı başına ayrıca en çok 16, sabit). 1–1.024; 1–1.000.000. Boyutlandırma `docs/configuration.md`'de (bir düğüm eksikken doğru). |
| `UserReactionPerSecond`, `UserReactionBurst` | `5`, `20` | M3: kullanıcı başına reaksiyon kovası (`AddReaction`, `RemoveReaction`; gönderim kovasından ayrı, "Kovalar" aşağıda). |
| `TeamUpdatedWindowMs` | `2000` | M3: `TeamUpdated`'in takım başına birleştirme penceresi; 0 kapatır ("M3: ipuçları" aşağıda). |

M3'ün düğmeleri aralıklarıyla `docs/configuration.md` "M3 seçenekleri"ndedir.

Değerler DataAnnotations ile sınırlıdır ve `ValidateOnStart` sayesinde hatalı bir yapılandırma
süreç açılışında, ilk istekte değil, patlar.

### Geliştirme jetonları

`AllowDevTokens=true` iken `DevTokenSessionAuthenticator` yalnızca **başka bir
`ISessionAuthenticator` kayıtlı değilse** (`TryAdd`) devreye girer. `dev:<guid>` jetonu o guid'i,
`dev:<isim>` ise isimden türetilmiş **kararlı** bir kullanıcı id'sini verir (SHA-256, RFC 9562
sürüm 8 UUID). Kararlılık önemlidir: `dev:alice` her yeniden bağlanmada, her süreçte, her düğümde
aynı kullanıcıdır — çok cihazlı davranış ve bağlantı bütçesi veritabanı olmadan test edilebilir.

## Ölçümler ve loglar

`Meter("Yanki.Realtime")`:

| Enstrüman | Tür | Etiketler |
|---|---|---|
| `yanki.realtime.connections` | UpDownCounter | — |
| `yanki.realtime.frames` | Counter | `direction` = `in` \| `out` \| `dropped`, `type` = çerçeve gövdesi |
| `yanki.realtime.errors` | Counter | `code` = `ErrorCode` |
| `yanki.realtime.handshake_duration` | Histogram (ms) | — |

Loglar `[LoggerMessage]` ile üretilir, İngilizcedir, olay id'leri 1000–1017 aralığındadır ve
**hiçbir zaman jeton ya da kullanıcı içeriği taşımaz** (kimliği doğrulanamayan bağlantıda bile
yalnızca “token was rejected” yazılır).

### Ölçü aleti dökümü (`InstrumentDumpPath`, yük ve kaos koşuları)

Döküm bir JSON dizisidir: her ölçü aleti ve etiket kümesi için bir öğe (`instrument`, `tags`, `count`, `sum`, histogramlarda
`min`, `max`, `p50`, `p99`). Dinlenen ölçüm adları `Yanki.Realtime`, `Yanki.Cluster`, `Yanki.Chat`, `Yanki.Data` ve (m2-stab)
`Yanki.Identity`'dir. Araçların okuduğu adlar değişmez; dizinin son öğesi (m2-stab, `docs/m2-plan.md` §4, 2026-11-30 kararları 2 ve
6a) `instrument = "yanki.runtime"`'dır (`count` ve `sum` 0) ve `runtime` nesnesinde sürecin kendi içinde olanları taşır
(`Yanki.Core.Diagnostics.RuntimeMonitor`; üreteç raporundaki `runtime` aynıdır):

| Alan | Ne |
|---|---|
| `gc.mode`, `gc.heaps`, `gc.configuration` | sunucu ya da iş istasyonu GC'si, yığın sayısı, çalışma zamanının GC ayarları |
| `gc.collections` | izleyici başladığından beri kuşak başına çöp toplama sayısı (`GC.CollectionCount`) |
| `gc.totalPauseMs`, `gc.pauses`, `gc.pauseHistogramMs` | toplam duraklama (`GC.GetTotalPauseDuration`), olaylardan sayılan duraklamalar ve süre dağılımı |
| `gc.longestPauses`, `gc.pausesOverThreshold` | en uzun 20 duraklama ve eşiği (100 ms) aşan her duraklama: UTC zamanı, başlangıçtan saniye, QPC tiki, süre, GC sırası, kuşak, neden, tür (`blocking`, `background`, `foreground`) ve bloklayıp bloklamadığı |
| `gc.collectionLog` | yalnız düğümün dökümünde (üreteç raporunda yok): her askıya alma bir satır (en çok 20.000), toplamanın kuşağı, nedeni, türü, yığın sayısı ve kuşak 0 bütçesi, duraklamanın parçaları (askıya alma, kök türüne göre işaretleme, işaretlemeden sonrası, yeniden başlatma) ve kuşak boyutları, terfi eden bayt, sabitlenmiş nesne ve tutamak sayısı, sıkıştırıp sıkıştırmadığı (toplamanın kendi mekanizmalarından); toplayıcının o toplamada gördüğü bellek yükü ve yüksek bellek yükü eşiği (`GC.GetGCMemoryInfo`; yük eşiği geçince toplayıcı makineyi bellekte dar sayar) ve kuşağı belirleyen koşullar (çalışma zamanının "condemn" nedenleri; aralarında yüksek ve çok yüksek bellek yükü); arka plan toplamalarının satırlarında bu sütunlar -1'dir (bellek yükü ve eşik neredeyse her zaman): o toplamanın olayları ve `GC.GetGCMemoryInfo` kaydı askıya almaları kapandıktan sonra gelir, yani -1 "bellek bol" demek değildir; arka plan toplamasını başlatan geçici toplamanın satırında yük yüzdesi 0'dır; nesne makinenin toplam belleğini de yazar; sütunların adları nesnenin `columns` alanındadır |
| `gc.memory` | anlık ve tepe yığın, ayrılmış (committed) bellek ve çalışma kümesi (MB) |
| `threadPool` | iş parçacığı sayısı, kuyruktaki iş, tamamlanan iş; tepe iş parçacığı ve kuyruk |
| `timeline` | 10 sn'lik satırlar: o aralığın saniyelik örneklerinden en büyük yığın, ayrılmış bellek, çalışma kümesi, iş parçacığı ve kuyruk |
| `pauseDetector` | ayrı bir iş parçacığı (`dedicatedThread`, normalin üstünde öncelikli) ve bir iş parçacığı havuzu zamanlayıcısı (`threadPoolTimer`) 50 ms uyur; geç uyanmalarının en büyüğü ve 100 ms ve üstü her gecikme (zaman ve süre) |

Duraklama, çalışma zamanının GC olaylarından (süreç içi dinleyici, GC anahtar kelimesi, bilgi düzeyi: toplama başına birkaç olay,
ayırma başına hiç) `SuspendEE` başından `RestartEE` sonuna kadar ölçülür. Ayrı iş parçacığının gecikmesi sürecin ya da makinenin
bütünüyle durduğunu söyler (bloklayan toplamanın askıya alması onu da durdurur); havuz zamanlayıcısı geç kalırken ayrı iş parçacığı
zamanındaysa iş parçacığı havuzu kuyruğuna yetişememiştir. Örtüşen gecikmeler ve toplama duraklamaları tek bir duraklamada birleşir
ve düğüm her birini bir kez loglar (olay **1582**, Warning, olaydan ~2 sn sonra; mesaj başına değil, duraklama başına bir satır):
süre, başlangıç zamanı, tür (`gc`: bloklayan bir toplamanın askıya alması duraklamanın en az yarısını kaplıyor; `process`: ayrı iş
parçacığı da geç, açıklayan toplama yok; `thread_pool`: yalnız havuz zamanlayıcısı geç), iki uyuyucunun gecikmesi ve en uzun
toplamanın kuşağı, nedeni ve bloklayıp bloklamadığı. Düğüm düzgün dururken henüz ~2 sn'yi doldurmamış duraklamalar da dökümden önce
bir kez loglanır; loglanmayı bekleyenler en çok 5.000'dir, fazlası `pauseDetector.pausesNotKept`'te sayılır (loglananlar
`pausesLogged`). İzleyici yalnız döküm açıkken çalışır; üretim varsayılanında yoktur.

`Yanki.Identity` (oturum araması; önbellek isabetinde hiçbir şey yazılmaz, `docs/identity-sessions.md`):

| Enstrüman | Tür | Etiketler |
|---|---|---|
| `yanki.identity.session_lookup_duration` | Histogram (ms) | `result` = `found` \| `none` \| `timeout` \| `failed` |
| `yanki.identity.session_lookup_connection_wait` | Histogram (ms) | — (ifade başına: oturum denetimi havuzundan bağlantının açılması; havuzdan ya da boşta yoksa yeni fiziksel bağlantı, SqlClient ikisini ayırmaz) |
| `yanki.identity.session_lookup_timeouts` | Counter | `stage` = `queue` (bellekte bir ifadeyi bekliyordu) \| `connection` (ifadesi bağlantıyı daha açmamıştı) \| `statement` |
| `yanki.identity.session_lookup_batch_size` | Histogram | — (bir arama ifadesinin baktığı ayrı token sayısı, en çok 256) |
| `yanki.identity.session_lookup_batch_duration` | Histogram (ms) | — (bir arama ifadesi, bağlantı ve ifade) |
| `yanki.identity.session_lookup_concurrency` | Histogram | — (bir arama başlarken düğümde uçuşta olan aramalar, kendisi dahil) |
| `yanki.identity.session_lookup_cache_misses` | Counter | `reason` = `absent` (önbellekte yok ya da süresi doldu) \| `untrusted` (son başarılı oturum sonu yoklamasının başlangıcı `CacheTrustWindowMs`'ten eski: önbellek kullanılmıyor, her arama SQL'e gider) |
| `yanki.identity.session_end_poll_duration` | Histogram (ms) | `result` = `ok` \| `failed` (bir oturum sonu yoklaması, bağlantı ve ifade; ~750 ms'yi aşan yoklama önbelleğe güveni o süre için düşürür) |

Üye önbelleği (m2-stab, `Yanki.Realtime`): `yanki.realtime.delivery.member_load_duration` (Histogram, ms; `trigger` = `miss` \|
`expired` \| `members_rev` \| `hint`) bir üye listesi yüklemesinin süresidir, SQL okuması dahil; yükleme başına bir kayıt, mesaj
başına değil. 250 ms ve üstü süren bir yükleme bir kez loglanır (olay **1108**, Warning: süre, tetik, üye sayısı; konuşma ya da
kullanıcı kimliği yok): o konuşmanın sonraki olayları yüklemenin arkasında beklemiştir.

Mesaj yazımı (m2-stab3, Bulgu 3, `Yanki.Data`): her gönderimde `yanki.data.connection_wait` (Histogram, ms; bağlantının açılması,
havuzdan ya da yeni) ve `yanki.data.statement_duration` (Histogram, ms; partinin açık bağlantıda koşması, sonucun okunması dahil),
ikisi de `operation = append` etiketiyle. Toplam 150 ms'yi bulan bir gönderim bir kez loglanır (olay **1092**, Warning; saniyede en
çok bir satır; eşik Bulgu 3'ün duraksama tanımıdır, düğümün 73–102 ms'lik GC duraklamalarının üstündedir): başlangıcı (UTC, ms),
iki aşamanın süresi ve partinin kendi SQL oturumunda neyi beklediği (`sys.dm_exec_session_wait_stats`, en çok dört bekleme türü:
toplam ms, sayı, en uzunu). Bekleme okuması aynı bağlantıda bir gidiş-dönüştür, yalnız loglanan satır için ve gönderimin sonucu
döndükten sonra yapılır (yanıtı geciktirmez; bağlantı okuma bitince, en çok 1 sn sonra, havuza döner). Satır, öncekinden bu yana yazılmayan yavaş gönderimlerin sayısını ve
en yavaşının süresiyle başlangıcını da taşır (bir duraksama genellikle bir satırla ve bir sonraki satırın bu sayılarıyla görünür).
Satırda kullanıcı, konuşma, mesaj, SQL metni ya da sağlayıcı iletisi yoktur. Bekleme türü bir SQL oturumunun kendi
istatistiğidir, izin gerektirmez; `LCK_M_X` konuşma satırının kilidinin arkasında beklemeyi, `PAGELATCH_*` sayfa mandalını,
`WRITELOG` log yazımını gösterir. Üretecin karşılığı raporun `streams.<akış>.slowAcks`'idir (`docs/load-tools.md`).

## Altın fixture'lar

`api/fixtures/ws/*.json` biçimi `docs/protocol.md`'de tanımlıdır. Sunucu tarafı sözleşme testleri
(`Yanki.ContractTests`) `c2s` çerçevelerini birebir gönderir, `s2c` çerçevelerini **yapısal olarak**
doğrular: beklentide listelenen alanlar eşleşmeli, gerçek çerçeve fazladan alan taşıyabilir (ileri
uyumluluk) ve `"…"` yalnızca varlık kontrolüdür.

Bu depo biçime iki **isteğe bağlı, geriye dönük uyumlu** ekleme yapar; bilmeyen bir oynatıcı
ikisini de yok sayabilir:

- üst düzey `"close": { "code": 1008 }` — listelenen çerçevelerden sonra sunucunun göndereceği
  kapatma kodu;
- `{ "dir": "server-action", "action": "drain" }` — sıralı bir girdi olarak sunucu tarafı bir olayı
  tetikler. Hiçbir istemci çerçevesi drain üretemediği için `reconnect_on_drain.json` bunsuz
  yazılamaz. v0'da tanımlı tek eylem `drain`'dir.

M0 akışları: `handshake_ok`, `ping_pong`, `bad_version`, `unauthenticated`, `hello_required`,
`already_authenticated`, `bye`, `reconnect_on_drain`.

**Sunucu koşucusu (M2).** `Yanki.ContractTests` `Flows/Runner`: `FlowRunner` biçim v2 akışlarını (ve v1
dosyalarını tek aktörlü akış olarak) bir `IFlowHost` üzerinde koşar: tohum, `limits`, yer tutucular ve
eşleyiciler, `unordered` ve `messages` adımları, `barrier`, `drop`, `http` ve oynatma duraklatmaları dahil
sunucu eylemleri. `RealtimeFlowHost` yalnız gerçek zamanlı modülle v1 akışlarını koşar.
`ServerFlowHostBuilder` `yanki.exe`'nin gerçek kompozisyon kökünü, açılışta göç edilen bir veritabanı,
akışın sınırları ve duraklatma noktalarıyla kurar; tohumu bir `IFlowSeeder` yazar, her aktöre gerçek bir
oturum açılır. Sunucunun oynatabildiği bütün akışlar, M2 ve M3 (`featureLevel: 3`), dosyalar değişmeden bu host'ta LocalDB'ye
karşı koşar (`ContractFlowTests`; her akış taze kullanıcılarla). `SqlFlowSeeder` kullanıcıları, takımları ve konuşma satırlarını
doğrudan yazar; mesaj alanlarında "M3 ekleri" kullanan (yanıt, mention, herkese seslenme, yaş, tepki, düzenleme) bir konuşmanın
mesajlarını, tepkilerini, düzenlemelerini, silmelerini ve okuma imleçlerini ürünün kendi partilerinden geçirir (thread özeti,
sayaçlar, tepki özeti ve değişiklik satırları gönderim yolunun yazdığıdır); öteki konuşmalar M2'nin satırlarını alır. Önceki
akışların kullanıcıları devre dışı bırakılır: kullanıcı dizini kurum başına tektir. Fixture düğmeleri seçeneklere olduğu gibi,
hızlar gerçek sayı olarak, fixture'ın kendi değeriyle uygulanır: koşucu bir hızı yükseltmez, seçeneklerin alt sınırları fixture'ların
yazdığı en küçük hızı kabul eder (yönetim yazmaları, konuşma oluşturma ve reaksiyon 0,001'e iner; `management_bucket` dakikada
0,001 ile koşar, P20 (cg)). Host `TeamUpdatedWindowMs`'i 0 yapar.
`index-sync` adımı olan akışın host'u (`search_wire`) arama rolünü de alır, indeksini geçici klasörde kendi dizininde kurar
(`FeedMarginMs` 100) ve `index-sync`, düğümün dizinin yanına yazdığı güvenli noktanın (`SafeAt`) eylemden önce okunan SQL
saatine ulaşmasını bekler. Bir çerçeve 15 sn içinde gelmezse akış adımın adıyla düşer.

**v1 dondurması (T15).** `api/fixtures/v1.lock.json` dondurulmuş akışları ve dosyaları (istemci telinin proto'su, OpenAPI belgesi,
emoji kümesi, kayıp denetimi vektörleri) içerik özetleriyle (SHA-256, LF satır sonları), dondurulmayan fixture'ları da nedeniyle
listeler. `ContractLockTests` değişen ya da eksilen dondurulmuş dosyayı, iki listede de olmayan fixture'ı ve dondurulmuş olup
sunucunun oynatabildiği halde koşulmayan akışı reddeder. Yalnız istemcide koşan (`serverReplay: false`) dondurulmuş akışları
sunucu tarafı yalnız var ve özeti tutuyor diye denetler; onları gerçekten koştuğunu istemci çekirdeğinin Vitest koşucusu
denetler (TS yarısı, P20 (cf)): `clients/packages/core/test/chat-flows.test.ts`'in son testi kilidi okur ve böyle bir akış
koşucuda kayıtlı değilse, atlanmış (`it.skip`, kapı) kaydedildiyse ya da o koşuda sonuna kadar koşmadıysa düşer
(`-t` ile süzülmüş bir koşuda da düşer: akışlar o koşuda koşmamıştır). Dondurulmuş bir dosyayı değiştirmek ayrı bir commit'tir ve özetleri
`YANKI_UPDATE_CONTRACT_LOCK=1` ile yeniden yazar (listeleri değil).

## Yük aracı: `yanki-wsload`

Yük üreteci v1 (`server/tools/Yanki.WsLoad`) ve tohumlama aracı `yanki-seed` `docs/load-tools.md`'de anlatılır: tohumlanmış
kullanıcılar ve gerçek oturumlar, uç listesi (`--endpoints`; `--url` tek uçlu takma ad olarak kalır), boşta tutma, sohbet,
büyük kanala fan-out, yeniden bağlanma dalgası ve HTTP kipi, açık döngü, yoluna göre teslim sayan seq denetimi, JSON rapor ve
eşik denetimleri. M0'ın `--connections`, `--token "dev:u{i}"`, `--ping-interval` ve `--target-pid` seçenekleri v1'de yoktur;
aşağıdaki M0 ölçümleri o sürümle alınmıştır ve v1 ile birebir yeniden üretilmez.

### Ölçülen değerler (M0, geliştirme makinesi, Windows 11, loopback)

Bu sayılar depoya **commit'lenmemiş** bir tezgâh ana hattı (`RealtimeBench`: yalnız `Yanki.Realtime` +
Kestrel, Release) karşısında, M0'ın `yanki-wsload` v0'ıyla (geliştirme jetonları, yalnız el sıkışma ve ping) ölçüldü; depodan
birebir yeniden üretilemez. Bugün boşta bağlantı belleği `yanki-wsload` v1'in boşta tutma kipiyle, tohumlanmış bir
veritabanına karşı ölçülür (`docs/load-tools.md`).

Tezgâh sonuçları:

| Senaryo | Sonuç |
|---|---|
| 1000 bağlantı, ramp 100/s, 30 sn, ping 1 sn | %100 bağlantı, el sıkışma p50 **9,2 ms** / p99 **277 ms**, ping RTT p50 **0,73 ms** / p99 **6,8 ms**, ~1780 çerçeve/sn |
| 12 000 boşta bağlantı, ramp 500/s | %100 bağlantı, **27,3 KiB/bağlantı** (boştaki tabana göre artış) |
| 9 024 boşta bağlantı (taze süreç) | çalışma kümesi 61,4 → 329,1 MB ⇒ **~30,4 KiB/bağlantı**; zorlanmış GC sonrası yönetilen yığın 1,1 → 185,0 MB ⇒ **~20,9 KiB/bağlantı** |

Hedef bağlantı başına ~40 KB idi; ölçülen ~27–31 KB. Not: 2000/s gibi agresif bir ramp'te loopback
üzerinde istemci tarafı bağlantı hataları görülür (geçici port/backlog), 500–1000/s'te %100.

## M2: gelen çerçeve hattı ve resume (`Hub/Inbound`)

Okuma döngüsü (`RealtimeConnectionHandler`) aktarımı, el sıkışmayı, `Ping`/`Bye`'ı ve bilinmeyen gövde
yanıtını tutar; geri kalan her şey `IInboundFrameHandler`'dır (`InboundFrameHandler`). Kurallar
`docs/protocol.md` "Sınırlar ve hız" ve "Resume (M2)" bölümlerindedir; burada nasıl uygulandıkları var.

**İstek kuyruğu.** Yanıt bekleyen istekler (`SendMessage`, `DeleteMessage`, `MarkRead`, `Focus`,
`PresenceSubscribe`; M3'te `EditMessage`, `AddReaction`, `RemoveReaction` de) bağlantı başına `RequestQueueCapacity` (8) büyüklüğünde sınırlı bir kanala girer ve
bağlantının **tek** işçisi onları geliş sırasıyla yanıtlar; yanıtlar da bu sıradadır. Okuma döngüsü hiçbir
zaman SQL beklemez: kanala yazamazsa isteği hemen `RATE_LIMITED` (`retryAfterMs` 100) ile yanıtlar, `rid`'siz
isteğe `rid`'siz `INVALID_FRAME` verir; bu iki yanıt sıranın dışındadır. İşçi ilk istekle başlar (boşta
bekleyen bağlantının işçisi yoktur). Her istek protokolün sırasını izler: çerçeve (`INVALID_FRAME`) → boyut
(`LIMIT_EXCEEDED`) → kullanıcı başına kova (`RATE_LIMITED`) → kullanım durumu (`IChatCommands`, `IAuthz`,
`IPresenceDirectory`). Olayın kodlanmış hâlinin `MaxFrameBytes`'a sığması önce ucuz bir üst sınırla
denetlenir; yalnız sınıra yakın gövde ve metadata bir kez kodlanıp ölçülür. `DataUnavailableException`
`UNAVAILABLE`, beklenmeyen hata `INTERNAL` olur; bağlantı açık kalır.

**Kovalar.** Kullanıcı başına gönderim (gönderim, silme ve M3'te düzenleme), `MarkRead`, `Focus`, `PresenceSubscribe`,
oynatmalı Hello ve M3'ün reaksiyon kovası (`AddReaction` ve `RemoveReaction`; gönderim kovasından harcamaz) düğüm başınadır ve kullanıcının bu düğümdeki bağlantıları arasında paylaşılır.
Bağlantısı kalmamış ve bütün kovaları dolmuş kullanıcının girdisi dakikada en çok bir kez süpürülür;
bağlantıyı kapatıp açmak bir kovayı erken doldurmaz.

**Typing** okuma döngüsünde işlenir: konuşma bağlantının yetkili odak kümesinde değilse ya da son kabul
edilen `Typing`'den bu yana `TypingMinIntervalMs` geçmediyse sessizce atılır, değilse
`IHubDelivery.PublishTyping`'e gider.

**Resume.** `Welcome` (ve `Welcome.limits`) kuyruğa konur, hemen ardından `IHubDelivery.ActivateLive`
planlanacak konuşmaların kanonik anahtarlarıyla çağrılır (kapı kapanır); SQL kısmı okuma döngüsünden ayrı
bir görevde koşar:

1. **Plan okuması**: bütün konuşmaların sınırları tek `ReadReplayAsync` çağrısında (`Limit = 0`).
   Üye olmayan ya da var olmayan konuşma sessizce atlanır, sınır aşımları tek `ResyncRequired`'da
   listelenir, kalanlar `(n, kanonik kimlik)` sırasıyla planlanır.
2. **Sayfa okuması**: planlanan bütün konuşmalar tek çağrıda (`Limit = ReplayPageSize`). Her konuşmanın
   üst sınırı burada, oynatması başlarken okunur; `ReplayComplete` imleçleri bu sınırlardır. Plandan sonra
   yazılmış mesajlar yüzünden bir sınırı aşan konuşma, hiçbir çerçevesi gönderilmeden bırakılır
   (`Abandon`, `ResyncRequired{[C]}`).
3. **Akış**: her çerçeve `IReplayGate.WaitForRoomAsync`'i bekler (çıkış kuyruğunun yarısı); oynatma
   kuyruğu kendi çerçeveleriyle "dolunca hepsini at" yoluna sürüklemez. Her SQL okuması düğümün yakalama kabulünden
   (aşağıda) geçer; alınan yer yalnız bir okuma süresince tutulur: okumayan bir istemci başkalarının resume'unu bekletmez.

Varsayılan seçeneklerle yeniden bağlanma başına oynatma **en çok iki** SQL gidiş-dönüşüdür (konuşma sayısından
bağımsız); Hello kimlik doğrulamasıyla birlikte T8'in üç gidiş-dönüş bütçesi içinde kalır. Plan okumasında
güncel olan konuşmalar (`n = 0`, plan sırasında başta gelirler) sayfa okuması yapılmadan o okumanın sınırlarıyla
biter: plan okuması canlı dağıtım başladıktan sonraki tek ifadedir, yani sınırın üstündeki her `seq` ve `rev`
kapıya canlı yoldan ulaşır. Sayfa okuması yalnız geride olan konuşmaları okur; resume kümesinin tamamı güncelse
(dalgadaki olağan durum) oynatma tek gidiş-dönüştür. Plan okuması
başarısız olursa (üyelik bilinmediği için hiçbir konuşma adı verilmez) `ResyncRequired{full}` ve boş
`ReplayComplete` gider; sayfa okuması başarısız olursa kalan konuşmalar `ResyncRequired{[C]}` alır.
Oynatma bütçesi boş olan Hello'da kapı kapanmaz; çağıranın konuşmalarını önbellekli yetkilendirme
(`IAuthz`, `ConversationAction.Read`, T4) belirler ve `ResyncRequired`'da listeler: oynatma okuması yapılmaz,
yalnız önbellekte olmayan üye listeleri SQL'den yüklenir; her yükleme yakalama kabulünden bir okuma olarak geçer, önbellekten
yanıtlanan denetim kabule hiç girmez.
Hello'ların eşzamanlılığı `HelloMaxConcurrent` ile sınırlıdır (fazlası yalnız bekler).

**Yakalama kabulü (M3, `m3-wave`; `CatchUpAdmission`).** Yeniden bağlanan istemcinin yetişme işi düğüm başına tek bir
kabulden geçer: resume'un SQL okumaları (plan okuması, sayfa okumaları, bütçe dışı Hello'nun önbellekte olmayan üye listesi yüklemeleri),
`GET /api/v1/sync` ve `GET /api/v1/conversations/{id}/changes`. Düğümde aynı anda en çok
`Yanki:Realtime:CatchUpMaxConcurrentReads` tanesi çalışır; gerisi bekler. Bekleyen okuma havuzdan bağlantı almaz (bağlantıyı
kabul edildikten sonra açar) ve iş parçacığı tutmaz (bağlı listede bir `TaskCompletionSource`); biten okumanın yeri doğrudan
sıradaki bekleyene geçer, yer bekleyen varken hiç boş kalmaz. Bekleyenler iki gruptur (`m3-catchup`, `docs/m3-plan.md` P20
(gt)): **başlamış bir oynatmanın sonraki okumaları** (sayfa okuması, devam okumaları, bütçe dışı Hello'nun ilkinden sonraki üye
listesi yüklemeleri) ilk okumasını bekleyenlerin (başka oynatmaların plan okuması, `/sync`, `/changes`) önüne alınır; her
grubun içinde geliş sırası korunur, sonra gelen öne geçemez. Gerekçe: o oynatmanın kapıları kapalıdır ve canlı olayları
sınırlı bir tamponda birikir; dalganın arkasına yeniden geçmesi tamponu taşırıp `ResyncRequired` üretir, bu da dalgaya iş
ekler (ölçümde 38 → 99). Sonraki okumalar ilk okumaları sonsuza dek bekletemez: bir oynatma ancak ilk okuması kabul edilince
başlamış sayılır ve bu kabulün kendisi ilk okuma grubunun bir adım ilerlemesidir; her oynatmanın okumaları sonludur. Böylece
ilk okuma grubunun iki adımı arasında ancak sonlu sayıda sonraki okuma kabul edilir ve ilk okumasını bekleyen her istek sınırlı
sayıda sonraki okumadan sonra sırasını alır.
Bekleme bağlantısı ya da isteği bitince iptal olur ve hiçbir yer tutmaz; başarısız bir okuma da yerini geri verir; düğüm
dururken bekleyenlerin hepsi iptal edilir. HTTP okumalarında yer yalnız SQL okuması boyunca tutulur, yanıtın JSON'u
dışarıdadır.

**Hiç beklemeyenler:** yazma yolu (gönderim, düzenleme, tepki, silme, okundu imleci ve onların `Ack`'leri), canlı dağıtım,
sıralayıcının boşluk doldurması, canlı dağıtımın üye önbelleği yüklemeleri, Hello'nun oturum araması (kendi sınırı `HelloMaxConcurrent` ve
kendi bağlantı havuzu) ve geçmiş sayfaları. Geçmiş sayfası kullanıcının kendi kaydırmasıdır ve sunucu bir boşluk doldurmayı
ondan ayıramaz; dalgada az sayıdadır (5.000 yeniden bağlanmalık ölçümde 15–48 sayfa, `docs/operations.md` §10). Kabul yazma yolunu dışarıdan korur:
yazma yolu onu hiç görmez, yalnız onun SQL'de ve düğümde bıraktığı yerden yararlanır.

**Kuyruk dolunca.** HTTP okumaları `Yanki:Realtime:CatchUpMaxQueuedReads` bekleyende kuyruğu dolu bulur ve
`429 rate_limited` + `Retry-After: 1` (gövdede `retryAfterMs: 1000`) alır; bu bir hız değil, bellek korumasıdır: bir dalganın
okumaları sınıra varmadan bekler. **Kullanıcı başına üst sınır:** bir kullanıcının düğümde aynı anda bekleyen ya da çalışan en
çok 16 HTTP yetişme okuması olur (`CatchUpAdmission.MaxHttpReadsPerUser`; üç cihaz × (dört doldurma + bir `/sync`) = 15);
fazlası aynı `429`'u alır. Sabittir, ayar değildir: döngüye girmiş bozuk bir istemci herkesin resume'unu kendi kuyruğunun
arkasına koyamaz. Sayı düğüm başınadır, yalnız HTTP okumalarını sayar; reddedilen okuma sayıya hiç girmez, bekleyen okuma
iptal edildiğinde ya da düğüm durduğunda, çalışan okuma yerini bıraktığında sayıdan düşer. Resume okuması kuyruğa her zaman
girer (bir bağlantı en çok bir okumayla bekler, bağlantı sayısı onları zaten sınırlar, Hello'ları kullanıcı başına oynatma
bütçesi sınırlar) ve bağlantısı yaşadıkça bekler; beklediği için `ResyncRequired`'a çevrilmez (bu, dalgaya iş eklerdi). Bu
`429` sözleşmededir (`docs/protocol.md` "Akış denetimi", iki ucun metni, M3 hata tablosu; OpenAPI). Web veri katmanı
(`@yanki/core` `SyncEngine`) `/sync`'in ve doldurmanın 429'unu geçici hata sayar, kullanıcıya hata göstermez ve yanıtın
`retryAfterMs`'inden önce ne `/sync` ne doldurma başlatır (kendi geri çekilmesi 1 sn'den başlar; uzunsa o geçerlidir). Yük
üreteci (`yanki-wsload`) kurtarma `/sync`'inin ve `/changes` sayfasının 429'unu `Retry-After` sonra yeniden dener ve ayrı sayar
(`docs/load-tools.md`).

**Ölçü aletleri** (`Yanki.Realtime` metresi, etiketler kapalı kümedir): `yanki.realtime.inbound.catch_up_wait` (ms, kabul
edilen okumanın beklemesi; `kind` = `resume`, `sync`, `changes`), `yanki.realtime.inbound.catch_up_in_flight` (kabul anında
çalışanlar, kendisi dahil), `yanki.realtime.inbound.catch_up_queued` (beklemeye girerken bekleyenler, kendisi dahil),
`yanki.realtime.inbound.catch_up_rejected` (kuyruk dolu ya da kullanıcının 16 okuması dolu 429'ları; `kind`); dakikalık
metriklerde `catch_up.wait_ms` ve `catch_up.queued` (`docs/operations.md`). Boyutlandırma: `docs/configuration.md`,
`docs/operations.md` §10.

**Yeniden bağlanma dalgası (ölçüm, 2026-11-29, `m2-e2e-wave`).** Tanı ölçümüdür, çıkış ölçütünün kaydı değildir.
Geliştirme makinesi: 16 fiziksel çekirdek, 128 GB bellek, NVMe SSD; SQL Server 2025 Express LocalDB (4 çekirdek,
8 zamanlayıcı, ~1,4 GB arabellek), işlemci maskesi yok; laboratuvar VM'leri açık ve başka paketler aynı anda derleyip
yük koşarken. Her sayı en az iki koşudan, önceki ve sonraki ikili sırayla koşuldu.

*Gerçek süreçler.* İki `yanki.exe` düğümü (Production, `http`, mesh açık) tek LocalDB'ye karşı; `yanki-seed` ile
6.000 kullanıcı, 345.061 konuşma, 5M mesaj, kullanıcı başına 66–221 üyelik; `yanki-wsload` 6.000 bağlantı ve
kararlı durumda `--reconnect-at` ile 5.000'ini düşürür (düğüm başına 2.500, her biri öbür düğüme, `[0, 2 sn]` jitter,
resume kümesi en son etkin 50 konuşma; hedef düğümün oturum önbelleği soğuk). "Trafik" = madde 3'ün hızları
(1k kanala 200 msg/s, 500 msg/s sohbet; bu makinede üreteç doyuyor, koşular geçersiz ama dalga için yeterli).
Süreler `t_kill`'den:

| Koşu | Welcome p50 / en geç | ReplayComplete p50 / p99 / en geç | Oynatma ifadesi | Oynatma SQL CPU'su | SQL tepe |
|---|---|---|---|---|---|
| boşta, önce | 1,02–1,14 / 2,06–2,48 sn | 1,40–1,72 / 2,35–2,80 / 2,46–2,92 sn | ~10.000 | 12,5 sn | 7,0–7,7 çekirdek |
| boşta, sonra | 1,01–1,05 / 2,05–2,51 sn | 1,02–1,06 / 2,00–2,19 / 2,05–2,51 sn | ~5.000 | 4,1 sn | 3,2–4,0 çekirdek |
| trafik, önce | 1,13–1,14 / 3,37–3,51 sn | 1,82–1,99 / 3,20–3,26 / 3,41–3,52 sn | ~10.000 | 13,1 sn | 6,8–7,6 çekirdek |
| trafik, sonra | 1,07 / 2,29–2,56 sn | 1,09–1,12 / 2,17–2,40 / 2,56–2,59 sn | ~6.000 | 5,7 sn | 4,6–5,0 çekirdek |

Değişiklikten sonra `Welcome`'dan `ReplayComplete`'e medyan ~10 ms'dir: dalga jitter'ın kendisi kadar sürer,
LocalDB'nin sınırına varmaz. Hello'nun oturum araması ölçüldü: 0,03 ms CPU, 7 mantıksal okuma (önbellek
kaçağında tek gidiş-dönüş). Dalgaya en çok düşen SQL işi, `Welcome`'dan `[0, 8 sn]` sonraki `/sync`'tir
(0,7 ms CPU, ~750 mantıksal okuma; dalganın kendisinden pahalı). Port tükenmesi olan birkaç koşuda `Welcome`
4,5–5,5 sn'ye çıktı: üretecin ardışık koşulardan kalan TIME_WAIT portları, sunucu değil (16 kaynak adresle
kayboldu). "Boşta, sonra" satırı dört koşudan ikisidir (3. ve 4.): 1. ve 2. koşu üreteçte 154 ve 136 port
tükenmesiyle dışarıda bırakıldı; onlarda en geç `ReplayComplete` 5,45 ve 4,46 sn'dir (ilki madde 4'ün 5 sn'sinin
üstünde) ve en geç `Welcome` bunlarla 2 ms içindedir, yani gecikme `Welcome`'dan öncedir. 4. koşuda da 93 port
tükenmesi vardı (süreleri aralıktadır); port tükenmesi geçerlilik kuralına göre dört koşudan yalnız 3. geçerlidir.

*Süreç içi.* `Yanki.IntegrationTests` `Realtime/Inbound/ReconnectWaveTests`: 5.000 bağlantı **aynı anda**
(jitter yok), gerçek hat, ürünün okuyucusu (`SqlDeliveryReader`) ve ürün şeması; istemci tarafı ve soket yazımı
dahil değil, okuma sınırı 32, havuz 100:

| Biçim | Önce | Sonra | Gidiş-dönüş / bağlantı (sonra) |
|---|---|---|---|
| 50 konuşma, hepsi güncel | 1,90 / 1,94 sn | 0,98 / 1,04 sn | 1,00 |
| 50 konuşma, 2'si 5 mesaj geride | 2,33 / 1,99 sn | 1,22 / 1,21 sn | 2,00 |
| 20 konuşma, hepsi 10 geride (200 çerçeve) | — | 2,40 / 2,54 sn | 2,00 |
| 50 konuşma, 2'si 5 geride, `[0, 2 sn]` jitter | — | 2,01 sn (Welcome→ReplayComplete en geç 49 ms) | 2,00 |

Önceki ölçümün 5.000 bağlantıda 11–13 sn'si testin okuyucu ikizindendi (tablo değişkenleri ve iki ara
ekleme; bugün 2.500 bağlantıda 5,0 sn): ürünün okuyucusu aynı biçimi (20 × 10, aynı anda) 2,4–2,5 sn'de
bitirir. Gerçek dalgada bağlantı başına oynatma çerçevesi 0 ile ~20 arasındadır (madde 3'ün trafiğinde
5.000 bağlantıda 63–98 bin çerçeve); 200 çerçeve kötümser bir biçimdir. Oynatmanın tuttuğu SQL bağlantısı
`ReplayMaxConcurrentReads`'i hiç aşmadı. T8'in "~2–3 sn" hedefi ve madde 4'ün 5 sn'si bu ölçekte LocalDB'de
sağlanıyor; kaydı `m2-e2e`'nin ikinci parçası alır.

## M3: ipuçları ve resync nedenleri (`Hub/Delivery`)

Kurallar `docs/protocol.md` "İpuçları (M3)" ve "Mesh (M3)" bölümlerindedir; burada `LocalDelivery`'nin nasıl uyguladığı var.
İpuçları ne resume kapısından ne sıralayıcıdan geçer.

| İpucu | Yönlendirme (yerel ve mesh) | Çıkış kuyruğundaki sınıf |
|---|---|---|
| `OwnReactionsUpdated` | Tepkiyi veren kullanıcının bu düğümdeki bütün bağlantılarına; mesh'e `USER_HINT` (o kullanıcı). | Kalıcı; taşma konuşmasına göre kapsamlanır (`ResyncRequired{[C]}`). |
| `ConversationUpdated` | Konuşmanın kendisi değiştiyse konuşmanın hattından (`members_rev`'in istediği üye listesiyle), görünürlük sınırına bakılmadan her üyeye; mesh'e `CONVERSATION_HINT`. Bir üyenin kendi ayarıysa yalnız o üyenin bağlantılarına; mesh'e `USER_HINT`. | Kalıcı; taşma konuşmasına göre kapsamlanır. |
| `TeamUpdated` | Takımın kendisi değiştiyse General kanalının hattından üyelerine, ayrıca pencerenin kendi üyeliği değişen kullanıcılarına (artık üye olmasalar da); mesh'e General üzerinden `CONVERSATION_HINT`. Yalnız kullanıcı kapsamlı değişikliklerde o kullanıcılara; mesh'e `USER_HINT`. | Efemer: %75 dolulukta önce düşer, sığmazsa yalnız kendisi atılır, hiçbir zaman resync değildir. |

**`TeamUpdated` birleştirmesi** (`TeamHintCoalescer`) düğüm başına ve takım başınadır: `Yanki:Realtime:TeamUpdatedWindowMs`
(varsayılan 2.000 ms, 0 kapatır; akış koşucuları 0 kullanır) başına en çok bir yayın. Pencerenin ilk değişikliği hemen gider ve
pencereyi açar; pencere açıkken gelenler birleşir (alıcıların birleşimi; takımın kendisi değiştiyse General üzerinden, en yüksek
`members_rev` ile) ve pencere kapanınca tek yayın olarak gider, bu da yeni pencereyi açar. Bekleyeni olmadan kapanan pencere takımın
girdisini siler; sonraki değişiklik yine hemen gider. Yayın bir kez kodlanır.

**Fazla büyük boşluk.** Sıralayıcı 1.000 `seq`'ten büyük bir boşluğu SQL'den doldurmaz: konuşmanın yerel alıcılarına
`ResyncRequired{[C]}` gider ve olay **3400** (Information) loglanır: eksik sayı, sınır ve son satırdan beri bastırılan satır
sayısı; saniyede en çok bir satır. Satırda konuşma ya da kullanıcı kimliği yoktur.

**Resync nedenleri.** `yanki.realtime.delivery.resync_required` sayacı (`{frame}`) `ResyncRequired` başına bir kez artar, mesaj
başına değil; `reason` etiketi kapalı bir kümedir (`YankiInstruments.ResyncReasons`):

| `reason` | Anlamı |
|---|---|
| `queue_overflow` | Çıkış kuyruğu taştı: konuşma kapsamlı (`ResyncRequired{[C]}`) ya da kuyruğun tümü (`full`). |
| `replay_plan` | Resume planı konuşmayı sınırın dışında bıraktı (`since` sunucunun ötesinde, konuşma ya da Hello çerçeve sınırı) ya da Hello 50'den fazla konuşma adlandırdı (`full`). |
| `replay_buffer` | Oynatma sırasında kapının canlı olay tamponu taştı; konuşmanın oynatması bırakıldı. |
| `replay_abandoned` | Konuşmanın oynatması bitmeden bırakıldı: sayfa okumasında yok, üyelik düştü, satırları bir sınırı aştı ya da oynatma erken bitti (ör. sayfa okuması başarısız) ve konuşma hâlâ bekliyordu. |
| `replay_budget` | Kullanıcının oynatma bütçesi boştu; konuşmalar oynatılmadan resync aldı. |
| `inbound` | Gelen çerçeve hattı resync verdi: oynatmanın plan okuması başarısız oldu (`full`) ya da düğümde canlı dağıtım yok. |
| `gap_fill_failed` | Sıralayıcının boşluk doldurma okuması başarısız oldu ya da beklenen satırları getirmedi. |
| `gap_too_large` | Sıralayıcı doldurma sınırının (1.000 `seq`) üstünde bir boşluk gördü (olay 3400, yukarıda). |
| `member_load_failed` | Bir olayın istediği üye listesi bütün denemelerde okunamadı; son önbellekteki listenin üyeleri konuşmayı yeniden eşler. Mesajlar, üyelik değişiklikleri ve kalıcı ipuçları için; efemer ipucu (`TeamUpdated`) resync üretmez, yalnız düşer. |

## Kablo biçiminin büyümesi

`ClientFrame`/`ServerFrame` `oneof` gövdeleri yalnız eklemeli büyür; düğüm desteklediği özellik düzeyini `Welcome.featureLevel`'de
duyurur (M3 = 3, `docs/protocol.md` "Duyuru ve sürüm uyumu (T8)"). Daha yeni bir istemcinin bir düğüme gönderdiği bilinmeyen
gövde, `Welcome`'dan sonra yalnızca o isteği `Error{INVALID_FRAME, rid}` ile düşürür; bağlantı açık kalır. `Welcome`'dan önce ise
her Hello-dışı çerçeve gibi `Error{HELLO_REQUIRED}` + 1008 alır.

## Testler

```bash
cd server
dotnet test tests/Yanki.UnitTests/Yanki.UnitTests.csproj -m:1 -p:NodeReuse=false
dotnet test tests/Yanki.IntegrationTests/Yanki.IntegrationTests.csproj -m:1 -p:NodeReuse=false
dotnet test tests/Yanki.ContractTests/Yanki.ContractTests.csproj -m:1 -p:NodeReuse=false
```

Entegrasyon ve sözleşme testleri `tests/Yanki.IntegrationTests/Realtime/Harness` altındaki ortak
test ana hattını kullanır: `WebApplication.CreateBuilder` + `UseTestServer`, `INodeInfo`,
`IDrainCoordinator` ve `ISessionAuthenticator` için test ikizleri. `Yanki.Server`'a bağımlı
değildir, böylece gerçek zamanlı modül tek başına doğrulanabilir.
