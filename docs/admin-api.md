# Yankı kimlik yönetimi API'si ve yetkilendirme (M1)

Bu belge `m1-admin` paketinin parçalarını anlatır: tek yetki karar noktası `IAuthz`, `/api/v1/admin` altındaki kimlik
kaynağı ve oturum uçları, acil durum CLI'ı `yanki admin`, ilk kaynağın CLI'ı `yanki identity-source add` ve OpenAPI belgesi. Genel bakış: `docs/identity.md`; kararlar:
`docs/m1-plan.md` §2 (özellikle K6, K8, K9). Yönetim arayüzü M3'tedir; M1 yalnız REST ve CLI verir.

## Yetkilendirme (`IAuthz`)

- Tek sınıf: `Yanki.Identity.Authorization.Authz`. **Varsayılan ret**: ilkesi (principal) olmayan istek, hiçbir rolün
  vermediği bir eylem (ileride `AuthzAction`'a eklenen bir değer dahil) ve aşağıdaki iki koşulu sağlamayan kullanıcı reddedilir.
- M1'de anlamı olan tek rol `org_admin`'dir ve `AuthzAction`'daki beş eylemin hepsini tutar. `team_owner`/`conv_*` (M2/M3)
  kendi kaynak bazlı denetimlerini bu sınıfa ekler; org_admin kümesi kendiliğinden genişlemez.
- `org_admin` iki kaynağın **ikisini birden** ister:
  1. oturumun bayrağı `SessionPrincipal.IsOrgAdmin` (oturum doğrulanırken belirlenir),
  2. kullanıcının o anki satırı: `state = Active` ve (`is_org_admin` veya `is_org_admin_granted`), tek bir birincil anahtar
     aramasıyla (`SqlOrgAdminLookup`).
  Böylece sync'in admin grubundan düşürdüğü, CLI ile yetkisi kaldırılan veya devre dışı bırakılan kullanıcı bir sonraki
  yönetim isteğinde reddedilir; önbellekteki ilkenin süresini beklemez. Yeni yetki verilen kullanıcı ise yeni bir oturum
  (veya oturum ilkesinin tazelenmesi) gerekir. Admin istekleri seyrek olduğundan ek okuma ucuzdur. Arama hata verirse
  istek 500 ile düşer, asla izin verilmez.
- Uçlar rolü `RequireAuthz(AuthzAction)` ile ister. Bu, `RequireSession()` ile oturum politikasını ve eyleme özgü
  `yanki.authz.<n>` politikasını ekler; politikayı `AuthzRequirementHandler` `IAuthz` ile karşılar. Denetim yetkilendirme
  ara katmanında, **gövde bağlanmadan önce** yapılır: oturumsuz istek 401, rolsüz istek ne gönderirse göndersin 403 alır.
- Grup ayrıca eylemi belirtilmeden eşlenen her ucu 403 ile reddeder (`AuthzActionMetadata` yoksa); unutulan bir
  `RequireAuthz` açık kapı değil, kapalı kapıdır. `AdminAuthorizationTests` eşlenen her admin ucunun oturum ve eylem
  istediğini ve testte listelendiğini denetler.

## Uçlar

Hepsi oturum ister (Bearer veya çerez; çerezle gelen durum değiştiren isteklerde Origin denetimi oturum işleyicisindedir,
m1-sessions). Hata yanıtları `application/problem+json`'dır.

| Yöntem ve yol | Eylem | Yanıtlar |
|---|---|---|
| `GET /api/v1/admin/identity-sources` | `IdentitySourcesRead` | 200 liste |
| `GET /api/v1/admin/identity-sources/{id}` | `IdentitySourcesRead` | 200, 404 |
| `POST /api/v1/admin/identity-sources` | `IdentitySourcesWrite` | 201 + `Location`, 400, 409 (ad çakışması) |
| `PUT /api/v1/admin/identity-sources/{id}` | `IdentitySourcesWrite` | 200, 400, 404, 409 (eşzamanlı değişiklik / ad çakışması) |
| `DELETE /api/v1/admin/identity-sources/{id}` | `IdentitySourcesWrite` | 204, 404, 409 (kaynağın kullanıcıları var) |
| `POST /api/v1/admin/identity-sources/{id}/sync` | `DirectorySyncTrigger` | 202 `{ jobId }`, 404 |
| `GET /api/v1/admin/users/{userId}/sessions` | `SessionsRead` | 200 etkin oturumlar (yeniden eskiye, en çok `SessionListLimit`), 404 |
| `DELETE /api/v1/admin/users/{userId}/sessions` | `SessionsRevoke` | 200 `{ revoked }`, 404 |
| `DELETE /api/v1/admin/sessions/{sessionId}` | `SessionsRevoke` | 204 (zaten iptal edilmişse de), 404 |

Her uç oturumsuz isteğe 401, yetkisiz isteğe 403 döner. Tür ve kimlik yöntemi JSON'da kebab-case dizedir
(`active-directory`, `ldap-bind`); sayı kabul edilmez.

### Kimlik kaynakları

- `config` türe özgüdür ve iki yönde de türün `IIdentitySourceConfigHandler`'ından geçer (AD: m1-directory, OIDC: m1-oidc).
  Yazarken `PrepareAsync` doğrular ve sırları `ISecretProtector` ile korur; okurken `Redact` sırları çıkarır (bir alan
  sırrın ayarlı olduğunu söyleyebilir, ne olduğunu asla). Bir tür için birden çok işleyici kayıtlıysa son kayıt kazanır.
- **Sırlar yazılabilir, asla okunamaz.** Hiçbir yanıt saklanan `config`'i olduğu gibi döndürmez. İşleyicisi kurulu olmayan
  türün `config`'i yanıtta `null`'dır (hangi alanın sır olduğunu bilen yoktur) ve o kaynak güncellenemez.
- Güncelleme (`PUT`) yapılandırmanın tamamını alır (okunanın düzenlenmiş hali). Gönderilmeyen sır saklanan değerini korur.
  Tür ve `homeDomain` oluşturulduktan sonra değişmez (kaynağın kullanıcıları o etki alanındadır).
- Sır koruma bir DC'ye gidebildiği için (DPAPI-NG) `PrepareAsync` işlem dışında çalışır; güncelleme yalnız satır okunduğu
  gibi duruyorsa uygulanır, yoksa 409 döner. Böylece eşzamanlı bir değişiklik (ve onun taşıdığı sır) sessizce ezilmez.
- Kaynağın kullanıcıları varken silme 409'dur (`users` → `identity_sources` FK'si); kaynak devre dışı bırakılır.
- Bir kaynağı devre dışı bırakmak bugün mevcut oturumları iptal etmez; gerekiyorsa kullanıcı oturumları ayrıca iptal edilir.

### Elle sync ve oturumlar

- Sync `IDirectorySyncTrigger.RequestSyncAsync` (m1-directory) ile kuyruğa girer; bekleyen veya çalışan bir iş varsa aynı
  iş kimliği döner. Tetikleyici kaynağı tanımıyorsa (`KeyNotFoundException`) 404.
- İptal `ISessionRevoker` (m1-sessions) ile, neden `Administrator` olarak yapılır; WS bağlantılarının 1 sn içinde düşmesi o
  sözleşmenin parçasıdır. Listeleme `sessions`'ı doğrudan okur (iptal edilmemiş ve süresi dolmamış oturumlar; token özeti
  hiçbir zaman dönmez).

## İşlem ve audit

- Her yazma `audit_logs`'a bir satır bırakır. Admin API'nin kendi yaptığı değişikliklerde (kimlik kaynağı, `yanki admin`)
  satır **değişiklikle aynı işlemdedir**; değişiklik olmadan satır, satır olmadan değişiklik olmaz. İptal ve sync tetiklemede
  satır değişiklikten **hemen sonra** yazılır (aşağıda). Hiçbir şeyi değiştirmeyen çağrı (zaten iptal edilmiş oturum, iptal
  edilecek oturumu olmayan kullanıcı,
  zaten verilmiş yetki) satır yazmaz. Reddedilen (401/403) istek hiçbir şeyi değiştirmez.
- Satır kimlik taşır, ad taşımaz: `actor_id` = oturumun kullanıcısı (CLI için `null`), `actor_name` her zaman `null`,
  `target_id` = kaynak/oturum/kullanıcı kimliği, `ip_address` = isteğin istemci adresi (forwarded headers sonrası). `data`
  yalnız kimlikleri, sayıları ve kaynak adı/etki alanı gibi operatör değerlerini taşır; `config`, sır, UPN veya kişi adı yazılmaz.
- Eylem adları: `identity_source.create|update|delete|sync`, `session.revoke`, `user.sessions.revoke`,
  `user.org_admin.grant|ungrant`. CLI'dan gelen satırın `data`'sı ayrıca `"via":"cli"` ve `"operatorSid"` taşır.
- Kimlik kaynağı yazmaları kendi `SqlTransaction`'ında yapılır. İptal ve sync tetikleme değişikliğini başka bir alanın Core
  sözleşmesi (`ISessionRevoker`, `IDirectorySyncTrigger`) kendi deyiminde/işleminde yapar ve commit eder; admin API audit
  satırını sözleşme döndükten hemen sonra yazar (değişiklikten sonra audit). Ayrıntı ve gerekçe aşağıda.

### Plandan sapma: iptal ve sync tetiklemede audit aynı işlemde değil (`docs/m1-plan.md` §4)

`docs/m1-plan.md` §4 "Admin/RBAC" maddesi "audit satırı aynı işlemde" der. Üç uçta bu kural **tutulmaz**:
`DELETE /sessions/{sessionId}`, `DELETE /users/{userId}/sessions` ve `POST /identity-sources/{id}/sync`. M1 entegrasyonunda
karar verildi (Core sözleşmesi değişmeden tutulamaz):

- İptal edici (`SqlSessionStore.RevokeCoreAsync`) bağlantısını ortam işleminin **dışında** açar ve hemen kendi başına
  commit eder. Bu K4'ün gereğidir: `revoked_at` damgası ile commit arasındaki her bekleme diğer düğümlerin yoklama
  penceresini kaçırtır; bu yüzden iptalin UPDATE'i audit satırı yazılırken commit'siz tutulamaz ve iptal edicinin
  satırlarında kilit tutan bir çağıran işlemi onu komut zaman aşımına kadar bekletir (`docs/identity-sessions.md`).
  Sync tetikleyicisi de `jobs` satırını kendi bağlantısında yazar. Ortam `TransactionScope`'u ayrıca async açılan ikinci
  havuz bağlantısıyla dağıtık işleme yükselir (.NET reddeder).
- Kuralı tutmanın tek yolu sözleşmenin audit kaydını (veya bir `SqlTransaction`'ı) alıp kendi işleminde yazmasıdır; bu
  `Yanki.Core` sözleşme değişikliğidir ve M1 entegrasyonunun kapsamı dışındadır.

Hata biçimi (kesin):
- Değişiklik commit edildikten sonra uç önce değişikliği kimlikleriyle Information düzeyinde loglar (oturum, kullanıcı,
  sayı veya iş kimliği ve yönetici kimliği), sonra audit satırını isteğin iptal belirteci **olmadan** yazar (istemcinin
  kopması satırı atlatmaz).
- Yazma herhangi bir istisnayla düşerse `SessionAdmin` bunu **Error** düzeyinde eylem adı, hedef türü, hedef kimliği ve
  yönetici kimliğiyle loglar ve istisnayı yükseltir; istek 500 döner, değişiklik kalır. Satırsız değişiklik hiçbir zaman
  sessiz değildir (`SessionAdminTests`: audit yazımı veritabanında reddedildiğinde iptal kalır, yanıt 500, Error satırı
  kimlikleri taşır).
- Kalan boşluk: süreç commit ile audit yazımı arasında ölürse satır da log satırı da olmayabilir (Information satırı
  logun boşaltılmasına bağlıdır). İptalin yeniden denenmesi bir şey değiştirmez ve satır yazmaz; sync'in yeniden denenmesi
  aynı iş kimliğini döndürür ve satırı yazar.

## `yanki admin` (K9)

```
yanki admin grant <upn>     # acil durum org_admin'i ver
yanki admin revoke <upn>    # 'grant' ile verileni kaldır
```

- Yalnız **yükseltilmiş yerel yönetici** (UAC ile filtrelenmiş belirteç reddedilir); Windows dışında çalışmaz. Komut
  düğümün yapılandırmasıyla (`--config`, `--data-dir`, `--set`) SQL'e bağlanır; SQL'e erişim yetkisi komutu çalıştıran
  hesabındır.
- Kullanıcı `users.user_name` = küçük harfli UPN (K8) ile bulunur; kullanıcı yoksa (henüz sync edilmemiş, hiç giriş
  yapmamış) komut hata verir. Ad birden çok `home_domain`'de varsa hiçbir şey değişmez.
- Yalnız `users.is_org_admin_granted` değişir. Dizinden türetilen `is_org_admin`'e dokunulmaz ve sync de
  `is_org_admin_granted`'e dokunmaz (m1-directory); grup üyeliği bulunmayan bir sync yetkiyi silmez. `revoke` yalnız CLI
  yetkisini kaldırır; grup yetkisi AD'de yönetilir (komut bunu söyler).
- Değişiklik ve audit satırı (`actor_id = null`, `data = {"via":"cli","operatorSid":"S-1-5-..."}`; hesap adı değil SID)
  aynı işlemdedir. Yetki yeni doğrulanan oturumlarda geçerlidir; kaldırma `Authz`'ın veritabanı denetimi sayesinde hemen
  etkilidir.

## `yanki identity-source add` (ilk kaynak)

```
yanki identity-source add --file <yol | -> --data-dir <DataDir>
```

- Yeni kurulumda admin API'sini kullanacak org_admin yoktur (org_admin bir kullanıcıdır, kullanıcı bir kaynaktan gelir);
  ilk kaynak bu komutla, SQL yazmadan eklenir. Yalnız `add` vardır; sonraki her değişiklik admin API'siyledir.
- Belge `POST /api/v1/admin/identity-sources` gövdesinin aynısıdır (`-` standart girdiden okur, en çok 64 KiB). Dosya da
  standart girdi de konsol kod sayfasından bağımsız **UTF-8** okunur (BOM'a uyulur); Windows PowerShell 5.1 borudan ASCII
  gönderdiği için orada önce `$OutputEncoding = [Text.UTF8Encoding]::new($false)` gerekir, yoksa Türkçe karakterli bir
  belge `--file <yol>` ile verilir (`docs/operations.md` 11.3). HTTP
  API'sinin JSON seçenekleriyle okunur ve **aynı koddan** geçer (`IdentitySourceBootstrap` → `IdentitySourceAdmin.CreateAsync`):
  aynı doğrulama, türün işleyicisiyle aynı sır koruması (anahtar halkası), aynı ad çakışması kuralı, aynı audit eylemi
  `identity_source.create` (`actor_id = null`, `data` ayrıca `"via":"cli","operatorSid":"S-1-5-..."`), değişiklik ve satır
  aynı işlemde.
- Yalnız **yükseltilmiş yerel yönetici** (`yanki admin` ile aynı denetim). Sır içeren bir belge için komutu çalıştıran hesap
  düğümün anahtar halkasını kullanabilmelidir (`LOCAL=machine`: o makinede yönetici; `SID=<grup>`: grubun üyesi); ilk AD
  kaynağı servis kimliğiyle bağlandığından genellikle sır taşımaz.
- Çıkış kodları: 0 eklendi; 1 reddedildi (yetki yok, okunamayan/boş/büyük belge, geçersiz belge, ad çakışması). Hata
  iletileri admin API'sinin alan hatalarıdır; belge, sır ve JSON ayrıştırma iletisi yazdırılmaz (yalnız konumu).
- Çalışan düğüm yeni kaynağı ayrıca bir şey yapmadan alır: zamanlayıcısı her `SchedulerInterval`'de (1 dk) etkin AD
  kaynaklarını okur, raporu olmayan kaynak hemen sıraya girer. Ölçülen bekleme `docs/operations.md` 11.3'tedir.

## OpenAPI

- Build sırasında üretim yoktur, yeni paket ve proje dosyası değişikliği yoktur. Development'taki düğüm belgeyi
  `/openapi/v1.json`'da sunar (host'un `AddOpenApi`/`MapOpenApi`'si).
- Commit'li kopya `api/openapi/yanki.v1.json`'dır. `OpenApiDocumentTests` host'u Development'ta açar, belgeyi çeker ve bu
  dosyayla karşılaştırır (girintili, LF, `servers` olmadan; açıklamalardaki satır sonları LF'ye çevrilir).
- Bilinçli bir API değişikliğinden sonra yeniden üretmek için:
  ```bash
  cd server && YANKI_UPDATE_OPENAPI=1 dotnet test tests/Yanki.IntegrationTests --filter "FullyQualifiedName~OpenApiDocumentTests"
  ```
  Farkı gözden geçirip commit'leyin. Belge tüm düğümün uçlarını içerir; başka bir paketin uçları merge edildiğinde de
  yeniden üretilir.

## Yapılandırma (`Yanki:Identity:Admin`)

| Anahtar | Varsayılan | Anlamı |
|---|---|---|
| `SessionListLimit` | 200 (1–1000) | `GET .../users/{userId}/sessions`'ın döndürdüğü en çok oturum |

## Loglama

Yönetim eylemleri yalnız kimliklerle loglanır (eylem, hedef kimliği, aktör kullanıcı kimliği). `config`, sır, korunan
blob, UPN, ad ve istemci adresi loglanmaz; istemci adresi yalnız audit satırındadır.
