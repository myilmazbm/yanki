# Yankı gerçek zamanlı protokolü (v1)

Tek gerçek kaynak: `api/proto/yanki/v1/frames.proto`. Bu belge proto'da ifade edilemeyen
davranış kurallarını tanımlar. Sunucu (`Yanki.Realtime`) ve istemci (`@yanki/core`) bu kurallara
uyar; `api/fixtures/ws/*.json` (v1, oturum katmanı) ve `api/fixtures/chat/*.json` (v2, M2 akışları) altın akışları her iki
tarafın testlerinde çalıştırılır. HTTP uçlarının gövde biçimleri de (M2) burada normatiftir; OpenAPI belgesi onları izler.

## Uç nokta

- Uç nokta `/ws`'dir (`Yanki:Realtime:Path`), sorgu parametresi yoktur; protokol sürümü `Hello.protoVersion` ile
  taşınır. HTTP/1.1 GET upgrade ve HTTP/2 extended CONNECT (RFC 8441) kabul edilir.
- Kimlik bilgisi `Hello` ile gelir (karar K7). `Hello.token` doluysa Bearer token'dır (masaüstü, mobil, betik
  istemcileri) ve çerez yok sayılır. Boşsa (frames.proto yorumu: çerezle kimliği doğrulanan web istemcisi) sunucu upgrade
  isteğinin `__Host-yanki_session` çerezini token olarak kullanır; çerezin değeri Bearer istemcinin tuttuğu opak token'ın
  aynısıdır.
- Çerez ortamdan gelen (ambient) bir kimlik bilgisidir; tarayıcı onu başka sitelerin başlattığı isteklere de ekler. Bu yüzden
  sunucu çerezi **aramadan önce** upgrade isteğinin `Origin`'ine bakar ve yalnız `Origin` düğümün genel kökeniyse
  (`Yanki:Server:PublicUrl`'in şema + ana bilgisayar + bağlantı noktası) çerezi doğrulayıcıya verir. Aksi halde çerez hiç
  aranmaz (kayan süre, son görülme yazımı, zamanlama farkı oluşmaz) ve `Hello` reddedilen token gibi `Error{UNAUTHENTICATED}`
  + 1008 alır (adım 3). Karşılaştırma tamdır: şema ve ana bilgisayar büyük/küçük harf duyarsız, açık varsayılan bağlantı
  noktası örtük olana eşit (`https://a:443` = `https://a`); başka bağlantı noktası, `http`/`https` farkı, sonda nokta
  (`a.` ≠ `a`), alt alan adı reddedilir. `Origin` yoksa, birden çoksa, `null` ise ya da yalın `http(s)://ana-bilgisayar[:port]`
  değilse çerez kullanılmaz: tarayıcılar her WebSocket upgrade'inde tam bir `Origin` gönderir, çerez sunan tarayıcı-dışı bir
  istemci Bearer kullanmalıdır. `PublicUrl` yoksa hiçbir çerez kabul edilmez. Bearer token'ın kabulü `Origin`'e bağlı değildir.
- Ret upgrade'de (HTTP 403) yapılmaz: tarayıcı başarısız bir upgrade'i yalnız 1006 olarak görür ve istemci backoff ile sonsuza
  dek yeniden denerdi; normatif sinyal `Hello`'daki rettir.

## Kodlama

- Bir WebSocket **text** çerçevesi = bir proto3-JSON nesnesi (`ClientFrame` veya `ServerFrame`).
- `oneof body` alan adı çerçeve tipidir: `{"rid":"…","hello":{…}}`, `{"id":"…","welcome":{…}}`.
- Alan adları proto3 JSON'un varsayılan lowerCamelCase biçimindedir (`protoVersion`, `heartbeatIntervalMs`).
- Bilinmeyen alanlar yok sayılır (ileri uyumluluk).
- Bilinmeyen veya boş `oneof` gövdesi: `Welcome`'dan önce her Hello-dışı çerçeve gibi `Error{HELLO_REQUIRED}` + 1008;
  `Welcome`'dan sonra `Error{INVALID_FRAME, rid}` ve bağlantı **açık kalır** (eski düğümde yeni istemci için ileri
  uyumluluk). Ayrıştırılamayan JSON ve binary çerçeve `Error{INVALID_FRAME}` + 1003.
- Azami çerçeve boyutu varsayılan 64 KiB (`Yanki:Realtime:MaxFrameBytes`); aşılırsa `Error{INVALID_FRAME}` ve kapatma kodu 1009.

## El sıkışma

1. İstemci bağlanır ve **5 sn** (`Yanki:Realtime:HelloTimeoutMs`) içinde `Hello` gönderir; aksi halde sunucu
   `Error{HELLO_REQUIRED}` gönderip 1008 ile kapatır. Süre yalnızca `Hello` çerçevesinin alınmasını kapsar; `Hello`
   alındıktan sonra kimlik doğrulama sürerken bağlantı kapatılmaz. Bu bir zamanlama hatasıdır, kimlik hatası değil
   (askıya alınmış mobil uygulama, donmuş sekme): `Error{HELLO_REQUIRED}` + 1008 alan istemci normal backoff ile
   yeniden bağlanır.
2. `protoVersion != 1` → `Error{PROTOCOL_VERSION_UNSUPPORTED}`, kapatma 1002.
3. Token doğrulanamazsa → `Error{UNAUTHENTICATED}`, kapatma 1008. Gerçek bir doğrulayıcı yokken (M1 öncesi, geliştirme
   jetonları kapalı) düğüm açılır ve her `Hello` `Error{UNAUTHENTICATED}` + 1008 alır; geliştirme jetonları yalnız Bearer
   olarak (`Hello.token`) kabul edilir, çerezle asla. `Yanki:Realtime:AllowDevTokens=true`
   Development dışında, `Yanki:Server:AllowInsecureHttp=true` değilse başlangıçta reddedilir.
4. Başarı → `Welcome`. `Hello`'dan sonra ikinci bir `Hello` → `Error{ALREADY_AUTHENTICATED}` (bağlantı açık kalır).
5. `Welcome`'dan önce gelen diğer tüm çerçeveler → `Error{HELLO_REQUIRED}`, kapatma 1008.

## Canlılık (heartbeat) modeli

İki ayrı mekanizma vardır; ikisi de gereklidir:

| Yön | Mekanizma | Neden |
|---|---|---|
| Sunucu → istemci ölü mü? | **WebSocket protokol ping/pong** (RFC 6455 kontrol çerçeveleri). Sunucu `KeepAliveInterval` (= `heartbeatIntervalMs`, varsayılan 25 s) ile ping atar, `KeepAliveTimeout` (2×) içinde pong gelmezse kapatır. | Tarayıcılar protokol ping'ine otomatik pong verir; istemci kodu yazmaz. |
| İstemci → sunucu ölü mü? | **Uygulama seviyesi `Ping`/`Pong` çerçeveleri.** İstemci `Welcome.heartbeatIntervalMs` aralığıyla `Ping{ts}` gönderir; `Pong` 10 s içinde gelmezse bağlantıyı ölü sayar ve yeniden bağlanır. | JS, protokol ping'ini göremez; ölü sunucuyu ancak uygulama çerçevesiyle fark eder. |

`Pong.ts` istemcinin gönderdiği değeri aynen döndürür; RTT ölçümü buradan yapılır.
İstemci `Ping`'i her `heartbeatIntervalMs`'de **her zaman** gönderir. Kurulu bir pong son tarihi sonraki Ping'lerle yeniden kurulmaz.

## Kapatma kodları ve `Reconnect.reason`

Sunucunun kullandığı WebSocket kapatma kodları ve istemcinin zorunlu davranışı:

| Kod | Sunucu ne zaman gönderir | İstemci |
|---|---|---|
| 1000 | İstemcinin `Bye`'ına veya istemcinin başlattığı kapatmaya yanıt | `closed`; yeniden bağlanmaz |
| 1001 | Drain (`Reconnect{reason:"draining"}` sonrası), düşürme (`Reconnect{reason:"too_many_connections"}` sonrası) veya bağlantıda beklenmeyen sunucu hatası (çerçevesiz) | `Reconnect` alındıysa `reason`'a göre (aşağıya bakın), yoksa backoff ile yeniden bağlan |
| 1002 | `PROTOCOL_VERSION_UNSUPPORTED` | kalıcı; `closed` |
| 1003 | Ayrıştırılamayan JSON, binary çerçeve | kalıcı; `closed` (istemci hatası) |
| 1008 | `HELLO_REQUIRED` (Welcome öncesi Hello-dışı çerçeve veya Hello zaman aşımı), `UNAUTHENTICATED` (el sıkışmada veya açık bağlantıda oturum sona erince, aşağıya bakın) | `Error{HELLO_REQUIRED}` sonrası: backoff ile yeniden bağlan (Hello geç ulaştı). `Error{UNAUTHENTICATED}` sonrası veya öncesinde `Error` çerçevesi yoksa: kalıcı; `closed` (istemci `retryOnAuthFailure` ile yeniden deneyebilir) |
| 1009 | Çerçeve `MaxFrameBytes`'ı aştı (`Error{INVALID_FRAME}` sonrası) | backoff ile yeniden bağlan |
| 1013 | Drain sırasında yeni bağlantı reddedildi (`Reconnect` çerçevesi **yok**) | backoff ile yeniden bağlan |

Diğer tüm kodlar (1006 dahil) → backoff ile yeniden bağlan. İstemci **yalnızca 1000** gönderir; ayrıntı `reason`
dizgesindedir (`client-close`, `pong-timeout`, `server-reconnect`, `protocol-error`, `handshake-timeout`, `hello-failed`,
`evicted`).

Sunucunun kapatma çerçevesindeki `reason` dizgesi yalnızca tanılama içindir; istemci kararını koda ve önceki
`Error`/`Reconnect` çerçevesine göre verir. Bugün gönderilen değerler: `bye` (1000), `peer closed` (1000, istemcinin
kapatmasına yanıt), `draining` (1001 ve 1013), `too_many_connections` (1001), `internal error` (1001),
`ProtocolVersionUnsupported` (1002), `InvalidFrame` (1003, 1009), `HelloRequired` ve `Unauthenticated` (1008).

`Reconnect.reason` değerleri sözleşmenin parçasıdır:

- `"draining"` — node kapanıyor. Sunucu herkese aynı üst sınırı gönderir: `delayMs = 10000`;
  istemci `[0, delayMs]` aralığında rastgele bekler ve yeniden bağlanır; sunucu yaklaşık 2 s sonra 1001 ile kapatır.
  İstemci `Reconnect` gecikmesine yalnızca durumu `open` iken uyar; başka durumda gecikmeyi yok sayar ve backoff
  uygular. `delayMs` 0 ise JSON'da yer almaz (proto3 varsayılanı düşürür); eksik = 0.
- `"too_many_connections"` — aynı kullanıcının daha yeni bir bağlantısı canlı, bu bağlantı düşürüldü (`MaxConnectionsPerUser`).
  İstemci **yeniden bağlanmaz** (`closed`, `evicted` olayı); aksi halde iki cihaz sırayla birbirini düşürür.
  Uygulama kararı verir ("başka cihazda oturum açıldı").

## Oturumun sona ermesi (iptal ve süre dolumu)

Açık bir bağlantının arkasındaki oturum iptal edilirse (çıkış, yönetici iptali, dizinde devre dışı bırakılan kullanıcı) veya
kayan ya da mutlak süresi dolarsa sunucu o oturumun **bu ve diğer tüm düğümlerdeki** her bağlantısına:

1. `rid` taşımayan `Error{UNAUTHENTICATED}` gönderir (`message` yalnız tanılama içindir: "The session has been revoked."
   veya "The session has expired.");
2. ardından 1008 ile kapatır (kapatma `reason`'ı `Unauthenticated`, el sıkışmadaki retle aynı).

Yeni bir çerçeve tipi veya kapatma kodu yoktur; bu, el sıkışmadaki retle aynı sinyaldir ve istemci aynı davranır: `closed`,
yeniden bağlanmaz (aynı token yeniden reddedilirdi). `retryOnAuthFailure` açık istemci `getToken()` ile yeni bir token
alarak yeniden bağlanır; uygulama kullanıcıyı giriş ekranına yönlendirir. Yalnız ilgili oturumun bağlantıları kapanır;
aynı kullanıcının başka oturumları açık kalır.

Zamanlama: iptal SQL'e (`sessions.revoked_at`) yazılır; her düğüm iptalleri 250–500 ms aralıkla yoklar ve kendi
bağlantılarını kapatır. El sıkışması tam o anda doğrulayıcıda olan bir bağlantı da kaçmaz: düğüm sona eren oturumları bir
süre hatırlar ve el sıkışma, ilkeyi bağladıktan sonra bu kayda bakar; oturum sona erdiyse `Welcome` yerine
`Error{UNAUTHENTICATED}` (Hello'nun `rid`'iyle) + 1008 gelir (karar K4; M2'de mesh yalnız hızlandırır, doğruluk ona dayanmaz). Sözleşme: iptal çağrısı döndükten
sonra **1 sn** içinde o oturumun hiçbir düğümde açık bağlantısı kalmaz. Altın akış: `api/fixtures/ws/session_revoked.json`.

`Welcome.sessionId` bu WebSocket bağlantısının kimliğidir (bağlantı başına yeni UUIDv7); kimlik doğrulama oturumunun
(`sessions` satırı) kimliği değildir. Sunucu logları bu değeri gösterir (admin paneli geldiğinde o da gösterecek).

## Yeniden bağlanma ve resume

- Kopuş sonrası üstel geri çekilme: 0,5 s başlangıç, ×2, azami 30 s, ±%20 jitter. `Reconnect{delayMs}` `open` durumunda alındıysa ilk deneme `[0, delayMs]` aralığında rastgele gecikir.
  M2'nin uç listesi ve kontrolsüz kopmadan sonraki ilk deneme kuralı: "Uç listesi ve ilk deneme".
- Yeniden `Hello` gönderilirken `since` ve `sinceRev` haritaları istemcinin **bitişik su işaretlerini** taşır (ikisinin
  anahtar birleşimi en çok 50 konuşma). 50'den fazla konuşması olan istemci iki haritaya da aynı 50 konuşmayı koyar: yerelde
  en son mesaj almış olanlar (son alınan mesajın yerel alınma anı azalan; hiç mesaj almamış konuşmalar en sonda; eşitlikte kanonik kimlik dizgesi küçük olan önce).
  Kalan konuşmalar oynatılmaz; onları yeniden bağlanmadan sonraki `/sync` uzlaşması getirir. Anlamları ve sunucunun oynatması:
  "Resume (M2)".
- Sunucu boşluğu dolduramazsa `ResyncRequired` gönderir; istemci `GET /api/v1/sync` çağırır ve listelenen konuşmaları
  (`full: true` ise bildiği her konuşmayı) HTTP ile doldurur. M2'de `ResyncRequired` mümkün olan her yerde konuşma
  kapsamlıdır (`conversationIds`); `full: true` yalnız konuşma kapsamı olmayan durumlarda gelir.
- Aynı `id` iki kez gelirse istemci ikincisini atar; aynı `(conversationId, seq)` iki kez gelirse ikincisi `seq` su işaretini
  değiştirmez. Mesajın **durumu** her kaynakta `rev` ile tekilleştirilir: yüksek `rev` kazanır, düşük `rev` yok sayılır
  ("Olayları uygulama").

## İstek/yanıt korelasyonu

- Yanıt bekleyen her istemci çerçevesi benzersiz `rid` (UUIDv7) taşır. Sunucu **tam olarak bir** `Ack` veya `Error` döndürür.
  Yanıt bekleyen çerçeveler: `Hello` (yanıtı `Welcome` ya da `Error`), `SendMessage`, `DeleteMessage`, `MarkRead`, `Focus`,
  `PresenceSubscribe`. Bunlardan biri `rid`'siz gelirse yanıt `rid`'siz `Error{INVALID_FRAME}`'dir, bağlantı açık kalır.
- İstemci 15 s içinde yanıt almazsa isteği zaman aşımına düşürür; gönderim istekleri idempotent olduğu için (`clientMsgId`) güvenle yineler.
- `rid` boş olan çerçeveler (Ping, Bye, `Typing`) yanıt beklemez; `Typing` bir `rid` taşırsa `rid` yok sayılır.
- Bir bağlantının yanıt bekleyen istekleri (Hello dışında) geldikleri sırayla işlenir ve yanıtları o sırayla gelir. `Ping`,
  `Bye` ve `Typing` bu sıranın dışındadır: `Pong` daha önce gelmiş bir isteğin yanıtını geçebilir. Okuma döngüsünde verilen
  yanıtlar da bu sıranın dışındadır ve kuyruktaki daha önceki isteklerin yanıtlarını geçebilir: istek kuyruğu dolu olduğu için
  verilen `RATE_LIMITED` ve `rid`'siz isteğe verilen `INVALID_FRAME` (T7). İstemci yanıtları yalnız `rid` ile eşler.

## M2: kavramlar

Bu bölümden "Mesh (M2)" bölümünün sonuna kadarki kurallar M2'nin gerçek zamanlı çekirdeğidir (`docs/m2-plan.md` T1–T13).
Çerçeveler `frames.proto`'ya eklemeli olarak girdi; `protoVersion` 1 kalır. Sahip K1 ve K4–K9'u 2026-11-29'da yanıtladı;
bu kurallar `(Kn)` ile anılır. K10 (gövde sınırı 4.000 UTF-16 birimi) aynı gün yanıtlandı.

### Kimlikler ve sayılar

- Bütün kimlikler (konuşma, kullanıcı, mesaj, `clientMsgId`, olay) UUID'dir. Sunucu onları her zaman küçük harfli kanonik
  biçimde (`8-4-4-4-12`) yazar; istemciden gelen kimliği büyük/küçük harf duyarsız okur. WS'te kanonik biçime çevrilemeyen
  ya da sıfır UUID olan bir kimlik `Error{INVALID_FRAME}` alır. HTTP **yolundaki** biçimce geçersiz kimlik, aynı yerdeki biçimce
  geçerli ama var olmayan bir kimlik gibi işlenir ve onunla aynı yanıtı alır: konuşma kimliğinde `404 not_found` (aynı gövde),
  `DELETE …/members/{userId}` hedefinde "hedef üye değil" yanıtı. (HTTP **gövdesindeki** geçersiz kimlik `400 bad_request`'tir.)
- Negatif sayılar: `Hello.since`/`sinceRev` değerlerinde negatif değer 0 sayılır (planın bütün hesabı kırpılmış değerle yapılır);
  negatif `MarkRead.seq` `Error{INVALID_FRAME}`, negatif ya da tamsayı olmayan HTTP imleci (`beforeSeq`, `afterSeq`, `sinceRev`)
  `400 bad_request` alır.
- `int64` alanlar hem WS'te hem HTTP JSON'unda **dizge** olarak yazılır (`"seq": "42"`); okuyan taraf sayı biçimini de kabul
  eder. Zamanlar RFC 3339 UTC'dir (`Timestamp` JSON'u). HTTP girdisindeki bir zaman `Z` ya da açık bir fark (`+03:00`)
  taşımalıdır; ikisini de taşımayan dizge `400 bad_request` alır, hiçbir zaman yerel saat olarak okunmaz.

### Üç sayaç (T1, T4)

| Sayaç | Neyin | Nasıl ilerler |
|---|---|---|
| `seq` | Konuşmanın mesajları | Mesaj eklemede, commit sırasıyla, konuşma başına boşluksuz (1, 2, 3, …). Hiç değişmez. |
| `rev` | Var olan bir mesajdaki değişiklikler (M2: silme; M3: düzenleme, reaksiyon) | Konuşma başına ikinci ve yine boşluksuz sayaç. Değişen satır yeni `rev` ile damgalanır; aynı mesaj iki kez değişirse eski `rev` değeri SQL'den kaybolur (üzerine yazılır). |
| `membersRev` | Konuşmanın üye kümesi | Her ekleme/çıkarmada, aynı transaction'da 1 artar. Konuşma oluşturma `membersRev = 1`'dir. |

Okundu bilgisi ve üyelik `seq`/`rev` almaz; doğruları `GET /api/v1/sync`'tedir, canlı olayları ipucudur. Kullanıcı başına olay
günlüğü yoktur.

### İstemcinin imleçleri: bitişik su işareti

İstemci konuşma başına iki **su işareti** tutar:

- **`W` (seq)**: tarihçe sınırı `H` ile `W` arasındaki (`H < seq ≤ W`) görünür her `seq` uygulanmıştır.
- **`Wr` (rev)**: `rev ≤ Wr` olan her değişiklik, istemcinin tuttuğu mesajlara uygulanmıştır.

`H` (tarihçe sınırı) istemcinin bütünlük iddia etmediği alt bölgedir: `seq ≤ H` olan mesajlar delik değil tarihçedir ve geriye
doğru sayfalarla isteğe bağlı yüklenir. Bir konuşma ilk kez yüklendiğinde `H = rangeFrom − 1`, `W = rangeTo` olur (son sayfanın
aralığı, aşağıda). `Wr`'nin başlangıcı, sayfa yüklemesinden **önce** okunan `/sync` yanıtındaki `lastRev`'dir (bu alt sınırdır:
arada gelen değişiklikler sayfadaki duruma zaten yansımıştır, tekrar uygulanmaları zararsızdır).

Kurallar (istemci):

1. Bir olay sıra dışı gelirse (`seq > W + 1` ya da `rev > Wr + 1`) uygulanır ama su işareti deliğin ötesine taşınmaz; delik
   depoda saklanır. Delik sonradan gelen olaylarla kapanınca su işareti bitişik kalan en yüksek değere ilerler.
2. **Yetkili okuma** (aşağıdaki aralıklı HTTP yanıtları ve `ReplayComplete` imleçleri) okuduğu aralığın üst sınırına kadar her
   değeri "uygulandı" sayar: aralık `W + 1`'den (ya da daha aşağıdan) başlıyorsa `W := max(W, rangeTo)`; `rev` için aynısı.
   Aralığın içinde dönmeyen `seq`/`rev` değerleri delik değildir: görünürlük dışında kalmıştır (K7) ya da üzerine yazılmıştır.
   Aralık yalnız görünürlük sınırı yüzünden `W + 1`'in üstünden başlıyorsa (HTTP'de `rangeFrom = visibleFromSeq`) da uygulanır
   ve önce kural 3 işler (`V = rangeFrom`). `ReplayComplete.throughSeq` her zaman uygulanır (`W := max(W, throughSeq)`):
   oynatma `max(since, V − 1)`'den başlar; `W`'nin üstünden başladıysa bunun tek nedeni görünürlük sınırıdır, aradaki `seq`'ler
   görünmezdir ve delik değildir. Tek istisna: aynı bağlantıda o `ReplayComplete`'ten **önce** C'yi adlandıran (ya da `full`
   taşıyan) bir `ResyncRequired` alındıysa, o `ReplayComplete`'teki C imleçleri (`full` için bütün imleçler) iptaldir: istemci
   onların `throughSeq`/`throughRev`'ini uygulamaz, C'yi kendi su işaretlerinden doldurur (C'nin oynatma çerçevelerinin bir kısmı
   çıkış kuyruğu taşmasında atılmış olabilir; aşağıda "Sınırlar ve hız"). Her yetkili okuma kapsadığı aralığı bildirir: HTTP sayfaları iki ucunu da
   (`rangeFrom`/`rangeTo`, `rangeFromRev`/`rangeToRev`), `ReplayComplete` yalnız üst ucunu; oynatmanın alt ucu istemcinin kendi
   Hello değeridir (`since[C]`, `sinceRev[C]`).
3. `/sync`'teki `visibleFromSeq` (görünürlük sınırı) altındaki `seq`'ler hiçbir zaman delik değildir: `H := max(H, visibleFromSeq − 1)`
   ve ardından `W := max(W, H)` (ör. çevrimdışıyken çıkarılıp geçmişsiz yeniden eklenen üye; `H > W` durumu oluşmaz).
4. Bir delik 1 sn içinde canlı yoldan ya da oynatmadan kapanmazsa istemci onu HTTP ile doldurur (seq için `afterSeq`, rev için
   `sinceRev` sayfası). Doldurulacak aralık 500'den büyükse istemci aralığı doldurmak yerine sınırı atlayabilir: son sayfayı okur,
   `H := rangeFrom − 1`, `W := rangeTo`; aradaki mesajlar tarihçe olur.
5. `/sync`'teki `lastSeq < W` ya da `lastRev < Wr` ise (sunucu durumu geriye gitmiş, ör. geri yüklenmiş veritabanı) istemci o
   konuşmanın yerel durumunu atar ve konuşmayı yeniden yükler.

`Hello.since[C] = W` ve `Hello.sinceRev[C] = Wr` bu değerleri taşır.

### Abonelik ve teslim (T5)

- Mesaj olayları (`MessageAppended`, `MessageChanged`) kullanıcının üyesi olduğu **her** konuşma için o kullanıcının **her**
  bağlantısına gider; gönderenin gönderdiği bağlantı dahil. Bir üyeye yalnız görünürlüğü içindeki mesajların olayları gider
  (`seq ≥ visibleFromSeq`, K7).
- Bir olay bir kez kodlanır; çerçevede alıcıya özel alan yoktur. `ServerFrame.id` olayın kimliğidir: canlı yolda (yerel ya da
  mesh) aynı olayı alan herkes aynı `id`'yi görür. SQL'den okunarak üretilen çerçeveler (oynatma, boşluk doldurma, yakalama, tekrar
  gönderimin yeniden yayını) yeni bir `id` taşır; istemci bunları `(conversationId, seq)` ve `rev` ile tekilleştirir.
- Bir bağlantıda bir konuşmanın `MessageAppended` çerçeveleri **çoğunlukla** `seq` sırasıyla gelir (düğüm sıralayıcısı, T2) ama
  bu garanti değildir; istemci sıra dışılığa ve tekrara dayanıklıdır (su işareti kuralları).
- `MessageAppended.path` / `MessageChanged.path` çerçevenin hangi yoldan geldiğini söyler (`DeliveryPath`); canlı yolda alan
  yoktur. Yalnız tanı ve ölçüm içindir; istemci davranışı ona bağlanmaz.
- Yalnız konuşma üyelerine gidenler: mesaj olayları, `MembershipChanged` (çıkarılan kullanıcıya da), `TypingIndicator` (yalnız o
  konuşmaya odaklanmış bağlantılara). Yalnız kullanıcının kendi bağlantılarına: `ReadUpdated`. Abonelere: `PresenceUpdate`.
- **Sızıntı penceresi.** Efemer olayların (`TypingIndicator`) ve ipuçlarının (`MembershipChanged`) tesliminde düğüm, `membersRev`
  ile doğrulanan üye önbelleğini kullanır; bu önbelleğin ömrü en çok **30 sn**'dir. Bir üye çıkarıldıktan sonra, onun bağlantısının
  bulunduğu düğüm çıkarmayı henüz görmediyse pencere en çok 30 sn'dir ve iki yönlüdür: çıkarılan kullanıcı konuşmanın typing'ini ve
  üyelik ipuçlarını (eklenen ve çıkarılan kullanıcı kimlikleriyle) görebilir, üyeler de çıkarılan kullanıcının typing'ini görebilir
  (gönderen düğümün odak kümesi en geç 60 sn'de yeniden doğrulanır, ama alıcı düğümler 30 sn'lik önbelleklerinde onu artık üye
  görmeyince atar). Mesaj olayları için böyle bir pencere
  yoktur: mesaj olayı yazımın `membersRev`'ini taşır ve düğüm, önbelleği daha eskiyse önce yeniden yükler (T4); SQL'den yapılan her
  okuma üyeliği ve görünürlüğü aynı ifadede uygular.

## Gönderim (`SendMessage`)

```json
{"rid":"…","sendMessage":{"conversationId":"…","clientMsgId":"…","body":"Merhaba","metadata":"{\"k\":1}"}}
```

Sunucu isteği şu sırayla değerlendirir; ilk başarısız adımın yanıtı döner:

1. **Çerçeve**: `conversationId` ve `clientMsgId` geçerli UUID, `body` boş değil, `metadata` boş ya da bir JSON **nesnesi** →
   değilse `Error{INVALID_FRAME, rid}`.
2. **Boyut**: `body` `maxBodyLength`'i, `metadata` `maxMetadataBytes`'ı aşıyorsa ya da olayın kodlanmış hâli `MaxFrameBytes`'a
   sığmıyorsa → `Error{LIMIT_EXCEEDED, rid}`. Sunucu, her alıcıya tek çerçevede iletemeyeceği mesajı kabul etmez.
3. **Hız**: kullanıcının gönderim bütçesi tükendiyse ya da bağlantının istek kuyruğu doluysa → `Error{RATE_LIMITED, rid,
   retryAfterMs}`. Bağlantı açık kalır ("Sınırlar ve hız"). Üyelikten önce **yalnız** kullanıcı başına bütçe ve kuyruk denetlenir;
   konuşma başına bütçe adım 5'ten sonradır (üye olmayan onu ne görür ne harcar).
4. **Tekrar**: aynı gönderenin aynı `clientMsgId`'li mesajı varsa:
   - aynı konuşmadaysa → özgün mesajın `Ack{id, seq, createdAt}`'i döner. Gönderen o konuşmanın hâlâ üyesiyse saklanan mesaj ayrıca
     olağan bir olay olarak yeniden yayınlanır (`MessageAppended`, `path: DELIVERY_PATH_REBROADCAST`, güncel hâliyle; o anki üyelere
     ve görünürlüğe göre); bu yeniden yayın konuşma başına bütçeden düşer, bütçe tükendiyse yanıt `Ack` yerine
     `Error{RATE_LIMITED, rid, retryAfterMs}`'tir. Gönderen artık üye değilse yalnız `Ack` döner, yeniden yayın yoktur (yeni bir şey
     öğrenmez, bütçe harcamaz). Tekrarın `body`/`metadata`'sı yok sayılır, özgün kazanır.
   - başka konuşmadaysa → `Error{CONFLICT, rid}` (`NOT_FOUND` değil; hedef konuşma var olsa da olmasa da aynı).
5. **Üyelik**: gönderen konuşmanın üyesi değilse ya da konuşma yoksa → `Error{NOT_FOUND, rid}` ("Üye olmayana yanıt"). Denetim
   yazma partisinin içinde, konuşma satırının kilidi tutulurken yapılır; başarısızsa `seq` harcanmaz (T4). Üyelik geçince konuşma
   başına bütçe denetlenir ve harcanır; tükendiyse `Error{RATE_LIMITED, rid, retryAfterMs}`, `seq` harcanmaz.
6. **Yazma**: yeni `seq` atanır, mesaj yazılır, gönderenin okuma imleci aynı transaction'da `lastReadSeq := seq`'e ilerler; yanıt
   `Ack{rid, id, seq, createdAt}`, ardından olay herkese gider.

Kurallar:

- Gönderenin bağlantısında `Ack` ile o mesajın `MessageAppended`'ı arasında sıra garantisi **yoktur**. İstemci kendi mesajını
  `Ack`'ten uygular (gövdeyi kendisi bilir; `id`, `seq`, `createdAt` ack'tedir) ve olayı `(conversationId, seq)` ile tekilleştirir.
- Gönderenin okuma imlecinin ilerlemesi için ayrı bir `ReadUpdated` gönderilmez. Gönderenin diğer cihazları kuralı kendileri
  uygular: `senderId` kendileri olan bir `MessageAppended` gelince `lastReadSeq := max(lastReadSeq, seq)`.
- `CONFLICT`, `LIMIT_EXCEEDED`, `INVALID_FRAME`, `NOT_FOUND`, `FORBIDDEN` kalıcıdır: aynı istek aynı yanıtı alır. `RATE_LIMITED`,
  `UNAVAILABLE`, `INTERNAL`, zaman aşımı ve bağlantı kopması geçicidir: istemci aynı `clientMsgId` ile yeniden dener
  ("Outbox kuralları").

## Silme (`DeleteMessage`)

K5: gönderen kendi mesajını siler; M2'de uygulanır. (`Yanki:Chat:AllowDeleteOwnMessage = false` ile kapatılmış bir sunucu her
`DeleteMessage`'a kalıcı `Error{FORBIDDEN, rid}` döner; `message`: "Deleting messages is not enabled."; istemci yeniden denemez.)

```json
{"rid":"…","deleteMessage":{"conversationId":"…","messageId":"…"}}
```

Sıra: çerçeve (`INVALID_FRAME`) → hız (`RATE_LIMITED`, yalnız kullanıcı başına gönderim bütçesinden ve istek kuyruğundan) → üyelik
(`NOT_FOUND`, konuşma yok ya da üye değil) → konuşma başına gönderim bütçesi (`RATE_LIMITED`; denetlenir ve harcanır) → mesaj bu konuşmada yok ya da çağıranın görünürlüğü dışında (`NOT_FOUND`) → mesajın göndereni çağıran değil (`FORBIDDEN`) →
mesaj zaten silinmiş: `Ack{id, rev}` mevcut `rev` ile, yeni `rev` ve olay **yok** → silme: yeni `rev` atanır, `body` ve
`metadata` boşaltılır, `deletedAt` yazılır; yanıt `Ack{rid, id, rev}`, ardından `MessageChanged` (güncel hâl: `body` ve
`metadata` yok, `deletedAt` var, `rev` yeni değer) her üyeye gider. Satır kalır, `seq` boşluksuz kalır.

## Olayları uygulama

- `MessageAppended{message, path}`: `message` mesajın **güncel** hâlidir (canlı yolda yeni mesaj, `rev = 0`; oynatmada silinmiş
  bir mesaj `rev > 0` ve `deletedAt` ile gelebilir). İstemci mesajı `id` ile ekler ya da günceller ve `seq` su işaretini işler.
- `MessageChanged{message, path}`: güncel hâl ve yeni `rev`. İstemci onu aşağıdaki `rev` kuralıyla uygular ve `rev` su işaretini
  işler. Elinde olmayan (tarihçedeki) bir mesajın değişikliği de **saklanır**: istemci çerçevenin taşıdığı güncel hâlin tamamını
  (mesajın bütün alanları ve `rev`) depoya yazar; mesaj sonradan geçmiş sayfasıyla gelirse `rev` kuralı uygulanır.
- **`rev` kuralı** (her kaynak için aynı): istemci her mesaj kimliği için gördüğü en yüksek `rev`'i tutar, mesajı tutsun ya da
  tutmasın. Mesaj durumunu hangi kaynaktan gelirse gelsin (`MessageAppended`, `MessageChanged`, geçmiş sayfası, değişiklik
  sayfası, `DeleteMessage`'ın `Ack{id, rev}`'i) yalnız taşıdığı `rev` saklanan `rev`'den küçük değilse uygular; küçükse durum
  yok sayılır (`seq` su işareti yine işlenir). Böylece eski bir anlık görüntüden okunmuş bir sayfa, yeniden yayın ya da yakalama
  çerçevesi daha yeni bir değişikliği (ör. silmeyi) geri alamaz; tekrar ve sıra bozulması zararsızdır.
- `MessageAppended`'ın taşıdığı `rev` `Wr`'yi ilerletmez; `MessageChanged`'ın taşıdığı `seq` `W`'yi ilerletmez.
- Tutulmayan bir tarihçe mesajının (`seq ≤ H`) `MessageAppended` durumu saklanmaz; güncel hâli geçmiş sayfasıyla gelir.

## Resume (M2)

`Hello.since[C] = W`, `Hello.sinceRev[C] = Wr`. Sunucu `Welcome`'dan sonra bağlantıyı önce canlı dağıtıma alır, sonra oynatır (T8).

**Plan.** Sunucu `since` ve `sinceRev` anahtarlarının birleşimini alır. Anahtarlar birleşimden ve üst sınır sayımından **önce**
kanonik biçime çevrilir (kanonikleşemeyen anahtar kendi ham dizgesiyle bir kez sayılır). Bir haritada aynı kanonik kimliğe düşen
birden çok anahtar varsa küçük değer geçerlidir; `since` ve `sinceRev`'deki aynı kanonik kimlik tek bir plan girdisidir. Negatif
değerler bu adımda 0'a kırpılır.

1. Birleşim `maxResumeConversations`'ı (50) aşarsa hiçbir şey oynatılmaz: `Welcome`'dan sonra tek bir `ResyncRequired{full: true}`,
   ardından boş `ReplayComplete{}` gelir. (Uyumlu istemci bunu üretmez.)
2. Geçersiz kimlikli, var olmayan ya da çağıranın üyesi olmadığı konuşmalar **sessizce atlanır**: hiçbir çerçeve, hata ya da imleç
   üretmezler (ikisi de aynı davranır; varlık sızmaz).
3. Kalan her C için (kırpılmış değerlerle): `from = max(since[C], visibleFromSeq − 1)`. `since[C] > lastSeq` ya da
   `sinceRev[C] > lastRev` ise C `ResyncRequired` alır. Aksi halde tahmini çerçeve sayısı
   `n(C) = (C since'te ise lastSeq − from) + (C sinceRev'de ise lastRev − sinceRev[C])`'dir.
4. `n(C) > 500` olan konuşmalar `ResyncRequired` alır. Kalanlar `(n, konuşma kimliğinin kanonik dizgesi)` artan sırasıyla dizilir;
   toplam 2.000'i aşacak ilk konuşma ve ondan sonrakilerin hepsi `ResyncRequired` alır (sıra artan olduğundan sonrakiler de
   aşardı). Sınırlar: konuşma başına 500, toplam 2.000 çerçeve (`docs/m2-plan.md` T8).

**Tel üzerindeki sıra** (bu bağlantıda):

1. `Welcome`.
2. Plan `ResyncRequired` alan konuşma bıraktıysa tek bir `ResyncRequired{conversationIds}` (kimlikler kanonik dizge sırasıyla).
3. Plan sırasıyla her C için: C'nin oynatma üst sınırları, C'nin oynatması başladığı anda tek ifadede okunur
   (`throughSeq = lastSeq`, `throughRev = lastRev`). Önce `since`'teyse `from < seq ≤ throughSeq` aralığındaki görünür mesajlar
   `seq` artan sırayla `MessageAppended{path: REPLAY}` (güncel hâlleriyle), sonra `sinceRev`'deyse `sinceRev[C] < rev ≤ throughRev`
   olan görünür mesajlar `rev` artan sırayla `MessageChanged{path: REPLAY}`. İki akış birbirinden bağımsızdır: `seq > from`
   olduğu için `MessageAppended` olarak gönderilmiş bir mesajın değişikliği, `rev` aralığındaysa `MessageChanged` olarak da
   gönderilir (fixture'lar bu çerçeveleri bekler; istemci için tekrar zararsızdır). Güncel bir C'de (`n(C) = 0`: `since[C]`
   `lastSeq`'e, `sinceRev[C]` `lastRev`'e eşit) plan okuması aynı zamanda C'nin üst sınır okumasıdır: sunucu ikinci bir ifade
   yapmaz, `throughSeq` ve `throughRev` plan okumasının değerleridir ve C'nin oynatması orada biter; plan okuması canlı teslim
   başladıktan sonra yapıldığı için o sınırın üstündeki her `seq` (ve `rev`) kapıdan canlı gelir.
4. `ReplayComplete{cursors}`: oynatılan her C için, plan sırasıyla, `{conversationId, throughSeq?, throughRev?}` (`throughSeq` yalnız
   C `since`'teyse, `throughRev` yalnız `sinceRev`'deyse vardır). Bu yetkili bir okumadır: istemci `W := max(W, throughSeq)`,
   `Wr := max(Wr, throughRev)` yapar; bu bağlantıda `ReplayComplete`'ten önce C'yi ya da `full`'u adlandıran bir `ResyncRequired`
   geldiyse C'nin imleci uygulanmaz ("İstemcinin imleçleri", kural 2).

`since` ve `sinceRev` boş ya da yoksa oynatma ve `ReplayComplete` **yoktur** (v1 akışları değişmez).

**Kapı ve tampon.** Oynatma planındaki her C için, C'nin oynatması bitene kadar C'nin canlı mesaj olayları o bağlantıda sınırlı bir
tamponda bekler (bağlantı başına, oynatılan konuşmalar arasında ortak; kapasite `replayLiveBufferCapacity`). C'nin oynatması
bitince tampondaki C olaylarından `seq > throughSeq` (ya da `rev > throughRev`) olanlar sırayla teslim edilir, kalanlar atılır
(oynatmada zaten vardılar). C için oynatılmayan akışın sınırı yoktur: C `since`'te değilse tampondaki bütün `MessageAppended`'lar,
`sinceRev`'de değilse bütün `MessageChanged`'lar sırayla teslim edilir (`api/fixtures/chat/resume_live_gate_after_bound.json`).
Tampondaki olaylar C'nin oynatma çerçevelerinden sonra ve `ReplayComplete`'ten önce gelir; sonra C'nin canlı olayları bekletilmeden akar. Tampon taşarsa taşmaya yol açan olayın konuşması C:
C'nin tampondaki olayları ve taşmaya yol açan olayın kendisi atılır, hemen `ResyncRequired{conversationIds:[C]}` gönderilir, C'nin oynatması bırakılır (C için başka
oynatma çerçevesi ve imleç gelmez) ve C'nin kapısı açılır: sonraki canlı olayları beklemeden teslim edilir. Konuşma kapsamlı her
`ResyncRequired{C}` aynı biçimde C'nin kapısını açar. Typing, okundu ve üyelik ipuçları kapıdan geçmez.

**Akış denetimi.** Oynatma sayfa sayfa okur ve çıkış kuyruğunun en çok yarısını doldurur, kuyruk boşaldıkça devam eder;
"kuyruk dolunca hepsini at" yoluna (`ResyncRequired{full}`) hiç girmez. Düğüm başına eşzamanlı oynatma SQL okuması sınırlıdır
(`Yanki:Realtime:ReplayMaxConcurrentReads`, varsayılan 32): bir yer yalnız bir sayfa okuması süresince tutulur ve oynatma çıkış
kuyruğunun boşalmasını beklerken bırakılır, okumayan bir istemci başkalarının resume'unu bekletmez. Sınırda bekleyen bağlantı
yalnız gecikir.

**Kullanıcı başına oynatma bütçesi.** Oynatma planı üreten Hello'lar kullanıcı başına bir jeton kovasından düşer (düğüm başına;
`Yanki:Realtime:ReplayHellosPerMinute`, varsayılan dakikada 10; `Yanki:Realtime:ReplayHelloBurst`, varsayılan anlık 10). Kova boşsa hiçbir şey oynatılmaz: `Welcome`'dan sonra planın oynatacağı
ya da `ResyncRequired` vereceği her konuşma (adım 2'den sonra kalanlar, kanonik dizge sırasıyla) tek bir
`ResyncRequired{conversationIds}`'te (liste boşsa bu çerçeve yoktur), ardından boş `ReplayComplete{}` gelir. Hello reddedilmez; istemci bunu olağan
`ResyncRequired` olarak işler.

## Okundu (`MarkRead`)

```json
{"rid":"…","markRead":{"conversationId":"…","seq":"42"}}
```

Sıra: çerçeve → hız → üyelik (`NOT_FOUND`) → `lastReadSeq := max(lastReadSeq, min(seq, lastSeq))` (geri gitmez; `lastSeq`'in
ötesi kırpılır). Yanıt `Ack{rid}`. Değer gerçekten arttıysa kullanıcının **her** bağlantısına (isteği gönderen dahil)
`ReadUpdated{conversationId, lastReadSeq}` gider; artmadıysa olay yoktur. İsteği gönderen bağlantıda `Ack` ile
`ReadUpdated` arasında sıra garantisi yoktur. Okunmamış sayısı `lastSeq − lastReadSeq`'tir.
İstemci aynı konuşma için en çok saniyede bir `MarkRead` gönderir. Başka üyelere okundu bilgisi (görüldü) M2'de yoktur.

## Üyelik ipuçları (`MembershipChanged`)

Konuşma oluşturma, üye ekleme ve çıkarma (ayrılma dahil) commit'ten sonra
`MembershipChanged{conversationId, membersRev, addedUserIds, removedUserIds}` üretir: değişiklikten sonraki her üyeye ve çıkarılan
her kullanıcıya. Oluşturma `membersRev = 1` ve bütün ilk üyeler `addedUserIds`'tedir. Hiçbir şey değişmediyse (eklenen zaten üye,
çıkarılan zaten değil) olay ve `membersRev` artışı yoktur.

İstemci: kendisi `added` ya da `removed` içindeyse veya konuşmayı tanımıyorsa `/sync` çağırır (birleştirilmiş, `[0, 2 sn]`
jitter'lı); kendisi çıkarıldıysa konuşmayı listesinden kaldırır (sunucu ona o konuşma için artık hiçbir şey vermez). Diğer
durumlarda yalnız üye listesini eskimiş sayar.

## Odak ve typing (`Focus`, `Typing`)

- `Focus{conversationIds}` bağlantının odak kümesini **değiştirir** (boş liste temizler); en çok `maxFocus` (5) konuşma, fazlası
  `LIMIT_EXCEEDED`. Listedeki konuşmalardan biri yoksa ya da çağıran üyesi değilse yanıt `NOT_FOUND`'dur ve küme değişmez. Başarı
  `Ack{rid}`. Yetki okuma döngüsünün dışında, üyeliğe karşı yapılır; her üyelik ipucunda ve en geç 60 sn'de bir yeniden
  doğrulanır, üyeliği düşen konuşma kümeden sessizce çıkar.
- `Typing{conversationId}` (`rid` yok, yanıt yok) yalnız C bağlantının yetkilendirilmiş odak kümesindeyse kabul edilir; değilse
  sessizce atılır. Bağlantı başına saniyede birden fazla `Typing` sessizce atılır; bu sınır yalnız odak ve üyelik denetiminden
  geçmiş (kabul edilmiş) `Typing`'leri sayar, odak denetiminde atılan `Typing` saniyelik hakkı tüketmez. İstemci yazarken aynı konuşma için en çok 3 sn'de
  bir gönderir ve `Typing`'i yalnız o konuşmanın `Focus` ack'inden sonra gönderir.
- Kabul edilen `Typing`, C'ye odaklanmış ve C'nin üyesi olan kullanıcıların bağlantılarına `TypingIndicator{conversationId,
  userId}` olarak gider (efemer); yazan kullanıcının kendi bağlantılarına gitmez. İstemci göstergeyi son göstergeden 5 sn sonra ya
  da o kullanıcının o konuşmadaki mesajı gelince kaldırır. "Yazmayı bıraktı" çerçevesi yoktur.

## Presence (`PresenceSubscribe`, `PresenceUpdate`)

K8: presence, kurumda oturum açmış her kullanıcıya görünür; "kim abone olabilir" denetimi yoktur.

- `PresenceSubscribe{userIds}` bağlantının abonelik kümesini **değiştirir** (boş liste temizler). Bağlantı başına en çok
  `maxPresenceSubscriptions` (200) kullanıcı; bir kullanıcının bir düğümdeki bütün bağlantılarının toplamı en çok 1.000. Aşım
  `LIMIT_EXCEEDED`, küme değişmez. Yinelenen kimlikler bir kez sayılır.
- Yanıt önce `Ack{rid}`, hemen ardından tek bir `PresenceUpdate{entries}`: istekteki her farklı kullanıcı, istekteki ilk geçiş
  sırasıyla, güncel durumuyla. Bu ilk `PresenceUpdate` isteğin yanıtının parçasıdır ve **efemer değildir**: kuyrukta kalıcı
  çerçeve gibi işlenir, dolulukta düşmez. Bilinmeyen kullanıcı kimliği `OFFLINE` görünür. Bu bir gizlilik koruması değildir:
  bir kullanıcı kimliğinin var olup olmadığı, oturum açmış her kullanıcıya konuşma uçlarının `404`'ünden zaten görünür (K8, K9).
- Sonra abone olunan bir kullanıcının durumu değiştikçe tek girdili `PresenceUpdate` gelir (efemer; kuyruk doluyken önce düşer).
- Bir kullanıcı, kümenin herhangi bir canlı düğümünde kimliği doğrulanmış en az bir bağlantısı varken `ONLINE`'dır: ilk
  bağlantısının `Welcome`'ında `ONLINE`, son bağlantısı kapanınca `OFFLINE` olur. Ölen düğümün kullanıcıları o düğüm ölü sayılınca
  (başka düğümde bağlantıları yoksa) `OFFLINE` olur. M2'de "uzakta", "rahatsız etmeyin" yoktur.

## Sınırlar ve hız (T7)

**Gelen çerçeve işleme.** Okuma döngüsü SQL beklemez. `Ping`, `Bye` ve `Typing` satır içi işlenir. Yanıt bekleyen istekler
bağlantı başına sıralı, küçük ve sınırlı bir kuyruktan geçer; kuyruk doluysa istek `RATE_LIMITED` + `retryAfterMs` alır. Aşım
bağlantıyı değil isteği reddeder; bağlantı hiçbir sınır yüzünden kapanmaz (`MaxFrameBytes` hariç, o 1009'dur).

**Statik sınırlar** (`Welcome.limits` ile duyurulur; aşım `LIMIT_EXCEEDED`):

| Ad | Varsayılan | Kapsam |
|---|---|---|
| `maxBodyLength` | 4.000 UTF-16 kod birimi (K10; saklama `nvarchar(4000)`, `docs/m2-measurements.md`) | `SendMessage.body` |
| `maxMetadataBytes` | 4.096 | `SendMessage.metadata`, UTF-8 bayt |
| `maxFocus` | 5 | `Focus.conversationIds` |
| `maxPresenceSubscriptions` | 200 (kullanıcı başına düğümde toplam 1.000) | `PresenceSubscribe.userIds` |
| `maxResumeConversations` | 50 | `since ∪ sinceRev` |
| oynatma | konuşma başına 500, Hello başına 2.000 çerçeve | "Resume (M2)" |

**Hız sınırları** (`RATE_LIMITED` + `retryAfterMs`; HTTP'de 429 + `Retry-After`). Hepsi **düğüm başınadır**: aynı kullanıcının iki
düğümdeki bağlantıları ayrı bütçe kullanır; bu bilinçli bir sınırdır. Değerler ve anahtar adları seçenek sınıfının
(`m2-contracts-seams`) işidir; davranış buradadır.

| Bütçe | Neye uygulanır |
|---|---|
| Kullanıcı başına gönderim | `SendMessage`, `DeleteMessage` (jeton kovası; ör. 10/sn, anlık 30) |
| Konuşma başına gönderim | Yalnız üyelik denetimi geçtikten sonra denetlenir ve harcanır (gönderim adım 5, silme, tekrarın yeniden yayını). Büyük konuşmalarda (ör. ≥ 100 üye) konuşmaya giden gönderimlerin toplamı; üye sayısıyla ters orantılı (ör. `250.000 / üye sayısı` mesaj/sn). Üye sayısı düğümün üye önbelleğinden yükleme yapılmadan okunur; önbellekte yoksa o istekte bütçe uygulanmaz (gönderim yazmadan önce SQL'e üye listesi için gitmez). Tek bir izinli gönderen binlerce alıcının kuyruğunu dolduramaz. §1.3'ün 1k üyeli kanalda 200 msg/s'si bu bütçenin altında kalmalıdır. |
| Bağlantı başına istek kuyruğu | Sıradaki yanıt bekleyen istekler (ör. 8) |
| Kullanıcı başına `MarkRead`, `Focus`, `PresenceSubscribe` | Her biri için ayrı kova |
| Kullanıcı başına konuşma oluşturma ve üye ekleme (HTTP) | K9: ör. dakikada 10 oluşturma, 60 ekleme. Oluşturma kovası **yeni** grup ve **yeni** DM oluşturmayı (`201`) kapsar; var olan DM'yi ya da aynı `requestId`'nin grubunu döndüren `200` kovadan düşmez |
| Kullanıcı başına oynatmalı Hello | "Resume (M2)", "Kullanıcı başına oynatma bütçesi" (ör. dakikada 10) |

**Çıkış kuyruğu taşması** mümkün olan yerde konuşma kapsamlıdır: kalıcı bir C olayı kuyruğa sığmazsa sunucu kuyruktaki C
çerçevelerini atar ve yerlerine `ResyncRequired{conversationIds:[C]}` koyar; atılacak C çerçevesi yoksa bugünkü kural geçerlidir
(kuyruk boşaltılır, `ResyncRequired{full: true}`). `ResyncRequired{C}` atılan **ilk** C çerçevesinin yerinde durur: ondan sonra
kuyruğa konmuş her çerçeveden, `ReplayComplete` dahil, önce gelir. Böylece istemci, atılan oynatma çerçevelerinin arkasındaki C
imlecini `ReplayComplete`'ten uygulamadan önce `ResyncRequired`'ı görür ("İstemcinin imleçleri", kural 2). Efemer çerçeveler %75 dolulukta önce düşer (`docs/realtime.md`).

## Hata eşlemesi

| WS `ErrorCode` | HTTP | HTTP `code` | Ne zaman | İstemci |
|---|---|---|---|---|
| `UNAUTHENTICATED` | 401 | `unauthenticated` | oturum yok/bitti | kimlik akışı |
| `INVALID_FRAME` | 400 | `bad_request` | biçim, boş gövde, geçersiz JSON metadata, desteklenmeyen konuşma türü | kalıcı |
| `FORBIDDEN` | 403 | `forbidden` | üye ama eylem yetkisi yok (başkasının mesajını silme, sahip olmayanın başkasını çıkarması) | kalıcı |
| `NOT_FOUND` | 404 | `not_found` | konuşma yok **ya da üye değil**; mesaj yok ya da görünürlük dışında; kullanıcı yok | kalıcı |
| `CONFLICT` | 409 | `conflict` | `clientMsgId` başka konuşmada kullanılmış | kalıcı |
| `LIMIT_EXCEEDED` | 422 | `limit_exceeded` | statik sınır (gövde, metadata, odak, abonelik, grup üst sınırı) | kalıcı |
| `RATE_LIMITED` | 429 | `rate_limited` | hız bütçesi, istek kuyruğu | `retryAfterMs` sonra yeniden |
| `UNAVAILABLE` | 503 | `unavailable` | geçici arka uç sorunu, drain | geri çekilmeyle yeniden |
| `INTERNAL` | 500 | `internal` | beklenmeyen hata | geri çekilmeyle yeniden |

HTTP hata gövdeleri M1'deki gibi RFC 9457'dir (`application/problem+json`): `{"title":…,"status":…,"code":…}`, 429'da ayrıca
`"retryAfterMs"` ve `Retry-After` başlığı (saniye, yukarı yuvarlanmış). Aynı `code` için gövde bayt bayt aynıdır. `Error.message`
ve `title` İngilizcedir, tanı içindir, kullanıcı verisi ve kimlik taşımaz; istemci `code`'u çevirir. Konuşma uçlarında
çatının kendi ürettiği hatalar da bu biçimdedir: `405` (yolun sunmadığı yöntem) ve `415` (desteklenmeyen içerik türü)
`code: bad_request`, `413` (gövde boyut sınırı) `code: limit_exceeded` taşır; hepsi kalıcıdır.

## Üye olmayana yanıt (T4)

Var olan ama çağıranın üyesi olmadığı bir konuşmaya yapılan her istek, **var olmayan** bir konuşmaya yapılanla aynı yanıtı alır:
WS'te aynı `Error{NOT_FOUND}` (aynı `message`), HTTP'de aynı `404` gövdesi, `since`/`sinceRev`'de aynı sessiz atlama. Bu, gönderim,
silme, okundu, odak, geçmiş, değişiklikler, üye listesi, üye ekleme ve çıkarma için geçerlidir. Üyelik denetimi ve okuma aynı
SQL ifadesindedir; denetim ile okuma arasında pencere yoktur. Çıkarılmış üye de "üye değil"dir (K7 (d)).

## Görünürlük (K7)

K7: gruba eklenen üye, ekleyen geçmişi dahil etmedikçe eklendiği andan sonrasını görür; kanallarda tüm geçmiş; çıkarılan üye
hiçbir şey okuyamaz.

- Her üyelik bir görünürlük sınırı taşır: `visibleFromSeq`. Eklemede `includeHistory = false` (varsayılan) ise
  `visibleFromSeq = lastSeq + 1`, `true` ise 1; oluşturmadaki ilk üyeler ve kanal üyeleri 1. Eklenen üyenin `lastReadSeq`'i eklendiği andaki
  `lastSeq` ile başlar (iki durumda da; geçmişi dahil edilen üye o geçmişi okunmamış görmez).
- Geçmiş, değişiklikler, oynatma, sıralayıcı doldurma, yakalama ve canlı teslim `seq < visibleFromSeq` olan mesajları o üyeye hiç
  vermez; o mesajların değişiklikleri (`rev`) de verilmez. Bu `seq` ve `rev` değerleri o üyenin su işareti için delik değildir
  (yetkili okumaların aralığı onları kapsar).
- Çıkarılan üye sunucudan o konuşma için hiçbir şey okuyamaz (K7 (d)); yeniden eklenirse sınır yeniden hesaplanır.

## HTTP API (M2)

Hepsi oturum ister (Bearer ya da çerez; M1 kuralları). Gövdeler `application/json`, alan adları lowerCamelCase, `int64` dizge.
Konuşma türü `"dm" | "group" | "channel"`, üye rolü `"member" | "admin" | "owner"`. Mesaj nesnesi, `yanki.v1.ChatMessage`'ın
proto3 JSON'udur (WS'teki ile aynı; boş alanlar yazılmaz). Aksi yazılmadıkça dizilerin sırası tanımsızdır.

### `GET /api/v1/sync`

Kullanıcının **şu anki** üyeliklerinin tam listesi; sayfalama yoktur. Listede olmayan konuşmanın üyesi değildir.

```json
{
  "conversations": [
    {
      "id": "…", "type": "group", "title": "Proje",
      "lastSeq": "120", "lastRev": "3", "lastReadSeq": "118", "visibleFromSeq": "1",
      "membersRev": "4", "role": "member", "lastMessageAt": "2026-11-28T09:00:00Z"
    }
  ],
  "serverTime": "2026-11-28T09:00:01Z"
}
```

`title` yalnız grup/kanalda (yoksa alan yok), `dmPeerId` yalnız DM'de (karşı taraf), `lastMessageAt` mesaj yoksa yok. Okunmamış
= `lastSeq − lastReadSeq`. Sorgu `messages`'a dokunmaz.

### `GET /api/v1/conversations/{id}/messages`

Sorgu: `beforeSeq` **ya da** `afterSeq` (ikisi birden 400), `limit` (1–100, varsayılan 50; aralık dışı 400). Yanıt:

```json
{"messages": [ChatMessage, …], "rangeFrom": "71", "rangeTo": "120", "hasMore": true}
```

`messages` her zaman `seq` artan sıradadır. **Aralık yetkilidir**: `rangeFrom ≤ seq ≤ rangeTo` olan her görünür mesaj
`messages`'tadır. Sayfa, üyelik ve görünürlük ile `lastSeq` tek ifadede (aynı anlık görüntüde) okunur. `V = visibleFromSeq`:

| Biçim | Seçilen | `rangeTo` | `rangeFrom` | `hasMore` |
|---|---|---|---|---|
| imleçsiz (son sayfa) | `V ≤ seq ≤ lastSeq` olanların en yenileri, en çok `limit` | `lastSeq` | `hasMore` ise dönen en küçük `seq`, değilse `V` | dönen en küçük `seq`'in altında görünür mesaj var mı |
| `beforeSeq=B` | `V ≤ seq < B` olanların en yenileri | `min(B − 1, lastSeq)` | aynı kural | aynı kural |
| `afterSeq=A` | `seq > max(A, V − 1)` olanların en eskileri, en çok `limit` | `hasMore` ise dönen en büyük `seq`, değilse `lastSeq` | `max(A + 1, V)` | dönen en büyük `seq`'in üstünde mesaj var mı |

`rangeFrom > rangeTo` boş aralıktır (ör. `afterSeq ≥ lastSeq`). Üye değilse ya da konuşma yoksa `404 not_found`.

### `GET /api/v1/conversations/{id}/changes`

Sorgu: `sinceRev` (zorunlu, ≥ 0), `limit` (1–100, varsayılan 100). `rev > sinceRev` olan görünür mesajlar, güncel hâlleriyle,
`rev` artan sırada:

```json
{"changes": [ChatMessage, …], "rangeFromRev": "4", "rangeToRev": "9", "hasMore": false}
```

`rangeFromRev = sinceRev + 1`; `rangeToRev` `hasMore` ise dönen son mesajın `rev`'i, değilse `lastRev` (anlık görüntüde). Aralık
yetkilidir: aralıktaki dönmeyen `rev` değerleri üzerine yazılmış ya da görünürlük dışındadır. Bir mesaj iki kez değiştiyse
yalnız son `rev`'iyle bir kez görünür.

### `GET /api/v1/conversations/{id}/members`

`{"membersRev": "4", "members": [{"userId": "…", "role": "owner"}, …]}`, üye listesi ve sürümü tek ifadeden.

### `POST /api/v1/conversations/dm`

Gövde `{"userId": "…"}`. İdempotenttir (T10): iki kullanıcı arasında en çok bir DM vardır; aynı anda iki taraf oluştursa da ikisi
aynı konuşmayı alır. Yeni oluşturulduysa `201`, zaten varsa `200`; gövde ikisinde de `{"conversation": <sync satırı>}`. Yalnız
`201` `MembershipChanged` üretir. Sıra: gövde ya da kimlik biçimi → `400 bad_request`; kendisiyle DM → `400 bad_request`; kullanıcı
yoksa ya da etkin değilse → `404 not_found`; DM zaten varsa → `200` (hız kovasına dokunmaz); kullanıcının oluşturma kovası boşsa →
`429` + `Retry-After`; oluşturma → `201` (kovadan düşer). Aynı anda iki taraf oluşturursa ikisi de kovadan düşebilir.

### `POST /api/v1/conversations/group`

Gövde `{"requestId": "…", "memberUserIds": ["…"], "title": "…"}` (`title` isteğe bağlı). Oluşturan her zaman üye ve sahiptir
(listede olsa da olmasa da); yinelenenler bir kez sayılır. Yanıt `201 {"conversation": <sync satırı>}` ve
`MembershipChanged{membersRev: 1}`.

**İdempotentlik** (T10). `requestId` istemcinin seçtiği bir UUID'dir (zorunlu; UUIDv7 önerilir), bir oluşturma isteği için bir
kez üretilir ve her denemede aynıdır (`clientMsgId` gibi). Anahtar `(oluşturan, requestId)`'dir ve grup var oldukça saklanır;
başka kullanıcının aynı `requestId`'si ayrı bir anahtardır. Aynı anahtarla gelen tekrar, ilk isteğin oluşturduğu grubu döndürür:
`200 {"conversation": <sync satırı>}` (güncel hâliyle), `MembershipChanged` ve `membersRev` artışı yok, oluşturma kovasından düşmez;
tekrarın `memberUserIds`/`title`'ı yok sayılır, ilk istek kazanır. Oluşturan o grubun artık üyesi değilse (ayrıldı ya da çıkarıldı) tekrar `404 not_found` alır
("Üye olmayana yanıt"). Aynı anahtarla eşzamanlı iki istek tek grup oluşturur; ikisi de aynı grubu alır.

Sıra (ilk başarısız adımın yanıtı döner): gövde biçimi (nesne değil, `requestId` yok ya da biçimce geçersiz, liste dizi değil,
listede biçimce geçersiz kimlik, `title` dizge değil ya da boş) → `400 bad_request`; anahtar zaten varsa → yukarıdaki `200` ya da
`404`; `title` grup başlığı sınırını (`Yanki:Chat:MaxGroupTitleLength`, varsayılan 200 Unicode kod noktası)
aşarsa → `422 limit_exceeded`; oluşturma kovası boşsa → `429`; yinelenenler ve oluşturan çıkarıldıktan
sonra `1 + liste uzunluğu` grup üst sınırını aşarsa → `422 limit_exceeded` (bu denetim hiçbir kullanıcı aranmadan, yalnız listenin
uzunluğuyla yapılır); bilinmeyen ya da etkin olmayan kullanıcı → `404 not_found`; oluşturma.

K9: her kullanıcı kurumdaki her kullanıcıyı ekler; grup üst sınırı varsayılan 250, yapılandırılabilir; kullanıcı başına
oluşturma ve ekleme hız sınırı; başkasını yalnız sahip çıkarır.

### `POST /api/v1/conversations/{id}/members`

Gövde `{"userIds": ["…"], "includeHistory": false}`. Herhangi bir üye ekleyebilir (K9). Zaten üye olanlar yok sayılır. Yanıt
`200 {"membersRev": "5", "added": ["…"]}`; `added` boşsa `membersRev` artmaz ve olay yoktur. `includeHistory` için "Görünürlük (K7)".

Sıra (ilk başarısız adımın yanıtı döner; hata durumunda hiçbiri eklenmez): çağıran üye değil ya da konuşma yok → `404`; konuşma
grup değil (DM, kanal) → `400 bad_request`; gövde biçimi (nesne değil, `userIds` dizi değil, biçimce geçersiz kimlik) → `400`;
ekleme kovası boşsa → `429`; yinelenenler çıkarıldıktan sonra liste uzunluğu tek başına grup üst sınırını aşarsa → `422
limit_exceeded` (kullanıcı aranmadan); bilinmeyen ya da etkin olmayan kullanıcı → `404`; mevcut üyeler + eklenecekler üst sınırı
aşarsa → `422 limit_exceeded`; ekleme. Üyelik ilk adım olduğundan üye olmayan, konuşmanın türünü ya da üye sayısını öğrenemez.

### `DELETE /api/v1/conversations/{id}/members/{userId}`

Sıra: çağıran üye değil → `404`; konuşma grup değil → `400`; hedef çağıranın kendisi → ayrılma; değilse çağıran sahip değil →
`403 forbidden`; hedef üye değil → `200` (değişiklik ve olay yok; biçimce geçersiz `{userId}` da var olmayan bir kullanıcı gibi bu
yola düşer, "Kimlikler ve sayılar"). Yanıt `200 {"membersRev": "6"}`. Sahip ayrılırsa ve başka üye
varsa sahiplik en eski katılan üyeye (eşitlikte kanonik kimlik dizgesi en küçük olana) geçer (K9). Son üye ayrılırsa konuşma
üyesiz kalır.

## Uzlaşma ve jitter (T3 iii, T8)

İstemci `GET /api/v1/sync`'i şu anlarda çağırır; aynı anda bekleyen çağrılar tek çağrıda birleşir:

- **Soğuk başlangıç** (uygulamanın ilk bağlantısı): `Welcome`'dan hemen sonra, jitter'sız.
- **Yeniden bağlanma** (`Welcome` sonrası, ilk bağlantı değil): `[0, 8 sn]` düzgün dağılımlı gecikmeyle (dalga yayılır; §1.3
  madde 4'ün 15 sn'lik uzlaşma ölçütü 5 + 8 sn'ye sığar).
- **`ResyncRequired`**: `[0, 1 sn]` gecikmeyle; ardından listelenen (ya da `full` ise bilinen bütün) konuşmalar su işaretlerinden
  HTTP ile doldurulur.
- **Bağlıyken periyodik**: 10 dk ± 1 dk (`[9, 11] dk` düzgün).
- `MembershipChanged` (yukarıdaki koşulla).

`/sync` yanıtında her C için: bilinmeyen C eklenir; listede olmayan C kaldırılır; `lastSeq > W` ise `seq` deliği, `lastRev > Wr`
ise `rev` deliği vardır ve doldurulur; `visibleFromSeq` "su işareti" kural 3'e göre işlenir; `lastReadSeq` en yüksek değer
kazanır.

## Uç listesi ve ilk deneme

M2'de uç listesi istemcinin yapılandırmasından gelir; sunucu uç listesi duyurmaz.

- İstemci bir **uç listesi** alır (bir ya da daha çok tam WS URL'i). İlk bağlantı listeden düzgün rastgele
  seçilen bir uçla başlar; her yeniden bağlanma denemesi listedeki **sonraki** uca gider (sırayla, sona gelince başa). Tek uçlu
  listede bu bir şey değiştirmez.
- **Kontrolsüz kopma** (kurulu bir bağlantının `Reconnect` çerçevesi olmadan kapanması: 1006, pong zaman aşımı, 1001/1011
  çerçevesiz, vb.) sonrasındaki **ilk** deneme sonraki uca, `[0, 2.000 ms]` düzgün dağılımlı gecikmeyle gider; sonraki denemeler
  olağan üstel geri çekilmeyi izler. `Reconnect{draining}` sonrası deneme `[0, delayMs]` gecikmeyle sonraki uca gider. 1013 olağan
  geri çekilmeyle sonraki uca gider.

## Outbox kuralları (T11)

- `clientMsgId` mesaj oluşturulurken bir kez üretilir ve kalıcı olarak saklanır; her deneme aynı değeri kullanır.
- Konuşma başına aynı anda **tek** gönderim uçar: bir sonraki, öncekinin `Ack`'i (ya da kalıcı hatası) gelmeden gönderilmez.
  Böylece reddedilen ya da yeniden denenen bir çerçeve konuşma içi sırayı bozamaz.
- Geçici hatalarda (yukarıdaki tablo) aynı `clientMsgId` ile yeniden denenir; `RATE_LIMITED`'da en erken `retryAfterMs` sonra.
  Bağlantı koptuğunda uçan gönderim yeni bağlantıda yeniden gönderilir.
- Outbox kaydı ancak ack'in sonucu (mesaj `id`, `seq`) yerel depoya aynı atomik yazımda uygulandıktan sonra silinir.
- Kalıcı hatada kayıt silinmez; kullanıcıya "gönderilemedi" olarak gösterilir (sıradaki gönderim devam eder). Ayrıntılı politika
  `docs/client-core.md`'dedir.

## Mesh (M2)

Düğümler arası sözleşme `api/proto/yanki/cluster/v1/mesh.proto`'dadır; istemciler onu görmez. Kurallar (T9, T3 i):

- Mesh'e M2'de yalnız `api` rolündeki düğümler katılır. Çift başına tek akış; her olay her peer'e yayınlanır, alıcı süzer.
- Yük, istemciye gidecek **kodlanmış `ServerFrame`** ile bir yönlendirme başlığıdır (`kind`, `conversationId`, `seq`/`rev`,
  `membersRev`, `ephemeral`, `userIds`, `senderUserId`). Alıcı düğüm çerçeveyi yeniden kodlamaz. `MESSAGE_CHANGED` de değişen
  mesajın `seq`'ini taşır; alan düğüm görünürlük sınırını (K7) peer'den gelen değişikliğe yereldekiyle aynı biçimde uygular.
- `link_seq`: kalıcı her `Publish` ve `NodePresence` için, (gönderen enkarnasyonu, alıcı peer) başına 1'den başlayıp birer artar
  ve aynı enkarnasyonun yeniden kurulan bağlantılarında sürer; efemer çerçeveler numara tüketmez. Numara yalnız bağlantı **açıkken**
  kuyruğa konan çerçeveye verilir: bağlantı kapalıyken o peer için hiçbir şey kuyruğa konmaz ve numaralanmaz, bağlantı düşünce
  kuyruğunda kalan çerçeveler atılır (yeniden kurulmada tekrar gönderilmez). Boşluk, kontrolsüz kopma, yeniden kurulma ve
  "`cluster_nodes`'ta canlı ama erişilemeyen peer" sunucu tarafı yakalamayı (T3 i) tetikler. `NodeBye`'dan sonra temiz
  biten bağlantı tetiklemez (`NodeBye`'dan sonra sıfırlanan bağlantı kontrolsüz kopmadır). Kontrolsüz kopmadan sonra yeniden kurulma, `NodeHello.lastLinkSeq` ne olursa olsun **her zaman** yakalamayı
  tetikler; `lastLinkSeq` yalnız tanı içindir (loglanır), kayıp kararı ona dayanmaz.
- **Bir enkarnasyonla ilk bağlantı da yakalamayı tetikler** (peer'in yeni enkarnasyonu ya da alıcının kendisi yeniden
  başlamış olsun): bağlantı kapalıyken peer için hiçbir şey kuyruğa konmadığından, peer'in istemcilere hizmete başlamasıyla
  bu bağlantının kurulması arasında yazdıkları başka hiçbir yoldan gelmez. Alt sınır şu ikisinin büyüğüdür: peer'in
  `NodeHello.incarnation` kimliğindeki zaman (UUIDv7, peer'in süreç başlangıcındaki saati; o enkarnasyonun bütün kimlikleri
  ondan sonradır) eksi pay; alıcının kendi süreç başlangıcı (alıcının saati) eksi geçerli pay artı izin verilen saat kayması
  (aşağıdaki büyütme dahil). Üst sınır yoktur. Eski enkarnasyonun bağlantısı kopmuş görünmeden (yarı açık akış) yeni
  enkarnasyondan `NodeHello` gelirse, eski bağlantı kontrolsüz kopmuş sayılır ve kendi sınırıyla yakalama çalışır; `NodeBye`
  ile bitmiş eski bağlantı için çalışmaz.
- **Yakalama penceresinin alt sınırı, bağlantı tetikleyicilerinde** (kontrolsüz kopma, `link_seq` boşluğu, yeniden kurulma):
  o bağlantıda peer'den sırası bozulmadan alınan son **filigran** eksi pay. Filigran şu ikisinin büyüğüdür: sırası bozulmadan
  (`link_seq` = önceki + 1) alınan son `Publish`'in `event_id`'sindeki zaman ve sırası bozulmadan alınan son `Heartbeat`'in
  `ts`'i. `event_id` bir UUIDv7'dir; onu üreten düğümün, kimliğin üretildiği andaki saatini taşır. `Heartbeat.ts`, gönderenin
  `Heartbeat`'i `Publish` çerçeveleriyle **aynı, sıralı peer kuyruğuna** koyduğu andaki saatidir; `Heartbeat` bu kuyruğun dışından
  (öne geçerek ya da ayrı bir yoldan) gönderilmez. Böylece o bağlantıda `Heartbeat`'ten sonra gelen her çerçeve `ts`'te ya da
  sonrasında kuyruğa konmuştur ve kimliği en erken `ts` eksi paydır; ondan önce kuyruğa konanlar ise sıralı akışta ondan önce
  alınmıştır. Kaybolan çerçevelerin kimlikleri de aynı düğümün saatinden olduğu için sınır iki düğüm arasındaki saat kaymasına
  ve çerçevelerin peer kuyruğunda ne kadar beklediğine bağlı değildir; sessiz bir peer'in `Heartbeat`'leri pencerenin büyümesini
  önler. "Sırası bozulmadan" bir `Heartbeat`, o bağlantıda kendisinden önce boşluk görülmeden alınmış olandır (`Heartbeat`
  numara taşımaz; akış sıralıdır). Boşlukta filigran, boşluğu açığa çıkaran çerçeveden önce alınmış olanlardan hesaplanır;
  `NodePresence`, efemer çerçeveler ve `Heartbeat` dışındaki denetim çerçeveleri (`HeartbeatAck` dahil) filigranı ilerletmez.
  Filigran bağlantı başınadır: bir bağlantının `Heartbeat`'i başka bir bağlantının sınırını ilerletmez; önceki bağlantıda
  kaybolanları o bağlantının kendi tetikleyicisi (kontrolsüz kopma, yeniden kurulma) kapsar. Yeniden kurulmada sınır, kopan
  bağlantının sınırıdır (kopmada hesaplanan değer). Bağlantı kurulduğundan beri o bağlantıda sırası bozulmadan hiç `Publish` ya
  da `Heartbeat` alınmadıysa sınır, alıcının o bağlantıyı kurduğu an (alıcının kendi saati) eksi (geçerli pay + izin verilen
  saat kayması)'dır; geçerli pay, ölçülen kayma izin verileni aşınca aşağıdaki gibi büyütülmüş paydır.
- **Kimlik saati tek yönlüdür**: `event_id`'ye ve `incarnation`'a dayanan sınırlar, yazan düğümün kimlik saatinin geri
  gitmediğini varsayar. Bu yüzden bir süreç ürettiği her UUIDv7'yi (mesaj kimliği, olay kimliği, enkarnasyon) tek, süreç
  başına monoton bir kaynaktan alır: kimliğin zamanı = en büyük(son verilen zaman, şimdi); aynı milisaniyedeki kimlikler de
  üretim sırasıyla artar. Duvar saati geri adımlarsa (Windows Time büyük farkta adımlar) kimlik zamanı saat yetişene kadar
  ilerlemez, geri gitmez. Sunucudaki kaynak `Yanki.Core.Ids.UuidV7` (`UuidV7.Shared`, DI'da tekil); tek başına
  `Guid.CreateVersion7()` bu kurala uymaz (monoton değildir).
- **Yakalamanın kapsamı**: yakalama, kimlik zamanı pencereye düşen **mesajları** güncel durumlarıyla yeniden teslim eder
  (`IDeliveryReader.ReadRecentAsync`). Kaybolan çerçevedeki daha eski bir mesajın değişikliği (`MESSAGE_CHANGED`: düzenleme,
  silme), eski bir mesajın tekrar gönderimle yeniden yayını (T3 ii), `MEMBERSHIP_CHANGED` ve `READ_UPDATED` hiçbir pencereye
  girmez; bunlar istemci uzlaşmasıyla (T3 iii) gelir. Bu sınır yalnız düğüm ölümünde değil, her bağlantı kaybında geçerlidir.
- **Pay** (`Yanki:Cluster:CatchUpMarginMs`), bir kimliğin üretilmesiyle o kimliği taşıyan olayın yayınlanması arasındaki en
  uzun süreden (kilit ve havuz beklemesi dahil yazma transaction'ı) büyük olmalıdır: kimliği daha eski olup daha sonra
  yayınlanan bir mesaj da böylece pencerede kalır (kapsam aşağıda). Aşağıdaki periyodik koşunun sınırı alıcının saatine dayandığından pay, bu süre
  ile izin verilen saat kaymasının (`Yanki:Cluster:MaxClockSkewMs`) toplamından da büyük olmalıdır. Varsayılan 10.000 ms'dir. Kodun
  bir kimliğin üretilmesiyle olayının yayınlanması arasında izin verdiği en uzun süre veritabanı komut zaman aşımı artı havuz
  beklemesi artı bağlantı yeniden denemeleridir (mesh düğümünde varsayılan olarak yeniden deneme yoktur); kimlik üreten bir yazma
  sunucuda aynı kimlikle yeniden denenmez. Varsayılan pay host'un bu değerlerdeki varsayılanlarına dayanır
  (`docs/configuration.md`); başlangıçta seçenek doğrulaması payın izin verilen kaymadan büyük olduğunu, sunucu barındırması
  da payı veritabanı ayarlarına karşı denetler.
- **Pencerenin üst sınırı yoktur**: okuma sona kadar gider (okuma sırasında commit edilmiş en yeni mesaja kadar).
- **Periyodik yakalama** (`cluster_nodes`'ta canlı ama erişilemeyen peer, T3 i): her koşu, bir önceki koşunun üst sınırı eksi
  paydan başlar. Bir koşunun üst sınırı, alıcının o koşuyu okumaya başladığı andır (alıcının saati; okuma o andan sonra başlar ve sona
  kadar gider). İlk periyodik koşunun "önceki koşusu", bağlantının kopmasıyla tetiklenen koşudur; peer'e hiç ulaşılamadıysa
  ilk koşu, alıcının ona ilk kez ulaşmayı denediği an eksi paydan başlar.
- Peer başına gönderim kuyruğu sınırlıdır: yavaş peer göndereni bekletmez; kuyruk taşarsa bağlantı düşürülür (T3 i işler). Efemer
  çerçeveler dolulukta önce düşer.
- `Heartbeat` gönderenin o bağlantıda o ana kadar verdiği son `link_seq`'i de taşır; alan, aldığı son `link_seq`'ten büyük
  bir değer görürse bunu `link_seq` boşluğu sayar (ardından trafik gelmese de kayıp bir çerçeve bir Heartbeat aralığında
  görülür). Kabul eden taraf bağlantı olayını (`Established`/`Restored`) arayanın bu bağlantıdaki ilk çerçevesi gelene kadar
  bekletir: arayan bağlantısını kabul edenin `NodeHello`'sundan sonra açar, kurulma anında yayınlanan bir olay böylece ya
  bağlantıdan ya o olayın yakalamasından gelir (`docs/cluster.md` "El sıkışma").
- `Heartbeat` (yukarıdaki filigran) ve `HeartbeatAck` saat kaymasını da ölçer. `Heartbeat.ts` kuyruğa konma anı olduğundan
  kuyrukta bekleme gidiş-dönüş süresine girer; kayma tahmininin hatası gidiş-dönüşün yarısıyla sınırlıdır. Ölçülen kayma izin verilen kaymayı aşarsa alıcının saatine dayanan
  sınırlarda (bağlantı kuruluş anı, alıcının süreç başlangıcı, periyodik koşu) kullanılan pay ölçülen kayma kadar büyütülür ve
  olay hata olarak kaydedilir (T3 i). `event_id`'ye ve `incarnation`'a dayanan sınırlar iki düğüm arasındaki kaymadan
  etkilenmez; yazan düğümün saatinin geri adımından ise yukarıdaki monoton kimlik saati korur.
- Kimlik taşıma katmanındandır (K4: karşılıklı TLS, yerel yapılandırmadaki parmak izi ya da özne izin listesi). Mesh TLS'siz çalışmaz; kimliği doğrulanmamış peer'den hiçbir çerçeve kabul edilmez.

## Altın fixture biçimi (v1)

`api/fixtures/ws/<isim>.json`:

```json
{
  "description": "Successful handshake followed by a ping round-trip",
  "frames": [
    { "dir": "c2s", "json": { "rid": "0190f0a1-0000-7000-8000-000000000001", "hello": { "protoVersion": 1, "token": "dev:u1", "deviceId": "…" } } },
    { "dir": "s2c", "json": { "id": "0190f0a1-0000-7000-8000-000000000002", "welcome": { "sessionId": "…", "userId": "…", "heartbeatIntervalMs": 25000 } } },
    { "dir": "c2s", "json": { "ping": { "ts": "1725540000000" } } },
    { "dir": "s2c", "json": { "id": "…", "pong": { "ts": "1725540000000" } } }
  ]
}
```

- `dir`: `c2s` istemciden sunucuya, `s2c` sunucudan istemciye, `server-action` sunucu tarafı test kancasına talimat
  (`{"dir":"server-action","action":"drain"}`; hiçbir istemci çerçevesi drain tetikleyemez). İstemci oynatıcısı bu girdileri atlar.
  Eylemler: `drain` (düğüm drain'e başlar), `revoke-session` (fixture'ın tek kimliği doğrulanmış bağlantısının oturumu
  sona erer; sunucu testi bunu iptal yoklamasının yaptığı çağrıyla, `ISessionConnectionCloser` ile yapar).
- Üst seviye `"close": {"code": N}` — sunucu son çerçeveden sonra bağlantıyı bu kodla kapatır. Sunucu testleri kodu
  doğrular; istemci testleri kapanışı oynatır ve istemcinin kod tablosundaki beklenen duruma (`closed`/`reconnecting`) geçtiğini doğrular.
- Üst seviye `"clientReplay": false` — dizi istemci tarafı protokol ihlali içerir (Hello öncesi Ping, ikinci Hello,
  desteklenmeyen sürüm); uyumlu bir istemci bunu üretemez, yalnızca sunucu sözleşme testleri çalıştırır. İstemci oynatıcısı atlandığını raporlar.
- Sunucu testleri `c2s` çerçevelerini gönderip `s2c` çerçevelerini **yapısal olarak** doğrular (UUID/zaman alanları `"…"` ise yalnızca varlık ve tip kontrol edilir; `"…"` sayı alanları için de geçerlidir).
- İstemci testleri tersini yapar: sahte sunucu `s2c` çerçevelerini oynatır, istemcinin ürettiği `c2s` çerçeveleri **alt küme** olarak doğrulanır
  (fixture'ın yazdığı her alan eşleşmeli, istemcinin eklediği fazladan alanlar yok sayılır). `c2s` çerçevelerdeki `rid` karşılaştırılmaz
  (istemci üretir); oynatıcı fixture-rid → gerçek-rid eşlemesini sonraki `s2c` yanıtlarına (`Ack`, `Error`) uygular.
  İlk `Hello`'daki `token`, `deviceId` ve `client` alanları test istemcisini yapılandırır. İstemcinin kendiliğinden üretmediği
  `c2s` çerçeveleri (`bye`) oynatıcının tetikleyici kancasıyla üretilir.
- İstemcinin seçtiği alanlar `c2s` karşılaştırmasında yok sayılır: `rid` ve `ping.ts`. `s2c` `pong.ts`, istemcinin gerçekten
  gönderdiği `ping.ts` ile yankılanır (sunucu davranışının aynısı).
- `s2c` çerçevelerdeki `"…"` yer tutucuları istemci oynatıcısı tarafından alan adına göre gerçek değerlerle doldurulur
  (`serverTime`/`*Time`/`*At` → RFC 3339 zaman, `id`/`*Id` → UUIDv7, diğerleri → işaret dizgesi) ve çerçeve `ServerFrame`
  şemasına göre doğrulanır; ayrıştırılamayan bir fixture sessiz bir yeniden bağlanma yerine açık hata verir.
- `int64` alanlar proto3 JSON gereği **string** olarak yazılır (`"ts": "1725540000000"`).

## Altın fixture biçimi v2 (M2)

M2 akışları `api/fixtures/chat/<isim>.json` altındadır. v1 dosyaları (`api/fixtures/ws`) ve onları koşan bugünkü koşucular
değişmez; v2 ayrıştırıcısı (`@yanki/test-utils` `loadFlowFixtures`, `Yanki.ContractTests` `FlowFixture`) iki klasörü de okur ve
bir v1 dosyasını tek aktörlü bir v2 akışına çevirir (aşağıda). Fixture dosyalarını yalnız lider değiştirir.

### Kök

| Alan | Anlamı |
|---|---|
| `format` | `2` (zorunlu; v1 dosyalarında yoktur) |
| `description` | zorunlu |
| `seed` | başlangıç durumu: `users` ve `conversations` (aşağıda) |
| `actors` | `{"<aktör>": {"user": "<kullanıcı>"}}`; aktör **bir bağlantıdır**. Yoksa her tohum kullanıcısı aynı adlı bir aktördür |
| `limits` | isteğe bağlı fixture düğmeleri; koşucu kendi seçeneklerine eşler: `userSendBurst`, `userSendPerSecond`, `replayLiveBufferCapacity`, `maxBodyLength`, `maxFocus`, `maxPresenceSubscriptions`, `maxGroupMembers` |
| `clientActor` | istemci koşucusunun kendi gözünden oynatabileceği aktör; yoksa istemci koşucusu akışı atlandı olarak raporlar |
| `steps` | sıralı adımlar |

**Tohum.** `users`: mantıksal adlar (`"alice"`). `conversations[]`: `name`, `type` (`dm` | `group` | `channel`), `owner` (grupta
zorunlu), `members` (ad ya da `{"user", "visibleFromSeq", "role"}`; DM tam iki üye, sahipsiz), `title`, `messages`
(`[{"sender", "count"}]`, sırayla eklenir; gövde `"seed <seq>"`; gönderim kuralları gibi gönderenin okuma imlecini ilerletir),
`deleted` (`seq` listesi; mesajlardan sonra bu sırayla silinir, her biri sıradaki `rev`'i alır), `lastRead`
(`{"<kullanıcı>": seq}`, `MarkRead` anlamıyla). Tohumdan sonra her konuşmanın `membersRev`'i 1'dir. Kimlikleri koşucu seçer.

### Adımlar

| `dir` | Biçim | Anlamı |
|---|---|---|
| `c2s` | `{actor, json}` | Yer tutucular doldurulup metin olarak gönderilir. Aktörün açık bağlantısı yoksa önce açılır. |
| `s2c` | `{actor, json}` | Aktörün bağlantısındaki **sıradaki** çerçeve eşleşmeli. |
| `s2c` | `{actor, unordered: [json, …]}` | Sıradaki N çerçeve, herhangi bir sırayla, bu N beklentiyle birebir eşleşmeli (ör. `Ack` ve kendi `MessageAppended`'ı). |
| `s2c` | `{actor, messages: {conversation, fromSeq, toSeq, event?, path?}}` | Sıradaki `toSeq − fromSeq + 1` çerçeve, `seq` artan sırayla, tohumlanmış mesajların `event` (varsayılan `messageAppended`) çerçeveleri: `message.id = {{msg:c:n}}`, `conversationId`, `seq`, `senderId`, gövde `seed <n>` (silinmişse gövde yok), `path` verildiyse o değer. |
| `s2c` | `{actor, close: {code}}` | Sunucu bağlantıyı bu kodla kapatmış olmalı. |
| `http` | `{actor, request: {method, path, json?}, response: {status, json?, headers?}}` | Aktörün kullanıcısının oturumuyla HTTP isteği; yanıt yapısal eşleşir, `headers` küçük harfli adlarla alt küme. |
| `barrier` | `{actor}` | Koşucu `Ping{ts}` gönderir (kendi seçtiği `ts`); sıradaki çerçeve o `Pong` olmalı. "Bu aktöre bu noktaya kadar başka bir şey gelmedi" demektir. |
| `drop` | `{actor}` | Koşucu bağlantıyı el sıkışmasız düşürür. |
| `server-action` | `{action, actor?}` | `drain`; `revoke-session` (aktörün bağlantısının oturumu); `pause-replay` (aktörün **sonraki** Hello'sunun oynatması planlamadan ve plan `ResyncRequired`'ından sonra, ilk okumadan önce bekler); `pause-replay-after-bound` (aktörün **sonraki** Hello'sunun oynatması, plandaki ilk konuşmanın üst sınırları okunduktan sonra, o konuşmanın ilk oynatma çerçevesinden önce bekler; bu arada gelen canlı olaylar sınırın üstündedir); `resume-replay` (ikisini de sürdürür). Planın ilk konuşması güncelse (`n = 0`, "Resume (M2)" tel sırası adım 3) onun üst sınır okuması plan okumasının kendisidir: iki bekleme de güncel konuşmaların plan okumasının sınırlarıyla tamamlanmasından önce olur ve bu arada commit edilen her `seq` o sınırın üstünde, kapıdan canlı gelir. |

### Yer tutucular

`{{…}}` biçimindedir:

- Değer üretenler (her dizgede, yolun içinde de): `{{user:<kullanıcı>}}`, `{{conv:<konuşma>}}`, `{{msg:<konuşma>:<seq>}}` (yalnız
  tohumlanmış mesajlar), `{{token:<aktör>}}` (aktörün kullanıcısı için geçerli bir oturum belirteci; her aktör ayrı oturum),
  `{{ref:<ad>}}` (daha önce bağlanmış değer).
- Yalnız beklentide ve dizgenin tamamı olarak: `"…"` (var, değeri önemsiz), `"{{bind:<ad>}}"` (var; ilk geçişte değeri `<ad>`'a
  bağlar, sonraki geçişlerde bağlı değere eşit olmalı), `"{{absent}}"` (alan yok ya da `null`).
- Bir beklenti dizisinin ilk öğesi `"{{unordered}}"` ise kalan öğeler sırasız (çoklu küme) eşleşir.

Eşleşme v1'deki gibidir: nesneler alt küme, diziler aynı uzunluk ve sıra, `int64` dizge/sayı farkı normalize edilir.

### Koşucular

- **Sunucu koşucusu** (xUnit, `m2-hub-inbound`; SQL'li host'ta `m2-integration`; asgari başvuru sunucusunda
  `@yanki/test-utils`): tohumu uygular, `limits`'i ayarlar, adımları sırayla yürütür. Akış bitince açık bağlantıları kapatır.
- **İstemci koşucusu** (Vitest, `m2-client-core`): yalnız `clientActor` adımlarını kullanır: `s2c` çerçevelerini oynatır, `c2s`
  çerçevelerini alt küme olarak doğrular (`rid`, `ping.ts` ve istemcinin ürettiği kimlikler karşılaştırılmaz, bağlanır), `http`
  adımlarında istemcinin isteğini doğrular ve fixture'ın yanıtını verir. Diğer aktörlerin adımları, `barrier` ve `server-action`
  atlanır. Yer tutucuların değerini kendisi üretir.
- **v1'in v2 karşılığı**: tek aktör `client`, tohum boş, belirteçler olduğu gibi; her `frames[]` girdisi aynı `dir` ile `client`'ın
  adımı olur, üst düzey `close` sona bir `{dir: "s2c", close}` adımı olarak eklenir; `clientReplay: false` ise `clientActor` yoktur,
  değilse `client`'tır.
