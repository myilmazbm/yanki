# Yankı oturumları (M1, `m1-sessions`)

Bu belge `server/src/Yanki.Identity/Sessions/` alanını anlatır: token, SQL deposu, gerçek `ISessionAuthenticator`, düğüm
yerel önbellek, oturum sonu yoklaması (karar K4), kayan/mutlak süre, HTTP oturum şeması, giriş tamamlayıcı ve uçlar.
Genel bakış ve sözleşmeler: `docs/identity.md`. Tel protokolü: `docs/protocol.md` ("Oturumun sona ermesi"). Kararlar:
`docs/m1-plan.md` §2.

## Token

- 32 bayt `RandomNumberGenerator`, dolgusuz base64url (43 karakter). Veritabanında yalnız metninin SHA-256'sı
  (`sessions.token_hash`, standart base64; giriş devri koduyla aynı şema) durur.
- Her giriş yeni bir token ve yeni bir `sessions` satırı üretir; giriş hiçbir oturumu yeniden kullanmaz veya uzatmaz
  (fixation yok). Satır, kullanıcı `Active` ise aynı ifadede eklenir; değilse `InvalidOperationException`.
- Token hiçbir loga, istisna iletisine, çerçeveye veya sorgu dizesine girmez; özeti de loglanmaz (`TokenHash.ToString()`
  maskelidir).

## Doğrulama (`SessionAuthenticator`)

Doğrulayıcı yalnız token'a bakar; çerezin Origin kararı çağıranındır ve aramadan önce verilir.

1. Biçim: tam 43 base64url karakteri, son karakterde artık bit yok. Aksi her şey (boş, `dev:` öneki üretimde, dolgu, `+`,
   `/`, boşluk, ikinci yazılış) **arama ve yazma olmadan** `null`.
2. Önbellek: token özetiyle anahtarlı. Yalnız son başarılı yoklamanın **başlangıcı** `CacheTrustWindowMs` (1 sn) içindeyse
   kullanılır; girdi en çok `CacheEntryLifetimeSeconds` (60 sn) yaşar ve süresi dolmuş oturumu hiç döndürmez.
3. İlk yoklama: düğümün oturum sonu yoklaması bir kez başarılı olmadan biçimi doğru token SQL'de aranmaz ve önbelleğe girmez;
   çağrı `InvalidOperationException` atar (geçici hata: HTTP 503, WS'te yeniden denenebilir kapanış). Böylece düğümün kabul
   ettiği her oturum ilk yoklama penceresi başladıktan sonra okunmuştur ve iptali o pencerelerden birinde görülür.
   Bu açılış penceresini düğümün hazır olması da söyler (M4, `m4-ci-server-tests-3`): `api` rolündeki düğümün `/readyz`'i ilk
   yoklama başarılı olana kadar 503'tür (`sessions` denetimi `Unhealthy`), yük dengeleyici oturumları geri çevrilecek bir
   düğüme kimseyi göndermez. Denetim yalnız bir bayrak okur (SQL'e gitmez, istek yolunda değildir), yalnız yoklamanın
   çalıştığı `api` rolünde kayıtlıdır ve ilk başarıdan sonra düğümün ömrü boyunca sağlıklıdır: sonraki bir yoklamanın
   başarısızlığı hazır olmayı değiştirmez. Çalışan bir düğümde başarısız yoklamanın anlamı K4'ün kuralıdır (aşağıda, "Önbellek
   ve iptal yarışları"): son başarılı yoklamanın başlangıcından `CacheTrustWindowMs` sonra önbelleğe güvenilmez ve her arama
   SQL'e gider; SQL de yoksa geçici hata verilir ve düğümü hazır olmaktan `sql` denetimi çıkarır.
4. SQL: önbelleği kaçıran aramalar o an bekleyen öteki aramalarla **tek ifadede** toplanır (`SessionLookupBatcher`): ifade
   token özetlerini `OPENJSON` ile alır ve her biri için `token_hash` UQ indeksinde bir arama yapar (iç içe döngü). Bilinmeyen,
   iptal edilmiş, süresi (kayan veya mutlak) dolmuş ve kullanıcısı etkin olmayan oturumların hepsini aynı `WHERE` eler: aynı
   yol, aynı "satır yok", yazma yok. Dışarıdan bilinmeyenle iptal edilmiş ayırt edilemez. Yalnız bir arama varsa hemen kendi
   ifadesini koşar (bekleme yoktur); düğümde en çok iki ifade aynı anda uçar, uçarken gelen aramalar bellekte bekler ve sıradaki
   ifade hepsini alır (ifade başına en çok 256 ayrı token; aynı token için bekleyenler tek sonucu paylaşır). İfadeler ve oturum
   sonu yoklaması **ayrı bir bağlantı havuzundan** açılır: bağlantı dizesinin aynısı, `Application Name`'i farklı (yoksa
   `Yanki session check`, varsa sonuna ` (session check)` eklenir); SqlClient havuzu bağlantı dizesiyle ayırdığından düğümün
   ana havuzundaki bir yığılma (yeniden bağlanma dalgasının oynatmaları, gönderimleri, `/sync`'leri) bunları bağlantı
   kuyruğunda bekletmez. Bu havuzda düğüm başına en çok üç bağlantı olur (iki ifade, bir yoklama). Neden: dalgada her arama bir
   bağlantı istiyordu ve havuz yüzlerce yeni fiziksel bağlantı (her biri bir SQL girişi) açmak zorunda kalıyordu
   (`docs/m2-measurements.md` "Bulgu 2").
5. Süre sınırı: her arama, bellekteki bekleme dahil, çağrısından itibaren `LookupTimeoutMs` (2 sn) ile sınırlı (enjekte edilen
   `TimeProvider` ile); aşılırsa `TimeoutException`, SQL hatası istisna olarak çıkar. Her ifade de aynı sınırla koşar; aşan ya da
   hata alan ifade içindeki bütün aramaları geçici hatayla bitirir. Geçici hata asla `null` (ret) değildir: WS'te yeniden
   denenebilir kapanış, HTTP'de 503. **Bedeli (ölçülmedi, lidere):** sıradaki arama önündeki ifadelerin
   bitmesini de bekler. SQL bir ifadeyi L sürede yanıtlıyorsa, iki ifade uçarken gelen bir arama en kötü ~2L bekler; tek tek
   aramada 2 sn'ye kadar yavaş bir SQL'e dayanılırdı, toplu aramada en kötü durumda ~1 sn'ye kadar. SQL yavaş ama ayaktayken
   (disk duraklaması, işlemci doygunluğu) ifadeler 1–2 sn sürerse sıradaki aramaların çoğu zaman aşımına düşer ve düğüm geçici
   hata verir. Hata alan bir ifade (örneğin SQL yeniden başladıktan sonra havuzdaki kopmuş bir bağlantı) içindeki bütün
   aramaları, en çok 256 `Hello`'yu, birlikte düşürür; tek tek aramada yalnız biri düşerdi. `Yanki.Identity` ölçümü (tanı içindir; adlar `docs/realtime.md` "Ölçü aleti dökümü"):
   arama başına süre (sonucuyla), sınırı aşanlar ve hangi aşamada (`queue`, `connection`, `statement`), o an uçuşta olan arama
   sayısı ve önbelleğin neden cevap vermediği (`absent`: önbellekte yok; `untrusted`: son başarılı yoklamanın başlangıcı
   `CacheTrustWindowMs`'ten eski olduğu için önbellek kullanılmıyor); ifade başına token sayısı, bağlantının açılma süresi ve
   toplam süre; her yoklamanın süresi (sonucuyla).

Reddedilen token önbelleğe, etkinlik kuyruğuna veya loga girmez.

Geliştirme: `Yanki:Realtime:AllowDevTokens=true` iken (host bunu Development dışında reddeder) `dev:` önekli Bearer
token'lar Realtime'ın kaydettiği geliştirme doğrulayıcısına gider. Gerçek token iki nokta içermez. Üretim düğümünde
fail-closed ve dev doğrulayıcısı kullanılmaz (`HostCompositionTests`).

## Önbellek ve iptal yarışları

- Düğüm önbelleği boş başlar ve ilk başarılı yoklamaya kadar ne SQL'den oturum kabul eder ne önbelleğe alır; yeniden başlayan
  düğüm iptali kaçıramaz (`SessionEndPollTests`: ilk yoklama başarısızken oturum kabul edilmez). O sürede düğüm hazır da
  değildir (`SessionReadinessTests`: ilk yoklama engelliyken `/readyz` 503, sonra 200, sonraki yoklamalar başarısızken 200).
- Sona eren oturum, bağlantıları kapatılmadan **önce** önbellekten düşer (`SessionEndDispatcher`).
- SQL okuması ile önbelleğe ekleme arasındaki yarış: okuma öncesi alınan dönem (`Epoch`) eklemeden sonra değişmişse girdi
  tutulmaz (ekle, tam bariyer, dönemi oku / dönemi artır, düşür). Böylece iptalden hemen önce okunmuş bir oturum önbellekte
  kalamaz.
- Yoklamalar başarılıyken iptal edilmiş oturum önbellekten bir sonraki yoklamada düşer (en çok bir yoklama aralığı artı
  yoklamanın kendi süresi). Yoklama başarısız ya da yavaşsa önbelleğe güven, son başarılı yoklamanın **başladığı** andan
  `CacheTrustWindowMs` (1 sn) sonra biter, her arama SQL'e gider (SQL de yoksa geçici hata). Yoklama başarısızken HTTP'de
  iptal edilmiş oturumun önbellekten kabul edilmesinin üst sınırı bu 1 sn'dir, bir yoklama aralığı değil
  (`docs/m1-plan.md` §4'teki "en çok yoklama aralığı kadar" ifadesi yalnız başarılı yoklamalar için doğrudur).
- İptal olmayan kullanıcı satırı değişiklikleri (görünen ad, org_admin) en geç `CacheEntryLifetimeSeconds` içinde görünür.
  Devre dışı bırakılan kullanıcının oturumlarını dizin sync'i `ISessionRevoker.RevokeUserSessionsAsync` ile iptal eder; yol
  iptalle aynıdır.

## Oturum sonu yoklaması (K4, `SessionEndPoller`)

Her `api` düğümü (M2'den beri rol kapılı; istemci uçları ve doğrulayıcı yalnız orada çalışır) `EndPollIntervalMs` (250 ms;
50–500) aralıkla **tek ifade, tek gidiş-dönüş** çalıştırır:

```sql
-- IX_sessions_revoked_at (filtreli) üzerinde aralık araması
SELECT 0, id, revoked_at FROM sessions WHERE revoked_at > @from
UNION ALL
-- IX_sessions_expires_at üzerinde aralık araması
SELECT 1, id, expires_at FROM sessions WHERE expires_at > @expiredAfter AND expires_at <= @now
UNION ALL
SELECT 2, NULL, SYSUTCDATETIME()   -- filigran
```

- İki indeks de sorguyu kapsar; maliyet tablonun boyutuna değil pencerede sona eren oturum sayısına bağlıdır
  (`SessionEndPollTests` gerçek planda iki `Index Seek` olduğunu, tarama ve key lookup olmadığını doğrular).
- Saatler: `revoked_at` veritabanı saatiyle (`SYSUTCDATETIME()`) yazılır ve okunur, böylece düğümler arası saat kayması
  iptali kaçırtmaz. RCSI altında zaman damgası önceki anlık görüntüden eski olup sonra commit edilen iptaller için pencere
  bir önceki filigranın `EndPollOverlapMs` (2 sn) gerisinden başlar; tekrar görülen iptaller ayıklanır, her biri bir kez
  iletilir. Süre dolumu düğüm saatiyle okunur (doğrulayıcının yargıladığı saat); pencereler örtüşmez.
- Pencereler yalnız başarılı yoklamadan sonra ilerler: başarısız yoklama bir şey kaybettirmez, sonraki boşluğu okur.
- Bulunan her oturum (bu düğümde bağlantısı olsun olmasın) önce önbellekten düşer, sonra tek çağrıda
  `ISessionConnectionCloser.CloseSessions` ile `Revoked` veya `Expired` nedeniyle iletilir. Kapatıcı bunları el sıkışma
  yarışı için de kaydeder.
- İptal eden düğüm beklemez: `SessionRevoker` SQL'e yazdıktan sonra kendi düğümünde hemen düşürür ve kapatır; yoklama aynı
  iptali bir daha iletmez.
- İptal yazımı: `revoked_at = SYSUTCDATETIME()` ifadenin başında sabitlenir, oysa diğer düğümler satırı ancak commit'ten
  sonra görür ve en çok `EndPollOverlapMs` geriye bakar. Bu yüzden iptal kendi işleminde önce satırları özel kilitle
  kilitler (`XLOCK, ROWLOCK, HOLDLOCK`; X kilidi paylaşımlı kilitlerle de uyuşmaz, böylece kilitli okuyucular, örneğin
  SERIALIZABLE veya `READCOMMITTEDLOCK`, de damgadan önce beklenir), sonra damgalar ve hemen commit eder: her kilit
  beklemesi damgadan önce olur. Bağlantı çağıranın ortam işlemine (`TransactionScope`) katılmaz; iptal kendi başına commit
  edilir, çağıranın geri alması onu geri almaz (`SessionEndPollTests`: satır kilitliyken bekleyen iptal diğer düğüme yine
  ulaşır; ortam işlemi geri alınsa da iptal kalır). **Çağıran, iptal ediciyi çağırırken kendi işleminde `sessions`
  satırlarında kilit tutmamalıdır**: iptal ayrı bağlantıda çalıştığı için çağıranın kilidini komut zaman aşımına kadar bekler
  (SQL Server'ın göremediği iki bağlantılı bir kilitlenme) ve başarısız olur.
- Ölçüm (LocalDB, iki süreç içi host, gerçek saat, 10 tur): diğer düğümde kapanış 234–261 ms, p100 < 1 sn
  (`RevocationAcrossNodesTests`).

### Realtime tarafı

`ConnectionRegistry` oturuma göre de indekslenir (`GetBySession`, `EnumerateSession`); kapatıcı tam tarama yerine sona eren
her oturumu indekste arar. El sıkışma ilkeyi bağlar, bağlantıyı oturumu altında indeksler, tam bariyer, sonra kapatıcının
kaydına bakar; kapatıcı kaydeder, tam bariyer, sonra indekse bakar. Çerçeve (`Error{UNAUTHENTICATED}` rid'siz), kapatma kodu
(1008) ve 2 dk'lık kayıt değişmedi.

## Kayan ve mutlak süre

- Kayan `SlidingLifetimeDays` (30), mutlak `AbsoluteLifetimeDays` (90). `expires_at` her zaman etkin süredir:
  `min(son kullanım + 30 gün, issued_at + 90 gün)`. Mutlak süre kullanımla **uzamaz**; arama ayrıca
  `issued_at > now - mutlak` ister.
- `last_seen_at` ve kayan süre istek yolunda yazılmaz: oturum başına en çok `LastSeenWriteIntervalMinutes` (5 dk) bir kez,
  sınırlı bir kuyruğa (`SessionActivityQueue`, dolarsa düşer, bloklamaz) girer; arka plan yazıcısı `ActivityFlushIntervalMs`
  (1 sn) aralıkla birçok oturumu tek `UPDATE … JOIN OPENJSON` ile yazar. İptal edilmiş veya süresi dolmuş oturum yazılmaz,
  geri gelmez. Satırı kilitli bir yazıcı doğrulamayı bekletmez (`SessionLifecycleTests`).
- Açık WS süre dolunca da kapanır (yoklamanın süre penceresi, `The session has expired.`). WS'in kendisi kayan süreyi
  uzatmaz; istemcinin HTTP çağrıları ve yeniden bağlanmaları uzatır. 30 gün hiçbir istek yapmadan açık kalan bağlantı süre
  dolumunda kapanır.

## HTTP oturum şeması (`YankiSession`)

- Varsayılan şema yoktur. Çerçeve tek kayıtlı şemayı kendiliğinden varsayılan yapar; bu, oturum işleyicisini `/ws`, sağlık
  yoklamaları ve ping dahil her istekte çalıştırırdı. `ExplicitDefaultSchemeProvider` bunu kapatır: varsayılan yalnız
  yapılandırma açıkça verirse vardır, Yankı vermez. Uçlar `RequireSession()` ile ister.
- Kimlik bilgisi: `Authorization: Bearer <token>` (Origin'e bakılmaz, çereze üstün gelir), yoksa `__Host-yanki_session`.
- Çerez için **GET ve HEAD dışındaki her yöntemde** (OPTIONS dahil) tam bir `Origin` başlığı `OriginAllowList`'te olmalıdır;
  değilse çerez **aranmadan** 401. GET ve HEAD durum değiştirmez, `Origin` istemez.
- Ret: 401 + `WWW-Authenticate: Bearer` (Negotiate asla; tarayıcı parola sormasın). Geçici arama hatası: 503 + `Retry-After`.
- İşleyici `HttpContext.SetSessionPrincipal` ile ilkeyi bağlar; uçlar `GetSessionPrincipal()` ile okur.

## Giriş tamamlayıcı (`ISignInCompleter`)

- Oturumu `ISessionIssuer` ile verir; yanıt `Cache-Control: no-store`.
- Varsayılan tarayıcı yoludur: token yalnız çerezde, gövdede yok. Çerez `__Host-yanki_session`, `HttpOnly`, `Secure`,
  `Path=/`, `Domain` yok, `SameSite=CookieSameSite` (varsayılan `Lax`: OIDC dönüşü oturumlu insin), ömrü mutlak süre.
- Tarayıcı dışı istemci `X-Yanki-Session-Delivery: bearer` gönderir: token gövdede (`SignInResponse.token`), çerez yok.
- `DeviceId` M1'de verilmez (cihaz kaydı yok); istemci adresi ve `User-Agent` kesilerek saklanır, loglanmaz.

## Uçlar (`/api/v1/auth`)

| Uç | Yöntem | Ne yapar |
|---|---|---|
| `/signout` | POST, `RequireSession` | Geçerli oturumu iptal eder (`SignOut`), çerezi aynı özniteliklerle siler, 204 |
| `/session` | GET, `RequireSession` | Geçerli oturum: `sessionId`, `userId`, `homeDomain`, `displayName`, `isOrgAdmin`. Ret 401'dir; sunulan oturum var ve bilerek sonlandırılmışsa (satırında `revoked_at` var: çıkış ya da yönetici iptali) gövde `{"reason":"revoked"}`'dur, öteki her 401'de (süre dolmuş, bilinmeyen, kimlik bilgisi yok) neden yoktur (M3, `docs/m3-plan.md` P18 (b)) |

**Oturum sorusunun nedeni (M3, P18 (b)).** Web istemcisi `revoked` nedenini görünce yerel veriyi hemen siler; neden yoksa veri
bir sonraki oturum açmaya kadar durur (K11 (d)). Neden yalnız o oturumun kendi belirtecini sunana verilir: 401 yolunda sunulan,
biçimi doğru belirtecin özetiyle tek bir indeks aramasıdır (`IX_sessions_token_hash`), başka bir oturum hakkında bir şey söylemez.
Yalnız bu uçta yapılır; arama başarısız olursa yanıt nedensiz 401'dir. Süpürülmüş (silinmiş) bir oturum bilinmeyen sayılır.

## Süpürme

`SessionSweeper` her `SweepIntervalMinutes` (60) dakikada, `EndedSessionRetentionDays` (7) günden önce süresi dolmuş veya
iptal edilmiş oturumları 1000'lik gruplarla siler (süre ve iptal indeksleri). M2'den beri yalnız `worker` rolündeki düğümde
başlar (`docs/configuration.md` "Roller"); idempotenttir, birden çok `worker` aynı anda çalıştırabilir.

## Yapılandırma (`Yanki:Identity:Sessions`)

| Anahtar | Varsayılan | Not |
|---|---|---|
| `SlidingLifetimeDays` | 30 | |
| `AbsoluteLifetimeDays` | 90 | kayandan kısa olamaz |
| `EndPollIntervalMs` | 250 | 50–500 (K4: 250–500) |
| `EndPollOverlapMs` | 2000 | en az 2 × yoklama aralığı |
| `CacheTrustWindowMs` | 1000 | en az 2 × yoklama aralığı |
| `CacheEntryLifetimeSeconds` | 60 | |
| `MaxCachedSessions` | 200000 | aşılınca yeni oturum önbelleğe alınmaz |
| `LastSeenWriteIntervalMinutes` | 5 | |
| `ActivityFlushIntervalMs` | 1000 | |
| `LookupTimeoutMs` | 2000 | doğrulayıcının ve yoklamanın SQL sınırı |
| `SweepIntervalMinutes` | 60 | |
| `EndedSessionRetentionDays` | 7 | 1–365; 0 olamaz (satır diğer düğümlerin yoklamasından önce silinirdi) |
| `CookieSameSite` | `Lax` | `Strict` de olur |

## Loglama

Olay kimlikleri 2100–2199. Yalnız oturum ve kullanıcı kimliği, sayı ve neden; token, özeti, çerez, istemci adresi veya ad
asla (`SessionHttpTests` gerçek log dosyasında token'ı ve özetini arar). Yoklama hatası bir hata dizisinin başında bir kez
uyarı, düzelince bilgi olarak loglanır.

## Laboratuvarda doğrulanacaklar

- İki ayrı makinedeki iki düğümde (aynı SQL) iptal → diğer düğümde WS kapanış süresi (`m1-e2e`, `Test-YankiSignIn.ps1`).
- Gerçek LB arkasında ve 3+ düğümde yük altında yoklamanın SQL maliyeti (`docs/m1-plan.md` §5).
- Tarayıcıda çerez yolu (M3).
