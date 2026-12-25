# Yankı veri modeli (v0)

Tek gerçek kaynak: `server/src/Yanki.Data`. Varlıklar (POCO) `Yanki.Core/Domain` altında, EF Core
yapılandırmaları `Yanki.Data/Configurations` altındadır. Şema `Migrations/20260905131614_Init` ile
oluşturulur; `Migrations/20261126133041_M1Identity` M1 kimlik kolonlarını ve iki tabloyu (`sign_in_handoffs`,
`data_protection_keys`) ekler (yalnız ekleme, geri alınabilir); `Migrations/20261129071636_M2Chat` M2'nin sayaçlarını,
görünürlük sınırını, grup anahtarını ve zaman sıralı mesaj kimliğini getirir (aşağıda "M2Chat göçünde elle yazılan adımlar");
`Migrations/20261130170356_M3Messaging` M3'ün sütun ve tablolarını ekler: reaksiyon özeti, mention listesi, moderatör silmesi,
kanal görünürlüğü, herkese seslenme ve üye sayısı, takımın genel kanalı, değişiklik tablosu, arama düğümü durumu, kayıp denetimi
(aşağıda "M3Messaging göçü"; yalnız ekleme, büyük tabloda yalnız meta veri değişikliği); `Migrations/20261201002435_M3TextLengths`
`teams.description` ve `conversations.topic`'i protokolün sınırına genişletir (`docs/m3-plan.md` P20 (at): yalnız uzunluk artışı,
hiçbir satır yazılmaz, hiçbir indekse dokunulmaz); `Migrations/20261205190737_M4Files` M4'ün dosya tablolarını getirir
(aşağıda "M4Files göçü"); `Migrations/20261214074722_M5Calls` M5'in arama, cihaz ve push şemasını ekler (aşağıda "Aramalar
(M5)" ve "M5Calls göçü"; yalnız ekleme, değişen tablolar o güne dek hiç yazılmamış iki arama tablosudur);
`Migrations/20261215001617_M5CallsMovedAt` `calls`'a yerleşimin son değiştiği anı ekler (aşağıda "M5CallsMovedAt göçü"; P46,
tek boş bırakılabilir sütun); `Migrations/20261215103000_M5CallsMediaGone` `call_participants`'a koltuğun medyasının gittiği anı
ekler (aşağıda "M5CallsMediaGone göçü"; P48, tek boş bırakılabilir sütun).

Hedef: **SQL Server 2025** (üretimde Always On AG, geliştirmede `(localdb)\MSSQLLocalDB` 17.0).
10.000–50.000 kullanıcı, tek `yanki.exe`, ayrı bir kuyruk/önbellek ürünü yok: iş kuyruğu da küme
üyeliği de bu şemadadır.

## Genel kurallar

| Kural | Değer | Gerekçe |
|---|---|---|
| Ad biçimi | `snake_case` tablo ve kolon | `SnakeCaseNaming.UseSnakeCaseNames()` (aşağıda) |
| Zaman | `datetime2(3)`, daima UTC | 8 yerine 6 bayt; milisaniye zaten saatlerimizin ve tel protokolünün çözünürlüğü. EF ile okunan her `DateTime` `Kind = Utc` döner (model genelinde `UtcDateTimeConverter`); ham SQL yolları da `Utc` döndürür |
| Metin | `nvarchar(n)`; mesaj gövdesi `nvarchar(4000)`, `metadata` `nvarchar(max)` | Kurumsal ortamda Türkçe/Unicode zorunlu; gövde sınırı K10 |
| Enum | `tinyint`, açık sayısal değerlerle | Sıcak satırlarda alan başına 3 bayt tasarruf; değer haritaları aşağıda |
| İzolasyon | `READ_COMMITTED_SNAPSHOT ON` | Okuyucu asla yazıcının arkasında beklemez; hiçbir okuma yolunda `NOLOCK` yok |
| İstatistikler | `AUTO_UPDATE_STATISTICS_ASYNC ON`, `ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = ON` (göç `M2AsyncStatistics`) | Eşiği aşmış bir istatistiği ilk derlenen ifade beklemeden eski istatistikle çalışır, güncelleme arka planda koşar; aşağıda "İstatistikler" |
| Sayfalama | Yalnız keyset (`seq < @before`) | `OFFSET` ve `COUNT(*)` yasak |
| Okuma izleme | `NoTracking` (varsayılan) | Değişiklik izleyicisi üzerinden yazan yol yok |
| Guid PK | Kümelenmiş + `SequentialGuidValueGenerator` | SQL Server sıralaması için üretilir (aşağıda) |
| `home_domain` | `users`, `teams`, `conversations` | Federasyona (v1.1) hazır; v1'de tek yerel alan adı |

## ER genel görünümü

```
identity_sources 1─────* users ─┬──* devices ──* sessions ──* web_push_subscriptions   (M5)
                                │        ^________|  (session.device_id)
                                └──* sessions

teams 1──* team_members *──1 users
teams 1──* conversations            (yalnız type = channel)
teams *──1 conversations            (general_conversation_id: takımın genel kanalı)

conversations 1──1 dm_pairs         (yalnız type = dm, user_a < user_b)
conversations 1──* conversation_members *──1 users
conversations 1──* messages         (FK yok; bkz. "messages ve yabancı anahtarlar")
                       │
                       ├──* reactions          (message_id = messages.id)
                       ├──* attachments        (message_id = messages.id, yüklerken NULL)
                       ├──1 thread_meta        (root_message_id = messages.id)
                       └──* message_changes    (message_id = messages.id; düzenleme ve silme, M3)

conversations 1──* calls 1──* call_participants

users 1──* sign_in_handoffs          (tek kullanımlık giriş devri, K3)

İşletim (uygulama grafiğinden bağımsız):
jobs · cluster_nodes · search_nodes · metrics_1m · client_errors · loss_audits · audit_logs · federation_peers ·
data_protection_keys · cluster_secrets (M5)
```

Yabancı anahtarlar yalnızca kimlik ve üyelik tablolarında vardır: `users → identity_sources`,
`team_members → teams|users`, `conversations → teams`, `teams → conversations` (genel kanal), `dm_pairs → conversations`,
`conversation_members → conversations|users`, `devices → users`, `sessions → users|devices`, `sign_in_handoffs → users`,
`web_push_subscriptions → sessions` (M5).
Mesaj kapsamındaki tablolar (`messages`, `reactions`, `attachments`, `thread_meta`, `message_changes`) ve arama/çağrı
geçmişi (`calls`, `call_participants`) bilinçli olarak FK taşımaz — gerekçe aşağıda.

## Tablolar

### Kimlik

**`identity_sources`** — Kullanıcıların geldiği dizin (yerel, AD, LDAP, OIDC, SAML). `name` benzersiz.
`config` JSON'dur (bind DN, filtre, uç noktalar, admin grubu); şemasını kaynak türünün
`IIdentitySourceConfigHandler`'ı belirler. Vazgeçilemeyen sırlar (trust'sız forest bağlanma parolası, OIDC
istemci sırrı) burada yalnız düğüm grubuna korunmuş DPAPI-NG blob'u olarak durur, düz metin asla (karar K6).
Kısıt: `ck_identity_sources_config_json`.

**`users`** — Kişi veya bot. PK kümelenmiş sıralı GUID.
- `UQ (home_domain, user_name)`: giriş adı alan adı içinde benzersizdir, küresel değil (federasyon).
- `UQ (identity_source_id, external_id) WHERE external_id IS NOT NULL`: dizin nesnesi başına bir satır;
  yerel hesaplarda `external_id` NULL olduğu için filtre şart.
- `IX (email) WHERE email IS NOT NULL`: davet ve arama.
- `user_name`, dizin kullanıcılarında küçük harfli UPN'dir (karar K8) ve 128 karakterde kalır. UPN'i daha uzun olan
  veya küçük harfli UPN'i başka bir kaynakta zaten kullanılan kullanıcı oluşturulmaz: sync bunu yöneticiye hata olarak
  raporlar; ad kırpılmaz, birleştirilmez.
- `sid nvarchar(184)` (`objectSid`'in metin biçimi) ve `UQ (sid) WHERE sid IS NOT NULL`: Negotiate/Kerberos
  kullanıcıyı SID ile bulur; SID tüm kaynaklarda tek kullanıcıyı gösterir. `upn nvarchar(1024)`: dizindeki
  yazımıyla UPN, yalnız bilgi; arama `user_name` iledir, indeks yoktur.
- `is_org_admin` kaynağın admin grubundan gelir ve her sync'te yeniden hesaplanır; `is_org_admin_granted`
  yalnız acil durum CLI'ının (`yanki admin grant`) verdiği yetkidir ve sync ona dokunmaz. Etkin rol ikisinin
  VEYA'sıdır (karar K9).
- Silme **yumuşaktır** (`state = Deleted`): eski mesajların göndereni her zaman çözülebilsin diye
  mezar taşı kalır.

**`devices`** — Kullanıcının bir istemci kurulumu; push jetonu burada durur.
- `UQ (push_token) WHERE push_token IS NOT NULL`: aynı jeton iki cihazda kayıtlıysa fan-out çift teslim eder.
- `IX (user_id)`: "cihazlarım" ve push fan-out.
- M5 (T15 b): satırı ilk kez M5 yazar (`IDeviceRegistry`, `Yanki.Data/Push/SqlDeviceRegistry`). Kimlik istemcinin bir kez
  ürettiği UUID'dir (profilinde tutar); kayıt satırı yazar ya da tazeler ve oturumun `device_id`'sini ona çevirir. Ad en çok 100,
  uygulama sürümü en çok 32 karakterdir (ortak sözlük; sütunlar ilk göçten 128 ve 64'tür, daraltılmaz). **Cihaz el
  değiştirince** (aynı kimlik başka bir kişinin oturumuyla gelir; ortak bilgisayar) tek işlemde: önceki kişinin bu cihazı
  gösteren oturumlarının web push abonelikleri silinir, oturumların `device_id`'si NULL olur (oturumlar geçerli kalır), cihazın
  mobil jetonu temizlenir ve satır yeni kişiye geçer: önceki kişiden cihaza bağlı hiçbir şey kalmaz. Kilit sırası `devices`,
  `sessions`, `web_push_subscriptions`. `push_kind` ve `push_token` M6'nın mobil push'u için kalır; M5 web push'u bunlara değil
  `web_push_subscriptions`'a yazar.

**`sessions`** — Kimliği doğrulanmış oturum. Jetonun kendisi saklanmaz, yalnız SHA-256 özeti
(`token_hash`, `UQ`). Kimlik doğrulama tek bir `token_hash` seek'idir.
- `IX (user_id)`: "oturumlarım", toplu iptal.
- `IX (expires_at)`: süresi dolanların süpürülmesi.
- `IX (revoked_at) WHERE revoked_at IS NOT NULL`: iptal yoklaması (karar K4). Her düğüm saniyede birkaç kez
  "son yoklamamdan beri iptal edilenler"i okur; filtre sayesinde indeks yalnız iptal edilmiş satırları taşır ve
  sorgu kısa bir aralık seek'idir.
- `auth_method tinyint` (`SessionAuthMethod`): oturumun hangi yolla verildiği; M1 öncesi satırlarda 0 (Unknown).
- `user_id` FK'si `NO ACTION`'dır (`CASCADE` değil): kullanıcı normalde yumuşak silinir ve
  `users → devices → sessions` zinciri zaten kaskad olduğu için ikinci bir kaskad yolu
  SQL Server tarafından reddedilirdi.

**`sign_in_handoffs`** — Tarayıcıda tamamlanan bir girişi onu başlatan yerel istemciye devreden tek kullanımlık kod
(karar K3). Kodun kendisi saklanmaz, yalnız SHA-256 özeti (`code_hash`, `UQ`). `client_binding` kodu başlatan istemciye
bağlar (OIDC'de yerel istemcinin PKCE S256 challenge'ı); kullanım bunu aynen sunmalıdır. İlk kullanım denemesi, sonucu ne
olursa olsun `consumed_at`'i yazar (tek atomik `UPDATE ... OUTPUT`). Ömür saniyelerdir (en çok 5 dk); `IX (expires_at)`
süpürme içindir. `user_id` FK'si `CASCADE`'dir: saniyelik bir devrin kullanıcısından ayrı yaşaması anlamsızdır.
Erişim `Yanki.Identity.Handoff.ISignInHandoffStore` üzerindendir.

**`web_push_subscriptions`** (M5, T15 b) — Bir oturumun W3C web push aboneliği (oturum üzerinden bir kişiye ve bir cihaza
bağlıdır). Erişim yalnız `IPushSubscriptionStore` (`Yanki.Data/Push/SqlPushSubscriptionStore`) üzerindendir.
- `id` kümelenmiş PK (sıralı GUID); `user_id` (oturumun kullanıcısı, kişinin aboneliklerini tek aramada bulmak için
  kopyalanır); `session_id`; `endpoint varchar(2048)` (`https`, en çok 2.048 ASCII, ikili harmanlama); `p256dh binary(65)`
  (sıkıştırılmamış P-256 noktası); `auth binary(16)`; `registered_at`.
- `endpoint_hash binary(32)`: `HASHBYTES('SHA2_256', endpoint)`, SQL Server'ın hesapladığı **kalıcı hesaplanmış sütun**. Uç
  indeks anahtarı için uzundur; tekilliği özeti üzerindedir ve özeti kimse yanlış yazamaz. Arama `varchar` bir parametreyle
  aynı ifadeyi hesaplar (`PushSql.EndpointHash`); `nvarchar` parametre UTF-16 baytlarını özetler ve hiçbir şeyle eşleşmez.
- `UQ (endpoint_hash)`: uç başına tek abonelik; aynı ucu yeniden kaydetmek satırını değiştirir, kimin olursa olsun (aynı tarayıcı
  başka bir kişinin oturumuyla gelince ona geçer). Kayıt ve push hizmetinin "yok" yanıtıyla silme bunun üzerinde tek aramadır.
- `IX (user_id)`: push kuralının kişinin aboneliklerini bulması (alıcı başına tek arama); okuma oturumun kümelenmiş anahtarıyla
  birleşir ve iptal edilmiş ya da süresi dolmuş oturumun aboneliğini **hiç döndürmez**: kaçan bir silme çağrısı push'u bitmiş
  bir oturuma ulaştıramaz.
- `IX (session_id)`: çıkışta ve iptalde oturumun aboneliklerinin silinmesi ve kaskadın kendisi.
- `FK → sessions ON DELETE CASCADE`: oturum süpürücüsünün silmesi (ve cihaz silinince oturumların kaskadı) abonelikleri de
  götürür. `users` ya da `devices`'a anahtar yoktur: `users → devices → sessions` zaten kaskad olduğu için ikinci yol SQL Server
  tarafından reddedilirdi.
- Oturumun bittiği yerler (çağrılar `m5-push-core`'undur): her iptal `ISessionRevoker`'dan (`SessionRevoker`) geçer:
  `RevokeSessionAsync` (çıkış, yöneticinin tek oturum iptali) ve `RevokeUserSessionsAsync` (yöneticinin "bütün oturumlar"ı,
  dizinde kapatılan ya da silinen kullanıcı). Süre dolmasının çağrı yeri yoktur ve gerekmez (yukarıdaki okuma kuralı ve kaskad).

**`cluster_secrets`** (M5) — Kümenin paylaştığı sırlar: bir medya düğümünün LiveKit API anahtarı (`media-node:<ad>`) ve web
push anahtar çifti (`web-push`). `name varchar(64)` PK; `public_part varchar(256)` (sırrın gizli olmayan yarısı: API anahtarının
adı, web push açık anahtarı base64url; anahtar halkası olmadan okunur); `protected_value varchar(max)` (anahtar halkasının
blob'u: `ISecretProtector`, DPAPI-NG ile düğüm grubuna); `updated_at`. Korunan metin yuvanın adını taşır: başka yuvaya
kopyalanan blob orada okunmaz. Ayar dosyasında, günlükte ve tanılama çıktısında sır yoktur. Başka makinedeki bir düğüm sırrı
kimlik kaynağının sırrı gibi okur: hizmet hesabı anahtar halkasının tanımlayıcısının adlandırdığı grubun üyesidir
(`Yanki:Identity:KeyRing:ProtectionDescriptor`; `docs/configuration.md`). Okumalar düğümde en çok 60 saniye bellekten
verilir. Erişim yalnız `IMediaNodeKeyStore` ve `IWebPushKeyStore` (`Yanki.Data/Secrets/SqlClusterSecretStore`) üzerindendir.
**`chat-lineage` satırı sır değildir**, `/sync`'in `lineage` değeridir (`docs/protocol.md`, "İstemcinin imleçleri", kural 6):
`public_part` = `<kimlik>` ya da `<kimlik>/<çatal>`, `protected_value` boş. İstemci yalnız kimliği görür. Çatal, SQL Server'ın
`sys.database_recovery_status.recovery_fork_guid`'inin düğümlerin son gördüğü değeridir: her `RESTORE` (en yeni yedekten de) ve
anlık görüntüye dönüş onu değiştirir; yeniden başlatma, tam ve günlük yedeği, offline/online ve detach/attach değiştirmez (SQL
Server 2025 LocalDB'de denendi). Okumak için servis hesabının `db_datareader` üyeliği yeter. `api` düğümü açılışta ve 30 sn'de bir
okur; satır yoksa yazar, çatal değişmişse kimliği yeniler. Her değişiklik yerine geçtiği metni adlandırır, bu yüzden düğümler
tek değerde birleşir. Çatal kimliğin içinde değil yanındadır: çatalı okuyabilen ve okuyamayan düğümler aynı değeri verir. Veritabanı
bir kullanılabilirlik grubundaysa yeni çatal yalnız kaydedilir, kimlik değişmez (kayıpsız bir yük devretmenin çatalı koruduğu
doğrulanmadı ve bütün istemcileri baştan yükletmemelidir); orada `yanki lineage renew` gerekir. Okuyan ve yazan:
`Yanki.Data/Lineage`.

**`data_protection_keys`** — Tüm düğümlerin paylaştığı ASP.NET Data Protection anahtar halkası (karar K6): anahtar başına bir
XML satırı, DPAPI-NG ile yapılandırılmış tanımlayıcıya (düğüm grubu) şifreli. Satırlar **asla güncellenmez veya silinmez**:
emekli bir anahtar, bir zamanlar koruduğunu çözmek için hâlâ gerekir. Yalnız `Yanki.Identity.Secrets` okur ve yazar.

### Takımlar

**`teams`** — Kanal ve üyelik sahibi. `UQ (home_domain, slug)`.
- `slug nvarchar(64)`: federasyon ona bir anlam verene kadar yer tutucudur ve takımın kendi kimliğini (kanonik, küçük harfli)
  taşır; oluşturan hakkında hiçbir şey taşımaz (P20 (au)). Takım oluşturmanın idempotentlik anahtarı burada değil, Genel kanalın
  `conversations` satırındadır (aşağıda `create_request_id`).
- `name nvarchar(256)` (100 kod noktası = en çok 200 UTF-16 birimi), `description nvarchar(2000)` (M3TextLengths'ten önce 1.024):
  protokolün 1.000 kod noktası en çok 2.000 UTF-16 birimidir (P20 (at)).
- `general_conversation_id uniqueidentifier NULL` (M3, K4 (b)): takımın "Genel" kanalı; takıma giren herkes ona da üye olur.
  Yalnız takımı oluşturan transaction'ın içinde, takım satırı ile kanal satırı arasında boştur. `FK → conversations`
  (`NO ACTION`: genel kanal silinemez; `conversations.team_id` ters yönü gösterir, iki yan da kaskad olmadığı için SQL Server
  döngüyü kabul eder) ve `UQ (general_conversation_id) WHERE general_conversation_id IS NOT NULL`.
- Takım başına kanal sınırı (P5) bir seçenektir, sütun değildir: kanal oluşturma takım satırını kilitledikten sonra takımın
  kanallarını filtreli `IX_conversations_team_id` üzerinde sayar (en çok sınır kadar satır). `is_private` M3'te kullanılmaz
  (K4'te özel takım yoktur).

**`team_members`** — PK `(team_id, user_id)` kümelenmiş; `IX (user_id)` "hangi takımlardayım".

### Konuşmalar

**`conversations`** — DM, grup veya kanal. Şemanın kalbi: `last_seq`.
- `last_seq bigint`: bu konuşmada dağıtılmış en yüksek sıra numarası. Ekleme işlemi bunu kendi
  işlemi içinde artırır; satır kilidi toplam sırayı üretir (aşağıya bakın).
- `last_message_at`: konuşma listesinin sıralaması; hiçbir zaman `MAX(seq)` sorgulanmaz.
- `last_rev bigint` (M2, T1): var olan mesajlardaki değişikliklerin (M2'de silme) ikinci boşluksuz sayacı; `last_seq` ile
  aynı satır kilidi altında artar.
- `members_rev bigint` (M2, T4): üye kümesinin sürümü. Oluşturmada 1; her üye ekleme/çıkarmada aynı transaction'da tam
  1 artar. Üye yazımı bu satırı güncellediği için gönderimle aynı kilitten geçer.
- `title nvarchar(2000)`: grup başlığı sınırı kod noktası sayar (`Yanki:Chat:MaxGroupTitleLength`, en çok 1.000), yani
  en çok 2.000 UTF-16 birimi.
- `create_request_id uniqueidentifier NULL` + `UQ (created_by, create_request_id) WHERE create_request_id IS NOT NULL`
  (M2, T10; M3 P20 (au)): oluşturmanın idempotentlik anahtarı; konuşma var oldukça saklanır. Oluşturan başına tek anahtar
  uzayıdır: grubun ve kanalın anahtarı kendi satırında, takımınki takımın Genel kanalının satırındadır. Oluşturanın başka bir şey
  için kullandığı anahtarla gelen istek (grup, kanal, takım; başka takımın kanalı) "senin değil" diye `404` alır, o şeyi asla
  döndürmez. P20 (au) bunu takım ve kanal için söyler; grup tarafı (M2'de anahtar başka türü adlandırınca o konuşma dönüyordu) ve
  üç oluşturma ucunun protokol cümlesi lider onayı bekler.
- `topic nvarchar(2000)` (M3TextLengths'ten önce 1.024): kanal konusu, protokolün 1.000 kod noktası (P20 (at)).
- `UQ (team_id, slug) WHERE team_id IS NOT NULL AND slug IS NOT NULL`: kanal kısa adı takım içinde benzersiz.
- `visibility tinyint NULL` (M3, T6, `ChannelVisibility`): kanalın görünürlüğü, 0 açık, 1 özel. DM ve grupta NULL; kanal
  oluşturulurken yazılır.
- `last_everyone_mention_seq bigint NULL` (M3, T4, K6): herkese seslenen son mesajın `seq`'i; hiç olmadıysa NULL. Gönderimin
  bu satırda zaten yaptığı `UPDATE`'in içinde yazılır; üye satırlarına dokunulmaz, istemci okuma imleciyle karşılaştırır.
- `member_count int NULL` (M3, T4, P9): üye sayısı. NULL "henüz sayılmadı" demektir: M3'ten önceki satırlar doldurulmaz.
  Ona gerek duyan ilk yazma (eşiğin üstünde herkese seslenme denetimi, üye ekleme ya da çıkarma) konuşma kilidinin altında
  bir kez sayar (`conversation_members`'ın kümelenmiş anahtarında aralık) ve yazar; sonra `members_rev`'i artıran her ifade
  aynı `UPDATE`'te günceller.
- `CHECK (last_seq >= 0)`, `CHECK (last_rev >= 0 AND members_rev >= 0)`. M3 sütunlarına kısıt yoktur: var olan bir tabloya
  eklenen `CHECK` bütün satırları tarayarak doğrulanır (T16).

**`dm_pairs`** — Bire bir konuşmanın benzersizlik indeksi: PK `conversation_id`,
`UQ (user_a, user_b)`, `CHECK (user_a < user_b)`.
Karşılaştırma SQL Server'ın `uniqueidentifier` sıralamasına göredir (son bayt grubundan başlar),
.NET'in `Guid.CompareTo` sıralamasına göre **değil**. C# tarafında sırayı `DmPair.Order(a, b)` kurar;
`Guid.CompareTo` kullanmak kısıt ihlaline yol açar.

**`conversation_members`** — PK `(conversation_id, user_id)` kümelenmiş.
- `last_read_seq` + `mention_count`: **okunmamış sayısı hiçbir zaman hesaplanmaz**, çıkarmadır:
  `conversations.last_seq - conversation_members.last_read_seq`. `messages` üzerinde `COUNT(*)` yapan
  hiçbir yol yoktur.
- `visible_from_seq bigint` (M2, K7): görünürlük sınırı. `seq < visible_from_seq` olan mesajlar ve onların
  değişiklikleri bu üyeye hiçbir yoldan verilmez. İlk üyeler ve kanal üyeleri 1; sonradan eklenen üye geçmiş dahil
  edilmezse `last_seq + 1`. Çıkarılan üyenin satırı silinir (K7 (d)).
- `IX (user_id) INCLUDE (last_read_seq, mention_count, muted, notify_level, role, visible_from_seq, joined_at)`: "konuşma
  listem" (`GET /api/v1/sync`) kullanıcıya seek eder ve üye kolonlarını doğrudan indeksten okur; binlerce üyeliği olan
  kullanıcı satır başına anahtar araması ödemez. `joined_at` M4'te eklendi (`M4Files`; `/sync` satırının `joinedAt`'i, T16):
  indekste olmadığında her üyelik satırı bir anahtar araması ödüyordu. Ölçüm (tanısal; 2026-12-06, paylaşılan makinede
  SQL Server 2025 Express LocalDB, M3 çiftinin nüfusu: 15.050 kullanıcı, 4.492.963 üyelik, sıcak önbellek, fiziksel okuma 0,
  `dm_exec_query_stats`'tan yürütme başına, üç dönüşümlü tur): `/sync` okuması 1.004 kullanıcılık örnekte (ortanca 250 üyelik)
  `joined_at` indekssiz 3.170 mantıksal okuma ve 2,05–2,08 ms CPU, indeksle 1.895 okuma ve 1,36 ms CPU (M3'ün 1.896 okuma ve
  1,35–1,38 ms'siyle aynı); en üst ondalıktaki 300 kullanıcıda 7.042'ye karşı 4.219 okuma.
- `CHECK (last_read_seq >= 0 AND mention_count >= 0 AND visible_from_seq >= 1)`.

### Mesajlar

**`messages`** — Kümelenmiş PK `(conversation_id, seq)`. Ayrıntılı gerekçe aşağıda.
- `id binary(16)`: **UUIDv7**, sürecin tek monoton kaynağından (`Yanki.Core.Ids.UuidV7`), RFC 9562 bayt sırasıyla
  (`MessageIdStorage`); SQL Server'ın bayt karşılaştırması zaman sırasıdır (T13). `UQ NONCLUSTERED`. Dışarıya açık
  kimlik; tepkiler, konu başlıkları, sunucu tarafı yakalama (T3 i) ve federasyon bunu kullanır, konuşma içi sıralama için
  asla kullanılmaz. Ona başvuran her kolon (`parent_id`, `reactions.message_id`, `attachments.message_id`,
  `thread_meta.root_message_id`) aynı gösterimdedir; aksi halde birleştirmeler sessizce eşleşmez. Tel ve kayıtlar
  `Guid` taşır; baytları yalnız veri katmanı görür.
- `UQ (sender_id, client_msg_id)`: gönderimi **idempotent** yapar. Anahtar gönderici başına
  küreseldir (konuşma başına değil); aynı `client_msg_id` başka bir konuşmada yeniden kullanılırsa
  bu bir tekrar değil çakışmadır (aşağıda).
- `IX (parent_id, seq) WHERE parent_id IS NOT NULL`: konu görünümü. (`Init`'teki etkisiz
  `INCLUDE (conversation_id)` `M1Identity` göçünde kaldırıldı; bkz. "Neden filtreli indeks".)
- `created_at`: gönderen düğümün saatidir ve **yalnız bilgi amaçlıdır**. Satır kilidi beklenmeden
  önce alındığı için `seq` ile monoton olması garanti değildir; sıralama her yerde `seq` iledir.
- `body nvarchar(4000)` (K10; `docs/m2-measurements.md` §1.3: sayfa sıkıştırması Unicode sıkıştırmasını yalnız
  `nvarchar(n)`'e uygular, Türkçe metin satır içinde ~2/3 yer tutar), `metadata nvarchar(max)` +
  `CHECK (metadata IS NULL OR ISJSON(metadata) = 1)`.
- `rev bigint NULL` (M2, T1): mesajın son değişikliğinin `rev`'i; hiç değişmemiş mesajda NULL. `UQ (conversation_id,
  rev) WHERE rev IS NOT NULL`: olağan ekleme bu indekse hiç dokunmaz; değişiklik sayfası (`/changes`, oynatmanın `rev`
  akışı) onun üzerinde aralık taramasıdır. `CHECK (rev IS NULL OR rev > 0)`.
- `deleted_at`: silme yumuşaktır, satır kalır — `seq` boşluksuz kalsın diye. Silme `body` ve `metadata`'yı boşaltır,
  yeni `rev` yazar (K5). M3'te ayrıca `mentions`, `reaction_summary` ve `edited_at`'i boşaltır, `deleted_by`'ı yazar, mesajın
  `reactions` satırlarını siler (özet ile tablo aynı kalsın diye) ve `message_changes` satırını aynı transaction'da ekler;
  `parent_id` ve `thread_meta` kalır.
- `deleted_by uniqueidentifier NULL` (M3, K5): silen kullanıcı. Gönderenden farklıysa mesaj moderatör tarafından
  kaldırılmıştır ("yönetici tarafından kaldırıldı"). Silinmemiş mesajda ve M3'ten önce silinmiş satırlarda NULL (o silmeler
  yalnız gönderenindi).
- `mentions varbinary(321) NULL` (M3, T4): mention listesi, biçimi aşağıda "Mention listesi". Kimseyi anmayan mesajda NULL.
- `reaction_summary varchar(2000) COLLATE Latin1_General_100_BIN2_UTF8 NULL` (M3, T3, P7): sınırlı reaksiyon özeti, biçimi
  aşağıda "Reaksiyon özeti". Tepkisi olmayan ve silinmiş mesajda NULL.
- M3 sütunları boş bırakılabilir, varsayılansız, kısıtsız ve indekssizdir: eklenmeleri tablonun boyutundan bağımsız olarak
  yalnız meta veri değişikliğidir ve olağan ekleme fazladan hiçbir şey yazmaz (T16; ölçüm "M3Messaging göçü"nde). Sınırları
  sütun tipleridir: daha uzun bir değer yazmak `2628` (kırpılacak veri) hatasıyla reddedilir, kırpılmaz.
- `DATA_COMPRESSION = PAGE` (tüm indeksler).

**`thread_meta`** — PK `root_message_id` (= `messages.id`). `reply_count`, `last_reply_seq`,
`last_reply_at`, `participant_count` denormalize sayaçlardır; konu listesi için sayım yapılmaz.
`IX (conversation_id, last_reply_at)`. Katılımcı sayısı v1'de tutulmaz (T1): `participant_count` 0 yazılır.

**`reactions`** — PK `(message_id, user_id, emoji)` kümelenmiş. Bir mesajın tepkileri fiziksel olarak
bitişiktir; sayfa yükleme `message_id IN (...)` ile tek bir aralık taramasıdır. "Benim tepkim" (T3) anahtarın
`(message_id, user_id)` önekinde tek aramadır.
- `emoji nvarchar(32) COLLATE Latin1_General_100_BIN2` (M3): standart Unicode emoji (K8, P11), kod noktasıyla karşılaştırılır.
  Veritabanının varsayılan harmanlamasında (`SQL_Latin1_General_CP1_CI_AS`) farklı emojiler, bir emoji ile ten rengi
  varyantı da, eşit sayılır (LocalDB 17.0'da denendi: 😀 = 😃, 👍 = 👍🏽); anahtar aynı kullanıcının ikinci, farklı tepkisini
  reddederdi. Emoji karşılaştıran her ifade (özetin içindekiler dahil) ikili harmanlama kullanır.

#### Mention listesi (`messages.mentions`)

Gönderenin yazdığı liste, sunucu süzmeden saklar (T4); herkese aynı döner.

| Bayt | İçerik |
|---|---|
| 0 | Bayraklar: bit 0 = herkese seslenme (`everyone`); öteki bitler 0 |
| 1 + 16·i | i'inci kullanıcı kimliği (i = 0…19), SQL Server'ın `uniqueidentifier` bayt düzeninde (.NET `Guid.ToByteArray()`) |

- Uzunluk `1 + 16·n`'dir, n en çok 20 (mesaj başına 20 kullanıcı, T4): en çok 321 bayt, sütun tipi bunu sınırlar. Yalnız
  herkese seslenen mesaj tek bayttır (`0x01`). Hiçbir şey anmayan mesajda sütun NULL'dır, boş dizi değil.
- Kimlikler gönderenin sırasıyladır. Kimlik bayt düzeni mesaj kimliğinin RFC sırası değildir: kullanıcı kimlikleri
  `uniqueidentifier`'dır ve T-SQL bir kimliği `CAST(SUBSTRING(mentions, 2 + 16 * i, 16) AS uniqueidentifier)` ile okur
  (`TOP`/`VALUES` ile 0–19 arası sayılar; tablo değişkeni gerekmez).
- Düzenlemenin "değişiklik yok" denetimi (T2) protokolün kuralıdır: bayrak baytı ve uzunluk aynı, yeni listenin her kimliği
  saklananda var (kimlikler yinelenmez, yani küme eşitliği). Sıra farkı değişiklik sayılmaz; saklanan sıra kalır.

#### Reaksiyon özeti (`messages.reaction_summary`)

JSON dizisi; her öğe bir emojidir: `[emoji, sayı, kullanıcıKimliği…]`.

```json
[["👍",3,"0f8fad5b-d9cb-469f-a165-70867728950e","7c9e6679-7425-40de-944b-e07fc1f90ae7"],["🎉",1]]
```

- `emoji` standart emoji dizgesi; `sayı` o emojiyle tepki veren kullanıcı sayısı (≥ 1); ardından listelenen kullanıcı
  kimlikleri, küçük harfli 36 karakterlik `D` biçimi. Öğeler emojinin ilk tepki sırasıyla, kimlikler öğe içinde eklenme
  sırasıyla durur.
- Sınırlar (T3, P7): en çok 20 öğe; bütün özette en çok 20 kimlik; öğedeki kimlik sayısı `sayı`'dan büyük olamaz. Liste
  sayıya eşitse eksiksizdir; değilse eksik kullanıcılar yalnız sayıdadır (çıkarılan kimliğin yeri doldurulmaz).
- Sayısı 0'a inen öğe diziden çıkar; tepkisi kalmayan mesajda sütun NULL'dır, asla `[]` değil. Silme sütunu NULL yapar.
- Saklama UTF-8'dir (`varchar`, `_UTF8` harmanlaması, SQL Server 2019 ve sonrası): kimlikler ve JSON işaretleri bir bayt,
  emoji dört bayt kadar. En kötü özet (20 öğe, her birinde en uzun standart dizi, 👩🏻‍❤️‍💋‍👨🏼: 15 UTF-16 birimi, 35
  UTF-8 baytı; sayı `int` sınırında; 20 kimlik) 1.801 bayttır (LocalDB'de ölçüldü); sütun 2.000 baytta keser, yani saklanan
  biçim her durumda 2 KB'ın altındadır. Aynı içerik `nvarchar`'da 2 KB'ı aşardı.
- Dizgeler kaçışsız yazılır: emoji UTF-8 olarak olduğu gibi durur, yalnız JSON'un zorunlu kıldığı kaçışlar kullanılır (`\"`,
  `\\`, denetim karakterleri). 1.801 baytlık en kötü durum buna dayanır: ASCII dışını `\uXXXX` ile kaçıran bir kodlayıcı (ör.
  `System.Text.Json`'un varsayılanı) en uzun diziyi 90 bayta çıkarır ve 20 öğe sütunu aşar (`2628`). Özeti C#'ta kuran,
  ASCII dışını kaçırmayan bir kodlayıcı kullanır; T-SQL'de `JSON_MODIFY` ve dizge birleştirme zaten kaçırmaz. Özeti yalnız
  reaksiyon partisi yazar (`SqlChatMessageWriter`, T-SQL dizge birleştirmesi, emoji `STRING_ESCAPE`'ten geçer); en kötü durum
  o yoldan bir kez sabitlendi: `MessageStateTests.The_worst_summary_fits_its_column_without_loss` (20 öğe, en uzun dizi, sayı
  `int` sınırında, 20 kimlik: sütunda 2.000 baytın altında, kayıpsız geri okunur).
- **Özet SQL Server'a yalnız `nvarchar` olarak ulaşır**: ya `nvarchar` girdiler üzerindeki T-SQL ifadeleriyle hesaplanır ya da
  `nvarchar` parametreyle (`SqlDbType.NVarChar`) yazılır; sunucu UTF-8'e kendisi çevirir. `VarChar`/`AnsiString` parametresiyle
  ve EF değişiklik izlemesiyle (sütun `IsUnicode(false)` eşlendiği için EF `AnsiString` gönderir) **yazılmaz**: SqlClient
  `varchar` parametreyi sütunun UTF-8'inde değil veritabanının varsayılan kod sayfasında (CP1252) kodlar ve her emoji hatasız,
  sessizce `??` olur.
- T-SQL özeti `OPENJSON` ile açar ve `JSON_MODIFY` ya da dizge birleştirmeyle yeniden kurar (ikisi de `varchar` UTF-8
  sütunuyla kayıpsız çalışır; denendi); kimlikler `OPENJSON ... WITH (u uniqueidentifier '$')` ile tipli okunur, emoji
  karşılaştırması `COLLATE Latin1_General_100_BIN2` ister. Güncelleme yalnız eldeki özetten ve değişiklikten hesaplanır;
  `reactions` sayılmaz (T3).

**`attachments`** — M4'te yeniden kuruldu; aşağıda "Dosyalar (M4)".

**`message_changes`** (M3, T9) — Mesaj düzenlemelerinin ve silmelerinin (moderatör silmesi dahil) yalnız eklemeli kaydı; arama
düğümleri indekslerini bununla günceller. Satır değişikliğin kendi transaction'ında, konuşma kilidinin altında yazılır;
gönderim yoluna hiçbir şey eklenmez (yeni mesajlar `messages`'tan, M2'nin yakalama kalıbıyla okunur).
- `id bigint IDENTITY` kümelenmiş PK; `conversation_id`, `seq`, `message_id binary(16)` (mesaj kimliği gösterimi), `rev`
  (değişikliğin aldığı `rev`), `kind tinyint` (`MessageChangeKind`: 0 düzenleme, 1 silme), `changed_at` (SQL Server'ın saati,
  `SYSUTCDATETIME()`). Gövde saklanmaz: okuyucu mesajın güncel hâlini `(conversation_id, seq)` ile okur.
- Başka indeks yoktur. **Kimlik ekleme sırasıdır, commit sırası değildir**: daha küçük kimlikli bir satır, daha büyük kimlikli
  satır commit olduktan sonra commit olabilir. "Kimliği imleçten büyük olanlar" okuması RCSI altında henüz commit olmamış
  satırı görmez ve imleç onun üstünden geçerse satır kaçar. Kimlikte boşluk iki nedenle olur: henüz commit olmamış (uçuştaki)
  bir ekleme ya da geri alınmış bir ekleme (kalıcıdır, kimlik yeniden verilmez). **Kural**: okuyucu imlecini ilk eksik kimliğin
  ötesine, o boşluk SQL Server'ın saatine göre bir paydan eski olmadan taşımaz; boşluğun yaşı, onu izleyen ilk satırın
  `changed_at`'i ile `SYSUTCDATETIME()` arasındaki farktır. Pay en uzun değişiklik transaction'ından büyüktür; dolduğunda
  boşluk geri alınmış sayılır ve imleç geçer. Boşluğun ötesindeki satırlar beklerken de uygulanabilir (uygulama
  `(conversation_id, seq)`'teki güncel hâli okuduğu için tekrar zararsızdır); kalıcı imleç yalnız boşluksuz önekte ilerler.
  `READCOMMITTEDLOCK` ipucu eklenebilir ama payın yerine geçmez: kimlik değeri satır eklenip kilitlenmeden önce ayrılır (ekleme
  kimlikli kümelenmiş anahtarın son sayfa mandalında bekleyebilir), o arada büyük kimlikli satır commit olabilir ve küçük
  kimlikli satır henüz yoktur, beklenecek kilit de yoktur. Payın değeri ve testi `m3-search-node`'undur.
- Tepkiler buraya yazılmaz (aramayı etkilemez). Tablo ileride sunucu tarafı `rev` yakalamasına kaynak olacaksa (T8) tepki türü
  eklemeli bir enum değeri olarak gelir.
- Saklama: `changed_at`'e göre, kümelenmiş anahtarın başından `DELETE TOP (n)` (kimlik sırası zamana yakındır, ek indeks
  gerekmez). Süre, ölçülen en uzun yeniden kurma süresi ile izin verilen kesinti süresinin toplamından uzundur; süpürmek
  `m3-search-node`'un, süreyi denetlemek `yanki doctor`'undur.
- FK yoktur (mesaj kapsamındaki tabloların kuralı).

### Dosyalar (M4)

Kaynak `docs/m4-plan.md` T5, T6, T8–T13, K5, K7, K12; göç `M4Files` (aşağıda). Baytlar dosya payındadır (`IBlobStore`, "Dosya
deposu"), satırlar burada. Hiçbir dosya tablosundan `messages`'a yabancı anahtar yoktur (saklama mesajları partiyle siler);
mesaj kimliğine başvuran her sütun mesaj kimliği gösterimindedir (`binary(16)`, RFC sırası). Ek ve yükleme oturumu kimliği
**aynı** UUIDv7'dir: oturum açılırken süreç kaynağından (`UuidV7`) alınır, tamamlamada ekin kimliği olur; kümelenmiş anahtar
zaman sırasıyla sona ekler ve yinelenen tamamlama eki yalnız oturum kimliğiyle bulur.

**Kilit sırası** (T10, brief): takımlar → konuşmalar → konuşma üyeleri → ekler. Eke yazan her yol (gönderimde bağlama, tarama
sonucu, silmede işaretleme) önce konuşma satırını kilitler; `attachments.conversation_id` bunu ek satırına dokunmadan önce
bilmeyi sağlar. Pay G/Ç'si hiçbir SQL işleminin içinde yapılmaz: satır yazılır ve commit edilir, sonra paya dokunulur (ya da
tersi), aradaki yarım durumu süpürücü tamamlar.

**`upload_sessions`** — Süren yükleme (T8). PK `id binary(16)` kümelenmiş (her protokol çağrısı onu arar).
- `kind` (`AttachmentKind`), `thumbnail_of binary(16) NULL` (küçük resim yüklemesinin dosyası: dosyanın oturum kimliği, yani
  ek kimliği; dosya henüz tamamlanmamış olabilir), `conversation_id`, `uploader_id`, `state` (`UploadSessionState`).
- `file_name nvarchar(100)` (en çok 100 UTF-16 birimi, denetim karakteri yok), `media_type varchar(100)` (RFC 6838 kısıtlı ad
  karakterleri, küçük harf, parametresiz), `placeholder varchar(64) NULL` (blurhash base83), `width`, `height` `int NULL`
  (ikisi birlikte yok ya da her biri 1–65.535, `FileContract.AreValidImageDimensions`): hepsi açılışta doğrulanır (T10),
  tamamlamada eke kopyalanır. Sütun boyları `FileContract`'ın sabitleridir.
- `size_bytes bigint` (beyan), `part_size int` (`FileContract.PartBytes`, 8 MiB; oturum başına saklanır, ileride değişirse açık yükleme bozulmaz),
  `part_count int` (`ceil(size / part_size)`, en az 1).
- `created_at`, `expires_at` (açılış + `FileContract.UploadSessionLifetime`, 24 sa). `IX (expires_at)`: süpürücü süresi geçen açık ve iptal
  edilmiş oturumları (geçici nesne, parçalar, satır) ve işi silmeyen tamamlanmış oturumları bulur.
  `IX_upload_sessions_uploader_open (uploader_id, expires_at) INCLUDE (size_bytes) WHERE state = 0`: kullanıcı başına
  bağlanmamış yükleme sınırının açık oturum yarısı (T8; her yükleme açılışında): çağıranın süresi geçmemiş açık oturumlarının
  sayısı ve beyan edilen boyut toplamı, tek aralık. Tamamlanmış oturum `attachments`'tan sayılır, iptal edilen hiç sayılmaz.
- `CHECK`'ler: boyutlar negatif değil, `part_count >= 1`; `kind = 1` ancak ve ancak `thumbnail_of` doluysa; `width` ve
  `height` ikisi birlikte NULL ya da her biri 1 ile 65.535 arası (`ck_upload_sessions_dimensions`).
- Satır ve parçaları tamamlamadan sonra da durur: parçaları denetleyen iş onları okur, işini bitirince oturumu siler
  (parçalar `ON DELETE CASCADE` ile gider); silmeyen işin artığını süpürücü `expires_at`'ten bulur. Silme işin son adımıdır
  ve sonucun işleminin dışında, ayrı bir deyimdir: sonuç commit edilip yayımlandıktan (zararlı dosyada içeriği de silindikten)
  sonra gelir. Bu yüzden sonucu (örneğin "temiz") görüp dosyayı indiren bir istemci ya da sınama oturum satırını kısa bir süre
  daha bulabilir; satırların gittiğini sınayan, onu beklemelidir. Sonuçla silme arasında çöken işin bıraktığı oturumu iş
  yeniden teslim edildiğinde siler (`FileCheckProcessor.TidyDecidedAsync`, sonuç yeniden yazılmaz).

**`upload_parts`** — Alınmış parça. PK `(session_id, part_number)` kümelenmiş: bir oturumun parçaları anahtarın tek aralığıdır
(durum sorgusu, tamamlamanın "her parça var, boyutlar tutuyor" denetimi, işin parça parça karşılaştırması); aynı parçanın
ikinci gönderimi anahtara çarpar ve yanıt satırdan verilir (T8: kaydedilmiş parça yeniden yazılmaz). `part_number int`
protokoldeki gibi 1'den başlar (`CHECK part_number >= 1`; parçanın konumu `(part_number − 1) × part_size`). `size_bytes int`,
`sha256 binary(32)` (alınırken hesaplanan), `received_at`. FK `session_id → upload_sessions.id ON DELETE CASCADE` (küçük,
kısa ömürlü tablolar; denetim bir anahtar aramasıdır). Satır, parça paya yazılıp diske boşaltıldıktan **sonra** yazılır ve
aralığın orada olduğunun tek kanıtıdır.

**`attachments`** — Tamamlanmış dosya ya da küçük resim. PK `id binary(16)` kümelenmiş (= oturum kimliği).
- `kind`, `thumbnail_of` (küçük resmin dosyası; dosya başına en çok bir küçük resim), `conversation_id`, `uploader_id`.
- `message_id binary(16) NULL`, `position tinyint NULL` (mesajdaki sıra, 0–9): bağlama ikisini birlikte yazar; yalnız dosya
  bağlanır, küçük resim hep bağsızdır ve dosyasını izler (`ck_attachments_binding`).
- `object_key varchar(200)` (ikili harmanlama): son anahtar, **yerine almadan önce** yazılır (T8'in yinelenebilir
  tamamlaması); `stored_at NULL`: yerine almanın bittiği an, bilinmiyorsa NULL. Anahtar yalnız kimlikten yapılır. Bir mesaj
  eki ancak `stored_at` doluyken bağlayabilir.
- `file_name`, `media_type`, `size_bytes`, `placeholder`, `width`, `height`: oturumdan.
- `sha256 binary(32) NULL`: bütün dosyanın özeti; tamamlamadan sonra parçaları denetleyen iş yazar. Tamamlama o işi
  `file-check:{ek kimliği, N biçimi}` tekil anahtarıyla kuyruğa ekler. Dosya bütünüyle okunmadan biten ekte boş kalır (iş
  henüz çalışmadı, süresi doldu, iş ölü kutusuna düştü, uzunluğu kayıtla uyuşmadı, içeriği kayboldu, dosya sistemi onu
  okunmadan reddetti, zararlı dosyanın küçük resmi, parça adımında reddedilen yükleme): her okuyan boşu "özet yok" diye okur
  (indirme ve önizleme vermez, admin listesi ve denetim satırı `null` yazar), hiçbir yol onu boş bir özet saymaz.
- `scan_status` (`ScanStatus`), `scan_detail` (`ScanDetail`, yalnız taranamadı ve taranmadı durumlarında), `scanned_at` (durumun
  Pending'den çıktığı an), `scanned_by nvarchar(128)` (son durumu yazan düğüm). İçeriği pay ulaşılabilirken paydan kaybolan ek
  (`ContentMissing`) `content_deleted_at`'i de alır: içerik yoktur, süpürücünün yerine alma geçişi onu her turda yeniden okumaz.
- `has_preview bit`: telin "önizlemesi var"ı. Anlamı: dosyanın temiz ya da taranmadı durumunda biten bir küçük resmi var ve
  dosyanın kendisi zararlı ya da taranamadı durumunda değil (taranan küçük resim saymaz; dosya taranırken de 1 olabilir;
  `docs/protocol.md`, `hasPreview` satırı). Önizleme ucunun onu verip vermediği dosyanın kendi indirmesiyle aynı kurala bağlıdır:
  taranmadı durumundaki küçük resim yalnız politika taranmamış indirmeye izin verdiği sürece verilir (K5), bu her istekte yeniden
  denetlenir; izin yokken uç 404 döner. İstemci önizlemeyi isteyip istemeyeceğine elindekiyle karar verir (ekin durumu ve
  bağlantıda duyurulan politika değeri); önizleme ucunun 404'ünü o görünüm için kesin sayar, yer tutucuyu çizer ve yeniden
  denemez. Bayrak sonuç anında 0 yazılmaz, çünkü yönetici taranmamış indirmeye sonradan izin verirse önceden gönderilmiş
  mesajların önizlemeleri de gelir; sonuç anında yazılan 0 bir daha 1 olamazdı (`m4-files-integration`, liderin kararı).
  Küçük resmin taraması bitince iş dosyanın satırına yazar, okuma yolları birleştirme yapmaz. Zararlı ya da taranamadı
  durumundaki dosyada ve işaretlenmiş (`deleted_at`) küçük resimden hiçbir zaman 1 olmaz.
- `created_at` (tamamlama anı), `deleted_at NULL` (silinmek üzere işaretli: bağlı olduğu mesaj silindi, yükleme iptal edildi ya
  da bağlanmamış yüklemenin süresi geçti; içeriği sonra süpürücü ya da iptalin kendisi kaldırır, ardından satırı siler; tarama
  işi işaretli satırı denetlemez),
  `content_deleted_at NULL` (içerik silindi, satır kalır: zararlı dosya, K7).
- `CHECK`'ler: boyut negatif değil; `width` ve `height` ikisi birlikte NULL ya da her biri 1 ile 65.535 arası
  (`ck_attachments_dimensions`); bağlama kuralı; tür ve `thumbnail_of` birlikte.

| İndeks | Sorgu (okuyan paket) |
|---|---|
| PK `id` | İndirme ve önizleme, bağlama (`id IN (...)`), parçaları denetleyen iş, yinelenen tamamlama |
| `UQ (object_key)` | Süpürücü: satırı yazılmadan yerine alınmış dosya (listelenen anahtar burada aranır) |
| `IX (message_id, position) INCLUDE (kind, file_name, media_type, size_bytes, width, height, placeholder, scan_status, has_preview) WHERE message_id IS NOT NULL` | Mesaj okuma yolları (gönderimin yayını, geçmiş, `/sync` satırı, yakalama, `/changes`): bir mesajın ekleri sırasıyla, bütün tel alanlarıyla, arama yapmadan; silme yolunun mesajın eklerini bulması (m4-files-message); arama düğümünün beslemesi (yeni mesajlar, yeniden kurma, değişiklikler, onarım): dosya mesajının eklerinin adı, türü ve boyutu (m4-search-files) |
| `UQ (thumbnail_of) WHERE thumbnail_of IS NOT NULL` | Önizleme GET'i ve küçük resmin taranması dosyanın küçük resmini bulur; dosya başına tek küçük resim; süpürücü silinen dosyanın küçük resmini bulur |
| `IX_attachments_unbound (created_at) WHERE message_id IS NULL AND kind = 0` | Süpürücü: yedi günü geçmiş bağlanmamış dosyalar, en eskisi önce; bağlama "süresi geçti" reddi için yaşa bakar |
| `IX_attachments_pending (created_at) WHERE scan_status = 0` | Tarama kuyruğu (T13): canlı işi olmayan Pending ekler (her biri için `jobs`'un `UQ (dedupe_key)`'inde bir arama) ve tarama süresini aşanlar |
| `IX_attachments_unstored (created_at) WHERE stored_at IS NULL` | Süpürücü: yarıda kalmış yerine alma (anahtar yazılmış, taşımanın bittiği bilinmiyor) |
| `IX (deleted_at) WHERE deleted_at IS NOT NULL` | Süpürücü: silinen mesajın ekleri |
| `IX_attachments_by_state (scan_status, created_at) INCLUDE (kind, conversation_id, uploader_id, message_id, media_type, size_bytes, sha256, scanned_at, content_deleted_at) WHERE scan_status IN (2, 3, 4)` | Admin panelinin dosya listeleri (`state` = `harmful`, `failed`, `not-scanned`; yalnız dosyalar, `kind = 0`; yeniden eskiye, imleç `(created_at, id)`): sayfa başına tek geriye doğru aralık. Zararlı listesinin okuduğu her sütun (`id`, `media_type`, `size_bytes`, `created_at`, `scanned_at`, `uploader_id`, `sha256`, `content_deleted_at`) indekstedir; taranamadı ve taranmadı listeleri ayrıca `scan_detail` ve `scanned_by`'ı okur, indeks bunları taşımaz: sayfanın her satırı için birincil anahtardan bir arama (en çok 501). Hiçbir liste `file_name`, `conversation_id` ya da `message_id` okumaz (`AdminFileStore`); süpürücü: içeriği henüz silinmemiş zararlı dosyalar |
| `IX_attachments_uploader_unbound (uploader_id, created_at) INCLUDE (kind, thumbnail_of, size_bytes, deleted_at) WHERE message_id IS NULL` | Kullanıcı başına bağlanmamış yükleme sınırı (T8; her yükleme açılışında, m4-files-upload): çağıranın tamamlanmış ve bağlanmamış dosyaları ve küçük resimleri, sayıları ve boyut toplamları. Aralık `created_at > şimdi − 7 gün − 24 sa`'ten başlar (küçük resim dosyasından en çok 24 saat önce tamamlanabilir); küçük resim dosyası bağlanana kadar sayılır: `thumbnail_of` dosyanın satırına anahtarla gider. Açık oturumlar `upload_sessions`'tan eklenir |

**`scanner_proofs`** — Düğüm başına bir satır, PK `node_id nvarchar(128)`: tarayıcının kanıtı (T13 (b), `m4-files-av` (a) ile
düzeltildi). `provider` (kayıttan okunan sağlayıcı kimliği), `provider_version`, `proven_size_bytes` (taranan arabelleğin
boyutu: bugünkü kuralda arabellek yalnız sınama metnidir, ürünün kanıtında 68), `detected bit` (sağlayıcı sınama metnini
algıladı mı; başarısız deneme de yazılır), `checked_at`. "Temiz" yalnız satırı `detected = 1` olan, şu anki sağlayıcıyı ve
sürümü adlandıran ve en uzun ömründen genç kanıtı olan düğümde verilir; boyut ve dosya sınırı kurala girmez. `m4-files-av`'den
önceki kuralın satırı (metin, dosya sınırı büyüklüğündeki arabelleğin sonunda) `detected = 1` ise bugünkü kanıtın kanıtladığını
(sağlayıcı AMSI üzerinden algılama bildiriyor) daha zor bir yerde kanıtlamıştır ve her satır gibi okunur; o kural hiç geçmediği
için böyle bir satır bilinmez. Satırı `yanki doctor --prove-scanner` ve `worker` düğümünün kendiliğinden yenilemesi yazar;
tarama işi kendi satırını, `yanki doctor` hepsini okur. Başka indeks yok.

**`file_share_checks`** — Düğüm başına bir satır, PK `node_id`: düğümün payı kendi (hizmet) kimliğiyle son denetimi.
`identity nvarchar(256)`, `available bit`, `failed_step` (`ShareProbeStep`), `error_code int` (HRESULT), `latency_ms`,
`checked_at` (SQL Server'ın saati). Düğüm sonuç değişince ve en az dakikada bir yazar; `yanki doctor` başka bir hesapla
çalıştığı için hizmet kimliğinin erişimini buradan söyler.

**`file_policy`** — Yöneticinin dosya politikası (K5, K7), en çok bir satır (`id tinyint`, `CHECK (id = 1)`), bütün
düğümler aynı satırı görür: `max_file_bytes` (`CHECK` 1 ile 134.217.728 (128 MiB) arası, tarama açık da kapalı da),
`blocked_extensions varchar(6600)` (küçük harf, noktasız, virgülle ayrılmış; en çok 200 × 32 karakter ve 199 ayırıcı),
`allow_unscanned_download bit`, `updated_at`, `updated_by`. Satır yoksa sözleşmenin varsayılanları geçerlidir (100 MiB,
varsayılan liste, `false`; `docs/protocol.md` "Dosya yönetimi (M4)"); `Yanki:Files` politikayı taşımaz. `FilePolicyReader`
(Yanki.Files) okur ve 30 sn önbellekler; yükleme açılışı, indirme (taranmadı durumundaki dosya, her istekte) ve `Welcome` onu
kullanır.

**`desktop_releases`** — Yayınlanmış masaüstü paketleri (T5, T6), sürüm başına bir satır, yalnız pakete ait olanlar: PK
`version varchar(13)` kümelenmiş (ikili harmanlama; `MAJOR.MINOR.BUILD`, en çok `255.255.65535`; paket GET'i, yayınlamanın
"henüz yayımlanmamış" denetimi, geri çekme ve zarfın sürümü onu arar, tabloda bir avuç satır vardır), `package varbinary(max)`
(Authenticode imzalı MSI; yalnız paket GET'i okur), `package_size bigint` (`CHECK >= 1`), `package_sha256 binary(32)`,
`published_at`, `withdrawn_at NULL` (`yanki updates withdraw`; geri çekilen sürümün paket GET'i `404`'tür, sonraki hiçbir zarf
onu adlandıramaz). Paket SQL'dedir: bütün düğümler aynı satırı görür, yedeğe girer, paya bağlı değildir. Neyin sunulduğunu bu
tablo değil zarflar söyler.

**`desktop_update_envelopes`** — İmzalı güncelleme zarfları (`docs/protocol.md` "Güncellemeler (M4; T5, T6)"), zarf başına bir
satır, hiç değişmez: yayınlama da geri çekme de `sequence`'i daha büyük yeni bir satır ekler. PK `sequence bigint` kümelenmiş
(`CHECK >= 1`), `key_id char(16)` (ikili harmanlama, `CHECK` 16 küçük onaltılık rakam), `manifest varbinary(max)` (bildirimin
imzalandığı UTF-8 JSON baytları), `signature binary(64)` (ECDSA P-256 / SHA-256, IEEE P1363 `r ‖ s`), `version varchar(13) NULL`
(zarfın sunduğu sürüm; geri çekme zarfı hiçbirini sunmayabilir; FK `→ desktop_releases.version`, EF'in `IX (version)`'u yalnız
anahtar denetimine yarar), `stored_at`. Bildirim ucunun okuması "`sequence`'i en yüksek zarf"tır: `TOP (1) … ORDER BY sequence
DESC`, PK'de tek geriye doğru arama; yayınlama ve geri çekmenin "saklanan her zarftan büyük" denetimi aynı satırı okur.

**Tarama kuyruğu (T13) `jobs`'tan ne ister.** Yeni sütun ve indeks gerekmez. (a) İşin kendi bayatlık süresi
(`Yanki:Files:ScanJobStaleSeconds`): `IJobQueue.RequeueStaleAsync(jobType, lockTimeout)` yalnız o türün bayat taleplerini geri
alır, `jobs`'un `IX (locked_at) WHERE state = 1` indeksiyle (tür artık koşuldur; çalışan iş sayısı işçi eşzamanlılığıyla
sınırlıdır). Türsüz `RequeueStaleAsync(lockTimeout)` değişmedi ve bütün türlere uygulanmaya devam eder; bu yüzden türün
süresi ancak türsüz süreden (dizin eşitlemesinin `StaleJobTimeout`'u, 1 sa) kısaysa işe yarar. (b) Bekleyen ve canlı işi olmayan ek, tamamlamada
kuyruğa eklenen işin tekil anahtarı `file-check:{ek kimliği, N biçimi}` olursa `IX_attachments_pending` üzerinde gezip her ek
için `jobs`'un `UQ (dedupe_key) WHERE … state < 2` indeksinde tek aramayla bulunur. (c) Ölü kutusuna düşen işin eki, iş
yükündeki ek kimliğinden bulunur.

**Süpürücünün dört durumu** (plan §4, m4-files-sweeper; sıra her yerde önce blob, sonra satır; pay G/Ç'si silme işleminin
dışında): silinen mesajın eki (`deleted_at`), yedi günü geçmiş bağlanmamış yükleme (`IX_attachments_unbound`), satırı
yazılmadan yerine alınmış dosya (`files/{yıl}/{ay}/` ay ay listelenir, `UQ (object_key)`'de aranır) ve silinemeyen zararlı
dosya (`scan_status = 2 AND content_deleted_at IS NULL`). Silinen mesajın eki `DeletedContentGraceDays` sonra gider (eski bir
yedek mesajı geri getirdiğinde dosyası payda olsun diye); hiçbir mesajın bağlamadığı işaretli satır (iptal edilmiş yükleme,
süresi geçmiş bağlanmamış yükleme) beklemeden, bir sonraki geçişte gider. Hiçbir satırın adlandırmadığı son dosya silinmez,
sayılır (liderin kararı; `docs/operations.md` §13.4). Ayrıca süresi geçen oturumlar (`IX (expires_at)`, geçici nesneler
`tmp/` altında) ve yarım yerine almalar (`IX_attachments_unstored`). Küçük resim kendi başına süpürülmez: dosyası silinince
(`UQ (thumbnail_of)`) ya da dosyasının oturumu süresi geçince birlikte gider. Mesaj silme yolu (m4-files-message) mesajın
eklerine, konuşma kilidinin altında, aynı işlemde `deleted_at` yazar; içeriği süpürücü sonra kaldırır.

**Dalga 1'in dikişleri** (`Yanki.Core/Files`; beş dosya paketi birbirinin kodunu görmeden bunlara dayanır):

- **Tamamlamadan sonraki iş** (`FileJobs`): tür `FileJobs.CheckJobType` = `file-check`, tekil anahtar
  `FileJobs.CheckDedupeKey(id)` = `file-check:{id:N}`, yük `FileJobs.CheckPayload(id)` / `FileJobs.TryReadCheckPayload` (yalnız
  ek kimliği). Kuyruğa ekleyen m4-files-upload'ın tamamlamasıdır (`FileJobs.EnqueueCheckAsync`; yinelenen tamamlama yeni iş
  eklemez), işleyen `worker` düğümünde m4-files-scan'dir.
- **Sonucun yazımı** (`IAttachmentVerdictWriter.WriteAsync(AttachmentVerdict, ct)` → `VerdictPublication?`): çağıran
  m4-files-scan, uygulayan m4-files-message (mesaj yazma yolunun sahibi). Tek işlemde, kilit sırası konuşmalar → ekler: ek
  satırı (durum, ayrıntı, bütün dosyanın SHA-256'sı, tarayan düğüm, an); temiz bulunan küçük resimde dosyanın
  `has_preview`'ı (zararlı dosyada küçük resminin durumu ve `has_preview = 0`); ilgili dosya silinmemiş bir mesaja bağlıysa ve
  yazım mesajın görünüşünü değiştirdiyse o mesajın yeni `rev`'i. Dönüş yayınlanacak `(ConversationId, MessageId, Rev)`'dir;
  bağlanmamış ek, silinmiş mesaj ya da değişiklik yapmayan sonuç için `null` (`rev` harcanmaz). `rev` alan yazım aynı işlemde
  o `rev`'in `file-verdict-publish` işini de yazar (yük `FileJobs.VerdictPublishPayload` / `TryReadVerdictPublishPayload`:
  konuşma, mesaj, `rev`; tekil anahtar `file-verdict-publish:{messageId:N}:{rev}`): `WriteAsync` döndükten sonra yayın
  güvencededir.
- **Yazılmış sonucun yayını** (`IAttachmentVerdictPublisher.PublishAsync(VerdictPublication, ct)`): uygulayan
  m4-files-message; yalnız veri yoluna katılan (`api`) düğümde çalışır. Güvenceli çağıranı `api` düğümündeki
  `file-verdict-publish` işleyicisidir. `api` taşıyan düğümde tarama onu ayrıca doğrudan çağırabilir (yalnız daha erken yayın;
  işin tekrarı istemciye zararsızdır); `worker` taşıyıp `api` taşımayan düğüm yazımdan sonra hiçbir şey yapmaz. Hiçbir
  çağıran işi kendisi kuyruğa eklemez (`FileJobs.EnqueueVerdictPublishAsync` gerekmez). Bu dalgada iki arayüzün
  gerçek uygulaması kaydedilmez; hiçbir kod onları çözmediği için ana makine onlarsız açılır, varsayılan kayıt yoktur.

#### Dosya deposu (`IBlobStore`)

`Yanki.Core.Files.IBlobStore`, uygulaması `Yanki.Files.ShareBlobStore` (pay ya da yerel klasör; yol yoldur).
- **Anahtarlar** yalnız `BlobKeys`'ten gelir: `tmp/{id}` (oturumun geçici nesnesi), `files/{yıl}/{ay}/{id}` (ay UUIDv7'nin
  kendi zamanıdır; süpürücü bir ayı listeler, hiçbir klasör sınırsız büyümez), `probe/{rastgele}` (pay denetimi). Anahtar küçük
  harf ASCII bölümlerden oluşur, `.`/`..` bölümü ve kullanıcının verdiği ad taşımaz; her çağrı başka bir anahtarı reddeder ve
  yolun kökün altında kaldığını ayrıca denetler.
- **Geçici nesne**: bir kez oluşturulur (`CreateNew`, okuma/yazma paylaşımı; varsa başarı), sonra herhangi bir düğümdeki
  yazarlar kendi aralıklarına yazar (`Open`/`Write`, okuma ve yazma paylaşır, **silmeyi paylaşmaz**) ve `FlushAsync` ile diske
  boşaltır. Yazar açıkken yerine alma paylaşım ihlaliyle reddedilir (`BlobBusyException`, "yeniden dene"): geç kalan bir yazma
  son dosyayı bozamaz (ön çalışma, 2. nokta).
- **Okuma**: aranabilir, tamponsuz akış; uzunluğu nesnenin uzunluğudur; okuma, yazma ve silmeyi paylaşır (yerine almayı ve
  silmeyi engellemez). Aralık okuması akışta konuma gitmektir.
- **Yerine alma** üzerine yazmaz; kaynağı olmayan ve hedefi olan yineleme `AlreadyMoved` döner, ikisi de varsa
  `BlobConflictException`.
- **Kesinti "bulunamadı" değildir**: kök yoksa ya da erişilemiyorsa her çağrı (listeleme dahil) `BlobStoreUnavailableException`
  verir ve `IFileShareStatus`'u erişilemez yapar; süpürücü bir kesintiyi eksik dosya ya da boş liste sanamaz. Kök klasörü depo
  hiç oluşturmaz.
- **Her çağrının sınırı vardır** (`ShareProbeTimeoutSeconds`): sınırı aşan çağrı da kesintidir
  (`BlobStoreUnavailableException`, durum erişilemez, adım `Timeout`). Çağrılar çağıranın iş parçacığında değil deponun sınırlı
  işçilerinde koşar (`Yanki:Files:ShareCallWorkers`); okuma ve yazma iş parçacığı tutmayan G/Ç'dir, çağrı başına en çok 1 MiB,
  ve onları başlatan çağrı da bir işçide yapılır (eşzamanlı tamamlanan bir yazma isteği değil işçiyi tutar, sınırı vardır);
  bu işçiler ayrı bir G/Ç yoludur (aynı sayıda, açmaların ve boşaltmaların arkasında beklemez), denetiminkiler denetimin
  kendi işçisinde başlatılır.
  Okuma akışının uzunluğu açıldığı andaki uzunluktur ve akış yalnız eşzamansız okunur. Çağıranı gittikten sonra dönen bir
  çağrının sonucu atılır (geç açılan dosya kapatılır, geç gelen hata payı işaretlemez); geç tamamlanan bir oluşturma ya da
  yerine alma payda bir nesne bırakabilir, kuralları değişmez (oturumsuz geçici nesneyi süpürücü kaldırır, yerine alma
  yinelenebilir).
- Depo SQL'e dokunmaz; çağıran da pay G/Ç'si boyunca SQL işlemi açık tutmaz.

### Aramalar (M5)

Kaynak `docs/m5-plan.md` T1, T3–T6, T9–T11, P1–P5 ve ortak sözlük; göç `M5Calls` (aşağıda). İki tablo ilk göçten beri vardır
ve M5'ten önce hiçbir kod onlara yazmadı; M5 yalnız boş bırakılabilir, varsayılansız sütun ve indeks ekler. Aramanın doğrusu bu
satırlardır (T1): her geçiş aramanın `version`'ına ve yerine bağlı tek bir korumalı yazmadır (`ICallStore.ApplyAsync`: `WHERE id
= @id AND version = @version AND media_node IS NOT DISTINCT FROM @node AND media_room_id IS NOT DISTINCT FROM @room`), ya kazanır
ve sürümü bir artırır ya da hiçbir şey değiştirmeden bulduğu durumu döner. Yerleştirme (`SetPlacementAsync`) sürümü artırmaz;
taşımadan (T6) önce verilmiş bir karar korumadaki yer yüzünden kaybeder ve taşınmış arama üzerinde yeniden verilince eski düğümün
olayı yok sayılır. Var olan bir yeri değiştiren yerleştirme (oda yeniden kuruldu, P29, ya da taşındı, T6) aynı kısa işlemde
`media_moved_at`'i yazar ve aramanın oturan bütün satırlarının `media_gone_at`'ini o ana getirir (P46, P48'in özel hâli; `CASE`
ile: ilk yerleşim ve aynı yerin yeniden yazılması ikisini de değiştirmez). Hangi olayın
hangi durumda neye yol açtığı ve yarışların kararı saf `CallStateMachine`'dedir (`Yanki.Core/Calls`). Depo yalnız arama
tablolarına dokunur (önce `calls`, sonra `call_participants`): kilit sırasında aramalar sondadır ve arama işlemi hiçbir zaman
LiveKit'e ya da aktarıcıya yapılan bir çağrıyı kapsamaz. FK yoktur (geçmiş tablolarının kuralı). "Canlı" her yerde
`state < 2`'dir.

**`calls`** — Bir arama ya da toplantı.
- İlk göçten: `id` (sıralı GUID), `conversation_id` (bağlantılı toplantıda NULL), `kind`, `state`, `started_by`, `room_name`
  (`UQ`; LiveKit oda adı = aramanın kimliğinin kanonik metni), `started_at`, `answered_at` (ilk etkin olduğu an), `ended_at`,
  `participant_count` (en çok aynı anda oturan). **Kullanılmayanlar**: `end_reason` (yerine `outcome`) ve `recording_key`
  (kayıt v1.1'dir); M5 bunları yazmaz.
- M5: `version bigint` (her yazmada bir artar; oluşturmada 1), `ring_deadline datetime2(3)` (çalmanın bittiği an; **yalnız bir
  satır `RINGING` iken dolu**: çalma kişinindir, grupta biri yanıtlayınca ötekiler bitişe dek çalar; hiçbir satırı çalmayı bırakan
  yazma onu NULL yapar, `CallDecision.RingDeadline`; toplantıda hep NULL), `outcome tinyint` (`CallOutcome`; canlıyken 0, bitişte bir kez yazılır), `start_request_id uniqueidentifier`
  (başlatmanın istek kimliği), `media_node varchar(32)` ve `media_room_id varchar(64)` (odanın yeri ve LiveKit'in oda kimliği;
  yerleşene kadar NULL; ikili harmanlama), `webinar bit` (toplantı dışında 0), `link_secret binary(32)` (bağlantılı toplantının
  sırrı; olduğu gibi saklanır, sabit zamanlı karşılaştırılır, günlüğe yazılmaz, yalnız toplantının içindekilere döner; bağlantı
  aramanın kimliğini ve sırrı taşır, sırra indeks yoktur), `media_moved_at datetime2(3)` (göç `M5CallsMovedAt`, P46: yerleşimin
ilkinden sonra son değiştiği an; hiç değişmediyse NULL; yalnız korumalı yerleştirme yazar; P48'den beri kayıt içindir, hiçbir
ifade okumaz: yerleşimin değişmesi koltukları `call_participants.media_gone_at` ile işaretler; hiçbir indekste değildir), `title nvarchar(2000)` (grup adı gibi sınırlı), `card_message_id
  binary(16)` (arama kartının mesaj kimliği, mesaj kimliği gösteriminde; yazılana dek NULL; kart bırakmayan konuşma araması,
  yani odası hiç yerleşmeden biten arama (P20) ya da konuşması artık olmayan arama, burada sıfırlardan oluşan kimliği taşır:
  hiçbir mesajın kimliği değildir ve aramayı `IX_calls_uncarded`'dan çıkarır, kurtarma onu yeniden okumaz). Sütunlar boş bırakılabilir çünkü
  var olan tabloya eklendiler; M5'in her satırı hepsini yazar.

| İndeks | Hizmet ettiği sorgu |
|---|---|
| `UQ (room_name)` | (ilk göç) oda adından arama |
| `IX (conversation_id, started_at) WHERE conversation_id IS NOT NULL` | (ilk göç) konuşmanın arama geçmişi |
| `IX (state) WHERE state < 2` | (ilk göç) bütün canlı aramalar, sayfa sayfa (`ICallStore.ReadLiveCallsAsync`): anahtar kümelenmiş `id`'yi de taşır, imleç `(state, id)`'dir (`WHERE state < 2 AND (state > @state OR (state = @state AND id > @id)) ORDER BY state, id`; sıralama yok, biten aramalar taranmaz). Küme bağlantısı geri gelince onarımın okuması (T1 d; düğüm, bağlantısı olan kişilerinkini ayıklar) ve mutabakatın hiçbir düğüm listesinin kapsamadığı canlı aramaları (hiç yerleşmemiş ya da artık yapılandırılmamış düğümdeki) ve oturumu biten koltukları bulması |
| `UX_calls_live_conversation UNIQUE (conversation_id) INCLUDE (kind, state, version, started_by, started_at, ring_deadline, webinar) WHERE conversation_id IS NOT NULL AND state < 2` | **Konuşma başına tek canlı arama (T3), veritabanı zorlar**: ikinci başlatma, ifadeler hangi sırayla gelirse gelsin (ekleme ya da biten aramayı yeniden canlandıran güncelleme) bu indekste 2601 hatasıyla kaybeder; `CallSchema.IsLiveConversationConflict` bunu başka her hatadan ayırır ve depo `LiveCallExists` ile canlı aramayı döner (başlatan ona katılır). Bağlantılı toplantı (konuşmasız) süzgecin dışındadır. Ayrıca "çalan ve süren aramalarım"ın ikinci yarısı: kişinin her üyeliği için anahtar araması olmadan tek arama |
| `UX_calls_start_request UNIQUE (started_by, start_request_id) WHERE start_request_id IS NOT NULL` | Başlatmanın (ve bağlantılı toplantı oluşturmanın) yinelenmesi: aynı istek aynı aramayı adlandırır (`CallSchema.IsRepeatedStart`) |
| `IX_calls_ringing (ring_deadline) INCLUDE (version) WHERE state < 2 AND ring_deadline IS NOT NULL` | T4: çalma süresi işinin "süresi geçenler" araması (`ring_deadline <= @due`), her `api` düğümünün kendi yeniden duyurusunun sayfalı okuması (P70; anahtar `(ring_deadline, id)` sırasıyla); kaybolan ya da sahipsiz kalan çalma süresi işinin işi buradan yeniden bulunur. `ring_deadline` tam bir satır çalarken dolu olduğundan çalan arama ile öteki üyeleri hâlâ çalan sürmekte olan grup araması aynı ucuzlukta bulunur, yanıtlanmış arama son çalması bitince indeksten çıkar. SQL Server süzgeçli indeksi yalnız sorgunun kendi koşulu süzgecin tamamını sabitlerle (parametreyle değil) kapsadığında kullanır: tarama iki terimi de yazar (`WHERE state < 2 AND ring_deadline IS NOT NULL ORDER BY ring_deadline`); yalnız `ring_deadline IS NOT NULL` yazan sorgu indeksi kaçırır ve `calls`'u okur. (`state = 0` süzgeci sürmekte olan aramanın çalan satırlarını göremezdi; yalnız `state < 2` süzgeci her yanıtlanmış grup aramasını ömrü boyunca indekste tutardı.) |
| `IX_calls_live_node (media_node) INCLUDE (media_room_id, version) WHERE state < 2 AND media_node IS NOT NULL` | T4: mutabakatın düğüm başına canlı aramaları; T6: yerleştirme için düğüm yükleri (oturanlar sonra `call_participants`'ın anahtarında sayılır) |
| `IX_calls_uncarded (ended_at) WHERE state = 2 AND card_message_id IS NULL AND conversation_id IS NOT NULL` | T10: kartı henüz yazılmamış biten konuşma aramaları, en eskisi önce: düğümle kaybolan kart işinin işi yeniden bulunur. Yalnız birikmiş işi taşır |

**`call_participants`** — Bir kişinin bir aramadaki satırı; PK `(call_id, user_id)`: kişi başına arama başına tek koltuk (T5).
Çalan aramada arayan ve çaldırılan herkes için, toplantıda en az bir kez katılan herkes için satır vardır. Satırın durumu kişinindir:
çalması (`RINGING` → kabul, ret ya da bitişte `MISSED`) aramanın durumundan bağımsız sürer; bir kişinin cevapsız araması, satırının
`MISSED` bitmesidir (push kuralı buradan okur; `docs/protocol.md` "Arama kartı ve konuşmada süren arama").
- İlk göçten: `state`, `invited_at` (çaldırıldığı ya da ilk katıldığı an), `joined_at` (koltuğu son aldığı an), `left_at`,
  `duration_seconds`. **Kullanılmayan**: `device_id` (telde cihaz kimliği yoktur, P2; koltuğu istek kimliği tutar).
- M5: `role tinyint` (`CallParticipantRole`), `seat_request_id uniqueidentifier` (koltuğu tutan kabul ya da katılım isteği;
  oturmuyorken NULL), `seat_session_id uniqueidentifier` (o isteğin geldiği oturum; bitince sunucu kişiyi çıkarır, P1),
  `media_session_id varchar(64)` (koltuğu tutan bağlantının LiveKit oturum kimliği; eski bağlantının webhook'u yenisini kapatamaz),
  `media_gone_at datetime2(3)` (göç `M5CallsMediaGone`, P48: oturan koltuğun medyasının şu andan beri olmadığı; LiveKit'in ayrılış
  olayı, mutabakatın "odada yok" bulması ya da aramanın yerinin değişmesi yazar, aynı koltuğun yeni medya oturumu ve satırın
  oturmaktan çıkması NULL yapar; 45 saniyeden eskiyse mutabakat koltuğu ayrılmış bulur; aramanın okumasıyla okunur, hiçbir
  indekste değildir),
  `removed_by uniqueidentifier`, `removed_at datetime2(3)` (çıkarılan: durum 6; çıkarılanların listesi budur ve o kişiye bu
  arama için hiçbir cihazdan belirteç verilmez). `removed_by`'ı yöneticinin süren aramalar listesi çıkarılan satırda
  çıkaran olarak gösterir (P47 b; kişilerin kendi arama yanıtlarında yoktur).

| İndeks | Hizmet ettiği sorgu |
|---|---|
| PK `(call_id, user_id)` kümelenmiş | Arama ve kişiden katılımcı; bir aramanın bütün katılımcıları (mutabakat, çıkarılanlar listesi, oturan sayısı, katılımcı sınırı) |
| `IX (user_id, invited_at)` | (ilk göç) "arama geçmişim" |
| `IX_call_participants_live_user (user_id) INCLUDE (state, role, seat_request_id) WHERE state IN (1, 2)` | "Çalan ve süren aramalarım"ın ilk yarısı: kişinin çalan ya da oturduğu satırlar. Aramanın her bitişi çalan satırları cevapsız, oturanları ayrıldı yapar (`CallStateMachine`), indeks yalnız canlı satırları taşır |

**Arama kartının saklanması** (T10). Türü `call` (3) olan mesajın kartı (aramanın kimliği, türü, sonucu, başlangıcı, süresi)
mesaj satırının kendisinde, `messages.metadata` sütunundadır: Core'da bir kez tanımlı tek sabit biçimle (`CallCardForm`;
sürümlü bir JSON dizisi, 46–67 ASCII karakter, ör. `[1,"0193c8a1b2c3d4e5f60718293a4b5c6d",1,1,1797238800123,754]`: biçimin sürümü,
tiresiz kimlik, saklanan tür ve sonuç sayıları, başlangıç Unix milisaniyesi, süre saniyesi). Sütunun `ISJSON` denetimi onu kabul
eder. Geçmiş, değişiklikler, eşitleme ve oynatma kartı zaten okudukları sütunla taşır: **birleştirme yoktur ve hiçbir okuma
yolunun SQL'i değişmez**; `ChatMessageRecord.Call` onu yalnız türü `call` olan mesajda çözer, tel eşlemeleri (`ChatFrames`,
`ChatHttp`) kartı `call` olarak yazar, saklanan metni hiçbir zaman `metadata` olarak göndermez. Silme `metadata`'yı zaten boşalttığı
için kart da gider. Biçimin en kısa hâli (46) boyut formülünün kart terimine (`CallCardUnits`, 43) eşit ya da büyüktür: tepkinin
"gövde + `metadata` birimleri" ölçümü kartı değişmeden sayar. Arama dizini yalnız gövdeyi okur, kartı dizinlemez. Kartı yazan
`m5-calls-jobs`'tır (`CallCardForm.Encode` satırın içeriğini verir).

**Kartın yazılması** (`Yanki.Data.Chat.SqlCallCardWriter`, `m5-calls-jobs`). Tek parti, kısa tek transaction: önce aramanın
satırı okunur (bitmiş mi, bu konuşmanın mı, gönderen başlatan mı, kart kaydı var mı; değilse hiçbir şey yazılmaz), sonra
`conversations` satırı `seq` için kilitlenir (`last_seq + 1`, `members_rev` aynı ifadede okunur, `last_message_at`), sonra
`calls.card_message_id` `WHERE card_message_id IS NULL` ile yazılır ve satır yoksa geri alınır (ikinci yazıcı hiçbir `seq`
harcamaz), en son mesaj eklenir: tür 3, gövde NULL, kart `metadata`'da, `client_msg_id` başlatan ile aramadan türetilen anahtar
(sürüm 8 UUID: sabit bir alan adı, başlatanın ve aramanın kimliğinin SHA-256'sı). Başlatanın istemcisi o anahtarı önce kendi
bir mesajı için kullandıysa kart, sürecin UUIDv7 kaynağından yeni bir anahtar alır: kartı tek yapan anahtar değil, arama
satırıdır; türetilen anahtar boşsa kullanılır (`docs/m5-plan.md` P31 (b); protokol de böyle söyler). Üyelik kanıtı
istenmez; `conversation_members`'a dokunulmaz (kimsenin okuma imleci ve anma sayacı oynamaz, P12). Kilit sırası
`conversations` → `calls`'tır (aramalar sonda). Arşiv denetlenmez: kart arşivlenmiş konuşmaya da yazılır; kart olanın
kaydıdır ve arşivleme geçmişi değiştirmez (`docs/m5-plan.md` P31 (a)). Düzenleme partisi türü 3 olan mesajı gönderenin koduyla
reddeder (`NotSender` → `FORBIDDEN`).

**Arama işleri** (`m5-calls-jobs`; satır düzeni `m5-integration-merge`). `jobs` tablosunda yinelenen iş yoktur: iki zincir
(`call-ring` ve `call-reconcile`) her biri **tek bir satırdır**, türü tekilleştirme anahtarıdır. Zamanı gelen satırı bir düğüm
talep eder (kuyruğun kendi talep ifadesi) ve geçişi koşar; geçiş bitince aynı düğüm satırı geri koyar: bekleyen, bir aralık
sonrasına, sonraki geçişin durumunu taşıyan (`IJobQueue.RescheduleAsync`; talebin `attempts` değeriyle çitlenmiş, birincil
anahtarda tek `UPDATE`). Geçiş arkasında satır bırakmaz: zincir ne kadar koşarsa koşsun tabloda zincir başına bir satır
vardır (önce her geçiş işini tamamlayıp ardılını ekliyordu: günde ~31.700 tamamlanmış satır, saklama süresi olan yedi günde
~220.000, her kurulumda, aramalar açık olsun olmasın). `attempts` çit olarak kalır ve her geçişte bir artar (satırın
yaşadığı geçiş sayısı); `max_attempts` her biten geçişte `attempts + 100` olur, böylece yalnız art arda yüz kaybedilen talep
satırı ölü kutusuna atar (sonraki öneri zinciri yeniden başlatır). Kümede zincir başına tek satır, bekleyen ya da koşan işin
`UQ (dedupe_key)`'iyle sağlanır; her `api` düğümü iki saniyede bir (mutabakatta on) bayat talebi bırakır ve zinciri "önerir"
(anahtarla ekleme: satır varken hiçbir şey eklemez). **Medya düğümü yapılandırılmamış düğümde** (`Yanki:Media:Nodes` boş)
zincirler dinlenir: geçiş, talep, öneri yoktur; düğüm dakikada bir çalan ya da canlı arama olup olmadığına bakar
(`IX_calls_state`'te tek aramalık bir okuma) ve varsa zincirler o arama bitene kadar eskisi gibi koşar; yoksa her bakışta
zincirin bayat talebini bırakır ve bekleyen satırını, vadesi en az bir dakika geçmişse siler (`IJobQueue.RemovePendingAsync`,
`UQ (dedupe_key)`'de tek arama, `run_at < @due_before` koşuluyla): zinciri hâlâ koşturan bir düğümün (medya düğümü
yapılandırılmış, ya da daha yeni bakışında arama görmüş) satırı vadesinden birkaç saniye içinde talep edildiği için hiç o kadar
gecikmez ve dinlenen düğüm onu elinden almaz (medya düğümü eklenen bir sıralı yeniden başlatmanın karışık yapılandırması);
sahipsiz satır sonraki bakışlarda gider ve dinlenen kümede son aramadan birkaç dakika sonra `jobs`'ta zincir satırı yoktur. Kuyruğa eklenen iki üye ekleme niteliğindedir; talep, tamamlama ve öteki
işlerin ifadeleri değişmedi. Yeni sütun ve indeks yoktur.

Çalma geçişinin okuması (`SELECT TOP (@max) id, ring_deadline, version FROM calls WHERE state < 2 AND ring_deadline IS NOT
NULL ORDER BY ring_deadline`) süzgeçli `IX_calls_ringing`'in sıralı taramasıdır (`Top` → `Index Scan IX_calls_ringing`, önbellekteki
plandan): yalnız çalan aramaların satırlarını okur, boşken 0, 300 çalan aramada 4 mantıksal okuma. *Ölçüm* (`m5-calls-jobs-finish`,
tanısal; 2026-12-14, paylaşılan makine, 32 mantıksal işlemci, başka paketlerin derlemeleri yanında; SQL Server 2025 Express
LocalDB; her tur kendi `yanki_test_` veritabanında, testlerin şema aracıyla kurulup sonra silinen, boş başlayan; bedel
`dm_exec_query_stats`'ın o veritabanına ait planlarından, süre istemcide; medya tarafı küçük bir yerine-koyucudur, duyurular
kaydedilir, ağa gitmez; dört tur, sıra sonra–önce–sonra–önce, "önce" düzenleme partisinin kartı reddeden tek satırı olmadan):
boş çalma geçişi 1 ifade, 0 okuma, 8–13 µs CPU, p50 0,14–0,18 ms; boş mutabakat geçişi 2 ifade, 0 okuma, 19–30 µs, p50 0,31–0,39
ms. Boş kümenin dakikası iki zincir için (geçişler, talepler, bayat talep bırakma ve zinciri önerme): tek `api` düğümünde 252
ifade, ~1.480 okuma, 8,4–9,2 ms CPU; iki düğümde 414 ifade, ~2.170 okuma, 14,5–15,3 ms. Bu boş küme bedeli P36'dan öncedir:
`m5-meetings`'in her mutabakat geçişine eklediği küme tabanlı üyelik ifadesi (`CallMembershipBackstop`, dakikada iki kez)
ölçülmedi ve bu sayılara eklenir. *Tek satır ve dinlenme* (`m5-integration-merge`, aynı test ve koşullar; 2026-12-14, `main`
b9791678 üstünde, sıra önce–sonra–önce–sonra, her tur kendi veritabanında, "önce" satırı tamamlayıp ardılını ekleyen zincir):
boş kümenin dakikası tek `api` düğümünde önce 254 ifade, ~1.480 okuma, 9,2–9,8 ms CPU, sonra 210 ifade, 1.204 okuma, 8,5–9,7 ms;
iki düğümde önce 416 ifade, 2.166 okuma, 14,8–15,0 ms, sonra 372 ifade, 1.902 okuma, 13,7–14,8 ms (önceki sayılardan iki ifade
fazlası P36'nın üyelik ifadesidir, artık içeridedir); dakikanın sonunda tabloda zincir satırı önce her geçişin tamamlanmış
satırıyla birikir, sonra 2'dir. Medya düğümü yapılandırılmamış, aramasız kümede dinlenen zincirlerin dakikası: tek düğümde 5
ifade, 8 okuma, 0,1 ms CPU; iki düğümde 10 ifade, 16 okuma, 0,2–0,3 ms; tabloda zincir satırı 0. 300 çalan aramada yeniden duyuru geçişi
274 ifade, 1.226 okuma, 6,7–7,0 ms CPU, süre p50 8,8–9,1 ms, en kötü 25–29 ms (20 geçiş); 300 çalmanın süresi dolan geçişi
(300 bitiş ve 300 kart) 127–136 ms, 3.301 ifade, ~14.950 okuma, ~110 ms CPU (dördüncü turda planlar önbellekten düştü, bedeli
okunamadı). Kart yazımı sıradan gönderimin yanında, aynı nüfusta sırayla: kart 6 ifade, 20,8 okuma, 89–107 µs CPU, p50
0,30–0,43 ms; gönderim 4 ifade, 14,5 okuma, 57–65 µs, p50 0,30–0,40 ms. Düzenleme (kartı reddeden satırla / satırsız): 7 ifade,
20,0–20,3 okuma her iki biçimde, CPU sonra 91–99 µs, önce 93–99 µs, p50 0,32–0,36 / 0,33–0,36 ms; yanındaki gönderim iki biçimde
de 14,5 okuma ve 57–65 µs: eklenen satırın ölçülebilir bir bedeli yoktur, gönderim kıpırdamadı. *Yeniden duyurunun aralığı*:
geçişler arası 3 sn, satırın yeniden alınması en çok bir yoklama (1 sn), artı geçişin kendi süresi, artı birden çok `api`
düğümünde düğümlerin saat farkı (geçişi bitiren düğüm satırın sonraki zamanını kendi saatinden yazar, alan düğüm kendi saatiyle
karşılaştırır);
tek düğümde ölçülen geçişle en kötü ~4,03 sn, sözleşmenin 5 sn'lik sınırının (`CallContract.MaxReannounceSeconds`) içinde.
Sınır geçiş ile saat farkı birlikte bir saniyeyi aşarsa kaçar: bu ölçüm tek düğümlüdür (saat farkı yok) ve duyuruların ağ
yayınını içermez (kayıt yerine-koyucusuna gider); binlerce çalan arama, yavaş bir yayın ya da saatleri bir saniyeye yakın
ayrışmış düğümler bu payı tüketir; `m5-integration`'ın yük koşusunda, çok düğümlü bir durumla, okunmalıdır.

**Her düğümün yeniden duyurusu** (P70, `m5-ring-own-node`, 2026-12-21; yukarıdaki yeniden duyuru geçişinin yerine). Zil
zinciri yalnız süre dolumunu yapar: okuması `... AND ring_deadline <= @due ORDER BY ring_deadline` (`Top` → `Index Seek
IX_calls_ringing`), süresi gelmemiş aramanın anlık görüntüsünü okumaz. Yeniden duyuruyu her `api` düğümü kendi bağlantıları
için yapar (`ICallStore.ReadRingingPageAsync`, 500 aramalık sayfalar): `IX_calls_ringing`'de `(ring_deadline, id)` sırasıyla
arama (`ring_deadline >= @d AND (ring_deadline > @d OR id > @id)`: sonraki sayfa imleçten başlar), sonra her aramanın
satırı (`PK_calls`) ve çalan satırları (`PK_call_participants`, `state = 1`): `Nested Loops` → `Top` → `IX_calls_ringing` →
`Clustered Index Seek PK_calls` → `Clustered Index Seek PK_call_participants`. İndeksin adımı iki koşuda farklı görüldü: birinde
`Index Scan`, ötekinde `Index Seek` (planın ilk sayfanın en küçük imleciyle derlenip derlenmediğine bağlı olabilir); okumalar
ikisinde de aynıydı (300 aramada geçiş başına 1.830, ~1.900 aramada sayfa başına ~2.650). İmleç indeks satırının
`ring_deadline`'ından kurulur (son sütun), aramanın satırınınkinden değil: READ_COMMITTED_SNAPSHOT kapalıyken aramanın satırı
çalması bittikten sonra okunabilir. Okuma çalan
aramalarla ve çalan satırlarla büyür, biten aramaların sayısıyla büyümez; bağlantısı olmayan ya da boşaltılan düğüm okumaz.
*Ölçüm* (tanısal; aynı test sınıfı düzeni, `CallRingBenchmark`, `YANKI_BENCH=1`; bu iş için açılmış ayrı bir LocalDB örneği
(SQL Server 2025 Express), paylaşılan makine, 32 mantıksal işlemci, sahibin kendi programları ve sanal makineleri yanında
çalışırken; "önce" `main` 872ebcd1'in kodu, "sonra" bu paketin; beş koşu, sıra önce–sonra–sonra–önce–sonra; aşağıdaki 300 ve
~1.900 aramalık rakamlar tabloda 200.000 biten aramanın (her biri iki satırla) bulunduğu son iki koşudandır): boş kümenin dakikası zil zinciri için iki hâlde de aynı (tek düğüm 158–160 ifade, 861–936
okuma, 5,6–6,8 ms CPU; iki düğüm 280 ifade, ~1.402 okuma, 10,0–11,0 ms), bağlantısı olan düğümün duyurusu düğüm başına
dakikada 20 ifade, 0 okuma, 0,2–0,3 ms CPU. 300 çalan aramada: önce üstlenilen geçiş 297 ifade, 1.830 okuma, 6,9 ms CPU, p50
9,1 ms, en kötü 24,3 ms ve geçiş başına küme bağlantısına 300 kişiye ait ipucu; sonra üstlenilen geçiş 1 ifade, 2 okuma, düğümün
geçişi 1 ifade, 1.830 okuma, 0,8 ms CPU, p50 1,8 ms, en kötü 10,8 ms, küme bağlantısına 0 ipucu. ~1.900 çalan aramada: önce 1.901
ifade, 11.570 okuma, 43,9 ms CPU, p50 44,8 ms, en kötü 55,1 ms, geçiş başına 1.900 ipucu (dakikada 38.000 küme çerçevesi); sonra
üstlenilen geçiş 1 ifade, 4 okuma, düğümün geçişi (arananların yarısı bu düğümde) 4 ifade, ~12.550 okuma, 7,5 ms CPU, p50
9,2 ms, en kötü 10,5–14,6 ms. Düğümün sorgusu o düğümde kimin bağlı olduğuna bakmaz; "aranan herkes bu düğümde" satırının
yakalaması ~1.900 aramada eksik kaldı (geçiş dört sayfa okuduğu hâlde koşu başına 1,9 ifade, ~8.900 okuma), bu yüzden iki satır
karşılaştırılmadı; 300 aramada ikisi de 1 ifade, 1.830 okumadır. İki düğümlü kümede okuma iki katıdır (~25.100), SQL işlemcisi
önceki tek geçişin üçte biri (~15 ms). Topluca süre dolumundan
sonraki geçiş durdurmaları söyler: duyurduğu satırların araması başına bir okuma (1.900 durdurma: 1.901 ifade, 11.570 okuma, 47
ms CPU, 296 ms; bir kez).

**"Çalan ve süren aramalarım" okuması** (T1 a, T11; `ICallStore.ReadLiveCallsForUserAsync`, uygulaması `m5-calls`'un). Her
bağlantı açılışında ve her yeniden eşitlemede koşar; sıcak yanda olduğu için biçimi ve bedeli burada sabitlenir:

```sql
SELECT c.id, c.conversation_id, c.kind, c.state, c.version, c.started_by, c.started_at, c.ring_deadline, c.webinar,
       p.state, p.role, p.seat_request_id
FROM call_participants AS p JOIN calls AS c ON c.id = p.call_id
WHERE p.user_id = @me AND p.state IN (1, 2) AND c.state < 2 AND c.media_node IS NOT NULL
UNION ALL
SELECT c.id, c.conversation_id, c.kind, c.state, c.version, c.started_by, c.started_at, c.ring_deadline, c.webinar,
       p2.state, p2.role, p2.seat_request_id
FROM conversation_members AS m JOIN calls AS c ON c.conversation_id = m.conversation_id AND c.state < 2
LEFT JOIN call_participants AS p2 ON p2.call_id = c.id AND p2.user_id = @me
WHERE m.user_id = @me AND c.media_node IS NOT NULL AND (p2.state IS NULL OR p2.state NOT IN (1, 2));
```

Odası yerleşmemiş arama (`media_node IS NULL`) iki kolda da yoktur: hiçbir şey aramayı yerleşmeden önce duyurmaz (P20;
`docs/protocol.md`, başlatmanın 503 satırı ve "Yerleşmemiş arama"). Aynı sütun kart için de ayırıcıdır: yerleşimi hiç olmamış
biten arama hiç duyurulmamıştır ve kart almaz; kart yazıcısı onun satırına kart yerine "kart yok" işaretini yazar
(`card_message_id` sıfır kimlik), böylece kartı yazılmamışların okuması (`IX_calls_uncarded`) onu bir daha döndürmez.

İkinci kol kişinin çalmayan ve oturmayan satırını da taşır (`DECLINED`, `MISSED`, `LEFT`, `REMOVED`): protokol `seat`'i yalnız satır
yokken yazmaz; ipucunu kaçıran bir cihaz kişinin başka bir cihazda reddettiğini ya da ayrıldığını listeden öğrenir (istemci kuralı 6).
Bu satır anahtarın (`PK_call_participants (call_id, user_id)`) bir aramasıyla okunur; ilk biçimin `NOT EXISTS`'i kişinin canlı
satırını `IX_call_participants_live_user`'da arıyordu (`m5-calls`'un düzeltmesi, 2026-12-14).

Plan (LocalDB'de derlenen, bugünkü biçim): birinci kol `IX_call_participants_live_user` araması ve `PK_calls` araması (`state`
ve `media_node` o aramada artık koşul); ikinci kol `IX_conversation_members_user_id` araması, her üyelik için
`UX_calls_live_conversation`'da bir arama, bulunan canlı arama için `PK_calls`'ta bir anahtar araması (`media_node` indeksin
içinde değildir; yalnız canlı araması olan üyelik için olur) ve kişinin kendi satırı için `PK_call_participants (call_id,
user_id)`'de bir arama. Hiçbir arama tablosu taranmaz.

Ölçüm (tanısal; 2026-12-14, paylaşılan makinede, başka paketler yanında derlerken; SQL Server 2025 Express LocalDB 17.0; `m5-calls`'un
yük nüfusu: 6.000 kullanıcı, 183.107 konuşma, 387.407 üyelik, 600.000 mesaj, 20.000 biten ve 400 canlı arama (200'ü süren, 200'ü
çalan, hepsi yerleşmiş), 806 canlı satır; aynı rastgele 1.000 kullanıcı (ortalama 16,4 üyelik), sıcak önbellek, fiziksel okuma 0,
`dm_exec_query_stats`'tan yürütme başına, üç sayılan tur, üç biçim aynı turda sırayla): ilk biçim (ikinci kol `NOT EXISTS` ile,
kişinin kendi satırı yok) 38,9 mantıksal okuma (15–176) ve 0,034 ms CPU; `m5-calls`'un düzeltmesi (`LEFT JOIN` ile kendi satır) 39,1
okuma (15–178) ve 0,032 ms; bugünkü biçim (ek olarak `media_node IS NOT NULL`) 39,5 okuma (15–184) ve 0,032 ms. Üç biçim bu nüfusta
ölçüm gürültüsü içinde aynıdır. Şema paketinin ölçtüğü 594 okuma ve 0,26 ms başka bir nüfusta alındı (12.000 kullanıcı, 2.910.531
üyelik, rastgele 1.000 kullanıcıda ortalama 243 üyelik; en çok üyeliği olan 50 kullanıcıda 734 okuma ve 0,37 ms): buradakilerin
"öncesi" değildir; ikisi birlikte yalnız bedelin üyelik sayısıyla doğrusal büyüdüğünü gösterir (üyelik başına yaklaşık iki sayfa).
Karşılaştırma için M4'te `/sync` okuması 243 üyelikli nüfusta 1.895 okuma ve 1,36 ms CPU idi. Bağlantı açılışından sonra
istemcinin bu okumayı HTTP ile yapması T1'in ölçümüyle seçildi (`docs/m5-plan.md` P18).

### İşletim

**`jobs`** — Arka plan işleri. Ayrı bir broker ürünü yoktur.
- `IX (state, run_at) INCLUDE (type) WHERE state = 0`: talep (claim) sorgusunun tek indeksi.
- `IX (locked_at) WHERE state = 1`: ölü işçinin bıraktığı talebin süpürülmesi.
- `UQ (dedupe_key) WHERE dedupe_key IS NOT NULL AND state < 2`: anahtar başına en fazla bir canlı iş.
- `IX (completed_at) WHERE completed_at IS NOT NULL`: bitmiş işlerin saklama süpürmesi.
- `CHECK (attempts >= 0 AND max_attempts >= 1)`.
- **Çit (fencing) sözleşmesi.** Her talep `attempts`'i bir artırır ve değeri `ClaimedJob.Attempts`
  ile döndürür. `CompleteAsync(claim)` ve `FailAsync(claim, error)` talebin kendisini alır ve yalnız
  satır hâlâ `state = 1` **ve** `attempts = claim.Attempts` ise bir şey yapar; aksi halde
  `CompleteAsync` `false`, `FailAsync` `null` döner ve hiçbir şey değişmez. Böylece talebi bayatlayıp
  başka bir işçiye (aynı işçi kimliği dahil) geçen bir işi geç kalan işçi bitiremez veya
  başarısız sayamaz. `FailAsync` tek bir `UPDATE ... OUTPUT`'tur.
- Bayat talep süpürmesi (`RequeueStaleAsync`) işi `Pending`'e döndürür; kaybedilen talep zaten son
  izinli deneme idiyse (`attempts >= max_attempts`) işi `Dead` yapar. İşçisini öldüren bir iş bu
  sayede sonsuza kadar yeniden talep edilmez. Süpürme `locked_at`'i silmez (M5, P39): satırda kaybedilen
  talebin son yenilemesi kalır ve sonraki talep, `ClaimedJob.Idle` olarak, SQL Server'ın saatine göre
  ondan (yoksa satırın son yazılışından, `updated_at`) bu yana geçen süreyi aynı deyimde döndürür; talebin
  planı ve okumaları değişmez (çıktıda tek bir hesaplanan değer). Push kuralının işi bununla sahipsiz
  kaldığı süreyi ölçer (`docs/operations.md` §19).
- **Push kuralının işi tek satırdır** (`push-rule`, P47 a). Sahip yarım dakikada bir ve dururken satırı tamamlamaz, imleciyle
  `RescheduleAsync` ile hemen vadeli bekleyen yapar (`locked_at` silinir, `updated_at` yazılış anı) ve yarım dakikalık yazımda
  hemen yeniden talep eder; `max_attempts` her yazımda `attempts + 1000` olur. Sonraki talebin `ClaimedJob.Idle`'ı böylece,
  önceden ardıl satırın eklenişinden ölçtüğü gibi, bu yazılıştan ölçer. Push açıkken tabloda bu türden tek satır vardır
  (önce her yarım dakika tamamlanmış bir satır kalıyordu: günde ~2.880, yedi günlük saklamada ~20.000); push hiç açılmamışsa
  satır yoktur. *Ölçüm* (tanısal; 2026-12-15, paylaşılan 32 mantıksal işlemcili makine, SQL Server 2025 Express LocalDB, testin
  kendi boş veritabanı, `dm_exec_query_stats`; iki tur, önce–sonra): iki `api` düğümlü boş kümenin bir dakikasında işin kendi
  ifadeleri (sahibin iki saat farkı okuması, iki yazımı ve on yenilemesi; öteki düğümün otuz önerisi) önce 108 ifade, 457
  okuma, sonra 104 ifade, 437 okuma; kuralın 250 ms'lik geçişleri değişmedi ve sayıya girmez.
- Kilit kiralaması yenileme ve iptal API'si yoktur (`JobState.Cancelled` değeri ayrılmıştır, henüz
  yazan kod yoktur).

**`cluster_nodes`** — PK `node_id` (nvarchar 128) kümelenmiş, `IX (last_seen_at)`. Yalnızca keşif
amaçlıdır: doğruluk hiçbir zaman bu tabloya dayanmaz. `roles` `NodeRole` bit maskesidir (`int`).
Çalışan her düğümün, mesh'li ya da mesh'siz ve rolü ne olursa olsun, bir satırı vardır (admin panelinin düğüm listesi
bunu okur; kimin yazdığı `docs/cluster.md` "Üyelik"). `grpc_port` mesh dinleyicisi olmayan düğümde `0`'dır.
`last_seen_at` ve `started_at` SQL Server saatiyle (`SYSUTCDATETIME()`) yazılır, canlılık da onunla karşılaştırılır (M2).
(İş kuyruğunun kilit zaman aşımları dakikalar mertebesinde olduğu için orada saat kayması önemsizdir.)

**`search_nodes`** (M3, T9) — Her arama düğümünün indeks durumu; düğümün kendisi yazar, admin paneli ve
`yanki search status` okur. PK `node_id nvarchar(128)` (`cluster_nodes.node_id` ile aynı değer), başka indeks yok (bir avuç
satır). `ready` (düğüm sorgu alır: indeks kurulu, imleçleri saklama süresinin içinde), `document_count`, `message_cursor
binary(16)` (yeni mesaj beslemesinin uyguladığı son mesaj kimliği), `change_cursor bigint` (`message_changes.id`), `feed_lag_ms`
(commit'ten aranabilir olmaya son ölçülen gecikme), `index_bytes`, `rebuild_started_at`, `rebuild_completed_at`,
`rebuild_document_count`, `updated_at` (SQL Server'ın saati). `CHECK (document_count >= 0)`.

**`loss_audits`** (M3, T12) — Pilotun kayıp kanıtının kapsaması: sunucunun o gün gördüğü her (UTC gün, oturum) için bir
satır ve istemcinin bildirdikleri (satırı kimin ne zaman eklediği aşağıda, "Paydanın tanımı"). Çıkış kriteri 8: bir günün her satırı en az bir tamamlanmış denetim ve 0 uyuşmazlık taşır;
uyuşmazlığın kendisi istemci hata raporu olarak `client_errors`'a gelir. İstemci oturumdur (web istemcisinin `devices`
satırı yoktur).
- PK `(day date, session_id)` kümelenmiş: günlük sonuç ve saklama silmesi kümelenmiş aralıktır. `user_id`, `platform`
  (`DevicePlatform`), `app_version`, `first_seen_at`, `requests` (o gün verilen özet istekleri), `audits_completed`,
  `last_completed_at`, `conversations_checked`, `mismatches`, `failed_operations` (istemcinin kalıcı hatada tuttuğu gönderimler: başarısız
  düzenleme, silme ve tepki kuyruktan çıkar).
- `IX (user_id, day) INCLUDE (requests)`: raporun kullanıcı başına günlük okuması. `requests` rapor içindir; özet isteklerinin
  sınırını o uygulamaz (`docs/m3-plan.md` P19 (d)). Bütçe düğüm başına bellekte tutulan, kullanıcı başına günlük bir kovadır
  (`Yanki:Chat:LossAuditRequestsPerDay`); yaklaşıktır: birden çok `api` düğümünde etkin sınır düğüm sayısıyla çarpılır,
  yeniden başlatma kovayı doldurur.
- `CHECK` sayaçların negatif olmamasını ister. Saklama `client_errors` gibi gün aralığıyla süpürülür.
- **Paydanın tanımı (lider kararı, `docs/m3-plan.md` P17 (c)).** Çıkış kriteri 8'in sayabilmesi için satır, istemcinin özet
  isteyip istemediğinden bağımsız eklenir; yoksa hiç denetim istemeyen istemcinin satırı olmaz ve kapsama yanlışlıkla tam
  görünürdü.
  - *Birim:* (UTC günü, oturum). Gün UTC'dir (`day` = satırı doğuran yanıtın UTC tarihi); birden çok güne yayılan oturum her
    gün yeni satır alır, aynı gün yeniden giren kullanıcının her oturumu ayrı satırdır.
  - *Satırı kim, ne zaman ekler:* o oturumun o günkü **ilk başarılı `/sync` yanıtı**. Ekleme yanıt gönderildikten sonra, yanıt
    yolunun dışında, yoksa-ekle biçiminde yapılır (başka düğümün eklediği satıra dokunmaz); bir düğüm bir oturum-gün için en
    çok bir kez yazar. Yeniden bağlanma dalgası tek satırlık bir yazma
    dalgasına dönüşmesin diye eklemeler toplanarak, parti halinde yazılır. `Hello` (WS) yolunda yazma yoktur.
  - *Güncelleyenler:* özet isteği (`requests`) ve istemcinin "denetimi bitirdim" bildirimi (`audits_completed`,
    `last_completed_at`, `conversations_checked`, `mismatches`, `failed_operations`) aynı satırı günceller. İkisi de o günün
    satırı yoksa onu da doğurur (yoksa-ekle; `/sync`'in satırı başka bir düğümde parti beklerken gelen istek kaybolmaz). Hiç
    denetim yapmayan istemcinin satırı raporda **tamamlanmamış** olarak görünür.
  - *Rapor* oturumun o günkü ilk ve son görülme anını da gösterir (birkaç saniye yaşamış bir oturum öyle okunur). Son
    görülme ayrı bir sütun değildir, göç değişmez (`docs/m3-plan.md` P18 (a), P20): rapor `first_seen_at`'i ve
    `first_seen_at` ile `last_completed_at`'ten geç olanı gösterir. Özet isteğinin anını tutan sütun yoktur; gösterilen an
    oturumun son görüldüğü anın alt sınırıdır.
  - *Okuma* bir günü kümelenmiş anahtar boyunca, oturum kimliği sırasıyla sayfa sayfa okur (P20 (a); admin ucu `limit` ve
    `cursor` alır): günün satır sayısı ne olursa olsun bir okuma sınırlıdır ve hata vermez.
  - *Seçenek:* kayıp denetimi bir seçenektir, **varsayılanı kapalıdır** ve pilotta açılır. Kapalıyken hiçbir yola iş eklemez
    (`/sync` satır doğurmaz, tabloya yazılmaz).
  - *Kim yazar:* dikişi `m3-contracts-seams` tanımlar; yazıcı `m3-ops`'tadır, `/sync` ucu onu çağırır. Bu belge yalnız kuralı
    yazar; kodu sonraki dalgadadır.

**`metrics_1m`** — PK `(bucket, node_id, name)` kümelenmiş. Zaman ilk kolondur, böylece hem panonun
aralık sorgusu hem saklama silmesi kümelenmiş aralık taramasıdır. `IX (name, bucket)`. M3 (T11) burada şema değiştirmez:
`name nvarchar(64)` seri adını kapalı kümelerden gelen etiketleriyle taşır, saklama `bucket` boyunca süpürülür.

**`client_errors`** — İstemcilerden gelen hata raporları. `occurred_at` istemci saatidir ve sıralama
için asla güvenilmez; `received_at` sunucu saatidir ve indekslenir. `context` JSON + `ISJSON` kısıtı.

**`audit_logs`** — **Yalnızca ekleme.** Uygulama kodu bu tabloda `UPDATE`/`DELETE` yapmaz; saklama
süpürmesi dışında satır silinmez. `actor_name` yazma anında kopyalanır ki kullanıcı silinse bile
kayıt anlamlı kalsın. Sıralı GUID PK sayesinde ekleme kümelenmiş indeksin sonuna düşer.
`IX (at)`, `IX (actor_id, at) WHERE actor_id IS NOT NULL`,
`IX (target_type, target_id, at) WHERE target_id IS NOT NULL`.
- M3'ün denetim eylemleri (T5, K5, K10, K11 (a)): moderatör silmesi ve kurum yöneticisinin her moderasyon işlemi işlemin
  kendi transaction'ında yazılır. Eylem adları şema değişikliği gerektirmez (`action` metindir); adlar sabittir:

  | `action` | `target_type` / `target_id` | Ne zaman |
  |---|---|---|
  | `message.moderator_delete` | `message` / mesaj kimliği | Gönderenden başkası mesajı siler (kanal sahibi ya da yöneticisi, takım sahibi, kurum yöneticisi) |
  | `conversation.archive` | `conversation` / konuşma kimliği | Kurum yöneticisi kanalı arşivler (kanalın ya da takımın sahibi arşivlediğinde yazılmaz) |
  | `conversation.unarchive` | `conversation` / konuşma kimliği | Kurum yöneticisi kanalı arşivden çıkarır (P20 (d); kanalın ya da takımın sahibi çıkardığında yazılmaz) |
  | `conversation.member_remove` | `conversation` / konuşma kimliği | Kurum yöneticisi kanaldan üye çıkarır (kayıtlı sahibi de, Genel dışında; P20 (av)); `data` çıkarılanı taşır |
  | `team.member_remove` | `team` / takım kimliği | Kurum yöneticisi takımdan üye çıkarır; `data` çıkarılanı taşır |
  | `team.owner_assign` | `team` / takım kimliği | Kurum yöneticisi sahipsiz takıma sahip atar; `data` atananı taşır |

  `data` kimlik taşır, mesaj gövdesi ya da başka kişisel veri taşımaz. Kurum yöneticisinin satırları M1'in admin satırları gibi
  isteğin istemci adresini `ip_address`'te taşır (P20 (d)); WebSocket'ten gelen moderatör silmesinin satırı da bağlantının
  istemci adresini taşır (P20 (bt); `docs/admin-api.md` "Moderasyonun denetim kaydı").
- M4'ün denetim eylemleri (`m4-updates-server`, `m4-files-scan`, `m4-admin-files`): masaüstü güncellemesini yayımlayan ve geri çeken komutlar
  satırı, zarfı yazdıkları işlemin içinde yazar; hiçbir şeyi değiştirmeyen yeniden çalıştırma satır yazmaz (`docs/operations.md`
  §15.5). Zararlı bulunan dosyanın satırını tarama işi, sonucu yazdıktan sonra ve içeriği silmeden önce, ek başına bir kez yazar
  (yinelenen iş ikinci satır yazmaz; K7: ek satırı ve bu satır kalır, `docs/operations.md` §14.5).

  | `action` | `target_type` / `target_id` | Ne zaman |
  |---|---|---|
  | `file.harmful` | `attachment` / ek kimliği | Tarayıcı dosyayı (ya da küçük resmi) zararlı buldu; `data`: `kind` (`file`, `thumbnail`), `thumbnailOf` (küçük resmin dosyası, dosyada `null`), `uploaderId` (gönderen), `uploadedAt` (tamamlanma anı; parça adımında reddedilen dosyada tamamlama olmamıştır ve bu reddin anıdır), `mediaType`, `size`, `sha256` (okunmadıysa `null`), `cause` (`scanner`: sağlayıcı zararlı dedi; `file`: zararlı dosyanın küçük resmi, taranmadı; `file-system`: dosya sistemi içeriği virüslü diye reddetti, yani sunucunun gerçek zamanlı koruması algıladı, `m4-files-av`; `null`: ilk koşu satırı yazamadan durdu, sonraki koşu yazdı; ya da kararı veren süreç satırdan önce sona erdi ve satırı süpürücünün zararlı geçişi, karardan en az 15 dakika sonra yazdı, `docs/operations.md` 13.6), `amsiResult` ve `provider`, `providerVersion` (yalnız `scanner`'da; sağlayıcının AMSI_RESULT değeri ve taramadan hemen sonra kayıtlı sağlayıcı), `site` (yalnız `file-system`'de: reddin olduğu adım, `part`, `complete`, `check`, `download`, `preview`, `sweeper`), `node`. Parça adımında reddedilen bir dosya yüklemesinin ek satırı o an son hâliyle yazılır (`scan_status` 2, `stored_at`, `message_id` ve `sha256` boş, `created_at` ve `scanned_at` reddin anı, `scanned_by` düğüm; oturumu ve parçaları silinir) ve dosya zararlı listesinde görünür; reddedilen bir küçük resim yüklemesinin satırı yoktur: denetim satırı yükleme kimliğiyle yazılır. Yönetici bu satırı okur: konuşma, mesaj ve dosya adı yoktur (`docs/admin-api.md`). Hedef kimliği admin panelinin zararlı listesindeki `id`'dir; küçük resim listelenmez, satırı `thumbnailOf` ile dosyanın satırına bağlanır. Aktör yoktur (`actor_id`, `actor_name` boş) |
  | `file_policy.update` | `file_policy` / `1` | Kurum yöneticisi admin panelinden dosya politikasını değiştirir (`m4-admin-files`), politika satırının yazıldığı işlemde; `data`: `from`, `to` (`maxFileBytes`, `blockedExtensions`, `unscannedDownloadAllowed`), `fromDefault` (önce satır yoktu), `added`, `removed` (listenin farkı). Aktör yöneticidir, `ip_address` isteğin istemci adresidir; değerleri değiştirmeyen yazım satır yazmaz |
  | `desktop_update.publish` | `desktop_release` / sürüm (`MAJOR.MINOR.BUILD`) | `yanki updates publish` yeni bir sürümü ve zarfını yazar; `data`: `version`, `sequence`, `keyId` |
  | `desktop_update.withdraw` | `desktop_release` / geri çekilen sürüm | `yanki updates withdraw` sürümü geri çeker ve yeni zarfı yazar; `data`: `version`, `sequence`, `keyId`, `offers` (zarfın sunduğu sürüm ya da hiçbir şey sunmuyorsa `null`) |

  Güncelleme satırlarında aktör bir Yankı kullanıcısı değil, komutu düğümde çalıştıran Windows hesabıdır: `actor_id` boştur, `actor_name` hesabın
  `DOMAIN\ad` biçimindeki adıdır (yazma anında kopyalanır); `ip_address` boştur.

**`federation_peers`** — v1.1 için şema yer tutucusu. v1'de hiçbir kod okumaz; federasyonu açan
göçün tamamen ekleme (additive) olması için şimdiden vardır. `UQ (domain)`.

## Neden `messages` kümelenmiş PK'si `(conversation_id, seq)`

1. **Fiziksel yerellik.** Bir konuşmanın tüm geçmişi kümelenmiş indekste tek bir bitişik aralıktır.
   "N'inci sıradan önceki 50 mesaj" sorgusu geriye doğru tek bir aralık taramasıdır: sıralama yok,
   anahtar arama (key lookup) yok, `OFFSET` yok.
2. **Doğal sayfalama anahtarı.** İstemciler zaten `seq` ile senkronize olur (bkz. `docs/protocol.md`),
   dolayısıyla keyset imleci ve kümelenmiş anahtar aynı şeydir.
3. **Okunmamış sayısı bedavaya gelir.** `last_seq - last_read_seq` bir çıkarma işlemidir; `messages`
   üzerinde sayım yapan hiçbir sorgu yoktur.
4. **Ekleme sonuna yazar.** Her konuşma kendi aralığının sonuna ekler; tek bir "sıcak son sayfa"
   yoktur, ekleme yükü konuşmalara dağılır.

`id` kümelenmiş anahtar olmaz: konuşmanın geçmişi bitişik kalmalıdır. `id` kümelenmemiş benzersiz indekstedir ve M2'den
beri zaman sıralı `binary(16)` olarak saklanır (T13): her ekleme indeksin sonuna yazar. M0'daki `uniqueidentifier`
gösteriminde SQL Server son bayt grubundan başlayarak karşılaştırdığı için UUIDv7 rastgele düşüyordu; spike bunu ölçtü
(50M satır, LocalDB): sıralı gösterimde `IX_messages_id`'nin ekleme başına G/Ç beklemesi 0,90'dan 0'a, boyutu 3,2 GB'tan
2,2 GB'a iner, son 10 sn'lik yakalama penceresi 9 sn'lik taramadan ~0,6 sn'lik aralık okumasına düşer
(`docs/m2-measurements.md` §1.4). Gönderici başına `IX_messages_sender_id_client_msg_id` rastgele konumlu eklemeye devam
eder (anahtarı istemcinin `clientMsgId`'sidir).

### Gönderim partisi (M2, T4)

`SqlChatMessageWriter.AppendAsync` tek bir parametreli toplu ifade, tek gidiş-dönüş ve tek kısa işlemdir:

```sql
SET XACT_ABORT ON;
-- 1. Tekrar ve çakışma: işlemsiz seek (protokol sırası: üyelikten önce)
SELECT @existing_conversation = conversation_id, @existing_seq = seq
  FROM dbo.messages WHERE sender_id = @sender_id AND client_msg_id = @client_msg_id;
-- 2. Yoksa:
BEGIN TRANSACTION;
UPDATE dbo.conversations SET @seq = last_seq = last_seq + 1, @members_rev = members_rev,
       last_message_at = @created_at, updated_at = @created_at
 WHERE id = @conversation_id;
UPDATE dbo.conversation_members SET last_read_seq = @seq, last_read_at = @created_at
 WHERE conversation_id = @conversation_id AND user_id = @sender_id;   -- 0 satır: ROLLBACK, seq harcanmaz
INSERT INTO dbo.messages (conversation_id, seq, id, ...) VALUES (@conversation_id, @seq, @id, ...);
COMMIT TRANSACTION;
```

- Konuşma satırının **özel (exclusive) satır kilidi** UPDATE ile COMMIT arasında tutulur; eşzamanlı göndericiler bu
  kilidin arkasında sıraya girer ve her biri bir sonraki tamsayıyı alır. Toplam sıra buradan gelir; koordinatör,
  `SEQUENCE` nesnesi veya küme bus'ı gerekmez. `members_rev` sıranın ayrıldığı ifadeden döner.
- Yeni `seq` ve `members_rev` aynı ifadede **değişkenlere** yazılır (`SET @seq = last_seq = last_seq + 1`; tek satır,
  anahtarla). Parti tablo değişkeni (`OUTPUT … INTO @tablo`) ya da geçici tablo kullanmaz: tablo değişkeni her gönderimde
  tempdb'de bir nesne oluşturup siliyordu ve gönderim, konuşma satırının kilidini tutarken tempdb'nin ayırma meta verisinin
  sayfa mandalını bekliyordu (`docs/m2-measurements.md`, "Bulgu 3"). Sıcak yola tempdb nesnesi eklenmez.
- **Üyelik denetimi ile gönderenin okuma imleci tek `UPDATE`'tir** (spike'ın CursorUpdate biçimi,
  `docs/m2-measurements.md` §1.5). Kilit verildikten sonra çalışan ayrı bir ifade olduğu için RCSI altında kilitten önce
  commit edilmiş her üye değişikliğini görür (üye yazımı önce konuşma satırını günceller). Satır yoksa (üye değil ya da
  konuşma yok) işlem geri alınır, `last_seq` geri döner: **taahhüt edilmiş numaralar boşluksuzdur.**
- `SET XACT_ABORT ON` toplu ifadenin ilk satırıdır: istemci zaman aşımı veya iptal (attention) TRY/CATCH'e düşmez; bu ayar
  olmadan işlem açık kalır ve konuşma satırının kilidi havuza dönen bağlantıda asılı kalırdı.
  (`ChatWriteTests.A_cancelled_append_does_not_leave_the_conversation_row_locked`.)
- Idempotenlik `UQ (sender_id, client_msg_id)` ile sağlanır: yeniden gönderim önce işlemsiz seek'te mevcut satırı bulur;
  yarışı kaybeden ekleme 2601/2627 alır, geri alınır ve satırı yeniden okur. Bulunan satır başka bir konuşmadaysa sonuç
  `Conflict`'tir; aynı konuşmadaysa `Duplicate`: saklanan mesajın güncel hâli, `members_rev` ve gönderenin hâlâ üye olup
  olmadığı tek ifadeden döner.
- Arşiv (M3, T6) `seq` ayıran `UPDATE`'in koşulundadır (`AND archived = 0`): arşivli konuşmada satır eşleşmez, kilit alınmaz,
  `seq` harcanmaz; yalnız bu başarısız yolda kilitsiz bir sınıflandırma protokolün sırasını (üyelik, kök, herkese seslenme,
  arşiv) kurar. Kök gönderimi gönderenin `mention_count`'unu imleci taşıyan aynı `UPDATE`'te 0 yapar.
- **M3 biçimleri** (`docs/protocol.md` "Gönderim (M3)"). Parti metni isteğin biçimine göre seçilir (kök ya da yanıt, kullanıcı
  anma, herkese seslenme): mention'sız kök gönderimi M2'nin ifadelerini koşar, ek ifade ve dal yoktur. Yanıt imleci taşımaz;
  üye satırını okur, kökü kilit altında denetler (bu konuşmanın, kendisi yanıt olmayan, gönderenin görünürlüğündeki mesaj) ve
  `thread_meta`'yı aynı transaction'da günceller. Anılan üyelerin sayaçları tek `UPDATE` ile artar (kimlikler `mentions`
  baytlarından 0–19 `VALUES` listesiyle açılır). Herkese seslenmenin `seq`'i `seq` ayıran `UPDATE`'te yazılır; yetki o kilit
  altında, önce rolle, yetmezse üye sayısıyla denetlenir (P9: sayı boşsa bir kez sayılır ve yazılır); başarısız denetim
  transaction'ı geri alır.
- Partide yeniden deneme yoktur; başarısız bir gönderimi istemci aynı `clientMsgId` ile yineler (`docs/protocol.md`).
- `ClassifyAppendAsync` aynı tekrar, çakışma ve üyelik denetimini yazmadan ve kilit almadan yapar (konuşma başına bütçe
  tükendiğinde `NOT_FOUND`'u `RATE_LIMITED`'dan ayırmak için).

**Kilit sırası** `conversations` → `conversation_members`'tır ve iki tabloya birden dokunan her yazar bunu izler:
gönderim (yukarıda), düzenleme, reaksiyon, silme ve üye yazımı (`UPDLOCK` ile konuşma satırını önce alır, her denetimi kilit
verildikten sonra yeni bir ifadeyle yapar; `rev` `UPDATE … SET @rev = last_rev = last_rev + 1` ile değişkene alınır, tablo
değişkeni yoktur). Düzenleme ve reaksiyonun sonuç satırı `COMMIT`'ten önce, kilit altında okunur: sonra okunsaydı aynı
mesaja eşzamanlı bir yazım araya girip kendi `rev`'ini döndürtebilirdi. Mesaj partileri `teams`'i kilitlemez; takım sahibinin rolü konuşma kilidinin altında kilitsiz okunur (P3).
Okundu yazımı (`SqlReadCursorWriter`) yalnız üye satırını kilitler; `last_seq`'i satır sürümünden okur, gönderimi beklemez.
Mention sayacının sıfırlanması (P2) aynı transaction'da, üye satırı tutulurken ikinci bir ifadedir ve yalnız sayaç sıfır
değilken koşar: o ifade commit edilmiş `last_seq`'i okur ve imleç ona ulaştıysa sayacı sıfırlar; sayacı artıracak gönderim
üye satırını bekler.

**Ölçüm** (2026-11-29, bu paket; LocalDB, aynı makinede eşzamanlı başka paketler; küçük veritabanı, yani G/Ç değil
kilit içindeki iş ölçülür; `ChatWriteBenchmark`, `YANKI_BENCH=1`). 200 üyeli tek konuşma; S1: tek yazar, 1.000 ısınma +
5.000 ölçülen; S2: 16 yazar, kapalı döngü, 15 sn, serileşen bölüm = 1 / iş hacmi. M0 partisi (üyelik ve imleç yok) ile M2
partisi aynı turda sırayla, iki koşu × üç tur; gürültülü ilk tur dışarıda bırakılmadan:

| | M0 partisi | M2 partisi |
|---|---|---|
| S1 p50 / p99 (sakin turlar) | 0,75–0,77 / 1,05–1,52 ms | 0,73–0,80 / 1,02–1,12 ms |
| S2 iş hacmi (sakin turlar) | 3.372–3.579 /sn | 3.260–3.372 /sn |
| S2 serileşen bölüm | 0,279–0,297 ms | 0,297–0,307 ms |
| S2 p99 (sakin turlar) | 5,7–12,1 ms | 5,9–10,8 ms |

Kilit içindeki ek iş ~10–20 µs'dir (spike'ın öngörüsü ~25 µs); tek sıcak konuşmanın tavanı ~3.300/sn, hedef 200/sn.
İlk koşunun ilk iki turu makine paylaşımı yüzünden iki varyantta da gürültülüdür (S2 1.400–1.850/sn, p99 30–54 ms) ve
tabloya alınmadı.

### Okuma yolları (M2)

Her okuma tek ifadedir; RCSI altında satırlar, sayaçlar, üyelik ve görünürlük aynı anlık görüntüden gelir.

- **Kullanıcının kendi okumaları** (`SqlConversationReader`: geçmiş, değişiklikler, `/sync`) çağıranın üye satırını aynı
  ifadede birleştirir: üye değilse satır yoktur ve yanıt "konuşma yok" ile aynıdır. Geçmiş kümelenmiş anahtarda
  `TOP (limit + 1)` aralık taramasıdır (fazla satır `hasMore`'u söyler, `COUNT` yok); değişiklikler filtreli
  `(conversation_id, rev)` indeksinde, görünürlük mesajın `seq`'iyle. `/sync` `messages`'a dokunmaz.
- **Teslim okumaları** (`SqlDeliveryReader`) her satırla birlikte `members_rev`'i aynı ifadeden döndürür. Yakalama
  penceresi (`ReadRecentAsync`) `IX_messages_id` üzerinde `FORCESEEK` ile aralık okumasıdır: alt sınır, UUIDv7'nin 48 bitlik
  milisaniyesi ve ardından sıfırlardır; sonraki sayfa "verilen kimlikten büyük" yerine "bir sonraki kimlikten büyük ya da
  eşit"tir. Oynatma (`ReadReplayAsync`) bütün konuşmaları tek ifadede okur: istek listesi `OPENJSON` ile gelir (şemada tablo
  tipi gerekmez), üyelik birleştirmesi üye olmayanı sessizce düşürür, `seq` akışı `max(after, V − 1)`'den başlar, `rev`
  akışı `seq ≥ V` ister.
- **Okundu** tek `UPDATE`'tir: `last_read_seq := max(last_read_seq, min(@seq, last_seq))`; `OUTPUT deleted/inserted`
  ilerleyip ilerlemediğini söyler.
- **Kayıp denetimi özeti (M3, T12): `messages` üzerinde toplama yapmama kuralının tek istisnası.** Bir konuşmanın en çok
  1.000 `seq`'lik aralığı için mesaj kimliklerinin ve `rev`'lerinin özeti tek ifadede, kümelenmiş anahtarda aralık okumasıyla
  hesaplanır; üyelik ve görünürlük aynı ifadededir. Sınır istek başına aralıktır (tablo taranmaz); kullanıcı başına günlük
  istek bütçesi düğüm başına bellektedir (P19 (d)). Ölçüm (2026-12-01, `m3-message-data`; LocalDB, aynı makinede eşzamanlı
  başka paketler, küçük veritabanı: G/Ç değil ifade ve eşleme ölçülür; `MessageReadBenchmark`, `YANKI_BENCH=1`): 1.000 `seq`'lik
  aralık, 200 ısınma + 2.000 ölçülen istek, sıralı: p50 1,0 ms, p99 2,6 ms, en çok 16 ms (satırları okuyan ifade; özetin SHA-256'sı
  çağıranda). Başka hiçbir yol `messages` üzerinde sayım ya da toplama yapmaz.

### Erişim yolları (M3, `docs/m3-plan.md` P20 (fu))

Önbellekteki bir plan, onu ilk derleten çağıranın parametresine göre seçilir ve sonra herkese uygulanır. Satır sayısı çağırana
göre binlerce kat değişen okumalarda bu, binlerce üyeliği olan bir kullanıcı için derlenmiş bir taramanın birkaç düzine üyeliği
olan herkese ödetilmesi demektir (çıkış ölçümünde arama kapsamı okuması: çağrı başına 45 ms işlemci, 10.668 okuma). Aşağıdaki
okumaların erişim yolu bu yüzden ifadenin metninde sabittir; ipucu her derlemede geçerlidir, veritabanı ya da örnek ayarı, plan
kılavuzu ya da her çağrıda yeniden derleme gerekmez:

| Okuma | Sabitlenen yol | Neden |
|---|---|---|
| Arama kapsamı (`SqlSearchScopeReader`, `in` olmadan) | `IX_conversation_members_user_id` araması, `conversations`'a iç içe döngüyle kümelenmiş arama (`INNER LOOP JOIN`, `FORCESEEK`) | Ağır kullanıcı için derlenen birleştirme (merge join) bütün `conversations`'ı tarıyordu |
| `/sync` (`SqlConversationReader`) ve aynı birleştirmeleri kullanan tek satırlık `/sync` satırları | Aynı üye indeksi araması; `conversations`, `dm_pairs` (yalnız DM için) ve `teams` (yalnız takım kanalı için) kümelenmiş aramalarla iç içe döngü | Ağır kullanıcı için derlenen plan `conversations`'ı ve `dm_pairs`'i tarıyordu; `teams` küçükken derlenen plan `teams`'i hash join ya da satır başına taramayla okuyordu |
| Kullanıcının takımları (`SqlTeamStore.ListTeamsAsync`) | `IX_team_members_user_id` araması, `teams`'e kümelenmiş arama | `/sync` ile aynı biçim (kullanıcının üye satırları ve üst tabloları) |
| Oynatma (`SqlDeliveryReader.ReadReplayAsync`) | İstek listesi çağıranın üye satırına ve `conversations`'a iç içe döngüyle (üye olunmayan istek orada düşer); `seq` akışı kümelenmiş anahtarda aralık; `rev` akışı filtreli `IX_messages_conversation_id_rev` üzerinde aralık (`FORCESEEK`, döndürülen satır başına bir anahtar araması) | Optimize edici `rev` akışını her derlemede konuşmanın bütün mesajlarını kümelenmiş anahtar boyunca okuyup `rev`'e göre sıralayarak çalıştırıyordu (4,4M mesajlı bir kanalda tek satır için 121.000 okuma) |
| `/changes` (`SqlConversationReader.ReadChangesAsync`) | Oynatmanın `rev` akışıyla aynı: filtreli `IX_messages_conversation_id_rev` üzerinde aralık (`FORCESEEK`) | Biçimi oynatmanın `rev` akışıyla aynıdır; ölçülen derlemelerde arama seçildi (20–50 okuma), ama kümelenmiş anahtar ve sıralama seçen bir derleme büyük bir konuşmada aynı yürüyüşü ödetirdi |
| Tepki kullanıcıları (`SqlConversationReader.ReadReactionUsersAsync`) | Mesaj kimliğiyle `IX_messages_id` araması (`FORCESEEK (IX_messages_id (id))`) | Küçük bir konuşma için derlenen plan mesajı konuşmanın kümelenmiş anahtar önekinde kimliğe göre süzerek buluyordu; 30.000 mesajlı konuşmada 388 okuma (sabitlenmiş: 39) |
| Kanal listesi (`SqlTeamStore`, üye ve yönetici yolu) | `IX_conversations_team_id` araması (`FORCESEEK`; `team_id` üzerinde aranabilen tek indeks) | 1.000 kanallı bir takım için derlenen plan bütün `conversations`'ı tarıyordu ve tek kanallı takım da onu ödüyordu (2.513 okuma; sabitlenmiş: 8) |

Bu ipuçları yalnız göçlerin kurduğu indekslere dayanır: kümelenmiş anahtarlar, `IX_conversation_members_user_id`,
`IX_team_members_user_id`, `IX_conversations_team_id`, `IX_messages_id` (`M2Chat`; `RecentSql` de adıyla kullanır) ve filtreli
`IX_messages_conversation_id_rev` (`M2Chat`; adı ipucunda geçer, `ChatSql.RevIndex`).
Filtreli indeksi kullanan her okuma `rev IS NOT NULL`'u açıkça yazar ve `QUOTED_IDENTIFIER ON` ile koşar (SqlClient'ın
varsayılanı; `sqlcmd`'nin varsayılanı değildir: elle tanı yapan `-I` vermelidir, yoksa filtreli indeks kullanılamaz ve ipuçlu
ifade 1934 hatası verir). Birleştirme ipucu metindeki birleştirme sırasını da sabitler; yazılan sıra istenen sıradır (çağıranın
satırları ya da istek listesi sürer).

Ağır bir çağıranın maliyeti artık kendi üyelik sayısıyla doğrusal büyür (yaklaşık üyelik başına üç-dört okuma), tablonun
büyüklüğüyle değil. Bu, çok ağır uçta birleştirme planından pahalıdır: 20.001 üyelikte arama kapsamı okuması yaklaşık 64.000
okuma (birleştirme planı yaklaşık 3.400), `/sync` de bugünkünden yavaştır; o uç için ne yapılacağı `docs/m3-plan.md`'de
kararlaştırılır.

Gözden geçirilip sabitlenmeyen okumalar, büyük ve küçük çağıran için ayrı ayrı derlenip ötekiyle koşturuldu (çarpık nüfus ya da
50M mesajlı ölçüm veritabanı); hiçbirinde plan çağırana göre değişmedi ya da değişmesi maliyeti büyütmedi: geçmiş sayfaları ve
teslim ileri okuması (kümelenmiş anahtar önekinde `TOP`), ileti dizisi sayfaları (kök `IX_messages_id` ile, yanıtlar
`(parent_id, seq)` aralığı), kayıp denetimi aralığı (kümelenmiş anahtarda en çok 1.000 seq), konuşma üye listesi (kümelenmiş
anahtar öneki; en kalabalık ve en küçük konuşma her iki sırada 24–70 okuma), takım üye listeleri (üye ve yönetici yolu; takımın
birincil anahtar öneki, maliyet takımın büyüklüğüdür), yöneticinin takım listesi sayımları (`OPENJSON` kimlik listesi, sabit
tahmin; takım başına birincil anahtar araması). Tek satırlık okumalar (üyelik denetimi, `in` ile arama kapsamı, takım ve kanal
erişimi, takım satırı) birincil anahtar ya da benzersiz indeks aramasıdır. Okunmamış sayılar ve etkinlik ayrı bir okuma değildir:
üye satırındadır ve `/sync` ile gelir. `OPTION (RECOMPILE)` yalnız işletim okumalarındadır (`SqlOperationsReader`: ölçümler,
istemci hataları, denetim kaydı, işler; ölçüm adları ad başına bir arama, kayıp denetimi sayfası gün anahtarında aramadır); takım yönetimi okumaları
yukarıdaki gibi sabitlenmiş ya da biçimce güvenlidir. Çarpık nüfuslu test: `PlanStabilityTests` (önce ağır, sonra sıradan
çağıran ve tersi; her sırada üç çağrı vardır: ilk çağıran planı derler, ikinci çağıran önbellekteki o planı iki kez çalıştırır;
ikinci çağıranın ikinci çalışmasının mantıksal okuması bir taramanın tutturamayacağı sınırın altında kalır, ilk çalışmasınınki
yalnız gösterilir; sınırı aşan bir okuma yeniden alınır ve sıra ancak ölçülen her alımda sınırın üstündeyse kötü plan sayılır;
ilk çalışma ve her yeniden alım test çıktısında görünür).

### Dosya mesajı (M4, `m4-files-message`)

`docs/protocol.md` "Gönderim (M4)", "Düzenleme (M4)", "Tarama sonucunun yazımı"; tablolar "Dosyalar (M4)".

- **Gönderim.** Parti biçimlerine dördüncü bir bit eklenir (ekli / eksiz): eksiz biçimler M3'ün ifadelerini koşar. Ekli biçim
  kök, herkese seslenme ve üyelik denetimlerinden sonra, konuşma satırının kilidi tutulurken tek bir `UPDATE attachments … FROM
  (VALUES (0)…(9)) INNER LOOP JOIN attachments WITH (FORCESEEK, ROWLOCK)` ile her eki kendi satırının kilidi altında okur ve
  bağlar (`message_id`, `position`); koşul adım 8'in altı maddesidir (gönderenin, bu konuşmanın, dosya, `stored_at` dolu,
  bağsız, zararlı değil, `created_at` yedi günden yeni), ayrıca satır silinmek üzere işaretlenmemiştir (`deleted_at` boş:
  süpürücü süresi geçen bağsız dosyayı içeriğini kaldırmadan önce işaretler; ret aynı tek koddur).
  Bağlanan satır sayısı istekteki kimlik sayısından azsa durum 8
  (`AttachmentRejected`), işlem geri alınır: `seq` harcanmaz, hiçbir ek bağlanmaz. Kimlikler `varbinary(160)` tek parametrede
  16 baytlık mesaj kimliği gösterimiyle gelir (mention listesi gibi 0–9 konumlarıyla açılır; tablo değişkeni yok). Bağlanan
  eklerin durumu aynı kilit altında bir değişkene okunur ve canlı olay onu taşır. Arşivli konuşmanın kilitsiz yolunda adım 8
  arşivden önce aynı koşulla kilitsiz sayılır. Mesajın türü `File` (2) yazılır.
- **Okuma.** Her mesaj okumasının sütunlarına (`ChatSql.MessageColumns`) bir sütun eklenir: `CASE WHEN m.kind = 2 AND
  m.deleted_at IS NULL THEN (SELECT … FROM attachments WITH (FORCESEEK (IX_attachments_message_id_position (message_id)))
  WHERE a.message_id = m.id ORDER BY a.position FOR JSON PATH) END`. CASE'in alt sorgusu yalnız koşulu tutan satır için
  koşar (birleştirmenin geçiş koşulu): metin mesajı için `attachments`'a hiç dokunulmaz. Ekler mesaj satırıyla aynı ifadeden,
  aynı RCSI görüntüsünden gelir: eklerin durumu mesajın `rev`'inin durumudur. Geçmiş, değişiklikler, thread sayfası, iletme,
  yakalama, oynatma, tekrar gönderimin yeniden okuması ve düzenleme / tepki / silme sonuçları hep bu sütunu taşır.
  `/sync` `messages`'a dokunmadığı için değişmez.
- **Arama beslemesi** (`m4-search-files`, T15; `SearchSql.AttachmentsColumn`). Arama düğümünün dört okuması (yeni mesajlar,
  yeniden kurma taraması, `message_changes` sayfası, onarımın `seq` aralıkları) aynı kalıbı kendi sütunuyla kullanır: `CASE WHEN
  m.kind = 2 AND m.deleted_at IS NULL THEN (SELECT a.file_name, a.media_type, a.size_bytes FROM attachments WITH (FORCESEEK
  (IX_attachments_message_id_position (message_id))) … ORDER BY a.position FOR JSON PATH) END`. Metin mesajının satırı
  `attachments`'a dokunmaz ve öncekiyle aynı bedeli öder; dosya mesajının satırı indeksin INCLUDE listesinden (anahtar araması
  olmadan) bir aralık okuması ekler: sayfa başına tek ifade, dosya mesajı başına bir arama. Gönderim yoluna hiçbir şey eklenmez.
  Tarama sonucu `message_changes` yazmadığı için indeks onu öğrenmez; gerekmez: ad, tür ve boyut yüklemeden sonra değişmez ve
  arama sonucu durum taşımaz.
- **Düzenleme ve tepki.** Mesaj `File` ise ek sayısı aynı indekste bir aralıkla sayılır ve sığma denetimi
  `MessageStateSize.AttachmentUnits(n)`'i ekler (formül C#'tan T-SQL'e `CASE` olarak üretilir). Boş gövde 5b'de yalnız `File`
  mesajında kabul edilir (`BodyRequired`). **Silme** `File` mesajının eklerine aynı işlemde `deleted_at` yazar; bağ kalır.
- **Tarama sonucu** (`SqlAttachmentVerdictWriter`, `IAttachmentVerdictWriter`): ekin konuşması kilitsiz okunur (satırda
  değişmez), konuşma satırı `UPDLOCK` ile alınır, sonra dosya ve küçük resim satırları `UPDLOCK` ile, bağ ancak ondan sonra
  okunur. Durum yalnız `Pending`'den ya da başka bir son durumdan zararlıya değişir (zararlı hiçbir şeye dönmez); zararlı
  dosyanın küçük resmi de zararlı olur ve `has_preview` 0'a iner (dosyadan sonra tamamlanan küçük resim de kendi sonucu ne olursa
  olsun zararlı yazılır); temiz ya da taranmadı biten küçük resim dosyaya `has_preview = 1` yazar, dosya taranamadı biterse
  `has_preview` 0'a iner. Küçük resim dosyası tamamlanmadan bittiyse işaretlenecek dosya satırı yoktur: dosyanın kendi sonucu
  (her zaman tamamlamadan sonra gelir) küçük resmin durumunu okur ve `has_preview = 1`'i o yazar. İşaretli (`deleted_at`) satırın
  sonucu önizleme vermez, işaretli küçük resim dosyanın sonucunda sayılmaz (iptal edilmiş küçük resim bağlanmamış dosyaya
  "önizlemesi var" koyduramaz).
  Yalnız bağlı ve silinmemiş mesajın görünüşü değiştiyse yeni `rev` alınır (`messages.rev`); `message_changes` yazılmaz (metin
  değişmez). Yayın (`IAttachmentVerdictPublisher`) mesajı o anki hâliyle ve `members_rev` ile tek ifadede okur. **Yayın
  kaybolmaz** (liderin kararı, plan riski 7): parti `rev` aldığında `file-verdict-publish` işinin satırını aynı işlemde yazar
  (`IJobQueue` kendi bağlantısını açtığı için çağıranın işlemine katılamaz; satır `SqlJobQueue`'nun eklemesiyle aynı sütunlarla
  ve `FileJobs`'un anahtarı ve yüküyle yazılır; anahtar mesaj kimliği ve yeni `rev`'dir, canlı bir satırda bulunamaz, tekillik
  okuması gerekmez). İş güvenlik ağıdır ve yalnız `worker` rolündeki düğümün sonucu için tek yoldur: `api` düğümünün işleyicisi
  onu yayınlar. Tarama `api` rolünü de taşıyan düğümde sonucu hemen kendisi yayınlar ve yayın başarılıysa aynı `rev`'in işini
  anahtarıyla tamamlar (`IJobQueue.CompletePendingAsync`: yalnız bekleyen, kimsenin almadığı satır); olağan durumda sonuç bir
  kez yayınlanır. İş yazımla tamamlama arasında başka bir `api` düğümünce alınmışsa aynı `rev` ikinci kez yayınlanır; bu
  zararsızdır (`rev` kuralı: istemci saklanan `rev`'den küçük olmayan durumu uygular; aynı `rev` aynı durumdur).
- **Kayıt.** İki dikişin uygulaması, `file-verdict-publish` işinin `api` düğümlerindeki işleyicisi ve `Welcome`'ın dosya
  politikası `Yanki.Server/FileMessages`'taki tek kayıt yöntemindedir (`AddYankiFileMessages`); `Modules`'a bir satırla girer
  (satırı lider ekler; o satıra kadar yalnız testler çağırır).

**Ölçüm** (2026-12-05, bu paket; LocalDB, aynı makinede pilot 24–31'de çalışırken, ölçüm 0–23'te; `HotPathBenchmark`,
`YANKI_BENCH=1`, `YANKI_BENCH_DB`). Veritabanı 2.033.000 mesaj (1M mesajlı bir sıcak konuşma, 2.000 × 500), 206.700 bağlı ek,
1,6 GB; aynı satırlar önceki yapıda (`f3347ec`) ve bu pakette sırayla koşuldu: önce, sonra, önce, sonra; her koşuda iki tur,
her ölçüm 300 ısınma + 3.000 ardışık çağrı, tek bağlantı. Sayılar p50 / p99 ms, dört koşunun en düşüğü ile en yükseği:

| Okuma / yazma | Önce | Sonra |
|---|---|---|
| Gönderim, metin, sıcak konuşma | 0,33–0,51 / 0,59–0,78 | 0,40–0,52 / 0,61–4,75 (tek turda; öteki üç tur ≤ 0,87) |
| `/sync`, 81 konuşmalı kullanıcı (kod değişmedi) | 0,37–0,41 / 0,53–0,66 | 0,36–0,41 / 0,55–4,02 (tek turda) |
| Geçmiş sayfası, son 50, metin | 0,42–0,44 / 0,56–0,63 | 0,44–0,50 / 0,62–4,24 (tek turda) |
| Geçmiş sayfası, 50 dosya mesajı (önce: ekler okunmuyordu) | 0,42–0,44 / 0,59–0,65 | 0,68–0,75 / 0,96–1,09 |
| Yakalama okuması, son 500 mesaj (metin) | 2,80–3,40 / 3,98–9,37 | 2,88–3,81 / 4,27–8,89 |
| Gönderim, tek ekli (yalnız sonra) | — | 0,47–0,53 / 0,74–0,79 |

Sonraki yapının ilk turundaki 4 ms'lik p99'lar aynı dakikada üç okumada birden görüldü (makine paylaşımı; ikinci turda yok).
Metin yolunun ek okuma yapmadığı mantıksal okumayla da sınandı: yakalamanın 500 metin satırında `attachments` hiç okunmaz
(`STATISTICS IO`'da tablo yok); 50 dosya mesajlı sayfada 50 arama, 200 okuma. Sayılar tanı amaçlıdır.
**Dosya mesajlarından oluşan yakalama okuması**: `HotPathBenchmark` aynı koşullarda, 500 metin satırının yanında, her biri on
ekli 500 dosya mesajı üzerinde yakalamayı mantıksal okumasıyla ölçer (yalnız sonra; önceki yapıda dosya mesajı yoktur). Sayı
henüz koşulmadı (liderin doğrulamasına bırakıldı).
**Ölçülmeyenler**: M3'ün karışık yükü saniyede beş dosya mesajıyla (onay ve dağıtım yüzdelikleri) ve dağıtım sayıları sonraki
bir paketindir (pilot haftasından sonra, yük aracının dosya kipiyle). Yukarıdaki sayılar tek bağlantılı ardışık çağrılardır.

## Neden sıralı GUID (ve neden `Guid.NewGuid()` değil)

SQL Server `uniqueidentifier` değerlerini **son bayt grubundan** başlayarak karşılaştırır. Buna göre:

| Üretici | SQL Server sırası | Kullanım |
|---|---|---|
| `Guid.NewGuid()` | rastgele | Kümelenmiş anahtar olarak **kullanılmaz** |
| UUIDv7 (`UuidV7`), `binary(16)` RFC sırası | artan (zaman) | Yalnız `messages.id` ve ona başvuranlar, kümelenmemiş |
| EF `SequentialGuidValueGenerator` | artan | **Tüm kümelenmiş GUID PK'leri** |

Rastgele bir GUID kümelenmiş indekste rastgele bir sayfaya düşer: her ekleme sayfa bölünmesi
riskidir, indeks parçalanır, tampon havuzu kirlenir. EF'in `SequentialGuidValueGenerator`'ı artan bir
sayacı tam olarak SQL Server'ın sıraladığı baytlara yerleştirir, böylece GUID anahtar bir identity
kolonu gibi indeksin sonuna yazar — kimlik değerini istemci tarafında, gidiş-dönüş olmadan bilmenin
avantajını kaybetmeden.

EF izlenen eklemelerde üreticiyi kendisi uygular (`HasValueGenerator<SequentialGuidValueGenerator>()`).
Ham SQL yazan yollar (iş kuyruğu) aynı üreticiyi `Yanki.Data.ValueGeneration.SequentialGuid.Next()`
üzerinden kullanır.

## Neden filtreli indeks

- `IX_messages_parent_id_seq ... WHERE parent_id IS NOT NULL`: mesajların küçük bir azınlığı konu
  yanıtıdır. Filtreli indeks yalnız o satırları taşır — üretimde tam indeksin küçük bir kesri kadar
  yer kaplar, ekleme başına bakım maliyeti yalnız yanıtlarda oluşur ve `parent_id IS NULL` olan
  milyonlarca satır indekse hiç girmez. `Init`'teki `INCLUDE (conversation_id)` **etkisizdi**:
  `conversation_id` kümelenmiş anahtarın parçası olduğu için zaten her kümelenmemiş indekste
  bulunur, ve konu görünümü `body`/`sender_id` için yine anahtar araması yapar. `M1Identity` göçü
  onu kaldırdı.
- Aynı gerekçe `jobs` tablosunda daha da belirgindir: `WHERE state = 0` filtresi sayesinde talep
  indeksi yalnızca bekleyen işleri içerir, yani bitmiş milyonlarca iş satırı kuyruk sorgusunu
  yavaşlatmaz.
- `UQ ... WHERE <kolon> IS NOT NULL` kalıbı (`users.external_id`, `devices.push_token`,
  `jobs.dedupe_key`) SQL Server'ın "NULL da bir değerdir" benzersizlik davranışını aşmak içindir:
  filtre olmadan ikinci NULL satırı reddedilirdi.

## `users.sid` ve `users.upn`

v0 şemasında dizin nesnesi yalnız `external_id` (`objectGUID`) ile eşleniyordu. Negotiate/Kerberos bir
objectGUID değil SID verdiği için `sid` ve `upn` M1'de **ekleme (additive) bir göçle**, `M1Identity`, geldi
(bkz. "Kimlik"). Taşınmış kullanıcının `sIDHistory`'si eşleme için kullanılmaz.

## `messages` ve yabancı anahtarlar

`messages`, `reactions`, `attachments`, `thread_meta`, `calls` ve `call_participants` FK taşımaz.

- `conversation_id`'nin geçerliliği zaten kanıtlanmıştır: sıra numarasını tahsis eden `UPDATE` o satırı
  bulamazsa ekleme hata verir.
- Saklama (retention) mesajları kümelenmiş anahtar boyunca toplu olarak siler; gelen bir FK her
  `DELETE`'i kısıt denetimine çevirir ve şemanın en sıcak tablosunda toplu silmeyi kullanılamaz hale
  getirir.
- Yetim satırlar aynı saklama işi tarafından temizlenir (aşağıya bakın).

Kimlik ve üyelik tablolarında FK vardır, çünkü oradaki hacim küçüktür ve tutarlılık ihlali doğrudan
yetkilendirme hatasıdır.

## `metadata` neden `nvarchar(max)` + `ISJSON`, yerel `json` tipi değil

SQL Server 2025 ve EF Core 10 yerel `json` tipini destekler, ama v0'da kullanılmıyor:

- Yerel `json` **uyumluluk seviyesi 170** ister. Yankı'nın desteklediği kurulum senaryolarında
  (mevcut bir AG'ye taşınma, kademeli sürüm yükseltme) veritabanı bir süre daha düşük seviyede
  kalabilir; `nvarchar(max)` her seviyede aynı çalışır.
- `metadata` sunucu için **opaktır**: sıcak yolda hiçbir sorgu içine bakmaz, indekslenmez,
  filtrelenmez (M5: arama mesajının kartını burada sunucu yazar ve yalnız C# eşlemesi çözer; "Aramalar (M5)"). Yerel tipin sunacağı sorgu ve depolama avantajlarının hiçbiri bu kolonda geçerli
  değil.
- `CHECK (metadata IS NULL OR ISJSON(metadata) = 1)` doğrulamanın tamamını, göç riski olmadan verir.
- `ISJSON` maliyeti NULL değerde ihmal edilebilir, ki mesajların çoğunda `metadata` NULL'dır.

Aynı gerekçe `identity_sources.config`, `client_errors.context` ve `audit_logs.data` için de geçerli.
`jobs.payload` bilinçli olarak kısıtsızdır: kuyruk ekleme yolunda her satırda `ISJSON` çalıştırmaya
değmez ve içerik zaten yalnızca üreten kodun kendi işleyicisi tarafından okunur.

Yerel `json`'a geçiş v1.1'de tek bir `ALTER TABLE ... ALTER COLUMN` göçüdür; şema o güne kadar
kilitlenmiş olmaz.

## Adlandırma kuralı

`Yanki.Data.Modeling.SnakeCaseNaming.UseSnakeCaseNames()`, `OnModelCreating`'in **en sonunda** çalışan
~40 satırlık bir `ModelBuilder` geçişidir. Yalnız tablo ve kolon adlarını dönüştürür; anahtar, indeks,
FK ve `CHECK` adlarını EF'in kendisi (zaten dönüştürülmüş) tablo ve kolon adlarından türetir, bu yüzden
`PK_messages`, `IX_messages_sender_id_client_msg_id`, `FK_sessions_users_user_id` gibi adlar çıkar.

Üçüncü parti bir adlandırma paketi eklenmedi: ihtiyaç duyulan davranışın tamamı "küçük harf +
alt çizgi" kuralıdır ve kendimiz sahiplenmek hem `yanki.exe`'nin bağımlılık yüzeyini küçük tutar hem
kuralı denetlenebilir kılar.

`ToSnakeCase` zaten snake_case olan adlar için **idempotenttir** (`metrics_1m` → `metrics_1m`).
Kural bu yüzden şudur: **bir tabloyu veya kolonu elle adlandırıyorsanız snake_case yazın.**
Şu an elle adlandırılanlar: `metrics_1m`, `jobs.type` (`Job.JobType`), `client_errors.message`
(`ClientError.ErrorMessage`), `users.title` (`User.JobTitle`).

Enumlar için ikinci bir geçiş vardır: `TinyIntEnums.UseTinyIntEnums()` her enum özelliğini `tinyint`e
eşler.

## Enum değer haritaları

Değerler kalıcıdır: **var olan bir değer asla yeniden kullanılmaz veya anlamı değiştirilmez**, yalnız
sona ekleme yapılır (proto sözleşmelerindeki kuralın aynısı).

| Enum | Kolon(lar) | Değerler |
|---|---|---|
| `IdentitySourceKind` | `identity_sources.kind` | 0 Local · 1 ActiveDirectory · 2 Ldap · 3 Oidc · 4 Saml |
| `UserState` | `users.state` | 0 Active · 1 Disabled · 2 Deleted |
| `TeamMemberRole` | `team_members.role` | 0 Member · 1 Owner |
| `ConversationType` | `conversations.type` | 0 Dm · 1 Group · 2 Channel |
| `ConversationRole` | `conversation_members.role` | 0 Member · 1 Admin · 2 Owner |
| `NotifyLevel` | `conversation_members.notify_level` | 0 All · 1 Mentions · 2 None |
| `MessageKind` | `messages.kind` | 0 Text · 1 System · 2 File · 3 Call |
| `ScanStatus` | `attachments.scan_status` | 0 Pending · 1 Clean · 2 Infected (zararlı) · 3 Failed (taranamadı) · 4 Skipped (taranmadı); sayılar teldeki `AttachmentState`'in aynısıdır. Taranmadı durumundaki dosya yalnız politika taranmadan indirmeye izin verdiği sürece indirilir (K5): indirme ucu politikayı her istekte okur, durum değişmez |
| `ScanDetail` | `attachments.scan_detail` | 0 PartMismatch · 1 ScannerError · 2 TimedOut · 3 DeadLettered · 4 NoProof · 5 ScanningOff · 6 ContentMissing (içerik pay ulaşılabilirken paydan kayboldu; `m4-files-av`) |
| `AttachmentKind` | `attachments.kind`, `upload_sessions.kind` | 0 File · 1 Thumbnail |
| `UploadSessionState` | `upload_sessions.state` | 0 Open · 1 Completed · 2 Cancelled |
| `ShareProbeStep` | `file_share_checks.failed_step` | 0 Root · 1 Write · 2 Flush · 3 Rename · 4 Read · 5 Delete · 6 Timeout |
| `CallKind` | `calls.kind` | 0 Direct · 1 Group · 2 Meeting |
| `CallState` | `calls.state` | 0 Ringing · 1 Active · 2 Ended. 3, 4 ve 5 (ilk göçün Missed, Declined, Failed'ı) M5'te emekliye ayrıldı: sonuçturlar, hiçbir kod yazmadı, yeniden kullanılmazlar |
| `CallOutcome` (M5) | `calls.outcome` | 0 None (canlı) · 1 Completed · 2 Missed · 3 Declined · 4 Cancelled · 5 Failed |
| `CallParticipantState` | `call_participants.state` | 0 Invited (M5 kullanmaz) · 1 Ringing · 2 Joined · 3 Left · 4 Declined · 5 Missed · 6 Removed (M5) |
| `CallParticipantRole` (M5) | `call_participants.role` | 0 Participant · 1 Host · 2 Cohost · 3 Viewer (webinar izleyicisi: yayınlayamaz) |
| `DevicePlatform` | `devices.platform`, `client_errors.platform` | 0 Unknown · 1 Web · 2 Windows · 3 MacOs · 4 Linux · 5 Android · 6 Ios |
| `PushKind` | `devices.push_kind` | 0 None · 1 Fcm · 2 Apns · 3 WebPush |
| `JobState` | `jobs.state` | 0 Pending · 1 Running · 2 Succeeded · 3 Dead · 4 Cancelled |
| `FederationPeerState` | `federation_peers.state` | 0 Pending · 1 Active · 2 Suspended · 3 Revoked |
| `SessionAuthMethod` | `sessions.auth_method` | 0 Unknown · 1 Kerberos · 2 Ntlm · 3 LdapBind · 4 Oidc |
| `ChannelVisibility` | `conversations.visibility` (NULL: DM, grup) | 0 Public · 1 Private |
| `MessageChangeKind` | `message_changes.kind` | 0 Edit · 1 Delete |

`loss_audits.platform` `DevicePlatform`'u kullanır.

`cluster_nodes.roles` enum değil, `Yanki.Core.Hosting.NodeRole` bit maskesidir (`int`):
1 Api · 2 Worker · 4 Search · 8 PushRelay.

`audit_logs.action` bilinçli olarak `nvarchar(64)` metindir (`user.disable`, `team.create`,
`session.revoke`): denetim fiilleri sık eklenir ve bir enum için göç gerektirmesi gereksiz sürtünmedir.

## Saklama (retention)

Saklama, kümelenmiş anahtar boyunca **toplu** silmedir; asla tek büyük `DELETE` değil. Her toplu iş
kısa bir işlemdir, böylece log büyümesi ve kilit yükselmesi sınırlı kalır.

```sql
-- Konuşma başına, en eski mesajlardan başlayarak. seq kümelenmiş anahtarın ikinci kolonu
-- olduğu için bu bir aralık silmesidir, tarama değil.
DELETE TOP (5000) FROM dbo.messages
 WHERE conversation_id = @conversation_id AND seq < @keep_from;
```

Döngü `@@ROWCOUNT < 5000` olana kadar tekrarlanır. `@keep_from`, saklama politikasından hesaplanır
(örneğin "son 2 yıl" → o tarihten önceki en yüksek `seq`).

Kurallar:

- `conversations.last_seq` **asla** düşürülmez. Silinen aralık geride boşluk bırakır, bu beklenendir:
  boşluksuzluk garantisi *tahsis* içindir, *sonsuza kadar saklama* için değil. İstemciler eksik
  aralığı `ResyncRequired` ile öğrenir.
- `messages` silindikten sonra aynı iş yetimleri temizler (FK olmadığı için otomatik değildir):
  `reactions`, `attachments`, `thread_meta` için `message_id`/`root_message_id` artık var olmayan
  satırlar.
- `attachments` silinmeden önce blob dosya deposundan kaldırılır; sıra tersine olursa yetim blob kalır (M4'ün süpürücüsü, "Dosyalar (M4)").
- Diğer tablolar zaman kolonlarının indeksi boyunca aynı `DELETE TOP (n)` kalıbıyla süpürülür:
  `sessions` (`expires_at`), `jobs` (`completed_at`: başarıyla bitenler 7 gün, ölü ya da iptal edilenler 30 gün sonra;
  `Yanki:Operations:CompletedJobRetentionDays`, `FailedJobRetentionDays`), `metrics_1m` (`bucket`),
  `client_errors` (`received_at`), `calls` (`started_at`), `loss_audits` (`day`, kümelenmiş anahtarın ilk sütunu),
  `message_changes` (`changed_at`, kümelenmiş anahtarın başından; süresi yukarıda).
- `audit_logs` yalnız açık bir saklama politikasıyla ve ayrı bir onayla süpürülür; varsayılan
  davranış hiç silmemektir.

Saklama işi M2'nin kapsamında değildir (`docs/plan-v1.md` §9); geldiğinde `jobs` kuyruğunda çalışır ve bu kalıbı
izler.

## Yapılandırma ve DI

`Yanki:Database` bölümü (`DatabaseOptions`, `ValidateDataAnnotations` + `ValidateDatabaseOptions` +
`ValidateOnStart`). `ValidateDatabaseOptions` bağlantı dizesinin `SqlConnectionStringBuilder` ile
ayrıştırılabildiğini ve bir veritabanı (`Database`/`Initial Catalog`) adlandırdığını denetler; hata
iletisi bağlantı dizesini asla yazmaz. Seçenekleri kullanan her yol (`serve`, `doctor`, `migrate`)
böylece olağan "Configuration is invalid" yolundan düşer:

| Anahtar | Varsayılan | Anlamı |
|---|---|---|
| `Yanki:Database:ConnectionString` | — (**zorunlu**) | SQL Server bağlantı dizesi. Varsayılanı yoktur: üretimde sessizce yerel bir örneğe düşmek, başlamamaktan kötüdür. |
| `Yanki:Database:CommandTimeoutSeconds` | `5` | Her sorgunun zaman aşımı. Bilinçli olarak kısa: sıcak yolda saniyelerce süren sorgu beklenecek bir şey değil, bir arızadır. |
| `Yanki:Database:MaxRetryCount` | `3` | **Yalnız EF yolları** için geçici hata (AG yük devretmesi, bağlantı kopması, kilitlenme kurbanı) yeniden denemesi; komut zaman aşımı yeniden denenmez. `0` stratejiyi kapatır. Aşağıdaki "Geçici hatalar" bölümüne bakın. |
| `Yanki:Database:MigrateOnStartup` | `false` | Açıksa host dinlemeye başlamadan önce göçleri uygular. Üretimde kapalı: yükseltme `yanki migrate` ile açık ve denetlenebilir bir adımdır. |

### Geçici hatalar: iki ayrı davranış

- **EF yolları** (`YankiDbContext`: göçler, ileride EF ile yazılan iş birimleri)
  `EnableRetryOnFailure(MaxRetryCount)` ile AG yük devretmesi, bağlantı kopması ve kilitlenme kurbanı
  (1205) sınıfı hataları yeniden dener. Komut zaman aşımını (SqlException -2) yeniden **denemez**:
  `CommandTimeoutSeconds`'ı aşan bir sorgu tek denemeden sonra hata verir (EF bunu bilerek dışarıda
  bırakır; zaman aşımına uğrayan komut sunucuda tamamlanmış olabilir). Bu strateji kullanıcının açtığı
  işlemleri (`BeginTransaction`) reddeder: `YankiDbContext` üzerinde işlem açan her iş birimi
  `Database.CreateExecutionStrategy().ExecuteAsync(...)` içine sarılmalıdır.
- **Ham SQL yolları** (M2 sohbet yolları, `SqlJobQueue`, `SqlClusterNodeRegistry`, sağlık ve
  doctor kontrolleri) **asla** yeniden denemez; hata çağırana gider. M2 sohbet yolları geçici hatayı (bağlantı kopması,
  zaman aşımı, kilitlenme kurbanı, yük devretme, havuz tükenmesi) `DataUnavailableException`'a çevirir (WS'te
  `UNAVAILABLE`, HTTP'de `503`); iptal `OperationCanceledException` olarak çıkar; başka her hata bir kusurdur.
- Mesaj ekleme yeniden denemesi **istemcinindir**: gönderim `clientMsgId` sayesinde idempotenttir ve
  istemci zaman aşımında aynı kimlikle yineler. Sunucu tarafında ekleme yeniden denemesi yoktur.

Data entegrasyon testleri üretimdeki strateji (`MaxRetryCount = 3`) ile çalışır; yalnız komut zaman
aşımı soğuk LocalDB için 60 s'ye çıkarılır.

`services.AddYankiData(builder.Configuration)` şunları kaydeder:

| Servis | Ömür | Not |
|---|---|---|
| `YankiDbContext` | havuzlanmış scoped | `AddDbContextPool`, `NoTracking`, `EnableRetryOnFailure`, `CommandTimeout` |
| `IMigrationRunner` → `EfMigrationRunner` | scoped | |
| `IChatMessageWriter` → `SqlChatMessageWriter` | singleton | gönderim ve silme partisi |
| `IReadCursorWriter` → `SqlReadCursorWriter` | singleton | okundu imleci |
| `IConversationReader` → `SqlConversationReader` | singleton | `/sync`, geçmiş, değişiklikler, üye listesi |
| `IConversationWriter` → `SqlConversationWriter` | singleton | DM, grup, üye yazımı |
| `IDeliveryReader` → `SqlDeliveryReader` | singleton | boşluk doldurma, yakalama, oynatma |
| `UuidV7` | singleton (`AddYankiIds`) | sürecin tek monoton kimlik kaynağı |
| `IJobQueue` → `SqlJobQueue` | singleton | |
| `IDeviceRegistry` → `SqlDeviceRegistry` | singleton | M5: cihaz kaydı ve oturumun cihazı |
| `IPushSubscriptionStore` → `SqlPushSubscriptionStore` | singleton | M5: web push abonelikleri |
| `IMediaNodeKeyStore`, `IWebPushKeyStore` → `SqlClusterSecretStore` | singleton | M5: `cluster_secrets`; kimlik modülünün `ISecretProtector`'ını ister |
| `MediaOptions`, `PushOptions` | seçenek | M5: `Yanki:Media` ve `Yanki:Push` (`docs/configuration.md`); medya ve push modülleri kendi kayıtlarını yapana dek burada bağlanır |
| `IHistoryLineageStore` → `SqlHistoryLineageStore`; `IHistoryLineage` → `HistoryLineage` | singleton; `api` düğümünde barındırılan hizmet | `/sync`'in `lineage` değeri (`cluster_secrets`, `chat-lineage`) |
| `IClusterNodeRegistry` → `SqlClusterNodeRegistry` | singleton | |
| `IDoctorCheck` → `SqlDoctorCheck` | singleton (enumerable) | `yanki doctor` kontrolü, adı `sql` |
| `SqlConnectionSource` | singleton | EF dışı yolların ADO.NET bağlantıları |
| `TimeProvider` | singleton (`TryAdd`) | testler kendi sağlayıcısını önceden kaydedebilir |
| Sağlık kontrolü `sql` | — | `AddHealthChecks().AddCheck<SqlHealthCheck>("sql", tags: ["ready"])`, tek gidiş-dönüş, 2 sn bütçe; en az bir göç uygulanmamışsa (`dbo.__EFMigrationsHistory` yok ya da boş: şema oluşturulmamış) `Unhealthy` ve "run 'yanki migrate'"; 2 sn içinde yanıt yoksa ileti `yanki migrate` ve `yanki doctor`'a yönlendirir |
| `IValidateOptions<DatabaseOptions>` → `ValidateDatabaseOptions` | singleton (enumerable) | bağlantı dizesi ayrıştırılabilir ve veritabanı adlandırıyor |

Host tarafında yapılması gerekenler: `AddYankiData(builder.Configuration)` çağrısı, hazır olma uç
noktasının `ready` etiketiyle eşleştirilmesi (`app.MapHealthChecks("/readyz", new() { Predicate = r
=> r.Tags.Contains("ready") })`), `yanki migrate` komutunun `IMigrationRunner`'a bağlanması ve
`MigrateOnStartup` true ise başlangıçta `MigrateAsync` çağrılması.

## Göçler

### Yeni göç ekleme

```bash
cd server
dotnet ef migrations add <Ad> --project src/Yanki.Data --startup-project src/Yanki.Data
dotnet build Yanki.slnx -m:1 -p:NodeReuse=false     # üretilen kod derlenmeli
dotnet ef migrations script --project src/Yanki.Data --startup-project src/Yanki.Data
```

Tasarım zamanı bağlantı dizesi `YankiDbContextFactory`'den gelir: `YANKI_DB` ortam değişkeni, yoksa
`Server=(localdb)\MSSQLLocalDB;Database=yanki_dev;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False`.

Boş bir veritabanına uygulayıp doğrulamak için:

```bash
YANKI_DB='Server=(localdb)\MSSQLLocalDB;Database=yanki_scratch;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False' \
  dotnet ef database update --project src/Yanki.Data --startup-project src/Yanki.Data
```

`src/Yanki.Data/Migrations/.editorconfig` bu klasördeki dosyaları üretilmiş kod sayar; aksi halde
`TreatWarningsAsErrors` iskele kodunu derleme hatasına çevirirdi.

### `Init` göçünde elle eklenen iki adım

Üretilen dosyada iki ifade elle eklenmiştir ve `docs/data-model.md` bunların kayıt yeridir:

1. **RCSI**, `Up()`'ın başında, `suppressTransaction: true` ile:
   `ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;`
   İşlem içinde çalışamaz ve veritabanındaki tek bağlantı olmak ister — göç koşucusunun uygulama
   kilidini `master`'da alma sebebi budur.
2. **Sayfa sıkıştırma**, `Up()`'ın sonunda, indeksler oluştuktan sonra:
   `ALTER INDEX ALL ON [messages] REBUILD WITH (DATA_COMPRESSION = PAGE);`
   `messages` açık ara en büyük tablodur ve satırları sayfa içinde son derece tekrarlıdır (aynı
   `conversation_id`, az sayıda farklı `sender_id` ve `kind`, birbirine yakın zaman damgaları), bu
   yüzden sayfa sıkıştırma tipik olarak tabloyu yarıya indirir: daha az sayfa = daha az mantıksal
   okuma ve gigabayt başına daha çok geçmiş. Karşılığında ekleme başına biraz CPU harcanır, ki
   ekleme yolu bunu kaldırır.

> **Dikkat:** İleride `messages` tablosunu yeniden oluşturan bir göç yazılırsa `ALTER INDEX ALL ...
> DATA_COMPRESSION = PAGE` ifadesini o göçün sonunda **tekrar** çalıştırın; aksi halde sıkıştırma
> sessizce kaybolur. `MigrationTests.Messages_is_page_compressed_and_clustered_on_conversation_and_seq`
> bunu yakalar.

### İstatistikler (`M2AsyncStatistics`, m2-stab)

SQL Server'ın varsayılanında bir istatistik eşzamanlı güncellenir: değişiklik sayısı eşiği aştıktan sonra o istatistiğe ihtiyaç
duyan ilk derleme (ya da yeniden derleme) tabloyu örnekleyerek tarar ve istatistiği bekleyen her ifade onu bekler. Eşik büyük
tablolarda `sqrt(1000 × satır)` değişikliktir; `messages`'ta her gönderim bir eklemedir, yani 50M satırda ~224 bin eklemede, 700
gönderim/sn'de ~5 dk'da bir aşılır. Ölçülen bekleme `messages`'ın beş istatistiğinin sırayla güncellenmesiydi (her biri 0,2–0,6
sn, toplam 1,4–2,1 sn): gönderimler 0,6 sn'ye kadar bekledi ve o anda derlenen bir sıralayıcı boşluk doldurması
(`IDeliveryReader.ReadForwardAsync`) konuşmasının teslimini güncellemenin sonuna kadar tuttu (`docs/m2-measurements.md`
"Madde 4'ten önce"). Göç iki ayar yapar, ikisi de işlem dışında (`suppressTransaction`):

- `ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC ON;` ifade elindeki istatistikle derlenir, güncelleme arka plan işi olur.
  Bedeli: güncelleme bitene kadar (saniyeler) planlar eski istatistikle yapılır; Yankı'nın sıcak ifadeleri anahtar üzerinde arama
  yaptığı için plan seçimi istatistiğin tazeliğine duyarlı değildir.
- `ALTER DATABASE SCOPED CONFIGURATION SET ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = ON;` (SQL Server 2022 ve sonrası; eski bir
  sunucuda atlanır): arka plan işi yeni istatistiği yerine koyarken aldığı şema kilidini düşük öncelikte bekler, o arada derlenen
  ifadeleri bloklamaz.

`yanki doctor`'un `sql` denetimi seçenek kapalıysa uyarı verir (`autoUpdateStatisticsAsync`). Eşik ve bekleme süresi düğümün
çekirdek sayısına bağlı değildir: eşik satır sayısından, güncellemenin süresi SQL'in tabloyu örnekleme maliyetinden gelir (satır
arttıkça örnek büyür).

### `M1Identity` göçünde elle eklenen adım

EF, `IX_messages_parent_id_seq`'teki `INCLUDE`'u kaldırmak için indeksi düşürüp yeniden oluşturur; yeni
indeks `Init`'in sayfa sıkıştırmasını kaybederdi. Üretilen `DropIndex`/`CreateIndex` çifti her iki yönde tek
bir ifadeyle değiştirildi:
`CREATE INDEX [IX_messages_parent_id_seq] ON [messages] (...) WHERE [parent_id] IS NOT NULL WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE);`
(`Down()` aynı ifadeyi `INCLUDE ([conversation_id])` ile çalıştırır). Göç yalnız SQL Server 2016'dan beri
var olan söz dizimi kullanır; laboratuvardaki SQL Server 2022'de ve üretimdeki 2025'te aynı çalışır.
`IdentityMigrationTests` göçü M0 verisi olan bir veritabanında ileri, geri ve yeniden ileri uygular.

### `M2Chat` göçünde elle yazılan adımlar

Üretilen dosya şu noktalarda elle düzenlenmiştir:

1. **Mesaj kimliği kolonları** (`messages.id`, `messages.parent_id`, `reactions.message_id`,
   `thread_meta.root_message_id`, `attachments.message_id`) EF'in `AlterColumn`'u yerine ham SQL ile çevrilir: bağımlılar
   (`IX_messages_id`, `IX_messages_parent_id_seq`, `PK_reactions`, `PK_thread_meta`, `IX_attachments_message_id`) düşürülür,
   kolon `binary(16)` yapılır, baytlar RFC sırasına çevrilir, bağımlılar yeniden kurulur. `CAST(uniqueidentifier AS
   binary(16))` .NET'in `ToByteArray()` düzenini verir (ilk üç grup küçük uçlu); permütasyon kendi tersidir, `Down()` aynı
   ifadeyi önce uygular, sonra kolonu `uniqueidentifier`'a döndürür. EF'in ürettiği yol birincil anahtar kolonlarında
   başarısız olur, baytları çevirmez ve indeksleri sıkıştırmasız kurardı.
2. **Gövde** `nvarchar(4000)`'e daraltılmadan önce 4.000 birimden uzun bir gövde varsa göç `THROW` ile durur (hiçbir şey
   değişmez); kırpma yoktur.
3. Var olan satırlar `members_rev = 1` ve `visible_from_seq = 1` alır (oluşturmadaki ilk üyeler gibi).
4. `IX_messages_conversation_id_rev` `DATA_COMPRESSION = PAGE` ile kurulur ve göçün iki yönü de sonunda
   `ALTER INDEX ALL ON [messages] REBUILD WITH (DATA_COMPRESSION = PAGE)` çalıştırır.

**Büyük tablo kuralı.** Bu göç `messages`'ı yeniden yazar; büyük bir tabloda dakikalar ile saatler sürer ve şema kilidi
tutar. `MigrateOnStartup` açıkken `MigrateOnStartupHostedService`, bekleyen bir büyük tablo göçünün
(`LargeTableMigrations`) tablosu 100.000 satırı aşıyorsa (`sys.partitions`'tan, tarama yok) onu uygulamaz: host başlamaz
ve ileti açık adımı söyler (düğümleri durdur, `yanki migrate`, yeniden başlat). Komut satırı yolu (`yanki migrate`) bu
sınırı uygulamaz; komut zaman aşımı 30 dakikadır, çok büyük bir tabloda bakım penceresi gerekir.
`ChatMigrationTests` göçü M1 verisi olan bir veritabanında ileri, geri ve yeniden ileri uygular (kimlik baytları iki
yönde, sıkıştırma) ve başlangıçta reddi sınar.

### Göç kuralları (M3'ten itibaren, T16)

Hedef sürümler arasında SQL Server Standard da vardır ve büyük tablolar (`messages`, `conversation_members`) çevrimiçi indeks
işlemi olmadan yeniden yazılamaz. Bu yüzden:

1. Göç eklemelidir: var olan sütun silinmez, daraltılmaz, anlamı değiştirilmez.
2. Var olan bir tabloya eklenen her sütun **boş bırakılabilir ve varsayılansızdır**. Boş bırakılamayan varsayılanlı sütun
   Standard'da bütün satırları yeniden yazar; boş bırakılabilir, varsayılansız sütun (sayfa sıkıştırmalı tabloda da) yalnız
   meta veridir. Var olan satırlar NULL taşır ve NULL'un anlamı belgede yazılıdır ("henüz sayılmadı", "hiç olmadı").
3. Var olan bir büyük tabloya `CHECK` ya da `FK` eklenmez (eklemek bütün satırları tarayarak doğrular); sınır sütun tipidir.
4. `messages`'a indeks eklenmez ve var olan indeksi yeniden kurulmaz; `conversation_members`'ın indeksi yeniden kurulmaz.
   İhtiyaç bunu gerektirirse büyük tablo göçüdür: ayrı karar, `LargeTableMigrations` girdisi ve bakım penceresi.
5. Göç sahada düğümler durmuşken `yanki migrate` ile uygulanır (P1); karışık sürümlü küme v1'den önce desteklenmez.
6. 2. kural **var olan tablolara eklenen sütunlar** içindir (lider kararı, `docs/m3-plan.md` P17 (a); T16'nın metni buna göre
   düzeltildi). Yeni tabloların sütunları anlamlarına göre boş bırakılamaz olabilir (yeniden yazılacak satır yoktur), ama
   varsayılan kısıtı taşımazlar: değeri her zaman yazan kod verir.
7. Göçün testi bir önceki göçün verisi üzerinde ileri, geri, ileri koşar ve 2. ile 4. kuralı gerçek şema ve göçün SQL'i
   üzerinde denetler (`M3MigrationTests`).

Laboratuvarın 500M veritabanına M3 göçü uygulanmaz (M2 kapanana kadar M2'nindir).

### `M3Messaging` göçü

Eklenenler: `messages.deleted_by`, `messages.mentions`, `messages.reaction_summary`; `conversations.visibility`,
`conversations.last_everyone_mention_seq`, `conversations.member_count`; `teams.general_conversation_id` (FK ve filtreli
benzersiz indeksiyle; `teams` küçüktür); tablolar `message_changes`, `search_nodes`, `loss_audits`. `conversation_members`'a
dokunulmaz (mention sayacı `mention_count`, `/sync`'in kapsayan indeksi M2'den beri vardır). Düzenleme geçmişi tablosu yoktur
(K5); dizin grubundan takıma eşleme yoktur (K7); takım başına kanal sınırı seçenektir (P5). Üye sayısı doldurulmaz (P9).

- **Yalnız meta veri.** `messages` ve `conversations`'a eklenen sütunlar satır yazmaz. Ölçüm (2026-11-30, LocalDB 17.0): 2M
  satırlık sayfa sıkıştırmalı bir tabloya aynı üç `messages` sütununu eklemek 1 ms ve 2,5 KB log sürdü, sayfa sayısı değişmedi
  (3.285 → 3.285). Göç bu yüzden `LargeTableMigrations`'ta değildir; `ALTER TABLE` yine de `messages` üzerinde kısa bir şema
  kilidi ister, P1 gereği düğümler durmuşken uygulanır.
- **Elle yazılan adım: `reactions.emoji` harmanlaması.** SQL Server anahtar sütununun harmanlamasını değiştirmez ve EF'in
  `AlterColumn`'u anahtarı düşürmez: `Up()` `PK_reactions`'ı düşürür, sütuna bağlı ve bir indekse ait olmayan istatistikleri
  (otomatik `_WA_Sys` ya da elle oluşturulmuş; onlar da harmanlama değişikliğini engeller, SQL Server gerektiğinde yeniden
  oluşturur) düşürür, sütunu `Latin1_General_100_BIN2` yapar, anahtarı yeniden
  kurar (tablo bugün boştur; M2'de tepki yazan kod yoktur). `Down()` önce eski harmanlamada çakışacak satırları (yalnız emojisi
  farklı olanlar) siler, her grubun en eskisini tutar, sonra aynı adımlarla sütunu `DATABASE_DEFAULT`'a döndürür.
  `M3MigrationTests` iki yönde de sütunda indeks dışı bir istatistik bırakarak bu adımı sınar.
- `Down()` M3'ün sütunlarını ve tablolarını düşürür: özetler, mention listeleri, moderatör bilgisi ve değişiklik kaydı kaybolur
  (M2'nin onları okuyan kodu yoktur). Sütun düşürmek de yalnız meta veridir.
- `M3MigrationTests`: M2 verisi olan veritabanında ileri, geri, ileri; var olan tablolara tam olarak beklenen sütunların, boş
  bırakılabilir ve varsayılansız eklendiği; M2 satırlarının değişmediği; `messages` ve `conversation_members` indekslerinin aynı
  kaldığı; iki farklı emojinin aynı kullanıcıda iki anahtar olduğu; en kötü reaksiyon özetinin UTF-8 sütununda bayt kaybı olmadan
  2.000 baytın altında kaldığı. İkinci test göçün iki yöndeki SQL'inde bu iki tabloda `CREATE INDEX`, `ALTER INDEX` ya da
  `REBUILD` olmadığını denetler.

### `M4Files` göçü

M4'ün tek göçü (`m4-files-store`; dalga 1 paketleri göç eklemez). Yeni tablolar: `upload_sessions`, `upload_parts`,
`scanner_proofs`, `file_share_checks`, `file_policy`, `desktop_releases`, `desktop_update_envelopes` (yukarıda "Dosyalar
(M4)"). `messages` ve `conversations`'a dokunulmaz. `conversation_members`'ın sütunları ve satırları aynı kalır; tek değişen
`IX_conversation_members_user_id`'dir.

- **Elle yazılan adım: üye indeksi yeniden kurulur** (lider kararı, `m4-contract-list`; yukarıdaki 4. kuralın adlı
  istisnası). `/sync` satırı M4'te `joinedAt` taşır; `joined_at` indeksin INCLUDE listesine girer (ölçülen nedeni yukarıda,
  `conversation_members`). `Up()` indeksi tek ifadeyle, `CREATE INDEX ... WITH (DROP_EXISTING = ON)` ile yeniden kurar: indeks
  hiçbir an yoktur. `Down()` aynı biçimde M2'nin listesine döner. Yeniden kurma bütün üyelik satırlarını okur: süresi üyelik
  satırı sayısıyla büyür ve bu sürede tablo kilitlidir (çevrimiçi indeks işlemi kullanılmaz; düğümler durmuşken uygulanır,
  5. kural). Göç bu yüzden `LargeTableMigrations`'tadır (`conversation_members`): tablo 100.000 satırı aşıyorsa başlangıçta
  uygulanmaz, `yanki migrate` ile uygulanır. Büyük bir veritabanındaki süresini M4'ün ölçüm paketi kaydeder.

- **Elle yazılan adım: `attachments` yeniden kurulur.** Tablo ilk göçten beri vardır ama M4'ten önce hiçbir kod ona yazmaz;
  birincil anahtar sütununun tipi değiştiği için (sıralı GUID → `binary(16)` UUIDv7) EF'in sütun sütun `AlterColumn`'u
  çalışmaz. `Up()` önce tabloda satır olup olmadığına bakar: varsa `THROW 50000` ile durur, hiçbir şey değişmez (kim yazdıysa
  önce o bulunur); yoksa tabloyu düşürür ve M4 biçimiyle kurar. Bu, "göç eklemelidir" kuralının (yukarıda, 1. kural) bilinçli
  ve adlı istisnasıdır: düşürülen tablo boştur.
- `Down()` M4 tablolarını ve satırlarını düşürür, `attachments`'ı M3 biçimiyle (boş) yeniden kurar: M3 kodu bunların hiçbirini
  okumaz. Paydaki dosyalar kalır; M4'ten M3'e dönüşte pay klasörü ayrıca temizlenir (`docs/operations.md` §13).
- `M4FilesMigrationTests`: M3 verisi olan veritabanında; yazılmış bir `attachments` satırı göçü durdurur ve şema değişmez;
  ileri, geri, ileri; üç sıcak tablonun sütunları, indeksleri ve satırı aynı kalır; üye indeksinin INCLUDE listesi ileride
  `joined_at`'i taşır, geride taşımaz; iki yöndeki SQL'de bu tabloları adlandıran tek satır üye indeksinin
  `DROP_EXISTING` ile yeniden kurulmasıdır.

### `M5Calls` göçü

M5'in şema göçü (`m5-schema`; dalga 1 paketleri göç eklemedi; P46'nın tek sütunu sonradan kendi göçüyle geldi, aşağıda "M5CallsMovedAt göçü"). Yalnız ekleme:

- Yeni tablolar `web_push_subscriptions` ve `cluster_secrets` (yukarıda "Kimlik").
- `calls` ve `call_participants`'a boş bırakılabilir, varsayılansız sütunlar ve yukarıdaki indeksler ("Aramalar (M5)").
  `IX_calls_ringing`'in süzgeci dalga 0'ın sonunda göçün kendisinde düzeltildi (`state = 0` → `state < 2 AND ring_deadline IS NOT
  NULL`; çalma kişinindir): göç kalıcı hiçbir yere uygulanmamıştı, ikinci göç eklenmedi. İki tablo
  ilk göçten beri vardır ve M5'ten önce hiçbir kod onlara yazmaz: sütunlar yalnız meta veridir, indeksler boş tablo üzerinde
  kurulur, büyük bir tabloda uzun kilit yoktur. Göç `LargeTableMigrations`'ta değildir.
- Başka tabloya dokunulmaz: `sessions` yalnız aboneliklerin yabancı anahtarının hedefi olarak adlandırılır (şeması değişmez);
  `messages`, `conversations` ve `conversation_members` iki yönde de adlandırılmaz. Mesajın sıcak yolunun hiçbir saklı yordamı ya
  da partisi değişmez.
- `CallState`'in 3–5 değerleri emekliye ayrılır (enum'dan çıkar, sayılar yeniden kullanılmaz); `CallParticipantState` 6 Removed
  ve iki yeni enum (`CallOutcome`, `CallParticipantRole`) gelir. Satır olmadığı için veri dönüşümü yoktur.
- `Down()` yeni tabloları, sütunları ve indeksleri düşürür (M4 kodu hiçbirini okumaz); M5'te yazılmış arama, abonelik ve sır
  satırları kaybolur.
- `M5CallsMigrationTests`: M4 verisi olan veritabanında ileri, geri, ileri; eklenen tablolar ve sütunlar tam olarak bunlardır,
  arama tablolarına eklenen her sütun boş bırakılabilir ve varsayılansızdır; mesaj ve oturum tablolarının sütun ve indeksleri
  aynı kalır; iki yöndeki SQL sıcak tabloları adlandırmaz. `M5SchemaTests`: tekil indeks ikinci canlı aramayı (ekleme ya da
  yeniden canlandırma) reddeder, ilk bitince yenisine izin verir, bağlantılı toplantılar çakışmaz, yinelenen başlatma ayrı
  tanınır; el değiştiren cihaz; oturumun abonelikleri silme çağrısından sonra yok ve bitmiş oturumunki hiç okunmaz; sırların
  yuvası.

### `M5CallsMovedAt` göçü

`m5-calls-move-grace` (P46). Yalnız `calls.media_moved_at datetime2(3) NULL` eklenir: varsayılansız, indekssiz; yalnız meta veri,
hiçbir satır yazılmaz, başka tablo adlandırılmaz. Göç `LargeTableMigrations`'ta değildir. Yerleştirme ifadesi aynı satırın aynı
`UPDATE`'inde bir sütun daha yazar (ölçüde yazma başına mantıksal okuma ve ifade sayısı değişmedi: 10,1 okuma, 2 ifade); "çalan ve
süren aramalarım", aramanın okuması ve geçişin yazması sütunu okumaz; mutabakatın sayfa okuması aynı satırdan bir sütun fazla okur.
`Down()` sütunu düşürür (önceki kod onu okumaz). `M5CallsMigrationTests` sütunun boş bırakılabilir ve varsayılansız olduğunu ve iki
yöndeki SQL'in yalnız `calls`'u adlandırdığını da denetler.

### `M5CallsMediaGone` göçü

`m5-calls-media-gone` (P48). Yalnız `call_participants.media_gone_at datetime2(3) NULL` eklenir: varsayılansız, indekssiz; yalnız
meta veri, hiçbir satır yazılmaz, başka tablo adlandırılmaz. Göç `LargeTableMigrations`'ta değildir. Geçişin yazması değişen satırda
bir sütun daha yazar (değişiklik dizisinin `g` alanı), aramanın okuması ve mutabakatın sayfa okuması aynı satırdan bir sütun fazla
okur; yerleştirme ifadesi yer değiştiğinde aynı kısa işlemde aramanın oturan satırlarını günceller (kümelenmiş anahtarın
`call_id` aralığı). "Çalan ve süren aramalarım" ve indeksleri sütunu okumaz. `Down()` sütunu düşürür (önceki kod onu okumaz).
`M5CallsMigrationTests` sütunun boş bırakılabilir ve varsayılansız olduğunu ve iki yöndeki SQL'in `calls`'u adlandırmadığını
denetler.

### Göçlerin uygulanması (çalışma zamanı)

`EfMigrationRunner`:

1. Bağlantı dizesinin bir kopyasıyla `master`'a bağlanır ve
   `sp_getapplock @Resource = 'yanki-migrate:<veritabanı adı>', @LockMode = 'Exclusive',
   @LockOwner = 'Session', @LockTimeout = 60000` alır. `Session` sahipliği sayesinde süreç öldürülse
   bile kilit bağlantı kapanınca serbest kalır. Kaynak adı veritabanı adını taşır, böylece aynı örnek
   üzerindeki iki Yankı kurulumu (veya iki test veritabanı) birbirini beklemez.
2. Veritabanı yoksa oluşturur (`RelationalDatabaseCreator`).
3. Bekleyen göç yoksa hiçbir şey yapmaz; varsa `Database.MigrateAsync()` çağırır.
4. Kilidi bırakır. Bırakma başarısız olursa yalnız uyarı loglanır (kilit bağlantı kapanınca zaten
   serbest kalır); göçün kendi sonucunu asla örtmez.

Oluşturma ve göç adımları, sıcak yolun 5 s'lik `CommandTimeoutSeconds`'ı yerine koşucunun kendi
**30 dakikalık** komut zaman aşımıyla çalışır (dolu bir tabloda indeks yeniden oluşturmak dakikalar
sürer). `MigrateOnStartup` ile başlayan bir düğümün ilk durum okuması ve büyük tablo satır sayımı kilidin
60 saniyesini bekler (yavaş cevap veren bir veritabanı başlatmayı çıkış koduyla bitirmez); `yanki doctor` ve
`yanki migrate`'in durum okuması `CommandTimeoutSeconds`'ı korur.

`yanki doctor`'ın `sql` kontrolü: veritabanı yoksa veya oturuma erişilebilir değilse (SQL hatası
4060) ve hiç göç uygulanmamışsa **Error** ("run 'yanki migrate'"); göçlerin bir kısmı bekliyorsa
**Warning** (kademeli yükseltmede düğüm uyumlu eski şemayı sunabilir).

Kademeli yükseltmede aynı anda başlayan ikinci düğüm en fazla 60 saniye bekler ve ardından bekleyen
göç bulamaz.

## Testler

```bash
cd server
dotnet test tests/Yanki.UnitTests -m:1 -p:NodeReuse=false          # veritabanı gerekmez
dotnet test tests/Yanki.IntegrationTests -m:1 -p:NodeReuse=false   # LocalDB
dotnet test tests/Yanki.IntegrationTests -m:1 -p:NodeReuse=false --filter "FullyQualifiedName~IntegrationTests.Data"   # yalnız Data testleri
```

Entegrasyon testleri her test sınıfı için `yanki_test_<8 hex>` adında bir veritabanı oluşturur,
gerçek `IMigrationRunner` ile göçleri uygular ve sonunda düşürür.

- `YANKI_TEST_DB_SERVER` sunucuyu değiştirir (varsayılan `(localdb)\MSSQLLocalDB`).
- `YANKI_SKIP_DB_TESTS=1` yalnız **Data** testlerini (`[RequiresSqlServerFact]`) atlar. Host
  testleri (`IntegrationTests.Host`) her durumda LocalDB ister ve bu anahtarla atlanmaz.
