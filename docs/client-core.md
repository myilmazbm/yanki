# `@yanki/core` — istemci çekirdeği (M2, M3, M4, M5)

`@yanki/core`, Yankı istemcilerinin ortak çekirdeğidir: React web, Tauri masaüstü ve React Native
uygulamalarının **tamamı** aynı paketi değiştirmeden kullanır. İçeriği: gerçek zamanlı WebSocket
istemcisi, sohbet HTTP API modülü, sync motoru (tek yazma yolu), outbox, abone olunabilir store,
depolama sözleşmesi v1 ve yardımcı ilkeller. Hepsini `createChatClient` birbirine bağlar.

Normatif davranış `docs/protocol.md`'dedir; bu belge o kuralların TypeScript tarafındaki
karşılığını, genel API'yi ve test/entegrasyon rehberini anlatır.

## Tasarım kuralları

- **Platformdan bağımsız.** `packages/core/tsconfig.src.json` DOM kütüphanesi ve Node tipleri
  olmadan derler; `window`, `document`, `process`, `Buffer` derleyicide bile yoktur. ESLint ayrıca
  `react`, `react-dom`, `react-native`, `@tauri-apps/*` ve `node:*` içe aktarımlarını yasaklar.
- **Sıfır çalışma zamanı bağımlılığı** — yalnızca `@bufbuild/protobuf` ve `@yanki/protocol`.
- **Enjekte edilebilir dikişler.** Saat (`TimerHost`), taşıma (`WebSocketFactory`), rastgelelik
  (`random`), kalıcılık (`Storage`) ve günlükleme (`Logger`) dışarıdan verilir. Testler bu sayede
  gerçek zaman beklemeden, gerçek soket açmadan tüm durum makinesini sürer.
- **Olay dinleyicileri asla soket döngüsünü kıramaz.** Bir dinleyici hata fırlatırsa `error`
  olayına `reason: 'handler'` ile dönüştürülür; bağlantı etkilenmez.
- **ESM, tree-shakeable.** `sideEffects: false`, adlandırılmış dışa aktarımlar, varsayılan dışa
  aktarım yok. Paket kaynak TypeScript olarak yayımlanır (`exports: { ".": "./src/index.ts" }`),
  `@yanki/protocol` ile aynı yaklaşım.

## Hızlı başlangıç

Uygulamanın kullandığı giriş `createChatClient`'tır:

```ts
import { createChatClient } from '@yanki/core';

const chat = createChatClient({
  endpoints: ['wss://node1.corp.example/ws', 'wss://node2.corp.example/ws'], // yapılandırmadan
  baseUrl: 'https://yanki.corp.example',
  fetch: globalThis.fetch,
  getToken: () => auth.getToken(),
  deviceId,
  userId: session.userId, // zorunlu: başka kullanıcının deposu yüklenmeden temizlenir
  client: { platform: 'web', appVersion: '0.1.0', os: 'Windows 11', locale: 'tr-TR' },
  storage, // MemoryStorage ya da @yanki/storage-idb
});
chat.store.subscribe(() => render(chat.store.getState()));
await chat.start(); // depoyu açar, outbox'ı sürdürür, bağlanır
await chat.send(conversationId, 'Merhaba'); // kalıcı olunca clientMsgId ile çözülür
```

Yalnız WebSocket katmanı gerektiğinde:

```ts
import { createWsClient } from '@yanki/core';

const client = createWsClient({
  endpoints: ['wss://node1.corp.example/ws'],
  getToken: async () => session.accessToken, // her bağlantı denemesinde yeniden okunur
  deviceId, // kurulum başına sabit UUID
  client: { platform: 'web', appVersion: '0.1.0', os: 'Windows 11', locale: 'tr-TR' },
  getResume: () => engine.resume(), // since + sinceRev; anahtar birleşimi en çok 50
});

client.on('open', () => ui.setConnected(true));
client.on('stateChange', (state) => ui.setConnectionState(state));
client.on('resyncRequired', (resync) => void sync.backfill(resync));
client.on('error', (error) => log.warn('ws', { reason: error.reason, code: error.code }));

client.connect();
// ...
client.close('logout'); // Bye gönderir, 1000 ile kapatır, yeniden bağlanmayı devre dışı bırakır
```

## Genel API

### `createWsClient(options): WsClient`

| Seçenek | Varsayılan | Anlamı |
| --- | --- | --- |
| `endpoints` | — | Uç listesi: bir ya da daha çok `ws://` / `wss://` URL'i (sunucuda yol `/ws`, sorgu parametresi yok). İlk bağlantı listeden rastgele bir uçla başlar, her sonraki deneme sıradaki uca gider. |
| `url` | — | Tek uçlu liste (`endpoints` yerine). |
| `getToken()` | — | `Hello.token`. **Her** denemede çağrılır; yenilenen token otomatik kullanılır. |
| `deviceId` | — | Kurulum başına sabit UUID. |
| `client` | — | `{ platform, appVersion, os, locale }` → `Hello.client`. Masaüstü uygulaması `platform: 'desktop'` der; HTTP API'nin kümesinde (hata raporları, kayıp denetimi, cihaz kaydı) aynı istemci `windows`'tur, çeviren `devicePlatform`'dur. |
| `protoVersion` | `1` | Konuşulan protokol ana sürümü. |
| `webSocketFactory` | global `WebSocket` | Taşıma dikişi. |
| `timers` | `setTimeout`/`Date.now` | Saat dikişi. |
| `random` | `Math.random` | `[0,1)` düzgün dağılım; jitter, `rid` ve `Reconnect` penceresi buradan. |
| `getResume()` | `{}` | `{ since, sinceRev }`: konuşma başına bitişik su işaretleri. Her `Hello`'da eşzamanlı okunur; iki haritanın anahtar birleşimi 50'de kesilir. Sync motoru sağlar. |
| `getSince()` | `{}` | Yalnız `since` (`getResume` yoksa). |
| `logger` | no-op | `debug/info/warn/error`. |
| `requestTimeoutMs` | `15000` | `request()` zaman aşımı; aynı zamanda `Welcome` bekleme süresi. |
| `pongTimeoutMs` | `10000` | `Pong` gelmezse bağlantı ölü sayılır. |
| `backoff` | `{500, 30000, 2, 0.2}` | `initialMs`, `maxMs`, `factor`, `jitter`. |
| `retryOnAuthFailure` | `false` | `Error{UNAUTHENTICATED}` + 1008 veya çerçevesiz 1008 sonrası yeniden denemeye devam edilsin mi. `Error{HELLO_REQUIRED}` + 1008 buna bağlı değildir, her zaman backoff ile yeniden denenir. |
| `dedupeCapacity` | `2048` | Yerleşik `id` LRU kapasitesi. |
| `network` | yok | Platformun ağ işareti (`NetworkMonitor`; web'de `navigator.onLine` ve `online`/`offline` olayları). Yoksa istemci işaretsiz davranır. Kuralı: "Canlılık" ve "Yeniden bağlanma, resume ve kapanış kodları". `ChatClientOptions.ws.network` ile verilir. |

### `WsClient`

| Üye | Açıklama |
| --- | --- |
| `state` | `'idle' \| 'connecting' \| 'authenticating' \| 'open' \| 'reconnecting' \| 'closed'` |
| `rttMs` | Son RTT örneği (ms) ya da `null`. |
| `welcome` | Açık oturumun `Welcome`'ı ya da `null` (`open` dışında hep `null`; uygulamanın `close()`'unda soket kapanınca). |
| `endpoint` | Şu anki (ya da son) denemenin ucu. |
| `connect()` | Bağlanmaya başlar; `close()` sonrası yeniden bağlanmayı tekrar etkinleştirir. Planlanmış bir yeniden bağlanma sırasında (bir `reconnectScheduled` dinleyicisinin içinden bile) zamanlayıcıyı iptal edip hemen dener. |
| `close(reason?)` | `Bye` gönderir, 1000 ile kapatır, yeniden bağlanmayı kapatır. |
| `send(body)` | Boş `rid` ile ateşle-unut. Oturum açık değilse `YankiWsError` fırlatır. |
| `request(body, opts?)` | UUIDv7 `rid` atar, eşleşen `Ack` ile çözülür. |
| `on/once/off/listenerCount` | Tipli olay aboneliği; `on` abonelikten çıkma fonksiyonu döndürür. |

`body`, üretilmiş `ClientFrame['body']` birleşiminin dolu yarısıdır:

```ts
import { create } from '@bufbuild/protobuf';
import { PingSchema } from '@yanki/protocol/v1';

client.send({ case: 'ping', value: create(PingSchema, { ts: 1n }) });
```

> Yanıt bekleyen gövdeler (`SendMessage`, `DeleteMessage`, `MarkRead`, M3'te `EditMessage`, `AddReaction`, `RemoveReaction`)
> `request()` ile gider; sync motoru onları işlem kuyruğundan çağırır.

### Olaylar

| Olay | Yük | Ne zaman |
| --- | --- | --- |
| `welcome` | `Welcome` | El sıkışma tamamlandı (hemen `open`'dan önce). |
| `open` | — | Oturum kullanılabilir (`state === 'open'`). |
| `frame` | `ServerFrame` | Tekilleştirmeden geçen her sunucu çerçevesi. |
| `stateChange` | `(state, previous)` | Her geçişte. |
| `error` | `YankiWsError` | Belirli bir isteğe ait olmayan her hata. |
| `resyncRequired` | `ResyncRequired` | Sunucu boşluğu dolduramadı → `GET /api/v1/sync`. |
| `reconnectScheduled` | `{ attempt, delayMs, reason, closeCode }` | Yeniden bağlanma zamanlayıcısı kuruldu. `reason`: `close` · `transport` · `server-reconnect` · `token`; `attempt` sunucu güdümlü yeniden bağlanmada `0`'dır. |
| `evicted` | `string` (`Reconnect.reason`) | Sunucu bu bağlantıyı düşürdü, çünkü aynı kullanıcının daha yeni bir bağlantısı canlı (`Reconnect{reason:"too_many_connections"}`). İstemci `closed`'dır ve **yeniden denemez**; uygulama karar verir ("başka cihazda oturum açıldı"). |
| `rtt` | `number` | Yeni RTT örneği. |

### `YankiWsError`

Tek hata tipi. `reason` alanı üzerinden dallanın, metne bakmayın:

`protocol` (sunucu `Error` çerçevesi ya da çerçeve sözleşmesi ihlali) · `timeout` · `disconnected`
· `closed` · `transport` · `decode` · `heartbeat` (Pong zaman aşımı) · `handler` (uygulama
dinleyicisi fırlattı) · `evicted` (bağlantı daha yeni bir bağlantı lehine düşürüldü; `evicted`
olayıyla birlikte gelir, yeniden deneme yok). Ek alanlar: `code` (`yanki.v1.ErrorCode`), `rid`, `retryAfterMs`,
`closeCode`, `cause`.

## Durum makinesi

```mermaid
stateDiagram-v2
    [*] --> idle
    idle --> connecting: connect()
    connecting --> authenticating: soket açıldı → Hello
    connecting --> reconnecting: soket hatası / getToken() reddi
    authenticating --> open: Welcome
    authenticating --> reconnecting: 15 sn içinde Welcome yok
    authenticating --> closed: PROTOCOL_VERSION_UNSUPPORTED / UNAUTHENTICATED + kapanış
    authenticating --> reconnecting: Reconnect (drain reddi, geri çekilmeyle)
    open --> reconnecting: kopuş · Pong zaman aşımı · Reconnect{delayMs}
    open --> closed: close() · Reconnect{too_many_connections} (evicted)
    reconnecting --> connecting: geri çekilme süresi doldu
    reconnecting --> closed: close()
    closed --> connecting: connect()
```

İstemci kapanışı kendisi başlattığında (Pong zaman aşımı, `Reconnect`) `open`'dan **o anda** çıkar, soketin `onclose`'unu
beklemez: kapanan soket yeni çerçeve almaz ve ölü bağlantıda `onclose` ancak 3 sn'lik bekçiden gelir. Yeniden bağlanmanın
gecikmesi yine kapanıştan sonra başlar; bu arada gelen `connect()` bir şey yapmaz. Düşürme (`too_many_connections`) de kapanana
dek `reconnecting` görünür, sonra `closed` olur. Kapanana dek gelen çerçeveler yine işlenir; yalnız presence ve
`Focus` yanıtı yok sayılır (ikisi de bağlantıya aittir). İki durumda soket kapanırken `state` hâlâ `open`'dır: uygulamanın kendi
`close()`'u ve karşı tarafın başlattığı kapanış; o sırada yapılan istek `disconnected` (ya da `closed`) ile hemen reddedilir.

## El sıkışma

1. Soket açılır açılmaz istemci **ilk çerçeve olarak** `Hello` gönderir. `Hello` bir `rid`
   (UUIDv7) taşır; `since` ve `sinceRev` haritaları `getResume()`'dan gelir, anahtar birleşimi 50'de kesilir.
2. `Welcome` gelene kadar durum `authenticating`. `requestTimeoutMs` içinde `Welcome` gelmezse
   `timeout` hatası yayınlanır, soket kapatılır ve geri çekilmeyle yeniden bağlanılır.
3. `Welcome` alındığında `heartbeatIntervalMs` benimsenir (0 ise 25 sn), geri çekilme sayacı
   sıfırlanır, `welcome` ve `open` olayları bu sırayla yayınlanır.

## Canlılık

- İstemci `Welcome.heartbeatIntervalMs` aralığında **her zaman** `Ping{ts}` gönderir; arada
  başka çerçeve gönderilmiş olsa bile `Ping` atlanmaz. `ts`, `TimerHost.now()` değeridir ve
  `Pong` içinde **aynen** geri beklenir — RTT buradan ölçülür.
- `Ping` sonrası `pongTimeoutMs` içinde `Pong` gelmezse bağlantı ölü sayılır: `heartbeat` hatası
  yayınlanır, soket `1000 / "pong-timeout"` ile kapatılır ve geri çekilmeyle yeniden bağlanılır.
  Kurulmuş bir `Pong` süresi sonraki `Ping`'lerle **yeniden kurulmaz**; böylece
  `heartbeatIntervalMs < pongTimeoutMs` olduğunda da ölü bağlantı fark edilir.
- Ağ işareti değiştiğinde istemci açık bağlantıyı beklemeden yoklar: bir `Ping` daha gönderir ve
  `Pong`'u 3 sn içinde gelmezse bağlantıyı ölü sayar (`heartbeat` hatası; kapanmayı beklemeden
  denetimsiz kopuşun yolu: ilk deneme `[0, 2 sn)` içinde). Bu yoklama sürerken gelen ikinci bir
  değişiklik yeni yoklama açmaz.
- WebSocket protokol ping/pong'u tarayıcı/çalışma zamanı tarafından otomatik yanıtlanır; istemci
  kodu ona dokunmaz.

## Yeniden bağlanma, resume ve kapanış kodları

Geri çekilme: `500 ms → ×2 → 30 s`, ±%20 jitter, `random()` ile üretilir. Sayaç **yalnızca**
başarılı bir `Welcome` ile sıfırlanır — soket açılması yeterli değildir, çünkü hasta bir düğüm
bağlantıyı kabul edip el sıkışmayı bitirmeyebilir.

Ağ işareti (`network`) verildiyse: işaret ağ yok derken yalnız azami aralıkla (`maxMs`, jitter'ıyla)
denenir ve sayaç ilerlemez (işaret yanılabilir, deneme durmaz); işaret ağın döndüğünü söylediğinde
bekleyen deneme `[0, 2 sn)` içinde düzgün rastgele bir ana alınır (daha yakın bir anı varsa o
kalır); bu deneme başarısız olursa geri çekilme kaldığı yerden sürer. İşaret ağ yok demeye
başladığında kurulu olan deneme anını korur.

Drain: sunucu açık bağlantılara `Reconnect{delayMs, reason:"draining"}` gönderir (`delayMs` bir
üst sınırdır, herkese aynı değer; sunucu yaklaşık 2 sn sonra 1001 ile kapatır). Çerçeve **`open`
durumunda** geldiyse geri çekilme atlanır: istemci soketi kendisi kapatır ve `[0, delayMs]`
aralığında düzgün dağılımlı bir gecikmeyle tek seferlik yeniden bağlanır
(`reconnectScheduled.reason === 'server-reconnect'`). Drain sırasında gelen **yeni** bağlantılar
`Reconnect` çerçevesi olmadan 1013 ile kapatılır ve istemci normal geri çekilmeyi uygular.
`open` dışındaki bir durumda gelen `Reconnect`'in gecikmesi de yok sayılır: normal geri çekilme
uygulanır ve sayaç büyür, böylece drain eden düğüme sıfır gecikmeli bir yeniden bağlanma döngüsü
oluşmaz.

`Reconnect{reason:"too_many_connections"}` ise düşürmedir: istemci `closed` olur, `evicted` olayı ve
`reason: 'evicted'` hatası yayınlanır, yeniden bağlanılmaz.

Kapanış kodlarının normatif politikası `docs/protocol.md` → "Kapatma kodları ve `Reconnect.reason`"
bölümündedir; istemci onu uygular (1002 ve 1003 kalıcı; `Error{HELLO_REQUIRED}` sonrası 1008 geri
çekilme, diğer 1008'ler `retryOnAuthFailure`'a göre; diğer her kod, 1006 dahil, geri çekilme). İstemciye özgü ek kurallar:

- İstemci **yalnızca 1000 gönderir**; ayrımı `reason` dizesi taşır: `client-close` (veya
  `close(reason)` ile verilen), `pong-timeout`, `server-reconnect`, `protocol-error`,
  `handshake-timeout`, `hello-failed`, `evicted`.
- İstemcinin kendi `Bye`'ı (yani `close()`) olmadan görülen 1000 **yeniden denenebilir**: bu,
  çoğunlukla istemcinin kendi `pong-timeout` / `server-reconnect` kapanışının yankısıdır, geri
  çekilmeyle (ya da drain gecikmesiyle) yeniden bağlanılır.

Ek olarak, ölümcül bir `Error` çerçevesi (`PROTOCOL_VERSION_UNSUPPORTED`, `UNAUTHENTICATED`,
`HELLO_REQUIRED`) geldiğinde istemci sunucunun kapatmasını **bekler** (yarışa girmez) ama 5 sn
içinde kapanış gelmezse soketi kendisi kapatır. Böylece sunucu `Error` + kapanış sırasını
koruduğu sürece istemci sonsuz döngüye giremez. `HELLO_REQUIRED` sonrasındaki kapanış (Hello
sunucunun zaman aşımından sonra ulaştı) kalıcı değildir: istemci geri çekilmeyle yeniden bağlanır.
`retryOnAuthFailure` kapalıyken `UNAUTHENTICATED` sonrasında ise `closed` kalır.

`Hello`'nun `rid`'i: istemci `Hello`'ya bir `rid` atar. Sunucu el sıkışma hatalarında bu `rid`'i
**yankılayabilir de yankılamayabilir de**; istemci her iki durumu da kabul eder (eşleşen bekleyen
istek olmadığı için hata global `error` olayına düşer). Sahte sunucu varsayılan olarak yankılar.

Uç listesi (`docs/protocol.md` "Uç listesi ve ilk deneme"): ilk bağlantı listeden düzgün rastgele bir
uçla başlar, her yeniden bağlanma denemesi sıradaki uca gider (sona gelince başa). Kurulu bir
bağlantı `Reconnect` çerçevesi olmadan kapanırsa (1006, pong zaman aşımı, çerçevesiz 1001/1011)
**ilk** deneme geri çekilme tabanı yerine `[0, 2000]` ms düzgün gecikmeyle sıradaki uca gider;
sonraki denemeler olağan geri çekilmeyi izler. Böylece ölen bir düğümün istemcileri kalan düğümlere
yayılır.

Resume: her yeni `Hello`'da `getResume()` yeniden okunur; `since` ve `sinceRev` haritaları
konuşmaların bitişik su işaretlerini taşır, kopuş sırasında uygulanmış olanlar dahil.

## İstek/yanıt korelasyonu

`request(body)` yeni bir UUIDv7 `rid` atar, çerçeveyi gönderir ve eşleşen `Ack` ile çözülür.
Reddedilme nedenleri: eşleşen `Error` (`protocol`), zaman aşımı (`timeout`), bağlantı kopuşu
(`disconnected`), uygulama kapanışı (`closed`). Bağlantı düştüğünde **tüm** bekleyen istekler
reddedilir; hiçbir istek sessizce kaybolmaz. Bilinmeyen bir `rid` taşıyan `Ack` yok sayılır.

`rid` üretimi RFC 9562 UUIDv7'dir: 48 bit zaman damgası + `rand_a`'da milisaniye içi monoton
sayaç. Aynı milisaniyede üretilen kimlikler bile dizgisel olarak kesin artar; saat geriye
giderse kimlikler yine de artmaya devam eder.

## Tekilleştirme

`createFrameDeduper(capacity)` sınırlı bir LRU'dur ve iki anahtarı bilir: `id` ve
`(conversationId, seq)`. `WsClient` bunu `id` üzerinden kendiliğinden uygular — yeniden bağlanma
sonrası tekrar oynatılan bir çerçeve uygulamaya iki kez ulaşmaz. Sync motoru `(conversationId, seq)` ve `rev` tekilleştirmesini
LRU ile değil, kalıcı su işaretleri ve rev kuralıyla yapar (aşağıda); deduper'ın `(conversationId,
seq)` anahtarı yardımcı olarak kalır.

## Sync motoru: tek yazma yolu

`SyncEngine` istemcinin tek yazanıdır (T11). Her durum değişikliği — WebSocket olayı, HTTP sayfası,
`Ack`, outbox değişikliği — tek bir FIFO kuyruğunda bir görevdir. Görev etkisini bir işlem
(`Transaction`) üzerinde hesaplar ve sonuç **tek** atomik `storage.write` ile yazılır; bellekteki
konuşma aynası yalnız yazım çözüldükten sonra değişir. Ardışık çerçeveler tek yazımda uygulanır
(en çok 256). HTTP çağrıları kuyruğun dışında koşar: yavaş bir sunucu canlı olayları bekletmez.
Bir yazım başarısız olursa o çerçevelerden hiçbiri işlenmiş sayılmaz (hiçbir su işareti onları
iddia etmez) ve uzlaşma tetiklenir.

Uyguladığı kurallar (`docs/protocol.md` "İstemcinin imleçleri", "Olayları uygulama", "Resume",
"Uzlaşma ve jitter"):

- **Bitişik su işaretleri.** Konuşma başına `W` (seq) ve `Wr` (rev); sıra dışı uygulanan değerler
  `seqApplied`/`revApplied` aralıklarında depoda durur, su işareti deliği atlamaz. Yetkili okuma
  (HTTP sayfası, `ReplayComplete`) okuduğu aralığın tamamını uygulanmış sayar; görünürlük sınırı
  (`visibleFromSeq`) altı tarihçedir.
- **Rev kuralı.** Mesajın durumu her kaynaktan (olay, sayfa, `Ack{id, rev}`) yalnız taşıdığı `rev`
  saklanandan küçük değilse uygulanır; tekrar ve sıra bozulması zararsızdır.
  Değişikliği uygulanan mesaj, elde olmasa da saklanır. Tutulmayan bir tarihçe mesajının
  (`seq ≤ H`) geç gelen `MessageAppended`'ı saklanmaz: taşıdığı durum `Wr`'nin kapsadığı bir
  değişiklikten eski olabilir (`Wr` `/sync`'in `lastRev`'iyle başlar); güncel hâli geçmiş sayfasıyla
  gelir. Aynı nedenle böyle bir mesajın gönderim `Ack`'i de (ilk `Ack`'i kaybolmuş, konuşma o arada `/sync`'ten
  ilk kez görülmüş ya da sıfırlanmış) olduğu gibi saklanmaz: `Ack` `rev` taşımaz, arada düzenlenmiş, silinmiş ya da tepki almış
  mesajın ilk hâli kalıcı olurdu. Motor önce o tek mesajı geçmişten okur (`beforeSeq = seq + 1`, `limit 1`), sonra ikisini tek
  yazımda uygular. Okuma başarısızsa eldeki `Ack` ile en çok üç kez okur (1 ve 2 sn arayla; `429`'da `retryAfterMs`'ten önce
  değil); üçü de başarısızsa kayıt outbox'a döner ve mesaj yeniden gönderilir. Bu sürede o konuşmanın sonraki gönderimleri
  bekler (outbox konuşma başına tek kayıt gönderir). Görünürlük sınırının altındaki olay (çıkarılıp yeniden eklenmeden önceki geç bir çerçeve)
  yok sayılır.
- **Delik doldurma.** 1 sn içinde canlı yoldan ya da oynatmadan kapanmayan delik HTTP ile doldurulur
  (`afterSeq` / `sinceRev` sayfaları; aynı anda en çok 4 konuşma); 500'den büyük seq deliğinde son
  sayfa okunur ve tarihçe sınırı atlanır. Oynatması süren konuşma oynatma bitene kadar beklenir.
  `/sync`'in gösterdiği delik beklemeden doldurulur. Hata geri çekilmeyle yeniden denenir; hiçbir
  su işaretini ilerletmeyen bir geçiş zamanlayıcıyla tekrarlanmaz (yeni olay ya da `/sync` yeniden
  dener). `/sync` ya da bir doldurma `429` alırsa (sunucunun yakalama kabulü, `docs/protocol.md`
  "Akış denetimi") ne yeni bir `/sync` ne yeni bir doldurma yanıtın `retryAfterMs`'inden önce
  başlar (doldurma yeri beklerken sınır konan doldurma da yerini bırakıp bekler; sürmekte olan bir
  doldurmanın sonraki sayfaları durmaz); kendi geri çekilmesi daha uzunsa o geçerlidir. Sınır motorun tamamı içindir, çünkü sunucu iki yolu kullanıcı
  başına birlikte sayar.
- **Resume.** `resume()` yerelde en son mesaj almış 50 konuşmanın `W` ve `Wr`'sini verir.
  `ReplayComplete` imleçleri, `Hello`'daki değer hâlâ su işaretinin altındaysa uygulanır. Bu
  bağlantıda çerçeve yazımı başarısız olan ya da sıfırlanan/silinen konuşmanın imleci su işaretini
  yükseltmez, yalnız `lastSeq`/`lastRev`'i yükseltir; aradaki değerler normal delik doldurmayla gelir.
  Aynı kural, bağlantının `ReplayComplete`'inden önce gelen ve konuşmayı adlandıran (ya da `full`)
  bir `ResyncRequired` için de geçerlidir: sunucu o konuşmanın çerçevelerini kuyruktan atmıştır,
  `throughSeq`/`throughRev` uygulanmaz ve istemci kendi su işaretlerinden doldurur. Bağlantı
  kapandıktan sonra sıradan uygulanan bir `ReplayComplete` de su işareti yükseltmez ve yeni
  bağlantının oynatmasını bitirmez: imleçleri, kendisini getiren bağlantının `Hello`'suna aittir.
- **Uzlaşma.** `/sync` soğuk başlangıçta hemen, yeniden bağlanmada `[0, 8 sn]`, `ResyncRequired`'da
  `[0, 1 sn]`, bağlıyken `[9, 11] dk`, kendi üyelik değişikliğinde `[0, 2 sn]` gecikmeyle çağrılır;
  bekleyen çağrılar birleşir, uçuştayken gelen istek bir sonrakine kalır. Yanıtta bilinmeyen
  konuşma `H = W = lastSeq`, `Wr = lastRev` ile eklenir (hiçbir şey tutulmadığı için bir şey iddia
  etmez); istek çıkarken bilinen ama listede olmayan konuşma silinir; `lastSeq`/`lastRev` istek
  anındaki su işaretinin ya da bilinen en yüksek değerin (`lastSeq`/`lastRev`) altındaysa (sunucu
  geri gitmiş; kural 5'ten sıkı) ya da görünürlük sınırı yükselmişse yerel durum atılıp yeniden
  kurulur.
- **Üyelik ipucu (`MembershipChanged`).** Kullanıcının kendisi eklendiyse ya da çıkarıldıysa veya konuşma bilinmiyorsa `/sync`
  istenir; öteki durumlarda yalnız üye listesi eskimiş sayılır. Listeleri boş çerçeve (bir kanal rolü değişti) de böyledir:
  her üyeye gider ve kimseyi adlandırmaz. Rolü değişen kişiye sunucu ayrıca `ConversationUpdated` gönderir; yeni rolünü onun
  istediği `/sync` getirir, öteki üyeler bir şey istemez.
- **Delik doldurma.** Hiçbir su işaretini ilerletmeyen bir geçiş zamanlayıcıyla yinelenmez. Geçiş sürerken yalnız çerçeveler,
  `/sync` ve istemcinin kendi işlemlerinin yanıtları yeni bir geçiş ister; istemcinin kendi okuduğu bir sayfanın yazımı
  istemez (yoksa kapanmayan bir delikte istekler aralıksız yinelenir). `afterSeq` sayfasının `V`'yi bildiren `rangeFrom`'u
  aralık boşken de uygulanır: geçmişsiz yeniden eklenen ve ipuçlarını kaçıran üyenin deliği böyle kapanır.
- **Geri yüklenmiş sunucu (`lineage`, kural 6).** `/sync`'in `lineage` değeri `kv`'de (`yanki.sync.lineage`) saklanandan
  farklıysa aynı sıfırlama isteğin çıktığı anda bilinen her konuşmaya, sayaçlara bakılmadan uygulanır. Satırlar tek yazmada
  değişir, yeni değer ondan **sonra** yazılır: arada bir çökme yalnız sıfırlamayı yineler. Listelenen konuşmaların outbox'ı ve
  işlemleri kalır (yalnız `acked` katmanlar düşer); kaybolmuş bir mesajı adlandıran işlem sunucudan `NOT_FOUND` alır ve `operationFailed` olur. Motor
  `restored` olayını o yazmanın `changed`'inden **önce** yayınlar: istemci bekleyen `MarkRead`'lerini, açık konuşma penceresi
  (`@yanki/hooks`) görülen en yüksek `seq`'i bırakır; ardından `[0, 2 sn]` içinde bir `/sync` daha gider
  (istek yoldayken gelen olaylar için). Açık pencere, konuşma o an açılmış gibi
  yeniden yerleşir (okunmamış varsa ilk okunmamışta); o ana kadar ekranda kalan eski satırlar okuma imlecini ilerletmez.
- **Taslak konuşma.** `/sync`'in henüz bilmediği bir konuşmanın olayı bir taslak (`synced: false`)
  yaratır ve `/sync` ister; taslak imleçlerini `H = 0`'dan sayar, `/sync` onu listeleyince normal
  satıra döner ve delikleri doldurulur.
- **Sahiplik.** Depo başka bir kullanıcıya aitse temizlenir: motor önce `clear()` çağırır, yeni
  sahibi (`kv`'deki kendi anahtarı) ancak sonra yazar. Arada bir çökme eski sahibi kayıtlı bırakır ve
  bir sonraki açılış temizliği yineler; yeni sahibin kaydı hiçbir an eski kullanıcının satırlarının
  üstünde durmaz. Bu, işletim sistemi çökmesinde de geçerlidir: depolama sözleşmesinin
  dayanıklılığı `kv` dahil önek-kapalıdır (aşağıda), yani temizliği kaybeden bir çökme ondan sonra
  çözülen sahip kaydını da kaybeder. `clear()` `kv` alanına dokunmadığı için oturum ve cihaz kimliği
  silinmez. `createChatClient`'ın `userId`'si (oturumun `userId`'si; `SyncEngine.open`'ın
  parametresi gibi) zorunludur: kontrol `start()`'ta, depodan aynaya ya da outbox'a bir şey
  yüklenmeden önce yapılır; her `Welcome`'daki kontrol yedek olarak kalır. Outbox bu kontrol
  bitmeden gönderim yapmaz.

### M3 kuralları (tek yazma yolunda)

Tek yazma yolu ve `rev` kuralı biçim değiştirmedi; M3'ün her olayı ve ipucu aynı kuyruktan, aynı tek yazımla uygulanır
(`docs/protocol.md` "Mesaj nesnesinin M3 alanları" … "İşlem kuyruğu (T14)"):

- **`rev` durumu** `thread` dışındaki bütün alanlardır; iki durumun karşılaştırması M3 alanlarını da kapsar
  (`sync/rules.ts` `sameMessage`). `thread` mesaj deposuna yazılmaz.
- **Thread tabanı** (T1). Her kaynaktan gelen özet, `rev` kuralı durumu yok saysa bile, `StoredMessageLocal.threadBase`'e
  "büyük `lastReplySeq` kazanır" kuralıyla katılır; özet taşımayan çerçeve tabanı silmez. Canlı yoldan (`path`'siz) ilk kez
  `rev = 0` ile ya da kendi gönderiminin ack'inden gelen kökün tabanı yoksa `{0, 0}` olur. Gösterilen özet görünümde türetilir
  (`store/views.ts` `derivedThread`): `b = max(taban.lastReplySeq, seq(kök))`; `b ≥ H` ise `b < seq ≤ W` olan tutulan
  yanıtlar eklenir, değilse yalnız taban gösterilir ve `MessageView.threadStale` işaretlenir.
- **"Benim tepkim"** (T3). Bilgiler `StoredMessageLocal.myReactions`'tadır, emoji başına en yüksek `rev` kazanır. Kaynaklar:
  saklanan durumun özeti (görünümde okunur; ileride susacak bir özet geldiğinde eski bilgisi saklanır), `OwnReactionsUpdated`
  ve sayfaların `myReactions` zarfı (tam küme: listelenenler "var", geri kalan her emoji için tek bir `*` bilgisi "yok") ve
  kendi tepki işleminin ack'i. Hiçbiri bir şey söylemediyse durum `unknown`'dur.
- **Mention ve sayaçlar** (T4). Taban `(B, Bs)` `StoredConversation.mentionBase`'tedir: `/sync` satırı `(mentionCount,
lastSeq)`, okuma imleci `max(Bs, W)`'ye ulaşınca (`MarkRead` ack'i, `ReadUpdated`) ve kendi kök gönderimi (`Ack` ya da
  öteki cihazdan gelen kendi kökü) `(0, r)`. İkinci bileşen eşitse sıfırlama noktası kazanır (P20 (bd)): sıfırlamadan önce
  okunmuş bir `/sync` eski sayıyı geri getirmez ve son `/sync`'in `lastSeq`'ine kadar okuyan kullanıcının rozeti hemen söner.
  Tutulan bir yanıt, M3 alanlarını okumayan bir düğümden `parentId`'siz gelse de yanıttır (`parentId` değişmez): kök sayılıp
  imleci ilerletmez. İlk kez `rev = 0` ile saklanan, kullanıcıyı anan ve
  başkasının gönderdiği mesajın `seq`'i `mentionSeqs`'e girer; herkese seslenme `everyoneSeq`'i yükseltir. Okunmamış sayısı
  `L = max(W, Bs)` ile hesaplanır; tutulan yanıtların ve kendi mesajlarının kümesi motorun belleğindedir (açılışta okuma
  imlecinin üstünden bir kez okunur) ve yalnız kesintisiz pencerede (`H < seq ≤ W`) olanlar sayılır (P20 (bf)): kopuk aralık
  ve thread sayfası sayıyı değiştirmez, pencereye katılan aralık o andan sayılır.
- **Ack durum kaynağı değildir** (T2): düzenleme ve tepki ack'i işlemi `acked` yapar ve ack `rev`'ini saklar; saklanan
  `rev` ona ulaşınca işlem aynı yazımda kuyruktan çıkar. Silmenin ack'i durum kaynağıdır, yalnız saklanan `rev` kesin
  küçükken; `deletedByModerator` ve `deletedAt` tahmindir. Konuşma silinince ya da sıfırlanınca onun `acked` işlemleri de
  aynı yazımda düşer (sunucu değişikliği tutar; katmanı bitirecek durum bir daha okunmayabilir).
- **İpuçları.** `ConversationUpdated` `[0, 2 sn]`, `TeamUpdated` `[0, 10 sn]` (P5) gecikmeyle, birleştirilerek yeniden okuma
  ister; her başarılı `/sync`'ten sonra ve `/sync` satırında bilinmeyen bir takım görülünce `GET /api/v1/teams` okunur
  (yalnız etkin düzey 3 iken). Tanınmayan çerçeve (boş ya da bilinmeyen gövde) motorda ve WebSocket istemcisinde sessizce
  yok sayılır.
- **Thread sayfası** (`loadThread`) mesajları `rev` kuralıyla saklar, hiçbir su işaretini oynatmaz.
- **Kopuk aralıklar ve Etkinlik**: aşağıda, "M3 dikişleri"nde.

## İşlem kuyruğu (outbox)

`Outbox` kalıcı işlem kuyruğudur (`docs/protocol.md` "Outbox kuralları", "İşlem kuyruğu (T14)"): gönderim, düzenleme,
silme, tepki ekleme ve kaldırma. M3'te:

- Gönderimler konuşma başına sıralıdır. Aynı mesaja bağlı işlemler (`StoredOperation`) sırayla, birinin ack'i ya da kalıcı
  hatası beklenerek gider; ayrı mesajların işlemleri ve gönderimler birbirini bekletmez.
- Kayıt soket'e ilk yazılmadan **önce** kalıcı bir yazımla `transmitted` işaretlenir. İletilmemiş bir gönderimde düzenleme
  kaydı yeniden yazar, silme kaydı kaldırır; iletilmişse ayrı bir işlem olur ve ack'teki kimliği bekler (`clientMsgId` ile
  anılır, ack ya da kendi olayı onu mesaj kimliğine çevirir).
- M3 istekleri (düzenleme, tepki, yanıt ya da mention taşıyan gönderim) etkin düzey 3'ün altındayken bekler; bekleyen bir
  M3 gönderimi konuşmanın sonraki gönderimlerini de bekletir. Silme M2 isteğidir.
- Tanınmayan hata kodu o istek için kalıcıdır; telde ad olarak geldiği ve istemci onu çözemediği için `UNSPECIFIED` (0)
  olarak okunan kod da tanınmayandır. Kalıcı hatada gönderim kaydı `failed` kalır ve ona bağlı işlemler aynı yazımda düşer
  (ayrıca bildirilmez). Kalıcı hataya düşen düzenleme, silme ve tepki işlemi hatayı kaydeden yazımda kuyruktan çıkar (T14
  kural 5, P20 (be)): katmanı kalkar, mesaj sunucudaki hâliyle görünür (`failed` değildir), `operationFailed` bir kez
  bildirir; saklanan işlemin `failed` durumu artık yazılmaz (eski bir depoda kalanı motor depoyu açarken siler). Kayıp denetiminin `failedOperations` sayısı başarısız
  gönderimlerdir.
- `hasPendingOperations()` gönderimleri (bekleyen ya da `failed`; başarısız gönderim kullanıcının yeniden denemesini ya da
  atmasını bekler) ve bekleyen işlemleri sayar; ack almış (`acked`, yalnız katmanı bekleyen) işlem sayılmaz. Ack'i gelen
  işlemin mesajı yerelde tutulmuyorsa işlem hemen kuyruktan çıkar (katmanın gösterileceği yer yoktur;
  sonra okunan durum ack'ten eski olamaz).
- Gönderimin mesajı ack'ten önce bir sayfa ya da doldurmayla saklandıysa, o `clientMsgId` ile anılan bekleyen ve sonradan
  sıraya giren işlemler hemen mesaj kimliğiyle anılır (kural 3); böylece kimlikle sıraya giren sonraki bir işlemin önüne
  geçilmez.
- Ack almış bir gönderimin `clientMsgId`'si ile anılan ve son 500 mesajda bulunamayan mesaja işlem reddedilmez:
  `operationFailed` `ERROR_CODE_NOT_FOUND` ile bildirir.
- Bekleyen katman `MessageView`'dadır: `displayBody`, `displayMentions`, `displayReactions`, `pending`, `failed`.
  `MessageView.myReactions` katmansız "benim tepkim"dir.

M2'den kalan kurallar:

- `send(c, body, metadata?)` önce yerel doğrulama yapar (`Welcome.limits` ya da varsayılanlar:
  boş gövde, gövde uzunluğu, metadata JSON nesnesi ve bayt sınırı; aşım `YankiSendError`), sonra
  kaydı `clientMsgId` (UUIDv7) ile kalıcı yazar ve onu döndürür.
- Konuşma başına aynı anda **tek** gönderim uçar; sıradaki, öncekinin `Ack`'ini ya da kalıcı
  hatasını bekler. Geçici hatalar (`RATE_LIMITED` en erken `retryAfterMs` sonra, `UNAVAILABLE`,
  `INTERNAL`, zaman aşımı: 1 sn → ×2 → 30 sn) aynı `clientMsgId` ile yinelenir; kopuşta uçan
  gönderim yeni bağlantıda yeniden gider.
- Bağlantısı gittiği için reddedilen bir istekten sonra kuyruk o bağlantıda (`Welcome`'da) bir şey denemez, `state` ne derse
  desin; bir sonraki `Welcome` hemen, beklemeden sürdürür. Aynı kayıt arada bir zamanlayıcı ya da yeni bir bağlantı olmadan iki
  kez gönderilmez (yoksa kapanan sokette söz işleri döngüye girer ve sayfa donar).
- Gövde (ve `metadata`) `send` ve `edit`'te, doğrulamadan ve saklamadan önce iyi biçimli yapılır (`text/wellFormed.ts`: her
  eşsiz vekil U+FFFD olur, uzunluk değişmez); ekrandaki, depodaki ve sunucudaki metin aynıdır. Eski sürümün sakladığı gönderim
  kuyruk yüklenirken, saklanmış düzenleme gönderilirken aynı biçimde düzelir.
- Kayıt yalnız `Ack`'in sonucunu (ya da aynı `clientMsgId`'li kendi olayını) uygulayan yazımla
  silinir. Kalıcı hata (`CONFLICT`, `LIMIT_EXCEEDED`, `INVALID_FRAME`, `NOT_FOUND`, `FORBIDDEN`)
  kaydı `failed` yapar ve saklar; sıradaki gönderim devam eder. `retrySend`/`discardSend` kullanıcı
  içindir. Çökmeden sonra kuyruk depodan sürer.
- **Kullanıcının artık üyesi olmadığı konuşmanın** (ayrıldı, çıkarıldı) gönderimleri konuşmayla birlikte kuyruktan düşer:
  `failed` olanlar da bekleyenler de, onlara `clientMsgId` ile bağlı işlemlerle aynı yazımda (sunucu onları kalıcı olarak
  reddeder, hiçbir ekran da artık göstermez). Kararı `MembershipChanged` değil art arda iki `/sync` yanıtı verir
  (`docs/protocol.md` "Outbox kuralları (T11)", istisna): konuşması yanıtta listelenmeyen ve yerelde de bulunmayan kayıt aday
  olur (yalnız bellekte; çökmeden sonra yeniden başlar) ve motor her yeni aday için bir kez, `[0, 2 sn]` içinde bir `/sync`
  daha ister. O yanıt da listelemezse kayıt düşer; listelerse adaylık biter; o sırada bir ipucu daha yeni bir `/sync`
  istemişse karar onundur. Böylece yeniden eklenen kişinin gönderimleri, ipucu birinci yanıttan sonra gelse de kalır. Kalan tek
  aralık: kişi ikinci isteğin sunucuda okunmasından sonra eklenmiş ve ipucu o yanıt uygulandıktan sonra gelmişse gönderimleri
  düşmüştür (iki okumada da üye değildi). Eski bir sürümün bıraktığı kayıtlar da ilk iki `/sync`'te temizlenir.
  Sıfırlanan ama listelenen konuşma (kural 5 ve 6, yükselen görünürlük sınırı) kuyruğuna dokunmaz; geri yüklemeden sonra artık
  var olmayan bir konuşmanınkiler düşer. Düşen kayıt `failedOperations`'ta sayılmaz ve kişiye bildirilmez:
  `audit_completed`'in alanlarında ona yer yoktur, sayısı yalnız istemcinin log satırındadır.

## Store ve API modülü

`ChatStore` abone olunabilir düz bir anlık görüntüdür (`getState()`, `subscribe()`): bağlantı
durumu, konuşma görünümleri (okunmamış sayısı, `mentionCount` ve `everyoneMention` istemci formülleriyle; bekleyen gönderimler,
`messagesVersion`, kanal alanları, takım sahibine göre `effectiveRole`, kopuk aralıklar), takım ağacı (`teams`: Genel önce,
sonra katlanmış başlık), etkin özellik düzeyi ve sınırlar, `activityVersion`, typing (5 sn ömür, kullanıcının mesajı gelince
kalkar) ve presence (istemcinin kendi bağlantısı açık değilken presence bilinmez sayılır ve boştur; yeniden bağlanınca
gönderilen aboneliğin ilk `PresenceUpdate`'i onu yeniden doldurur). Konuşma listesi en yeni mesaja göre sıralanır; mesajı
olmayan bir konuşma, cihaz onu kendi ilk `/sync`'inden sonra öğrendiyse (burada ya da başka cihazda oluşturuldu, kullanıcı
ona eklendi) öğrenildiği yerel zamanla (`ConversationView.learnedAt`, ilk mesajına kadar) sıralanır; ilk `/sync`'te zaten
olan mesajsızlar eskisi gibi en sondadır (`docs/m3-plan.md` P20 (gy) 4). Bu zaman `Storage.kv`'de
tutulur (`yanki.store.learned`; konuşma gidince ya da ilk mesajı gelince bir sonraki yazımda kayıttan çıkar), tele gitmez.
Kayıt depo açıldıktan sonra ve yalnız mesajsız bir konuşma yüklendiyse okunur (soğuk açılışın ilk okumalarıyla yarışan bu
IndexedDB okuması ölçümde ~40 ms tutuyordu). Konuşma tutarak açılan depo ilk `/sync`'ini yapmış sayılır; boş açılan depo
(yeni ya da başka kullanıcı için temizlenmiş) kaydı okumaz, bir sonraki `/sync`'i ilk sayılır. Mesajlar store'da tutulmaz; `messagesVersion` artınca (mesaj, yerel bilgi ya da kuyruk değişince)
`messageViews()`, `threadViews()`, `timelineViews()` ile okunur. Zustand bağlaması web uygulamasındadır.

`createChatApi` sohbet HTTP uçlarını `HttpFetch` dikişi üzerinden çağırır (`sync`, `history`,
`changes`, `members`, DM/grup oluşturma, üye ekleme/çıkarma); `int64` alanlar `bigint` olur,
mesajlar `ChatMessage` şemasıyla ayrıştırılır, hata gövdeleri `YankiApiError`'a (`code`,
`status`, `retryAfterMs`, `transient`) dönüşür. Hata metinleri kimlik taşımaz.

`createChatClient` bunları bağlar ve bağlantıya bağlı durumu her yeniden bağlanmada kurar: odak
kümesi (`focus`), presence aboneliği, `MarkRead` (konuşma başına saniyede en çok bir), `Typing`
(3 sn'de bir, yalnız odak `Ack`'inden sonra). Geçici olarak başarısız olan (`RATE_LIMITED`, `UNAVAILABLE`, `INTERNAL`
ya da yanıt zaman aşımı) bir `Focus` ya da `PresenceSubscribe`, arada daha yeni bir istek yapılmadıysa o anki kümeyle bir kez
daha gönderilir: ret `retryAfterMs` taşıyorsa o kadar sonra, taşımıyorsa 1 sn'den başlayıp art arda her hatada ikiye katlanan
(en çok 30 sn) bir beklemeden sonra.

## Platform bağlama

`@yanki/core` hiçbir platform API'sine dokunmaz. Bir hostu bağlamak üç şey ister:

| Dikiş | Web | Tauri | React Native |
| --- | --- | --- | --- |
| `WebSocketFactory` | global `WebSocket` (varsayılan) | webview'ın `WebSocket`'i (varsayılan) | RN `WebSocket` (varsayılan) |
| `TimerHost` | varsayılan | varsayılan | varsayılan |
| `Storage` | IndexedDB | SQLite eklentisi | op-sqlite / expo-sqlite |

`platform/Platform.ts` bunları tek bir arayüzde toplar (`info`, `deviceId`, `storage`, `timers`,
`logger`, `createWebSocket`, isteğe bağlı `network` ve `notifications`).

### Depolama sözleşmesi (v3)

`storage/Storage.ts` kalıcılık sözleşmesidir (M2'de kesinleşti, T11; M3'te sürüm 2, T14; M4'te sürüm 3, `docs/m4-plan.md`
T12: mesajın ve bekleyen gönderimin `attachments`'ı, `/sync` satırının `joinedAt`'i). Tek yazan sync motorudur ve
her durum değişikliği **tek** `write(batch)` çağrısıyla gelir: olayları uygula, su işaretlerini ve
delikleri güncelle, outbox kaydını sil — hepsi ya kalıcıdır ya hiçbiri. Bağdaştırıcı kural bilmez
(rev kuralı, su işareti kuralı motordadır); yalnız şunları garanti eder:

- `write` atomiktir; reddedilen yazım hiçbir şeyi değiştirmemiştir. Partideki işlemler şu sırayla
  uygulanır: `deleteConversations` (mesajlarıyla birlikte), `deleteMessageSpans`, `putConversations`, `putMessages`,
  `deleteMessageLocals`, `putMessageLocals`, `deleteOutbox`, `putOutbox`, `deleteOperations`, `putOperations`,
  `deleteActivity`, `putActivity`, sonra Etkinlik sınırı.
- **v2 yükseltmesi** (`docs/protocol.md` "Depolama sürümü v2"): saklanan mesajlar, `StoredMessageLocal` kayıtları ve
  delikler silinir, su işaretleri ilk yükleme gibi sıfırlanır; işlem kuyruğu, `kv` ve konuşma satırları kalır. Tek atomik
  işlemdir.
- **v3 yükseltmesi** (`docs/protocol.md` "Depolama sürümü v3"): v2'nin kuralı aynen işler (mesajlar, `StoredMessageLocal`
  kayıtları, delikler ve kopuk aralıklar silinir, imleçler sıfırlanır; işlem kuyruğu, Etkinlik, `kv` ve konuşma satırları
  kalır). Eski depo adım adım yükselir (v1 → v2 → v3). IndexedDB'de tek `versionchange` işlemidir.
- **Daha yeni depo**: bağdaştırıcı kendisinden yeni şemayla yazılmış depoyu açmaz, `StorageNewerError` ile reddeder (hiçbir
  şeye dokunmadan; `pendingSends`, yeni deponun kuyruğundaki gönderim sayısıdır, satırları okunmadan sayılır). Ne yapılacağı
  aşağıda, "Dosyalar (M4)"dedir.
- `(conversationId, seq)` tekildir; aynı yere başka kimlikli mesaj koyan parti bütünüyle reddedilir.
- `write` ve `clear` çağrı sırasıyla etkili olur (araya `await` girmese de); çözülmüş bir yazımı
  sonraki okuma görür. Bunlarla aynı anda uçuşta olan bir `kv` çağrısı (çağıran birini beklemeden
  ötekini yapmışsa) arasında sıra tanımlı değildir; sıra isteyen bekler.
- **Dayanıklılık.** Çözülmüş bir parti sekme ya da tarayıcı/uygulama süreci çökmesine karşı
  kalıcıdır. İşletim sistemi çökmesi ya da elektrik kesintisinden sonra en son partiler eksik
  olabilir, her biri bütün olarak (bağdaştırıcı her partide diske boşaltmak zorunda değildir;
  IndexedDB bağdaştırıcısı tarayıcının varsayılanını kullanır). İmleçler satırlarıyla aynı partide
  gittiği için bu kayıp yalnız motorun yeniden çekmesine yol açar; sunucudan geri gelemeyen tek şey
  son anlarda yazılıp henüz gönderilmemiş bir outbox kaydıdır. Dayanıklılık bütün depoda, `kv`
  dahil, önek-kapalıdır: bir çökmenin kaybettiği, çözülmüş çağrıların (`write`, `clear`, `kv.set`,
  `kv.delete`) bir sonekidir; çözülmüş bir çağrı kalıcıysa ondan önce çözülen her çağrı da
  kalıcıdır. Sahiplik kuralı buna dayanır. Bu yüzden bağdaştırıcı `kv`'yi satırlarla aynı kalıcı
  depoda (tek veritabanı, tek günlük) tutar ya da aynı güvenceyi başka yoldan verir; IndexedDB
  bağdaştırıcısında `kv` aynı veritabanının bir tablosudur. Gerçek bir tarayıcı motorunda neyin
  koşulduğu ve neyi gösterdiği aşağıda, "Gerçek motor ve gerçek sunucu"dadır: tarayıcı süreci
  çökmesine karşı gösterildi, işletim sistemi çökmesine karşı gösterilmedi.
- `clear()` konuşmaları, mesajları ve outbox'ı tek adımda siler; `kv` alanına dokunmaz (oturum ve
  cihaz kimliği oradadır; her yazan kendi anahtarlarının sahibidir).
- Bir depoyu tek motor kullanır; aynı veritabanına iki motor (iki sekme) sözleşmenin dışındadır.
  Web uygulaması M3'e kadar ikinci sekmenin depoyu açmasını engeller.
- Değerler kopyalanarak girer ve çıkar; `bigint` değerler `int64` aralığının tamamında tam döner,
  olmayan isteğe bağlı alanlar olmayan kalır.

Okumalar: `getConversation`, `listConversations`, `getMessages(ids)`, `listMessages(c, {afterSeq |
beforeSeq, limit, roots?})` (sonuç her zaman `seq` artan), `listThread`, `getMessageLocals`, `listOutbox()` ve
`listOperations()` (`order` artan), `listActivity` (yeniden eskiye). `kv` alanı
(oturum, cihaz kimliği) partinin dışındadır; her çağrısı kendi başına atomiktir.

Konuşma satırı sunucunun görünümünü (`lastSeq`, `lastRev`, `lastReadSeq`, `visibleFromSeq`,
`membersRev`) ve istemcinin imleçlerini taşır: `historyFrontier` (H), `seqWatermark` (W),
`revWatermark` (Wr) ve su işaretinin üstünde uygulanmış değerler (`seqApplied`, `revApplied`:
sıralı, ayrık aralıklar; delikler aralarındaki boşluklardır). `synced: false` bir taslaktır:
`/sync` onu henüz listelememişken bir olay gelmiştir; imleçleri bir sonraki `/sync`'e kadar bir şey
iddia etmez.

Uygunluk paketi `@yanki/core/storage-conformance`'tır (`runStorageConformance({ describe, it },
ad, { create, reopen?, dispose? })`); çerçeveden bağımsızdır, her bağdaştırıcı kendi testinde
koşar. `MemoryStorage` başvuru uygulamasıdır; IndexedDB bağdaştırıcısı `@yanki/storage-idb`'dedir.

## Test rehberi

`@yanki/test-utils` bu iş paketiyle birlikte gelir ve `@yanki/core`'a **bağımlı değildir** (aksi
halde Turborepo görev grafiğinde döngü oluşurdu); `WebSocketLike`/`TimerHost` yapısal olarak
aynalanır ve `packages/core/test/contracts.test.ts` iki tanımı derleme zamanında birbirine sabitler.

| Araç | Ne için |
| --- | --- |
| `createFakeClock()` | Sanal `TimerHost`. Vitest'in global sahte zamanlayıcıları yerine bu kullanılır: gerçek soket G/Ç'si çalışmaya devam ederken saatler süren geri çekilme mikrosaniyede geçer. |
| `startMemoryServer()` | Süreç içi taşıma + betiklenebilir protokol. Varsayılan tercih: port yok, G/Ç yok, tam belirlenimci. |
| `startMockServer()` | Aynı protokol, gerçek `ws` soketleri ve gerçek port (varsayılan yol `/ws`). Gerçek `WebSocket`/kapanış kodlarını doğrulayan bir avuç test için. |
| `loadWsFixtures()` / `replayFixture()` | `api/fixtures/ws/*.json` altın akış koşucusu. |
| `startFakeChatServer()` | Durum tutan sahte sohbet sunucusu: başvuru sunucusu (seq, rev, üyelik, oynatma, HTTP) süreç içi soketlerin ve bir `fetch`'in arkasında. Canlı yolda kayıp, tekrar (yarısı yeni olay kimliğiyle) ve sıra bozulması, ani kopma ve HTTP 503 enjekte eder; bir bağlantının içindeki yanıtlar ve oynatma hiç bozulmaz (TCP). `actor(userId)` başka bir kullanıcıyı, `truth(userId)` sunucunun o kullanıcı için tuttuğunu verir. |
| `welcomeFrame`, `pongFrame`, `ackFrame`, `errorFrame`, `reconnectFrame`, `resyncRequiredFrame` | Çerçeve fabrikaları (proto3 JSON). |

Sahte sunucu düğmeleri: `autoWelcome`, `autoPong`, `autoAck`, `authenticate`, `protoVersion`,
`heartbeatIntervalMs`, `welcome`, `echoHelloRid`; çalışma zamanında `expectFrame(matcher)`,
`send(frame)`, `dropConnection()`, `sendReconnect(delayMs)`, `simulateSilence()`,
`onRequest(matcher, responder)`.

Sahte sunucu hata yollarında gerçek sunucuyla aynı davranır: ayrıştırılamayan JSON ve binary
çerçeve → `Error{INVALID_FRAME}` + 1003; `Hello`'dan önce bilinmeyen/boş gövde (her `Hello` dışı
çerçeve gibi) → `Error{HELLO_REQUIRED}` + 1008; `Welcome`'dan sonra bilinmeyen/boş gövde →
çerçevenin `rid`'iyle `Error{INVALID_FRAME}`, bağlantı **açık kalır**. Drain reddi betikle
oynatılır: `autoWelcome: false` + `onRequest('hello', (_f, c) => { c.sendReconnect(0); c.close(1013); })`.

```ts
const clock = createFakeClock();
const server = startMemoryServer();
const client = createWsClient({ /* … */ webSocketFactory: server.webSocketFactory, timers: clock });

client.connect();
await flush();
server.dropConnection();
await clock.advanceAsync(1_000); // geri çekilme penceresi sanal olarak geçer
```

### Altın fixture'lar

`api/fixtures/ws/*.json` biçimi `docs/protocol.md`'de tanımlıdır. İstemci koşucusu `s2c`
çerçevelerini oynatır, `c2s` çerçevelerini **yapısal** olarak doğrular:

- `"…"` (veya `"..."`) → alan var olmalı, değeri önemsiz.
- Nesneler **alt küme** olarak eşleşir: fixture'ın yazdığı her alan tutmalıdır, istemcinin
  gönderdiği fazladan alanlar yok sayılır. Bu, protokolün "bilinmeyen alanlar yok sayılır"
  kuralının aynasıdır ve fixture'ları isteğe bağlı yeni alanlara karşı kırılgan olmaktan çıkarır.
- `int64` alanlar dizgi olarak yazılır; sayı/dizgi farkı normalize edilerek karşılaştırılır.
- Kabul edilen uzantı: bir `s2c` girdisi `json` yerine `{"close": {"code": 1001}}` taşıyarak
  bağlantıyı kapatabilir — yeniden bağlanma akışları böyle ifade edilir.

M2 akışları (`api/fixtures/chat`) `packages/core/test/chat-flows.test.ts`'te gerçek sohbet
istemcisiyle, akışın `clientActor`'ı olarak koşar (`flow-client-runner.ts`): `s2c` çerçeveleri
pasif bir sunucudan oynatılır; `c2s` çerçeveleri istemcinin uygulama API'siyle (`sendMessage`
outbox'tan) üretilir, uyumlu bir uygulama eyleminin üretemediği çerçeve (sınırı aşan gövde, yeniden
kullanılan `clientMsgId`, `rid`'siz çerçeve) protokol katmanından gönderilir ve kanonik proto3
JSON'da alt küme olarak karşılaştırılır (`rid`, `ping.ts`, `clientMsgId` bağlanır). `http`
adımlarında istek API modülünden çıkar, doğrulanır ve fixture'ın (eksik alanları tamamlanmış)
yanıtını motor uygular. İstemcinin önceki durumu ilk `Hello`'daki `since`/`sinceRev`'den kurulur.
Bazı akışlar sonunda istemcinin ulaştığı durumu da sabitler (su işaretleri, outbox).

Özellik testi (`convergence.property.test.ts`, fast-check): istemci, sahte sunucuya karşı canlı yol
kaybı/tekrarı/sıra bozulması, kopmalar, HTTP hataları ve aynı depoda süreç çökmeleri altında
sürülür. Her adımdan sonra hiçbir su işareti tutulmayan bir `seq`'i ya da uygulanmamış bir `rev`'i
iddia etmez; hatalar durduktan 30 sn sonra görünen her delik doldurulmuştur; durulunca depo sunucuya
eşittir ve her kendi mesaj sunucuda tam bir kez, gönderim sırasıyla vardır. `YANKI_PROPERTY_RUNS`
koşu sayısını değiştirir (varsayılan 100). Aynı özellik `@yanki/storage-idb`'de IndexedDB
bağdaştırıcısıyla da koşar (fake-indexeddb; her süreç aynı veritabanında kendi `IdbStorage`'ını
açar; `@yanki/core/testing/convergence`). Koşum sanal saati depolama çağrıları bitmeden
ilerletmez: eşzamansız bir depo yazımı bitirmeden saat saniyelerce atlasaydı gerçekte olmayan bir
yarış sınanırdı.

Klasör bulunamazsa ya da boşsa `packages/core/test/fixtures.test.ts` **başarısız olur**; boş geçiş
yoktur. `api/fixtures/**` turbo `test` görevinin girdisidir, yani bir fixture değişince önbellekteki
test sonucu geçersiz olur. Mekanizmanın kendisi
`packages/core/test/fixture-replayer.test.ts` içinde kendi ürettiği fixture'larla test edilir.

### Gerçek motor ve gerçek sunucu (`m2-e2e`)

Yukarıdakilerin hepsi süreç içidir. İkisi normal test koşusunun dışında, açık komutlarla gerçek
parçalara karşı koşar; CI'da `e2e smoke (windows)` işi ikisini de koşar (zaman iddiası yoktur).

**IndexedDB, kurulu tarayıcıda** (`pnpm --filter @yanki/storage-idb test:browser [--browser
edge|chrome|<exe>]`). Hiçbir şey indirilmez: sayfa (`packages/storage-idb/browser/page.ts`) esbuild
ile paketlenir, `127.0.0.1`'den sunulur ve kurulu Edge ya da Chrome'da başsız, atılacak bir profille
açılır. İki bölüm:

- Uygunluk paketinin tamamı (13 test) tarayıcının kendi IndexedDB'sinde, Dexie üzerinden.
- Çökme: sayfa `write(k)` (mesaj `k` ve su işareti `k` tek partide), sonra `kv.set(k)` sırasını
  bekleyerek yazar ve her onuncu çözülmüş çağrıyı bildirir; sürücü 300 bildirildikten sonra tarayıcının
  bütün süreç ağacını öldürür (Windows'ta `taskkill /F /T`, yani `TerminateProcess`), aynı profille
  yeni bir tarayıcı açar ve kalanı okur. Ölçüt: kalan, çağrı sırasının bir önekidir (mesajlar `1…M`
  bitişik, su işareti `M`, `kv` `M` ya da `M−1`) ve bildirilen her çözülmüş çağrıyı kapsar. Üç tur.
  `--tamper` denetimden önce bir satırı bağdaştırıcının arkasından siler: denetim kalmalıdır (kaldı).

2026-11-29, geliştirme makinesi: Microsoft Edge 158.0.4370.45 (Chromium 158.0.8127.89) ve Google
Chrome 158.0.8127.37'de uygunluk 13/13 geçti; çökme turlarında 300 bildirilmişken 410–464 yazım kaldı,
her turda önek ve kapsama tuttu. Bu şunu gösterir: Chromium'un IndexedDB'sinde çözülmüş bir parti
tarayıcı süreci çökmesinden sağ çıkar ve kayıp, `kv` dahil, bir sonektir (bu koşuda hiç kayıp
olmadı: süreç ölünce işletim sisteminin önbelleğindeki yazımlar kalır). Göstermediği: işletim sistemi
çökmesi ya da elektrik kesintisi (motor her partide diske boşaltmaz; o durumda son partilerin
kaybolabileceğini sözleşme zaten söyler ve bu koşu onu sınamaz), Firefox ve WebKit (Tauri'nin
Windows dışı webview'ları), iki sekmenin aynı veritabanı.

**Gerçek sunucuya karşı: `chat-probe`** (`clients/tools/chat-probe`). Gerçek `createChatClient`'ı,
yalnız genel seçenekleriyle ve bellek içi depoyla, `yanki-cluster up` ile kaldırılmış gerçek düğümlere
karşı sürer (`docs/load-tools.md` "Yerel küme"). İki seam probun politikasıdır: `random`'ın ilk değeri
ilk ucu seçer (istemci onu düzgün rastgele seçer; böylece her kullanıcı bilinen bir düğümde başlar,
`Welcome.nodeId` ile denetlenir) ve `fetch` her HTTP çağrısını o anki bağlantının düğümüne yollar (yerel
kümede düğümlerin önünde yük dengeleyici yoktur). Akış: iki tohumlanmış kullanıcı farklı düğümlerde,
aralarındaki DM ve yeni bir grup; her kullanıcı her konuşmaya N mesaj gönderir; ortasında birinci
kullanıcının düğümü öldürülür (`yanki-cluster kill`), istemci listesindeki sonraki uca yeniden bağlanır;
düğüm yeniden başlatılır (`start`), birkaç tur daha gönderilir. Düğüm çıktığı anda birinci kullanıcının
outbox derinliği ve o andan yeniden başlatmaya kadar gönderilen turlar rapora yazılır (`kill.outboxAtKillExit`,
`kill.roundsAfterKillExit`); ikisi de 0 ise öldürme gönderimler bittikten sonra düşmüştür ve koşu geçersizdir. Sonra, istemciler kendiliğinden
(uzlaştırma çağrılmadan) durulunca, her kullanıcı ve konuşma için: deposundaki `(seq, id)` başlangıç
`lastSeq`'inin üstünde sunucunun geçmişine eşit (eksik, fazla, kimlik uyuşmazlığı yok), su işareti
sunucunun son `seq`'inde ve açık delik yok, outbox boş, her gönderim sunucuda tam bir kez ve gönderim
sırasıyla, istemcide tam bir kez çözülmüş; sunucuda probun göndermediği mesaj yok. Tek JSON raporu
(`yanki-chat-probe/1`; sır, ad, adres, yol yok) ve tek çıkış kodu (0 geçti, 1 bir denetim kaldı, 3
geçersiz koşu, 4 hata). `--fault drop-peer-message` istemcinin deposunu bilerek bozar (bir alınan
mesaj sessizce düşer): koşu kalmalıdır (kaldı: `a/group: 1 message(s) missing`).

```powershell
cd server; dotnet build Yanki.slnx -m:1 -p:NodeReuse=false; cd ..
cd clients; pnpm install; pnpm --filter @yanki/chat-probe build; cd ..
./clients/tools/chat-probe/run-cluster.ps1 -Report probe.json     # up, probe, down
```

`run-cluster.ps1` koşuya özel bir sır üretir (yalnız süreç ortamında), küçük bir planla 20 kullanıcı
tohumlar, üç düğüm kaldırır, probu koşar ve kümeyi her durumda kaldırır. Sunucunun kullanıcı başına
gönderim bütçesi burada etkilidir: varsayılan 40 + 10 tur 25 ms arayla gönderildiğinde outbox birkaç
saniyede, 200 tur 5 ms arayla gönderildiğinde ~40 sn'de boşalır (`RATE_LIMITED` + `retryAfterMs`,
outbox bekler); rapor kullanıcı başına `rateLimited` sayısını ve `convergencePhasesMs`'i yazar (varsayılan koşuda 67 ve 130 `RATE_LIMITED`).

## Komutlar

`clients/` dizininden:

```bash
pnpm install
pnpm gen         # api/proto -> @yanki/protocol/src/gen
pnpm typecheck   # tsc: her paket + core için DOM/Node'suz ikinci geçiş
pnpm lint        # ESLint 9 flat config, typescript-eslint strictTypeChecked
pnpm test        # Vitest (turbo ile paket başına)
pnpm test:watch  # kök vitest projects kurulumu
pnpm format      # Prettier (tek tırnak, 100 sütun, sondaki virgüller)
pnpm format:check
pnpm size        # esbuild --bundle --minify boyut ölçümü
pnpm --filter @yanki/protocol run lint:proto      # buf lint api/proto
pnpm --filter @yanki/protocol run breaking:proto  # buf breaking, main dalına karşı
```

`pnpm gen` yalnızca istemci sözleşmesini (`api/proto/yanki/v1`) üretir; küme içi mesh sözleşmesi
(`yanki/cluster`) sunucuya özeldir ve `@yanki/protocol`'de yer almaz.

## Paket boyutu

`pnpm size` çıktısı (esbuild, esm/es2022, minify):

| Giriş | ham | gzip | brotli | bütçe (gzip) |
| --- | --- | --- | --- | --- |
| yalnızca `createChatClient`, yalnızca çekirdek | 102,82 kB | **31,64 kB** | 27,87 kB | 34 kB (M2 motoru için 25 kB'ydi; M3 motoru birleşince yükseltildi, `docs/m3-plan.md` P20) |
| `@yanki/core/uploads` (`createFileSender`), yalnızca çekirdek | 16,68 kB | **6,56 kB** | 5,95 kB | 7 kB (M4, T12; öneri) |
| yalnızca `createWsClient`, yalnızca çekirdek | 16,01 kB | 5,33 kB | 4,79 kB | 15 kB |
| tüm genel API, yalnızca çekirdek | 119,13 kB | 36,81 kB | 32,02 kB | — |
| tüm genel API, bağımlılıklar dahil | 322,06 kB | 79,54 kB | 63,78 kB | — |

**M4 (2026-12-06, `m4-client-core-files`):** sohbet istemcisi girişi 34,82 kB'tan 35,50 kB'a çıktı ve 35 kB bütçesini aşıyor
(ek alanı, durumu ve dosya gönderiminin kuralları ~0,51 kB; grup adı, `joinedAt`, daha yeni depo ve bekleyen iş kaydı ~0,17 kB).
T12 gereği bütçeyi bu paket yükseltmez: 36 kB önerildi, karar liderindir. Yükleme modülü bu girişe girmez. İncelemenin
düzeltmelerinden sonra giriş 35,53 kB'tır (+0,02 kB: dosya mesajının `Ack`'i `seq` imlecini ilerletmez). Yükleme girişi aynı
düzeltmelerle 5,90 kB'tan 6,56 kB'a çıktı (0,16 kB'ı açıklamanın bahsetme ve thread kökünün seçimde denetlenmesi); kendi
bütçesi için 7 kB önerilir.

**Pilot öncesi düzeltmeler (2026-12-25):** sohbet istemcisi girişinin bütçesi 38 kB'tır (aynı gün 37 kB'tan 37,5 kB'a, sonra 38 kB'a); `m5-fix-sync-roles` (üyesi olunmayan
konuşmanın gönderimleri, `/sync`'i bekleyen `MarkRead`, delik doldurma) 36,05 kB'tan 36,31 kB'a çıkardı. `m5-fix-convergence-rare` (yanlış `audit_mismatch`, `Ack`'ten önce okunan
tarihçe mesajı) 36,82 kB'a, ikinci oturumu (denetimin dördüncü koşulu ve kararsız konuşmaları) 37,25 kB'a, üçüncü oturumu (atlanan aralıktaki farkın bildirilmesi) 37,88 kB'a çıkardı.

Bütçe sohbet istemcisinin girişi (`createChatClient`: sync motoru, outbox, store, API modülü ve
WebSocket istemcisi) için 34 kB gzip'tir (web uygulamasında bağlayıcı kapı ilk yüklemenin 250 kB'sidir; motor ayrı, tembel bir parçadır). Yalnız WebSocket girişi aynı koşuda ek maliyetsiz
ölçüldüğü için M0'daki 15 kB bütçesini korur; ağaç sallamayı da denetler (yalnız `createWsClient`
alan uygulamaya sync motoru girmez). Tüm genel API satırları bilgi içindir. `pnpm size` bir bütçe
aşıldığında sıfırdan farklı kodla çıkar. "Bağımlılıklar dahil" satırındaki fark protobuf-es çalışma
zamanıdır ve uygulamada `@yanki/protocol` ile paylaşılır.

## M3 dikişleri (`m3-contracts-seams`)

M3'ün istemci yüzeyi tip ve imza olarak donmuştur; gövdelerini dalga 1 paketleri doldurdu (`m3-client-model`: depolama ve
HTTP modülleri; `m3-client-engine`: motor, kuyruk, görünümler, kayıp denetimi; `CLIENT_FEATURE_LEVEL` artık 3'tür).
Web paketleri yalnız `@yanki/core`'un `index.ts`'inden içe aktarır (bilinmeyen mesaj türü için `UNKNOWN_MESSAGE_KIND` dahil).

**Kayıp denetimi** (`ChatClient.runLossAudit`, T12). Son tamamlanan denetimden beri `lastSeq` ya da `lastRev`'i değişen
konuşmalar için tutulan en yeni aralık (`max(H + 1, visibleFromSeq, W − 999)`…`W`) istenir; karşılaştırma yalnız yetişilmişse
yapılır (`W ≥ B'`, `Wr ≥ R`, aralık `H`'nin üstünde) ve istemci yanıttan ileride değilse (`[A, B']` içinde `rev > R` olan satır
yok). İleriyse (yanıt yoldayken bir düzenleme, tepki ya da silme uygulandı) yanıt karşılaştırılmaz: aynı aralık doldurma
yapılmadan yeniden istenir, bir koşuda konuşma başına en çok iki kez daha. Yetişilmemişse ya da fark varsa olağan doldurma yapılır ve aynı aralık
bir kez daha istenir; ancak ikinci denetimde de süren fark `audit_mismatch` olarak bildirilir (konuşma kimliği taşımadan:
aralık ve sayılar). Süren fark, yanıtından sonra yola çıkan bir `/sync` uygulanmadan kayıp sayılmaz: görünürlük sınırını yalnız
o söyler. Bu yüzden bir koşu iki `/sync` yapar: ilk farkta (doldurma farkı kapatabilsin diye) ve son konuşmadan sonra,
süren farkların hepsi için bir kez; ikincisinden sonra istemci yanıttan ileri düşmüşse yeniden istenen yanıtın farkı için birer
tane daha (en çok iki). Bir aralık bir koşuda en çok dört özet isteği harcar.

**Kararsız konuşma:** farkı görülmüş ama ikinci denetimi ya da `/sync`'i yapılamamış (istek başarısız, bütçe bitti, istemci artık
yetişmiş değil) ya da istemcinin her yanıttan ileride olduğu konuşma. Bildirilmez, denetlenmiş sayılmaz ve koşu tamamlanmış
sayılmaz (`audit_completed` gitmez, `reported: false`); web böyle bir koşuyu 1, 2, 4 … 60 dk'lık aralarla yineler ve yalnız kalan
ya da değişen konuşmalara bakar. Kararsız konuşmalar farkın görüldüğü anda, sorulan aralığın başıyla saklanır (`yanki.audit.v1`,
`open`): her biri aynı aralıkta yeniden sınanana (araya binlerce mesaj girse de), aşağıdaki kuralla bildirilene, `/sync` ile
sıfırlanana ya da kullanıcı konuşmadan ayrılana kadar hiçbir koşu `audit_completed` göndermez. O aralık karara
bağlanınca aynı koşu ondan sonraki mesajları da `W`'ye kadar 1.000'lik aralıklarla sınar (1.000 mesaja bir istek; fark çıkan
aralık kendi `/sync`'ini ister); koşu yarıda biterse konuşma sınanmamış ilk `seq`'le kararsız kalır ve sonraki koşu oradan
sürdürür. Bulunan uyuşmazlık da onu sayan `audit_completed` sunucuya ulaşana kadar orada kalır: her koşu onu yeniden bulur ve
sayar, ama `audit_mismatch`'i aynı aralık için UTC gününde bir kez gönderir (rapor ulaşmadıysa ya da sayfa koşu bitmeden
kapandıysa yeniden). Bir `audit_mismatch`'i sunucuya ulaşmayan koşu (`429`, `503`, ağ hatası) `audit_completed` göndermez:
konuşma açık kalır, aralığı açarak yinelenen sonraki koşu ikisini de gönderir. Karara bağlanamayan farkın raporu için de böyledir.

**Aralığı artık tutulmayan fark:** denetim yalnız `(H, W]`'yi karşılaştırır, `H` ise sıfırlama olmadan da yükselebilir: 500'den
büyük delikte motor son sayfaya atlar. `H`, fark görülmüş bir aralığın başına ulaştıysa o fark bir daha sınanamaz. Koşu bir `/sync`
yapar; konuşma hâlâ sıfırlanmamışsa saklanan aralık `audit_mismatch` olarak bildirilir (iletisi `loss audit difference could not be
judged: its range left the held history`; sunucu sayısı taşımaz), uyuşmazlık sayılır ve onu sayan `audit_completed` ulaşınca
kapanır; `H`'nin üstünde kalan aynı koşuda olağan yoldan sınanır ve o da karara bağlanmadan koşu tamamlanmaz. Aynı ilk `seq`'le
o gün gönderilmiş bir rapor varsa yenisi ancak aralığın o raporda adı geçmeyen bir bölümü de tutulan tarihçeden çıktıysa gider. `/sync` başarısızsa kararsız kalır. Atlama ile sıfırlamayı satırın
`heldSince` alanı ayırır: onu yalnız `/sync`, satırı başlattığında ya da sıfırladığında yazar (doldurma yolunda iş yoktur), denetim
de aralıkla birlikte saklar; değer değişmişse ya da kullanıcı ayrılmışsa kayıt sessizce kapanır. Hiç fark görülmemiş (yalnız her
yanıtı geride kalmış) bir konuşma atlanırsa da sessizce kapanır; `H`'nin üstünde kalanda sonradan görülen fark o eski başla değil,
kendi aralığıyla saklanır. Yanlış alarm mümkündür: ikinci
denetimin (olağan doldurmadan sonra) kapatacağı bir ilk fark, o denetim yapılamadan atlanmışsa da bildirilir.

Bitiş `audit_completed` ile, kalıcı hataya düşmüş gönderim sayısıyla bildirilir (`failedOperations`;
kalıcı hataya düşen düzenleme, silme ve tepki kuyruktan çıktığından yalnız gönderimler kalır, P20 (be)). Günlük istek
bütçesi (`LossAuditBudget`, varsayılan 1.000) ve son denetimin izi `kv`'dedir (`yanki.audit.v1`). Sunucu bir özet isteğine
`429` dönerse (ya da etkin düzey 3'ün altına inmişse) koşu orada durur ve kararsız konuşma yoksa o ana kadar denetleneni
bildirir; sonuçtaki `retryAfterMs` (sunucunun söylediği süre, söylemediyse bir saat) dolmadan web yeni koşu başlatmaz. **Duyuru:**
koşu yalnız bu istemcinin son `Welcome`'ı `limits.lossAuditEnabled` duyurduysa yapılır (`ChatState.limits.lossAuditEnabled`;
sayfa yüklemeleri arasında saklanmaz, ilk `Welcome`'a kadar `false`); duyurulmadıysa hiçbir istek ve bildirim gitmez, sonuç
`disabled: true` der. Kural çekirdektedir, böylece web, masaüstü ve mobil kendi kodu olmadan uyar. **İptal:** `signal` ile
durdurulan koşu (konuşmalar arasında) bitirme bildirimi göndermez ve hiçbir konuşmayı denetlenmiş saymaz (sonraki koşu onları
yeniden denetler); yaptığı istekler günlük bütçeden düşer. Yakınsama özelliği
denetimi karmaşa altında ve sakinleşmeden sonra koşar; hiçbir `audit_mismatch` beklenmez. Denetimi ne zaman koşacağını
uygulama seçer; web'de `clients/apps/web/src/data/lossAudit.ts` (ilk `/sync`'ten sonra, oturum başına UTC gününde bir kez;
denetimi duyurmayan düğümde susar ve aynı sayfanın sonraki bir `Welcome`'ı duyurunca başlar; `docs/pilot.md` §6.1).

**Oturumun sona ermesi.** Bağlantı `Error{UNAUTHENTICATED}` ya da 1008 ile kalıcı olarak kapanırsa istemci durur ve
`sessionEnded` yayar; neden `checkSession` seçeneğinden gelir (`revoked` ya da `expired`). `shutdown()` durdurur ve
istemcinin uçuştaki yazımı kalmayınca çözülür. Durdurulmuş motor yeni yazım kabul etmez: geç gelen bir sayfa, `/sync` ya da ack
silinmekte olan veritabanına yazılmaz (reddedilir, yeniden denenmez).

**`MarkRead`.** Konuşma başına saniyede en çok bir; bağlantı kopması, zaman aşımı ya da geçici hata (`RATE_LIMITED`,
`UNAVAILABLE`, `INTERNAL`) sonrası aynı değer yeniden gönderilir (sunucu en büyüğü tutar); `RATE_LIMITED` sonrası en erken
`retryAfterMs` geçince. Hiçbir `MarkRead` bağlantının ilk başarılı `/sync`'inden önce gitmez (`SyncEngine.syncedSinceOpen`;
`Welcome`'dan önce yola çıkmış bir `/sync` sayılmaz): bağlantı yokken bekleyen değer de, `Welcome` ile o `/sync` arasında
istenen de `synced`'de gider; başka bir `lineage` gelirse hiç gitmez (kural 6). Yerel imleç beklemez, okuma ekranda hemen
görünür. Süreç içinde istenmiş bir değer ya da yerel imlecin zaten ulaştığı bir değer gönderilmez.
**Onarım (karar, 2026-12-01):** yerel imleç `Ack`'ten önce ilerlediğinden, arada bir çökme ya da kopma sunucuya hiç
ulaşmamış bir okuma bırakabilir; bunu uygulama değil motor onarır. Bir `/sync` satırının `lastReadSeq`'i, istek yola
çıktığında yerel imlecin zaten ulaştığı değerden küçükse (konuşma o satırla sıfırlanmadıysa) motor bunu yazma commit
edildikten sonra `readBehind` olayıyla bildirir; istemci yerel imleci aynı yoldan ve aynı sınırlarla (saniyede bir, geçici
hatada yeniden) bir kez gönderir; aynı ya da büyük bir değer bekliyorsa ya da yanıtı gelmemişse yeniden göndermez. İstek
yoldayken ilerleyen imlecin kendi `MarkRead`'i zaten yoldadır, bu yüzden karşılaştırma isteğin çıktığı andaki değerledir.
Olağan bir `/sync`'te maliyeti satır başına bir karşılaştırmadır; istek ancak sunucu gerçekten gerideyse gider. Eski
"yeni süreç, yerel imleç oradaysa da bir kez gönderir" kuralı kalktı: kapsadığı durum (çökmeden sonra aynı sonu yeniden
okuma) yeni sürecin ilk `/sync`'inde onarılır; uygulamanın konuşmayı yeniden göstermesi gerekmez. Öteki cihazların sayıları
ve sunucunun mention sıfırlaması buna dayanır. Yakınsama özelliği sonda kendisi okumaz; onarımı o yargılar.

**Kayıp denetimi ve görünürlük.** Denetim yetiştiğini sandığı bir aralıkta fark bulursa doldurmadan önce motorun olağan
uzlaştırmasını (`reconcile()`, `/sync`) bekler, bu adımda koşu başına en çok bir kez: o `/sync` her konuşmayı kapsar, aynı koşuda
sonra fark çıkan konuşma doğrudan doldurmaya gider. Son `/sync`'ten beri geçmişsiz yeniden eklenmeyle yükselen görünürlük
sınırını istemci yalnız `/sync` satırından öğrenir; sunucunun özeti sınırın altını dışarıda bırakır, satır ise konuşmayı
sıfırlar. Denetimin sunucuyu okumak için motorun sahip olmadığı ikinci bir yolu yoktur. `reconcile()` çağrıdan sonra yola
çıkan bir `/sync` bitince çözülür (uçuştaki bir istek yetmez); durdurulmuş motorda hemen çözülür. **Karar (2026-12-01):**
protokolün "Kayıp denetimi özeti (T12)" bölümü bunu yazar: yetişmişken çıkan fark, ilk yanıttan sonra yola çıkan bir
`/sync`'ten sonra yeniden karşılaştırılır. Bu `/sync` olağan bir uzlaştırmadır, denetimin günlük özet bütçesine (P19 (d))
girmez.

| Yüzey | Yer | Dolduran |
|---|---|---|
| Depolama sözleşmesi v2: `STORAGE_SCHEMA_VERSION`, mesaj ve konuşmanın M3 alanları, `StoredMessageLocal` (thread tabanı, "benim tepkim", görülen `rev`), `StoredOperation`, `MessageQuery.roots`, `listThread`, `getMessageLocals`, `listOperations`, `destroy`; kopuk aralıklar (`StoredConversation.detachedRanges`, `DetachedRange`, `MAX_DETACHED_RANGES`, `WriteBatch.deleteMessageSpans`); Etkinlik günlüğü (`StoredActivity`, `ACTIVITY_LOG_LIMIT`, `WriteBatch.putActivity/deleteActivity`, `listActivity`) | `src/storage/Storage.ts` | `m3-client-model` (`MemoryStorage`, `IdbStorage`, uygunluk paketi) |
| HTTP modülleri: `ChatApi.thread/reactionUsers/auditDigest`, `TeamsApi`, `DirectoryApi`, `SearchApi` + `parseSearchInput`, `OpsApi`, `AdminApi`; ayrıştırılmış tipler `src/api/types.ts`'te. M4 (`m4-search-files`): `SearchQuery.has` (`'file'`, telde `has=file`), yazılan `has:file` süzgeci (başka değer `unresolved`'a gider), sonucun `attachments`'ı (`SearchResultFile`: ad, tür, `bigint` boyut, adın vurguları; dosyasız sonuçta alan yoktur) | `src/api/**` | `m3-client-model` |
| `ChatClient`'ın M3 yöntemleri ve olayları (`sessionEnded`, `operationFailed`), `MessageView`, `TeamView`, işlem kuyruğu, kayıp denetimi koşusu, `CLIENT_FEATURE_LEVEL`; `loadAround`, `timelineViews` (`TimelineItem`), `ConversationView.detachedRanges`; `activityViews` (`ActivityView`), `ChatState.activityVersion`; görülmeden geçilen yanıt (`StoredActivity.unseen`, `noteRepliesSeen`, `ChatState.unseenThreads`; `m3-web-seen`) | `src/{sync,outbox,store}/**` | `m3-client-engine` (kullanan: `loadAround` ve zaman çizelgesi `m3-web-chat`, Etkinlik ekranı `m3-web-features`) |
| Özellik düzeyi kapısı (uygulanmış, P19 (g), P20 (ct)): `ChatState.featureLevel` = `effectiveFeatureLevel(Welcome, desteklenen)` (son `Welcome`'ın düzeyi cihazda saklanır), `featureLevelKnown`, `gateFeatureLevel`, `YankiFeatureLevelError`, `ChatClientOptions.supportedFeatureLevel` | `src/sync/featureLevel.ts`, `src/store/store.ts`, `src/sync/chat.ts` | — |
| Tek evli yardımcılar (uygulanmış): `auditDigest` (ortak vektörler), `foldName` (sunucunun `NameFolding`'i), `STANDARD_EMOJI` + `isStandardEmoji` (`api/emoji` ile aynı listeden üretilir, `@yanki/protocol` `pnpm gen`), `messageLimitsFrom` (`Welcome.limits` → `ChatState.limits`), `isM3Send`, `AuthClient.checkSession` (401'in nedeni, P18 b) | `src/sync/lossAudit.ts`, `src/text/{foldName,emoji}.ts`, `src/outbox/{validate,operations}.ts`, `src/auth/client.ts` | — |

Web veri katmanının yaşam döngüsüne bağlanması: motor `createChatClient({ storage, … })`, `start()`, `shutdown()` ile
başlar ve durur; bağlantı durumu `client.ws.state` ve `client.ws.on('stateChange')`'dir (ya da `ChatState.connection`);
oturum kapatma uyarısı `hasPendingOperations()`'a bakar; yerel veritabanı `Storage.destroy()` ile silinir; sunucunun
sonlandırdığı oturum `client.on('sessionEnded', reason)` ile gelir (`checkSession` seçeneğiyle `revoked` ayırt edilir);
oturumsuz açılışta nedeni `AuthClient.lastSessionCheck()` verir.
`ChatState.listSynced`, istemcinin bu ömründe bir `/sync` yanıtı uygulanınca `true` olur (kalıcı değildir; başarısız
`/sync` onu değiştirmez, cihazda başka kullanıcının oturum açması sıfırlar, motor olayı `synced`): cihazın tutmadığı bir
konuşmaya bağlantı ancak bundan sonra "bulunamadı" der, o zamana kadar beklemededir.

HTTP'den ya da çerçeveden gelen mesaj `ChatMessageRecord`'dur: `StoredMessage` artı kökün `thread` özeti. Özet `rev`
durumunun parçası olmadığından mesaj deposuna yazılmaz; tek yazma yolu onu `StoredMessageLocal.threadBase`'e katar (P8).

**Etkin özellik düzeyi ve tek kapı** (`docs/m3-plan.md` P19 (g), P20 (ct) ile değişti). `ChatState.featureLevel` etkin
düzeydir: `min(en son Welcome'ın featureLevel'ı, istemcinin desteklediği düzey)`. "En son `Welcome`" bu kullanıcının bu
cihazda aldığı son `Welcome`'dır: istemci her `Welcome`'ın duyurduğu düzeyi kullanıcı kimliğiyle birlikte `Storage.kv`'de
tek bir kayıtta saklar (`yanki.chat.featureLevel`, `{"u": kullanıcı, "l": düzey}`; yalnız değişince yazılır) ve `start()`
depoyu açınca okur; bu istemcinin ilk `Welcome`'ına kadar (sayfa yüklendiğinden beri, çevrimdışıyken de) o düzey geçerlidir,
her `Welcome` onu değiştirir (düşük düzey duyuran düğüm düzeyi düşürür). Saklanan yoksa ya da başka bir kullanıcınınsa düzey
0'dır ve `ChatState.featureLevelKnown` `false`'tur (eklemeli alan): ekranlar M3 denetimini göstermez, neden de söylemez;
"sunucu güncellenince" cümlesi yalnız `featureLevelKnown` doğru ve düzey 3'ün altındayken (bir düğüm gerçekten düşük düzey
duyurdu) gösterilir. Çağrı türlerine göre: kuyruğa giren M3 işlemi (düzenleme, tepki, yanıt, anma) saklanan düzeyle değil,
**açık bağlantının kendi `Welcome`'ının** düzeyiyle gönderilir (kural 6; `Outbox`'ın `level`'ı budur), yani çevrimdışı
yazılan işlem bağlantı 3 duyurana kadar bekler; M3 HTTP okuması saklanan düzeyle çağrılır ve çevrimdışıyken her okuma gibi
ağ hatasıyla düşer (özellik hatasıyla değil); düzey düşerse kapı yine yerelde reddeder. Desteklenen düzey
`CLIENT_FEATURE_LEVEL`'dır (M3'te 3, `m4-level4`'ten sonra 4, `m5-level5`'ten beri 5); başka paketlerin testleri onu tek istemci
için `ChatClientOptions.supportedFeatureLevel` ile yükseltir, ürün bu seçeneği vermez. Kapı tektir ve çekirdektedir:
`ChatClient`'ın M3 uç modülleri (`teamsApi`, `directoryApi`, `searchApi` ve `api.thread`, `api.reactionUsers`,
`api.auditDigest`) etkin düzey 3'ün altındayken isteği göndermeden `YankiFeatureLevelError` ile reddeder. Kullanıcı dizini de
M3 ucudur ve düzey yükselene kadar kapalıdır. Web paketleri düzeyi kendileri denetlemez; görünümü `featureLevel`'a bakarak
kapalı ya da boş gösterir. İstemci hata alımı (`opsApi`) ve admin modülü kapının dışındadır (protokolün M3 uç listesinde
değiller). Sunucu tarafında düzey yalnız duyuruyu kapılar (P19 (b)): düğüm uyguladığı her isteği kabul eder.

**Bir `seq`'e atlama** (P19 (f): arama sonucu, eski bir köke yanıt, Etkinlik öğesi). `ChatClient.loadAround(conversationId,
seq, direction?, limit?)` `seq`'in çevresindeki sayfayı (ya da bir aralığın kenarından daha eskisini veya daha yenisini) tek
yazma yolundan saklar. Hedef geçmiş sınırının (`H`) üstündeyse canlı pencerenin parçasıdır, aralık kaydedilmez. Altındaysa
sayfa canlı pencereden **kopuk bir aralık** olur (`StoredConversation.detachedRanges`): aralık yetkilidir (içindeki her görünür
mesaj tutulur) ama bitişik su işaretinin parçası değildir: `H`, `W`, `Wr` ve `seqApplied` kıpırdamaz, okundu imleci ve
okunmamış sayısı değişmez, `MarkRead` gönderilmez. Birbirine değen ya da örtüşen aralıklar aynı yazmada birleşir; canlı
pencereye değen aralık ona katılır (`H` aralığın altına iner). Konuşma başına en çok `MAX_DETACHED_RANGES` (8) aralık tutulur;
fazlası en eski kullanılan aralığın (`usedAt`) mesajlarıyla birlikte aynı yazmada atılmasıdır (`WriteBatch.deleteMessageSpans`).
Görünüm aralıkları `ChatClient.timelineViews` ile verir: tutulan aralıkların arasında bir delik öğesi (`TimelineItem`
`kind: 'gap'`); deliğe kaydırma onu iki yönden doldurur (alttaki aralığın kenarından `newer`, üsttekinden `older` ya da canlı
pencerede `loadOlder`). Depolama `m3-client-model`, motor `m3-client-engine`, kullanım `m3-web-chat`.

**Etkinlik** (P19 (h)). İstemcide tutulan, sınırlı bir günlüktür: en çok `ACTIVITY_LOG_LIMIT` (500) öğe, yeniden eskiye;
sunucu ucu yoktur, yerel veriyle birlikte silinir (`clear`, `destroy`; konuşma silinince onun öğeleri de). Öğeyi yalnız
motorun tek yazma yolu ekler: bir mesaj cihaza **ilk kez** saklandığında, o an `seq`'i konuşmanın okundu imlecinin
üstündeyse ve göndereni kullanıcı değilse, şu sırayla ilk uyan türle tek öğe: (1) `mention`: beni adımla anıyor; sessize
alma ve bildirim düzeyi ne olursa olsun her zaman; (2) `everyone`: herkesi anıyor (K6), yalnız bildirim düzeyim o konuşmada
`all` ya da `mentions` **ve** konuşma sessize alınmamışken; (3) `threadReply`: kökü benim olan ya da içinde benim yanıtım
tutulan bir thread'e yanıt, yalnız konuşma sessize alınmamış ve bildirim düzeyim `none` değilken.
Öğe mesaj durumu taşımaz; görünüm (`ChatClient.activityViews`, `ActivityView`) mesajın güncel hâlini okur ve
`ChatState.activityVersion` büyüdükçe yeniden okunur. Öğe, yazma partisinde mesajla birlikte yazılır
(`WriteBatch.putActivity`); sınır yazmanın sonunda uygulanır. Depolama `m3-client-model`, motor `m3-client-engine`, ekran
`m3-web-features`.

**Görülmeden geçilen yanıt** (P20 (hc) (1), `m3-web-seen`). Okuma imleci kuralı değişmez (tek imleç, sondaki okuyucu `W`'ye
okur, yanıtlar da okunmuş sayılır); değişen Etkinlik görünümüdür. **Bu cihazın** okuma raporu (`ChatClient.markRead`,
motorun `markReadLocal`'ı) imleci Etkinlik'te öğesi olan bir yanıtın (bahsetme, herkese seslenme, kullanıcının yanıt
dizisine yanıt) üzerinden geçirirse ve o yanıt bu oturumda konu panelinde çizilmemişse, öğe `StoredActivity.unseen` ile
"görülmeden geçildi" diye işaretlenir. Bu cihazın kendi kök mesajı da (`Ack`'i ya da `Ack`'ten önce gelen, girdisi hâlâ
giden kutusunda olan kendi `MessageAppended`'ı) imleci ilerletince geçtiği aralığa aynı yardımcıyla aynı işaret konur
(P20 (hd) (a)); başka cihazdan gönderilen kendi kök imleci yalnız öğretir. `Ack`'i yeniden bağlanmada kaybolan gönderimde
imleci `/sync` satırı ilerletmiş olur ve işaret konmaz (kabul edildi, P20 (he) (7)). Silinmiş ya da artık kullanıcıdan veya herkesten bahsetmeyen mesaj işaretlenmez;
işaretliyken silinir ya da düzenlemeyle bahsetmesini kaybederse işaret kalkar. İşaret cihazdaki öğeyle birlikte saklanır
(yeniden yüklemede kalır), tele hiç girmez. Başka cihazın okuması (`ReadUpdated`, `/sync` satırı) bu cihazda imleci
yalnız öğretir: işaret koymaz. İşaret, panel yanıtı çizince ya da kullanıcı öğeyi Etkinlik'ten açınca kalkar
(`ChatClient.noteRepliesSeen(messageIds)`); panelin çizdiği yanıtlar oturum boyunca bellekte "görüldü" diye tutulur ve
imleç sonradan üstlerinden geçince işaret konmaz. Bu bellek yeniden yüklemede gider: yüklemeden önce panelde görülmüş bir
yanıt, imleç ancak yüklemeden sonra geçerse işaretlenir (kabul edildi; öğeyi açmak ya da paneli açmak işareti kaldırır).
Etkinlik öğesi `seq > lastReadSeq` iken (eski kural) **ya da** işaretliyken "okunmadı"dır (kalın satır ve gizli
"okunmadı"); Etkinlik'in gezinme girişinde sayı ya da nokta yoktur. Motor işaretli yanıtların köklerini, en güçlü türle
(bahsetme, sonra herkes, sonra yanıt), `ChatState.unseenThreads` olarak yayımlar; kökün yanıt düğmesi buradan okur ve
"yanıtlarda sizden bahsediliyor" / "yanıtlarda herkese seslenildi" / "görmediğiniz yanıt var" der. Zaman çizelgesinin
satır kurma yolu ve `MessageView` değişmez. Motor yanıtların öğelerini açılıştan sonra arka planda bir kez okur (açılışın
yolunda değil) ve yazma yolunda güncel tutar; okuma raporu yalnız bu bellek listesine bakar, işaretlenecek öğe varsa o
yanıtları depodan tek okumayla alır. Rapor, açılışta başlayan bu okuma henüz bitmediyse onu bekler (uygulamada rapordan
çok önce biter); başarısız okuma sonraki raporda yeniden yapılır, okumanın cevabı bu arada görülenlerin işaretini kaldırır.
Başka kullanıcı için sıfırlanan deponun eski okuması bir şey bırakmaz. Kendi gönderdiği kökün imleci
ilerletmesi (protokol, "Gönderim") bu cihazda da imleci taşır, ama okuma raporu olmadığı için bugün işaret koymaz (açık
soru, liderde). **Bedeli:** işaret cihaza özeldir (öteki cihaz kendi durumunu gösterir), ve bu tek durumda satır
ile Etkinlik bilerek ayrışır: satırın bahsetme sayısı sunucunun sayısıdır ve imleç sona varınca söner, Etkinlik öğesi ve
kökün düğmesi yanıt görülene kadar kalır. Düzenlemeyle bahsetmesi kaldırılan mesajın `mention`/`everyone` öğesi
listelenmez (P20 (hc) (3); silinen mesajdaki kuralın aynısı, günlük değişmez); `threadReply` öğesi bundan etkilenmez.

## Dosyalar (M4)

`docs/m4-plan.md` T8–T12, T16; normatif metin `docs/protocol.md` "M4: dosyalar". Çekirdek yalnız ek alanını ve durumunu
taşır; yükleme modülü ayrı, tembel yüklenen bir giriştir (`@yanki/core/uploads`) ve `createChatClient` girişine hiçbir şey
taşımaz. Düzey 4 üründe `m4-level4`'ten beri açıktır (`CLIENT_FEATURE_LEVEL` 4): ekli gönderim ve boş gövdeli düzenleme
açık bağlantının `Welcome`'ı 4 duyurana kadar kuyrukta bekler, grup adı ucu etkin düzey 4'ün altındayken
`YankiFeatureLevelError` ile, yükleme modülü yeni dosyayı yerelde reddeder.

**Mesajdaki ek** (depolama v3). `StoredMessage.attachments` (`StoredAttachment`: `id`, `name`, `mediaType`, `size` (sayı;
en çok 128 MiB), `width`/`height`, `placeholder`, `state` (yoksa taranıyor; 1 temiz, 2 zararlı, 3 taranamadı, 4
taranmadı), `hasPreview`) `rev` durumunun parçasıdır: tarama sonucu ve önizleme yeni `rev` ile gelir, `rev` kuralı aynen
işler. Silinen mesaj ek taşımaz. `MessageView.attachments` saklanan durumdan, `Ack`'ten önce bekleyen gönderimden gelir; iki
kaynak aynı nesnedir, bu yüzden gönderenin satırı onay gelince biçim değiştirmez. `Ack`'ten kurulan mesaj türü
`MESSAGE_KIND_FILE`'dır; ekleri, depoda aynı `rev`'li bir durum zaten varsa (olay `Ack`'ten önce geldiyse) ondan, yoksa
kuyruk kaydından alınır (kaydın durumu yüklemeninkidir, olayınki gönderim anınındır). Kayıttan alınan durum bir tahmindir:
o `Ack` `seq` imlecini ilerletmez, `seq` kendi `MessageAppended`'ı gelene kadar boşluk sayılır; olay kaybolursa boşluk doldurma
ya da yeniden bağlanma mesajı sunucudan okur ve `rev` 0'daki gerçek durum tahminin yerini alır.

**Gönderim.** `ChatClient.send(c, açıklama, '', { attachments })`: en çok 10 ek, kimlikler kanonik ve yinelenmesiz
(`YankiSendError` `invalid-attachments`), açıklama boş olabilir. Kayıt eklerin bütün tanımını taşır
(`OutboxEntry.attachments`). Ekli gönderim bir M4 isteğidir: bağlantının kendi `Welcome`'ı 4'ün altındaysa kuyrukta bekler ve
konuşmanın sonraki gönderimlerini de bekletir (M3'ün kural 6'sı, düzey 4 ile). Dosya mesajının açıklaması boşaltılabilir;
boş gövdeli düzenleme de M4 isteğidir ve aynı biçimde bekler; dosya mesajı olmayanın boş düzenlemesi yerelde reddedilir.
`ATTACHMENT_REJECTED` kalıcıdır (kayıt `failed`; neden yükleyenin `GET /api/v1/uploads/{id}`'sindedir).
`Welcome.limits`'in M4 alanları `ChatState.limits.maxFileBytes` (duyurulmazsa 100 MiB) ve
`unscannedDownloadAllowed`'dır (yalnız duyurulursa `true`; indirme düğmesini göstermek içindir, gerçeği uç söyler).

**Daha yeni yerel depo** (T12). `start()` `StorageNewerError` alırsa `storeNewer(pendingSends)` olayını yayar ve aynı
hatayla reddeder; hiçbir şey yüklenmez, gönderilmez. Kullanıcı onaylayınca `ChatClient.wipeNewerStore()` veritabanını
`kv` dahil siler ve istemciyi ilk oturum açılıştaki gibi başlatır. Bekleyen gönderim varsa (`pendingSends > 0`) arayüz
kaybolacağını söyler. M3 istemcisi bunu yapamaz (`docs/operations.md`).

**Yükleme modülü** (`createFileSender(chat, options)`). Seçenekler: `baseUrl`, `fetch` (`UploadFetch`: çekirdeğin
`HttpFetch`'i ikili gövde ve iptal işaretiyle; web'de `(url, init) => window.fetch(url, init as RequestInit)`), `getToken`,
`credentials`, `kv` (sohbet deposunun `kv`'si), isteğe bağlı `timers`, `random`, `sha256` (varsayılan Web Crypto),
`abortController` (varsayılan platformunki), `logger`. Kurallar:

- **Bir seçim bir mesajdır.** `select(c, dosyalar, açıklama)` her dosyayı (`FileInput`: `source` (`UploadSource`: `size`,
  `read(start, end)`), `name`, `mediaType`, `width`/`height`, `placeholder`, `thumbnail`) hiçbir şey açılmadan sözleşmenin
  sınırlarına karşı denetler (`FileInputError`: düzey 4 değil, dosya yok, 10'dan fazla, boş, M4'ün tavanından
  (`MAX_FILE_BYTES_CEILING`, 128 MiB) büyük; duyurulan `maxFileBytes` eski olabileceğinden ondan büyük ama tavanın altındaki
  dosyanın açma isteği gider ve sunucunun yanıtı geçerlidir,
  boyutlardan biri ya da aralık dışı, yer tutucu blurhash değil, küçük resim JPEG/PNG/WebP değil ya da 262.144 bayttan büyük,
  açıklama uzun). Ad 100 UTF-16 birimine ortasından `…` ile kısaltılır (uzantı kalır), denetim karakteri ve eşsiz vekil `_`
  olur; tür küçük harfe ve parametresize çevrilir, kullanılamazsa `application/octet-stream`. Dosyalar ayrı ayrı yüklenir;
  hepsi tamamlanınca mesaj tek `send` ile kuyruğa girer (`queued(setId, clientMsgId)`); o ana kadar konuşmanın gönderim
  sırasını tutmaz. Küme, gönderim kalıcı olana kadar durur (bekleyen işin görünmediği an yoktur). İptal edilen dosya kümeden
  çıkar ve sunucuda silinir; başarısız dosya kümeyi `retryFile` / `cancelFile` seçenekleriyle tutar; `cancelSet` hepsini
  siler. Küçük resim dosya açılınca ikinci, tek parçalı yüklemedir; başarısızlığı dosyayı durdurmaz (önizleme olmaz). Kimliği
  dosyanınkiyle tutulur ve dosyayla birlikte iptal edilir (iptal, `dispose({ cancel: true })`, yenileme sonrası temizlik):
  bağlanmamış küçük resim de bağlanmamış yükleme sınırına sayılır. Kalıcı nedenle başarısız olan dosyanın oturumu ve küçük
  resmi yeniden denemeden önce sunucuda iptal edilir. `select(c, dosyalar, açıklama, ekstralar)`'ın `FileSetExtras`'ı
  (`parentId`, `mentions`) gönderime gider ve seçimde `validateExtras` ile denetlenir (`YankiSendError`); `setCaption` açıklamayı
  (ve verilirse ekstraları) aynı denetimle değiştirir (`caption-too-long`). Gönderim kuyruğa giremezse (`send`'in reddi ya da
  depo hatası) küme kalır: `notQueued(setId, neden)` olayı, `FileSetView.notQueued`; kullanıcı açıklamayı düzeltip `retrySet`
  ile yeniden dener ya da `cancelSet` ile vazgeçer.
- **Tutulan küme.** `select(c, dosyalar, açıklama, ekstralar, { hold: true })` yüklemeleri hemen başlatır ama mesajı
  `send(setId, açıklama, ekstralar?)` çağrılana kadar sıraya koymaz (web'in taslak kümesi: kişi gönderince gider, T12);
  `FileSetView.held` o sırada `true`'dur, küme bekleyen iş sayılır. `send` açıklamayı ve ekstraları `select` gibi denetler
  (ret atar ve hiçbir şeyi değiştirmez), tutmayı bırakır; dosyalar bitmişse mesaj hemen, bitmemişse bitince sıraya girer.
  Tutulmayan kümede `send` bir şey yapmaz; `hold` verilmezse gönderici eskisi gibi davranır. `send` dosyaların durumuna
  bakmaz: başarısız dosyası olan kümede de tutmayı bırakır (dosya çıkarılınca mesaj o dosya olmadan gider); böyle bir
  kümede gönderimi reddetmek çağıranın işidir (web reddeder). Dosyaları bitmiş tutulan küme de `sets()`'te durur ve
  `hasPending()`'i `true` yapar.
- **Sürdürme** (`Transfer`, çıkış satırı 2). Parçalar sırayla, her biri SHA-256'sı `Content-Digest`'te gider. Her geçici
  hatadan sonra (yanıt yok, `429`, `5xx`, `503`) 1 sn → ×2 → 30 sn (sapmalı) beklenir ve bir şey göndermeden önce durum
  okunur: kaydedilmiş parça (`receivedParts`, sunucunun sözü) hiçbir zaman yeniden gönderilmez; kesinti parçanın ortasında,
  iki parça arasında ya da tamamlamada olsun. `422 part_digest_mismatch` parçayı hemen (en çok iki kez daha) yeniden yollar.
  Tamamlamanın kaybolan yanıtı yeniden sorulur (sunucu aynı eki döndürür); `409 parts_missing` durumu okuyup eksiği yollar.
  `partBytes` sunucudan okunur. Art arda 10 geçici hatada dosya `network` ile başarısız olur (yeniden denenebilir; oturum
  sürer); sayaç yalnız bir parça, tamamlama ya da açma başarılı olunca sıfırlanır, aradaki durum okuması sıfırlamaz (pay
  düşükken durum SQL'den `200` döner, parçalar `503` alır: bekleme büyür ve dosya `network`'e ulaşır). Kalıcı yanıtların adı: `410` `expired` (dosyayı yeniden ekle), `file_type_blocked` `blocked`, `limit_exceeded`
  `too-large` ya da `too-many-unsent` (boyut sınırın altındaysa), `403` `forbidden`, `404` `not-found`, kaynak okunamazsa
  `unreadable`, öteki her şey `rejected`. Açma idempotent değildir: yanıtı kaybolan açma yeniden açılır, ilki süresi dolunca
  temizlenir.
- **Bekleyen iş.** Süren ya da yeniden denemeyi bekleyen küme `ChatClient.hasPendingOperations()`'a girer
  (`ChatClient.addPendingWork`); oturum kapatma uyarısı ve sekme devralma bunu görür. Oturum kapatmada ve devralmada arayüz
  `dispose({ cancel: true })` çağırır: aktarımlar durur, yüklemeler sunucuda silinir (en iyi çaba). Sayfadan ayrılırken
  `dispose()` yalnız durdurur.
- **Yenileme.** Sayfa yenilemesinden sonra yükleme sürmez (T12). Bitmemiş kümeler `kv`'de (`yanki.uploads.v1`: konuşma,
  dosya adları, yükleme ve küçük resim kimlikleri; tele gitmez) durur; sonraki sayfanın `createFileSender`'ı onları okur,
  sunucudaki yüklemelerini iptal eder, kaydı siler ve `interrupted()` ile bir kez verir (`{conversationId, names}`): arayüz
  "yükleme iptal oldu, dosyayı yeniden ekleyin" der. Kuyruktaki bir gönderimin tuttuğu dosya (sayfa, gönderimin kalıcı olması
  ile kaydın silinmesi arasında gittiyse) iptal edilmez ve bildirilmez; bu yüzden uygulama göndericiyi `ChatClient.start()`
  çözüldükten sonra (kuyruk yüklenmişken) kurar.
- **Düzey.** Yükleme uçları (iptal dahil) yalnız etkin düzey 4 iken çağrılır: `select` aksi hâlde `feature-level` ile
  reddeder; süren yükleme her çağrıdan önce düzeye bakar ve düzey 4'ün altına inmişse `network` ile durur (oturum kalır,
  `retryFile` düzey dönünce sürdürür); iptal edilemeyen oturum sunucuda süresi dolunca düşer.

**`m4-web-files`'ın çağırabildikleri ve vermesi gerekenler.** Çağırır: `createFileSender` ve `FileSender`'ın üyeleri
(`select` (`hold` dahil), `send`, `sets`, `setCaption`, `cancelFile`, `retryFile`, `retrySet`, `cancelSet`, `hasPending`, `interrupted`, `dispose`,
olaylar `changed`, `queued`, `notQueued`), `MessageView.attachments`, `ChatState.limits.maxFileBytes` / `unscannedDownloadAllowed`,
`ChatClient.renameGroup`, `ConversationView.joinedAt`, `storeNewer` + `wipeNewerStore`, `shortenFileName`,
`normalizeMediaType`, `MAX_THUMBNAIL_BYTES`, `MAX_FILE_BYTES_CEILING`. Verir: `UploadFetch` (ikili gövde, `signal`), `UploadSource` (`File`'ın
`slice().arrayBuffer()`'ı), küçük resim, boyutlar (yönü uygulanmış) ve blurhash, `kv`; metinler (i18n) ve
`FileInputError.reason` / `TransferFailure` karşılıkları. İndirme ve önizleme adresleri aynı kökenden GET'tir
(`/api/v1/conversations/{c}/attachments/{id}`, `…/preview`); çekirdek onları çağırmaz.

**Devreden sözleşme işleri (T16).** `ChatClient.renameGroup(c, başlık)` (`PATCH /api/v1/conversations/{id}`; düzey 4,
altında yerel `YankiFeatureLevelError`; dönen satır uygulanır). Kanal adı çakışması `createChannel` / `updateChannel`'da
`YankiApiError{status: 409, code: 'conflict'}` olarak gelir (kalıcı, `transient` değil). `/sync` satırının `joinedAt`'i
`StoredConversation.joinedAt` ve `ConversationView.joinedAt` olur (düzey 4'ün altındaki düğümde yoktur).

**Başvuru sunucusu** (`@yanki/test-utils`). `REFERENCE_FEATURE_LEVEL` 4'tür (akışın kendi düzeyi duyurulur). Yükleme,
parça, durum, tamamlama ve iptal uçları "Yükleme (T8)"in sırasıyla; gönderimin ek adımı (adım 8, `ATTACHMENT_REJECTED`),
çerçeve terimi (`attachmentListBytes`), boş gövdeli düzenleme (adım 5b), `scanSettle(verdict)` (akışın `scan-settle`'ı:
bağlı dosyada yeni `rev` ve `MessageChanged`, temiz ya da taranmadı biten küçük resim, dosya zararlı ya da taranamadı değilse,
`hasPreview`'ı açar (taranmadı küçük resmi önizleme ucu `filePolicy`'ye göre verir), zararlı dosyanın içeriği ve önizlemesi
gider), indirme ve önizleme (üyelik, görünürlük, silinmişlik, durum, `Range` (son baytı ilkinden önce gelen biçimsiz aralık
yok sayılır, `200`; RFC 9110), başlıklar), grup adı, kanal adı çakışması ve
`joinedAt`. Test kancaları: `filePolicy` seçeneği, `shareUnavailable` (`503`). Sahte sohbet sunucusu `uploadFetch`'i (ikili
gövde, iptal işareti) ve `cutUpload` kesinti kancasını (`before`: istek sunucuya ulaşmaz; `after`: uygulanır, yanıt kaybolur)
taşır; `uploads` gördüğü her isteği yazar. Bilinçli farklar: sunucunun tamamlamadan sonraki içerik işi yoktur (parçalar
alınırken doğrulanır, "taranamadı"ya parça uyuşmazlığından düşülmez); hız ve pay G/Ç'si modellenmez.

## Aramalar (M5)

`docs/m5-plan.md` T1, T2, T6, T12, P10–P13; normatif metin `docs/protocol.md` "M5: aramalar, toplantılar, push". Arama
modülü ayrı bir giriştir (`@yanki/core/calls`, `createCallsClient(options)`), kendi boyut satırını taşır ve
`createChatClient` girişine hiçbir şey taşımaz; tarayıcıyı da medya kitaplığını da bilmez (M6'nın telefonu aynısını
kullanır). Düzey 5 üründe `m5-level5`'ten beri açıktır (`CLIENT_FEATURE_LEVEL` 5): düzeyi 5 olan ve `callsEnabled` duyuran
düğümde giriş kullanılabilir; düzeyi 4 olan düğümde etkin düzey 4'tür, giriş hiçbir istek göndermez ve hiçbir şey çalmaz, kartın
okuma kuralı M4'ünkidir. Web uygulaması girişin parçasını yalnız aramalar bağlantısına duyurulduğunda yükler. Seçenekler: `chat` (sohbet istemcisi: bağlantısı ve `sessionEnded`'ı), `baseUrl`, `fetch`, `getToken`,
`credentials`, isteğe bağlı `timers`, `clock` (monoton saat; varsayılan `performance.now()`), `random`, `logger`.

- **Tek resim.** `getState()` / `subscribe()`: `available` (sohbet istemcisinin etkin düzeyi, `ChatState.featureLevel`,
  yani `min(duyurulan, desteklenen)`, en az 5 ve son `Welcome`'da `callsEnabled`: motorun P12 kuralıyla aynı tek kapı;
  değilse hiçbir istek gitmez, hiçbir şey çalmaz), `limits`, `calls` (kişinin canlı aramaları ve üyesi olduğu
  konuşmalardaki canlı aramalar: T11'in bandı), `ringing` (şu an çalanlar, eskiden yeniye), `current` (bu cihazın içinde
  olduğu arama; `out` dolunca cihaz dışarıdadır: `ended`, `dropped`, `not-member`, `elsewhere`, `removed`, `signed-out`;
  `dismiss()` siler; aşağıda "Neden dışarıda").
  Her `CallView` çizmek için gerekeni hazır taşır: `ringing`, `silent` (K8), `here`, `elsewhere`, `canJoin`,
  `canCancel`, `canEnd`, `me` (kişinin kendi satırı). `missed` olayı kişinin satırı `MISSED` bitince bir kez gelir (P13).
- **İstemci kuralları.** Eski sürümlü ipucu yok sayılır, aynısı zararsızdır, biten arama bir mezar taşıyla hatırlanır
  (geç gelen eski ipucu onu geri getiremez). Bitmeden kişinin görüşünden çıkan aramayı da (konuşmadan çıkarılma: listede yok
  ya da okuma `404`) aynı sürümlü ipucu geri getirmez, ama onu yeniden gösteren bir okuma getirir: çıkarılıp yeniden eklenen
  kişi sürümü değişmemiş aramayı yine görür. Kişiye ait alanlar yalnız onları taşıyan ipucundan alınır. Zil kişinindir
  (P10) ve sunucunun verdiği süre, ipucunun geldiği andan monoton saatle sayılarak kendiliğinden biter; aynı sürüm bitişi
  öne alabilir, ileri alamaz; okumadan gelen bitiş `ringDeadline − serverTime`'dır. Koltuğu başka bir isteğin tuttuğunu
  söyleyen ipucu zili susturur ya da cihazı aramadan çıkarır (`elsewhere`). Her `Welcome`'dan sonra hemen, her
  `ResyncRequired`'dan sonra `[0, 1 sn]` içinde liste okunur (`refresh`, tek fonksiyon: ayrılmış `callList` seçimi
  buradan değişir). Kişinin kendisini ekleyen ya da çıkaran `MembershipChanged` de aynı okumayı aynı gecikmeyle yaptırır
  (art arda gelenler tek okuma): süren bir aramanın konuşmasına sonradan eklenen kişiye başka hiçbir şey aramayı söylemez
  (T11), çıkarılan kişinin de aramayı unutması gerekir. Okuma gönderilmeden tutulan ve listede olmayan arama kişi için bitmiştir
  (kişinin çalan satırıysa sonucu bir kez `GET /api/v1/calls/{id}` ile okunur: cevapsız arama bu cihazda da bildirilir).
  Çalma bitişini geçip onu kapatan ipucu beş saniye içinde gelmeyen arama (arayanınki dahil) bir kez okunur; bitmiş
  arama listeden düşer. Tanınmayan tür ya da durum
  çalmaz, arama bir kez okunur.
- **Neden dışarıda** (`current.out`). `ended` yalnız arama bittiyse, `elsewhere` yalnız koltuğu kişinin başka bir isteği
  tutuyorsa söylenir. Medyası uzun süre gittiği için koltuğu bırakılan kişi (P48: satırı `LEFT`, grup araması ya da toplantı
  sürüyor) `dropped` alır: yeniden katılmak kendi eylemidir (`join`). Aramanın konuşmasının artık üyesi olmayan kişi (P19;
  okuma `404`) `not-member` alır. Üç durum bunu tek başına söylemez ve önce arama okunur (`GET /api/v1/calls/{id}`; geçici
  hatada `locate`'in geri çekilmesiyle yinelenir): kişinin satırını `LEFT` gösteren ipucu (medya, okumanın yanıtıyla
  bırakılır: pencere o ana dek "yeniden bağlanıyor" der), listede olmayan arama (bağlantılı toplantı koltukla
  birlikte listeden çıkar, ama sürer) ve `locate`'in `409 seat_moved`'ı (koltuğu
  bu istek tutmuyor demektir, başka bir cihaz tutuyor demek değildir). Okuma sürerken `locating` doludur; koltuk duruyorsa
  hiçbir şey söylenmez. `dropped` kapatılmadan arama biterse ya da kişi başka cihazından katılırsa neden ona döner. Bire bir
  aramada bu okuma yoktur: koltuğu biten bire bir arama biter.
- **Rol ve ipucu (P50).** İpucu rol taşımaz ve giriş ipucu yüzünden aramayı okumaz: ipucundaki sürüm bütün aramanındır
  (başkasının her katılışı ve ayrılışı onu yükseltir, kişiye ipucu gitmez), bu yüzden "sürümü yeni, gösterdiği bir şey
  değişmemiş" kendi ipucu kişinin satırının değiştiğini söylemez; mesh onarımı her `JOINED` satırın sahibine ipucunu
  güncel sürümle yeniden gönderir. `current.call.role` (ve ona bağlı `canEnd`) aramayı taşıyan HTTP yanıtlarından gelir:
  koltuk alan istek, `locate` (T6: medya yeniden bağlanırken sorulur, yanıtı koltuğun rolünü taşır), `read`, `refresh` ve
  denetimlerin yanıtları. Toplantıda rolü değişen kişi bunu medya sunucusundan öğrenir: sunucu katılımcının üst verisine
  rolün adını ve aramanın o yazmadaki sürümünü yazar (`cohost:41`; her yazma bir değişikliktir), web'in medya
  sarmalayıcısı değeri okumadan değişikliği sayar ve toplantı görünümü kişinin arama listesini `refresh` ile bir kez
  okur (P53). Kendi her medya oturumu bağlandığında da (pencerenin ilki, kütüphanenin tam yeniden bağlanması, yeni çift)
  bir kez okur, çünkü oturum yokken yazılan üst veri ona ulaşmaz. Bu okuma `GET /api/v1/calls`'dur (kural 6'nın listesi:
  her arama kişinin koltuğu ve rolüyle, katılımcı listesi yok), toplantının büyüklüğü ne olursa olsun aynı boydadır;
  ortak sahibin denetimleri için kişileri toplantı görünümü kendisi `read` ile okur. Bir medya düğümünün yeniden
  başlaması bu yüzden o düğümdeki her katılımcıya bir liste okuması yaptırır (T6'nın `locate`'ine ek olarak). Gösterilen
  rol hep okumanındır, üst verinin değil.
- **`refresh()`** (P53) kişinin arama listesini hemen okur (`GET /api/v1/calls`, `Welcome`'dan sonraki okumanın aynısı:
  listede olmayan tutulan arama biter, geçici hatada aynı geri çekilmeyle yinelenir); hiç atmaz.
- **İstekler** (`start`, `createMeeting`, `accept`, `decline`, `cancel`, `leave`, `end`, `join`, `read`, `mute`,
  `remove`, `setCohost`) hiç atmaz: `CallResult` döner; ret `CallProblem`'dır (`answered-elsewhere`, `ended`,
  `removed`, `full`, `media-unavailable`, `rate-limited`, `ring-not-allowed`, `not-found`, `forbidden`, `network`,
  `unavailable`, `failed`). Koltuk isteği kimliği koltuk başına bir kez üretilir; yanıtı kaybolan istek aynı kimlikle
  yinelenir (yanıt yok ya da `5xx`: iki kez, 0,5 ve 1 sn sonra; `network` dönerse kullanıcının sonraki denemesi de aynı
  kimliği kullanır). Cihaz aynı anda tek aramadadır: önceki arama ancak başka bir aramada koltuk
  verildikten sonra bırakılır (reddedilen ya da yanıtı kaybolan istek bir şey kaybettirmez; yanıt aynı aramayı gösterirse
  ayrılış gönderilmez).
- **Medya kapısı** (`attachMedia(port)`; `CallMediaPort`: `connect({url, token})`, `disconnect()`). Kitaplığın bildirdiği
  `mediaSignal('lost' | 'back' | 'reconnecting' | 'gone' | 'closed')`'dur; her sinyalin anlamı ve sarmalayıcının onu
  ne zaman verdiği:
  - `lost`: sinyal bağlantısı koptu, kitaplık deniyor (kitaplığın "sinyal yeniden bağlanıyor"u). Kopukluk iki saniye
    sürerse `locate` sorulur ve durum sürdükçe üç saniyede bir yinelenir; aynı adres beklemektir, başka adres yeni
    çiftle `connect`'tir.
  - `reconnecting`: kitaplık tam yeniden bağlanmaya başladı; `locate` hemen sorulur, kural `lost`'unkiyle aynıdır.
  - `back`: sinyal yeniden çalışıyor; sorma biter (verilmesi gereken bir çift yoksa). Yeni bağlantı için `back`
    beklenmez: çiftin verilmesi sormayı bitirir, kural yeni bağlantının kendi sinyalleriyle yeniden başlar.
  - `gone` (P40 a): bu bağlantı bitti ve kitaplık yeniden denemeyecek, koltuğun ne olduğu ise belli değil. Sarmalayıcı
    bunu sunucunun bağlantıyı düşürdüğü her nedende verir (odadan çıkarıldı, oda silindi, sunucu kapanıyor; webinar'da
    geri alınan kişi P28 ve hızlı yeniden başlayan düğüm P29 böyle görünür), reddedilen ya da 15 sn'de bağlanamayan
    katılmada ve kitaplığın kendi denemelerinden vazgeçmesinde; tek istisnası aşağıdaki `closed`'dur. Giriş `locate`
    sorar ve dönen ilk çifti **adresine bakmadan** kapıya verir (bir bildirime tek çift: art arda gelen iki bildirim de
    tek soru ve tek çifttir); çift verilene ya da aramanın durumu kişinin dışarıda olduğunu söyleyene dek (`409
    call_ended`, `409 seat_moved`, `403 call_removed`, `404` ya da ipucu) üç saniyede bir sormayı sürdürür; `503
    media_unavailable` ve `429` aramanın sonu değildir. Geri çevrilen soru (`503`, `429`, yanıt yok, başka `5xx`)
    geri çekilmeyle yinelenir: 3 sn, her seferinde iki katı, en çok 30 sn, her bekleme ±%20 sapmalı (medyası aynı anda
    giden istemciler adım adım sormasın); ilk yanıtla aralık yeniden üç saniyedir. Bu kural `lost` ve `reconnecting`
    sırasındaki sorular için de geçerlidir; geri çekilmeyi bekleyen soruyu yeni bir `gone` öne almaz.
    Soru hemen gider ama bir öncekinden en az bir saniye sonra:
    geri almadan sonraki iki saniye boyunca reddedilen belirteç saniyede bir yeniden istenir; bir `gone`'un ardından
    verilen çiftin bağlantısı art arda üç kez beş saniye içinde giderse sorular üç saniyelik olağan aralığa döner.
  - `closed`: bu cihaz dışarıda (aynı kimlikle başka bir cihaz odaya girdi: koltuk taşındı). Arama okunur; okuma
    koltuğu hâlâ bu cihazın isteğinde gösterirse `gone` gibi işlenir. Kişinin kendi ayrılışı ve yeni çift için eski
    odanın bırakılması hiçbir sinyal üretmez.

  Bir çift başka bir kapıya verilmişken bağlanan kapı (aynı arama için yeniden açılan pencere) yeni bir çift alır.
  Başka bir aramada koltuk verildiğinde bağlı kapı önceki aramanındır (penceresi açık ya da neden dışarıda olduğunu
  söylüyor): yeni aramanın çifti ona verilmez, yeni pencerenin kapısını bekler (tek koltuğa tek çift).
  Belirteç saklanmaz ve günlüğe yazılmaz: kapıya hemen verilir; kapı bağlanmadan gelen çift en çok 20 sn tutulur,
  sonra belleğden atılır; kapı sonradan bağlanınca, bir çift kapıya verilene dek `locate` (başarısızsa yukarıdaki
  geri çekilmeyle) sorulur.
- **Bu cihazın araması** (`current`). `via` koltuğun nasıl alındığıdır: `ring` (kişi "ara" ile başlattı), `answer`
  (zili yanıtladı), `join` (süren aramaya katıldı ya da koltuğu buraya getirdi), `meeting` (toplantı başlattı ya da açtı);
  çalan arama (`ring`, `answer`) hemen bağlanır, katılmadan önceki denetim ötekiler içindir (P40 c). `beganAt`, aramanın
  başladığı an (`answeredAt`, yoksa `startedAt`) girişin tekdüze saatinde (`clock`, varsayılan `performance.now()`):
  her HTTP yanıtının `serverTime`'ından hesaplanır, yanıtın yolda geçirdiği süre kadar geç kalabileceğinden en erkeni
  tutulur; süre `clock() − beganAt`'tir ve cihazın duvar saatine bağlı değildir (P40 b). İpucu taşımadığı için ilk HTTP
  okumasına dek yoktur.
- **Oturum biterse arama biter** (T12): `sessionEnded` ya da bağlantının kalıcı kapanışı zili ve medyayı durdurur,
  istek göndermez (koltuğu sunucu çıkarır, P1). Çıkışta ve sekme devrinde uygulama `dispose({ leave: true })` çağırır:
  önce aramadan ayrılır (en çok 3 sn bekler), sonra durur.
- **Motorun tek değişikliği** (P12): düzey 5'ten, kişinin kendi `MESSAGE_KIND_CALL` mesajı okuma imlecini ilerletmez
  ve mention sayacını sıfırlamaz (yine kendi mesajıdır, okunmamış sayılmaz).
- **Arama kartı mağazada** (T10, P15). `StoredMessage.call` (`StoredCallCard`): `callId` (küçük harf), `kind`
  (`CallKind` değeri), `outcome` (`CallOutcome` değeri; ikisinde de 0, bu yapının tanımadığı sonraki bir düzeyin
  değeridir), `startedAt` (sunucu saati, ms; kaynak taşımadıysa 0), `durationSeconds` (yalnız arama sürmüşse). Mesajın
  girdiği her yol aynı eşlemeden geçer (`messageFromProto`: canlı çerçeve, geçmiş, değişiklikler, thread sayfası ve kökü,
  eşitlemenin doldurması); bellek ve IndexedDB deposu onu olduğu gibi saklar. Depolama sürümü v3 kalır, göç yoktur:
  alan eklemelidir. Kart şu durumlarda yoktur: silinmiş kart (silme `call`'ı boşaltır, `kind` kalır) ve bu alandan önce
  yazılmış satır; arayüz ikisini düz bir "arama" satırı olarak çizer. Çekirdek karttan metin üretmez (önizleme ya da
  bildirim metni de kurmaz); gövdesi olmayan kartın `displayBody`'si boş dizgedir, metni web paketi yazar.

**Başvuru sunucusu ve sahte.** `REFERENCE_FEATURE_LEVEL` 5'tir. Aramalar `reference-calls.ts`'tedir: durum makinesi,
yarışlar, iki ipucu, koltuk, `locate` ve oda taşıma (`setMediaNodeHealthy`), bağlantılı toplantı, sahip denetimleri,
kart, `ring-expire`, `media-event`, yeniden duyuru (`reannounceCalls`) ve iptal edilen oturumun koltuğu. Çalma bitişini
geçmiş satırı bulan her yazma (başlatma, kabul, katılım, `locate`, ret, iptal, ayrılış, herkes için bitirme, medya olayı,
oturumun bitişi) önce bitişi uygular; bitişte ya da sonra gelen ret ve çalan satırdaki ayrılış satırı `MISSED` bulur ve
hiçbir şeyi değiştirmez (P17). Okuma bitişi uygulamaz. LiveKit, arama istek kovası ve mutabakat modellenmez. Arayüz
testleri için `@yanki/core/testing/calls` (`FakeCallsClient`): zil, biten zil, konuşmada süren arama, kaybedilen koltuk
ve her ret sahnelenir; istekler kaydedilir. Sahtede çalan satırdaki ayrılış ret gibi işler; zili süresi dolan ya da
arayanın vazgeçtiği aramanın sonraki reddi ya da ayrılışı bir şey değiştirmez, bugünkü durumu döner. Aynı kimlikle yeniden
sahnelenen arama yeniden canlıdır.

## `@yanki/hooks`: bellekte tutulan zaman çizelgesi pencereleri

`useTimeline`'ın penceresi (`TimelineWindow`) çekirdeğin dışında, kancalardadır; mesajları `messageViews()` ile yerel depodan
okur ve `messagesVersion` artınca yeniden okur. Plan-v1 §6'nın "bellekten kanal geçişi" satırı için son açılan konuşmaların
pencereleri bellekte kalır (`hooks/src/keptTimelines.ts`, `m3-web-switch2`): istemci başına en çok 50 pencere, en uzun süredir
kullanılmayan önce gider. Kanca bir pencereyi bıraktığında (başka konuşma, ekran kapanır) pencere yalnız deponun şu anki
hâlini gösteriyorsa tutulur: satırları konuşmanın şimdiki `messagesVersion`'ında baştan sona okunmuş, kuyruğu (`outbox`)
okunduğu andakiyle aynı, bekleyen bir yeniden okuma ya da onay bekleyen gönderim yok, pencere en yeni mesaja uzanıyor (bir
atlamada ya da kopuk aralıkta, aşağıda bırakılmış satırlarla kalmamış).

Tutulan pencere aboneliği olmayan, iş yapmayan bir nesnedir. Önbelleğin kendisi bir şey tuttuğu sürece depoya tek bir dinleyici
bağlar ve konuşması değişen pencereyi atar: `messagesVersion` ya da kuyruk değişti (yeni, düzenlenen, silinen mesaj, tepki,
thread özeti, delik doldurma, gönderimin onayı ya da hatası), konuşma depodan çıktı (ayrılma, silinme, motorun `reset`'i) ya da
deponun kullanıcısı değişti. İstemci değişince (oturum kapatma, başka hesap) önbellek onunla gider; okunamayan konuşma depodan
çıktığı için önbellekten de çıkar. Okunmamış sayısı ve okuma imleci pencerenin içinde değildir: açılış yerini ekran her açılışta
yeniden seçer.

Pencere yalnız konuşma en yeni mesajlarda açılacaksa (`start` `latest`: okunmamışta ya da bir `seq`'te açılış her zaman
depodan yerleştirilir) ve önbellekten alındığı anda deponun hâli hâlâ aynıysa kullanılır. Kullanılırken kendi satırlarından
en yeni mesajlara yeniden yerleştirilir, depodan yerleştirmenin vereceği satırlarla: canlı pencerenin en yeni sayfası
(`pageSize`), atlama ve vurgu yok, liste sonda açılır, görülen `seq` sıfırlanır. Sayfa kısa kalıyor ve altında mesaj
olabiliyorsa ya da sayfanın bir satırı canlı pencerenin dışındaysa pencere kullanılmaz. Bir fark kalır: geçmişin başını
sunucudan zaten öğrenmiş kısa bir konuşmada pencere kendi `hasOlder`'ını (`false`) korur, ilk anlık görüntü geçmişin başını
hemen gösterir; ilk açılış bunu kısa bir yükleme başlığından sonra gösterir. Kullanılan pencere ilk anlık görüntüsünde
satırlarıyla gelir, depoyu yeniden okumaz; başladıktan sonra her pencere gibi depoyu izler. Pencere işleme (render) sırasında
önbellekten alınır, aboneliği ise efektte kurulur: arada (React geçişi bunları birkaç WebSocket çerçevesi ayırabilir) bir
değişiklik gelirse ilk işleme alındığı andaki satırları gösterir ve pencere başlarken değişikliği yeniden okur (bir işleme
sonra). Bugünkü yerleştirmenin okuması ile aboneliği arasındaki yarışla (`changedWhilePlacing`) aynı türdendir. Thread
panelinin penceresi tutulmaz. Ölçüsü `clients/tools/web-perf` (`--split` geçişin dökümünü verir).

**Ekranın pencereye bıraktığı durum** (`Timeline.listState`, `m3-web-switch3`). Pencere ekran için tek bir kutu taşır; içini
kancalar okumaz, pencereyle birlikte tutulur ve atılır: tutulan pencereyi yeniden kullanan geri dönüş kutuyu bulur, öteki her
açılış yeni ve boş bir kutu alır. Web uygulaması konuşmadan ayrılırken sanal listenin ölçtüğü satır boylarını oraya koyar
(`apps/web/src/features/timeline/keptList.ts`): satırlar (aynı girdi nesneleri, ya da geri dönüşün yeni sayfası onların en
yeni kısmıysa o kısım), satırın boyunu değiştiren öteki girdiler (okunmamış ayracı, atlama hedefinin işareti, M3 parçaları,
kuyruktaki gönderimin çevrimdışı hâli, hata notu), sayfanın görünüşü (belge kökünün öznitelikleri: tema, dil; yakınlaştırma)
ve listenin kutusu (genişliği, yazı boyu) o anki gibiyse liste bu boylarla kurulur, ilk gözleminde sonuna yerleştirilir ve
satırları orada, o kare boyanmadan çizer. Biri farklıysa liste ilk açılıştaki gibi ölçer. **Saklanan boy olmayan her
yerleştirme** (ilk açılış, atlama, en yenilere dönüş; `m3-web-open`, `measuredOpen.ts`) aynı yoldan kurulur: açıldığı yerin
çevresindeki satırlar listenin kutusuyla aynı bir kutuda bir kez, boyanmadan çizilir ve ölçülür (ekranı kaplamıyorlarsa aynı
adımda daha fazlası), liste bu boylarla kurulur ve ilk gözleminde yerleşir: en yeni mesaj altta, ilk okunmamış üstte,
atlama hedefi ortada. Kütüphanenin kendi yerleşimi (liste başlangıç konumuna varana kadar `visibility: hidden`, dört kare ve
150 ms'lik bir bekleme) kullanılmaz; yerleşim düzeni olmayan ortamda (kutunun yüksekliği 0) liste yine kendisi ölçer. Kutu bir kez okunur (geri dönüş onu
boşaltır, ayrılış yeniden doldurur); satırları pencereninkilerdir, kendi payı ölçülen boylardır. Ölçülen ağırlık birkaç kB
değildir: `web-perf --split`'in yığın satırı (açılan konuşma başına, GC sonrası) bununla 139–149 kB, öncesinde 109–134 kB
okudu; tutulan pencere başına yaklaşık 10–35 kB fazla, elli pencerede en çok yaklaşık 1,8 MB. Farkın dökümü çıkarılmadı;
bir payı sanal listenin boy aralıklarıdır (eşit boylu ardışık satırlar için bir aralık, çeşitli satırlı 200 satırlık
pencerede yüzlerce).

**Açık pencerenin altında kalan satırlar** (P20 (gm)). Konuşma açıkken motor büyük bir boşluğu atlarsa (uzun uyku ya da uzun
çevrimdışılık; en yeni sayfa su işaretinin çok üstünden başlar, `H` onun altına çıkar) ya da görünürlük sınırı yükselirse
pencerenin satırları hiçbir tutulan aralıkta kalmaz. Yeniden okuma bunu görür: hâlâ tutulan satırlar kalır, altındakiler
düşer (geçmiş olmuşlardır, yukarı kaydırma onları yeniden okur). Okuyucu düşecek satırların üstündeyse onlar kalır,
tutulanlar gider (aralarında atlanan boşluk vardır) ve pencere aşağıdaki gibi en yeniye uzanmaz. Satırların hepsi dışarıda kaldıysa ve pencere en yeni mesaja
uzanıyorduysa, liste son satırı gösteriyorken (ya da henüz ne gösterdiğini söylemediyse) pencere en yeni mesajlara yeniden
yerleştirilir: okuyucu zaten en yenideydi. Yukarı kaydırmış okuyucu yerini korur; pencere artık en yeniye uzanmaz
(`hasNewer`), liste "Yeni mesajlar var" düğmesini gösterir ve `loadNewer` pencereyi en yeni mesajlara yerleştirir.

**Okundu: açılış yeri ve okuma raporu** (P20 (ha) (1) ve (2), `m3-web-read`). Okunmamışı olan konuşma (`start`
`unread`) başkasının silinmemiş ilk okunmamış kök mesajında açılır ((bw)), o mesaj ne kadar gerideyse de. Arama okuma
imlecinden (görünürlük sınırının altından değil) yukarı yürür: önce cihazda tutulan satırlar, sonra sunucunun geçmişi
sayfa sayfa (`loadAround`: önce imlecin çevresi, sonra 100'er `seq`'lik yeni sayfalar; geçmiş sayfası yanıtları da
sayar). Her adım ya yukarı ilerler ya da aramayı bitirir: aralık büyümüyor ve sunucu "daha var" diyorsa aynı sayfa yeniden
okunmaz. İmleç binlerce `seq` gerideyse istek sayısı yaklaşık `uzaklık / 100 + 2`'dir. Arama sürerken pencere
yerleşmemiştir (`loaded` `false`, ekran yükleniyor gösterir). En yeni mesaja kadar böyle bir mesaj yoksa (okunmamışın
hepsi yanıt, kullanıcının kendi mesajı ya da silinmiş satır) pencere en yeni mesajlarda açılır; bu tek durumdur. Sunucu
okunamazsa (ağ gitti) pencere cihazın tuttuğu en yeni mesajlarda açılır ve orada görülen hiçbir şey okuma imlecini
taşımaz: arada gösterilmeyen mesajlar vardır. Bağlantı yeniden açılınca arama yeniden yapılır ve pencere bulduğu yere
yerleşir; tutma ayrıca bir atlamayla, en yeniye uzanmayan bir pencereden en yeniye dönüşle (sondaki pencerede "en yeniye"
yeniden yerleştirmez) ve konuşmanın bir sonraki açılışıyla kalkar. Tutma sürerken görülenler sonradan da imleci taşımaz.
Kullanıcının kendi kök mesajı imleci sunucuda her zamanki gibi taşır (protokol). Canlı pencerede `W`'nin üstünde delik
varsa (`lastSeq > W`) arama `W`'den sonraki sayfayla önce deliği doldurur, sonra `W`'nin üstünde bir kök seçer ya da
"yok" der; `W`'yi yükseltmeyen bir doldurma aramayı "bilinmiyor" olarak bitirir.

Okuma raporu görülen en yüksek kökün `seq`'idir; okuyucu konuşmanın sonundaysa kesintisiz su işareti `W`'dir (protokol:
ana görünüm sondayken `MarkRead{seq: W}`, yanıtlar da okunmuş sayılır). "Sonunda" üç koşuldur: pencere en yeni mesaja
uzanır, en yeni satırı görüldü (ekranda bütünüyle, sayfa okunabilirken) ve satırları görünümün şimdiki `messagesVersion`'ında
okunmuştur (bekleyen yeniden okuma yok: `W`'nin altında satırlara girmemiş bir kök kalmaz). `W` görünümdedir
(`ConversationView.seqWatermark`). Rapor, ekranın yeni bir bildirimini beklemeden her yeniden okumanın sonunda da
denenir: sondaki okuyucuya pencere dışındaki bir köke yanıt gelince satırlar değişmez ama imleç yeni `W`'ye gider. İmleç `W`'ye ulaşınca motor bahsetme sayacını sıfırlar (T4), en yeni `seq`'i yanıt
olan konuşmada da. Thread paneli imleci taşımaz.

## Sonra

- **Ağ farkındalığı:** `Platform.network` bağlanınca çevrimdışıyken boşuna deneme yapılmaz.
- Çoklu sekme ve Web Worker içinde depolama M3 ve sonrasıdır.
