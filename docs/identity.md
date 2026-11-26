# Yankı kimlik modülü (M1) — genel bakış

Bu belge `Yanki.Identity` modülünün iskeletini, Core'daki sözleşmelerini ve paralel M1 paketlerinin nereye yazdığını
anlatır. İş paketleri ve kararlar: `docs/m1-plan.md`. Tel protokolü (çerez, oturumun sona ermesi): `docs/protocol.md`.
Şema: `docs/data-model.md` ("Kimlik"). Her alanın ayrıntısı kendi belgesindedir: `identity-sessions.md`,
`identity-directory.md`, `identity-signin.md`, `identity-oidc.md`, `admin-api.md`.

## Durum

`m1-foundation` ile modül host'a bağlıdır ama her alan boştur: hiçbir şema varsayılan değildir, hiçbir hız sınırı
politikası yoktur ve gerçek zamanlı el sıkışma M0'daki gibi fail-closed (veya geliştirmede `dev:` jetonlu) doğrulayıcıyla
çalışır. Bir düğüm açılır ve her `Hello` `Error{UNAUTHENTICATED}` + 1008 alır (`IdentityModuleHostTests`).

## Kayıt noktaları

Her alan tek bir kayıt sınıfına ve kendi klasörüne sahiptir; başka paketin dosyasına, göçe, `Directory.Packages.props`'a,
`Modules.cs`'e, Core sözleşmelerine veya host boru hattına dokunmaz. `AddYankiIdentity` kayıt sınıflarını aşağıdaki sırayla
çağırır, `MapYankiIdentity` her alana kendi rota grubunu verir.

| Alan | Klasör (`server/src/Yanki.Identity/`) | Paket | Kayıt sınıfı | Rota grubu | Yapılandırma |
|---|---|---|---|---|---|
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

## Core sözleşmeleri

| Sözleşme | Amaç | Uygular | Çağırır |
|---|---|---|---|
| `Sessions.ISessionAuthenticator` | `SessionCredential` (token, Bearer/Cookie, Origin) → `SessionPrincipal`; null = reddet, istisna = geçici hata | m1-sessions (yokken Realtime'ın fail-closed/dev'i) | Realtime `Hello`, HTTP oturum şeması |
| `Sessions.ISessionIssuer` | Kanıtlanmış kimliğe yeni oturum ve token | m1-sessions | Negotiate, LDAP, OIDC girişleri |
| `Sessions.ISessionRevoker` | Tek oturumu veya kullanıcının tüm oturumlarını iptal (SQL'e yazar) | m1-sessions | Çıkış ucu, admin API, dizin sync'i |
| `Sessions.ISessionConnectionCloser` | Sona eren oturumların bu düğümdeki WS bağlantılarını `Error{UNAUTHENTICATED}` + 1008 ile kapatır | Realtime (`RealtimeSessionConnectionCloser`) | m1-sessions iptal yoklaması ve süre denetimi |
| `Identity.IDirectoryUserResolver` | SID veya `external_id` → `DirectoryUser` (gerekirse dizinden tazeler) | m1-directory | Negotiate, OIDC girişleri |
| `Identity.IDirectoryCredentialVerifier` | `user@sonek` + parola → kaynağa yönlendirilmiş LDAP bind sonucu | m1-directory | LDAP girişi |
| `Identity.IDirectorySyncTrigger` | Kaynak için tekilleştirilmiş elle sync işi | m1-directory | Admin API |
| `Identity.IIdentitySourceConfigHandler` | Kaynak türü başına `config` JSON şeması: doğrula + sırları koru, okurken sırları çıkar | m1-directory (AD), m1-oidc (OIDC) | Admin API |
| `Identity.ISecretProtector` | DPAPI-NG ile sır koruma (K6) | atanmadı (bkz. "Açık noktalar") | Admin API, dizin, OIDC |
| `Identity.IAuthz` | Tek yetki karar noktası, varsayılan ret | m1-admin | Admin API ve sonraki her rol isteyen uç |

`Yanki.Identity` kökünde iki HTTP düzeyi dikiş daha vardır:

| Sözleşme | Amaç | Uygular | Çağırır |
|---|---|---|---|
| `ISignInCompleter` | Başarılı her girişi aynı bitirir: oturumu verir, token'ı tarayıcıya çerezle, Bearer istemciye gövdede döner | m1-sessions | Negotiate, LDAP, OIDC uçları |
| `HttpContext.GetSessionPrincipal()`/`SetSessionPrincipal()` | Oturum şeması isteğin `SessionPrincipal`'ını iliştirir, uçlar talep adlarına bağlı kalmadan okur | m1-sessions (yazar) | Admin API ve sonraki uçlar (okur) |

Gerçek `ISessionAuthenticator` düz `AddSingleton` ile kaydedilir; `Modules.AddModules` Identity'yi Realtime'dan sonra
çağırdığı için son kayıt kazanır ve Realtime'ın `TryAdd` ile koyduğu fail-closed/dev doğrulayıcı devre dışı kalır.

## HTTP boru hattı

`YankiHostFactory.ConfigureApplication` sırası: forwarded headers → exception handler → status code pages → HSTS → istek
logu → **`UseAuthentication` → `UseAuthorization` → `UseRateLimiter`** → host uçları; ardından `Modules.MapModules`
(`UseWebSockets`, `/ws`, kimlik uçları). Kimlik katmanları forwarded headers'tan sonra (şema ve istemci adresi kesin) ve istek
logunun içindedir (401/429 loglanır). Bu ara katmanların servisleri (`AddAuthentication`, `AddAuthorization`,
`AddRateLimiter`, ret kodu 429) `AddYankiIdentity`'de koşulsuz kaydedilir; politikalar alanların kendi kayıt sınıflarından
`Configure<RateLimiterOptions>` ile eklenir. Varsayılan kimlik doğrulama şemasını yalnız oturumlar alanı, kendi işleyicisiyle
birlikte belirler; Negotiate şeması hiçbir zaman varsayılan değildir (meydan okuma yalnız giriş ucunda).

## Kimlik bilgisi

- Bearer: `Hello.token` veya `Authorization: Bearer`. Masaüstü (Tauri), mobil ve betik istemcileri.
- Çerez: `__Host-yanki_session` (`SessionCookie.Name`), `HttpOnly`, `Secure`, `SameSite`, `Path=/`; değeri Bearer
  token'ın aynısıdır. WS'te yalnız `Hello.token` boşsa kullanılır.
- `Origin` her iki türle doğrulayıcıya gelir. Çerez yalnız izinli bir `Origin`'le kabul edilir (`Yanki:Server:PublicUrl`
  ve yapılandırılmış liste); ret `Hello`'da olur, upgrade'de değil (`docs/protocol.md` "Uç nokta").
- Token 32 rastgele bayttır, veritabanında yalnız SHA-256 özeti durur; `SessionCredential` ve `IssuedSession` token'ı
  `ToString()`'te asla yazmaz.

## Oturumun sona ermesi (K4)

`ISessionRevoker` `sessions.revoked_at`'i yazar. Her düğüm (çağıran dahil) iptalleri 250–500 ms aralıkla
`IX_sessions_revoked_at` üzerinden yoklar, yerel önbelleğinden düşürür ve `ISessionConnectionCloser.CloseSessions` ile tek
çağrıda kapatır. Süresi dolan oturumların açık bağlantıları aynı yoldan `SessionEndReason.Expired` ile kapanır. Sözleşme:
iptal çağrısından sonra 1 sn içinde hiçbir düğümde açık bağlantı kalmaz. M2'de mesh yalnız hızlandırıcıdır.

## Sırlar (K6)

Trust'sız forest bağlanma parolası ve OIDC istemci sırrı `identity_sources.config` içinde yalnız `ISecretProtector`'ın
ürettiği blob olarak durur. Üretim uygulaması DPAPI-NG'dir, koruyucu düğüm bilgisayar hesaplarının güvenlik grubudur
(`docs/operations.md` §2); her düğüm çözer, başka hiçbir şey çözemez. Paylaşılan çerçevede
`Microsoft.AspNetCore.DataProtection.XmlEncryption.DpapiNGXmlEncryptor`/`DpapiNGXmlDecryptor` bunu P/Invoke'suz sağlar.
Admin API sırları yazabilir, asla döndürmez (`IIdentitySourceConfigHandler.Redact`).

## Kararlar (2026-11-26)

K1 tek forest + betik istemciyle kapanış, adlandırılmış istisnalarla · K2 OIDC M1'de sahte sağlayıcıyla, ADFS doğrulaması
istisna · K3 sunucu tarafı RP, yerel istemci tek kullanımlık kodla devralır · K4 SQL iptal yoklaması 250–500 ms · K5 varsayılan
yalnız Kerberos, NTLM yapılandırmayla · K6 sırlar DPAPI-NG ile `identity_sources.config`'te · K7 çerezli WS yolu M1'de · K8 giriş
adı küçük harfli UPN, çakışma raporlanır · K9 `org_admin` kaynak başına AD grubundan + acil durum CLI'ı
(`users.is_org_admin_granted`). Ayrıntı: `docs/m1-plan.md` §2.

## Açık noktalar (foundation'ın bilerek vermediği)

- **`ISecretProtector`'ın uygulayıcısı** planda atanmamış; öneri m1-directory (sırlı bind ilk ona gerekir). O zamana kadar
  admin ve OIDC testleri sahte bir koruyucu kullanır.
- **OIDC devir kodu deposu** (K3: tek kullanımlık, kısa ömürlü, istemciye bağlı; düğümler arası çalışmalı) için tablo yok.
  Tasarımı m1-oidc'nindir; gerekirse göçü lider seri olarak ekler (`docs/m1-plan.md` §7 risk 7).
- **ASP.NET Data Protection anahtar halkası** düğümler arası paylaşılmalı (OIDC `state`/correlation çerezi başka düğüme
  dönebilir). SMB/DFS paylaşımı mı SQL tablosu mu, karar verilmedi; ikisi de `ProtectKeysWithDpapiNG` ile korunur.
- **OpenAPI'nin build'de üretimi** (m1-admin) `Microsoft.Extensions.ApiDescription.Server` paketini ve
  `Yanki.Server.csproj` değişikliğini ister; ikisi de m1-admin'in dosyası değildir ve paket build sırasında uygulamayı
  başlatır. Paketsiz seçenek: host'u Development'ta açıp `/openapi/v1.json`'u `api/openapi/yanki.v1.json` ile karşılaştıran
  bir drift testi. Lider seçer.
- `RealtimeSessionConnectionCloser` bağlantıları tek geçişte tarar (iptal başına değil, yoklama başına). m1-sessions kayda
  oturum indeksi eklerse bu dosyayı da alır; çerçeve ve kapatma kodu değişmez.

## Loglama

Token, parola, bind kimlik bilgisi, Kerberos bileti, OIDC token'ı, `code`/`state` hiçbir loga, istisna iletisine veya
çerçeveye girmez. Kişisel veri (UPN, ad, e-posta) yerine kullanıcı ve oturum kimliği (GUID) loglanır.
