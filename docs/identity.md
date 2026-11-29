# Yankı kimlik modülü (M1) — genel bakış

Bu belge `Yanki.Identity` modülünün iskeletini, Core'daki sözleşmelerini ve paralel M1 paketlerinin nereye yazdığını
anlatır. İş paketleri ve kararlar: `docs/m1-plan.md`. Tel protokolü (çerez, Origin, oturumun sona ermesi):
`docs/protocol.md`. Şema: `docs/data-model.md` ("Kimlik"). Her alanın ayrıntısı kendi belgesindedir: `identity-sessions.md`,
`identity-directory.md`, `identity-signin.md`, `identity-oidc.md`, `admin-api.md`.

## Durum

Dalga 1'in beş paketi (`m1-sessions`, `m1-directory`, `m1-signin-windows`, `m1-oidc`, `m1-admin`) merge edildi ve
`m1-integration`'da birlikte sınandı: gerçek oturum doğrulayıcısı, Negotiate/LDAP/OIDC girişleri, dizin sync'i ve yönetim
API'si aynı düğümde çalışır. Paketler arası dikişleri gerçek uygulamalarla sınayan testler
`server/tests/Yanki.IntegrationTests/Identity/Integration/IdentitySeamTests.cs`'tedir (LDAP girişi → oturum → HTTP ve WS;
admin iptali → diğer düğümde WS < 1 sn; sync'in devre dışı bıraktığı kullanıcının oturumları; iki kaynak türünün sırrı;
elle sync; CLI yetkisi ile sync'in birbirini ezmemesi). Gerçek bir etki alanı gerektirenler aşağıdaki "Laboratuvar
doğrulama listesi"ndedir.

M2 bu modülde üç şeyi değiştirdi. Arka plan işleri rol kapılıdır (`docs/configuration.md` "Roller"): oturum sonu
yoklaması ve etkinlik yazıcısı `api` düğümünde, dizin eşitlemesi, oturum süpürücüsü ve OIDC devir temizliği `worker`
düğümünde başlar; kimlik ve yönetim uçları yalnız `api` düğümünde eşlenir. `IAuthz` kaynağa bağlı kararlar da verir
(`conv_member`, `conv_owner`; üyeliği teslimin kullandığı önbellekten okur, `docs/chat-api.md`). İstemci uçlarını açan
bir düğüm, gerçek zamanlı modülün fail-closed ya da geliştirme doğrulayıcısıyla başlamaz (başlangıç doğrulaması).

## Kayıt noktaları

Her alan tek bir kayıt sınıfına ve kendi klasörüne sahiptir; başka paketin dosyasına, göçe, `Directory.Packages.props`'a,
`Modules.cs`'e, Core sözleşmelerine veya host boru hattına dokunmaz. `AddYankiIdentity` kayıt sınıflarını aşağıdaki sırayla
çağırır, `MapYankiIdentity` her alana kendi rota grubunu verir.

| Alan | Klasör (`server/src/Yanki.Identity/`) | Paket | Kayıt sınıfı | Rota grubu | Yapılandırma |
|---|---|---|---|---|---|
| Anahtar halkası, sırlar | `Secrets/` | m1-foundation | `SecretsRegistration` | — | `Yanki:Identity:KeyRing` |
| Giriş devri deposu | `Handoff/` | m1-foundation | `AddYankiIdentity` içinde | — | — |
| Oturumlar | `Sessions/` | m1-sessions | `SessionsRegistration` | `/api/v1/auth` | `Yanki:Identity:Sessions` |
| Dizin | `Directory/` | m1-directory | `DirectoryRegistration` | — | `Yanki:Identity:Directory` |
| Negotiate girişi | `SignIn/Negotiate/` | m1-signin-windows | `NegotiateSignInRegistration` | `/api/v1/auth` | `Yanki:Identity:Negotiate` |
| LDAP girişi | `SignIn/Ldap/` | m1-signin-windows | `LdapSignInRegistration` | `/api/v1/auth` | `Yanki:Identity:Ldap` |
| OIDC girişi | `SignIn/Oidc/` | m1-oidc | `OidcSignInRegistration` | `/api/v1/auth` | `Yanki:Identity:Oidc` |
| Yetkilendirme | `Authorization/` | m1-admin | `AuthorizationRegistration` | — | — |
| Yönetim API'si | `Admin/` | m1-admin | `AdminRegistration` | `/api/v1/admin` | `Yanki:Identity:Admin` |

Varsayılan değerler her alanın options sınıfındadır, `appsettings.json`'da değil. Bölüm adları
`IdentityConfigurationSections`'ta, rota önekleri `IdentityEndpointRouteBuilderExtensions`'ta, şema adları
(`YankiSession`, `Negotiate`) `IdentityAuthenticationSchemes`'te durur.

Not: `Yanki.Identity.Directory` bir ad alanıdır; modül içinde `System.IO.Directory` gerekirse tam adıyla yazılır.

## Sözleşmeler

| Sözleşme | Amaç | Uygular | Çağırır |
|---|---|---|---|
| `Core.Sessions.ISessionAuthenticator` | `SessionCredential` (token + Bearer/Cookie) → `SessionPrincipal`; yalnız token'a bakar; null = reddet, istisna = geçici hata | m1-sessions (yokken Realtime'ın fail-closed/dev'i) | Realtime `Hello`, HTTP oturum şeması |
| `Core.Sessions.OriginAllowList` | Çerezin kabul edildiği kökenler (`PublicUrl`'in kökeni); çerez aranmadan **önce** uygulanır | m1-foundation | Realtime `Hello`, HTTP oturum şeması (durum değiştiren yöntemler) |
| `Core.Sessions.ISessionIssuer` | Kanıtlanmış kimliğe yeni oturum ve token | m1-sessions | `ISignInCompleter`, OIDC devir kullanımı |
| `Core.Sessions.ISessionRevoker` | Tek oturumu veya kullanıcının tüm oturumlarını iptal (SQL'e yazar) | m1-sessions | Çıkış ucu, admin API, dizin sync'i |
| `Core.Sessions.ISessionConnectionCloser` | Sona eren oturumların bu düğümdeki WS bağlantılarını `Error{UNAUTHENTICATED}` (rid'siz) + 1008 ile kapatır | Realtime (`RealtimeSessionConnectionCloser`) | m1-sessions iptal yoklaması ve süre denetimi |
| `Core.Identity.IDirectoryUserResolver` | SID veya `external_id` → `DirectoryUser` (gerekirse dizinden tazeler) | m1-directory | Negotiate, OIDC girişleri |
| `Core.Identity.IDirectoryCredentialVerifier` | `user@sonek` + parola → kaynağa yönlendirilmiş LDAP bind sonucu | m1-directory | LDAP girişi |
| `Core.Identity.IDirectorySyncTrigger` | Kaynak için tekilleştirilmiş elle sync işi | m1-directory | Admin API |
| `Core.Identity.IIdentitySourceConfigHandler` | Kaynak türü başına `config` JSON şeması: doğrula + sırları koru (async), okurken sırları çıkar | m1-directory (AD), m1-oidc (OIDC) | Admin API |
| `Core.Identity.ISecretProtector` | Kaynak sırlarını anahtar halkasıyla korur/çözer (async, K6) | m1-foundation (`Secrets/`) | Config işleyicileri, dizin, OIDC |
| `Core.Identity.IAuthz` | Tek yetki karar noktası, varsayılan ret; M2'de kaynağa bağlı (`conv_member`, `conv_owner`) | m1-admin, m2-chat | Admin API, sohbet uçları ve WS işleyicileri |
| `Identity.ISignInCompleter` | Başarılı her girişi aynı bitirir: oturumu verir, token'ı tarayıcıya çerezle, Bearer istemciye gövdede döner | m1-sessions | Negotiate, LDAP, OIDC uçları |
| `Identity.Handoff.ISignInHandoffStore` | Tek kullanımlık, kısa ömürlü, istemciye bağlı giriş devri kodu (K3) | m1-foundation (`SqlSignInHandoffStore`) | OIDC girişi |
| `Identity.RequireSession()` | Bir ucun veya grubun oturum istemesi (politika `YankiSession`) | m1-foundation | Admin API ve sonraki her oturumlu uç |
| `HttpContext.GetSessionPrincipal()`/`SetSessionPrincipal()` | İsteğin `SessionPrincipal`'ını talep adlarına bağlı kalmadan taşır | m1-sessions (yazar) | Uçlar (okur) |

Kişisel veri taşıyan kayıtlar (`DirectoryUser`, `SessionIssueRequest`) ve sır taşıyanlar (`SessionCredential`,
`IssuedSession`, `IdentitySourceConfigResult`) üretilen `ToString()`'i ezer: yalnız kimlikleri ve durumu yazar.

Gerçek `ISessionAuthenticator` düz `AddSingleton` ile kaydedilir; `Modules.AddModules` Identity'yi Realtime'dan sonra
çağırdığı için son kayıt kazanır ve Realtime'ın `TryAdd` ile koyduğu fail-closed/dev doğrulayıcı devre dışı kalır.

## HTTP boru hattı ve oturum isteyen uçlar

`YankiHostFactory.ConfigureApplication` sırası: forwarded headers → exception handler → status code pages → HSTS → istek
logu → **`UseAuthentication` → `UseAuthorization` → `UseRateLimiter`** → host uçları; ardından `Modules.MapModules`
(`UseWebSockets`, `/ws`, kimlik uçları). Kimlik katmanları forwarded headers'tan sonra (şema ve istemci adresi kesin) ve istek
logunun içindedir (401/429 loglanır). Servisleri (`AddAuthentication`, `AddAuthorization`, `AddRateLimiter`, ret kodu 429)
`AddYankiIdentity` koşulsuz kaydeder; hız sınırı politikalarını alanlar `Configure<RateLimiterOptions>` ile ekler.

**Varsayılan kimlik doğrulama şeması yoktur ve olmayacaktır.** Olsaydı oturum işleyicisi her istekte, `/ws` upgrade'i, sağlık
yoklamaları ve ping dahil, çalışırdı. Oturum isteyen uç veya grup bunu açıkça söyler:

```csharp
group.MapGet("/sessions", ListSessions).RequireSession();   // politika IdentityAuthorizationPolicies.Session
```

Politika `YankiSession` şemasıyla yalnız o uç için kimlik doğrular ve kimliği doğrulanmış kullanıcı ister; rol denetimi
(`IAuthz`) uç içinde, `HttpContext.GetSessionPrincipal()` ile yapılır. Negotiate şeması yalnız giriş ucunda meydan okur.

## Kimlik bilgisi ve Origin (K7)

- Bearer: `Hello.token` veya `Authorization: Bearer`. Masaüstü (Tauri), mobil ve betik istemcileri. `Origin`'e bakılmaz.
- Çerez: `__Host-yanki_session` (`SessionCookie.Name`), `HttpOnly`, `Secure`, `SameSite`, `Path=/`; değeri Bearer token'ın
  aynısıdır. WS'te yalnız `Hello.token` boşsa kullanılır.
- Origin kararı çağıranındır ve token aramasından **önce** gelir; doğrulayıcı yalnız token'a bakar. Reddedilen çerez hiç
  aranmaz: kayan süre ilerlemez, son görülme yazılmaz, zamanlama farkı oluşmaz.
  - **WS (uygulandı)**: `Hello` işleyicisi, `Origin` tam olarak bir tane ve `OriginAllowList`'te değilse çerezden kimlik bilgisi
    kurmaz ve `Error{UNAUTHENTICATED}` + 1008 döner. Kurallar (büyük/küçük harf, varsayılan bağlantı noktası, sonda nokta,
    `null`, eksik `Origin`, çerez sunan tarayıcı-dışı istemci) `docs/protocol.md` "Uç nokta"da ve `OriginAllowListTests`'te.
  - **HTTP (m1-sessions)**: oturum işleyicisi aynı listeyi GET ve HEAD dışındaki her yönteme (OPTIONS dahil) uygular.
    Tarayıcılar aynı kökenli GET/HEAD'de `Origin` göndermez; bu yöntemler `Origin` istemez ve hiçbir zaman durum
    değiştirmez. (`ISessionAuthenticator`'ın Core yorumu hâlâ "GET, HEAD, OPTIONS" der; Core sözleşmesi bu entegrasyonda
    değiştirilmedi, Açık noktalar.)
- İzin listesi `Yanki:Server:PublicUrl`'in kökenidir; ayarlı değilse hiçbir çerez kabul edilmez.
- Token 32 rastgele bayttır, veritabanında yalnız SHA-256 özeti durur.

## Oturumun sona ermesi (K4)

`ISessionRevoker` `sessions.revoked_at`'i yazar. Her `api` düğümü (çağıran dahil) iptalleri 250–500 ms aralıkla
`IX_sessions_revoked_at` üzerinden yoklar, önce yerel önbelleğinden düşürür, sonra `ISessionConnectionCloser.CloseSessions`
ile tek çağrıda kapatır (M2'den beri rol kapılı; WS bağlantısı yalnız `api` düğümünde olur). Çağıran,
**sona eren her oturumu, her düğümde, o düğümde bağlantısı olsun olmasın** verir: çağrı
oturumları el sıkışması süren bağlantılar için de kaydeder ve yarışı kapatan bu kayıttır. Süresi dolan oturumların açık bağlantıları aynı yoldan `SessionEndReason.Expired` ile kapanır.

El sıkışma yarışı: doğrulayıcı oturumu henüz döndürmemişken yoklama çalışırsa bağlantının ilkesi yoktur ve tarama onu
göremez; yoklama aynı iptali bir daha bildirmez. Bu yüzden kapatıcı sona eren oturumları 2 dk hatırlar (önce kaydeder, sonra
tarar) ve el sıkışma ilkeyi bağladıktan sonra bu kayda bakar (önce bağlar, sonra bakar); iki tarafta tam bellek bariyeri
vardır, böylece her sıralamada biri diğerini görür (`SessionCloserTests`). Sözleşme: iptal çağrısından sonra 1 sn içinde hiçbir
düğümde o oturumun canlı bağlantısı kalmaz. Oturum sonu mesh'ten geçmez: M2'de de tek yol SQL yoklamasıdır.

## Sırlar ve anahtar halkası (K6)

Tek mekanizma: tüm düğümlerin paylaştığı **ASP.NET Data Protection anahtar halkası**, SQL'de (`data_protection_keys`,
`SqlXmlRepository`), uygulama adı `Yanki`, depoda **DPAPI-NG** ile `Yanki:Identity:KeyRing:ProtectionDescriptor`'a şifreli.

- `ISecretProtector` bu halkada kendi amacıyla (`Yanki.Identity.SourceSecrets.v1`) çalışır; blob `dp1:` önekiyle
  `identity_sources.config`'te durur. Admin API sırları yazabilir, asla döndürmez (`IIdentitySourceConfigHandler.Redact`).
- m1-oidc düğümler arası durum korumasını (OIDC `state`/correlation) aynı halkadan, `IDataProtectionProvider` ile kendi
  amacıyla alır; hiçbir şeye sahip olmaz.
- Anahtar satırları **asla silinmez veya değiştirilmez**: emekli bir anahtar koruduğunu çözmek için hâlâ gereklidir. Tek
  istisna aşağıdaki şifresiz anahtarlardır; onları ürün değil, operatör bilerek siler.

Tanımlayıcıya göre davranış (`KeyRingMode`, açılışta bir kez loglanır):

| Durum | Anahtar halkası | `ISecretProtector` | `yanki doctor keyring` |
|---|---|---|---|
| Tanımlayıcı ayarlı (Windows) | SQL, DPAPI-NG ile şifreli | çalışır | gidiş-dönüş başarılıysa Ok |
| Ayarlı değil, Development | SQL, **şifresiz**; açılışta uyarı loglanır | çalışır | Warning |
| Ayarlı değil, başka ortam | çerçevenin varsayılanı (düğüme yerel), bugünkü gibi | ayarı adlandıran `InvalidOperationException` | Error |
| Ayarlı, Windows dışı | aynı | aynı | Error |

Düğüm her durumda açılır; kimlik yapılandırması olmayan düğüm bugünkü gibi davranır.

**Şifresiz anahtar korumalı halkada.** Development tasarım gereği şifresiz anahtar yazar. Aynı veritabanı sonra bir
tanımlayıcıyla çalışırsa anahtar yöneticisi o anahtarı süresi dolana kadar varsayılan olarak kullanmaya devam ederdi ve onunla
korunan her sır SQL'i okuyabilen herkese açık olurdu. Korumalı kipte, XML'inde `encryptedSecret` olmayan bir `key` satırı
varken `ISecretProtector` çalışmayı **reddeder** (satırı ve nasıl kaldırılacağını söyleyen yapılandırma hatası) ve
`yanki doctor keyring` Error verir; düğüm yine açılır. Çare: `DELETE FROM data_protection_keys WHERE xml NOT LIKE
'%encryptedSecret%'`, tüm düğümleri yeniden başlatmak (halka bellekte önbelleklidir), o anahtarla saklanmış sırları yeniden
girmek. **İptal (revoke) değil ret** seçildi: iptal, bir yapılandırma anahtarından ötürü paylaşılan küme durumunu sessizce
değiştirir ve o anahtarın koruduğunu kimse karar vermeden okunamaz kılardı; ret operatöre kararı ve görünür bir hatayı
bırakır. Ret yalnız `ISecretProtector`'ı kapsar; aynı halkayı kullanan kısa ömürlü OIDC durum koruması için uyarı doctor
satırıdır.

Grup tanımlayıcısının (`SID=<grup SID'i>`) çalışması için etki alanında gerekenler:
1. **KDS kök anahtarı** (`Add-KdsRootKey`; gMSA için zaten gerekir) ve Windows Server 2012 veya sonrası DC'ler.
2. Grup, **servisin çalıştığı kimliği** içermelidir: üretimde gMSA (`docs/operations.md` §2), laboratuvarda LocalSystem/
   NetworkService ile çalışan düğümlerin bilgisayar hesapları. Üyelik değişikliği hesabın yeni bileti alınca (yeniden
   başlatma veya `klist purge`) etkili olur.
3. Düğüm, bir anahtarı ilk kullanışında bir DC'ye ulaşabilmelidir (sonra önbellekte). `yanki doctor keyring` bunu gerçek
   bir koru/çöz gidiş-dönüşüyle sınar.

`LOCAL=machine` / `LOCAL=user` tanımlayıcıları tek düğümlük laboratuvar ve testler içindir.

## Giriş devri (K3)

`ISignInHandoffStore` (`sign_in_handoffs`): OIDC geri çağrısı sistem tarayıcısında biter, yerel istemci kodu herhangi bir
düğümde oturuma çevirir. Kod 32 rastgele bayttır, yalnız özeti saklanır; ömrü saniyelerdir (en çok 5 dk); başlatan istemciye
`client_binding` ile bağlıdır (PKCE S256 challenge); ilk kullanım denemesi sonucu ne olursa olsun kodu tüketir.

## Kararlar (2026-11-26)

K1 tek forest + betik istemciyle kapanış, adlandırılmış istisnalarla · K2 OIDC M1'de sahte sağlayıcıyla, ADFS doğrulaması
istisna · K3 sunucu tarafı RP, yerel istemci tek kullanımlık kodla devralır · K4 SQL iptal yoklaması 250–500 ms · K5 varsayılan
yalnız Kerberos, NTLM yapılandırmayla · K6 sırlar DPAPI-NG korumalı anahtar halkasıyla `identity_sources.config`'te · K7 çerezli
WS yolu M1'de, Origin `Hello`'da ve aramadan önce · K8 giriş adı küçük harfli UPN (en çok 128), çakışma ve aşım raporlanır · K9
`org_admin` kaynak başına AD grubundan + acil durum CLI'ı (`users.is_org_admin_granted`). Ayrıntı: `docs/m1-plan.md` §2.

## Açık noktalar

- **Plandan sapma, audit aynı işlemde değil** — oturum iptali ve elle sync'te audit satırı değişiklikten sonra yazılır
  (`docs/admin-api.md` "Plandan sapma"); kuralı tutmak `ISessionRevoker`/`IDirectorySyncTrigger` sözleşmesinin audit kaydını
  alması demektir (Core sözleşme değişikliği, lider kararı).
- **Örtük UPN ile açık UPN iki ayrı LDAP sayacı** — bilinen sınır, sayılarla `docs/identity-signin.md` "Açık noktalar"da.
- **Hız sınırı redlerinin audit'i** — pencere başına 1., 10., 100., … ret yazılır, sayaç düğüm yereldir: belgelenmiş sapma
  (`docs/identity-signin.md`), kabul edilmiş istisna olarak `docs/m1-plan.md`'de.
- **Grup tanımlayıcısının gerçek etki alanında doğrulanması** — laboratuvar listesinde (L20).

## Loglama

Token, parola, bind kimlik bilgisi, Kerberos bileti, OIDC token'ı, `code`/`state`, giriş devri kodu ve korunan sır blob'u
hiçbir loga, istisna iletisine veya çerçeveye girmez. Kişisel veri (UPN, ad, e-posta, istemci adresi) yerine kullanıcı ve
oturum kimliği (GUID) loglanır.

## Uçlar

Host'un ve kimlik modülünün eşlediği HTTP uçları; sohbet uçları (M2) `docs/chat-api.md`'dedir. Host uçları her düğümde,
diğerleri yalnız `api` düğümünde eşlenir. "Oturum": `RequireSession()` (politika `YankiSession`); "Authz": ayrıca
`RequireAuthz(<eylem>)` ile `IAuthz` (org_admin). Hız sınırı sütunu ucun kendi sınırıdır. Belge: `api/openapi/yanki.v1.json`
(`/openapi/v1.json` yalnız Development'ta).

| Yöntem | Yol | Kim çağırır | Oturum | Yetki / sınır |
|---|---|---|---|---|
| GET | `/healthz` | yük dengeleyici, izleme | hayır | — |
| GET | `/readyz` | yük dengeleyici, izleme | hayır | — |
| GET | `/api/v1/ping` | herkes (bağlantı denemesi) | hayır | — |
| GET | `/openapi/v1.json` | geliştirici (yalnız Development) | hayır | — |
| GET (WS) | `/ws` | istemciler; kimlik `Hello` çerçevesinde (Bearer veya çerez + Origin) | `Hello`'da | — |
| POST | `/api/v1/auth/negotiate` | etki alanındaki tarayıcı/istemci (Kerberos; NTLM yalnız `AllowNtlm`) | hayır (giriş) | adres başına başarısızlık + eşzamanlı el sıkışma |
| POST | `/api/v1/auth/ldap` | form ile giriş (UPN + parola) | hayır (giriş) | adres başına, ad başına (küme), ad başına tek deneme |
| GET | `/api/v1/auth/oidc/sources` | giriş sayfası | hayır | `yanki.oidc` (adres başına) |
| GET | `/api/v1/auth/oidc/{sourceId}/start` | tarayıcı veya yerel istemcinin sistem tarayıcısı | hayır (giriş) | `yanki.oidc` |
| GET | `/api/v1/auth/oidc/callback` | kimlik sağlayıcının yönlendirmesi | hayır (giriş) | `yanki.oidc` |
| POST | `/api/v1/auth/oidc/redeem` | yerel istemci (devir kodu + PKCE) | hayır (giriş) | `yanki.oidc` |
| POST | `/api/v1/auth/signout` | oturumlu istemci | evet | — (çerezle gelirse Origin) |
| GET | `/api/v1/auth/session` | oturumlu istemci | evet | — |
| GET | `/api/v1/admin/identity-sources` | org_admin | evet | Authz `IdentitySourcesRead` |
| GET | `/api/v1/admin/identity-sources/{id}` | org_admin | evet | Authz `IdentitySourcesRead` |
| POST | `/api/v1/admin/identity-sources` | org_admin | evet | Authz `IdentitySourcesWrite` |
| PUT | `/api/v1/admin/identity-sources/{id}` | org_admin | evet | Authz `IdentitySourcesWrite` |
| DELETE | `/api/v1/admin/identity-sources/{id}` | org_admin | evet | Authz `IdentitySourcesWrite` |
| POST | `/api/v1/admin/identity-sources/{id}/sync` | org_admin | evet | Authz `DirectorySyncTrigger` |
| GET | `/api/v1/admin/users/{userId}/sessions` | org_admin | evet | Authz `SessionsRead` |
| DELETE | `/api/v1/admin/users/{userId}/sessions` | org_admin | evet | Authz `SessionsRevoke` |
| DELETE | `/api/v1/admin/sessions/{sessionId}` | org_admin | evet | Authz `SessionsRevoke` |

Komut satırı (`yanki.exe`, düğümün kendisinde; yalnız yükseltilmiş yerel yönetici, HTTP'den geçmez):

| Komut | Ne zaman | Ne yapar |
|---|---|---|
| `yanki identity-source add --file <yol\|-> --data-dir <dizin>` | ilk kurulum: henüz org_admin yokken | `POST /api/v1/admin/identity-sources` gövdesiyle aynı belgeyi aynı kod yolundan (`IdentitySourceAdmin.CreateAsync`) yazar: aynı doğrulama, aynı sır koruması, aynı audit eylemi (`identity_source.create`, `via = "cli"` ve işletmecinin SID'i). `config` ve sır hiçbir çıktıya, loga veya audit'e girmez; audit belgeden yalnız `kind`/`name`/`homeDomain`/`enabled` taşır. Yalnız `add` vardır; sonraki değişiklikler admin API'siyledir |
| `yanki admin grant\|revoke <upn> --data-dir <dizin>` | acil durum (K9) | `users.is_org_admin_granted` bayrağını yazar; audit `user.org_admin.grant/ungrant`, `via = "cli"` |

Oturum istemeyen uçların hepsi bilerek öyledir: sağlık ve ping uçları kimliksiz yoklama içindir, `/ws` kimliği `Hello`'da
doğrular, giriş uçları oturumu verir. Durum değiştiren ama oturumsuz tek uçlar giriş uçlarıdır; hepsi kendi hız sınırını
taşır ve her denemeyi audit'e yazar.

## Yapılandırma anahtarları

Varsayılanlar options sınıflarındadır (`appsettings.json`'da değil). "Okuyan" anahtarı bağlayan veya okuyan pakettir.

| Anahtar | Varsayılan | Okuyan |
|---|---|---|
| `Yanki:Identity:KeyRing:ProtectionDescriptor` | yok (Development: şifresiz halka; diğer ortamlar: sır koruması yok) | m1-foundation (`Secrets/`) |
| `Yanki:Identity:Sessions:SlidingLifetimeDays` | 30 (1–365) | m1-sessions |
| `Yanki:Identity:Sessions:AbsoluteLifetimeDays` | 90 (1–365, kayandan kısa değil) | m1-sessions |
| `Yanki:Identity:Sessions:EndPollIntervalMs` | 250 (50–500) | m1-sessions |
| `Yanki:Identity:Sessions:EndPollOverlapMs` | 2000 (≥ 2 × yoklama aralığı) | m1-sessions |
| `Yanki:Identity:Sessions:CacheTrustWindowMs` | 1000 (≥ 2 × yoklama aralığı) | m1-sessions |
| `Yanki:Identity:Sessions:CacheEntryLifetimeSeconds` | 60 | m1-sessions |
| `Yanki:Identity:Sessions:MaxCachedSessions` | 200000 | m1-sessions |
| `Yanki:Identity:Sessions:LastSeenWriteIntervalMinutes` | 5 | m1-sessions |
| `Yanki:Identity:Sessions:ActivityFlushIntervalMs` | 1000 | m1-sessions |
| `Yanki:Identity:Sessions:LookupTimeoutMs` | 2000 | m1-sessions |
| `Yanki:Identity:Sessions:SweepIntervalMinutes` | 60 | m1-sessions |
| `Yanki:Identity:Sessions:EndedSessionRetentionDays` | 7 (1–365) | m1-sessions |
| `Yanki:Identity:Sessions:CookieSameSite` | `Lax` | m1-sessions |
| `Yanki:Identity:Directory:SyncEnabled` | true | m1-directory |
| `Yanki:Identity:Directory:DefaultSyncInterval` | 00:15:00 | m1-directory |
| `Yanki:Identity:Directory:StartDelay` | 00:00:30 | m1-directory |
| `Yanki:Identity:Directory:WorkerPollInterval` | 00:00:10 | m1-directory |
| `Yanki:Identity:Directory:SchedulerInterval` | 00:01:00 | m1-directory |
| `Yanki:Identity:Directory:PageSize` | 500 (1–1000) | m1-directory |
| `Yanki:Identity:Directory:OperationTimeout` | 00:00:30 | m1-directory |
| `Yanki:Identity:Directory:SignInTimeout` | 00:00:10 | m1-directory |
| `Yanki:Identity:Directory:SyncTimeout` | 00:30:00 | m1-directory |
| `Yanki:Identity:Directory:StaleJobTimeout` | 01:00:00 | m1-directory |
| `Yanki:Identity:Directory:WriteLockTimeout` | 00:00:30 | m1-directory |
| `Yanki:Identity:Directory:MaxVanishedPercent` | 25 | m1-directory |
| `Yanki:Identity:Directory:VanishGuardMinimumUsers` | 20 | m1-directory |
| `Yanki:Identity:Directory:ReportErrorLimit` | 200 | m1-directory |
| `Yanki:Identity:Negotiate:Enabled` | true | m1-signin-windows |
| `Yanki:Identity:Negotiate:AllowNtlm` | false (K5) | m1-signin-windows |
| `Yanki:Identity:Negotiate:MaxFailuresPerClientAddress` | 10 | m1-signin-windows |
| `Yanki:Identity:Negotiate:MaxConcurrentHandshakesPerClientAddress` | 4 (1–100) | m1-signin-windows |
| `Yanki:Identity:Negotiate:ClientAddressWindow` | 00:05:00 | m1-signin-windows |
| `Yanki:Identity:Ldap:Enabled` | true | m1-signin-windows |
| `Yanki:Identity:Ldap:MaxFailuresPerUser` | 3 (1–10) | m1-signin-windows |
| `Yanki:Identity:Ldap:FailureWindow` | 00:15:00 | m1-signin-windows |
| `Yanki:Identity:Ldap:MaxAttemptsPerClientAddress` | 20 | m1-signin-windows |
| `Yanki:Identity:Ldap:ClientAddressWindow` | 00:05:00 | m1-signin-windows |
| `Yanki:Identity:Oidc:StateLifetime` | 00:10:00 (1–30 dk) | m1-oidc |
| `Yanki:Identity:Oidc:HandoffLifetime` | 00:01:00 (≤ 5 dk) | m1-oidc |
| `Yanki:Identity:Oidc:ClockSkew` | 00:01:00 (0–5 dk) | m1-oidc |
| `Yanki:Identity:Oidc:MetadataRefreshInterval` | 01:00:00 | m1-oidc |
| `Yanki:Identity:Oidc:MinimumForcedRefreshInterval` | 00:01:00 | m1-oidc |
| `Yanki:Identity:Oidc:BackchannelTimeout` | 00:00:10 | m1-oidc |
| `Yanki:Identity:Oidc:HandoffPurgeInterval` | 00:05:00 | m1-oidc |
| `Yanki:Identity:Oidc:NativeRedirectUris` | boş (yerel giriş kapalı) | m1-oidc |
| `Yanki:Identity:Oidc:RateLimitPermits` | 30 (1–10000) | m1-oidc |
| `Yanki:Identity:Oidc:RateLimitWindow` | 00:01:00 | m1-oidc |
| `Yanki:Identity:Oidc:BrowserReturnPath` | `/` | m1-oidc |
| `Yanki:Identity:Admin:SessionListLimit` | 200 (1–1000) | m1-admin |
| `Yanki:Server:PublicUrl` (host) | yok | m1-sessions (çerez Origin listesi), m1-oidc (yönlendirme URI'si; yoksa OIDC kapalı) |
| `Yanki:Server:AllowInsecureHttp` (host) | false | m1-signin-windows (LDAP formu düz HTTP'yi yalnız bununla kabul eder) |
| `Yanki:Realtime:AllowDevTokens` (Realtime) | false | m1-sessions (`dev:` token'ları için geri dönüş doğrulayıcısı) |

Kaynağa özgü ayarlar (sunucular, temel DN, UPN sonekleri, admin grubu, bağlanma hesabı; OIDC `issuer`, `clientId`, istemci
sırrı, `userIdClaim`) yapılandırma değil `identity_sources.config`'tir ve admin API'siyle yazılır
(`docs/identity-directory.md`, `docs/identity-oidc.md`).

## Audit eylemleri

Modülün her `audit_logs` satırı kimlik taşır, ad taşımaz (`actor_name` her zaman `null`); istemci adresi yalnız `ip_address`
sütunundadır. Giriş satırlarının hepsi `sign_in.` ad alanındadır.

| Eylem | Yazan | Hedef |
|---|---|---|
| `sign_in.ldap.succeeded/failed/refused/error` | m1-signin-windows | `sign_in_name` / ad anahtarı (SHA-256) |
| `sign_in.negotiate.succeeded/failed/refused/error` | m1-signin-windows | `user` / kullanıcı kimliği |
| `sign_in.oidc` (sonuç `data.outcome`'ta) | m1-oidc | `identity_source` / kaynak kimliği |
| `sign_in.oidc_redeem` | m1-oidc | `identity_source` / kaynak kimliği |
| `directory.sync` (sync raporu) | m1-directory | `identity_source` / kaynak kimliği |
| `identity_source.create/update/delete/sync` | m1-admin (`create` ayrıca CLI: `data.via = "cli"`) | `identity_source` / kaynak kimliği |
| `session.revoke`, `user.sessions.revoke` | m1-admin | `session` / `user` |
| `user.org_admin.grant/ungrant` | m1-admin (CLI) | `user` / kullanıcı kimliği |

Olay kimliği aralıkları: anahtar halkası 2001–2099, oturumlar 2100–2199, OIDC 2301–2399, LDAP 2401–2409, Negotiate
2411–2499, yönetim 2501–2599, dizin 4101–4199.

## Laboratuvar doğrulama listesi

`m1-e2e` paketinin laboratuvarda yapacağı denetimler; beş paketin "laboratuvar gerekir" listelerinden birleştirildi. Yer
tutucular: `<düğüm>` (düğümün DNS adı, SPN'li), `<düğüm-ip>`, `<kullanıcı>@corp.example`, `<kaynak>` (AD kaynak kimliği),
`<grup>`. Gerçek ad, adres veya hesap betiklere ve sonuç kaydına yazılmaz. **Yapılamaz** işaretli satırlar tek forest'lı,
ADFS'siz laboratuvarda hiç yapılamaz; M1 kapanışında adlandırılmış istisna olarak kalır (K1, K2).

| # | Denetlenen | Komut / istek | Geçer sayılan | Paket | Gerekenler |
|---|---|---|---|---|---|
| L1 | Kerberos ile giriş | Düğüm dışındaki etki alanı üyesi makineden `Invoke-RestMethod -Method Post -UseDefaultCredentials -Headers @{'X-Yanki-Session-Delivery'='bearer'} https://<düğüm>/api/v1/auth/negotiate` | 200 ve `token`; `klist`'te `HTTP/<düğüm>` bileti; sunucu logunda olay 2411 yöntem `Kerberos`; audit `sign_in.negotiate.succeeded`, `data.method = "kerberos"` | m1-signin-windows | etki alanı kullanıcısı, ikinci (istemci) makine, servis hesabında SPN |
| L2 | NTLM politikası (K5) | L1'deki istek `https://<düğüm-ip>/...` adresine; sonra `Yanki:Identity:Negotiate:AllowNtlm=true` ile tekrar | önce 403 ve olay 2412; sonra 200, audit `data.method = "ntlm"` | m1-signin-windows | L1 ile aynı |
| L3 | HTTP/2'de Negotiate | Edge (intranet bölgesi) ile Http1AndHttp2 dinleyicide aynı uç | istek `http/1.1` ile tamamlanır (geliştirici araçları), 200 | m1-signin-windows | etki alanı üyesi tarayıcı |
| L4 | LDAP formu | `POST https://<düğüm>/api/v1/auth/ldap` `{"userName":"<kullanıcı>@corp.example","password":"..."}`: doğru parola, yanlış parola, devre dışı hesap, kilitli hesap; sonra aynı adla 3 yanlış deneme | doğru 200; diğer üçü aynı `401 sign_in_failed` gövdesi, audit `data.outcome` sırasıyla `invalid_credentials`, `account_disabled`, `account_locked` (bind'da AD alt kodları geliyor); 4. denemede 429; `Get-ADUser <kullanıcı> -Properties badPwdCount` kilitleme eşiğinin altında | m1-signin-windows, m1-directory | etki alanı kullanıcıları (biri devre dışı, biri kilitli), DC'de LDAPS veya 389 imzalı/şifreli bind |
| L5 | LDAP bağlantısının korunması | L4 ve bir sync sırasında DC ile düğüm arasında ağ yakalaması (Wireshark/pktmon); `transport` `ldaps` ve `sealed` ile ayrı ayrı | 636'da yalnız TLS; 389'da yalnız imzalı/şifreli SASL, düz LDAP iletisi ve okunur parola yok; ilk bayt 0x16 (LDAPS) | m1-directory | DC'de LDAPS sertifikası, yakalama yetkisi |
| L6 | Güvenilmeyen CA ve referral | Kaynağı güvenilmeyen CA'lı bir sertifika sunan DC'ye yönelt; ayrıca `baseDn`'i bir referral döndüren bölüme (ör. başka bir bölümün DN'i) ayarla ve sync tetikle | CA: sync `failed`, olay 4103 `Unavailable`; referral: rapor `failed`, hiçbir kullanıcı `Disabled` olmaz (referral izlenmez, boş dizin sayılmaz) | m1-directory | DC'de ikinci sertifika veya güvenilmeyen CA; referral döndüren bir DN |
| L7 | Tam sync | `POST /api/v1/admin/identity-sources/<kaynak>/sync` (org_admin Bearer), işin bitmesini bekle, sonra bir daha | 202 `jobId`; `directory.sync` satırında sayılar ve süre, hata yok; ikinci koşuda `updated = 0`; laboratuvar raporu sayıları ad içermeden kaydeder | m1-directory, m1-admin | etki alanı, kaynak yapılandırması |
| L8 | Devre dışı kullanıcının bağlantısı | Kullanıcı WS ile bağlıyken `Disable-ADAccount <kullanıcı>`, sonra L7'deki sync | sync'ten sonra kullanıcı `Disabled`; WS `Error{UNAUTHENTICATED}` (rid'siz) + 1008 ile, sync'in iptalinden en çok 1 sn sonra kapanır | m1-directory, m1-sessions | etki alanı kullanıcısı, istemci (`signin-probe`) |
| L9 | İç içe grupla org_admin (K9) | Kullanıcıyı `<grup>`'un üyesi olan bir grubun üyesi yap, sync; sonra üyeliği kaldır, sync | ilk sync'ten sonra `is_org_admin = 1` ve admin uçları 200; ikinciden sonra 0 ve 403 (yeni istekte, `Authz` SQL'e bakar) | m1-directory, m1-admin | iç içe iki grup; `globalCatalog: true` ise admin grubu evrensel olmalı (GC'de `memberOf` yalnız evrensel grupları taşır) |
| L10 | `yanki doctor` | Düğümde `yanki doctor` | `ad` satırı her etkin kaynak için Ok ve son sync; `keyring` satırı Ok | m1-directory, m1-foundation | L7, L20 |
| L11 | Admin iptali iki düğümde | İki ayrı makinedeki iki düğüm (aynı SQL); B'ye WS ile bağlan, A'da `DELETE /api/v1/admin/sessions/<oturum>`; `Test-YankiSignIn.ps1` iki düğüm kipi | B'de `Error{UNAUTHENTICATED}` + 1008 1 sn'nin altında (ms değeri kaydedilir); bir `session.revoke` audit satırı | m1-sessions, m1-admin | ikinci düğüm, org_admin kullanıcı |
| L12 | Yoklama maliyeti | 3+ düğüm gerçek LB arkasında, yük altında; `sys.dm_exec_query_stats`'ta oturum sonu yoklama ifadesi | düğüm başına saniyede 2–4 çalıştırma; planda `IX_sessions_revoked_at` ve `IX_sessions_expires_at` üzerinde Index Seek; ortalama süre oturum sayısıyla artmaz | m1-sessions | 3 düğüm, LB |
| L13 | SQL uyumluluk düzeyi | Laboratuvar SQL'inde `SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME();` ve bir oturumla 5 dk'dan uzun kullanım | ≥ 130 (`OPENJSON`); `sessions.last_seen_at` ilerler | m1-sessions | laboratuvar SQL'i |
| L14 | Eşzamanlı el sıkışma sınırı | Bir terminal sunucusu veya NAT arkasından aynı anda birçok kullanıcının L1 girişi (yoğun sabah) | kimse 429 `address_concurrency_limited` almaz; alıyorsa `MaxConcurrentHandshakesPerClientAddress` yükseltilir | m1-signin-windows | tek adresi paylaşan birden çok etki alanı kullanıcısı |
| L15 | gMSA ve takma ad SPN | Düğüm gMSA ile, `HTTP/<takma-ad>` SPN'i servis hesabında; L1 takma adla | 200, `klist`'te `HTTP/<takma-ad>` | m1-signin-windows | gMSA, KDS kök anahtarı, takma ad DNS kaydı |
| L16 | Trust'lı ikinci forest'tan bilet | İkinci forest'taki kullanıcıyla L1 | 200, kullanıcı kendi forest'ının kaynağına eşlenir | m1-signin-windows, m1-directory | **Yapılamaz** (ikinci forest gerekir) |
| L17 | Trust'sız forest'ın bağlanma hesabı (K6) | Trust'sız forest kaynağını `bindUser`/`bindPassword` ile admin API'den oluştur, sync | sync başarılı; SQL'de yalnız `dp1:` blob | m1-directory | **Yapılamaz** (trust'sız ikinci forest gerekir) |
| L18 | `yanki admin grant` yetkisi | Yükseltilmemiş istemde `yanki admin grant <kullanıcı>@corp.example`, sonra yükseltilmiş istemde | önce hata, hiçbir şey değişmez; sonra başarı ve bir `user.org_admin.grant` satırı (`operatorSid` SID, ad değil) | m1-admin | Windows Server, yerel yönetici |
| L19 | Admin API, gerçek parçalarla | Org_admin olmayan kullanıcıyla `GET /api/v1/admin/identity-sources`; org_admin ile `bindUser`/`bindPassword`'lü AD kaynağı oluştur, `GET` ile oku | 403; 201, SQL'de `dp1:` blob, hiçbir yanıtta sır yok, `bindPasswordSet: true` | m1-admin, m1-directory | L20 |
| L20 | Grup koruma tanımlayıcısı (K6) | Tüm düğümlerde `Yanki:Identity:KeyRing:ProtectionDescriptor=SID=<düğüm-grubu-SID>`; `yanki doctor keyring`; A'da sır yaz, B'de sync | Ok; B blob'u çözer | m1-foundation | düğüm hesaplarının grubu, KDS kök anahtarı, 2012+ DC |
| L21 | ADFS metadata | ADFS'li OIDC kaynağıyla `GET /api/v1/auth/oidc/<kaynak>/start` | metadata `issuer` birebir eşleşir; `token_endpoint_auth_methods_supported` ve `jwks_uri` çalışır; 302 ADFS'e | m1-oidc | **Yapılamaz** (ADFS yok, K2) |
| L22 | `objectGUID` talebinin biçimi | ADFS talep kuralıyla giriş | talep GUID metni; giriş başarılı, audit `sign_in.oidc` `success` (base64 ise `refused:UnknownUser`) | m1-oidc, m1-directory | **Yapılamaz** (ADFS) |
| L23 | Tarayıcıyla tam OIDC girişi | Tarayıcıda start → ADFS → callback | `__Host-yanki_oidc_*` çerezi dönüşte gelir; 303 ve `__Host-yanki_session` | m1-oidc, m1-sessions | **Yapılamaz** (ADFS) |
| L24 | ADFS imza sertifikası dönüşümü | `Update-AdfsCertificate` sonrası giriş | kesintisiz giriş (zorunlu metadata yenilemesi) | m1-oidc | **Yapılamaz** (ADFS) |
| L25 | Yerel istemci dönüşü | Sistem tarayıcısından `yanki://auth/oidc` dönüşü, `redeem` | 200 `SignInResponse` | m1-oidc | **Yapılamaz** (ADFS; M4/M6 istemcisi) |
| L26 | İkinci ADFS | Trust'sız forest'ın ADFS'i ikinci OIDC kaynağı | iki kaynakla ayrı ayrı giriş | m1-oidc | **Yapılamaz** (ikinci forest ve ADFS) |
