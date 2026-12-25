# Yankı kimlik modülü — dizin (Active Directory)

Bu belge `server/src/Yanki.Identity/Directory/` alanını anlatır: AD kaynak yapılandırması, kullanıcı sync'i, giriş
yollarının kullandığı dizin araması (`IDirectoryUserResolver`), LDAP bind doğrulayıcısı (`IDirectoryCredentialVerifier`),
elle sync tetikleme (`IDirectorySyncTrigger`) ve `yanki doctor` `ad` kontrolü. Genel bakış: `docs/identity.md`; kararlar
ve güvenlik noktaları: `docs/m1-plan.md` §2, §4.

## Kaynak yapılandırması (`identity_sources.config`, tür `ActiveDirectory`)

Şemanın sahibi `ActiveDirectoryConfigHandler`'dır (`IIdentitySourceConfigHandler`). Admin API'nin yazdığı nesne:

```json
{
  "domain": "corp.example",
  "servers": ["dc1.corp.example", "dc2.corp.example"],
  "port": 636,
  "transport": "ldaps",
  "globalCatalog": false,
  "baseDn": "DC=corp,DC=example",
  "userFilter": "(department=*)",
  "upnSuffixes": ["corp.example"],
  "adminGroupDn": "CN=Yanki Admins,OU=Groups,DC=corp,DC=example",
  "bindUser": "svc-yanki@other.example",
  "bindPassword": "…",
  "syncIntervalMinutes": 15
}
```

| Alan | Zorunlu | Anlamı |
|---|---|---|
| `domain` | evet | Etki alanının/forest kökünün DNS adı. `servers` boşsa bağlanılan ad budur (DNS ile DC bulucu). |
| `servers` | hayır | Açık sunucu listesi (DNS adı veya IP). Bağlanılan sunucu **yalnız** buradan veya `domain`'den gelir. |
| `port` | hayır | Varsayılan: `ldaps` 636 (GC 3269), `negotiate` 389 (GC 3268). |
| `transport` | hayır | `ldaps` (varsayılan) veya `negotiate` (389 üzerinde imzalı + şifreli Negotiate bind). **Korumasız değer yoktur.** |
| `globalCatalog` | hayır | GC'den sync (çok etki alanlı forest). GC'den `accountExpires` okunmaz: süresi dolan hesap etkin kalır; kaynağı kurmadan önce "Eşleme kuralları"ndaki global catalog maddesine bakın. |
| `baseDn` | evet | Arama tabanı; sunucuya olduğu gibi gider, hiçbir yerde parçalardan birleştirilmez. |
| `userFilter` | hayır | Yöneticinin ek filtresi; kullanıcı filtresine VE'lenir. Tek, dengeli parantezli bir filtre olmalı. |
| `upnSuffixes` | hayır | LDAP girişini bu kaynağa yönlendiren UPN sonekleri (küçük harfe çevrilir). Boşsa kaynak LDAP girişinde kullanılmaz. |
| `adminGroupDn` | hayır | Üyeleri (iç içe gruplar dahil) `org_admin` olan grup (K9). |
| `bindUser` + `bindPassword` | hayır | Trust'sız forest'ın bağlanma hesabı (K6). Yoksa sync servis kimliğiyle (gMSA) Negotiate bind yapar. |
| `syncIntervalMinutes` | hayır | 5–1440; yoksa `DefaultSyncInterval` (15 dk). |

- Bilinmeyen alan reddedilir (yazım hatası sessizce yok sayılmaz).
- `bindPassword` yalnız yazılır: `ISecretProtector` ile korunur ve `bindPasswordProtected` (`dp1:` blob'u) olarak saklanır.
  Okuma (`Redact`) blob'u siler, yalnız `bindPasswordSet: true|false` döner. Güncellemede parola gönderilmezse eski blob
  yalnız `bindUser`, `domain`, `servers`, `port`, `transport` ve `globalCatalog` **aynı** kaldıysa taşınır; biri değişirse
  parola yeniden istenir (sırrı okuyamayan bir yazar kaynağı kendi sunucusuna çevirip parolayı oraya gönderttiremez). Girdide `bindPasswordProtected`
  kabul edilmez (başka bir blob'un yapıştırılması). Anahtar halkası yoksa sır düz metin olarak saklanmaz, istek reddedilir.

## Sync

- **Zamanlayıcı ve işçi** (`DirectorySyncWorker`, her düğümde): her `SchedulerInterval`'da (1 dk) her etkin AD kaynağının
  son sync raporuna bakar, aralık dolduysa `ad-sync` işini kuyruğa koyar; her `WorkerPollInterval`'da (10 sn) bir iş talep
  eder. Kuyruğun tekilleştirme anahtarı (`ad-sync:<kaynak>`) kaynak başına tek canlı iş bırakır; elle tetikleme
  (`IDirectorySyncTrigger`) aynı anahtarı kullanır ve bekleyen/çalışan işin kimliğini döndürür. Düğüm açılışında ilk
  bakış `StartDelay` (30 sn) sonradır.
- **Lider kilidi**: çalıştırma, kaynak başına `sp_getapplock` (`yanki-directory-sync:<kaynak>`, `Session` sahipli, bekleme
  yok) alır ve sync boyunca ayrı bir bağlantıda tutar; kilidi alamayan düğüm hiçbir şey yapmaz. Roller M2'ye kadar
  kapılanmadığı için her düğüm işçiyi çalıştırır; kilit bu yüzden şarttır.
- **Okuma**: sayfalı arama (RFC 2696, `PageSize` 500), filtre `(&(objectCategory=person)(objectClass=user)<userFilter>)`,
  öznitelikler `objectGUID`, `objectSid`, `userPrincipalName`, `displayName`, `givenName`, `sn`, `cn`, `mail`, `title`,
  `department`, `userAccountControl`, `accountExpires`. `sIDHistory` okunmaz. Her çalıştırma bütün hesapları yeniden okur
  (değişiklik numarası veya "değişmeyeni atla" süzgeci yoktur). Admin grubu üyeleri ayrı bir sayfalı aramayla,
  `(memberOf:1.2.840.113556.1.4.1941:=<grup>)` (LDAP_MATCHING_RULE_IN_CHAIN) ile çözülür.
- **Okuma yarıda kalırsa hiçbir şey değişmez**: uygulama yalnız tam bir okumadan sonra çalışır; dizin kesintisi kimseyi
  devre dışı bırakmaz. Başarısız çalıştırma (okuma, sır, yapılandırma, uygulama veya oturum iptali hatası) bir `failed`
  raporu yazar ve iş geri çekilmeyle (en çok 3 deneme) yeniden dener. Arama sonucu `Success` değilse (ör. `baseDn`
  sunucunun adlandırma bağlamı dışındayken dönen referral) okuma başarısızdır, boş okuma sayılmaz.
- **Uygulama**: tek bir işlemde, ev alanının yazma kilidi (`yanki-directory-write:<home_domain>`, `Transaction` sahipli)
  altında: kaynağın satırları ve diğer kaynakların ad/SID'leri okunur, `SyncPlanner` planı hesaplar, değişen satırlar
  geçici tabloya toplu kopyalanır ve **tek** `UPDATE` + tek `INSERT` ile yazılır (iki kullanıcının ad değiştokuşu tek
  deyimde geçerlidir), rapor aynı işlemde `audit_logs`'a girer. Girişteki tek kullanıcı tazelemesi aynı planlayıcıyı
  kullanır; önce kilitsiz okumalarla planlar ve yazılacak bir şey yoksa (girişlerin neredeyse hepsi) kilide hiç girmez,
  varsa kilidi alıp yeniden planlar. Kilit beklemesi tazelemede `SignInTimeout` ile sınırlıdır. Adlar
  `UQ(home_domain, user_name)` ile aynı kuralla, yani sütunun harmanlamasıyla (büyük/küçük harf ve genişlik duyarsız)
  karşılaştırılır: ad grupları SQL'de çıkarılır. Böylece çakışma her zaman bulunur, benzersiz indeks hatası olarak patlamaz.
- **Okuma sırasında tazelenen satırlar**: uygulama, okumanın başladığı andan sonra yazılmış (`updated_at`) satırı ne
  kaybolmuş sayar ne de üzerine yazar; o satır okumadan yenidir (okuma sürerken girişte oluşturulan yeni çalışan veya
  yeniden etkinleşen hesap). Bir sonraki sync onu normal okur. Karşılaştırma düğüm saatleriyle yapılır.

### Eşleme kuralları (`SyncPlanner`)

- Anahtar `objectGUID`'dir; `users.external_id` onun `D` biçimi, küçük harf. Taşınan, yeniden adlandırılan veya UPN'i
  değişen nesne aynı kullanıcıdır (aynı satır, aynı kimlik).
- **K8**: `user_name` küçük harfli UPN'dir (`ToLowerInvariant`), `upn` dizindeki yazımı saklar. UPN'siz hesap, 128
  karakterden uzun UPN, başka bir kullanıcının (başka kaynak, yerel kullanıcı, bu kaynağın dizinde artık olmayan bir
  satırı, aynı UPN'li ikinci bir nesne) elindeki ad veya SID **raporlanır**: yeni hesap oluşturulmaz, mevcut kullanıcı
  eski adını korur. Kırpma ve birleştirme yoktur. İki nesne aynı adı isterse adı zaten taşıyan kazanır, öyle biri yoksa
  ikisi de reddedilir.
- Dizinde devre dışı (`userAccountControl` ACCOUNTDISABLE), bitiş tarihi geçmiş (`accountExpires`) veya artık bulunmayan
  kullanıcı `Disabled` olur; yeniden etkinleşen veya bitiş tarihi ileri alınan `Active` olur. Dizinde devre dışı olup
  Yankı'da hiç olmamış hesap oluşturulmaz. `Deleted` satırlara dokunulmaz.
- **Bitiş tarihi** bir FILETIME'dır; `0` ve `0x7FFFFFFFFFFFFFFF` "hiç dolmaz" demektir. Tarih geçince AD hesapta hiçbir
  şeyi değiştirmez; bu yüzden değer her okumada (sync ve üç giriş yolu) düğümün saatiyle karşılaştırılır, o an veya
  öncesi dolmuş sayılır. Oturumlar tarihten sonraki ilk başarılı sync'te iptal edilir: kaynağın sync aralığı
  (varsayılan 15 dk) artı zamanlayıcının en çok bir dakikayı biraz aşan gecikmesi ve sync'in kendi süresi.
- **Global catalog `accountExpires` taşımaz**: `globalCatalog: true` olan kaynakta bitiş tarihi görülmez, süresi dolan
  hesap devre dışı bırakılana kadar etkin kalır; her sync bunu bir uyarıyla loglar (4110), `yanki doctor` `ad` satırı da
  uyarır. Ürün planının (`docs/plan-v1.md`) forest'ı global catalog'dan okuma yolu, tarih her etki alanının bir DC'sinden
  de okunana kadar (sonraki bir kilometre taşının işi) bu bedeli taşır. Bitiş tarihi
  kullanılacaksa **yeni kurulumda, ilk sync'ten önce** her etki alanı kendi DC'sinden (`globalCatalog: false`) ayrı kaynak
  olarak tanımlanır. Bir UPN soneki yalnız bir etkin kaynağa yazılabilir (iki kaynaktaysa o sonekle LDAP formu
  girişi reddedilir); aynı soneki paylaşan etki alanlarından bu yüzden yalnız biri LDAP formunu kullanabilir.
- **Sync edilmiş bir global catalog kaynağı sonradan bölünmez**: kullanıcı kaynağına bağlıdır ve yeni kaynağa taşınmaz.
  SID'si, ev alanı aynıysa adı da, eski kaynağın satırında kalır (satır veya kaynak devre dışı olsa da); yeni kaynak
  hesabı çakışma olarak raporlar ve oluşturmaz. Eski kaynak tek etki alanına daraltılırsa öbür etki alanlarının
  kullanıcıları kaybolmuş sayılır ve toplu kaybolma koruması durdurmazsa `Disabled` olur, giremez. Birden çok etki
  alanının kullanıcılarını taşıyan böyle bir kaynakta süresi dolan hesabın erişimini kesmenin tek yolu, hesabı dizinde
  elle devre dışı bırakmaktır.
- **Kilitlenmiş** hesap (`lockoutTime`) oturumlarını korur: kilit geçicidir ve yanlış parola yazan herkes başkasının
  hesabını kilitleyebilir.
- **Parolasının süresi dolmuş** hesap oturumlarını korur: kişi zaten yeniden giriş yapamaz, bunu dizin uygular.
- Oturum açma saatleri ve iş istasyonu kısıtları okunmaz.
- **Toplu kaybolma koruması**: etkin kullanıcıların `MaxVanishedPercent`'inden (%25) fazlası bir anda kaybolursa (yanlış
  `baseDn`/`userFilter` tam böyle görünür; kaynakta en az `VanishGuardMinimumUsers` = 20 etkin kullanıcı varsa) hiçbiri
  devre dışı bırakılmaz, rapora `vanish_guard` hatası yazılır; diğer değişiklikler uygulanır.
- **K9**: `is_org_admin` her sync'te ve her girişte admin grubu üyeliğinden yeniden hesaplanır; `is_org_admin_granted`'a
  (acil durum CLI'ı) sync dokunmaz. Yalnız kaynağın kendi kullanıcı nesneleri sayılır: başka forest'tan gelen üyeler
  (foreign security principal) kullanıcı filtresine uymaz.
- Bilgi alanları (`display_name` 256, `title`, `department` 128) sütuna sığacak kadar kırpılır; 320 karakterden uzun
  `mail` yazılmaz.

### Oturum iptali

Her çalıştırmadan sonra, kaynağın etkin olmayan ve hâlâ canlı oturumu olan her kullanıcısı için
`ISessionRevoker.RevokeUserSessionsAsync(..., UserDisabled)` çağrılır (`sessions` üzerinde tek sorgu). Bir iptal
başarısız olursa iş başarısız sayılır ve bir sonraki çalıştırma aynı kullanıcıları yeniden bulur; iptal kaybolmaz.
`ISessionRevoker` (m1-sessions) ilk gerektiğinde çözülür: o alan kayıtlı değilken düğüm yine açılır, iptal gereken sync
başarısız olur.

### Sync raporu

`audit_logs` satırı: `action = directory.sync`, `target_type = identity_source`, `target_id = <kaynak kimliği>`,
aktör yok (sistem). `data`:

```json
{"status":"completed_with_errors","startedAt":"…","durationMs":812,"seen":5120,"created":3,"updated":17,
 "unchanged":5100,"disabled":2,"vanished":1,"reenabled":0,"skippedDisabled":40,"skippedEntries":0,"withoutExpiry":0,
 "adminMembers":4,"errorCount":1,"errors":[{"kind":"name_collision","objectGuid":"…","conflictingUserId":"…"}],"errorsTruncated":false}
```

`status`: `succeeded`, `completed_with_errors` veya `failed` (o zaman yalnız `failure` metni). Hata türleri:
`missing_upn`, `upn_too_long`, `name_collision`, `sid_collision`, `vanish_guard`. Rapor kişisel veri taşımaz (UPN, ad
yok); nesne `objectGUID`'iyle, çakışan kullanıcı Yankı kimliğiyle gösterilir. En çok `ReportErrorLimit` (200) hata
satırı tutulur, sayılar her zaman tamdır. `withoutExpiry`, `accountExpires`'sız okunan hesapların sayısıdır. Zamanlayıcı da bu satıra bakar (son rapor + aralık).

## Giriş yollarının kullandığı arama

- **`FindBySidAsync`** (Negotiate): SID metni katı biçimde ayrıştırılır, ikili biçime çevrilip `objectSid` filtresine
  kaçışlı girer. Önce SQL; kullanıcı biliniyorsa kendi kaynağında, bilinmiyorsa tüm etkin AD kaynaklarında aranır ve
  satır tek kullanıcılık planla tazelenir (sync'ten önce gelen yeni çalışan, devre dışı bırakılmış veya süresi dolmuş
  hesap, admin grubu).
  Dizine ulaşılamazsa bilinen kullanıcı SQL'den döner; kendi kaynağı yanıt verip hesabı bulamazsa (silinmiş veya
  `baseDn`/`userFilter` dışına taşınmış) kullanıcı `Disabled` döner ve oturumları iptal edilir (satırı sync yazar,
  toplu kaybolma koruması orada geçerlidir); bilinmeyen kullanıcı geçici hatadır
  (`DirectoryUnavailableException`); hiçbir kaynakta yoksa `null`. Yalnız birincil SID eşlenir.
- **`FindByExternalIdAsync`** (OIDC): AD kaynağında `external_id` `objectGUID`'dir (her GUID biçimi kabul edilir) ve aynı
  tazeleme yapılır; diğer türlerde yalnız SQL okunur.
- Tazeleme sonucunda kullanıcı etkin değilse oturumları iptal edilir. Bütün dizin kısmı `SignInTimeout` (10 sn) ile
  sınırlıdır.

## LDAP bind doğrulayıcısı (`IDirectoryCredentialVerifier`)

1. Boş parola **hiçbir şeye bağlanmadan** `InvalidCredentials` döner (boş parolalı bind anonim bind'dır ve "başarılı"
   döner). `LdapCredential.Account` boş parolayı ifade bile edemez; bağlayıcı bir kez daha denetler.
2. UPN `kullanıcı@sonek` biçiminde olmalı; sonek geçerli bir DNS adı olmalı (`:` veya boşluk içeren sonek, yani
   "sunucu:port" gibi bir girdi reddedilir).
3. Sonek tam olarak **bir** etkin AD kaynağının `upnSuffixes`'inde olmalı; yoksa `UnknownSource` ve hiçbir sunucuya
   gidilmez. Birden çok kaynak aynı soneki taşırsa giriş reddedilir ve hata loglanır.
4. Bind kullanıcının kendi kimliğiyle, kaynağın yapılandırılmış sunucularına yapılır: LDAPS'te TLS üzerinde basit bind,
   `negotiate`'te imzalı ve şifreli Negotiate bind. Referral izlenmez; her çağrı zaman aşımlıdır.
5. AD'nin `data xxx` alt kodu duruma çevrilir: 52e/525 → `InvalidCredentials`, 533/701 → `AccountDisabled`, 775 →
   `AccountLocked`, 532/773 → `PasswordExpired`; ulaşılamayan/meşgul/zaman aşımı → `SourceUnavailable`.
6. Bind'dan sonra hesap kullanıcının kendi bağlantısıyla okunur; kaynağın `baseDn`/`userFilter`'ı dışındaysa
   `InvalidCredentials`, devre dışı veya süresi dolmuşsa `AccountDisabled`. Admin grubu aynı bağlantıyla denetlenir,
   satır tek kullanıcılık planla tazelenir (K8 çakışması veya uzun UPN → `InvalidCredentials`, nedeni logda
   `objectGUID` ile).

Ayrımlar yalnız sunucu logu ve audit içindir; uç (m1-signin-windows) istemciye tek tip yanıt verir ve hız sınırını uygular.

## LDAP dikişi

Tel erişimi tek bir dar arayüzün arkasındadır: `ILdapConnector.ConnectAsync(plan, credential)` ve
`ILdapConnection.SearchPageAsync(search, cookie)`. Filtre dikişten metin olarak değil **ağaç** (`LdapFilter`) olarak
geçer: gerçek uygulama `ToString()`'i (RFC 4515 kaçışlı) gönderir, testlerdeki sahte dizin ağacı değerlendirir. Sayfalama,
eşleme, sync, yeniden adlandırma, iç içe grup ve çakışma kodu dikişin üstündedir ve sahte dizinle sınanır.
`ProtocolsLdapConnector` (`System.DirectoryServices.Protocols`) yalnız planı uygular (protokol 3, `ReferralChasing =
None`, LDAPS veya imza + şifreleme, `AutoBind = false`, bağlantı ve istek zaman aşımı), bind eder ve tek sayfa ister;
LDAPS sunucu sertifikası Windows'un güven deposuyla doğrulanır.

Her değer filtreye `LdapFilter` yaprağından girer (`*`, `(`, `)`, `\`, NUL ve ASCII dışı her bayt `\xx`); ikili değerler
(`objectGUID`, `objectSid`) bayt bayt kaçışlıdır; grup DN'i de bir değer olarak kaçışlanır. DN birleştirme yoktur.

## `yanki doctor` `ad`

Her etkin AD kaynağı için sync kimliğiyle bağlanır, dizinli tek bir arama yapar ve son sync raporunu gösterir. Ayrıntı
satırı kaynak adı başına: `bind and search ok in 35 ms; last sync succeeded (0 errors) 4 min ago`. Bağlanamayan veya
arayamayan kaynak → Error; son sync başarısız ya da hatalıysa → Warning; etkin AD kaynağı yoksa → Ok.

Hesapların bitiş tarihi görülmüyorsa da → Warning (çıkış kodunu değiştirmez); kaynağın satırı nedenini, özet satırı kaynak
sayısını (`1 without account end dates`) söyler: `globalCatalog: true` olan etkin kaynakta her zaman ("Eşleme kuralları",
global catalog maddesi), diğerlerinde son sync `accountExpires`'sız hesap okuduysa (`withoutExpiry` > 0; bir DC'de bu, sync
hesabının özniteliği okuyamadığı anlamına gelir).

## Yapılandırma (`Yanki:Identity:Directory`, `DirectoryOptions`)

| Ayar | Varsayılan | |
|---|---|---|
| `SyncEnabled` | `true` | Zamanlayıcı ve işçi bu düğümde çalışır. |
| `DefaultSyncInterval` | 15 dk | Kaynak aralık belirtmezse. |
| `StartDelay` / `WorkerPollInterval` / `SchedulerInterval` | 30 sn / 10 sn / 1 dk | |
| `PageSize` | 500 | AD'nin `MaxPageSize`'ı 1000. |
| `OperationTimeout` | 30 sn | Tek bind veya tek sayfa. |
| `SignInTimeout` | 10 sn | Bir girişin tüm dizin kısmı. |
| `SyncTimeout` | 30 dk | Bir sync çalıştırması. |
| `StaleJobTimeout` | 1 sa | Düğümü ölen işin kuyruğa geri dönmesi (`RequeueStaleAsync`). |
| `WriteLockTimeout` | 30 sn | Ev alanı yazma kilidi. |
| `MaxVanishedPercent` / `VanishGuardMinimumUsers` | 25 / 20 | Toplu kaybolma koruması. |
| `ReportErrorLimit` | 200 | |

## Loglama

Parola, bind kimlik bilgisi, sır blob'u, UPN, ad ve e-posta loglanmaz. Loglarda kaynak kimliği, `objectGUID`, Yankı
kullanıcı kimliği, sayılar ve LDAP sonuç kodu/alt kodu bulunur; AD'nin tanı metni (`DSID-…`) tutulmaz.

## Laboratuvarda doğrulanacaklar

1. Tek etki alanının tam sync'i: rapordaki sayılar ve süre; ikinci çalıştırmada `updated = 0`.
2. AD'de bir kullanıcıyı devre dışı bırak → sonraki sync'te `Disabled`, açık WS'i ≤1 sn'de düşer (m1-sessions ile).
3. İç içe grupla `org_admin`; gruptan çıkarınca sonraki sync'te düşer.
4. LDAPS (636) ve `negotiate` (389) ile bind: Wireshark'ta 389 trafiğinin şifreli olduğu; `ReferralChasing = None` ile
   başka etki alanına referral izlenmediği; LDAPS sunucu sertifikasının güvenilmeyen bir CA ile reddedildiği.
5. Yanlış parola, devre dışı, kilitli, süresi dolmuş parola için `data` alt kodlarının beklenen duruma çevrildiği
   (özellikle Negotiate bind'da alt kodun gelip gelmediği).
6. `yanki doctor` `ad` satırı.
7. GC (3268/3269) üzerinden sync'te `memberOf` yalnız evrensel grupları taşır: GC ile admin grubu evrensel olmalı.
