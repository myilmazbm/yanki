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

**K5: varsayılan yalnız Kerberos.** `Yanki:Identity:Negotiate:AllowNtlm=true` değilse NTLM reddedilir (`403`, audit
`ntlm_not_allowed`, log olayı 2412 "NTLM"), ve bu ret **SSPI'den önce** olur: `SignInPathNegotiateHandler` istemcinin
token'ını SSPI'ye vermeden okur (`NegotiateToken`: GSS-API çerçevesi, SPNEGO `NegTokenInit`/`NegTokenResp`, NTLMSSP imzası).
Ham NTLMSSP iletisi, NTLM taşıyan veya yalnız NTLM sunan SPNEGO iletisi ve okunamayan her token (kapalı başarısızlık) aynı
`403 sign_in_refused` yanıtını alır. Böylece NTLM kapalıyken bir NTLM denemesi hiçbir zaman DC'ye parola denetletmez,
`badPwdCount`'u artırmaz ve doğru/yanlış parola arasında yanıt farkı yoktur. Uçtaki el sıkışma sonrası yöntem denetimi
ikinci savunma olarak kalır. IP adresiyle, SPN'i olmayan bir adla veya etki alanı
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

**İstemci adresi başına sınır.** SSPI'de başarısız olan her el sıkışma adresin payından birini harcar
(`MaxFailuresPerClientAddress`, varsayılan 10 / `ClientAddressWindow` 5 dk, düğüm başına kayan pencere). Pay bitince o
adresin token'ları SSPI'ye hiç verilmez: `429 too_many_attempts` + `Retry-After`. Bir başarısızlık ancak bacağı SSPI'den
döndüğünde bilinir; bu yüzden bir adresin aynı anda SSPI'de en çok `MaxConcurrentHandshakesPerClientAddress` (varsayılan 4)
bacağı olur, fazlası hemen `429` alır (`Retry-After: 1`). Yer, başarısızlık kaydedilene kadar tutulur ve pay denetimi yer
alındıktan sonra yapılır; böylece aynı anda gönderilen N type-3 iletisi de pencere başına en çok
`MaxFailuresPerClientAddress + MaxConcurrentHandshakesPerClientAddress − 1` başarısızlığa (NTLM açıkken DC'de yanlış
parolaya) ulaşır (`NegotiateSocketTests.Concurrent_failing_handshakes_…`). NTLM açıkken bu iki sınır parola denemesini ve
hesap kilitletmeyi sınırlayan şeydir. SSPI'den önce reddedilen token'lar (NTLM kapalıyken NTLM veya okunamayan token) payı
**harcamaz**: DC'ye hiçbir şey denetletmezler, ve harcasalardı aynı adresi paylaşan (NAT, `KnownProxies`'te olmayan vekil,
terminal sunucusu) birkaç NTLM'e düşen istemci, kasıtlı ya da yanlış yapılandırmayla, oradaki herkesin Kerberos girişini
engellerdi. Yalnız SSPI'deki başarısızlıklar sayılır; aynı adresin arkasındaki kullanıcıların başarılı girişleri payı
etkilemez, ama o adresten gelen başarısız Kerberos el sıkışmaları (ör. saat kayması, eski bilet) paylaşılan payı harcar.

**Bağlantıda kimlik tutulmaz.** `PersistNtlmCredentials` ve `PersistKerberosCredentials` kapalıdır (çerçevenin NTLM
varsayılanı açıktır): giriş tek istektir; tamamlanan bir el sıkışmanın kimliği aynı bağlantıdaki sonraki başlıksız isteğe
taşınmaz. Bağlantıları havuzlayan bir vekil arkasında başka bir kullanıcının isteği o bağlantıya düşebilir.

Yük dengeleyici arkasında istemci adresi yalnız `Yanki:Server:KnownProxies`'ten gelen `X-Forwarded-For` ile değişir (host).
SPN servis hesabındadır (gMSA, `HTTP/<ad>`; `docs/operations.md` §2), tek kayıt.

## LDAP formu

Denetim sırası (`LdapSignInEndpoint`):
1. İstemci adresi başına sınır (bellekte, düğüm başına kayan pencere). Aşağıdaki her adım bir audit satırı yazdığı için
   önce bu gelir: adres başına SQL yazımı da sınırlıdır.
2. Yapılandırma: doğrulayıcı veya `ISignInCompleter` kayıtlı değilse `503` (audit `not_configured`).
3. HTTPS: düz HTTP yalnız `Yanki:Server:AllowInsecureHttp=true` olan laboratuvar düğümünde kabul edilir (`403 https_required`).
4. Gövde: yalnız `application/json` (form gönderimi yönlendirmede `415` alır; başka siteden bir HTML formu CORS ön
   kontrolü olmadan buraya gönderemez), en çok 8 KB; `userName` ve `password` dışındaki her alan yok sayılır.
5. **Boş parola**: adın kendisine bile bakılmadan, SQL'den ve dizinden önce reddedilir (boş parolayla bind anonim bind'dır
   ve "başarılı" döner).
6. Ad: önce NFKC ile normalleştirilir (tam genişlikli `ｊｄｏｅ` → `jdoe`; tam genişlikli `（` → `(` ve reddedilir), sonra
   yalnız UPN (`user@sonek`) kabul edilir. Sonek yapılandırılmış kaynaklar arasında seçim yapan tek şeydir; seçimi doğrulayıcı
   yapar ve bilinmeyen sonek hiçbir sunucuya bağlanmaz. Bu kapı, hiçbir girdinin sunucu, URL, port, IP literal'i veya
   filtre parçası olarak okunamamasını sağlar: `DOMAIN\user`, `ldap://`, `:389`, `192.0.2.10`, `* ( ) \ NUL`, boşluk ve
   denetim karakterleri reddedilir. RFC 4515 kaçışı yine doğrulayıcının işidir (m1-directory).
7. Ad başına aynı anda tek deneme (düğümde).
8. Ad başına başarısızlık sayısı, **küme genelinde**, `audit_logs`'tan: penceredeki `sign_in.ldap.failed` satırları, adın
   son başarısından sonrakiler (başarılı bind dizinin kendi sayacını da sıfırlar). Sınırdaysa dizine sorulmaz (`429`).
9. Bind (`IDirectoryCredentialVerifier`), etkin kullanıcı ise `ISignInCompleter`.

**Bind her zaman sayılır.** Denemenin satırı bind'dan **önce** `sign_in.ldap.failed` / `pending` olarak yazılır ve bind'dan
sonra sonuçla değiştirilir (zamanı denemenin zamanı kalır). Bind'dan itibaren istemcinin iptali dinlenmez (doğrulayıcı kendi
zaman aşımıyla, SQL komut zaman aşımıyla sınırlıdır): istemci bağlantıyı bind sırasında koparsa da, düğüm durursa da, sonuç
yazılamazsa da deneme sayılmış olur. Doğrulayıcının istisnası (DC parolayı görmüş olabilir) da sayılır
(`failed` / `directory_error`, yanıt `503`); yalnız doğrulayıcının "dizine ulaşılamadı" dediği `SourceUnavailable`
sayılmaz (`error` / `source_unavailable`). Başarı satırı aynı satırın `succeeded`'e çevrilmesidir ve sayacı sıfırlar; bu
çevirme `ISignInCompleter`'dan **önce** yapılır, böylece satırı hâlâ başarısızlık olan bir oturum olmaz. Oturum verilemezse
(completer istisnası) satır sayılmayan `error` / `completer_error` olur (olay 2408) ve istisna yukarı gider (`500`; completer'ın
`DbException`'ı `503`). Doğru parola böylece ad başına sayaca girmez.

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

Negotiate (`Yanki:Identity:Negotiate`): `Enabled` (true; kapalıyken yolda hiçbir token SSPI'ye gitmez), `AllowNtlm` (false),
`MaxFailuresPerClientAddress` (10), `MaxConcurrentHandshakesPerClientAddress` (4; 1–100), `ClientAddressWindow` (5 dk).

Ad başına sınır, adın AD'nin adları karşılaştırdığı biçimde katlanmış haline göredir: NFKC (genişlik farkı yok sayılır),
hiragana katakana olarak, küçük harf. Böylece aynı hesabın tam/yarım genişlikli yazımları ayrı sayaç almaz. Aynı kullanıcı
iki farklı adla (ör. örtük `sam@dns-adı` UPN'i ile açık UPN) bind edebiliyorsa iki ayrı sayaç olur (bilinen sınır, aşağıda
"Açık noktalar"). `MaxFailuresPerUser` buna göre seçilmelidir.

## Audit

Her deneme bir `audit_logs` satırı bırakır; düz HTTP, bozuk gövde (`bad_request`) ve yapılandırılmamış düğüm (`not_configured`)
dahil. Tek fark hız sınırı redlerinde ve Negotiate'in SSPI'den önceki redlerindedir (NTLM kapalıyken NTLM veya okunamayan
token; üretmesi bedavadır ve artık adres payını harcamaz): her ret bölüm (adres veya ad) ve pencere başına **sayılır**, satır pencerenin 1.,
10., 100., … reddinde o ana kadarki sayıyla (`data.refusals`) yazılır ve sonraki pencerenin ilk satırı bir önceki pencerenin
kesin sayısını taşır (`data.previous_window_refusals`). Böylece bir sel pencere başına birkaç satıra mal olur (her ret bir SQL
yazımı olmaz) ama audit izi selin büyüklüğünü ve süresini gösterir. Sayaçlar düğüm yereldir. Tek istisna yönlendirmenin
kendisinin verdiği `415`'tir (JSON olmayan gövde; uç hiç çalışmaz). Satırlar parola, bilet, token veya yazılan adı **içermez**.

| `action` | Ne zaman | `target_type` / `target_id` |
|---|---|---|
| `sign_in.ldap.succeeded` | oturum verildi | `sign_in_name` / ad anahtarı |
| `sign_in.ldap.failed` | bind öncesi `pending`, kimlik bilgisi kabul edilmedi, doğrulayıcı istisnası (sayılır) | `sign_in_name` / ad anahtarı |
| `sign_in.ldap.refused` | düz HTTP, bozuk gövde, boş parola, geçersiz ad, hız sınırı (sayılmaz) | ad anahtarı (ad geçerli UPN ise) |
| `sign_in.ldap.error` | dizin ulaşılamaz (`source_unavailable`), uç yapılandırılmamış, parola doğru ama oturum verilemedi (`completer_error`; sayılmaz) | ad anahtarı (biliniyorsa) |
| `sign_in.negotiate.succeeded` | oturum verildi | `user` / kullanıcı kimliği |
| `sign_in.negotiate.refused` | NTLM (SSPI'den önce veya sonra), adres sınırı (`address_rate_limited`), adresin SSPI'deki bacak sınırı (`address_concurrency_limited`), bilinmeyen/etkin olmayan kullanıcı, SID yok, tanınmayan paket | `user` (biliniyorsa) |
| `sign_in.negotiate.failed` | el sıkışma işleyicide başarısız (geçersiz token, kimlik bilgisi hatası), NTLM kapalıyken okunamayan token | — |
| `sign_in.negotiate.error` | dizin yok | — |

Ad anahtarı katlanmış UPN'in SHA-256'sıdır (64 onaltılık karakter): bilinmeyen bir adın satırı da sayılabilir, ama yazılan
ad saklanmaz. Anahtar yalnız geçerli bir UPN için yazılır: boş parolalı bir istekte ad alanında UPN olmayan bir şey varsa
(ör. yanlış kutuya yazılmış parola) satırda hedef yoktur, o metnin özeti bile saklanmaz. `data` JSON'u: `outcome` (ayrıntı), `method` (`kerberos`, `ntlm`, `ldap_bind`), `source` (kaynak
kimliği) ve yalnız Yankı kullanıcısı olmayan kanıtlanmış bir Windows kimliği için `sid` (yöneticinin kimin denediğini
görebilmesi için). `actor_id` bilinen kullanıcıdır; `ip_address` istemci adresidir. Sayım sorgusu
`IX_audit_logs_target_type_target_id_at` üzerinde iki seek'tir. Başarı satırı istemcinin iptali dinlenmeden yazılır. LDAP'ta
`ISignInCompleter`'dan önce yazılır (yukarıda); SQL o anda düşerse yanıt `503` olur ve oturum hiç verilmez. Negotiate'te
`ISignInCompleter`'dan sonra yazılır (Negotiate satırı ad başına sayaca girmez); SQL o anda düşerse yanıt `503` olur ve
verilen oturumun token'ı istemciye hiç ulaşmaz.

## Loglama

Olaylar 2401–2409 (LDAP; 2409: ret sayacı dolu) ve 2411–2423 (Negotiate). Loglanan: sonuç (`outcome`), yöntem, kullanıcı kimliği (GUID), istisna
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
- NTLM bir parola denemesidir ve DC'de hesabı kilitletebilir; NTLM kapalıyken (varsayılan) token SSPI'ye hiç ulaşmaz. NTLM
  açıkken yalnız istemci adresi başına sınır vardır; NTLM type-3 iletisindeki ada göre ad başına sınır yapılmadı. NTLM'i
  açan kurulum bunu bilmelidir; gerekirse lider kararı.
- Hız sınırı redlerinin sayısı düğüm yereldir ve pencerenin son "10'un kuvveti"nden sonraki kısmı, ardından aynı bölümden
  bir ret daha gelmezse yazılmaz (alt sınır 10 kat içinde doğrudur). Her reddi tek tek yazmak yerine bu seçildi; lider
  aksini isterse her ret yazılabilir. Sayaç düğüm başına 10.000 bölüm tutar; dolunca (ör. çok sayıda IPv6 adresinden
  püskürtme) yeni bölümün her reddi ilk ret sayılır ve yazılır, yani bastırma ret başına bir SQL yazımına döner. Bu sessiz
  değildir: olay 2409 (dakikada en çok bir kez) ve `SignInRefusalAuditGate.Overflows` sayacı. Lider kararı bekler.
- Ad anahtarı anahtarsız SHA-256'dır, küme anahtar halkasından HMAC değildir: anahtar dönüşü sayaçları ve audit
  eşleşmesini böler, yönetici bilinen bir UPN'in satırlarını kendisi hesaplayarak bulabilmelidir; artık yalnız geçerli UPN'ler
  (gizli olmayan dizin adları) anahtar olur.
- **Bilinen sınır (M1 entegrasyonunda karar):** örtük UPN (`sam@dns-adı`) ile açık UPN aynı hesap için iki ayrı sayaçtır.
  Uç sınırı bind'dan **önce**, yazılan ada göre uygular; o anda kanonik adı öğrenmenin tek yolu bir dizin veya SQL araması
  olurdu (`users` `sAMAccountName` tutmaz, `IDirectoryCredentialVerifier` hesabı yalnız başarılı bind'da döndürür). Sözleşme
  bunu araması olmadan vermediği için kapatılmadı. Yalnız kaynağın `upnSuffixes`'inde etki alanının DNS adı varsa ve hesabın
  `sAMAccountName@dns-adı`'ı açık UPN'inden farklıysa geçerlidir (örtük adla bind başarılı olsa bile giriş tamamlanmaz:
  hesap `userPrincipalName` ile aranır; ama parola DC'ye gider ve `badPwdCount`'a sayılır). Sonuç, sayılarla: varsayılan
  `MaxFailuresPerUser = 3` ve `FailureWindow = 15 dk` ile saldırgan bir hesaba pencere başına 3 yerine **6** parola
  denemesi (saatte 12 yerine 24) yaptırabilir; iki düğümde her sayacın birer denemelik yarışıyla en çok **8**. AD kilitleme
  eşiği bunun üstünde olmalıdır: Windows varsayılanı 10 yeter; CIS'in 5'i için `MaxFailuresPerUser = 1` (iki düğümde en
  çok 4) seçilmelidir. Adres başına sınır (`MaxAttemptsPerClientAddress`, 5 dk'da 20, düğüm başına) ayrıca geçerlidir.
  Kapatmak için Core sözleşmesi başarısız bind'da çözümlenen hesabı döndürmeli ve sayaç hesaba göre de tutulmalıdır.
- OpenAPI (M1 entegrasyonunda kapandı): `SignInNegotiate` ve `SignInLdap` `api/openapi/yanki.v1.json`'da, yanıtları
  `SignInResponse`.
