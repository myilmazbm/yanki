# Yanki.Realtime — WebSocket çekirdeği (M0)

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
- Aksi halde kuyruğun tamamı atılır ve yerine tek bir `ResyncRequired{full:true}` konur.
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
| `InstrumentDumpPath` | yok (kapalı) | Yük ve kaos koşuları için ölçü aleti dökümü: verilirse düğüm açılıştan itibaren bütün Yankı ölçü aletlerini dinler ve dururken toplamları JSON olarak bu tam yollu dosyaya yazar (`docs/m2-plan.md` §6, `docs/load-tools.md`). Yalnız tanı içindir; döküm kimlik taşımaz. Verilmezse dinleyici yoktur. |
| `AllowDevTokens` | `false` | `dev:<kullanıcı>` jetonlarını kabul eden geliştirme kimlik doğrulayıcısını kaydeder. **Üretimde asla açmayın.** Açıkken açılışta uyarı loglanır; `Development` ortamı dışında ana hat (`yanki.exe`) bunu açılışta reddeder, `Yanki:Server:AllowInsecureHttp=true` olan laboratuvar düğümleri hariç. Kapalıyken ve gerçek doğrulayıcı yokken her `Hello` reddedilir. |
| `MaxConnectionsPerUser` | `16` | Kullanıcı başına eşzamanlı bağlantı tavanı. |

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
oturum açılır. M2 akışlarının SQL'li host'ta koşması `m2-integration`'dadır. `userSendPerSecond`
düğmesi seçeneğin alt sınırına (0,01/sn) yükseltilir: akışlar küçük değeri yalnız "akış boyunca dolmaz"
anlamında kullanır.

## Yük aracı: `yanki-wsload`

```bash
cd server
dotnet build tools/Yanki.WsLoad/Yanki.WsLoad.csproj -c Release

dotnet tools/Yanki.WsLoad/bin/Release/net10.0/yanki-wsload.dll \
  --url wss://yanki.local/ws \
  --connections 1000 --ramp 100/s --duration 30s \
  --token "dev:u{i}" --ping-interval 1s [--insecure] [--target-pid <sunucu-pid>]
```

- `--token` içindeki `{i}` bağlantı sırası ile değiştirilir. Bu **önemlidir**: `{i}` içermeyen bir
  jetonla 1000 bağlantı açarsanız hepsi tek kullanıcıya düşer ve `MaxConnectionsPerUser` en
  eskileri tahliye eder. Araç bu durumda uyarır.
- `--ping-interval` gerçek istemcilerden hızlıdır (varsayılan 1 sn), amacı kullanılabilir bir RTT
  dağılımı toplamaktır. Boşta bellek ölçmek için uzun bir değer verin (örn. `300s`).
- `--target-pid` verilirse aracın kendi RSS'inin yanında sunucu sürecinin çalışma kümesi de
  örneklenir; rapor ilk bağlantıdan **önceki** taban değeri çıkararak bağlantı başına bellek verir.
- Çıkış kodu: bağlantı başarısı %99'un altındaysa 1.
- Kapanış her zaman `Bye` + kapatma el sıkışmasıyladır.

### Ölçülen değerler (M0, geliştirme makinesi, Windows 11, loopback)

Bu sayılar depoya **commit'lenmemiş** bir tezgâh ana hattı (`RealtimeBench`: yalnız `Yanki.Realtime` +
Kestrel, Release) karşısında ölçüldü; depodan birebir yeniden üretilemez. Yeniden ölçmek için
`yanki.exe`'yi `Development` ortamında (geliştirme jetonları açık) başlatıp `yanki-wsload`'ı ona
yöneltin, örneğin:

```bash
cd server
dotnet run --project src/Yanki.Server -c Release -- serve --environment Development --urls https://localhost:18444
dotnet tools/Yanki.WsLoad/bin/Release/net10.0/yanki-wsload.dll --url wss://localhost:18444/ws   --connections 1000 --ramp 100/s --duration 30s --token "dev:u{i}" --insecure --target-pid <yanki-pid>
```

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
`PresenceSubscribe`) bağlantı başına `RequestQueueCapacity` (8) büyüklüğünde sınırlı bir kanala girer ve
bağlantının **tek** işçisi onları geliş sırasıyla yanıtlar; yanıtlar da bu sıradadır. Okuma döngüsü hiçbir
zaman SQL beklemez: kanala yazamazsa isteği hemen `RATE_LIMITED` (`retryAfterMs` 100) ile yanıtlar, `rid`'siz
isteğe `rid`'siz `INVALID_FRAME` verir; bu iki yanıt sıranın dışındadır. İşçi ilk istekle başlar (boşta
bekleyen bağlantının işçisi yoktur). Her istek protokolün sırasını izler: çerçeve (`INVALID_FRAME`) → boyut
(`LIMIT_EXCEEDED`) → kullanıcı başına kova (`RATE_LIMITED`) → kullanım durumu (`IChatCommands`, `IAuthz`,
`IPresenceDirectory`). Olayın kodlanmış hâlinin `MaxFrameBytes`'a sığması önce ucuz bir üst sınırla
denetlenir; yalnız sınıra yakın gövde ve metadata bir kez kodlanıp ölçülür. `DataUnavailableException`
`UNAVAILABLE`, beklenmeyen hata `INTERNAL` olur; bağlantı açık kalır.

**Kovalar.** Kullanıcı başına gönderim (gönderim ve silme), `MarkRead`, `Focus`, `PresenceSubscribe` ve
oynatmalı Hello kovaları düğüm başınadır ve kullanıcının bu düğümdeki bağlantıları arasında paylaşılır.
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
   "dolunca hepsini at" yoluna girmez. Düğümün okuma sınırından (`ReplayMaxConcurrentReads`) alınan yer
   yalnız bir okuma süresince tutulur: okumayan bir istemci başkalarının resume'unu bekletmez.

Varsayılan seçeneklerle yeniden bağlanma başına oynatma **iki** SQL gidiş-dönüşüdür (konuşma sayısından
bağımsız); Hello kimlik doğrulamasıyla birlikte T8'in üç gidiş-dönüş bütçesi içinde kalır. Plan okuması
başarısız olursa (üyelik bilinmediği için hiçbir konuşma adı verilmez) `ResyncRequired{full}` ve boş
`ReplayComplete` gider; sayfa okuması başarısız olursa kalan konuşmalar `ResyncRequired{[C]}` alır.
Oynatma bütçesi boş olan Hello'da kapı kapanmaz; çağıranın konuşmalarını önbellekli yetkilendirme
(`IAuthz`, `ConversationAction.Read`, T4) belirler ve `ResyncRequired`'da listeler: oynatma okuması yapılmaz,
düğümün oynatma okuma yerlerinden hiçbiri tutulmaz (bütçesini bitirip yeniden bağlanmaya devam eden bir istemci
başkalarının resume'unu bekletmez). Hello'ların eşzamanlılığı `HelloMaxConcurrent` ile sınırlıdır (fazlası yalnız
bekler).

**Yeniden bağlanma dalgası (ölçüm, 2026-11-29).** `Yanki.IntegrationTests` `Realtime/Inbound/ReconnectWaveTests`:
N bağlantı aynı anda, gerçek hat üzerinden, tek LocalDB'ye karşı resume eder (bağlantı başına 20 konuşma,
her biri 10 mesaj geride, 200 oynatma çerçevesi; okuyucu, m2-data'nın sözleşmesindeki tek gidiş-dönüşlü
okumanın test ikizidir). Geliştirme makinesi (16 fiziksel çekirdek, 128 GB bellek, NVMe SSD; SQL Server 2025 Express LocalDB,
işlemci maskesi yok; başka paketler aynı anda derleyip test koşarken; istemci tarafı ve soket yazımı
ölçüme dahil değil):

| Bağlantı | Okuma sınırı | Dalga süresi | Welcome→ReplayComplete p50 / p99 | Gidiş-dönüş / bağlantı | En çok SQL bağlantısı |
|---|---|---|---|---|---|
| 500 | 32 | 1,0 sn | 0,7 / 1,0 sn | 2,00 | 32 |
| 2.500 | 32 | 5,4 / 6,8 / 7,0 sn (üç koşu) | 5,2 / 6,8 sn (en kötü koşu) | 2,00 | 32 |
| 5.000 | 16 | 12,9 sn | 10,0 / 12,7 sn | 2,00 | 16 |
| 5.000 | 32 | 12,1 sn | 8,2 / 11,9 sn | 2,00 | 32 |
| 5.000 | 64 | 11,2 sn | 7,8 / 10,9 sn | 2,00 | 64 |

Okuma sınırını 16'dan 64'e çıkarmak süreyi yalnız %13 kısaltıyor: bu makinede darboğaz LocalDB'dir, havuz
değil. Oynatmanın tuttuğu SQL bağlantısı hiçbir zaman `ReplayMaxConcurrentReads`'i aşmaz; havuz boyutu bu
değer artı gönderim ve HTTP eşzamanlılığından türetilir (`m2-hosting`). Bütün dalga aynı milisaniyede
başlatıldı; istemcinin `[0, 2 sn]` ilk deneme jitter'ı yükü yayar. T8'in "düğüm başına 2.500 yeniden bağlanma
~2–3 sn'ye yayılır" hedefi bu makinede ölçülemedi (LocalDB'de ~7 sn); sayı laboratuvarın SQL Server'ında
`m2-e2e`'nin işidir.

## M2'de ne değişecek

M0 yalnızca oturum katmanıdır; taşınan tek uygulama trafiği `Ping`/`Pong`'dur. M2'de eklenecekler:

- **Fan-out.** Konuşma üyelerine olay dağıtımı. `IConnectionRegistry.GetByUser` ve
  `BroadcastAsync` bunun için hazır; sıcak yol `Snapshot()` yerine kullanıcıya göre indeks
  kullanacak; çerçeve **bir kez kodlanacak ve kodlanmış baytlar** tüm alıcılarda paylaşılacak
  (bugün her yazıcı döngüsü çerçeveyi kendisi kodlar).
- **`seq` ve resume.** Yapıldı: yukarıdaki "M2: gelen çerçeve hattı ve resume".
- **Geçici çerçeveler.** `Enqueue(..., ephemeral: true)` yazıyor/çevrimiçi göstergeleri için
  kullanılacak; politika (%75 eşiği) bugünden yerinde.
- **Küme.** Başka bir düğümdeki alıcılar `yanki.cluster.v1` mesh'i üzerinden bulunacak; doğruluk
  yine bus'a değil SQL'deki `seq`'e ve istemci resync'ine dayanacak.
- **Hız sınırlama.** Yapıldı: istek kuyruğu ve kullanıcı başına kovalar (yukarıda).

Kablo biçiminde kırıcı değişiklik beklenmiyor: `ClientFrame`/`ServerFrame` `oneof` gövdeleri yalnız
eklemeli büyür ve bilinmeyen alanlar bugün de yok sayılır. Daha yeni bir istemcinin eski bir düğüme
gönderdiği bilinmeyen gövde, `Welcome`'dan sonra yalnızca o isteği `Error{INVALID_FRAME, rid}` ile
düşürür; bağlantı açık kalır. `Welcome`'dan önce ise her Hello-dışı çerçeve gibi
`Error{HELLO_REQUIRED}` + 1008 alır.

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
