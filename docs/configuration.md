# Yankı yapılandırması

`yanki.exe` tek binary'dir: Windows servisi olarak çalışır ve aynı zamanda bir CLI'dır.
Bu belge **host'un sahip olduğu** ayarları (`Yanki:Node`, `Yanki:Server`, `Yanki:Logging`),
komut satırını ve yapılandırma kaynaklarının önceliğini tanımlar. Modüllerin kendi bölümleri
(`Yanki:Database`, `Yanki:Realtime`, …) ilgili modül belgelerinde anlatılır.

Bozuk yapılandırma **başlangıçta** hata verir: seçenekler `DataAnnotations` + `IValidateOptions`
ile doğrulanır ve `ValidateOnStart()` ile bağlanır. `yanki config validate`, `ValidateOnStart()` ile
kayıtlı tüm seçenekleri (host ve modüller) ve başlangıç korumalarını (`DevCert`, `AllowDevTokens`)
sunucu başlatmadan çalıştırır ve düğümün bağladığı **her** seçenek bölümünün (host ve modüller) geçerli
değerlerini `anahtar  değer` satırları olarak yazdırır (varsayılanlar ve `--urls` gibi sonradan uygulananlar dahil;
bağlantı dizesinin parolası ve adı `…Password`/`…Secret` ile biten ayarlar yazdırılmaz). Geçerli JSON olmayan bir
yapılandırma dosyası da dosya adını ve ayrıştırıcı mesajını veren tek satırlık bir yapılandırma hatasıdır (çıkış kodu 3).
Türüne çevrilemeyen bir değer (`true`/`false` olmayan bir bool, sayı olmayan bir sayı, `00:05:00` biçiminde olmayan bir
süre, listede olmayan bir enum adı) her komutta ve serviste aynı biçimde tek satırdır: anahtarı ve beklenen biçimi
söyler, değeri yazmaz (ör. `Yanki:Operations:LossAuditEnabled: the value is not valid; expected true or false.`),
çıkış kodu 3; düğüm logu da değeri taşıyan host hatasını yazmaz. `yanki config validate` her bölümün hatasını tek
koşuda listeler (çevrilemeyen değerler ve doğrulama hataları birlikte); bir bölümde çevrilemeyen değer düzelene kadar o
bölümün kendi doğrulama hataları görünmez. `serve` ve servis çevrilemeyen ilk değeri bildirip durur; tam liste için
`yanki config validate` çalıştırılır.

---

## 1. Yapılandırma kaynakları

Sonraki kaynak öncekini ezer:

| # | Kaynak | Not |
|---|---|---|
| 1 | `appsettings.json` (yanki.exe'nin yanında) | Ürünle gelen varsayılanlar. Kuruluma dokunmayın. |
| 2 | `appsettings.{Environment}.json` (yanki.exe'nin yanında) | `ASPNETCORE_ENVIRONMENT` (varsayılan `Production`). |
| 3 | `%ProgramData%\Yanki\appsettings.json` | **Makine yapılandırması.** `Install-Yanki.ps1` (tam kurulum veya `-ConfigOnly`) şablondan üretir; MSI yapılandırma dosyası yazmaz. Yükseltmede korunur. |
| 4 | `%ProgramData%\Yanki\appsettings.Local.json` | Tek makineye özel geçici düzeltmeler. |
| 5 | `--config <dosya>` | Ek JSON dosyası. Dosya yoksa süreç hata ile çıkar. |
| 3–4 (alternatif) | `--data-dir <dizin>` verilirse `<dizin>\appsettings.json` ve `<dizin>\appsettings.Local.json`, `%ProgramData%\Yanki` çiftinin yerini alır. |
| 6 | Ortam değişkenleri | Önce ön eksiz, sonra `YANKI_` ön ekli olanlar. |
| 7 | Komut satırı (`--role`, `--urls`, `--set`) | En yüksek öncelik. |

İçerik kökü (content root) her zaman **yanki.exe'nin bulunduğu dizindir**; Windows servisi
`C:\Windows\System32` çalışma diziniyle başladığı için bu sabitlenmiştir.

### Ortam değişkeni biçimi

`YANKI_` ön eki `Yanki` kök bölümünün yerine geçer ve `__` bölüm ayırıcısıdır:

```
YANKI_Server__DrainSeconds=60          ->  Yanki:Server:DrainSeconds = 60
YANKI_Node__Roles=api,worker           ->  Yanki:Node:Roles = api,worker
YANKI_Server__Certificate__Thumbprint  ->  Yanki:Server:Certificate:Thumbprint
YANKI_Server__Urls__0=https://+:8443   ->  Yanki:Server:Urls:0
```

Ön eksiz ortam değişkenleri de okunur (`Yanki__Server__DrainSeconds` gibi), ancak Yankı ayarları
için `YANKI_` biçimini tercih edin. Çerçevenin `Logging:LogLevel` bölümü (ve
`Logging__LogLevel__Default` gibi değişkenler) **etkisizdir**: tek log sağlayıcısı Serilog'dur,
seviye `Yanki:Logging:MinimumLevel` ile ayarlanır (bkz. §5).

> **Dizi uyarısı.** Yapılandırma dizileri **eleman eleman** birleşir. `appsettings.json` üç URL
> tanımlıyorsa ve `%ProgramData%` dosyası bir tane yazıyorsa sonuç üç elemanlıdır (yalnızca ilki
> değişir). Listeyi tümüyle değiştirmek için `--urls` kullanın: bu seçenek `Yanki:Server:Urls`
> değerini bütün olarak değiştirir.

---

## 2. Komut satırı

```
yanki                       # = yanki serve (Windows servisi bunu çalıştırır)
yanki serve   [seçenekler]
yanki migrate [seçenekler]
yanki doctor  [seçenekler]
yanki version
yanki config validate [seçenekler]
```

Tüm komutlarda geçerli seçenekler:

| Seçenek | Anlamı |
|---|---|
| `--config <dosya>`, `-c` | Ek JSON yapılandırma dosyası (kaynak sırası: 5). |
| `--data-dir <dizin>` | Node veri dizini (varsayılan `%ProgramData%\Yanki`). Dizindeki `appsettings.json` ve `appsettings.Local.json` kaynak 3–4 yerine yüklenir; `Yanki:Logging:Directory` varsayılanı `<dizin>\logs` olur; çözülen yol `Yanki:DataDirectory` anahtarıyla yayımlanır (**ayrılmış**, henüz hiçbir modül okumaz). Sondaki tırnak ve dizin ayırıcıları atılır. Dizin yoksa hata değildir; dosyaları yüklenmez. Windows servisi (MSI / Install-Yanki.ps1) bu seçenekle başlar. |
| `--role <roller>` | `Yanki:Node:Roles` değerini ezer, örn. `--role api,worker`. |
| `--urls <urls>` | `Yanki:Server:Urls` değerini **tümüyle** değiştirir. Virgülle veya boşlukla ayrılır. |
| `--set <anahtar>=<değer>` | Tek bir yapılandırma anahtarını ezer, örn. `--set Yanki:Server:DrainSeconds=60`. Tekrarlanabilir. |
| `--help`, `-h` | Yardım. |

Genel host ayarları (`--environment`, `--contentRoot`, `--applicationName`, `--webroot`)
doğrudan host builder'a geçer; dağıtım betikleri ve ASP.NET Core test host'u bunları kullanır.

### Çıkış kodları

| Kod | Anlamı |
|---|---|
| 0 | Başarılı. |
| 1 | Komut çalıştı ama başarısız bildirdi (`doctor` bir Error buldu, `migrate` başarısız oldu, bilinmeyen komut veya seçenek, beklenmeyen bir hata). |
| 2 | **Ayrılmış** (eskiden "gerekli servis kayıtlı değil"; artık üretilmez, başka anlamda kullanılmaz). |
| 3 | Yapılandırma geçersiz; host başlamayı reddetti (doğrulama hatası, türüne çevrilemeyen değer, geçersiz JSON, eksik `--config` dosyası, sertifika veya özel anahtar sorunu, başlangıç koruması). |
| 4 | Yalnız `serve` (ve servis): bir arka plan hizmeti ya da mesh döngüsü çöktü ve düğüm kendini durdurdu; servis yöneticisi onu yeniden başlatır (`docs/operations.md` §12.5). Servis yöneticisine bildirilen kod 4 değil **1067**'dir (ERROR_PROCESS_ABORTED; Sistem günlüğünde 4'ün metni yanlış bir dosya hatası olurdu); sürecin kodu 4'tür. |

Süreci bitiren her hata stderr'e yazılır. Süreç Windows servisi olarak çalışıyorsa (stderr görünmez)
aynı metin ayrıca en iyi çabayla Windows olay günlüğüne (kaynak `Yanki`, Error) ve
`<veri-dizini>\logs\yanki-startup.log` dosyasına zaman damgalı bir satır olarak eklenir; servis için
ilk bakılacak yer bu ikisidir. Elle çalıştırılan komutlar (`doctor`, `config validate`, `migrate` …)
bu ikisine yazmaz. Servis komut satırındaki hatalar (bilinmeyen seçenek, değeri eksik seçenek) da
aynı yoldan raporlanır.

`yanki doctor` şu yerleşik kontrolleri çalıştırır (modüller kendi `IDoctorCheck`'lerini ekler;
bugün Yanki.Data `sql` kontrolünü ekler): `config`, `certificate`, `identity`, `log-directory`,
`os`, `runtime`, `mesh`, `mesh-peers`, `clock` (son üçü §4 "`Yanki:Cluster`"). Her kontrol paralel çalışır ve 10 saniye ile sınırlıdır. `doctor` onu çalıştıran
hesapla çalışır: `identity` satırı yalnızca hangi hesapla denetlendiğini bildirir, servis hesabının
izinleri (log dizini, özel anahtar) ancak servisin kendisi başlarken sınanır; servis, log dizinine
yazamıyorsa başlangıçta bir uyarı loglar. `config` satırı `serve`'ün uyguladığı geliştirme token'ı
korumasını da uygular. Geçersiz host bölümleri ve geçersiz `Yanki:Database` seçenekleri `doctor`'ı
hiçbir satır yazılmadan çıkış kodu 3 ile bitirir.

---

## 3. `Yanki:Node`

| Anahtar | Tür | Varsayılan | Ortam değişkeni | Açıklama |
|---|---|---|---|---|
| `Yanki:Node:Id` | string? | *(üretilir)* | `YANKI_Node__Id` | Düğüm kimliği. Boşsa `{MakineAdı}-{4 rastgele base32}` üretilir, yani aynı makinedeki iki süreç çakışmaz. 1–64 karakter: harf, rakam, `.`, `_`, `-`. |
| `Yanki:Node:Roles` | string | `all` | `YANKI_Node__Roles` | Virgülle ayrılmış rol listesi. Geçerli değerler: `api`, `worker`, `search`, `push-relay`, `all`. Büyük/küçük harf duyarsız; `pushrelay` ve `push_relay` de kabul edilir. |

### Roller (M2)

Rol, düğümün hangi uçları açtığını ve hangi arka plan işlerini başlattığını belirler. Her modül
hizmetlerini her düğümde kaydeder (kullanılmayan bir singleton hiç oluşturulmaz); arka plan işleri
rolüne göre başlar (`AddHostedServiceForRole`), uçlar rolüne göre eşlenir. `all` M0 ve M1'in
çalıştırdığı her şeyi çalıştırır.

| Rol | Uçlar | Arka plan işleri |
|---|---|---|
| her düğüm | `/healthz`, `/readyz`, `/api/v1/ping` (istemci portunda) | drain, `MigrateOnStartup` (açıksa), başlangıç logları |
| `api` | `/ws`, `/api/v1/auth/**`, `/api/v1/admin/**`, sohbet API'si (`/api/v1/sync`, konuşmalar); web uygulaması (M3, `Yanki:Web`); `Yanki:Cluster:Enabled` ise mesh portu | realtime süpürme ve drain, oturum bitişi yoklaması, oturum etkinliği yazıcısı; M2 teslim ve mesh işleri |
| `worker` | — | dizin (AD) eşitlemesi ve `jobs` tüketimi, biten oturumların silinmesi, OIDC devir kodlarının temizliği; (M3) `message_changes`'in süpürülmesi |
| `search` (M3) | — (sorgu hizmeti mesh dinleyicisinde, `m3-search-query`) | indeksin SQL'den beslenmesi, ilk açılışta ve saklama süresinin gerisinde kalınca yeniden kurma, `search_nodes` satırı (`docs/operations.md` 4.5) |
| `push-relay` (M5) | aktarıcı portu (`Yanki:Push:Relay:Port`), yalnız aktarıcı çağrısı | yok. Tek rol ise SQL'siz düğüm: veri katmanı, `cluster_nodes` satırı, anahtar halkası ve öteki modüller hiç kurulmaz; başka rollerle birlikteyse port yalnız `AllowedClient*` bir iç düğüm adlandırınca açılır (`docs/operations.md` §21) |

**M5'in rolleri** (`m5-integration`). Arama, toplantı, medya, sinyal vekili, arama işleri ve push modülleri her düğümde kaydedilir
(`Modules.cs`); çalışan ve dinleyen her şey `api` rolündedir:

| Rol | M5'ten açılan | M5'ten çalışan | Bilerek olmayan |
|---|---|---|---|
| `api` | arama, toplantı, cihaz ve push uçları (`/api/v1/calls/**`, `/api/v1/conversations/{id}/calls`, `/api/v1/meetings`, `/api/v1/devices/{id}`, `/api/v1/push/**`), medya webhook'u (`/internal/livekit/webhook/{node}`), sinyal vekili (`/media/**`); hepsi istemci portunda | arama işleri (çalma bitişi ve yeniden duyuru, mutabakat zincirleri; küme başına tek zincir), medya düğümü yoklaması, webhook olaylarının işlenmesi, üyelik adımı (P19, P36), küme bağlantısı kurulunca ipuçlarının onarımı, push kuralı (push açıksa, küme başına tek sahip) | — |
| `worker` | — | — | M5'in hiçbir işi ve ucu; `Yanki:Media` ve `Yanki:Push`'u kullanmaz (`doctor` "Not an api node" der, `config validate` bölümleri tek satırla geçer). İki bölüm yine de her rolde doğrulanır: `Yanki:Push:Enabled` true ise bu düğüm de `AllowedHosts`'u ve (`DirectSend` kapalıyken) `Relay:Url` ile bir aktarıcı sabitlemesini ister, yoksa başlamaz (çıkış kodu 3) |
| `search` | — | — | `worker` gibi |
| `push-relay` | aktarıcı portu (yukarıda) | aktarma (istek başına) | tek rolken SQL, arama ve push'un iç tarafı; `Yanki:Media` |
| `all` | `api` ile `push-relay`'in toplamı | `api`'ninki | — |

İç düğümün aktarıcıya giden istemcisi push'u aktarıcıdan gönderen `api` düğümünde kurulur (`docs/operations.md` §21).

Bir kurulumda en az bir `api` ve en az bir `worker` düğümü olmalıdır (ya da `all`); `worker`
olmayan kurulumda AD eşitlemesi ve temizlik işleri hiç çalışmaz. Rol kararı açılışta bir kez verilir.

Servis komut satırı yalnızca `--data-dir` içerir (MSI ve `Install-Yanki.ps1` `--role` geçmez); roller
yapılandırma dosyasından (`Install-Yanki.ps1 -Roles` yazar) veya onu ezen `YANKI_Node__Roles` ortam
değişkeninden gelir.

Kimliği yalnızca dış bir sistem sabit ad bekliyorsa sabitleyin; sabitlenmiş kimlik aynı makinede
ikinci bir süreç çalıştırmayı imkânsız kılar.

---

## 4. `Yanki:Server`

| Anahtar | Tür | Varsayılan | Ortam değişkeni | Açıklama |
|---|---|---|---|---|
| `Yanki:Server:Urls` | string[] | `["https://+:8443"]` (Development'ta `["https://localhost:8443"]`) | `YANKI_Server__Urls__0` | Kestrel'in dinlediği adresler. `http://` yalnızca `AllowInsecureHttp` true iken kabul edilir. |
| `Yanki:Server:PublicUrl` | string? | – | `YANKI_Server__PublicUrl` | Yük dengeleyicinin dışarıya verdiği adres (mutlak http(s) URL, doğrulanır). Kökeni (şema + ana bilgisayar + bağlantı noktası) tarayıcı oturum çerezinin kabul edildiği **tek** kökendir: `/ws` el sıkışması ve durum değiştiren HTTP istekleri çerezi yalnız bu `Origin`'den kabul eder (`docs/protocol.md` "Uç nokta"). Ayarlı değilse hiçbir çerez kabul edilmez; Bearer token'lı istemciler etkilenmez. |
| `Yanki:Server:AllowInsecureHttp` | bool | `false` | `YANKI_Server__AllowInsecureHttp` | `http://` uçlarına ve Development dışında geliştirme sertifikasına izin verir. Üretimde **açmayın**. |
| `Yanki:Server:DrainSeconds` | int | `30` | `YANKI_Server__DrainSeconds` | Kapanış başladıktan sonra düğümün hizmet vermeye devam ettiği süre. 0–3600. Host'un kapanma zaman aşımı `DrainSeconds + 15` saniyedir. |
| `Yanki:Server:KnownProxies` | string[] | `[]` | `YANKI_Server__KnownProxies__0` | `X-Forwarded-*` başlıklarına güvenilen proxy IP adresleri. Liste boşken iletilen başlıklar tümüyle yok sayılır. |

### `Yanki:Server:Certificate`

| Anahtar | Tür | Varsayılan | Açıklama |
|---|---|---|---|
| `Source` | `DevCert` \| `Store` \| `Pfx` | `DevCert` | Sertifikanın nereden geleceği. |
| `StoreName` | string | `My` | Windows sertifika deposu adı (`My`, `WebHosting`, …). `Source=Store` için. |
| `StoreLocation` | `LocalMachine` \| `CurrentUser` | `LocalMachine` | Depo konumu. gMSA'nın özel anahtarı okuma izni olmalıdır. |
| `Thumbprint` | string? | – | SHA-1 parmak izi. `Subject`'e tercih edilir. Windows arayüzünden kopyalanan boşluklu biçim kabul edilir. |
| `Subject` | string? | – | `Thumbprint` yokken kullanılan konu (subject) parçası, örn. `yanki.corp.local`. |
| `PfxPath` | string? | – | `.pfx` dosya yolu. `Source=Pfx` için zorunlu; ortam değişkenleri genişletildikten sonra tam (mutlak) yol olmalıdır. |
| `PfxPasswordEnvVar` | string? | – | `.pfx` parolasını taşıyan **ortam değişkeninin adı**. Parolanın kendisi hiçbir zaman yapılandırmada durmaz ve loglanmaz. |

Kurallar:

- `Source=Store` iken `Thumbprint` veya `Subject` zorunludur; ikisi de yoksa başlangıç hata verir.
- Aday sertifikalar arasından önce **geçerlilik süresi içinde olan**, sonra en geç biten seçilir.
  Süresi dolmuş veya henüz geçerli olmayan sertifika reddedilmez: `serve` bir Warning loglar,
  `yanki doctor` Error bildirir.
- `yanki serve` başlarken özel anahtarla bir deneme imzası atar; anahtar servis hesabına açık
  değilse başlangıç hata verir (gMSA'ya "Manage Private Keys" izni verin). Bu `Store` ve `Pfx` için
  aynıdır. Seçilen sertifika (açıklama, parmak izi, bitiş tarihi) Information seviyesinde loglanır.
- `.pfx` Windows'ta `MachineKeySet` ile yüklenir; gMSA'nın yüklü kullanıcı profili olmadığı için gereklidir.
- `Source=DevCert` Development dışında **reddedilir** (istisna: `AllowInsecureHttp=true` olan laboratuvar düğümü).
- Aynı kural `Yanki:Realtime:AllowDevTokens=true` için de geçerlidir: geliştirme belirteçleri herkesin
  her kullanıcı olarak oturum açmasına izin verdiğinden Development dışında başlangıç reddedilir
  (laboratuvar düğümü: `--environment Development` veya `AllowInsecureHttp=true`).
- Sertifika, HTTPS ucu bağlanırken çözümlenir; bu sayede `yanki doctor` sertifikası bozuk bir düğümde de çalışır.

Kestrel HTTP/1.1 + HTTP/2 konuşur, `Server` başlığını göndermez, Development dışında HSTS uygular.

### `Yanki:Identity:KeyRing` (kimlik modülü)

| Anahtar | Tür | Varsayılan | Ortam değişkeni | Açıklama |
|---|---|---|---|---|
| `Yanki:Identity:KeyRing:ProtectionDescriptor` | string? | – | `YANKI_Identity__KeyRing__ProtectionDescriptor` | Kümenin SQL'deki Data Protection anahtar halkasını şifreleyen DPAPI-NG tanımlayıcısı; üretimde `SID=<düğümlerin servis hesabını içeren grubun SID'i>` (`LOCAL=machine`/`LOCAL=user` yalnız tek düğümlük laboratuvar ve test). Kimlik kaynağı sırları (trust'sız forest bağlanma parolası, OIDC istemci sırrı) bu halkayla korunur. |

M5'ten beri aynı halka iki küme sırrını da korur: medya düğümünün LiveKit API anahtarı ve web push anahtar çifti (SQL'de
`cluster_secrets`, `docs/data-model.md`). Bunlar ayar değildir; yapılandırma dosyasında düz metin sır yoktur. Başka makinedeki
bir `api` düğümü belirteci kimlik kaynağının sırrını okuduğu yoldan üretir: hizmet hesabı tanımlayıcının adlandırdığı grubun
üyesidir, halkanın anahtarını çözer, sonra blob'u. Bu yüzden medya ya da push kullanan her düğümün hesabı o gruptadır; değilse
sır okunamaz ve `keyring` satırı bunu söyler. Sırları yazan komutlar (`m5-livekit`, `m5-push-core`) halkanın korunduğu her düğümde
çalışır.

Tanımlayıcı yoksa: Development'ta halka SQL'de **şifresiz** tutulur ve açılışta uyarı loglanır; başka her ortamda sır
koruma yoktur, sır kullanan her işlem ayarı adlandıran bir yapılandırma hatası verir ve `yanki doctor` `keyring` satırında
Error gösterir. Düğüm her durumda açılır. Etki alanı önkoşulları ve şifresiz anahtar kuralı: `docs/identity.md` "Sırlar ve
anahtar halkası".

### `Yanki:Cluster` (mesh, M2)

Çok düğümlü kurulumda `api` düğümleri birbirine ayrı bir portta gRPC ile bağlanır (`docs/protocol.md`
"Mesh (M2)"). Tek düğümlü kurulum bu bölüme dokunmaz: `Enabled=false` iken mesh portu açılmaz,
kimse aranmaz. Paylaşılan bir dosyada `Enabled=true` olsa da yalnız `api` rolündeki düğümler mesh'e
katılır; ötekiler açılışta bunu bir Information satırıyla söyler.

| Anahtar | Tür | Varsayılan | Açıklama |
|---|---|---|---|
| `Enabled` | bool | `false` | Mesh'e katılır. |
| `ClusterId` | string | `yanki` | Kurulumun adı; farklı adlı iki düğüm bağlantıyı kapatır. Kimlik doğrulaması değildir. |
| `MeshPort` | int | `9443` | Mesh'in Kestrel ucu. İstemci portlarından biri olamaz. |
| `MeshListenAddress` | string | yok | Mesh portunun dinlediği tek adres: bu makinenin bir IP adresi (`10.0.0.5`, `::1`). Verilmezse port makinenin her adresinde dinler (ayrı makinelerdeki düğümler için gereken budur). Verilirse yalnız o adreste dinler ve düğüm `cluster_nodes.host_name`'e makine adı yerine bu adresi yazar: eşleri onu arar (yönetim panelinin düğüm listesi de onu gösterir). Bütün düğümleri tek makinede çalışan bir küme (test, ölçüm) `127.0.0.1` verir; mesh o zaman loopback dışında hiç dinlemez. Ana bilgisayar adı (`localhost` dahil), köşeli ayraç, `0.0.0.0`/`::`, yayın ya da çok noktaya yayın adresi ve bağlantı yerel (link-local, `fe80::…%3` gibi) adres açılışta reddedilir; bu makinenin ağ kartlarında olmayan bir adres de açılışta bu ayarın adıyla reddedilir. |
| `Certificate` | nesne | `DevCert` | Düğümün mesh'te sunduğu sertifika (`Source`, `StoreName`, `StoreLocation`, `Thumbprint`, `Subject`, `PfxPath`, `PfxPasswordEnvVar`; anlamları `Yanki:Server:Certificate` ile aynı). `Store` ya da `Pfx` olmalıdır. |
| `AllowedPeerThumbprints` | string[] | `[]` | Kabul edilen peer sertifikalarının SHA-1 parmak izleri. |
| `AllowedPeerSubjects` | string[] | `[]` | Kabul edilen peer sertifikalarının tam özneleri, örn. `CN=api-02.corp.example`. |
| `CatchUpMarginMs` | int | `10000` | Yakalama payı (aşağıdaki kural). |
| `MaxClockSkewMs` | int | `500` | Payı büyütmeden kabul edilen düğümler arası saat farkı. |
| `HeartbeatIntervalMs`, `LinkTimeoutMs`, `NodeHeartbeatIntervalMs`, `NodeAliveWindowMs`, `PeerQueueCapacity`, `UnreachableCatchUpIntervalMs`, `ConnectTimeoutMs`, `ReconnectDelayMaxMs` | int | 2000, 6000, 5000, 15000, 16384, 5000, 5000, 5000 | Mesh'in zamanlamaları; anlamları `docs/cluster.md`'de. |

**Karşılıklı TLS (K4).** Mesh portu yalnız HTTP/2 over TLS konuşur ve istemci sertifikası ister. İki
yön de doğrular: dinleyen düğüm arayanın sertifikasını, arayan düğüm dinleyeninkini aynı kurallarla
yargılar:

- Sertifika geçerlilik süresi içindedir ve genişletilmiş anahtar kullanımı amacı adlandırır (arayan için
  istemci kimlik doğrulaması `1.3.6.1.5.5.7.3.2`, dinleyen için sunucu kimlik doğrulaması
  `1.3.6.1.5.5.7.3.1`); EKU'su olmayan sertifika reddedilir. Düğümün kendi sertifikası iki amacı da
  taşımalıdır: ayrı bir şablon ya da düğüm hesaplarına otomatik dağıtılan "Computer" şablonu. Kurumun
  "Web Server" şablonu genişletilmez; HTTPS sertifikası bu yüzden çoğunlukla mesh'e uymaz.
- Parmak izi listesindeki sertifika sabitlenmiştir: güvenilen bir kök gerekmez (CA'sız laboratuvar),
  yalnız güvenilmeyen ya da eksik zincir ve bilinemeyen iptal durumu hoş görülür; iptal edilmiş, imzası
  bozuk ya da kullanım için geçersiz zincir yine reddedilir.
- Özne listesi bir addır: yalnız hatasız doğrulanan bir zincirle (güvenilen kök, iptal durumu bilinen ve
  temiz) birlikte sayılır. Ana bilgisayar adı denetlenmez; `cluster_nodes`'taki adres kimlik değildir.
- Listeler yalnız yerel yapılandırmadan gelir, SQL'den hiçbir zaman. Reddedilen sertifika bir Warning
  satırına neden ve parmak iziyle yazılır; sertifikanın kendisi loglanmaz.

Mesh portu mesh hizmetinden başka hiçbir şey sunmaz (`/healthz` dahil 404), mesh hizmeti de istemci
portunda yoktur (404). Karar bağlantının yerel portuna göre verilir, `Host` başlığına göre değil.
Sertifika açılışta bir kez yüklenir; yenilenen sertifika servis yeniden başlatılınca geçerli olur.

**Açılış doğrulaması.** Mesh düğümü şunlardan biri tutmazsa açılmaz (çıkış kodu 3; `yanki config
validate` de aynısını söyler): izin listelerinden en az biri dolu; sertifika yükleniyor, özel anahtarı
bu hesapla imza atabiliyor, şu an geçerli ve iki amaca uygun; `MeshPort` bir istemci portu değil; `MeshListenAddress` verildiyse tek bir IP adresi;
`CatchUpMarginMs` > `Yanki:Database:CommandTimeoutSeconds` + bağlantı dizesinin `Connect Timeout`'u
(havuz beklemesi) + `Connect Retry Count` × (`Connect Retry Interval` + `Connect Timeout`) + `MaxClockSkewMs`.
Son kural `docs/protocol.md` "Mesh (M2)"deki payın gereğidir: bir kimliğin üretilmesiyle olayının
yayınlanması arasındaki en uzun süre komut zaman aşımı, havuz beklemesi ve bağlantı yeniden denemelerinin
toplamıdır. Kimlik üreten bir yazma sunucuda aynı kimlikle hiçbir zaman yeniden denenmez (yazması başarısız
olan gönderim `UNAVAILABLE` alır; istemcinin yeniden denemesi yeni kimlikli yeni bir yazmadır), bu yüzden
pencereye başka bir şey eklenmez. Varsayılanlarla 5 sn + 4 sn + 0 + 0,5 sn < 10 sn: pay, host'un bu
değerlerdeki varsayılanlarına dayanır. `Connect Timeout=0` (sınırsız bekleme) mesh düğümünde reddedilir.

**`doctor`.** `mesh`: düğüm mesh'e katılıyor mu, sertifika iki yöne uygun mu, port boş mu (servis
çalışırken dolu olması beklenir), havuz ayarı. `mesh-peers`: `cluster_nodes`'ta canlı görünen her
öteki `api` düğümünün mesh portuna bu düğümün sertifikasıyla bağlanır ve karşılıklı TLS'i tamamlar.
`clock`: bu makinenin saatinin SQL Server saatinden farkı; mesh düğümünde `MaxClockSkewMs`'nin yarısını
aşmak Warning, tamamını aşmak Error'dır (her biri SQL'e yarı pay içinde olan iki düğüm birbirine tam pay
içindedir). Kurulumdan önce aynı denetimler `Test-YankiPrerequisites.ps1 -EnableMesh` ile yapılır.

### `Yanki:Database` bağlantı havuzu (host varsayılanları)

Bağlantı dizesinde yazılı olmayan dört anahtarı host doldurur; dizede yazılı olan her zaman kazanır:

| Anahtar | Host varsayılanı | Neden |
|---|---|---|
| `Max Pool Size` | `400` (SqlClient'ınki 100) | Yeniden bağlanma dalgasında düğümün eşzamanlı SQL kullanıcılarının üst sınırı: yakalama kabulü (`CatchUpMaxConcurrentReads`: resume okumaları, `/sync`, `/changes`; aşağıda) + gönderim, geçmiş ve öbür HTTP, arka plan payı. Hello'nun oturum araması bu havuzdan bağlantı almaz (aşağıda, oturum denetimi havuzu). Ölçülen dalgada (`docs/m2-measurements.md` "Bulgu 2") dalgayı alan düğümün ana havuzu en çok 154 SQL oturumuna çıktı (düzeltmeden önce 386). Boşta bir bağlantı sunucuda bir oturum tutar, iş parçacığı tutmaz. |
| `Pool Blocking Period` | `NeverBlock` (SqlClient'ınki `Auto`: Azure SQL dışındaki her sunucuda engelleme açık) | Engelleme açıkken başarısız olan tek bir fiziksel bağlantı açılışı havuzun hatası olur: o an yeni bağlantı bekleyen her istek aynı hatayı birlikte alır ve sonraki 5 sn (art arda hatalarda 60 sn'ye kadar ikiye katlanır) yeni bağlantı gereken her istek SQL'e gitmeden aynı hatayla döner. Büyüyen bir havuzda (rampa, dalga) tek bir başarısız giriş böyle onlarca `/sync` 503'üne dönüşüyordu (`docs/m2-measurements.md` "Bulgu 4"). `NeverBlock`'ta başarısız açılış yalnız kendi isteğini düşürür. Bedeli (lider kararı, ölçülmedi): SQL gerçekten erişilemezken her istek kendi açılışını dener ve hatayı `Connect Timeout` içinde alır (engellemede hemen alırdı): mesh düğümünde 4 sn, tek düğümde SqlClient'ın 15 sn'si. SqlClient bir havuzun yeni bağlantılarını birer birer açar; yeni bağlantı gereken istekler bu açılışların arkasında sıraya girer ve her biri en çok `Connect Timeout` kadar bekleyip 503 alır, oturum denetimi havuzunun `Hello` aramaları da öyle. İstemciler zaten geri çekilerek yeniden dener. |
| `Connect Timeout` | yalnız mesh düğümünde `4` sn (SqlClient'ınki 15) | SqlClient'ta havuzdan bağlantı bekleme süresini de sınırlar; yakalama payı buna dayanır (yukarıdaki kural). Tek düğüm yakalama yapmaz, 15 sn kalır. |
| `Connect Retry Count` | yalnız mesh düğümünde `0` (SqlClient'ınki 1, `Connect Retry Interval` 10 sn ile) | Boşta kopmuş bir bağlantının yeniden kurulması bir yazmaya `Connect Retry Interval` + `Connect Timeout` ekler; mesh düğümünde varsayılan olarak kapalıdır. Dizede yazılıysa korunur ve açılış doğrulaması onu yakalama penceresine katar. Tek düğüm SqlClient'ınkini kullanır. |

**Oturum denetimi havuzu.** Oturum aramaları (önbellek kaçağında, toplu ifadeler) ve oturum sonu yoklaması aynı bağlantı dizesini
yalnız `Application Name`'i değiştirerek kullanır (dizede yoksa `Yanki session check`, varsa sonuna ` (session check)` eklenir); SqlClient
havuzları dizeyle ayırdığı için bu ayrı bir havuzdur ve düğüm başına en çok üç bağlantı tutar (iki arama ifadesi, bir yoklama). SQL
tarafında bu oturumlar `program_name` ile görünür. Ayarı yoktur (`docs/identity-sessions.md` "Doğrulama").
**Ön koşul:** SQL tarafında `APP_NAME()`'e bakan bir kural (oturum açma tetikleyicisi, Resource Governor sınıflandırıcısı, denetim
süzgeci) bu adı da tanımalıdır. Yalnız ana adı kabul eden bir oturum açma tetikleyicisi bu girişleri reddeder; o zaman önbelleği
kaçıran her `Hello` ve HTTP isteği geçici hata alır ve oturum sonu yoklaması da başarısız olduğundan önbelleğe de güvenilmez, yani
düğüm oturum doğrulayamaz. Sınıflandırıcı bu oturumları başka bir iş yükü grubuna koyarsa aramalar o grubun sınırlarıyla koşar.
`yanki doctor`'ın `sql` denetimi bu adla da bir giriş açar ve reddedilirse Error verir (`docs/operations.md` §9).

### `Yanki:Web` (web uygulaması, M3)

`api` rolündeki düğüm derlenmiş web uygulamasını (`clients/apps/web`) kendi kökeninden sunar; çerez ve `Origin`
kuralları uygulamanın `/api` ve `/ws` ile aynı kökende olmasını ister. Kurallar, güvenlik başlıkları ve nedenleri:
`docs/operations.md` §4.4.

| Anahtar | Tür | Varsayılan | Ortam değişkeni | Açıklama |
|---|---|---|---|---|
| `Yanki:Web:RootPath` | string | `web` | `YANKI_Web__RootPath` | Derleme çıktısının klasörü. Göreli yol içerik köküne (yanki.exe'nin dizini) göredir; yayın ve MSI uygulamayı buraya koyar. Geliştirmede derlenmiş uygulamayı düğümden denemek için `clients/apps/web/dist`'in tam yolu verilebilir (günlük geliştirme döngüsü Vite'tır, T13). |

Klasörde `index.html` yoksa düğüm yalnız API'yi sunar: açılışta klasörü adlandıran tek bir Warning loglar, `/` 404
döner, API ve `/ws` etkilenmez. `api` rolü olmayan düğüm uygulamayı hiç sunmaz. Ayar açılışta bir kez okunur.
Klasör web derlemesinin çıktısıdır, önceden sıkıştırılmış `.br`/`.gz` kopyaları dahil; kaynak haritası (`*.map`) içinde
olsa da sunulmaz (`docs/operations.md` §4.4).

### `Yanki:Realtime` istek kuyruğu ve kullanıcı başına bütçeler (M2)

Gerçek zamanlı uçtaki kovalar (kod: `Yanki.Realtime/Configuration/RealtimeOptions.cs`) kullanıcı başınadır, düğüm başına tutulur ve
kullanıcının o düğümdeki bağlantıları arasında paylaşılır; boş bir kova isteği `RATE_LIMITED` ile yanıtlar (oynatmalı Hello
hariç, aşağıda). Hızlar gerçek sayıdır, kova büyüklükleri tamsayıdır. Aralık dışı değer açılışı durdurur (çıkış kodu 3).
Nasıl uygulandıkları `docs/realtime.md` "İstek kuyruğu" ve "Kovalar"dadır; M3'ün reaksiyon kovası aşağıdaki tablodadır.

| Anahtar | Tür | Varsayılan | Aralık | Açıklama |
|---|---|---|---|---|
| `Yanki:Realtime:RequestQueueCapacity` | int | `8` | 1–1.024 | Yanıt bekleyen isteklerin (Ping, Bye ve Typing dışındaki her şey) bağlantı başına sıralı kuyruğu; dolu kuyruğa gelen istek okuma döngüsünden `RATE_LIMITED` alır (T7) |
| `Yanki:Realtime:UserSendPerSecond`, `UserSendBurst` | double, int | `10`, `30` | 0,01–10.000; 1–100.000 | Gönderim kovası: `SendMessage` ve `DeleteMessage` (M3'te `EditMessage` de); fixture düğmeleri `userSendPerSecond`, `userSendBurst` |
| `Yanki:Realtime:UserMarkReadPerSecond`, `UserMarkReadBurst` | double, int | `5`, `20` | 0,01–10.000; 1–100.000 | `MarkRead` kovası |
| `Yanki:Realtime:UserFocusPerSecond`, `UserFocusBurst` | double, int | `2`, `10` | 0,01–10.000; 1–100.000 | `Focus` kovası |
| `Yanki:Realtime:UserPresenceSubscribePerSecond`, `UserPresenceSubscribeBurst` | double, int | `1`, `5` | 0,01–10.000; 1–100.000 | `PresenceSubscribe` kovası |
| `Yanki:Realtime:ReplayHellosPerMinute`, `ReplayHelloBurst` | int, int | `10`, `10` | 1–10.000; 1–10.000 | Oynatma planı üreten Hello'ların kovası (dakikada); boşsa Hello reddedilmez, konuşmalar oynatılmadan `ResyncRequired` alır (`docs/protocol.md` "Kullanıcı başına oynatma bütçesi") |

### `Yanki:Realtime` yakalama kabulü (M3, `m3-wave`)

Yeniden bağlanan istemcilerin yetişme okumaları (resume'un SQL okumaları, `GET /api/v1/sync`,
`GET /api/v1/conversations/{id}/changes`) düğüm başına tek bir kabulden geçer; yazma yolu (gönderim, düzenleme, tepki, silme,
okundu imleci) ve geçmiş sayfaları geçmez. Nasıl çalıştığı: `docs/realtime.md` "Yakalama kabulü". M2'nin
`ReplayMaxConcurrentReads` anahtarı bu kabulün içine alındı ve kaldırıldı: yazılmışsa okunmaz ve düğüm başlarken bir uyarı
yazar (`api` rolünde, olay 3405, yeni anahtarın adı ve değeriyle); ayarlanmış bir değer `CatchUpMaxConcurrentReads`'e elle taşınır.

| Anahtar | Tür | Varsayılan | Aralık | Açıklama |
|---|---|---|---|---|
| `Yanki:Realtime:CatchUpMaxConcurrentReads` | int | `16` | 1–1.024 | Düğümde aynı anda çalışan yetişme okumaları; fazlası bağlantı ve iş parçacığı tutmadan bekler (başlamış oynatmaların sonraki okumaları önce, sonra geliş sırası) |
| `Yanki:Realtime:CatchUpMaxQueuedReads` | int | `10000` | 1–1.000.000 | Kabulü bekleyebilen HTTP yetişme okumaları (`/sync`, `/changes`); bir fazlası `429` + `Retry-After: 1` alır. Hız değil bellek korumasıdır; resume okumaları sayılmaz (bir bağlantı en çok bir okumayla bekler). Ayrıca bir kullanıcının düğümde aynı anda bekleyen ya da çalışan en çok 16 HTTP yetişme okuması olur (sabit, ayar değildir); fazlası aynı `429`'u alır |

**Boyutlandırma.** Her düğümün kendi sınırı vardır ve hepsi aynı SQL Server'ı paylaşır. Değer kuruluma göre hesaplanır;
varsayılan 16 yalnız bir başlangıçtır. Önce SQL Server'ın zamanlayıcı sayısı okunur
(`SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'`). Kural **bir `api` düğümü eksikken** doğru
olacak biçimde kurulur: düğüm başına `CatchUpMaxConcurrentReads ≈ 2 × SQL zamanlayıcıları / (api düğümü sayısı − 1)`, tek
`api` düğümünde `2 × SQL zamanlayıcıları` (en az 1). Böylece bir düğüm düştüğünde bütün istemcileri alan kalanların
sınırlarının toplamı SQL Server'ın mantıksal işlemcilerinin iki katıdır; dalga en büyükken SQL'in kaldırabileceği kadar
yetiştirilir. İki kat, çünkü bir yetişme ifadesinin süresinin yaklaşık yarısı işlemci değil, düğümün satırları okumasını
beklemedir (`ASYNC_NETWORK_IO`): resume okuması ~1 ms, `/sync` ~2 ms işlemcidir (`docs/data-model.md` "Erişim yolları"),
gönderim partisi ~0,1 ms. Örnekler: 8 zamanlayıcılı bir SQL Server (4 çekirdek, Express LocalDB'nin üst sınırı) tek `api`
düğümüyle 16 (varsayılan), iki düğümle düğüm başına 16, üç düğümle 8; 32 zamanlayıcılı bir sunucu tek düğümle 64, iki düğümle
düğüm başına 64, dört düğümle 21. Sınırı bundan aşağı çekmenin bedeli yeniden bağlanan
istemcinin süresidir: resume okuması beklerken konuşmalarının canlı olayları kapıda birikir, tampon (`ReplayLiveBufferCapacity`)
taşarsa o konuşma `ResyncRequired` alır ve HTTP'den yeniden okunur (ölçümde 8'de 178 konuşma, 4'te 451). Ölçüm ve gerekçe:
`docs/operations.md` §10.

**Bir düğüm düştüğünde.** Kural bu durum için kurulmuştur (`docs/m3-plan.md` P20 (gt)): bir çiftin bir düğümü düşüp bütün
istemcileri öbürüne geldiğinde kalan düğüm SQL Server'ın kaldırabileceği tam sınırla yetiştirir. Bölmeyi `api` düğümü
sayısıyla yapmak bu anda kalanı yarı sınırla bırakırdı: dalga en büyükken en yavaş boşalır ve en çok `ResyncRequired` üretirdi
(tek düğümde 8'le, 5.000 istemcilik üçte birlik dalgada bile `ReplayComplete` p99 3,8 sn ve 178 `ResyncRequired` ölçüldü).
**Bedeli açıkça:** bütün düğümlere aynı anda vuran bir dalgada (ağ kesintisi, SQL'in yeniden başlaması) SQL'e giden yetişme
okumaları sınırın N/(N−1) katıdır (N `api` düğümü; çiftte iki katı, üç düğümde 1,5 katı), dalganın saniyeleri boyunca. O
saniyelerde SQL işlemcisi dolar ve gönderimler yavaşlar; yetişme okumalarının ifadeleri kısadır ve dalga bitince bedel biter.
Sınırı canlı düğüm sayısına göre çalışırken bölmek (mesh üyeliği bunu bilir) M7'nin izleme listesindedir; bugün değer
sabittir ve düğüm sayısı değişince elle yeniden hesaplanır.

### M3 seçenekleri (`m3-contracts-seams`)

M3'ün dalga 1 paketlerinin okuduğu bütün anahtarlar burada bir kez yazılıdır (kod: `Yanki.Core/Configuration/M3Options.cs`,
`ChatOptions`, `RealtimeOptions`). Ad, varsayılan ve aralık yalnız liderle değişir; başka bir anahtara ihtiyaç duyan paket
lidere yazar. Hız seçenekleri gerçek sayıdır (M2'nin gönderim hızı gibi, P15 (c)); kova büyüklükleri tamsayıdır. Bir hız
`Welcome.limits`'te duyuruluyorsa duyurulan değer yukarı yuvarlanmış tamsayıdır, en az 1 (`RateAnnouncement.ToWelcome`).
Bütün kovalar düğüm başınadır. Aralık dışı değer açılışı durdurur (çıkış kodu 3, `yanki config validate` aynısını söyler).

| Anahtar | Tür | Varsayılan | Aralık | Okuyan | Açıklama |
|---|---|---|---|---|---|
| `Yanki:Chat:MaxMentionsPerMessage` | int | `20` | 1–20 | m3-chat, m3-hub | `mentions.userIds` üst sınırı; `Welcome.limits.maxMentionsPerMessage` |
| `Yanki:Chat:MaxReactionsPerMessage` | int | `20` | 1–20 | m3-chat, m3-message-data | Bir mesajın özetindeki ayrı emoji; `maxReactionsPerMessage` |
| `Yanki:Chat:EditWindowSeconds` | int | `0` | 0–31.536.000 | m3-chat | Düzenleme süresi (K5); 0 = sınırsız; `editWindowSeconds` |
| `Yanki:Chat:EveryoneMaxMembers` | int | `100` | 2–1.000.000 | m3-chat | Bu üye sayısına kadar herkes herkese seslenebilir (K6); `everyoneMaxMembers` |
| `Yanki:Chat:ReactionDetailRequestsPerMinute`, `ReactionDetailBurst` | double, int | `60`, `20` | 0,1–100.000; 1–100.000 | m3-chat | Reaksiyon ayrıntısı kovası |
| `Yanki:Chat:LossAuditRequestsPerDay` | int | `2000` | 1–1.000.000 | m3-chat | Kayıp denetimi özeti kovası (kullanıcı başına, günde; düğüm başına bellekte, yaklaşık: birden çok düğümde etkin sınır düğüm sayısıyla çarpılır, yeniden başlatma doldurur; `loss_audits.requests` rapor içindir, P19 (d)) |
| `Yanki:Chat:ConversationCreatesPerMinute` | double (M2'de int) | `10` | 0,001–10.000 | m2/m3-chat, m3-teams | M2'nin oluşturma kovası; M3'te takım ve kanal oluşturma da buradan düşer |
| `Yanki:Chat:ConversationCreateBurst` | int? | yok (= hız, M2 kuralı) | 1–10.000 | m2/m3-chat, m3-teams | Oluşturma kovasının anlık değeri; yazılmazsa hızın yukarı yuvarlanmışıdır (M2'deki gibi) |
| `Yanki:Realtime:UserReactionPerSecond`, `UserReactionBurst` | double, int | `5`, `20` | 0,001–10.000; 1–100.000 | m3-hub | Kullanıcı başına reaksiyon bütçesi (gönderim bütçesinden ayrı); `reactionsPerSecond`, `reactionBurst` |
| `Yanki:Realtime:TeamUpdatedWindowMs` | int | `2000` | 0–60.000 | m3-hub | `TeamUpdated`'in takım başına birleştirme penceresi (P5); 0 kapatır (akış koşucuları) |
| `Yanki:Teams:CreateRestrictedToAdmins` | bool | `false` | – | m3-teams | Takımı yalnız kurum yöneticisi oluşturur (K4 (a)) |
| `Yanki:Teams:MaxChannelsPerTeam` | int | `1000` | 1–100.000 | m3-teams | Takım başına kanal (arşivliler ve Genel dahil) |
| `Yanki:Teams:ManagementWritesPerMinute`, `ManagementBurst` | double, int | `30`, `10` | 0,001–100.000; 1–100.000 | m3-teams | Yönetim kovası (P6): takım ve kanal yönetim yazmaları ve kişisel ayarlar |
| `Yanki:Users:RequestsPerSecond`, `Burst` | double, int | `5`, `20` | 0,1–100.000; 1–100.000 | m3-users | Dizin kovası (`users/resolve` ve `users/search` ortak) |
| `Yanki:Search:RequestsPerSecond`, `Burst` | double, int | `2`, `10` | 0,1–100.000; 1–100.000 | m3-search-query | Arama kovası (`api` düğümünde) |
| `Yanki:Search:QueryTimeoutMs` | int | `2000` | 100–60.000 | m3-search-query | Bir aramaya verilen süre, yedeğe geçiş dahil; dolarsa 503 |
| `Yanki:Search:IndexDirectory` | string | `%ProgramData%\Yanki\search` | tam yol | m3-search-node | Arama düğümünün indeks dizini; ortam değişkenleri genişletilir, göreli yol reddedilir (düğüm hazır olmaz, `doctor` hata verir). Yoksa düğüm onu korumalı ACL ile kurar; içinde kuşaklar (`gen-*`) ve `current` göstergesi durur, yeniden kurma yanına yazar ve göstergeyi atomik olarak değiştirir (`docs/operations.md` 4.5). Veri klasörünün altında değildir: hızlı diske koymak için açıkça yazın |
| `Yanki:Search:FeedPollIntervalMs` | int | `250` | 10–60.000 | m3-search-node | Besleme yetiştiğinde iki tur arası bekleme (dolu sayfada beklemeden devam eder) |
| `Yanki:Search:FeedBatchSize` | int | `1000` | 1–100.000 | m3-search-node | Bir besleme ve yeniden kurma okumasının en çok satırı. Değişiklik süpürmesi bundan bağımsız olarak 1.000 satırlık partiler kullanır (kilit yükseltme eşiğinin altında) |
| `Yanki:Search:FeedMarginMs` | int | `10000` | 100–600.000 | m3-search-node | Besleme penceresinin SQL saatindeki payı. Kalıcı imleç yeni mesajlarda yalnız bu paydan eski kimliklere kadar ilerler (daha yenileri hızlı okumayla hemen indekslenir, gecikme bu paya bağlı değildir); değişiklik imleci bir kimlik boşluğunu ancak boşluk bu paydan eskiyse geçer (geri alınmış sayılır); boşluğun ötesindeki düzenleme ve silmeler beklemeden uygulanır, yalnız kalıcı imleç bekler. Pay, mesaj kimliğinin üretilmesiyle satırın commit'i arasındaki en uzun süreden ve düğüm saatleri ile SQL saati arasındaki kaymadan büyük olmalıdır |
| `Yanki:Search:FeedRecheckMarginMs` | int | `1000` | 0–600.000 | m3-search-followups2 | Beslemenin yeniden bakma okumasının SQL saatindeki payı (P20 (et)). Kimliği daha büyük bir mesaj hızlı okumayla okunduktan sonra commit olan satır (yoğun yükte olağan; iki `api` düğümünün saat farkı da yol açar), kimliği bu paydan eski olunca uygulanır, `FeedMarginMs` dolunca değil; bundan da geç commit olan satır kesinleşen okumaya kalır. Bedeli her yoklama turunda bir anahtar okuması (kimlik indeksinde aralık, gövdesiz). `Yanki:Cluster:MaxClockSkewMs` artı commit süresinden büyük olmalıdır (saati SQL Server'ınkinin gerisinde olan `api` düğümünün kimlikleri o kadar eski görünür; varsayılanlarla 500 + 500 ms); değilse ya da `FeedMarginMs`'ten küçük değilse düğüm açılışta uyarır (3624) ve `doctor` (`search-feed`) uyarı verir. 0 (ya da `FeedMarginMs`'ten küçük olmayan değer) kapatır |
| `Yanki:Search:ChangeRetentionHours` | int | `168` | 1–87.600 | m3-search-node | `message_changes` saklama süresi (T9: en uzun yeniden kurma + izin verilen kesinti; `doctor` en uzun yeniden kurmadan kısa olanı hata, bir günden az pay bırakanı uyarı sayar). `worker` düğümleri beş dakikada bir süpürür, sayılan bir arama düğümünün okumadığı satırı asla silmez; indeksi bu süreye on dakikadan az kalacak kadar eskiyen düğüm hazır olmaz ve yeniden kurar |
| `Yanki:Search:DeletedTextMaxAgeHours` | int | `168` | 1–87.600 | m3-search-join | Silinen ya da düzenlenen mesajın eski metninin, değişiklik indekse ulaştıktan sonra indeks dosyalarında en çok kalabileceği süre (P20 (w)). Düğüm, bekleyen en eski silmenin yaşı bu süreden "son geçişin iki katı (en az 1 sa, en çok sürenin yarısı)" kadar az olunca silme içeren kesimleri yeniden yazar; zamanlama indeksle birlikte saklanır, yeniden başlatmada sürer. Maliyet ve sınır `docs/operations.md` 4.5 "Silinen metin" |
| `Yanki:Search:RefreshIntervalMs` | int | `500` | 10–60.000 | m3-search-followups | Beslemenin uyguladığını aranabilir kılan okuyucu yenilemesinin en kısa aralığı (P20 (ef)). Parti uygulamak okuyucuyu yeniden açmaz; yenileme, son yenilemeden beri bir şey uygulandıysa ve bu süre geçtiyse olur, ayrıca beslemenin her commit'inde (en çok saniyede bir), bu yüzden sürekli beslemede 1.000'in üstü pek bir şey değiştirmez. Commit'ten aranabilir olmaya gecikmenin parçasıdır (hedef 2 sn): yoklama aralığı + okuma + bu aralık + bir yeniden açılış (`docs/operations.md` 4.5) |
| `Yanki:Search:WarmUpLimitSeconds` | int | `120` | 0–3.600 | m3-search-followups | Arama düğümünün hazır olmadan önce (açılışta, kendi yeniden kurmasından sonra ve başka süreçte yeniden kurulmuş kuşağa geçmeden önce) indeksin doc values'ını ve terim sözlüklerini belleğe okumaya ayırdığı en uzun süre (P20 (ee)); 0 okumayı atlar. Kesimlerin zaman özetleri bundan bağımsız olarak hazır olmadan önce hep hesaplanır. Süre dolunca düğüm yine hazır olur ve ne kadarını okuduğunu loglar (3622) |
| `Yanki:Search:ForceFilterForm` | string | boş | boş, `term`, `conversation` | m3-search-followups | Tanı seçeneği (P20 (eb)): arama düğümündeki her sorgu, seçim kuralı ne derse desin bu yetki süzgeci biçimiyle yürür (`term`: terimden yürüyen, `conversation`: konuşmalardan yürüyen). Seçim kuralının sabitlerini gerçek indekste yeniden uydurmak içindir (`m3-measure`), olağan işletimde boş kalır; ayarlıysa düğüm açılışta uyarı loglar. Her yürüyüşün biçimi, iki tahmini ve işi (segment, arama, posting, ilerletme, aday, süre) `Debug` düzeyinde loglanır (olay 3503; sorgu metni ve kimlik yok) |
| `Yanki:Search:RebuildRowsPerSecond` | int | `0` | 0–10.000.000 | m3-search-followups | Yeniden kurma taramasının saniyede en çok okuduğu mesaj satırı; 0 sınırsız (P20 (eh)). Hizmetin kendi yeniden kurmasında ve `yanki search rebuild`'de geçerlidir. Sınır yeniden kurmayı uzatır; `ChangeRetentionHours` onu yine karşılamalıdır |
| `Yanki:Operations:LossAuditEnabled` | bool | `false` | – | m3-ops (ve `/sync`, `Welcome`) | Kayıp denetimi (T12, P17 (c)); kapalıyken hiçbir yola iş eklemez, pilotta açılır. Her `Welcome`'da `limits.lossAuditEnabled` olarak duyurulur; istemci denetimi yalnız duyurulmuşsa koşar (`docs/protocol.md` "Kayıp denetimi özeti (T12)") |
| `Yanki:Operations:MetricsRetentionDays` | int | `30` | 1–3.650 | m3-ops | `metrics_1m` saklama (K11 (c)) |
| `Yanki:Operations:ClientErrorRetentionDays` | int | `30` | 1–3.650 | m3-ops | `client_errors` saklama (K11 (c)) |
| `Yanki:Operations:LossAuditRetentionDays` | int | `30` | 1–3.650 | m3-ops | `loss_audits` saklama |
| `Yanki:Operations:CompletedJobRetentionDays` | int | `7` | 1–3.650 | m3-ops | Başarıyla tamamlanan işler (T11) |
| `Yanki:Operations:FailedJobRetentionDays` | int | `30` | 1–3.650 | m3-admin-followups | Ölü kuyruğa düşen ve iptal edilen işler, operatör için (P20) |
| `Yanki:Operations:RetentionSweepIntervalMinutes` | int | `60` | 1–1.440 | m3-ops | Saklama süpürücüsünün aralığı |
| `Yanki:Operations:MetricsFlushIntervalSeconds` | int | `60` | 10–600 | m3-ops | Dakikalık metriklerin yazılma aralığı (satırlar yine dakikalıktır) |
| `Yanki:Operations:ClientErrorsPerMinute`, `ClientErrorBurst` | double, int | `10`, `20` | 0,1–100.000; 1–100.000 | m3-ops | İstemci hata raporu kovası |
| `Yanki:Operations:MaxClientErrorBytes` | int | `16384` | 1.024–1.048.576 | m3-ops | Bir raporun en büyük gövdesi (aşarsa 413) |
| `Yanki:Operations:FaultDrillAfterSeconds` | int | `0` | 0–3.600 | m3-fault-drill | **Yalnız yeniden başlatma provası içindir; normal işletimde asla ayarlanmaz.** 0'dan büyükse düğüm açıldıktan bu kadar saniye sonra bilerek düşer: bir arka plan hizmeti hata verir, host kendini durdurur ve süreç gerçek bir arızadaki gibi **4** koduyla biter (`docs/operations.md` §12.5). 0 (varsayılan) hiçbir şey kaydetmez. Ayarlıysa düğüm açılışta olay 3852'yi (Warning, Olay Günlüğüne de gider) yazar, `yanki doctor`'ın `config` satırı Error olur ve `yanki config validate` sonuna bir `WARNING` satırı ekler. Prova betikleri onu yalnız servisin ortamına (`YANKI_Operations__FaultDrillAfterSeconds`) ve yalnız o adım için koyar |

**Özellik düzeyi bir seçenek değildir** (P1). Düğümün duyurduğu düzey koddaki tek bir sabittir
(`Yanki.Core.Hosting.NodeFeatureLevel.Current`): M3'te 3'tü, M4'ün `m4-level4` paketinden sonra 4'tü, M5'in `m5-level5`
paketinden beri 5'tir (`docs/protocol.md` "Düzey 5 (T16)"). Testler test host'unda kendi değerini kaydeder. Düzey yalnız duyuruyu
kapılar (P19 (b)): düğüm uyguladığı her isteği kabul eder, üründe hiçbir istek düzey yüzünden reddedilmez. Düzeyi 5 olan düğümün
aramaları duyurması ayrıca medya düğümünün yapılandırılmasına, web push anahtarını duyurması push'un işler durumda olmasına
bağlıdır (`Yanki:Media`, `Yanki:Push`). Mesh'te düğüm kendi düzeyinin altındaki eşi reddeder; bu yüzden M3'ten M4'e ve M4'ten
M5'e yükseltme tek bir bakım penceresidir (`docs/operations.md` §6).


### `Yanki:Files` (M4, `m4-files-store`)

Yalnız gerçekten düğüme ait olanlar: dosya payı, tarama anahtarı, tarama işinin kendi süreleri (T13) ve pay denetimi (kod:
`Yanki.Core/Configuration/FilesOptions.cs`, doğrulama `ValidateFilesOptions`). Kayıt `AddYankiFiles`'tadır (`Yanki.Files`);
geçersiz değer açılışı durdurur (çıkış kodu 3) ve `yanki config validate` aynısını söyler. **Dosya politikası (dosya sınırı,
yasaklı uzantılar, taranmadan indirme; K5, K7) bir ayar değildir**: SQL'de tek satırdır (`file_policy`), bütün düğümler aynı
satırı görür, yönetici admin panelinde yazar; satır yoksa sözleşmenin varsayılanları geçerlidir (100 MiB, varsayılan liste,
taranmamış dosya indirilemez; `docs/protocol.md` "Dosya yönetimi (M4)", `docs/data-model.md` "Dosyalar (M4)"). Taramanın açık
ya da kapalı olması ise düğüm yapılandırmasıdır ve her düğümde aynı olmalıdır.

| Anahtar | Tür | Varsayılan | Aralık | Açıklama |
|---|---|---|---|---|
| `Yanki:Files:ShareUnc` | string | boş | tam yol | Dosya payı (ör. `\\corp.example\dfs\yanki\files`); tek düğümde ve testlerde yerel klasör de olur. Ortam değişkenleri genişletilir, göreli yol reddedilir. Boş: dosyalar bu düğümde kapalıdır (yükleme ve indirme 503, hazır olma sağlıklı). Kök klasörü Yankı oluşturmaz; hizmet hesabının onda değiştirme hakkı olmalıdır (`docs/operations.md` §13) |
| `Yanki:Files:ScanWithAmsi` | bool | `true` | – | `worker` düğümlerinde her tamamlanan dosyayı AMSI ile tara (T13). Açıkken kayıtlı sağlayıcıya her dosya verilir, düğümün geçerli kanıtı olsun olmasın; algılama dosyayı her zaman zararlı bitirir, "algılanmadı" yalnız geçerli kanıtla "temiz"dir. Kapalıyken dosyalar "taranmadı" biter; politika izin vermedikçe indirilemez (K5). Dosya sınırı tarama kapalıyken de en çok 128 MiB'dır |
| `Yanki:Files:ScanDeadlineMinutes` | int | `60` | 1–1.440 | Tamamlandıktan bu kadar sonra hâlâ denetlenmemiş dosya kalıcı "taranamadı" (süre aşımı) olur (T13) |
| `Yanki:Files:ScanJobStaleSeconds` | int | `300` | 90–86.400 | Tarama işinin kendi bayatlık süresi: talebi bundan eski iş geri alınır (T13). Çalışan işçi işlerinin taleplerini 30 sn'de bir yeniler; alt sınır üç yenilemeye yer bırakır |
| `Yanki:Files:ScannerProofMaxAgeDays` | int | `30` | 1–365 | Tarayıcı kanıtının en uzun ömrü: bundan eski kanıt geçerli değildir; kanıt yenilenene kadar o düğümde sağlayıcının bir şey algılamadığı dosyalar "taranmadı" biter. Kendiliğinden yenileme açıkken `worker` düğümü kanıtı bitişten bir gün önce (ömrün onda birinden fazla değil) kendisi yeniler; kapalıyken `doctor` ve olay 4313 bitişten yedi gün önce uyarır (T13; `docs/operations.md` §14.3) |
| `Yanki:Files:ScannerProofAutomatic` | bool | boş: açık; `Development` ortamında kapalı | – | `worker` düğümü tarayıcı kanıtını kendisi yapar: saklı kanıt sağlayıcının bugünkü kimliğine ve sürümüne uymuyorsa (yok, başka sağlayıcı ya da sürüm, son deneme algılamadı) ve kanıt ömrünün sonuna yaklaşınca; hizmet yalnız açıldı diye kanıt yapmaz. Başarısız deneme 1 dakikadan başlayıp ikiye katlanan, en çok 1 saatlik aralarla yeniden denenir, olay 4319 bunu bir kez söyler. `false`: kanıtı yalnız `yanki doctor --prove-scanner` yapar (kurumun güvenlik ekibi her algılama olayının bir operatörden gelmesini istiyorsa). Taramayı açıp kapamaz (o `ScanWithAmsi`'dir). Ayarlanmamışken `Development` ortamında kapalıdır: bir geliştirici makinesi sınama metnini kendiliğinden üretmez (K8). Kanıtın Defender'da bıraktıkları `docs/operations.md` §14.2 |
| `Yanki:Files:ShareProbeIntervalSeconds` | int | `15` | 5–3.600 | `api` ve `worker` düğümlerinin payı denetleme aralığı (yaz, boşalt, adlandır, oku, sil) |
| `Yanki:Files:ShareProbeTimeoutSeconds` | int | `5` | 1–120 | Bundan uzun süren denetim payı "erişilemez" yapar. Paya giden her dosya çağrısının da sınırıdır: daha uzun süren çağrı isteğe o an 503 verdirir ve payı erişilemez yapar; boş işçi bekleyen istek çağrısı da en çok bu kadar bekler (`docs/operations.md` §13.2) |
| `Yanki:Files:ShareCallWorkers` | int | `64` | 1–256 | İki yolun her birinin en çok iş parçacığı: isteklerin paya giden çağrıları (oluşturma, açma, bilgi, yerine alma, silme, listeleme, diske boşaltma, kapatma) ve ayrıca, yalnız açık dosyalarda okuma ve yazmayı başlatan G/Ç yolu (bir okuma ya da yazma bir boşaltmanın arkasında beklemesin diye). Yanıt vermeyen bir dosya sunucusu en çok bu sayının iki katı artı bir (denetimin kendi işçisi) iş parçacığı tutar, isteklerin iş parçacığı havuzundan hiçbirini. Fırtınada iş parçacığını sınırlamak içindir, sağlıklı payı kısmak için değil: boş işçi bulamayan istek, payı işaretlemeden 503 alır. Sağlıklı ama yoğun bir payda işçi yokluğundan 503 görülürse (`yanki.files.share.workers_in_use`'ın `lane=requests` ya da `lane=io` değeri sınırda) büyütülür (`docs/operations.md` §13.2) |
| `Yanki:Files:DeletedContentGraceDays` | int | `7` | 0–3.650 | Silinen mesajın eklerinin içeriği, silmeden bu kadar gün sonra paydan kaldırılır (ardından satırları): daha eski bir veritabanı yedeğine dönüldüğünde geri gelen mesajların dosyaları payda bulunsun diye. İki veritabanı yedeği arasındaki en uzun süreden (yalnız veritabanını geri yükleyebilecekseniz, geri yükleyeceğiniz en eski yedeğin yaşından) uzun olmalıdır. 0: bir sonraki süpürmede. Bu süre boyunca dosya payda durur, ürün içinden okunamaz. Süresi geçen bağlanmamış yüklemeler ve zararlı dosyalar beklemez (`docs/operations.md` §13.6). Süpürücünün öteki süreleri sözleşmenin ya da kodun sabitleridir |

Sabitler (ayar değildir, sözleşmenin parçasıdır; tek evleri `Yanki.Core/Files/FileContract.cs`): parça 8 MiB
(`PartBytes`), tamamlanmamış oturumun ömrü 24 saat (`UploadSessionLifetime`), bağlanmamış yüklemenin ömrü yedi gün
(`UnboundUploadLifetime`), mesaj başına en çok on ek; ad, tür, yer tutucu ve görsel boyutlarının sınırları
`docs/protocol.md`'dedir.

### `Yanki:Updates` (M4, `m4-updates-server`)

`yanki updates publish` ve `withdraw`'un düğümde okuduğu tek ayar (kod: `Yanki.Server/Cli/Updates/UpdatesOptions.cs`, doğrulama
`ValidateUpdatesOptions`; kayıt `AddYankiUpdateEndpoints`). Geçersiz değer açılışı durdurur (çıkış kodu 3) ve
`yanki config validate` aynısını söyler. `yanki updates sign` bu ayarı okumaz (anahtarın bulunduğu makinede, düğümün
yapılandırması olmadan çalışır); `/updates` uçları da denetlemez (saklananı verirler).

| Anahtar | Tür | Varsayılan | Aralık | Açıklama |
|---|---|---|---|---|
| `Yanki:Updates:TrustedKeyIds` | string listesi | boş | her biri 16 küçük harf onaltılık rakam | Masaüstü kabuğuna derlenmiş güncelleme anahtarlarının kimlikleri (zarfın `keyId`'si; `docs/operations.md` §15.1). `publish` ve `withdraw`, `keyId`'si listede olmayan zarfı hiçbir şey yazmadan reddeder; liste boşken her zarfı reddeder. `yanki updates list` verilen zarfın anahtarının listede olup olmadığını yazar. Komutları çalıştıran her düğümde ayarlanır. Ortam değişkeniyle: `Yanki__Updates__TrustedKeyIds__0`, `__1`, … |

### `Yanki:Media` (M5, `m5-schema`)

Medya düğümleri (LiveKit) ve aramaların yöneticiye bırakılan sınırları (kod: `Yanki.Core/Configuration/MediaOptions.cs`,
doğrulama `ValidateMediaOptions`; bölüm modüllerin kaydedildiği yerde bağlanır, `Modules.cs`). Yalnız `api` düğümü kullanır;
`config validate` bölümü başka rolde tek satırla geçer. Geçersiz değer açılışı durdurur (çıkış kodu 3) ve `yanki config validate` aynısını söyler;
doğrulama yalnız biçime bakar, ağa çıkmaz. **Düğümün API anahtarı ve sırrı ayar değildir**: anahtar halkasında durur (yukarıda
"`Yanki:Identity:KeyRing`"; komutu `m5-livekit`'indir). Düğüm yokken aramalar 503 verir, sohbet etkilenmez (T6). Halka sınırı,
çalma süresi ve katılımcı sınırı bağlantı açılışında istemcilere duyurulur (`ringMaxMembers`, `ringSeconds`,
`maxCallParticipants`). Bütün düğümlerde aynı olmalıdır. **Sınırların tek yeri sözleşmedir**: duyurulan üç ayarın ve iki
kovanın varsayılanı ve izin verilen aralığı `Yanki.Core.Calls.CallContract`'ın sabitleridir (`docs/protocol.md` "Sınırlar (M5)");
bir birim testi ayarın aralığını sözleşmeye sabitler, ikisi ayrı değer taşıyamaz.

| Anahtar | Tür | Varsayılan | Aralık | Açıklama |
|---|---|---|---|---|
| `Yanki:Media:Nodes` | nesne listesi | boş | – | Medya düğümleri. Her biri `Name` ve `Url`. Ortam değişkeniyle: `Yanki__Media__Nodes__0__Name`, `Yanki__Media__Nodes__0__Url`, … |
| `Yanki:Media:Nodes:N:Name` | string | – | 1–32 karakter `a-z`, `0-9`, `-`; benzersiz | Düğümün adı. Sinyal adresinin bir yol parçası ve sırrının anahtarıdır; büyük harf ve nokta kabul edilmez |
| `Yanki:Media:Nodes:N:Url` | string | – | mutlak `http`/`https` | Düğümün `api` düğümlerinden ulaşılan adresi (LiveKit'in HTTP kapısı: oda hizmeti ve ikilinin ilettiği sinyalleşme), ör. `http://media-01.corp.example:7880`. Kullanıcı bilgisi, sorgu ve parça kabul edilmez. İstemciler bu adresi görmez |
| `Yanki:Media:RingSeconds` | int | `30` | 10–120 | Bir aramanın çalma süresi (T1, T3) |
| `Yanki:Media:RingLimit` | int | `8` | 2–50; `ParticipantLimit`'ten büyük olamaz | Grup, üye sayısı en çok bu kadarken çaldırılabilir; daha büyük grup ve kanalda yalnız toplantı başlatılır (K8) |
| `Yanki:Media:ParticipantLimit` | int | `50` | 2–500 | Bir aramada aynı anda en çok oturan kişi (T9); üretim değeri Spike A'dan sonra konur |
| `Yanki:Media:CallStartsPerMinute` | double | `10` | 0,1–100.000 | Başlatma kovası, kullanıcı ve düğüm başına (T3): yeni arama ve yeni bağlantılı toplantı, dakikada. Canlı aramayla ya da aynı `requestId`'yle verilen yanıt kovadan düşmez. Aşan `429 rate_limited` alır |
| `Yanki:Media:CallStartBurst` | int | `5` | 1–100.000 | Başlatma kovasının patlaması |
| `Yanki:Media:CallRequestsPerSecond` | double | `5` | 0,1–100.000 | Arama kovası, kullanıcı ve düğüm başına (T2): öteki bütün arama yazmaları (kabul, ret, iptal, ayrılma, herkes için bitirme, katılım, `locate`, sahip denetimleri), saniyede. Okumalar kovasızdır |
| `Yanki:Media:CallRequestBurst` | int | `20` | 1–100.000 | Arama kovasının patlaması |
| `Yanki:Media:TokenLifetimeSeconds` | int | `120` | 30–900 | Medya belirtecinin ilk bağlantı için geçerli kaldığı süre (T5). Kısadır: belirteç hemen kullanılmak içindir (LiveKit süreyi yalnız bağlantı açılırken denetler ve bağlı istemcinin belirtecini kendisi yeniler); yenisi "aramam nerede" isteğiyle alınır (T6) |

### `Yanki:Push` (M5, `m5-schema`)

Push kurulumda **kapalıdır** (K4); kapalıyken push'tan başka hiçbir şey istenmez ve ikili dışarı istek atmaz (kod:
`Yanki.Core/Configuration/PushOptions.cs`, doğrulama `ValidatePushOptions`; bölüm modüllerin kaydedildiği yerde bağlanır,
`Modules.cs`; `api` ve `push-relay` düğümleri kullanır, `config validate` öteki rollerde bölümü tek satırla geçer). Verilen her değerin biçimi push kapalıyken de
denetlenir; açıkken iç düğümün gereği de. Geçersiz değer açılışı durdurur (çıkış kodu 3) ve `yanki config validate` aynısını
söyler; doğrulama sertifika yüklemez, ad çözmez. **Web push anahtar çifti ayar değildir**: anahtar halkasında durur (komutu
`m5-push-core`'undur). İç düğümler (`api`) push hizmetlerine DMZ'deki aktarıcı (`push-relay` rolü) üzerinden ulaşır; aktarıcı
SQL'e bağlanmaz, anahtar ve kullanıcı verisi tutmaz, yalnız izinli listeye iletir (T15 c).

| Anahtar | Tür | Varsayılan | Okuyan | Açıklama |
|---|---|---|---|---|
| `Yanki:Push:Enabled` | bool | `false` | iç düğüm | Push açık: iç düğümler push gönderir, web istemcisi abone olabilir. Bağlantı açılışında duyurulan anahtar bu ayardan değil, push'un o düğümde işler durumda olmasından gelir (açık, çıkış yolu, `Subject`, anahtar) |
| `Yanki:Push:DirectSend` | bool | `false` | iç düğüm | İç düğümler push hizmetlerine aktarıcısız, doğrudan gönderir. Yalnız iç düğümleri push hizmetlerine çıkabilen ağ için |
| `Yanki:Push:AllowedHosts` | string listesi | boş | iç düğüm ve aktarıcı | Push hizmetlerinin ana bilgisayar son ekleri, bütün etiketlerle eşleşir: `notify.windows.com`, `db5p.notify.windows.com`'a izin verir, `evilnotify.windows.com`'a vermez. Yalnız `https` ve 443. Şema, kapı, yol, joker ve IP adresi kabul edilmez. Push açıkken zorunludur. Gönderen iç düğüm ve aktarıcı ayrı ayrı denetler |
| `Yanki:Push:Subject` | string | – | iç düğüm | Push hizmetlerine imzalı kimlikle (VAPID `sub`) verilen iletişim adresi: `mailto:push-admin@corp.example` ya da mutlak bir `https:` adresi, en çok 256 ASCII karakter. Verilmişse biçimi denetlenir (geçersizse açılış durur). Push açıkken gerekir ama yokluğu açılışı durdurmaz: push "çalışamaz" durumda kalır, hiçbir şey gönderilmez, anahtar duyurulmaz, `yanki doctor`'ın `push` satırı Error der. Sunucunun kendi adresi yerine hiçbir zaman kullanılmaz (P23) |
| `Yanki:Push:Relay:Url` | string | – | iç düğüm | Aktarıcının adresi, ör. `https://relay.corp.example:9445` (mutlak `https`, yol, sorgu ve kullanıcı bilgisi yok). Push açık ve `DirectSend` kapalıyken zorunludur |
| `Yanki:Push:Relay:AllowedThumbprints`, `AllowedSubjects` | string listesi | boş | iç düğüm | Kabul edilen aktarıcı sertifikaları (anlamları `Yanki:Cluster:AllowedPeerThumbprints` ve `AllowedPeerSubjects` ile aynı: parmak izi sabitler, özne yalnız hatasız doğrulanan zincirle sayılır). Push açık ve `DirectSend` kapalıyken en az biri dolu olmalıdır |
| `Yanki:Push:Relay:Port` | int | `9445` | aktarıcı | Aktarma hizmetinin dinlediği kapı (yalnız karşılıklı TLS) |
| `Yanki:Push:Relay:ListenAddress` | string | – | aktarıcı | Aktarıcı kapısının dinlediği tek IP adresi (iç düğümlere bakan ağ kartı), `Yanki:Cluster:MeshListenAddress` gibi okunur; boşsa her adres |
| `Yanki:Push:Relay:Certificate` | nesne | `DevCert` | aktarıcı | Aktarıcının sunduğu sertifika (`Yanki:Server:Certificate` ile aynı alanlar) |
| `Yanki:Push:Relay:AllowedClientThumbprints`, `AllowedClientSubjects` | string listesi | boş | aktarıcı | Aktarıcının kabul ettiği iç düğüm istemci sertifikaları. Küme yayınının izin listesinden ayrıdır: aktarıcının kimliği yalnız bu bağlantı için tanınır |

Aktarıcı tarafının kendi koşulları rolün açılışında denetlenir: aktarıcı kapısı açık düğümde izinli liste, en az bir iç
düğüm (`AllowedClient*`), geliştirme sertifikası olmayan bir aktarıcı sertifikası (sunucu kullanımı, geçerli süre, özel
anahtarı okunur) ve istemci adreslerinden ve mesh kapısından ayrı bir kapı; her düğümde aktarıcının kimliği
(`AllowedThumbprints`/`AllowedSubjects`) mesh'in izin listesinde bulunamaz. Push'u aktarıcı üzerinden gönderen `api`
düğümünün aktarıcıya sunduğu kimlik `Yanki:Cluster:Certificate`'tir (mesh kapalıyken de; istemci kullanımı taşımalıdır).
Kurulumu ve işletimi `docs/operations.md` §21'dedir.

---

## 5. `Yanki:Logging`

Bu bölüm host'un Serilog sink'lerini ve en düşük seviyesini yönetir. Serilog tek log sağlayıcısıdır;
çerçevenin `Logging:LogLevel` bölümü **etkisizdir** ve yapılandırmaya yazılmamalıdır. Kategori
istisnaları kodda sabittir: `Microsoft.AspNetCore` ve `Microsoft.EntityFrameworkCore` Warning,
`Microsoft.Hosting.Lifetime` Information.

| Anahtar | Tür | Varsayılan | Ortam değişkeni | Açıklama |
|---|---|---|---|---|
| `Yanki:Logging:Directory` | string | `%ProgramData%\Yanki\logs` | `YANKI_Logging__Directory` | Günlük döngülü JSON dosyalarının dizini. Ortam değişkenleri genişletilir; sonuç tam (mutlak) yol olmalıdır, göreli yol veya tanımsız `%DEĞİŞKEN%` reddedilir. Dizin oluşturulamazsa süreç yine başlar, diğer sink'lere yazar ve bir Warning loglar; nedeni `yanki doctor` bildirir. |
| `Yanki:Logging:RetainedFileCount` | int | `30` | `YANKI_Logging__RetainedFileCount` | Diskte tutulan günlük dosya sayısı. 1–3650. |
| `Yanki:Logging:MinimumLevel` | string | `Information` | `YANKI_Logging__MinimumLevel` | `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`. |
| `Yanki:Logging:EventLog` | bool? | *(servis ise true)* | `YANKI_Logging__EventLog` | Windows olay günlüğüne `Yanki` kaynağıyla Warning ve üzeri yazar; Information düzeyinde yalnız Warning'leri kapatan iki satır da gider: 3855'i kapatan 3857 (hazır) ve 4000'i kapatan 4001 (pay erişilebilir); 3857 her açılışta bir kez, 4001 pay ayarlıysa ve düğüm `api` ya da `worker` rolündeyse her açılışta bir kez; sonra ikisi yalnız Warning'lerinin ardından yazılır (`docs/operations.md` §12.5). |
| `Yanki:Logging:Console` | bool? | *(Development ise true)* | `YANKI_Logging__Console` | stdout'a okunabilir log yazar. Windows servisinin konsolu yoktur. |

Dosya sink'i `CompactJsonFormatter` kullanır (`yanki<yyyyMMdd>.log`, dosya başına en fazla 256 MiB).
Her olay `Application=yanki`, `MachineName` ve `NodeId` ile zenginleştirilir.
`/healthz` ve `/readyz` istek loglarına **girmez**. Belirteçler ve kimlik bilgileri hiçbir zaman loglanmaz.

Olay günlüğü kaynağının (`Yanki`) önceden var olması gerekir; sink kaynağı kendisi oluşturmaz.
Her iki kurulum yolu (MSI ve `Install-Yanki.ps1`) kaynağı oluşturur. Kaynak yoksa sink yazamaz;
süreç bu yüzden başlamayı reddetmez.

---

## 6. Uç noktalar

| Yol | Amaç |
|---|---|
| `GET /healthz` | Canlılık. Hiçbir kontrol çalıştırmaz, her zaman `200 {"status":"ok"}` döner. Servis izleyicisi bunu kullanır. |
| `GET /readyz` | Hazır olma. `ready` etiketli sağlık kontrolleri + `drain` kontrolü (`api` rolünde ilk oturum sonu yoklamasını bekleyen `sessions` dahil; liste `docs/operations.md` §5). Düğüm boşalırken `503`. Yük dengeleyici bunu kullanır. Kimlik doğrulamasız olduğundan hata mesajları (`error`) yalnızca Development'ta döner; hatalar sunucu logundadır. |
| `GET /api/v1/ping` | `{ version, nodeId, roles[], serverTime, publicOrigin? }`; `publicOrigin` `PublicUrl`'in kökenidir, ayarlanmamışsa yoktur (masaüstü kabuğu köprüyü buna göre sabitler, `docs/protocol.md` "Düğümün kendi kökeni (M4)"). |
| `GET /openapi/v1.json` | Yalnızca Development. |
| `GET /`, `GET /<istemci rotası>`, `GET /assets/…` | Web uygulaması (`api` rolü, `Yanki:Web`; `docs/operations.md` §4.4). Sunucu yollarının altında hiçbir zaman `index.html` dönmez. |

Bir modülün hazır olma durumuna katılması için sağlık kontrolünü `ready` etiketiyle kaydetmesi
yeterlidir. Bu üç uç her rolde istemci portunda açıktır; modüllerin uçları rolüne göre açılır (§3
"Roller").

---

## 7. Örnek: tek sunucu

Küçük kurulum: tek makine, tüm roller, `%ProgramData%\Yanki\appsettings.json`.

```json
{
  "Yanki": {
    "Node": { "Roles": "all" },
    "Database": {
      "ConnectionString": "Server=sql01.corp.local;Database=Yanki;Integrated Security=true;Encrypt=true"
    },
    "Server": {
      "Urls": [ "https://+:8443" ],
      "PublicUrl": "https://yanki.corp.local",
      "DrainSeconds": 30,
      "Certificate": {
        "Source": "Store",
        "StoreName": "My",
        "StoreLocation": "LocalMachine",
        "Thumbprint": "A1B2C3D4E5F60718293A4B5C6D7E8F9012345678"
      }
    },
    "Logging": { "MinimumLevel": "Information", "EventLog": true }
  }
}
```

Kurulum sonrası:

```powershell
yanki migrate           # veritabanı şeması (yoksa veritabanını da oluşturur)
yanki doctor            # yapılandırma, sertifika, kimlik, log dizini, işletim sistemi, runtime, SQL
sc.exe start Yanki
```

---

## 8. Örnek: yük dengeleyici arkasında 3 API düğümü

Ortak `%ProgramData%\Yanki\appsettings.json` (üç makinede de aynı):

```json
{
  "Yanki": {
    "Database": {
      "ConnectionString": "Server=yanki-ag.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true;MultiSubnetFailover=true"
    },
    "Server": {
      "Urls": [ "https://+:8443" ],
      "PublicUrl": "https://yanki.corp.example",
      "DrainSeconds": 45,
      "KnownProxies": [ "10.20.0.11", "10.20.0.12" ],
      "Certificate": {
        "Source": "Store",
        "StoreLocation": "LocalMachine",
        "StoreName": "My",
        "Subject": "yanki.corp.example"
      }
    },
    "Cluster": {
      "Enabled": true,
      "Certificate": { "Source": "Store", "StoreLocation": "LocalMachine", "StoreName": "My" },
      "AllowedPeerSubjects": [ "CN=api-01.corp.example", "CN=api-02.corp.example", "CN=api-03.corp.example" ]
    },
    "Logging": { "Directory": "D:\\Yanki\\logs", "RetainedFileCount": 60, "EventLog": true }
  }
}
```

Mesh sertifikası kurumsal CA'nın "Computer" şablonundan gelir; özne listesi zincirle birlikte sayıldığı
için düğümler birbirini adıyla tanır. Her makinenin kendi mesh sertifikası makineye özgüdür: parmak izini
o makinenin `appsettings.Local.json`'una (`Yanki:Cluster:Certificate:Thumbprint`) ya da
`YANKI_Cluster__Certificate__Thumbprint` makine ortam değişkenine yazın; ortak dosyada ne parmak izi ne
özne vardır. Güvenlik duvarında 9443 yalnız öteki düğümlere açılır
(`Set-YankiFirewall.ps1 -EnableMesh -MeshRemoteAddress …`).

Roller makine başına ayrılır (bkz. §3 "Roller"). Ortak dosyayı değiştirmeden makine ortam değişkeniyle
ezilebilir; servis komut satırında `--role` olmadığı için bu değer geçerli olur:

```powershell
# api-01, api-02, api-03
[Environment]::SetEnvironmentVariable('YANKI_Node__Roles', 'api', 'Machine')

# worker-01 (worker + search + push-relay)
[Environment]::SetEnvironmentVariable('YANKI_Node__Roles', 'worker,search,push-relay', 'Machine')
```

Yük dengeleyici sağlık kontrolü: `GET /readyz`, 5 saniyede bir, 2 başarısızlıkta havuzdan çıkar.
Kapanma sırası şudur:

1. `sc.exe stop Yanki` veya yükseltme betiği kapanışı tetikler.
2. Host, Kestrel durmadan **önce** boşaltma (drain) aşamasını çalıştırır: `/readyz` 503 döner,
   `IDrainCoordinator.DrainToken` iptal edilir (Realtime `Reconnect` çerçevesi gönderir; M2'den
   itibaren mesh `NodeBye` yollar ve worker'lar yeni iş almayı bırakır).
3. `DrainSeconds` boyunca düğüm mevcut istekleri sunmaya devam eder; yük dengeleyici bu sürede
   düğümü havuzdan çıkarır.
4. Süre dolunca Kestrel ve modüller durur. Host'un sert kapanma sınırı `DrainSeconds + 15` saniyedir.

Bu nedenle `DrainSeconds`, yük dengeleyicinin düğümü havuzdan çıkarma süresinden (kontrol aralığı ×
başarısızlık eşiği) belirgin biçimde büyük olmalıdır — yukarıdaki örnekte 5 s × 2 = 10 s < 45 s.

---

## 9. Sorun giderme

| Belirti | Bakılacak yer |
|---|---|
| Servis başlıyor, hemen duruyor | Olay günlüğü (kaynak `Yanki`) ve `%ProgramData%\Yanki\logs\yanki-startup.log`. Genelde yapılandırma doğrulaması, geçersiz JSON veya sertifika. |
| `Yanki:Server:Certificate:Source is 'DevCert' but the environment is 'Production'` | Gerçek sertifikayı yapılandırın veya laboratuvar düğümünde `AllowInsecureHttp=true`. |
| `Yanki:Server:Certificate:Source is 'DevCert' but this account has no valid ASP.NET Core development certificate` | `https://` adresli bir düğüm geliştirme sertifikasıyla başlatılmış, ama hesabın deposunda geçerli (süresi dolmamış, özel anahtarlı) bir geliştirme sertifikası yok. `Store` ya da `Pfx` sertifikası yapılandırın; laboratuvar düğümünde yalnız `http://` dinleyin. Düğüm Kestrel'in kendi hatasıyla değil, bu satır ve çıkış kodu 3 ile durur; `yanki config validate` aynı satırı verir (çıkış kodu 3), `yanki doctor` da `certificate` satırında hata olarak gösterir. |
| `No certificate with thumbprint … was found` | `yanki doctor` çıktısındaki `certificate` satırı; deponun konumu ve hesabın okuma izni. |
| Log dosyası oluşmuyor | `yanki doctor` → `log-directory`. gMSA'nın dizine yazma izni olmalı. |
| Yükseltmede bağlantı kopmaları | `DrainSeconds` yük dengeleyici çıkarma süresinden büyük mü; `/readyz` gerçekten yoklanıyor mu. |
| `Yanki:Cluster:CatchUpMarginMs (…) must be larger than …` | Bağlantı dizesindeki `Connect Timeout`, `Connect Retry Count`/`Connect Retry Interval` ya da `CommandTimeoutSeconds` payı aşıyor: dizeden bu anahtarları kaldırın (mesh düğümünde 4 sn ve 0 yeniden deneme olur) ya da payı büyütün. |
| `The mesh certificate … must allow both TLS client and server authentication` | Mesh için HTTPS sertifikası verilmiş; "Computer" şablonundan ya da istemci kimlik doğrulamasını da içeren bir şablondan sertifika kullanın. |
| `mesh-peers` satırında "TLS handshake failed" ya da "closed the connection" | Peer'in sertifikası bu düğümün listesinde değil ya da bu düğümünki peer'inkinde değil; özne eşleşmesinde zincir (kök, iptal listesi) doğrulanmıyor. Her iki düğümün Warning logundaki parmak izine bakın. |
| Worker düğümünde `/ws` 404 | Beklenen davranış: istemci uçları yalnız `api` rolündedir. |
| `No web application at … (index.html not found); this node serves the API only` | Yayında `web` klasörü yok (API'ye özel paket) ya da `Yanki:Web:RootPath` yanlış; `docs/operations.md` §4.4. |
| Web uygulaması sonsuz yönlendirmede | `PublicUrl` ile tarayıcının gördüğü adres farklı ya da TLS yük dengeleyicide sonlanıyor ama `KnownProxies` boş (düğüm isteği `http` görür); `docs/operations.md` §4.4. |
