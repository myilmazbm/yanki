# M1 Kimlik — iş paketi planı

Durum: sahibin kararları verildi (2026-11-26; K1–K9 §2'deki önerilerle aynı). Kapsamın kaynağı `docs/plan-v1.md` §3.6 ve §9 (M1 satırı);
bu belge onu bugünkü koda ve tek forest'lı laboratuvara göre paketlere böler. Uygulama ayrıntısı tasarlanmaz.

## 0. Bugün elimizde ne var (koddan)

| Alan | Durum | Kaynak |
|---|---|---|
| `Yanki.Identity` projesi | **Boş**: yalnızca csproj (Core ve Data referansı), tek satır kod yok; host'a bağlı değil | `server/src/Yanki.Identity/Yanki.Identity.csproj`, `server/src/Yanki.Server/Modules.cs` (yalnız Data + Realtime) |
| Oturum sözleşmesi | `ISessionAuthenticator.AuthenticateAsync(string token, ct)` ve `SessionPrincipal(SessionId, UserId, HomeDomain, DeviceId, DisplayName, IsOrgAdmin)`; null = reddet, istisna = geçici hata | `server/src/Yanki.Core/Sessions/` |
| Doğrulayıcılar | `DevTokenSessionAuthenticator` (`dev:<ad>`, yalnız `AllowDevTokens`), yoksa `FailClosedSessionAuthenticator` (herkesi reddeder); gerçek doğrulayıcı düz `AddSingleton` ile kaydedilince kazanır | `server/src/Yanki.Realtime/Sessions/`, `RealtimeServiceCollectionExtensions.cs` |
| Dev token koruması | Development dışında `AllowDevTokens=true` başlangıçta reddedilir (`AllowInsecureHttp` laboratuvar istisnası) | `server/src/Yanki.Server/Hosting/YankiHostFactory.cs`, `docs/protocol.md` el sıkışma adım 3 |
| Şema | `identity_sources` (`kind`, `name` UQ, `home_domain`, `config` JSON), `users` (`external_id`, `UQ(home_domain,user_name)`, `is_org_admin`, `state`), `devices`, `sessions` (`token_hash` UQ, `expires_at`, `revoked_at`, `last_seen_at`), `audit_logs` | `server/src/Yanki.Core/Domain/Identity.cs`, `server/src/Yanki.Data/Configurations/IdentityConfigurations.cs`, tek göç `Migrations/20260905131614_Init.cs` |
| Eksik şema | `users.sid`, `users.upn` yok (M1'de ek göçle gelecek); `messages` filtreli indeksindeki etkisiz `INCLUDE` "ilk M1 göçünde" kaldırılacak | `docs/data-model.md` "users.sid ve users.upn", "Neden filtreli indeks" |
| WS bağlantı kaydı | Kullanıcıya göre indeksli (`GetByUser`); oturum (session) kimliğine göre arama yok; kapatma `RequestClose`/`SendThenClose` | `server/src/Yanki.Realtime/Connections/IConnectionRegistry.cs`, `ClientConnection.cs` |
| Çerez + Origin | Yok. `Hello.token` boş bırakılırsa M1'de Origin izin listesi ve HttpContext'e erişen doğrulayıcı gerekir; doğrulayıcı bugün HttpContext görmez | `docs/protocol.md` "Uç nokta", `api/proto/yanki/v1/frames.proto` `Hello.token` yorumu |
| İptal sinyali | Protokolde "oturum iptal edildi" için ayrı bir çerçeve/kapatma nedeni yok; en yakını `Error{UNAUTHENTICATED}` + 1008 (istemci `closed` olur) | `docs/protocol.md` kapatma tablosu, `api/fixtures/ws/unauthenticated.json` |
| Mesh | Yalnız `api/proto/yanki/cluster/v1/mesh.proto` ve `cluster_nodes`; çağıran kod yok, mesh M2'de | `docs/architecture.md` §3 |
| Paketler | Negotiate, OpenIdConnect, `System.DirectoryServices.Protocols`, IdentityModel, RateLimiting **yok** | `server/Directory.Packages.props` |
| Doctor | `identity` kontrolü yalnız süreç hesabını raporlar; AD/GC kontrolü yok | `server/src/Yanki.Server/Diagnostics/IdentityDoctorCheck.cs` |
| HTTP | Kestrel `Http1AndHttp2`; istek logu yolu loglar (sorgu dizesini değil); OpenAPI yalnız Development'ta `MapOpenApi` | `YankiHostFactory.cs`, `Logging/YankiRequestLogging.cs`, `Endpoints/YankiEndpoints.cs` |
| İstemci | `@yanki/core` yalnız WS istemcisi (`getToken()` her bağlantıda çağrılır, `retryOnAuthFailure`), `storage/`, `platform/`; `auth/`, HTTP API istemcisi, `apps/` yok | `clients/packages/core/src/`, `docs/client-core.md` |

Plan ile kod/belgeler arasındaki uyuşmazlıklar (paketler bunlara göre yazıldı):
- Görev tanımındaki "protocol.md P1–P7 kararları" `docs/protocol.md`'de numaralı olarak yok; ilgili kural el sıkışma adım 3'tür
  (doğrulayıcısız düğüm açılır, her `Hello` `UNAUTHENTICATED` + 1008 alır). `clients/packages/core/src/ws/client.ts` ve
  `clients/packages/test-utils/src/fixtures.ts` yorumları var olmayan "P7"ye atıf yapıyor; foundation paketinde düzeltilir.
- §3.6 sunucu tarafı `Authentication.OpenIdConnect` (sunucu RP) der; §4.2/§4.4 istemcide PKCE (`oidc-client-ts`,
  `expo-auth-session`) der. İkisi farklı modellerdir → karar K3.
- §3.6 iptali "node-yerel 60 sn LRU + bus ile invalidation" ile anlatır; bus M2'dedir ve 60 sn önbellek, çıkış kriterindeki
  "WS 1 sn'de düşer" ile yalnız aynı düğümde bağdaşır → karar K4.
- §5 "sır yok (gMSA + cert store)" der; `docs/data-model.md` ve `IdentitySource.Config` yorumu "sırlar DPAPI'de" der. Trust'sız
  forest sync'i bir bağlanma hesabı ister → karar K6.
- §4.3 masaüstünde "keyring ile refresh token" der; §3.6 oturum modeli tek opak token'dır (refresh yok). M1 opak token'la
  ilerler; masaüstü M4'te aynı token'ı keyring'de saklar.
- M0 kurulum testi LocalSystem ile koştu (`docs/plan-v1.md` §9 M0 durumu); üretim gMSA + `HTTP/yanki.corp` SPN'idir
  (`docs/operations.md` §2). Kerberos doğrulaması bu farkı hesaba katmalı (bkz. §5).

## 1. Kapsam

### 1.1 Şimdi yapılır ve tek forest'la doğrulanır
- **Şema**: `users.sid`, `users.upn`, oturumun kimlik yöntemi; tek ek göç.
- **Oturumlar**: 32 bayt opak token, SHA-256 özeti `sessions`'ta; 30 gün kayan / 90 gün mutlak; çıkış; node-yerel önbellek;
  gerçek `ISessionAuthenticator` (dev/fail-closed yerine).
- **İptal → WS**: admin bir oturumu veya kullanıcının tüm oturumlarını iptal eder, o oturumun WS bağlantıları ≤1 sn içinde
  `Error{UNAUTHENTICATED}` + 1008 ile kapanır — aynı düğümde ve aynı SQL'e bağlı ikinci düğümde (K4).
- **AD sync (tek kaynak)**: `System.DirectoryServices.Protocols` ile sayfalı arama, `objectGUID` anahtar, `objectSid`/UPN saklanır,
  kaybolan/devre dışı kullanıcı `Disabled` olur ve oturumları iptal edilir, iç içe grup (`1.2.840.113556.1.4.1941`) yalnız
  admin grubu eşlemesi için; `sp_getapplock` lider kilidi (roller M2'ye kadar kapılamadığı için şart); `yanki doctor` `ad` kontrolü.
- **Negotiate/Kerberos**: `/api/v1/auth/negotiate` → SID ile kullanıcı → oturum.
- **LDAP bind**: `user@sonek` ile kaynağa yönlendirme, bind, oturum; hız sınırı.
- **RBAC çekirdeği + admin API**: tek `Authz` sınıfı, M1'de anlamlı olan tek rol `org_admin`; kimlik kaynakları CRUD, elle sync
  tetikleme, oturum listeleme/iptal; her admin eylemi `audit_logs`'a; ilk REST uçlarıyla OpenAPI üretimi
  (`docs/plan-v1.md` §9 M0 notu "OpenAPI üretimi (M1)").

### 1.2 Şimdi yapılır, doğrulaması sonra
| Parça | Bugün kanıt | Sonradan ne doğrular |
|---|---|---|
| Çok-forest sync (kaynak başına ayrı bağlayıcı, GC 3269) | Birim testleri sahte dizinle; tek forest'ta iki ayrı kaynak kaydı aynı forest'a | İkinci forest (trust'lı) + üçüncü (trust'sız) laboratuvarı: iki kaynaktan sync raporu, çakışan ad, SID eşleme |
| Trust'lı forest Kerberos | Yok (Spike B ertelendi) | İkinci forest'tan bir kullanıcının Edge/scripted istemciyle Kerberos bileti alıp giriş yapması |
| OIDC (ADFS) | Süreç içi sahte OIDC sağlayıcısıyla entegrasyon testleri (yalnız test kodu, üretim ürünü değil) | Laboratuvarda ADFS rolü (K2); trust'sız forest'ın kendi ADFS'i |
| Çerez + Origin WS yolu (K7) | Scripted istemcinin `Origin` başlığıyla testleri | M3 web uygulaması gerçek tarayıcıda |
| Trust'sız forest sync sırrı (K6) | Tek düğümde şifrele/çöz testi | İki etki alanı üyesi düğümün aynı sırrı çözebilmesi |

### 1.3 M1'den çıkarılması önerilenler
- **Gerçek web ve RN girişi** → M3 (web: intranet bölgesinde sessiz Negotiate, çerez, OIDC yönlendirmesi, Playwright) ve
  M6 (RN: `expo-auth-session`, `yanki://` deep link, `expo-secure-store`, Maestro). Masaüstü WebView2 Negotiate → M4.
- **Admin arayüzü** (`/admin` kaynak yönetimi ekranı) → M3 admin paneli v1; M1 yalnız REST + CLI verir.
- **`team_owner`/`conv_*` rolleri ve grup→takım eşlemesi** → M2/M3 (takım ve konuşma özellikleri o zaman var).
- **SAML** zaten v1.1.

### 1.4 "Web + RN'de giriş" için en küçük dürüst ikame
İki parçalı bir laboratuvar betiği (`m1-e2e` paketi):
1. `@yanki/core` WS istemcisini Node'da gerçek bir düğüme bağlayan küçük bir TS aracı (`clients/tools/signin-probe/`): LDAP formu
   ile token alır (`fetch`), `getToken()` ile `Hello` yapar, `Welcome`'ı ve kapanış kodunu/zamanını raporlar. Web ve RN aynı
   `@yanki/core` ve aynı HTTP uçlarını kullanacağı için bu, ortak katmanın uçtan uca kanıtıdır.
2. Bir PowerShell sürücüsü (`deploy/lab/Test-YankiSignIn.ps1`): etki alanı üyesi bir makineden `-UseDefaultCredentials` ile
   Negotiate token'ı alır (tarayıcının yapacağı şeyin aynısı), probe'u çalıştırır, admin API ile iptal eder ve WS'in kaç ms'de
   düştüğünü ölçer; iki düğümlü varyantta iptal diğer düğümden yapılır.
Bu, çıkış kriterinin "giriş yapar" ve "1 sn'de düşer" kısımlarını tek forest için kanıtlar. Tarayıcı çerezi, OIDC yönlendirmesi,
deep link ve güvenli depolama M3/M6'nın çıkış kriterine **açıkça** taşınır.

## 2. Sahibin vermesi gereken kararlar

**K1. M1 hangi kriterle kapanır?** — **Karar: tek forest + betik istemci, adlandırılmış istisnalarla.** Öneri: "tek forest + scripted istemci" ile kapanır; çok-forest girişi, OIDC'nin ADFS'le
kanıtı ve web/RN girişi adlandırılmış istisna olarak M0'daki gibi kayda geçer, çok-forest için "ikinci forest bulunduğunda
yapılacak doğrulama listesi" (§5) tutulur. — Evet: M2 bloklanmaz, risk görünür kalır. Hayır: M1 ikinci forest ve web/RN gelene
kadar açık kalır; M2 kimlik isteyen her işte dev token'la ilerler.

**K2. OIDC M1'de mi ve laboratuvara ADFS eklenebilir mi?** — **Karar: M1'de sahte sağlayıcıyla; laboratuvarda ADFS yok, gerçek doğrulama istisna.** Öneri: M1'de sahte sağlayıcıya karşı yazılır ve incelenir; mevcut
laboratuvara ADFS rolü (Windows Server rolü, üretimde yeni ürün değil) eklenebiliyorsa M1 içinde gerçek doğrulama yapılır. —
ADFS eklenir: OIDC M1'de kanıtlanır. Eklenmez: kod M1'de, kanıt istisna. OIDC M6'ya ertelenir: ~0,6–1,1M token tasarruf, ama
trust'sız forest için LDAP dışında yol kalmaz ve en riskli doğrulama kodu en son ve tek başına incelenir.

**K3. OIDC modeli.** — **Karar: sunucu RP; yerel istemci tek kullanımlık kodla devralır.** Öneri: **sunucu RP** (gizli istemci, yetkilendirme kodu + PKCE, `state`/`nonce` sunucuda); web yönlendirmeyle,
RN sistem tarayıcısıyla sunucunun `/auth/oidc/start`'ına gider ve dönüşte tek kullanımlık kısa ömürlü bir kodu Yankı oturumuna
çevirir. — Sunucu RP: ADFS'e tek istemci kaydı, token doğrulama tek yerde, forest başına ADFS yapılandırması yalnız sunucuda;
istemci sırrı gerekir (K6). İstemci PKCE (§4.2/§4.4 metni): sunucu sırsızdır ama istemcinin getirdiği ADFS token'ını doğrulamak
zorundadır (aud/iss/imza), her forest'ın ADFS'ine her istemci tipi ayrı kaydedilir. Her iki durumda `docs/plan-v1.md` §3.6 veya
§4.2/§4.4'ten biri düzeltilmelidir.

**K4. Mesh yokken iptal diğer düğümlere 1 sn'de nasıl ulaşır?** — **Karar: SQL yoklaması 250–500 ms; mesh M2'de yalnız hızlandırır.** Öneri: her düğüm SQL'deki iptalleri ~250–500 ms aralıkla tek bir
indeksli sorguyla okur (iptal edilen oturumlar `revoked_at` üzerinden), yerel önbelleği ve bağlantıları kapatır; M2'de mesh yalnız
hızlandırıcı olarak eklenir. — SQL yoklaması: "doğruluk bus'a dayanmaz" kilitli kuralıyla uyumlu, yeni ürün yok, düğüm başına
saniyede 2–4 hafif sorgu; ama §3.6'daki "bus ile invalidation" metni değişir (**kilitli karara dokunmaz, plan metnine dokunur**).
Mesh'i öne çekmek: M2'nin en riskli parçası M1'e girer (önerilmez). Yalnız tek düğüm: çıkış kriteri çok düğümde karşılanmaz.

**K5. NTLM kabul edilsin mi?** — **Karar: varsayılan yalnız Kerberos; NTLM yapılandırmayla.** Öneri: varsayılan yalnız Kerberos; NTLM'e yapılandırmayla izin (laboratuvar/geri dönüş). — Yalnız
Kerberos: IP ile veya SPN'siz adla gelen istemci girişte düşer (doğru davranış, ama destek çağrısı üretir); localhost testleri
NTLM'e düştüğü için Kerberos laboratuvarda başka bir makineden sınanmalıdır. NTLM açık: her ortamda "çalışır", ama zayıf
protokol ve LB arkasında bağlantı yakınlığı sorunları kabul edilir.

**K6. Sırlar nerede (trust'sız forest bağlanma hesabı, OIDC istemci sırrı)?** — **Karar: DPAPI-NG (düğüm grubu), şifreli olarak `identity_sources.config`'te.** Öneri: DPAPI-NG, koruyucu olarak düğüm bilgisayar
hesaplarının güvenlik grubu (`docs/operations.md` §2'deki `YankiNodes`); şifreli blob `identity_sources.config` içinde. —
DPAPI-NG: Windows'un kendi özelliği, her düğüm çözer, yeni ürün yok; §5 "sır yok" ifadesi "sır yalnız DPAPI-NG ile" diye düzeltilir.
Makine DPAPI: her düğüme ayrı girilir, çok düğümde işletim yükü. Sır hiç tutulmaz: trust'sız forest yalnız kullanıcının kendi
bind'ı ile girer, sync yapılamaz (kullanıcı ilk girişte oluşturulur), OIDC yalnız istemci-PKCE modeliyle mümkün olur.

**K7. Çerezle doğrulanan web WS yolu (boş `Hello.token` + Origin izin listesi) M1'de mi?** — **Karar: evet, sunucu tarafı M1'de.** Öneri: evet, sunucu tarafı M1'de
(`docs/protocol.md` bunu M1'e yazıyor; `ISessionAuthenticator` sözleşmesi bir kez değişsin). — Evet: ~+0,2–0,4M token, kanıtı
M3'te tarayıcıda. Hayır: M1 yalnız Bearer; M3'te Core sözleşmesi ve Realtime el sıkışması yeniden açılır.

**K8. Giriş adı (`users.user_name`) ne olur?** — **Karar: küçük harfli UPN; çakışma raporlanır, birleştirilmez.** `UQ(home_domain, user_name)` v1'de tek `home_domain` ile tüm forest'lar için
küreseldir. Öneri: küçük harfli UPN; çakışma (trust'sız iki forest'ta aynı UPN) sessizce birleştirilmez, sync hatası olarak
admin'e raporlanır. — UPN: kullanıcının bildiği ad, mention için uzun. `sAMAccountName`: kısa ama forest'lar arası çakışması
neredeyse kesin. `sam@kaynak` gibi türetilmiş ad: benzersiz ama kullanıcıya yabancı.

**K9. `org_admin` nereden gelir?** — **Karar: kaynak başına bir AD grubu + acil durum CLI'ı.** Öneri: kaynak başına yapılandırılan bir AD grubu (iç içe çözümlü), sync'te ve girişte
değerlendirilir; ilk kurulum ve acil durum için `yanki admin grant <upn>` CLI'ı (yerel yönetici, audit'li). — Grup: yetki AD'de
yönetilir, kaldırılınca bir sonraki sync'te düşer. Yalnız CLI/DB: AD'den bağımsız, ama yetki kaldırma unutulur.

Kilitli mimari kararlara dokunan bir öneri yok. K4 ve K6 `docs/plan-v1.md` metnini değiştirir; K3 ise plan içi çelişkiyi çözer.

## 3. İş paketleri

Ortak kurallar: her paket `../YANKI-wt/<id>` worktree'sinde, `wp/<id>` dalında; kendi derleme/testini kendisi çalıştırır
(CLAUDE.md komutları); varsayılan değerler options sınıflarında durur, `appsettings.json`'a yazılmaz; `Directory.Packages.props`,
göç ve `Modules.cs` yalnız `m1-foundation`'ındır — sonradan ihtiyaç doğarsa paket durur ve lider'e bildirir. Her paketin belgesi
kendi dosyasıdır (`docs/configuration.md` modül bölümlerini modül belgelerine bırakır).

### m1-foundation (önce, tek başına)
- **Amaç**: paralel paketlerin çakışmadan çalışabileceği dikişleri ve şemayı tek seferde koymak.
- **Yapar**: ek göç (`users.sid`, `users.upn`, oturum yöntemi, `revoked_at` iptal yoklaması için indeks [K4], etkisiz `INCLUDE`'un
  kaldırılması); `Domain/Identity.cs` ve yapılandırma güncellemesi; Core'da arayüzler (oturum verici/iptal edici, dizin kullanıcı
  arama, `Authz`); K7'ye göre `ISessionAuthenticator`'a bağlam (Origin/çerez) eklenmesi ve Realtime çağrı yerlerinin uyarlanması;
  `Yanki.Identity` iskeleti (`AddYankiIdentity`/`MapYankiIdentity`, her alt alan için boş kayıt dosyası) ve `Modules.cs` bağlantısı;
  M1'in tüm paket sürümleri; host boru hattında `UseAuthentication`/`UseRateLimiter` yeri; iptal sözleşmesi (`docs/protocol.md`
  metni + `api/fixtures/ws/session_revoked.json`); "P7" yorum düzeltmesi; `docs/identity.md` genel bakış.
- **Sahip olduğu dosyalar**: `server/src/Yanki.Core/Domain/Identity.cs`, `server/src/Yanki.Core/Sessions/**`, yeni
  `server/src/Yanki.Core/Identity/**`, `server/src/Yanki.Data/Configurations/IdentityConfigurations.cs`,
  `server/src/Yanki.Data/Migrations/**` (yeni göç + snapshot), `server/src/Yanki.Identity/**` (yalnız iskelet ve csproj),
  `server/src/Yanki.Server/Modules.cs`, `server/src/Yanki.Server/Hosting/YankiHostFactory.cs` (yalnız boru hattı),
  `server/src/Yanki.Realtime/Sessions/**` ve `RealtimeConnectionHandler.cs` (yalnız çağrı imzası), `server/Directory.Packages.props`,
  test csproj'larının paket referansları, `docs/protocol.md`, `docs/data-model.md`, `docs/identity.md`, `api/fixtures/ws/session_revoked.json`,
  iki istemci yorum satırı.
- **Bağımlılık**: K3, K4, K7 kararları.
- **Doğrulama**: mevcut tüm testler yeşil; göç up/down LocalDB'de (`MigrationTests` kalıbı); fixture sunucu sözleşme testinde
  ve istemci oynatıcısında; laboratuvar SQL'inde (2022) `yanki migrate` bir kez.
- **Bitti**: paralel paketlerin her biri yalnız kendi klasörüne yazarak derlenebilir; boş Identity modülüyle davranış M0 ile aynı.

### m1-sessions (dalga 1, paralel)
- **Amaç**: gerçek oturum ve iptal; çıkış kriterinin "1 sn'de düşer" kısmının sahibi.
- **Yapar**: token üretimi/özeti, SQL deposu, `ISessionAuthenticator` uygulaması (SQL çağrısı süre sınırlı, çünkü `Hello` zaman aşımı
  doğrulamayı kapsamaz — `ISessionAuthenticator` yorumu), node-yerel önbellek, kayan/mutlak süre (`last_seen_at` her istekte değil,
  seyrek yazılır), çıkış ucu, iptal yoklaması (K4), bağlantı kaydına oturuma göre arama ve iptalde kapatma, açık bağlantıların
  süre dolumunda kapanması; K7 evetse çerez verme ve WS Origin denetimi; süresi dolan oturum süpürmesi.
- **Dosyalar**: `server/src/Yanki.Identity/Sessions/**`, `server/src/Yanki.Realtime/Connections/ConnectionRegistry.cs`,
  `IConnectionRegistry.cs`, `ClientConnection.cs`, `RealtimeConnectionHandler.cs` (foundation bittikten sonra; K7 Origin denetimi),
  `server/src/Yanki.Realtime/Sessions/RealtimeSessionConnectionCloser.cs` (oturuma göre arama buraya eklenir),
  `server/tests/*/Identity/Sessions/**`, `server/tests/*/Realtime/Revocation*`,
  `docs/identity-sessions.md`.
- **Bağımlılık**: m1-foundation.
- **Doğrulama**: LocalDB entegrasyon testleri (iptal edilen/süresi dolan/bilinmeyen token, kayan süre); aynı veritabanına bağlı iki
  süreç içi host ile "diğer düğümden iptal → WS ≤1 sn" testi (`Microsoft.Extensions.TimeProvider.Testing` ile değil, gerçek saatle
  bir üst sınır testi); sözleşme fixture'ı. Laboratuvar: m1-e2e'de.
- **Bitti**: dev/fail-closed doğrulayıcı üretim yolunda kullanılmıyor; iki düğümlü test p100 <1 sn.

### m1-directory (dalga 1, paralel)
- **Amaç**: AD kaynağından kullanıcı sync'i ve giriş yollarının kullandığı dizin araması.
- **Yapar**: AD kaynak yapılandırması (`identity_sources.config` şeması), LDAP bağlantı fabrikası (servis kimliğiyle Negotiate bind;
  K6 için sırlı bind), sayfalı sync, `objectGUID`/`objectSid`/UPN eşleme, devre dışı/kaybolan kullanıcı → `Disabled` + oturum iptali
  (Core arayüzü), admin grubu çözümü (K9), girişte tek kullanıcı tazeleme (sync'ten önce gelen yeni çalışan), lider kilidi ve
  zamanlayıcı, `yanki doctor` `ad` kontrolü. `user_name` 128 karakterde kalır: UPN'i daha uzun olan kullanıcı kırpılmaz,
  K8 çakışması gibi admin'e raporlanan bir sync hatasıdır.
- **Dosyalar**: `server/src/Yanki.Identity/Directory/**`, `server/tests/*/Identity/Directory/**`, `docs/identity-directory.md`.
- **Bağımlılık**: m1-foundation.
- **Doğrulama**: birim testleri sahte dizin sonuçlarıyla (sayfalama, yeniden adlandırma, UPN değişimi, silinme, K8 çakışması);
  LocalDB'de upsert idempotentliği. Laboratuvar: tek etki alanının tam sync'i, AD'de bir kullanıcıyı devre dışı bırak → sonraki
  sync'te `Disabled` ve açık WS'i düşer; iç içe grup ile `org_admin`; `yanki doctor` `ad` satırı.
- **Bitti**: laboratuvar raporu (sayılar, süre, hatalar) gizli bilgi ve ad içermeden pakete eklenir.

### m1-signin-windows (dalga 1, paralel)
- **Amaç**: Negotiate/Kerberos ve LDAP bind giriş uçları.
- **Yapar**: `/api/v1/auth/negotiate` (401 meydan okuması yalnız bu uçta; HTTP/1.1 gereği; K5), SID → kullanıcı (dizin arayüzü),
  oturum verme; `/api/v1/auth/ldap` (sonek → kaynak eşlemesi yalnız yapılandırılmış kaynaklara, bind, devre dışı/kilitli hesap,
  kullanıcı/IP başına hız sınırı, tek tip hata yanıtı), audit kaydı.
- **Dosyalar**: `server/src/Yanki.Identity/SignIn/Negotiate/**`, `server/src/Yanki.Identity/SignIn/Ldap/**`,
  `server/tests/*/Identity/SignIn/**`, `docs/identity-signin.md` (OIDC bölümü hariç; OIDC ayrı dosya).
- **Bağımlılık**: m1-foundation (dizin arayüzü sahte ile; gerçek uygulama m1-directory).
- **Doğrulama**: entegrasyon testi: gerçek soketli test host'una `UseDefaultCredentials` ile istek (CI'da NTLM'e düşer — yalnız boru
  hattı kanıtı); LDAP sonek yönlendirme ve filtre kaçışı birim testleri. Laboratuvar: düğüm dışındaki etki alanı üyesi makineden
  Kerberos (`klist`'te `HTTP/<ad>` bileti, sunucu logunda yöntem Kerberos); LDAP formu doğru/yanlış parola, devre dışı hesap.
- **Bitti**: iki yöntem de laboratuvarda oturum verir; K5'e göre NTLM davranışı belgelenmiş.

### m1-oidc (dalga 1, paralel; K2'ye bağlı)
- **Amaç**: ADFS OIDC ile giriş (trust'sız forest'ların ve mobilin yolu).
- **Yapar**: kaynak başına OIDC yapılandırması, K3 modeli, yerel istemci için tek kullanımlık devir kodu, kullanıcı eşleme
  (değişmez bir talepten; e-posta/UPN tek başına değil), audit.
- **Dosyalar**: `server/src/Yanki.Identity/SignIn/Oidc/**`, `server/tests/*/Identity/SignIn/Oidc/**` (süreç içi sahte sağlayıcı dahil),
  `docs/identity-oidc.md`.
- **Bağımlılık**: m1-foundation.
- **Doğrulama**: sahte sağlayıcıyla olumsuz testler (yanlış `iss`/`aud`, süresi dolmuş, `alg` değişimi, `nonce`/`state` tekrarı,
  anahtar dönüşümü, yönlendirme URI'si). Laboratuvar: yalnız ADFS varsa.
- **Bitti**: olumsuz test listesinin tamamı yeşil; ADFS yoksa "doğrulanmadı" olarak işaretli.

### m1-admin (dalga 1, paralel)
- **Amaç**: `Authz` ve kaynak/oturum yönetimi REST uçları; OpenAPI üretimi.
- **Yapar**: `Authz` (org_admin; diğer roller için yer), `/api/v1/admin/identity-sources` CRUD (sırlar yazılabilir, asla okunamaz),
  elle sync tetikleme (`jobs`), oturum listeleme ve iptal (tekil / kullanıcının tümü), `audit_logs` kayıtları, `yanki admin grant` CLI
  (K9), OpenAPI: build'de üretim yok, yeni paket ve csproj değişikliği yok; host'u Development'ta açıp belgeyi çeken ve
  commit'li `api/openapi/yanki.v1.json` ile karşılaştıran bir test (yeniden üretme yolu belgelenir).
- **Dosyalar**: `server/src/Yanki.Identity/Admin/**`, `server/src/Yanki.Identity/Authorization/**`,
  `server/src/Yanki.Server/Cli/AdminCommand.cs` (yeni) ve `YankiCommandLine.cs` (tek satır), `api/openapi/**`,
  `server/tests/*/Identity/Admin/**`, `docs/admin-api.md`.
- **Bağımlılık**: m1-foundation (iptal ve sync tetikleme arayüzleri).
- **Doğrulama**: yetkisiz/yetkili her uç için entegrasyon testi; audit satırı; OpenAPI drift kontrolü.
- **Bitti**: admin olmayan hiçbir uca erişemez (403), her yazma bir audit satırı bırakır.

### m1-e2e (dalga 2, sonra)
- **Amaç**: çıkış kriterinin tek forest'lı kanıtı ve istemci tarafı asgarisi.
- **Yapar**: `@yanki/core` içinde küçük `auth/` (OpenAPI'den üretilen tiplerle giriş/çıkış çağrıları, token'ın `Storage`
  arayüzünde tutulması), `clients/tools/signin-probe/`, `deploy/lab/Test-YankiSignIn.ps1` (tek ve iki düğüm), `docs/operations.md`'ye
  "kimlik kurulumu" bölümü (SPN, AD kaynağı ekleme, doctor), laboratuvar koşusu ve sonuç kaydı.
- **Dosyalar**: `clients/packages/core/src/auth/**`, `clients/packages/core/test/auth*.test.ts`, `clients/tools/signin-probe/**`,
  `clients/pnpm-workspace.yaml` (araç eklenirse), `deploy/lab/**`, `docs/operations.md`, `docs/plan-v1.md` §9 M1 durum notu (lider onayıyla).
- **Bağımlılık**: tüm dalga 1 paketleri merge edilmiş.
- **Doğrulama**: `pnpm typecheck/lint/test`; laboratuvarda: Kerberos + LDAP ile giriş, iptal → WS kapanış süresi (tek düğüm ve iki
  süreçli iki düğüm), devre dışı bırakılan AD kullanıcısının bağlantısının düşmesi. Betik ad/adres içermez, hepsini parametre alır.
- **Bitti**: koşu çıktısı (ms değerleri, PASS/FAIL) M1 durum notuna girer.

### Sıra ve paralellik
```
m1-foundation ──► ┬─ m1-sessions ──────┐
                  ├─ m1-directory ─────┤
                  ├─ m1-signin-windows ┼──► m1-e2e
                  ├─ m1-oidc (K2) ─────┤
                  └─ m1-admin ─────────┘
```
Dalga 1'in beş paketi dosya paylaşmaz ve aynı anda koşabilir; bütçe sıkışırsa önce `sessions` + `directory`, sonra
`signin-windows` + `admin`, en son `oidc`. Merge sırası: sessions → directory → signin-windows → admin → oidc (sonrakiler
öncekinin gerçek uygulamasıyla bir kez yeniden derlenir).

### Kabul edilen istisnalar (M1 entegrasyonu)
- `m1-sessions`, dosya listesinde olmayan `server/tests/Yanki.IntegrationTests/Host/HostCompositionTests.cs`'i değiştirdi
  (kabul edildi).
- LDAP/Negotiate giriş hız sınırı redlerinin audit'i bir seli yalnız alttan sınırlar (pencere başına 1., 10., 100., … ret
  yazılır; sayaç düğüm yereldir); `docs/identity-signin.md` "Açık noktalar"da belgelendi, kabul edildi.

## 4. İncelemecinin bakacağı güvenlik noktaları

- **Token/oturum (sessions, foundation)**: `RandomNumberGenerator` ile 32 bayt; yalnız özet saklanır; token hiçbir log, hata iletisi,
  `Welcome`/`Error` çerçevesi veya sorgu dizesinde yok; her girişte yeni token (fixation yok); iptal ve devre dışı kullanıcı önbellekte
  yoklamalar başarılıyken en çok yoklama aralığı kadar, yoklama başarısız ya da yavaşken en çok önbellek güven penceresi
  (`CacheTrustWindowMs`, 1 sn) kadar yaşar; mutlak süre kayan süreyle uzamaz; açık WS süre dolunca da kapanır; `last_seen_at` yazımı sıcak
  yolu kilitlemez; doğrulayıcının SQL çağrısı süre sınırlı ve istisna/ null ayrımı sözleşmeye uygun (geçici hata ≠ reddet).
- **Çerez/Origin (K7)**: `HttpOnly`, `Secure`, `SameSite`, `__Host-` öneki; çerezle gelen durum değiştiren HTTP isteklerinde Origin
  denetimi; WS upgrade'de Origin izin listesi `PublicUrl` ile; boş `Hello.token` yalnız çerez varsa.
- **Kerberos/Negotiate**: meydan okuma yalnız giriş ucunda (global değil, aksi halde tarayıcı her istekte parola sorar); HTTP/2'de
  Negotiate çalışmaz, uç HTTP/1.1'e düşebilmeli; NTLM politikası K5'e göre ve logda yöntem görünür; SPN servis hesabında
  (gMSA) tek kayıt; LB arkasında `X-Forwarded-*` yalnız `KnownProxies`; kullanıcı SID ile eşlenir, ad ile değil; `sIDHistory` bilinçli
  olarak kullanılmıyor ya da açıkça ele alınıyor.
- **LDAP**: filtreye giren her değer RFC 4515 kaçışlı, DN birleştirme yok; **boş parola ile bind reddedilir** (anonim/kimliksiz bind
  "başarılı" döner); düz metin basit bind yok (LDAPS veya imzalı/şifreli Negotiate bind); referral izlenmez; her çağrı zaman aşımlı;
  sonek → sunucu eşlemesi yalnız yapılandırılmış kaynaklar (kullanıcı girdisiyle keyfi sunucuya bağlanma yok); hız sınırı AD hesap
  kilitleme eşiğinin altında; yanıtlar kullanıcı var/yok ayrımı sızdırmaz; `userAccountControl` devre dışı/kilitli denetimi.
- **OIDC**: `iss`, `aud`, `exp`/`nbf` (küçük saat payı), imza yalnız izinli `alg`'lerle ve metadata'dan gelen anahtarlarla, anahtar
  dönüşümü; `state`, `nonce`, PKCE; yönlendirme URI'si tam eşleşme; devir kodu tek kullanımlık, kısa ömürlü, bağlı olduğu istemciye
  özgü; kullanıcı eşleme değişmez talepten; ADFS token'ları loglanmaz.
- **İptal → WS**: iptal yalnız ilgili oturumun bağlantılarını kapatır; kapanış `Error{UNAUTHENTICATED}` + 1008, istemci yeniden
  bağlanma döngüsüne girmez; yoklama sorgusu indeksli ve sabit maliyetli; düğüm yeniden başlarken kaçırılan iptal yoktur (önbellek
  boş başlar).
- **Admin/RBAC**: her uç `Authz`'dan geçer (varsayılan reddet); sırlar API'den asla okunmaz; audit satırı aynı işlemde; CLI yalnız
  yerel yönetici.
- **Loglama (hepsi)**: token, parola, bind kimlik bilgisi, Kerberos bileti, ADFS token'ı, `code`/`state` loglanmaz; kişisel veri
  (UPN, ad, e-posta) yerine kullanıcı kimliği loglanır (CLAUDE.md); istek logu sorgu dizesini yazmamaya devam eder.
- **Açık depo**: test yapılandırmaları ve laboratuvar betikleri gerçek etki alanı adı, makine adı, adres veya hesap içermez.

## 5. Tek forest'lı laboratuvar neyi kanıtlar

| Paket | Kanıtlanabilir | Kanıtlanamaz |
|---|---|---|
| foundation | Göçün SQL Server 2022'de uygulanması | SQL Server 2025'e özgü davranış (üretim hedefi) |
| sessions | Tek ve iki düğümde (aynı VM'de iki süreç ya da VM + geliştirici makinesi) iptal ≤1 sn | Gerçek LB arkasında ve 3+ düğümde yük altında yoklama maliyeti |
| directory | Tek etki alanının sync'i, devre dışı bırakma, iç içe grup, `doctor` | GC üzerinden çok etki alanlı/çok forest arama, ikinci kaynak, sırlı bind (trust'sız) |
| signin-windows | Kerberos (düğüm dışı makineden), LDAP formu; LocalSystem/NetworkService ile makine hesabı SPN'i | gMSA + `HTTP/yanki.corp` takma ad SPN'i (laboratuvarda gMSA kurulmazsa), forest trust üzerinden bilet, seçici kimlik doğrulama |
| oidc | Hiçbir şey (ADFS yoksa) | ADFS'in gerçek talepleri ve anahtar dönüşümü |
| admin | Tamamı | — |
| e2e | Ortak çekirdekle giriş + iptal süresi | Tarayıcı, WebView2, RN |

Kodun körlemesine yapacağı çok-forest varsayımları (ikinci forest bulunduğunda tek tek sınanacak liste):
1. Trust'lı forest kullanıcısının Kerberos bileti, gMSA'daki tek SPN ile ve forest trust'ın ad soneki yönlendirmesiyle gelir.
2. Seçici kimlik doğrulamalı trust'ta kullanıcılar Yankı düğümlerine "Allowed to Authenticate" hakkıyla erişir (kurulum belgesi bunu söyler).
3. Negotiate'in verdiği SID, o forest'tan sync edilmiş kullanıcının `objectSid`'iyle birebir eşleşir; taşınmış kullanıcıda `sIDHistory`
   ile gelen eski SID eşleme için kullanılmaz.
4. SID ve `objectGUID` forest'lar arasında çakışmaz; `UQ(identity_source_id, external_id)` yeterlidir.
5. Her forest kendi kaynağıdır ve kendi GC'sinden (3268/3269) sync edilir; düğümler diğer forest'ın DC'lerini DNS ile bulur.
6. UPN'ler forest'lar arasında çakışmaz ya da çakışma K8'e göre raporlanır; trust'lı forest'lar arasında sonek çakışması zaten trust'ı bozar.
7. Admin grubu üyeliği yalnız kaynağın kendi forest'ında çözülür; başka forest'tan üyeler (foreign security principal) org_admin olmaz.
8. Trust'sız forest'a sync, o forest'taki bir bağlanma hesabıyla (K6) yapılır; LDAP bind girişi `user@sonek` ile doğru kaynağa gider.
9. Her forest'ın ADFS'i değişmez bir kullanıcı talebi (`objectGUID` türevi) verecek şekilde yapılandırılabilir.
10. Saat senkronu ve DNS koşullu yönlendirmeleri forest'lar arasında kurulu (doğrulama `doctor`'a girmez, kurulum belgesine girer).

## 6. Maliyet tahmini

Varsayımlar: yazıcı koşusu kodu, testleri ve kendi derleme/testini içerir; inceleme taze bir ajanla, diff'i (sonuçları değil) okuyarak
yapılır; laboratuvar adımı olan paketlerde laboratuvar bulgusu bir tur daha demektir. Referans: ad değişikliği 235k + 190k; altyapı
paketi tur başına 200k–560k ve birkaç tur; üç okuyuculu inceleme ~1,4M.

| Paket | Koşu | Token (aralık) | İnceleme önerisi |
|---|---|---|---|
| m1-foundation | 2–3 | 0,5–0,85M | 1 bağımsız inceleyici (şema + sözleşme) |
| m1-sessions | 3–5 | 0,9–1,7M | 1 inceleyici her turda + son turda 1 güvenlik odaklı ikinci okuyucu |
| m1-directory | 3–4 | 0,7–1,2M | 1 inceleyici; laboratuvar turu sonrası kısa ikinci bakış |
| m1-signin-windows | 3–5 | 0,6–1,2M | 1 inceleyici + son turda güvenlik odaklı ikinci okuyucu (LDAP/Negotiate) |
| m1-oidc | 2–4 | 0,6–1,1M | 1 inceleyici + güvenlik odaklı ikinci okuyucu (olumsuz test listesine karşı) |
| m1-admin | 2–3 | 0,35–0,6M | 1 inceleyici |
| m1-e2e | 2–4 | 0,4–0,85M | 1 inceleyici (betiklerde gizli bilgi/ad taraması dahil) |
| **Toplam (ajan)** | **17–28** | **~4,1–7,5M** | |
| Lider | 7 brif + 7 merge | ~0,2–0,4M | — |

Maliyeti belirleyenler: inceleme turu sayısı (her bağımsız inceleme yeni bulgu getirdi; tur sınırı koyun: en fazla 3), laboratuvar
turları (Kerberos/SPN ve LDAPS sertifikası en olası tur sebepleri), K2/K7 (OIDC ve çerez yolu birlikte ~0,8–1,5M). Üç okuyuculu tam
inceleme her paket için önerilmez; istenirse M1 sonunda yalnız kimlik doğrulama yüzeyine bir kez (~0,4–0,6M).

Lider payını küçük tutmak için: brifler bu belgenin ilgili bölümüne atıf yapar, paket raporu sabit biçimdedir (değişen dosyalar,
test sonucu, açık sorular, laboratuvar çıktısı), lider merge sonrası yalnız derleme + test komutunu çalıştırır.

## 7. Riskler (önem sırasıyla)

1. **Çok-forest kanıtlanmamış kalır.** M1'in ana amacı tek forest'ta görünmez kalabilir (varsayımlar §5). Dur ve sor: bir paket
   çok-forest için tek forest'ta sınanamayan bir tasarım kararı (ör. SID mi UPN mi eşleme) almak zorunda kalırsa.
2. **İptalin 1 sn'si mesh olmadan.** K4 yoklaması SQL'de beklenenden pahalıysa ya da iki düğümlü testte 1 sn tutmazsa. Dur ve sor:
   mesh'i öne çekmek, yeni bir ürün (Redis vb.) veya 60 sn önbelleği kabul etmek gündeme gelirse — kilitli karara dokunur.
3. **Laboratuvarda Kerberos üretim koşulunu temsil etmez.** LocalSystem/makine adı SPN'i ile çalışıp gMSA + takma ad SPN'inde
   bozulabilir; localhost NTLM'e düşer. Dur ve sor: laboratuvarda Kerberos bileti alınamıyor ve tek kanıt NTLM kalıyorsa.
4. **OIDC kör yazılır** (ADFS yok): ADFS'in talep ve uç nokta tuhaflıkları ilk gerçek kurulumda çıkar. K2 ile azaltılır.
5. **LDAP/LDAPS laboratuvar koşulu**: DC'de sertifika yoksa LDAPS sınanamaz; hız sınırı yanlışsa Yankı AD hesaplarını kilitletir.
6. **Açık depo sızıntısı**: laboratuvar adları, adresler veya hesaplar test dosyalarına ya da raporlara girer. Her inceleme bunu tarar.
7. **Paylaşılan dosya/göç çakışması**: foundation sonrasında şema ihtiyacı çıkarsa EF snapshot çakışır. Dur ve sor: paket göç veya
   `Directory.Packages.props` değişikliği isterse (lider seri olarak ekler).
8. **Kapsam kayması**: M2 (mesh, rol kapılama) veya M3 (web UI, admin paneli) işinin M1'e sızması.
9. **Bütçe**: bir paket üst tahminini aşarsa veya üçüncü inceleme turu hâlâ yüksek önemli bulgu getirirse dur ve sor.
10. **SQL Server 2022 (laboratuvar) / 2025 (üretim) farkı**: M1 göçü 2025'e özgü bir şey kullanmamalı.
