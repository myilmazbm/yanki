# Yankı kimlik modülü — OIDC girişi (m1-oidc)

> **Durum: gerçek bir ADFS'e karşı doğrulanmadı.** Laboratuvarda ADFS yok (karar K2). Kod, test projesindeki süreç içi
> sahte OpenID sağlayıcısına (`FakeOpenIdProvider`) karşı yazıldı ve sınandı; ADFS'in gerçek talepleri, uç nokta
> davranışları ve anahtar dönüşümü ilk gerçek kurulumda doğrulanmalıdır (aşağıda "Laboratuvarda doğrulanacaklar").

Genel bakış ve sözleşmeler: `docs/identity.md`. Kararlar: `docs/m1-plan.md` §2 (K3, K6), güvenlik noktaları §4 "OIDC".
Kod: `server/src/Yanki.Identity/SignIn/Oidc/`.

## Model (K3)

Yankı sunucusu **bağlı taraftır** (relying party): sağlayıcıda tek bir gizli istemci (confidential client) kaydı,
yetkilendirme kodu akışı + PKCE S256, `state` ve `nonce` sunucuda üretilir ve doğrulanır, token doğrulaması tek yerdedir.

- **Tarayıcı**: `start` → sağlayıcı → `callback` → oturum çerezi (`ISignInCompleter`) ve kendi `return_path`'ine 303.
- **Yerel istemci** (masaüstü/mobil, sistem tarayıcısıyla): `start`'a kendi `redirect_uri`'sini, PKCE S256
  `code_challenge`'ını ve isteğe bağlı kendi `state`'ini verir. `callback` tarayıcıya oturum vermez; istemcinin
  `redirect_uri`'sine tek kullanımlık, kısa ömürlü bir **devir kodu** ile döner. İstemci kodu ve kendi `code_verifier`'ını
  `redeem`'e gönderip oturumu alır. Kod `ISignInHandoffStore`'dadır (SQL), yani herhangi bir düğümde kullanılabilir;
  istemcinin challenge'ına bağlıdır ve ilk denemede (sonucu ne olursa olsun) tükenir.

```
istemci ──GET start──► Yankı ──302──► sağlayıcı /authorize ──302──► Yankı callback
                                                                    ├─ tarayıcı: çerez + 303 return_path
                                                                    └─ yerel:   302 redirect_uri?code=<devir>&state=<istemcinin>
yerel istemci ──POST redeem {code, codeVerifier}──► Yankı ──► oturum (gövdede)
```

## Uçlar (`/api/v1/auth/oidc`)

| Uç | Ne yapar |
|---|---|
| `GET sources` | Etkin OIDC kaynaklarının `id` ve `name`'i (giriş sayfası için). |
| `GET {sourceId}/start` | Akışı başlatır. Tarayıcı: isteğe bağlı `return_path` (yalnız yerel yol: `/` ile başlar, `//` veya `/\` değil). Yerel istemci: `redirect_uri` (yapılandırmadakiyle **birebir**), `code_challenge` (43 karakter), `code_challenge_method=S256`, isteğe bağlı `state` (≤256 görünür ASCII). Geçersiz istek 400, çerez yazılmaz. |
| `GET callback` | Sağlayıcıya kayıtlı yönlendirme URI'si. `state`'i okunabilen yerel istemci her retti `error=access_denied` ile uygulamasına döner (OIDC kapalıyken ve `state` geçersizken sunucu istemciyi ayırt edemez, aşağıya bkz.). Tarayıcı, düğüm web uygulamasını `PublicUrl` ile sunuyorsa uygulamanın giriş sayfasına sabit bir hata koduyla 303 alır (aşağıda "Tarayıcıda hata kodları"); sunmuyorsa tek tip hata yanıtı (400, geçici hatada ve OIDC kapalıyken 503). |
| `POST redeem` | `{ "code": "...", "codeVerifier": "..." }` → oturum. Her ret 400 ve aynı ileti. |

Uçlar şimdilik OpenAPI belgesinden hariçtir (`ExcludeFromDescription`); bkz. "Açık noktalar".

Bütün yanıtlarda `Cache-Control: no-store` ve `Referrer-Policy: no-referrer` vardır. Yönlendirmeler, çerçevenin hedef
URL'yi Information seviyesinde loglayan `RedirectResult`'ı yerine log yazmayan kendi sonucuyla yapılır (URL'ler
korunan `state`, `nonce` ve devir kodunu taşır).

## Yapılandırma

### Kaynak (`identity_sources`, `kind = Oidc`, `config` JSON)

`OidcSourceConfigHandler` (`IIdentitySourceConfigHandler`) admin API'sinden gelen nesneyi doğrular:

| Alan | Zorunlu | Açıklama |
|---|---|---|
| `issuer` | evet | Sağlayıcının metadata'daki `issuer` değeri, birebir (ör. `https://adfs.corp.example/adfs`); yalnız https. |
| `metadataAddress` | hayır | Varsayılan `issuer + /.well-known/openid-configuration`; yalnız https. |
| `clientId` | evet | Yankı'nın sağlayıcıdaki gizli istemci kimliği; beklenen `aud`. |
| `clientSecret` | ilk yazımda | **Yalnız yazılır.** `ISecretProtector` ile korunup `clientSecretProtected` (`dp1:` blob) olarak saklanır; okumada yalnız `clientSecretSet: true` döner. Güncellemede gönderilmezse saklı olan korunur; ancak `issuer`, `metadataAddress` veya `clientId` değişiyorsa yeni sır zorunludur (yoksa saklı sır başka bir token ucuna gönderilebilirdi). |
| `scopes` | hayır | Varsayılan `["openid"]`; `openid` her zaman eklenir. |
| `userIdClaim` | evet | Kullanıcıyı eşleyen **değişmez** talep (ör. ADFS'te `objectGUID`'den üretilen özel talep). `email`, `upn`, `unique_name`, `preferred_username`, ad talepleri ve bunların WS-Fed URI'leri reddedilir. |
| `directorySourceId` | evet | Bu sağlayıcının kullanıcılarının sync edildiği dizin kaynağı (AD). |
| `allowedAlgorithms` | hayır | Varsayılan `["RS256"]`; yalnız RS/PS/ES ailesi. `none` ve `HS*` asla. |

Bilinmeyen alan hatadır. Okunan nesne olduğu gibi geri gönderilebilir (`clientSecretSet` yok sayılır).

### Düğüm (`Yanki:Identity:Oidc`, `OidcOptions`)

| Ayar | Varsayılan | Sınır |
|---|---|---|
| `StateLifetime` | 10 dk | 1–30 dk |
| `HandoffLifetime` | 60 sn | 5 sn – `ISignInHandoffStore.MaxLifetime` (5 dk) |
| `ClockSkew` | 1 dk | 0–5 dk |
| `MetadataRefreshInterval` | 1 sa | ≥ 1 dk |
| `MinimumForcedRefreshInterval` | 1 dk | 0 – `MetadataRefreshInterval` |
| `BackchannelTimeout` | 10 sn | 0–1 dk |
| `HandoffPurgeInterval` | 5 dk | ≥ 10 sn |
| `RateLimitPermits` / `RateLimitWindow` | 30 / 1 dk | 1–10000 / 1 sn – 1 sa; istemci adresi başına sabit pencere, aşımda 429 |
| `NativeRedirectUris` | boş (yerel giriş kapalı) | özel şema (`yanki://auth/oidc`), https veya loopback http; parça yok |
| `BrowserReturnPath` | `/` | yerel yol |

Sınır dışı değerle düğüm açılmaz (`ValidateOnStart`).

Sağlayıcıya verilen yönlendirme URI'si **her zaman** `Yanki:Server:PublicUrl` + `/api/v1/auth/oidc/callback`'tir, isteğin
`Host` başlığından türetilmez. ADFS'te tam olarak bu değer kayıtlı olmalıdır.

## Ne zaman kapalıdır

`state` ve korelasyon verisi tarayıcı üzerinden, kümenin paylaşılan Data Protection anahtar halkasıyla korunarak taşınır
(amaç `Yanki.Identity.Oidc.State.v1`); böylece bir düğümde başlayan giriş başka bir düğümde biter. Halka kullanılamıyorsa
çerçeve düğüme yerel bir halkaya düşer ve giriş yalnız iki ayak aynı düğüme düştüğünde çalışır, diğerlerinde sessizce
bozulurdu. Bu yüzden OIDC girişi şu durumlarda **hiç açılmaz**: uçlar 503 döner, neden açılışta Warning olarak loglanır ve
`yanki doctor oidc` söyler (etkin OIDC kaynağı varsa Error, yoksa Warning):

- Development dışında `Yanki:Identity:KeyRing:ProtectionDescriptor` ayarlı değil, ya da DPAPI-NG yok (Windows dışı);
- korumalı halkada şifresiz bir anahtar var (halka reddedilmiş; dakikada en çok bir kez yoklanır);
- `Yanki:Server:PublicUrl` mutlak bir https adresi değil (Development'ta ve `AllowInsecureHttp` ile http de olur);
- dizin (`IDirectoryUserResolver`) veya oturum (`ISignInCompleter`) alanı kayıtlı değil.

## Doğrulama zinciri (callback)

0. Tüm `/oidc` uçları istemci adresi başına hız sınırı altındadır (`RateLimitPermits`/`RateLimitWindow`, aşımda 429).
1. `state` bu kümenin bu amaçla koruduğu bir değer mi (değilse 400; hedefsiz audit `refused:InvalidState` — kaynak bilinmiyor).
2. Korelasyon çerezi silinir (ne olursa olsun harcanır). `state` süresi geçmiş mi; çerez (`__Host-yanki_oidc_<id>`,
   `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`) var ve özeti `state`'tekiyle eşleşiyor mu; bu `state` bu düğümde daha
   önce işlendi mi.
3. Sağlayıcı hata döndürmedi ve kod var; kaynak etkin; istemci sırrı çözülebiliyor.
4. Kod, PKCE doğrulayıcısı ve aynı yönlendirme URI'siyle token ucunda kullanılır (`client_secret_basic`; metadata yalnız
   `client_secret_post` derse o).
5. Metadata'nın `issuer`'ı yapılandırılanla birebir aynı, uçlar https, anahtar kümesi boş değil.
6. `id_token`: imza yalnız `allowedAlgorithms` ve metadata'daki anahtarlarla; `iss`; `aud`; birden çok `aud` varsa `azp`
   zorunlu, `azp` varsa bizim istemcimiz; `exp` zorunlu, `exp`/`nbf` `ClockSkew` payıyla, düğümün `TimeProvider`'ıyla.
   Bilinmeyen anahtar veya geçersiz imzada metadata bir kez zorla yeniden çekilir (anahtar dönüşümü,
   `MinimumForcedRefreshInterval` ile sınırlı) ve bir kez daha denenir.
7. `nonce` bu girişinki (sabit zamanlı karşılaştırma).
8. `userIdClaim` değeri (≤256) ile `IDirectoryUserResolver.FindByExternalIdAsync(directorySourceId, değer)`. Bulunamayan
   kullanıcı **reddedilir, oluşturulmaz**; etkin olmayan kullanıcı reddedilir.
9. Yerel istemciye devir kodu, tarayıcıya çerez. Audit (`sign_in.oidc`): `success` (tarayıcıda yalnız oturum çerezi
   görüldükten sonra; görülmezse `refused:CookieNotSet`), `refused:<neden>`, ya da geçici bir hatada (dizin, SQL,
   metadata) `error:<istisna türü>`; bu son durumda yerel istemci `error=access_denied` ile uygulamaya döner, tarayıcı 503 alır
   (web uygulaması sunuluyorsa `oidc_unavailable` koduyla giriş sayfasına gider).
   Durum harcandıktan sonraki her audit yazımı en iyi çabadır: yazım düşerse olay 2313 (yalnız istisna türü) loglanır ve yanıt
   değişmez; verilmiş oturumun çerezi tarayıcıya yine ulaşır, ret yine ret olarak (yerel istemciye `access_denied`) döner
   (`A_failed_audit_write_neither_undoes_a_browser_sign_in_nor_turns_a_refusal_into_a_500`). Satır kullanıcıyı kimliğiyle
   taşır; `actor_name` her zaman `null`'dır (modülün tüm audit satırları gibi, ad yazılmaz).

`redeem` kullanıcıyı kodun bağlı olduğu `users` satırının `(identity_source_id, external_id)`'si ile dizinden **yeniden**
çözer: callback ile redeem arasında devre dışı bırakılan kullanıcı oturum almaz. Audit: `sign_in.oidc_redeem`; bilinmeyen, süresi geçmiş, kullanılmış veya başka istemciye bağlı kod `refused:InvalidCode`,
biçimsiz istek `refused:MalformedRequest` olarak hedefsiz (kaynak yok, istemci adresiyle) yazılır.

### Tarayıcıda hata kodları (M3, P17 (i))

Web uygulamasını sunan ve `Yanki:Server:PublicUrl`'i ayarlı düğümde (`docs/operations.md` §4.4) başarısız bir tarayıcı
dönüşü JSON yanıtında kalmaz: `<PublicUrl'in kökeni>/signin?error=<kod>` adresine **303** alır (`Cache-Control:
no-store`, `Referrer-Policy: no-referrer`, gövde yok). Adres her kod için açılışta bir kez kurulur: sağlayıcının
yanıtından (`error`, `error_description`) ya da istekten (sorgu, `return_path`, `Host`) hiçbir şey taşınmaz, açık
yönlendirmeye dönüşemez. Korelasyon çerezi yine harcanır, audit satırı değişmez. `state`'i okunabilen yerel
istemci bu sayfaya gönderilmez, her retti `error=access_denied` ile kendi yönlendirme URI'sine döner. Sunucunun kime ait
olduğunu bilemediği dönüş (OIDC kapalı: `oidc_unavailable`; geçersiz ya da eksik `state`: `oidc_expired`) yapanı kim
olursa olsun giriş sayfasına gider; yerel istemcinin sistem tarayıcısı da. Uygulama sunulmuyorsa ya da `PublicUrl` yoksa yukarıdaki hata yanıtları aynen kalır. Hız sınırının 429'u
uçtan önce döner ve yönlendirilmez.

Kodlar kapalı bir kümedir; giriş sayfası her biri için bir ileti gösterir, tanımadığı bir değeri `oidc_failed` sayar:

| Kod | Ne zaman | Kullanıcıya anlamı |
|---|---|---|
| `oidc_expired` | `state` bizim değil, süresi geçmiş, başka tarayıcıda başlatılmış ya da daha önce kullanılmış (`InvalidState`, `StateExpired`, `CorrelationMismatch`, `StateReplayed`) | Giriş denemesi geçerliliğini yitirdi; yeniden başlatın. |
| `oidc_provider` | Sağlayıcı hata ile ya da kodsuz döndü (`ProviderError`; kullanıcı vazgeçti ya da sağlayıcı reddetti) | Giriş kimlik sağlayıcısında tamamlanmadı. |
| `oidc_account` | Sağlayıcı kullanıcıyı tanıdı ama hesap Yankı'da yok ya da etkin değil (`UnknownUser`, `InactiveUser`) | Hesabınız Yankı'yı kullanamıyor; yöneticinize başvurun. |
| `oidc_unavailable` | OIDC bu düğümde kapalı, kaynak ya da sağlayıcı kullanılamıyor (`SourceUnavailable`, `MetadataUnavailable`, `TokenEndpointError`) ya da geçici bir hata | Şu an bu yolla giriş yapılamıyor; biraz sonra deneyin ya da başka bir yol seçin. |
| `oidc_failed` | Geri kalan her ret: token doğrulaması, `nonce`, eksik kullanıcı talebi, oturum çerezi yazılmadı (`CookieNotSet`) | Giriş başarısız oldu; sürerse yöneticinize başvurun. |

`oidc_account` ile ötekiler arasındaki fark yalnız sağlayıcıda kimliğini kanıtlamış kullanıcıya görünür; hesap
numaralandırmaya kapı açmaz. Ayrıntılı neden yalnız sunucu logunda ve audit satırındadır.

Süresi dolan devir kodlarını `OidcHandoffPurgeService` `HandoffPurgeInterval`'da bir siler (`docs/identity.md` "Açık
noktalar" maddesi).

## Güvenlik noktaları (§4 "OIDC") ve onları sabitleyen testler

Testler `server/tests/Yanki.IntegrationTests/Identity/SignIn/Oidc/` (sahte sağlayıcıyla, LocalDB) ve
`server/tests/Yanki.UnitTests/Identity/SignIn/Oidc/` altındadır. Her kural için kodu bozan bir değişiklik ilgili testi
kırar (geliştirme sırasında tek tek denendi).

| Kural | Test |
|---|---|
| `iss`, `aud`, `azp` | `OidcSignInTests.An_id_token_that_fails_validation_is_refused` (wrong/no issuer, wrong/no audience, several audiences without azp, azp of another client) |
| `exp`/`nbf` küçük payla | aynı teori (expired beyond the skew, no expiry, not yet valid) |
| Yalnız izinli `alg`, yalnız metadata anahtarları | aynı teori (alg none, HS256 with the client secret, unpublished key, published key under RS512); `OidcSourceConfigHandlerTests.Only_asymmetric_algorithms_may_be_allowed` |
| Anahtar dönüşümü | `Rotated_signing_keys_are_fetched_again_and_the_old_key_stops_working` (emekli anahtarla imzalı token reddedilir) |
| Sır yalnız verildiği sağlayıcıya | `OidcSourceConfigHandlerTests.An_update_that_changes_the_provider_without_a_new_secret_is_refused` |
| Hız sınırı | `A_client_address_over_the_rate_limit_gets_429_before_anything_runs`; tekrar koruması tam taramayı aralıkta en çok bir kez yapar: `OidcStateReplayGuardTests` |
| Her sonuç audit'te | `A_transient_failure_after_the_state_was_spent_returns_the_app_an_error_and_is_audited`, `A_hand_over_code_works_once_...` (reddedilen kodlar), `A_completer_that_does_not_set_the_cookie_...` |
| `nonce` | `The_nonce_of_an_earlier_sign_in_is_refused`, teori (no nonce) |
| `state` tek kullanım, tarayıcıya bağlı, süreli, sahte | `A_state_is_used_once_only_in_its_browser_and_only_in_time` |
| PKCE | Sahte sağlayıcı doğrulayıcıyı challenge'la karşılaştırır; her başarılı akış bunu kanıtlar; `start` S256 dışını reddeder |
| Yönlendirme URI'si birebir | `A_browser_ends_with_the_session_cookie_and_the_exact_registered_redirect_uri` (Host başlığı farklıyken bile kayıtlı URI), `A_return_path_or_native_redirect_uri_that_is_not_an_exact_match_is_refused_before_anything_starts` |
| Devir kodu tek kullanımlık, kısa ömürlü, istemciye özgü | `OidcNativeHandoffTests.A_hand_over_code_works_once_on_any_node_and_only_for_the_client_that_started` |
| Değişmez taleple eşleme, bilinmeyen kullanıcı oluşturulmaz | `A_user_that_does_not_resolve_or_is_not_active_is_refused_and_not_created`, `A_user_claim_that_can_change_is_refused`, teori (only a upn) |
| Sır yalnız korunarak, asla geri okunmaz | `OidcSourceConfigHandlerTests` |
| Paylaşılan halka yoksa kapalı | `OidcAvailabilityTests`, `OidcHostTests` |
| Token, kod, state, nonce, devir kodu, istemci sırrı loglanmaz | Her akış testi `AssertNothingSecretLogged` ile biter (Trace seviyesinde, çerçeve logları dahil) |

## Loglama

Yalnız kaynak ve kullanıcı kimlikleri (GUID), ret nedeni (`OidcFailure`), istisna tür adı ve HTTP durum kodu. Token,
yetkilendirme kodu, devir kodu, `state`, `nonce`, PKCE değerleri, talep değerleri, UPN ve ad hiçbir loga girmez. Audit
satırında yöntem ve sonuç vardır, ad yoktur; istemci adresi audit'e yazılır, loga yazılmaz. Eylem adları Windows giriş
yollarıyla aynı `sign_in.` ad alanındadır (`docs/identity.md` "Audit eylemleri").

## ADFS kurulumu (doğrulanmamış taslak)

1. ADFS'te bir "Server application" (gizli istemci) oluşturulur; yönlendirme URI'si
   `https://<PublicUrl>/api/v1/auth/oidc/callback`, sır üretilir ve admin API ile `clientSecret` olarak bir kez girilir.
2. Uygulama grubuna bir "Web API" ve `openid` izni; istemci kimliği `aud` olarak döner.
3. Talep kuralı: AD'den `objectGUID` değerini değişmez bir özel talep olarak (ör. `objectguid`) id token'a koyar.
   İki biçim de kabul edilir (`OidcExternalId`, `OidcTokenService` talebi dizine vermeden önce çevirir): GUID **metni**
   (`Guid.TryParse`'ın okuduğu `D`, `N`, `B`, `P` biçimleri, büyük/küçük harf fark etmez) olduğu gibi geçer; ADFS'in
   varsayılanı olan **base64** (tam 16 bayt, AD'nin bayt sırasıyla, yani `Guid(byte[])` düzeni) GUID metnine (`D`, küçük
   harf) çevrilir. Başka her değer değişmeden geçer ve dizin onu tanımaz: `refused:UnknownUser`. Dizin alanı
   `users.external_id`'ye `objectGUID`'i `D` biçiminde yazar. Testler: `OidcExternalIdTests` (metin, base64, 15/17 bayt
   ve base64 olmayan değerler). **Gerçek ADFS ile doğrulanmadı** (laboratuvarda ADFS yok, K2; L22).
4. `issuer` olarak metadata'daki değer (genellikle `https://<adfs>/adfs`) girilir.

## Laboratuvarda doğrulanacaklar (ADFS bulunduğunda)

- Gerçek ADFS metadata'sı: `issuer`'ın birebir eşleşmesi, `token_endpoint_auth_methods_supported`, `jwks_uri`.
- `objectGUID` talebinin iki biçimi (yukarıda, madde 3): talep kuralı GUID metni verirken ve ADFS'in varsayılan base64'üyle
  birer kullanıcı girişi, ikisinde de audit `sign_in.oidc|success`.
- Tarayıcıyla tam giriş: `__Host-yanki_oidc_*` çerezinin ADFS dönüşünde gelmesi (`SameSite=Lax`, üst düzey GET).
- ADFS imza sertifikası dönüşümünde (`Update-AdfsCertificate`) girişin kesintisiz sürmesi.
- Yerel istemcinin sistem tarayıcısından `yanki://` dönüşü (M4/M6).
- Trust'sız forest'ın kendi ADFS'i ikinci bir OIDC kaynağı olarak (§5 madde 9).

## Açık noktalar

- **Tarayıcı çerezinin seçimi** (M1 entegrasyonunda kapandı): gerçek `SignInCompleter` `X-Yanki-Session-Delivery: bearer`
  başlığı yoksa token'ı yalnız çereze koyar; tarayıcının üst düzey GET'i bu başlığı gönderemez, callback'in beklediği budur.
  Başlığı gönderen yerel istemci `redeem`'de token'ı gövdede alır.
- **OpenAPI** (M1 entegrasyonunda kapandı): dört uç belgede (`OidcListSources`, `OidcStart`, `OidcCallback`, `OidcRedeem`).
- **Durum tekrar koruması küme çapında değil**: aynı `state` bir düğümde en çok bir kez işlenir; başka bir düğümde tekrar
  için saldırganın korelasyon çerezine de sahip olması gerekir ve sağlayıcının kodu tek kullanımlıktır. Küme çapı bir kayıt
  şema gerektirirdi.
- **Hız sınırı adres başınadır**: NAT arkasındaki çok sayıda istemci tek adresi paylaşıyorsa `RateLimitPermits` artırılmalı;
  tekrar korumasının düğüm belleği `StateLifetime` ve hız sınırıyla sınırlıdır.
