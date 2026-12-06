# Yankı yönetim API'si ve yetkilendirme (M1, M3)

M3'ün admin paneli uçları aşağıda "Admin paneli uçları (M3)" bölümündedir (`m3-admin-api`). Bu belge önce `m1-admin` paketinin
parçalarını anlatır: tek yetki karar noktası `IAuthz`, `/api/v1/admin` altındaki kimlik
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

## Admin paneli uçları (M3)

Admin paneli v1'in sunucu yanıdır (`docs/m3-plan.md` K10, K11 (a), T11, T12; paket `m3-admin-api`). Yolların, sorgu
parametrelerinin ve yanıtların biçimini `api/openapi/yanki.v1.json` dondurur (`docs/protocol.md` bu uçları anlatmaz); bu
bölüm her ucun ne için olduğunu, sınırlarını ve **bilerek döndürmediğini** yazar. Kod: `server/src/Yanki.Server/Endpoints/Admin/`
(`AdminM3Endpoints.cs` gövdeler, `AdminM3Http.cs` ayrıştırma, imleç ve eşleme). Veri başka paketlerin arayüzlerinden gelir; uçlar
SQL'e kendileri gitmez.

| Arayüz | Uygulayan | Uçlar |
|---|---|---|
| `IClusterNodeRegistry` | M0 (`SqlClusterNodeRegistry`) | düğümler |
| `ISearchNodeStatusStore` | `m3-search-node` | arama indeksi durumu |
| `IOperationsReader` | `m3-ops` | metrikler, istemci hataları, kayıp denetimi, denetim kaydı, işler |
| `ITeamModeration` | `m3-teams` (üye listesi ve adresli aktör: `m3-admin-followups`) | takım ve kanal listesi, takımın ve açık kanalın üye listesi, kanal arşivi, üye çıkarma, sahip atama |
| `IChatCommands.RemoveAsOrgAdminAsync` | `m3-chat` | mesaj kaldırma |

### Yetki ve yanıt sırası

- Her uç oturum ve bir `AuthzAction` ister (`RequireAuthz`); denetim yetkilendirme ara katmanında, gövde okunmadan ve hiçbir
  arayüz çağrılmadan önce yapılır: oturumsuz istek `401`, eylemi olmayan kullanıcı `403`. M3'ün bütün eylemlerini yalnız
  `org_admin` tutar (oturum bayrağı ve veritabanındaki satır birlikte, yukarıdaki "Yetkilendirme"). Eylemi belirtilmemiş bir uç
  grubun süzgecinde `403` alır. Testler: `AdminM3EndpointTests` (SQL'siz, on altı uç: `401`, iki çeşit yetkisiz kullanıcıya `403`
  ve hiçbir arayüzün çağrılmadığı, yöneticiye `200`) ve SQL'li `AdminAuthorizationTests` (bütün admin uçları).
- Yetkiden sonraki sıra her uçta aynıdır: sorgu ve gövde biçimi → `400`; yoldaki kimlik → `404` (bozuk kimlik, olmayan hedef ve
  bilinmeyen kullanıcı tek yanıttır); arayüzün uygulaması bu derlemede kayıtlı değilse ya da kayıtlı olup çağrılan üyeyi henüz
  yazmamışsa (arayüzün varsayılan gövdesi `NotSupportedException` atar; örneğin M2'nin `ChatCommands`'ı `m3-chat`'e kadar
  `RemoveAsOrgAdminAsync`'i yazmaz) `501 not_implemented` ve bir Warning satırı (3903, yalnız yol şablonu) (geçiş dönemi için:
  dalga 1 birleşince her üye yazılmıştır); okuma ya da yazma; geçici arka uç hatası → `503` (hız sınırlı Warning satırı).
- Hata gövdesi M1'deki gibi RFC 9457 `application/problem+json`'dır. `detail` yalnız sabit İngilizce metindir (hangi parametrenin
  yanlış olduğu); hiçbir zaman bir kimlik, ad ya da depodan okunan bir değer taşımaz.
- Özellik düzeyi (P19 (b)) yalnız düğümün duyurduğunu kapılar; bu uçlar hiçbir isteği özellik düzeyi yüzünden reddetmez.

### Sayfalama ve sınırlar

- Sayfalı listeler `limit` ve opak `cursor` alır, sonraki sayfa varsa `nextCursor` döner (M3'ün liste kuralı, `docs/protocol.md`
  "Sayfalama"). İmleç dolgusuz base64url'dir, en çok 1.024 karakter; içinde listenin türü vardır, başka bir listenin ya da bozuk
  imleç `400`'dür. İmleç yetki taşımaz; yalnız sıradaki yeri söyler.
- Zaman parametreleri RFC 3339'dur ve `Z` ya da ofset taşımalıdır (`2026-11-30T08:00:00Z`); ofsetsiz zaman `400`'dür. Metriklerde
  pencere `[from, to)`'dur: ikisi de yoksa son 24 saat, yalnız `from` varsa ondan 24 saat (en geç şimdi), yalnız `to` varsa ondan
  önceki 24 saat; `from < to` ve pencere en çok 31 gündür (saklama 30 gün, K11 (c)).

| Uç | Sınır |
|---|---|
| istemci hataları, denetim kaydı, işler, kayıp denetimi | `limit` 1–500, varsayılan 100 |
| takımlar, bir takımın kanalları | `limit` 1–200, varsayılan 100 (kanal listesinin sayıları P5'tir) |
| bir takımın ya da açık kanalın üyeleri | `limit` 1–1.000, varsayılan 500 (üyelere açık takım üye listesinin sayıları) |
| metrikler | `name` 1–20 ad, her biri en çok 64 karakter; `limit` 1–10.000 satır, varsayılan 1.000; sayfa imleci yoktur (aşağıda) |
| metrik adları | pencere metriklerdeki gibi; adlar kapalı kümelerden gelir, liste küçüktür |
| düğümler, arama durumu | sayfasız: kümenin düğüm sayısıyla sınırlıdır |


### Uçlar

Hepsi `/api/v1/admin` altındadır. Yanıtlarda zaman RFC 3339 `Z`'dir; int64 sayaçlar (belge sayısı, imleç, satır sayısı, `rev`)
sohbet API'sindeki gibi dizgedir.

| Yöntem ve yol | Eylem | Ne için | Bilerek döndürmediği |
|---|---|---|---|
| `GET /nodes` | `NodesRead` | Canlı düğümler (son 15 sn içinde nabız atan; mesh'siz tek düğüm dahil her düğüm kendi nabzını atar): kimlik, makine adı (`Yanki:Cluster:MeshListenAddress` verildiyse o adres), sürüm, roller, başlama ve son görülme | gRPC portu, yapılandırma |
| `GET /search/status` | `SearchStatusRead` | Her arama düğümünün indeksi: hazır mı, belge sayısı, besleme imleçleri, gecikme, boyut, son yeniden kurma | indeks içeriği |
| `GET /metrics?name=…&from=&to=&limit=` | `MetricsRead` | Adı verilen serilerin dakikalık satırları (`metrics_1m`), kova sonra düğüm sırasıyla | — |
| `GET /metrics/names?from=&to=` | `MetricsRead` | Pencerede satırı olan seri adları (panelin seçicisi) | — |
| `GET /client-errors?kind=&from=&to=&limit=&cursor=` | `ClientErrorsRead` | İstemci hata raporları, alınma zamanına göre yeniden eskiye; `kind` alımın kapalı kümesinden (`ClientErrorKinds`), `from`/`to` alınma zamanı | Rapor alımda ayıklanmıştır (belirteç, gövde, kişisel veri saklanmaz, T11); uç ayrıca bir şey eklemez |
| `GET /loss-audit?day=YYYY-MM-DD&limit=&cursor=` | `LossAuditRead` | Bir UTC gününün kayıp denetimi satırları (oturum başına bir satır, P17 (c), P18 (a)), oturum kimliği sırasıyla sayfa sayfa (P20 (a)); `day` yoksa imlecin günü, imleç de yoksa sunucu saatine göre bugün (UTC gece yarısından önce okunan bir sayfanın `nextCursor`'ı `day` gönderilmeden de aynı günü okur); imleç gününe bağlıdır (`day` ile başka günün imleci `400`); `enabled` yanıtlayan düğümde özelliğin açık olup olmadığıdır | konuşma kimlikleri, özetler |
| `GET /audit-log?action=&targetType=&targetId=&limit=&cursor=` | `AuditLogRead` | Denetim kaydı, yeniden eskiye; `action` önektir (`team.`, `message.`), `targetId` yalnız `targetType` ile | `ip_address` |
| `GET /jobs?state=&limit=&cursor=` | `JobsRead` | İşler, yeniden eskiye; `state`: `pending`, `running`, `succeeded`, `dead`, `cancelled` | işin yükü (`payload`) |
| `GET /teams?limit=&cursor=` | `TeamsModerate` | Bütün takımlar ada göre: ad, sahip sayısı (0 = sahipsiz, sahip atanabilir), üye sayısı, Genel kanal | takımın üye listesi |
| `GET /teams/{teamId}/channels?limit=&cursor=` | `TeamsModerate` | Takımın bütün kanalları, özel olanlar dahil (P5'in sırası) | mesaj, üye listesi; **özel kanalın konusu** (P20 (e)); `isMember` her zaman `false` |
| `GET /teams/{teamId}/members?channelId=&limit=&cursor=` | `TeamsModerate` | `channelId` yoksa takımın üyeleri (`role` takım rolü: `owner`, `member`), varsa takımın o **açık** kanalının üyeleri (`role` kanalda saklanan rol: `owner`, `admin`, `member`); kanonik kullanıcı kimliği sırasıyla (P20 (b), (aw)). Üye çıkarma ekranı kimlikleri buradan alır | **özel kanalın üye listesi**: `403` (aşağıda "K11 (a)"); kanal takımın değilse ya da yoksa `404` |
| `PUT /channels/{id}/archived` `{"archived": bool}` | `TeamsModerate` | Kanalı arşivler ya da arşivden çıkarır | — |
| `DELETE /channels/{id}/members/{userId}` | `TeamsModerate` | Kanaldan üye çıkarır (sahiplik gerekirse en eski üyeye geçer) | — |
| `DELETE /teams/{teamId}/members/{userId}` | `TeamsModerate` | Takımdan ve bütün kanallarından üye çıkarır | — |
| `PUT /teams/{teamId}/owner` `{"userId": "…"}` | `TeamsModerate` | Sahipsiz takıma sahip atar (üye değilse üye ve Genel'in üyesi de yapılır); sahibi olan takımda `403` (P20 (c)) | — |
| `DELETE /conversations/{id}/messages/{messageId}` | `TeamsModerate` | Mesajı yönetici olarak kaldırır; telde moderatör silmesiyle aynı sonuç (`deletedByModerator`); arşivlenmiş kanalda da çalışır (P20 (l)); yanıt yalnız `{"rev"}` | mesajın gövdesi ya da başka bir alanı |

Yazma uçları başarıda `200 {}` döner (değişecek bir şey yoksa da `200`); olmayan hedef ya da bilinmeyen kullanıcı `404`; deponun
kuralının reddettiği yazma (Genel kanal arşivlenemez, Genel'den üye çıkarılamaz, sahibi olan takıma sahip atanamaz) `403`'tür ve
`detail`'i tek bir sabit metindir. Hangi konuşma türünde yöneticinin mesaj kaldırabileceği ve hangi takımlara sahip atanabileceği
use case'in (`m3-chat`, `m3-teams`) kuralıdır; uç onu bilmez ve tekrarlamaz.

**Sahiplik** (P20 (c), (av), (as)). Takıma sahip yalnız takımın sahibi yokken atanır. Kanalın kayıtlı sahibini değiştiren bir uç
yoktur: yönetici kayıtlı sahibi kanaldan çıkarabilir (Genel dışında) ya da takımdan çıkarabilir; ikisinde de sahiplik en eski
üyeye geçer ("Sahiplik devri", `docs/protocol.md`) ve devralan kendi bağlantılarında `ConversationUpdated` alır. Panel bu yüzden
"sahibi değiştir" düğmesi göstermez; yeni sahip, kanalın en eski üyesidir.

### K11 (a): yönetici içerik görmez

- Kurum yöneticisi üyesi olmadığı özel kanalı listede görür: ad, sahip (`ownerId`), üye sayısı, görünürlük ve arşiv durumu; ve
  yönetebilir (arşiv, üye çıkarma, mesaj kaldırma). **Hiçbir uç** mesaj gövdesi, thread, reaksiyon, özel kanalın üye listesi ya da
  okuma durumu döndürmez. Özel kanalın konusu (`topic`) dönmez (P20 (e): K11 (a)'nın sayımı, ad, sahip, üye sayısı, harfiyen
  okunur); açık kanalın konusu takımın her üyesine zaten açıktır ve döner. P4 takım sahibi için değişmez (üyesi olmadığı özel
  kanalın konusunu görür).
- Üye listesi (P20 (b)) takımın ve açık kanalın üyelerini verir; ikisi de takımın her üyesine zaten açıktır. Özel kanal için uç
  hiçbir üye satırı okumadan `403` döner; gövdesi moderasyon reddinin tek sabit metnidir. Bu, kanal listesinin zaten gösterdiğinden
  (kanal var, özel) fazlasını söylemez; takımın olmayan bir kanalı ya da olmayan takım `404`'tür. Özel kanaldan birini çıkarmak
  için kimlik kullanıcı dizininden (K11 (b)) bulunur; kanaldan çıkarma ucu hedefin üye olup olmadığını söylemez (üye değilse
  de `200`).
- Mesaj kaldırma mesajın bağlantısıyla çalışır (P20 (b)): katılımcı mesaj menüsünden bağlantıyı kopyalar (konuşma ve mesaj
  kimliği; `m3-web-features`), panel bağlantıyı alır. Yönetici konuşmayı ve mesajı göremez.
- Mesaj kaldırma ucu yalnız kimlik alır ve yalnız `rev` döndürür; olmayan mesaj, olmayan konuşma ve görünmeyen mesaj aynı `404`'tür.
- Sayılar (üye sayısı, sahip sayısı) konuşma ve takım satırındaki sayaçlardır; içerikten türetilmez.

### Moderasyonun denetim kaydı

Her moderasyon yazması `audit_logs` satırını **yazmanın kendi transaction'ında** bırakır; satırı uç değil, yazmayı yapan arayüzün
uygulaması yazar (`ITeamModeration`: `m3-teams`; `RemoveAsOrgAdminAsync`: `m3-chat`). Uç aktörü `ModerationActor` olarak verir
(P20 (d)): oturumun kullanıcısı ve isteğin istemci adresi (forwarded headers sonrası), M1'in admin satırlarındaki gibi
`ip_address`'e yazılır (en çok 45 karakter; daha uzun ya da boş adres `NULL`); adres hiçbir log satırına girmez. Eylem adları
`docs/data-model.md` "`audit_logs`" tablosundadır: `conversation.archive`, `conversation.unarchive`, `conversation.member_remove`,
`team.member_remove`, `team.owner_assign`, `message.moderator_delete`. `data` yalnız kimlik taşır (çıkarılan, atanan; mesaj
kaldırmada konuşma); gövde taşımaz. Hiçbir şeyi değiştirmeyen çağrı satır yazmaz; reddedilen (`401`/`403`) istek hiçbir arayüze
ulaşmaz. Admin panelinin dışında, kanal sahibinin ya da yöneticisinin WebSocket'ten yaptığı moderatör silmesinin satırı da
istemci adresini taşır (P20 (bt)): bağlantı, taşıma katmanının bildirdiği adresi (`IRealtimeConnection.RemoteAddress`) silme
komutuna koyar, komut partiye verir; uzunluk ve `NULL` kuralı aynıdır, adres log satırına girmez.

### Metriklerde sayfa yok

`GET /metrics` imleç döndürmez (biçim dondurulmuştur). Satırlar kova, sonra düğüm sırasıyladır; dönen satır sayısı `limit`'e
eşitse yanıt kesilmiş olabilir: panel ya pencereyi daraltır ya da son satırın kovasını yeni `from` yapıp yeniden okur ve o kovanın
tekrar gelen satırlarını atar.

### Kapanan noktalar (P20)

`m3-admin-api`'nin açık bıraktığı beş nokta liderin P20 kararlarıyla ve `m3-admin-followups` ile kapandı; açık nokta kalmadı.

- **(a) Kayıp denetiminin sayfası:** `GET /loss-audit` `limit` ve `cursor` alır, `nextCursor` döner; okuyucu günü kümelenmiş
  anahtar `(day, session_id)` boyunca anahtar kümesiyle sayfalar, bir günün satır sayısı ne olursa olsun yanıt sınırlıdır.
- **(b) Moderasyon ekranlarının kimlikleri:** takımın ve açık kanalın üye listesi admin ucu olarak eklendi; özel kanalın üye
  listesi kapalı kalır; mesaj kaldırma bağlantıyla yapılır (yukarıda "K11 (a)").
- **(c) Sahip atamanın kuralı:** yalnız sahipsiz takım; kanalın sahibini değiştiren uç yok (yukarıda "Sahiplik").
- **(d) Moderasyonun denetim satırı:** arşivden çıkarma `conversation.unarchive`'dır; satırlar istemci adresini taşır.
- **(e) Özel kanalın konusu:** yöneticiye gösterilmez.

### Loglama

Moderasyon yazmaları yalnız eylem adı ve sonucuyla (Information, 3900, 3902) loglanır; kimlik yazılmaz (kullanıcı-konuşma çifti
logda yoktur, kaydı denetim tablosudur). `503` satırları M2'nin `DataFailureLog` biçimindedir (saniyede bir). Hata raporlarının
metni, denetim kaydının `data`'sı ve aktör adı hiçbir log satırına girmez.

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
