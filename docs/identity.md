# Yankı kimlik modülü (M1) — genel bakış

Bu belge `Yanki.Identity` modülünün iskeletini, Core'daki sözleşmelerini ve paralel M1 paketlerinin nereye yazdığını
anlatır. İş paketleri ve kararlar: `docs/m1-plan.md`. Tel protokolü (çerez, Origin, oturumun sona ermesi):
`docs/protocol.md`. Şema: `docs/data-model.md` ("Kimlik"). Her alanın ayrıntısı kendi belgesindedir: `identity-sessions.md`,
`identity-directory.md`, `identity-signin.md`, `identity-oidc.md`, `admin-api.md`.

## Durum

`m1-foundation` ile modül host'a bağlıdır. Foundation'ın kendi parçaları (anahtar halkası ve `ISecretProtector`, giriş devri
deposu) çalışır; diğer alanlar boştur: hiçbir uç oturum istemez, hiçbir hız sınırı politikası yoktur ve gerçek zamanlı el
sıkışma M0'daki gibi fail-closed (veya geliştirmede `dev:` jetonlu) doğrulayıcıyla çalışır. Bir düğüm açılır ve her `Hello`
`Error{UNAUTHENTICATED}` + 1008 alır (`IdentityModuleHostTests`).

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
| `Core.Identity.IAuthz` | Tek yetki karar noktası, varsayılan ret | m1-admin | Admin API ve sonraki her rol isteyen uç |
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
  - **HTTP (m1-sessions)**: oturum işleyicisi aynı listeyi durum değiştiren yöntemlere (GET, HEAD, OPTIONS dışındaki her şey)
    uygular. Tarayıcılar aynı kökenli GET/HEAD'de `Origin` göndermez; bu yöntemler `Origin` istemez ve hiçbir zaman durum
    değiştirmez.
- İzin listesi `Yanki:Server:PublicUrl`'in kökenidir; ayarlı değilse hiçbir çerez kabul edilmez.
- Token 32 rastgele bayttır, veritabanında yalnız SHA-256 özeti durur.

## Oturumun sona ermesi (K4)

`ISessionRevoker` `sessions.revoked_at`'i yazar. Her düğüm (çağıran dahil) iptalleri 250–500 ms aralıkla
`IX_sessions_revoked_at` üzerinden yoklar, önce yerel önbelleğinden düşürür, sonra `ISessionConnectionCloser.CloseSessions`
ile tek çağrıda kapatır. Çağıran, **sona eren her oturumu, her düğümde, o düğümde bağlantısı olsun olmasın** verir: çağrı
oturumları el sıkışması süren bağlantılar için de kaydeder ve yarışı kapatan bu kayıttır. Süresi dolan oturumların açık bağlantıları aynı yoldan `SessionEndReason.Expired` ile kapanır.

El sıkışma yarışı: doğrulayıcı oturumu henüz döndürmemişken yoklama çalışırsa bağlantının ilkesi yoktur ve tarama onu
göremez; yoklama aynı iptali bir daha bildirmez. Bu yüzden kapatıcı sona eren oturumları 2 dk hatırlar (önce kaydeder, sonra
tarar) ve el sıkışma ilkeyi bağladıktan sonra bu kayda bakar (önce bağlar, sonra bakar); iki tarafta tam bellek bariyeri
vardır, böylece her sıralamada biri diğerini görür (`SessionCloserTests`). Sözleşme: iptal çağrısından sonra 1 sn içinde hiçbir
düğümde o oturumun canlı bağlantısı kalmaz. M2'de mesh yalnız hızlandırıcıdır.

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

- **Süresi dolan giriş devirlerinin süpürülmesi** — m1-oidc: `ISignInHandoffStore.PurgeExpiredAsync`'i zamanlar.
- **Oturuma göre bağlantı araması** — m1-sessions: `RealtimeSessionConnectionCloser`'ın tam taramasını kayıttaki bir
  indeksle değiştirmek isterse o dosyayı alır; çerçeve, kapatma kodu ve el sıkışma kaydı değişmez.
- **`Yanki:Server:PublicUrl` artık kullanılıyor** — lider: `docs/configuration.md` onu hâlâ "ayrılmış, henüz kullanılmıyor"
  diye anlatıyor ve `Yanki:Identity:KeyRing:ProtectionDescriptor`'ı listelemiyor; o belge bu paketin değil.

## Loglama

Token, parola, bind kimlik bilgisi, Kerberos bileti, OIDC token'ı, `code`/`state`, giriş devri kodu ve korunan sır blob'u
hiçbir loga, istisna iletisine veya çerçeveye girmez. Kişisel veri (UPN, ad, e-posta, istemci adresi) yerine kullanıcı ve
oturum kimliği (GUID) loglanır.
