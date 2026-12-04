# M4 Masaüstü + Dosyalar — iş paketi planı

Durum: **taslak (2026-12-04)**. Lider yazdı; sekiz okuyucunun bugünkü kod üzerine çıkardığı haritaya dayanır (plan-v1'in M4'ü
bağlayan cümleleri, masaüstü, sunucuda ve istemcide dosyalar, kurulum ve işletim, önceki taşlardan devredenler, sözleşmeler,
doğrulama). Sahibin kararları (§2) sorulmayı bekliyor; bağımsız inceleme henüz yapılmadı. Sahip onaylamadan uygulama başlamaz. M3
kapanış listesindedir (`docs/m3-plan.md` P22): açık kalan tek maddesi pilot haftasıdır (2026-12-10). Kapsamın kaynağı
`docs/plan-v1.md` §2, §3.8, §4.1–§4.3, §4.5, §5–§7 ve §9'un M4 satırıdır; bu belge onu bugünkü koda göre paketlere böler ve
plan-v1'den ayrıldığı yerleri adıyla söyler (§3). Uygulama ayrıntısı tasarlanmaz: her paket hedefi, kısıtı ve doğrulamayı alır;
yöntemi yazan seçer.

## 0. Bugün elimizde ne var (koddan)

| Alan | Durum | Kaynak |
|---|---|---|
| Masaüstü uygulaması | Yok. `clients/apps` yalnız `web` ve `spike-message-list` içerir; Tauri, Rust, `src-tauri`, masaüstü MSI'ı, güncelleyici yok. `Platform` arayüzünün yorumu bir Tauri konağı öngörür, uygulaması yoktur | `clients/apps`, `clients/packages/core/src/platform/Platform.ts` |
| Web'in tarayıcı varsayımları | Her istek çerezle gider (`credentials: 'include'`); adresler `window.location`'dan türer; tek etkin sekme koruması `navigator.locks` ile; bildirim Web Notification API ile; depolama IndexedDB | `clients/apps/web/src/platform`, `clients/packages/storage-idb` |
| Sunucuda dosyalar | `Yanki.Files` boş projedir. `attachments` tablosu ilk göçten beri vardır (`message_id`, `object_key`, `sha256`, `scan_status`, `preview_key`, `width`, `height`) ve onu okuyan ya da yazan yoktur. `IBlobStore`, yükleme ve indirme ucu, AMSI, önizleme, yetim temizliği yok. `Yanki:Files:ShareUnc` ve `ScanWithAmsi` kurulum betiğince yazılır, kod okumaz | `server/src/Yanki.Files`, `server/src/Yanki.Data/Migrations`, `deploy/windows/appsettings.template.json` |
| Tel sözleşmesi | `MESSAGE_KIND_FILE = 2` tanımlıdır; `ChatMessage` ve `SendMessage` ek taşımaz; boş gövdeli gönderim `INVALID_FRAME`'dir (dondurulmuş akış). OpenAPI'de yükleme, dosya ve güncelleme yolu yok. `frames.proto` ve OpenAPI belgesi v1 kilidindedir | `api/proto/yanki/v1/frames.proto`, `api/openapi/yanki.v1.json`, `api/fixtures/v1.lock.json` |
| Özellik düzeyi | Sunucu ve istemci 3 duyurur; düzey 4 tanımlı değildir. Dondurulmuş akışların otuzu `featureLevel: 3` bekler | `docs/protocol.md`, `NodeFeatureLevel`, `clients/packages/core` |
| İstemci çekirdeği | Ek alanı, yükleme yolu, kalıcı yükleme kuyruğu yok; HTTP katmanı yalnız JSON taşır. Bilinmeyen tür "desteklenmeyen mesaj" diye çizilir. Çekirdek 34,82 / 35 kB, ilk yük 248,07 / 250 kB | `clients/packages/core`, `clients/apps/web` |
| Web arayüzü | Yazma alanında ek için yalnız bir uzantı noktası yorumu var; sürükle-bırak, önizleme, görüntüleyici, indirme yok | `clients/apps/web/src/features/composer/Composer.tsx` |
| Kurulum ve imza | Sunucu MSI'ı WiX 6.0.2 ile CI'da kurulur ve yönetici çıkarmasıyla denetlenir; imzalanmaz. Hiçbir yerde kod imzası, güncelleme ucu, güncelleme anahtarı yok. `yanki doctor`'da pay ve AMSI denetimi yok; `/readyz` payı kapsamıyor | `deploy/windows/msi`, `.github/workflows/ci.yml`, `server/src/Yanki.Server/Diagnostics` |
| İş kuyruğu | SQL iş kuyruğu vardır; bugün yalnız dizin eşitlemesi kullanır | `server/src/Yanki.Core/Data/IJobQueue.cs` |
| Arama | İndekste ek alanı, sorguda `has:file` yok | `server/src/Yanki.Search` |
| Geliştirme makinesi | Rust araç zinciri, MSVC derleme araçları, Windows SDK ve WebView2 çalışma zamanı kuruludur (2026-12-04'te salt okunur bakıldı). Makineye MSI ya da hizmet kurulmaz; laboratuvar sahibindir | — |
| CI | `origin/main` 2026-11-26'dan beri gönderilmedi; bugünkü kod üzerinde CI hiç koşmadı (M3 P22 (F)) | — |

## 1. Kapsam

### 1.1 M4'te yapılır
- **Dosyalar, sunucu**: pay üzerinde blob deposu (`IBlobStore`, SMB/DFS), parçalı ve sürdürülebilir yükleme, dosya mesajı (yazma
  ve okuma yolu), AMSI taraması (`worker` rolünde iş olarak), indirme ve önizleme uçları, yetim ve süresi dolmuş yüklemelerin
  temizliği, mesaj silinince blobun silinmesi; `yanki doctor` ve `/readyz` pay denetimi; dosya sınırı ve yasaklı türler ayarı.
- **Dosyalar, istemci**: çekirdekte ek alanı ve depolama sözleşmesi v3; ayrı ve tembel yüklenen yükleme modülü (parça, ilerleme,
  kesintiden sürdürme, iptal); web'de ekleme düğmesi, sürükle-bırak, yapıştırma, ilerleme, dosya kutusu, görsel küçük resmi ve
  görüntüleyici, PDF görüntüleme (tembel), indirme; liste, etkinlik ve bildirim metinleri; iki dil.
- **Masaüstü (yalnız Windows)**: Tauri 2 kabuğu (tek örnek, tepsi, açılışta başlama, pencere durumu, `yanki://` bağlantısı,
  yerel bildirim ve rozet, sunucu adresi ilk kurulum ekranı, sunucuya ulaşılamıyor ekranı); masaüstü MSI'ı (sessiz kurulum,
  `SERVER_URL`, ilke anahtarı, WebView2 denetimi ve çevrimdışı paket); imzalı güncelleme (sunucuda `/updates`, yayınlama komutu,
  istemcide güncelleyici); imzalama adımı; masaüstü CI işi.
- **M3'ten devreden sözleşme işleri**: takım içinde kanal adı tekilliği (sunucu kuralı), grup adını değiştirme ucu, `/sync`
  satırında katılma anı.
- **Kanıt**: 100 MB'lık yüklemenin kesinti tatbikatı, sıcak yolun yüklemeler altında ölçümü, masaüstü bütçeleri, imzalı
  güncelleme turu, çevrimdışı kurulum tatbikatı; kayıt `docs/m4-measurements.md`.
- **Devreden adlı istisnalar** (M3 P21 (b), P22): gerçek dizinle oturum açma ve panelden eşitleme denetimi, laboratuvar
  penceresinde, masaüstünün oturum açmasıyla birlikte.

### 1.2 M4'te yapılmaz
- macOS ve Linux masaüstü; aramalar, toplantılar, push (M5); mobil (M6).
- Sunucuda görsel ya da PDF çözme: küçük resmi ve boyutları gönderen istemci üretir (T9). Sunucu yanında PDF önizlemesi yoktur.
- Kullanıcı ya da konuşma başına kota, saklama (retention) politikası, DFS-R / WSFC ile payın yüksek erişilebilirliği ve
  yedekten dönüş tatbikatı (M7). Dağıtım halkaları (kanarya, %10, herkes): M4'te tek kanal vardır (T6).
- Sabit sürümlü WebView2 (`fixedRuntime`): kurum yamalamayı üstlenmeden gönderilmez (K6).
- Yeniden yüklemeden sonra süren yükleme (web'de dosya tanıtıcısı kaybolur): M4 ağ kesintisinden sürdürür, sayfa yenilemesinden
  değil (T12).
- Uygulama içi SQLite deposu, Kimlik Bilgisi Yöneticisi'nde belirteç, sistem tarayıcısıyla OIDC: masaüstü web'in çerezli
  oturumunu kullanır (T1, T2). plan-v1 §4.3'ün "keyring'de refresh token"ı karşılıksızdır (oturum tek opak belirteçtir).
- Sunucu sertifikasının ve üretim imza anahtarının satın alınması ve saklanması (K3; M7'nin sürüm adayından önce).
- Federasyon için imzalı dosya adresi (v1.1). Spike A ve B (M5'ten önce, sahibin donanımına bağlı).
- Uzun metnin kendiliğinden dosyaya çevrilmesi (M2 K10): M5'e bırakıldı.

### 1.3 Çıkış kriterinin açık yazımı
plan-v1 §9'un M4 satırı üç cümledir: "İmzalı güncelleme turu; 3 offline makinede proxy/CA ile kurulum; 100 MB yükleme ağ
kesintisinden kurtulur". Ölçülebilir yazımı:
1. **Sözleşme**: M2 ve M3 akışları dosyaları değişmeden iki koşucuda geçer. M4'ün akışları (dosya mesajı gönderme, tarama
   sonucunun mesaja yansıması, yüklemeyi sürdürme, indirme yetkisi) eklenir; kilit her değişiklikte kendi commit'inde
   güncellenir.
2. **Yükleme kesintiden kurtulur**: 100 MB'lık bir dosya web'de ve masaüstünde yüklenirken ağ üç kez kesilir (parçanın
   ortasında, iki parça arasında, tamamlama isteğinde; her biri 30 sn) ve bir kez düğüm yeniden başlatılır (iki düğümlü kümede
   sonraki parça öteki düğüme düşer). Yükleme tamamlanmış parçaları yeniden göndermeden sürer (gönderilen bayt ≤ dosya + iki
   parça), paydaki dosyanın SHA-256'sı kaynağınkine eşittir, tam bir mesaj oluşur, tarama biter ve önizleme görünür. Her
   yüzeyde beş koşu, hepsi geçer.
3. **Tarama**: tarayıcının zararlı bulduğu dosya gönderen dahil hiç kimseye hiçbir yoldan (indirme, önizleme) verilmez.
   Sahte tarayıcıyla CI'da, gerçek AMSI ile bir kez (bellekte sınama dizgisi; K8). Tarama sağlayıcısı yokken davranış K5'tir.
4. **Yetki**: üye olmayan ve görünürlük sınırının altındaki mesajın dosyası, önizlemesi ve üstverisi hiçbir yoldan görünmez
   (indirme, önizleme, mesaj, `/sync`, `/changes`, arama).
5. **İmzalı güncelleme turu**: kullanıcı kapsamında kurulu masaüstü sürümü N çalışırken sunucuda N+1 yayınlanır; uygulama onu
   bulur, güncelleme imzasını ve paketin Authenticode imzasını doğrular, kurar ve N+1 olarak açılır; oturum ve yerel veri durur.
   Bozulmuş ya da yanlış anahtarla imzalanmış paket kurulmaz ve bildirilir. CI'da bir Windows koşucusunda ve bir kez
   laboratuvardaki istemci makinede gösterilir (imza M4'te deneme sertifikasıyladır; K3).
6. **Çevrimdışı kurulum, proxy ve CA**: internete çıkışı olmayan makinede `msiexec /i … /qn SERVER_URL=…` ile sessiz kurulum,
   üç yapılandırmada: (a) doğrudan, sunucu sertifikası yalnız makine deposundaki özel CA'ya güvenilerek; (b) açık proxy; (c) PAC.
   Her birinde: WebView2 vardır ya da çevrimdışı paketten kurulur; uygulama açılır, oturum açar (alan üyesi makinede sessiz
   Negotiate, değilse LDAP formu), WS bağlanır, mesaj gider ve gelir, dosya yüklenir ve indirilir, güncelleme turu aynı yoldan
   geçer. Makine sayısı K4'e bağlıdır (üç makine, ya da tek makinede üç yapılandırma adlı sapma olarak).
7. **Masaüstü bütçeleri** (plan-v1 §6): açılıştan boyanmış arayüze ≤ 1,0 sn (pencere ilk boyamaya kadar gizli; ılık açılış,
   beş koşunun ortancası), mesajlaşmada bellek ≤ 300 MB (WebView2 süreç ağacının toplamı, beş konuşma açıldıktan sonra).
   Depodaki betikle, laboratuvardaki istemci makinede ölçülür; sınırı aşan satır sağlanmamış sayılır.
8. **Sıcak yol korunur**: aynı api düğümünde on eşzamanlı 100 MB yükleme ve saniyede beş dosya mesajı sürerken M3 madde 3'ün
   yükü tutar (send→ack p99 < 30 ms, fan-out p99 < 150 ms; üç geçerli koşu, M3 kaydının 8. bölümündeki geçerlilik
   kurallarıyla). Dosya mesajının gönderim yolu ve `/sync` satırına eklenen alan önce/sonra ölçülür.
9. **İşletim**: `yanki doctor` payı (hizmet kimliğiyle erişim, yazma, yeniden adlandırma, silme, gecikme) ve AMSI sağlayıcısını
   denetler; dosya modülü açıkken `/readyz` payı kapsar; `docs/operations.md` payın kurulumunu, AMSI önkoşulunu, yedek sırasını
   ve masaüstü dağıtımını (sessiz kurulum, ilke, proxy, CA, WebView2, güncelleme) anlatır.
10. **Devreden istisnalar**: `clients/apps/web/e2e/lab-signin.md` denetimi (web ve masaüstü) laboratuvarda koşulur ve kayda
    geçer; pencere verilmezse istisna sahibin kararıyla, adıyla, bir sonraki taşa taşınır.
11. **Kayıt**: her sayı `docs/m4-measurements.md`'de ölçüm koşullarıyla durur; kapanış M3'teki gibi bağımsız okuyuculara
    depodaki kanıta karşı denetletilir.

## 2. Sahibin kararları (sorulacak; her birinde önerim yazılı)

- **K1. Kod şimdi GitHub'a gönderilsin mi?** M4 masaüstü derlemesini, MSI'ı ve güncelleme turunu CI'da gösterecek; CI ise
  2026-11-26'dan beri koşmadı. Kaynak kodu göndermek hiçbir bağımlılığın ikilisini dağıtmaz; bekleyen lisans kararı (üç paket)
  yalnız sürüm etiketini ve MSI dağıtımını tutar. *Öneri: kod şimdi gönderilsin, sürüm ve MSI dağıtımı lisans kararına kadar
  tutulsun.* (Sahip 2026-12-04'te "kodu sonra göndeririz" dedi; bu soru o kararı M4'ün gereği nedeniyle yeniden açar.)
- **K2. Laboratuvar penceresi (2026-12-10'dan sonra, birkaç gün).** Bir pencerede dört iş: M3'ten devreden gerçek dizinle oturum
  açma denetimi; masaüstünün çevrimdışı kurulum, proxy ve CA tatbikatı; gerçek SMB payında yükleme; güncelleme turu. Gerekenler:
  laboratuvarda bir ile üç küçük Windows istemci sanal makinesi (her biri ~4 GB bellek), sınama düğümünde bir paylaşım klasörü,
  betikle üretilen bir sınama kök sertifikası (sertifika hizmeti kurulmaz), depodaki küçük bir sınama proxy'si (ürün değildir,
  kurulmaz, çalıştırılır). *Öneri: üç istemci makine; olmazsa tek makinede üç yapılandırma ve kriterin 6. satırı adlı sapmayla
  kapanır.*
- **K3. İmza sertifikası ve güncelleme anahtarı.** *Öneri: M4'te deneme sertifikası ve laboratuvar anahtarı (para harcanmaz,
  düzenek gösterilir); gerçek sertifikanın türü (OV, EV ya da kurum içi CA) ve üretim anahtarının kimde, nerede duracağı M7'nin
  sürüm adayından önce kararlaştırılır. Üretim anahtarı hiçbir zaman depoya ya da CI'a konmaz.*
- **K4. Kurulum ve güncelleme politikası.** Makine kapsamındaki kurulumda (GPO) sıradan kullanıcı güncelleme kuramaz. *Öneri:
  tek MSI iki kapsamı da destekler; kullanıcı kapsamında kurulu uygulama kendini günceller; makine kapsamında kurulu uygulama
  yalnız "yeni sürüm var" der ve güncellemeyi BT aynı MSI ile dağıtır.*
- **K5. Sunucuda virüs taraması çalışmıyorsa (Defender yok ya da başka bir ürün var).** *Öneri: varsayılan kapalıdır: taranmamış
  dosya indirilemez, `yanki doctor` durumu söyler; yönetici isterse "taranmadan indirilebilir" ayarını açar ve dosyalar öyle
  işaretlenir.*
- **K6. WebView2.** Windows 11'de ve güncel Windows 10'da vardır. *Öneri: olağan MSI onu var sayar; internetsiz ve WebView2'siz
  makineler için Microsoft'un çevrimdışı kurucusunu içeren ikinci bir paket üretilir (kurucunun indirilmesi ve yeniden dağıtım
  koşulları için sahibin onayı gerekir). Sabit sürümlü çalışma zamanı gönderilmez.*
- **K7. Dosya sınırı ve yasaklı türler.** *Öneri: dosya başına 100 MB (ayarlanır), mesaj başına on ek; çalıştırılabilir türler
  (exe, msi, bat, cmd, ps1, vbs, js, scr ve benzerleri) varsayılan olarak yasak, liste ayarlanır; zararlı bulunan dosyanın içeriği
  silinir, kaydı ve denetim satırı kalır.*
- **K8. Gerçek AMSI sınaması.** Zararsız, standart sınama dizgisi yalnız bellekte taranır (diske yazılmaz). *Öneri: önce
  laboratuvarda; sahip isterse bu makinede de bir kez.*
- **K9. Ölçüm düzeneği.** M4'ün "sıcak yol korunur" ölçümü M3'ün `m3pair` düzeneğini ister. *Öneri: M3 kapanırken `m3search` ve
  iki 500M indeks silinir (C:'de ~210 GB, E:'de 17 GB boşalır); `m3pair` ve E:'deki iki dosyası (47 GB) M4 ölçümünün sonuna
  kadar kalır.*
- **K10. Gerçek kişilerle pilot ve yeri** (M3'ten devreden): M4'ün başında mı, M4'ün sonunda masaüstüyle birlikte mi? *Öneri:
  M4'ün sonunda, masaüstü ve dosyalarla; yer ve kişiler sahibindir.*
- **K11. Mobil (M6) M4 ile paralel başlasın mı?** *Öneri: hayır; M4'ün birinci dalgası bitince yeniden bakılır.*

## 3. Liderin verdiği tasarım kararları

Her biri dalga 0'ın ön çalışmasıyla ya da bağımsız incelemeyle çürütülebilir; çürütülürse burada düzeltilir.

- **T1. Masaüstü penceresi web uygulamasını sunucunun kendi adresinden yükler; paketlenmiş kopya taşımaz.** Gerekçe: arayüz
  %100 ortaktır ve sürümü sunucununkidir (kabuk ile sunucu arasında sürüm kayması olmaz, güncelleme turu yalnız ince kabuk
  içindir); çerezli oturum, `Origin` denetimi, CSP ve Negotiate web'deki gibi çalışır; CORS ve Bearer işi çıkmaz; dosya ve
  önizleme adresleri aynı kökendedir. Bedeli: sunucuya ulaşılamazken arayüz açılmaz; kabuk kendi yerel sayfasını gösterir ve
  yeniden dener. Çevrimdışı okuma (hizmet işçisi) M4'te yoktur. plan-v1 §4.1'in "`PLATFORM=desktop` derlemesi" bununla
  gereksizleşir; web uygulaması masaüstünde olduğunu kabuğun enjekte ettiği köprüden anlar. **Ön çalışma doğrular**: uzak kökenden
  Tauri köprüsüne erişim (çalışma anında verilen yetenek), sunucunun CSP'siyle köprünün taşıması, kurulumda verilen sunucu
  adresinin yeteneklere girmesi. Çürürse yedek: paketlenmiş arayüz ve Bearer (plan-v1'in yolu), kapsamı o zaman yeniden kesilir.
- **T2. Kimlik: web'in çerezli oturumu, WebView2 profilinde.** Sessiz Negotiate için kabuk, WebView2'yi yalnız yapılandırılmış
  sunucu adına tümleşik kimlik doğrulamaya izin verecek biçimde başlatır (GPO gerekmeden); OIDC web'deki gibi pencerenin içinde
  döner. Belirteç saklama, `yanki://auth/oidc` ve PKCE M4'te kullanılmaz (sunucudaki uçları durur, mobil için). Alan üyesi
  olmayan makinede Windows'un kimlik penceresinin çıkmaması web'deki kuralla aynıdır (M3'ün sessiz deneme sorusu laboratuvar
  penceresinde yanıtlanır).
- **T3. Depolama: WebView2 içinde IndexedDB, web'in bağdaştırıcısıyla.** SQLite bağdaştırıcısı yazılmaz. Kullanıcı veri klasörü
  kullanıcı profilindedir; gezici profil ve terminal sunucusu M7'nin sorusudur.
- **T4. Masaüstü MSI'ı elle yazılmış WiX 6 paketidir** (sunucununkiyle aynı araç ve denetim betiği); Tauri'nin paketleyicisi
  kullanılmaz. `SERVER_URL` kurulumda kayda yazılır; ilke anahtarı (GPO, ADMX dosyası depoda) onu ezer; ikisi de yoksa ilk
  açılışta sorulur. Kapsam K4'tedir.
- **T5. Güncelleyici**: ön çalışma Tauri'nin güncelleme eklentisinin elle yazılmış MSI'ı, sistemin proxy'sini ve Windows
  sertifika deposunu kabul ettiğini gösterirse o kullanılır; göstermezse kabukta küçük bir güncelleyici yazılır (indir, imzayı
  doğrula, `msiexec`). İki imza ayrıdır: güncelleme imzası (paketin bizden geldiği) ve Authenticode (Windows'un güveni).
- **T6. `/updates` ve yayınlama**: masaüstü paketi ve imzası SQL'de durur (`desktop_releases`; ince kabuk ~10–15 MB'tır, bütün
  düğümler aynı satırı görür, yedeğe girer, paya bağlı değildir). `yanki updates publish | list | withdraw` komutları; uç,
  istemcinin sürümüne göre "yenisi var" ya da "yok" der. M4'te tek kanal vardır; halkalar M7'dedir.
- **T7. Köprü küçüktür ve sürümlüdür**: bildirim, rozet ve tepsi sayacı, dış bağlantıyı sistem tarayıcısında açma, güncelleme
  durumu, dosya bırakma. Web uygulaması köprü yokken tarayıcı davranışını sürdürür. Masaüstü ile aynı kullanıcının tarayıcı
  sekmesi iki ayrı aygıttır; tek etkin sekme koruması aralarında geçmez.
- **T8. Yükleme protokolü kendi küçük protokolümüzdür** (tus alınmaz: ikinci bir belirtim ve bağımlılık): oturum aç (konuşma,
  ad, boyut, tür) → numaralı parçalar (8 MB; aynı parçanın yeniden gönderimi zararsız; her parçanın SHA-256'sı başlıkta, sunucu
  alırken doğrular) → durumu sor (alınmış parçalar; doğrunun kaynağı sunucudur) → tamamla. Parçalar paydaki tek geçici dosyaya
  kendi konumlarına yazılır; oturum ve alınan parçalar SQL'dedir (düğümden bağımsız: sonraki parça başka düğüme düşebilir);
  tamamlamada uzunluk ve bütünün SHA-256'sı denetlenir, dosya atomik olarak yerine alınır. Oturum 24 saatte düşer. Yükleme ve
  indirme yalnız HTTP'dir; WS çerçeveleri küçük kalır.
- **T9. Önizlemeyi gönderen istemci üretir; sunucu görsel ve PDF çözmez.** İstemci görselin küçük resmini (sınırlı boyutta),
  boyutlarını ve bulanık yer tutucusunu üretir; küçük resim ikinci, küçük bir yükleme olarak gider. PDF, görüntüleyicide istemcide
  çizilir (tembel). Sunucu yalnız sınırları ve biçimi denetler ve küçük resmi de tarar. Gerekçe: sunucuya yeni görsel ve PDF
  kütüphanesi (ve lisans sorusu) girmez, güvenilmeyen dosyayı çözen kod sohbeti sunan süreçte çalışmaz, işlemci istemcidedir.
  Bedeli: küçük resim gönderenin beyanıdır; içerikle uyuşmayan bir küçük resim mümkündür (dosyanın kendisi taranır ve adıyla
  gösterilir). plan-v1 §3.8'den ayrılır.
- **T10. Dosya mesajı**: eki olan mesajın türü `FILE`'dır, gövdesi isteğe bağlı açıklamadır; boş gövde yalnız ek varken
  geçerlidir (dondurulmuş `request_limits` akışı doğru kalır). `ChatMessage` türlü bir ek listesi taşır (kimlik, ad, tür, boyut,
  genişlik, yükseklik, yer tutucu, durum); `SendMessage` tamamlanmış yüklemelerin kimliklerini verir; sunucu yüklemenin o
  kullanıcıya ve o konuşmaya ait olduğunu denetler. Mesaj tarama bitmeden gönderilir ve "taranıyor" durumunda görünür; indirme
  yalnız temiz dosyadadır. Tarama sonucu mesajın durumudur: iş, konuşma kilidi altında yeni bir `rev` ile `MessageChanged`
  yayınlar (yakalama, yakınsama ve `/changes` M3'ün düzeneğiyle). Eski istemci dosya mesajını "desteklenmeyen mesaj" görür.
  Ekler çerçeve sınırına sayılır (mesaj başına on ek).
- **T11. İndirme ve önizleme çerezli, aynı kökenden GET'tir**; imzalı adres M4'te yoktur (mobil için M6'da eklenir). Üyelik,
  görünürlük sınırı ve tarama durumu her istekte denetlenir; `Range` desteklenir; önizleme dışındaki her şey ek olarak iner
  (`nosniff`, içerik türü beyaz listeden); ekler değişmez olduğu için özel önbellek başlıklarıyla verilir.
- **T12. İstemci**: çekirdek yalnız ek alanını ve durumunu taşır (depolama v3; yükseltme kuralı tutulan mesajları siler, bir kez
  yeniden çekilir); yükleme modülü çekirdeğin dışında, tembel yüklenen ayrı bir giriştir ve kendi boyut bütçesi vardır. İlk yük
  sınırı 250 kB kalır: ilk yükte yalnız düğme durur, gerisi tembeldir. Çekirdeğin 35 kB'ı ek alanına yetmezse 36 kB'a çıkarmayı
  ölçümle ben önerir, sahibe bildiririm. Görsel satırının yüksekliği mesajla gelen boyutlardan önceden bellidir (sıçrama olmaz).
  İlerleme parça başınadır. Bekleyen yükleme gönderim sırasını tutmaz: yükleme bitince mesaj sıraya girer; başarısız ya da
  zararlı yükleme kalıcı hatadır.
- **T13. AMSI**: `worker` rolünde iş; dosya tek arabellek olarak taranır (algılama parça sınırında bölünmesin), eşzamanlı tarama
  ikiyle sınırlıdır; AMSI büyük arabelleği reddederse oturumlu parçalara düşülür (yazan ölçer ve söyler). Tarayıcı bir arayüzün
  arkasındadır (testlerde sahte). Sağlayıcı yokken K5.
- **T14. Özellik düzeyi 4**: M4'ün istekleri ve uçları düzey 4'e bağlıdır (M3'ün kuralı). Dondurulmuş akışlar bayt bayt kalır:
  akış koşucusunun sunucusu akışın kendi düzeyini duyurur. Kilidi her dalgada tek paket günceller.
- **T15. `has:file`**: M4'ten önce hiçbir mesajın eki olmadığı için yeniden kurma gerekmez; alan yalnız ekli mesajın belgesine
  yazılır, indeks biçimi değişmez. İkinci dalgada, isteğe bağlı.
- **T16. Devreden sözleşme işleri**: kanal adı tekilliği (çağıranın görebildiği kanallar arasında; görmediği özel kanalın
  varlığını sızdırmaz; var olan çiftlere dokunulmaz), grup adını değiştirme, `/sync` satırında katılma anı (izdüşüm; önce/sonra
  ölçülür). Liste satırının saati ve işareti çekirdek baytı ister: bütçe ölçülünce, isteğe bağlı.
- **T17. Sınama altyapısı ürün değildir**: sınama proxy'si ve sınama kök sertifikası depodaki araç ve betiklerdir; kurulmaz,
  tatbikatta çalıştırılır ve kaldırılır. Üç üretim ürünü kuralı değişmez.
- **T18. Masaüstünün uçtan uca sınaması** WebView2'ye hata ayıklama kapısından bağlanan Playwright ile yapılır (sürücü
  indirilmez); web akışlarının bir alt kümesi ve yükleme kesintisi akışı masaüstünde de koşar. Ön çalışma doğrular.

## 4. İş paketleri

Yönetim M3'teki gibidir: lider planlar ve birleştirir; Opus ajanları yazar, bağımsız bir Opus okuyucusu inceler, tek düzeltme
turu; her paket kendi çalışma ağacında; dondurulmuş dosyalara (proto, OpenAPI, kilit) aynı anda tek paket dokunur; sıcak yol
ölçümsüz değişmez; testler yalnız bir gerilemenin fark edilmeyeceği yerde.

### Dalga 0: ön çalışma, sözleşme, depo
| Paket | Hedef | Alan |
|---|---|---|
| `m4-desktop-spike` | T1, T2, T5, T18'in olguları: sunucu kökeninden yüklenen pencere ve köprü, CSP, tümleşik kimlik doğrulama izni, bildirim, dosya bırakma, güncelleme eklentisinin elle MSI, proxy ve sertifika deposuyla davranışı, Playwright'ın WebView2'ye bağlanması, açılış süresi. Çıktı: `docs/spike-desktop.md`, git / gitme kararı | atılır dal; yalnız belge birleşir |
| `m4-contracts` | Ek mesajı, `ChatMessage` ve `SendMessage` alanları, sınırlar, hata kodları, yükleme / dosya / güncelleme uçları, düzey 4 kuralları ve `docs/protocol.md` bölümleri; akış biçiminin ikili gövde için genişletilmesi ya da yüklemelerin akış dışında sınanması kararı; kilit commit'i | `api/proto`, `api/openapi`, `api/fixtures`, `docs/protocol.md`, iki koşucu |
| `m4-files-store` | `IBlobStore` ve pay uygulaması (geçici dosya, atomik yerine alma, anahtarda kullanıcı adı yok), `Yanki:Files` ayarları, yükleme oturumu göçü, `doctor` ve `/readyz` pay denetimi | `server/src/Yanki.Files`, `Yanki.Data` göçü, `Diagnostics` |

### Dalga 1: sunucu, çekirdek, kabuk
| Paket | Hedef | Alan |
|---|---|---|
| `m4-files-upload` | Oturum, parça, durum, tamamlama, iptal; akışla yazma, uç başına gövde sınırı; süresi dolanların temizliği | `Yanki.Server/Endpoints/Files`, `Yanki.Files` |
| `m4-files-message` | Dosya mesajının yazma ve okuma yolu, tarama sonucunun `rev` ile yansıması; gönderim yolunun önce/sonra ölçümü | `Yanki.Data/Chat`, `Yanki.Realtime/Hub` |
| `m4-files-scan` | AMSI sarmalayıcısı, tarama işi, zararlı dosyanın silinmesi, yeniden deneme, ölçüler; sahte tarayıcı | `Yanki.Files/Scanning`, iş kuyruğu |
| `m4-files-download` | İndirme ve önizleme uçları, yetki, `Range`, başlıklar | `Yanki.Server/Endpoints/Files` |
| `m4-client-core-files` | Ek alanı, depolama v3, yükleme modülü (ayrı giriş, bütçesi), sıra ile bütünleşme, sahte ve başvuru sunucuları, yakınsama komutları | `clients/packages/core`, `storage-idb`, `test-utils` |
| `m4-desktop-shell` | Tauri kabuğu ve köprü (1.1'deki liste), ilk kurulum ve ulaşılamıyor sayfaları | `clients/apps/desktop` |
| `m4-updates-server` | `desktop_releases`, yayınlama komutları, `/updates` ucu | `Yanki.Server`, `Yanki.Data` |
| `m4-contract-list` | T16'nın üç işi, `/sync` ölçümüyle | `Yanki.Data/Teams`, `Yanki.Data/Chat`, çekirdek |

### Dalga 2: arayüz, paketleme, güncelleme
| Paket | Hedef | Alan |
|---|---|---|
| `m4-web-files` | Yazma alanı (düğme, bırakma, yapıştırma, ilerleme, iptal), dosya kutusu, küçük resim ve yer tutucu, görüntüleyici, PDF, indirme; küçük resmin istemcide üretimi; liste, etkinlik, bildirim metinleri; iki dil; boyut bütçesi | `clients/apps/web/src/features` |
| `m4-desktop-msi` | WiX paketi (iki kapsam, `SERVER_URL`, ilke ve ADMX, WebView2 denetimi, çevrimdışı paket), imzalama betiği (deneme sertifikası), çıkarma denetimi | `deploy/desktop` |
| `m4-desktop-update` | Güncelleyici, güncelleme arayüzü, proxy ve CA davranışı, güncelleme turu betiği | `clients/apps/desktop`, betikler |
| `m4-desktop-e2e` | WebView2'de akışlar ve yükleme kesintisi akışı; masaüstü ölçüm aracı (açılış, bellek) | `clients/apps/web/e2e`, `clients/tools` |
| `m4-admin-files` | Dosya politikası ekranı ve ucu, dosya ölçüleri, zararlı bulunanların listesi | `Yanki.Server/Endpoints/Admin`, web admin |
| `m4-ci-desktop` | Rust, Tauri ve MSI işi; koşucuda güncelleme turu provası; çekme isteklerinde gizli anahtar yok | `.github/workflows` |
| `m4-notices` | Bildirim üreticisinin Rust paketlerini ve WebView2 dağıtımını kapsaması | `scripts` |
| isteğe bağlı | `m4-search-has-file`, `m4-avatars` (profil resmi; istemcide küçültülür), `m4-list-row` | — |

### Dalga 3: kanıt
| Paket | Hedef |
|---|---|
| `m4-measure` | Kriterin 2, 7 ve 8. satırları; yük aracına yükleme kipi; kayıt |
| `m4-lab` | Laboratuvar penceresi: kriterin 5, 6 ve 10. satırları, gerçek pay, gerçek AMSI; kayıt |
| kapanış denetimi | Kriterin on bir satırı bağımsız okuyuculara, depodaki kanıta karşı |

### Sıra, paralellik ve makine
Dalga 0'da üç paket paraleldir; `m4-desktop-spike`'ın kararı gelmeden masaüstü paketleri kesilmez. Dalga 1'de dosya paketleri
ile masaüstü ve güncelleme paketleri birbirinden bağımsızdır. Bu makinede pilot 2026-12-10'a kadar sürer: kod ve test paketleri
onunla birlikte çalışır (M3'te olduğu gibi), yük ölçümleri yük bayrağıyla ve pilot bittikten sonra alınır. Bu makineye MSI ve
hizmet kurulmaz; kurulum isteyen her şey CI koşucusunda ya da laboratuvardadır. Paket bağımlılıkları (NuGet, npm, Rust
paketleri) her zamanki gibi indirilir; açık dizinlere giden istekler proje ya da sahibi hakkında bir şey taşımaz.

## 5. İncelemecinin bakacağı noktalar
- **Sözleşme**: dondurulmuş akışlar bayt bayt aynı mı; düzey 3 istemci düzey 4 sunucuyla bozulmadan çalışıyor mu; boş gövde
  kuralı yalnız ek varken mi gevşiyor.
- **Yetki**: indirme, önizleme ve üstveri için üyelik ve görünürlük sınırı her yolda; başkasının yüklemesini kendi mesajına
  bağlama; başka konuşmanın dosyasına kimlikle erişme; zararlı ve taranmamış dosyanın her yolu.
- **Yükleme**: aynı parçanın iki kez ve sırasız gelişi; iki düğüm arasında sürdürme; tamamlamanın yarıda kalması; payda yarım
  dosya ve SQL'de yetim satır; dosya adından yol üretilmemesi.
- **Sıcak yol**: gönderim deyimi ve `/sync` satırı ölçülmeden değişmiş mi; büyük gövdeler iş parçacığı havuzunu ve belleği
  tutuyor mu (akışla yazma, arabelleğe alma yok).
- **Masaüstü**: köprü yalnız yapılandırılmış sunucu kökenine mi açık; uzak sayfa köprüden dosya sistemi ya da komut çalıştırma
  alabiliyor mu; güncelleme paketi imzasız ya da eski sürüme kurulabiliyor mu; tümleşik kimlik doğrulama izni yalnız sunucu adına mı.
- **Boyut**: ilk yük ve çekirdek bütçeleri; ek kodunun tembel yüklenmesi.
- **Açık depo**: imza anahtarı, sertifika, laboratuvar adı, yerel yol yok.

## 6. Ölçüm kuralları (M3 §6'ya ve M3 kaydının 8. bölümüne ek)
- Düzenek M3'ün `m3pair`'idir; veritabanı dosyaları ikinci diskte kalır; geçerlilik kuralları M3 kaydının 8.1'indeki gibidir
  (yabancı süreç kuralı evre başına, diskin tek yönlü kuralı, üretecin doygunluğu, kayıt dışı ilk koşu).
- Yükleme yükü: yük aracına eklenen kip, LAN hızında on eşzamanlı 100 MB yükleme ve saniyede beş dosya mesajı; pay ölçümde yerel
  bir klasördür, gerçek SMB payı laboratuvardadır ve öyle yazılır.
- Kesinti tatbikatı: kesinti tarayıcı bağlamında ağın kapatılmasıdır; düğümün yeniden başlatılması küme aracıyladır; her koşunun
  gönderilen baytı, parça sayıları ve SHA-256 karşılaştırması kayda girer.
- Masaüstü bütçeleri: açılış, sürecin başlamasından ilk mesaj satırının boyanmasına; bellek, WebView2 süreç ağacının çalışma
  kümesi toplamı; ölçüm makinesinin işlemcisi ve belleği yazılır.

## 7. Maliyet tahmini
Yirmi iki paket ve iki kanıt paketi; M3'ün ölçüsüyle paket başına 0,5–1,5 milyon Opus belirteci, toplam 20–30 milyon; yönetim
Fable'dadır. Takvim: pilot haftası biterken dalga 0 ve 1, ardından dalga 2; laboratuvar penceresi kanıtın takvimini belirler.
Süre tahmini 10–14 gündür ve laboratuvar penceresine bağlıdır.

## 8. Riskler (önem sırasıyla)
1. **T1 çürüyebilir** (uzak kökenden köprü, CSP). Karşı önlem: ilk iş ön çalışmadır; yedek yol yazılıdır ve kapsamı büyütür.
2. **Laboratuvar penceresi verilmeyebilir ya da dar kalabilir**: kriterin 5, 6 ve 10. satırları yalnız orada kapanır. Karşı
   önlem: K2 erken sorulur; her satırın CI'da gösterilebilen parçası CI'da gösterilir; kalanı adlı sapma olur.
3. **CI'ın hiç koşmamış olması**: masaüstü işi doğrulanmamış bir tabana eklenir. Karşı önlem: K1; gönderimden sonraki ilk
   koşunun bulguları M4'ün ilk işidir.
4. **Rust ve Tauri deneyimi yok.** Karşı önlem: kabuk incedir (T1, T3, T7); ön çalışma en riskli olguları önce dener.
5. **AMSI sunucuda beklenenden farklı davranabilir** (sağlayıcı yok, boyut sınırı, hizmet kimliği). Karşı önlem: `doctor`
   denetimi, K5'in varsayılanı, laboratuvarda gerçek tarama.
6. **Yüklemeler sıcak yolu yavaşlatabilir.** Karşı önlem: kriterin 8. satırı; gerekirse yükleme eşzamanlılığına düğüm başına
   sınır (M3'ün yakalama kabulü gibi).
7. **Bütçeler dolu** (çekirdek 0,18 kB, ilk yük 1,93 kB boş). Karşı önlem: T12.
8. **Makine kapsamındaki kurulumda güncelleme** sıradan kullanıcıyla yapılamaz. Karşı önlem: K4.
9. **İstemcinin ürettiği küçük resim** yanıltıcı olabilir (T9). Karşı önlem: dosya adı ve türü her zaman görünür, indirme
   taranmış dosyanın kendisidir.
10. **Lisans**: Rust paketleri ve WebView2 dağıtımı bildirim üreticisinin dışındadır. Karşı önlem: `m4-notices`, ilk masaüstü
    MSI'ından önce.
