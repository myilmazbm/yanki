# Yankı gerçek zamanlı protokolü (v1)

Tek gerçek kaynak: `api/proto/yanki/v1/frames.proto`. Bu belge proto'da ifade edilemeyen
davranış kurallarını tanımlar. Sunucu (`Yanki.Realtime`) ve istemci (`@yanki/core`) bu kurallara
uyar; `api/fixtures/ws/*.json` (v1, oturum katmanı) ve `api/fixtures/chat/*.json` (v2, M2, M3 ve M4 akışları) altın akışları her iki
tarafın testlerinde çalıştırılır. HTTP uçlarının gövde biçimleri de (M2, M3, M4, M5) burada normatiftir; OpenAPI belgesi onları izler.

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
- İstemci yalnız iyi biçimli UTF-16 metin gönderir: eşsiz vekil (yarım emoji) taşıyan çerçeve ayrıştırılamaz ve bağlantıyı
  1003 ile kalıcı kapatır; istemci gövdeyi göndermeden, yerelde saklamadan **önce** iyi biçimli yapar (her eşsiz vekil U+FFFD olur).
- İstemci tarafında bilinmeyen ya da boş gövdeli sunucu çerçevesi sessizce yok sayılır (**M3 değişikliği**, "Duyuru ve sürüm
  uyumu (T8)").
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
Ağ işareti değiştiğinde istemci açık bağlantıyı beklemeden yoklar: bir `Ping` daha gönderir ve `Pong`'u 3 sn içinde gelmezse bağlantıyı ölü sayar.

## Kapatma kodları ve `Reconnect.reason`

Sunucunun kullandığı WebSocket kapatma kodları ve istemcinin zorunlu davranışı:

| Kod | Sunucu ne zaman gönderir | İstemci |
|---|---|---|
| 1000 | İstemcinin `Bye`'ına veya istemcinin başlattığı kapatmaya yanıt | `closed`; yeniden bağlanmaz |
| 1001 | Drain (`Reconnect{reason:"draining"}` sonrası), düşürme (`Reconnect{reason:"too_many_connections"}` sonrası) veya bağlantıda beklenmeyen sunucu hatası (çerçevesiz) | `Reconnect` alındıysa `reason`'a göre (aşağıya bakın), yoksa backoff ile yeniden bağlan |
| 1002 | `PROTOCOL_VERSION_UNSUPPORTED` | kalıcı; `closed` |
| 1003 | Ayrıştırılamayan JSON (eşsiz vekil taşıyan metin dahil, "Kodlama"), binary çerçeve | kalıcı; `closed` (istemci hatası) |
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
- İstemci, platformun ağ işaretini biliyorsa: işaret ağ yok derken yalnız azami aralıkla dener ve geri çekilme sayacını ilerletmez; işaret ağın döndüğünü söylediğinde bekleyen denemeyi [0, 2 sn) içinde düzgün rastgele bir ana alır (denetimsiz kopuşun penceresi); bu deneme başarısız olursa geri çekilme kaldığı yerden sürer.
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
  `PresenceSubscribe`; M3'te ayrıca `EditMessage`, `AddReaction`, `RemoveReaction`. Bunlardan biri `rid`'siz gelirse yanıt
  `rid`'siz `Error{INVALID_FRAME}`'dir, bağlantı açık kalır.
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
   çıkış kuyruğu taşmasında atılmış olabilir; aşağıda "Sınırlar ve hız"). Bir oynatma sırasında `ResyncRequired{full: true}`
   alan istemci o bağlantıdaki oynatmayı bitmiş sayar ve `ReplayComplete`'i beklemez: gelmeyebilir, gelirse imleçleri
   uygulanmaz. Her yetkili okuma kapsadığı aralığı bildirir: HTTP sayfaları iki ucunu da
   (`rangeFrom`/`rangeTo`, `rangeFromRev`/`rangeToRev`), `ReplayComplete` yalnız üst ucunu; oynatmanın alt ucu istemcinin kendi
   Hello değeridir (`since[C]`, `sinceRev[C]`).
3. `/sync`'teki `visibleFromSeq` (görünürlük sınırı) altındaki `seq`'ler hiçbir zaman delik değildir: `H := max(H, visibleFromSeq − 1)`
   ve ardından `W := max(W, H)` (ör. çevrimdışıyken çıkarılıp geçmişsiz yeniden eklenen üye; `H > W` durumu oluşmaz).
4. Bir delik 1 sn içinde canlı yoldan ya da oynatmadan kapanmazsa istemci onu HTTP ile doldurur (seq için `afterSeq`, rev için
   `sinceRev` sayfası). Doldurulacak aralık 500'den büyükse istemci aralığı doldurmak yerine sınırı atlayabilir: son sayfayı okur,
   `H := rangeFrom − 1`, `W := rangeTo`; aradaki mesajlar tarihçe olur.
5. `/sync`'teki `lastSeq < W` ya da `lastRev < Wr` ise (sunucu durumu geriye gitmiş, ör. geri yüklenmiş veritabanı) istemci o
   konuşmanın yerel durumunu atar ve konuşmayı yeniden yükler.
6. **Tarihçe soyu (`lineage`).** Geri yüklenmiş bir veritabanı aynı `seq` ve `rev` değerlerini yeniden dağıtır; konuşma istemcinin
   tuttuğu yeri yeniden geçtiyse kural 5 bunu göremez. `/sync` yanıtının `lineage` değeri sunulan tarihçenin adıdır: aynı değer
   aynı tarihçe, başka değer "depo geri gitti ya da değişti" demektir. İstemci son değeri sohbet durumuyla birlikte saklar.
   Gelen değer saklanandan farklıysa istek çıkarken bildiği **her** konuşmanın yerel durumunu (mesajlar, su işaretleri, okuma
   imleci) sayaçlara bakmadan atar, satırları bu yanıttan ilk kez görülmüş gibi kurar, sonra yeni değeri saklar; atılan okuma
   imleçlerini `MarkRead` ile göndermez. Oturum, işlem kuyruğundaki gönderilmemiş mesajlar ve taslaklar kalır (artık
   listelenmeyen konuşmanınkiler dışında: "Outbox kuralları (T11)", istisna). İstek yoldayken
   gelen olaylar atılan durumla gitmiş olabileceği için ardından bir `/sync` daha ister. Saklanan değer yoksa (bu kuralı bilen ilk
   çalışma) yalnız saklar; yanıtta değer yoksa (eski sunucu ya da değeri henüz okuyamamış düğüm) hiçbir şey yapmaz ve sakladığını
   korur.

`Hello.since[C] = W` ve `Hello.sinceRev[C] = Wr` bu değerleri taşır.

**M3 ekleri**: M2 deposundan M3'e geçişte su işaretleri ilk yükleme gibi sıfırlanır ("İşlem kuyruğu (T14)", "Depolama sürümü
v2"); thread sayfası hiçbir su işaretini ilerletmez ("Thread (T1)").

### Abonelik ve teslim (T5)

- Mesaj olayları (`MessageAppended`, `MessageChanged`) kullanıcının üyesi olduğu **her** konuşma için o kullanıcının **her**
  bağlantısına gider; gönderenin gönderdiği bağlantı dahil. Bir üyeye yalnız görünürlüğü içindeki mesajların olayları gider
  (`seq ≥ visibleFromSeq`, K7).
- Bir olay bir kez kodlanır; çerçevede alıcıya özel alan yoktur. `ServerFrame.id` olayın kimliğidir: canlı yolda (yerel ya da
  mesh) aynı olayı alan herkes aynı `id`'yi görür. SQL'den okunarak üretilen çerçeveler (oynatma, boşluk doldurma, yakalama, tekrar
  gönderimin yeniden yayını) yeni bir `id` taşır; istemci bunları `(conversationId, seq)` ve `rev` ile tekilleştirir.
- Bir bağlantıda bir konuşmanın `MessageAppended` çerçeveleri **çoğunlukla** `seq` sırasıyla gelir (düğüm sıralayıcısı, T2) ama
  bu garanti değildir; istemci sıra dışılığa ve tekrara dayanıklıdır (su işareti kuralları; yeniden bağlanmadan sonra oynatma
  sınırının altındaki tekrar: "Kapı ve tampon", sınırın altında bir kez daha).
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

**M3 değişikliği**: M3 bu sıraya kök, herkese seslenme ve arşiv adımlarını ekler ve adım 6'yı yanıtlar için değiştirir (yanıt
gönderenin okuma imlecini ilerletmez; kök gönderimi imleçle birlikte mention sayacını da sıfırlar): "Gönderim (M3)". **M4
değişikliği**: ekli gönderimde boş gövde, ekler adımı ve kilit sırası: "Gönderim (M4)".

Kurallar:

- Gönderenin bağlantısında `Ack` ile o mesajın `MessageAppended`'ı arasında sıra garantisi **yoktur**. İstemci kendi mesajını
  `Ack`'ten uygular (gövdeyi kendisi bilir; `id`, `seq`, `createdAt` ack'tedir) ve olayı `(conversationId, seq)` ile tekilleştirir.
- Gönderenin okuma imlecinin ilerlemesi için ayrı bir `ReadUpdated` gönderilmez. Gönderenin diğer cihazları kuralı kendileri
  uygular: `senderId` kendileri olan bir `MessageAppended` gelince `lastReadSeq := max(lastReadSeq, seq)`. (**M3 değişikliği**:
  yalnız `parentId` taşımayan mesajda; "Thread (T1)", Okundu. **M5 değişikliği**: `kind`'ı `MESSAGE_KIND_CALL` olan mesajda değil;
  arama kartını sunucu yazar ve kimsenin imlecini ilerletmez, "Arama kartı ve konuşmada süren arama (T10, T11)".)
- `CONFLICT`, `LIMIT_EXCEEDED`, `INVALID_FRAME`, `NOT_FOUND`, `FORBIDDEN` kalıcıdır: aynı istek aynı yanıtı alır. `RATE_LIMITED`,
  `UNAVAILABLE`, `INTERNAL`, zaman aşımı ve bağlantı kopması geçicidir: istemci aynı `clientMsgId` ile yeniden dener
  ("Outbox kuralları").

## Silme (`DeleteMessage`)

K5: gönderen kendi mesajını siler; M2'de uygulanır. (`Yanki:Chat:AllowDeleteOwnMessage = false` ile kapatılmış bir sunucu her
`DeleteMessage`'a kalıcı `Error{FORBIDDEN, rid}` döner; `message`: "Deleting messages is not enabled."; istemci yeniden denemez.)
**M3 değişikliği**: moderatör silmesi, ayarın yalnız moderatör olmayana uygulanması ve arşiv adımı: "Silme (M3)".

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
  sayfası, `DeleteMessage`'ın `Ack{id, rev}`'i; M3'te ayrıca thread sayfası) yalnız taşıdığı `rev` saklanan `rev`'den küçük değilse
  uygular (M3: `EditMessage`, `AddReaction`, `RemoveReaction` ack'leri durum kaynağı değildir; `thread` özeti bu kuralın dışında
  ayrı birleşir: "Mesaj nesnesinin M3 alanları"); küçükse durum
  yok sayılır (`seq` su işareti yine işlenir). Böylece eski bir anlık görüntüden okunmuş bir sayfa, yeniden yayın ya da yakalama
  çerçevesi daha yeni bir değişikliği (ör. silmeyi) geri alamaz; tekrar ve sıra bozulması zararsızdır.
- **M3 değişikliği** (ack'ten kurulan durum): `DeleteMessage`'ın `Ack{id, rev}`'inden kurulan durum yalnız saklanan `rev`
  `Ack.rev`'den **kesin küçükse** uygulanır (M2: küçük değilse). Aynı `rev`'i taşıyan gerçek bir durum kaynağı (olay ya da sayfa),
  ack'ten önce ya da sonra gelsin, kazanır: önce geldiyse ack'in durumu uygulanmaz, sonra geldiyse eşit `rev`'le uygulanır.
  Gerekçe: M3'te ack'ten kurulan durum `deletedByModerator`'ı ve `deletedAt`'i tahmin eder ("Silme (M3)"); eşzamanlı iki silmede
  ack, başkasının yaptığı silmenin `rev`'ini taşıyabilir.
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

Çıkış kuyruğunun tümü oynatma sırasında taşarsa ("Sınırlar ve hız (T7)", çıkış kuyruğu taşması) `ResyncRequired{full: true}`
gelir ve oynatma o bağlantıda biter: başka oynatma çerçevesi gelmez; `ReplayComplete` ya yalnız taşmadan önce biten konuşmaların
imleçleriyle gelir ya da (kuyruğa taşmadan önce konmuşsa) hiç gelmez. İstemci `ResyncRequired{full}`'u aldığı anda oynatmayı
bitmiş sayar, `ReplayComplete`'i beklemez; gelirse imleçlerini uygulamaz.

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

**Sınırın altında bir kez daha.** Kapı açıldıktan sonra, konuşmanın oynatma sınırının (`throughSeq`, `throughRev`) altındaki ya
da ona eşit bir canlı olay bir kez daha gelebilir. Açık kapı canlı olaylara sınıra bakmadan geçirir; sınır okunmadan önce yazılmış
bir mesajın olayı iki yoldan kapıya oynatmadan sonra da ulaşabilir: düğümde yayını henüz bitmemiş canlı olay (konuşmanın
sıralayıcısında ya da mesh'te yolda bekleyen `MessageAppended` ya da `MessageChanged`) ve sıralayıcının SQL'den okuduğu satır
(boşluk doldurma `GAP_FILL`, bağlantı kopmasından sonraki yakalama `CATCH_UP`; T2). Böyle bir olay oynatmadaydı ya da istemcide
zaten vardı; istemci onu imlecinin altındaki her olay gibi işler: `seq` su işareti onu kapsar, mesaj `id` ile aynı kalır, durumu
`rev` kuralıyla aynıdır ya da yok sayılır ("İstemcinin imleçleri", "Olayları uygulama"). C'nin kapısı bağlantının
`ReplayComplete`'inden önce açılır (başka konuşmaların oynatması sürebilir), bu yüzden tekrar `ReplayComplete`'ten önce de
gelebilir. Sınırın üstündeki bir olay bu yoldan iki kez teslim edilmez: kapı kapalıyken gelen tampondan bir kez çıkar, açıldıktan
sonra gelen bir kez geçer. Protokol bu tekrarın gelebileceği süreyi sınırlamaz. C'yi adlandıran (ya da `full` taşıyan) bir
`ResyncRequired`'la açılan kapının sınırı yoktur ve o konuşma için bu kural işlemez: canlı olayları istemcinin HTTP okumasıyla
örtüşebilir, istemci tekrara dayanıklıdır ("Abonelik ve teslim").

**Akış denetimi.** Oynatma sayfa sayfa okur ve çıkış kuyruğunun en çok yarısını doldurur, kuyruk boşaldıkça devam eder;
kuyruğu kendi çerçeveleriyle "kuyruk dolunca hepsini at" yoluna (`ResyncRequired{full}`) sürüklemez (aynı anda canlı çerçeveler
ya da yanıtlar doldurursa tüm kuyruk yine taşabilir, yukarıda). Düğüm başına eşzamanlı yakalama okuması sınırlıdır
(**yakalama kabulü**; `Yanki:Realtime:CatchUpMaxConcurrentReads`, varsayılan 16): oynatmanın SQL okumaları, `GET /api/v1/sync` ve
`GET /api/v1/conversations/{id}/changes` aynı sınırdan geçer. Bir yer yalnız bir okuma süresince tutulur ve oynatma çıkış
kuyruğunun boşalmasını beklerken bırakılır, okumayan bir istemci başkalarının resume'unu bekletmez. Bekleyenler geliş sırasıyla
alınır; başlamış bir oynatmanın sonraki okumaları ilk okumasını bekleyenlerin ve HTTP okumalarının önüne geçer (kapıları
kapalıdır, canlı olayları birikir). Sınırda bekleyen bağlantı yalnız gecikir; bekleme `ResyncRequired`'a çevrilmez. HTTP okuması,
kabulün sırası doluysa ya da aynı kullanıcının düğümde 16 HTTP yakalama okuması zaten bekliyor ya da çalışıyorsa `429` +
`Retry-After` alır.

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
ötesi kırpılır; **M3**: imleç konuşmanın son `seq`'ine ulaştıysa `mentionCount` sıfırlanır; sıfırlama imlecin üstündeki bir
mention'ı asla silmez, "Mention ve sayaçlar (T4)"). Yanıt `Ack{rid}`. Arşivlenmiş
konuşmada da kabul edilir. Değer gerçekten arttıysa kullanıcının **her** bağlantısına (isteği gönderen dahil)
`ReadUpdated{conversationId, lastReadSeq}` gider; artmadıysa olay yoktur. İsteği gönderen bağlantıda `Ack` ile
`ReadUpdated` arasında sıra garantisi yoktur. Okunmamış sayısı `lastSeq − lastReadSeq`'tir.
İstemci aynı konuşma için en çok saniyede bir `MarkRead` gönderir. `/sync` isteği yola çıktığında yerel okuma
imleci satırın `lastReadSeq`'inin önündeyse istemci okumasını (yerel imleci) `MarkRead` ile yeniden gönderir.
Her `MarkRead` bağlantının ilk başarılı `/sync`'ini (`Welcome`'dan sonra yola çıkanı) bekler: bağlantı yokken istenmiş ya da
yanıtsız kalmış bir okuma da, `Welcome` ile o `/sync` arasında istenen de ondan sonra gider (ekranda okuma hemen görünür).
`/sync` başka bir `lineage` getirirse o `seq` artık kullanıcının görmediği bir mesajındır ve gönderilmez (kural 6).
Başka üyelere okundu bilgisi (görüldü) M2'de yoktur.

## Üyelik ipuçları (`MembershipChanged`)

Konuşma oluşturma, üye ekleme ve çıkarma (ayrılma dahil) commit'ten sonra
`MembershipChanged{conversationId, membersRev, addedUserIds, removedUserIds}` üretir: değişiklikten sonraki her üyeye ve çıkarılan
her kullanıcıya. Oluşturma `membersRev = 1` ve bütün ilk üyeler `addedUserIds`'tedir. Hiçbir şey değişmediyse (eklenen zaten üye,
çıkarılan zaten değil) olay ve `membersRev` artışı yoktur.

İstemci: kendisi `added` ya da `removed` içindeyse veya konuşmayı tanımıyorsa `/sync` çağırır (birleştirilmiş, `[0, 2 sn]`
jitter'lı); kendisi çıkarıldıysa konuşmayı listesinden kaldırır (sunucu ona o konuşma için artık hiçbir şey vermez). Diğer
durumlarda yalnız üye listesini eskimiş sayar.

**M3 değişikliği**: kanalda bir üyenin rolü değişince (kanal yöneticisi rolü, "HTTP API (M3)") de `membersRev` 1 artar ve
`addedUserIds`/`removedUserIds` boş bir `MembershipChanged` her üyeye gider. Çerçeve kimin rolünün değiştiğini söylemez; tek
başına kimseden `/sync` istemez, alan istemci yalnız üye listesini eskimiş sayar. Rolü değişen üye, ve yalnız o, kendi
bağlantılarında ayrıca `ConversationUpdated` alır ("İpuçları (M3)"; iki çerçevenin sırası belirsizdir) ve yeni `role`'ünü onun
istediği `/sync`'te okur.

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

M3'ün statik sınırları ve bütçeleri: "Sınırlar ve hız (M3)".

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
Kuyruğun tümü boşaltılınca kuyruktaki **her** çerçeve atılır, yanıtlar (`Ack`, `Error`, `Pong`) dahil; atılan yanıt o bağlantıda
bir daha gönderilmez. O istek istemcinin yanıt zaman aşımıyla biter ve olağan yineleme kuralı işler ("İstek/yanıt korelasyonu";
gönderim `clientMsgId` ile güvenle yinelenir). Oynatma sırasındaki tüm kuyruk taşması: "Resume (M2)".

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
| `ATTACHMENT_REJECTED` (M4) | — | — | ekli gönderimde ek gönderenin değil, bu konuşmanın değil, tamamlanmamış, başka mesaja bağlı, zararlı ya da süresi geçmiş | kalıcı; nedeni `GET /api/v1/uploads/{id}` |

M3'ün eklediği durumlar (yeni kod yok): "Hata eşlemesi (M3)". M4'ün kodları ve HTTP'deki dosya kodları: "Dosya hata kodları (M4)";
M4'te `CONFLICT`/`409` ayrıca kanal adı çakışmasıdır ("Kanal adı tekilliği (T16)").

HTTP hata gövdeleri M1'deki gibi RFC 9457'dir (`application/problem+json`): `{"title":…,"status":…,"code":…}`, 429'da ayrıca
`"retryAfterMs"` ve `Retry-After` başlığı (saniye, yukarı yuvarlanmış). Aynı `code` için gövde bayt bayt aynıdır. `Error.message`
ve `title` İngilizcedir, tanı içindir, kullanıcı verisi ve kimlik taşımaz; istemci `code`'u çevirir. Konuşma uçlarında
çatının kendi ürettiği hatalar da bu biçimdedir: `405` (yolun sunmadığı yöntem) ve `415` (desteklenmeyen içerik türü)
`code: bad_request`, `413` (gövde boyut sınırı) `code: limit_exceeded` taşır; hepsi kalıcıdır.

## Üye olmayana yanıt (T4)

Var olan ama çağıranın üyesi olmadığı bir konuşmaya yapılan her istek, **var olmayan** bir konuşmaya yapılanla aynı yanıtı alır:
WS'te aynı `Error{NOT_FOUND}` (aynı `message`), HTTP'de aynı `404` gövdesi, `since`/`sinceRev`'de aynı sessiz atlama. Bu, gönderim,
silme, okundu, odak, geçmiş, değişiklikler, üye listesi, üye ekleme ve çıkarma için geçerlidir. Üyelik denetimi ve okuma aynı
SQL ifadesindedir; denetim ile okuma arasında pencere yoktur. Çıkarılmış üye de "üye değil"dir (K7 (d)). M3'te de bu kural
konuşma uçlarının ve WS isteklerinin hepsinde, üye listesi dahil, konuşmanın türüne bakmadan geçerlidir (P13 (d)). M3'ün **kanal**
uçları (`/api/v1/channels/…`) ayrıca takım sahibini tanır: kanalı listede gördüğü için kanal nesnesine yazabilir, üyelik
yazmaları ise ona `403` verir ("Takımlar ve kanallar").

## Görünürlük (K7)

K7: gruba eklenen üye, ekleyen geçmişi dahil etmedikçe eklendiği andan sonrasını görür; kanallarda tüm geçmiş; çıkarılan üye
hiçbir şey okuyamaz.

- Her üyelik bir görünürlük sınırı taşır: `visibleFromSeq`. Eklemede `includeHistory = false` (varsayılan) ise
  `visibleFromSeq = lastSeq + 1`, `true` ise ekleyenin kendi `visibleFromSeq`'idir (bütün geçmişi görende 1): kimse, eklediği
  üyeye kendi okuyabildiğinden fazlasını veremez, sunucu ayarı geçmişi hep dahil etse de. Oluşturmadaki ilk üyeler ve kanal
  üyeleri 1. Eklenen üyenin `lastReadSeq`'i eklendiği andaki `lastSeq` ile başlar (iki durumda da; geçmişi dahil edilen üye o
  geçmişi okunmamış görmez).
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
  "serverTime": "2026-11-28T09:00:01Z",
  "lineage": "5f0c2f6d8a3b4e0f9d1c7a6b5e4d3c2b"
}
```

`title` yalnız grup/kanalda (yoksa alan yok), `dmPeerId` yalnız DM'de (karşı taraf), `lastMessageAt` mesaj yoksa yok. Okunmamış
= `lastSeq − lastReadSeq`. Sorgu `messages`'a dokunmaz. M3'ün eklediği alanlar (`teamId`, `visibility`, `general`, `topic`,
`archived`, `mentionCount`, `lastEveryoneSeq`, `muted`, `notifyLevel`) ve istemcinin okunmamış sayısı: "HTTP API (M3)", "Thread (T1)".
Yakalama kabulünden geçer ("Akış denetimi"): `429` + `Retry-After`, gövdede `retryAfterMs`; istemci en erken o süre sonra
yeniden çağırır.

`lineage` sunulan tarihçenin adıdır ("İstemcinin imleçleri", kural 6): en çok 64 karakterlik opak bir dizge; istemci yalnız
eşitliğine bakar. Bütün düğümlerde aynıdır; yeniden başlatma, yedek alma ve düğüm eklenmesi onu değiştirmez, veritabanının geri
yüklenmesi değiştirir. Düğüm değeri bellekten verir (istek başına sorgu yoktur) ve en çok 30 sn'de bir yeniler: değerin çalışan
düğümlerin altında değişmesinden sonraki 30 sn içinde iki düğüm iki değer verebilir, istemci o sürede birden çok kez baştan
yükleyebilir. Düğüm değeri okuyamadıysa alan yoktur.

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
yalnız son `rev`'iyle bir kez görünür. Yakalama kabulünden geçer ("Akış denetimi"): `429` + `Retry-After`, gövdede
`retryAfterMs`; istemci en erken o süre sonra yeniden çağırır.

### `GET /api/v1/conversations/{id}/members`

`{"membersRev": "4", "members": [{"userId": "…", "role": "owner"}, …]}`, üye listesi ve sürümü tek ifadeden.
M3: kanalda `role` saklanan kanal rolüdür (takım sahibi için de, "Takımlar ve kanallar"); üye olmayan herkes, takım sahibi
dahil, M2'deki gibi `404` alır (P13 (d)).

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
("Üye olmayana yanıt"). Anahtar alanı oluşturan başına tektir ve gruplar, takımlar ve kanallar arasında ortaktır (M3): aynı
oluşturanın bir takım ya da kanal için kullandığı `requestId` burada `404 not_found` alır (P20 (au), (bu)). Aynı anahtarla
eşzamanlı iki istek tek grup oluşturur; ikisi de aynı grubu alır.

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
- **İstisna: artık listelenmeyen konuşma.** Art arda iki `/sync` yanıtının (ikincisinin isteği birincisi uygulandıktan sonra
  çıkmıştır) listelemediği konuşmanın kayıtları, bekleyen de "gönderilemedi" olan da, onlara bağlı işlemlerle birlikte kuyruktan
  düşer: kullanıcı üye değildir, sunucu onları kalıcı olarak reddeder. Tek yanıt ya da `MembershipChanged` yetmez (kişi o arada
  geri eklenmiş olabilir); böyle kaydı olan istemci ikinci `/sync`'i kendisi ister. Geri yüklemeden sonra da geçerlidir: geri
  yüklenen sunucuda olmayan konuşma onları alamaz.
- M3'te outbox sıralı işlem kuyruğuna genişler: "İşlem kuyruğu (T14)".

## Mesh (M2)

Düğümler arası sözleşme `api/proto/yanki/cluster/v1/mesh.proto`'dadır; istemciler onu görmez. Kurallar (T9, T3 i):

- Mesh'e M2'de yalnız `api` rolündeki düğümler katılır. Çift başına tek akış; her olay her peer'e yayınlanır, alıcı süzer.
  (M3: yayın akışına yine yalnız `api` düğümleri katılır; arama hizmeti, özellik düzeyi ve yeni olay türleri: "Mesh (M3)".)
- Yük, istemciye gidecek **kodlanmış `ServerFrame`** ile bir yönlendirme başlığıdır (`kind`, `conversationId`, `seq`/`rev`,
  `membersRev`, `ephemeral`, `userIds`, `senderUserId`). Alıcı düğüm çerçeveyi yeniden kodlamaz. `MESSAGE_CHANGED` de değişen
  mesajın `seq`'ini taşır; alan düğüm görünürlük sınırını (K7) peer'den gelen değişikliğe yereldekiyle aynı biçimde uygular.
- `link_seq`: kalıcı her `Publish` ve `NodePresence` için, (gönderen enkarnasyonu, alıcı peer) başına 1'den başlayıp birer artar
  ve aynı enkarnasyonun yeniden kurulan bağlantılarında sürer; efemer çerçeveler numara tüketmez. Numara yalnız bağlantı **açıkken**
  kuyruğa konan çerçeveye verilir: bağlantı kapalıyken o peer için hiçbir şey kuyruğa konmaz ve numaralanmaz, bağlantı düşünce
  kuyruğunda kalan çerçeveler atılır (yeniden kurulmada tekrar gönderilmez). Boşluk, kontrolsüz kopma, yeniden kurulma ve
  "`cluster_nodes`'ta canlı ama erişilemeyen peer" sunucu tarafı yakalamayı (T3 i) tetikler. `NodeBye`'dan sonra temiz
  biten bağlantı tetiklemez (`NodeBye`'dan sonra sıfırlanan bağlantı kontrolsüz kopmadır). Bağlantının nasıl bittiğine okuyan
  taraf karar verir: ayrılan peer çağrıyı bitirdiği an yoldaki bir yazım başarısız olabilir; bu tek başına sıfırlama sayılmaz,
  okuyan taraf kısa bir süre içinde temiz sonu okursa son kontrollüdür. Ayrılan düğüm, sonu okunabilsin diye ayrıldıktan sonra
  dinleyicisini yarım saniye açık tutar; dinleyici kapanmadan okunmamış son okunamaz ve kopma kontrolsüz sayılır. Kontrolsüz kopmadan sonra yeniden kurulma, `NodeHello.lastLinkSeq` ne olursa olsun **her zaman** yakalamayı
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
- **Presence (`NodePresence`).** Gönderen düğümde en az bir canlı, kimliği doğrulanmış bağlantısı olan kişiler; her `NodeHello`
  değişiminden sonra tam liste (anlık görüntü, alıcının o enkarnasyon için tuttuğu her şeyin yerini alır), sonra geçişler delta
  olarak (`link_seq` alır; kaybolan delta boşluktur ve sonraki anlık görüntü onarır). Alıcı listeleri gönderen enkarnasyon
  başına tutar; enkarnasyon gidince (`NodeBye`, yeni enkarnasyon, `cluster_nodes`'tan düşme) siler. Hiç anlık görüntüsü
  tutulmayan enkarnasyonun deltası atılır (her bağlantının durum bilgisi anlık görüntüyle başlar; ondan önce kuyruğa giren delta
  taşıdığı listeden eskidir). **M5 (`docs/m5-plan.md` P22):** çerçeve **oturumları** da taşır (`connected_session_ids`,
  `disconnected_session_ids`; kimliğin ağ sırasındaki 16 baytı, başka uzunluk bağlantıyı bitiren protokol hatasıdır): anlık
  görüntüde gönderende bağlı her oturum, sonra bir oturumun o düğümdeki ilk bağlantısı ve son kopuşu; bir bağlantı kişinin de
  geçişiyse ikisi aynı çerçevededir (olay başına bir çerçeve). Alıcı oturumları kişilerle aynı biçimde tutar; push kuralı "bu
  oturum herhangi bir düğüme bağlı mı" diye ona sorar ("Push kuralı (T15 a)", madde 2). Oturum alanlarını yazmayan eski sürüm
  düğümün oturumları "bağlı değil" sayılır (yalnız sürüm yükseltme sırasında). Kimin kimin durumunu görebileceği ve istemciye
  giden çerçeveler değişmez; oturumlar istemciye gitmez.

## M3: kavramlar

Bu bölümden "Mesh (M3)" bölümünün sonuna kadarki kurallar M3'ün mesajlaşma tamamlamasıdır (`docs/m3-plan.md` T1–T10, T12, T14;
sahibin kararları K4–K6, K8, K9, K11, K12 `(Kn)` ile anılır). Çerçeveler ve alanlar `frames.proto`'ya ve `mesh.proto`'ya eklemeli
olarak girdi; `protoVersion` 1, `mesh_version` 1 kalır. Ortak ilke: M2'nin çekirdeğine (konuşma başına tek `seq` akışı, `rev`
kuralı, iki bitişik su işareti, resume) üçüncü bir akış ya da imleç eklenmez. Thread, düzenleme ve reaksiyon var olan iki olayla
(`MessageAppended`, `MessageChanged`) taşınır; M3'ün yeni sunucu çerçeveleri yalnız ipuçlarıdır ("İpuçları (M3)"). M3'ün bir M2
kuralını değiştirdiği her yerde M2 kuralının yanında "**M3 değişikliği**" notu eski ve yeni hâli adlandırır.

### Mesaj nesnesinin M3 alanları

| Alan | Anlamı | `rev` durumunun parçası mı? | Silinmiş mesajda |
|---|---|---|---|
| `parentId` | Yanıtsa thread kökünün kimliği; kökte yok. Hiç değişmez. | — (değişmez) | kalır |
| `kind` | `MessageKind`; yoksa metin mesajı. M3 yalnız metin üretir. | — (değişmez) | kalır |
| `editedAt` | Son düzenlemenin zamanı ("düzenlendi", K5) | evet | yok |
| `mentions` | `{userIds, everyone}`: gönderenin yazdığı liste, süzülmeden (T4) | evet | yok |
| `reactions` | Sınırlı reaksiyon özeti (T3); boş dizi = tepki yok | evet | yok (boş) |
| `thread` | Kökün thread özeti (T1) | **hayır**, ayrı birleşir | kalır |
| `deletedByModerator` | Mesajı göndereninden başkası sildi (K5) | evet | var olabilir |
| `attachments` (M4) | Dosya mesajının ekleri ("Dosya mesajı (T10)") | evet | yok |

- **`rev` durumu** `thread` dışındaki bütün alanlardır: M2'nin `rev` kuralı ("Olayları uygulama") bu durumu bir bütün olarak
  uygular ya da yok sayar. `thread` hangi kaynaktan gelirse gelsin, `rev` kuralı çerçevenin durumunu yok saysa bile, "Thread
  (T1)"deki birleştirme kuralıyla ayrıca işlenir.
- Silme `body`, `metadata`, `mentions`, `reactions` ve `editedAt`'i (M4: `attachments`'ı da) boşaltır; `parentId`, `kind`,
  `thread`, `createdAt`, `deletedAt` ve `deletedByModerator` kalır.
- İstemci tanımadığı bir `kind` değerini taşıyan mesajı "desteklenmeyen mesaj" yer tutucusuyla gösterir; mesaj `seq`'ini ve su
  işareti kurallarındaki yerini korur.
- `rev`'i değiştiren işlemler M3'te: silme (M2), moderatör silmesi, düzenleme, reaksiyon ekleme ve kaldırma (M4: ayrıca bağlı
  bir ekin tarama sonucu ve önizlemesi, "Gönderim (M4)"). Her biri konuşmanın
  `rev` sayacından tam bir değer alır ve bir `MessageChanged` üretir; değişiklik yapmayan tekrar `rev` almaz, olay üretmez.
- **Ack'in anlamı.** `DeleteMessage`'ın `Ack{id, rev}`'i M2'deki gibi `rev` kuralının kaynağıdır (silinmiş durum ack'ten
  kurulabilir), M3'te yalnız saklanan `rev` ack'tekinden kesin küçükken ("Olayları uygulama", "Silme (M3)"). `EditMessage`,
  `AddReaction` ve `RemoveReaction`'ın `Ack{id, rev}`'i **değildir** (T2): mesajın sunucudaki hâli ack'ten kurulamaz (öteki
  reaksiyonlar, eşzamanlı düzenleme). İstemci kendi değişikliğini bekleyen bir katman olarak gösterir;
  mesajın saklanan durumunu ve `Wr`'yi ancak `rev`'i en az ack'teki `rev` olan bir `MessageChanged`, değişiklik sayfası ya da
  başka bir durum kaynağı gelince ilerletir; o an katman kalkar ("İşlem kuyruğu (T14)"). Ack'teki `rev`, değişiklik yapmayan
  tekrarda mesajın o anki `rev`'idir (hiç değişmemiş mesajda 0, JSON'da yok).

### Duyuru ve sürüm uyumu (T8)

- **Özellik düzeyi** (`docs/m3-plan.md` P1). Sürümü tek bir sayı anlatır: **özellik düzeyi**; M3 = 3. Düğüm onu istemciye
  `Welcome.featureLevel`'da, eşlerine mesh el sıkışmasında (`NodeHello.feature_level`, "Mesh (M3)") duyurur. M2 düğümünde ikisi
  de yoktur (0). Düzeyi 3 olan düğüm `Welcome.limits`'in M3 alanlarının hepsini doldurur
  (`lossAuditEnabled` hariç; "Sınırlar ve hız (M3)").
- **Karışık sürüm yoktur** (v1 yayımlanana kadar). Bir kümenin bütün düğümleri aynı yapıyı koşar; M3 göçü düğümler durmuşken
  uygulanır (M2'den M3'e kademeli yükseltme yoktur). M3 düğümü düzeyi 3'ün altındaki eşi reddeder; M2 ve M3 düğümleri aynı mesh'te
  sessizce birlikte çalışamaz. **İlke** (v1'den sonraki her düzey için): bir küme N düzeyini ancak yaşayan bütün düğümleri N'yi
  destekliyorsa açar, yani N'yi duyurur ve N'nin yazmalarını kabul eder. Bunun düzeneği ve tatbikatı M7'nin kademeli yükseltme
  işidir; bu belge onu tanımlamaz.
- **Eksik alan varsayılandır.** İlke gereği, bir sunucunun duyurduğu düzeyin üstündeki veri o kümede yoktur. Bu yüzden istemci,
  düzeyi kendisininkinden düşük bir sunucunun yanıtlarındaki ve olaylarındaki eksik M3 alanlarını varsayılan değerleri olarak okur
  (yanıt değil, tepki yok, mention yok, düzenlenmemiş; `/sync`'te "HTTP API (M3)" tablosunun "Yoksa" sütunu; `thread` her
  düzeyde aynı kuraldır: taşınmayan özet tabanı değiştirmez). Kaynağı işaretlemez, bu yüzden konuşmayı yeniden yüklemez.
- **M3 istekleri** şunlardır: `EditMessage`, `AddReaction`, `RemoveReaction` ve `parentId` taşıyan ya da `mentions`'ı boş olmayan
  (`userIds` dolu ya da `everyone: true`) `SendMessage`. İstemci bunları yalnız `Welcome`'ı `featureLevel ≥ 3` taşıyan bir
  bağlantıda gönderir. Bağlantının `Welcome`'ı daha düşük bir düzey duyurduysa bu işlemler işlem kuyruğunda **geçici olarak**
  bekler (kalıcı hataya düşmez, kullanıcıya hata gösterilmez); her yeni `Welcome`'da yeniden değerlendirilir. Gerekçe: M2 düğümü
  bilinmeyen çerçeve gövdesine `Error{INVALID_FRAME}` döner ("Kodlama"), `SendMessage`'ın bilinmeyen `parentId`/`mentions`
  alanlarını ise sessizce yok sayıp mesajı kök ve mention'sız yazardı.
- **M3 HTTP uçları** (M3'ün eklediği uçlar: "HTTP API (M3)" tablosu, thread sayfası, reaksiyon ayrıntısı, kullanıcı dizini, arama,
  kayıp denetimi): istemci onları yalnız aldığı **en son** `Welcome` `featureLevel ≥ 3` taşıdıysa çağırır; o ana kadar bu uçlara
  dayanan görünümler boş ya da kapalıdır. "En son `Welcome`", bu kullanıcının bu cihazda aldığı sonuncudur: istemci düzeyini
  sayfa yüklemeleri arasında saklar ve bir sonraki `Welcome`'a kadar onu kullanır; saklanan yoksa düzey bilinmiyor sayılır ve
  uçlar çağrılmaz. Kuyruktaki işlemler için kural 6 değişmez: onlar yalnız kendi `Welcome`'ı 3 duyurmuş bir bağlantıda gider.
  M2 uçları (`/sync`, geçmiş, değişiklikler, üyeler, oluşturma) her düzeyde çağrılır.
- **Bilinmeyen sunucu çerçevesi** (istemci; **M3 değişikliği**: M2 istemcisi bir hata olayı üretiyordu): gövdesi boş ya da istemcinin
  tanımadığı bir `oneof` alanı olan `ServerFrame` sessizce yok sayılır: durum, su işareti ve bağlantı durumu değişmez, hata olayı
  üretilmez. Bilinmeyen alanlar M2'deki gibi yok sayılır. Bilinmeyen bir enum değeri: `DeliveryPath`'te önemsizdir (davranış ona
  bağlanmaz), `MessageKind`'da yukarıdaki yer tutucudur, `ErrorCode`'da aşağıdaki kuraldır.
- **Bilinmeyen `ErrorCode`** (P1). Sunucu, N düzeyinde tanımlı bir isteğe N'den sonra tanımlanmış bir hata koduyla yanıt vermez
  (M3'ün istekleri yalnız "Hata eşlemesi" tablosundaki kodları alır). İstemci yine de `rid`'li bir `Error`'daki tanımadığı kodu
  **o istek için kalıcı** hata sayar: işlem öteki kalıcı hatalar gibi bir daha gönderilmez ve kullanıcıya gösterilir ("İşlem
  kuyruğu (T14)" kural 5). Geçici
  saymak, gönderimler konuşma başına sıralı olduğu için o konuşmanın bütün sırasını durdurabilirdi. `rid`'siz bir `Error`'daki
  tanınmayan kod hiçbir isteği düşürmez; bağlantının ne yapacağını M2'deki gibi kapatma kodu belirler ("Kapatma kodları").
- **M3 sunucusu, M2 istemcisi.** Sunucu bir olayı bir kez kodlar ve alıcının sürümüne göre seçim yapmaz: M2 istemcisi yanıtları
  sıradan mesaj, düzenlemeyi gövde değişikliği olarak görür, reaksiyonları ve mention listesini görmez; M3 ipuçları onun için
  bilinmeyen çerçevedir. Bu kabul edilen bir geçiş durumudur.

### Thread (T1)

Tek düzeydir: yanıtın yanıtı yoktur. Yanıt sıradan bir mesajdır: konuşmanın `seq`'ini alır, `parentId` taşır; `MessageAppended`,
resume, geçmiş, değişiklikler ve boşluk doldurma onu her mesaj gibi taşır. Ana zaman çizelgesi (geçmiş sayfaları) yanıtları da
içerir; istemci onları kökün altında gösterir.

**Gönderim.** `SendMessage.parentId` doluysa sunucu kökü "Gönderim (M3)"ün adım 6'sında doğrular: kök bu konuşmanın bir mesajıdır,
kendisi yanıt değildir ve gönderenin görünürlüğü içindedir (`seq ≥ visibleFromSeq`); değilse `Error{NOT_FOUND, rid}`. Silinmiş
köke yanıt verilebilir. Yanıtın transaction'ı kökün özetini günceller (aşağıda) ve gönderenin okuma imlecini **ilerletmez**.

**Özet.** Kökün özeti `thread{replyCount, lastReplySeq, lastReplyAt}`'tir (`thread_meta`): yanıt sayısı (silinen yanıt sayılmaya
devam eder, silme özeti değiştirmez), en yüksek yanıt `seq`'i ve onun `createdAt`'i. Yanıt kökün `rev`'ini artırmaz; özet `rev`
kuralının parçası değildir. Sunucu kuralı:

- SQL'den okunan her kök mesaj nesnesi (geçmiş, değişiklik ve thread sayfası, oynatma, yakalama, boşluk doldurma, tekrar
  gönderimin yeniden yayını) `thread`'i taşır; yanıtı olmayan kökte `thread: {}` (sıfır yanıt, `lastReplySeq` 0). Yanıt nesneleri
  `thread` taşımaz.
- Canlı yoldaki yeni kökün `MessageAppended`'ı ve canlı `MessageChanged` `thread` taşıyabilir ya da taşımayabilir.

İstemci kuralı (kök R için):

1. İstemci R için bir **taban** özet `S` tutar. Gelen bir özet `S'` yalnız `S' .lastReplySeq > S.lastReplySeq` ise (ya da taban
   yoksa) tabanın yerine geçer; eşitse ikisi aynıdır. `thread` taşımayan bir çerçeve tabanı değiştirmez ve silmez. Bu kural `rev`
   kuralından bağımsızdır: `rev` kuralının yok saydığı eski bir durumun taşıdığı özet de bu kuralla birleşir.
2. İstemci R'yi `path`'siz (canlı yoldan) bir `MessageAppended` ile `rev = 0` olarak ya da kendi gönderiminin ack'inden ilk kez
   uyguladığında ve tabanı yoksa taban `{replyCount: 0, lastReplySeq: 0}` olur (yeni bir kökün o anda yanıtı yoktur; ondan önce
   gelmiş yanıtlar kural 3'le sayılır).
3. **Gösterilen özet** tabandan türetilir: `b = max(S.lastReplySeq, seq(R))`. `b ≥ H` ise (H, konuşmanın tarihçe sınırı)
   `replyCount = S.replyCount + |Y|`, `lastReplySeq = max(S.lastReplySeq, max seq(Y))`, `lastReplyAt` o `seq`'in zamanı; burada
   `Y`, istemcinin tuttuğu, `parentId = R` olan ve `b < seq ≤ W` olan yanıtlardır. Türetme sıra bozulmasına dayanıklıdır: `W`'nin
   üstünde (bir deliğin ötesinde) duran yanıt, delik kapanınca sayılır. `b < H` ise istemci aradaki yanıtları bildiğini iddia
   edemez: yalnız tabanı gösterir ve thread gösterildiğinde kökü ya da thread sayfasını yeniden okur.
4. Katılımcı sayısı v1'de yoktur.

**Okuma: thread sayfası.** `GET /api/v1/conversations/{id}/threads/{rootId}`. Sorgu `beforeSeq` **ya da** `afterSeq` (ikisi birden
400), `limit` (1–100, varsayılan 50). Yanıt:

```json
{"root": ChatMessage, "replies": [ChatMessage, …], "rangeFrom": "71", "rangeTo": "120", "hasMore": true, "myReactions": {…}}
```

- Sıra (`docs/m3-plan.md` P19 (c)): sorgu biçimi ve aralığı → `400 bad_request`; thread sayfasının bütçesi yoktur (M2'nin
  geçmiş ucu gibi); sonra üyelik, görünürlük ve okuma tek ifadede: konuşma yok ya da çağıran üye değil → `404 not_found` ("Üye olmayana yanıt"); `rootId` bu
  konuşmanın bir mesajı değil ya da kendisi bir yanıt (görünürlüğe bakılmaksızın) → `404 not_found`; kök çağıranın görünürlüğü
  dışında **ve** çağıranın görünürlüğünde o kökün hiç yanıtı yok (sayfanın değil, bütün thread'in) → `404 not_found` (K7:
  görünürlük sınırının altındaki bir kimlik, var olmayanla aynı yanıtı alır); değilse `200`. `400` üyelikten önce geldiği için
  hiçbir şey sızdırmaz: biçim yalnız isteğin kendisine bakar. Kök, üyelik, görünürlük ve yanıtlar
  tek ifadede okunur. Böylece kökü olmayan bir `200` yalnız en az bir görünür yanıt varken döner ve o yanıtın `parentId`'si kökün
  kimliğini zaten gösterir.
- `replies` yalnız `parentId = rootId` olan, çağıranın görünürlüğündeki yanıtlardır, `seq` artan. Aralık ve `hasMore` geçmiş
  sayfasının tablosuyla birebir aynıdır ("`GET …/messages`": `rangeTo`, `rangeFrom` ve `hasMore` sütunları, `V` ve `lastSeq`
  dahil); tek fark, "seçilen" ve "görünür mesaj var mı" ifadelerinin yalnız `parentId = rootId` olan görünür yanıtları
  saymasıdır. Aralık **yalnız bu kökün yanıtları için** yetkilidir: `rangeFrom ≤ seq ≤ rangeTo` olan her görünür yanıt
  `replies`'tadır.
- `root`, kök çağıranın görünürlüğündeyse vardır (`thread` dahil); değilse alan yoktur (kökü göremeyen üye yanıtı görebilir,
  T1) ve istemci kökün yerine yer tutucu gösterir.
- **Thread sayfası hiçbir su işaretini (`W`, `H`, `Wr`) ilerletmez** ve yetkili okuma sayılmaz. Taşıdığı mesaj durumları `rev`
  kuralıyla saklanır (elde olmayan mesaj için "Olayları uygulama"daki gibi); bu sayfayla gelmiş bir mesajın `seq`'i sonra
  `MessageAppended` ya da geçmiş sayfasıyla gelirse su işareti kuralları onu ilk kez görmüş gibi işler.
- `messages` üzerine yeni indeks gerekmez; okuma `(parent_id, seq)` indeksindendir.

**Görünürlük** her mesajın kendi `seq`'ine göredir: kökü göremeyen üye görünürlüğündeki yanıtları görür; geçmiş, değişiklik ve
thread sayfası, oynatma ve canlı teslim kökü ve yanıtı ayrı ayrı süzer.

**Okundu (M3 değişikliği, M2 "Gönderim" adım 6 ve ardından gelen kural).** Okuma imleci konuşma başına tek kalır.

- Kök mesaj gönderimi gönderenin imlecini M2'deki gibi `seq`'e ilerletir; **yanıt gönderimi ilerletmez** (thread'de yazan biri
  kanalın görmediği mesajlarını okunmuş yapmaz).
- Gönderenin öteki cihazları: `senderId` kendileri olan ve `parentId` taşımayan bir `MessageAppended` gelince `lastReadSeq :=
  max(lastReadSeq, seq)`; `parentId` taşıyan kendi yanıtları imleci değiştirmez. **M5**: `kind`'ı `MESSAGE_KIND_CALL` olan kendi
  mesajı (başlattığı aramanın kartı) da imleci değiştirmez.
- İstemci ana görünüm konuşmanın sonundayken ve odaktayken `MarkRead{seq: W}` gönderir (yanıtları da okunmuş sayar); thread
  paneli `MarkRead` göndermez.

**Okunmamış sayısı (istemci).** Sunucunun `lastSeq − lastReadSeq`'i yanıtları ve kullanıcının kendi yanıtlarını da sayan bir üst
sınırdır. İstemci gösterir: `L = max(/sync lastSeq, W)`; `unread = max(0, (L − lastReadSeq) − |X|)`, `X` istemcide kesintisiz
pencerede (`H < seq ≤ W`) tutulan, `lastReadSeq < seq ≤ L` olan ve `parentId` taşıyan **ya da** `senderId`'si kendisi olan mesajlardır.

### Gönderim (M3)

M2'nin "Gönderim" sırası M3'te şöyledir (ilk başarısız adımın yanıtı döner; M2 adımları değişmeden durur, M3 adımları
eklenmiştir):

1. **Çerçeve** (M2) + `parentId` varsa geçerli UUID; `mentions.userIds`'in her öğesi geçerli UUID ve liste yinelenen kimlik
   içermiyor (kanonik biçimde karşılaştırılır) → değilse `Error{INVALID_FRAME, rid}`.
2. **Boyut** (M2) + `mentions.userIds` `maxMentionsPerMessage`'ı aşıyorsa → `Error{LIMIT_EXCEEDED, rid}`.
3. **Hız** (M2).
4. **Tekrar** (M2): tekrarın `parentId` ve `mentions`'ı da yok sayılır, özgün kazanır.
5. **Üyelik** (M2) ve konuşma başına bütçe (M2).
6. **Kök** (`parentId` varsa, "Thread (T1)") → `Error{NOT_FOUND, rid}`.
7. **Herkese seslenme yetkisi** (`mentions.everyone` ise, "Mention ve sayaçlar (T4)") → `Error{FORBIDDEN, rid}`.
8. **Arşiv**: konuşma arşivliyse → `Error{FORBIDDEN, rid}` (`message`: "The conversation is archived."). Denetim `seq` ayıran
   `UPDATE`'in koşulundadır; başarısızsa `seq` harcanmaz (harcanmış konuşma başına bütçe geri verilmez).
9. **Yazma** (M2 adım 6, M3 değişikliğiyle): yeni `seq`; kök mesajda gönderenin imleci `seq`'e ilerler ve aynı ifadede
    `mentionCount`'u 0 olur (imleç son `seq`'e ulaştı, T4); yanıtta imleç ve sayaç değişmez, kökün özeti güncellenir; anılan
    üyelerin sayaçları ve herkese seslenmenin `seq`'i aynı transaction'da yazılır (T4). Yanıt `Ack{rid, id, seq, createdAt}`,
    ardından `MessageAppended`.

Mention'sız ve yanıt olmayan gönderim M2'ye göre hiçbir ek ifade çalıştırmaz (`docs/m3-plan.md` §8 madde 2).

### Düzenleme (`EditMessage`, T2)

```json
{"rid":"…","editMessage":{"conversationId":"…","messageId":"…","body":"Merhaba **dünya**","mentions":{"userIds":["…"]}}}
```

Gönderen kendi mesajının gövdesini ve mention listesinin **tamamını** değiştirir (`mentions` yoksa liste boşalır); `metadata`,
`parentId` ve `kind` değişmez. Sıra (ilk başarısız adımın yanıtı döner):

1. **Çerçeve**: kimlikler geçerli, `body` boş değil, `mentions` "Gönderim (M3)" adım 1'deki gibi → `INVALID_FRAME`.
2. **Boyut**: `body` `maxBodyLength`'i, `mentions.userIds` `maxMentionsPerMessage`'ı aşıyor → `LIMIT_EXCEEDED`.
3. **Hız**: kullanıcı başına gönderim bütçesi ve istek kuyruğu (silmeyle aynı) → `RATE_LIMITED`.
4. **Üyelik** → `NOT_FOUND`; ardından konuşma başına bütçe → `RATE_LIMITED`.
5. **Mesaj**: bu konuşmada yok, çağıranın görünürlüğü dışında ya da silinmiş → `NOT_FOUND`.
6. **Yetki**: mesajın göndereni çağıran değil → `FORBIDDEN` (moderatör de başkasının mesajını düzenleyemez).
7. **Değişiklik yok**: `body` saklanan gövdeye (sıra duyarlı, birebir) ve `mentions` saklanan listeye (`userIds` küme olarak ve
   `everyone`) eşitse → `Ack{rid, id, rev}` mesajın o anki `rev`'iyle; yeni `rev` ve olay yok. (Başarılı bir düzenlemenin tekrarı
   böylece süre ve arşiv denetimine takılmadan aynı yanıtı alır.)
8. **Arşiv** → `FORBIDDEN`.
9. **Süre**: `editWindowSeconds > 0` ve sunucu saatinde `şimdi > createdAt + editWindowSeconds` → `FORBIDDEN` (`message`: "The
   edit window has passed.").
10. **Herkese seslenme yetkisi** (`mentions.everyone` ise; T4'teki kural) → `FORBIDDEN`.
11. **Sığma**: düzenlenmiş hâlin `MessageChanged` olayı (saklanan `metadata` ve reaksiyon özeti dahil) kodlanmış olarak
    `MaxFrameBytes`'a sığmıyorsa → `LIMIT_EXCEEDED`; `rev` harcanmaz. M2 gönderim adım 2'nin kuralıdır: sunucu, her alıcıya tek
    çerçevede iletemeyeceği bir durumu kabul etmez. Denetim kilit altında, saklanan hâlle yapılır.
12. **Yazma**: yeni `rev`, gövde ve liste yazılır, `editedAt` = sunucu saati. Mention sayaçları ve herkese seslenmenin `seq`'i
    **değişmez** (T4). Yanıt `Ack{rid, id, rev}`, ardından `MessageChanged` (güncel hâl) her üyeye (görünürlüğe göre).

Düzenleme silmenin yolundan geçer (konuşma satırı kilidi, `last_rev + 1`). Kalıcı hatalar M2'deki gibi kalıcıdır. **M4
değişikliği**: dosya mesajının boş açıklaması ve eklerin sığma hesabı: "Düzenleme (M4)".

### Reaksiyon (`AddReaction`, `RemoveReaction`, T3)

```json
{"rid":"…","addReaction":{"conversationId":"…","messageId":"…","emoji":"👍"}}
```

`emoji` K8'e göre tek bir standart Unicode emojisidir: Unicode Emoji 15.1'in `emoji-test.txt` dosyasında `fully-qualified`
durumundaki bir dizi (cilt tonlu biçimler dahil), birebir karşılaştırılır; sunucu biçim dönüştürmez. Küme depoda tek bir veri
dosyasıdır (`api/emoji/emoji-15.1.txt`, P11: UTF-8, LF, satır başına bir dizi; `# ` (diyez, boşluk) ile başlayan satır
yorumdur): sürümü sabitlenmiş bir veri paketinden depodaki bir betikle üretilir (kaynağı ve lisansı dosyanın başında
yazılır); C# ve TypeScript aynı dosyayı okur ve bayt bayt karşılaştırır. Daha yeni bir Unicode sürümü yeni bir özellik düzeyidir
("Duyuru ve sürüm uyumu (T8)"). Sıra:

1. **Çerçeve**: kimlikler geçerli; `emoji` bu kümenin bir öğesi değil → `INVALID_FRAME`.
2. **Hız**: kullanıcı başına **reaksiyon** bütçesi (gönderim bütçesini tüketmez; `Welcome.limits.reactionsPerSecond`,
   `reactionBurst`) ve istek kuyruğu → `RATE_LIMITED`.
3. **Üyelik** → `NOT_FOUND`; ardından konuşma başına bütçe (gönderimlerle ortak) → `RATE_LIMITED`.
4. **Mesaj**: yok, görünürlük dışında ya da silinmiş → `NOT_FOUND`.
5. **Değişiklik yok**: ekleme ve çağıran o emojiyle zaten tepki vermiş, ya da kaldırma ve vermemiş → `Ack{rid, id, rev}` mesajın
   o anki `rev`'iyle; yeni `rev`, olay ve ipucu yok.
6. **Arşiv** → `FORBIDDEN`.
7. **Sınır** (yalnız ekleme): emoji özette yoksa ve özette zaten `maxReactionsPerMessage` ayrı emoji varsa → `LIMIT_EXCEEDED`.
8. **Sığma**: yeni hâlin `MessageChanged` olayı (gövde, `metadata`, mention listesi ve yeni özet) kodlanmış olarak
   `MaxFrameBytes`'a sığmıyorsa → `LIMIT_EXCEEDED`; `rev` harcanmaz (düzenleme adım 11'in kuralı; kaldırma hâli küçültür, pratikte
   takılmaz).
9. **Yazma**: yeni `rev`, tepki satırı eklenir ya da silinir, özet güncellenir. Yanıt `Ack{rid, id, rev}`; ardından
   `MessageChanged` (güncel hâl, özet dahil) her üyeye ve `OwnReactionsUpdated{conversationId, messageId, rev, emojis}` çağıranın
   **her** bağlantısına (isteği gönderen dahil; `Ack` ile arasında sıra garantisi yoktur).

**Özet.** `reactions` alıcıya özel alan taşımaz. Biçimi ve sunucunun güncelleme kuralı (özetten ve değişiklikten hesaplanır, mesajın
bütün tepkileri sayılmaz):

- Her ayrı emoji için bir `{emoji, count, userIds}` öğesi; `count > 0`; özet o mesajın tepkisi olan **her** emojiyi içerir (en çok
  `maxReactionsPerMessage`). Öğelerin sırası emojinin özete girdiği sıradır: yeni emoji sona eklenir, sayısı 0'a düşen öğe çıkar.
- `userIds` o emojiyle tepki vermiş kullanıcılardan bir alt kümedir, eklenme sırasıyla: tepki ekleyen kullanıcı, öğenin listesinde
  5'ten az kimlik **ve** bütün özette 20'den az kimlik varsa listenin sonuna eklenir; değilse eklenmez. Tepkisini kaldıran
  kullanıcı listedeyse listeden çıkar; yerine kimse eklenmez. Bu yüzden liste `count`'tan kısa olabilir; **`userIds`'in uzunluğu
  `count`'a eşitse liste o emoji için eksiksizdir**, değilse eksiktir ve listede olmamak bir şey söylemez.
- Silinen mesajın özeti boşalır.
- Boyut (P7): emoji en çok 20, özetin tamamında kimlik en çok 20 olduğundan özetin saklanan hâli 2 KB'ın altında kalır; saklanan
  biçimi `m3-schema` seçer (`docs/data-model.md`).

**"Benim tepkim" (istemci).** İstemci her mesaj ve emoji için "çağıranın bu emojiyle tepkisi var mı" bilgisini, bilginin geçerli
olduğu `rev`'le tutar. Kaynaklar:

1. **Saklanan durumun özeti** (`rev = r`): özette olmayan emoji → yok; eksiksiz öğe → `userIds`'te kendisi varsa var, yoksa yok;
   eksik öğe ve `userIds`'te kendisi var → var; eksik öğe ve yok → bilgi yok.
2. **`OwnReactionsUpdated{rev, emojis}`**: `emojis`'teki her emoji var, öteki her emoji yok; geçerli olduğu `rev` çerçevedeki
   değerdir.
3. **HTTP sayfasının `myReactions`'ı** (aşağıda): o mesaj için verilen küme eksiksizdir, sayfadaki mesajın `rev`'inde geçerlidir.
4. **Kendi isteğinin ack'i**: `AddReaction(e)` → `e` var, `RemoveReaction(e)` → `e` yok; `Ack.rev`'de geçerlidir.

Her emoji için `rev`'i en yüksek bilgi kazanır (eşit `rev`'deki bilgiler çelişmez). Bir bilgi, daha yüksek `rev`'li bir bilgi
gelene kadar geçerli kalır: sonraki bir durumun o emoji için bilgi vermemesi (eksik öğe) onu silmez. Hiç bilgi yoksa durum
**bilinmiyor**dur ve arayüz tepki verilmemiş gibi gösterir; düğmeye basmak `AddReaction` gönderir, idempotent olduğu için
zararsızdır. Sınır: bu bağlantı koparken kullanıcının öteki cihazında yaptığı değişiklik (kaçırılan ipucu) bir sonraki bilgi
kaynağına (HTTP sayfası, ack, ipucu ya da eksiksiz öğe) kadar eski bilgiyle gösterilebilir.

**Ayrıntı ucu.** `GET /api/v1/conversations/{id}/messages/{messageId}/reactions?emoji=<yüzde kodlu emoji>&limit=&cursor=`: o
emojiyle tepki veren kullanıcıların tam listesi, sayfalı ("HTTP API (M3)", sayfalama). Yanıt `{"emoji": "👍", "userIds": ["…"],
"nextCursor": "…"}`. Sıra (`docs/m3-plan.md` P19 (c)): `emoji` yok ya da kümede değil, `limit` aralık dışı (1–200, varsayılan
100), geçersiz `cursor` → `400 bad_request`; ayrıntı bütçesi → `429` (üye olmayanın isteği de bütçeye girer; yanıtı aynıdır,
hiçbir şey sızmaz); sonra üyelik, görünürlük ve okuma tek ifadede: konuşma yok ya da üye değil → `404`; mesaj yok ya da
görünürlük dışında → `404`; değilse `200`. Silinmiş mesajda liste boştur. Sayfalar tek bir anlık görüntüden değildir: sayfalar arasında gelen bir değişiklik bir
kullanıcıyı atlatabilir ya da iki kez gösterebilir.

**Bilinen bedel.** `MessageChanged` gövdeyi de taşır: uzun bir mesaja gelen her tepki gövdeyi bütün üyelere yeniden gönderir
(`docs/m3-plan.md` §6, `rev` trafiği senaryosu).

### Silme (M3)

**M3 değişikliği** (M2 "Silme"): M2'de yalnız gönderen siler. M3'te **moderatör silmesi** eklenir: kanalda (`type = channel`)
kanal sahibi, kanal yöneticisi (`role: admin`) ve kanalın takımının sahibi, kanal üyesiyse başkasının mesajını da siler. Grupta ve
DM'de yalnız gönderen siler. Takım rolü konuşma kilidinin altında kilitsiz okunur; silme partisi `teams`'i kilitlemez ("Takımlar ve
kanallar", Kilit sırası). Kurum yöneticisinin kaldırması admin API'sindendir (`docs/admin-api.md`) ve telde aynı sonucu üretir;
arşivlenmiş konuşmada da çalışır (arşiv adımı yalnız onu atlar, uyum amaçlı kaldırma engellenmez; P20 (l)).
M3 sırası (M2 sırasına eklenenler işaretli):

çerçeve → hız → üyelik (`NOT_FOUND`) → konuşma başına bütçe → mesaj yok ya da görünürlük dışında (`NOT_FOUND`) → çağıran gönderen
değil **ve moderatör değil** (`FORBIDDEN`); çağıran gönderense ve `Yanki:Chat:AllowDeleteOwnMessage = false` ise ve moderatör
değilse `FORBIDDEN` (M2'de bu ayar her `DeleteMessage`'ı reddediyordu; M3'te moderatör silmesi ayardan etkilenmez) → mesaj zaten
silinmiş: `Ack{id, rev}` mevcut `rev` ile → **arşiv** (`FORBIDDEN`) → silme: yeni `rev`; "Mesaj nesnesinin M3 alanları"ndaki
alanlar boşalır; silen gönderen değilse `deletedByModerator: true` ve aynı transaction'da denetim kaydı. Yanıt ve olay M2'deki
gibidir. `Ack{id, rev}`'ten kurulan durum (M2: silinmiş, o `rev`) M3'te ayrıca `deletedByModerator: true` taşır, silen istemci
mesajın göndereni değilse; `deletedAt` olarak istemci ack'i aldığı anı yazar. Bu iki değer tahmindir: ack'ten kurulan durum
yalnız saklanan `rev` `Ack.rev`'den kesin küçükse uygulanır ve aynı `rev`'li gerçek bir durum kaynağı, önce ya da sonra gelsin,
kazanır ("Olayları uygulama", M3 değişikliği). Örnek: gönderen `rev` 5'te siler, moderatörün eşzamanlı silmesi "zaten silinmiş"
yolundan `Ack{rev: 5}` alır; moderatörün istemcisi `MessageChanged` `rev` 5'i önce uyguladıysa ack'in durumunu uygulamaz,
sonra alırsa ack'inkinin üzerine uygular; iki durumda da `deletedByModerator` sunucununkidir (yok).

### Mention ve sayaçlar (T4)

- **Belirteç.** Gövdede bir kullanıcının anıldığı yer `<@` + kanonik (küçük harfli) kullanıcı kimliği + `>`, herkese seslenme
  `<@everyone>` ile yazılır. Sunucu gövdeyi ayrıştırmaz. **Sayaçları ve bildirimi yalnız tipli liste belirler**
  (`mentions{userIds, everyone}`); listede olup gövdede belirteci olmayan kullanıcı yine anılmıştır, belirteci olup listede
  olmayan anılmamıştır. Belirtecin nasıl çizildiği (listede olmayan belirteç düz metindir): "Mesaj gövdesinin biçimi (K12)".
- **Sunucu listeyi süzmez**: gönderenin yazdığı (yinelenensiz) liste saklanır ve herkese aynı döner; üye olmayan ya da var olmayan
  kimlik de listede kalır. Böylece ack'ten kurulan durum sunucununkiyle aynıdır.
- **Sayaç** (`conversation_members.mention_count`). Gönderimin transaction'ında, yalnız liste doluysa: `userIds`'teki, o an
  konuşmanın üyesi olan ve gönderen olmayan her kullanıcının sayacı 1 artar. Bir üyenin okuma imleci konuşmanın `lastSeq`'ine
  ulaştığında (`MarkRead` ya da kök gönderimi) sayaç 0 olur; kısmi okumada kalır. Düzenleme ve silme sayacı değiştirmez.
- **Sıfırlama ile eşzamanlı mention** (P2). Gözlenebilir kural: sıfırlama, okuma imlecinin üstündeki bir mention'ı **asla**
  silmez. Kullanıcıyı `seq = s` ile anan bir gönderim ile `lastReadSeq`'i `s`'nin altında bırakan bir `MarkRead` ikisi de commit
  edildikten sonra sayaç o mention'ı içerir. `MarkRead`'in sıfırlama kararı üye satırının kilidi alındıktan sonra, o anda commit
  edilmiş `lastSeq`'e göre verilir; böylece araya giren gönderim ya üye satırını bekler (sıfırlamadan sonra artırır) ya da commit
  etmiş olur (yeni `lastSeq` görülür, sayaç sıfırlanmaz). Düzenek ve ifadeler `docs/m3-plan.md` P2'dedir (`m3-message-data`):
  `MarkRead` konuşma satırını kilitlemez ve sayacı zaten 0 olan olağan durumda tek ifade kalır. Kök gönderimi sayacı kendi
  `UPDATE`'inde, konuşma kilidinin altında sıfırlar; orada yarış yoktur.
- **Herkese seslenme** (K6) üye satırlarına dokunmaz: gönderim konuşma satırındaki son seslenmenin `seq`'ini (`/sync`
  `lastEveryoneSeq`) aynı `UPDATE`'te yazar; değer gönderenin kendi mesajını da kapsar. **Yetki** kilit altında, konuşma
  satırında tutulan üye sayısından (P9: sütunun boş değeri "henüz sayılmadı" demektir; ona gerek duyan ilk yazma konuşma kilidinin
  altında bir kez sayıp yazar, sonra `membersRev`'i artıran ifadeler günceller; telde gözlenmez) ve gönderenin rolünden
  denetlenir: üye sayısı `everyoneMaxMembers`'ı (100) aşmıyorsa her üye seslenebilir; aşıyorsa yalnız rolü `owner` ya da `admin`
  olan (kanalda etkin rol: takım sahibi dahil, takım rolü konuşma kilidinin altında kilitsiz okunur, P3; grupta grup rolü);
  değilse `FORBIDDEN` (`message`: "Mentioning everyone is not allowed here.").
- **`/sync`** her satırda `mentionCount`, `lastEveryoneSeq`, `muted` ve `notifyLevel`'ı döndürür ("HTTP API (M3)"); doğrusu odur.
  Ayrı bir mention olayı yoktur. Son seslenme üyenin `visibleFromSeq`'inin altındaysa `lastEveryoneSeq` gönderilmez (K7).
- **İstemcinin formülü.** Konuşma başına bir taban `(B, Bs)` (aşağıda). İstemci bir
  mesajı **ilk kez** uyguladığında, uyguladığı durumun `rev`'i 0 ise ve `mentions.userIds` kendisini içeriyorsa ve `senderId`
  kendisi değilse mesajı "beni anıyor" diye işaretler ve bu kararı saklar (sonraki düzenleme ya da silme kararı değiştirmez; ilk
  kez `rev > 0` ile görülen mesaj işaretlenmez). Gösterilen sayı `B + |{işaretli m : seq(m) > Bs}|`'dir. Taban iki kaynaktan gelir
  ve ikinci bileşeni büyük olan geçerlidir (eşitse sıfırlama noktasınınki):
  1. `/sync` satırı: `(mentionCount, lastSeq)`.
  2. Bilinen bir **sıfırlama noktası** `r`: taban `(0, r)`. (a) İstemcinin okuma imleci `max(/sync lastSeq, W)`'ye ulaşınca
     (`MarkRead` ack'i, `ReadUpdated`): `r` o değerdir. (b) Kendi **kök** gönderimi `seq = s` ile: kendi `SendMessage` ack'i ya da
     öteki cihazında gönderilmiş, `senderId`'si kendisi olan ve `parentId` taşımayan bir `MessageAppended`: `r = s`, `W`'ye
     bakılmadan. Sunucu sayacı tam o gönderimde sıfırlar ve sonraki mention'ları sayar; ack, `seq`'i daha büyük canlı çerçevelerden
     sonra gelebileceği için (b) imlecin `W`'ye ulaşmasını beklemez. İstemci aynı anda `lastReadSeq := max(lastReadSeq, s)` yapar
     (M2: gönderenin imleci kök gönderiminde `seq`'e ilerler). Kendi yanıtı sıfırlama noktası değildir. **M5 değişikliği**:
     `kind`'ı `MESSAGE_KIND_CALL` olan, `senderId`'si kendisi olan mesaj (başlattığı aramanın sunucunun yazdığı kartı) kök gönderimi
     değildir: sıfırlama noktası olmaz ve imleci ilerletmez (sunucu kartla sayacı ve imleci değiştirmez).
  Formül iki `/sync` arasında bir tahmindir; istemci `/sync`'le aynı sayıya yakınsar.
- **Herkese seslenme göstergesi**: `E = max(/sync lastEveryoneSeq, ilk kez rev = 0 ile uygulanan, everyone: true taşıyan ve
  senderId'si kendisi olmayan mesajların seq'i)`; gösterge `E > lastReadSeq` iken yanar, ama istemci `seq = E` olan mesajı tutuyor
  ve onun göndereni kendisiyse yanmaz. Kendi kök gönderimi `lastReadSeq`'i `s`'ye taşıdığından gösterge aynı anda, sunucununkiyle
  aynı noktada söner.
- `muted` ve `notifyLevel` istemcinin bildirim ve görünüm davranışını belirler; sayaçları değiştirmez. **M5 değişikliği**: sunucu
  onlara push kuralında da uyar ("Push kuralı (T15 a)"); M4'e kadar yalnız istemci uyuyordu.

### Mesaj gövdesinin biçimi (K12)

Gövde düz metin olarak saklanır ve taşınır; sunucu onu değiştirmez ve (arama indeksi dışında) ayrıştırmaz. Anlamı CommonMark
0.31.2'dir, şu farklarla:

- **Açık yapılar**: vurgu (`*x*`, `_x_`), kalın (`**x**`, `__x__`), üstü çizili (`~~x~~`, GFM), satır içi kod, çitli kod bloğu
  (`` ``` `` ya da `~~~`; bilgi dizgesinin ilk sözcüğü yalnız dil ipucudur), satır içi bağlantı `[metin](hedef)`, şeması `http`
  ya da `https` olan URI otomatik bağlantısı (`<https://…>`) ve çıplak `http://`/`https://` adresi (GFM otomatik bağlantı
  uzantısının yalnız bu iki şeması), madde ve numaralı liste, alıntı (`>`), ters bölü kaçışları.
- **Kapalı yapılar düz metin olarak gösterilir** (kaynak metni olduğu gibi, açılı ayraçlar dahil): başlıklar, yatay çizgi,
  tablolar, resimler (`![…](…)` metin olarak), ham HTML (satır içi ve blok), referans bağlantıları ve tanımları, girintili kod
  bloğu (girinti metindir), HTML varlık ve sayısal karakter referansları (çözülmez); açılı ayraç içindeki e-posta otomatik
  bağlantısı (`<a@corp.example>`) ve şeması `http`/`https` olmayan URI otomatik bağlantısı (`<mailto:…>` dahil); GFM'nin
  `www.` ve çıplak e-posta otomatik bağlantıları. Bir `mailto` bağlantısı yalnız satır içi bağlantı olarak yazılır:
  `[metin](mailto:a@corp.example)`.
- **Bağlantı başlığı** (`[x](https://a "başlık")`) ayrıştırılır ama çizilmez (araç ipucu da yoktur).
- **Satır sonu**: paragraf içindeki her satır sonu katı satır sonudur (sohbet alışkanlığı; CommonMark'ın yumuşak satır sonundan farklı).
- **Tembel devam yoktur**: liste işareti taşımayan ve öğenin içerik girintisine ulaşmayan satır listeyi bitirir; `>` taşımayan satır alıntıyı bitirir
  (sohbet alışkanlığı; CommonMark'ın tembel devam satırından farklı).
- **Bağlantı şemaları**: satır içi bağlantının hedefinin şeması büyük/küçük harf duyarsız `http`, `https` ya da `mailto` değilse
  bağlantı kurulmaz, yalnız metni gösterilir. Çizim `rel="noopener noreferrer"` ile yapılır; içerik HTML olarak basılmaz (T13).
- **Mention belirteçleri** (`<@kimlik>`, `<@everyone>`) yalnız **kaçışsız kaynak metinde** ve yalnız **kanonik biçimde** tanınır:
  `<@` + küçük harfli kanonik kullanıcı kimliği (`8-4-4-4-12`) + `>` ya da tam `<@everyone>`. Ters bölüyle kaçışlanmış (`\<@…>`),
  büyük harf içeren ya da başka biçimdeki dizi belirteç değildir, düz metindir. Kod dışındaki metin düğümlerinde tanınır
  (CommonMark için bunlar ne otomatik bağlantı ne HTML'dir, metindir); bağlantı metninin içinde de tanınır, kodda tanınmaz.
- **Belirtecin çizimi** tipli listeye bağlıdır: `<@everyone>` yalnız `mentions.everyone` `true` ise mention olarak ("@kanal", dil
  kataloğundan), `<@kimlik>` yalnız o kimlik `mentions.userIds`'te ise mention olarak (kullanıcının adıyla) çizilir; değilse
  ikisi de kaynak metni olarak, düz metin çizilir. Böylece yetkisi olmayan bir üye herkese seslenme görünümünü taklit edemez.
- Biçim v1 ile donar; yeni bir yapı ancak eklemeli olarak ve bu bölümde gelir.

### Takımlar ve kanallar (T5, T6, K4)

**Model.** Takımın üyeleri (`team_members`, rol `member` | `owner`) ve kanalları vardır. Kanal bir konuşmadır (`type: channel`,
`teamId`), üyeleri açık `conversation_members` satırlarıdır, görünürlüğü `public` ya da `private`'tır; kanal üyeleri bütün geçmişi
görür (`visibleFromSeq = 1`, K7). Her takımın tam bir **Genel** kanalı (`general: true`, açık) vardır; takıma giren herkes ona
üye olur, takımdan çıkan herkes her kanalından çıkar. Öteki açık kanallar takım üyelerinin kanal listesinde görünür ve isteyen
katılır; bir kanala (açık ya da özel) başkasını yalnız kanalın **üye olan** sahibi ya da yöneticisi ekler (P4, P13 (a)). Genel kanalın saklanan bir başlığı yoktur:
sync satırında ve kanal nesnesinde `title` yer almaz, istemci adını dil kataloğundan ("Genel") gösterir; adı değiştirilemez.
Takımı her kullanıcı oluşturur; `Yanki:Teams:CreateRestrictedToAdmins = true` iken yalnız kurum yöneticisi oluşturur, ötekiler
`403 forbidden` alır. Takım başına kanal sayısı sınırlıdır (arşivliler ve Genel dahil; varsayılan 1.000, ayarlanabilir; aşan
oluşturma `422 limit_exceeded`).

**Yetki** (tek kural tablosu `Authz`'tadır; yazma partisi gereken rolü parametre olarak alır, T5; P4, P13 (a); K11 (a) ile aynı
ilke: yöneten okumaz). Kanalda **etkin rol** = çağıranın saklanan kanal rolü; çağıran takımın sahibiyse `owner`. Kural açık ve özel
kanalda aynıdır:

- **Kanal nesnesine yazma** (ad, konu, arşiv): etkin rol `owner` ya da `admin`; takım sahibi bunu kanalın üyesi olmadan da yapar.
- **Kanaldaki her üyelik yazması** (üye ekleme, başkasını çıkarma, kanal yöneticisi rolü): çağıranın **o kanalın üyesi** olmasını
  ve yetecek etkin rolü ister. Üyesi olmayan takım sahibi bunların hiçbirini yapamaz (`403 forbidden`; kanalı listede gördüğü için
  `404` değil). Birini özel kanaldan çıkarmanın yolu onu takımdan çıkarmaktır (takımın bütün kanallarından çıkar).
- **Okuma**: içeriği ve üye listesini yalnız kanalın üyeleri okur; üyesi olmayan herkese, takım sahibi dahil, "Üye olmayana
  yanıt" (`404`/`NOT_FOUND`; geçmiş, değişiklikler, thread sayfası, reaksiyon ayrıntısı, kayıp denetimi, üye listesi, ayarlar,
  `in` süzgeçli arama, WS istekleri). Üyesi olmayan takım sahibi özel kanalı yalnız kanal listesinde görür (ad, konu, sahip, üye
  sayısı, arşiv durumu).
- **Katılma** yalnız açık kanala ve takım üyesine açıktır. Özel kanalda: çağıran zaten kanalın üyesiyse `200` (olay yok, yönetim
  kovasından düşmez); değilse ve takım sahibiyse `403` (P4: kanalı görür ama kendini ekleyemez); değilse `404`.
- Kanala katılan ya da eklenen üyenin (takıma eklenince Genel'e eklenen dahil) okuma imleci (`lastReadSeq`) o anki `lastSeq` ile
  başlar: M2'de gruba eklenen üyenin kuralıyla aynıdır ("Görünürlük (K7)"); kanalı oluşturanınki 0'dır.
- Başkasının mesajını kaldırmak için kanal üyesi olmak gerekir.
- Kanal sahipliği elle devredilmez: sahiplik yalnız oluşturmayla doğar ve son sahip ayrılınca en eski üyeye geçer ("Sahiplik
  devri"; kurum yöneticisi admin panelinden atar). Kanalın sahibini kimse `DELETE …/members/{userId}` ile çıkaramaz (`403`). Daha geniş bir yetki (ör. denetim kaydına yazılan kendini ekleme) ancak eklemeli
  bir değişiklik olarak gelir.

`/sync` satırındaki ve üye listesindeki `role` **saklanan** kanal rolüdür; istemci etkin rolü (moderasyon düğmeleri için) bu rol
ile `GET /api/v1/teams`'teki takım rolünden kendisi türetir (P4).

| Eylem | Gereken |
|---|---|
| takım adı ve açıklaması, takıma üye ekleme, başkasını takımdan çıkarma, takım rolü verme | takım sahibi |
| takımdan ayrılma, takımın kanallarını listeleme, kanal oluşturma | takım üyesi |
| açık kanala katılma | takım üyesi (kanal üyesi olmayan) |
| kanal adı, konu, arşiv | kanalda etkin rol `owner` ya da `admin`; takım sahibi için üyelik gerekmez |
| kanala üye ekleme, başkasını kanaldan çıkarma | kanal üyeliği ve etkin rol `owner` ya da `admin` |
| kanal yöneticisi rolünü verme ve geri alma | kanal üyeliği ve etkin rol `owner` |
| kanalın içeriğini ve üye listesini okuma | kanal üyeliği |
| kanaldan ayrılma | kanal üyesi (Genel'den ayrılınamaz) |
| başkasının mesajını silme (kanal) | kanal üyeliği ve etkin rol `owner` ya da `admin` |

Takım uçlarında (`/api/v1/teams/{teamId}/…`) takımın üyesi olmayana yanıt `404`'tür; kanal uçlarında takımın üyesi olmayana ve
kanalın üyesi olmayan, takım sahibi de olmayan çağırana `404`'tür.

**Kilit sırası** (T5, P3). Takım üyeliğini ya da rolünü denetleyen ya da değiştiren her HTTP işlemi önce `teams` satırını
kilitler: kanala katılma, kanala üye ekleme ve kanaldan üye çıkarma, kanal yöneticisi rolü verme ve geri alma, kanal
oluşturma, takım sahibinin kanal değişikliği
(`PATCH /channels/{id}`; `m3-teams` kilidi her `PATCH`'te alabilir), takıma üye ekleme, takımdan çıkarma (ayrılma dahil), rol
verme. Kilidin kipini `m3-teams` seçer. Sonra `conversations` satırları (birden çoksa kimlik sırasıyla), sonra
`conversation_members`. Takımdan ayrılma ve çıkarma kanal üyeliklerini bu sırayla kaldırır. WebSocket'in mesaj partileri
(gönderim, düzenleme, silme, reaksiyon) `teams`'i **hiç** kilitlemez: takım rolü gereken iki durumda (takım sahibinin moderatör
silmesi, eşiğin üstünde herkese seslenme) rolü konuşma kilidinin altında kilitsiz okur; o sırada commit edilen bir rol geri
alımı zararsızdır (karar bir an önceki rolle verilmiş olur). Sıra hiçbir yolda tersine dönmez. **M4 değişikliği**: sıranın sonuna
`attachments` eklenir (`teams` → `conversations` → `conversation_members` → `attachments`; "Gönderim (M4)"); kanal adı denetimi
`teams` kilidinin altındadır ("Kanal adı tekilliği (T16)").

**Arşiv.** Arşivlenmiş konuşma yazma kabul etmez: `SendMessage`, `EditMessage`, `DeleteMessage`, `AddReaction`, `RemoveReaction`
`FORBIDDEN` alır (yukarıdaki sıralarda). Okuma, `MarkRead`, `Focus`, `Typing` ve üyelik işlemleri sürer. Genel kanal
arşivlenemez.

**Sahiplik devri.** Takımın ya da kanalın son sahibi ayrılırsa ve başka üye varsa sahiplik en eski katılan üyeye (eşitlikte
kanonik kimlik dizgesi en küçük olana) geçer (K9'un grup kuralı). Takımın sahipliğini devralan, rolü değiştiği için `TeamUpdated`
alır ("İpuçları (M3)"). Bir kanalın ya da grubun sahipliğini devralan (kayıtlı sahip ayrıldığında, takımdan çıkarıldığında ya da kurum
yöneticisi onu kanaldan çıkardığında; grupta sahip ayrıldığında) kendi bağlantılarında `ConversationUpdated` alır, kaldırmanın
`MembershipChanged`'inin yanında; öteki üyeler yeni sahibi üye listesini yeniden okuyunca öğrenir (P20 (as), (bs)). Dizinden devre dışı bırakılan sahip yüzünden sahipsiz kalan
takıma sahibi kurum yöneticisi atar (admin API).

HTTP uçları "HTTP API (M3)"tedir; ipuçları "İpuçları (M3)"tedir. Kanal ve takım olaylarının doğrusu HTTP okumalarıdır; düğümlerde
takım üyesi önbelleği tutulmaz.

### İpuçları (M3)

Yeni sunucu çerçeveleri ipucudur: sırasızdır, oynatılmaz, oynatma kapısından ve sıralayıcıdan geçmez, kaçırılan ipucu yeniden
gönderilmez. Kaçırılanları istemcinin olağan uzlaşması kapatır: istemci `/sync`'i okuduğu her anda ("Uzlaşma ve jitter": soğuk
başlangıç, yeniden bağlanma, bağlıyken periyodik) `GET /api/v1/teams`'i de okur (aynı gecikme ve birleştirmeyle).

| Çerçeve | Ne zaman | Kime | İstemci |
|---|---|---|---|
| `OwnReactionsUpdated` | kullanıcının bir mesajdaki kendi tepkileri değişti | o kullanıcının her bağlantısı | "Benim tepkim" kaynak 2 |
| `ConversationUpdated` | konuşmanın adı, konusu ya da arşiv durumu değişti | konuşmanın her üyesi | `/sync` (`[0, 2 sn]` jitter, birleştirilmiş) |
| `ConversationUpdated` | bir üyenin kendi `muted`/`notifyLevel` ayarı değişti | o üyenin her bağlantısı | `/sync` (aynı) |
| `ConversationUpdated` | alıcı bir kanalın ya da grubun sahipliğini devraldı ("Sahiplik devri") | yalnız devralanın her bağlantısı | `/sync` (aynı) |
| `ConversationUpdated` | alıcının kanaldaki rolü değişti (kanal yöneticisi yapıldı ya da rolü geri alındı) | yalnız o üyenin her bağlantısı | `/sync` (aynı) |
| `TeamUpdated` | takımın kendisi değişti (adı ya da açıklaması) | takımın her üyesi (değişiklikten sonraki Genel üyeleri) | `GET /api/v1/teams` (`[0, 10 sn]` düzgün rastgele gecikme, birleştirilmiş) |
| `TeamUpdated` | alıcının kendi takım üyeliği ya da rolü değişti: takımı oluşturdu, takıma eklendi, takımdan çıkarıldı ya da ayrıldı, rolü değişti | yalnız o kullanıcının her bağlantısı | aynı |
| `MembershipChanged` (M2) | M2'deki gibi; M3'te kanal oluşturma, kanala katılma, ayrılma, ekleme, çıkarma, kanal yöneticisi rolünün değişmesi ve takım üyeliğinin Genel'e ve kanallara yansıması da | M2 kuralı | M2 kuralı ("Üyelik ipuçları", M3 değişikliği) |

M3'te takımı arşivleme ya da silme işlemi yoktur (kanallar arşivlenir; P13 (c)); eklenirse eklemeli bir değişikliktir.

- **Kanal listesi yayılmaz** (P5). Yeni bir kanal (açık ya da özel), bir kanalın adı, konusu ya da arşiv durumu takıma
  `TeamUpdated` üretmez: kanalın üyeleri `ConversationUpdated` (ya da oluşturmada `MembershipChanged`) alır; öteki herkes (üyesi
  olmayan takım sahibi dahil) kanal listesini kanal tarayıcısını açtığında okur ve tarayıcı açıkken dakikada bir yeniler.
- **Birleştirme** (P5). Sunucu `TeamUpdated`'i takım başına birleştirir: bir takım için 2 sn'de en çok bir yayın; pencerede biriken
  değişikliklerin alıcıları birleşir ve pencerenin sonunda tek yayın gider (pencereyi açan ilk değişiklik hemen gider). Birleştirme
  düğüm başınadır. Sözleşme akışlarında koşucular pencereyi 0 yapar ("M3 ekleri").
- **Bilinmeyen takım.** `teamId`'si istemcinin bildiği takımlar arasında olmayan bir `/sync` satırı gören istemci `GET
  /api/v1/teams`'i okur (aynı gecikme ve birleştirmeyle).
- **Çıkış kuyruğundaki sınıf** (P5; "Sınırlar ve hız (T7)", çıkış kuyruğu taşması). `OwnReactionsUpdated` ve
  `ConversationUpdated` kalıcı çerçevedir; sığmazsa taşma `conversationId`'lerinin konuşmasına göre kapsamlanır (M2 kuralı:
  `ResyncRequired{conversationIds:[C]}`). `TeamUpdated` efemer çerçeve gibi işlenir: %75 dolulukta önce düşer, taşma
  `ResyncRequired` üretmez; kaçanı yeniden bağlanma ve periyodik okuma kapatır.
- Sızıntı penceresi M2'deki gibidir: konuşma kapsamlı ipuçları üye önbelleğiyle teslim edilir (en çok 30 sn).

### Kullanıcı dizini (T7, K11 b)

Oturum açmış her kullanıcı bütün kimlik kaynaklarındaki kullanıcıları arayabilir ve çözebilir. Kullanıcı nesnesi:
`{"id": "…", "displayName": "…", "upn": "user@corp.example", "active": true}` (`upn` yoksa alan yok; `active` her zaman yazılır,
`true` ya da `false`). İstemci çözdüğünü yerelde saklar; avatar yoktur (M3 baş harfleri gösterir).

- `POST /api/v1/users/resolve`, gövde `{"userIds": ["…"]}` (1–200 kimlik; yinelenenler bir kez). Yanıt `{"users": [Kullanıcı, …]}`:
  var olan her kimlik için bir öğe, sırası tanımsız; bilinmeyen kimlik dönmez (hata değildir). Sıra: gövde biçimi, boş ya da 200'ü
  aşan liste → `400 bad_request`; dizin bütçesi → `429`; okuma.
- `GET /api/v1/users/search?q=…&limit=…`: `q` 1–100 Unicode kod noktası (boşluklar kırpıldıktan sonra), `limit` 1–50 (varsayılan
  20). Katlanmış `q`, katlanmış `displayName`'in ya da katlanmış `upn`'in önekiyse kullanıcı eşleşir (`upn`'i olmayan kullanıcı
  yalnız görünen adıyla bulunur); yalnız etkin kullanıcılar döner, botlar dönmez (`resolve` onları da döndürür). Arama her
  düğümde veritabanının birkaç saniye gerisinde olabilir; `resolve` hiç gecikmez. **Katlama**: metin önce NFC'ye getirilir
  (ayrışık saklanan ad, ör. `c` U+0327, `ç` gibi katlanır), her karakter değişmez kültürle küçültülür, sonra `ı`, `i̇`
  (U+0069 U+0307) → `i`, `ç` → `c`, `ğ` → `g`, `ö` → `o`, `ş` → `s`, `ü` → `u` (böylece "cagla" ve "ÇAĞL" "Çağla"yı bulur). Yanıt `{"users": [Kullanıcı, …]}`, katlanmış
  `displayName`'in sıra (ordinal) karşılaştırmasına, eşitlikte kanonik kimlik dizgesine göre artan. Sıra: biçim → `400`; bütçe →
  `429`; okuma.

### HTTP API (M3)

M2'nin "HTTP API (M2)" kuralları sürer (oturum, gövde biçimi, `int64` dizge, hata gövdeleri, "Üye olmayana yanıt", kimlik
biçimi). M3 eklemeleri:

**Mesaj nesnesi** M3 alanlarını taşır ("Mesaj nesnesinin M3 alanları").

**`myReactions` zarfı.** Geçmiş (`…/messages`), değişiklik (`…/changes`) ve thread sayfası yanıtları `myReactions` nesnesini
taşır: sayfadaki, özetinde en az bir eksik öğe olan (`userIds` uzunluğu `count`'tan küçük) her mesaj için `"<mesaj kimliği>":
["<emoji>", …]`: çağıranın o mesajdaki bütün emojileri (hiç yoksa boş dizi), sayfanın okunduğu anlık görüntüde. Özeti eksiksiz
mesajlar için anahtar yoktur; böyle mesaj yoksa `myReactions` `{}`'dir. Mesaj başına tek anahtar aramasıdır; `ChatMessage`'ın
içinde değildir (`ChatMessage` alıcıya özel alan taşımaz).

**`GET /api/v1/sync` satırının M3 alanları** (sorgu yine `messages`'a dokunmaz):

| Alan | Anlamı | Yoksa |
|---|---|---|
| `teamId` | kanalın takımı | kanal değil |
| `visibility` | `"public"` \| `"private"` (yalnız kanal) | kanal değil |
| `general` | `true`: takımın Genel kanalı | `false` |
| `topic` | kanal konusu | konu yok |
| `archived` | `true`: arşivli | `false` |
| `mentionCount` | `conversation_members.mention_count` (JSON sayı, 32 bit) | 0 |
| `lastEveryoneSeq` | son herkese seslenmenin `seq`'i (`int64` dizge) | hiç yok |
| `muted` | `true`: üye sessize almış | `false` |
| `notifyLevel` | `"all"` \| `"mentions"` \| `"none"` | `"all"` |

Sunucu bu alanlardan değeri "Yoksa" sütunundaki değer olanı yazmaz (ör. `mentionCount: 0`, `muted: false` yazılmaz); istemci
eksik alanı o değer olarak okur. M2'nin `role` alanı kanalda **saklanan** kanal rolüdür; takım sahibinin etkin rolünü istemci
takım rolünden türetir ("Takımlar ve kanallar", P4). Genel kanalın satırında `title` yoktur. `POST …/dm`, `POST …/group` ve
aşağıdaki uçların döndürdüğü "sync satırı" aynı biçimdedir; sync satırı yalnız çağıranın üyesi olduğu konuşma için döner.

**Sayfalama (yeni liste uçları).** `limit` ve opak `cursor` sorgusu; yanıt sonraki sayfa varsa `nextCursor` taşır, yoksa alan
yoktur. İmleç yalnız aynı uç ve aynı sorgu için geçerlidir; geçersiz imleç `400 bad_request`.

**Takım nesnesi** `{"id", "name", "description"?, "role": "member" | "owner", "generalChannelId"}` (`role` çağıranın takım
rolüdür). **Kanal nesnesi** `{"id", "teamId", "title"?, "topic"?, "visibility", "general"?, "archived"?, "ownerId"?,
"memberCount", "isMember"}`: `title` Genel'de yoktur, öteki kanallarda her zaman vardır; `ownerId` kanalın saklanan sahibidir
(üyesiz kalmış kanalda yok); `memberCount` JSON sayıdır (konuşma satırındaki üye sayısı, P9); `isMember` çağıranın kanal
üyeliğidir. Kanal nesnesi çağıranın üyeliğine özgü alan (okuma imleci, sayaçlar, `lastSeq`) taşımaz; üyesi olmayan takım sahibi
de onu görür.

**Yönetim kovası** (P6): aşağıda "yönetim kovası" diye anılan adım, kullanıcı başına tek adlandırılmış hız politikasıdır
("Sınırlar ve hız (M3)"); doluysa `429` + `Retry-After` ve gövdede `retryAfterMs` (M2'nin oluşturma uçlarındaki gibi). Adıma
ulaşan istek, sonunda bir şey değiştirmese de kovadan düşer.

| Uç | Gövde → yanıt | Sıra (ilk başarısız adımın yanıtı döner) |
|---|---|---|
| `GET /api/v1/teams` | → `{"teams": [Takım]}` (çağıranın takımları) | — |
| `POST /api/v1/teams` | `{"requestId", "name", "description"?}` → `201 {"team", "general": <sync satırı>}`; aynı `(oluşturan, requestId)` → `200` aynı gövde | biçim (`requestId` UUID, `name` boş değil) → `400`; anahtar var → `200` (çağıran artık takım üyesi değilse `404`; anahtar aynı oluşturanın bir grubuna ya da kanalına aitse `404`); `name` > 100 ya da `description` > 1.000 kod noktası → `422`; yönetici kısıtı → `403`; oluşturma kovası (M2'nin konuşma oluşturma kovası) → `429`; oluşturma (takım, sahip, Genel kanal; Genel için `MembershipChanged{membersRev: 1}`; oluşturana `TeamUpdated`) |
| `GET /api/v1/teams/{teamId}` | → `{"team": Takım}` | takım yok ya da üye değil → `404` |
| `PATCH /api/v1/teams/{teamId}` | `{"name"?, "description"?}` → `200 {"team"}`; boş `description` açıklamayı siler | üye değil → `404`; biçim → `400`; sahip değil → `403`; uzunluk → `422`; yönetim kovası → `429`; yazma; değiştiyse takımın her üyesine `TeamUpdated` |
| `GET /api/v1/teams/{teamId}/members` | sayfalı (`limit` 1–1.000, varsayılan 500) → `{"members": [{"userId", "role"}], "nextCursor"?}` | üye değil → `404`; biçim → `400` |
| `POST /api/v1/teams/{teamId}/members` | `{"userIds": […]}` → `200 {"added": […]}` | üye değil → `404`; biçim → `400`; sahip değil → `403`; yinelenenler çıkarıldıktan sonra 250'den çok kimlik → `422`; yönetim kovası → `429`; bilinmeyen ya da etkin olmayan kullanıcı → `404`; ekleme: zaten üye olanlar yok sayılır, her eklenen Genel'e üye olur (`MembershipChanged`) ve `TeamUpdated` alır |
| `DELETE /api/v1/teams/{teamId}/members/{userId}` | → `200 {}` | üye değil → `404`; hedef çağıran değil ve çağıran sahip değil → `403`; yönetim kovası → `429`; hedef üye değil → `200` (değişiklik yok); çıkarma ya da (hedef çağıransa) ayrılma: bütün kanal üyelikleri kilit sırasıyla (her biri `MembershipChanged`), çıkana `TeamUpdated`, sahiplik devri |
| `PUT /api/v1/teams/{teamId}/members/{userId}/role` | `{"role": "owner" \| "member"}` → `200 {}` | üye değil → `404`; biçim → `400`; sahip değil → `403`; hedef takım üyesi değil → `404`; son sahibi `member` yapmak → `403`; yönetim kovası → `429`; yazma; değiştiyse rolü değişen kullanıcıya `TeamUpdated` |
| `GET /api/v1/teams/{teamId}/channels` | sayfalı (`limit` 1–200, varsayılan 100) → `{"channels": [Kanal], "nextCursor"?}`: bütün açık kanallar ve çağıranın üyesi olduğu özel kanallar (takım sahibine bütün özel kanallar). Sıra: Genel önce, sonra katlanmış `title`'ın (dizindeki katlama, "Kullanıcı dizini") sıra (ordinal) karşılaştırması, eşitlikte kanonik kimlik dizgesi | üye değil → `404`; biçim (`limit`, `cursor`) → `400` |
| `POST /api/v1/teams/{teamId}/channels` | `{"requestId", "title", "visibility", "topic"?}` → `201 {"conversation": <sync satırı>}`; aynı anahtar → `200` | üye değil → `404`; biçim → `400`; anahtar var → `200` (çağıran artık kanalın üyesi değilse `404`; anahtar aynı oluşturanın bir grubuna, takımına ya da başka bir takımın kanalına aitse `404`); `title` grup başlığı sınırını, `topic` 1.000 kod noktasını aşıyor → `422`; oluşturma kovası → `429`; takımın kanal sayısı sınırda → `422`; oluşturma (oluşturan kanal sahibi; oluşturana `MembershipChanged{membersRev: 1}`; `TeamUpdated` yok) |
| `POST /api/v1/channels/{id}/join` | → `200 {"conversation": <sync satırı>}` | kanal yok ya da çağıran takım üyesi değil → `404`; çağıran zaten kanalın üyesi → `200` (açık ya da özel; olay yok, kovadan düşmez); kanal özel ve çağıran takım sahibi → `403` (P4: kendini ekleyemez); kanal özel → `404`; yönetim kovası → `429`; katılma (`visibleFromSeq = 1`, `lastReadSeq` = o anki `lastSeq`, `MembershipChanged`) |
| `POST /api/v1/channels/{id}/leave` | → `200 {}` | üye değil → `404`; Genel → `403`; yönetim kovası → `429`; ayrılma (`MembershipChanged`, sahiplik devri) |
| `POST /api/v1/channels/{id}/members` | `{"userIds": […]}` → `200 {"membersRev", "added": […]}` | kanal yok ya da çağıran kanal üyesi değil ve takım sahibi değil → `404`; biçim → `400`; çağıran kanalın üyesi değil (üye olmayan takım sahibi) → `403`; etkin rol yetmiyor → `403`; yinelenenler çıkarıldıktan sonra 250'den çok kimlik → `422`; yönetim kovası → `429`; bilinmeyen, etkin olmayan ya da takım üyesi olmayan kullanıcı → `404`; ekleme (`visibleFromSeq = 1`, `lastReadSeq` = o anki `lastSeq`, `MembershipChanged`) |
| `DELETE /api/v1/channels/{id}/members/{userId}` | → `200 {"membersRev"}` | kanal yok ya da çağıran kanal üyesi değil ve takım sahibi değil → `404`; çağıran kanalın üyesi değil (üye olmayan takım sahibi) → `403`; hedef kendisi → `…/leave` gibi (yanıt yine `{"membersRev"}`); Genel → `403`; etkin rol yetmiyor → `403`; hedef kanalın sahibi (saklanan rol `owner`) → `403` (takım sahibi için de: sahip ayrılarak, takımdan çıkarılarak ya da admin panelinden gider, her durumda "Sahiplik devri" işler); yönetim kovası → `429`; hedef üye değil → `200`; çıkarma (`MembershipChanged`) |
| `PUT /api/v1/channels/{id}/members/{userId}/role` | `{"role": "admin" \| "member"}` → `200 {"membersRev"}` | kanal yok ya da çağıran kanal üyesi değil ve takım sahibi değil → `404`; biçim (`role` bu ikisinden biri değil; `"owner"` da biçim hatasıdır: sahiplik elle devredilmez) → `400`; çağıran kanalın üyesi değil (üye olmayan takım sahibi) → `403`; çağıranın etkin rolü `owner` değil → `403`; hedef kanalın üyesi değil → `404`; hedef kanalın sahibi (saklanan rol `owner`) ya da çağıranın kendisi → `403`; yönetim kovası → `429`; yazma: rol aynıysa değişiklik ve olay yok (`membersRev` değişmez); değiştiyse `membersRev` artar ve `MembershipChanged{conversationId, membersRev}` (eklenen ve çıkarılan listeleri boş) kanalın her üyesine, `ConversationUpdated` yalnız hedefe gider. Genel kanalda da geçerlidir |
| `PATCH /api/v1/channels/{id}` | `{"title"?, "topic"?, "archived"?}` → `200 {"channel": Kanal}`; boş `topic` konuyu siler | kanal yok ya da çağıran kanal üyesi değil ve takım sahibi değil → `404`; biçim (`visibility` dahil) → `400`; etkin rol yetmiyor → `403`; Genel'in `title`'ı ya da `archived`'ı → `403`; uzunluk → `422`; yönetim kovası → `429`; yazma; değiştiyse kanalın üyelerine `ConversationUpdated` |
| `PUT /api/v1/conversations/{id}/settings` | `{"muted"?, "notifyLevel"?}` → `200 {"conversation": <sync satırı>}` | üye değil → `404`; biçim → `400`; yönetim kovası → `429`; yazma; değiştiyse `ConversationUpdated` yalnız çağıranın bağlantılarına. Her konuşma türünde |

- Kanal uçlarında `{id}` bir kanal değilse (DM, grup) yanıt "kanal yok"la aynıdır (`404`). M2'nin grup uçları (`POST`/`DELETE
  …/conversations/{id}/members`) kanalda M2'deki gibi `400 bad_request` döner; kanal üyeliği yalnız kanal uçlarındandır.
- Takım ve kanal oluşturmanın idempotentliği M2'nin grup kuralıdır (`requestId`, "`POST /api/v1/conversations/group`").
- Kanal başlığı sınırı grup başlığınınkidir (`Yanki:Chat:MaxGroupTitleLength`); kanal ve takım üye sayısına üst sınır yoktur;
  takım başına kanal sayısı sınırlıdır ("Takımlar ve kanallar").
- Kanalın görünürlüğü oluşturmada seçilir ve v1'de değişmez: `PATCH` gövdesinde `visibility` varsa `400 bad_request`.
- **M4 değişikliği**: kanal oluşturma ve başlık değiştiren `PATCH` yukarıdaki sıraya `409 conflict` adımını ekler ("Kanal adı
  tekilliği (T16)"); `/sync` satırı `joinedAt` kazanır ("`/sync` satırının M4 alanı (T16)"); grubun adı `PATCH
  /api/v1/conversations/{id}` ile değişir ("Grup adı (T16)").
- Takımı olmayan kanal (M2 tohumlarında var olabilir) `teamId`, `visibility` ve `general` taşımaz ve kanal uçlarında "kanal yok"
  sayılır; M3 böyle kanal oluşturmaz.
- Thread sayfası "Thread (T1)"de, reaksiyon ayrıntısı "Reaksiyon"da, dizin "Kullanıcı dizini"nde, arama "Arama (M3)"te, kayıp
  denetimi "Kayıp denetimi özeti (T12)"dedir.

### Sınırlar ve hız (M3)

**Statik sınırlar** (`Welcome.limits`; aşım `LIMIT_EXCEEDED`; `featureLevel ≥ 3` olan düğüm hepsini doldurur):

| Ad | Varsayılan | Kapsam |
|---|---|---|
| `maxMentionsPerMessage` | 20 | `mentions.userIds` (`SendMessage`, `EditMessage`) |
| `maxReactionsPerMessage` | 20 | bir mesajın özetindeki ayrı emoji |
| `editWindowSeconds` | 0 = sınırsız (K5; bu alanda 0 "duyurulmadı" değildir) | `EditMessage` (`FORBIDDEN`, sınır değil yetki) |
| `everyoneMaxMembers` | 100 (K6) | herkese seslenme yetkisi (`FORBIDDEN`) |
| `reactionsPerSecond`, `reactionBurst` | 5, 20 | kullanıcı başına reaksiyon bütçesi (hız, `RATE_LIMITED`) |

`Welcome.limits.lossAuditEnabled` (alan 12, `bool`) bir sınır değildir ve "hepsini doldurur" kuralına girmez: düğümün kayıp
denetimini koşup koşmadığını söyler (yalnız `true` taşınır; yoksa `false`); anlamı ve istemcinin kuralı "Kayıp denetimi özeti
(T12)"dedir.

Duyurulmayan sabitler: özet öğesi başına 5, özet başına 20 kimlik; thread sayfası `limit` 1–100; dizin çözümlemesi 200 kimlik;
takım ve kanal üye ekleme isteği başına 250 kimlik; takım adı 100, açıklama ve konu 1.000 kod noktası; kanal listesi sayfası
`limit` 1–200 (varsayılan 100); takım başına kanal 1.000 (ayarlanabilir); arama sorgusunda 16 terim, istek başına 20.000
konuşma kapsamı, arama imleci 1.024 karakter.

**Hız sınırları** (M2'deki gibi düğüm başına; değerler seçenek sınıfının işidir; verilmiş varsayılanlar dışındakiler örnektir).
Hız seçenekleri iki sunucuda da M2'nin gönderim hızı gibi gerçek sayıdır (saniyede ya da dakikada 0,5 olabilir); kova
büyüklükleri tamsayıdır. Bir hız `Welcome.limits`'te duyuruluyorsa (`reactionsPerSecond`) duyurulan değer hızın yukarı
yuvarlandığı tamsayıdır, en az 1. Duyuru istemcinin kendi hızını ayarlaması için bir üst sınırdır; geçerli olan sunucunun
`RATE_LIMITED`'ı ve `retryAfterMs`'idir.

| Bütçe | Neye |
|---|---|
| Kullanıcı başına gönderim (M2) | `SendMessage`, `DeleteMessage`, **`EditMessage`** |
| Kullanıcı başına reaksiyon (yeni, duyurulur) | `AddReaction`, `RemoveReaction` |
| Konuşma başına gönderim (M2) | M2'dekiler ve **düzenleme ile reaksiyon** (üyelikten sonra denetlenir ve harcanır) |
| Konuşma oluşturma (M2) | M2'dekiler ve **takım ile kanal oluşturma** (yalnız `201`) |
| Üye ekleme (M2) | M2'dekiler (grup üyesi ekleme); takım ve kanal üyesi ekleme yönetim kovasındadır |
| Kullanıcı başına takım ve kanal yönetimi (yeni, P6) | tek adlandırılmış politika: takım adı ve açıklaması, kanal adı, konusu ve arşivi, takım rolü ve kanal yöneticisi rolü verme, takım ve kanal üyesi ekleme ve çıkarma, kanala katılma ve kanaldan ayrılma, takımdan ayrılma, kişisel ayarlar (`PUT …/settings`). Varsayılan dakikada 30, anlık 10 (ayarlanabilir); aşım `429` + `Retry-After` |
| Kullanıcı başına reaksiyon ayrıntısı | ör. dakikada 60 |
| Kullanıcı başına dizin | `users/resolve` ve `users/search` ortak, ör. saniyede 5, anlık 20 |
| Kullanıcı başına arama | ör. saniyede 2, anlık 10 |
| Kullanıcı başına kayıp denetimi | ör. günde 2.000 istek; düğüm başına bellekte tutulan günlük kova, yaklaşık (P19 (d): birden çok düğümde etkin sınır düğüm sayısıyla çarpılır, yeniden başlatma doldurur; `loss_audits`'teki istek sayısı rapor içindir) |

### Hata eşlemesi (M3)

Yeni hata kodu yoktur. M2 tablosunun satırlarına eklenen durumlar:

| Kod | M3'te ayrıca |
|---|---|
| `INVALID_FRAME` / `400` | standart küme dışında emoji; yinelenen mention kimliği; geçersiz `parentId` |
| `FORBIDDEN` / `403` | başkasının mesajını düzenleme; düzenleme süresi geçmiş; arşivlenmiş konuşmaya yazma; herkese seslenme yetkisi yok; moderatör olmayanın başkasının mesajını silmesi; takım ya da kanal rolü yetmiyor; kanalın üyesi olmayan takım sahibinin o kanalda üyelik yazması (ekleme, çıkarma, rol) ya da özel kanala katılması; kanal sahibinin rolünü ya da kendi rolünü değiştirme; Genel'den ayrılma, Genel'i arşivleme ya da yeniden adlandırma; yönetici kısıtlı takım oluşturma |
| `NOT_FOUND` / `404` | kök yok, başka konuşmada, yanıt; görünürlük sınırının altındaki, görünür yanıtı olmayan kökün thread sayfası; silinmiş mesajı düzenleme ya da ona tepki; takım, özel kanal ya da kanal uçlarında kanal olmayan konuşma (varlık sızmaz) |
| `LIMIT_EXCEEDED` / `422` | mention sayısı; mesaj başına ayrı emoji; düzenlenmiş ya da tepki almış hâlin olayı `MaxFrameBytes`'a sığmıyor; takım ve kanal metin uzunlukları; üye ekleme isteğinde 250'den çok kimlik; takımın kanal sayısı; arama sorgusunun uzunluğu ya da terim sayısı; `in`'siz aramada 20.000'den çok üyelik |
| `RATE_LIMITED` / `429` | reaksiyon bütçesi; yönetim kovası; ayrıntı, dizin, arama ve kayıp denetimi bütçeleri; yakalama kabulü (`/sync`, `/changes`) |
| `UNAVAILABLE` / `503` | arama: hazır arama düğümü yok |

### İşlem kuyruğu (T14)

M2'nin outbox'ı ("Outbox kuralları") sıralı bir **işlem kuyruğuna** genişler. İşlem türleri: gönderim, düzenleme, silme, tepki
ekleme, tepki kaldırma. Kuyruk kalıcıdır: çevrimdışı yapılan işlem kaybolmaz; motorun tek yazma yolu ve `rev` kuralı değişmez.

1. **Gönderimler** M2'deki gibi konuşma başına sıralıdır: konuşmada aynı anda tek gönderim uçar.
2. **Aynı mesaja bağlı işlemler** (düzenleme, silme, tepki) oluşturuldukları sırayla, biri ötekinin sonucunu (ack ya da kalıcı
   hata) bekleyerek gönderilir. **Ayrı mesajların işlemleri birbirini bekletmez**; gönderim sırasını da bekletmez.
3. Gönderimi henüz ack almamış bir mesaja bağlı işlem, mesajın kimliği (ack'teki `id`) bilinene kadar bekler ve mesajı
   `clientMsgId`'si ile anar. Gönderim **iletilmeden** (çerçevesi hiç bir sokete yazılmadan) önce yapılan düzenleme outbox kaydının
   gövdesini ve mention listesini değiştirir (ayrı bir `EditMessage` gönderilmez) ve silme kaydı kaldırır (mesaj hiç gönderilmez);
   gönderim bir kez iletildiyse sonraki değişiklik outbox kaydını yeniden yazmaz, ayrı bir düzenleme ya da silme işlemi olarak
   sıraya girer. Tepki işlemleri her durumda ayrı işlemdir.
4. Gönderimi **kalıcı hataya** düşen mesaja bağlı işlemler onunla birlikte düşer (ayrıca gönderilmez, ayrı hata gösterilmez).
5. **Geçici ve kalıcı hatalar** M2'nin tablosuyla ayrılır: `RATE_LIMITED` (en erken `retryAfterMs` sonra), `UNAVAILABLE`,
   `INTERNAL`, zaman aşımı, bağlantı kopması geçicidir ve aynı işlem yeniden gönderilir (düzenleme, tepki ve silme idempotenttir;
   gönderim aynı `clientMsgId` ile). Tanınmayan bir `ErrorCode` kalıcıdır ("Duyuru ve sürüm uyumu (T8)"). Kalıcı hatada işlem bir
   daha gönderilmez ve kullanıcıya bildirilir: düzenleme, silme ve tepki işlemi kuyruktan çıkar ve bekleyen katmanı kalkar;
   gönderimin kaydı M2'deki gibi silinmez, "gönderilemedi" olarak kalır ("Outbox kuralları", istisnasıyla) ve ona bağlı işlemler kural 4'le
   düşer.
6. **M3 işlemleri** `featureLevel < 3` olan bağlantıda gönderilmez ve bekler ("Duyuru ve sürüm uyumu"). M3 işlemi olan bir
   gönderim (yanıt, mention) bu yüzden beklerken, kural 1 gereği aynı konuşmadaki sonraki gönderimler de bekler.
7. **Bekleyen katman.** Kuyruktaki ya da ack'i alınmış ama durumu henüz gelmemiş bir düzenleme ve tepki, mesajın saklanan durumu
   üzerine bir katman olarak gösterilir (yeni gövde; eklenen ya da kaldırılan tepki). Katman, mesajın saklanan `rev`'i işlemin ack
   `rev`'ine ulaşınca ya da işlem kalıcı hataya düşünce kalkar. Katman saklanan durumu, `rev`'i ve `Wr`'yi değiştirmez.
8. Aynı mesaja birden çok **iletilmemiş** düzenleme varsa istemci yalnız sonuncusunu gönderebilir; aynı emojiye iletilmemiş ekleme
   ve kaldırma çifti birbirini götürebilir. Bu birleştirmeler sonucu değiştirmez ve isteğe bağlıdır.
9. Kuyruk kaydı, ack'in sonucu yerel depoya aynı atomik yazımda uygulandıktan sonra silinir (M2 kuralı; düzenleme ve tepkide sonuç,
   katmanın ack `rev`'idir). Art arda iki `/sync`'in listelemediği konuşmanın gönderimleri ack beklemeden düşer ("Outbox
   kuralları", istisna).

**Depolama sürümü v2** (T14; `docs/client-core.md`'nin depolama sözleşmesi). M3 istemcisi M2'nin yerel deposunu ilk açışta v2'ye
yükseltir. M2 istemcisinin sakladığı mesajlar M3 alanlarını taşımaz ama su işaretleri onları eksiksiz sayar; yükseltme bu yüzden
şunları **siler**: saklanan mesaj durumları, mesaj başına `rev` kayıtları ("gördüğü en yüksek `rev`", elde olmayan mesajlarınki
dahil), thread tabanları, "beni anıyor" işaretleri ve "benim tepkim" bilgileri. Her konuşmanın `H`, `W` ve `Wr`'sini ilk yükleme
gibi sıfırlar (konuşma "İstemcinin imleçleri"ndeki ilk yüklemeyle yeniden dolar; delik kayıtları da silinir). **Kalanlar**: işlem
kuyruğu (outbox kayıtları dahil), anahtar-değer kayıtları ve konuşma listesi (`/sync`'in son satırları; ilk uzlaşma onları
yeniler). Yükseltme tek bir atomik depo işlemidir: yarıda kalırsa bir sonraki açılışta baştan yapılır. Mesaj durumuna alan ekleyen
her sonraki depolama sürümü aynı kuralı izler (M4: "Depolama sürümü v3").

### Arama (M3, T10)

`GET /api/v1/search` yalnız `api` rolündeki düğümlerdedir. Sorgu parametreleri:

| Parametre | Anlamı |
|---|---|
| `q` | düz terimler ve çift tırnaklı öbekler (aşağıda; sorgu dili değildir); boşluklar kırpıldıktan sonra en çok 256 UTF-16 birimi ve en çok 16 terim (aşarsa `422 limit_exceeded`) |
| `from` | gönderen kullanıcı kimliği; tekrarlanabilir (en çok 20) |
| `in` | tek bir konuşma kimliği |
| `after`, `before` | RFC 3339 an (`Z` ya da açık fark; "Kimlikler ve sayılar"): `after ≤ createdAt < before` |
| `has` | M4 (T15): yalnız `file`, yalnız eki olan (dosya) mesajlar; başka her değer `400 bad_request` (biçim). `from` gibi bir süzgeçtir |
| `limit` | 1–50, varsayılan 20 |
| `cursor` | önceki yanıtın `nextCursor`'ı; aynı `q`, `from`, `after`, `before` ve `has` ile (aşağıda, **İmleç**) |

Kullanıcının yazdığı `from:`, `in:`, `before:`, `after:` ve `has:file` süzgeç sözdizimini (plan §3.5.2; `has:` M4'te) istemci
çekirdeği ayrıştırıp bu parametrelere çevirir (adı kimliğe dizinle, yerel tarihi ana yerel saat diliminde); tel sözdizimi ayrıştırmaz.

**Sorgu metni** (P10). `q` bir sorgu dili değildir:

- Çift tırnak (`"`, U+0022) arasındaki metin bir **öbek**tir; kapanmayan tırnak `q`'nun sonunda kapanmış sayılır. Öbeklerin
  dışındaki ve içindeki metin Unicode boşluklarından bölünür; her parça bir **terim**dir (öbeğin içindeki terimler sırasıyla ve
  yan yana eşleşir). Terimlerin toplamı en çok 16'dır; boş öbek ve boş parça sayılmaz. Hiç terimi olmayan `q` boş sayılır.
- İşleçler (`AND`, `OR`, `NOT`, `+`, `-`, parantez), joker (`*`, `?`), bulanık (`~`), düzenli ifade (`/…/`), alan (`ad:değer`)
  ve kaçış sözdizimi **yorumlanmaz**: bu karakterler metnin parçasıdır ve indeksin çözümleyicisinden geçer (K9 kutusu). Bir
  istemci süzgeci `q`'da kalmışsa (ör. `from:ali`) düz metindir.
- Yazım toleransını sunucu seçer; bir terimin genişlemesi sınırlıdır (sınırın değeri K9 kutusundadır).

**İmleç** istemciden geldiği için güvenilmez girdidir. `nextCursor`, arama düğümünün ürettiği opak baytların dolgusuz
base64url biçimidir. `api` düğümü yalnız biçimini denetler (base64url, en çok 1.024 karakter; değilse `400`) ve baytları arama
düğümüne olduğu gibi verir; arama düğümü ayrıştırmayı sınırlar ve bozuk ya da başka bir sorguya ait imleci reddeder (`api` düğümü
`400 bad_request` döner). İmleç `q`, `from`, `after`, `before` ve `has`'a bağlıdır: bunlardan biri değişmişse imleç başka bir
sorgunundur (`has`'sız sorgunun imleci M4'ten önceki baytlarının aynısıdır).
`in`'e ve `limit`'e bağlı değildir (`in` yalnız kapsamı daraltır; `in` değişince imleç reddedilmez, sonraki sayfa yeni kapsamda
aynı yerden sürer; `docs/m3-plan.md` P20 (z)). İmleç yetki taşımaz: kapsam her sayfada SQL'den yeniden okunur, sahte bir imleç
kapsamın dışına çıkamaz.

**Kapsam sınırı.** Bir istekte arama düğümüne en çok 20.000 konuşma kapsamı gider (arama hizmetinin ileti boyutu buna göre açıkça
ayarlanır, `mesh.proto`). `in` süzgeci olmayan ve 20.000'den çok üyeliği olan kullanıcının araması `422 limit_exceeded` alır
(`docs/m3-plan.md` P20 (ec): sınırın üstünde yanıt süresi tutulamıyor; böyle bir hesap aramasını bir konuşmaya daraltır).

Yanıt:

```json
{"results": [{"messageId": "…", "conversationId": "…", "seq": "42", "senderId": "…", "createdAt": "…", "parentId": "…",
  "snippet": "… görüşme notları …", "highlights": [{"start": 2, "end": 9}],
  "attachments": [{"name": "rapor_2024.final.xlsx", "mediaType": "…", "size": "5120", "highlights": [{"start": 11, "end": 16}]}]}],
 "nextCursor": "…"}
```

- `snippet` mesaj gövdesinin indeksteki ham metninden bir parçadır (en çok 200 UTF-16 birimi; nasıl seçildiği K9 kutusundadır;
  Markdown çizilmez); istemci onu düz
  metin olarak gösterir, tam `<@kimlik>` belirteçlerini adla ve `<@everyone>`'ı herkese seslenme sözcüğüyle çizebilir ve biçim işaretlerini (kalın, eğik, üstü çizili, kod,
  alıntı ve liste işaretleri, bağlantının adresi) göstermeyebilir; pencerenin kestiği yarım işaret de gösterilmez. `highlights` `snippet` içinde UTF-16 birimiyle `[start,
  end)` aralıklarıdır, artan ve çakışmasız. `parentId` yalnız yanıtlarda vardır.
- `attachments` (M4, T15) yalnız eki olan mesajın sonucunda vardır (metin mesajının sonucunda alan hiç yazılmaz): mesajın
  dosyaları konum sırasıyla, her biri adı (`name`), türü (`mediaType`) ve boyutuyla (`size`, int64 dizgesi) ve adında sorguyla
  eşleşen sözcüklerin aralıklarıyla (`highlights`: `name` içinde UTF-16 birimiyle `[start, end)`, artan ve çakışmasız, `snippet`'in
  kuralıyla; hiçbiri eşleşmediyse boş dizi). Tarama durumu taşımaz (zaman çizelgesi gösterir): zararlı, taranamadı ya da
  taranmadı biten dosyanın mesajı da öteki mesajlar gibi bulunur (kaydı ve adı konuşmada da görünür). Açıklamasız dosya
  mesajının `snippet`'i boştur. Silinen mesajın adları gövdesiyle birlikte indeksten çıkar; açıklaması düzenlenen dosya
  mesajının belgesi adlarıyla yeniden kurulur.
- **Sıra** (ilk başarısız adımın yanıtı döner): biçim (`from`/`in` geçersiz kimlik, zaman biçimi, `has` `file` değil, `limit`
  aralığı, `cursor` biçimi, `q` boş ve hiçbir süzgeç yok; `has=file` bir süzgeçtir) → `400 bad_request`; `q` uzunluğu, terim sayısı ya da `from` sayısı → `422`; arama
  bütçesi → `429`; `in` var ve çağıran o konuşmanın üyesi değil ya da konuşma yok → `404 not_found`; yetki okuması (`in` yok ve
  üyelik sayısı 20.000'i aşıyor → `422`); arama düğümü: imleci reddetti → `400 bad_request`, hazır arama düğümü yok ya da hiçbiri
  yanıt vermedi → `503 unavailable`; yanıt.
- **Yetki**: `api` düğümü kullanıcının konuşmalarını ve görünürlük sınırlarını her sorguda SQL'den okur (`/sync`'in okuduğu indeks)
  ve sorguyla birlikte arama düğümüne verir; süzme indeksin içinde, konuşma ve `seq` sınırı üzerinden yapılır. Önbelleğe alınmış
  üyelikle içerik döndürülmez. Sonuçta yalnız çağıranın bugünkü üyeliklerinde ve görünürlüğünde olan mesajlar vardır.
  Görünürlüğün üst sınırı da vardır: `seq`'i, bu yetki okumasında konuşmanın son `seq`'inden büyük olan mesaj (okumadan sonra
  gönderilmiş) o istekte görünmez; arama düğümü ayrıca henüz aranabilir kılmadığı mesajı (konuşmada uyguladığı en büyük
  `seq`'in üstünü ve onun altında henüz almadığı `seq`'leri) o istekte dışarıda bırakır (aşağıdaki gecikmenin parçasıdır);
  eksik bir `seq` konuşmanın daha yeni mesajlarını saklamaz. Sonraki sorgu onları görür.
- **Gecikme**: indeks SQL'in bir önbelleğidir; yeni, düzenlenen ya da silinen mesaj indekse ölçülen gecikmeyle yansır
  (`docs/m3-plan.md` §1.3 madde 4). Bu sürede sonuç silinmiş bir mesajı ya da eski metni gösterebilir; istemci sonuca tıklayınca
  mesajı olağan yoldan (geçmiş sayfası) okur ve güncel hâlini gösterir.
- İstemci sonuçları ve sayfaları sunucunun verdiği sırayla gösterir; arama sonuçları sync durumunun parçası değildir.

> **K9 — eşleşme ve sıralama** (`docs/m3-plan.md` K9 (a), P20 (x)–(z); arama indeksinin kodu bu kutuyla aynıdır, değişikliği
> kutunun değişikliğidir).
>
> - **Çözümleme.** Gövde de sorgu terimi de aynı zincirden geçer: Unicode sözcük sınırlarından bölme, Türkçe küçük harf (`I` → `ı`,
>   `İ` → `i`), sonra ASCII katlama (`ı` → `i`, `ş` → `s`, `ğ` → `g`, `ö` → `o`, `ü` → `u`, `ç` → `c`, …). Bunun sonucu bir
>   sözcüğün **tam biçimi**dir: "Görüşme", "görüşme", "gorusme" ve "GÖRÜŞME" aynı tam biçimdir. Tam biçimden ekler atılınca **kök**
>   kalır ("toplantıda", "toplantılar" → "toplanti"). Ek atma, ürüne gömülü korunan kök listesindeki bir sözcükte durur ve onun
>   altına inmez; fiil ekleri yalnız listedeki bir fiil köküne kadar atılır ("vardiya" "var"a, "kredi" "kre"ye inmez). Listenin
>   tanımadığı sözcükte yalnız ad ekleri atılır. Kök kuralı ya da liste değişirse indeks yeniden kurulur (indeks biçimi değişir).
> - **Dosya adları** (M4, T15). Dosya mesajının eklerinin adları gövdenin (açıklamanın) ardından aynı zincirden geçer; önce
>   adın her noktalama, ayırıcı ve denetim karakteri ile matematik, para ve değiştirici simgesi boşluk olur (Unicode sözcük
>   sınırları `_`, `.`, `:`, `'`, `,` gibi karakterleri sözcüğün içinde tutar; adda bunlar ayırır): `rapor_2024.final.xlsx`
>   `rapor`, `2024`, `final` ve `xlsx` ile bulunur. Sorgu terimi kesilmez; bu yüzden ad, bir kişinin yazabileceği
>   biçimleriyle de aynı zincirden geçer. Adın *parçaları* boşluk olan karakterlerin arasında kalanlardır; *biçim*, bir
>   parçanın başında başlayıp bir parçanın sonunda biten alt dizgidir. Kesilmiş addan sonra yazılan biçimler, sırayla: adın
>   tamamı; son uzantısı olmadan ad (son parçanın hemen önünde `.` varsa); yalnız birleştiricilerle ayrılan her parça
>   dizisinin içinde (soldan sağa; başlangıca, sonra uzunluğa göre) iki ve daha çok parçalı her biçim (dizi en çok 6
>   parçaysa; daha uzunsa yalnız dizinin başında başlayan ya da sonunda biten biçimler). *Birleştiriciler*, zincirin sözcük
>   bölücüsünün iki parça arasında sözcüğün içinde tuttuğu karakterlerdir: `_` ve öteki bağlayıcı noktalama; `.`, `'` ve
>   tipografik kesme işaretleri (U+2018, U+2019); harfler arasında `:` ve `·`; rakamlar arasında `,` ve `;`; İbranice harfler
>   arasında `"`; Unicode'un bu sınıflardaki benzerleri (tam liste koddadır ve bölücüye karşı test edilir). Bir şey katmayan
>   biçim yazılmaz: sözcükleri kesilmiş adın aynı yerdeki sözcükleriyle aynıysa ya da daha önce yazılmış bir biçimle aynı
>   dizgiyse (adın tamamı da böyleyse yazılmaz). Ad başına kesilmiş ad ve adın tamamı dışında en çok 16 biçim yazılır
>   ve zincir ad başına en çok 34 kez çalışır (kesilmiş ad ve adın tamamı dahil); bir şey katmayacağı kesin olan biçim için
>   çalışmaz (ilk parçası Latin harf ya da rakamla başlıyorsa ve parçaları arasındaki her boşluğun iki yanı Latin harf ya
>   da rakamken adın tamamının hiçbir sözcüğü o boşluğa uzanmıyorsa). Böylece
>   `ik_izin_formu.docx` `ik_izin_formu`, `izin_formu`, `izin_formu.docx`, `formu.docx` ve `ik_izin` ile; `rapor_2024.final.xlsx`
>   `rapor_2024.final.xlsx`, `rapor_2024`, `rapor_2024.final`, `2024.final.xlsx` ve `final.xlsx` ile; `proje_rapor.pdf`
>   `proje_rapor` ve `rapor.pdf` ile bulunur. Kalan sınır: bir sözcüğün parçası (`rapor`un yarısı) burada da yalnız yazım
>   toleransıyla bulunur; bir birleşik diziden ötekine geçen tırnaklı öbek ya da çözümleyicinin böldüğü bir terim
>   (örneğin tireden bölünen) adı yalnız adın tamamının, uzantısız adın ya da kesilmiş adın sözcükleri yan yana duruyorsa
>   bulur (`"izin_formu ozet.pdf"` `ik_izin_formu ozet.pdf`'yi, `izin_formu-ozet.pdf` `ik_izin_formu-ozet.pdf`'yi bulmaz;
>   `"ik_izin_formu ozet.pdf"` ve `"formu ozet"` bulur); 16 sınırının ya da 34 çalışmanın ötesindeki ve 6 parçadan uzun bir
>   dizinin ortasındaki biçimler yazılmaz (`a_b_c_d_e_f_g.txt` `c_d` ile, `a_b_c_d_e_f g_h_i_j_k_l.txt` `g_h` ile bulunmaz). Eşleşme, yazım toleransı ve sınıflar gövdedekiyle aynıdır (bir
>   terim gövdede ya da bir adda eşleşebilir); öbek ve yan yanalık açıklamadan bir ada, bir addan ötekine ya da bir adın bir
>   biçiminden ötekine geçmez (bir biçimin içinde geçer: `"2024 final"`).
> - **Eşleşme.** Her terim eşleşmelidir (VE). Tek sözcüklük terim bir mesajla tam biçimiyle ya da köküyle eşleşir. Çözümleyicinin
>   böldüğü bir terim (ör. `ön-ek`) ve tırnaklı öbek, sözcükleri yan yana ve sırayla geçen mesajla eşleşir (her sözcük tam
>   biçimiyle ya da köküyle). **Tırnaklı tek sözcük** yalnız tam biçimiyle eşleşir: kökle ve yazım toleransıyla eşleşmez. Hiç
>   sözcük kalmayan terim (yalnız noktalama) yok sayılır; hiçbir terimden sözcük kalmazsa sonuç boştur.
> - **Yazım toleransı** yalnız ilk sayfada (`cursor` yok), `q` varken ve katı eşleşme `limit`'ten az sonuç verdiyse denenir:
>   tırnaksız, tek sözcüklük ve kökü en az 4 harf olan her terim, indeksin kökleri arasında ilk harfi aynı olan ve en çok 1
>   düzeltme (kök 8 ve daha uzunsa 2; yer değiştiren iki harf tek düzeltmedir) uzaktaki köklere genişler; her terimde en çok 256
>   aday incelenir ve bütün indeksteki belge sayısı en büyük olan en çok 8'i alınır (eşitlikte sözcük sırası). Seçenekler
>   indeksin tamamından seçilir (çağıranın okuyamadığı konuşmalar dahil: başkalarının yazım hataları yerine gerçek sözcükler
>   gelsin diye); sonuçlar yine yalnız çağıranın kapsamından gelir. Toleranslı liste katı sonuçların hepsini de içerir ve ilk
>   sayfanın yerine geçer; sonraki sayfaları imleçle toleranslı sürer ve seçenekler her sayfada yeniden hesaplanır (bu yüzden
>   sayfalar arasında değişebilir). Öbekte ve tırnaklı sözcükte tolerans yoktur. Kökünde rakam bulunan terim (`4712`, `f5101`,
>   `v2beta`) bir kimliktir ve toleransa hiç genişlemez: yalnız tam biçimiyle ya da köküyle eşleşir. Sekizden çok
>   terimli sorguda yazım toleransı hiç denenmez (her terim sayılır; tırnaklı öbek tek terimdir).
> - **Sıra** (K9 (a)). Önce `createdAt`'in **UTC günü** yeniden eskiye (istek saat dilimi taşımaz: UTC+3'te yerel 00.00–03.00 bir
>   önceki günle sıralanır); aynı gün içinde önce bütün terimleri tam biçimiyle eşleşenler, sonra kökle eşleşenler, sonra yazım
>   toleransıyla eşleşenler; bunların içinde `createdAt` yeniden eskiye; son eşitlikte mesaj kimliği (sabit bir toplam sıra).
>   `q`'suz (yalnız süzgeçli) aramada her sonuç tam sayılır: yeniden eskiye. Bir sonucun sınıfı gövdesi ve adları birlikte
>   eşleşerek belirlenir.
> - **`nextCursor`** bu sıradaki son döndürülen sonucun yerini adlar; sonraki sayfa o yerden sonrakilerdir. Sonuç kalmadıysa
>   `nextCursor` yoktur. İki sayfa arasında düzenlenen bir mesaj eşleşme sınıfını değiştirirse (tam ↔ kök) imlecin öte yanına
>   geçebilir: sonraki sayfada yinelenebilir ya da hiç görünmeyebilir.
> - **`snippet`.** Gövde en çok 200 UTF-16 birimiyse gövdenin tamamıdır. Daha uzunsa 200 birimlik bir penceredir: ilk vurgudan 40
>   birim önce başlar (vurgu yoksa gövdenin başında), gövdenin sonu pencereye sığmıyorsa pencere 200 birimi doldurmak için daha
>   önce başlar; vekil çifti bölünmez. `highlights` pencerenin içinde tam biçimi, kökü ya da toleranslı seçeneği sorgunun bir
>   sözcüğüyle eşleşen sözcüklerdir (tırnaklı tek sözcükte yalnız tam biçim). Toleranslı seçenek yalnız yazım toleransıyla
>   eşleşmiş sonuçta vurgulanır; tam biçimiyle ya da köküyle eşleşen sonuç sorgunun yalnız kendi sözcüklerini ve köklerini vurgular.
>   Bir dosyanın `highlights`'ı adının tamamında (en çok 100 birim, pencere yok) aynı kuralla, adın yazılan her biçiminin
>   sözcüklerinde işaretlenir (bir sözcüğün addaki yeri, biçimi yazılırken bilinir); örtüşen ya da bitişen aralıklar birleşir, aralıklar artan sıradadır ve örtüşmez
>   (`final final.xlsx` sorgusu `rapor_2024.final.xlsx` adında tek aralık verir: 11–21).

### Kayıp denetimi özeti (T12)

`GET /api/v1/conversations/{id}/audit?fromSeq=A&toSeq=B` (`1 ≤ A ≤ B`, `B − A + 1 ≤ 1.000`). Yanıt `{"fromSeq": "A", "toSeq":
"B'", "lastRev": "R", "count": n, "digest": "<64 küçük onaltılık>"}`; `B' = min(B, lastSeq)`, `B' < A` ise `count` 0 ve `digest`
boş girdinin özetidir; `R` konuşmanın `lastRev`'idir (hiç değişiklik yoksa `"0"`; M2'nin `/sync` `lastRev`'i gibi görünürlükten
bağımsız). Özet: çağıranın görünürlüğündeki, `A ≤ seq ≤ B'` olan her mesaj için `seq` artan sırayla
`"<seq>:<kanonik id>:<rev>\n"` satırları, UTF-8, SHA-256, küçük onaltılık. Açık köşeler: `seq` ve `rev` başında sıfır olmayan
ondalık; kanonik id küçük harfli, tireli 36 karakter; hiç değişmemiş mesajda `rev` 0; silinmiş mesaj satırını silmenin `rev`'iyle
taşır (gövdesi yoktur ama yeri vardır); çağıranın görünürlüğü dışındaki (`seq < visibleFromSeq`) mesajın satırı yoktur, bu yüzden
satırların `seq`'leri ardışık olmayabilir; son satır da `\n` ile biter; satır yoksa özet boş girdinin SHA-256'sıdır. Ortak test
vektörleri `api/fixtures/audit/digest_vectors.json`'dadır (her uygulama formülünü onunla sınar). `count` bu satırların sayısıdır. Üyelik, görünürlük, `lastSeq`, `lastRev` ve okuma tek ifadededir (aynı anlık görüntü). Sıra (`docs/m3-plan.md` P19 (c)): biçim ve
aralık → `400`; bütçe → `429` (üye olmayanın isteği de bütçeye girer; hiçbir şey sızmaz); sonra üyelik, görünürlük ve okuma tek
ifadede: konuşma yok ya da üye değil → `404`; değilse `200`. Bütçe düğüm başına bellekte tutulan, kullanıcı başına günlük bir
kovadır (P19 (d)); yaklaşıktır: birden çok `api` düğümünde etkin sınır düğüm sayısıyla çarpılır, yeniden başlatma kovayı
doldurur. `loss_audits`'teki istek sayısı rapor içindir, sınırı o uygulamaz.

İstemci (kayıp kararı yalnız yetiştiğinde verilir): aynı özeti yerel deposunun `(H, W]` içindeki `[A, B']` aralığı için
hesaplar ve yalnız şu dördü birlikte doğruyken karşılaştırır: `W ≥ B'`, `[A, B']` içinde açık `seq` deliği yok, `Wr ≥ R` ve
`[A, B']` içinde tutulan hiçbir mesajın `rev`'i `R`'den büyük değil (büyükse istemci özetin anlık görüntüsünden ileridedir). İlk
üçünden biri sağlanmıyorsa ya da fark varsa önce olağan doldurmayı yapar (`afterSeq` ve `sinceRev` sayfaları, "İstemcinin
imleçleri" kural 4) ve aynı aralığı **bir kez** yeniden ister; yalnız bu ikinci denetimde de süren farkı bildirir. Yalnız dördüncü koşul sağlanmıyorsa arada doldurma yapmadan
aynı aralığı yeniden ister, bir koşuda konuşma başına en çok **iki kez** daha. Yetişmişken çıkan fark, ilk yanıttan sonra yola çıkan
bir `/sync`'ten sonra yeniden karşılaştırılır (görünürlük sınırını istemci yalnız `/sync`'ten öğrenir; bu `/sync` özet
bütçesine girmez). Karara bağlanamayan fark (karşılaştırılabilir yanıt gelmedi, ikinci denetimin isteği başarısız oldu ya da
bütçeye takıldı, ya da istemci artık yetişmiş değildi) **ne bildirilir ne denetlenmiş sayılır**: koşu `audit_completed`
göndermez, istemci konuşmayı kararsız olarak saklar ve aralık `(H, W]` içinde kaldıkça sonraki bir koşuda karara bağlar. Görülmüş
bir farkın aralığı `/sync` ile sıfırlanmadan `(H, W]` dışına çıktıysa (500'den büyük deliğin atlanması) fark, bir `/sync`'ten sonra,
karara bağlanamayan bir uyuşmazlık olarak kendi iletisiyle bir kez bildirilir, sayıma girer ve kapanır. Bir `audit_mismatch` bildirimi
sunucuya ulaşmadıysa o koşu `audit_completed` göndermez; sonraki koşu ikisini de gönderir. Fark ve sonuç istemci hata raporuyla bildirilir
(`docs/m3-plan.md` T12; raporun biçimi işletim sözleşmesindedir). Akışlar özetin değerini `{{audit:…}}` yer tutucusuyla
denetler ("M3 ekleri"); istemcinin "yalnız yetiştiğinde karşılaştır" kuralını yakınsama özellik testi kanıtlar.

**Duyuru** (`Welcome.limits.lossAuditEnabled`). Denetim bir pilot özelliğidir ve düğüm seçeneğiyle açılır
(`Yanki:Operations:LossAuditEnabled`, varsayılanı kapalı). Seçeneği açık olan düzeyi 3 düğüm her `Welcome`'da
`lossAuditEnabled: true` duyurur; kapalıysa alan yoktur (`false`), bu yüzden kapalı düğümün `Welcome`'ı alan eklenmeden önceki
baytların aynısıdır. İstemci denetimi yalnız aldığı **en son** `Welcome` `featureLevel ≥ 3` ile birlikte `lossAuditEnabled: true`
taşıdıysa koşar; değilse özet ucunu çağırmaz ve ne `audit_mismatch` ne bitirme bildirimi (`audit_completed`) gönderir. Değer
özellik düzeyinden farklı olarak saklanmaz: istemci onu sürecin (bir sayfa yüklemesinin) ömrü boyunca son `Welcome`'dan alır, o
sürecin ilk `Welcome`'ına kadar `false` sayar; her yeni `Welcome` onu değiştirir (bekleyen denetim bağlantıyı bekler, hiçbir
şey kaybolmaz; saklanan bir "açık" seçeneği kapatılmış düğümü denetlerdi). Sunucunun davranışı duyurudan bağımsızdır: özet ucu
ve bitirme bildirimi her düğümde yukarıdaki gibi yanıtlanır (alanı tanımayan eski istemci ya da betik için); seçenek kapalıyken
düğüm hiçbir şey kaydetmez. Alanı tanımayan eski istemci onu yok sayar ve eskisi gibi denetler; alanı göndermeyen eski düğümde
yeni istemci denetlemez. Denetim koşusu iptal edildiyse (istemci durduruldu) bitirme bildirimi gönderilmez.

### Mesh (M3)

- **Sürüm ve özellik düzeyi** (P1, "Duyuru ve sürüm uyumu (T8)"). `NodeHello.mesh_version` 1 kalır: farklı olan peer M2'deki gibi
  reddedilir ve yalnız eski bir düğümün güvenle okuyamayacağı bir değişiklik onu artırır. `NodeHello.feature_level` düğümün
  özellik düzeyidir (M3 düğümü 3 gönderir; M2 düğümünde alan yoktur, 0). M3 düğümü düzeyi 3'ten küçük peer'i `mesh_version`
  uyuşmazlığı gibi reddeder (`NodeHello`'sundan sonra kapatır, sürüm hatası olarak loglar, neden `feature_level`); böylece M2 ve
  M3 düğümleri aynı mesh'te çalışmaz. Düzeyi 3'ten büyük peer reddedilmez: ilke gereği o peer, yaşayan bütün düğümler desteklemeden
  kendi düzeyini açmaz (düzeneği M7'dedir).
- **Bilinmeyen olay türü.** Alıcı, tanımadığı `EventKind`'ı taşıyan `Publish`'in `link_seq`'ini olağan biçimde işler (boşluk
  değildir) ve teslim etmeden atar. Düğüm her türü her peer'e gönderir. Kural sonraki düzeylerin türleri içindir; M3'te bütün
  düğümler aynı türleri tanır.
- **Yeni türler.** `EVENT_KIND_USER_HINT` (kullanıcı kapsamlı, yalnız `user_ids`'e: `OwnReactionsUpdated`, kendi ayarının
  `ConversationUpdated`'ı, alıcının kendi takım üyeliğinin `TeamUpdated`'ı) ve `EVENT_KIND_CONVERSATION_HINT` (konuşma kapsamlı:
  `conversation_id`'nin üyelerine, `members_rev`'le doğrulanan üye önbelleğiyle, ve `user_ids`'e: `ConversationUpdated`; takımın
  kendisi değişince Genel kanal üzerinden `TeamUpdated`). İkisi de sıralayıcıdan ve oynatma kapısından geçmez, `seq`/`rev` 0'dır,
  yakalamanın (T3 i) kapsamında değildir. Çıkış kuyruğundaki sınıfları ("İpuçları (M3)") mesh'te de geçerlidir:
  `OwnReactionsUpdated` ve `ConversationUpdated` kalıcıdır (`link_seq` alır), `TeamUpdated` `ephemeral = true` ile yayınlanır
  (numara tüketmez, dolulukta önce düşer). Thread, düzenleme ve reaksiyon M2'nin `MESSAGE_APPENDED` ve `MESSAGE_CHANGED`
  türleriyle taşınır.
- **Arama hizmeti.** `SearchService.Search` mesh'in dinleyicisinde, aynı karşılıklı TLS izin listesiyle çalışan ayrı bir
  istek/yanıt hizmetidir. `search` rolündeki düğümler `cluster_nodes`'a rolleriyle yazılır ama `MeshService.Stream` açmaz ve kabul
  etmez (yayın akışına katılmaz, yalnız istek hedefidir); `--role all` süreç içinden aynı iletilerle çağırır. `api` düğümü hazır
  bir arama düğümü seçer (adayları `cluster_nodes`'tan, hazır olup olmadıklarını arama düğümlerinin SQL'e yazdığı durum
  satırından, T9); `UNAVAILABLE` ya da süre aşımında öteki hazır düğüme gider (en çok bir kez her düğüme, kendi süresi
  içinde). Hazır olmayan düğüm (imleci değişiklik tablosunun saklama süresinden eski, ya da indeksi yok) sorgu almaz ve sorgu
  gelirse `UNAVAILABLE` döner (T9). İstekteki her konuşma kapsamı görünürlük sınırının yanında konuşmanın aynı ifadede okunan
  son `seq`'ini de taşır (`SearchScope.last_seq`; arama düğümü süzme biçimini onunla seçer ve görünürlüğün üst sınırı olarak
  kullanır, kapsamı genişletmez; 0 "bilinmiyor"dur: üst sınır uygulanmaz); `api` düğümü görünür mesajı olmayan kapsamı isteğe
  koymaz (`docs/m3-plan.md` P18 (f), P20 (dz)–(eb)). Ayrıntılar `mesh.proto`'nun yorumlarındadır.

## M4: dosyalar

Bu bölümden "Dosya yönetimi (M4)"nın sonuna kadarki kurallar M4'ün sözleşmesidir (`docs/m4-plan.md` T1, T5, T6, T8–T14, T16;
sahibin kararları K5, K7, K12 `(Kn)` ile anılır). Çerçeveler ve alanlar `frames.proto`'ya eklemeli olarak girdi; `protoVersion`
1, `mesh_version` 1 kalır; `mesh.proto` değişmez (dosya mesajının olayları M2'nin `MESSAGE_APPENDED` ve `MESSAGE_CHANGED`
türleridir). Yükleme, indirme ve güncelleme yalnız HTTP'dir. M4'ün bir M2 ya da M3 kuralını değiştirdiği her yerde o kuralın
yanında "**M4 değişikliği**" notu bu bölüme gösterir.

### Düzey 4 (T14)

- Düzeyi 4 olan düğüm `Welcome.featureLevel = 4` duyurur ve `Welcome.limits`'in M4 alanlarını doldurur: `maxFileBytes` (alan
  13; dosya sınırı, bayt) ve `unscannedDownloadAllowed` (alan 14; sınır değil, `lossAuditEnabled` gibi yalnız `true` taşınır:
  taranmamış dosya bu düğümden indirilebilir, K5). Düzeyi 3 olan düğüm ikisini de yazmaz; M3 duyurusunun baytları değişmez.
  Düğüm bu iki alanda kendi okuduğu politikayı duyurur; duyurulan değerler en çok 60 sn eskidir (düğümün politikayı 30 sn
  tutan önbelleğinin üstünde duyurunun kendi değerleri en çok 30 sn kullanılır): politika değişikliği bir istemciye,
  değişiklikten en geç 60 sn sonra açtığı ilk bağlantının `Welcome`'ında ulaşır; açık bir bağlantının duyurulan değerleri
  bağlantı boyunca değişmez ("Dosya yönetimi (M4)"). **İstemci bu yüzden eski olabilecek bir duyuruya dayanarak sunucunun
  bugün kabul edebileceği şeyi kendi başına reddetmez**: istek göndermeden yalnız M4'ün tavanını (134.217.728 bayt, "Dosya
  yönetimi (M4)") aşan dosyayı reddeder; duyurulan `maxFileBytes`'ı aşan ama tavanın altında kalan dosya için yükleme açma
  isteğini gönderir (dosyanın baytları gitmez) ve yanıta uyar. `unscannedDownloadAllowed` duyurulmamışken taranmadı durumundaki
  dosya için istemci kendiliğinden hiçbir istek göndermez (önizleme de istemez); kullanıcı açıkça isterse indirmeyi dener
  ("İndirme ve önizleme (T11)", **Deneme**).
- **M4 istekleri**: `attachmentIds` taşıyan `SendMessage`, boş gövdeli `EditMessage`. İstemci bunları yalnız `Welcome`'ı
  `featureLevel ≥ 4` taşıyan bir bağlantıda gönderir; daha düşük duyuran bağlantıda işlem kuyruğunda **geçici olarak** bekler
  (M3'teki kural 6'nın aynısı, "İşlem kuyruğu (T14)"). **M4 HTTP uçları** (yükleme, indirme, önizleme, grup adı): istemci onları
  yalnız aldığı en son `Welcome` `featureLevel ≥ 4` taşıdıysa çağırır (M3'ün "M3 HTTP uçları" kuralı, düzey 4 ile). Güncelleme
  uçları oturumsuzdur ve düzeye bağlı değildir; yönetim uçları paneli açan yöneticinindir.
- Sunucu, düzey 3'te tanımlı bir isteğe yalnız M2 tablosunun kodlarıyla yanıt verir. Yeni kod `ATTACHMENT_REJECTED` yalnız
  `attachmentIds` taşıyan `SendMessage`'a döner ("Duyuru ve sürüm uyumu (T8)": düzeyi N'den sonra tanımlanan kod N düzeyindeki
  isteğe verilmez).
- **Düzey 3 istemci, düzey 4 sunucu.** Sunucu olayı bir kez kodlar: düzey 3 istemci `kind: MESSAGE_KIND_FILE` taşıyan mesajı
  "desteklenmeyen mesaj" yer tutucusuyla gösterir ("Mesaj nesnesinin M3 alanları": M3 bu türü hiç üretmediği için tanımadığı tür
  gibi işlenir), `attachments` alanını bilinmeyen alan olarak yok sayar; açıklamasız dosya mesajının liste satırı ve bildirimi
  düzey 3 sekmede boş metinle çıkar. Kabul edilen bir geçiş durumudur: T1 gereği böyle bir sekme yalnız yenilenene kadar yaşar.
- **Mesh.** Düzeyi 4 olan düğüm düzeyi 4'ün altındaki eşi "Mesh (M3)"teki gibi reddeder (neden `feature_level`): M3 ve M4
  düğümleri aynı mesh'te çalışmaz. M3'ten M4'e kademeli yükseltme yoktur (v1'e kadar bir kümede tek sürüm): yükseltme tek bir
  bakım penceresidir; düğümler birlikte durur, geçiş bir kez çalışır, düğümler yeni yapıyla başlar (`docs/operations.md` §6).
- Akış koşucuları akışın kendi düzeyini duyurur ("M4 ekleri"); düzeyin iki yanda 4'e çıkması (`NodeFeatureLevel.Current`,
  istemcinin düzeyi ve kapısı) `m4-level4`'ün sabit değişikliğidir.

### Dosya mesajı (T10)

**Ek nesnesi** (`yanki.v1.Attachment`, HTTP'de aynı JSON):

| Alan | Anlamı | Sınır |
|---|---|---|
| `id` | yüklemenin kimliği; ekin ve indirme ucunun kimliği de odur | UUID |
| `name` | gönderenin verdiği ad; gösterilir, sunucuda hiçbir zaman yol olarak kullanılmaz | 1–100 UTF-16 birimi; iyi biçimli UTF-16 (eşsiz vekil yok); denetim karakteri (Cc) yok. Biçim karakterleri (Cf) adda kabul edilir; yalnız indirme başlığında `_` ile değiştirilir ("İndirme ve önizleme (T11)"). İstemci daha uzun adı ortasından kısaltır, uzantıyı korur |
| `mediaType` | `type/subtype` | RFC 6838 §4.2 kısıtlı ad karakterleri (`a-z 0-9 ! # $ & - ^ _ . +`, ilk karakter harf ya da rakam), küçük harf, parametresiz, en çok 100; sunucu dönüştürmez, uymayanı reddeder |
| `size` | bayt (`int64` dizge) | 1 – dosya sınırı |
| `width`, `height` | görselin, gönderen istemcinin okuduğu (yönü uygulanmış) piksel boyutları; ikisi birlikte ya da hiç | 1–65.535 |
| `placeholder` | gönderenin hesapladığı blurhash (K12); istemci tuvale çizer | blurhash base83 alfabesi, 1–64 |
| `state` | `AttachmentState`: yoksa (`UNSPECIFIED`) **taranıyor**; `CLEAN`; `HARMFUL`; `FAILED` (taranamadı); `NOT_SCANNED` (taranmadı) | — |
| `hasPreview` | dosyanın temiz ya da taranmadı durumunda biten bir küçük resmi var ve dosyanın kendisi zararlı ya da taranamadı durumunda değil (dosya taranırken de `true` olabilir). Önizleme ucu küçük resmi dosyanın indirmesiyle aynı kurala göre verir: taranmadı durumundaki küçük resmi yalnız politika taranmamış indirmeye izin verdiği sürece (K5, her istekte) | — |

`id`, `name`, `mediaType`, `size`, `width`, `height` ve `placeholder` yükleme açılırken sabitlenir; `state` ve `hasPreview`
sonradan değişebilir. Metin alanlarının üçü de yükleme açılırken doğrulanır ("Yükleme (T8)"); tel üstündeki sınırları sabittir.

**Mesaj nesnesi.** `attachments` (alan 18) dosya mesajının eklerini `SendMessage.attachmentIds` sırasıyla taşır, en çok 10;
`rev` durumunun parçasıdır ("Mesaj nesnesinin M3 alanları"ndaki tabloya eklenir: `rev` durumu evet, silinmiş mesajda yok). Ekli
mesajın türü `MESSAGE_KIND_FILE`'dır; gövdesi isteğe bağlı açıklamadır (boş olabilir).

**Durumların anlamı** (T8, T13, K5). Tamamlamadan sonra çalışan iş eki şu durumlardan birinde bitirir: **temiz** (geçerli
tarayıcı kanıtı olan düğümde tarandı, tehdit yok); **zararlı** (tarayıcı tehdit buldu, düğümün geçerli kanıtı olsun olmasın,
ya da dosya sistemi içeriği virüslü diye reddetti; içerik silinir, kayıt ve denetim satırı kalır, K7); **taranamadı** (tarayıcı
hata verdi ve denemeler bitti, düğümün geçerli kanıtı olsun olmasın, ya da belirlenen sürede bitmedi, iş ölü kutusuna düştü,
içerik pay ulaşılabilirken paydan kayboldu, **ya da** bir parçanın baytları SQL'deki SHA-256'sıyla uyuşmadı); **taranmadı**
(tarama kapalı, kayıtlı sağlayıcı yok, ya da düğümün geçerli tarayıcı kanıtı yokken tarayıcı bir şey bulmadı). İndirme
yalnız temiz dosyada ve, yönetici "taranmadan indirilebilir" ayarını açtıysa, taranmadı durumundaki dosyada mümkündür (K5); bu
dosyalar her yerde taranmadı olarak işaretli görünür. Zararlı ve taranamadı durumundaki dosya hiç kimseye, gönderen dahil, hiçbir
yoldan verilmez.

**Çerçeveye sığma** (T10). Eklerin sınırları çerçeve formülüne en kötü durum terimi olarak girer:
`64 + n·(256 + 6·ad + tür + yer tutucu)`, `ad` 100, `tür` 100, `yer tutucu` 64 ile ek başına 1.020 bayt, on ek için 10.264 bayt
(`MessageStateSize.AttachmentListBytes`). Gönderim adım 2'de bu terimi istekteki kimlik sayısıyla sınıra ekler; düzenleme,
tepki ve tarama sonucunun yazımı mesajın ek sayısıyla aynı terimi birim olarak (`AttachmentUnits`) gövde ve `metadata`
birimlerine ekler. Eksiz mesaj M3'teki gibi ölçülür. Formül tektir ve en kötü mesajı (M3'ün en kötü durumu ve her alfabenin en
pahalı karakteriyle doldurulmuş on ek) kuran test onu sabitler.

**Silme.** Silinen mesaj ek taşımaz: silme `attachments`'ı da boşaltır ("Mesaj nesnesinin M3 alanları"ndaki boşaltılan
alanlara eklenir). Silinmiş mesajın dosyası ve önizlemesi hiçbir yoldan verilmez; blobu temizlik işi siler. Eklerin mesaja
bağı kalır: silinmiş mesajın eki başka bir mesaja bağlanamaz.

**Düzenleme.** Dosya mesajının açıklaması düzenlenebilir ve boşaltılabilir; ekler düzenlemeyle hiçbir zaman değişmez. Boş gövde
kuralı yalnız `MESSAGE_KIND_FILE` türünde gevşer ("Düzenleme (M4)").

**Zamanlama.** Mesaj tarama bitmeden gönderilebilir ve "taranıyor" görünür. Gönderimden önce zararlı bulunmuş ya da süresi geçmiş
yükleme gönderimde reddedilir; taranamadı ya da taranmadı durumundaki tamamlanmış yükleme gönderilebilir (durumuyla görünür).
Gönderimden sonraki sonuç yalnız mesajın durumudur (yeni `rev`, `MessageChanged`).

### Gönderim (M4)

**M4 değişikliği** ("Gönderim (M3)"): `attachmentIds` taşıyan `SendMessage`'ın sırası şöyledir (ilk başarısız adımın yanıtı döner;
M3 adımları değişmeden durur):

1. **Çerçeve** (M3) + `attachmentIds`'in her öğesi geçerli UUID, liste yinelenen kimlik içermiyor (kanonik biçimde
   karşılaştırılır) ve en çok 10 öğe; `body` boş olabilir ama yalnız liste boş değilse (ek yokken boş gövde M2'deki gibi
   `INVALID_FRAME`) → değilse `Error{INVALID_FRAME, rid}`. On sabit bir sözleşme sınırıdır (K7, ayarlanmaz); uyumlu istemci
   onu yüklemeden önce reddeder.
2. **Boyut** (M3) + olayın üst sınırı ekler için `AttachmentListBytes(n)`'i de içerir → `LIMIT_EXCEEDED`.
3. **Hız** (M2).
4. **Tekrar** (M2): aynı gönderenin aynı `clientMsgId`'li mesajı varsa özgün yanıt döner; tekrarın `attachmentIds`'i, gövdesi
   gibi, **yok sayılır** (özgün kazanır; ekler denetlenmez). Bu yüzden ack'i kaybolmuş bir gönderimin yinelemesi "ek zaten bağlı"
   hatası almaz.
5. **Üyelik** ve konuşma başına bütçe (M2).
6. **Kök** (M3), 7. **Herkese seslenme yetkisi** (M3).
8. **Ekler** (yeni): yazma partisinde, konuşma satırının kilidi tutulurken, her ek kendi satırının kilidi altında okunur. Her
   ek için: kimlik bu gönderenin bir dosya yüklemesidir (küçük resim değil), bu konuşmanındır, tamamlanmıştır, hiçbir mesaja
   bağlı değildir, zararlı bulunmamıştır ve süresi geçmemiştir; biri tutmazsa → `Error{ATTACHMENT_REJECTED, rid}`. Ret kalıcıdır,
   `seq` harcanmaz, harcanmış konuşma başına bütçe geri verilmez (öteki M3 retleri gibi). Tek kod bilerek kullanılır: başkasının
   yüklemesi ile var olmayan yükleme ayırt edilemez (varlık sızmaz). Gönderen nedeni kendi yüklemelerinde `GET
   /api/v1/uploads/{id}`'den okur (tamamlanmamış, bağlı, durum, `410`, `404`).
9. **Arşiv** (M3 adım 8; denetim `seq` ayıran `UPDATE`'in koşulunda kalır).
10. **Yazma**: yeni `seq`; mesajın türü `MESSAGE_KIND_FILE`; her ek aynı transaction'da mesaja bağlanır; olay her ekin adım 8'de
    kilidi altında okunan durumunu taşır. Yanıt `Ack{rid, id, seq, createdAt}`, ardından `MessageAppended` (ekleriyle).

`attachmentIds` taşımayan gönderim M3'e göre hiçbir ek ifade çalıştırmaz.

**Kilit sırası** (T10; "Takımlar ve kanallar", Kilit sırası'na eklenir): `teams` → `conversations` → `conversation_members` →
`attachments`. Dosya mesajının iki yazarı da konuşma satırını önce kilitler: gönderim (yukarıda) ve tarama sonucunun yazımı.
Hiçbir yol bir ek satırını kilitledikten sonra konuşma satırını kilitlemez.

**Tarama sonucunun yazımı** (T10, T13). Sonucu yazan iş önce ekin konuşmasının satırını kilitler, ekin bağını ondan sonra okur:
ek bir mesaja bağlıysa ve mesaj silinmemişse yeni bir `rev` alınır, ek satırı ve mesajın durumu yazılır ve bir `MessageChanged`
(güncel hâl, ekleriyle) her üyeye gider; bağlı değilse yalnız ek satırı yazılır (durum gönderimde mesaja girer). Silinmiş mesaja
`rev` harcanmaz: yalnız ek satırı yazılır. Küçük resmin sonucu dosyanın `hasPreview`'ını aynı kurala göre değiştirir (dosyanın
konuşması kilitlenir, dosya bağlıysa ve mesaj silinmemişse yeni `rev`). Değişiklik yapmayan sonuç `rev` almaz.

**Yayın** (T10). `rev`'i yazan tarama işidir; olayı yayına katılan (`api` rolündeki) bir düğüm yayınlar. Sonucu yazan işlem her
`rev` ile bir yayın işi de yazar. `api` rolünü de taşıyan düğüm kendi yazdığı sonucu hemen yayınlar ve işi tamamlar; yalnız `worker`
taşıyan düğümün sonucunu bir `api` düğümü o işten yayınlar (olay o iş yayınladığında gider; gecikmesini istemcinin uzlaşması zaten
kapatır: `rev` SQL'dedir). Aynı `rev` nadiren iki kez gelebilir (iş, doğrudan yayın tamamlamadan önce alınmışsa); istemci ikincisini
`rev` kuralıyla yok sayar. `yanki doctor` hangi düğümün taradığını ve yayınladığını söyler.

### Düzenleme (M4)

**M4 değişikliği** ("Düzenleme (T2)"): adım 1 boş `body`'yi `INVALID_FRAME` saymaz (düzeyi 4 olan düğümde); adım 5'ten sonra
yeni adım **5b**: `body` boş ve mesajın türü `MESSAGE_KIND_FILE` değil → `INVALID_FRAME`. Boş gövdeli düzenleme bir M4 isteğidir
(düzey 3 düğüm onu adım 1'de reddeder). Düzenleme ekleri değiştirmez; adım 11'in sığma denetimi mesajın eklerini
`AttachmentUnits` ile sayar. Tepki de ("Reaksiyon" adım 8) aynı biçimde sayar.

### Yükleme (T8)

Kendi küçük protokolümüzdür (tus değildir). Uçlar oturum ister (M1 kuralları), hata gövdeleri sohbet gövdesidir ("Hata
eşlemesi"; M4'ün kodları "Dosya hata kodları (M4)"). Yolun biçimce geçersiz kimliği var olmayan kimlik gibi `404` alır.

| Uç | Gövde → yanıt |
|---|---|
| `POST /api/v1/uploads` | dosya: `{"conversationId", "name", "mediaType", "size", "width"?, "height"?, "placeholder"?}`; küçük resim: `{"previewOf", "mediaType", "size"}` → `201 {"upload": Yükleme}` |
| `PUT /api/v1/uploads/{id}/parts/{n}` | gövde parçanın baytları (`application/octet-stream`), başlık `Content-Digest: sha-256=:<32 baytın base64'ü>:` (RFC 9530, tam bu biçim) → `204` |
| `GET /api/v1/uploads/{id}` | → `200 {"upload": Yükleme}` |
| `POST /api/v1/uploads/{id}/complete` | → `200 {"upload": Yükleme}` |
| `DELETE /api/v1/uploads/{id}` | → `204` |

**Yükleme nesnesi** (yalnız yükleyene): `{"id", "conversationId", "mediaType", "size", "partBytes", "receivedParts",
"expiresAt"?, "name"?, "previewOf"?, "completed"?, "bound"?, "attachment"?, "unavailable"?}`. `partBytes` 8 MiB'dır (8.388.608, JSON sayı);
`receivedParts` SQL'e kaydedilmiş parça numaraları, artan (doğrunun kaynağı sunucudur); `expiresAt` yüklemenin düşeceği an
(bağlanınca yoktur); `name` yalnız dosyada, `previewOf` yalnız küçük resimde; `completed` ve `bound` yalnız `true` iken yazılır;
`attachment` tamamlanmış dosyanın, mesajın taşıyacağı ek nesnesidir (durumu ve `hasPreview` dahil); `unavailable` yalnız
durum ucunun yanıtında, tamamlanmamış yüklemede ve yalnız `true` iken yazılır (aşağıda "Pay beklerken").

**Parçalar.** Parça numaraları 1'den başlar; parça sayısı `⌈size / partBytes⌉`'tir; sonuncu dışındaki her parça tam `partBytes`,
sonuncusu kalandır. Parçalar herhangi bir sırada ve paralel gelebilir.

**Açma sırası** (ilk başarısız adımın yanıtı döner): gövde biçimi (JSON nesnesi değil; iki biçimden tam biri değil; ad, tür ya da
yer tutucu kuralına uymuyor; boyutlardan yalnız biri ya da aralık dışı; `size` 1'den küçük ya da tamsayı değil; küçük resmin
türü `image/jpeg`, `image/png`, `image/webp` dışında) → `400 bad_request`; dosya: konuşma yok ya da çağıran üye değil → `404`;
küçük resim: `previewOf` çağıranın bir dosya yüklemesi değil (yok, başkasının, iptal edilmiş ya da kendisi küçük resim) ya da
dosyanın mesajı silinmiş → `404`; küçük resim: dosyanın süresi geçmiş → `410 upload_expired`; konuşma arşivli → `403 forbidden`;
`size` dosya sınırını (küçük resimde 262.144 baytı) aşıyor → `422 limit_exceeded`; adın uzantısı (sondaki nokta ve boşluklar
atılarak son noktadan sonrası, küçük harfle) yasaklı listede → `422 file_type_blocked`; çağıranın bağlanmamış yüklemeleri
(aşağıda "Bağlanmamış yükleme sınırı") 100 ya da onların beyan edilen boyutlarının toplamı ile yeni `size` 4 GiB'ı
(4.294.967.296 bayt) aşıyor → `422 limit_exceeded`; pay ulaşılamıyor → `503 unavailable`; açma → `201`.
Açma idempotent değildir: yanıtı kaybolan açmanın yinelenmesi ikinci bir oturum açar, ilki süresi geçince temizlenir.

**Parça sırası**: yükleme yok, çağıranın değil, iptal edilmiş ya da dosyası gitmiş bir küçük resim (aşağıda "Tamamlama sırası")
→ `404`; süresi geçmiş → `410 upload_expired`; `n` 1 ile parça sayısı arasında değil → `400`; `Content-Digest` yok ya da biçimi tam
yukarıdaki değil → `400`; parça zaten kaydedilmiş → özet aynıysa `204` (hiçbir şey yazılmaz; yanıt SQL'den), değilse `409
conflict`; yükleme tamamlanmış ve parça satırı artık yok (tamamlamadan sonraki iş siler) → gövde işlenmeden `204` (gövdenin
uzunluğu ve özeti denetlenmez, hiçbir şey yazılmaz; durum ucu da her parçayı alınmış sayar); gövdenin uzunluğu parçanınkine eşit değil →
`400` (parça boyutunu aşan gövde çatının `413 limit_exceeded`'ı alabilir); baytların SHA-256'sı başlıktakine eşit değil →
`422 part_digest_mismatch` (hiçbir şey kaydedilmez; istemci parçayı yeniden gönderir); pay ulaşılamıyor → `503`; yazma → `204`.

**Kurallar** (sunucu; T8). Parçalar paydaki tek geçici dosyaya kendi konumlarına yazılır; oturum ve alınan parçalar SQL'dedir,
düğümden bağımsızdır (parçalar ve tamamlama farklı düğümlere düşebilir). Parça yazılır, diske boşaltılır, SQL'e kaydedilir, **ancak
ondan sonra** yanıtlanır. **Kaydedilmiş parça yeniden yazılmaz**: aynı parçanın ikinci gönderimi SQL'den yanıtlanır (yarıda ölen
bir yazar parçayı bozuk bırakabildiği için). Geçici dosyanın hiçbir tutamacı silmeyi paylaşmaz; yerine almadaki paylaşım ihlali
"yeniden dene"dir. Tamlık dosyanın uzunluğundan değil SQL satırlarından okunur. Paydaki anahtar kullanıcının verdiği adı
taşımaz. **Bilinen sınır** (M4): henüz kaydedilmemiş aynı parça iki düğüme farklı baytlarla aynı anda giderse, geçici dosyadaki
aralık kaybedenin baytlarını kazananın özetiyle taşıyabilir; ikinci gönderen `204` ya da `409` alır, tamamlamadan sonraki iş dosyayı
taranamadı (parça uyuşmazlığı) durumunda bitirir. Sonuç hiçbir zaman temiz değildir; uyumlu istemci bir parçayı yinelerken
baytlarını değiştirmez.

**Pay beklerken.** Yanıtı veren düğüm, bildiği pay durumuna göre (son pay denetimi ve dosya çağrılarının bulduğu kesinti,
`docs/operations.md` §13.2) payı erişilemez sayıyorsa durum ucu tamamlanmamış yüklemenin nesnesine `"unavailable": true` yazar:
o düğümde parça ve tamamlama şu an `503 unavailable` alır. Bu yanıt paya bakmaz ve her zamanki tek SQL okumasından başka bir şey
okumaz. **Sunucu dosya alamadığını söylerken istemci dosya baytı göndermez**: bir parçaya ya da tamamlamaya `503 unavailable`
alan istemci aynı isteği yinelemez; geri çekilmenin aralığıyla durumu okur (yaklaşık 1 sn'den başlar, her soruda iki katına
çıkar, azami aralıkta, 30 sn'de kalır; her biri yayılımıyla; bir parça ya da tamamlama geçince yeniden kısa aralıktan başlar:
soru iki tarafa da parça baytı ödetmez, birkaç saniyelik bir kesinti kişiye birkaç saniyede döner, uzun bir kesinti yarım
dakikada bir küçük istektir) ve parçayı ya da
tamamlamayı ancak durum `unavailable` taşımadığında bir kez yeniden gönderir (yanıt parçanın bu arada kaydedilip
kaydedilmediğini de söyler). Bir sürdürmenin (sayfa yenilenmesi, kullanıcının yeniden denemesi, kopan bağlantıdan sonraki durum
okuması) okuduğu durum `unavailable` taşıyorsa istemci hiçbir parça göndermeden aynı biçimde bekler. Durumun "alabilirim"
demesiyle giden bir parça yine `503 unavailable` alırsa (bir an anlaşamayan iki düğüm, gidip gelen pay) bu bir yanılmadır:
istemci parçayı yeniden göndermeden önce en az 2, 4, 8, en çok 16 kez durumu sorar (yanıtları ne olursa olsun sayılır) ve bunlardan
sonraki ilk "alabilirim"de gönderir; uzun bir kesintiden sonra pay dönünce parça böylece ilk "alabilirim"de gider. Bir parça ya da
tamamlama geçince sayı bire döner; başka bir hata (kopan bağlantı) yanılma sayılmaz. Gövdesi olmayan tamamlama katlanmaz: ilk
"alabilirim"de yinelenir ve yanılma sayılmaz. Alan düzey 4'e eklemelidir: onu yazmayan daha eski bir düzey 4 sunucuda her "alabilirim" böyle bir
yanılmadır ve aynı katlama bekleyen bir parçanın gönderimini 16 aralıkta bire indirir; alanı tanımayan istemci onu yok sayar ve
kendi kuralıyla yineler.

**Durgun parça.** Düğüm bir parçanın gövdesini beklerken istemciden **30 saniye** (`FileContract.PartStallTimeout`, ayar
değildir) tek bayt gelmezse isteği keser: yanıt yazılmaz, istek iptal edilir (HTTP/1.1'de bağlantısı kapanır; HTTP/2'de yalnız o
akış `RST_STREAM` ile sıfırlanır, aynı bağlantının öteki istekleri sürer). Yarım parçadan hiçbir şey kaydedilmez; düğümün o
parça için tuttuğu sıra (aynı düğümde aynı parçanın ikinci gönderimi birincisini bekler) boşalır. Paydaki geçici dosyada parçanın
aralığına yazılmış bloklar kalabilir; kaydedilmedikleri için sayılmazlar, parçanın sonraki gönderimi aralığın tamamını baştan yazar
ve ancak sonra kaydeder. Saat yalnız düğüm istemciyi beklerken işler: paya yazarken ya da özet hesaplarken geçen süre sayılmaz
(yavaş pay, yazdığı isteğin istemcisini kesmez), gelen her bayt saati yeniden başlatır (birkaç saniyede bir birkaç bayt gönderen
yavaş hat canlıdır). Sınıra ulaşan bekleme bir saniye sonra yeniden bakılır ve ancak aynı okuma hâlâ bekliyorsa kesilir (bütün
sürecin duraklaması, örneğin çöp toplayıcı, sağlıklı bir isteği kesmesin diye). **HTTP/2'de sınır**: bir bağlantının akışları
bağlantının alma penceresini paylaşır ve düğüm bir akışın baytlarını pencereye ancak o akışın gövdesini okudukça geri verir. O an
gövdesini okumayan akışlar (paya yazan ya da parçanın sırasında bekleyen) aldıkları baytlarla pencereyi tutar; pencere dolarsa aynı
bağlantıda gövdesini bekleyen bir akışa bayt gelmez ve istemcisi canlı olsa da 30 saniye sonra bu kuralla kesilir (istemci parçayı
yeniden gönderir; olay ve sayaç bunu da sayar). Bu, bağlantı penceresi o bağlantıda aynı anda açık parça akışlarının akış
pencerelerinin toplamından küçükken olabilir; düğüm bugün Kestrel'in varsayılanlarıyla çalışır (bağlantı 1 MiB, akış 768 KiB). Kesmenin sebebi: Kestrel'in en düşük gövde hızı bütün
gövdenin ortalamasıdır; ağı sıfırlama olmadan giden istemcinin (ağ değiştiren dizüstü, sessizce düşen yol) dört megabaytı hızla
göndermiş isteği saatlerce yarım okunmuş kalabilir ve parçanın sırasını tutarak istemcinin aynı parçayı yeni bağlantıdan yeniden
gönderişini bekletir. Sırada bekleyen ve kendi istemcisi de gitmiş bir istek, sıra kendisine geçip gövdesini beklemeye başladıktan
30 saniye sonra aynı kuralla kesilir (sırada beklerken saat işlemez: o bekleme istemcinin değil düğümün beklemesidir). Küçük resmin
parçası da aynı yoldan geçer ve aynı kurala uyar. İstemci bunu bir aktarım hatası olarak görür ve aktarım hatasında yaptığını
yapar: durumu okur, eksik parçayı gönderir. **İstemcinin parça isteğinin kendi zaman aşımı yoktur ve bu kuralla gelmez**: tarayıcının
`fetch`'i gövdenin kaç baytının makineden çıktığını göstermez, bu yüzden istemcinin kendi saati yavaş bir hattı ölü bir hattan
ayıramaz ve yavaş hatları keserdi; ölü bir alışverişi tarayıcı (ya da işletim sistemi) kendisi bitirir, düğümün kuralı da sırayı boşaltır.

**Tamamlama sırası**: yükleme yok, çağıranın değil, iptal edilmiş, ya da küçük resim ve dosyasının ne silinmek üzere
işaretlenmemiş eki ne açık oturumu var (dosya iptal edildi ya da süresi geçip temizlendi) → `404`; `410 upload_expired`;
kaydedilmemiş parça var → `409 parts_missing` (istemci durumu okur, eksik
parçaları gönderir); küçük resim ve dosyanın zaten tamamlanmış bir küçük resmi var → `409 conflict`; pay ulaşılamıyor → `503`;
tamamlama → `200`. **Tamamlama yinelenebilir ve dosyayı okumaz**: parçaların tamlığını SQL'den denetler, son anahtarı yerine
almadan önce SQL'e yazar; tamamlanmış oturumda yineleme aynı yanıtı (aynı eki) döndürür; dosyayı yerinde bulan yineleme satırı
bitirir. İçeriği kanıtlayan tamamlamadan sonra (tarama kapalıyken de) çalışan iştir: dosyayı bir kez okur, her parçanın SHA-256'sını
SQL'deki kayıtla karşılaştırır, bütünün SHA-256'sını eke yazar ve tarama açıksa aynı baytları tarayıcıya verir; uyuşmayan parça
eki taranamadı durumunda bitirir. **İçeriği paydan giden yükleme**: pay ulaşılabilirken kaydedilmiş parçaların geçici dosyası
ya da birleşmiş dosya payda yoksa, ya da dosya sistemi onu virüslü diye reddederse (sunucunun gerçek zamanlı koruması), bu
"pay ulaşılamıyor" değildir: yükleme o an sona erer ve artık yoktur; tamamlama (ve sonraki her parça, durum ve tamamlama
isteği) yukarıdaki `404`'ü alır, ek taranamadı (içerik kayboldu) ya da zararlı biter. Pay ulaşılamıyorsa yanıt `503` kalır.

**İptal sırası**: `404`; dosya bir mesaja bağlı, ya da tamamlanmış bir küçük resmin dosyası bir mesaja bağlı → `409 conflict`
(dosya ve önizlemesi mesajla yaşar; mesaj silinir); iptal (oturum, parçalar ve paydaki dosya kaldırılır; süresi geçmiş yüklemenin
iptali de) → `204`. Pay o an ulaşılamıyorsa da yanıt `204`'tür ve yükleme o andan iptal edilmiştir; paydaki içeriğini
sunucu, pay yeniden ulaşılabilir olduktan sonraki ilk temizlik turunda kaldırır. Dosyanın iptali küçük resimlerini de (açık ya da tamamlanmış) iptal eder; bağlanmamış dosyanın tamamlanmış küçük
resminin iptali dosyanın `hasPreview`'ını kapatır. İptal edilmiş yükleme ve iptal edilmiş dosyanın küçük resimleri sonra her
istekte `404` alır.

**Süreler.** Tamamlanmamış oturum açıldıktan **24 saat** sonra düşer; **tamamlanmış ama mesaja bağlanmamış** yükleme tamamlandıktan
**yedi gün** sonra düşer (bekleyen gönderim çevrimdışı kalabilir); bağlanmış yükleme mesajıyla yaşar. Süresi geçmiş yüklemeye her
başvuru adlı kalıcı hatadır: HTTP'de `410 upload_expired`, gönderimde `ATTACHMENT_REJECTED`; temizlendikten sonra `404`.

**Küçük resim** (T9, K12). Gönderen istemci görselin küçük resmini, boyutlarını ve yer tutucusunu üretir; sunucu görsel ve PDF
çözmez. Küçük resim dosyaya `previewOf` ile bağlı ikinci, tek parçalı bir yüklemedir (en çok 262.144 bayt), ayrıca taranır ve
hiçbir zaman bir mesajın eki değildir. Bir dosyanın en çok bir tamamlanmış küçük resmi olur. Dosyanın `hasPreview`'ı küçük resim
**temiz** ya da **taranmadı** bittiğinde `true` olur (dosya zararlı ya da taranamadı değilse; dosya tamamlanmadan biten küçük resmin
bayrağı dosyanın kendi sonucuyla gelir); küçük resim ya da dosya zararlı ya da taranamadı biterse `false` olur (zararlı
dosyanın küçük resmi de zararlı sayılır ve silinir). Taranmadı durumundaki küçük resmi önizleme ucu dosya
gibi K5'e göre verir; bayrak politikaya göre değişmez, böylece izin sonradan açılınca önceden gönderilmiş mesajların önizlemeleri de
gelir (politika değişikliği `rev` almaz).

**Bağlanmamış yükleme sınırı** (T8). Kullanıcı başına sayılanlar: hiçbir mesaja bağlanmamış, iptal edilmemiş ve süresi
geçmemiş yüklemeleri, açık ya da tamamlanmış, dosya ya da küçük resim (küçük resim dosyası bağlanana kadar sayılır). En çok 100
yükleme (`FileContract.MaxUnboundUploadsPerUser`) ve beyan edilen boyutlarının toplamı en çok 4 GiB
(`FileContract.MaxUnboundUploadBytesPerUser`); açma yalnız ikisi de yeni yüklemeyle birlikte tutuyorsa başarılıdır. Bağlanma,
iptal ve süre dolumu yeri boşaltır.

**Hız.** M4'te yükleme uçlarının zamana dayalı hız bütçesi yoktur; bir kullanıcının payda tutabileceği bağlanmamış baytları
yukarıdaki sınır (100 yükleme, 4 GiB), tek bir isteğinkini parça boyutu sınırlar.

### İndirme ve önizleme (T11)

`GET /api/v1/conversations/{id}/attachments/{attachmentId}` (dosya) ve `GET …/attachments/{attachmentId}/preview` (küçük
resim). İkisi de çerezli, aynı kökenden GET'tir (Bearer da kabul edilir; imzalı adres M6'dadır).

**Sıra**: konuşma yok ya da çağıran üye değil → `404`; ek bu konuşmanın değil, bir mesaja bağlı değil, mesajı silinmiş ya da
mesajın `seq`'i çağıranın görünürlük sınırının altında → `404` (aynı gövde; varlık sızmaz); önizlemede `hasPreview` `false`, dosya
taranamadı ya da zararlı, ya da küçük resim taranmadı ve düğüm taranmamış indirmeye izin vermiyor → `404` (önizlemenin `409`'u
yoktur; istemci bu `404`'ü o görünüm için kesin sayar, yer tutucuyu çizer, yeniden denemez); dosyada durum indirmeye izin vermiyor
(taranıyor, zararlı, taranamadı, ya da taranmadı ve düğüm izin vermiyor) → `409 file_unavailable` (istemci mesajın durumuna
bakar); pay ulaşılamıyor → `503`; paydaki nesne satırıyla uyuşmuyor (yok ya da uzunluğu farklı) → önizlemede `404`, dosyada `409
file_unavailable`; yanıt. Denetim her istekte yapılır.

**Deneme.** Bağlantının duyurusu taranmamış indirmeye izin vermezken ("Düzey 4 (T14)"; duyuru eski olabilir) taranmadı
durumundaki bir dosyayı kullanıcı açıkça indirmek isterse istemci önce dosyanın ilk baytını ister (`Range: bytes=0-0`): `206`
(ya da `200`) → indirmeyi başlatır; `409 file_unavailable` → bu sunucunun taranmamış dosyaların indirilmesine izin vermediğini
söyler. Kullanıcı istemeden bu istek gönderilmez; böyle bir dosya için önizleme istenmez ve görüntüleyici açılmaz.

**Yanıt.** `200` bütün dosya; `Range` desteklenir (RFC 9110): tek aralık `206` ve `Content-Range`, karşılanamayan aralık `416` ve
`Content-Range: bytes */<boyut>`, birden çok aralık yok sayılır (`200`); `If-Range` `ETag` ile. Başlıklar: `ETag: "<içeriğin
SHA-256'sı, küçük onaltılık>"`, `Accept-Ranges: bytes`, `X-Content-Type-Options: nosniff`, `Cache-Control: private,
max-age=31536000, immutable` (ekler değişmez). Dosya her zaman **ek olarak** iner: `Content-Disposition: attachment;
filename="<ASCII karşılığı>"; filename*=UTF-8''<yüzde kodlu ad>`, yüzde kodlanan adda Unicode biçim karakterleri (Cf: yön
denetimleri ve yalıtımları, sıfır genişlikli birleştiriciler, etiket karakterleri) `_` olur (kaydedilen ad bir uzantı gösterip
başkasını taşımasın); `Content-Type` saklanan tür beyaz listedeyse (`image/jpeg`,
`image/png`, `image/gif`, `image/webp`, `application/pdf`) odur, değilse `application/octet-stream`. Önizleme `Content-Disposition:
inline` ve küçük resmin türüyle (`image/jpeg`, `image/png` ya da `image/webp`) verilir.

### Grup adı (T16)

`PATCH /api/v1/conversations/{id}`, gövde `{"title": "…"}` → `200 {"conversation": <sync satırı>}`. Gruptaki her üye değiştirir.
Sıra: çağıran üye değil ya da konuşma yok → `404`; konuşma grup değil (DM, kanal; kanal adı kanal ucundandır) → `400`; gövde
biçimi (nesne değil, `title` dizge değil ya da boş) → `400`; `title` grup başlığı sınırını aşıyor → `422 limit_exceeded`;
yönetim kovası → `429`; yazma: başlık aynıysa değişiklik ve olay yok; değiştiyse her üyeye `ConversationUpdated` ("İpuçları
(M3)"). Grup adları tekil değildir.

### Kanal adı tekilliği (T16)

**M4 değişikliği** ("HTTP API (M3)"): `POST /api/v1/teams/{teamId}/channels` ve başlığı değiştiren `PATCH /api/v1/channels/{id}`
başlığı denetler: aynı takımda, **çağıranın kanal listesinde gördüğü** (bütün açık kanallar, çağıranın üyesi olduğu özel
kanallar; takım sahibine bütün özel kanallar; arşivliler dahil) başka bir kanalın katlanmış başlığı yeni başlığın katlanmış hâline
eşitse (katlama listenin sıralamasının katlamasıdır, "Kullanıcı dizini"; karşılaştırma sıra (ordinal) eşitliğidir) → `409
conflict`. Oluşturmada denetim "takımın kanal sayısı sınırda → `422`" adımından sonra, oluşturmadan hemen önce; `PATCH`'te "yönetim
kovası → `429`" adımından sonra, yazmadan hemen öncedir. Denetim takım başına sıraya sokulmuştur: oluşturma ve başlık değiştiren
her `PATCH` onu `teams` satırının kilidi altında yapar (Kilit sırası değişmez). Genel kanalın saklanan başlığı yoktur, hiçbir
başlıkla çakışmaz. Aynı anahtarla yinelenen oluşturma (`200`) denetimden önce yanıtlanır. Kanalın kendi başlığını aynı katlanmış
biçime (ör. büyük/küçük harf) değiştirmek çakışma değildir.

Çağıranın göremediği özel kanalla çakışma **bilerek serbesttir** (o kanalın varlığı sızmaz); bu yüzden aynı katlanmış başlıklı iki
kanal yine oluşabilir. Var olan çiftlere dokunulmaz. (M3'ün kapanış notundaki "görülemeyen özel kanalın adı sunucu kuralıyla
kapanır" cümlesi buna göre düzeltilmiştir: o durum açık bırakılmıştır.)

### `/sync` satırının M4 alanı (T16)

| Alan | Anlamı | Yoksa |
|---|---|---|
| `joinedAt` | çağıranın şu anki üyeliğinin başladığı an (sunucunun saati; çıkarılıp yeniden eklenen üyede yeniden eklenme anı) | bilinmiyor (düzeyi 4'ün altındaki düğüm) |

Sorgu yine `messages`'a dokunmaz; değer üyelik satırından okunur.

### Depolama sürümü v3 (T12)

M4 istemcisi yerel deposunu v3'e yükseltir. Mesaj durumu `attachments` kazandığı için "Depolama sürümü v2"nin kuralı aynen işler
(saklanan mesaj durumları ve mesaj başına `rev` kayıtları silinir, su işaretleri sıfırlanır, işlem kuyruğu, anahtar-değer kayıtları
ve konuşma listesi kalır; tek atomik işlem). Bekleyen gönderimin kaydı eklerin bütün tanımını (ek nesnesinin alanlarını) taşır;
gönderenin kendi satırı onay gelince biçim değiştirmez. **Daha yeni yerel şema**: M4'ten itibaren istemci kendisinden yeni bir
depoyu görünce kullanıcıya sorarak siler ve yeniden eşitler (bekleyen gönderim varsa söyler). M3 istemcisi bunu yapamaz: M4'ü
açmış bir tarayıcıda sunucu M3'e döndürülürse yerel veri elle silinir (`docs/operations.md`).

### Dosya hata kodları (M4)

WS'te yeni kod tek: `ATTACHMENT_REJECTED` (13; yalnız `attachmentIds` taşıyan gönderime, kalıcı; "Gönderim (M4)" adım 8). HTTP'de
yeni `code`'lar yalnız M4 uçlarındadır ve WS karşılıkları yoktur:

| HTTP | `code` | Ne zaman | İstemci |
|---|---|---|---|
| 409 | `conflict` | kaydedilmiş parçaya başka özet; bağlı dosyanın iptali; ikinci küçük resim; kanal adı çakışması | kalıcı |
| 409 | `parts_missing` | tamamlamada kaydedilmemiş parça | durumu oku, eksik parçaları gönder |
| 409 | `file_unavailable` | indirmede dosyanın durumu izin vermiyor | mesajın durumunu göster |
| 410 | `upload_expired` | yüklemenin süresi geçti | dosyayı yeniden ekle |
| 422 | `limit_exceeded` | dosya sınırı (küçük resimde 262.144 bayt); bağlanmamış yükleme sınırı (100 yükleme ya da 4 GiB) | kalıcı (`size` > duyurulan `maxFileBytes` ise "dosya büyük"; değilse "gönderilmemiş yüklemeler çok": bekleyen gönderimler ya da iptal yer açar. Duyuru eski olabileceğinden ("Düzey 4 (T14)") ikinci metin iki olası nedeni de söyler: gönderilmemiş yüklemeler sınırda ya da dosya sunucunun bugünkü sınırından büyük; yeniden bağlanmak güncel sınırı gösterir) |
| 422 | `file_type_blocked` | yasaklı uzantı | kalıcı |
| 422 | `part_digest_mismatch` | parçanın baytları `Content-Digest`'e uymuyor | parçayı yeniden gönder |
| 503 | `unavailable` | dosya payı ulaşılamıyor (sohbet sürer, `api` düğümü hazır kalır) | geri çekilmeyle yeniden; sunucu böyle yanıtladıkça istemci denemeyi sürdürür (deneme sayısına katmaz): aralık yaklaşık 1 sn'den iki katına çıkarak azami aralığa (30 sn, yayılımıyla) varır ve orada kalır, ilerlemeden (yükleme açıldı, bir parça ya da tamamlama geçti) sonra yeniden kısadan başlar; yükleme açma isteği de böyle yinelenir; yükleme uçlarında parça ve tamamlama yinelenmez, durum `unavailable` taşımayana dek durum okunur ("Yükleme (T8)", **Pay beklerken**) |

Ayırt edilenler, istemcinin farklı davrandığı yerlerdir; birleştirilenler (`404`: yok, başkasının, iptal edilmiş, silinmiş mesajın,
görünürlük dışında; `ATTACHMENT_REJECTED`) ayırt edilince bir şeyin varlığını sızdıracak yerlerdir.

### Düğümün kendi kökeni (M4)

`GET /api/v1/ping` oturumsuzdur (M0'dan beri) ve eklemeli bir alan kazanır: `publicOrigin`, düğümün `Yanki:Server:PublicUrl`'inin
kökeni (`şema://ana makine[:port]`, RFC 6454 dizgesi: küçük harf, varsayılan port yazılmaz, sonda `/` yok); genel adres
ayarlanmamışsa alan yoktur. Alan düğüm hakkında başka bir şey söylemez. **Masaüstü kabuğunun kuralı** (T1 a): kabuk köprüsünü bir
kökene ancak o kökende hata olmayan bir sayfa yüklendikten **ve** kabuğun o kökenden kendisinin aldığı (sayfa betiğine sormadan)
`publicOrigin` o kökene eşit olduktan sonra sabitler; yalnız https kökeni kabul eder (geliştirme için loopback hariç). Alan yoksa
ya da eşit değilse köprü verilmez.

### Güncellemeler (M4; T5, T6)

Oturumsuz, salt okunur iki uç (bildirim ve paket iki kez imzalıdır, sürüm bilgisi gizli değildir; M4'te tek kanal vardır):

- `GET /updates/desktop/manifest` → `200 {"format": 1, "keyId", "manifest", "signature"}`, `Cache-Control: no-cache`;
  hiç zarf yayımlanmamışsa `404 not_found`; SQL ulaşılamıyorsa `503`. Verilen zarf saklananlar içinde `sequence`'i en yüksek
  olandır (geri çekmenin zarfı da olabilir, aşağıda).
- `GET /updates/desktop/packages/{version}` → `200` paketin baytları, `Content-Type: application/octet-stream`,
  `Content-Disposition: attachment; filename="yanki-desktop-<sürüm>.bin"`, `ETag: "<SHA-256>"`, `Cache-Control: public,
  max-age=31536000, immutable`, `X-Content-Type-Options: nosniff`; yayımlanmamış ya da geri çekilmiş sürüm `404`. `Range`
  desteklenmez (her zaman `200`). Yol da yanıt da çalıştırılabilir bir tür adlandırmaz (ne `.msi`/`.exe` uzantısı ne
  kurulum paketi türü): WebView2 kurulum paketi saydığı indirmeyi %100'de bekletir, hiç bitirmez (`docs/spike-desktop.md`);
  kabuk dosyayı kurarken kendisi adlandırır.

**Zarf.** `manifest` bildirimin UTF-8 JSON baytlarının standart (dolgulu) base64'üdür; `signature` o baytlar üzerinde **ECDSA P-256
/ SHA-256** imzasının 64 baytlık IEEE P1363 biçiminin (`r ‖ s`) standart base64'üdür; `keyId` imzalayan açık anahtarın
SubjectPublicKeyInfo DER'inin SHA-256'sının ilk 8 baytı, 16 küçük onaltılık rakamdır. İmza JSON'un yeniden biçimlendirilmesine
bağlı değildir: doğrulanan baytlar okunan baytlardır.

**Bildirim** (imzalı baytlar): `{"format": 1, "product": "yanki-desktop", "platform": "windows-x64", "channel": "stable",
"sequence": "42", "version": "1.4.0", "package": {"path": "/updates/desktop/packages/1.4.0", "size": "12345678", "sha256":
"<64 küçük onaltılık>"}, "publishedAt": "…"}`. `sequence` bildirimin sıra numarasıdır: 1 ile 2⁶³−1 arasında pozitif tamsayı,
`size` gibi `int64` dizgesi (ondalık, başında sıfır yok); her yeni zarfta öncekilerin hepsinden büyüktür, hiç geri gitmez.
`version` `MAJOR.MINOR.BUILD`'dir (ondalık, başında sıfır yok; MSI sınırları: 0–255, 0–255, 0–65.535); sürümler sayısal olarak
karşılaştırılır. `version`, `package` ve `publishedAt` (o sürümün yayımlandığı an) birlikte vardır ya da birlikte yoktur:
yoksa bildirim "sunulan sürüm yok" der.

**Geri çekme imzalı bir ifadedir** (T5 c), imzasız bir silme değil: `withdraw` sırası daha yüksek **yeni** bir zarf yayımlar;
o zarf geri dönülecek sürümü (yayımlanmış, geri çekilmemiş başka bir sürüm) adlandırır ya da sunulan sürüm olmadığını söyler.
Bildirim ucu bundan sonra o zarfı verir.

**Kabuğun kuralı** (T5). Uzak sayfa kabuğa yalnız "bak" diyebilir; neyin kurulacağına imzalar karar verir. Bildirimi sayfa betiği
değil kabuk alır: açılışta, sonra 6 saatte bir (rastgele sapmayla) ve sayfa "bak" dediğinde. Kabuk: `keyId` gömülü
anahtarlarından biri değilse durur; imzayı gömülü açık anahtarla `manifest`'in çözülmüş baytları üzerinde doğrular, doğrulanmazsa
durur; ancak sonra bildirimi ayrıştırır; `product`, `platform` ve `channel` kendisininki değilse durur; **sıra**: kabul ettiği en
yüksek `sequence`'i kalıcı olarak saklar; bildirimin `sequence`'i ondan küçükse ya da ona eşit ama bildirimin baytları o sırada
kabul ettiğinkinden farklıysa durur; değilse sırayı saklar. Bildirim sürüm sunmuyorsa ya da `version` kendisininkinden büyük
değilse durur (geçerli imzalı eski sürüm "yeni" diye sunulsa da kurulmaz); paketi WebView2'nin ağ yığınıyla `package.path`'ten
indirir; indirilen dosyanın boyutunu, SHA-256'sını ve Authenticode imzasını (beklenen imzalayanla) `msiexec`'e verdiği dosyanın
kendisinde doğrular; biri tutmazsa kurmaz ve bildirir.

**Kalan risk** (M4'te bitiş zamanı yoktur): daha yeni sırayı henüz görmemiş bir kabuğa, sunucunun yanıtlarını denetleyen taraf
eski imzalı bildirimi verebilir; o taraf güncellemeleri zaten tümüyle de saklayabilir. Bildirime bitiş zamanı eklemek M7'nin
sertleştirme işidir.

**Yayınlama** (T6; K3). İmzalama anahtarı sunucuda durmaz. Komutlar (`m4-updates-server`):

- `yanki updates sign`: anahtarın bulunduğu makinede çalışır, hiçbir zaman sunucuda; paketi (geri çekmede geri dönülecek
  sürümün paketini ya da hiçbirini) ve alanları (`version`, `sequence`; ürün, platform ve kanal sabittir) alır, boyutu ve
  SHA-256'yı paketten hesaplar ve `publish` ile `withdraw`'un aldığı zarf dosyasını yazar.
- `yanki updates publish`: zarf dosyasını ve paketi alır; zarfın bir sürüm adlandırdığını, o sürümün yayımlanmamış olduğunu,
  paketin boyutunun ve SHA-256'sının zarftakilerle aynı olduğunu ve `sequence`'in saklanan her zarfınkinden büyük olduğunu
  denetler; paketi ve zarfı SQL'e yazar.
- `yanki updates withdraw`: geri çekilecek sürümü ve zarf dosyasını alır; `sequence`'in saklanan her zarfınkinden büyük
  olduğunu, zarfın adlandırdığı sürümün (varsa) yayımlanmış, geri çekilmemiş ve geri çekilenden başka olduğunu denetler;
  sürümü geri çekilmiş işaretler ve zarfı yazar.
- `yanki updates list`: sürümleri (yayımlanmış, geri çekilmiş) ve en yüksek `sequence`'i gösterir.

### Dosya yönetimi (M4)

Admin paneli uçları (`docs/admin-api.md`'nin kuralları: oturum, eylem, admin hata gövdesi; K11 (a): hiçbir yanıt dosyanın adını ya
da içeriğini taşımaz):

| Uç | Eylem | Gövde → yanıt |
|---|---|---|
| `GET /api/v1/admin/files/policy` | `FilesRead` | → `200 {"maxFileBytes", "blockedExtensions", "unscannedDownloadAllowed", "revision"}` |
| `PUT /api/v1/admin/files/policy` | `FilesPolicyWrite` | aynı nesnenin tamamı, `revision` okunan politikanınki → `200` saklanan politika (yeni `revision`'ıyla); denetim kaydı yazılır. Saklanan politika o `revision` değilse `409 {"title", "status", "detail", "current"}` (`current`: saklanan politika), hiçbir şey yazılmaz |
| `GET /api/v1/admin/files?state=&limit=&cursor=` | `FilesRead` | `state`: `harmful`, `failed`, `not-scanned` (zorunlu); `limit` 1–500 (varsayılan 100) → `200 {"files": [Dosya], "nextCursor"?}`, yeniden eskiye |
| `GET /api/v1/admin/files/scanners` | `FilesRead` | → `200 {"fileLimitBytes", "proofMaxAgeDays", "nodes": [Tarayıcı düğümü]}`, düğüm kimliğine göre, en çok 100 |

Politika SQL'de tek satırdır, bütün düğümler aynı satırı görür (tablo `m4-files-store`'un göçüyle gelir); satır yoksa
varsayılanlar geçerlidir (100 MiB, varsayılan liste, `false`). M4'te `maxFileBytes` tarama açık da kapalı da **her zaman** 1 ile
128 MiB (134.217.728, `FileContract.MaxFileBytesCeiling`) arasındadır (T13: tarayıcının okuduğu gösterilen boyut); aralık dışı
`400`. Taramanın açık ya da kapalı olması politikanın parçası değildir: düğüm yapılandırmasıdır (`Yanki:Files`), her düğümde
aynıdır, operatör ayarlar; yönetim API'siyle okunmaz ve yazılmaz. `blockedExtensions` küçük harf, noktasız, yinelenensiz, en
çok 200 öğe, her biri 1–32 karakter, ilki `a-z 0-9`, sonrakiler `a-z 0-9 - _` (`appref-ms`, `settingcontent-ms`); uymayan
`400`. Düğüm politikayı en çok 30 sn tutan bir önbellekten okur (yazımı yapan düğüm kendi önbelleğini boşaltır, ama o anda
süren bir okuma eski değeri geri koyabilir; sınır her düğümde aynıdır): değişiklik yeni açmalara, indirmelere ve taramaya
en geç 30 sn içinde uygulanır; bir istemcinin `Welcome`'ına değişiklikten en geç 60 sn sonra açtığı ilk bağlantıda girer,
açık bağlantının değerleri değişmez ("Düzey 4 (T14)").

`revision` saklanan politikayı adlandırır: üç değerinden türetilen 32 küçük onaltılık rakam (satır yokken varsayılanların da
vardır; şema değişmez). Yazım okuduğu politikanın `revision`'ını taşımak zorundadır (yoksa ya da biçimi bozuksa `400`);
karşılaştırma yazımın kendi kilidi altında yapılır, iki yazıcıdan ikincisi `409` alır ve sessizce ezmez.

**Dosya** nesnesi (K11 (a): hiçbir listede ad, içerik, konuşma ya da mesaj yoktur; her liste amacının gerektirdiğini taşır):
`{"id", "mediaType", "size", "state", "createdAt", "scannedAt"?}`; zararlı listesinde ayrıca `"uploaderId"`, `"sha256"`?,
`"contentDeleted"`?; taranamadı ve taranmadı listelerinde ayrıca `"detail"`? (`part-mismatch`, `scanner-error`, `timed-out`,
`dead-lettered`, `no-proof`, `scanning-off`, `content-missing`) ve `"node"`? (durumu yazan düğüm). `createdAt` tamamlama anıdır, listeler onunla
sıralanır; parça adımında reddedilen bir dosyada (zararlı listesi) tamamlama hiç olmamıştır ve `createdAt` reddin anıdır.

**Tarayıcı düğümü** (SQL'in tuttuğu kadarıyla, `cluster_nodes` ve `scanner_proofs`; tek sorgu): `{"nodeId", "alive",
"lastSeenAt", "proofHolds", "proof"?: {"detected", "provider", "providerVersion", "provenBytes", "checkedAt", "expiresAt",
"expired", "coversLimit"}}`. İşçi rolüyle kayıtlı her düğüm listelenir; `proofHolds` kanıtın tespit ettiğini ve en büyük
yaştan genç olduğunu söyler, `false` ise o düğümde bir algılama dosyayı yine zararlı bitirir, "bir şey bulunmadı" ise
"taranmadı" bitirir. Kanıt M4'ün düzeltmesinden beri yalnız sınama metnidir ve boyut hakkında bir şey söylemez:
`provenBytes` o metnin boyutudur, `coversLimit` her zaman `true`'dur ve eski istemciler için adıyla kalır. Taramanın
düğümün yapılandırmasında açık olup olmadığı, düğümde şu an kayıtlı sağlayıcı ve Defender'ın kendi durumu SQL'de yoktur;
düğümde `yanki doctor` gösterir.

## M5: aramalar, toplantılar, push

Bu bölümden "Medya ve push yönetimi (M5)"nin sonuna kadarki kurallar M5'in sözleşmesidir (`docs/m5-plan.md` T1–T3, T5, T6,
T9–T11, T15, T16, P1–P4; sahibin kararları K4, K5, K8, K9 `(Kn)` ile anılır). Çerçeveler ve alanlar `frames.proto`'ya eklemeli
olarak girdi; `protoVersion` 1, `mesh_version` 1 kalır; `mesh.proto` değişmez (arama ipucu M3'ün `EVENT_KIND_USER_HINT` ve
`EVENT_KIND_CONVERSATION_HINT` türleriyle taşınır). Küme sözleşmesine eklenen tek şey aktarıcının hizmetidir
(`api/proto/yanki/cluster/v1/relay.proto`). Arama, toplantı, cihaz ve push istekleri yalnız HTTP'dir (T2): WebSocket'in gelen
istek yolu değişmez, yeni `ClientFrame` gövdesi ve yeni `ErrorCode` yoktur. Ad, küme ve sınırlar dalga 0'ın ortak sözlüğündendir
(P5); sabitler `Yanki.Core.Calls.CallContract` ve `Yanki.Core.Push.PushContract`'tadır. M5'in önceki bir kuralı değiştirdiği
yerde o kuralın yanında "**M5 değişikliği**" notu bu bölüme gösterir.

### Düzey 5 (T16)

- Düzeyi 5 olan düğüm `Welcome.featureLevel = 5` duyurur ve `Welcome.limits`'in M5 alanlarını doldurur: `ringSeconds` (alan 15),
  `ringMaxMembers` (16), `maxCallParticipants` (17) ("Sınırlar (M5)"); ve sınır olmayan iki duyuruyu yazar: `callsEnabled` (18;
  `lossAuditEnabled` gibi yalnız `true` taşınır: düğümde arama modülü çalışır ve en az bir medya düğümü yapılandırılmıştır) ile
  `webPushPublicKey` (19; yalnız push o düğümde işler durumdayken: açık, dışarı çıkış yolu var, iletişim adresi verilmiş ve
  anahtar üretilmiş, T15 e, P23; `Yanki:Push:Enabled` tek başına yetmez). İkisi de düğümün tek bir kaynağından okunur.
  Düzeyi 4 olan düğüm bunların hiçbirini yazmaz; M4 duyurusunun baytları değişmez.
- **M5 HTTP uçları** ("Arama uçları", "Toplantılar", "Cihazlar ve web push"): istemci onları yalnız aldığı en son `Welcome`
  `featureLevel ≥ 5` taşıdıysa çağırır (M3'ün "M3 HTTP uçları" kuralı, düzey 5 ile). `callsEnabled` duyurulmadıysa istemci arama ve
  toplantı düğmesi sunmaz ve `GET /api/v1/calls`'u çağırmaz. `webPushPublicKey` duyurulmadıysa web istemcisi şimdilik abone olmaz,
  ama tarayıcıdaki var olan aboneliğine dokunmaz; aboneliğin bırakıldığı yerler "Cihazlar ve web push (T15)"in "Duyuru"
  maddesindedir (P21).
- WebSocket'te M5 isteği yoktur: sunucu düzey 4'te tanımlı isteklere M4'ün kodlarıyla yanıt verir ("Duyuru ve sürüm uyumu (T8)").
- **Düzey 4 istemci, düzey 5 sunucu.** Sunucu olayı bir kez kodlar: düzey 4 istemci `callHint`'i (ve ayrılmış `callList`'i)
  bilinmeyen çerçeve olarak yok sayar, `MESSAGE_KIND_CALL` taşıyan mesajı "desteklenmeyen mesaj" yer tutucusuyla gösterir ve `call`
  alanını bilinmeyen alan olarak yok sayar; o sekme çalmaz. Kabul edilen bir geçiş durumudur (T10; M4'ün dosya mesajındaki gibi):
  böyle bir sekme yalnız yenilenene kadar yaşar.
- **Mesh.** Düzeyi 5 olan düğüm düzeyi 5'in altındaki eşi "Mesh (M3)"teki gibi reddeder (neden `feature_level`); M4'ten M5'e kademeli
  yükseltme yoktur, yükseltme tek bir bakım penceresidir.
- Akış koşucuları akışın kendi düzeyini duyurur ("M5 ekleri"). Düzey iki yanda `m5-level5`'ten beri 5'tir
  (`NodeFeatureLevel.Current`, istemcinin `CLIENT_FEATURE_LEVEL`'ı): yapının düğümü 5 duyurur, istemcinin etkin düzeyi düzeyi 5
  olan düğümde 5'tir. **Düzey 5 istemci, düzey 4 sunucu**: etkin düzey 4'tür; istemci hiçbir M5 ucunu çağırmaz, çalmaz, arama ve
  toplantı sunmaz, abone olmaz, ve kendi arama kartı için M4'ün okuma kuralı sürer (M4 yapısının düğümünde bu uçlar yoktur;
  düzey yalnız duyuruyu belirlediği için M5 uçlarını uygulayan düğüm onları duyurduğu düzeyden bağımsız kabul eder).

### Arama modeli (T3, T5, T9)

| Küme | Değerler (telde ve HTTP'de) | Anlamı |
|---|---|---|
| Tür | `CALL_KIND_DIRECT`, `CALL_KIND_GROUP`, `CALL_KIND_MEETING` | birebir konuşmada çalan arama; üye sayısı `ringMaxMembers`'ı aşmayan grupta çalan arama; toplantı (hiç çalmaz; bir konuşmaya bağlıdır ya da bağlantıyla açılmıştır ve konuşmasızdır) |
| Durum | `CALL_STATE_RINGING`, `CALL_STATE_ACTIVE`, `CALL_STATE_ENDED` | çalıyor; sürüyor (toplantı burada başlar); bitti |
| Sonuç | `CALL_OUTCOME_COMPLETED`, `…_MISSED`, `…_DECLINED`, `…_CANCELLED`, `…_FAILED` | arama bitince bir kez yazılır; yaşarken yoktur: tamamlandı (sürmüştü ve olağan bitti); cevapsız (kimse yanıtlamadan çalma süresi doldu); reddedildi (birebirde aranan reddetti; grupta çaldırılan herkes reddetti; çalarken konuşmadan çıkan da reddetmiş sayılır, P19); iptal (arayan, kimse yanıtlamadan vazgeçti); başarısız (medya düğümü yok ya da medya tarafı aramayı olağandışı bitirdi) |
| Katılımcı durumu | `CALL_PARTICIPANT_STATE_RINGING`, `…_JOINED`, `…_LEFT`, `…_DECLINED`, `…_MISSED`, `…_REMOVED` | çalıyor; koltuğu var; ayrıldı (ya da oturumu bittiği ya da aramanın konuşmasının üyesi olmaktan çıktığı için sunucu çıkardı, P19); reddetti (ya da çalarken konuşmanın üyesi olmaktan çıktı, P19); cevapsız kaldı (kişi yanıtlamadan ve bitişten önce reddetmeden çalması bitti: bitiş geçti ya da arama o çalarken bitti, örneğin arayan iptal etti); toplantı sahibi ya da ortak sahibi çıkardı, dışarıda tutulur (yalnız bu; `REMOVED`'ı başka hiçbir şey yazmaz) |
| Rol (yalnız HTTP) | `participant`, `host`, `cohost`, `viewer` | çalan aramada herkes `participant`; toplantıyı başlatan `host`; `host`'un ortak sahip yaptığı `cohost`; webinar'da sahipler dışındakiler `viewer` (yayınlayamaz) |

- Telde türün ve durumun numarası saklanan değerin bir fazlasıdır (saklanan `Direct` 0'dır; saklanan durumların 3–5'i emekli
  edilmiştir, sonuçtur ve telde karşılıkları yoktur); katılımcı durumu saklananla aynı numaradadır (saklanan 0, "davetli", M5'te
  kullanılmaz ve telde "yok"tur). İki yan adla eşler, numarayla değil. HTTP aynı adları yazar: bir istemci ipucunda, kartta ve
  okumada tek yazım tutar.
- **Katılımcı satırı.** Çalan aramada çaldırılan her üye ve arayan için bir satır vardır; toplantıda en az bir kez katılmış her kişi
  için. Bir arama ya da toplantı en çok `maxCallParticipants` koltuk (aynı anda `JOINED` satır) taşır.
- **Sürüm** (T1). Aramanın ve herhangi bir katılımcısının her geçişi aramanın sürümünü bir artırır; her ipucu ve her okuma onu taşır
  (`int64`, JSON'da dizge). Susturma bir satır geçişi değildir ("Arama uçları").
- **Çalma bitişi** (T1 b). Sunucu koyar: başlatma anı artı `ringSeconds`. Okuma onu an olarak (`ringDeadline`) ve yanıtın
  `serverTime`'ıyla verir; ipucu çerçevenin kurulduğu andaki kalan süreyi milisaniye olarak (`ringRemainingMs`). Arama bitişi
  **satırlarından biri `RINGING` iken** taşır (çalan arama, ya da biri yanıtlamış ve öteki üyeleri hâlâ çalan grup araması); hiçbir
  satır çalmayınca bitiş silinir, okuma ve ipucu onu yazmaz.
- **Çalma kişinindir** (`DIRECT`, `GROUP`). Çaldırılan her kişinin satırı, o kişi kabul edene, reddedene, bitiş geçene (`MISSED`) ya
  da arama bitene dek `RINGING`'dir. Grupta ilk kabul aramayı `ACTIVE` yapar ve **ötekiler bitişe dek çalmayı sürdürür**; bitişte
  satırları `MISSED` olur, arama kalanlarla sürer. Satırı `RINGING`, `MISSED` ya da `DECLINED` olan kişi canlı aramaya sonradan
  girebilir (kabul ya da katılım boş bir koltuk alır). Arama hangi nedenle biterse bitsin, hâlâ `RINGING` olan satırlar `MISSED` olur.
- **Konuşma başına tek canlı arama** (T3). Bir konuşmada aynı anda en çok bir `RINGING` ya da `ACTIVE` arama vardır; bunu
  veritabanı zorlar. Bağlantılı toplantı bu sınıra girmez.
- **Koltuk** (T5, P1, P2). Bir kişi bir aramada tek cihazla bulunur. Telde cihaz kimliği yoktur: başlatma, kabul, katılım ve
  `locate` istemcinin ürettiği bir `requestId` (UUID; bir cihazdaki bir koltuk için bir kez üretilir, her yinelemede aynıdır) taşır.
  `JOINED` satır koltuğu tutan isteği ve isteğin geldiği oturumu hatırlar. Aynı istek yinelenirse aynı koltuk için yeni bir medya
  çifti döner. Başka bir istekten gelen katılım (`join`) koltuğu devralır: öteki cihaz ipucundan "başka cihazda sürüyor" der,
  LiveKit aynı kimliğin ikinci bağlantısında ilkini düşürür. Kabul boş bir koltuk alır, ilk kabul kazanır; kabul ve `locate` koltuğu
  hiçbir zaman devralmaz: koltuğu başka bir istek tutuyorsa `409 seat_moved` alır ("başka cihazda yanıtlandı"; ikinci cihazın
  çalmasını durduran budur). İki cihazın aynı anda kabulü ve kopan medyanın yeniden bağlanması koltuğu iki cihaz arasında gidip
  getirmez; koltuğu yalnız kullanıcının açık "burada sürdür" eylemi (`join`) devralır. `locate`'in `409 seat_moved`'u yalnız
  koltuğu bu isteğin tutmadığını söyler: başka bir istek tutuyordur ya da koltuk bırakılmıştır (medya kaybından sonra, P48).
  Grup aramasında ve toplantıda istemci bu yüzden "başka cihazda sürüyor" demeden önce aramayı okur (istemci kuralı 6).
- **Koltuğun ardındaki oturum** (P1). Koltuğu tutan oturum bitince (çıkış, iptal, süre dolması, hesabın kapatılması) sunucu kişiyi
  aramadan çıkarır (satır `LEFT`, ayrılışın sonuçlarıyla), en geç T4'ün mutabakatında; iyi niyetli bir istemciye dayanmaz.
- **Medyanın gitmesi ayrılış değildir** (P48). Koltuk yalnız kişinin kendi ayrılışıyla, çıkarmayla, aramanın konuşmasının
  üyeliğinin ya da koltuğu tutan oturumun bitmesiyle, koltuğu başka bir isteğin (`join`) almasıyla ve aramanın bitmesiyle hemen
  biter. LiveKit koltuğun medya oturumunun ayrıldığını bildirince ya da mutabakat koltuğu odada bulamayınca koltuk `JOINED` kalır ve
  sunucu onu "medyası şu andan beri yok" diye işaretler (hiç medya oturumu bildirmemiş koltuk koltuğu aldığı andan beri yok sayılır);
  aynı koltuğun yeni bir medya oturumu (kitaplığın tam yeniden bağlanması, yenilenen sayfa, taşınan aramanın yeni odası) işareti
  kaldırır. **45 saniye** sonra hâlâ işaretli olan koltuk ayrılışın geçişiyle `LEFT` olur (bire bir arama biter; grup araması ve
  toplantı oturan kalmadıysa biter); bunu mutabakat yapar: işaretten en erken 45 saniye, en geç 45 saniye artı bir mutabakat
  aralığı (30 saniye; geçişin kendi süresiyle) sonra, aramanın medya düğümü ne durumda olursa olsun. Aramanın yeri değişince (oda
  yeniden kuruldu, P29, ya da taşındı, T6) bütün koltuklar o anda işaretlenir: herkes yeni odaya gelmek zorundadır ve her biri
  değişiklikten itibaren aynı süreyi alır; yer yeniden değişirse süre baştan başlar (P46, bu kuralın özel hâli). 45 saniyeden
  sonra dönen kişi koltuğunu kendiliğinden geri almaz: bire bir arama bitmiştir, grup araması ya da toplantı onsuz sürer, yeniden
  katılmak kişinin kendi eylemidir. İşaret telde yoktur (ipucu alanı, okuma alanı değildir); bire bir aramada kalan kişi öteki
  kişinin bağlantısının koptuğunu kendi medya bağlantısından görür.
- **Çıkarılan dışarıda kalır** (T5). `REMOVED` satırı olan kişi o arama için hiçbir cihazdan medya belirteci alamaz
  (`403 call_removed`); katılım webhook'u ve mutabakat onu odada görürse yeniden çıkarır. Dışarıda tutan belirtecin süresi değil
  sunucudur.
- **Oda ve kimlik** (T5, T6). LiveKit odasının adı aramanın kimliğinin kanonik metnidir; katılımcı kimliği kişinin kanonik kullanıcı
  kimliğidir. Arama yerleştirildiği medya düğümünün adını ve LiveKit'in verdiği oda kimliğini taşır; başka düğümden ya da başka oda
  kimliğinden gelen webhook ve mutabakat sonucu yok sayılır. Belirteci kümenin herhangi bir `api` düğümü üretir.

### Arama ipucu (T1)

`ServerFrame.callHint` (`CallHint`) tek arama çerçevesidir. İpucudur ("İpuçları (M3)"): sırasızdır, oynatılmaz, oynatma kapısından ve
sıralayıcıdan geçmez, kaçırılan ipucu yeniden gönderilmez; doğrusu `GET /api/v1/calls` ve `GET /api/v1/calls/{id}`'dir.
İstemcinin bundan fazlasını isteyen her şeyi HTTP'den okunur. Alanların her biri, istemcinin bir okumanın yanıtını bekleyemeden
üzerine eylemde bulunduğu için çerçevededir:

| Alan | Neden çerçevede |
|---|---|
| `callId` | İpucunun anahtarıdır: sürüm karşılaştırması ve okuma onunla yapılır. |
| `conversationId` | Konuşmadaki "sürüyor, katıl" bandı (T11) ve çalan aramanın konuşması okumasız çizilir; kalıcı ipucunun kuyruk taşmasındaki kapsamıdır. Bağlantılı toplantıda yoktur. |
| `kind` | Çalınacak mı (`DIRECT`, `GROUP`) yoksa yalnız band mı gösterilecek (`MEETING`), okumadan önce karar verilir. |
| `state` | Aramanın evresidir: band ve kapanış satırı ondan çizilir; `ENDED` her cihazda çalmayı durdurur. Çalmanın kendisi kişinindir (`ownState`). |
| `outcome` | Aramanın son ipucunun parçasıdır: her cihazın kapanış satırı ("reddetti", "cevap yok", "vazgeçti") okumasız yazılır; yoksa her bitiş her katılımcının her cihazından bir okuma dalgası doğururdu. |
| `version` | Eski ipucunu tanımak için (T1). |
| `ringRemainingMs` | İstemcinin saatine dayanmadan, sunucunun verdiği anda susmak için (T1 b); bir okuma bir gidiş-dönüş eskir. Aramada `RINGING` bir satır varken yazılır. |
| `startedBy` | Zil arayanın adını gösterir (istemci adı dizin önbelleğinden çözer); yoksa çalan her cihaz zilden önce bir okumayı beklerdi. |
| `ownState` | Yalnız kişinin kendi bağlantılarına: kişinin bu aramadaki yeri. **Çalmayı başlatan ve durduran değerdir** (çalma kişinindir): bir cihazda kabul, bağlı öteki cihazlarda çalmayı bir saniye içinde durdurur (§1.3 madde 4 b; araya giren bir okuma bu süreye eklenirdi); grupta biri yanıtlayınca öteki çaldırılanlara giden ipucu `ACTIVE` ile birlikte `RINGING` taşır ve onlar çalmayı sürdürür. Çıkarılan, sunucunun aramadan aldığı ve cevapsız kalan (`MISSED`) kişi için tek işarettir. |
| `seatRequestId` | Yalnız kişinin kendi bağlantılarına: koltuğu tutan istek (P2). Kendi isteğini görmeyen cihaz susar ya da "başka cihazda sürüyor" der. Başka hiç kimseye gitmez. |

- **Kime, hangi kodlamayla.** Bir geçiş commit edildikten sonra sunucu iki tür ipucu yayımlar:
  1. **Kişiye ait ipucu**: aramada satırı olan her kişiye (`EVENT_KIND_USER_HINT`, `userIds` = o kişi), o kişinin `ownState`'i ve
     varsa `seatRequestId`'siyle. Kişi başına bir kez kodlanır; kişinin her bağlantısı aynı baytları alır. Aramanın her durum
     geçişinde satırı olan herkese, öteki geçişlerde satırı değişen kişiye gider. Cevapsız arama kişiye bununla söylenir (`ownState`
     `MISSED`); ayrı bir bildirim çerçevesi yoktur.
  2. **Konuşma ipucu**: konuşmaya bağlı aramanın durumu değiştiğinde (başladı, sürüyor oldu, bitti), konuşmanın üyelerine
     (`EVENT_KIND_CONVERSATION_HINT`), kişiye özgü alan olmadan; bir kez kodlanır.

  Bir kişi ikisini birden alabilir (hem üye hem katılımcı). Bu, "Sunucu bir olayı bir kez kodlar ve alıcıya özgü alan taşımaz"
  kuralının ("Duyuru ve sürüm uyumu (T8)") adlı istisnasıdır: kişiye özgü alanlar yalnız (1)'dedir ve o kişiden başkasına gitmez.
  Sunucu bunlardan fazlasını da gönderebilir (aşağıdaki yeniden duyuru ve onarım); istemci her ipucunu aynı kuralla işler.
- **Sınıf** ("Sınırlar ve hız (T7)", çıkış kuyruğu taşması; "İpuçları (M3)"). Konuşmaya bağlı aramanın iki ipucu da kalıcıdır: kuyruk
  taşmasında kapsamı `conversationId`'dir (`ResyncRequired{conversationIds:[C]}`; kuyruğun kodu değişmez), mesh'te `link_seq` alır.
  Bağlantılı toplantının ipucu efemerdir (çalma yoktur): dolulukta önce düşer, taşma `ResyncRequired` üretmez.
- **İstemcinin kuralı.**
  1. İstemci arama başına tuttuğu sürümden **küçük** sürümlü ipucunu yok sayar. Büyük sürümlü ipucu aramanın alanlarını (`kind`,
     `state`, `outcome`, `startedBy`, `conversationId`, çalma bitişi) değiştirir. Aynı sürümlü ipucu zararsızdır: yeniden
     uygulanır ve hiçbir şeyi geri almaz.
  2. `ownState` ve `seatRequestId` yalnız onları taşıyan ipucundan alınır (sürümü tutulandan küçük değilse); onları taşımayan
     ipucu (konuşma ipucu) tutulan değerleri değiştirmez.
  3. **Çalma.** İstemci `kind` `DIRECT` ya da `GROUP`, kendi `ownState`'i `RINGING` ve `state` `ENDED` değilken çalar, aramanın
     kendi durumu ne olursa olsun (grupta biri yanıtlamış, arama `ACTIVE` olabilir), ve bitişte kendiliğinden susar (kural 4).
     `ownState` `RINGING` değilse ya da `state` `ENDED` ise susar. Kişi aynı anda başka bir canlı aramada `JOINED` ise zil sessizdir:
     yalnız görsel bildirim (K8; arayana "meşgul" denmez, süre dolunca cevapsız arama düşer). Tanımadığı bir `kind` ya da `state`
     (sonraki düzeyler) taşıyan ipucu çalmaz; istemci aramayı okur.
  4. **Çalma bitişi.** İstemci bitişi, ipucunun geldiği an (kendi monoton saatiyle) artı `ringRemainingMs` olarak hesaplar; aynı
     sürümün sonraki bir ipucu bitişi öne alabilir, ileri alamaz. Bitiş geçince istemci, başka ipucu ya da okuma beklemeden susar
     (T1 b). Okumadan gelen bitiş, yanıtın geldiği andan sayılan `ringDeadline − serverTime`'dır. `ownState`'i `RINGING` olup
     `ringRemainingMs` taşımayan ipucu çalmanın bittiğini söyler: istemci, sürümü aynı olsa da, susar (sunucu bu birleşimi
     göndermez; kural eski ya da yabancı bir göndericiyi zararsız kılar).
  5. **Koltuk.** Kişinin kendi bağlantısına gelen ipucunda `seatRequestId` cihazın kendi isteği değilse cihaz susar; aramadaysa
     medyasını bırakır ve "başka cihazda sürüyor" der. Aramayı geri almak kullanıcının eylemidir: yeni bir `requestId` ile `join`.
     **Yenilenen sekme** (P52 a) bu eylemi kendisi yapar: koltuğu kendi yenilenmesine dek tutan sekme (gerçek bir yenileme, sayfa
     gittikten sonraki 60 saniye içinde) aramayı okur ve sormadan bir kez yeniden katılır; mikrofon sayfa giderkenki hâlindedir ve
     hiçbir zaman ondan açık değildir, kamera kapalıdır. Yenilendiğinde "Katılmadan önce" denetiminde duran sekme denetimi
     yeniden gösterir. Kopyalanan sekme ve tarayıcının geri getirdiği oturum koltuk almaz. Sayfa
     giderken medya bağlantısı LiveKit'e ayrıldığını söyler; koltuk bu yüzden bitmez (yukarıda "Medyanın gitmesi ayrılış değildir").
  6. **Okuma** (T1 a). İstemci **her `Welcome`'dan ve her `ResyncRequired`'dan sonra** `GET /api/v1/calls`'u çağırır:
     `Welcome`'dan sonra gecikmesiz (zil otuz saniye sürer; `/sync`'in yeniden bağlanma gecikmesi burada yoktur),
     `ResyncRequired`'dan sonra `/sync` ile aynı `[0, 1 sn]` gecikmeyle. Listedeki her arama sürüm kuralıyla, aynı alanları taşıyan
     bir ipucu gibi uygulanır (`seat` kişiye ait alanlardır). Okuma gönderilmeden önce tutulan ve listede olmayan arama bu kişi
     için bitmiştir: istemci susar ve aramayı kapatır (sonucu isterse `GET /api/v1/calls/{id}`'den okur). Okuma uçarken bir ipucuyla
     ilk kez gelen arama tutulur. **Kişinin kendisini ekleyen ya da çıkaran `MembershipChanged`** de listeyi aynı `[0, 1 sn]`
     gecikmeyle okutur (toplantı sürerken konuşmaya eklenen kişi bandı böyle görür, çıkarılan böyle yitirir). **Bu cihazın içinde
     olduğu** grup araması ya da toplantı listede yoksa, ya da cihazın satırı `LEFT` gelmişse, istemci bir şey söylemeden önce
     aramayı `GET /api/v1/calls/{id}` ile okur: okuma geçici bir hatayla düşerse arama açık kalır ve okuma artan aralıkla
     yinelenir; cihazın aramadan çıkıp çıkmadığını ve nedenini (arama bitti; koltuk medya kaybıyla bırakıldı; kişi artık üye
     değil; başka cihazda sürüyor) okumanın yanıtı söyler, koltuk duruyorsa hiçbir şey söylenmez. Bitmeden listeden çıkmış bir
     arama aynı sürümle bir okumadan geri gelebilir, bir ipucundan gelmez.
  7. **Ayrılmış çerçeve** (`ServerFrame.callList`, `CallList`). T1'in açık bıraktığı seçenek (aynı listeyi sunucunun `Welcome`'dan
     hemen sonra kendiliğinden göndermesi) ölçümle kapandı (P18): **düzey 5'te gönderilmez**, numarası ayrılmış kalır; istemci
     listeyi kural 6'daki gibi okur.
- **Sunucunun kuralı** (T1 d). (i) Her `api` düğümü kendi bağlantıları için, SQL'den: `RINGING` bir satırı olan her canlı
  arama (çalan arama, ya da biri yanıtlamış ve öteki üyeleri hâlâ çalan grup araması), o satırlar çaldıkça en çok beş saniyede
  bir (`CallContract.MaxReannounceSeconds`), satırı `RINGING` olan katılımcılarından o düğümde bağlantısı olanlara kişiye ait
  ipucuyla yeniden duyurulur (aynı sürüm, güncel `ringRemainingMs`). Duyuru küme bağlantısından geçmez ve tek bir düğüme
  bağlı değildir: yayımlayan düğüm yazdıktan sonra ölse de, düğümler arası bağlantı kopuk kalsa da bağlantısı ayakta olan
  karşı taraf çalar. Çalma bitişi geçmiş satır ve odası yerleşmemiş arama duyurulmaz; oturan kişiye yeniden söylenmez. Düğüm,
  duyurduğu bir satır artık çalmıyorsa (başka cihazda kabul, ret, iptal, süre dolumu, aramanın bitişi) o kişinin güncel
  ipucunu o düğümdeki bağlantılarına bir kez daha gönderir; olağan işleyişte bu, yazmanın kendi ipucunun tekrarıdır. (ii)
  Düğümler arası bir bağlantı her kurulduğunda (ilk kuruluş ve kopuştan sonraki kuruluş) düğüm, yerel bağlantısı olan
  kişilerin canlı aramalarını SQL'den okur ve kişiye ait ipuçlarını yeniden gönderir. Bu yüzden istemci aynı ipucunu iki kez
  almaya hazırdır (kural 1). Kapsanmayan (P70 f): bağlantı kopuk kaldıkça oturmuş kişi öteki değişiklikleri geç öğrenir;
  örneğin bir ret arayanın istemcisine kendi çalma süresi bitip aramayı okuduğunda ulaşır, arama kartı ve sohbet mesajları
  bağlantı dönünce gelir (M2'den beri sohbetin özelliği). Bağlantıdan gelip cihazın düğümü onu kendi geçişinde okumadan
  (gelişinden sonra en çok 3 sn) duran bir çalma da, durmanın kendi ipucu kaybolduysa (sessizce ölen, kalp atışı süresi dolunca
  fark edilen bağlantı ya da durmayı atlayan bir boşluk) kapsanmaz: o satırı hiçbir şey hatırlamaz, cihaz kendi çalma bitişine
  kadar çalar ve aramayı sonra okur (kural 4). Bağlantı kopukken başka düğümdeki bir kabul kişinin öteki cihazını o cihazın
  düğümünün bir geçişi içinde (~3 sn) susturur; `docs/m5-plan.md` 1.3 satır 4 (b)'nin bir saniyesi, yazmanın kendi ipucunun
  ulaştığı olağan işleyişindir.
- Süren aramada medya bağlantısı ikinci tanıktır (T1 e): oda kapanınca istemci bunu LiveKit'ten de görür ve aramayı okur.

### Arama uçları (T2, T3, T5, T6)

Uçlar oturum ister (M1 kuralları); gövdeler ve hata gövdeleri sohbet API'sinin biçimindedir ("HTTP API (M2)", "Hata eşlemesi";
M5'in kodları "Arama hata kodları (M5)"). Yoldaki biçimce geçersiz kimlik var olmayan kimlik gibi `404` alır. **Aramayı görebilen**:
konuşmaya bağlı aramada konuşmanın şu anki üyesi; bağlantılı toplantıda aramada satırı olan kişi (`REMOVED` dahil; `join` ayrıca
doğru sırrı veren kişiyi kabul eder). Göremeyen herkes, aramanın var olup olmadığından bağımsız olarak, her uçta aynı
`404 not_found`'u alır, hiçbir zaman `403` almaz (T3). **Hız** (T3): yeni arama ve yeni bağlantılı toplantı kullanıcı başına ayrı bir
başlatma kovasındandır (yalnız `201` düşer: canlı aramanın ya da aynı `requestId`'nin yanıtı düşmez); öteki arama yazmaları, bağlantıyla katılım (sırla `join`) dahil, ortak bir
arama kovasındandır (bağlantıyla katılımın kendi ayarı yoktur; ayarlar `Yanki:Media:CallStartsPerMinute`, `CallStartBurst`, `CallRequestsPerSecond`, `CallRequestBurst`;
varsayılanlar `CallContract`'ta); okumalar kovasızdır. Bütün `requestId`'ler UUID'dir (UUIDv7 önerilir).

**Arama nesnesi** (`CallDto`; boş alanlar yazılmaz): `id`, `kind`, `state`, `version`, `startedBy`, `startedAt`; `conversationId`
(bağlantılı toplantıda yok), `outcome` (yaşarken yok), `answeredAt` (sürüyor olduğu an; toplantıda başlangıç), `endedAt`, `ringDeadline`
(yalnız aramada `RINGING` bir satır varken: çalan arama ya da öteki üyeleri hâlâ çalan grup araması), `webinar` (yalnız `true`), `title` (bağlantılı toplantının isteğe bağlı başlığı), `secret` (bağlantılı toplantının
sırrı: yalnız aramada `REMOVED` olmayan satırı olan kişiye, P4), `seat` (çağıranın kendi yeri: `{"state", "role", "requestId"?}`;
satırı yoksa yok; `requestId` yalnız koltuğu bir istek tutuyorsa), `participants` (yalnız `GET /api/v1/calls/{id}`:
`[{"userId", "state", "role"}]`; başkasının koltuk isteği hiçbir zaman yazılmaz).

**Medya nesnesi** (`{"url", "token"}`, T5–T7): `url` düğümün kendi kökeninde bir `wss://` sinyal adresidir; istemci için opaktır
(biçimi vekilindir). `token` koltuğun kısa ömürlü medya belirtecidir ve hemen kullanılır; yenisi aynı `requestId` ile `locate`'ten
alınır. Koltuğu ipucuna ya da okumasına göre hâlâ kendi `requestId`'siyle `JOINED` olan istemci, medya düğümünün reddettiği
belirteci bitiş saymaz; istemci odadan düşürülmüş olsun (webinar'da yayın hakkı geri alınan kişi, P28) ya da belirteç yeni bir
kabulden, katılımdan veya `locate`'ten gelmiş olsun (konuşmaya geri eklenen kişinin katılımı bir iptalin iki saniyelik penceresine
denk gelebilir, P36) aynıdır: aynı `requestId` ile `locate` eder ve iptalin sürdüğü iki saniye boyunca saniyede bir kez yeniden
dener, sonra T6'nın olağan aralığıyla sormayı sürdürür. `locate`'ten gelen yeni bir `url` ve `token` çifti (başka düğüm ya da
yeniden kurulmuş oda, P29) aramanın sonu değildir: istemci yeni çiftle yeniden bağlanır; medya bağlantısı gittikten sonra gelen
çifti `url`'si öncekiyle aynı olsa da kullanır (P40 a). İkisi de günlüğe yazılmaz; istemci kitaplığı belirteci sinyal adresinin sorgusunda taşıdığından vekilin ve istek günlüğünün
hiçbir satırı medya yollarının sorgusunu yazmaz (T7).

**Yanıtlar**: `{"call", "serverTime"}`; koltuğa medya veren isteklerde `{"call", "media", "serverTime"}`; listede `{"calls",
"serverTime"}`. `serverTime` yanıtın kurulduğu andaki sunucu saatidir.

| Uç | Gövde → yanıt | Sıra (ilk başarısız adımın yanıtı döner) |
|---|---|---|
| `POST /api/v1/conversations/{id}/calls` | `{"requestId", "mode": "ring" \| "meeting", "webinar"?}` → `201` yeni arama; `200` canlı arama ya da tekrar | biçim (`requestId` yok ya da UUID değil, `mode` yok, `webinar` `ring` ile) → `400`; üye değil ya da konuşma yok → `404`; arşivli konuşma → `403`; düğümde medya yapılandırılmamış → `503 media_unavailable`; aynı `(başlatan, requestId)` → `200` o aramanın güncel hâli ve aynı koltuk için yeni çift (arama bittiyse `409 call_ended`); konuşmada canlı arama var → `200`: çağıran o aramada çalıyorsa kabul, değilse katılım (kabulün ve katılımın kendi adımlarıyla: `403 call_removed`, `422 call_full`, `503`); `ring` ama konuşma kanal ya da üye sayısı `ringMaxMembers`'ı aşan grup → `422 ring_not_allowed`; başlatma kovası → `429`; sağlıklı medya düğümü yok → `503 media_unavailable` (hiçbir şey yazılmaz); oluşturma, sonra odanın yerleştirilmesi, sonra duyuru → `201` (`ring`: DM'de `DIRECT`, grupta `GROUP`; `meeting`: `MEETING`, başlatan `host`); oda yerleştirilemezse → `503 media_unavailable` (P20): arama satırı kalır ve `FAILED` biter, ama kimseye duyurulmamıştır (ne çaldı ne listede göründü), kartı yoktur, satırlarının `MISSED`'i cevapsız arama değildir ve bitişi yalnız konuşma ipucuyla gider; aynı `requestId`'nin tekrarı o aramanın `409 call_ended`'ını alır, yeni bir başlatma hemen çalışır |
| `POST /api/v1/meetings` | `{"requestId", "title"?, "webinar"?}` → `201`; tekrar `200` | biçim (`title` dizge değil ya da boş) → `400`; `title` grup başlığı sınırını aşar → `422 limit_exceeded`; medya yapılandırılmamış → `503 media_unavailable`; aynı anahtar → `200` (bittiyse `409 call_ended`); başlatma kovası → `429`; sağlıklı düğüm yok → `503 media_unavailable`; oluşturma (`MEETING`, konuşmasız, `ACTIVE`, yeni sır, oluşturan `host`) |
| `GET /api/v1/calls` | → `200 {"calls", "serverTime"}` | — |
| `GET /api/v1/calls/{id}` | → `200 {"call", "serverTime"}` (`participants` ile) | göremeyen → `404` |
| `POST /api/v1/calls/{id}/accept` | `{"requestId"}` → `200` (medya ile) | biçim → `400`; göremeyen → `404`; arama kovası → `429`; çağıranın satırı `REMOVED` → `403 call_removed`; arama bitti ya da kimsenin yanıtlamadığı aramada çalma bitişi geçti (arama `MISSED` biter) → `409 call_ended`; çağıranın koltuğunu başka bir istek tutuyor → `409 seat_moved`; koltuk sınırı → `422 call_full`; sağlıklı düğüm yok → `503 media_unavailable`; kabul (çağıran `JOINED`, koltuk bu istek; arama `RINGING` ise `ACTIVE` olur, grupta öteki çaldırılanlar çalmayı sürdürür). Satırı çalmayan kişinin (reddetmiş, cevapsız kalmış, ayrılmış ya da satırsız) canlı aramadaki kabulü koltuğu devralmayan bir katılımdır; sürmekte olan aramada kendi bitişinden sonra gelen kabul de öyledir |
| `POST /api/v1/calls/{id}/decline` | → `200` | göremeyen → `404`; arama kovası → `429`; çağıranın satırı `RINGING` ise `DECLINED` ("Durum makinesi"; sürmekte olan aramada yalnız o satır değişir); değilse değişiklik yok, aynı yanıt |
| `POST /api/v1/calls/{id}/cancel` | → `200` | göremeyen → `404`; çağıran arayan değil → `403`; arama kovası → `429`; arama `RINGING` ise (kimse yanıtlamadı) biter (`CANCELLED`); değilse değişiklik yok (yanıtlanmış arama bitmez; arayan ayrılır) |
| `POST /api/v1/calls/{id}/leave` | → `200` | göremeyen → `404`; arama kovası → `429`; çağıranın satırı `JOINED` ise `LEFT` ("Durum makinesi"); satırı `RINGING` ise ret gibi işler (tablonun "ret" satırı: kapatma tuşu çalan aramayı reddeder); değilse değişiklik yok (bitişi geçmiş satır önce `MISSED` olur, ayrılış onu değiştirmez) |
| `POST /api/v1/calls/{id}/end` | → `200` | göremeyen → `404`; yetki yok → `403` (yetki: `DIRECT`'te arayan; `MEETING`'de `host` ve `cohost`; `GROUP`'ta hiç kimse: arayan, çalarken ve kimse yanıtlamamışken `cancel` eder, sürerken herkes gibi ayrılır); arama kovası → `429`; canlıysa herkes için biter (`DIRECT` çalarken `CANCELLED`, öteki durumlarda `COMPLETED`); değilse değişiklik yok |
| `POST /api/v1/calls/{id}/join` | `{"requestId", "secret"?}` → `200` (medya ile) | biçim → `400`; aramayı göremeyen için önce arama kovası → `429`, sonra (bağlantılı toplantıda satırı olmayıp sırrı yanlış ya da eksik olan dahil) → `404`: kovadan düşmeyen bir `404` sırrı tahmin etmeyi sınırsız bırakırdı; görebilen için arama kovası → `429`; `REMOVED` → `403 call_removed`; bitti → `409 call_ended`; koltuk sınırı → `422 call_full`; sağlıklı düğüm yok → `503 media_unavailable`; katılım (aynı istek: aynı koltuk; başka istek: koltuğu devralır; çağıran bu aramada çalıyorsa kabuldür) |
| `POST /api/v1/calls/{id}/locate` | `{"requestId"}` → `200` (medya ile) | biçim → `400`; göremeyen → `404`; arama kovası → `429`; `REMOVED` → `403 call_removed`; bitti → `409 call_ended`; bu istek koltuğu tutmuyor → `409 seat_moved`; sağlıklı düğüm yok → `503 media_unavailable`; aynı koltuk için yeni çift. Aramanın düğümü sağlıksızsa oda önce sağlıklı bir düğüme taşınır (T6; durum korumalı: ilk `locate` taşır, ötekiler aynı düğümü alır; eski düğüme ulaşılabiliyorsa oda orada silinir). Düğüm sağlıklıyken de oda düğüme sorulur (P29; arama başına tek sorgu, yanıtı birkaç saniye geçerli): oda yoksa ya da kimliği kayıttakinden başkaysa (düğüm iki yoklama arasında yeniden başladı) oda aynı durum korumalı yoldan yeniden kurulur (aynı düğüm olabilir; o arada başka bir istek ya da mutabakat kurduysa o yer geçerlidir), yani yanıttaki düğüm ve oda sağlıklı düğümde de değişebilir ve her istemci yürürlükteki yeri alır; oda hiçbir düğümde yeniden kurulamazsa `503 media_unavailable` "şimdi değil" demektir, aramayı bitirmez (istemci geri çekilerek yineler); sorguya yanıt vermeyen düğüm hüküm vermez, yanıt eski yeri taşır |
| `POST /api/v1/calls/{id}/participants/{userId}/mute` | → `200` | göremeyen → `404`; çalan arama (`DIRECT`, `GROUP`) ya da çağıran `host`/`cohost` değil → `403`; arama kovası → `429`; hedefin satırı yok → `404`; hedef `JOINED` değil → değişiklik yok; hedefin mikrofonu LiveKit'in oda hizmetiyle susturulur (uzaktan açma yoktur). Satır geçişi değildir: sürüm artmaz, ipucu gitmez; susturulan bunu medya kitaplığından görür |
| `DELETE /api/v1/calls/{id}/participants/{userId}` | → `200` | göremeyen → `404`; çalan arama ya da çağıran `host`/`cohost` değil, ya da hedef `host` ya da çağıranın kendisi → `403`; arama kovası → `429`; hedefin satırı yok → `404`; zaten `REMOVED` → değişiklik yok; çıkarma (`REMOVED`, kim ve ne zaman; LiveKit'te odadan çıkarılır) |
| `PUT /api/v1/calls/{id}/participants/{userId}/cohost` | `{"cohost": true \| false}` → `200` | biçim → `400`; göremeyen → `404`; çalan arama ya da çağıran `host` değil, ya da hedef çağıranın kendisi → `403`; arama kovası → `429`; hedefin satırı yok ya da `REMOVED` → `404`; rol zaten istenen → değişiklik yok; yazma (`cohost`; geri alınınca `participant`, webinar'da `viewer`). Webinar'da hak verme canlı bağlantıda uygulanır; geri alma (P28) kişiyi iptal anı yazılarak odadan düşürür, koltuğu ve `requestId`'si durur: istemci "aramam nerede" ile izleyici belirteci alır |

- Hiçbir yazma bir SQL transaction'ını LiveKit'e ya da aktarıcıya yapılan bir çağrı boyunca açık tutmaz. Aramaların kilitleri
  konuşma kilitleriyle birlikte alındığında aramalar sonda gelir: `teams` → `conversations` → `conversation_members` → `attachments`
  → aramalar ("Takımlar ve kanallar", Kilit sırası).
- Her geçiş commit edildikten sonra "Arama ipucu"ndaki ipuçları gider.
- **Yerleşmemiş arama** (P20). Odası bir medya düğümüne yerleşmemiş aramayı hiçbir şey duyurmaz (ipucu, liste, yeniden duyuru,
  onarım); başlatmanın isteği oluşturma ile yerleştirme arasında ölürse arama böyle kalır. Ona ilk gelen başlatma tekrarı,
  konuşmadaki başlatma ya da kabul odayı yerleştirir ve aramayı duyurur (oluşan aramanın ipuçları), sonra kendi adımlarını işler;
  hiçbir düğüm odayı almazsa arama başlatmanın 503 satırındaki gibi `FAILED` biter. Kimse gelmezse çalan aramayı çalma bitişi
  her arama gibi bitirir (yeniden duyurulmadan); çalma süresi olmayan aramayı (toplantı) sunucu, yerleşimsiz bir dakikadan sonra
  `FAILED` bitirir. Nasıl biterse bitsin duyurulmamıştır: bitişi yalnız konuşma ipucuyla gider, kartı ve push'u yoktur, satırlarının
  `MISSED`'i cevapsız arama değildir.

### Durum makinesi ve yarışlar (T3)

| Olay | Kim | Arama | Satırlar | Sonuç |
|---|---|---|---|---|
| başlatma `ring` | DM'nin ya da küçük grubun üyesi | yeni, `RINGING`; bitiş = şimdi + `ringSeconds` | arayan `JOINED` (koltuk başlatmanın isteği), öteki üyeler `RINGING` | — |
| başlatma `meeting`, bağlantılı toplantı | konuşmanın üyesi; oturum açmış herkes | yeni, `ACTIVE` | başlatan `JOINED`, `host` | — |
| kabul, ya da çaldırılanın katılımı | çaldırılan (ya da aramayı görebilen) | `RINGING` ise `ACTIVE` | çağıran `JOINED`; grupta öteki `RINGING` satırlar bitişe dek çalmayı sürdürür | — |
| ret; satırı `RINGING` olanın ayrılışı | satırı `RINGING` olan (bitişten önce) | `RINGING` `DIRECT`: biter; `RINGING` `GROUP`: `RINGING` satır kalmadıysa biter; `ACTIVE`: değişmez | `DECLINED` | biterse `DECLINED` |
| iptal (kimse yanıtlamamışken); arayanın çalarken ayrılması; `DIRECT`'te arayanın çalarken herkes için bitirmesi | arayan | `RINGING` ise biter; `ACTIVE` ise değişmez | `RINGING` → `MISSED` | `CANCELLED` |
| çalma bitişi (sunucunun işi; bitişi geçmiş satırları bulan her olay da önce bunu uygular) | sunucu | `RINGING` ise biter; `ACTIVE` ise sürer | `RINGING` → `MISSED` | `RINGING` idiyse `MISSED` |
| ayrılış; koltuğu tutan oturumun bitişi; medyası 45 saniye boyunca dönmeyen koltuk (mutabakat, P48) | `JOINED` | `ACTIVE` `DIRECT`: biter; `ACTIVE` `GROUP` ve `MEETING`: `JOINED` satır kalmadıysa biter (kalan `RINGING` satırlar o zamana dek çalmayı sürdürür) | `LEFT`; arama biterse `RINGING` → `MISSED` | biterse `COMPLETED` |
| bu koltuğun LiveKit oturumunun ayrıldığı (webhook) ya da koltuğun odada bulunmadığı (mutabakat); aramanın yerinin değişmesi (bütün koltuklar) | sunucu | değişmez | `JOINED` kalır, "medyası şu andan beri yok" diye işaretlenir (işaret varsa anı değişmez); aynı koltuğun yeni medya oturumu işareti kaldırır (P48) | — |
| herkes için bitirme | `DIRECT`'in arayanı; `MEETING`'in `host`'u ve `cohost`'ları (`GROUP`'ta kimse) | canlıysa biter | `JOINED` → `LEFT`, `RINGING` → `MISSED` | `COMPLETED` (`DIRECT` çalarken `CANCELLED`) |
| çıkarma | `host`, `cohost` | `JOINED` satır kalmadıysa biter | hedef `REMOVED` | biterse `COMPLETED` |
| konuşmadan çıkma (P19: kişi konuşmadan çıkarıldı ya da ayrıldı; satırı `RINGING` ya da `JOINED`) | sunucu | `JOINED` satırda ayrılıştaki gibi; `RINGING` satırda retteki gibi (aynı kural: `RINGING` `DIRECT` biter, `RINGING` `GROUP` çalan satır kalmadıysa biter, `ACTIVE` değişmez) | `JOINED` → `LEFT` (LiveKit'ten iptal anı yazılarak düşürülür; bu düşürme medya düğümüne ulaşmazsa kişinin koltuksuz bağlantısı her bulunuşunda (katılım webhook'u ya da mutabakat), kişi aramanın konuşmasının üyesi olmadığı sürece, yine iptal anı yazılarak düşürülür: elindeki belirteç odayı bir daha açmaz; konuşmanın üyesi olan birinin koltuksuz bağlantısı ise yalnız düşürülür), `RINGING` → `DECLINED` (kişiye cevapsız arama düşmez); satır `REMOVED` olmaz: kişiyi dışarıda yalnız üyelik tutar, arama sürerken yeniden üye olan katılabilir | `JOINED` satırda ayrılıştaki gibi; `RINGING` satırda retteki gibi (biterse `DECLINED`) |
| oda bitti (webhook ya da mutabakat; bu düğüm ve oda kimliği) | sunucu | canlıysa biter | `JOINED` → `LEFT`, `RINGING` → `MISSED` | medyası olan `JOINED` satır kalmamışsa (hiç kalmamış ya da kalanların hepsinin medyası gitmiş, P48) `COMPLETED`, kalmışsa ya da arama çalıyorsa `FAILED` |
| oda yerleştirilemedi (yerleşmemiş arama, P20: hiçbir medya düğümü odayı almadı ya da yerleşimsiz toplantı bir dakikayı geçti) | sunucu | biter | `JOINED` → `LEFT`, `RINGING` → `MISSED` | `FAILED` |

Odası yerleşmiş bir aramayı ne odanın medya düğümünde kaybolması (oda yeniden kurulur, P29) ne medya düğümünün yapılandırmadan
çıkarılması (mutabakat o aramayı ne bitirir ne taşır, P45) bitirir; medya tarafının aramayı olağandışı bitirmesi "oda bitti"
satırıdır.

Her geçiş tek bir durum korumalı güncellemedir: ya kazanır ya da bulduğu durumu söyler; aynı isteğin tekrarı zararsızdır. Biten
aramanın sonucu bir kez yazılır, değişmez. Yarışlar:

- **İki cihazın aynı anda kabulü.** Aynı kişinin iki ayrı isteği: satır `RINGING` → `JOINED` güncellemesinden ilki kazanır (koltuk
  onun isteği, arama `ACTIVE`). İkincisi satırı başka bir istekle `JOINED` bulur ve `409 seat_moved` alır ("başka cihazda
  yanıtlandı"); o cihaz zaten `seatRequestId`'yi taşıyan kişiye ait ipucunu alır ve susar. Koltuğu yalnız `join` devralır;
  `locate` koltuğu tutmayan bir istekle aynı `409`'u alır.
- **Kabul ile iptal.** Arama durumu üzerindeki güncellemelerden ilki kazanır. İptal önce commit ederse kabul `409 call_ended` alır.
  Kabul önce commit ederse iptal aramayı `ACTIVE` bulur, değişiklik yapmaz ve `200` ile güncel durumu döner: arayan zaten koltuğundadır
  ve isterse ayrılır.
- **Kabul ile çalma bitişi.** Bitişe sunucunun saati karar verir: bitişi geçmiş `RINGING` satırları bulan her olay önce onları
  `MISSED` yapar (aynı güncellemede; bitiş işinin koşup koşmadığından bağımsız), olayı ondan sonra karara bağlar. Kimsenin
  yanıtlamadığı aramada bitişten sonra gelen kabul `409 call_ended` alır ve arama `MISSED` biter. Sürmekte olan aramada (grupta biri
  yanıtlamış) kişinin kendi bitişinden sonra gelen kabulü satırını önce `MISSED` yapar, sonra boş koltuğu alan bir katılım olarak
  işler: kişi aramaya girer, satırı `JOINED` biter. Bitiş işi çalan satır bulmazsa hiçbir şey değiştirmez.
- **Ret ile çalma bitişi.** Rette de bitişe sunucunun saati karar verir. Bitişte ya da sonra gelen ret çalan satır bulmaz: satır
  `MISSED`'dir (bitiş işi koşmamışsa ret aynı güncellemede önce onu `MISSED` yapar) ve ret hiçbir şeyi değiştirmez, `200` ile güncel
  durumu döner. Kimsenin yanıtlamadığı arama `MISSED` biter; bitiş işinin retten önce ya da sonra koşması sonucu değiştirmez.
  İstemci kendisine verilen bitişte reddetme seçeneğini kaldırır; geç gelen ret yalnız yolda olan bir istektir. Satırı `RINGING`
  olanın ayrılışı da aynı kurala uyar.
- **Aynı konuşmada ikinci başlatma.** Tekil dizinde kaybeden başlatma var olan canlı aramayı okur ve onunla yanıt verir (`200`,
  canlı aramayı bulan yol). İki kişinin birbirini aynı anda araması böylece tek aramada buluşur: ikinci başlatan ilk aramada
  çaldırılan olduğundan başlatması kabuldür.
- **Aramayı boşaltan ayrılış** ve **son ret**: yukarıdaki tablo; ikisi de bitişi aynı güncellemede yazar.

### Toplantılar (T9, K9)

- Toplantı türü `MEETING` olan bir aramadır: bir konuşmada başlatılır (`mode: "meeting"`, konuşmanın her türünde, kişinin yazabildiği
  her konuşmada) ya da bağlantıyla açılır (`POST /api/v1/meetings`, konuşmasız). Yalnız oturum açmış kullanıcı katılır (her uç oturum
  ister); lobi ve misafir yoktur (v1.1).
- **Kim katılır.** Konuşmaya bağlı toplantıya konuşmanın şu anki üyeleri; bağlantılı toplantıya sırrı bilen kurum kullanıcıları ve
  aramada `REMOVED` olmayan satırı olan kişiler. Yanlış sır var olmayan toplantıyla aynı yanıtı alır (`404`).
- **Bağlantı sırrı** (P4): 32 rastgele bayt, bağlantıda base64url (dolgusuz, 43 karakter). Olduğu gibi saklanır (parola değildir:
  oturum açmış kurum kullanıcıları arasında bir yetenektir), sabit zamanlı karşılaştırılır, günlüğe yazılmaz, yalnız toplantıda
  `REMOVED` olmayan satırı olan kişiye `call.secret` olarak döner. Bağlantıyı web uygulaması kurar; sır adresin parça (`#`) kısmında
  durur, böylece hiçbir istek satırına ve sunucu günlüğüne girmez.
- Bağlantılı toplantının isteğe bağlı başlığı grup başlığı gibi sınırlıdır (`Yanki:Chat:MaxGroupTitleLength`) ve aramayı okuyabilen
  herkese görünür.
- **Sahip denetimleri** sunucudan, LiveKit'in oda hizmetiyle uygulanır (arayüzden değil): susturma (uzaktan açma yoktur), çıkarma,
  herkes için bitirme `host` ve `cohost`'undur; ortak sahip yapmak ve geri almak yalnız `host`'undur. `host` çıkarılamaz ve ortak
  sahipliği değiştirilemez; `host` ayrılınca toplantı sürer, `cohost`'lar denetimlerini korur (M5'te sahiplik devri yoktur).
- **Rol değişikliği kişiye medya sunucusundan ulaşır (P50, P53).** İpucu rol taşımaz ve ipucu okuma başlatmaz. Webinar dışında ortak
  sahip yapılan ya da geri alınan, koltuğu olan kişinin LiveKit katılımcısının üstverisine yazma işlendikten sonra rolün adı, iki nokta
  ve aramanın o yazmadaki sürümü yazılır (`cohost:41`, `participant:42`; odadakilere görünür, kişiler listesindeki rol gibi): değer
  her yazmada öncekinden farklıdır. İstemci değeri hiç okumaz: canlı oturumunda kendi üstverisinin her değişmesi "oku" demektir. O
  zaman istemci kişinin arama listesini (`GET /api/v1/calls`: her arama kişinin kendi koltuğu ve rolüyle, katılımcı listesi olmadan)
  bir kez okur ve rolü okumadan alır; kendi her medya oturumu bağlandığında da (pencerenin ilki dahil) bir kez okur, çünkü oturum
  yokken yazılan üstveri ona ulaşmaz. Üstveri yazılamazsa rol yine değişmiştir ve istek düşmez; kişi rolü sonraki okumasında görür.
  Webinar'da yayın hakkının değişmesi kişiye zaten ulaşır, üstveri yazılmaz.
- **Webinar** oluşturmada seçilir ve değişmez. `host` ve `cohost` yayınlar; öteki herkes `viewer`'dır. Belirteç her izni açıkça
  yazar (yazılmayan verilmiş sayılır, T5): katılma ve abone olma herkese; yayın, veri gönderme ve yayın kaynakları (kamera,
  mikrofon, ekran, ekran sesi) yalnız yayınlayana; kendi üstverisini değiştirme, gizli katılım, kayıt ve oda yönetimi hiç kimseye.
  İzleyicinin yayını LiveKit'te reddedilir, yalnız arayüzde değil.
- Katılımcı sınırı `maxCallParticipants`'tır; aşan kabul, katılım ya da başlatma `422 call_full` alır.
- Konuşmada başlayan toplantı konuşmanın üyelerine konuşma ipucuyla duyurulur; istemci bandı çizer ve konuşmanın bildirim düzeyine
  göre sıradan bir bildirim gösterir; zil değildir (T11). Bağlantılı toplantı kart bırakmaz (T10).

### Arama kartı ve konuşmada süren arama (T10, T11)

- Konuşmaya bağlı bir arama bittiğinde (hangi sonuçla olursa olsun; yalnız hiç duyurulmamış, odası yerleşmemiş arama hariç: "Arama
  uçları", yerleşmemiş arama) sunucu o konuşmaya, konuşma o arada arşivlenmiş olsa da (kart olanın kaydıdır, P31 a), türü
  `MESSAGE_KIND_CALL` olan **tek** bir mesaj yazar. Göndereni aramayı başlatandır (arayan ya da toplantıyı başlatan); kart üyelik kanıtı istemeyen ayrı bir yazma
  girişiyle yazılır (başlatan o arada konuşmadan ayrılmış olabilir). Kartı tek yapan, kartın mesajının aramanın kaydına aynı
  işlemde yazılmasıdır; mesajın anahtarı (`clientMsgId`) başlatan ile arama kimliğinden türetilen anahtardır, başlatanın istemcisi o
  anahtarı önce kendi bir mesajı için kullandıysa yeni bir anahtardır. Telde mesajın gövdesi, `metadata`'sı ve eki yoktur; `call` (`CallCard`) taşır: `callId`, `kind`,
  `outcome`, `startedAt`, `durationSeconds` (sürmüş olduğu saniye; hiç sürmediyse yok). Kimlerin katıldığı kartta yoktur. Kart mesaj
  satırının kendisinde saklanır (`docs/data-model.md` "Arama kartının saklanması"): geçmiş, değişiklikler, oynatma ve eşitleme onu
  birleştirme olmadan, var olan okumalarıyla taşır.
- Kart sıradaki `seq`'i alır ve geçmiş, değişiklikler, oynatma, eşitleme ile her mesaj gibi akar. **Kart kimsenin okuma yerini
  oynatmaz**: başlatan dahil hiçbir üyenin okuma imleci ilerlemez; mention sayacı ve `lastEveryoneSeq` kimse için değişmez (kartın
  mention listesi yoktur). Sunucunun sayımıyla kart konuşmanın `lastSeq`'ini bir artırır: `/sync`'in `lastSeq − lastReadSeq`'i (bir
  üst sınır, "Okunmamış sayısı (istemci)") başlatan dahil her üye için bir büyür, `mentionCount` hiçbir üye için değişmez.
  İstemcide başlatan dışındaki üyeler kartı her mesaj gibi okunmamış sayar; başlatanın istemcisi onu kendi mesajı olarak (`X`'e
  girer) okunmamış saymaz, ama imlecini ve mention tabanını onunla ilerletmez ("Mention ve sayaçlar (T4)" kural 2 (b)'nin ve
  "Okundu"nun M5 istisnası). Düzey 4 sekme kartı "desteklenmeyen mesaj" olarak gösterir ve kendi kök mesajı sayıp yerel imlecini
  ilerletebilir; bir sonraki `/sync`'ine dek ayrışır (kabul edilen geçiş durumu, "Düzey 5 (T16)").
- **Cevapsız arama kişinindir.** Bir kişi için cevapsız arama, o kişinin aramadaki satırının `MISSED` bitmesidir: çaldırıldı,
  yanıtlamadı ve bitişten önce reddetmedi; çalması bitişte doldu ya da arama o çalarken bitti (arayan vazgeçti, son oturan
  ayrıldı). Bitişten önce reddeden, yanıtlayan ve hiç çaldırılmamış üye (örneğin aramadan sonra konuşmaya katılan) için cevapsız
  arama yoktur; odası hiç yerleşmemiş (kimseye duyurulmamış) aramada da yoktur ("Arama uçları", yerleşmemiş arama). Bitişte ya da sonra gelen ret satırı değiştirmez ("Ret ile çalma bitişi"). Açık istemci bunu
  kişinin kendi bağlantılarına giden ipucundan (`ownState` `MISSED`) ya da okumadan öğrenir; push kuralının cevapsız araması da bu
  satırdan doğar ("Push kuralı (T15 a)"). Ayrı bir cevapsız arama sayacı yoktur: kart, öteki her mesaj gibi okunmamış bir mesajdır.
  Kartın metni aramayı anlatır (şu kadar sürdü; kimse yanıtlamadı; arayan vazgeçti), okuyanı değil: kart kişiye özgü alan
  taşımaz.
- **Mesaj işlemleri.** Kart düzenlenemez (`EditMessage` → `FORBIDDEN`, M3 tablosunun kodu). Silme her mesajdaki gibidir (gönderen,
  kanalda moderatör); silme `call`'ı da boşaltır, `kind` kalır. Kart bir thread kökü olabilir ve tepki alabilir (kural değişmez).
  Gövdesi olmadığı için mesaj aramasında ("Arama (M3, T10)") hiçbir zaman isabet değildir; `has=file` onu bulmaz.
- **Çerçeveye sığma.** Kart sabit bir terimle formüle girer: `MessageStateSize.CallCardBytes` = 256 bayt (en uzun tür ve sonuç
  adları, en geç an dokuz kesir hanesiyle, en büyük süre; birim testi en kötü kartı telin kodlayıcısıyla kurar); birimle
  `CallCardUnits` (43). Bu terim kartın saklanan biçimiyle sayılır: biçim satırın `metadata` sütunundadır ve en kısa hâli 46
  birimdir, böylece SQL yanının "gövde + `metadata` birimleri" ölçümü kartı zaten içerir. Tepki ve düzenleme partileri kart için
  hiçbir şey eklemez; kartlı ve kartsız mesaj M4'teki gibi ölçülür. `CallCardUnits` saklanan biçimin karşılaması gereken alt
  sınırdır, ölçüme eklenecek bir terim değildir.
- Düzey 4 istemci kartı "desteklenmeyen mesaj" olarak gösterir ("Düzey 5 (T16)").
- **Süren arama konuşmada** (T11). Kart bitişte yazıldığı için süren aramayı mesaj değil canlı durum gösterir: `GET /api/v1/calls`
  kişinin üyesi olduğu konuşmalardaki canlı aramaları da döner; başlangıç ve bitiş konuşma ipucuyla duyurulur. Web konuşmanın üstündeki
  "sürüyor, katıl" bandını bundan çizer (K8'in çalmayan büyük grubu ve kanal dahil). `/sync` satırı değişmez.

### Arama hata kodları (M5)

WebSocket'te yeni kod yoktur. HTTP'de yeni `code`'lar yalnız M5 uçlarındadır:

| HTTP | `code` | Ne zaman | İstemci |
|---|---|---|---|
| 422 | `ring_not_allowed` | `ring` ile başlatma kanalda ya da üye sayısı `ringMaxMembers`'ı aşan grupta | kalıcı; orada yalnız toplantı sunar |
| 409 | `call_ended` | kabul, katılım, `locate` ya da başlatma tekrarı bitmiş aramaya, ya da kimsenin yanıtlamadığı, bitişi geçmiş zile | kalıcı; çalmayı durdurur, aramayı okur |
| 403 | `call_removed` | çıkarılmış kişinin kabulü, katılımı, `locate`'i ya da canlı aramaya başlatmayla girişi | kalıcı; "toplantıdan çıkarıldınız" |
| 422 | `call_full` | koltuk sınırı (`maxCallParticipants`) | kalıcı; kullanıcı isterse yeniden dener |
| 409 | `seat_moved` | kabul ya da `locate`: kişinin koltuğunu bu istek tutmuyor (başka bir istek tutuyor ya da, `locate`'te, koltuk bırakılmış) | kalıcı; çalmayı durdurur, "başka cihazda yanıtlandı" ya da "başka cihazda sürüyor" (grup aramasında ve toplantıda önce aramayı okur); bu cihaz ancak kullanıcı isterse yeni bir istekle `join` eder |
| 503 | `media_unavailable` | sağlıklı medya düğümü yok, hiç yapılandırılmamış ya da oda yerleştirilemedi (sohbet sürer; `api` düğümü hazır kalır, T6) | başlatma, kabul ve katılım kendiliğinden yinelenmez, kullanıcıya söylenir; `locate` (medya kitaplığı yeniden bağlanırken) geri çekilmeyle yinelenir |

Öteki yanıtlar sohbet API'sinin kodlarıdır: `400 bad_request`, `403 forbidden` (eylem yetkisi: arayan olmayanın iptali, sahip olmayanın
denetimi, arşivli konuşma), `404 not_found`, `422 limit_exceeded` (başlık), `429 rate_limited`, `503 unavailable` (geçici arka uç
sorunu). Ayırt edilenler istemcinin farklı davrandığı yerlerdir; birleştirilenler (`404`: arama ya da konuşma yok, üye değil, bağlantılı
toplantıda satır yok ve sır yanlış) ayırt edilince bir şeyin varlığını sızdıracak yerlerdir.

### Cihazlar ve web push (T15)

- **Cihaz.** `PUT /api/v1/devices/{id}`, gövde `{"platform", "name", "appVersion"}` → yeni cihaz `201`, bilinen `200`; gövde ikisinde
  de `{"device": {"id", "platform", "name", "appVersion"}}`. `{id}` istemcinin bir kez ürettiği ve profilinde sakladığı UUID'dir.
  `platform` var olan kümedendir (`web`, `windows`, `mac-os`, `linux`, `android`, `ios`; masaüstü uygulaması `windows`), `name` 1–100,
  `appVersion` 1–32 karakter. Kayıt oturumun cihazını belirler. Başka bir kişinin oturumuyla gelen cihaz kimliği o kişiye geçer
  (ortak bilgisayar): önceki kişiden ona bağlı hiçbir şey (abonelik dahil) kalmaz. Sıra: `{id}` UUID değil, gövde biçimi ya da
  `platform` `unknown` → `400`; uzunluk → `422 limit_exceeded`; yönetim kovası ("Sınırlar ve hız (M3)", P6) → `429`; yazma. Cihaz
  kaydı push içindir (P38 a): web istemcisi cihazını push'a abone olmadan hemen önce ve sürümü değişince kaydeder; push
  kullanmayan oturum kayıt isteği göndermez ve sunucu bağlantı açılışında böyle bir istek beklemez (mobil kendi kuralını M6'da
  yazar). `Hello.deviceId` aynı kimliği taşıyabilir; sunucu ona dayanmaz.
- **Web push aboneliği.** `PUT /api/v1/push/web`, gövde tarayıcının `PushSubscription`'ı: `{"endpoint", "p256dh", "auth"}` → adres
  yeni ise `201 {}`, kayıtlı bir adresi değiştirdiyse `200 {}`. Abonelik oturuma (ve onun üzerinden kişiye ve cihaza) aittir; adres
  başına tek abonelik vardır, aynı adresin yeniden kaydı satırını değiştirir. `endpoint` en çok 2.048 ASCII karakterlik, 443
  kapısında bir `https` adresidir (kullanıcı bilgisi ve parça yok, ana makine adı var); `p256dh` 65 baytın (sıkıştırılmamış P-256
  noktası) base64url'ü, `auth` 16 baytın. Sıra: push kapalı → `409 push_disabled`; biçim → `400`; oturumun kayıtlı cihazı yok →
  `409 device_required`; adresin ana makinesi kurumun izinli listesinde değil → `422 push_endpoint_refused`; yönetim kovası → `429`;
  yazma.
- `DELETE /api/v1/push/web` → `204`: çağıran oturumun bütün aboneliklerini siler; yinelenebilir; yönetim kovası.
- **Ömür.** Çıkış ve oturumun iptali o oturumun aboneliklerini aynı işlemde siler (ortak bilgisayarda sonraki kişiye bildirim gitmez);
  süresi dolan oturumun aboneliği push kuralınca kullanılmaz ve silinir; push hizmetinin "yok" dediği (`404`, `410`) abonelik silinir;
  el değiştiren cihazın abonelikleri silinir. Sunucunun web push anahtarı değişince bütün abonelikler geçersizdir (istemcinin
  yaptığı "Duyuru"dadır).
- **Duyuru** (T15 e, P21, P23). `Welcome.limits.webPushPublicKey`, push o düğümde işler durumdayken (açık, dışarı çıkış yolu var,
  `Yanki:Push:Subject` verilmiş, anahtar üretilmiş) sunucunun VAPID açık anahtarıdır (65 bayt, base64url).
  Web uygulaması yalnız duyuru varken ve kişi tarayıcı bildirimlerini açmışken abone olur. Duyurunun olmaması "şimdi abone olma"
  demektir, aboneliği bırakmak değil: anahtarı geçici olarak okuyamayan bir düğüm de onu duyurmaz. Tarayıcıdaki abonelik yalnız
  üç yerde bırakılır: çıkışta (`DELETE` ile silinir ve bırakılır); sunucu bir abonelik isteğine `409 push_disabled` dediğinde;
  duyurulan anahtar aboneliğin yapıldığı anahtardan farklı olduğunda (bırakılır ve yeni anahtarla yeniden abone olunur). Push
  kapalıyken sunucu dışarı istek atmaz; kullanılmayan bir abonelik bu yüzden zararsızdır.
- **Yük.** Push içerik taşımaz: şifrelenmeden önce UTF-8 JSON `{"kind", "conversationId", "messageId"?, "callId"?}`; `kind` `message`
  (yeni mesaj; `messageId`), `missed_call` (kişinin satırı `MISSED` bitti; `callId`) ya da `incoming_call` (`callId`). Ad,
  metin, başlık yoktur. Yük aboneliğin anahtarlarıyla `aes128gcm` olarak şifrelenir (RFC 8291) ve VAPID ile imzalanır (RFC 8292);
  ikisi de iç düğümde yapılır. Başlıklar: `TTL` (gelen aramada ayarlı çalma süresi, `ringSeconds`: her zilde ve her arananda aynı
sayı, P33; ötekilerde 86.400), `Urgency` (gelen aramada
  `high`, ötekilerde `normal`), `Topic` (aynı abonelikte aynı konudaki teslim edilmemiş eski push'un yerini alır). Push hizmetine
  bizden kimlik gitmez (M5, P23 ve P24): `Topic` aboneliğe özgü anahtarlı bir özettir,
  `base64url(HMAC-SHA-256(K, UTF-8(endpoint) || 0x00 || id))`'nin ilk 32 karakteri; `K = HKDF-SHA-256(IKM = sunucunun 32 baytlık VAPID
  gizli anahtarı, salt = boş, info = "yanki/web-push/topic/v1", L = 32)`, `endpoint` aboneliğin kayıtlı adresi, `id` mesaj ve cevapsız
  aramada konuşmanın, gelen aramada aramanın kimliğinin ağ sırasındaki (RFC 9562) 16 baytı. Abonelikler arasında hiçbir konu eşleşmez;
  anahtar değişince bütün konular değişir. İstemci konuyu okumaz ve ondan bir şey çıkarmaz. Şifrelemeden önce yük, sınırlayıcı `0x02`
  ve sıfır dolgusuyla (RFC 8188 §2) 256 bayta tamamlanır: gövde her türde 358 bayttır; tarayıcı dolguyu kendisi atar. İmzanın `sub`
  alanı `Yanki:Push:Subject` ayarıdır (`mailto:` ya da `https:`); sunucunun kendi adresi değildir; ayar yokken push gönderilmez ve
  `webPushPublicKey` duyurulmaz.
- **Bildirimin içeriği** (T15 d). `POST /api/v1/push/notification`, gövde push'un alanları `{"kind", "conversationId", "messageId"?,
  "callId"?}` → `200 {"conversationType", "conversationTitle"?, "senderName"?, "text"?, "attachmentCount"?, "mentionNames"?,
  "mentionsEveryone"?}`: konuşmanın türü, grubun ya da kanalın başlığı (DM, başlıksız grup ve Genel kanalda yok), gönderenin ya da
  arayanın görünen adı, mesajın metni (en çok 200 UTF-16 birimi, bir vekil çiftinin ortasından kesilmez; aramada, silinmiş mesajda ve
  açıklamasız dosyada yok), dosya sayısı, metnin andığı kişiler (M5, P38 b, P44) ve herkese seslenme bayrağı (P44). `mentionNames`
  `[{"id", "displayName"?}]`'dir, yalnız `text` döndüğünde ve boş değilse yazılır: mesajın saklanan mention listesindeki
  (`mentions.userIds`, en çok `maxMentionsPerMessage`) ve kanonik belirteci (`<@kimlik>`, "Mesaj gövdesinin biçimi (K12)") dönen
  metinde geçen her kimlik, listenin sırasıyla, dizinin çözdüğü adla ("Kullanıcı dizini": var olan her kullanıcı satırı, etkin
  olmayan ve bot dahil); dizinin satırı olmayan kimlikte `displayName` yazılmaz. `mentionsEveryone` yalnız `text` döndüğünde ve
  saklanan liste herkese seslendiğinde (`mentions.everyone`) `true` olarak yazılır, öteki durumda yazılmaz. Bildirimin metni bu iki
  alanla K12'ye göre çizilir: `mentionNames`'teki kimliğin belirteci ve `mentionsEveryone` varken `<@everyone>` mention'dır, öteki
  her belirteç kaynak metnidir (iki alan yoksa hiçbir belirteç mention değildir). Adlar ve bayrak metinle aynı okumada, aynı anlık
  görüntüden gelir (düzenlenmiş mesajda bugünkü metnin adları). Örnek:
  `{"conversationType": "group", "conversationTitle": "Proje", "senderName": "Gönderen Kişi", "text": "<@0190f0a1-0000-7000-8000-000000000002>
  bakar mısın?", "mentionNames": [{"id": "0190f0a1-0000-7000-8000-000000000002", "displayName": "Anılan Kişi"}]}`. Hizmet işçisi
  bunu tarayıcının oturumuyla çağırır, metni kişinin dilinde kurar ve kişinin içerik tercihini uygular. Sıra: biçim → `400`; konuşma, mesaj ya da arama çağırana görünmüyor → `404`;
  okuma. Oturum yoksa `401`. Tarayıcılar her push'ta bildirim göstermeyi şart koştuğundan işçi `401`, `404` ya da ağ hatasında dil
  kataloğundaki genel metni gösterir. Hizmet işçisi yalnız push'u ve bildirime tıklamayı işler, istek yakalamaz.

### Push hata kodları (M5)

HTTP'de, yalnız cihaz ve push uçlarında; WebSocket karşılıkları yoktur:

| HTTP | `code` | Ne zaman | İstemci |
|---|---|---|---|
| 409 | `push_disabled` | push kapalıyken abonelik | kalıcı; tarayıcıdaki aboneliği bırakır, `webPushPublicKey` duyurulana kadar abone olmaz |
| 409 | `device_required` | oturumun kayıtlı cihazı yokken abonelik | cihazını kaydeder (`PUT /api/v1/devices/{id}`), aboneliği yineler |
| 422 | `push_endpoint_refused` | adresin ana makinesi kurumun izinli listesinde değil | kalıcı; abone olmaz, ayarlarda bu tarayıcıda push'un kullanılamadığını söyler |

### Push kuralı (T15 a)

Kural sunucudadır, gönderim (send) yolunun dışındadır ve `api` düğümünde, düğümün sahiplendiği iş olarak koşar (kimin bağlı olduğu
yalnız orada bilinir). Adaylar yeni mesajların zaman sıralı okumasından ve arama geçişlerinden gelir; kayıtlı cihazı olmayan kişi
için iş yapılmaz. M6'nın beş saniyelik hedefi tasarımı yönetir (mesajın yazılmasından aktarıcıya isteğe p95 < 5 sn, §1.3 madde 10).

| Olay | Kime (gönderen hiçbir zaman) | Koşul |
|---|---|---|
| DM ya da grupta yeni mesaj (yanıt ve dosya mesajı dahil, arama kartı hariç) | her üye | `muted` değil; `notifyLevel` `all`, ya da `mentions` ve kişi anılmış (`mentions.userIds`) ya da herkese seslenilmiş |
| kanalda yeni mesaj | anılan her üye; herkese seslenmede `notifyLevel`'ı `all` olan her üye | `muted` değil, `notifyLevel` `none` değil |
| cevapsız arama | satırı `MISSED` biten her katılımcı (arama geçişlerinden; "Arama kartı ve konuşmada süren arama"): bitişten önce reddeden, yanıtlayan ve çaldırılmamış kimse; odası hiç yerleşmemiş aramada kimse | `muted` değil, `notifyLevel` `none` değil |
| gelen arama | satırı `RINGING` olan her katılımcı; odası yerleşmemiş aramada kimse (henüz duyurulmamıştır) | yok: zil arama kuralıdır, sessize alma ve bildirim düzeyi onu durdurmaz (K8) |

Cihaz başına (plan-v1 §3.10):

1. Push yalnız yaşayan bir oturumun aboneliği olan cihaza gider.
2. Bağlantısı açık cihaza (oturumunun herhangi bir `api` düğümünde kimliği doğrulanmış bir WebSocket bağlantısı olan cihaza) push gitmez.
   Kuralın düğümü bunu kümenin bütününde mesh'in `NodePresence` oturumlarından bilir ("Mesh (M2)"; M5, P22); yanıt mesh kadar
   tazedir ve oturum taşımayan eski sürüm düğüme bağlı oturum, sürüm yükseltme sürerken bağlı sayılmaz.
3. Kişinin başka bir cihazının bağlantısı açıkken öteki cihazlarına giden mesaj push'u on saniye gecikir
   (`PushContract.OtherDeviceDelay`); mesaj o arada okunduysa (`lastReadSeq ≥ seq`) gitmez. Gelen arama gecikmez ve gönderildiği anda
   kişinin satırı artık `RINGING` değilse gitmez.
4. Yük içeriksizdir ("Cihazlar ve web push").

**M5 değişikliği** ("Mention ve sayaçlar (T4)"): `muted` ve `notifyLevel` artık sunucunun push kuralında da gözetilir (bu tablo);
sayaçlara etkileri yine yoktur.

### Aktarıcı (T15 c)

Sözleşme `api/proto/yanki/cluster/v1/relay.proto`'dur (`PushRelayService.Send`, tek bir tekil çağrı). Normatif özellikler:

- Aktarıcı DMZ'de, `push-relay` rolüyle ve SQL'siz çalışır (SQL'siz kip yalnız rol tek başına `push-relay` iken geçerlidir); anahtar ve
  kullanıcı verisi tutmaz, çağrılar arasında durum tutmaz.
- **Bağlantıyı her zaman iç düğüm kurar**, yapılandırmasındaki adrese; aktarıcı içeriye bağlanmaz. Bağlantı karşılıklı TLS'tir:
  aktarıcı yalnız kendi yapılandırmasındaki iç düğüm kimliklerini, iç düğüm yalnız yapılandırmasındaki aktarıcı kimliğini kabul eder.
  Aktarıcının kimliği yalnız bu bağlantı için tanınır: küme dinleyicisi onu eş ya da istemci olarak kabul etmez, aktarıcı küme
  yayınına katılmaz ve arama hizmetini çağıramaz; aktarıcı yalnız aktarma hizmetini sunar. Gönderen rolün istemci sertifikası küme
  yayını kapalı tek sunuculu kurulumda da çalışır.
- **İstek yapısı gereği** yalnız hedef adresi, kapalı bir başlık kümesini (`TTL`, `Urgency`, `Topic`, `Content-Encoding`,
  `Content-Type`, `Authorization`), gövdenin baytlarını (web push'ta iç düğümde şifrelenmiş kayıt) ve bir bekleme sınırını taşır:
  kullanıcı, konuşma ya da cihaz kimliği ve anahtar ifade edilemez. Kimlik bilgisi olarak geçen tek şey iç düğümün imzaladığı kısa
  ömürlü `Authorization` değeridir (web push'ta VAPID'inki; M6'da sağlayıcının, içeride tek bir sahibin üretip ömrü boyunca yeniden
  kullandığı taşıyıcı belirteci).
- **İzinli liste iki yanda denetlenir** (abonelik adresi tarayıcıdan gelir): liste ana makine son ekleridir ve bütün etiketlerle eşleşir
  (`notify.windows.com` `db5.notify.windows.com`'u kapsar, `evilnotify.windows.com`'u kapsamaz; `PushContract.HostMatches`); yalnız
  `https` ve 443 kabul edilir. İç düğüm kayıtta ve göndermeden önce, aktarıcı her istekte denetler.
- **Yönlendirme izlenmez**: push hizmetinin `3xx` yanıtı `RELAY_REFUSAL_REASON_REDIRECT` olur.
- **Yanıt** ya push hizmetinin durum kodu ile göndericinin eylemde bulunduğu tek başlıktır (`Retry-After`, saniye), ya da aktarıcının
  kendi reddi: izinli liste dışı, `https`/443 değil, yönlendirme, bekleme sınırı, ulaşılamayan hizmet. Gönderen `404`/`410`'da aboneliği
  siler, `429` ve `5xx`'te sonra yeniden dener.
- Aktarıcı hiçbir günlük satırına, ölçüye ya da hata metnine adres, başlık değeri ya da gövde yazmaz. M6 başlık adları ve izinli
  liste girdileri ekler; anlamı değişmez.
- İç düğümlerin push hizmetlerine doğrudan çıkması ayrı bir ayardır ve kurulumda kapalıdır (K4).

### Medya webhook'u (T4, T5, T6)

`POST /internal/livekit/webhook/{node}`: bir medya düğümünün LiveKit'i olaylarını yapılandırmadaki adıyla bu yola gönderir. İstemci ucu
değildir: oturum istemez, OpenAPI belgesinde yoktur, hiçbir istemci çağırmaz. Gövde LiveKit'indir; doğrulaması üreticinin imzası
(`Authorization`'daki, düğümün kendi anahtarıyla imzalanmış belirteç) ve gövdenin SHA-256 özetidir; kaynak adresi koşul değildir (yük
dengeleyicinin ardında adres medya düğümününki olmaz). Yanıt: alınan, yinelenen ya da başka düğümün veya başka oda kimliğinin olayı
(yok sayılır) `200`; doğrulanmayan imza ya da özet `401`; yapılandırılmamış düğüm adı `404`; 64 KiB'ı aşan gövde `413` (okuma
sınırda kesilir); düğümün anahtarı okunamıyor ya da olay kuyruğu dolu `503` (geçicidir: LiveKit isteği yeniden dener).
Geçişler yinelenebilirdir; katılımcı
olayları LiveKit oturum kimliğiyle eşlenir (eski oturumun ayrılışı yenisini işaretlemez; bir ayrılış koltuğu bitirmez, P48). Teslim garantili olmadığından mutabakat
zorunludur (T4). Gövde ve `Authorization` başlığı günlüğe yazılmaz.

### Sınırlar (M5)

**Duyurulan** (`Welcome.limits`, düzeyi 5 olan düğüm hepsini doldurur; `callsEnabled` ve `webPushPublicKey` sınır değildir):

| Ad | Varsayılan | Kapsam |
|---|---|---|
| `ringSeconds` | 30 (ayar, 10–120) | çalma süresi |
| `ringMaxMembers` | 8 (ayar, 2–50) | `ring` ile başlatmanın kabul edildiği en büyük grup |
| `maxCallParticipants` | 50 (ayar, 2–500; Spike A'dan sonra konur) | bir aramanın ya da toplantının koltukları |
| `callsEnabled` | — | düğümde arama modülü çalışıyor ve medya düğümü yapılandırılmış |
| `webPushPublicKey` | — | push düğümde işler durumda (açık, çıkış yolu, iletişim adresi, anahtar); VAPID açık anahtarı |

**Duyurulmayan sabitler**: bağlantılı toplantının başlığı grup başlığı sınırında; sır 43 karakter; çalan aramanın yeniden duyurusu en
çok 5 sn arayla; push'un öteki cihaz gecikmesi 10 sn; cihaz adı 100, uygulama sürümü 32, abonelik adresi 2.048 karakter; bildirim metni
200 UTF-16 birimi; aktarıcının gövdesi 4.096 bayt, bekleme sınırı 30 sn, başlık değeri 4.096 karakter; medya düğümü adı 1–32
(`a-z 0-9 -`); LiveKit'in verdiği kimlikler en çok 64 ASCII karakter. Başlatma kovası ve arama kovası düğüm başınadır ("Sınırlar ve hız
(T7)"); ayarları `Yanki:Media:CallStartsPerMinute`, `CallStartBurst`, `CallRequestsPerSecond` ve `CallRequestBurst`'tür
(`docs/configuration.md`), varsayılanları `CallContract`'tadır. **Sınırın tek yeri**: telde ya da bir HTTP yanıtında görünen her sınır
`CallContract`'ta ya da `PushContract`'tadır; ayarların doğrulaması o sabitlere başvurur ve bir birim testi ayarın aralığını sözleşmeye
sabitler.

### Medya ve push yönetimi (M5)

Admin paneli uçları (`docs/admin-api.md`'nin kuralları: oturum, eylem, admin hata gövdesi; eylem `MediaRead`, `org_admin`'in). Hiçbir
yanıt anahtar, belirteç, abonelik adresi, toplantı başlığı ya da sırrı taşımaz.

| Uç | Gövde → yanıt |
|---|---|
| `GET /api/v1/admin/media/nodes` | → `200 {"nodes": [{"name", "healthy", "rooms", "participants", "checkedAt"?, "failure"?}]}`: yapılandırılmış her medya düğümü, adına göre; sağlık yanıtlayan düğümün son yoklamasıdır, oda ve katılımcı sayıları bizim kayıtlarımızdandır. `failure` (P47 b) yalnız sağlıksız ve yoklanmış düğümde, son başarısız yoklamanın kapalı kümeden nedenidir: `unreachable`, `key_refused`, `key_missing`, `server_error`, `not_livekit` (günlüğün ve `yanki doctor`'un adları); serbest metin ya da adres taşımaz; sağlıklı ve hiç yoklanmamış düğümde yoktur. İstemci bilmediği değeri "son yoklama başarısız" diye okur |
| `GET /api/v1/admin/media/calls?limit=&cursor=` | `limit` 1–200 (varsayılan 50) → `200 {"calls": [{"id", "kind", "state", "startedAt", "participants": [{"userId", "state", "role", "removedBy"?}], "conversationId"?, "node"?}], "nextCursor"?}`: canlı aramalar, yeniden eskiye. `removedBy` (P47 b) yalnız `CALL_PARTICIPANT_STATE_REMOVED` satırında, kişiyi çıkaranın kimliğidir; yöneticinin kendi katılımcı kaydındadır (`AdminCallParticipantDto`), kişilerin arama yanıtlarının paylaştığı `CallParticipantDto`'da yoktur |
| `GET /api/v1/admin/push` | → `200 {"enabled", "direct", "devices", "subscriptions"}`: push açık mı, iç düğümler doğrudan mı gönderiyor, kayıtlı cihaz ve abonelik sayısı |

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

### M3 ekleri

M3 akışları da `format: 2`'dir ve `api/fixtures/chat`'tedir. Aşağıdakiler eklemelidir: M2 dosyaları değişmeden aynı anlamı taşır.
Sunucunun iç ayrıntısını sınayan akışların adı `internal_` ile başlar (T15: sözleşme değil sınamadır, dondurma listesine girmez).

**Kök.**

- `featureLevel` (negatif olmayan tamsayı; yoksa 0, yani M2 akışıdır): akışın gerektirdiği özellik düzeyi ("Duyuru ve sürüm uyumu (T8)"). M3 akışları
  `3` taşır. Bir koşucu, sürdüğü sunucu ya da istemci o düzeyi desteklemiyorsa akışı koşmaz ve "bekliyor" olarak, onu açacak
  paketin adıyla raporlar (sunucu tarafında `m3-integration`, istemci tarafında `m3-client-engine`). Akış yalnız o düzeyi
  destekleyen bir taraf tarafından koşulur; M2 akışları her düzeyde koşar.
- `serverReplay: false`: akışı yalnız istemci koşucusu koşar; `s2c` çerçeveleri sunucu koşucusunun üretemeyeceği bir sunucuyu
  taklit eder (eski sürüm düğüm, bilinmeyen çerçeve, belirli bir sıra). Sunucu koşucusu akışı atlandı olarak raporlar. Böyle bir
  akışta `s2c` çerçevesi `ServerFrame` şemasında olmayan bir gövde alanı taşıyabilir; istemci koşucusu onu şemaya göre doğrulamadan,
  yer tutucuları doldurulmuş metin olarak oynatır.
- `limits`'in yeni düğmeleri: `maxMentionsPerMessage`, `maxReactionsPerMessage`, `editWindowSeconds`, `everyoneMaxMembers`,
  `userReactionBurst`, `userReactionPerSecond`, `userCreateBurst`, `userCreatePerMinute` (konuşma oluşturma kovası; takım ve kanal
  oluşturma dahil), `userManageBurst`, `userManagePerMinute` (yönetim kovası, P6). `…Burst` düğmeleri pozitif tamsayıdır; hız
  düğmeleri (`…PerSecond`, `…PerMinute`) M2'nin `userSendPerSecond`'u gibi pozitif gerçek sayıdır.

**Tohum.**

- `users[]` öğesi ad yerine nesne de olabilir: `{"name", "displayName"?, "upn"?, "active"?}`; varsayılanlar `displayName = name`,
  `upn = <name>@corp.example`, `active = true`. Etkin olmayan kullanıcı varsayılan aktör listesine girmez ve aktör olamaz.
- `teams`: `[{"name", "members"}]`. `name` mantıksal addır ve takımın görünen adıdır; `members` ad ya da `{"user", "role":
  "member" | "owner"}`; en az bir `owner`. Takımın Genel kanalı ayrıca `conversations`'ta, `team` ve `general: true` ile yazılır;
  her takımın tam bir Genel kanalı olmalıdır ve üyeleri takımın üyeleriyle aynı olmalıdır (ayrıştırıcı denetler).
- `conversations[]`'ın yeni alanları: `team` (yalnız `type: channel`; kanalın üyeleri takımın üyesi olmalıdır), `general`
  (`true`: Genel kanal, açık; `title` taşıyamaz, "Takımlar ve kanallar"), `visibility` (`"public"` | `"private"`, yalnız kanal;
  varsayılan `"public"`), `topic`, `archived` (`true`: bütün tohum adımlarından sonra arşivlenir).
- Üye nesnesinin yeni alanları: `muted` (`true`), `notifyLevel` (`"all"` | `"mentions"` | `"none"`).
- `messages[]` öğesinin yeni alanları (öğedeki her mesaja uygulanır): `parent` (kökün `seq`'i: daha önce tohumlanmış, kendisi yanıt
  olmayan bir mesaj; öğedeki mesajlar o kökün yanıtlarıdır), `mentions` (kullanıcı adları; `mentions.userIds` olur), `everyone`
  (`true`), `ageSeconds` (negatif olmayan tamsayı; `createdAt` = tohumlama anı − bu kadar saniye). Tohumlama gönderim kurallarını uygular: kökün özeti,
  mention sayaçları, `lastEveryoneSeq`, kök gönderiminde gönderenin imleci ve sayacı; yanıt gönderenin imlecini ilerletmez.
- `reactions`: `[{"seq", "user", "emoji"}]`; mesajlardan sonra bu sırayla eklenir, her biri sıradaki `rev`'i alır ve özeti
  "Reaksiyon (T3)"teki kuralla günceller.
- `edits`: `[{"seq", "body"}]`; reaksiyonlardan sonra bu sırayla, gönderenin düzenlemesi olarak uygulanır (mention listesi
  değişmez), her biri sıradaki `rev`'i alır.
- Tohumun sırası: `messages` → `reactions` → `edits` → `deleted` → `lastRead` → `archived`. `deleted` M2'deki gibi sıradaki
  `rev`'leri alır.

**Yer tutucular.** Beklentideki nesne **anahtarlarında** da üretici yer tutucular doldurulur (`"myReactions": {"{{msg:c1:1}}":
["👍"]}`). Beklenen bir nesnede `"{{exact}}": true` anahtarı, gerçek nesnenin yazılanlardan başka anahtar taşımamasını ister
(`{"{{exact}}": true}` boş nesne demektir; işaretin kendisi karşılaştırılmaz; istemci koşucusu bir `s2c` çerçevesini ya da HTTP
yanıtını oynatırken işareti siler). `{{team:<takım>}}` takımın kimliğini üretir. `{{audit:<konuşma>:<kullanıcı>:<A>:<B>}}` (yalnız beklentide; kullanıcı
konuşmanın tohum üyesi, `1 ≤ A ≤ B`) kayıp denetimi özetini koşucunun kendi tohumundan üretir: konuşmanın tohumlanmış
mesajlarından `A ≤ seq ≤ min(B, tohumlanmış sayı)` ve `seq ≥` kullanıcının tohumdaki `visibleFromSeq`'i olanlar, koşucunun
tohumladığı kimliklerle, `rev` tohum sırasından (reaksiyonlar, düzenlemeler, silmeler sıradaki `rev`'i alır; mesajın `rev`'i son
tohum değişikliğininkidir, yoksa 0); formül "Kayıp denetimi özeti (T12)"dedir. Yer tutucu yalnız konuşma tohum hâlindeyken
yazılır. `{{msg:<konuşma>:<seq>}}` tohumlanmış yanıtlar için de geçerlidir.
`messages` beklentisi (`s2c`) tohumlanmış bir yanıt için `parentId: {{msg:<konuşma>:<kök seq>}}`'yi de bekler; silinmiş ya da
düzenlenmiş mesaj için gövde beklentisi `{{absent}}` ya da düzenlemenin gövdesidir.

**Adımlar.**

| `dir` | Biçim | Anlamı |
|---|---|---|
| `c2s` | `{actor, json, queued: true}` | Sunucu koşucusu için olağan `c2s`'tir. İstemci koşucusu bu çerçeveyi tetiklemez: daha önceki bir `client-action`'ın ürettiği, istemcinin göndereceği sıradaki çerçeve olarak bekler ve alt küme olarak eşler. |
| `client-action` | `{actor, json}` | Yalnız istemci koşucusu: `json` tam bir üyesi olan bir `ClientFrame` gövdesidir (`rid` yok; `{"editMessage": {…}}`, `{"sendMessage": {…}}`); koşucu ona karşılık gelen uygulama eylemini `c2s`'teki eşlemeyle çağırır ama bir çerçeve **beklemez**. Henüz ack almamış bir gönderime bağlı işlemde `messageId` yerine o gönderimin fixture'daki `clientMsgId` literali yazılır; koşucu onu istemcinin o gönderim için tuttuğu kayda eşler ("İşlem kuyruğu (T14)" kural 3). Sunucu koşucusu atlar. |
| `client-expect` | `{actor, quiet: true}` | Yalnız istemci koşucusu: istemci bu noktada gönderilmemiş bir çerçeveyi sokete yazmamış olmalıdır (koşucu bekleyen mikro görevleri boşalttıktan sonra bakar). Sunucu koşucusu atlar. |
| `client-expect` | `{actor, view: {conversation, seq?, clientMsgId?, expect}}` | Yalnız istemci koşucusu: istemcinin görünümü `expect`'le alt küme olarak eşleşmeli (aşağıdaki sözlük; eşleşme ve yer tutucular `s2c`'deki gibi). `seq` ve `clientMsgId` yoksa konuşma görünümü; `seq` varsa o mesajın, `clientMsgId` (fixture literali) varsa henüz `seq`'i olmayan o gönderimin mesaj görünümüdür. Sunucu koşucusu atlar. |
| `server-action` | `{action: "unavailable-next", actor}` | Aktörün kullanıcısının depoya ulaşan **sonraki** isteği (WS ya da HTTP) depoya dokunmadan geçici arka uç hatası alır: WS'te `Error{UNAVAILABLE, rid}`, HTTP'de `503 unavailable`. Sonraki istekler olağandır. |
| `server-action` | `{action: "lose-next-live", actor}` | İç ayrıntı (T15): aktörün bağlantısının bulunduğu düğüme canlı yoldan gelecek sonraki `MessageAppended` olayı, düğümün sıralayıcısına ulaşmadan kaybolur (kaybolan bir mesh çerçevesinin taklidi). |
| `server-action` | `{action: "index-sync"}` | Host'taki her arama indeksi, eylemden önce commit edilmiş her değişikliği uygulayana kadar bekler. |

**İstemci görünümünün sözlüğü** (`client-expect.view.expect`). Değerler istemcinin depoladığı ya da türettiği değerlerdir; `int64`
değerler dizge ya da sayı olarak eşleşir.

| Görünüm | Anahtar | Anlamı |
|---|---|---|
| konuşma | `seqWatermark`, `revWatermark`, `historyFrontier` | `W`, `Wr`, `H` |
| konuşma | `lastReadSeq` | istemcinin bildiği okuma imleci |
| konuşma | `unread` | "Thread (T1)"deki okunmamış formülü |
| konuşma | `mentionCount`, `everyoneMention` | "Mention ve sayaçlar (T4)"teki formül ve gösterge |
| mesaj | `id`, `rev`, `body`, `parentId`, `editedAt`, `reactions`, `mentions` | saklanan durum (`rev` kuralından sonra; bekleyen katman hariç) |
| mesaj | `deleted` | saklanan durumda `deletedAt` var mı |
| mesaj | `deletedByModerator` | saklanan durumun `deletedByModerator`'ı (`true` \| `false`) |
| mesaj | `displayBody` | bekleyen katman uygulanmış gövde |
| mesaj | `thread` | "Thread (T1)" istemci kuralı 3'ün gösterdiği `{replyCount, lastReplySeq}`; taban yoksa `{{absent}}` |
| mesaj | `myReactions` | `{"<emoji>": "yes" \| "no" \| "unknown"}` ("Benim tepkim"); yalnız yazılan emojiler denetlenir |
| mesaj | `pending` | bu mesaja bağlı, kuyrukta ya da ack'i alınıp durumu beklenen işlemlerin türleri, sırayla: `"send"`, `"edit"`, `"delete"`, `"addReaction"`, `"removeReaction"` |
| mesaj | `failed` | mesajın gönderimi ya da bir işlemi kalıcı hataya düştü mü |

**Koşucuların M3 sorumlulukları.** Sunucu koşucusu yeni tohum alanlarını ve `server-action`'ları uygular, `client-action`,
`client-expect` adımlarını ve `serverReplay: false` akışlarını atlar; `TeamUpdated`'in birleştirme penceresini 0 yapar (her ipucu
hemen gider; birleştirme bir iç ayrıntıdır ve uygulamanın kendi testleriyle sınanır, T15). İstemci koşucusu `editMessage`,
`addReaction`, `removeReaction` ve `parentId`/`mentions` taşıyan `sendMessage` çerçevelerini uygulama eylemleriyle tetikler
(M2'deki `sendMessage` gibi), yeni HTTP uçlarını istemcinin API modülleriyle çağırır ve `client-action`, `client-expect`,
`queued`'u uygular. İstemci aktörünün hiç `Hello`'su yoksa (yalnız `http` adımları) istemci koşucusu istemciyi WS bağlantısı
açmadan kurar ve yalnız HTTP adımlarını oynatır (M2 akışlarına sonradan eklenen istemci aktörleri için, P12).

**Yalnız yakınsama özellik testinin kanıtladığı istemci kuralları.** Şu kurallar bir akışla gösterilemez (istemci koşucusu tek bir
sıralamayı oynatır ve süreç yeniden başlatmayı taklit etmez); onları `@yanki/core`'un yakınsama özellik testi kanıtlar ve bir
motor değişikliği o testi yeni olay türleriyle koşar (T14):

- çevrimdışı yapılan işlemin süreç yeniden başlayınca kaybolmaması ("İşlem kuyruğu (T14)");
- depolama sürümü v2'ye yükseltme ("Depolama sürümü v2");
- kayıp denetimi özetinde "yalnız yetiştiğinde karşılaştır" kuralı ("Kayıp denetimi özeti (T12)"; özetin değerini akış ve ortak
  test vektörleri denetler);
- thread istemci kuralı 3'ün `b < H` dalı ("Thread (T1)");
- "benim tepkim"in ve mention sayacının herhangi bir olay sıralamasında sunucuyla aynı sonuca yakınsaması (akışlar birer
  sıralamayı sabitler).

### M4 ekleri

M4 akışları da `format: 2`'dir, `api/fixtures/chat`'tedir ve `featureLevel: 4` taşır. Aşağıdakiler eklemelidir: M2 ve M3 dosyaları
değişmeden aynı anlamı taşır.

**Akışın düzeyi** (T14). Sunucu koşucusu ve başvuru sunucusu akışın kendi düzeyini duyurur: `featureLevel` taşıyan akışta düğüm
`Welcome.featureLevel`'da o değeri (ve o düzeyin `limits` alanlarını) duyurur; taşımayan akışta (M2 ve v1) düğümün varsayılanını.
Böylece düğümün varsayılan düzeyi 4'e çıktığında dondurulmuş M3 akışları bayt bayt aynı kalır. Sınama (`m4-contracts`): 32 M3
akışının 30'u bir `Welcome`'da `featureLevel: 3` bekler (20'si sunucunun da koştuğu akış), bu yüzden duyurulan düzeye bağlıdır;
hiçbir M2 ve v1 akışı `featureLevel` ya da tam (`{{exact}}`) bir `Welcome` beklemez. Başvuru sunucusunda her akışa düzey 4
duyurulunca tam o 20 akış düştü, M2 ve v1 akışlarının hepsi geçti. Sunucu koşucusu düzeyi 4'e kadar olan akışı koşar (düzey yalnız duyuruyu
belirlediği için M4 akışı, düğümün varsayılanı 3 iken de koşar); başvuru sunucusu uyguladığı düzeyin üstündeki akışı "bekliyor"
olarak atlar (`m4-client-core-files` onu 4'e çıkarır); istemci koşucusu M3'teki gibi istemcinin düzeyine bakar.

**Kilit.** Bir M4 akışı onu geçiren paketle gelir; hiçbir paket onun için `api/fixtures/v1.lock.json`'u değiştirmez.
`api/fixtures`'teki her fixture kilitte ya dondurulmuş ya da gerekçesiyle dışarıda bırakılmıştır; ikisi de olmayan fixture,
düzeyi ne olursa olsun, `ContractLockTests`'i kırmızı tutar (yapının düzeyi 4'e çıkınca M4 akışlarının "dışarıda, M4" sayılması
bitti). Bir akışı dondurmak açık bir eylemdir: olağan kilit güncellemesi (`YANKI_UPDATE_CONTRACT_LOCK=1`) yalnız kilitte zaten adı
geçenlerin özetlerini yeniden yazar. Kilitte adı geçmeyen, `internal_` olmayan ve kendi düzeyi yapının düzeyi
(`NodeFeatureLevel.Current`) olan `chat` akışları yalnız ikinci, açık bir anahtar da verildiğinde (`YANKI_FREEZE_CONTRACT_FLOWS=1`)
`flows` listesine girer; güncelleme eklediği her akışı adıyla yazar. Lider böyle bir akışı ya bu iki anahtarla dondurur ya da
elle, gerekçesiyle `excluded`'a yazar. **M5 değişikliği**: yapının düzeyinin üstündeki, kilitte adı geçmeyen akış yeniden "dışarıda"
sayılır, bu kez her düzey için ("M5 ekleri", Kilit).

**Yüklemeler akışta.** Akış biçimi küçük bir ikili gövde biçimi kazanır; yüklemenin kesinti, düğüm değişimi ve çok parçalı
yolları akışların değil `m4-files-upload`'ın bütünleştirme testlerinin işidir (parça 8 MiB'dır; bir akış en çok tek parçalı bir
dosya yükler):

- `http` adımının `request`'i `headers` taşıyabilir (küçük harfli adlar, dizge değerler, yer tutucular doldurulur) ve `json`
  yerine `body: {"text": "…"}` taşıyabilir: koşucu metnin UTF-8 baytlarını gövde olarak gönderir, `content-type` başlığı
  verilmediyse `application/octet-stream` ile. Parçanın `content-digest` başlığını akış yazar (metnin SHA-256'sı).
- `response` `json` yerine `text` taşıyabilir: gövde UTF-8 olarak tam bu metin olmalıdır (indirme). Yalnız `status` ve
  `headers` yazılan adımda gövde denetlenmez.
- `server-action` `{action: "scan-settle", verdict?}`: tamamlanmış ve sonucu olmayan her yüklemenin taraması `verdict` ile biter
  (`clean` varsayılan, `harmful`, `failed`, `not-scanned`); adım sonuçlar ve onların `rev`'leri commit edilince biter. Akış
  düzeneklerinde tarama kendiliğinden bitmez: sonuç yalnız bu eylemle gelir (sonucun gönderimden önce mi sonra mı geldiğini akış
  seçer). Sahte tarayıcı ve eylem sunucu tarafında `m4-files-scan`'ın, başvuru sunucusunda `m4-client-core-files`'ındır.
- `server-action` `{action: "file-policy", unscannedDownloadAllowed: true | false}`: dosya politikasının "taranmamış indirmeye izin"
  değeri bu olur (K5; politikanın öteki değerleri değişmez, politika satırı yoksa sözleşmenin varsayılanlarıyla yazılır). Eylem
  akışın sonraki adımlarında hemen geçerlidir: sonraki indirme, önizleme ve `Welcome` yeni değeri okur, arada eski değeri veren
  bir önbellek yoktur. Sunucu koşucusu satırı yazar ve düğümün politika önbelleğini boşaltır (yönetim ucunun kendi düğümünde
  yaptığı gibi; akış düzeneği tek düğümdür); böyle bir adımı olan akışta `Welcome` politikayı duyurunun anlık görüntüsü olmadan,
  her el sıkışmada okur; akış bitince satırı siler (akışlar bir veritabanını paylaşır). Başvuru sunucusu politikayı her istekte
  okur. Eylem `rev` almaz ve olay üretmez (politika değişikliği `rev` almaz, "Küçük resim").

### M5 ekleri

M5 akışları da `format: 2`'dir, `api/fixtures/chat`'tedir ve `featureLevel: 5` taşır. Aşağıdakiler eklemelidir: M2, M3 ve M4
dosyaları değişmeden aynı anlamı taşır.

**Akışın düzeyi.** "M4 ekleri"ndeki kural sürer: koşucular akışın kendi düzeyini duyurur (düzey 5 akışta düğüm `featureLevel: 5` ve
M5'in `limits` alanlarını duyurur). Sunucu koşucusu düzeyi 5'e kadar olan akışı ürünün kendi birleşimiyle koşar (arama, toplantı,
medya, arama işleri ve push modülleri `yanki.exe`'nin kayıtlarıyla; düzey yalnız duyuruyu belirlediği için M5 akışları düğümün
varsayılanı 4 iken de koşuyordu; `m5-level5`'ten beri yapının kendi düzeyindedir, M4 akışlarında düğüm 4 duyurur). Başvuru
sunucusu düzey 5'i uygular (`m5-client-core-calls`) ve M5 akışlarını koşar. İstemci koşucusu
istemcinin düzeyine bakar.

**Kilit** (**M5 değişikliği**, "M4 ekleri" Kilit). Kilitte adı geçmeyen ve kendi `featureLevel`'ı yapının düzeyinin
(`NodeFeatureLevel.Current`) **üstünde** olan `chat` akışı "dışarıda, M<düzey>" sayılır: ne sorundur ne dondurulabilir. Hiçbir paket
bir M5 akışı için kilidi değiştirmez. Dalga 1'in paketleri akışlarını taslak olarak kendi testlerinin yanında tuttu (sunucu
koşucusu onları gövdeleri `501` iken koşardı); `m5-integration` modüller ürüne kaydedilince her birini tek kopya olarak
`api/fixtures/chat`'e taşıdı ve tablonun eksik dördünü yazdı. Kilit testi M5'in akışlarını "bilerek henüz dondurulmamış" diye
adıyla sayıyordu (`ContractLockTests`). `m5-level5` yapının düzeyini 5'e çıkardı: bu akışlar yapının kendi düzeyindedir, liste
ve test kaldırıldı ve on üç akış M4'teki iki anahtarla, kendi commit'inde donduruldu (aşağıdaki tablo; hiçbiri dışarıda
bırakılmadı). Kural geneldir; sonraki düzeyin yükselişi de yalnız sabit değişikliğidir. Yapının düzeyindeki ve altındaki kilitte
adı geçmeyen her fixture eskisi gibi sorundur.

**Biçimin M5 ekleri.**

- *Aynı kişinin ikinci cihazı*: aynı kullanıcıyı adlandıran iki aktör (biçimde vardı; her aktör ayrı bir oturumdur, `{{token:<aktör>}}`).
  Cihaz kaydı (`PUT /api/v1/devices/{id}`) akışın kendi yazdığı sabit bir UUID ile yapılır.
- *Soket konuşmasının ortasında HTTP isteği*: biçimde vardı (`http` adımı). Arama ve toplantı kimlikleri yanıttan `{{bind:…}}` ile
  bağlanır ve sonraki adımlarda `{{ref:…}}` ile kullanılır; `requestId`'ler akışın yazdığı sabit UUID'lerdir.
- `server-action` `{action: "ring-expire", call?}`: `call` (daha önce bağlanmış bir `{{ref:…}}`) aramasının çalması bitişine şimdi
  ulaşır, çalma süresi geçmiş gibi; `call` yoksa `RINGING` satırı olan her arama (biri yanıtlamış grup araması dahil). Adım, bitişin geçişleri, ipuçları ve arama kartı commit edilip
  yayımlanınca biter. Akış düzeneklerinde çalma kendiliğinden bitmez (sürenin akışa sızmaması için düzenek bitiş işini zamanla
  koşturmaz); bitiş yalnız bu eylemle gelir.
- `server-action` `{action: "media-event", event, call, user?}`: aramanın medya düğümü, webhook'un getireceği olayı bildirir:
  `participant-joined` ve `participant-left` (`user`'ın, tohumdaki adıyla, o anki koltuğunun LiveKit oturumu için), `room-finished`
  (`user` yok). Olay aramanın kendi düğümü ve oda kimliğiyle gelir; adım, olayın geçişleri ve ipuçları commit edilip yayımlanınca
  biter. Eski oturumun ya da başka düğümün olayı gibi yok sayılması gereken durumlar akışın değil, `m5-livekit`'in ve `m5-calls`'ın
  bütünleştirme testlerinin işidir.
- `limits`'in yeni düğmeleri: `ringMaxMembers`, `maxCallParticipants` (tamsayı), `userCallStartBurst` (tamsayı),
  `userCallStartPerMinute` (gerçek sayı; başlatma kovası), `webPushEnabled` (yalnız `1` yazılır: push açık; koşucu koşu için bir
  anahtar çifti üretir ve sahte bir push hizmeti kullanır; düğüm `webPushPublicKey` duyurur).
- Düğümler arası bağlantıyı düşüren ve kuran bir eylem **yoktur**: akış düzeneği tek düğümdür ve §1.3 madde 4'ün (d) ayağı (yayımlayan
  düğümün ölümü, kopan küme bağlantısı) iki gerçek düğümle bir bütünleştirme testinin (`m5-calls`) ve tatbikatın işidir.

**Koşucuların kancaları.** Sunucu koşucusunda `Flows/Runner/FlowCalls.cs`: `Configure` (`m5-livekit` sahte medya düğümünü,
`m5-push-core` push düğmesini ve sahte push hizmetini bağlar; M5 düğmelerini seçeneklere eşler), `RingExpireAsync` (`m5-calls-jobs`),
`MediaEventAsync` (`m5-livekit`'in sahte düğümü, `m5-calls`'ın işleyişi). Başvuru sunucusunda `ReferenceServer.ringExpire` ve
`mediaEvent` (`m5-client-core-calls`). Kancaların hepsi doludur. Sunucu koşucusunun düzeneği arama işlerinin koşturucusunu
başlatmaz: akış sırasında ne çalma kendiliğinden biter ne yeniden duyuru gelir (bitiş yalnız `ring-expire`'dandır); başvuru
sunucusunda yeniden duyuru yalnız bir test kancasıdır ve sunucunun kuralı gibi çalma bitişi geçmiş zili duyurmaz.

**Akışların gerçek sunucudan okunan üç özelliği.** (1) Arayan da kendi ipuçlarını alır: aramada satırı olan herkes kişiye ait
ipucunu, konuşmanın her üyesi konuşma ipucunu alır, arayan ikisini de ("Arama ipucu", "Kime, hangi kodlamayla"). (2) Aynı geçişin
bir bağlantıya giden ipuçları ve kartı (`messageAppended`) aralarında sırasızdır: akış onları `unordered` bir küme olarak bekler.
(3) Akış sırasında yeniden duyuru gelmez (yukarıda); duyuru gelseydi aynı sürümün tekrarıydı ve istemcinin kuralıyla zararsızdı.

**M5'in akışları** (§1.3 madde 1; `api/fixtures/chat`'tedir, iki koşucuda geçer, düzey 5'le donduruldu; "Paket" yazan pakettir):

| Akış | Gösterdiği | Paket |
|---|---|---|
| `m5_call_ring_accept` | birebir arama arananın iki cihazında çalar; birinde kabul: arayana ve iki cihaza ipucu, öteki cihaz `seatRequestId`'den susar; ikinci cihazın kabulü `409 seat_moved` | `m5-calls` |
| `m5_call_decline` | ret: arama `DECLINED` biter, iki yana ipucu | `m5-integration` |
| `m5_call_cancel` | arayanın iptali: `CANCELLED`, aranan susar; iptalden sonra kabul `409 call_ended` | `m5-integration` |
| `m5_call_ring_timeout` | `ring-expire`: `MISSED`, ipuçları, geçmişte arama kartı (`call`, sonuç `MISSED`) | `m5-calls-jobs` |
| `m5_call_group_ring` | üç kişilik grupta arama: biri kabul eder, arama `ACTIVE`, ötekine giden kişiye ait ipucu `ACTIVE` ile `RINGING` taşır; `ring-expire`: onun satırı `MISSED` (kendisine ipucu), arama sürer; sonra `join` ile girer | `m5-calls-jobs` |
| `m5_call_reconnect_ringing` | çalarken düşen aranan yeniden bağlanır, `GET /api/v1/calls` çalan aramayı ve bitişini döner; biten arama listede yoktur | `m5-calls` |
| `m5_call_not_member` | üye olmayan başlatma, okuma, kabul ve katılımda `404` alır | `m5-integration` |
| `m5_call_live_in_conversation` | grupta toplantı: üyelere konuşma ipucu, listede canlı arama; `ring` sınırın üstündeki grupta `422 ring_not_allowed` | `m5-integration` |
| `m5_call_card_history` | biten arama sonrası geçmişte ve değişikliklerde tek arama kartı; kart düzenlenemez | `m5-calls-jobs` |
| `m5_meeting_link_join` | bağlantılı toplantı: sır yalnız içeridekine döner; doğru sırla katılım, yanlış sırla `404` | `m5-meetings` |
| `m5_meeting_webinar_viewer` | webinar'da katılanın rolü `viewer` (belirtecin izinleri `m5-livekit`'in testindedir) | `m5-meetings` |
| `m5_meeting_remove` | sahip çıkarır: çıkarılana `REMOVED` ipucu, katılım ve `locate` `403 call_removed` | `m5-meetings` |
| `m5_push_subscription_revoke` | cihaz kaydı, abonelik `201`, aynı adres `200`; çıkış (`POST /api/v1/auth/signout`) ve oturum `401`; aynı adres öteki oturumdan yeniden `201` (eski satır silinmiş) | `m5-push-core` |
