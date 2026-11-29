# Yük ve ölçüm araçları: ölçü tanımları (taslak)

Durum: taslak (`m2-contracts-protocol`). Bu bölüm `docs/m2-plan.md` §1.3'teki her sayının **neyle, hangi saatle, nereden
nereye** ölçüldüğünü tanımlar; araçların kendisi (`yanki-wsload` v1, `Yanki.Seed`, kaos sürücüsü, `chat-probe`) ve kullanım
kılavuzu `m2-loadtools` ve `m2-e2e` tarafından bu belgeye eklenir. Koşu koşulları ve kayıt kuralları `docs/m2-plan.md` §6'dadır;
sayılar `docs/m2-measurements.md`'ye yazılır. Tanımlar burada bir kez yazılır; araç ve rapor onları değiştirmez, ancak lider değiştirir.
`yanki-wsload` v1, `Yanki.Seed` ve kayıp denetimi bölümleri belgenin sonundadır (`m2-loadtools`).

## Ortak kurallar

- **Saat.** Süreler aynı host'un monoton yüksek çözünürlüklü saatiyle ölçülür (`Stopwatch.GetTimestamp`, Windows'ta QPC; aynı
  makinedeki süreçler arasında karşılaştırılabilir). Duvar saati (UTC) yalnız SQL'deki zamanlarla (`created_at`,
  `cluster_nodes.heartbeat_at`) eşleştirme gereken yerde kullanılır; her olay iki saatte de damgalanır.
- **Amaçlanan an.** Üreteç açık döngüdür: her gönderimin ve isteğin planlanmış bir anı (`t_intended`) vardır ve süreler oradan
  başlar, gerçek gönderim anından değil (koordineli ihmal yok). Gönderilen mesaj `t_intended`'ı ve koşu kimliğini taşır:
  `metadata = {"wsload":{"run":"<koşu>","t":"<QPC tick>","n":<sıra>}}` (gövdede değil; `maxMetadataBytes` içinde).
- **Histogram.** Her süre bir histogramda toplanır (en az 3 anlamlı basamak, 1 µs – 60 sn); p50, p99, p99,9 ve en büyük değer
  raporlanır. Isınma dışarıda kalır.
- **Isınma ve kararlı durum.** Isınma: ilk bağlantıdan, hedef bağlantı sayısına ulaşılıp hedef trafik hızının başladığı andan
  sonraki 2 dakikaya kadar. Kararlı durum bunu izleyen ve en az 20 dk süren penceredir; bütün sayılar bu pencereden.
- **Geçerlilik.** Bir koşu yalnız şunların hepsi sağlanırsa geçerlidir; değilse sayı kaydedilmez, "geçersiz" ve nedeni yazılır:
  üreteç doymamış (aşağıda), port tükenmesi hatası 0, ulaşılan hız hedefin ±%1'i içinde, kararlı durum ≥ 20 dk.
- **Üreteç doygunluğu.** Zamanlayıcı gecikmesi = gerçek gönderim anı − `t_intended`. p99'u 5 ms'yi aşarsa ya da üreteç süreci
  işlemcisinin ortalaması kendisine ayrılan çekirdeklerin %80'ini aşarsa üreteç doymuştur.
- **Belirteçler** (T12): ortam değişkenindeki koşu sırrı ile kullanıcı sırasından türetilir; hiçbir dosyaya, loga ya da rapora
  yazılmaz. Raporlar host, etki alanı, kullanıcı ya da adres adı taşımaz.

## Teslim yolu

Her teslim yoluna göre sayılır. Yol, istemcinin gördüğünden belirlenir: olay çerçevesindeki isteğe bağlı `path` alanı
(`DeliveryPath`) canlı yolda yoktur, diğer yollarda yolu adlandırır (`docs/protocol.md` "Abonelik ve teslim").

| Yol | Nasıl tanınır |
|---|---|
| canlı | `MessageAppended`/`MessageChanged`, `path` yok, oynatma penceresi dışında |
| sıralayıcı doldurma | `path = DELIVERY_PATH_GAP_FILL` |
| yakalama | `path = DELIVERY_PATH_CATCH_UP` |
| oynatma | `path = DELIVERY_PATH_REPLAY` |
| yeniden yayın | `path = DELIVERY_PATH_REBROADCAST` |
| HTTP doldurma | geçmiş (`afterSeq`) ya da değişiklik sayfasından gelen ve daha önce başka yoldan gelmemiş `(conversationId, seq)` |

Aynı `(conversationId, seq)` birden çok yoldan gelirse **ilk** geliş sayılır; sonrakiler "tekrar" olarak ayrıca sayılır.

## §1.3 madde 3: yük (tek düğüm)

| Sayı | Ölçen | Başlangıç | Bitiş | Not |
|---|---|---|---|---|
| Bağlantı sayısı (15k) | üreteç | — | — | `Welcome` almış ve kapanmamış bağlantılar, saniyede bir örneklenir; kararlı durumdaki **en küçük** değer raporlanır |
| Fan-out p99 (< 150 ms) | alıcı üreteç | gönderenin `t_intended`'ı (metadata'dan) | alıcıda çerçevenin JSON çözümlemesinin bittiği an | iki dağılım: bütün teslimler; mesaj başına en yavaş alıcının süresi. Yalnız canlı yol; başka yol ayrı raporlanır |
| send→ack p99 (< 30 ms) | gönderen üreteç | `t_intended` | eşleşen `Ack`'in çözümlemesinin bittiği an | `RATE_LIMITED` ve hata yanıtları ayrı sayılır, süreye girmez |
| 0 `ResyncRequired` | üreteç | — | — | her tür (`full` ve konuşma kapsamlı) sayılır |
| 0 kuyruk taşması | sunucu | — | — | `yanki.realtime.frames{direction="dropped"}` ve taşma sayacı; koşu sonunda süreç içi dinleyiciyle rapora dökülür (§6) |
| 0 `RATE_LIMITED` | üreteç | — | — | WS `Error{RATE_LIMITED}` ve HTTP 429 |
| Ulaşılan hız (±%1) | üreteç | kararlı durum başı | kararlı durum sonu | `Ack` almış gönderim sayısı / pencere süresi; hedef 1k üyeli kanala 200 msg/s + arka plan sohbet hızı ayrı ayrı |
| Canlı yol dışı ilk geliş (≤ %0,01) | üreteç | kararlı durum başı | kararlı durum sonu | amaçlanan gönderim anı kararlı pencerede olan mesajların alıcı başına ilk gelişleri; canlı yol (oynatma penceresinde canlı gelen dahil) dışından gelenlerin payı on binde biri aşarsa koşu başarısızdır (`delivery.steadyOffLiveShare`). Yalnız dalgasız ve `--allow-resync`'siz (kaossuz) koşuda denetlenir: gecikme yalnız canlı yoldan ölçüldüğü için kayıplı bir canlı yol başka türlü iyi bir p99 ile geçerdi |

## §1.3 madde 4: kaos (süreç öldürme)

- **`t_kill`**: kaos sürücüsünün `TerminateProcess` çağrısından hemen önce aldığı zaman damgası (QPC ve UTC). Sürücü, sürecin
  gerçekten çıktığı anı da kaydeder.
- **Etkilenen istemci**: `t_kill` anında öldürülen düğüme bağlı olan her istemci (üreteç bağlantıları ve kanaryalar).
- **Öldürme penceresi**: `[t_kill, t_recovered]`. `t_recovered` = öldürülen süreç yeniden başlamış, `cluster_nodes`'ta canlı,
  mesh bağlantıları kurulmuş **ve** aşağıdaki üç ölçüt sağlanmış. Sonraki öldürme `t_recovered`'dan sonradır.

| Sayı | Ölçen | Başlangıç | Bitiş |
|---|---|---|---|
| Yeniden bağlanma (≤ 5 sn, her etkilenen istemci) | istemci (üreteç, kanarya) | `t_kill` | `Welcome` alındı; Hello `since`/`sinceRev` taşıdıysa `ReplayComplete` de alındı |
| `/sync` uzlaşması (≤ 15 sn, ayrı raporlanır) | istemci | `t_kill` | yeniden bağlanmadan sonraki ilk `/sync` yanıtının son baytı |
| 10 sn teslim | koşu sonu denetimi | — | — |

**10 sn teslim** tanımı: SQL'den koşu durulduktan sonra okunan her mesaj için, `created_at ≤ t_kill` (UTC) olanlar —
ölen düğümün son saniyesinde commit ettikleri dahil — her alıcıya `t_kill + 10 sn`'den önce **bir yoldan** ulaşmış olmalıdır;
`created_at > t_kill` olanlar her alıcıya kendi `created_at`'inden 10 sn içinde. Alıcı = mesajın `seq`'i için görünürlüğü olan
üyeler (K7), konuşmaya o anda üye olanlar. Rapor, ölen düğümün son saniyede commit ettiği mesajların hangi yoldan ulaştığını
ayrıca gösterir.

**10 sn sınırının kapsamı**: sınır (a) hayatta kalan düğümlere bağlı alıcıları, bütün konuşmalarında, ve (b) yeniden bağlanan
istemcileri yalnız yeniden bağlandıkları Hello'nun resume kümesindeki (`since ∪ sinceRev`) konuşmalarda kapsar. Yeniden bağlanan
istemcinin resume kümesi dışındaki konuşmaları 10 sn sınırına değil, yeniden bağlanmadan sonraki `/sync` uzlaşmasının sınırına
(≤ 15 sn, yukarıdaki tablo) tabidir; bu konuşmaların teslimi ayrı raporlanır.

**Pencere dışı canlılık**: öldürme pencereleri dışında hayatta kalan düğümler arasındaki teslimler canlı yoldandır. Bu aralıklarda
koşu şu durumlardan biri olursa başarısızdır: yakalama (`CATCH_UP`) sayısı sıfırdan büyük; HTTP doldurma sayısı sıfırdan büyük;
düğümün SQL'den boşluk doldurması (`GAP_FILL`, T2) bu aralıklardaki teslimlerin on binde birini (%0,01) aşıyor. Oran, aynı
aralıklardaki `GAP_FILL` teslimlerinin bütün teslimlere (her yol, ilk gelişler) bölümüdür.

**Kayıp ölçütü** (§1.3): SQL'deki `(conversation_id, seq, id)` kümesi, her alıcının üyesi olduğu konuşmalar için alıcının
durumuyla `id` üzerinden karşılaştırılır; eksik ve çift ayrı sayılır, ikisi de 0 olmalıdır.

## §1.3 madde 5: veri

| Sayı | Ölçen | Başlangıç | Bitiş | Not |
|---|---|---|---|---|
| Geçmiş p99 (< 50 ms) | HTTP üreteci (açık döngü 500 istek/sn) | `t_intended` | yanıt gövdesinin son baytı | imleçsiz son sayfa ve `beforeSeq` sayfaları; soğuk ve sıcak önbellek ayrı; soğukta istek başına fiziksel okuma |
| `/sync` p99 (< 100 ms) | HTTP üreteci | `t_intended` | yanıt gövdesinin son baytı | iki hız: periyodik uzlaşma (bağlantı sayısı / 10 dk) ve madde 4'ün yeniden bağlanma dalgası (etkilenen istemci / 8 sn jitter penceresi); üyelik sayısı en yüksek onda birlik kullanıcı dilimi ayrıca |

**Soğuk önbellek** = koşudan önce `CHECKPOINT` + temiz arabellek (`DBCC DROPCLEANBUFFERS`), her istek ayrı bir konuşmaya
(§6). Veri boyutu, dağılımı, sayfa doluluğu ve indeks derinliği her koşuyla kaydedilir.

## Kayıt

Her sayı `docs/m2-measurements.md`'de §6'nın koşullarıyla durur: makine sınıfı (ad yok), işlemci maskeleri, SQL sürümü ve
bellek sınırı, veri boyutu, `ws`/`wss`, güç planı, VM'lerin durumu, önbellek durumu, koşu süresi. En az üç koşu; en kötüsü
raporlanır. Yapılamayan ölçüm "yapılamadı" ve nedeniyle yazılır; tahmin sayı olarak yazılmaz. CI'da zamanlama iddiası yoktur.

## Araçlar (`m2-loadtools`)

İki araç `server/tools/` altındadır ve ürün değildir: `yanki-wsload` (yük üreteci) ve `yanki-seed` (tohumlama, oturumlar, yedek,
kayıp denetimi). İkisi de koşu sırrını `YANKILOAD_RUN_SECRET` ortam değişkeninden okur (en az 32 karakter, varsayılanı yoktur;
ad bilerek `YANKI_` ile başlamaz, sunucu o öneki kendi yapılandırmasına eşler). Kullanıcı sırası `o`'nun oturum belirteci
`base64url(HMAC-SHA256(sır, "yanki-load-session/v1/" + o))`'dur (`server/tools/Shared/LoadSessionTokens.cs`): sunucunun verdiği
belirteçle aynı biçim, yani sunucuda özel bir yol yoktur. Belirteç yalnız bellekte üretilir; tohumlama yalnız özetini
(`sessions.token_hash`) yazar, üreteç onu `Hello` ve `Authorization: Bearer` içinde gönderir; hiçbir dosyaya, loga, rapora ya
da ledger'a girmez. Çıktılarda kullanıcı yalnız sırasıyla ve kimliğiyle görünür; host, etki alanı, adres ve bağlantı dizesi
yazılmaz (kaynak adresleri raporda yalnız sıra numarasıyla).

Hiçbir araç LocalDB varsaymaz: SQL örneği bağlantı dizesinden gelir (500M koşusu laboratuvarın SQL Server 2022'sinde, K3).
Hiçbiri sistem ayarı değiştirmez (zamanlayıcı çözünürlüğü, geçici port aralığı, güç planı yok; T12).

### `yanki-wsload` v1

```bash
cd server
export YANKILOAD_RUN_SECRET=…              # tohumlamadaki sır
dotnet tools/Yanki.WsLoad/bin/Release/net10.0/yanki-wsload.dll \
  --endpoints ws://127.0.0.1:8080/ws --users 15000 --ramp 500 --source-addresses 127.0.0.1-127.0.0.4 \
  --fanout-channel load-1k-0 --fanout-rate 200 --chat-rate 500 \
  --warmup 2m --duration 20m --report wsload.json --ledger wsload-ledger.json
```

Seçeneklerin tamamı `--help`'tedir. Kipler birleştirilebilir: trafik verilmezse **boşta tutma**; `--chat-rate` istemcilerin
DM ve gruplarında **sohbet**; `--fanout-channel/--fanout-rate` büyük kanala **fan-out**; `--reconnect-at` **yeniden bağlanma
dalgası**; `--http-rate` **HTTP kipi** (geçmiş ve `/sync`, madde 5). Her sanal istemci tohumlanmış bir kullanıcıdır
(`--user-offset` … `+--users − 1`) ve aynı anda tek bağlantı tutar.

**Zaman çizelgesi.** Rampa: istemciler `--ramp`/sn hızla bağlanır; her biri `Welcome`'dan sonra soğuk başlangıç `/sync`'ini
okur (konuşma listesi, su işaretleri `W0 = lastSeq`, sohbet hedefleri olarak en son etkin `--chat-targets` DM ve grup, fan-out
kanalı başlığıyla). Rampa bitince (en çok 2 dk) trafik 1 sn sonra başlar; ısınma `--warmup`, kararlı durum `--duration`; sonra
akışlar durur, `--settle` kadar teslimler beklenir; yanıtı gelmemiş gönderim kalırsa pencerenin son gönderiminin 15 sn'si
dolana kadar daha beklenir ve kalanlar `timeouts`'a sayılır; sonra istemciler `Bye` ile kapanır. Bir mesajın hangi pencereye ait olduğuna
amaçlanan anı karar verir: kararlı durumda amaçlanmış bir mesajın geç teslimi de sayılır.

**Açık döngü.** Her akışın amaçlanan anları `başlangıç + k / hız`'dır; ayrı bir iş parçacığı en yakın anı yüksek çözünürlüklü
bekleme zamanlayıcısıyla (Windows 10 1803+, sistem ayarı değiştirmez; yoksa 1 ms uyku + kısa dönme) bekler ve gönderimi
istemcinin kuyruğuna bırakır; ack ya da yanıt beklemez, yeniden denemez. Fan-out gönderenleri kanalın üyesi olan ilk
`--fanout-senders` istemcidir, sırayla; sohbet göndereni ve hedefi rastgeledir. Gönderilen her mesaj yukarıdaki metadata'yı taşır
(`run`, QPC `t`, sıra `n`); gövde log-normal uzunluktadır (medyan 40). Amaçlanan anında bağlı olmayan istemcinin gönderimi
yapılmaz ve `skippedDisconnected` sayılır. Gerçek bir istemcinin outbox kuralı (konuşma başına tek uçan gönderim, aynı
`clientMsgId` ile yineleme) üretece uygulanmaz: yanıtı 15 sn'de gelmeyen gönderim `timeouts`'a, reddedilen `errors` ya da
`rateLimited`'a sayılır.

**Doygunluk.** Zamanlayıcı gecikmesi soketin `SendAsync`'ine (HTTP'de isteğin başladığı ana) kadar ölçülür, yani istemci
kuyruğunda ve iş parçacığı havuzunda geçen süreyi de içerir. Süreç işlemcisi kararlı durumun başı ve sonu arasında
`TotalProcessorTime` farkıdır; payda kararlı durum süresi × ayrılan çekirdek (`--cores`, yoksa süreç işlemci maskesindeki
çekirdek sayısı). Eşikler `--max-sched-lag-ms` (5) ve `--max-cpu-percent` (80).

**Portlar.** Her TCP bağlantısı (WS ve HTTP) aynı yerden açılır; rapor açılan bağlantıyı, aynı anda açık en çok soketi, farklı
yerel uç sayısını ve kaynak adres başına tepe değeri verir. `--source-addresses` verilirse her soket sıradaki geri döngü
adresine `SO_REUSE_UNICASTPORT` ile bağlanır (port bağlanma anında 4'lü başına seçilir); 15k bağlantı tek adresin varsayılan
geçici port aralığını aşar. `AddressAlreadyInUse`, `AddressNotAvailable`, `NoBufferSpaceAvailable` ya da `TooManyOpenSockets`
ile biten her bağlanma `portExhaustionErrors`'a sayılır; biri bile koşuyu geçersiz kılar.

**Teslim sayımı.** İstemci her konuşma için aldığı `seq`'leri tutar (`W0` üstü bitişik bölge + fazlası). Bir `(conversationId,
seq)` istemciye **ilk** geldiği yolda sayılır, sonrakiler o yolun `duplicates`'ına. Yollar yukarıdaki tablodadır; ek olarak
`liveDuringReplay`: oynatması süren bir konuşmada `path` taşımayan olay (tablo canlı yolu "oynatma penceresi dışında" diye
tanımlar; bu olaylar ayrı sayılır). Gecikme yalnız bu koşunun mesajlarında ve ilk gelişte ölçülür: amaçlanan an → çerçevenin
çözümlemesinin bittiği an. Fan-out p99 canlı yoldaki bütün teslimlerden; ayrıca mesaj başına en yavaş canlı alıcının
dağılımı (`slowestRecipientMs`, yalnız bu süreçteki alıcılar). Diğer yollar `latencyByPathMs` altında ayrı. Aynı
`(conversationId, seq)` için farklı `id` görülürse `idMismatches`. Çiftlerden ilk gelişi istemcinin kendi HTTP doldurması
olmayan WS kopyaları ayrıca `serverDuplicates`'ta sayılır (sunucu aynı `seq`'i iki kez yolladı, ör. oynatma ile canlının
örtüşmesi); `http` yolunun ve HTTP ile alınmış bir `seq`'in WS kopyası istemcinin kendi örtüşmesidir. Üretecin tanımadığı bir
`path` değeri canlı sayılmaz: `unknown` yoluna ve `path:<değer>` hata koduna yazılır.

**İstemci davranışı** (protokolün ölçümü etkileyen kuralları): bitişik su işareti ayrı tutulur (yetkili okumalar onu alınmamış
`seq`'lerin üstünden de ilerletir; alınan küme ise yalnız gerçekten gelendir, denetim onu karşılaştırır); 1 sn'den eski delik
`afterSeq` sayfalarıyla doldurulur (`http` yolu; en çok 50 sayfa, aşılırsa `httpFillTruncated`); `ResyncRequired` `[0, 1 sn]`
sonra `/sync` ve gerideki konuşmaların doldurulması; kontrolsüz kopma sonrası sıradaki uca `[0, 2 sn]` gecikmeyle, `since` ve
`sinceRev`'de en son etkin 50 konuşmayla yeniden bağlanma, `Welcome`'dan `[0, 8 sn]` sonra `/sync`. `Reconnect{draining}`
`[0, delayMs]`, `too_many_connections` ve `UNAUTHENTICATED` kalıcıdır. `sinceRev` `/sync`'teki `lastRev`'i tekrarlar (üreteç
değişiklik uygulamaz; tohumlanan konuşmalarda değişiklik yoktur).

**Yeniden bağlanma dalgası.** `--reconnect-at t` kararlı durumun `t`'nci anında bağlı istemcilerin `--reconnect-fraction`'ını
kapatma el sıkışması olmadan düşürür (`t_kill` = düşürme anı; kaos sürücüsünde süreç öldürme anı kendi kaydıdır). Her yeniden
bağlanma için `t_kill` → `Welcome`, → `ReplayComplete` ve → ilk `/sync` yanıtının son baytı ölçülür; kendiliğinden kopan
bağlantılarda `t_kill` kopmanın fark edildiği andır. Hello'su `since` taşıyan her yeniden bağlanma bir `ReplayComplete`, her
yeniden bağlanma bir başarılı `/sync` borçludur; gelmeyenler `missing` olarak sayılır. 200 dönmeyen kurtarma `/sync`'i
(yeniden bağlanma ya da `ResyncRequired` sonrası) `recoverySyncFailures`'a ve `reconnectSync:`/`resyncSync:<durum>` hata koduna
yazılır.

**HTTP kipi.** `--http-rate` açık döngü, istek başına rastgele istemci; `--http-history-share` geçmiş, kalanı `/sync`. Geçmiş
isteği imleçsiz son sayfa ya da (`--http-before-share`) rastgele `beforeSeq`'li sayfadır (limit 50). `--http-distinct` her
geçmiş isteğini daha önce dokunulmamış bir konuşmaya yollar (soğuk önbellek, §6; `CHECKPOINT` + `DBCC DROPCLEANBUFFERS`
koşudan önce elle). `/sync` ayrıca üyelik sayısı en yüksek onda birlik istemci dilimi için raporlanır.

**Rapor ve karar.** `--report` JSON'u: yapılandırma (adres ve belirteç yok), üreteç (zamanlayıcı gecikmesi, işlemci), bağlantılar
(saniyede bir örneklenen kararlı durum en küçüğü, hatalar), portlar, akışlar (hedef ve ulaşılan hız, ack ve teslim dağılımları),
yollara göre teslim, `ResyncRequired`, hata kodları, HTTP ve yeniden bağlanma bölümleri, `checks` ve `invalidReasons`. Geçersizlik:
port tükenmesi, doygunluk, kararlı durum `--min-steady`'den (20 dk) kısa, akışlardan birinin ulaşılan hızı hedefin
`--rate-tolerance` (%1) dışında. Denetimler: kararlı durumda bağlı en az bağlantı = hedef, her istemci `/sync`'ini okumuş,
fan-out canlı teslim p99 < 150 ms, ack p99 < 30 ms (her akış), geçmiş p99 < 50 ms, `/sync` p99 < 100 ms, dalgada en geç
`Welcome` ≤ 5 sn, `since` taşıyan bağlanmalarda en geç `ReplayComplete` ≤ 5 sn, en geç `/sync` ≤ 15 sn, eksik `ReplayComplete`
ve eksik `/sync` yok ve dönmeyen istemci yok, 0 `recoverySyncFailures`, yol başına 0 `serverDuplicates`, 0 `unknown` yol, dalga ya da `--allow-resync` yoksa 0 `ResyncRequired` ve kararlı pencerede canlı yol dışı ilk gelişler ≤ %0,01 (`delivery.steadyOffLiveShare`; raporda `delivery.steadyFirstArrivals`),
0 `RATE_LIMITED` (WS ve HTTP), 0 `idMismatches`, akış başına 0 hata, 0 zaman aşımı, 0 atlanmış gönderim. Çıkış kodu: 0 geçerli
ve hepsi geçti, 1 bir denetim kaldı, 3 geçersiz, 2 kullanım hatası. Sunucudaki kuyruk taşması sayacı üretecin ölçtüğü bir şey
değildir; sunucunun koşu sonu dökümünden gelir (§6): koşuda düğüm `Yanki:Realtime:InstrumentDumpPath` ile başlatılır (varsayılan
kapalı), düğüm dururken toplamları o dosyaya yazar.

### `yanki-seed`

```bash
cd server
export YANKILOAD_RUN_SECRET=…
CS='Server=<sql>;Database=yanki_load;Integrated Security=True;TrustServerCertificate=True'
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll plan  --users 20000 … # veritabanısız: dağılımları gösterir
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll run   --connection "$CS" --users 20000 … --report seed.json
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll backup --connection "$CS" --to <SQL host path>\yanki_load.bak --compression
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll restore --connection "$CS" --from <SQL host path>\yanki_load.bak
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll sessions --connection "$CS"     # geri yüklemeden sonra
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll audit --connection "$CS" --ledger wsload-ledger.json
```

**İşaret ve koruma.** Araç yalnız kendi işaretlediği veritabanına yazar: `run` veritabanı yoksa oluşturur; varsa ve hiçbir
kullanıcı nesnesi yoksa (`sys.objects`, `is_ms_shipped = 0`) aynı transaction'da `yanki_seed.state` tablosunu ve işaret
satırını yazar; işaretsiz ve dolu bir veritabanını (ürünün göç ettiği bir veritabanı dahil) reddeder (çıkış 3). Diğer her komut
önce işareti arar. Her yazımdan önce kimlik denetimi çalışır: tohumlamanın kendi kaynağı (`yanki-seed`, yerel) dışında bir kimlik
kaynağı ya da `external_id`, `sid`, `upn`, `email` taşıyan ya da başka kaynaktan gelmiş bir kullanıcı varsa araç durur. Sistem
veritabanları hiçbir zaman hedef olamaz. Şema ürünün kendi göç koşucusuyla (`IMigrationRunner`) kurulur; kurtarma modeli
`SIMPLE`'a alınır (yük veritabanı).

**Plan ve dağılımlar** (hepsi `--seed`'den belirlenimci; ilk koşuda saklanır, kaldığı yerden sürme aynı değerleri ister):
- Kullanıcılar: `load-000000` …, tek yerel kaynak, `load.corp.example` alanı.
- DM: her kullanıcı `[--dm-min, --dm-max]` aralığında, `--dm-alpha` biçimli sınırlı Pareto bir derece ister ve yarısı kadar
  rastgele eş seçer; çift bir kez vardır. Kullanıcı başına üyeliği esas olarak DM'ler belirler.
- Grup: `--groups` adet, boyut `[3, --group-max]` sınırlı Pareto (biçim 1,5); ilk üye sahip.
- Kanal: `--channels-5k` adet 5.000, `--channels-1k` adet 1.000 üyeli (`load-5k-<n>`, `load-1k-<n>`; başlık = kısa ad) ve
  `--channels` adet `[20, --channel-max]` boyutlu (`load-ch-<n>`); kanallar tek `load` takımındadır, üyeler açık satırlardır
  (T10), `visible_from_seq = 1`.
- Mesajlar: `--messages` toplamı konuşmalara rastgele sıralanmış Zipf ağırlıklarıyla (`--zipf`) dağılır, konuşma başına
  `--max-per-conversation` tavanı (fazlası diğerlerine). Zaman `--days` günlük geçmişte düzgün; gönderen konuşmanın düzgün
  rastgele bir üyesi; gövde log-normal (`--body-median`, `--body-sigma`, en çok 4.000), Türkçe harf sıklığıyla; `--metadata-fraction`
  kadarında küçük bir metadata nesnesi. Değişiklik (`rev`) ve silme yoktur.
- Okuma imleci: üyeliklerin `--unread-fraction`'ında birkaç okunmamış (geometrik), diğerleri hepsini okumuş.
- `plan` komutu ve rapor şunları yazar: türe göre konuşma sayısı, kullanıcı başına üyelik (min, p50, p90, p99, en çok;
  en yüksek onda birin alt sınırı) ve konuşma başına mesaj dağılımı.

**Yazım sırası.** Kümelenmiş anahtar kimlikleri belirlenimcidir: SQL Server `uniqueidentifier`'ı son altı bayttan karşılaştırdığı
için sıra numarası oraya yazılır (ilk on bayt işaretten türeyen tür öneki), kimlik sırası = yazım sırası. Kullanıcılar, oturumlar,
konuşmalar, `dm_pairs` ve üyelikler sırayla; mesajlar konuşma sırası ve `seq` ile `SqlBulkCopy` (`TableLock`, sıra ipucu,
kısıtlar güvenilir kalır: `CheckConstraints`), en çok `--batch-rows` satırlık transaction'larla. Gönderici indeksi
(`IX_messages_sender_id_client_msg_id`, anahtarı rastgele konumlu) toplu yükleme boyunca devre dışıdır ve sonra
`DATA_COMPRESSION = PAGE` ile yeniden kurulur (`--keep-indexes` kapatır). Mesaj kimlikleri sürecin tek monoton UUIDv7
kaynağındandır (`UuidV7.Shared`); kimlik zamanı tohumlama anıdır, `created_at` değil (yakalama pencereleri koşu sırasında yazılan
mesajlara bakar). **Son günler** (`--tail-days`, varsayılan 2): bu günlerin mesajları toplu yüklemeden sonra bütün konuşmalar
arasında zaman sırasıyla, `--tail-batch` satırlık transaction'larla eklenir; her satır kendi konuşmasının aralığının sonuna
düşer, yani üretimdeki gibi sayfa bölünmeleri olur. Toplu yüklenen indeks üretimdekinden yoğundur; rapor bunu gösterir.

**Kaldığı yerden sürme.** Durum satırı aşamayı (kimlik, oturumlar, konuşmalar, toplu mesajlar, indeks, son günler, bitti) ve
ilerlemeyi (son yazılan konuşma ya da son gün satırı) tutar; her parti ilerlemesini kendi transaction'ında yazar. Kesilen `run`
aynı komutla yeniden başlatılır; yarım parti yoktur.

**Oturumlar.** Kullanıcı başına bir oturum, `user_agent = yanki-load/1` (tanınır kaynak etiketi), `auth_method = 0`.
Kısa mutlak ömür (`--session-hours`, 48): sunucu kullanılan bir oturumu en çok `issued_at + AbsoluteLifetimeDays`'e uzattığı
için `issued_at = şimdi + ömür − mutlak` yazılır (`--server-absolute-days` sunucunun değeri, 90); sunucunun kendi tavanı oturumu
`şimdi + ömür`'de bitirir. `sessions` komutu yalnız etiketli oturumları silip yeniden üretir; başka hiçbir satıra dokunmaz.

**Rapor** (`--report` ya da `report` komutu): SQL sürümü, baskı, uyumluluk düzeyi, `max server memory`, RCSI ve kurtarma modeli;
tablo başına satır ve MB; büyük tabloların her indeksi için `sys.dm_db_index_physical_stats` (SAMPLED) ile derinlik, yaprak
sayfa, ortalama sayfa doluluğu, parçalanma, sıkıştırma; planın dağılımları.

**Yedek.** `backup` (`INIT, FORMAT, CHECKSUM, COPY_ONLY`, isteğe bağlı `--compression`; yol SQL host'undadır) ve `restore`
(yalnız işaretli ya da olmayan bir veritabanının yerine; `--data-dir` dosyaları taşır; geri yüklenenin işareti denetlenir).
Geri yüklemeden sonra oturumların süresi dolmuştur: `sessions`.

500M için örnek plan (`plan` çıktısı, seed 1): `--users 20000 --dm-min 100 --dm-max 2000 --dm-alpha 1.1 --groups 20000
--channels 200 --channel-max 2000 --channels-1k 2 --channels-5k 1 --messages 500000000 --max-per-conversation 2000000` →
2.948.461 konuşma (2.928.258 DM), 6.028.909 üyelik, kullanıcı başına üyelik 167 / p50 247 / p90 467 / p99 952 / en çok 1.146,
konuşma başına mesaj p50 42 / p99 1.446 / en çok 2.000.000, son günlerde 5.557.159 mesaj. Üyelik üst ucu §6'daki "2 bin"e
`--dm-max` ile yaklaştırılır.

### Kayıp denetimi (`yanki-seed audit`)

`yanki-wsload --ledger` koşu sonunda, istemciler kapanmadan hemen önce şunu yazar (`yanki-wsload-ledger/1`): koşu kimliği, trafik
başlangıcı (UTC), her istemci için sıra, kullanıcı kimliği, `/sync`'ini okuyup okumadığı ve olay aldığı her konuşmada `w0`,
`contig`, `above` (alınan küme `(w0, contig] ∪ above`); görülen her mesaj için `(c, s)`, `id`, yollara göre ilk geliş sayıları
(sıra: live, liveDuringReplay, gapFill, catchUp, replay, rebroadcast, http) ve ilk ve son ilk gelişin UTC zamanı (QPC'den).

Denetim SQL'den, trafik başlangıcı − `--margin-seconds` (2) sonrasının mesajlarını `IX_messages_id` üzerinde aralık okumasıyla
alır (UUIDv7 zamanı), o konuşmaların üyeliklerini okur ve her mesaj için: alıcılar = ledger'daki `/sync`'ini okumuş istemcilerden
`visible_from_seq ≤ seq` olan üyeler; istemcinin o konuşmadaki `w0`'ı ve altındaki `seq`'ler tarihçedir. Sayılanlar: beklenen
teslim, **eksik** (alıcının alınan kümesinde yok), **kimlik uyuşmazlığı** (ledger'daki `id` SQL'dekinden farklı), **hayalet**
(ledger'da olup SQL'de olmayan, pencere içindeki mesaj); çift teslim üretecin raporundadır. `--deadline-seconds` verilirse son
ilk geliş `created_at + süre`'yi aşan mesajlar sayılır; `--kill <utc>` (tekrarlanabilir) o pencereye düşen öldürmede saati
`t_kill + süre`'ye taşır. `--window-from/--window-to` o aralıkta oluşturulan mesajların yollara göre ilk gelişlerini ayrıca yazar
(ör. ölen düğümün son saniyesi). Çıkış 0 yalnız eksik, uyuşmazlık, hayalet ve (verildiyse) geç teslim 0 ise. Sınır: süre
denetimi her alıcıya ve her konuşmaya uygulanır, yani §1.3 madde 4'ün kapsamından (yeniden bağlananın resume kümesi dışındaki
konuşmalar `/sync` sınırına tabidir) daha katıdır; o ayrımı kaos sürücüsü (`m2-e2e`) kendi olay kaydıyla yapar.

### Küçük ölçekli doğrulama (2026-11-29, LocalDB, geliştirme makinesi)

- `yanki-seed run` 1M mesaj, 1.000 kullanıcı, varsayılan plan: 8.680 konuşma, 21.340 üyelik, toplu yükleme ~134.000 satır/sn,
  toplam 12 sn. `PK_messages` derinlik 3, sayfa doluluğu %85,3, parçalanma %26,8 (son günlerin eklemeleri);
  `IX_messages_id` %99,8 dolu; yeniden kurulan gönderici indeksi son günlerin rastgele eklemelerinden sonra %52,6 dolu.
- `yanki-wsload` 500 boşta bağlantı, gerçek `yanki.exe` (`Development`, http) ve bu veritabanı, 8 kaynak adresi: 500/500
  `Welcome`, kararlı durumda en az 500, port tükenmesi 0, 644 bağlantı (HTTP dahil). `/sync` bu dalda henüz 501 döndüğü için
  (`m2-chat` birleşmedi) `connections.synced` denetimi kaldı ve çıkış 1 oldu: araç bunu doğru raporladı. Sohbet ve fan-out
  gerçek sunucuda `m2-hub-inbound` ve `m2-chat` birleşince koşar; o zamana kadar süreç içi sahte sunucuyla sınanır
  (`server/tools/Yanki.LoadTools.Tests`).
