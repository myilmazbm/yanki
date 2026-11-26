# Yankı Windows girişi: Negotiate/Kerberos ve LDAP formu (M1)

Bu belge `m1-signin-windows` paketinin iki giriş ucunu anlatır. OIDC girişi ayrı belgededir (`docs/identity-oidc.md`).
Genel bakış ve sözleşmeler: `docs/identity.md`; kararlar: `docs/m1-plan.md` §2 (özellikle K5, K8).

Kod: `server/src/Yanki.Identity/SignIn/Negotiate/` ve `server/src/Yanki.Identity/SignIn/Ldap/`. İki uç da token'ı kendisi
vermez: kimliği kanıtlar, kullanıcıyı dizin sözleşmesinden alır ve `ISignInCompleter`'a (m1-sessions) devreder. Kullanıcı
`IDirectoryUserResolver` (Negotiate, SID ile) veya `IDirectoryCredentialVerifier` (LDAP, bind ile) üzerinden gelir; ikisini
m1-directory uygular. Bu sözleşmelerden biri kayıtlı değilse uç `503 sign_in_unavailable` döner ve bunu loglar.

## Uçlar

| Uç | Gövde | Başarı | Başarısızlık |
|---|---|---|---|
| `POST /api/v1/auth/negotiate` | yok | `ISignInCompleter`'ın yanıtı | `401` + `WWW-Authenticate: Negotiate` (kimlik bilgisi yok), `403 sign_in_refused`, `503 sign_in_unavailable` |
| `POST /api/v1/auth/ldap` | `application/json`: `{"userName":"user@corp.example","password":"…"}` | `ISignInCompleter`'ın yanıtı | `401 sign_in_failed`, `429 too_many_attempts` (+ `Retry-After`), `400 bad_request`, `415`, `403 https_required`, `503 sign_in_unavailable` |

Hata gövdeleri RFC 9457 biçimindedir (`application/problem+json`) ve sabittir: `{"title":…,"status":…,"code":…}`;
iz kimliği, neden veya kullanıcıya ait hiçbir şey içermez. İstemci `code`'u çevirir (metinler i18n anahtarıdır).

## Negotiate/Kerberos

Akış: istemci `Authorization` göndermezse uç `401 WWW-Authenticate: Negotiate` ile meydan okur. El sıkışma tamamlanınca
çerçeve işleyicisi bir `WindowsIdentity` verir; `AuthenticationType` gerçekten kullanılan paketi (`Kerberos` veya `NTLM`),
`User` birincil SID'i taşır (`NegotiatedIdentity`). Kullanıcı yalnız bu SID ile aranır (`FindBySidAsync`), ad ile asla;
grup SID'leri ve `sIDHistory` bilerek okunmaz (`docs/m1-plan.md` §5 madde 3). Kullanıcı yoksa veya `Active` değilse,
SID yoksa ya da paket tanınmıyorsa yanıt aynıdır: `403 sign_in_refused`.

**Meydan okuma yalnız bu uçta.** Çerçevenin `NegotiateHandler`'ı bir `IAuthenticationRequestHandler`'dır:
`UseAuthentication` ona her isteği verir ve `Authorization: Negotiate` taşıyan her istekte, yol ne olursa olsun, SSPI
el sıkışması yapar. Yankı şemanın işleyici türünü `SignInPathNegotiateHandler` ile değiştirir; bu işleyici yalnız
`/api/v1/auth/negotiate` yolunda çalışır. Başka yolda başlık yok sayılır, kimlik doğrulama "kimlik yok" döner ve meydan
okuma `WWW-Authenticate`'siz çıplak bir 401'dir. Bu ikincisi şart: .NET 7'den beri tek kayıtlı şema sessizce varsayılan
şema olur ve m1-sessions kendi şemasını ekleyene kadar Negotiate tektir; kimlik doğrulama ara katmanı her isteği ona sorar.
Kimlik modülü varsayılan şemayı hiç ayarlamaz (`docs/identity.md`); süreç genelindeki
`SuppressAutoDefaultScheme` anahtarına dokunulmadı.

**K5: varsayılan yalnız Kerberos.** NTLM ile tamamlanan el sıkışma `Yanki:Identity:Negotiate:AllowNtlm=true` değilse
reddedilir (`403`, audit `ntlm_not_allowed`, log olayı 2412 "NTLM"). IP adresiyle, SPN'i olmayan bir adla veya etki alanı
dışından gelen istemci NTLM'e düşer; bu doğru davranıştır ama destek çağrısı üretir, log satırı bunu söyler. Her başarılı
girişin yöntemi log olayı 2411'de ve audit satırında (`data.method`) görünür. Bilet, token veya `Authorization` başlığı
hiçbir yerde loglanmaz.

**HTTP/2.** Negotiate bağlantıya bağlıdır ve HTTP/2'de çalışmaz; çerçeve işleyicisi HTTP/2'de `Authorization`'ı yok sayar.
Kestrel `Http1AndHttp2` sunmaya devam eder; yalnız bu uç HTTP/2 (ve HTTP/3) isteğini `HTTP_1_1_REQUIRED` (0xd; HTTP/3'te
`H3_VERSION_FALLBACK`) ile sıfırlar. Chromium tabanlı tarayıcılar (Edge, WebView2) bu sinyalle aynı isteği HTTP/1.1'de
yeniden dener. `SocketsHttpHandler` yeniden denemez (HTTP/2 üzerinden 401'de de denemez; denendi): betik ve .NET
istemcileri bu ucu HTTP/1.1 ile çağırır, ki bu `HttpClient` ve PowerShell'in varsayılanıdır. Nasıl sınandı:
`NegotiateSocketTests` gerçek bir TLS soketinde (`Http1AndHttp2`) HTTP/2 isteğinin 0xd ile sıfırlandığını, aynı dinleyicide
başka bir ucun HTTP/2 ile yanıt verdiğini ve HTTP/1.1'de varsayılan kimlik bilgisiyle girişin tamamlandığını gösterir.
Tarayıcının yeniden denemesi bu ortamda sınanmadı (M3/laboratuvar).

**Bu makinede ne kanıtlandı.** `UseDefaultCredentials` ile `localhost`'a yapılan gerçek soket testi NTLM'e düşer
(`HTTP/localhost` SPN'i yoktur); bu yalnız boru hattının kanıtıdır: el sıkışma, SID, yöntem tespiti, K5 reddi,
`ISignInCompleter`. Kerberos'un kendisi laboratuvar denetimidir (aşağıda).

Yük dengeleyici arkasında istemci adresi yalnız `Yanki:Server:KnownProxies`'ten gelen `X-Forwarded-For` ile değişir (host).
SPN servis hesabındadır (gMSA, `HTTP/<ad>`; `docs/operations.md` §2), tek kayıt.

## LDAP formu

Denetim sırası (`LdapSignInEndpoint`):
1. HTTPS: düz HTTP yalnız `Yanki:Server:AllowInsecureHttp=true` olan laboratuvar düğümünde kabul edilir (`403 https_required`).
2. İstemci adresi başına sınır (bellekte, düğüm başına kayan pencere).
3. Gövde: yalnız `application/json` (form gönderimi yönlendirmede `415` alır; başka siteden bir HTML formu CORS ön
   kontrolü olmadan buraya gönderemez), en çok 8 KB; `userName` ve `password` dışındaki her alan yok sayılır.
4. **Boş parola**: adın kendisine bile bakılmadan, SQL'den ve dizinden önce reddedilir (boş parolayla bind anonim bind'dır
   ve "başarılı" döner).
5. Ad: yalnız UPN (`user@sonek`). Sonek yapılandırılmış kaynaklar arasında seçim yapan tek şeydir; seçimi doğrulayıcı
   yapar ve bilinmeyen sonek hiçbir sunucuya bağlanmaz. Bu kapı, hiçbir girdinin sunucu, URL, port, IP literal'i veya
   filtre parçası olarak okunamamasını sağlar: `DOMAIN\user`, `ldap://`, `:389`, `192.0.2.10`, `* ( ) \ NUL`, boşluk ve
   denetim karakterleri reddedilir. RFC 4515 kaçışı yine doğrulayıcının işidir (m1-directory).
6. Ad başına aynı anda tek deneme (düğümde).
7. Ad başına başarısızlık sayısı, **küme genelinde**, `audit_logs`'tan: penceredeki `sign_in.ldap.failed` satırları, adın
   son başarısından sonrakiler (başarılı bind dizinin kendi sayacını da sıfırlar). Sınırdaysa dizine sorulmaz (`429`).
8. Bind (`IDirectoryCredentialVerifier`), etkin kullanıcı ise `ISignInCompleter`.

**Tek tip yanıt.** Bilinmeyen kullanıcı, yanlış parola, devre dışı, kilitli, süresi dolmuş parola, bilinmeyen sonek ve
Yankı'da etkin olmayan kullanıcı aynı `401 sign_in_failed` gövdesini alır ve **hepsi** ad başına sınıra aynı şekilde sayılır;
böylece ne yanıt ne de sınırın başladığı an kullanıcı var/yok ayrımı sızdırır. Dizine ulaşılamaması `503`'tür (soneke
bağlıdır, kullanıcıya değil).

**Hız sınırları** (`LdapSignInOptions`, `Yanki:Identity:Ldap`):

| Ayar | Varsayılan | Not |
|---|---|---|
| `MaxFailuresPerUser` | 3 | 1–10. AD kilitleme eşiğinin, düğüm sayısı kadar payla, altında kalmalı (iki düğüm sayımı birer denemeyle geçebilir). CIS önerisi 5, Windows varsayılanı 10. |
| `FailureWindow` | 15 dk | En az etki alanının kilitleme gözlem penceresi kadar olmalı. |
| `MaxAttemptsPerClientAddress` | 20 | Düğüm başına; parola püskürtmeye karşı. |
| `ClientAddressWindow` | 5 dk | |
| `Enabled` | true | Kapalıyken uç 404. |

Negotiate: `Yanki:Identity:Negotiate:Enabled` (true), `AllowNtlm` (false).

Sınırlar UPN'in küçük harfli biçimine göredir. Aynı kullanıcı iki yapılandırılmış sonekle (ör. örtük `sam@dns-adı` UPN'i)
bind edebiliyorsa iki ayrı sayaç olur; bu durumda `MaxFailuresPerUser` buna göre seçilmelidir.

## Audit

Her deneme bir `audit_logs` satırı bırakır (tek istisna: aynı pencere içinde tekrarlanan hız sınırı reddi; ilk ret yazılır,
selin geri kalanı yazılmaz). Satırlar parola, bilet, token veya yazılan adı **içermez**.

| `action` | Ne zaman | `target_type` / `target_id` |
|---|---|---|
| `sign_in.ldap.succeeded` | oturum verildi | `sign_in_name` / ad anahtarı |
| `sign_in.ldap.failed` | kimlik bilgisi kabul edilmedi (sayılır) | `sign_in_name` / ad anahtarı |
| `sign_in.ldap.refused` | boş parola, geçersiz ad, hız sınırı (sayılmaz) | ad anahtarı (biliniyorsa) |
| `sign_in.ldap.error` | dizin veya SQL yok | ad anahtarı |
| `sign_in.negotiate.succeeded` | oturum verildi | `user` / kullanıcı kimliği |
| `sign_in.negotiate.refused` | NTLM, bilinmeyen/etkin olmayan kullanıcı, SID yok, tanınmayan paket | `user` (biliniyorsa) |
| `sign_in.negotiate.failed` | el sıkışma işleyicide başarısız (geçersiz token, kimlik bilgisi hatası) | — |
| `sign_in.negotiate.error` | dizin yok | — |

Ad anahtarı küçük harfli UPN'in SHA-256'sıdır (64 onaltılık karakter): bilinmeyen bir adın satırı da sayılabilir, ama
yazılan ad saklanmaz. `data` JSON'u: `outcome` (ayrıntı), `method` (`kerberos`, `ntlm`, `ldap_bind`), `source` (kaynak
kimliği) ve yalnız Yankı kullanıcısı olmayan kanıtlanmış bir Windows kimliği için `sid` (yöneticinin kimin denediğini
görebilmesi için). `actor_id` bilinen kullanıcıdır; `ip_address` istemci adresidir. Sayım sorgusu
`IX_audit_logs_target_type_target_id_at` üzerinde iki seek'tir. Başarı satırı `ISignInCompleter`'dan sonra yazılır; SQL o
anda düşerse yanıt `503` olur ve verilen oturumun token'ı istemciye hiç ulaşmaz.

## Loglama

Olaylar 2401–2407 (LDAP) ve 2411–2422 (Negotiate). Loglanan: sonuç (`outcome`), yöntem, kullanıcı kimliği (GUID), istisna
**türü**. Loglanmayan: parola, bilet, token, `Authorization` başlığı, yazılan ad, UPN, SID, istemci adresi, dizin istisnasının
iletisi (DN veya ad taşıyabilir). `LdapSignInEndpointTests` parolanın ve adın hiçbir log satırına, yanıta veya audit
satırına girmediğini sınar.

## Laboratuvarda yapılacak denetimler

1. Düğüm dışındaki etki alanı üyesi bir makineden `Invoke-RestMethod -Method Post -UseDefaultCredentials
   https://<düğüm>/api/v1/auth/negotiate`: yanıt 200; `klist`'te `HTTP/<düğüm>` bileti; sunucu logunda olay 2411
   `Kerberos`; audit `data.method = "kerberos"`.
2. Aynı istek düğümün IP adresine: NTLM'e düşer, `403`, olay 2412; `AllowNtlm=true` ile 200 ve `ntlm`.
3. Edge ile (intranet bölgesi) aynı uç HTTP/2 açık bir dinleyicide: istek HTTP/1.1'de tamamlanır (geliştirici araçlarında
   protokol `http/1.1`).
4. LDAP formu (LDAPS veya imzalı/şifreli bind, m1-directory): doğru parola 200; yanlış parola, devre dışı ve kilitli hesap
   aynı `401` gövdesi; üç yanlış denemeden sonra `429` ve AD'de `badPwdCount` kilitleme eşiğinin altında.
5. gMSA ve takma ad SPN'i (`HTTP/yanki.corp`) ile Kerberos; trust'lı ikinci forest'tan bilet (§5, madde 1–3).

## Açık noktalar

- Sign-in audit yazıcısı (`ISignInAuditLog`, `SqlSignInAuditLog`) `SignIn/Ldap/` klasöründedir ve Negotiate tarafından da
  kullanılır; paylaşılan bir `SignIn/` klasörü paketin dosya listesinde yoktu. m1-admin'in audit yazıcısıyla birleştirilmesi
  lider kararıdır.
- Negotiate ucunda hız sınırı yoktur (Kerberos/NTLM denemesi parola yazdırmaz ve hesap kilitlemez); işleyicide başarısız
  olan her el sıkışma bir audit satırı yazar.
- Yeni uçlar OpenAPI belgesine girer (`SignInNegotiate`, `SignInLdap`); m1-admin'in `api/openapi/yanki.v1.json` drift testi
  merge sonrası bu uçları içermelidir.
