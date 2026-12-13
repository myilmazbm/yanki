# M4 Masaüstü + Dosyalar — iş paketi planı

Durum: **onaylandı (2026-12-05); dalga 0 ve dalga 1 bitti (düzey 4 açıldı, M4 akışları donduruldu: 2026-12-06), dalga 2 sürüyor.** Sahip §2'deki on üç kararı önerildiği gibi kabul etti. Lider yazdı; sekiz okuyucunun bugünkü kod üzerine çıkardığı haritaya
dayanır. Taslağı beş okuyucu koda ve (masaüstü kararları için) üreticilerin belgelerine karşı inceledi: 54 bulgu; kanıtıyla
gösterilenler bu metne işlendi, belgenin karara bağlamadığı olgular ön çalışmanın sınama listesine girdi (§4, dalga 0).
M3 kapanış listesindedir (`docs/m3-plan.md` P22):
açık kalan tek maddesi pilot haftasıdır (2026-12-10). Kapsamın kaynağı `docs/plan-v1.md` §2, §3.8, §4.1–§4.3, §4.5, §5–§7 ve
§9'un M4 satırıdır; bu belge onu bugünkü koda göre paketlere böler ve plan-v1'den ayrıldığı yerleri adıyla söyler. Uygulama
ayrıntısı tasarlanmaz: her paket hedefi, kısıtı ve doğrulamayı alır; yöntemi yazan seçer.

## 0. Plan yazılırken elimizde ne vardı (koddan; 2026-12-05)

Bu tablo planın yazıldığı günün fotoğrafıdır ve güncellenmez; bugünkü durum §4'ün durum bölümlerindedir.

| Alan | Durum | Kaynak |
|---|---|---|
| Masaüstü uygulaması | Yok. `clients/apps` yalnız `web` ve `spike-message-list` içerir; Tauri, Rust, masaüstü MSI'ı, güncelleyici yok | `clients/apps` |
| Web'in tarayıcı varsayımları | Her istek çerezle gider; adresler `window.location`'dan türer; sunucu yalnız `PublicUrl` kökenini kabul eder, başka ad ve kapıyı oraya yönlendirir; tek etkin sekme koruması, Web Notification API, IndexedDB; CSP ihlalleri sunucuya hata olarak bildirilir ve uçtan uca akışı düşürür | `clients/apps/web/src`, `SecurityHeaders.cs`, `OriginAllowList.cs` |
| Sunucuda dosyalar | `Yanki.Files` boş projedir. `attachments` tablosu ilk göçten beri vardır (tek tarama durumu, önizleme anahtarı, boyutlar; yer tutucu ve yükleme oturumu yok), okuyan ya da yazan yoktur. `Yanki:Files:ShareUnc` ve `ScanWithAmsi` kurulum betiğince yazılır, kod okumaz | `server/src/Yanki.Files`, `Yanki.Data` |
| Tel sözleşmesi | `MESSAGE_KIND_FILE = 2` tanımlıdır; mesaj ek taşımaz; boş gövdeli gönderim ve düzenleme `INVALID_FRAME`'dir. OpenAPI belgesi sunucu kodundan üretilir; `frames.proto` ve o belge v1 kilidindedir. Çerçeveye sığma hesabı ekleri bilmez | `api/proto`, `api/openapi`, `api/fixtures/v1.lock.json`, `MessageStateSize.cs` |
| Özellik düzeyi | Sunucu ve istemci 3 duyurur. Akış koşucusu 3'ün üstündeki akışı reddeder; kilit, listelenmemiş akışı reddeder; küme el sıkışması düşük düzeyli eşi geri çevirir | `NodeFeatureLevel`, `FlowRunner`, `ContractLockTests`, `MeshHandshake.cs` |
| Yayın ve iş kuyruğu | Yalnız `api` rolündeki düğüm yayına katılır; `worker` tek başına yayınlayamaz. İş kuyruğunda bayat işi yalnız dizin eşitleme işçisi, bir saat sonra geri alır; beş denemeden sonra iş ölü kutusuna düşer; kuyruğa ekleme kendi bağlantısındadır | `HostingPlan.cs`, `SqlJobQueue.cs`, `DirectorySyncWorker.cs` |
| İstemci çekirdeği | Ek alanı, yükleme yolu yok; HTTP katmanı yalnız JSON taşır, iptal işareti yok. Daha yeni yerel şemayı gören eski istemci açılmayı reddeder. Çekirdek 34,82 / 35 kB, ilk yük 248,07 / 250 kB | `clients/packages/core`, `storage-idb` |
| Web arayüzü | Yazma alanında ek için yalnız bir uzantı noktası; bırakma, yapıştırma, önizleme, görüntüleyici yok. Çıkış uyarısı yalnız kuyruğa bakar; sayfadan ayrılma uyarısı yok | `clients/apps/web/src` |
| Kurulum ve imza | Sunucu MSI'ı WiX 6.0.2 ile CI'da kurulur, tek kullanımlık koşucuda hizmet provası yapılır; paket yalnız sürüm etiketinde yüklenir; hiçbir şey imzalanmaz. Güncelleme ucu yok. `yanki doctor`'da pay ve AMSI denetimi yok | `deploy/windows/msi`, `.github/workflows/ci.yml` |
| Geliştirme makinesi | Rust araç zinciri, MSVC derleme araçları, Windows SDK ve WebView2 çalışma zamanı kuruludur (2026-12-04, salt okunur bakış). Makineye MSI ve hizmet kurulmaz; laboratuvar sahibindir ve aynı makinenin belleğini paylaşır | — |
| CI | `origin/main` 2026-11-26'dan beri gönderilmedi; bugünkü kod üzerinde CI hiç koşmadı | M3 P22 (F) |

## 1. Kapsam

### 1.1 M4'te yapılır
- **Dosyalar, sunucu**: pay üzerinde blob deposu (`IBlobStore`, SMB/DFS), parçalı ve sürdürülebilir yükleme, dosya mesajı
  (yazma ve okuma yolu), AMSI taraması, indirme ve önizleme uçları, temizlik (süresi dolan oturum, bağlanmamış yükleme, silinen
  mesajın blobu, yarım kalmış yerine alma, silinemeyen zararlı dosya), `yanki doctor` ve hazır olma denetimi, dosya sınırı ve
  yasaklı türler ayarı, admin panelinde dosya politikası.
- **Dosyalar, istemci**: çekirdekte ek alanı ve depolama sözleşmesi v3; ayrı ve tembel yüklenen yükleme modülü; web'de ekleme
  (düğme, bırakma, yapıştırma, çoklu seçim), ilerleme, iptal, yeniden deneme, dosya kutusu, görsel küçük resmi ve
  görüntüleyici, indirme; liste, etkinlik ve bildirim metinleri; iki dil; klavyeyle kullanım.
- **Masaüstü (yalnız Windows)**: Tauri 2 kabuğu (tek örnek, tepsi ve sayaç, görev çubuğu simgesi üstünde işaret, açılışta
  başlama, pencere durumu, `yanki://` bağlantısı, yerel bildirim, sunucu adresi ilk kurulum ekranı, sunucuya ulaşılamıyor
  ekranı); masaüstü MSI'ı (sessiz kurulum, `SERVER_URL`, ilke anahtarı, WebView2 denetimi); imzalı güncelleme (sunucuda
  `/updates`, yayınlama komutu, kabukta güncelleyici); imzalama adımı; masaüstü CI işi.
- **M3'ten devreden sözleşme işleri**: kanal adı tekilliği, grup adını değiştirme, `/sync` satırında katılma anı.
- **M3'ten devreden adlı istisnalar** (`docs/pilot.md` §11, M3 P21 (b), P22): gerçek sunucuya `docs/pilot.md` §3'teki kurulum
  (betik, MSI, hizmet hesabı, sertifika, güvenlik duvarı), §3.6'daki hizmetin yeniden başlaması, §8'deki yedek, gerçek dizinle
  oturum açma ve panelden eşitleme: laboratuvarın var olan sınama düğümünde, M4'ün başında (K2a).
- **Kanıt**: yüklemenin kesinti tatbikatı, sıcak yolun yüklemeler altında ölçümü, masaüstü bütçeleri, imzalı güncelleme turu,
  çevrimdışı kurulum tatbikatı; kayıt `docs/m4-measurements.md`.

### 1.2 M4'te yapılmaz
- macOS ve Linux masaüstü; aramalar, toplantılar, push (M5); mobil (M6).
- Aksiyonlu bildirim (bildirimden yanıt), genel kısayol, boşta algılama (plan-v1 §4.3): M5'e, bildirim ve durum işleriyle.
- Kullanıcı ya da konuşma başına kota, saklama politikası, DFS-R / WSFC ile payın yüksek erişilebilirliği ve yedekten dönüş
  tatbikatı (M7). Dağıtım halkaları (kanarya, %10, herkes): M4'te tek kanal vardır.
- Grup İlkesi ile yazılım ataması (önyüklemede, SYSTEM olarak): M4 makine kapsamında sessiz kurulumu ve sunucu adresinin ilke
  anahtarından okunmasını sınar; atamanın kendisi M7'nin tatbikatıdır.
- WebView2'nin tarafımızdan paketlenmesi ve sabit sürümlü çalışma zamanı: WebView2'si olmayan makineye Microsoft'un kendi
  kurucusunu BT dağıtır (K6).
- Sayfa yenilemesinden sonra süren yükleme: M4 ağ kesintisinden sürdürür; yenilemede kullanıcıya söyler (T12).
- Uygulama içi SQLite deposu, Kimlik Bilgisi Yöneticisi'nde belirteç, sistem tarayıcısıyla OIDC: masaüstü web'in çerezli
  oturumunu kullanır (T1, T2). plan-v1 §4.3'ün "keyring'de refresh token"ı karşılıksızdır (oturum tek opak belirteçtir).
- Gerçek kişilerle pilot: M3'ün çıkış satırıydı ve adlı istisnadır; M4 onu kapatmaz. Ne zaman ve nerede yapılacağı K10'dur;
  karar verilene kadar her taşın kapanışında adıyla taşınır.
- Üretim imza sertifikasının ve anahtarının alınması (K3; M7'nin sürüm adayından önce). Spike A ve B (M5'ten önce, sahibin
  donanımına bağlı). Federasyon için imzalı dosya adresi (v1.1). Uzun metnin kendiliğinden dosyaya çevrilmesi (M2 K10; M5).

### 1.3 Çıkış kriterinin açık yazımı
plan-v1 §9'un M4 satırı üç cümledir: "İmzalı güncelleme turu; 3 offline makinede proxy/CA ile kurulum; 100 MB yükleme ağ
kesintisinden kurtulur". Ölçülebilir yazımı (her satırda kanıtın nerede üretildiği yazılıdır; "CI" diyen satırın, kod
gönderilmezse (K1) geçerli olan yerel ya da laboratuvar karşılığı parantez içindedir):
1. **Sözleşme**: M2 ve M3 akışları dosyaları değişmeden iki koşucuda geçer. M4'ün akışları (dosya mesajı, tarama sonucunun
   mesaja yansıması, yüklemeyi sürdürme, indirme yetkisi, kanal adı çakışması, grup adı) eklenir ve dalga 1'in sonunda
   dondurulur (yerel koşu; CI gönderimden sonra).
   Dondurulan akışlar (2026-12-06; kapanış denetiminin isteğiyle adlarıyla): `file_message_refusals`, `upload_one_part`
   (yüklemeyi sürdürmenin tel üstündeki parçaları: durum alınan parçaları sayar, yinelenen parça zararsızdır; çok parçalı
   gerçek sürdürme 2. satırın bütünleştirme testleri ve koşularıdır), `m4_download_authorization`, `m4_preview_rules`,
   `m4_channel_name_conflict`, `m4_group_rename`, dosya araması M4'e alındığı için `m4_search_files` ve kapanış
   denetiminden sonra `m4_file_message_read` (dosya mesajının alıcının canlı yolunda, geçmişte, `/changes` ve `/sync`'te
   ekleri ve durumuyla görünmesi; görünürlük sınırının altındaki üyeye hiçbir şey gitmemesi; silinen mesajın eksiz
   dönmesi).
2. **Yükleme kesintiden kurtulur**: 100 MB'lık dosya web'de ve masaüstünde yüklenirken ağ üç kez kesilir (parçanın ortasında,
   iki parça arasında, tamamlama isteğinde; her biri 30 sn). Yükleme tamamlanmış parçaları yeniden göndermeden sürer (gönderilen
   bayt ≤ dosya + iki parça), paydaki dosyanın SHA-256'sı kaynağınkine eşittir, tam bir mesaj oluşur, tarama biter ve önizleme
   görünür. Her yüzeyde beş koşu, hepsi geçer (bu makinede, kurulum gerektirmeden). Kesintinin iki türü de gösterilir
   (2026-12-06'da eklendi): düğümün haberdar olduğu kesinti (beş koşu budur) ve **sessiz kesinti** (düğüme haber gitmez;
   düğüm bayt gelmeyen parça isteğini 30 sn sonra kendisi keser; her yüzeyde en az bir koşu, kesilen parçanın yeniden
   gönderiminin kabulü kuralsız hâlde ölçülenin belirgin altında bir sürede). **Düğüm değişimi** ayrı gösterilir: aynı SQL'i
   ve payı paylaşan iki düğümde parçalar düğümler arasında dönüşümlü gider, biri yüklemenin ortasında yeniden başlatılır ve
   tamamlama öteki düğüme düşer (sunucu bütünleştirme testi; tarayıcı tek kökenlidir, iki düğümü ancak bir yük dengeleyici
   arkasında görür).
3. **Tarama**: tarayıcının zararlı bulduğu dosya gönderen dahil hiç kimseye hiçbir yoldan verilmez (sahte tarayıcıyla, yerel
   test). Gerçek AMSI bir kez gösterilir (K8). "Temiz" sonucuna yalnız çalışan bir sağlayıcı kanıtlandığında güvenilir:
   `yanki doctor` bellekte standart sınama metnini tarar; algılanmıyorsa K5 uygulanır. Belirlenen sürede bitmeyen tarama
   kalıcı "taranamadı" durumuna geçer ve yöneticiye görünür.
4. **Yetki**: üye olmayan, görünürlük sınırının altındaki ve silinmiş mesajın dosyası, önizlemesi ve üstverisi hiçbir yoldan
   görünmez (indirme, önizleme, mesaj, `/sync`, `/changes`, arama); başkasının yüklemesi bir mesaja bağlanamaz.
5. **İmzalı güncelleme turu**: kullanıcı kapsamında kurulu sürüm N çalışırken sunucuda N+1 yayınlanır; uygulama onu bulur,
   güncelleme imzasını ve paketin Authenticode imzasını doğrular, kurar ve N+1 olarak açılır; oturum ve yerel veri durur.
   Kurulmaz ve bildirilir: bozulmuş paket; yanlış anahtarla imzalanmış paket; geçerli imzalı ama eski sürüm ("yeni" diye
   sunulsa da). İmza M4'te deneme sertifikasıyladır (K3). Tek kullanımlık CI koşucusunda (gönderim yoksa laboratuvardaki
   istemci makinede; o da yoksa satır adlı sapmadır).
6. **Çevrimdışı kurulum, proxy ve CA**: internete çıkışı olmayan makinede `msiexec /i … /qn SERVER_URL=…` ile sessiz kurulum,
   üç yapılandırmada: (a) doğrudan, sunucu sertifikası yalnız makine deposundaki özel CA'ya güvenilerek; (b) açık proxy; (c) PAC.
   Bir kez de makine kapsamında, sunucu adresi ilke anahtarından okunarak. Her birinde: uygulama açılır, oturum açar (alan üyesi
   makinede sessiz, değilse form), WS bağlanır, mesaj gider ve gelir, dosya yüklenir ve indirilir, güncelleme turu aynı yoldan
   geçer. Laboratuvarda (K2b); makine verilmezse satır adlı sapmadır.
7. **Masaüstü bütçeleri** (plan-v1 §6): açılıştan boyanmış arayüze ≤ 1,0 sn (pencere ilk boyamaya kadar gizli; ılık açılış,
   beş koşunun ortancası; arayüz T1 gereği ağdan gelir), mesajlaşmada bellek ≤ 300 MB (uygulamanın süreç ağacının özel çalışma kümelerinin toplamı:
   Görev Yöneticisi'nin uygulama için gösterdiği sayı; beş konuşma açıldıktan sonra; çalışma kümesi toplamı ve özel bayt
   yanında yazılır). Bu makinede, kabuğun **deneme derlemesiyle** (2026-12-06'da düzeltildi: ürün derlemesi bu makinede
   başlatılmaz ve sürülecek kapısı yoktur; deneme derlemesinin ürününkinden farkını araç çıktısına yazar; açılış, ürün de
   ilk boyamaya kadar gizli olduğu için pencere gizliyken; bellek, pencere ekran dışında ve odaksız gösterildikten sonra),
   pilot haftası bittikten sonra ölçülür;
   çizimin donanımla mı yazılımla mı yapıldığı kayda yazılır. Sınırı aşan satır sağlanmamış sayılır.
8. **Sıcak yol korunur**: `api,worker` rollerini taşıyan düğümde on eşzamanlı 100 MB yükleme, taramaları (gerçek boyutta
   arabellekle) ve saniyede beş dosya mesajı sürerken M3 madde 3'ün yükü tutar (send→ack p99 < 30 ms, fan-out p99 < 150 ms; üç
   geçerli koşu, M3 kaydının 8. bölümündeki kurallarla). Eklerin mesaja girmesiyle değişen her okuma önce/sonra ölçülür:
   gönderim, `/sync` satırı, geçmiş sayfası, yakalama okuması.
9. **Web**: dosya akışları (seçme, bırakma, yapıştırma, ilerleme, iptal, taranıyor → temiz ve zararlı, görüntüleyici, indirme)
   gerçek düğüme karşı uçtan uca çalışır; biri yalnız klavyeyledir; açık bir M3 sekmesiyle depolama yükseltmesi bir akıştır;
   iki dil eksiksizdir; ilk yük ≤ 250 kB kapı olarak kalır.
10. **İşletim**: `yanki doctor` payı (hizmet kimliğiyle erişim, yazma, yeniden adlandırma, silme, gecikme) ve AMSI'yi (3. satır)
    denetler. Pay düşünce `api` düğümü hazır kalır (bozulmuş durum, 200), yükleme ve indirme 503 verir: dosya payının kesintisi
    sohbetin kesintisi olmaz. `docs/operations.md` payı, AMSI'yi, yedek sırasını, masaüstü dağıtımını (sessiz kurulum, ilke,
    proxy, CA, WebView2 ve güncellemesi) ve M4'ten M3'e dönüşün yerel veriyi sildirdiğini anlatır.
11. **Devreden istisnalar**: 1.1'deki beş denetim laboratuvarın sınama düğümünde koşulur ve kayda geçer (K2a); pencere
    verilmezse sahibin kararıyla, adıyla taşınır.
12. **Kayıt**: her sayı `docs/m4-measurements.md`'de ölçüm koşullarıyla durur; kapanış M3'teki gibi bağımsız okuyuculara
    depodaki kanıta karşı denetletilir.

## 2. Sahibin kararları (her birinde önerim yazılı)

**Sahibin yanıtı (2026-12-05): öneriler kabul.** Aşağıdaki her "Öneri" artık karardır. Okunuşu: K1 evet (kaynak kod
gönderilir; sürüm etiketi ve paket dağıtımı lisans kararını beklemeye devam eder); K2a M4'ün ilk haftasında yarım günlük
pencere (günü sahiple kararlaştırılır); K2b üç istemci makinesi, pilot haftasından sonra; K3 deneme sertifikası; K4 tek
paket, iki kurulum; K5 taranmamış dosya indirilemez; K6 WebView2'yi paketlemeyiz; K7 100 MB, on ek, çalıştırılabilirler
yasak; K8 gerçek tarayıcı sınaması laboratuvarda (geliştirme makinesinde yapılmaz); K9 mesajlaşma ölçümünün veritabanı M4'ün
8. satırı ölçülene kadar kalır; K10 gerçek kişilerle pilot M4'ün sonunda, yeri ve kişileri sahibindir; K11 mobil paralel
başlamaz; K12 önizlemeyi gönderen üretir; K13 geliştirme makinesine kurulum yapılmaz.

- **K1. Kod şimdi GitHub'a gönderilsin mi?** GitHub, gönderilen kodu kendi temiz Windows makinesinde otomatik derleyip sınar
  (CI); bu 2026-11-26'dan beri çalışmadı. M4 masaüstü derlemesini, kurulum paketini ve güncelleme turunu orada, tek
  kullanımlık makinede gösterecek. Kaynak kodu göndermek kurulum paketi yayınlamaz: paket yalnız sürüm etiketinde yüklenir ve
  masaüstü işi de öyle yazılacak; bekleyen lisans kararı sürümü ve paket dağıtımını tutmaya devam eder. *Öneri: evet.* Hayır
  denirse 5. satır laboratuvara kalır, o da yoksa adlı sapma olur.
- **K2. Laboratuvar.** 2026-11-25'te yeni sanal makineye bellek nedeniyle izin verilmemişti; laboratuvar bu makinenin belleğini
  paylaşıyor (127 GB'ın 70'i sanal makinelerinize ayrılı). Pilot ve M3'ün ölçüm düzenekleri kalkınca yer açılır. İki ayrı istek:
  - **K2a (erken, yeni makine istemez):** var olan sınama düğümünde M3'ten devreden beş denetim (kurulum, yeniden başlama,
    yedek, gerçek dizinle oturum açma, panelden eşitleme). *Öneri: M4'ün ilk haftasında yarım günlük pencere.*
  - **K2b (sonda):** masaüstünün çevrimdışı kurulum tatbikatı. İstenenler: bir ile üç küçük Windows istemci sanal makinesi (her
    biri ~4 GB bellek), alana katılmaları, internete çıkışlarının kapatılması, sınama düğümünde bir paylaşım klasörü. Kök
    sertifika betikle üretilir (sertifika hizmeti kurulmaz), proxy depodaki küçük sınama aracıdır (kurulmaz, çalıştırılır).
    Seçenekler: üç makine; tek makinede üç yapılandırma (6. satır adlı sapmayla); hiç makine (5. satırın laboratuvar ayağı ve
    6. satır adlı sapma olur). *Öneri: üç makine, ölçüm koşularıyla çakışmayan birkaç gün.*
- **K3. İmza sertifikası ve güncelleme anahtarı.** *Öneri: M4'te deneme sertifikası ve laboratuvar anahtarı (para harcanmaz,
  düzenek gösterilir); gerçek sertifikanın türü ve üretim anahtarının kimde duracağı M7'nin sürüm adayından önce
  kararlaştırılır. Üretim anahtarı hiçbir zaman depoya ya da CI'a konmaz.*
- **K4. Kurulum ve güncelleme politikası.** BT'nin bütün makineye kurduğu uygulamayı sıradan kullanıcı güncelleyemez. *Öneri:
  tek paket iki kurulumu da destekler; kullanıcının kendine kurduğu uygulama kendini günceller; BT'nin makineye kurduğu yalnız
  "yeni sürüm var" der ve güncellemeyi BT aynı paketle dağıtır.*
- **K5. Sunucuda çalışan bir virüs tarayıcısı yoksa** (Defender kapalı, ya da başka ürün var ve taramıyor). *Öneri: taranmamış
  dosya indirilemez ve `yanki doctor` durumu söyler; yönetici isterse "taranmadan indirilebilir" ayarını açar, dosyalar öyle
  işaretlenir.*
- **K6. WebView2** (uygulamanın içinde çalıştığı Microsoft bileşeni). Windows 11'de ve güncel Windows 10'da vardır. *Öneri: paket
  onu arar, yoksa açık bir iletiyle durur; olmayan makinelere Microsoft'un kendi kurucusunu BT dağıtır. Biz paketlemeyiz ve
  yeniden dağıtmayız.*
- **K7. Dosya sınırı ve yasaklı türler.** (Ön çalışmadan sonra: sınır 100 MiB'dır ve M4'te en çok 128 MiB'a
  ayarlanabilir, tarama açık da olsa kapalı da, T13. Sınır, yasaklı türler ve "taranmadan indirilebilir" ayarı SQL'de tek
  satırdır ve admin panelinden değişir; taramanın açık olması düğüm yapılandırmasıdır, panelden kapatılamaz.) *Öneri: dosya başına 100 MB (ayarlanır), mesaj başına on ek; çalıştırılabilir türler
  (exe, msi, bat, cmd, ps1, vbs, js, scr ve benzerleri) varsayılan olarak yasak, liste ayarlanır; zararlı bulunan dosyanın
  içeriği silinir, kaydı ve denetim satırı kalır.*
- **K8. Gerçek tarayıcı sınaması.** Zararsız, standart virüs sınama metni yalnız bellekte Defender'a taratılır (diske yazılmaz);
  Defender bunu olay günlüğünde bir algılama olarak gösterebilir. *Öneri: laboratuvarda; isterseniz bu makinede de bir kez.*
- **K9. M3'ün ölçüm verileri.** *Öneri: M3 kapanırken arama ölçümünün veritabanı ve iki büyük indeks silinir (C:'de ~210 GB,
  E:'de 17 GB boşalır); mesajlaşma ölçümünün veritabanı (E:'de 47 GB) M4'ün 8. satırı ölçülene kadar kalır, sonra silinir.*
- **K10. Gerçek kişilerle pilot ve yeri** (M3'ten devreden). *Öneri: M4'ün sonunda, masaüstü ve dosyalarla birlikte; yer ve
  kişiler sizindir. Karar verilene kadar adlı istisna olarak taşınır.*
- **K11. Mobil (M6) M4 ile paralel başlasın mı?** *Öneri: hayır; M4'ün birinci dalgası bitince yeniden bakılır.*
- **K12. Önizlemeyi kim üretsin?** plan-v1 sunucunun üretmesini öngörür (görsel küçük resmi ve PDF'in ilk sayfası; bunun için
  sunucuya iki yeni kütüphane girer, birinin lisansı koşulludur ve güvenilmeyen dosyayı sohbeti sunan süreç çözer). Öteki yol:
  küçük resmi gönderen bilgisayar üretir, sunucu yalnız boyut ve biçim sınırlarını denetler ve onu da tarar. Bedeli: zaman
  çizelgesinde PDF küçük resmi olmaz (PDF tıklanınca açılır ya da iner); küçük resim gönderenin beyanıdır (dosyanın adı ve
  türü her zaman yanında görünür, indirilen şey taranmış dosyanın kendisidir); tarayıcının çözemediği türler simgeyle
  gösterilir. *Öneri: gönderen üretsin.*
- **K13. Kurulum gerektiren denemeler bu bilgisayarda yapılabilsin mi?** Masaüstü uygulaması yalnız sizin kullanıcınıza
  kurulur, deneme bitince kaldırılır; sistem ayarı değişmez. *Öneri: hayır; CI koşucusu (K1) ve laboratuvar (K2b) yeter.
  İkisi de yoksa bu izin 5. satırın tek yoludur.*

## 3. Liderin verdiği tasarım kararları

Her biri ön çalışmayla ya da bağımsız incelemeyle çürütülebilir; çürütülürse burada düzeltilir.

- **T1. Masaüstü penceresi web uygulamasını sunucunun kendi adresinden yükler; paketlenmiş kopya taşımaz.** Arayüz %100
  ortaktır ve sürümü sunucununkidir (kabuk ile sunucu arasında sürüm kayması olmaz; güncelleme turu yalnız ince kabuk içindir);
  çerezli oturum, köken denetimi ve CSP web'deki gibi çalışır; dosya adresleri aynı kökendedir. Bedeli: sunucuya
  ulaşılamazken arayüz açılmaz; kabuk kendi yerel sayfasını gösterir ve yeniden dener. plan-v1 §4.1'in "`PLATFORM=desktop`
  derlemesi" gereksizleşir. **Ön çalışma (A bölümü, `docs/spike-desktop.md`) kararı
  doğruladı:** pencere arayüzü sunucudan yükler, köprü yalnız sabitlenen kökende yanıt verir (başka yazımla verilen adres
  yönlendirmeyle `PublicUrl`'e iner; ikinci kökendeki sayfada her komut reddedilir), köprü üretim CSP'si altında ihlalsiz
  çalışır. Kurallar: (a) **Kökenin sabitlenmesi.** Kabuk yalnız https adresi kabul eder (geliştirme için loopback hariç).
  Köken, hata olmayan bir sayfa yüklendikten **ve** o kökendeki düğüm kökenin kendi `PublicUrl`'i olduğunu doğruladıktan
  sonra sabitlenir (oturumsuz bir uçtan; kabuk sayfa betiğine sormaz, kendisi sorar); köprü o ana kadar hiçbir kökene
  verilmez ve gezinme, verilen adresle onun sunucu yönlendirmelerinden öteye gitmez. Böylece ağ gelmeden açılan kabukta hata
  sayfası, bir proxy'nin ya da misafir ağının giriş sayfası ve önce kimlik sağlayıcısına yönlendiren adres köprüyü alamaz.
  Sabitlenen köken saklanır; verilen adres sonradan başka yere iniyorsa aynı doğrulama yinelenir. Kimlik sağlayıcısının
  sayfası aynı pencerede açılır ama köprü komutları orada reddedilir. (b) **CSP.** Tauri'nin köprüsü her sayfa yüklemesinde
  önce kendi özel adresine bir istek dener ve sunucunun CSP'si bunu ihlal sayar; kabuk bu denemeyi istek çıkmadan reddeder,
  çağrılar web mesajı yolundan ihlalsiz gider (ölçüldü: ihlal 0, sunucuya rapor 0). Sunucunun CSP'si değişmez; ihlal hata
  bildiricisinde ya da akış düzeneğinde görmezden gelinmez. (c) **Dışarıya bağlantı.** WebView2 kendi yapılandırma hizmetine
  bağlanmayı dener (ön çalışmada görüldü); kabuk bunu belgeli yollarla kapatır, kapatamadığını `docs/operations.md` ilke
  ayarıyla birlikte söyler: kapalı ağdaki kurum, uygulamanın sunucudan başka yere gitmediğini bilmelidir. Yedek yol
  (paketlenmiş arayüz ve Bearer) gerekmedi.
- **T2. Kimlik: web'in çerezli oturumu, WebView2 profilinde.** Sessiz oturum açma tarayıcıdaki gibi Windows'un bölge ayarına
  dayanır (sunucu yerel intranet bölgesindeyse sessizdir); kabuk varsayılan olarak tarayıcı anahtarı vermez. Bölge ayarı
  olmayan kurumlar için isteğe bağlı bir ilke değeri kabuğa izin listesi verdirir (sunucu ve kimlik sağlayıcısı adlarıyla);
  bu anahtar üreticinin desteklediği bir ayar değildir ve her WebView2 ana sürümünde yeniden sınanır. OIDC pencerenin içinde
  döner. Belirteç saklama, `yanki://auth/oidc` ve PKCE M4'te kullanılmaz. Ön çalışma bu kararı **gösteremedi**: geliştirme
  makinesinde https ve dizin yoktur, web uygulaması http üzerinde parola göndermez; gösterilen yalnız kalıcı bir çerezin
  kabuğun profilinde yeniden başlatmayı atlattığıdır. Pencerede gerçek giriş (form, sessiz, OIDC) laboratuvarın işidir
  (K2b) ve o güne kadar açık bir risk olarak durur.
- **T3. Depolama: WebView2 içinde IndexedDB, web'in bağdaştırıcısıyla.** SQLite bağdaştırıcısı yazılmaz.
- **T4. Masaüstü MSI'ı elle yazılmış WiX 6 paketidir** (sunucununkiyle aynı araç ve denetim betiği). İki kapsam (K4);
  `SERVER_URL` kayda yazılır, ilke anahtarı onu ezer (ADMX dosyası depoda), ikisi de yoksa ilk açılışta sorulur; WebView2
  yoksa kurulum açık iletiyle durur (K6); sürüm düşürmeyi reddeder; bildirimin uygulamanın adıyla çıkması için Başlat
  menüsünde uygulama kimliğini taşıyan kısayol yazar.
- **T5. Güncelleyici kabuğun kendi küçük kodudur; Tauri'nin güncelleme eklentisi kullanılmaz.** İnceleme eklentinin PAC ve WPAD
  okumadığını, Authenticode doğrulamadığını ve sürümü imzasız bilgiden aldığını gösterdi. Yol: uygulama `/updates`'ten imzalı
  bildirimi alır (sürüm, paketin SHA-256'sı; güncelleme anahtarıyla imzalı); kabuk imzayı gömülü açık anahtarla doğrular ve
  sürüm kendisininkinden büyük değilse durur; paketi **WebView2'nin kendi ağ yığını** indirir (proxy, PAC ve sertifika deposu
  uygulamanın geri kalanıyla aynı davranır); kabuk indirilen dosyanın özetini ve Authenticode imzasını (beklenen imzalayanla)
  `msiexec`'e verdiği dosyanın kendisinde doğrular, kurar ve yeni sürümü açar. Uzak sayfa kabuğa yalnız "bak" diyebilir; neyin
  kurulacağına imzalar karar verir. Ön çalışma taşımayı gösterdi (açık proxy ve PAC üzerinden; bozuk, yanlış imzalı, başka
  imzalayanlı ve eski sürümlü paket reddedildi) ve dört kural ekledi: (a) paket `/updates` altında **çalıştırılabilir
  uzantısı olmayan bir adla** sunulur (WebView2 `.msi` ve `.exe` indirmesini %100'de bekletip hiç bitirmiyor); kabuk dosyayı
  kurarken adlandırır. (b) Beklenen imzalayan görünen adla değil kimlikle sabitlenir (sertifikanın açık anahtarı ya da parmak
  izi, yenileme için geçiş listesiyle); yalnız gömülü imza kabul edilir. (c) İmzalı bildirim geri gitmeyen bir sıra numarası
  taşır; kabuk kabul ettiği en büyük sırayı saklar ve altını reddeder. Geri çekme bu yüzden imzasız bir silme değil, daha
  büyük sıralı **yeni imzalı bildirimdir** (geri çekilmiş bir sürümün eski bildirimi yeniden oynatılamasın). Bitiş zamanı
  M4'te yoktur (her sürümün bildirimini süresi dolmadan yeniden imzalamayı gerektirirdi); kalan açık yazılıdır: daha büyük
  sırayı henüz görmemiş kabuğa, sunucunun yanıtlarını denetleyen biri eski imzalı bildirimi verebilir (aynı kişi güncellemeyi
  hiç vermeyebilir de); bitiş zamanı M7'nin sıkılaştırma listesindedir. (d) Bildirimi sayfa betiği değil kabuk alır. Kurma ve yeniden açma B bölümüdür.
- **T6. `/updates` ve yayınlama**: masaüstü paketi SQL'de `desktop_releases`'te, imzalı bildirimler (geri çekmeninki
  dahil) sıra numarasıyla ayrı bir tabloda durur ( ince kabuk ~10–15
  MB'tır, bütün düğümler aynı satırı görür, yedeğe girer, paya bağlı değildir). `yanki updates sign | publish | list | withdraw`:
  `sign` anahtarın durduğu yerde çalışır (sunucuda değil) ve imzalı bildirim dosyasını üretir; `publish` ve `withdraw` o
  dosyayı alır. İmza ECDSA P-256'dır (anahtar Windows'un anahtar deposunda ya da bir donanım modülünde durabilir; kabuk küçük
  bir Rust kitaplığıyla doğrular). Bildirim ve paket oturumsuz, salt okunur verilir (iki kez imzalıdır, sürüm bilgisi gizli
  değildir). Kabuk açılışta, sonra altı saatte bir (dağıtılmış) ve sayfa "bak" dediğinde bakar. M4'te tek kanal vardır.
- **T7. Köprü küçük ve sürümlüdür**: bildirim, tepsi sayacı ve görev çubuğu işareti, dış bağlantıyı sistem tarayıcısında açma,
  güncelleme durumu. Dosya sistemi, komut çalıştırma ve dosya bırakma köprüde yoktur: kabuk kendi bırakma işleyicisini
  kapatır, masaüstü web'in bırakma ve dosya seçme yolunu aynen kullanır. Web uygulaması köprü yokken tarayıcı davranışını
  sürdürür. Masaüstü ile aynı kullanıcının tarayıcı sekmesi iki ayrı aygıttır. İndirme: hedefi kabuk seçer ve ilerlemeyi
  kendisi gösterir (WebView2'nin kendi indirme penceresi açılmaz). WebView2'nin dosya türü denetiminin beklettiği türlerde
  (yönetici K7'nin listesini gevşettiyse `.exe` gibi) kabuk kullanıcıya sorar; indirme ne sessizce askıda kalır ne sessizce
  kaydedilir.
- **T8. Yükleme protokolü kendi küçük protokolümüzdür** (tus alınmaz): oturum aç (konuşma, ad, boyut, tür) → numaralı
  parçalar (8 MiB; her parçanın SHA-256'sı başlıkta, sunucu alırken doğrular) → durumu
  sor (alınmış parçalar; doğrunun kaynağı sunucudur) → tamamla. Parçalar paydaki tek geçici dosyaya kendi konumlarına yazılır;
  oturum ve alınan parçalar SQL'dedir (düğümden bağımsız). Ön çalışmanın gösterdiği kurallar: parça yazılır, diske boşaltılır,
  SQL'e kaydedilir, ancak ondan sonra yanıtlanır; **kaydedilmiş parça yeniden yazılmaz**, yinelenen gönderim SQL'den yanıtlanır
  (yarıda ölen bir yazar parçayı bozuk bırakabiliyor); geçici dosyanın hiçbir tutamacı silmeyi paylaşmaz (paylaşırsa yerine alma
  başarılı olur ve geç kalan bir yazma son dosyayı bozar), yerine almadaki paylaşım ihlali "yeniden dene"dir; tamlık dosyanın
  uzunluğundan değil SQL satırlarından okunur. **Tamamlama yinelenebilir ve dosyayı okumaz**: parçaların tamlığını SQL'den
  denetler, son anahtarı yerine almadan önce SQL'e yazar; tamamlanmış oturumda yineleme aynı eki döndürür; dosyayı yerinde
  bulan yineleme satırı bitirir. **İçeriği kanıtlayan, her tamamlamadan sonra (tarama kapalıyken de) çalışan iştir**: dosyayı
  bir kez okur, her parçanın SHA-256'sını SQL'deki kayıtla karşılaştırır, bütünün SHA-256'sını eke yazar ve (tarama açıksa) aynı
  baytları tarayıcıya verir; uyuşmayan parça eki "taranamadı" durumunda bitirir. Oturum 24 saatte düşer; **tamamlanmış ama mesaja bağlanmamış yükleme yedi gün tutulur** (bekleyen
  gönderim çevrimdışı kalabilir); süresi geçmiş başvuru adlı kalıcı hatadır. Kullanıcı başına mesaja bağlanmamış en çok 100 yükleme
  ve 4 GiB olabilir. Paydaki anahtar kullanıcının verdiği adı
  taşımaz. Yükleme ve indirme yalnız HTTP'dir.
- **T9. Önizleme (K12'nin önerilen yanıtıyla)**: gönderen istemci görselin küçük resmini, boyutlarını ve bulanık yer
  tutucusunu üretir; küçük resim dosyasına bağlı ikinci, küçük bir yüklemedir ve ayrıca taranır; önizleme yalnız küçük resim
  temizken verilir. Yer tutucu bayt sınırlı bir dizgidir ve tuvale çizilir (CSP `data:` adresine izin vermez). PDF'in
  uygulama içinde çizimi `m4-web-files`'ın kararıdır: çizici üretim CSP'si altında ihlalsiz çalışıyorsa ve tembel parçası
  sayısal bütçesine sığıyorsa girer; değilse PDF M4'te yalnız iner. Sunucu görsel ve PDF çözmez.
- **T10. Dosya mesajı.** Eki olan mesajın türü `FILE`'dır; gövde isteğe bağlı açıklamadır. Kurallar:
  - *Sıra*: `SendMessage`'ın birinci adımı yalnız biçimi, sayıyı (en çok on) ve "gövde ya da ek var" koşulunu denetler (ek
    yokken boş gövde `INVALID_FRAME` kalır). Yineleme denetimi yinelenen isteğin eklerini, gövdesi gibi, yok sayar. Sahiplik
    (o kullanıcı, o konuşma), tamamlanmışlık, başka mesaja bağlı olmama ve zararlı bulunmamış olma yazma partisinde, konuşma
    kilidi altında denetlenir; ret tek bir adlı kalıcı koddur ve öteki M3 retleri gibi bütçeyi harcar.
  - *Kilit sırası* konuşma → ek, iki yazar için de. Gönderim her ekin durumunu kendi kilidi altında okur ve yayına onu koyar.
    Tarama sonucu önce konuşma satırını kilitler, bağlantıyı ondan sonra okur: bağlıysa yeni `rev` ve `MessageChanged`,
    değilse yalnız ek satırı. Silinmiş mesaja `rev` harcanmaz; silinen mesaj ek taşımaz.
  - *Yayın*: `rev`'i yazan tarama işidir; yayını yayına katılan bir düğüm yapar (yalnız `worker` taşıyan düğüm sonucu, `api`
    düğümlerinin aldığı küçük bir işe devreder). `doctor` hangi düğümün taradığını ve yayınladığını söyler.
  - *Boyut*: eklerin tel üstündeki sınırları sabittir ve çerçeveye sığma hesabına en kötü durum terimi olarak girer; gönderim,
    düzenleme, tepki ve tarama yazımı aynı tek formülle ölçer. Ön çalışmanın sayılarıyla (JSON kodlaması bir emojiyi ve `<`'yi
    birim başına 6 bayta çıkarır; 255 birimlik adlarla on ek M3'ün en kötü mesajının yanına sığmıyor): ad en çok 100 UTF-16
    birimi (istemci daha uzun adı ortasından kısaltır, uzantıyı korur); tür `type/subtype`, en çok 100, yalnız RFC 6838'in
    kısıtlı ad karakterleri, parametresiz; yer tutucu en çok 64, yalnız blurhash alfabesi. Üçü de yükleme oturumu açılırken
    doğrulanır. Terim `64 + n·(256 + 6·ad + tür + yer tutucu)`: on ek için 10.264 bayt, en kötü mesaj 65.168 ≤ 65.536.
  - *Ek alanları*: kimlik, ad, tür, boyut, genişlik, yükseklik (her biri 1–65.535 ya da ikisi de yok), yer tutucu, durum,
    "önizlemesi var".
  - *Depo kuralları* (dalga 1 için): mesaj bir eki ancak dosyası yerine alınmışsa bağlar; tamamlamadan sonraki işin
    yinelenmeyi önleyen anahtarı ekin kimliğidir; mesaj silinince ekleri "silinecek" işaretlenir, içeriği temizlik siler.
  - *Düzenleme*: dosya mesajının açıklaması düzenlenebilir ve boşaltılabilir (boş gövde kuralı yalnız `FILE` türünde gevşer);
    ekler düzenlemeyle değişmez.
  - *Zamanlama*: mesaj tarama bitmeden gönderilir ve "taranıyor" görünür; indirme yalnız temiz dosyadadır. Gönderimden önce
    zararlı bulunmuş ya da süresi geçmiş yükleme gönderimde reddedilir; gönderimden sonraki sonuç yalnız mesajın durumudur.
  - *Eski istemci* dosya mesajını "desteklenmeyen mesaj" görür; açıklamasız dosya mesajının liste satırı ve bildirimi düzey 3
    sekmede boş metinle çıkar. Kabul: T1 gereği böyle bir sekme yalnız yenilenene kadar yaşar.
- **T11. İndirme ve önizleme çerezli, aynı kökenden GET'tir** (imzalı adres mobil için M6'dadır). Her istekte üyelik,
  görünürlük sınırı, mesajın silinmemiş olması ve tarama durumu denetlenir; `Range` desteklenir; önizleme dışındaki her şey ek
  olarak iner (`nosniff`, içerik türü beyaz listeden); ekler değişmez olduğu için özel önbellek başlıklarıyla verilir.
- **T12. İstemci.**
  - Çekirdek yalnız ek alanını ve durumunu taşır (depolama v3; tutulan mesajlar bir kez yeniden çekilir). Bekleyen gönderimin
    kaydı eklerin bütün tanımını taşır; gönderenin kendi satırı onay gelince biçim değiştirmez. Çekirdeğin 35 kB'ı yetmezse 36
    kB'ı ölçümle ben önerir, sahibe bildiririm.
  - **Daha yeni yerel şema**: M4'ten itibaren istemci kendisinden yeni bir depoyu görünce kullanıcıya sorarak siler ve yeniden
    eşitler (bekleyen gönderim varsa söyler). Bugün dağıtılmış M3 kodu bunu yapamaz: M4'ü açmış bir tarayıcı, sunucu M3'e
    döndürülürse yerel veriyi elle silmek zorundadır; işletim belgesi söyler.
  - Yükleme modülü çekirdeğin dışında, tembel yüklenen ayrı bir giriştir ve kendi boyut bütçesi vardır. HTTP dikişi ikili gövde
    ve iptal işareti kazanır; yalnız yükleme girişi kullanır; sahte ve başvuru sunucuları uygular. İlerleme parça başınadır.
  - İlk yükte düğme, pencere düzeyinde bırakmanın sayfayı terk ettirmesini önleyen iki satır ve bırakılanı tembel parçaya
    devreden el durur; gerisi tembeldir. Parça yüklenmeden bırakılan ya da yapıştırılan dosya kaybolmaz.
  - **Bir seçim ya da bırakma bir mesajdır**: en çok on ek (fazlası yüklemeden önce reddedilir); kutudaki metin açıklamadır;
    yükleme seçimle başlar, **mesaj kullanıcı gönderince (Enter) ve bütün yüklemeler bitince sıraya girer** ve o ana kadar
    gönderim sırasını tutmaz (2026-12-06'da düzeltildi: ilk yazımda mesaj yüklemeler bitince kendiliğinden gidiyordu; küçük
    dosya, kullanıcı açıklamasını yazmadan gidiyordu. Ayrıntısı "Bütünleştirme turu ve dalga 2" bölümünde); iptal edilen
    dosya kümeden çıkar; başarısız olan kümeyi yazma alanında yeniden dene / çıkar seçenekleriyle tutar. Yapıştırılan
    görsel adsızdır, ad verilir.
  - Süren yükleme çıkış uyarısında ve sekme devralmada bekleyen iş sayılır; sayfadan ayrılırken sorulur; yenilemeden sonra
    "yükleme iptal oldu, dosyayı yeniden ekleyin" görünür.
  - Görsel satırının yüksekliği mesajla gelen boyutlardan önceden bellidir.
- **T13. AMSI.** Tarama işi `worker` rolündedir; dosya tek arabellek olarak taranır (algılama parça sınırında bölünmesin),
  eşzamanlı tarama ikiyle sınırlıdır (100 MiB'lık tek arabellek ~145 ms'de taranıyor, arabellek kopyalanmıyor; eşlenmiş dosya
  görünümü ya da havuzdan tek yerel arabellek kullanılır, 100 MiB'lık yönetilen dizi değil). **AMSI büyük arabelleği reddetmez:
  sağlayıcıya özgü bir boyutun üstünde taramadan "algılanmadı" der** (ön çalışma: bu Defender yapısında 128 MiB'a kadar tarıyor,
  129 MiB ve üstünü 3–5 ms'de geçiriyor). Bu yüzden: (a) dosya sınırı M4'te 128 MiB'ı aşamaz (politika yazımı reddeder; tarama kapalıyken de, kural tek olsun diye);
  (b) "temiz" yalnız kanıtı olan düğümde verilir: sınama metni, yapılandırılmış en büyük dosya boyutundaki bir arabelleğin
  **sonunda** algılanmıştır; kanıt sağlayıcının kimliği ve sürümüyle saklanır, sağlayıcı değişince yenilenir; geçerli kanıt
  yokken dosyalar "taranmadı" durumunda kalır (K5). Kanıtın kendiliğinden mi yoksa yalnız `doctor` ile mi yenileneceği,
  laboratuvar sınama metninin olay günlüğünde ne bıraktığını gösterdikten sonra (K8) kararlaştırılır.
  Kuyruk: tarama işinin kendi bayatlık süresi ve geri alınması vardır; ölü kutusuna düşen tarama "taranamadı" durumunu `rev`
  ile yazar; tamamlamada kuyruğa ekleme aynı işlemdedir ya da bekleyen ve canlı işi olmayan ekleri bulan bir süpürme vardır.
  Tarayıcı bir arayüzün arkasındadır (testlerde sahte; ölçümde yalnız karar sahtedir, arabellek gerçektir). Sağlayıcının
  varlığı kayıttan okunur, çalıştığı sınama metniyle kanıtlanır (kriter 3); hizmet her açılışta sınama metnini taramaz
  (her açılışta algılama olayı üretmesin).
- **T14. Özellik düzeyi 4 ve kilit.** Sözleşmenin imzaları dalga 0'da donar: `m4-contracts` proto alanlarını, gövdesi 501
  olan uç imzalarını (yükleme, dosya, güncelleme, grup adı), DTO'ları ve eşlik testini, üretilen istemci tiplerini ve
  protokol metnini birlikte getirir; dalga 1 paketleri donmuş imzaların arkasını doldurur ve OpenAPI belgesini değiştirmez.
  M4 akışları onları geçiren paketle gelir; kilit testi düzeyi 4 olan akışı `m4-level4`'e kadar kendiliğinden "dışarıda,
  M4" sayar (dalga 1 paketleri kilide dokunmaz); dalga 1'in sonunda `m4-level4` düzeyi
  iki yanda 4'e çıkarır (`NodeFeatureLevel`, akış koşucusunun desteklediği düzey, istemcinin düzeyi ve kapısı), akışları
  dondurur (liderin kilit commit'i) ve pilot düğümü tek adımda yükseltilir. Dondurulmuş eski akışlar bayt bayt kalır: akış
  sunucusu akışın kendi düzeyini duyurur (ön çalışma M2 akışlarının buna dayanmadığını sınar).
- **T15. `has:file`**: M4'ten önce hiçbir mesajın eki olmadığı için yeniden kurma gerekmez; alan yalnız ekli mesajın
  belgesine yazılır. İkinci dalgada, isteğe bağlı. **2026-12-06'da genişletildi ve M4'e alındı (`m4-search-files`)**:
  ön çalışma, dosya mesajının yalnız açıklamasıyla bulunduğunu, dosya adının dizine girmediğini ve arama sonucunun ek
  bilgisi taşımadığını gösterdi. Karar: ek adları gövdenin kendi alanlarına (kendi kelime ayırma adımıyla, araya konum
  boşluğu konarak) yazılır; süzgeç `has=file` parametresidir (`q` sorgu dili değildir); sonuç ekleri (ad, tür, boyut,
  adda eşleşen aralıklar) taşır; **dizin biçimi 5 olur** (alanlar ve çözümleme değişiyor; düzey 4'te kurulmuş biçim 4
  dizini dosya mesajlarını sessizce kaçırırdı; dağıtılmış kurulum yokken yeniden kurma ucuzdur). Gönderim yoluna yeni iş
  girmez; arama sıcak yoldur, önce/sonra ölçülür (10 milyon mesajda tanılama; kayıtlı ölçüm `m4-measure`'ındır).
- **T16. Devreden sözleşme işleri.** Kanal adı tekilliği: oluşturmada ve yeniden adlandırmada; liste sıralamasının kullandığı
  katlanmış adla; takım başına sıraya sokulmuş; yanıt 409 `conflict` (hata tablosunda yeni satır); çağıranın göremediği özel
  kanalla çakışma serbest kalır (o kanalın varlığı sızmaz) ve var olan çiftlere dokunulmaz. M3'ün "görülemeyen özel kanalın adı
  sunucu kuralıyla kapanır" cümlesi buna göre düzeltilir: o durum bilerek açık bırakılmıştır. Grup adını değiştirme ucu.
  `/sync` satırında katılma anı (izdüşüm; önce/sonra ölçülür). Liste satırının saati ve işareti: bütçe ölçülünce, isteğe bağlı.
- **T17. Sınama altyapısı ürün değildir**: sınama proxy'si ve kök sertifikası depodaki araç ve betiklerdir; kurulmaz,
  tatbikatta çalıştırılır ve kaldırılır. Üç üretim ürünü kuralı değişmez.
- **T18. Masaüstünün uçtan uca sınaması** WebView2'ye hata ayıklama kapısından bağlanan Playwright iledir (belgelidir; sürücü
  indirilmez); web akışlarının bir alt kümesi ve yükleme kesintisi akışı masaüstünde de koşar. Ön çalışma gösterdi: bağlanma ve
  akış sürme çalışır; Playwright bağlanınca indirmeleri kendi üstüne alır (düzenek geri vermelidir); DevTools'un çevrimdışı
  kipi açık WebSocket'i kesmez, gerçek kesinti istemcinin trafiğinin geçtiği proxy'nin kesilmesidir (§6).

## 4. İş paketleri

Yönetim M3'teki gibidir: lider planlar ve birleştirir; Opus ajanları yazar, bağımsız bir Opus okuyucusu inceler, tek düzeltme
turu; her paket kendi çalışma ağacında; sıcak yol ölçümsüz değişmez; testler yalnız bir gerilemenin fark edilmeyeceği yerde.

### Dalga 0: ön çalışma, sözleşme, şema
| Paket | Hedef | Alan |
|---|---|---|
| `m4-desktop-spike` | **A (bu makinede, kurmadan)**: sunucu kökeninden yüklenen pencere ve köprü; takma ad ve kısa adla verilen adresin `PublicUrl`'e inmesi ve köprünün yalnız orada yanıt vermesi; CSP'de ihlalsiz köprü; kimlik sağlayıcısına gidişte köprünün kaybolması; bırakmanın web'in yoluna ulaşması; indirmenin (ek olarak, `Range`) kaydedilmesi; güncelleme paketinin WebView2 yığınıyla indirilmesi; Playwright'ın bağlanması ve ağı kesmesi; açılış süresi. **B (kurulum ister: CI koşucusu ya da laboratuvar)**: elle yazılmış MSI ile güncelleme ve yeniden açılma, bildirimin uygulamanın adıyla çıkması, özel CA ve erişilemeyen iptal listesiyle indirme, alan üyesi makinede sessiz oturum (bölge ayarıyla ve anahtarla; ADFS turu dahil), alan dışında kimlik penceresi çıkmaması. Çıktı: `docs/spike-desktop.md`, T1–T5 ve T18 için git / gitme | atılır dal; yalnız belge birleşir |
| `m4-files-spike` | Sunucu olguları: tek 100 MB arabellekle AMSI (kabul, süre, bellek, iki eşzamanlı; sağlayıcı yokken ne döndüğü; K8'e bağlı), iki sürecin aynı geçici dosyanın farklı aralıklarına yazması ve yerine alma (yerel klasörde; SMB ve DFS laboratuvarda), tamamlamada 100 MB'ın özetinin süresi, on ekli en kötü mesajın kodlanmış boyutu | atılır dal; sayılar `m4-contracts`'a |
| `m4-contracts` | T10, T14 ve T16'nın sözleşmesi: proto, 501 gövdeli uç imzaları, DTO'lar ve eşlik testi, hata kodları, sınırlar ve çerçeve formülü, üretilen tipler, `docs/protocol.md`; ikili gövde için akış biçimi ya da yüklemelerin akış dışında sınanması kararı; kilit commit'i | `api/**`, `docs/protocol.md`, `Yanki.Server/Endpoints` (imzalar), `Yanki.Core` DTO'ları, `clients/packages/core/src/api/gen`, iki koşucu |
| `m4-files-store` | `IBlobStore` ve pay uygulaması; `Yanki:Files` ayarları; **M4'ün tek göçü** (dosya şemasının tamamı: yükleme oturumu ve parçaları, yer tutucu, küçük resmin dosyasına bağı ve ayrı tarama durumu, konuşma kimliği; ayrıca `desktop_releases`, tek satırlık dosya politikası ve tarama kuyruğunun gerektirdiği sütunlar; dalga 1 paketleri göç eklemez); politikayı önbellekle okuyan parça; `doctor` pay denetimi; hazır olma kuralı (kriter 10) | `Yanki.Files`, `Yanki.Data`, `Diagnostics` |
| `m4-lab-carryover` | K2a'nın beş denetimi, laboratuvarın sınama düğümünde; kayıt | laboratuvar; `docs/m4-measurements.md` |

### Dalga 1: sunucu, çekirdek, kabuk
| Paket | Hedef | Alan |
|---|---|---|
| `m4-files-upload` | Oturum, parça, durum, yinelenebilir tamamlama, iptal; akışla yazma, uç başına gövde sınırı; iki düğümlü bütünleştirme testi (kriter 2) | `Endpoints/Files`, `Yanki.Files` |
| `m4-files-message` | Dosya mesajının yazma ve okuma yolu (T10'un sıra, kilit ve silme kuralları); bağlantı açılışında duyurulan iki dosya sınırı (politikadan, önbellekle); dört okumanın önce/sonra ölçümü | `Yanki.Data/Chat`, `Yanki.Realtime/Hub` |
| `m4-files-scan` | AMSI sarmalayıcısı, tarama işi ve kuyruk kuralları (T13), sonucun `rev` ile yazılması ve yayına devri, sahte tarayıcı, ölçüler, `doctor` AMSI denetimi | `Yanki.Files/Scanning`, iş kuyruğu |
| `m4-files-download` | İndirme ve önizleme uçları, T11'in denetimleri ve başlıkları | `Endpoints/Files` |
| `m4-files-sweeper` | `worker` rolünde temizlik, dört durum: silinen mesajın blobu; yedi günü geçmiş bağlanmamış yükleme; satırı yazılmadan yerine alınmış dosya; silinemeyen zararlı dosya. Sıra: önce blob, sonra satır; pay G/Ç'si silme işleminin dışında. Silinen mesajın içeriği hemen değil, ayarlanır bir bekleme süresinden sonra silinir (varsayılan 7 gün; yedek aralığından uzun olmalı): eski bir veritabanı yedeğine dönüldüğünde geri gelen mesajın dosyası payda kalmış olsun; `docs/operations.md` bunu ve silinen içeriğin o süre boyunca payda durduğunu söyler | `Yanki.Files`, `Yanki.Data` |
| `m4-client-core-files` | Ek alanı, depolama v3 ve daha yeni depo kuralı, yükleme girişi ve dikişi, sıra ile bütünleşme (T12), sahte ve başvuru sunucuları, yakınsama komutları | `clients/packages/core`, `storage-idb`, `test-utils` |
| `m4-desktop-shell` | Kabuk ve köprü (T1, T2, T7), ilk kurulum ve ulaşılamıyor sayfaları | `clients/apps/desktop` |
| `m4-updates-server` | Yayınlama ve imzalama komutları (`sign` sunucu dışında çalışır), imzalı bildirim ve sıra kuralı, `/updates` (`desktop_releases` tablosu dalga 0'ın göçündedir) | `Yanki.Server`, `Yanki.Data` |
| `m4-contract-list` | T16'nın üç işinin uygulaması, `/sync` ölçümüyle | `Yanki.Data/Teams`, `Yanki.Data/Chat`, çekirdek |
| `m4-files-integration` | Dokuz paket birleşince: kayıt çağrıları, ortak ölçü ve olay listeleri, paketler arası kurallar, M4 akışlarının iki koşucuda koşması ("Dalga 1'in durumu") | `Modules.cs`, dosya modülünün kaydı, ortak Core listeleri |
| `m4-level4` | T14'ün son adımı; lider sıralar | iki yandaki düzey sabitleri, kilit |

### Dalga 2: arayüz, paketleme, güncelleme
| Paket | Hedef | Alan |
|---|---|---|
| `m4-web-files` | Yazma alanı ve zaman çizelgesi (T9, T12), küçük resmin istemcide üretimi (yön bilgisine uyan boyutlar), PDF kararı ve bütçesi, liste / etkinlik / bildirim metinleri, iki dil, kriter 9'un akışları | `clients/apps/web/src/features`, `e2e` |
| `m4-desktop-msi` | WiX paketi (T4), imzalama betiği (deneme sertifikası), çıkarma denetimi | `deploy/desktop` |
| `m4-desktop-update` | Güncelleyici (T5), güncelleme arayüzü, güncelleme turu betiği (olumlu ve üç olumsuz durum); bildirimi ve paketi indirmenin, köken doğrulamasının dayandığı deneysel DevTools yöntemine bağlı olmayan ikinci yolu | `clients/apps/desktop`, betikler |
| `m4-desktop-e2e` | WebView2'de akışlar ve yükleme kesintisi akışı (deneme derlemesiyle; kendi vekilini kullanan koşular kabuğun deneme anahtarını verir); ilk kurulum sayfası senaryosu; masaüstü ölçüm aracı (açılış, bellek) | `clients/apps/web/e2e`, `clients/tools` |
| `m4-admin-files` | Dosya politikası ekranı ve ucu, dosya ölçüleri, zararlı ve taranamayanların listesi; denetim görünümünde kullanıcısı olmayan satırın (güncelleme yayını) hesap adıyla gösterilmesi | `Endpoints/Admin`, web admin |
| `m4-ci-desktop` | Rust, Tauri ve MSI işi; koşucuda güncelleme turu; çekme isteklerinde gizli anahtar yok; etiket dışında paket yüklenmez | `.github/workflows` |
| `m4-notices` | Bildirim üreticisinin Rust paketlerini kapsaması, ilk masaüstü MSI'ından önce | `scripts` |
| `m4-search-files` | Dosya adıyla arama, `has=file` süzgeci, sonuçta ek bilgisi ve sonuç satırı, dizin biçimi 5 (T15; isteğe bağlı `m4-search-has-file`'ın genişletilmişi, 2026-12-06'da alındı) | `Yanki.Search`, `Yanki.Data/Search`, arama ucu ve ağ mesajları, çekirdek ve web arama |
| M4'te yapılmaz | `m4-avatars` (kaynağı dizin mi yükleme mi, sahiple konuşulacak), `m4-list-row` (karar verildiğinde ilk yükte yer yoktu; yer açıldıktan sonra da M4'ün kapsamına alınmadı) | — |

### Dalga 3: kanıt
| Paket | Hedef |
|---|---|
| `m4-measure` | Kriterin 2 (tarayıcı ayakları), 7 ve 8. satırları; yük aracına yükleme kipi; M4 göçünün büyük veritabanındaki süresi (üyelik dizininin yeniden kurulması); 500 dosya mesajlık yakalama okuması; kayıt |
| `m4-lab` | Laboratuvar penceresi (K2b): kriterin 5 (laboratuvar ayağı) ve 6. satırları, gerçek pay, gerçek AMSI; kayıt |
| kapanış denetimi | Kriterin on iki satırı bağımsız okuyuculara, depodaki kanıta karşı |

### Dalga 1'in durumu ve liderin kararları
- `m4-client-core-files` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). Kararlar: (a) **çekirdek bütçesi 35
  kB'tan 36 kB'a çıktı** (T12'nin öngördüğü durum; ölçülen 35,53 kB: ek alanı ve dosya gönderim kuralları ~0,5 kB, grup
  adı, katılma anı, daha yeni depo yolu ve bekleyen iş kancası ~0,2 kB; yükleme yolunun kendisi ayrı, tembel giriştir:
  6,56 kB, bütçesi 7 kB); web'in ilk yükü değişmedi (248,07 / 250 kB) ve o bütçe aynen durur; sahibe bildirildi. (b)
  Dosya mesajı bir dizinin yanıtı olabilir ve açıklamasında bahsetme taşıyabilir: çekirdek ikisini de taşır, `m4-web-files`
  yazma alanı nerede açıksa orada dosya ekletir. (c) **M4 akışları**: her sunucu paketi kendi alanının akışını getirir
  (düzey 4, kilit kendiliğinden dışarıda sayar); akışlardaki ham yükleme adımları istemci koşucusu için "yalnız sunucu"
  adımlarıdır (istemcinin yükleme yolu kendi testleriyle, başvuru sunucusuna karşı sabitlenir: kesinti üç yerde, parça
  yinelenmeden); `m4-level4` bütün M4 akışlarını iki koşucuda (SQL'li düğüm ve başvuru sunucusu) birlikte koşturur, farkı
  kapatır ve dondurur. Birleşmeden sonraki doğrulama bir web akışını düşürdü (depolama yükseltmesi akışı "yeni sürüm"ü sabit
  bir yerel sürüm numarasıyla taklit ediyordu; şema 3'e çıkınca o numara güncel sürüm oldu): akış düzeltildi, paketlerin
  denetim listesine web'in uçtan uca akışları ve boyut denetimi eklendi.
- `m4-files-sweeper` birleşti (2026-12-06; aynı sırayla; sunucuya henüz bağlı değil). Okuyucusu kardeş paketlerin çalışma
  ağaçlarını okuyup paralel yazılan paketlerin ayrıştığı yerleri buldu. Kararlar: (a) **silinecek diye işaretlenmiş ek
  bağlanamaz** (bağlama kuralı "işaretlenmemiş" koşulunu da taşır); (b) **yüklemenin iptali satırı silmez, işaretler**;
  içeriği sonra satırı temizlik kaldırır (bağlanmamış satırda bekleme süresi yoktur); (c) dosyası ne satır ne açık oturum
  olarak duran küçük resmin tamamlanması reddedilir; (d) **hiçbir satırın adlandırmadığı son dosya sayılır, silinmez**
  (yalnız iptal edilmiş oturumu üzerinden silinir): böyle bir dosya eski bir veritabanı yedeğinden, paya bağlanmış yanlış
  veritabanından ya da elle silinmiş satırdan gelir ve son ikisinde doğru veritabanı ona hâlâ başvurur; yöneticinin
  silme komutu M4'te yoktur. Paket satırındaki "satırı yazılmadan yerine alınmış dosya" durumu buna göre okunur.
- `m4-updates-server` birleşti (2026-12-06). Kararlar: düğüm, masaüstlerinin güvendiği anahtar
  kimliklerini bilir (`Yanki:Updates:TrustedKeyIds`; `publish` ve `withdraw` listede olmayan anahtarı, liste boşsa hepsini
  reddeder: yanlış anahtarla yayın sürüm numarasını boşa harcar); yayın ve geri çekme denetim günlüğüne komutu çalıştıran
  Windows hesabıyla yazılır. Paket ucu sunulan sürümü düğüm başına önbellekten, öteki yayımlanmış sürümleri iki eşzamanlı
  akışla verir (fazlası 503): oturumsuz biri düğüme paketleri yeniden okutamaz, yavaş indirmeler sohbetin bağlantı
  havuzunu tutamaz. İşletim belgesindeki bölümü 15'tir.
- `m4-files-download` birleşti (2026-12-06; kayıt gerektirmez, uçlar canlıdır ama düzey 4 kapalıyken hiçbir istemci
  ek göremez). Bütünleştirme turuna kalan kararlar: dosya adındaki Unicode biçim karakterleri (yön değiştirenler)
  `filename*` içinde "_" olur; taranamamış dosyanın önizlemesi verilmez; taranmamış küçük resim K5'e dosya gibi uyar.
- `m4-files-scan` birleşti (2026-12-06; sunucuya henüz bağlı değil). Kararlar (T13'e ek): (a) **tarayıcı kanıtının en uzun
  ömrü vardır** (`Yanki:Files:ScannerProofMaxAgeDays`, varsayılan 30 gün; bitişten yedi gün önce `doctor` ve günlük
  uyarır); (b) **sağlayıcı yalnız Defender ise Defender'ın kendi durumu da okunur** (salt okunur; gerçek zamanlı koruma
  kapalıysa ya da Defender edilgen kipteyse kanıt geçersiz sayılır, dosyalar "taranmadı" biter); durum okunamıyorsa
  kanıt geçerli kalır ve `doctor` uyarır (okuyamamak Defender'ın kapalı olduğunu göstermez; okuma hakkı olmayan her
  düğümü kalıcı "taranmadı"ya düşürmek daha kötüdür); (c) kanıtın kendiliğinden yenilenmesi **yapılmadı**: yenileme
  operatörün komutudur, karar laboratuvardan sonra yeniden okunur. Laboratuvar listesine eklenenler: hizmet hesabının
  Defender durumunu okuyabilmesi, edilgen kipte AMSI'nin yanıtı.
- `m4-files-message` birleşti (2026-12-06; sunucuya henüz bağlı değil; sıcak yola dokunan tek paket). Karar: **tarama
  sonucunun duyuru işi, sonucun yazıldığı işlemin içinde yazılır**; sonucu yazıp duyuramadan duran düğüm duyuruyu
  kaybetmez (okuyucunun bulduğu açık). Eksiz mesaj M3'ün sorgularını aynen çalıştırır; tanı amaçlı önce/sonra (iki
  milyon mesajlık veritabanı, tek bağlantı, paylaşılan makine): metin gönderimi 0,33–0,51 / 0,40–0,52 ms, `/sync`
  0,37–0,41 / 0,36–0,41 ms, geçmiş sayfası 0,42–0,44 / 0,44–0,50 ms, 500 mesajlık yakalama 2,80–3,40 / 2,88–3,81 ms.
  Yük altındaki ölçüm ve 500 dosya mesajlık yakalama okuması `m4-measure`'ındır (ölçüm kodu dalda hazır).
- `m4-contract-list` birleşti (2026-12-06). Karar (T16'ya ek): `/sync` satırına `joinedAt` eklemek üyelik başına bir
  anahtar araması getiriyordu (4,49 milyon üyelikte tanı ölçümü: mantıksal okuma +%67, işlemci +%50; plan kararlılığı
  testi de düşüyordu); **`IX_conversation_members_user_id` dizininin INCLUDE listesine `joined_at` eklendi**, M4'ün tek
  göçünün içinde (göç hiçbir kalıcı veritabanına uygulanmamıştı). Okuma eski bedeline döndü (ağır kullanıcıda 107.559
  mantıksal okuma, değişmeyen sınır 186.042). Göç büyük tablo göçleri listesindedir: 100.000 üyelik satırının üstünde
  düğüm onu açılışta uygulamaz, `yanki migrate` ister; süresini büyük veritabanında `m4-measure` kaydeder. Kanal adı
  çakışmasında (409) oluşturma kovası geri verilir, yeniden adlandırmada yönetim kovası harcanmış kalır (protokolün iki
  kovası böyle sayar).
- `m4-files-upload` birleşti (2026-12-06; kayıt gerektirmez). Kararlar (T8'e ek): (a) iptal önce işaretler, sonra
  içeriği, en son satırı siler (yukarıdaki kural uygulandı); (b) dosyası ne canlı satır ne açık oturum olan küçük resmin
  tamamlanması 404'tür; (c) **bilinen sınır**: aynı kaydedilmemiş parçanın iki düğümden aynı anda farklı baytlarla
  gönderilmesi sıraya sokulmaz (depo sözleşmesine aralık kilidi eklenmedi): bizim istemcimiz yinelemede baytları
  değiştirmez, sonuç güvenlidir (dosya "taranamadı" biter, asla "temiz" olmaz); (d) bitmiş bir yüklemeye gönderilen
  parça, özeti ne olursa olsun 204 alır (durum ucuyla aynı şeyi söyler). (c) ve (d) düzey 4 dondurulurken protokole
  yazılır.
- `m4-desktop-shell` birleşti (2026-12-06; dalga 1'in dokuzuncu ve son paketi). Kararlar (T1'e ek): (a) kabuk vekil
  sunucu çözümünü Windows'a bıraktıran WebView2 anahtarını **varsayılan olarak kullanır** (otomatik vekil algılaması açık
  makinelerde her açılışta yaklaşık bir saniyelik beklemeyi kaldırır; üretici bu anahtarları üretim için önermez;
  anahtar ileride kalkarsa sonuç o beklemenin dönmesidir, bozulma değil) *(2026-12-13, lider: bu cümle anahtarın
  kalkmasını tartmıştı, çalışmamasını değil; laboratuvarda anahtar açıkken sayfa hiç yüklenmedi, kayıt 14.2; karar
  "`m4-lab-desktop2` birleşti" girdisindedir: kabuk anahtarsız yeniden kurulur)* ve operatör onu makine politikasıyla
  kapatabilir (`UseSystemProxyResolver` = 0); PAC ve WPAD, anahtar açık ve kapalı, laboratuvarda sınanır; (b)
  **kullanıcının tıkladığı bağlantı kabukta tüketilmez** (tek kullanımlık bağlantı sistem tarayıcısına kullanılmamış
  ulaşır): ölçüldü (mesajdaki bağlantının beş açılış yolunda da kabuktan o adrese giden istek 0, sistem tarayıcısına
  devir bir kez) ve senaryoyla sabitlendi; T1 (a)'nın "ileri gitmez" sözü belge içindir:
  sayfanın kendi başlattığı gezinmede WebView2 o tek isteği göndermiş olabilir; (c) bilinen ve kabul edilen: sabitlenmiş
  sayfa Tauri'nin pencere olaylarını dinleyebilir; köken doğrulaması deneysel sayılan bir DevTools yöntemine dayanır ve o
  yoksa köprüyü vermez; (d) bu yüzden **güncelleyicinin indirmesi o yönteme bağlı olmayan ikinci bir yola sahip olur**
  (`m4-desktop-update`): kendini güncelleyemeyen kabuk güncellemeyle onarılamaz. İşletim belgesindeki bölümü 16'dır.
- **Karar turlarında tam test koşulmaz** (2026-12-06): paketlerin tam koşuları tek sırada birbirini bekliyordu; karar
  turu derler ve hedefli testleri koşar, birleşmeden sonra `main`'i lider bütün olarak doğrular.
- **Dokuz paketin hepsi `main`'de** (2026-12-06 00:10Z doğrulaması): istemci zinciri, web'in 37 akışı, 0 uyarılı
  derleme ve .NET testleri geçti (ilk yük 248,35 / 250 kB); kalan tek test, çöp toplayıcıya bağlı çalışma zamanı
  testidir (aynı koşunun kendi birim adımında ve tek başına yinelendiğinde geçti; dördüncü görülüşü): kalıcı çözümü
  bütünleştirme turunun işidir, beklentisi gevşetilmez.

### Dalga 2'nin başlangıcı (2026-12-06)
Bütünleştirme turuna bağlı olmayan üç paket onunla aynı anda yazılıyor: `m4-desktop-msi`, `m4-desktop-update`,
`m4-notices`. Kurulum paketi ile güncelleyici birbirine şu üç cümleyle bağlanır (ikisinin görevinde de aynen yazılıdır;
T4 ve T5'e ek):
- Kurulum nereye kurduğunu yazar: `SOFTWARE\Yanki\Desktop` altında `InstallDir`, makineye kurulumda HKLM'de, kullanıcıya
  kurulumda HKCU'da. Kabuk kendi dosyasının hangisinin içinde olduğuna bakar: HKCU'daki klasörde ise kendini günceller,
  HKLM'dekinde ise yalnız "yeni sürüm var" der (K4), ikisinde de değilse (geliştirici çalıştırması) hiçbir şey yapmaz.
- Güncelleme aynı paketin yeniden çalıştırılmasıdır (`msiexec /i <dosya> /qn /norestart RELAUNCH=1`), yalnız kullanıcıya
  kurulumda; paket, eski süreç henüz kapanırken de dosyaları değiştirebilmelidir.
- `RELAUNCH=1` verildiğinde paket kurulum bitince uygulamayı `--after-update` ile açar; verilmediğinde hiçbir şey açmaz.

Bu makinede hiçbiri kurulmaz, `msiexec` hiçbir biçimde çalıştırılmaz, imzalama yapılmaz (K13, K3): paket derlenir ve
okunarak denetlenir, güncelleyici deneme derlemesinde sahte kurucuyla koşar; gerçek kurulum, imzalama ve güncelleme
turunun son adımı tek kullanımlık CI koşucusunun (`m4-ci-desktop`) ve laboratuvarın işidir. Beklenen imzalayan kimlikleri
derleme zamanı değerleridir; kimliği olmayan derleme hiçbir zaman kurmaz, yalnız "yeni sürüm var" der.

### Bütünleştirme turu ve dalga 2'nin ilk üç paketi: durum ve liderin kararları (2026-12-06)
- `m4-files-integration` birleşti. Dosya hizmetleri sunucuya bağlıdır (tarama işi ve temizlik `worker`, yayın işi ve
  uçlar `api` düğümünde); düğüm dosya hizmetlerini açılışta çözer, eksik kayıt ilk dosyada değil açılışta durdurur.
  Kararlar: (a) **bir sonuç olağan durumda bir kez yayınlanır**: doğrudan yayın hızlı yoldur (alıcı "temiz"i tarama
  biter bitmez görür), sonucun işleminde yazılan iş güvencedir; doğrudan yayın başarılı olunca iş anahtarıyla
  tamamlanır (kuyruğa bir ek yöntem); yalnız `worker` taşıyan düğümün yolu değişmez; (b) **"önizlemesi var"ın anlamı**:
  dosyanın ne zararlı ne taranamadı durumunda bir küçük resmi vardır ve dosya taranamadı değildir; önizleme ucu onu
  dosyanın indirmesiyle aynı kurala göre verir (taranmamış küçük resim yalnız politika izin verirken, her istekte);
  istemci isteyip istemeyeceğine ekin durumu ve bağlantıda duyurulan politika değeriyle karar verir, önizleme ucunun
  404'ünü o görünüm için kesin sayar; bayrak sonuç anında 0 yazılmaz ki yönetici izni sonradan açınca eski mesajların
  önizlemeleri de gelsin; (c) taranamayan dosyanın önizlemesi yoktur; indirme adındaki Unicode biçim karakterleri "_"
  olur. Protokolün sekiz cümlesi bu kararlara göre `m4-level4`'te düzeltilir. Çöp toplayıcıya bağlı çalışma zamanı
  testinin nedeni bulundu (koşut bir testin engelleyen toplaması onunki sanılıyordu); test kendi koleksiyonunda tek
  başına koşar, beklentisi değişmedi. Tanı ölçümü: 100 MiB'lık dosya ilk parçadan alıcıda "temiz"e 1,06–1,27 sn.
- `m4-notices` birleşti. Bildirim dosyası masaüstüne giren Rust paketlerini kapsar (Windows hedefinde 269, öteki
  hedeflerin 190'ı ayrı tabloda); denetim kabuğun kilit ve bildirim dosyalarının parmak izine bakar. Kararlar: (a)
  **"karar bekliyor" yalnız sahibin karar vermesi gerekeni tutar** (dağıtılan programa giren ve ya lisansı açıkça
  serbest olmayan ya da başka koşullu parça getiren paket; üç ekosistemde tek kural; yalnız derlemede kullanılan paket
  listelenir ama beklemez); (b) Rust standart kitaplığının bildirimleri, uygulamayı derleyen araç zincirinin kendi
  dosyası olarak kurulumla gelir (depoda araç zinciri sabitlenmez; CI kendi sürümünü sabitler). Bekleyen beş kalem
  sahibe önerilerle sunuldu (yalnız sürüm etiketini tutar).
- `m4-desktop-msi` birleşti (işletim belgesi bölüm 17). Tek paket iki kurulum türünü taşır (kullanıcıya kurulum
  varsayılan, `ALLUSERS=1` makineye). Kararlar: (a) **iki tür aynı makinede desteklenmez**: paketin tek ürün kimliği
  vardır ve Windows Installer bir ürünü kurulduğu bağlamda tutar; kullanıcı kopyasının güncellemesi makine ürününün
  bakımına düşer ve hiçbir şey kurmaz; BT makineye geçmeden önce kullanıcı kopyalarını kaldırır; (b) kaldırmanın
  bıraktığı "oturum açılınca başlat" değeri belgelendiği gibi kabul edilir.
- `m4-desktop-update` birleşti (işletim belgesi 15.7). Kararlar (T5'e ek): (a) makinede makine kurulumu varken
  kullanıcı kopyası kendini güncellemez, yalnız "yeni sürüm var" der; (b) sürümü değiştirmeyen deneme o sürüm için
  kullanıcı istemeden yinelenmez; kullanıcı tepsi menüsünden günde bir kez yeniden deneyebilir (sayfaya yeni komut
  yok); (c) kabuk başlattığı kurucuyu beş saniye izler: kurulum başlayamadıysa kapanmaz (başka kurulum sürüyorsa paketi
  saklar ve en erken on beş dakika sonra yeniden dener; başka bir kodda "kurulamadı" der); (d) devirden hemen önce
  bildirime yeniden bakılır (indirilip bekleyen sürüm o arada geri çekildiyse kurulmaz); (e) imzalayanı yüzünden
  reddedilen paket bir daha indirilmez. İkinci indirme yolu WinHTTP'dir.
- **`main`'in doğrulaması artık kabuğun Rust denetimlerini de koşar** (biçim, uyarılar hata sayılarak denetim, deneme
  özelliğiyle ve onsuz testler). Son doğrulama: 2026-12-06 01:40Z, bu dört paketle birlikte, kalan yok (1.847 .NET
  testi, web 37 akış, Rust 55 test, ilk yük 248,38 / 250 kB).
- **CI koşucusunu ve laboratuvarı bekleyenler** (bu makinede bilerek yapılmadı): kurulum paketinin provası (kur,
  güncelle, sürüm düşürmeyi reddet, onar, adres değiştir, kaldır; iki tür; karışık durum), deneme sertifikasıyla
  imzalama, gerçek güncelleme turu (kurucunun kabuğun açık tuttuğu dosyayı okuyabilmesi, yeniden açılış, beş saniyelik
  izlemenin gerçek kodları yakalaması), standart hesapla yükseltme istemeden kullanıcıya kurulum, PAC ve WPAD (vekil
  çözümleyici anahtarı açık ve kapalı; ikinci indirme yolu; kimlik soran vekil).
- `m4-level4` birleşti; **dalga 1 bitti**. Sunucu ve istemci düzey 4 duyurur; düzey 3 bağlantı M3'ün çerçevelerini
  alır. Kararlar (T14'e ek): (a) **M3'ten M4'e kademeli yükseltme yoktur, tek bakım penceresi vardır** (v1'e kadar bir
  kümede tek sürüm kuralı; düzeyi 4 olan düğüm daha düşük düzeyli eşi reddeder; işletim belgesi §6); (b) protokolün
  sekiz cümlesi ve iptalin küçük resimlere etkisi birleşmiş koda göre düzeltildi, başvuru sunucusu aynı kurallara
  çekildi; (c) akışlara dosya politikasını değiştiren bir sunucu eylemi eklendi ve önizleme kuralı politikanın iki
  değeri altında iki koşucuda aynı akışla sabitlendi; (d) **akış dondurmak açık bir adımdır**: kilit güncellemesi yalnız
  listelenmiş girdilerin özetlerini yeniler, yeni akışı ikinci bir anahtar dondurur (CLAUDE.md). Kilit commit'i altı M4
  akışını dondurdu (2026-12-06). Web, dosya arayüzü gelene kadar dosya mesajını var olan "desteklenmeyen" satırıyla
  gösterir.
- `m4-admin-files` birleşti (işletim belgesi 13.8). Kararlar, yönetici dosya uçlarının sözleşmesi değiştirilerek:
  (a) **listeler yöneticiye kimin kiminle konuştuğunu göstermez** (M3'ün kuralı: yönetici konuşmayı ve mesajı göremez):
  zararlı listesi gönderen, zaman, tür, boyut ve SHA-256 taşır; taranamayan ve taranmamış listeleri yalnız zaman, tür,
  boyut, neden ve düğüm; hiçbir listede konuşma ya da mesaj kimliği, hiçbir satırda kaldırma yoktur; dosya adı
  okunmaz; (b) yeni okuma: her `worker` düğümünün tarayıcı kanıtı (var mı, hangi sağlayıcı ve boyut için, ne zamana
  kadar, geçerli sınırı karşılıyor mu); (c) politika yazımı dayandığı sürümü söyler, bayat yazım 409 ve saklanan
  politikayla reddedilir (yazımın kendi kilidi altında). Zararlı dosyanın denetim satırı da aynı kurala çekildi (küçük
  bir düzeltme paketiyle): gönderen, yükleme anı, tür, boyut, SHA-256, tarayıcının dediği ve düğüm durur; konuşma ve
  mesaj kimliği yoktur; satırın hedefi ekin kimliğidir, zararlı listesindeki satırla onunla eşleşir.
- **Politika değişikliğinin erişimi** (düzeltme paketinin okuması; belgeler buna göre düzeltildi): düğüm politikayı en
  çok 30 sn'lik önbellekten okur (yükleme açılışı, indirme, tarama); bağlantıda duyurulan değerler en çok 60 sn
  eskidir; **açık bağlantı kendisine duyurulan değerleri ömrü boyunca tutar**. Sonucu: sınır yükseltilince istemci
  yeniden bağlanana kadar (saatler sürebilir) büyük dosyayı sunucuya sormadan reddeder. Karar (`m4-web-files`'ın karar
  turunda uygulandı; `docs/protocol.md` "Düzey 4 (T14)" ve "İndirme ve önizleme (T11)", **Deneme**): istemci yalnız hiçbir
  zaman kabul edilemeyecek dosyayı (128 MiB tavanının üstü) kendi başına reddeder; duyurulan sınırın üstündeki dosyada
  yükleme açılışını sunucuya sorar (dosyadan bayt gitmez) ve sunucunun yanıtına uyar; taranmamış dosyada duyurulan politika
  yasaklıyorsa istemci kendiliğinden hiçbir şey istemez (önizleme de), kullanıcıya tek bir "İndirmeyi dene" eylemi sunar:
  tek baytlık bir aralık isteği sunucuya sorar, izin varsa indirme başlar, yoksa nedeni söylenir. Açık bağlantılara
  politika değişikliğini duyuran bir çerçeve M4'te eklenmez (tel sözleşmesi dondu; M7'nin izleme listesinde). Duyuru eski
  olabileceği için metinler de buna göredir: istemcinin kendi reddi bağlantının bildiği sınırı (tavanı aşmadan) söyler;
  sunucunun reddinde dosya bilinen sınırın üstündeyse "izin verilenden büyük (bilinen sınır …)", altındaysa iki olası
  neden birlikte söylenir (gönderilmemiş yüklemeler sınırda ya da dosya bugünkü sınırdan büyük).
- `m4-ci-desktop` birleşti: masaüstü işleri kendi iş dosyasındadır (`desktop.yml`, kendi eşzamanlılık grubu; `ci.yml`
  değişmedi). Denetim işi masaüstüne dokunan çekme isteklerinde ve gönderimlerde; kurulum işi masaüstüne dokunan
  gönderimlerde, sürüm etiketlerinde, elle ve haftada bir koşar. Kararlar: (a) **çıkış kriterinin 5. satırı koşucuda
  bütünüyle gösterilir** (*düzeltme, 2026-12-10, kapanış denetimi:* "bütünüyle" fazlaydı. Tur koşucuda yükseltilmiş bir
  süreçte koşar; standart hesabın yükseltme istemi olmadan güncellemesi, donanımda duran gerçek imza anahtarı ve
  `docs/operations.md` 17.8'in "Gösterilmeyenler" listesindeki öbürleri koşucuda gösterilmez; bölüm numarası 2026-12-13'te düzeltildi): A sürümü koşucunun kullanıcısına kurulur, B sürümünün bildirimini ürünün kendi komutu
  Windows'un tuttuğu dışa aktarılamayan anahtarla imzalar, kabuk bulur, doğrular, kurar ve açar; **oturum ve yerel veri
  durur** (güncellemeden önce oturum açan sınama kullanıcısı sonra da açıktır, kökenin deposu yerindedir); değiştirilmiş
  paket, bilinmeyen anahtar, başka imzalayan ve eski sürüm reddedilir; laboratuvara yalnız alan gerektiren kalır
  (sessiz Windows oturumu, kimlik sağlayıcı); (b) imza kimliği o koşucuda üretilir ve onunla yok olur, hiçbir gizli
  değer okunmaz; (c) koşucuda WebView2 yoksa Microsoft'un kendi kurucusuyla kurulur (paketlememe kuralı dağıttığımız
  şey içindir). **Kuran ve imzalayan adımlar henüz hiçbir yerde koşmadı: ilk koşu ilk gönderimdir** (K1, sahibin
  yanıtını bekliyor); o koşuda sırayla bakılacaklar paketin raporundadır.
- `m4-web-files` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi; liderin kararları bir turda uygulandı,
  o turun kodu üç okuyucuyla ayrıca okundu ve düzeltildi, kalan dört küçük seçim son bir turda uygulandı). Getirdikleri:
  web dosya arayüzü (`clients/apps/web/src/files`: düğme, bırakma, yapıştırma; yazma alanında ilerleme, iptal, yeniden
  dene; görsel kutuları, önizleme, görüntüleyici, indirme; her durumun iki dilde kendi metni), üç akış ve uçtan uca
  akışlarda "temiz" ve "zararlı" sonuçları için ürünün kendi giriş noktasını sahte tarayıcıyla çalıştıran **sınama
  düğümü** (`server/tools/Yanki.TestNode`; ürünle dağıtılmaz, kurulum paketine girmez: bu makinede gerçek düğüm bir
  dosyaya "temiz" ya da "zararlı" diyemez, çünkü kanıt standart sınama metnini gerektirir). Kararlar:
  (a) **dosya kümesi kullanıcı gönderince gider** (T12 düzeltildi): seçim alanda bir taslak kümedir, yüklemesi hemen
  başlar; Enter alandaki metni açıklama olarak alır, alanı boşaltır, taslak kümeleri gönderir (en eskisi açıklamayı ve
  anmaları taşır); yüklemesi süren küme "giden" olarak tepside bekler ve alanı tutmaz; gönderim yalnız taslak kümede
  başarısız dosya varken reddedilir (metin kalır, neden o dosyada söylenir); vazgeçilen giden kümenin açıklaması alana,
  o arada yazılanın üstüne döner; küçük resimler hazırlanırken basılan Enter o seçime uygulanır. Çekirdeğin eki küçüktür:
  `select`'e `hold`, `send(setId, caption, extras?)`, görünümde `held`; `hold` verilmeden gönderici eskisi gibidir.
  (b) tembel yükleme parçası yokken dosya bekleyen alanda Enter bir şey yapmaz, metin alanda kalır (ilk yük kodu
  kullanıcının metnini yalnız bellekte tutmaz); parça, sayfa boşta kalınca önceden istenir, böylece pencere pratikte
  kapanır. (c) **PDF M4'te yalnız iner** (uygulama içi önizleme kitaplığı sıkıştırılmış ~504 kB ve kilit dosyası
  değişikliği demekti). (d) ilk yükte yer açmak için yalnız tembel parçaların kullandığı metinler tembel kataloglara
  taşındı; **ilk yükte 0,06 kB yer kaldı** (`main`de ölçülen 249,94 kB; dalda bildirilen 249,72 kB eski bir derlemeden
  ölçülmüştü: `apps/web` içinde `pnpm size` derlemez, `clients/` kökünden çalıştırılan derler). İlk yüke bir şey ekleyecek paket
  önce yer açar, sınır yükseltilmez; yer açmak için ayrı bir paket açıldı (`m4-first-load-room`).
  (e) bilinen ve kabul edilen sınırlar: sekme devrinde henüz hazırlanan seçim düşer; kullanıcının onayladığı yenilemede
  giden kümenin açıklaması kaybolur; `409`'un "pay nesnesi uyuşmuyor" hâli "izin yok" metnini alır (istemci ayıramaz).
  (f) `m4-desktop-e2e`'ye devredilen: kabukta pencere kapanırken, tepsiden çıkarken, güncelleme yeniden başlatırken
  süren yüklemeye ne olduğu (tarayıcıda sayfa sorar; kabukta hiç denenmedi).
- `main` bu birleşmeden sonra bütünüyle doğrulandı (3f84b75, 2026-12-06 05:53Z: web 41 akış, .NET 1.860 test, kabuk 56
  test, kalan yok).
- `m4-first-load-room` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi): **ilk yük 249,94 kB'tan 245,69 kB'a indi**
  (sınır 250; aynı 13 parça). İlk yükten çıkanlar: yalnız tembel ekranların kullandığı iki denetim; "Sohbete git" penceresi
  ve sekmenin mesaj bildirimleri (ikisi de sayfanın ilk boş anında istenen tembel parçalar). Kararlar: bildirimlerin kodu
  yüklenemezse 5 sn'den başlayıp 5 dakikaya kadar katlanarak, bağlantı dönünce hemen yeniden denenir; arada kaçanı sonradan
  topluca duyurmaz; yerine bir not gösterilmez (konacak yer yok, deneme sürer). "Sohbete git" kodunu beklerken basılan Enter
  tutulur, mesaj olarak gitmez. İlk yükte bilerek kalanlar: oturum açma sayfası, hata ekranları, menüler, ikinci dil.
  Boyut komutu artık girdilerinden eski bir derlemeyi ölçmeyi reddeder. Kural (web README, "İlk yük"): tembel parça
  yönlendiriciyi ya da metin biçimleyiciyi ilk yükten içe aktarmaz, onları özellik olarak alır (aktarırsa ilk yük bölünür).
  Gerekirse sıradaki adaylar (bedelleriyle; şimdi yapılmadı): tembel oturum açma sayfası (~5,7 kB; oturumu olmayan
  kullanıcıya daha geç gelir), tembel menü içeriği (~6,7 kB; klavyeyle açılış riske girer).
- `m4-upload-stall` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). **Kusur** (masaüstü akışlarını yazan
  mühendis buldu, okuyucu kodda doğruladı): ağı sıfırlama olmadan kaybolan istemcinin parça isteği düğümde yarım okunmuş
  kalıyor, parçanın kapısını tutuyor (Kestrel'in en düşük gövde hızı ortalamadır: dört megabaytı hızlı gelmiş istek
  saatlerce susabilir) ve istemcinin yeniden gönderimi o kapının arkasında bekliyordu. **Karar**: düğüm, istemciden bayt
  beklerken 30 sn hiç bayt gelmeyen parça isteğini keser (sözleşme sabiti, ayar değil; saat yalnız düğüm istemciyi
  beklerken işler: paya yazma ve özet süresi sayılmaz, damlayan hat kesilmez; kesme bir saniye sonra doğrulanır; HTTP/2'de
  yalnız o akış sıfırlanır); yarım parçadan hiçbir şey kaydedilmez, kapı açılır. İstemci değişmez (`fetch` makineden kaç
  bayt çıktığını göremez; yavaş hattı ölü hattan ayıramaz). Olay **4012** (yüklemenin kendi aralığı; görev dosyasında
  yazdığım 4316 tarayıcının aralığındaydı, yanlıştı), sayaç ve dakikalık seri `files.upload_stalled_parts`. Ölçüm
  (tanılama): 100 MiB'lık yükleme kuralla 204–224 ms, kuralsız 220–237 ms; fark yok. **Bilinen sınır, kabul edildi**:
  HTTP/2'de aynı bağlantıdaki okumayan iki akış (yavaş paya yazan ya da kapıda bekleyen) bağlantının alma penceresini
  (varsayılan 1 MiB) tutabilir; o sırada bayt bekleyen kardeş akış aç kalır ve kural onu, istemcisi canlıyken keser; istemci
  parçayı yeniden gönderir, günlük satırı iki nedeni de söyler. Pencereyi büyütmek bütün HTTP/2 trafiğini etkileyen bir
  sunucu ayarıdır, ölçümsüz değiştirilmez: **M7'nin izleme listesinde** (ağ bozulma matrisi). Kalan küçük iş: yönetici
  dosya ekranı yeni seriyi göstermiyor (bir sonraki küçük düzeltme paketine).
- `m4-desktop-e2e` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi; koşuları, turlar makine sırası alamadığı için
  lider yaptı: bütün senaryolar ve akışlar geçti). Getirdikleri: ürünün kendi akışlarının kabuğun deneme derlemesinde
  koşması (yeniden başlatmadan sonra süren oturum, iki yönlü mesaj ve dikişten geçen bildirim, düğmeyle ve bırakarak dosya,
  indirme, gerçek kesintiden sonra yeniden bağlanma, ayrılma), üç yeni kabuk senaryosu, iki yüzeyde kesinti tatbikatı
  (kendi vekiliyle; gönderilen bayt vekilde, kabul edilen parça düğümün yanıtından sayılır) ve masaüstü bütçe aracı.
  Tanılama sayıları (pilot çalışırken): 30 sn'lik üç kesintiyle 100 MB masaüstünde 104,19 MB, web'de 104,26 MB parça
  baytıyla geçti (sınır 116,78 MB), her parça bir kez kabul edildi; açılış ortancası 872 ms (sınır 1.000); bellek, pencere
  gösterilmişken 136,8 MB (sınır 300). Kararlar: 7. satırın kayıtlı ölçümü deneme derlemesiyledir (1.3'te düzeltildi);
  kesinti tatbikatının sessiz kipi 2. satırın kanıtına eklendi (1.3'te); sessiz kip, düğümün kuralı olmayan dalda da
  10 sn'lik kesintilerle 366 sn'de geçti: tatbikat henüz kuralı sınamıyor, `m4-desktop-leave` bunu sıkılaştırır.
  CI satırı (kabuk akışlarının koşucuda koşması) ilk CI koşusu okunduktan sonra eklenir.
- **Kabukta bulunan kusur** (paketin ardından liderin yaptırdığı saptama; deneme derlemesi): pencere tepsiye kapanınca
  sayfa `visibilityState: visible` ve `hasFocus(): true` kalıyor, hiçbir olay almıyor; o sırada açık sohbete gelen mesaj
  **okundu sayıldı**, tepsi sayacı artmadı. Pencere etkinleştirilmeden gösterildiğinde de sayfa odakta olduğunu sanıyor.
  Tepsiden çıkışta süreç ~160 ms'de bitiyor; sayfa yalnız `blur` ve gizlenme olayını alıyor (`pagehide` yok). Karar
  (`m4-desktop-leave`): **kullanıcının pencereyi görüp görmediğine kabuk karar verir, sayfa uyar**: WebView'in görünürlüğü
  pencereyi izler; kabuk pencerenin etkin olup olmadığını (önde, oturum kilitli değil ve bağlı) köprüden bildirir; kabukta
  "bakılıyor" = sayfa görünür VE kabuk etkin diyor (motorun kendi odağına güvenilmez; tarayıcıda hiçbir şey değişmez).
  Çıkış düzenlidir: süreç bitmeden WebView gizlenir ve sayfaya elindekini kaydetmesi için sınırlı bir an tanınır; çıkışta
  soru sorulmaz. Güncelleme, sayfanın bekleyen işi (süren yükleme, gönderilmemiş mesaj) varken yeniden başlatmaz: her
  dakika bakar, en çok dört saat erteler. Yarıda kalan yüklemenin metni neden söylemez.
- Makine sırası: ağır koşuların tek anahtarı adil değildir (dört paket beklerken en seyrek yoklayan hiç alamadı); lider
  gerektiğinde sırayı ayırır (`machine-reserved.flag`, yalnız liderindir).
- `main` doğrulamaları: 89f9f98 (07:59Z) yük altında bilinen tek testle (yüz kullanıcılı sıra testi; tek başına 3/3 geçti);
  829d0db (08:36Z) bütünüyle yeşil (web 41 akış, .NET 1.867 test, kabuk 56 test, ilk yük 245,69 kB).
- `m4-search-files` yazıldı, okundu, ölçümü yinelendi; birleşmedi. İnceleme: ad yalnız kesilmiş kelimeleriyle dizine
  giriyor, sorgu ise kesilmiyor (`_ . : ' ,` kelimenin içinde kalır); `rapor.pdf` ya da adın tamamı yazılınca sonuç
  çıkmıyor. Karar: her ad bir kez de **kesilmeden** dizine yazılır (aynı alanların bir değeri daha, aynı konum boşluğuyla);
  sorgular değişmez, gövdeler M3'teki gibi eşleşir; biçim 5 kalır. Bilinen sınır protokole yazılır: birleşik bir
  parçanın ortasında biten ad parçası bulunmaz (`rapor_2024.final`). Ölçüm (tanılama; 10 milyon mesaj, taban ve yeni
  dönüşümlü dört çift): p50 oranı 0,97–1,03, p99'da yeni dört çiftte de daha düşük; dosyalı dizin +%1,6; besleme
  okumasında dosya mesajı başına ~4 µs. Karar turu döndü (2026-12-06; kilit testi dışında yeşil; kesilmemiş değer dizini
  %0,56 büyüttü): **bağımsız okuyucu kararımın yetmediğini gösterdi, yanlış varsayım benimdi.** Tek sözcüklük bir sorgu
  (birleştiricileri içinde kalan) dizinde ancak bütün bir sözcükle eşleşir; `proje_rapor.pdf` tek sözcüktür, o yüzden
  `proje_rapor` (uzantısız ad: en sık yazılan biçim) ve `rapor.pdf` bulunmuyordu; `rapor_2024` örneğim yalnız noktadan
  önce rakam olduğu için çalışıyordu. Sorgu tarafı (yürüyüş ve eşleştiriciler: ölçülmüş sıcak yol) değişmez. **İkinci ve
  son karar turu** (uygula, bağımsız oku, düzelt): ad, kişinin yazabileceği biçimleriyle dizine girer; iki tarafta aynı
  çözümleme koştuğu için dizin kişinin yazabileceği dizgileri tutar. Biçimler: kesilmiş kelimeler ve adın tamamı (bugünkü);
  son uzantısı olmadan ad; yalnız birleştiricilerle ayrılmış her parça dizisinin içinde, parça sınırlarında başlayıp biten
  iki ve daha çok parçalı her alt dizgi (6 parçaya kadar; daha uzun dizide yalnız başından başlayan ya da sonunda biten).
  Bir şey katmayan biçim yazılmaz; ad başına en çok 16 ek biçim; biçim numarası 5 kalır. Tur önce `main`i dala alır
  (yerel adres koruması) ve dizin boyutunu yeniden ölçer (%3'ü aşarsa gecikme karşılaştırması yinelenir). Kalan sınır
  protokole yazılır: sözcüğün yarısı, bir parça dizisinden ötekine geçen tırnaklı öbek, sınırın dışında kalan biçimler.
  **Birleşti** (2026-12-06; uygulandı, bağımsız okundu, düzeltildi; ardından liderin kilit commit'i: OpenAPI özeti ve
  `m4_search_files` akışı donduruldu). Sonuç: biçimleri veren saf işlev (`NameForms`), sorgu klasöründe yalnız vurgu
  dosyası değişti. Ölçüm (10 milyon mesaj, %3 dosya mesajı; üretilen adların %72'sinde birleşik parça dizisi var): dizin
  2.173.626.059 bayt, yalnız kesilmiş adlara göre +%0,95, dosyasız dizine göre dosyalar +%2,5; %3 çizgisinin altında
  olduğu ve sorgu yolu değişmediği için gecikme karşılaştırması yinelenmedi; kurma hızı 29–31 bin belge/sn (önce 32–33).
  Okuyucunun bulduğu ve düzeltilenler: bir adın en kötü maliyeti (kötü niyetle seçilmiş 100 birimlik ad: 18 değer, ölçülen
  1.082 sözcük, sınır 1.800; öncesinde 200) doğru yazıldı; bir şey katmayacağı baştan belli olan biçim artık çözümlenmez
  ve ad başına en çok 34 çözümleme yapılır (vurgu, arama yanıtının yolunda aynı işlevi çağırır); kalan sınır cümlesi
  tireyle bölünen terimi de söyler. Liderin kabulü: en kötü ad maliyeti olduğu gibi kalır (gövdenin en kötüsü 4.000
  sözcük; on ekli bir mesajda adlar en çok 18.000); adın ek biçimlerine sözcük bütçesi M7'nin izleme listesinde.
- **Liderin üç kaydı (2026-12-06)**: (a) pilot 08:04–08:06Z arasında benim hatamla durdu: sıra ayırmak için
  oluşturduğum `machine-reserved.flag` pilotun durdurma dosyasıdır; o günün satırına gerçek nedeniyle yazılır; dosya
  yalnız kayıtlı ölçüm içindir, sıra betiğim artık onu kullanmaz. (b) `m4-web-files` birleştikten sonraki üç "bütünüyle
  yeşil" doğrulama tam değildi: pilot aracının tür denetimi `main`de düşüyordu (web'in tembel kataloglara taşınan
  metinlerini eski yerinde arıyor) ve derleme önbelleği eski başarıyı geri oynatıyordu (araç web kaynaklarını bildirmeden
  okuyor); çalışan pilot etkilenmedi (kendi klasöründeki derlenmiş kopyadan çalışır). Doğrulama betiği artık önbelleksiz
  koşar; düzeltme `m4-pilot-keys`. (c) Sahibin ekranındaki 32 "Windows Güvenliği" penceresi güvenlik duvarı bildirimidir
  ve bizim bütünleştirme testlerimizden gelir: ağ dinleyicisi bütün adresleri dinler, her yeni çalışma klasöründe iki
  program için Windows bir kez sorar. Pencerelere ve kurallara dokunulmadı (sahibin); neden `m4-loopback-mesh` ile
  kalkar: ağ dinleyicisine isteğe bağlı dinleme adresi, geliştirme makinesinde her düğüm yalnız yerel adreste, bunu
  koruyan bir denetim.
- `m4-mixseam` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). Haftalardır "nedeni belirsiz" diye izlenen
  yüz kullanıcılı sıra testi: **sunucu doğruydu, test yanlış yerde düşüyordu**. Okuyucusu geride kalan bağlantının
  gönderim kuyruğu (256 çerçeve) taşar; sunucu o konuşmanın kuyruktaki çerçevelerini atar ve ilk atılanın yerine
  "yeniden eşitle" koyar (protokolün "Sınırlar ve hız" kuralı). Test bunu hata sayıyordu; artık bir istemcinin yaptığını
  yapıyor (iki su işaretini tutar, geçmişi ve değişiklikleri onlardan sonra okur, canlı okumaya döner). Denetimi
  gevşemedi, iki yerde sıkılaştı: canlıda iki kez görülen değişiklik düşürür; ilk "yeniden eşitle" geldiğinde elde sıra
  boşluğu tutulamaz. Bilerek açılan boşlukla düştüğü gösterildi. O günkü düşüşte hangi bağlantıların taştığı bilinmiyor
  (sayaç taşma olaylarını sayıyor, çerçeveleri değil; test artık bağlantı başına aldığı çerçeveyi yazıyor). Kalan küçük iş
  (bir sonraki küçük düzeltme paketine): `yanki.realtime.delivery.resync_required` sayacı belgelendiği gibi yalnız
  gerçekten kuyruğa konan çerçeveyi saysın (bugün her taşma olayını sayıyor).
- `m4-pilot-keys` birleşti (2026-12-06): pilot aracı web'in taşınan metinlerini yeni yerinde arıyor, eksik anahtar artık
  açık bir hatadır; araç ve masaüstü koşumu web'in kaynaklarını kullandığını bildirir. `main` bundan sonra ilk kez
  önbelleksiz, bütünüyle doğrulandı (32880a1, 09:55Z).
- `m4-loopback-mesh` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). **Geliştirme makinesinde bizim hiçbir
  programımız yerel adres dışında dinlemez.** Ağ dinleyicisi isteğe bağlı bir dinleme adresi aldı
  (`Yanki:Cluster:MeshListenAddress`): verilmezse eskisi gibi her adreste dinler (ayrı makinelerdeki düğümler); verilirse
  yalnız o adreste dinler ve düğüm eşlerinin arayacağı ad olarak kayda bu adresi yazar (aksi halde tek makinedeki küme
  kurulamıyordu: eşler makine adını arıyordu). Reddedilenler, hepsi ayarın adıyla ve açılışta: ana bilgisayar adı,
  belirsiz/yayın adresi, bağlantı yerel adres, bu makinenin hiçbir ağ kartında olmayan adres. Test düğümleri ve küme
  aracı `127.0.0.1` verir. Koruma: bütünleştirme testlerinin kurduğu her sunucu ve akışların test düğümü, yerel adres
  dışında dinleyecekse bir şey bağlanmadan önce açılmayı reddeder; testin başlattığı `yanki.exe` hem bağımsız değişkenleriyle
  hem açtığı soketlerle denetlenir. Kanıt: güvenlik duvarının hiç görmediği bir çalışma klasöründe bütün .NET testleri ve
  web akışları koştu; o klasörü anan kural sayısı önce de sonra da 0, pencere yok. Liderin kararları: koruma sınıfı ürün
  derlemesinde durur ama ürün onu hiç kaydetmez (test düğümü ürünün kendi giriş noktasını çalıştırdığı için); test düğümüne
  tanınan iç erişim öteki test projeleriyle aynı yerde, proje dosyasında; yönetim API belgesindeki düğüm satırı düzeltildi.
  `yanki doctor`'a dinleme adresi satırı küçük düzeltme paketine kaldı.
- `main` doğrulaması: 6d97168 (2026-12-06 11:22Z) önbelleksiz, bütünüyle yeşil (web 41 akış; .NET 1.880 test, 20 atlanan;
  kabuk 56 test iki özellik kümesiyle; ilk yük 245,69 kB). Ardından sahibin izniyle güvenlik duvarında ana klasörün ve
  bitmiş `m4-mixseam` klasörünün 8 kuralı silindi; arama paketinin klasörüne ait 4 kural o klasör bitince silinir.
- İzleme listesine: sözleşme akışı `search_wire` yük altındaki bir tam koşuda 9. adımda bir kez 503 aldı (tek başına ve
  yinelenen tam koşuda geçti).
- `m4-followups-2` birleşti (2026-12-06; yazıldı, bağımsız okundu, düzeltildi): (1) yeniden eşitleme sayacı, taşma
  nedeninde yalnız taşmanın kuyruğa gerçekten koyduğu çerçeveyi sayar (konuşmanın çerçevesi zaten bekliyorsa ikincisi
  konmaz, sayılmaz); kuyruğa giren çerçevenin olağan yolunda yeni dal, kilit ya da ayırma yok. **Liderin kararı:** sayaç
  "kuyruğa konan"ı sayar, "istemcinin aldığı"nı değil: gönderilmeden tam yeniden eşitlemenin yerini aldığı çerçeve de
  sayılmıştır; tam eşitlik gönderim anında saymayı (çıkış yolunda değişiklik) gerektirirdi, bu sayı onu hak etmiyor.
  Görev yazımdaki "alınan çerçeveye eşit" sözü fazlaydı; belge kodun yaptığını söyler. Öteki nedenler (yeniden oynatma,
  gelen çerçeve) kuyruğa verdikleri her çerçeveyi sayar; bu da belgede. (2) Yönetici dosya ekranı durgun yükleme
  parçaları serisini gösterir (iki dilde; yönetici parçası tembel, ilk yük değişmedi). (3) `yanki doctor`'ın ağ satırı
  dinleme adresini gösterir; makinede olmayan adres, açılışın kendi iletisiyle **hata** satırıdır; kapı denetimi
  dinleyicinin gerçekten bağlanacağı adrese bakar ve kendisi hiçbir şey dinlemez.
- `main` doğrulamaları (önbelleksiz, bütünüyle yeşil): 226c94a (12:16Z; `m4-followups-2` ile); fe1ea97 (12:44Z; dosya
  araması ve kilit ile: web 42 akış, .NET 1.901 test ve 20 atlanan, kabuk 56 test iki özellik kümesiyle, ilk yük 245,74 kB,
  çekirdek 35,60 kB).
- Güvenlik duvarı temizliği bitti (2026-12-06 12:45Z): bizim klasörleri anan 314 kuralın tamamı sahibin izniyle silindi
  (302 + 8 + 4). Bundan sonra bizim bir klasörümüzü anan yeni bir kural, korumayı aşan bir dinleyici demektir: hatadır.
- `m4-desktop-leave` yazıldı, bağımsız okundu, düzeltildi; birleşmedi. Gösterilenler (deneme derlemesi): tepside ya da öne
  alınmamışken gelen mesaj okunmuş sayılmıyor, sayaç artıyor (eski derlemede akış düşüyor); on dakika tepside aynı
  bağlantı, mesaj 30 ms içinde; çıkıştan önce yazılan taslak meşgul bir sayfada da kalıyor (eskisinde kayboluyordu);
  güncelleme süren yüklemeyi bekliyor, bitince 125 ms içinde devrediyor, sınır dolunca devam ediyor. Sessiz kesinti
  tatbikatı: kural kapalıyken parçayı 324 saniyede deneme önyüzünün zaman aşımı serbest bırakıyordu (düğüm de istemci de
  değil); kural açıkken düğüm kesilen isteği 31,0 saniyede bitiriyor, yeniden gönderim 33–65 saniyede kabul ediliyor
  (sınır 91 sn, en dar pay 26 sn). İnceleme: iki kanaldan gelen "etkin" sözü sırasız uygulanabiliyordu (numaralandı);
  bekleyen iş kabuğa geç ulaşıyordu (depo değişince hemen bildirilir; güncelleme yükleyiciyi başlatmadan önce bir kez daha
  bakar). **Liderin kararları:** Windows oturumu kapatılırken ve bilgisayar kapanırken de düzenli çıkışın ilk adımı
  yapılır (WebView gizlenir, sayfa elindekini saklar; kabuk beklemez, oturumun kapanmasını geciktirmez ya da reddetmez;
  vazgeçilen kapanıştan sonra olağan duruma döner); düzeltme turu yeni davranış yazdığı için bağımsız okunur; CI satırları
  (kabuk akışları ve gerçek öne alma senaryosu) ilk CI koşusu okunduktan sonra lider tarafından eklenir. **Birleşti**
  (2026-12-06; karar turu: uygulandı, bağımsız okundu, düzeltildi; okuyucu kodda kusur bulmadı, iki metin düzeltildi).
  Oturum kapanışında bulunan ve belgeye yazılan sınır: kabuk kendi beklemesini eklemediği için meşgul bir sayfanın
  taslağı, Windows'un soru ile kapanış arasında bıraktığı süre kadar korunur (300 ms arayla korundu, arasız kayboldu;
  boştaki sayfa her durumda saklar). Tuzak: çalışma klasörü uzun bir yolun altındaysa WebView2 profilinin en derin
  dosyaları 260 karakter sınırına çarpar ve sayfa hiç "merhaba" demez; kabuk koşuları kısa yolda koşar (ortak görev
  yazısında). Eklenecek CI satırları masaüstü README'sinde durur.
- **İkinci dalga tamamlandı** (2026-12-06). `main` bfd4cd2, 13:47Z, önbelleksiz, bütünüyle yeşil: web 42 akış, .NET 1.901
  test ve 20 atlanan, kabuk 62 test iki özellik kümesiyle, ilk yük 245,90 / 250 kB, çekirdek 35,60 / 36 kB. İzleme
  listesine: çekirdeğin `convergence.property` testi yük altındaki bir koşuda 30 saniyede zaman aşımına uğradı (tek başına
  3,5 saniyede geçer).
- **Üçüncü dalganın bölünmesi (liderin kararı).** Kayıtlı ölçümler pilot haftasının bitmesini bekler (2026-12-10); araçlar
  beklemez. `m4-measure-tools` şimdi yazılır (yük aracına dosya kipi, karar kuralları, göç süresi ve okuma ölçümlerinin
  komutları, `docs/m4-measurements.md` iskeleti; küçük ölçekte tanılama koşusuyla gösterilir, sonuç kaydetmez);
  `m4-measure` yalnız kayıtlı koşulardır. **8. satırın yükü, açık yazımı:** taban M3 madde 3'ün yüküdür (M3 kaydının 5.
  bölümündeki gibi); kararlı pencere boyunca saniyede beş dosya mesajı (256 KiB'lık dosya ve küçük resim; metin
  mesajlarının kanal/sohbet oranında; kendi akışları olarak kaydedilir); kararlı pencerenin içinde beş dakikalık
  **yükleme evresi**: her an on adet 100 MiB yükleme sürer (biten yenisiyle değişir), her biri 12,5 MB/sn hızında
  (toplam bir gigabit: bir düğümün gigabit kartının taşıyabildiği), her biri tamamlanır ve bir mesaja bağlanır (tarama
  koşar). Taban akışların sınırları (send→ack p99 < 30 ms, canlı fan-out p99 < 150 ms) yükleme evresinde ve dışında ayrı
  ayrı denetlenir. Tarama ürünün kendi yolundan, gerçek arabellekle; bu makinede gerçek sağlayıcı kullanılabiliyorsa ona
  gider, kullanılamıyorsa her baytı okuyan bir yedek adıyla sapma olarak yazılır (K8 değişmez). Koşu başına yaklaşık 38 GB
  yazılır; dosya klasörü sistem diskindedir ve her koşudan sonra silinir.
- **Kapanış denetimi, birinci bölüm** (2026-12-06; ölçüm ve laboratuvar istemeyen altı satır: 1, 2'nin sunucu yanı, 3'ün
  yerel yanı, 4, 9, 10; her satıra bir bağımsız okuyucu, her eksiğe onu çürütmeye çalışan ikinci bir okuyucu; yalnız
  okudular). Altı satırın hepsi "karşılanıyor, eksikleri var": 28 eksikten 24'ü ikinci okumada da durdu. İkisi önemli:
  **(a) takılan tarama**: sağlayıcı çağrısı süresizdir ve süre denetimi tarama yuvalarını bekleyen aynı döngüdedir; hiç
  dönmeyen iki çağrı bütün taramayı ve bütün zaman aşımlarını durdurur, dosyalar sonsuza dek "taranıyor"da kalır (3. satır
  bunun tersini söyler). **(b) açık M3 sekmesiyle depolama yükseltmesi** gerçek bir M3 derlemesiyle hiç koşmadı: akış
  eski sekmede güncel derlemeyi açıyor, yeni sürümü taklit ediyordu (`flows.md` iki şema sürümü olunca yeniden yazılacağını
  söylüyordu; artık iki sürüm var). Kalanı, kırılsa hiçbir testin fark etmeyeceği iddialardır (alıcının soketinde ve geçmiş
  okumalarında dosya mesajı, görünürlük sınırının altındaki üyeye önizleme, takılan pay, pay yokken sohbet, düğüm bir
  parçayı alırken giderse, "taranıyor" durumunun hiç görülmemesi, doktorun üç yanıtı...). **Liderin kararları (takılan
  tarama):** süre denetimi yuvayı beklemez; süresi dolan dosya, çağrı hâlâ takılıyken "taranamadı" olur; geç gelen karar
  yazılmaz (kalıcı durum durur), bir olay satırı düşer; süresini aşan çağrı "takılı" sayılır: olay, sayaç, düğümün sağlığında
  bozulmuş (hazır kalır), doktor satırı hata; iş parçacığı terk edilmez, yeni yuva açılmaz; çıkış hizmetin yeniden
  başlatılmasıdır. **(M3 sekmesi):** eski sekme, insanların gerçekten kullandığı M3 derlemesidir (pilotun M3 derlemesinin
  commit'i); düzenek onu isteğe bağlı kurar ve önbelleğe alır; kaybeden ya da çift gönderen bir davranış çıkarsa düzeltmeden
  önce lidere gelir (M3 kodu sahadadır, değişemez). İki paket: `m4-audit-fixes-server`, `m4-audit-fixes-web`. Tam sonuç
  çalışma klasöründedir; kapanış kaydına özetiyle girer. Denetimin ikinci bölümü (2'nin koşuları, 5, 6, 7, 8, 11, 12)
  ölçüm ve laboratuvardan sonradır.
- **`m4-audit-fixes-server` döndü** (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). Takılan tarama düzeltildi: bakım
  kendi döngüsünde ve kendi saatinde koşar; süresi dolan dosya çağrı hâlâ takılıyken "taranamadı" olur; takılı çağrı olay
  4316, sayaç `yanki.files.scan.stuck_calls`, dakikalık seri `files.scan_stuck_calls`, sağlıkta `files-scanner` (bozulmuş,
  hazır kalır) ve doktor satırıyla söylenir; atılan geç karar olay 4317'dir. Listedeki iddiaların testleri yazıldı; yeni
  düzey-4 akışı `m4_file_message_read` iki koşucuda geçiyor (dondurması birleşmeden sonra liderin kilit commit'idir).
  Kusur çıkmayanlar: düğüm bir parçayı alırken ölürse yalnız o düğümün açabileceği bir kapı ya da durum yok; takılan payda
  yükleme ve indirme uçları beklemeden 503 verir. **İncelemenin lidere bıraktığı üç karar** (bir karar turu uyguluyor:
  uygula, bağımsız oku, düzelt):
  1. **Yaşayan işçi talebini tazeler.** Bugün tarama sürerken talebi kimse tazelemiyor; 300 sn sonra iş kuyruğa dönüyor
     ve başka bir düğüm aynı dosyaya ikinci çağrıyı başlatıyor: sağlayıcıyı takan tek dosya düğümden düğüme yuva
     tüketir. Bayatlık penceresi ölen işçi içindir. İş kuyruğuna talep tazeleme eklenir (tamamlama gibi çitli); tarama
     işçisinin bakımı her geçişte, bayat süpürmeden önce, o an yürüttüğü işlerin taleplerini tazeler: bellekte tuttuğu
     talepleri tek tek, "işçi kimliğim olan bütün işleri" değil (kimlik yeniden başlatmadan sağ çıkar; önceki sürecin
     talepleri bayatlamalıdır). `ScanJobStaleSeconds`'ın alt sınırı 90 olur (üç bakım aralığı). Yan kazanç: 300 sn'den
     uzun süren ama süresinde biten bir taramanın kararı artık yazılır.
  2. **Geç gelen "zararlı" yazılır; başka her geç yanıt atılır.** İlk kararım "ne derse desin yazılmaz" idi; yanlıştı.
     Karar yazıcısının kuralı zaten "zararlı her durumun yerini alır, zararlının yerini hiçbir şey almaz"dır ve doğrudur:
     taranamayan dosya iki durumda da indirilemez, ama zararlı olduğu bilinen içerik paydan silinmeli ve yöneticiye
     denetim satırı düşmelidir. Kural açık yazılınca bakım ile yazmanın sırası da önemsizleşir (okuyucunun bulduğu yarış
     iki sırada da zararlı biter).
  3. **Parça gelirken düğümü durdurmak.** Düzenli durdurma, süren bir parça isteğini kapanma süresinin sonuna dek
     bekliyor, sonra düğüm kaydı servisinin durdurması iptal istisnasını dışarı kaçırıyordu. M4'ten beri düğümde uzun
     istekler var (yavaş istemcinin parçası, indirme): süresi dolan durdurma artık seyrek değil. Kural: hiçbir
     servisimizin durdurması iptali dışarı kaçırmaz (kaydı silmekten vazgeçilir, satır yaşlanır); süresi dolan istenmiş
     durdurma yine istenmiş durdurmadır (istisnasız, çıkış kodu 0); iki düğümlü yükleme testinin düzenli durdurma biçimi
     geri gelir; işletim belgesi süren aktarımın kapanma süresi dolunca kesildiğini ve istemcinin parçayı başka düğüme
     yeniden gönderdiğini söyler. Önce bugünkü davranışın ne olduğu (çıkış kodu, hizmet yöneticisine bildirilen) saptanır.
  Olduğu gibi kabul: `FileShareMonitor.ProbeOnceAsync` açık; admin ekranı takılı çağrı serisini göstermez (doktor ve
  sağlık yeter). M7'nin izleme listesine: boşaltma bitince süren aktarımları (parça, indirme) kesmek, böylece durdurma
  onları kapanma süresinin sonuna dek beklemez.
  **Karar turu bitti ve paket birleşti** (2026-12-06, `cbdd78a`; kilit commit'i `d5aaf9b`: `m4_file_message_read`
  donduruldu). İş kuyruğu talep tazelemeyi kazandı (`RenewAsync`, tamamlama gibi çitli; talep alma deyimi değişmedi);
  `ScanJobStaleSeconds` alt sınırı 90. Geç gelen "zararlı" olağan yoldan yazılır (içerik silinir, denetim satırı düşer,
  yayınlanır), olay 4317 yazılmaz; başka her geç yanıt 4317 ile atılır. Saptanan eski davranış: süresi dolan durdurmada
  ana bilgisayarın durdurması iptal istisnasını bütün servisler durduktan sonra yeniden fırlatıyordu; süreç yalnız komut
  satırı her iptali 0 saydığı için 0 ile bitiyordu (aynı anda iki istisna 1 verirdi); Windows hizmeti olarak hizmet
  yöneticisi temiz durdurma görüyordu. Artık üç durdurma (düğüm kaydı, mesh, ölçüm dökümü) sessizce vazgeçer; iki düğümlü
  yükleme testinin düzenli durdurma biçimi durdurmanın süresinin sonuna dek sürdüğünü de denetler. Bağımsız okuyucu
  ciddi bir şey bulmadı; kalan karar (ölçüm dökümü): döküm durdurmanın iptal belirtecine bakmadan yazılır, süresi dolan
  durdurma koşunun kanıtını kaybetmez (birim testiyle). Bilinen ve kabul edilen: talep kaybedildiyse (tazeleme bayatlık
  penceresi boyunca SQL'e ulaşamadıysa) geç gelen "zararlı" yazılamaz, dosya "taranamadı" kalır (yine indirilemez). Küçük
  iş: iki düğümlü yükleme testinin iki biçimi 65-80 sn sürüyor (ölen istemci isteği testin 60 sn'lik beklemesiyle
  bitiyor).
- **`main` doğrulandı** (2026-12-06 16:51Z, `6ff50c0`: web düzeltmeleri ve `ci.yml` ile): web uçtan uca 45 akış, .NET
  1.901 test ve 20 atlanan, kabuk 62 test iki özellik kümesiyle, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok.
  Sunucu düzeltmeleri ve kilitle yeniden (2026-12-06 17:14Z, `2794fad`): web 45 akış, .NET 1.915 test ve 20 atlanan
  (sözleşme 150, bütünleştirme 810, arama 103, birim 792, yük araçları 60), kabuk 62 test iki kez, ilk yük 246,85 kB;
  kalan yok. Kapanış denetiminin birinci bölümünde duran 24 eksiğin hepsi iki paketle kapandı.
- **`m4-measure-tools` döndü** (2026-12-06; yazıldı, bağımsız okundu, düzeltildi; yalnız araçlar ve iki belge, hiçbir
  sonuç kaydı yok). Yük üreteci dosya mesajı ve yükleme evresi kazandı (yükleme telde, 64 KiB'lik bloklarla, kendi
  saatinde ayarlanır; geride kalan yuva en çok 100 ms'lik birikimi yazar, fazlasını eksik sayar); sürücü
  `yanki-cluster load --files` payı sistem diskinde kendi klasöründe kurar, bitince siler, planlanan yazmanın iki
  katından az boş alanla başlamaz; tarama ürünün kendi yolundan gerçek sağlayıcıya gider (yalnız kanıt zararsız bir
  işaretle yapılır, K8'in metni üretilmez); geçiş süresi, öncesi ve sonrası okumalar araç komutudur;
  `docs/m4-measurements.md` iskelettir. Küçük ölçekte tanı koşuları (kayıt değildir): 10 yuvada saniyede 125 MB, 80/80
  yükleme bağlandı, evre içi ve dışı p99 farkı yuva sayısıyla büyümedi. **Liderin kararları** (bir karar turu
  uyguluyor): ilke şudur: koşu yalnız yük üretecin ya da makinenin kusuruyla uygulanamadıysa GEÇERSİZ'dir; düğüm yükü
  alamadıysa ya da kaldıramadıysa BAŞARISIZ'dır. (1) Başarısız ya da kayıp dosya mesajı BAŞARISIZ'dır (görev
  yazısındaki "geçersiz" sözüm geri alındı). (2) Yükleme hızının planın ±%1'i dışında kalması ya da evre penceresinden
  sonra bağlanan yükleme: üreteç geç kaldıysa (M3'ün doygunluk kuralı, ya da bırakma saatinin gecikmesi p99 > 50 ms)
  GEÇERSİZ, değilse BAŞARISIZ. (3) Rapor payın kaç kez ve ne kadar süre kullanılamaz sayıldığını ve adım adım 503
  yanıtlarını taşır. (4) 8. satır M3'ün 5. bölümü gibi arama rolüyle koşar; saklanan çift veritabanının dizini (biçim 4)
  kayıtlı koşulardan önce biçim 5'e yeniden kurulur (sabit adım, lider başlatır). (5) Kayıtlı koşu varsayılan boş alan
  tabanıyla başlar. **Değişmeyen ürün kuralı:** pay yoklaması beş saniyede dönmezse pay, bir yoklama geçene dek
  kullanılamaz sayılır (ilk tanı koşusunda yerel diskte bir kez oldu; on saniye 503). Kural sohbeti korur: en küçük
  işlemi beş saniyeyi aşan pay dosya sisteminde iş parçacığı bloke eder; 503 alan dosya trafiği yeniden gönderilir. Tam
  ölçekte olup olmadığını kayıtlı koşular gösterir. Kayıtlı geçiş koşusundan önce saklanan veritabanının yedeği için
  karar liderindir (E: üzerindeki izin yalnız dört dosyayı kapsar; yedek oraya yazılmaz).
- **`m4-audit-fixes-web` döndü** (2026-12-06; yazıldı, bağımsız okundu, düzeltildi). Yeni akış A16: eski sekmede
  gerçek M3 derlemesi (pilotun M3 commit'i; düzenek `git archive` ile kurar, çıktısını özetleriyle önbelleğe alır: ilk
  koşuya yaklaşık 31 sn, sonrakilere 0,1 sn ekler), şema 2 deposu, sonra gerçek M4 derlemesi. Sonuç: hiçbir şey kaybolmuyor,
  hiçbir şey iki kez gitmiyor; M4 sekmesi uygulamayı temiz devralıyor, depoyu yükseltiyor, bekleyen mesajı bir kez
  gönderiyor (M3 sekmesinin soketinin kapandığı gösterilerek). Test düğümünün sahte tarayıcısı kararı bekletebiliyor:
  "Taranıyor" gönderenin ve alıcının sayfasında görülüyor, karar bırakılınca yenilemeden temiz ve zararlı oluyor.
  Kaldırılan dosyanın yüklemesi sunucuda 404 veriyor; admin "taranamayan dosyalar" listesinin birim testi var. Web 43
  akış. **Bulgu:** gerçek M3 sekmesi eskidiğini hiç öğrenmiyor: "başka sekmede açık" gösteriyor; kişi orada "burada
  kullan"a basarsa M4 sekmesi uygulamayı bırakıyor, M3 sekmesi yeni depoyu açamıyor ve biri M4 sekmesinde "burada
  kullan"a basana ya da sekmeyi yenileyene dek hiçbir sekme çalışmıyor. **Liderin kararı:** M3 kodu değişemez ve M3
  pilot dışında hiçbir yere kurulmadı; asıl soru M4'ün kendi kodudur, çünkü bir sonraki yükseltmede eski sekme M4
  olacak ve bugün bunun kararlaştırılabileceği tek gündür. M4'ten itibaren eskiyen sekme, çalışan sekmeden uygulamayı
  almadan önce eskidiğini öğrenir ve söyler: (1) bırakma isteği isteyenin depo şema numarasını taşır; şeması daha düşük
  olan sahip şimdiki gibi bırakır ve ekranı "bu sekme eski, yenileyin" der; (2) "burada kullan" sormadan önce diskteki
  deponun sürümüne bakar (`indexedDB.databases()`); depo daha yeniyse istek hiç gönderilmez, çalışan sekme rahatsız
  edilmez; (3) açılış yine de depo daha yeni diye başarısız olursa ileti "eski"dir, "bu sekmede açılamadı" değil.
  Yapılmayan: yeni sekmenin, eski sekmenin başarısız devralmasından sonra uygulamayı kendiliğinden geri alması (bunu
  yalnız M3 sekmeleri yapabilir; çıkış bir tıklama ya da yenilemedir). A16 gerçek M3 sekmesinin davranışını kabul
  edilmiş olarak sabitler. Çıkış ölçütünün 9. satırı ("açık bir M3 sekmesiyle depolama yükseltmesi bir akıştır")
  A16 ile karşılanır. **Karar turu bitti ve paket birleşti** (2026-12-06, `85023be`): iki yeni akış (A17: etkin olmayan
  sekme depo daha yeniyken "burada kullan"a basar, çalışan sekme hiçbir istek duymaz ve çalışmayı sürdürür; A18: daha
  yüksek şemalı istek alan etkin sekme bırakır ve "eski" der), web 45 akış. Bağımsız okuyucu bir yarış buldu ve
  düzeltildi: bakış yalnız ilk istekten önce yapılıyordu; artık her yinelenen istekten önce yapılır ve sahip, hâlâ
  açılmakta (yükseltmeyi yapıyor olabilecek) ya da açılmış olsun, daha düşük şemalı bir isteğe uygulamayı hiç bırakmaz:
  yükseltmeden önce gönderilmiş bir istek ondan sonra gelebilir (2026-12-08, `m4-ci-web-tests`; eskimiş sahip yine
  bırakır). Kabul: yerel sürüm
  kuralının (şema × 10) uygulamadaki kopyası kalır; bir birim testi onu depo bağdaştırıcısının reddiyle eşler. İlk yük
  246,85 / 250 kB (+0,95), çekirdek 35,60 / 36. `ci.yml`'in e2e işine tam geçmiş (`fetch-depth: 0`) liderce eklendi
  (A16 M3 commit'ini ister). Geçmiş yeniden yazılırsa ("temizle") A16'nın sabitlediği commit kimliği de değişir ve
  yeniden sabitlenir. İzleme listesine: `files-unscanned` akışı bütün koşuda bir kez düştü (yenilemeden sonra küçük
  resim yok), tek başına geçti.
- `m4-measure-tools`, ilk karar turundan sonra (2026-12-06): sınıflandırma kuralı, bırakma saatinin kendi gecikmesi,
  test düğümünde pay durumunun kaydı (üründe pay durumu için ölçü yok), adım adım 503 sayımı ve `load --files --search`
  yerinde; küçük ölçekte dört tanı koşusu kuralı gösterdi (düğüm yavaş: BAŞARISIZ; üreteç geç: GEÇERSİZ; pay düştü:
  BAŞARISIZ ve özet satırı payı adlandırıyor). Bağımsız okuyucu kuralın iki yerde düğümü üretecin kusuru için
  suçlayabildiğini gösterdi; **liderin ikinci ve son kararları** (bir tur uyguluyor): (1) eksik bayt artık kendi başına
  bir denetim değildir, denetim hızdır (planın ±%1'i); üretecin 150 ms'lik tek takılması koşuyu bozmaz; üreteç, kendi
  takılmalarının toplamı (bırakma saatinin 100 ms'yi aşan gecikmeleri) evrenin %0,5'ini aşarsa da "geç" sayılır;
  (2) araç, bağlı sohbet göndereni yükleme eşzamanlılığının iki katından azsa başlamaz; boş gönderen bulamayan yuva
  sayılır ve raporlanır. Tur ayrıca `main`'i dala alır (test düğümünün `Program.cs`'i iki pakette de değişti) ve .NET
  takımı ile web akışlarını koşar.
  İkinci tur döndü (2026-12-06): eksik bayt artık yalnız raporlanır (atlama sayısı, bayt, en büyük tek atlama);
  bırakma saatinin ve M3'ün zamanlayıcı gecikmesi yoklamasının takılma toplamları evre penceresiyle kesilir ve evrenin
  %0,5'ini aşarsa koşu GEÇERSİZ olur; araç yeterli gönderen yoksa başlamaz (çıkış kodu 4, sürücü "koşu değil" der);
  test düğümünün üç seçeneği (ölçüm tarayıcısı, dosya dökümü, karar bekletme) komut satırından tek döngüyle ayıklanır,
  bekletme ile ölçüm tarayıcısı birlikte verilirse düğüm 2 koduyla çıkar. Dalda .NET takımı (1.928 test ve 20 atlanan)
  ve web'in 45 akışı geçti. Bağımsız okuyucunun kalan bulgusu: iki toplam da üretecin iş parçacığı havuzunu görmüyor,
  oysa yükleme yuvaları orada koşar; havuz yığılırsa koşu yine düğümü suçlar. **Liderin kararı:** üçüncü bir toplam
  eklenir (havuza 20 ms'de bir bırakılan tek yoklama işinin 100 ms'yi aşan gecikmesi; aynı pencere, aynı %0,5 sınırı);
  küçük bir iş olarak dala yazılıyor, lider farkı kendisi okur. İzleme listesine: `FilePathTests`'in "taranmamış dosya
  yalnız politika izin verdikçe verilir" testi yük altında bir kez 90 sn'de zaman aşımına uğradı, tek başına 3 sn'de
  geçti. Makinede kalan sahipsiz bir test sürecimiz (sabah 11:17'den, `ConcurrentMixSeamTests`; işlemci süresi 0,
  üst süreci yok) lider tarafından durduruldu.
  **Birleşti** (2026-12-06): havuz yoklaması yazıldı (tek yoklama işi, 20 ms'de bir; rapor `threadPoolStallMs` ile p99
  ve en büyük gecikmeyi taşır) ve bağımsız okundu; okuyucunun iki küçük bulgusu düzeltildi (rapor okunurken koşan işin
  takılması kaybolabiliyordu; evrede hiç örnek almayan yoklama "takılma yok" okunuyordu: artık koşu GEÇERSİZ'dir,
  "üreteç ölçülemedi"). Yük araçlarının testi 78. Kayıtlı koşuların sırası `docs/m4-measurements.md` 8. bölümdedir;
  7. adım (saklanan çift veritabanının dizinini biçim 5'e yeniden kurmak) ve geçişten önceki yedek kararı liderindir.
- **`main` doğrulandı** (2026-12-06 18:17Z, `1ddf2c5`: ölçüm araçlarıyla): web uçtan uca 45 akış, .NET 1.933 test ve 20
  atlanan (sözleşme 150, bütünleştirme 810, arama 103, birim 792, yük araçları 78), kabuk 62 test iki kez, ilk yük
  246,85 kB, çekirdek 35,60 kB; kalan yok. Aynı ucun ilk denemesi 18:04Z'de dördüncü adımda durdu: üretilen
  `openapi.ts` biçimlendirilirken açılamadı (Windows "bilinmeyen hata"); hiçbir test koşmadı, dosya kayıtlı haline
  alındı, ikinci deneme bütünüyle geçti. Nedeni kanıtlanmadı (saniyeler önce yazılmış dosyayı o an başka bir sürecin
  tutması olası); izleme listesinde.
- **Üçüncü dalganın araç yarısı ve kapanış denetiminin birinci bölümünün düzeltmeleri bitti** (2026-12-06). Çalışan paket
  yok. Bekleyenler: `m4-measure` (2026-12-10'dan sonra), `m4-lab` (sahibin vereceği gün), kapanış denetiminin ikinci
  bölümü; pilotun günlük satırları (M3'ün 8. kalemi).
- **Sahibin üç yanıtı (2026-12-08): "gönder, kabul et, lab gününü de başlatabilirsin."**
  (a) *Gönderim.* `main` olduğu gibi gönderilir; geçmiş yeniden yazılmaz. Gönderimden önce, ilk denetimden (2026-12-05,
  1.277 commit) sonra eklenen 454 commit mekanik taramadan ve dört bağımsız okuyucudan geçti: ağaçta bulgu yok. Yalnız
  geçmişte kalan ve gönderimle yayımlanan kalemler sahibin bildikleridir (planların eski sürümlerindeki kullanım
  tahminleri ve öteki ikisi); okuyucular bunlara bir commit iletisindeki zararsız bir cümleyi ekledi (bir koşu sırasında
  oturumun kilitli olduğu). Yalnız `main` gönderilir, etiket gönderilmez; ilk CI koşuları okunur ve `docs/m3-plan.md`
  P22 (F)'ye yazılır; kabuk akışlarının CI satırları ancak ondan sonra eklenir.
  (b) *Lisans.* Bildirim dosyasında karar bekleyen beş paket koşullarıyla kabul edildi: `yanki.exe`'de
  Microsoft.Data.SqlClient'ın SNI kütüphanesi ve Microsoft.Identity.Client.NativeInterop, web uygulamasında `isbot`,
  masaüstünde `option-ext` (MPL-2.0) ve WebView2 yükleyicisini statik bağlayan `webview2-com-sys`. Uygulaması
  `m4-licence-decision` paketidir: üreteçte "sahibin kararıyla kabul edildi" listesi (karar tarihiyle; listede olmayan
  yeni bir paket yine bekler), `option-ext` için kaynağın yerini gösteren satır, WebView2 SDK'sının lisans metni,
  oturum aracısının dağıtımdan çıkarılıp çıkarılamayacağına bakış. Sürüm etiketini artık karar değil bu paketin
  birleşmesi tutar.
  (c) *Laboratuvar.* Pencere açıldı. Var olan sınama düğümünde yapılacaklar tek pakettir (`m4-lab-node`): K2a'nın beş
  denetimi (kurulum, hizmetin arızadan sonra geri gelmesi, yedek ve geri yükleme, gerçek dizinle oturum açma, panelden
  eşitleme) ve K2b'nin istemci makinesi istemeyen bölümü (gerçek pay, gerçek AMSI, K8). Laboratuvarda oluşturulacaklar
  sahibe yazıldı ve iş bitince kaldırılır: düğümde hizmet, program ve veri klasörleri, bir güvenlik duvarı kuralı,
  kendinden imzalı bir sertifika, bir paylaşım klasörü; SQL sunucusunda küçük bir veritabanı ve düğümün makine
  hesabının girişi; dizinde tek bir birim altında en çok üç deneme kullanıcısı ve bir grup. Yeni sanal makine, rol
  kurulumu, yeniden başlatma, sunucu düzeyinde SQL ayarı ve Defender ayarı yoktur. Tarayıcıdan sessiz Windows oturumu
  (etki alanı üyesi ikinci bir makine ister), masaüstünün çevrimdışı kurulumu ve güncelleme turunun laboratuvar ayağı
  K2b'nin istemci makinelerine (pilot haftasından sonra) kalır; ADFS (OIDC) laboratuvarda yoktur ve adlı istisna olarak
  durur.
- **`m4-licence-decision` birleşti** (2026-12-08; yazıldı, bağımsız okundu, düzeltildi; liderin kararlarıyla bir tur
  daha ve o turun bağımsız okuması). Üreteç sahibin kabulünü tek listede taşır (`ACCEPTED_BY_OWNER`): paket adı ve
  **kabul edilen lisansın kimliği** (lisans ifadesi; yalnız dosya gösteren iki Microsoft paketinde lisans dosyasının
  SHA-256'sı ve yerel dosyaların listesi; crate'te ayrıca onu bekleten malzeme). Sürüm kimliğe girmez: aynı lisansla
  gelen yeni sürüm kabul edilmiş kalır; ifade, metin ya da malzeme değişirse paket yeniden bekler. Bildirim dosyasında
  "Accepted by the owner's decision" bölümü beş satırdır; `option-ext` için dağıtılan sürümün kaynağının yeri (crates.io
  sayfası, arşivi ve depo commit'i; crate'in kendi üstverisinden), `webview2-com-sys` için WebView2 SDK'sının lisans
  metni (Microsoft'un aynı sürümlü paketinden, bayt bayt; crate başka SDK sürümüne geçerse üreteç durur). SDK paketinin
  `NOTICE.txt`'si yalnız kod üretme aracını kapsar, bağlanan yükleyiciyi değil; çoğaltılmaz. Oturum aracısının
  yönetilen parçası `yanki.exe`'de kalır (yerel kütüphanesi kurulmaz; çıkarılıp çıkarılamayacağına bakılmadı).
  **Liderin kararları:** (a) *sürümü bir denetim durdurur, bir kişinin hatırlaması değil*: `--check --release`,
  dosyada bekleyen paket varken 2 ile biter ve iki iş akışında etiket derlemesinin paket yüklemesinden hemen önce
  koşar; (b) *bekleyen paket `main`'i kırmızıya çevirmez* (sahibin kararı günler sürebilir; duran yalnız sürümdür):
  yalın `--check` değişmedi; (c) üretecin karar testleri CI'da ve liderin yerel doğrulamasında koşar. Bekleyen paket
  yoktur; sürüm etiketini artık lisans kararı tutmaz (imza sertifikası K3 ve M7'nin sürüm adayı ayrı koşullardır).
- **Gönderimden sonraki ilk CI koşuları (2026-12-08) ve gösterdikleri.** Kod 2026-11-26'dan beri ilk kez GitHub'ın
  makinelerinde koştu. Geçenler: istemci zinciri, betik denetimi, web'in 45 uçtan uca akışı (ikinci koşuda hepsi),
  kabuğun Rust denetimleri ve on iki senaryosunun on biri (güncellemenin on altı durumu dahil), masaüstü paketinin
  imzalanması ve imzalı paketin kurulumsuz denetimi, kullanıcıya kurulum provasının ilk yirmi denetimi (adresle
  kurulum, kısayolun kimliği, çalışırken güncelleme ve yeniden açılma, eski sürümün reddi, onarım). Gösterdiği
  kusurların hepsi düzenekte ya da testteydi; üründe kusur görülmedi:
  (1) masaüstü işlerinin kapsam adımı büyük gönderimi "masaüstüne dokunmuyor" saydı (`grep -q` ile `pipefail`:
  eşleşme bulununca kapanan boru hata sayılıyordu); düzeltildi. (2) Bildirim dosyası bir parmak izi gerideydi
  (kabuğun bildiriminde özellik değişmiş, crate kümesi aynı kalmıştı) ve liderin yerel doğrulaması bu denetimi
  koşmuyordu; dosya yeniden üretildi, denetim yerel doğrulamaya eklendi. (3) Admin dosya akışı "kaydedildi" cümlesini
  sayfanın tamamında arıyordu; cümle hem ekranda hem ekran okuyucuya duyuran bölgede durur ve yavaş makinede ikisi
  birden eşleşti; arama ana bölgeye daraltıldı, öteki akışlar tarandı (aynı tehlike yok). (4) Kurulum provasının
  betiği, hiç süreç yokken dönen boş diziyi sayamıyordu (katı kipte "hiçbir şey"in `Count`'u yoktur); düzeltildi.
  Açık kalanlar: kabuğun `basics` senaryosu koşucunun boş masaüstünde "odak alındı" der (Windows, önde başka pencere
  yokken gösterilen ilk pencereye odağı verir; kabuk pencereyi etkinleştirmeden gösterdiğini doğru bildiriyor).
  **Liderin kararı:** iddia "önde başka bir programın penceresi varken kabuk odağı almaz"dır; koşucuda senaryo önce
  başka bir programı öne alır ve öyle yargılar, sahibin makinesinde bugünkü gibi koşar. Web'in iki birim testi ikinci
  koşuda yavaş makinede düştü (eski sekme kuralının "başlamakta olan sekme" testi ve bir dosya taslağı testi);
  kusurun testte mi üründe mi olduğuna `m4-ci-web-tests` bakıyor. Kurulum provasının kalanı, makineye kurulum ve imzalı
  güncelleme turu henüz hiç koşmadı; bu bölümler koşmadan önce üç okuyucuya okutuluyor. Ürün notu (sonraki web
  toparlamasına): ekran okuyucuya "ivedi" duyuran bölge hiç boşalmıyor (son hata metni sayfada kalıyor).
- **`m4-lab-carryover` birleşti: M3'ten devreden beş denetim laboratuvarın sınama düğümünde koştu** (2026-12-08; kayıt
  `docs/m4-measurements.md` 9. bölüm; yazıldı, bağımsız okundu, düzeltildi). Çıkış kriterinin 11. satırı bu kayıtla
  karşılanır; adlı sapmalar kayıttadır (hizmet LocalSystem olarak, şifreli birim yok, SQL Server 2022, kendinden imzalı
  sertifika, tek düğüm, tek orman). Görülenler: iki kurulum yolu ve yükseltme (M3'ün hiç makinede koşmamış denetimleri
  dahil); kılavuzun kendi yolu cümle cümle; kendini durduran düğümün yeniden başlatılması ve tam açılmış düğümün istenen
  durdurmasının 0 ile bitmesi (Sistem ve Uygulama günlüğünün gerçek satırları kılavuza yazıldı); yedek, geri yükleme ve
  dizinin geri yüklenen veritabanından yeniden kurulması; Kerberos ve LDAP ile oturum (arama tabanının dışındaki kullanıcı
  iki yoldan da reddedildi; *düzeltme, 2026-12-10, kapanış denetimi:* bu cümle kaydın söylediğinden fazlasını söylüyordu.
  Arama tabanının dışında hesap açılmadı; reddedilen kullanıcı tabanın içindedir ve kaynağın kullanıcı süzgeciyle
  kapsam dışında kalır; kayıt 9.5 bunu adlı sapma olarak yazar); gerçek tarayıcıda form girişi, iki kişi arasında mesaj, çıkış; panelden başlatılan eşitleme
  (ad değişikliği göründü, dizinde kapatılan kullanıcının oturumu 9,1 sn'de bitti). Gösterilemeyenler adlarıyla durur:
  tarayıcıdan sessiz Windows oturumu (istemci makineleri, K2b) ve OIDC (laboratuvarda ADFS yok). Laboratuvar temiz
  bırakıldı; lider salt okunur durum denetimini kendisi de koştu. Bizden kalan iki eski iz bulundu ve bir sonraki
  laboratuvar paketinde kaldırılacak: M1 koşusunun süresi dolmuş yedi sertifika kopyası (ara sertifika deposunda) ve M0
  koşusunun üç kurulum günlüğü.
  **Laboratuvarın gösterdiği ürün kusurları ve liderin kararları** (paket `m4-lab-findings`):
  (a) *Açılmakta olan düğüme gelen durdurma isteği arıza sayılıyor*: süreç 4 ile bitiyor, bir arka plan hizmeti düşmüş
  yazılıyor ve Windows hizmeti yeniden başlatıyor (iki kez görüldü). Yükseltme ya da kaldırma, kurtarma eyleminin yeni
  başlattığı bir düğümü durdurursa hizmet kendiliğinden geri gelir. **Karar:** açılış bitmeden gelen durdurma istenen
  durdurmadır: süreç 0 ile biter, hiçbir hizmet düşmüş sayılmaz, olay 3851 yazılmaz.
  (b) *Kurulum "tamamlandı" diyor, düğüm hazır değil*: kılavuzun sırasıyla veritabanını `yanki migrate` kurar, hizmet
  hesabının veritabanı kullanıcısı henüz yoktur, hizmet başlar ve `/readyz` 503 verir; betik bunu söylemez. **Karar:**
  kurulum betiği hizmeti başlattıktan sonra düğümün hazır olmasını bekler; hazır değilse hangi denetimin düştüğünü yazar
  ve "kuruldu, hazır değil"i ayrı bir çıkış koduyla bildirir; kılavuzun sırası yeniden başlatma istemeden hazır bir
  düğüme varır. Betik veritabanında kimseye yetki vermez (SQL izinleri DBA'nındır).
  (c) *`/readyz` oturum açamayan hizmet hesabını "2 sn içinde yanıt vermedi" diye anlatıyor.* **Karar:** SQL denetimi
  oturum açma ve veritabanını açma hatasını adıyla söyler (hesap adı yazmadan).
  (d) *Uygulama günlüğünde olay numaraları düğümünkiler değil* (3851, 62525 olarak görünür: günlük yazıcısı numarayı
  ileti kalıbından türetiyor). **Karar:** Uygulama günlüğüne düğümün kendi olay numarası yazılır; belgelerdeki numaralar
  izleme kurallarında kullanılabilir olmalıdır.
  (e) *M4 derlemesinde `doctor`, dosya payı hiç yapılandırılmamışken de tarayıcı kanıtı yok diye Error veriyor.*
  **Karar:** tarayıcı satırı, pay satırından sert olmaz: düğüm dosya kabul edemiyorken (pay yapılandırılmamış) Warning,
  pay yapılandırılmışken bugünkü gibi Error.
  Ön koşul betiği düzeltildi (yeni kurulumda henüz kurulmamış veritabanını hata sayıyordu; var olup açılamayan
  veritabanını artık ayrı söyler). (a) ve (b) düzeltildikten sonra gerçek hizmette yeniden görülür (K2b penceresinde).
- **CI'ın gösterdiklerinin iki düzeltme paketi birleşti** (2026-12-08; ikisi de yazıldı, bağımsız okundu, düzeltildi).
  `m4-ci-desktop-fixes`: (a) `basics` senaryosu koşucuda (`DESKTOP_REAL_FOCUS=1`) önce başka bir programı öne alır,
  kabuğun kendi yoklamasıyla o programın önde olduğunu görür ve ancak sonra yargılar; sahne kurulamadıysa bunu söyler
  ("kabuğun penceresi yargılanmadı"); anahtarsız (sahibin makinesinde) bugünkü gibi koşar. (b) Kurulum provası,
  makine kurulumu varken kaldırılan kullanıcı kopyasından geriye ne kaldığını satır satır yazar (kayıt değerleri,
  bağlantı işleyicisi, kısayol, program klasörü, Windows Installer'ın kullanıcı için listelediği, kaldırma günlüğünün
  "başka istemci var" diye bıraktığı bileşenler) ve sonunda koşucuyu ürünsüz bırakır; ürünün ve işletim belgesinin ne
  yapacağına lider bu satırları gördükten sonra karar verir. (c) Yalnız gerçek kurulumun koşturduğu kodu koşmadan
  önce okuyan üç okuyucunun (her bulgu bir başka okuyucuya çürüttürüldü) doğrulanan yedi bulgusu uygulandı; bunların
  en önemlisi, koşunun imza kimliğini kaldıran adımın, kimliği üreten adım yarıda kaldığında hiçbir şey bulamayıp yine
  de "kaldırıldı" demesiydi (artık sertifikaları koşunun kendi etiketiyle de arar).
  `m4-ci-server-tests`: üç test de testin kusuruydu, üründe kusur yok. Gerçek tarayıcı testi, sağlayıcı kayıtlı olup
  "hazır değilim" (0x80070015) dediğinde ürünün sözünü doğrular (sonuç hata hükmüdür: ne "temiz" ne "zararlı");
  başka her hata bugünkü gibi testi düşürür. Ürünün bu yanıtı hiçbir yoldan "temiz"e çevirmediği ayrıca okundu
  (tarayıcı, denetim işi, kanıt, `doctor`). Kimlik dikişi testlerinde 15 sn'lik bekçi düğümün açılışını ve hazırlığı
  da sayıyordu; artık yalnız testin konusunu sayar, adım süreleri test çıktısına yazılır. **Liderin kararı:** sohbet
  yazma testleri kendi koleksiyonunda tek başına koşar (64 eşzamanlı gönderenli testi koşucuda 70 sn sürdü ve yanında
  koşan sınıfları 9–85 kat yavaşlattı).
  `m4-ci-web-tests` **gerçek bir ürün kusuru buldu**: eski sürümlü bir sekmenin "burada kullan"
  isteği, yeni sürümlü sekme henüz açılırken (yükseltme sürerken) gönderilip açılış bittikten sonra ulaşırsa, çalışan
  sekme uygulamayı o sekmeye bırakıyordu (2026-12-06 kararı yalnız "açılmakta olan" sahibi korumuştu). Düzeltme: daha
  yüksek şemalı sahip, hangi evrede olursa olsun daha düşük şemalı isteğe uygulamayı bırakmaz. Kabul edilen sonucu:
  `indexedDB.databases()` olmayan bir tarayıcıda eski sekme, yeni sekme kapanana kadar "öteki sekmeyi kapatın" notuyla
  bekler (desteklenen tarayıcıların ve WebView2'nin hepsinde bu çağrı vardır).
- **`m4-lab-node-files` birleşti: dosyalar ve gerçek tarayıcı laboratuvarın sınama düğümünde** (2026-12-08; kayıt
  `docs/m4-measurements.md` 10. bölüm; yazıldı, bağımsız okundu, düzeltildi). **Kriterin 3. satırı ve 10. satırının
  laboratuvar yarısı bu koşuyla kapanmaz**; kayıt neyin gösterilmediğini söyler.
  *Laboratuvarda istenmeyen bir değişiklik kaldı ve sahibe söylendi:* paylaşım açılınca Windows Server 2025 dosya
  sunucusu rol hizmetini kendiliğinden "kurulu" yaptı, on üç güvenlik duvarı kuralı ekledi ve on kuralın profilini
  değiştirdi. Mühendis iki dakika içinde durdu ve paylaşımı kaldırdı; rol hizmeti ve kurallar kaldı (kaldırma kendisi
  de rol ve kural değişikliğidir: karar sahibindir; tam liste liderin notlarındadır). Bu yüzden düğüm payı yerel klasör
  olarak kullandı: SMB, makine hesabının erişimi ve paylaşımın gitmesi **gösterilmedi**. Lider salt okunur durum
  denetimini kendisi koştu: bunun ve Defender'ın kendi geçmiş kayıtlarının dışında bizden bir şey kalmadı; M1'in yedi
  sertifika kopyası ve eski yedek geçmişi satırları kaldırıldı.
  *Görülenler:* 100 MiB'lık dosya gerçek tarayıcıdan (8,84 sn, kaynağın, paydaki dosyanın ve indirilenin SHA-256'sı
  eşit); klasöre erişim kesilince düğüm 3,7 sn'de fark etti, hazır kaldı (bozulmuş, 200), yükleme ve indirme 503 verdi,
  sohbet sürdü (mesaj 72 ms), erişim dönünce 5,9 sn'de toparlandı; 13.4'ün yedek sırası (yedekten önceki dosya aynı
  baytlarla iniyor, sonraki 404).
  *Tarayıcının gösterdiği üç şey ve liderin kararları* (T13 düzeltilir; paket `m4-files-av`):
  (a) **Kanıt kuralı tasarlandığı gibi hiçbir zaman geçemez; hata liderindir.** T13 (b) sınama metninin en büyük dosya
  boyutundaki arabelleğin *sonunda* algılanmasını istiyordu. Bu hiç denenmemişti (K8 geliştirme makinesinde yasaklar;
  ön çalışma sınırı yalnız süreden çıkarmıştı). Laboratuvar: Defender metni yalnız arabelleğin tamamı o metinken
  algılıyor (68 bayt geçti; 69 bayt, 4 KiB, 1 MiB, 100 MiB ve 128 MiB geçmedi). Bu, sınama dosyasının kendi tanımıdır.
  Sonuç: geçerli kanıt oluşmuyor, her dosya "taranmadı" bitiyordu. **Karar:** kanıt, sınama dosyasının tanımındaki
  hâlidir (yalnız o metin); kayıtlı sağlayıcının AMSI üzerinden algılama bildirdiğini kanıtlar, boyut hakkında bir şey
  söylemez. Boyut sınırı (128 MiB) ön çalışmanın süre ölçümüne dayanır ve belgede öyle yazılır. "Temiz" şunu söyler:
  sınama dosyasını algıladığı görülen sağlayıcıya arabelleğin tamamı verildi ve algılama bildirmedi.
  (b) **Kanıt kendiliğinden yenilenir.** Laboratuvar gösterdi: her başarılı kanıt Defender günlüğüne iki olay (1116,
  1117) ve koruma geçmişine bir kayıt bırakır, çalıştıran hesabın adıyla; başarısız kanıt hiçbir şey bırakmaz. **Karar:**
  `worker` düğümü kanıtı kendisi yeniler: saklı kanıt sağlayıcının bugünkü kimliğine ve sürümüne uymuyorsa ya da ömrü
  dolmuşsa (her açılışta değil); `doctor --prove-scanner` yöneticinin elinde kalır; kurum isterse kendiliğinden
  yenilemeyi kapatır. Belge bu olayları güvenlik ekibine anlatır.
  (c) **Kanıt yokken de tarama yapılır.** Geçerli kanıtı olmayan düğüm bugün AMSI'yi hiç çağırmıyor; "taranmadan
  indirilebilir" açıksa zararlı dosya da herkese iner. **Karar:** sağlayıcı kayıtlıysa her dosya ona verilir; algılama
  her zaman geçerlidir (dosya zararlı biter), "algılanmadı" ise kanıtsız düğümde "taranmadı" olarak kalır.
  (d) **Zararlı içeriği çoğu kez sunucunun gerçek zamanlı koruması bizden önce kaldırır.** Sınama metni yüklenince
  Defender geçici dosyayı 7 ms sonra algıladı ve 10 sn sonra karantinaya aldı; tamamlama "pay kullanılamıyor" (503)
  yanıtladı, ek bir saat "taranıyor" kaldı ve "taranamadı (süre)" bitti; zararlı listesi boş, denetim satırı yok.
  **Karar:** (1) dosya sistemi "bu dosya virüslü" derse (Windows'un bunun için ayırdığı hata kodları) dosya belgelenen
  zararlı yolundan biter (denetim satırı, olay, liste; kaynağı "dosya sisteminin koruması"). (2) Pay ulaşılabilirken
  kaydedilmiş bir parça ya da dosya yoksa bu pay kesintisi değildir: yükleme hemen sonlanır (istemci sonsuza dek
  yeniden denemez; tamamlama, sözleşmenin "bu yükleme artık yok" yanıtını verir), ek hemen "taranamadı" olur ve
  yöneticiye nedeni yazılır ("içerik paydan kayboldu; sunucunun koruma geçmişine bakın"). (3) İşletim belgesi iki
  düzeni de anlatır: gerçek zamanlı koruma pay klasörünü kapsıyorsa çoğu kez o karar verir ve Yankı bunu kaydeder;
  kurum klasörü gerçek zamanlı taramanın dışında tutarsa karar yalnız Yankı'nın taramasıdır. Hangisinin seçileceği
  kurumun güvenlik kararıdır; ürün ikisinde de doğru davranır.
  Küçük web notu (sonraki toparlamaya): pay yokken yükleme kutusu "%0 yüklendi"de bekliyor, nedenini söylemiyor.
  3. satır ve 10. satırın laboratuvar yarısı, `m4-files-av` birleştikten sonra gerçek bir paylaşımla (dosya sunucusu
  rolü olan bir sunucuda; sahibin kararı) yeniden görülür.
- **`main` doğrulandı** (2026-12-08 09:20Z, `b60a926`): web uçtan uca 45 akış, .NET 1.935 test ve 20 atlanan (sözleşme
  150, bütünleştirme 810, arama 103, birim 794, yük araçları 78), kabuk 62 test iki kez, bildirim denetimi ve karar
  testleri, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok.
- **`m4-lab-findings` birleşti: laboratuvarın gerçek hizmette gösterdiği beş kusur** (2026-12-08, `6c996ea`; yazıldı,
  bağımsız okundu, düzeltildi; kararlar yukarıda (a)–(e)).
  (a) Düğüm daha açılırken gelen durdurma istenmiş durdurmadır: süreç 0 ile biter, hiçbir hizmet "düştü" sayılmaz, 3851
  yazılmaz (çıkış gözcüsü ilk barındırılan hizmettir ve kararı durdurma başladığı anda verir; çerçevenin kendi "Hosting
  failed to start" satırı kalır ve belgede yazılıdır). Kendi nedeniyle başlayamayan düğüm bugünkü gibi hatayla biter.
  (b) `Install-Yanki.ps1` hizmeti başlattıktan sonra `/readyz`'i bekler (`-ReadyTimeoutSeconds`, varsayılan 120 sn);
  hazır değilse düğümün söylediği denetimleri yazar, `doctor`'ı yine koşturur ve 2 ile çıkar ("kuruldu, hazır değil";
  0 kuruldu ve hazır, 1 hata). SQL'de kimseye yetki vermez; işletim belgesi 4.1, DBA'nın kurulumdan önce
  hazırlayacaklarını yazılacağı biçimde verir.
  (c) `/readyz` reddedilen oturumu, hesabın açamadığı veritabanını ve eksik okuma hakkını SQL hata numarasıyla söyler;
  hesap, sunucu ve veritabanı adı yazmaz. Nedeni öğrenmek için yapılan ikinci deneme yalnız sağlıksız yanıtta ve en çok
  30 saniyede bir yapılır; sağlıklı yanıtın maliyeti değişmedi. Yeni olay 1093 (neden değişince bir kez).
  (d) Uygulama günlüğüne düğümün kendi olay numarası yazılır (1–49.999); numarasız satırlar ve kütüphanelerin satırları
  50.000–65.535 aralığında, ileti kalıbından türeyen bir numara alır. Bu, M0–M2'den kalan ortak numaraları görünür kıldı
  (1001–1005, 1101, 2101–2105 iki ayrı olayda). **Karar:** düğümün her olay numarası tek bir olayındır; paket
  `m4-event-ids` (yazıldı, okundu; çakışan dokuz numara ayrıldı, bir test yeni çakışmayı yakalar; birleşmesi sırada).
  İncelemenin bıraktığı karar: oturumların belgelenmiş aralığında (2100–2199) kalan son gelen-hat uyarısı 2111, 3405'e
  taşınır (henüz yayın yok; aralıklar belgelerde söylendiği gibi kalsın).
  (e) Pay yapılandırılmamışken `doctor`'ın tarayıcı satırı Warning'dir.
  Sonraki laboratuvar penceresinde gerçek hizmette görülecekler: (a); (b) veritabanı kullanıcısı olmayan hesapla
  "sql: Unhealthy … (SQL error 4060)" ve çıkış 2, yetki sonradan gelince düğümün yeniden başlatılmadan hazır olması;
  (d) Uygulama günlüğünde 3851'in kendi numarasıyla görünmesi.
  *Doğrulamada bir kalan:* `6c996ea`'nın tam doğrulamasında (10:20Z) paketin eklediği bir test düştü: açılışta düşen
  hizmet için çıkış kodu (4) ve neden doğruydu, ama 3851 satırı o düğümün günlük dosyasında on saniyede bulunamadı;
  sonraki tam koşuda geçti. Karar doğru verildiğine ve olay aynı çağrıda yazıldığına göre kusur kararda değil, satırın
  nereye yazıldığındadır. Liderin kanıtlanmamış tahmini: aynı süreçte kurulan düğümler (yalnız testlerde olur) günlük
  yazıcısını paylaşıyor ve bir düğümün satırı ötekinin klasörüne düşebiliyor. `m4-stop-start-log` nedeni kanıtlar ve
  kaynağında düzeltir (çalışıyor).
- **CI'ın gösterdiklerinin iki paketi daha birleşti** (2026-12-08).
  `m4-ci-web-tests` (`25f0e89`; karar turu bağımsız okundu ve düzeltildi): sekme kuralının düzeltmesi (yukarıda) ve
  koşucuda düşen web testleri. Zaman çizelgesinin üç testi şansa beklemiyor, işi ağır (bin mesajlık pencere on kez
  yeniden çiziliyor): bir işlemcinin çeyreğinde beş saniyelik varsayılan sınır doluyor. Bu üç teste ölçümden çıkan
  açık bir sınır verildi (60 sn; işlemcinin sekizde birinde en uzunu 33 sn). Turun okuyucusu daha önemlisini buldu:
  "atlama okundu imlecine dokunmaz" denetimi hiçbir üründe düşemezdi (sınama verisinde imleç zaten en yeni mesajdaydı).
  Düzeltildi; atlama kuralı üründen çıkarılınca test artık düşüyor.
  `m4-desktop-contexts` (`65a5368`; yazıldı, bağımsız okundu, düzeltildi): **karar uygulandı, iki kurulum türü hiçbir
  bileşeni paylaşmaz.** Paketin sekiz bileşeninin her biri kullanıcı kurulumu ve makine kurulumu için ayrı kimlikle
  iki kez vardır (16 bileşen, kurulum türü koşuluyla). Prova iki kaldırma sırasını artık kaydetmez, doğrular: makine
  kurulumunun yanında kaldırılan kullanıcı kopyasından bir şey kalmaz ve makine kurulumuna dokunulmaz; tersi de.
  Yayın olmadığı için bileşen kimlikleri serbestçe değişti; provanın "eski" paketi aynı kaynaktan üretildiğinden bu
  değişiklikten önceki bir paketten yükseltme sınanmış olmaz (öyle bir paket dağıtılmadı).
  Güncelleme turunun kurulu kabuğa bağlanamaması: belgelenmiş ve olası neden, WebView2 150'den beri yükseltilmiş
  süreçte `WEBVIEW2_*` ortam değişkenlerinin yok sayılmasıdır (koşucu yükseltilmiş koşar). Ama değişken geliştirme
  makinesinde yükseltilmemiş koşuda da (158; uygulama kendi argümanlarını verirken) kapıyı açmadı ve bu açıklanamadı.
  Tur artık koşucuda kapıyı WebView2'nin makine ilkesiyle açar (yalnız koşucuda, yalnız turun iki adımı boyunca; ürün
  derlemesinin kendi hata ayıklama anahtarı yine yoktur) ve bir adım düşerse kendini anlatır (kabuk yaşıyor mu, komut
  satırları, ilke değeri, kabuğun günlüğünün son satırları).
  **Liderin kararları:** (1) İlke yolu kanıtlanmış değildir; sıradaki koşucu günlüğü karar verir. Tarayıcı sürecinin
  komut satırında kapı argümanı varken bağlantı reddediliyorsa neden başka yerdedir; argüman yoksa ilke de
  uygulanmamıştır ve tur, üründe değişiklik istemeyen yedek yola geçirilir (ön yüz `/chat/<koşu kimliği>`
  gezinmesinde oturumu kurar, kurulu kabuk o bağlantıyla açılır, işaret aynı kökenden okunur). (2) İki tür bir
  kullanıcıda yan yanayken `SERVER_URL` verilmeden kurulmuş makine kopyası kullanıcı kopyasının adresini kullanır
  (uygulama önce makinenin, yoksa kullanıcının kurulum adresine bakar). Kabuk değiştirilmez: bu bir geçiş durumudur,
  işletim belgesi 17.1 iki etkiyi de söyler (bağlantıların kullanıcı kopyasını açması, adres).
- **Kabuğun penceresi başka programın önüne geçiyordu: neden bulundu ve üründeydi** (`m4-desktop-focus`; yazıldı,
  bağımsız okundu, düzeltildi; karar turu çalışıyor). Kabuk penceresini pencere kitaplığının gösterme çağrısıyla
  gösteriyordu; kitaplık "odak alma" işaretini pencere kurulurken siliyor, sonraki her gösterme etkinleştiren gösterme
  oluyordu. Geliştirme makinesinde Windows'un ön plan kilidi (yakın zamanda girdi var) isteği hep reddettiği için hiç
  görülmedi; bir süredir klavyeye ve fareye dokunmamış kişi koşucunun durumundadır ve önündeki pencere klavyeyi
  Yankı'ya kaptırırdı. Düzeltme: kabuk kendi kendine gösterdiği pencereyi etkinleştirmeyen göstermeyle gösterir.
  **Liderin kararları:** (1) Kişinin kendi başlattığı açılış kişinin işidir (Başlat menüsü, kısayol, `yanki://`
  bağlantısı; `--background` ve `--after-update` olmadan): pencere eskisi gibi öne gelmeyi ister ve kararı Windows
  verir (Yankı'yı açıp başka pencereye geçmiş kişinin klavyesi alınmaz; kabuk zorlamaz, yeniden denemez). Sessiz
  gösterme kimsenin istemediği pencere içindir: güncellemeden sonraki yeniden açılış. Tepsi tıklaması, ikinci
  başlatma, bildirim ve bağlantı pencereyi öne getirir. (2) `basics` senaryosu güncellemenin yeniden açılışını
  yargılar: iddia, Yankı kendini yeniden başlattığında kişinin önündeki pencerenin klavyeyi kaybetmemesidir. Kişinin
  kendi açılışının öne gelip gelmediği koşucuda yargılanmaz (koşucunun girdi durumuna bağlıdır, ürüne değil).
  (3) Kabul edilen sınır: sessizce gösterilmiş pencereyi kitaplık "gizli" sanmayı sürdürür. O sırada bayrak değiştiren
  bir kitaplık çağrısı pencereyi gizler (kural `ui.rs`'te yazılıdır; kabuk bugün böyle bir çağrı yapmıyor) ve kişinin
  ilk tıklamasında bir yeniden çizim görülebilir; koşucuda ve sonraki laboratuvar penceresinde bakılır.
- **`main` doğrulandı** (2026-12-08 10:46Z, `25f0e89`): web uçtan uca 45 akış, .NET 1.947 test ve 20 atlanan (sözleşme
  150, bütünleştirme 819, arama 103, birim 797, yük araçları 78), kabuk 62 test iki kez, bildirim denetimi ve karar
  testleri, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok.
- **Gönderimden sonraki ikinci CI turu (2026-12-08, `81dd42b`) ve gösterdikleri.** CI'ın dört işi de yeşil (sunucu,
  kurulum betikleri, uçtan uca, istemciler). Masaüstü: kurulum provası iki kaldırma sırasını da doğruladı (makine
  kurulumunun yanında kaldırılan kullanıcı kopyasından kayıt, bağlantı işleyicisi, kısayol, klasör, Windows Installer
  kaydı kalmadı, "başka istemci var" diye tutulan bileşen yok; tersi de). Güncelleme turu ilk kez gerçekten kurulu ürün
  kabuğunda koştu: kapı WebView2'nin makine ilkesiyle açıldı (yukarıdaki karar (1) koşucuyla sonuçlandı, yedek yola
  gerek yok; ortam değişkeninin neden işlemediği açıklanmamış olarak kalır) ve `installed`, `signedin`,
  `changedpackage`, `unknownkey`, `othersigner`, `published`, `installrefused` geçti. `positive` düştü ama güncelleme
  gerçekte başarılıydı (0.0.65535 → 0.1.0; yeni sürüm `--after-update` ile tepside açıldı): Windows Installer'ın
  Restart Manager'ı kabuğu teslimden 0,3 sn sonra oturum sonu yoluyla kapattı, tur ise yalnız sınama derlemesinin
  sahte kurucusuyla yazılan bir günlük satırını bekliyordu. `basics` bilinen kusurla düştü (düzeltmesi
  `m4-desktop-focus`).
  `m4-update-round-rm` (birleşti; yazıldı, bağımsız okundu, düzeltildi): `positive` eski kabuğun iki bitiş yolunu da
  kabul eder ve hangisi olduğunu yazar (kabuğun kendi gözetimi; ya da kurucunun kapatması: oturum sonu satırı, ardından
  düzenli çıkış ve çıkış kodu 0 aranır); yeni sürümü kurucunun başlattığı ayrıca doğrulanır. `positive`'den sonraki
  adımlar (hiç koşmamışlardı) gerçek kurulumun davranışına karşı okundu.
  **İki ürün bulgusu ve liderin kararları** (paket `m4-desktop-installer-close`; kabuğun aynı dosyalarına dokunan
  `m4-desktop-focus` birleşince başlar): (a) Kurucu kabuğu kapatırken sayfaya süre kalmıyor (0,5 ms; kabuğun kendi
  kapanışında 300 ms). **Karar:** kabuğu ne sonlandırırsa sonlandırsın (kendi kapanışı, tepsiden çıkış, Windows
  oturumunun bitmesi, kurucunun kapatma isteği) sayfaya haber verilir ve aynı sınırlı süre tanınır; Windows'un
  kapanışı bu sınırın ötesinde bekletilmez. (b) Kurulum, kabuk kapatıldıktan sonra başarısız olursa Yankı kapalı kalır
  (eski sürüm kuruludur ama çalışmaz; kişi mesaj kaçırdığında fark eder). BT'nin makine kurulumunu kendi aracıyla
  güncellemesinde de kapatılan kabuğu geri getiren bir şey yoktur. **Karar:** çalışan bir Yankı'yı kapatan kurulumdan
  sonra Yankı, kişi bir şey yapmadan yeniden çalışır: başarıda yeni, başarısızlıkta eski sürüm; kimsenin istemediği
  pencere olarak (tepsideyse tepside, değilse öne geçmeden); her yolda tek kopya; başarısız kurulum kendiliğinden
  yeniden denenmez (bugünkü kurallar). Düzenek paketin kurallarını bozmaz (ertelenmiş eylem, hizmet, zamanlanmış görev,
  Run anahtarı yok) ve yalnız kurulumun kapattığını geri getirir (çökme ya da yeniden başlatmadan sonra değil: oturum
  açılışında başlamak kişinin kendi ayarıdır). Windows'un yol vermediği bir durum çıkarsa paket önce bunu bildirir;
  belge BT'ye ne olacağını söyler.
- **Kabuk ön planı hiçbir yolda zorlamaz** (`m4-desktop-focus`'un karar turunun okuyucusu buldu; ikinci küçük tur
  çalışıyor). Kişinin çalışan kabuk üzerindeki işi (tepsi tıklaması, bildirim, ikinci başlatma, bağlantı) pencere
  kitaplığının odak çağrısıyla bitiyordu; o çağrı, Windows ön planı vermezse oturuma yapay bir Alt tuşu gönderip
  yeniden deniyor: kişi o an hangi programdaysa oraya bir tuş basılmış olur. **Karar:** kabuk hiçbir yolda zorlamaz ve
  yapay girdi göndermez; pencere gösterilir, ön plan olağan çağrıyla bir kez istenir, kararı Windows verir. Olağan
  durumda Windows'un bu yollarda isteği neden kabul ettiği kaynaklardan gösterilir; bir yolda kabul etmeyecekse paket
  durur ve bildirir. Ayrıca sınama koşularının kabukları tek kopya kanalında karşılaşabiliyordu (kanal uygulamanındır,
  veri klasörünün değil): koşum artık başka bir kabuk çalışırken başlatmayı reddeder.
- **`m4-stop-start-log` birleşti: her düğüm kendi günlük yazıcısının sahibidir** (neden kanıtlandı; liderin tahmini
  doğruydu). Günlük kitaplığı, bizim kayıt biçimimizle, süreç genelindeki tek yazıcı üzerinden yazıyordu: aynı süreçte
  kurulan her düğüm onu değiştiriyor, sonradan oluşan bir kategori o an kimin yazıcısı geçerliyse onu alıyor, kapanan
  düğüm kendi yazıcısını değil o an geçerli olanı kapatıyordu. Üretimde bir süreç bir düğümdür ve bu görülmez;
  testlerde bir düğümün olayı ötekinin klasörüne düşüyor ya da kayboluyordu (3851 testi düzeltmeden önce on koşunun
  dördünde düştü, sonra on beşte on beş geçti). Düzeltme: düğümün yazıcısı kendi kabına verilir, istek günlüğü de onu
  kullanır. Gerçek düğümün günlüğü satır satır aynıdır (aynı hedefler ve ayarlar, çıkışta boşaltma; açılış hatası
  bugünkü yerine yazılır). Yan sonuçlar: bir düğümün günlük dosyası kapanışla birlikte tam ve kapalıdır (testlerdeki
  bekleme kaldırıldı); oturum kapatma testinin "belirteç günlüğe yazılmaz" denetimi artık gerçekten kendi düğümünün
  günlüğüne bakar; testlerin geçici klasörde bıraktığı artıkların (iki haftada 4.112 klasör, 95 MB: dosya kapanmadığı
  için silinemiyordu) nedeni de buydu, lider eskileri temizler.
- **`m4-event-ids` ve `m4-ci-file-tests` birleşti.** Olay numaraları yukarıda ((d) ve 2111 kararı). Dosya yolu
  testleri: ürün doğruydu (gönderim ile hüküm aynı konuşma satırında sıraya girer: denetim gönderimden önce biterse
  durum mesajın kendisiyle gelir, sonra biterse değişiklik olarak; arada pencere yok). Test artık sırayı kendisi
  belirler; bağımsız okuyucu "taranmadı" hükmünün gönderimden sonra değişiklik olarak ulaştığını hiçbir testin
  göstermediğini buldu, o da eklendi (sınıf iki işlemcide yirmide yirmi).
- **İzleme listesine:** istemci deposunun yakınsama özellik testi bir tam doğrulamada 30 sn sınırını aştı (tek başına
  2 sn; otuz ayrı tohumla otuzda otuz geçti; o an makinede dört paket çalışıyordu). Zaman aşımına uğrayan özellik testi
  tohumunu yazmadığı için hiçbir şey söylemez: yinelerse test tohumu başta yazacak biçimde değiştirilir.
- **`main` doğrulandı** (2026-12-08 11:28Z, `60c3dcf0`: olay numaraları ve dosya testleriyle; .NET 1.947 test ve 20
  atlanan, web 45 akış, kabuk 62 test iki kez, kalan yok) ve yeniden (2026-12-08 11:44Z, `0b6db35d`: günlük yazıcısı düzeltmesi ve güncelleme turuyla; .NET 1.949 test ve 20 atlanan (sözleşme 150, bütünleştirme 821, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 62 test iki kez, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok).
- **Üçüncü CI turu (2026-12-08, `4604a82f`): imzalı güncelleme turu gerçek kurulu üründe baştan sona geçti.** CI'ın
  dört işi yine yeşil. Masaüstü kurulum işi ilk kez bütünüyle yeşil (`[updatereal] passed`): kurulum; kurulu kabukta
  oturum; üç ret (değiştirilmiş paket, bilinmeyen anahtar, başka imzacı); yayın; kurucunun reddi (1625: uygulama açık
  kalır, durum "başarısız"); güncelleme (0.0.65535 → 0.1.0: eski kabuğu kurucu teslimden 304 ms sonra kapattı, yeni
  sürümü 2,4 sn sonra `--after-update` ile tepside başlattı; sabitlenmiş adres ve WebView2 profili yerinde); oturum
  güncellemeden sonra geçerli (200, yeniden giriş yok); yerel veri yerinde (IndexedDB ve localStorage işaretleri, aynı
  kullanıcı, aynı oturum); eski sürüm teklifi kurulmaz; kaldırma 0. Kurulum provası iki kaldırma sırasını yine doğruladı.
  Çıkış kriterinin güncelleme satırının CI ayağı budur; laboratuvar ayağı (gerçek istemci makinesi, vekil sunucu, kurum
  CA'sı) K2b penceresindedir. Kabuk işinde yalnız `basics` düştü (bilinen kusur; düzeltmesi bu kayıtla birleşti).
- **`m4-desktop-focus` birleşti** (yazıldı, bağımsız okundu, düzeltildi; iki karar turu, ikisi de bağımsız okundu).
  Bugün geçerli olan: kabuğun kendi kendine gösterdiği pencere (güncelleyicinin yeniden açılışı) etkinleştirilmeden
  gösterilir; kişinin kendi açılışı tek bir olağan göstermedir; kişinin çalışan kabuk üzerindeki işi (tepsi, bildirim,
  ikinci başlatma, bağlantı) pencereyi gösterir ya da geri yükler ve ön planı bir kez, olağan çağrıyla ister. Pencere
  kitaplığının odak çağrısı, yapay girdi ve ön plan kilidini değiştiren çağrılar kabukta bir derleme kuralıyla
  yasaktır. Klavyenin sayfaya geçmesi etkinleşmenin kendisiyle olur (kaynaklardan gösterildi). Sınama koşumu başka bir
  kabuk çalışırken başlatmayı reddeder.
  **Liderin kararı (son turun bulgusu):** bu yolların hiçbiri hiçbir yerde koşmuyordu (geliştirme makinesinde pencere
  hiç etkinleştirilmez; koşucunun senaryo listesinde yoktu). `desktop.yml`'ye iki adım eklendi: ürünün akışları kabukta
  (`session message files reconnect leaving`) ve pencere ile çıkış akışları (`presence draftquit sessionend updatewait
  focus`). İkisi de koşucuda ilk kez koşacak; düşen olursa önceki CI turları gibi okunur ve kaynağında düzeltilir.
  `focus`, ikinci başlatmanın pencereyi başka bir program öndeyken gerçekten öne getirdiğini ister ve Windows isteği
  vermediyse düşer. Koşucuda sınanamayan: tepsiye sol tıklamada Windows'un ön planı vermesi yalnız Explorer'ın hakkı
  devretmesine dayanır (bunu söyleyen bir üretici sayfası bulunamadı; Microsoft'un kendi örnekleri aynı çağrıyı yapar).
  K2b penceresinde elle bakılır; kabul edilen sınır (sessiz göstermeden sonraki ilk tıklamada yeniden çizim) da orada.
- **`m4-files-av` yazıldı, bağımsız okundu, düzeltildi; liderin kararları ve karar turu** (tur çalışıyor; dal eski bir
  tabandaydı, tur onu bugünkü `main`'e de getirir). Kurulan: kanıt sınama dosyasının kendisidir ve dosya sınırından
  bağımsızdır; `worker` kanıtı kendisi yeniler (kanıt yokken, sağlayıcı ya da sürümü değişince, son deneme
  başarısızken, ömrün sonuna yaklaşınca; yalnız yeniden başladı diye değil; başarısız deneme 1 dakikadan 1 saate
  uzayan aralıkla yinelenir ve bir kez söylenir; anahtar `Yanki:Files:ScannerProofAutomatic`; varsayılan ömür 30 gün:
  düğüm başına ayda yaklaşık bir koruma geçmişi kaydı ve sağlayıcı sürümü değiştikçe birer tane); kanıt yokken de her
  dosya sağlayıcıya verilir; dosya sisteminin "virüslü" yanıtı (Windows hata kodları 225 ve 226) her adımda zararlı
  yoluna gider; pay ulaşılabilirken içerik yoksa yükleme hemen biter (404, "içerik kayboldu"), gerçek kesinti 503
  kalır (ayrım: iki bakış, arada 2 sn, payın durumu iki uçta da "var"). Okuyucunun on bulgusundan yedisi düzeltildi:
  en önemlileri, kanıt çağrısının bakım döngüsünü tutabilmesi (artık yanında koşar, takılırsa yeni olay 4323) ve
  tamamlaması yarıda kalmış sağlam bir yüklemenin "kayboldu" sayılabilmesiydi. Yeni olaylar 4319–4323.
  **Liderin kararları:** (1) Yükleme sürerken sunucunun korumasının reddettiği dosya da zararlı listesinde görünür
  (gerçek zamanlı koruma açıkken zararlı dosyanın olağan sonu budur; bugün yalnız denetim kaydında ve olaylardaydı):
  kim, ne zaman, bildirilen ad ve boyut, içerik yok. (2) Sağlayıcı hatası, kanıt olsa da olmasa da sağlayıcı
  hatasıdır: yeniden denenir, denemeler bitince "taranamadı: tarayıcı hatası"; kanıtsız düğümde yalnız "algılanmadı"
  yanıtı "taranmadı" biter. (3) Sözleşmenin açıklamaları kurala uyar: `coversLimit` adı kalır ve hep doğrudur (kanıt
  boyut hakkında bir şey söylemez), yönetim ayrıntısına `content-missing` eklenir; kilit liderin ayrı commit'idir.
  (4) İndirme sürerken gelen "virüslü" yanıtı dosyayı zararlı bitirir ve bağlantıyı keser (yarım dosya bütün
  sanılmasın); baytların gönderilme biçimi değişmez.
- **Başlayan iki paket:** `m4-desktop-installer-close` (yukarıdaki (a) ve (b): önce üretici belgelerinden inceleme,
  inceleme sınırların izin vermediği bir şey isterse yazmadan önce lidere döner) ve `m4-deps-alerts` (deponun gösterdiği
  on dokuz bağımlılık uyarısı, hepsi istemci kilit dosyasında, çoğu geliştirme araçları: önce "kişiye giden bir şey
  etkilendi mi" tablosu, sonra uyarıyı kapatan en küçük güncelleme).
- **`main` doğrulandı** (2026-12-08 12:24Z, `b2d18e77`: masaüstü odak düzeltmesi ve koşucunun iki yeni adımıyla; .NET 1.949 test ve
  20 atlanan (sözleşme 150, bütünleştirme 821, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 63 test iki
  kez, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok).
- **Dördüncü CI turu (2026-12-08, `4650efe1`): odak düzeltmesi koşucuda kanıtlandı, kabuğun akışları ilk koşularında
  geçti.** Masaüstü: `basics` başka bir program gerçekten öndeyken geçti (kabuğun kendi gösterdiği pencere ön planı
  almadı); on iki senaryonun hepsi, kabuktaki beş ürün akışı (`session`, `message`, `files`, `reconnect`, `leaving`) ve
  `presence`, `draftquit`, `sessionend`, `updatewait` geçti; imzalı güncelleme turu ikinci kez baştan sona geçti.
  Tek düşen `focus` akışıdır ve akışın kendi hatasıdır: ürün doğru davrandı (ikinci başlatma pencereyi öne getirdi,
  Windows isteği verdi, açık sohbet okundu sayıldı), akış ise tepsi sayacını okumadan *önce* aldığı değerle
  karşılaştırıyordu. Paket `m4-desktop-focus-flow` (çalışıyor) bunu düzeltir ve akışın hiç koşmamış kalanını okur.
  CI: sunucu, kurulum betikleri ve uçtan uca yeşil; istemci işi çekirdeğin bir dosya testinde düştü (reddedilen bir
  dosyanın yanındaki sağlam dosyanın yüklemesi bitmeden durumu denetliyor; önceki üç koşuda geçmişti). Bunun testin
  hatası mı, yoksa sağlam dosyanın takılı kalabildiği gerçek bir kusur mu olduğunu paket `m4-ci-core-files-test`
  (çalışıyor) kanıtıyla söyler.
- **`m4-deps-alerts` birleşti: deponun on dokuz bağımlılık uyarısının hepsi kapandı** (yazıldı, bağımsız okundu; karar
  turu da bağımsız okundu, bulgu yok). **Kişiye giden hiçbir şey etkilenmemişti:** uyarıların hepsi lint, test ve
  derleme araçlarındaydı (web paketine giren tek parça derleme aracının ön yükleme yardımcısıdır ve hiçbir uyarı onunla
  ilgili değildir); uyarıların anlattığı saldırıların hiçbiri bu araçları kullandığımız biçimde bize ulaşmıyor. On yedi
  uyarı yalnız kilit dosyasının değişmesiyle kapandı (hiçbir aralık oynamadı; web paketi bayt bayt aynı). **Liderin
  kararı (kalan ikisi, bir lint aracının alt bağımlılığı):** uyarı "kapatıldı" diye işaretlenmez ve geçersiz kılmayla
  zorlanmaz; iki lint aracı düzeltilmiş hattaki ilk sürümlerine alınır ve yeni kurallarının gösterdiği üç yer kaynakta
  düzeltilir (iki testte gerçek tür denetimi; web derlemesinin uyarı kancası yeni adına taşındı ve eskiden durdurduğu
  uyarıyı durdurduğu, geçirdiğini geçirdiği denemeyle gösterildi). İzleme listesine: `files-unscanned` web akışı bir
  tam koşuda düştü, tek başına geçti (dosyanın "taranmadı" durumunu bekleyip önizleme işaretini denetliyor; işaret
  küçük resmin kendi denetimiyle ayrı gelir); `m4-files-av` birleşince bakılır.
- **`main` doğrulandı** (2026-12-08 13:11Z, `f22d0f78`: .NET 1.949 test ve 20 atlanan, web 45 akış, kabuk 63 test iki
  kez, bildirim denetimi, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok).
- **`m4-files-av` birleşti** (2026-12-08; yazıldı, bağımsız okundu, düzeltildi; karar turu da bağımsız okundu ve
  düzeltildi; sözleşme kilidi liderin ayrı commit'iyle yenilendi: yalnız açıklamalar ve yönetim ayrıntısına eklenen
  `content-missing` değeri değişti). Kararların dördü de kuruldu: yükleme sürerken reddedilen dosya zararlı listesinde
  görünür (ek satırı o anda son hâliyle yazılır: içerik yok, özet yok, mesaja bağlanamaz, hiçbir iş onu "yapılacak"
  saymaz; `createdAt` bu dosyada reddin anıdır); sağlayıcı hatası kanıtsız düğümde de yeniden denenir ve "taranamadı:
  tarayıcı hatası" biter; indirme sürerken gelen "virüslü" yanıtı dosyayı zararlı bitirir ve yanıtı keser (baytlar aynı
  yoldan gider; 100 MiB indirme önce 122/123 ms, sonra 125/110 ms); belgeler ve sözleşme açıklamaları kurala uyar. Turun
  okuyucusunun bulduğu en önemli şey: reddedilen yüklemenin geçici dosyası silinemezse (aynı anda başka bir parça
  yazılıyorsa) "içerik silindi" işaretleniyor ve virüslü dosya payda sonsuza dek kalabiliyordu; artık işaret yalnız
  geçici dosya gerçekten gidince konur, kalanı temizlik geçişi siler. Ayrıca saklanan özetin yokluğu boş değer diye
  okunuyordu (denetim satırına boş özet yazılabiliyordu); kaynağında düzeltildi.
  Sonraki laboratuvar penceresinin denetim listesi paketin raporundadır (kanıtın 68 baytta ve 128 MiB sınırında
  tutması, kanıtın kendiliğinden yenilenmesi, gerçek zamanlı koruma açık ve kapalıyken yükleme, gerçek paylaşımda
  225/226'nın hangi adımda geldiği, paylaşım kesintisinin 503 kalması, takılan kanıt çağrısının 4323'ü).
  Takip paketi `m4-files-followups` (başladı): bir dosyanın son durumu yazıldıktan sonra kalan adımların (denetim
  satırı, olaylar, içeriğin kaldırılması) isteği yapan gitse de sonuna kadar koşması (parça adımında düzeltildi,
  tamamlama adımında açık); bir kez düşen `files-unscanned` web akışı; iki küçük web notu (ekran okuyucu duyuru
  bölgesinin hiç boşalmaması; paylaşım kesintisinde yükleme kutusunun nedenini söylememesi).
- **`m4-desktop-installer-close` birleşti** (yazıldı, bağımsız okundu, düzeltildi). Kurulan: (a) kabuğu ne
  sonlandırırsa sonlandırsın sayfa aynı sınırlı anı alır (oturum sonu iletisinde, ilk iletiden sayılan 300 ms'nin
  kalanı kadar, en çok 1 sn; Windows bu iletilere beş saniye tanır). İncelemenin gösterdiği: taslaklar yazıldıkça zaten
  saklanıyor (son değişiklikten 400 ms sonra); bu an olmadan kaybolabilecek olan yalnız son 400 ms'dir. (b) Kabuğun
  kendi güncellemesi başarısız olursa paketin ölümcül hata eylemi kurulu kalan eski sürümü başlatır (hemen çalışan,
  kişi adına çalışan bir eylem; paketin kuralları bozulmadı); Yankı tepside ya da öne geçmeden geri gelir, hata notu
  gösterilir, kendiliğinden yeniden denenmez. Kabuğun başlatmadığı kurulum (BT masada, ya da paketi elle çalıştıran
  kişi) için kabuk yalnız kurucunun kapatma isteğinde Windows'un Yeniden Başlatma Yöneticisi'ne kaydolur (çökme,
  donma ve bilgisayarın yeniden başlaması için değil; kalıcı hiçbir şey yazılmaz). Her yolda tek kopya: çalışan
  kabuğa ulaşan böyle bir başlatma pencere göstermez. Güncelleme turuna iki adım eklendi: geç başarısız olan kurulum
  (gerçekten dosyalar değiştikten sonra düşen, koşunun kendi imzaladığı atılacak bir paket) ve makine kurulumunun
  dışarıdan güncellenmesi.
  **Liderin kararları:** (1) *Kabul edilen sınır, yöneticinin bilmesi gereken:* yazılım dağıtım aracı kurulumu SYSTEM
  hesabıyla başka bir oturumdan çalıştırdığında Windows, kişinin oturumundaki Yankı'yı ne kapatabilir ne yeniden
  başlatabilir (Microsoft'un belgesi). Açık Yankı açık kalır, kurulum 3010 ile biter, yeni sürüm bilgisayar yeniden
  başlayınca çalışır. Bunu aşmanın yolu kurucunun içinde SYSTEM hesabıyla çalışan bir eylemdir; paketin kuralı bunu
  yasaklar (kurucu bildirimsel ve denetlenebilir kalır) ve kural değişmez. BT güncellemeyi kimsenin çalışmadığı saatte
  dağıtır ya da yeniden başlatmayı planlar; işletim belgesi 17.5 bunu söyler. Paket bu noktada incelemeden sonra
  durup sormalıydı (görev öyle diyordu); karar şimdi verildi ve sahibe söylenir. (2) Yeniden Başlatma Yöneticisi'nin
  kişinin kendi oturumundaki yeniden başlatması koşucuda gösterilemez (koşucunun kabuğu yükseltilmiş çalışır ve
  Windows yükseltilmiş uygulamayı yeniden başlatmaz): adım bunu "gösterilmedi" diye yazar, belge "Microsoft'un
  belgesinden çıkarılmıştır" der, ve K2b penceresinde gerçek bir istemci makinesinde elle bakılır (paket elle
  çalıştırılır; Yankı kendiliğinden, tek kopya olarak, öne geçmeden geri gelmelidir). Görülene kadar bu yol kanıtlı
  sayılmaz.
- **Beşinci CI turu (2026-12-08, `2ac934a4`).** Deponun açık bağımlılık uyarısı kalmadı (0). İstemci işi ve masaüstü
  kurulum işi yeşil (imzalı güncelleme turu üçüncü kez baştan sona geçti). Sunucu işi bir dosya yolu testinde düştü:
  dosya ve küçük resmi yüklenmiş, denetlenmiş, öteki üye indirmişken iki yükleme oturumu satırından biri sayım anında
  hâlâ tablodaydı (önceki dört koşuda geçmişti). Testin erken sayması mı, yoksa tamamlanmış bir dosyanın oturum
  satırının geride kalabilmesi mi olduğunu paket `m4-ci-upload-session-row` (çalışıyor) kanıtıyla söyler. Çekirdeğin
  önceki turda düşen dosya testi için `m4-ci-core-files-test` döndü: ürün doğru, test hatalıydı (reddedilen dosyanın
  yanındaki sağlam dosya kendi başına biter; test, beklemediği bir durumu denetliyordu ve işlemcinin çeyreğinde onda on
  düşüyordu); düzeltilmiş test yüzde yüz geçer ve "başarısız dosya varken mesaj kuyruğa girmez" denetimi artık
  onaylanıp kuyruktan çıkmış bir mesajı da yakalar. Birleşmesi sıradaki doğrulamayladır.
- **`main` doğrulandı** (2026-12-08 13:49Z, `2e9e234b`: dosya ve tarayıcı paketi, yenilenen kilit ve kurulum paketiyle;
  .NET 1.965 test ve 20 atlanan (sözleşme 150, bütünleştirme 837, arama 103, birim 797, yük araçları 78), web 45 akış,
  kabuk 68 test iki kez, bildirim denetimi, ilk yük 246,85 kB, çekirdek 35,60 kB; kalan yok).
- **Altıncı CI turu (2026-12-08, `66590d7a`): dosya ve kurulum paketleri koşucuda ilk kez koştu; yedi kırmızının
  hepsi bir pakete ya da hazır bir düzeltmeye bağlandı.** Bilinen ve düzeltmesi bu kayıtla birleşen ikisi: çekirdeğin
  dosya testi (`m4-ci-core-files-test`) ve `focus` akışı (`m4-desktop-focus-flow`: akış artık iki ikinci başlatmadan
  önce de başka bir programın önde olduğunu görür ve önde bırakır, sayacı olması gereken değerle karşılaştırır,
  devretmeyen başlatmayı ve kilitli ya da kopuk koşucu oturumunu adıyla söyler). Bilinen ve düzeltmesi birleşmeyi
  bekleyen: dosya yolu testinin oturum satırı sayımı (`m4-ci-upload-session-row`: **ürün doğru, test erken sayıyordu**;
  oturum satırı, hüküm yazılıp duyurulduktan sonra denetim işinin son adımı olarak silinir, bilerek; geride kalan
  satırın maliyeti yoktur; veri modeli belgesi artık bu sırayı söyler). Yeni dördü: (1) bir uç nokta testinde düğüm
  "açılmadan çıktı" ve (2) çok düğümlü bir testte gönderim "hizmet geçici olarak kullanılamıyor" yanıtını aldı:
  `m4-ci-server-tests-3` (çalışıyor) ikisinin de testin mi ürünün mü kusuru olduğunu kanıtıyla söyler (yavaş
  makinede açılamayan düğüm birinci derecede ürün kusuru olurdu); (3) web'in dosyalarda klavyeyle gezinme akışı resmin
  "aç" düğmesini 15 sn'de bulamadı: `m4-files-followups`'ın turuna verilir (aynı akışlar); (4) güncelleme turunun yeni
  adımı için bilerek bozulan paket imzalanamadı (koşumun değiştirme betiği dosyayı açık tutuyordu; geliştirme
  makinesindeki ön denetim imzacının yerine dosyayı tek başına istemeyen bir vekil kullandığı için bunu göremezdi):
  `m4-update-round-failpkg` (çalışıyor) koşumu düzeltir ve iki yeni adımı yeniden okur. Kurulum provası ve turun
  `installrefused`'a kadarki adımları yine geçti.
- **`main` doğrulandı** (2026-12-08 14:13Z, `630981ac`: çekirdek testi ve `focus` akışı düzeltmeleriyle; .NET 1.965
  test ve 20 atlanan, web 45 akış, kabuk 68 test iki kez, bildirim denetimi, ilk yük 246,85 kB, çekirdek 35,60 kB;
  kalan yok).
- **Yedinci CI turu (2026-12-08, `bc4c044d`): CI'ın dört işi yeşil, masaüstü kabuk işi ilk kez bütünüyle yeşil.**
  `focus` koşucuda geçti ve satırları beklenen gibidir: ikinci başlatmadan önce başka bir program önde ve kabuk "etkin
  değil" diyor; ikinci başlatmada kabuğun tek açık isteği verildi (`foregroundGranted: true`, neden `PersonAct`),
  pencere önde ve açık sohbet okundu; ikinci bir program öne geçince gelen mesaj okunmadı; sonraki ikinci başlatmada
  yine verildi. Böylece kabuğun ön plan kuralı iki yönüyle de koşucuda kanıtlıdır: kendi kendine gösterilen pencere ön
  planı almaz (`basics`), kişinin işi pencereyi olağan istekle öne getirir (`focus`). Kalan tek kırmızı güncelleme
  turunun yeni adımıydı (bozulan paketin imzalanması).
  `m4-update-round-failpkg` birleşti (yazıldı, bağımsız okundu, düzeltildi). Neden kanıtlandı: değiştirme betiği paketi
  aynı süreçte imzalıyordu ve Windows Installer'ın otomasyon nesneleri (özet bilgisi ve her görünüm) çöp toplayıcı
  çalışana dek dosyayı açık tutuyordu. Artık değişiklik kendi sürecinde yapılır ve o süreç biter; kopya ayrı bir
  süreçte geri okunur (yalnız iki tabloda birer satır fazla, paket kodu kendisinin, başka her şey gerçek paketle
  aynı); dosyanın tek başına açılabildiği görülür; ancak ondan sonra imzalanır (imzacının çevresinde yeniden deneme
  yok). Geç başarısızlığın bizim eylemimizden geldiği Windows Installer'ın kendi olay kaydıyla doğrulanır. Tur, hangi
  adımda düşerse düşsün, sonunda paketin kurulu kalan her ürününü ürün koduyla kaldırır ve neyi kaldırdığını yazar
  (önceki düşüşte eski sürüm koşucuda kurulu kalmıştı). Koşumun komut çıktısı artık alt sürecin boruları kapanınca
  okunur (çıkışta okumak eksik çıktı verebiliyordu).
  `m4-ci-upload-session-row` birleşti (yukarıda).
- **`main` doğrulandı** (2026-12-08 15:15Z, `40581acd`: .NET 1.965 test ve 20 atlanan, web 45 akış, kabuk 68 test iki
  kez, bildirim denetimi; kalan yok).
- **Sekizinci CI turu (2026-12-08, `bf741c46`): iki iş akışının bütün işleri ilk kez birlikte yeşil.** CI: sunucu,
  kurulum betikleri, uçtan uca, istemciler. Masaüstü: kapsam, kabuk işi (on iki senaryo, kabuktaki beş ürün akışı,
  pencere ve çıkış akışları), kurulum işi (kurulum provası, imzalı güncelleme turu: 980 sn).
  Güncelleme turunun yeni adımları ilk koşularında geçti ve **"kurulum, kapattığı Yankı'yı geri getirir" kararı
  koşucuda kanıtlandı:** (1) *geç başarısız olan kurulum* (`installfailed`): kurucu kabuğu kapattı (kabuk sayfaya
  300 ms'lik anını verdi), dosyalar değiştikten sonra kurulum 1603 ile düştü (düşen eylem bizimki; Windows Installer'ın
  kendi kaydından), geri alma eski sürümü yerine koydu ve paketin eylemi onu devirden 1,9 sn sonra tepside başlattı:
  durum "başarısız", bir kez daha deneme sunuluyor, kendiliğinden yeniden devir yok, tek süreç. (2) *başarılı
  güncelleme* (`positive`): aynı an verildi, yeni sürüm 1,7 sn sonra tepside, tek süreç. (3) *makine kurulumunun
  dışarıdan güncellenmesi* (`machineclose`): kabuk kurucunun kapatma isteğinde Yeniden Başlatma Yöneticisi'ne kaydoldu,
  sayfanın işareti anın içinde yazıldı ve **Windows Yankı'yı yeni sürümle, tek kopya olarak, öne geçmeden yeniden
  başlattı.** Bu, kararın (2) numaralı öngörüsünü ("koşucuda gösterilemez: kabuk yükseltilmiş çalışır") aştı:
  Microsoft'un belgesi yükseltilmiş uygulamanın yeniden başlatılmadığını söyler, ama kurulum da yükseltilmiş
  çalıştığında başlatıldığı görüldü. İşletim belgesi buna göre düzeltildi. K2b'de kalan: yükseltilmemiş bir kişinin
  oturumunda aynı yol (elle). Küçük borç: `machineclose` yeniden başlatma gelmezse hâlâ "gösterilmedi" deyip geçiyor;
  artık görüldüğüne göre adım onu şart koşmalı (masaüstünün bir sonraki paketine eklenir).
  Tur sonunda koşucuda paketin kurulu hiçbir ürünü kalmadı (kendi temizlik satırı).
- **`m4-ci-server-tests-3` birleşti: koşucunun yavaş işlemcisi gerçek bir açılış kusurunu gösterdi** (yazıldı,
  bağımsız okundu, düzeltildi; karar turu da bağımsız okundu). *"Düğüm açılmadan çıktı"* testin değil ürünün
  kusuruydu: açılışta göç denetleyen düğüm, ilk durum okuması beş saniyelik istek sınırını aşınca açılmaktan
  vazgeçiyordu (göç kilidi 60 sn, göçün kendisi 30 dk bekler; yalnız bu ilk okuma kısa sınırdaydı). Açılışın durum
  okuması ve büyük tablo sayımı artık kilit kadar bekler; `doctor` ve `yanki migrate` yapılandırılmış sınırı korur.
  Kanıt: başka bir oturum göç geçmişi tablosunda kilit tutarken düğümün açılışı testte bekler ve açılır (düzeltmesiz
  CI'daki yığınla düşer). *"Hizmet geçici olarak kullanılamıyor"* yanıtı ise tasarımdır (gönderim sırasında SQL
  zamanında yanıt vermezse; protokol istemciye aynı kimlikle yeniden denemesini söyler): sınama yardımcısı artık öyle
  yapar, her yeniden denemeyi sayar ve yazar. Koşucudaki o yanıtın nedeni çıkarımdır (koşucudan düğüm günlüğü yok;
  aynı yanıt bir satır kilidiyle yeniden üretildi).
  **Liderin kararı: "hazır", düğümün girişli bir kişiye hizmet verebildiği anlamına gelir.** Yeni açılan düğüm
  `/readyz`'de hazır görünürken, oturumu SQL'den okunması gereken her isteğe ilk oturum sonu yoklaması başarılı
  olana dek 503 veriyordu (kimlik kuralı K4); yük dengeleyici kişileri onları geri çeviren düğüme yollayabilirdi.
  `api` rolü olan düğümde hazırlığa `sessions` denetimi eklendi: ilk yoklama başarılı olana dek hazır değil, sonra
  düğümün ömrü boyunca hazır (sonraki bir yoklamanın düşmesi düğümü hazırlıktan çıkarmaz: o durumda önbelleğe
  güvenilmez ve her bakış SQL'e gider; SQL yoksa düğümü hazırlıktan `sql` denetimi çıkarır). Rolü olmayan düğümde
  denetim yoktur. Maliyeti: bir bayrak okuması; açılıştan hazır olmaya geçen süre bu makinede değişmedi (ortanca 1240
  ms → 1256 ms: ilk yoklama düğüm dinlemeye başlamadan bitiyor). Aynı türden başka bir "ilk geçişe kadar reddet"
  durumu arandı, bulunmadı. Kurulum betiği, akış düzenekleri ve küme aracı hazırlığı 120 sn bekler; hiçbiri etkilenmez.
  Bir tam koşuda bir kez düşen geri basınç testi de kanıtıyla çözüldü: ürünün kuralı tutuyor (kuyruk doluyken geçici
  çerçeve kalıcıdan önce düşer); testin bellek içi taşıması hiç geri basmadığı için yazıcı, testin denetimi ile sonraki
  eklemesi arasında kuyruğu boşaltabiliyordu. Test artık yazıcıyı tutar ve eşiğin iki yanını da sınar (tek işlemcide
  yüzde yüz).
- **`main` doğrulandı** (2026-12-08 17:03Z, `09a80293`: .NET 1.968 test ve 20 atlanan (sözleşme 150, bütünleştirme
  840, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 68 test iki kez, bildirim denetimi; kalan yok).
- **`m4-machineclose-restart` birleşti: güncelleme turu, ürünün sözünü şart koşuyor** (yazıldı, bağımsız okundu,
  düzeltildi; karar turu da bağımsız okundu; yukarıdaki küçük borç kapandı). `machineclose` artık Windows
  Installer'ın yeniden başlatmasını ister, yükseltilmiş olsun olmasın: msiexec döndükten sonra 60 sn içinde yeniden
  başlatma gelmezse durum düşer. Yeniden başlatılan örnek doğrudan tanınır (msiexec başladıktan sonraki ilk
  `process.start` satırının süreç kimliği çalışan tek süreçle aynı olmalı, komut satırı `--restarted` taşımalı);
  durum yeniden başlatmanın msiexec'in başlangıcına ve dönüşüne göre zamanını da yazar (ilk yeşil koşunun çıktısında
  bu sıra ve süre yoktu). İşaret adımının hatası artık yeniden başlatmanın hükmünün yerine geçmez, yanına yazılır;
  süreç listesi okunamazsa durum bunu söyler.
  **Liderin kararı: açık pencereyle kapanan Yankı, açık pencereyle geri gelmeli.** Ürünün sözü "kapandığı gibi geri
  gelir"dir (tepsideyse tepside, değilse penceresi gösterilerek ve öne geçmeden). Durum, `window.shown` satırı hiç
  yokken de "öne geçmedi" diye geçiyordu; artık yeniden başlatılan örneğin kendi satırını ister (`UpdaterRelaunch`,
  öne geçme isteği yok), satırı ilk boyamaya kadar bekler (başlamasından sonra en çok 90 sn: turun yeni başlamış
  kurulu kabuğa tanıdığı süre) ve süreçleri ondan sonra sayar. **Düzeltme:** yukarıdaki "öne geçmeden yeniden
  başlattı" cümlesi o koşunun gösterdiğinden fazlasını söylüyordu: çıktı pencerenin gösterilip gösterilmediğini ayırt
  etmiyordu; görülen, yeni sürümle ve tek kopya olarak geri geldiğidir. İşletim belgesi (17, 17.5) ve masaüstü
  README'si buna göre düzeltildi. Durum bu makinede çalışamaz (burada hiçbir şey kurulmaz); hükmü koşucunun bir
  sonraki masaüstü koşusu verir: yeniden başlatma pencereyle gelirse geçer, penceresiz gelirse ya da hiç gelmezse
  adımı adıyla söyleyerek düşer (o zaman ürünün sözü tutulmuyor demektir ve iş oradan sürer).
- **Koşucunun hükmü: kurulumun kapattığı Yankı, penceresiyle ve öne geçmeden geri geliyor** (2026-12-08, `595a94a5`,
  masaüstü koşusunun ikinci denemesi; bütün tur yeşil). `machineclose`: yeniden başlatma msiexec başladıktan 1300 ms
  sonra, dönüşünden 15 ms sonra geldi; çalışan tek süreç yeniden başlatılan süreçti ve komut satırı `--restarted`
  taşıyordu; penceresi başlamasından 598 ms sonra `UpdaterRelaunch` nedeniyle, öne geçme istemeden gösterildi; A
  kurucunun kapatma isteğiyle düzenli bitti (sayfanın anı 288 ms, işaret anın içinde yazıldı). Bu, yeniden
  başlatmanın görüldüğü ikinci, pencerenin görüldüğü ilk koşudur; ikisi de kabuk ve kurulum yükseltilmiş çalışırken.
  Yükseltilmemiş bir kişinin oturumu K2b'de elle bakılacak olarak kalıyor.
- **Kurulum provası bir kez 3010 ile döndü; nedeni bilinmiyor, bir dahaki sefere kendisi söyleyecek**
  (`m4-desktop-rehearsal-3010` birleşti: yazıldı, bağımsız okundu, düzeltildi). Aynı koşunun ilk denemesinde kişi
  kapsamındaki adres değişikliği adımı (`REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=...`) 0 yerine 3010 ("bitti,
  yeniden başlatma gerekli") verdi; adres yine de yazılmıştı, sonraki bütün denetimler geçti, aynı adım önceki dört
  koşuda ve ikinci denemede 0 verdi. Kurucunun o adıma ait günlüğü koşucuda kaldı. **Liderin tahmini çürütüldü:**
  provanın kısayolu `Shell.Application` ile okuyup nesneleri bırakmaması dosyayı tutmuyor (bu makinede kısayol her
  durumda yeniden adlandırılabildi, yazılabildi ve tek başına açılabildi; koşucu başka bir Windows sürümüdür, o
  yüzden okuma yine de bitmiş bir alt sürece taşındı). Baş şüpheli yine kısayol: `omus`'un onarımdan (`/fa`, 0 verdi)
  farkı kısayolu ve kayıt değerlerini yeniden yazmasıdır; kimin tuttuğu (Başlat menüsü, Explorer, başka bir şey)
  bilinmiyor. Yapılanlar: (1) msiexec bir adımın beklemediği kodla bitince prova o adımın günlüğünden anlatan
  satırları yazar (kullanımdaki dosyalar, yeniden başlatmaya bırakılan işler, Yeniden Başlatma Yöneticisi'nin
  bulduğu süreçler, hata satırı; en çok 40 satır, komut satırı ve kısa bir listenin dışındaki özellik değerleri
  yazılmaz). Okurken: Windows Installer'ın 1902 satırı "yeni dosya yerinde, tutulan eski dosya yeniden başlatmada
  silinecek", 1903 satırı "yeni dosya bekliyor, eski dosya yeniden başlatmaya kadar kalıyor" demektir. (2) Gerçek bir
  kusur da bulundu ve giderildi (3010'un nedeni değil): prova paketin veritabanı nesnesini bırakıyor ama görünüm,
  kayıt ve özet nesnelerini çöp toplayıcıya bırakıyordu; paket o ana dek açık kalıyordu. Artık her biri kullanılır
  kullanılmaz bırakılır. (3) İşletim belgesi 17.2 ve 17.5: adres değişikliği ya da güncelleme bir dosya tutuluyorsa
  3010 ile bitebilir; adres yazılmıştır, tutulan dosya yeniden başlatmada değişir, dağıtım araçları 0 ve 3010'u başarı
  sayar. Prova 0'ı şart koşmayı sürdürür (gevşetilmedi): bir sonraki 3010 koşuyu yine kırmızı yapar, ama nedenini
  yazarak; o satırlar buraya işlenir ve iş oradan sürer. **Liderin iş akışı değişikliği:** prova bir denetimde düşse
  de güncelleme turu çalışır (iş kırmızı kalır); prova hatalarını kaydedip sürer ve kurduğunu kaldırır, bir prova
  denetimini kaybeden koşu turun hükmünü yine vermeli. Küçük borçlar: prova Windows PowerShell 5.1'den elle
  çalıştırılır ve kısayol okunamazsa hata kaydı yerine betik durur (CI pwsh kullanır); güncelleme turunun düzeneği
  paket nesnelerini aynı biçimde tutuyor olabilir (bakılacak).
- **CI, `a2032731`: sunucu işi bir kez kırmızı** (`595a94a5` koşusunda aynı test geçti, bütün CI yeşil).
  `AdminFileEndpointTests`'in politika değişikliği testinde ikinci düğüm, önbelleğindeki politikanın eskidiği sıralarda
  bir yükleme açılışına 201 ya da 422 yerine 503 verdi. Koşucudan düğüm günlüğü gelmediği için neden bilinmiyor
  (adaylar: başarısız bir oturum sonu yoklamasından sonraki oturum bakışı, açılışın kendi SQL işi, önbellek
  kaçırmasında politika okuması, paylaşım yoklamasının meşgul makinede vazgeçmesi). `m4-ci-server-tests-4` (çalışıyor)
  nedeni kanıtıyla söyler, kaynağında düzeltir (paylaşım yoklaması çıkarsa durur ve lidere getirir) ve düğümleri olan
  bir test düştüğünde düğüm günlüklerinin işten geri gelmesini sağlar.
- **İki iş akışı da baştan sona yeşil** (2026-12-08, `d7cd102d`): sunucu, istemciler, web akışları, dağıtım
  betikleri, masaüstü kabuğu, kurulum provası (adres değişikliği 0) ve imzalı güncelleme turunun on beş durumu.
  `machineclose` yeniden başlatmayı penceresiyle ikinci kez gösterdi (msiexec başladıktan 1374 ms sonra; pencere
  başlamasından 754 ms sonra, `UpdaterRelaunch`, öne geçmeden).
- **`m4-ci-server-tests-4` birleşti: koşucudaki 503 büyük olasılıkla oturum bakışıydı, ve düğüm günlüğü artık geri
  geliyor** (yazıldı, bağımsız okundu, düzeltildi). Politika testinde ikinci düğümün 503'ü tasarlanmış yanıttır:
  SQL aç kaldığında oturum sonu yoklaması düşer (olay 2103), düğüm önbelleğine güvenmeyip her isteğin oturumuna
  SQL'den bakar ve bakış iki saniyede bitmezse 503 `unavailable` verir (2109; kimlik kuralı K4). Kanıt: `sessions`
  tablosunda beş saniye tutulan bir şema kilidiyle test koşucudaki satırda, aynı iletiyle düştü; SQL çeyrek işlemciye
  kısıldığında aynı zincir kendiliğinden de çıktı. Koşucudan günlük gelmediği için bu en iyi desteklenen nedendir,
  kanıtlanmış değildir. Öteki adaylar tek tek denendi: politikanın önbellek kaçırmasındaki okuması ve açılışın kendi
  SQL işi yavaş SQL'de bekler, 503 vermez (ancak 30 saniyelik komut sınırında; testin 37 saniyesine sığmaz); paylaşım
  yoklaması sekiz saniyelik iş parçacığı havuzu tıkanmasında vazgeçmedi. Test artık bir istemcinin yaptığını yapar:
  503 `unavailable` gelirse bekler ve yeniden sorar, testin kendi süre sınırı içinde (bütün bekleme boyunca hizmet
  veremeyen düğüm yine düşürür), kaç kez karşılaştığını sayar ve çıktısına yazar; yükleme yardımcısının grup
  oluşturması da 503'ü aynı istek kimliğiyle en çok beş kez yineler (protokol öyle der). **Kanıt artık geri geliyor:**
  düğümleri olan bir test düştüğünde, ya da ancak yeniden deneyerek geçtiğinde, düğümlerinin günlüğünün son satırları
  (uyarı ve üstü, düğüm başına en çok 200 satır; parola, bağlantı dizesi ya da belirteç taşıyabilecek satır atılır)
  testin kendi çıktısına, yani işin zaten yüklediği sonuç dosyasına yazılır; geçen test bir şey bırakmaz; iş akışı
  değişmedi. Böylece bir dahaki 503'te satırın olay numarası nedeni söyler (2103/2109 oturum bakışı, 4000/4040
  paylaşım, 1091 SQL). Şimdilik yalnız bu test ve yükleme düğümleri kullanıyor. Bırakılanlar: yükleme ve indirme
  yollarında tek bir durumu bekleyen yüz kadar sınama (ortak bir yeniden deneme, paylaşım asılıyken 503 bekleyen
  testleri bozardı); koşucuda düşerlerse aynı iz onlara da bağlanır.
- **`main` doğrulandı** (2026-12-08 20:06Z, `129bf61f`: .NET 1.968 test ve 20 atlanan (sözleşme 150, bütünleştirme 840, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 68 test iki kez, bildirim denetimi; kalan yok. Paketin kendi hedefli koşusu da geçti: 31 test).
- **`m4-files-followups` birleşti: dosyanın sonu yarıda kalmaz, paylaşım kesintisinde yükleme kendiliğinden sürer**
  (yazıldı, bağımsız okundu, düzeltildi; iki karar turu da bağımsız okundu). Bir dosyanın sonu (zararlı, tarama
  hatası, taranmadı) kaydı işlendikten sonra artık iptal edilemez: karar yazıldıysa içerik işareti, denetim satırı ve
  olay da yazılır (her yerde; isteği yapan gitmiş olsa da). Karar veren süreç satırı yazamadan bittiyse süpürücü
  eksik `file.harmful` denetim satırını sonradan yazar (kararı en az 15 dakika önce verilmiş satırlar; böyle bir
  dosyanın içeriği en çok 15 dakika daha kalabilir; `docs/operations.md` 13.6, `docs/data-model.md`). Zararlı bir
  küçük resmin içeriği, mahkûm dosyası silinirken satırına bakılmadan gitmiş sayılmıyor artık.
  **Liderin kararları.** (1) *Tepsinin cümlesi doğru olmalı:* "Sunucu şu anda dosya alamıyor; yükleme kendiliğinden
  sürecek." her uzunlukta kesinti için geçerlidir. Yükleme yollarındaki 503 `unavailable` sunucunun "bekle" demesidir:
  aktarımın deneme hakkını tüketmez, kopan bağlantı sayacını sıfırlar (503 bağlantının çalıştığını kanıtlar); aktarım
  30 saniyelik tavanda (yüzde 20 yayılımla) bekler ve paylaşım gelince kendiliğinden sürer; kişi her an iptal
  edebilir. Geri kalan her şey eski kuralında (kopan bağlantı, başka 5xx, 429: on deneme, sonra "ağ" hatası). Küçük
  resim üç denemesini korur (en iyi çaba; kesintide bekletilmez). Böyle bir beklemeyi sunucunun dönmesinden başka ne
  bitirir: kişinin iptali, çıkışı ya da sayfadan ayrılması; düzeyin 4'ün altına düşmesi; oturumun süresi (parça ya da
  açık oturum: açılıştan 24 saat sonra 410, kişi "Yüklemenin süresi doldu; dosyayı yeniden ekleyin." görür; tamamlama
  başladıysa ek satırının yazılmasından 7 gün sonra). (2) *Beklerken dosya baytı gönderilmez:* ilk karar tek başına,
  parça üzerinde bekleyen her dosya için 24 ila 36 saniyede bir 8 MiB'a kadar parçayı yeniden yollatıyordu (sunucu
  okuyup özetini alıp 503 diyordu: bekleyen dosya başına yaklaşık 0,28 MB/sn, kişinin bağlantısında saatte yaklaşık
  bir gigabayt; okuyucunun bulgusu). *Tasarım:* yüklemenin durum okuması
  (`GET /api/v1/uploads/{id}`) tamamlanmamış bir yükleme için, yanıt veren düğümün bildiği paylaşım durumu
  "ulaşılamıyor" iken `unavailable: true` taşır (eklemeli alan; kaynak düğümün son yoklaması ve deponun kendi
  çağrılarında gördüğü hatalardır; paylaşıma dokunmaz, yolun her zamanki tek SQL okumasına bir bellek bayrağı ekler;
  yoklama kuralı 13.3 değişmedi). Bir parçada ya da tamamlamada 503 `unavailable` alan istemci isteği yinelemeyi
  bırakır, bekleme aralığında (1 saniyeden 30 saniyelik tavana, yüzde 20 yayılımla) durumu sorar ve bayraksız ilk
  yanıtta bir kez gönderir; sayfa yenilemesi ya da kişinin yeniden denemesi de bayrağı görürse parça göndermeden
  bekler. Düğümlerin bir an anlaşamaması ya da gidip gelen paylaşım döngüye dönmez: "alıyorum" yanıtından sonra
  gönderilen parça yine 503 alırsa bir sonraki gönderimden önce sorulacak soru sayısı ikiye katlanır (1, 2, 4, 8, en
  çok 16: en kötü durumda yaklaşık sekiz dakikada bir gövde); sayılan sorudur, yanıt değil, o yüzden uzun bir
  kesintiden sonra ilk "alıyorum"da hemen gönderilir (okuyucunun bulgusu: ilk yazımda dönüş 2 ila 16 aralık
  gecikiyordu). Gövdesi olmayan tamamlama katlanmaz. Üç saatlik kesintide bekleyen 8 MiB'lık bir parça için: önce
  yaklaşık 360 gövde (2,9 GiB, okunup özeti alınıp atılan), şimdi parça bir kez, yaklaşık 360 küçük soru (toplam 0,2
  MB kadar) ve paylaşım dönünce parça bir kez daha. Reddedilen yollar: durum yolunun kesintide 503 vermesi (yolun
  anlamını bozar: sayfa yenilemesi yüklemenin tamamlandığını, gönderen ret nedenini oradan öğrenir), yalnız
  `Retry-After` (aynı gönderimi seyreltir, dönüşü kendi süresi kadar geciktirir), gövdeyi okumadan 503 (protokolün
  yanıt sırasını bozar; tarayıcı gövdeyi yine yollar). Eski bir sayfa yeni sunucuda alanı yok sayar ve eski maliyetle
  sürer (M4 henüz dağıtılmadı: yalnız pilot ve geliştirme sayfaları, bir de kabuğun güncellenene dek taşıdığı sayfa);
  yeni istemci alanı bilmeyen 4. düzey bir sunucuda katlanmayla yaklaşık sekiz dakikada bir gövdeye iner. OpenAPI
  belgesi yalnız bu alanla değişti; kilit liderin ayrı commit'idir. Çekirdeğin yükleme girişi 7,00 kB'lık bütçesinin
  tam sınırında (7162/7168 bayt): oraya bir sonraki ekleme bütçe kararı ister.
  (3) Web'in tembel yükleme parçasının bütçesi 14,50 → 15,00 kB (ilk yük ve çekirdek bütçeleri oynamadı). (4)
  *Kabul edilen sınır:* dosya sisteminin koruması bir parçayı reddettiğinde isteği yapan, reddedilen satır yazılmadan
  gittiyse hiçbir kayıt kalmaz (zararlı satırı hiç işlenmemiştir, süpürücü oturumun nesnesini siler; tespit sunucunun
  kendi koruma geçmişindedir). Yeni düzenek gerektirir; şimdilik yapılmıyor.
  Akışlar: `files-unscanned` iddia ettiği önizlemeyi bekler; `files-keyboard` düğmeyi, önizlemesini ve indirme
  bağlantısını, sonra düğmenin sekme sırasına girmesini bekler. Koşucuda bir kez düşmesinin nedeni kanıtlanmadı
  (burada iki işlemcide, sayfanın işlemcisi altı kat yavaşlatılarak ve küçük resim altı saniye tutularak yeniden
  üretilemedi): yinelenirse hata bağlamı ve ekran görüntüsü saklanır; yeni bekleme, End'e basıldığında düğmenin var
  olup olmadığını gösterir. Duyurucu 7 saniye sonra boşalır (ekran okuyucu eski cümleyi yeniden okumaz).
- **`main` doğrulandı** (2026-12-08 20:22Z, `befe5efb`: .NET 1.974 test ve 20 atlanan (sözleşme 150, bütünleştirme
  846, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 68 test iki kez, bildirim denetimi, boyutlar; kalan
  yok. Sözleşme kilidi liderin ayrı commit'i: yalnız OpenAPI belgesinin özeti değişti).
- **CI, `01648285`: sunucu işi yine kırmızı, bu kez iki ayrı test aynı saniyede** (öteki işler yeşil).
  `UploadTwoNodeTests` (bir parçayı alan düğümün düzenli durdurulması: durum okuması beklenen gövdeyi taşımadı;
  sınama yardımcısı durumu yazmadan düştüğü için yanıtın ne olduğu görünmüyor) ve `SearchEndToEndTests` (düzenleme
  ve silmenin sonuçlara ulaşması: on örnekten ikisi 6,2 ve 7,3 sn sürdü, ötekiler yarım saniye). İkisinin tek ortak
  yanı aynı anda koşmalarıdır: koşucu o an tıkandı. **Liderin kararı: koşucuda testler birbirine karşı yarışmaz.**
  Sunucu işi artık bir derlemenin test sınıflarını teker teker koşturur (`xUnit.MaxParallelThreads=1`; bu makinede
  denendi: koşucu "1 iş parçacığı" yazıyor); geliştirici makinesi ve liderin doğrulaması varsayılanı (paralel) korur.
  Gerekçe: koşucunun birkaç yavaş işlemcisini SQL Server da paylaşıyor; her biri iki üç düğüm başlatan sınıflar
  birbirini aç bırakıyor ve iki günde beş kez, her seferinde başka bir test, ürünün tasarlanmış "şu an hizmet
  veremiyorum" yanıtına ya da bir süre hedefinin aşılmasına düştü. Tek tek testleri onarmak her seferinde bir paket
  tutuyordu. Aç koşucunun yararı da oldu (açılış kusuru, hazırlık denetimi oradan çıktı); koşucu teker teker
  koşarken de yavaştır, o yüzden bu tür bulgular kesilmez, yalnız testlerin birbirine yaptığı kesilir. İşin süre
  sınırı 30 → 45 dakika. İzlenecek: sonraki koşularda sunucu işinin süresi ve kırmızı sayısı; kırmızılar sürerse
  karar geri alınır ve neden başka yerde aranır. İki testin kendisine dokunulmadı; `m4-ci-node-trail` (çalışıyor)
  düşen her testin düğüm günlüklerini geri getirecek.
- **Teker teker koşan ilk CI koşusu yeşil** (2026-12-08, `2c7615e9`): sunucu işi 24 dakika (önce yaklaşık 15; sınır
  45): sözleşme 4 dk 13 sn, bütünleştirme 15 dk 50 sn (önce 5 ila 6 dk), arama 1 dk 3 sn (önce 1 dk 40 sn). Tek koşu
  kararı kanıtlamaz; sonraki koşularda kırmızı sayısı izlenir.
- **`m4-ci-node-trail` birleşti: düşen sunucu testi, düğümlerinin günlüğünü kendi sonucunda getirir** (yazıldı,
  bağımsız okundu, düzeltildi). Hiçbir test elden geçirilmedi: bütünleştirme ve sözleşme derlemelerinin test
  çatısı (xUnit'in kendi çatısı, yalnız ileti yolu sarılı) bir test düştüğünde o testin, sınıfının ve koleksiyonunun
  başlattığı ürün düğümlerinin son uyarı ve hata satırlarını düşen testin çıktısına ekler; çıktı işin zaten
  yüklediği sonuç dosyasına gider, iş akışı değişmedi. Geçen test hiçbir şey yazmaz (geçen bütün takımın sonuç
  dosyalarında sıfır satır; süre aynı: 451 sn önce, 447 sn sonra). Kapsam: `RoleHost` (25 test), yükleme düğümleri
  (24), bağlantı kümesi (6), arama düğümleri (3), uygulama fabrikası üstündeki düğümler (105), kendi kurucusuyla
  açılanlar (64); günlüğü yalnız bellekte tutulanlar: mesh kümesi (18), gerçek zamanlı test düğümü (31), giriş ve
  OIDC test düğümleri (38); `yanki.exe` alt süreçleri ayrıca izlenir. Sınırlar: düğüm başına son 200 satır, satır
  başına 4000 karakter; aynı iletinin yinelemelerinden ilk üçü kalır, gerisi sayılır (yeniden bağlanan bir eşin
  satırı nedeni söyleyen satırı itmesin; okuyucunun bulgusu); parola, bağlantı dizesi ya da belirteç taşıyabilecek
  satır atılır (bağlantı dizesi anahtarları, `access_token=`, `client_secret=` ve yapısal `Password` alanları
  dahil). Sınıf ya da koleksiyon temizliğinde düşen bir düğümün satırları sonuç dosyasının koşu düzeyindeki
  çıktısına düşer ("Cleanup Failure" kaydına bakılır). `RoleHost`'un günlük düzeyi hata → uyarı (68 düğümde 297 →
  357 satır; sel yok). Bağlantı kümesi artık geçen testler için günlük yazmaz. Denenmeyen iki yol (yalnız derlenip
  okundu): çatının kendi koşucusunda beklenmeyen hata (süreç hemen düşer, askıda kalmaz) ve yeniden denemeyle geçen
  bağlantı kümesi testi.
- **`main` doğrulandı** (2026-12-08 21:29Z, `b3838df2`: .NET 1.974 test ve 20 atlanan (sözleşme 150, bütünleştirme 846, arama 103, birim 797, yük araçları 78), web 45 akış, kabuk 68 test iki kez, bildirim denetimi; kalan yok).
- **2026-12-09: makine kendiliğinden yeniden başladı; pilot durdu ve adresine dönemedi.** Makine 02:03Z'de Windows
  güncellemeleri için yeniden başladı (sahibi 07:43Z'de haber verdi). O anda liderin çalışan işi yoktu (son iş
  2026-12-08 21:57Z'de bitmiş ve gönderilmişti). Pilot makineyle durdu (son yaşam belirtisi 01:59:52Z). 2026-12-08'in
  satırı 01:30Z'de yazılmıştı, temiz; kayda işlendi (`docs/m3-pilot.md` §4). Lider 07:44Z'de `resume` verdi; düğüm
  açılmadı: pilotun ilk açılışta seçtiği ve tarayıcı profillerinin bağlı olduğu kapı, Windows'un bu açılışta kendi ağ
  işleri için ayırdığı bir aralığın içine düşmüştü (bağlanma isteği "erişim engellendi" diye reddedilir; aralıklar her
  yeniden başlatmada yeniden çekilir). Sistem ayarına dokunulmadı, sahibinden yeniden başlatma istenmedi. Haftanın
  yedi günlük trafiği (2026-12-02 ila 2026-12-08) yeniden başlatmadan önce tamamdı; okunmamış tek satır 8. günün
  satırıdır (2026-12-09: günün ilk denetimlerinin 2026-12-08 trafiğinden gördüğü). O denetimler çalıştıysa sonuçları
  pilotun veritabanındadır; `report` onları düğüm üzerinden okur. `m4-pilot-reserved-port` (çalışıyor) pilot aracına
  bunu kazandırır: pilot kapalıyken `report` klasörün kendi derlemesinin düğümünü ayrılmamış bir kapıda yalnız okuma
  için açar ve kapatır; `resume` ayrılmış kapıyı adıyla söyler; yeni bir pilot adresini Windows'un alamayacağı yerden
  seçer. Satır kesin hâliyle 2026-12-10 00:00Z'den sonra okunur; haftanın hükmü o zaman yazılır.
- **`m4-bind-refused` birleşti: kapısını alamayan düğüm nedenini tek satırda söyler, `yanki doctor` önceden uyarır**
  (yazıldı, bağımsız okundu, düzeltildi). Aynı şey bir kurumun sunucusunda da olabilir: Hyper-V, kapsayıcı ya da
  benzeri bir özelliği olan bir Windows Server'da, ürünün dinlediği kapı dinamik aralıktaysa bir yama gecesinden sonra
  servis açılmaz ve olay günlüğünde yalnız bir yığın izi kalırdı. Düğümün dinleyicileri: istemci adresleri
  (`Yanki:Server:Urls`, varsayılan 8443; her rolde) ve mesh kapısı (`Yanki:Cluster:MeshPort`, varsayılan 9443; `api` ve
  `search`); ölçümler SQL'e gider, kapı açmaz. Artık bir dinleyicinin bağlanması reddedilirse başlangıç tek satırla
  biter (olay 3854; konsolda, günlükte ve Windows olay günlüğünde aynı metin; yığın izi yok): hangi adres, hangi
  ayardan geldiği; kapıyı başka bir program tutuyorsa nasıl bulunacağı; Windows ayırdıysa aralığın adı, aralıkların
  nasıl listeleneceği, her yeniden başlatmada değişebildikleri ve çare (dinamik aralığın dışında bir kapı ya da
  yöneticinin kapıyı ürün için kendisinin ayırması). Çıkış kodu hata olarak kalır; başlangıcın başka her hatası eskisi
  gibi tam yazılır. `yanki doctor`'ın yeni denetimi `listen-ports`: şu an ayrılmış bir aralıktaki kapı hatadır (aralığı
  adıyla), dinamik aralıktaki kapı uyarıdır, yöneticinin kendi ayırdığı kapı sorun değildir; aralıklar okunamazsa
  "değerlendirilemedi" der, geçti demez (yalnız sayılar okunur, sistem dili fark etmez; hiçbir şey değiştirilmez).
  Okuyucunun bulguları: aralıkların okunması süre sınırını aşarsa başlangıç iz bırakmadan 0 ile bitiyordu
  (düzeltildi, testi var); test verisinde yazıldığı makinenin gerçek aralıkları vardı (uydurma sayılarla değiştirildi
  ve dal tek commit olarak alındı: o sayılar depoya girmedi); işletim belgesi Microsoft'un sayfasının yazmadığı bir
  kuralı ona mal ediyordu (düzeltildi). Servis olarak: reddedilen bağlanma beklenmeyen bitiş gibi görünür, kurulumun
  kurtarma ayarı servisi 5, 10, 30 saniye sonra ve ardından her 30 saniyede yeniden dener, her deneme 3854 yazar;
  Windows aralığı bırakınca servis kendiliğinden açılır. Kurtarma ayarı değiştirilmedi. Doğrulama: dalın ucunda
  bütün .NET takımı (sözleşme 150, bütünleştirme 851, arama 103, birim 802, yük araçları 78; 20 atlanan; kalan yok);
  `main`'in ağacı o uçla aynıdır.
- **Sahibinin yanıtı (2026-12-09):** "WEB sunucusunu istediğin gibi kullanabilirsin lab ortamında zaten test için
  oluşturuldu". Düğüm makinesindeki 2026-12-08 değişikliği kalır; gerçek paylaşım testleri (çıkış satırı 10'un
  laboratuvar yarısı, satır 3'ün listesi, canlı servisteki bulgular) düğüm makinesinde sürdürülebilir. SQL
  makinesindeki deneme veritabanı ve giriş için sahibine ayrıca soruldu; yanıt gelene dek yalnız düğüm makinesi
  kullanılır.
- **`m4-pilot-reserved-port` birleşti; pilotun son satırı geçici okumada temiz** (yazıldı, bağımsız okundu,
  düzeltildi). Pilot aracı artık: (1) pilot kapalıyken bir günün satırını okur: `report`, klasörün kendi derlemesinin
  düğümünü yalnız okuma için, Windows'un dinamik aralığının ve ayırdığı aralıkların dışında bir kapıda açar (göç
  yapmaz, istemci ve koltuk başlatmaz, pilotun adresine ve günlüğüne dokunmaz), satırı okur, düğümü ve örneği
  kapatır; satırın ne zaman kesin sayılacağında gözetmenin kurallarına uyar (gün bittikten 90 dakika sonra; okunamayan
  ilk okuma altı saat içinde yinelenir), kendi okuduğu satırı "koşu bittikten sonra `report` ile okundu" notuyla
  kaydeder ve gözetmenin yazdığı satırın üstüne yazmaz; okuma sürerken `resume`/`stop` bekletilir. (2) `resume`,
  Windows'un ayırdığı bir kapıyı bağlanmayı denemeden adıyla söyler ve hiçbir şey başlatmaz. (3) Yeni bir pilot düğüm
  kapısını dinamik aralığın dışından seçer (Windows onu yeniden başlatmada alamaz). (4) Satırlara makinenin yolu ya da
  adı girmez (`{work}`, `{a path}`, `{machine}`).
  Haftanın klasöründe, depodaki araçla: 07:44Z'deki `resume`'un gözetmeni hâlâ çalışıyor ve düğümü her 90 saniyede
  yeniden deniyordu (liderin hatası: başarısız `resume`'dan sonra durdurulmamıştı; günlüğe 32 "problem" olayı yazdı,
  satırın kesintilerinde görünecek); 08:31Z'de `stop` ile durduruldu. Sonra geçici okuma (kayda geçmez):
  **2026-12-09 satırı, yani 8. gün, 2026-12-08 trafiği için temiz: 30 / 30 oturum açık, 30 kapsandı, 30 denetim, 0
  uyuşmazlık, 0 çözülmemiş hata.** Oturumların denetimleri yeniden başlatmadan önce çalışmış. Kesin satır
  2026-12-10 01:30Z'den sonra aynı komutla kaydedilir (`node clients/tools/pilot/src/main.ts report --work <klasör>
  --day 2026-12-09`); haftanın hükmü ve M3'ün 8. maddesi o zaman yazılır.
- **CI, `2be8803e`: derleme kırmızı; `0e606ecd` ile düzeltildi.** CI .NET 10 SDK'sının çözümleyicileriyle derler; bu
  makinede yalnız SDK 11 vardır ve burada temiz olan derleme orada bir kurala (CA1873: günlük çağrısına doğrudan
  verilen çağrı) takıldı. Tek satırlık düzeltme liderindir; ajanların ortak notuna kural eklendi (günlük çağrısına
  çağrı değil yerel değer verilir). Yerel temiz derleme CI derlemesini kanıtlamaz: sunucu kodu ekleyen gönderimden
  sonra CI'ın derleme adımı okunur.
- **`m4-lab-real-share` birleşti: gerçek pay, kesintisi ve gerçek tarayıcı laboratuvarda görüldü** (2026-12-09;
  kayıt `docs/m4-measurements.md` 11. bölüm; yazıldı, bağımsız okundu, düzeltildi). Sahibi bugün düğüm makinesini ve
  SQL makinesini testler için serbest bıraktı ("istediğin gibi kullanabilirsin"; laboratuvar zaten uygulama denemek
  için kurulmuş). **Çıkış kriterinin 10. satırının laboratuvar yarısı ve 3. satırı bu koşuyla karşılandı; adlı
  eksikler aşağıda.**
  *Pay (10):* SQL makinesinde gerçek bir SMB payı, düğümün makine hesabıyla. Gerçek tarayıcıdan 100 MiB (ilk parçadan
  tamamlamaya 7,28 sn, 13,7 MiB/sn; kaynağın, paydaki dosyanın ve indirilenin SHA-256'sı eşit; küçük resim ve
  görüntüleyici çalışıyor). Dört kesinti (erişim alındı ya da pay kaldırıldı; her biri yükleme sürerken ve boştayken):
  düğüm hazır kaldı (bozulmuş, 200), yükleme ve indirme 503 verdi, sohbet sürdü (54 ila 60 ms), **ilk 503'ten sonra
  hiçbir parçanın baytı gönderilmedi ve yüklemeler pay dönünce kendiliğinden sürdü** (dünkü kararın gerçek
  tarayıcıdaki kanıtı). Aynı anda on yükleme tek bağlantıda yaklaşık 20,6 MiB/sn. Düğüm parçanın ortasında zorla
  bitirildi; yeniden başlayan düğüm ilk denemede yazdı. Geçici dosya seyrek değil.
  *Tarayıcı (3, K8):* kanıt geçerli; eskidiğinde kendiliğinden yenilendi (her açılışta değil), kapatma anahtarı
  çalışıyor. Temiz sonucuna kadar: 1 MiB 147 ms, 100 MiB 1,32 sn. Sınama metni: (i) klasör gerçek zamanlı korumanın
  altındayken dosya sunucusunun koruması tamamlama adımında yakaladı ve ürün bunu belgelenen zararlı yolundan
  kaydetti (4320, 4301, nedeni "dosya sistemi" olan denetim satırı, her okuyana 404; bir saatlik "taranıyor" yok);
  (ii) klasör dışlanınca kararı ürünün kendi taraması verdi (geçerli kanıt olsun olmasın). Denetimler sırasında pay
  kesintisi "kullanılamıyor" kaldı, içerik kaybı sanılmadı; dosyalar sonra temiz bitti. **İşletmeci için bulgu:**
  "pay gerçek zamanlı taramanın dışında" düzeni ancak klasör hem dosya sunucusunda hem payı okuyan her düğümde (UNC
  adıyla) dışlanırsa olur; yoksa düğümün kendi koruması okurken karar verir (ürün iki durumda da doğru davranır; belge
  bunu yazar). Mühendisin tek klasör için iki dışlama girdisi (yerel yol ve UNC adı) kabul edildi; ikisi de kaldırıldı.
  *Kurulumun değişen iddiaları:* kurulum betiği hazır olmayı bekliyor ve nedenini adıyla söylüyor (çıkış 2); eksik yetki
  verilince düğüm 6,8 sn'de yeniden başlatmadan hazır oldu; açılırken gelen durdurma 0 ile bitti; reddedilen kapıda
  servis 5, 10, 30, 30 sn'de yeniden denedi ve kapı bırakılınca 13 sn'de kendiliğinden açıldı.
  *Gösterilmeyenler (adlı):* takılan kanıt çağrısının olayı 4323 (Defender değiştirilmeden sahnelenemiyor),
  Windows'un 225/226 kodunun kendisi (olay satırı kodu yazmıyordu: düzeltiliyor), DFS ad alanı, gMSA, düğüm
  makinesinin çökmesi (kalıcı tutamaçlar).
  *Laboratuvarda kalanlar (sahibine söylendi):* SQL makinesinde dosya sunucusu rol hizmeti ve paylaşımın açtığı
  güvenlik duvarı kuralları (kaldırılması yeniden başlatma isteyebilir; SQL makinesi yeniden başlatılmaz), düğüm
  makinesinde dünkü rol ve kurallar, iki makinede Defender'ın kendi geçmiş kayıtları. Bizden başka hiçbir şey kalmadı
  (durum denetimi ve laboratuvarın kendi denetimi temiz).
  **Gösterdiği kusurlar ve liderin kararları** (paket `m4-lab2-findings`, çalışıyor): (1) reddedilen kapıda "tek
  satır" servis olarak tutmuyor: düğüm dururken her denemede yığın izli üç satır daha yazıyor; kaynağında düzeltilir.
  (2) Olay 4320 Windows'un kodunu yazar. (3) Hazır olmayan düğüm her hazırlık yoklamasında iki hata satırı yazıp
  Uygulama günlüğünü dolduruyor: **yoklamanın yanıtı olay değildir**; düğüm, düşen denetimlerin kümesi değişince bir
  satır, yeniden hazır olunca bir satır, hazır değilken on dakikada en çok bir hatırlatma yazar. (4) Payın bilinen
  durumu yoklamayı beklemeden, bir dosya çağrısı durumu değiştirdiği anda da kayda yazılır (`doctor` kesintiyi bir
  yoklama aralığı geç görüyordu); yoklama kuralı değişmez. (5) Kurulum betiği göreli kurulum klasörünü tam yola çevirir;
  2 koduyla biterken "yeniden başlatın" demez. (6) **Payı beklerken istemcinin bekleyişi tavana kadar büyür ve protokol
  bunu söyler:** istemci 503 `unavailable`'dan sonra durumu yaklaşık bir saniyede sormaya başlar, aralık 30 saniyelik
  tavana kadar katlanır ve orada kalır. Protokolün cümlesi "azami aralıkta" diyordu; karar istemcinin yaptığından
  yanadır, çünkü soru bayt taşımaz: birkaç saniyelik bir kesinti kişi için birkaç saniyede biter, uzun kesinti yine
  yarım dakikada bir küçük istek tutar. İstemcinin davranışı değişmez; protokol ve işletim belgesi düzeltilir.
  Değişmeyen: düğüm 503 demeden önce parçanın gövdesini okumayı sürdürür (yanıt sırası; 2026-12-08 kararı).
- **`m4-lab2-findings` birleşti: laboratuvarın gerçek serviste gösterdikleri kaynağında düzeltildi** (yazıldı,
  bağımsız okundu, düzeltildi; iki karar turu da bağımsız okundu). (1) *Reddedilen kapıda tek satır, servis olarak
  da:* neden bulundu: başlangıç düşünce düğüm durdurulmadan kapatılıyordu ve çerçeve arka plan hizmetlerinin
  iptalini hata sayıyordu. Kendi nedeniyle düşen her başlangıç artık önce durdurmayı başlatır; hiçbir satır
  gizlenmedi. Yöneticinin deneme başına gördüğü: 3854 ve hizmet yöneticisinin kendi olayı. (2) Olay 4320 Windows'un
  kodunu (225 ya da 226) kendi alanında yazar. (3) *Hazırlık yoklamasının yanıtı olay değildir.* Kurallar, liderin
  kararlarıyla: **Uyarı 3855 her zaman "hazır olması gereken düğüm hazır değil" demektir** ve düğümün bir sonraki
  3857'si ("yeniden hazır") onu kapatır; 3857 Uygulama günlüğüne bilgi düzeyinde düşer ve her sürecin ilk hazır
  oluşunda da yazılır (yeniden başlatma, önceki sürecin açık bıraktığı uyarıyı kapatır). Beklenen "hazır değil"
  uyarı değildir: açılışın ilk 60 saniyesi (süre düğümün başlangıcından sayılır; hâlâ hazır değilse uyarı o zaman
  yazılır) ve tek başına istenmiş boşaltma yalnız JSON günlüğüne yazılır. Hazır değilken on dakikada bir hatırlatma
  (3856). Bir dakikanın içinde gidip gelen denetim dakikada en çok bir uyarı yazar (değişiklik sayısıyla); böylece
  yarı zamanlı 503 veren düğüm görünmez kalmaz. Bir denetim beklenmeyen bir hata fırlatırsa uyarı yalnız türünü
  söyler, hatanın kendisi bilgi düzeyinde bir kez yazılır (3858). Yoklama isteklerinin satırları hiçbir zaman uyarı
  düzeyinde yazılmaz. Payın "ulaşılabilir" satırı (4001) uyarısını (4000) aynı kuralla kapatır ve her sürecin ilk
  geçen denetiminde de yazılır. Sağlıklı yoklamanın maliyeti değişmedi (bir uçucu okuma). (4) Payın bilinen durumu
  bir dosya çağrısıyla değiştiği anda kayda yazılır; `doctor` kesintiyi artık bir yoklama aralığı geç görmez. Yoklama
  kuralı değişmedi. (5) Kurulum betiği yalnız adlı parametre alır (laboratuvardaki hatanın asıl nedeni konumla
  bağlanan bir sözcüktü), kurulum ve veri klasörlerini tam yola çevirir ve hangi yolu aldığını söyler, ağ sürücüsünü
  reddeder; 2 koduyla biterken "yeniden başlatın" demez. (6) Payı beklerken istemcinin bekleyişi (1, 2, 4, 8, 16, 30
  sn; yayılımıyla) protokolde ve işletim belgesinde yazılıdır; çekirdeğin testi sırayı sabitler; istemcinin davranışı
  değişmedi.
  Kabul edilenler: düğüm durdurulurken açık kalan uyarı bir sonraki açılışın 3857'sine dek açık kalır; bir dakikanın
  sonunda başka bir denetim düşmüşse uyarı o anki denetimleri adlandırır (sayı tutulan değişiklikleri içerir).
  Laboratuvarda görülmesi gerekenler (sonraki pencere): yeni satırların gerçek servisteki görünümü ve kurulum betiğinin
  yeni denetimleri.
- **`main` doğrulandı** (2026-12-09 12:11Z, `4f08bd3f`: .NET 1.996 test ve 20 atlanan (sözleşme 150, bütünleştirme 853, arama 103, birim 812, yük araçları 78), web 45 akış, kabuk 68 test iki kez, bildirim denetimi; kalan yok).
- **CI, `25b86102`: baştan sona yeşil** (teker teker koşan sunucu işi: beş yeşil, bir kırmızı; kırmızı aşağıdaki
  sınıftır).
- **`m4-ci-plan-stability` birleşti: plan kararlılığı testleri ölçtüklerinin iddia ettikleri şey olup olmadığını
  biliyor** (yazıldı, bağımsız okundu, düzeltildi; iki karar turu da bağımsız okundu). `a52878d4` koşusunda bir sınıfın
  dört testi aynı saniyede düşmüştü. İki ayrı neden çıktı. (1) *Üç hata:* plan önbelleği girdiyi iki çağrı arasında
  kaybetmişti (LocalDB'de yeni veritabanı son bağlantı kapanınca kapanır ve planları gider; her test sınıfının
  kapanışı bütün bağlantı havuzlarını boşaltır; bellek darlığı da girdileri atar). Test bunu hiç denetlemiyordu.
  (2) *Dördüncü hata:* SQL Server belleği darken aynı önbellekli plan, aynı girdilerle, **dönem dönem** normalin
  katlarını okur (11, 11, 11, sonra 297, 297, 297; o sırada çağrılar 1–2 ms yerine 8–15 ms sürer ve önbellek girdileri
  kaybolur). Liderin ilk kararı (ikinci çağıranın ikinci çalıştırmasını yargıla) yetmedi: dönem birden çok çağrı
  sürebiliyor. Liderin okumasını mühendisin tek sondası destekledi: dönem sırasında ifadenin toplamı 711 okuma iken
  tablolarına düşen okuma normal 11'di (5 + 3 + 3), fiziksel okuma yok; fazlalık kullanıcı tablolarında değil, SQL
  Server'ın kendi iç yapılarını yeniden okumasındadır. Hangisi olduğu aranmadı.
  **Kararlar:** her sıra üç çağrıdır (ilk çağıran derler, ikinci çağıran iki kez çalışır); tek bir önbellekli planın
  üçüne de hizmet ettiği görülmelidir (tanıtıcı, derleme zamanı ve üretim sayısı aynı, çalıştırma sayısı her çağrıda
  büyür), yoksa sıra ölçüm değildir ve yeniden alınır. Ölçüm olan ve sınırı aşan okuma bir saniyelik aradan sonra
  yeniden alınır; **plan ancak ölçülen her alımda sınırı aştıysa kötüdür** (kötü plan her çalıştırmada fazla okur; dönem
  geçer). Hiçbir alım ölçüm olmadıysa test "ölçülmedi" der (ayrı bir cümle). Bir sıra en çok 12 kez alınır (hepsi için
  tek sınır). İddianın sınırı değişmedi. Alımlar arasında plan değişirse test bunu söyleyerek düşer. Her alımın
  okumaları çıktıdadır. Kanıt: rastgele anlarda plan önbelleğini boşaltan bir bağlantıyla 100 koşunun 100'ü geçti;
  bilerek kötü yapılmış iki plan (zorlanan tarama: 72 / sınır 42; sabitlenmemiş `/sync`: yaklaşık 2.900 / sınır 132)
  her alımda düştü; 640 MB'a kısılmış SQL Server'da 20 koşunun 16'sı geçti (kalan dördü "ölçülmedi": önbellek girdiyi
  on iki alımın hepsinde kaybetti; kötü plan hükmü yok). İki ölçüm yardımcısı (`HotPathBenchmark`, dosya indirme
  ölçümü) ölçmedikleri bir sayıyı yazmak yerine "ölçülmedi" der.
  **İzleme listesine (M7):** belleği yetersiz bir SQL Server'da herhangi bir çağrı bir süre normalin katlarını
  okuyabilir ve yavaşlar; plan aynıdır. Üretimde SQL Server'a yeterli bellek verilmesi kurulum belgesinin
  önkoşuludur; ölçüm koşuları (m4-measure) SQL belleğini kayda yazar. Koşucuda bu sınıf "ölçülmedi" ile yine düşebilir
  (bellek çok darsa); o zaman çıktı nedenini söyler.
- **`main` doğrulandı**: `03b10117`'nin ağacı, bütün .NET takımının yeşil koştuğu dal ucuyla aynıdır (sözleşme 150,
  bütünleştirme 853, arama 103, birim 812, yük araçları 78; 20 atlanan); istemciler ve kabuk `4f08bd3f`'ten beri
  değişmedi.
- **CI, `260c6bad`: baştan sona yeşil** (masaüstü iş akışı dahil; teker teker koşan sunucu işi: altı yeşil, bir
  kırmızı; yeniden yazılan plan kararlılığı testleri koşucuda da geçti).
- **Kayıtlı ölçüm 2026-12-09'da başladı (liderin kararı).** Plan "2026-12-10'dan sonra" diyordu; nedeni yalnız pilot
  haftasıydı. Pilot 2026-12-09 02:03Z'de makinenin yeniden başlamasıyla kesin olarak durdu (kapısı ayrılmış aralıkta) ve
  makinede bizden başka iş koşmuyor. Ölçüm `m4-measure` dalında, tek çalışma ağacında ve sırayla üç bölümdür (A veri
  adımları, B satır 8, C masaüstü); kaydı sonunda bağımsız bir okuyucu ham dosyalarla karşılaştırır. Liderin bu ölçüm
  için kararları: yedek, ölçümün veritabanına yazdığı her şeyden önce alınır (yalnız kopya, sistem diskine; M4
  kapanınca silinir); göç ve dizinlerin biçim 5'e yeniden kurulması paketin görevinde sırayla emredildi; satır 8'de ilk
  koşu kayda girmez, kayda girenler yapılış sırasıyla ilk üç geçerli koşudur, hiçbir koşu daha iyisiyle değiştirilmez.
  Bölüm A bitti (kayıt dalda; birleşince buraya özetiyle yazılır): göç 6,7 sn, yedek doğrulandı, iki dizin yeniden
  kuruldu (2 saat; 8. bölümdeki 30–45 dakikalık tahmin yanlıştı, tutulan veritabanında 50 değil 115,5 milyon mesaj var).
- **`m4-testnode-runtime` birleşti: ölçen düğüm ürün gibi koşar** (yazıldı, bağımsız okundu, düzeltildi). Bölüm B'nin
  kayıt dışı ilk koşusunda yükleme yükü tuttu (360 / 360 yükleme, telde 124,71 MB/sn) ama onay p99'u sınırı aştı
  (fan-out 34,05, sohbet 33,79 ms; sınır 30), evrenin içinde ve dışında aynı. Mühendis kayda hiçbir koşu almadan durdu ve
  nedenini buldu: satır 8'i ölçen sınama düğümü **iş istasyonu çöp toplamasıyla ve tek yığınla** koşuyordu (yaklaşık
  1.362 saniyede 801 toplama, 33,3 sn duraklama, en uzunu 124 ms); ürün sunucu çöp toplamasıyla ve uyarlanır kip kapalı
  koşar (M3'ün düğümü aynı taban yükte: 16 yığın, 34 toplama, 1,97 sn). Sınama düğümünün projesi ürününkinden başka bir
  SDK kullanıyordu. Başka çalışma zamanı ayarıyla alınan ölçüm ürünün ölçümü değildir: araç düzeltildi, ölçüm ondan
  sonra sürer. Yapılan: sınama düğümü ürünün SDK'sıyla derlenir, derlenmiş iki çalışma zamanı yapılandırması bayt bayt
  aynıdır ve bir test ikisini karşılaştırıp ayrışan özelliği adıyla söyler (düzeltmeden önce düştü); ürünün proje
  dosyası ve derlenmiş yapılandırması değişmedi; çalışma zamanına ya da ana makineye ulaşan 41 proje özelliğinde fark
  yok; yük raporu sunucu programını, düğümün toplama kipini, yığın sayısını, uyarlanır kipi, işlemci sayısını ve
  sürücünün ortamındaki çalışma zamanı değişkenlerinin adlarını yazar; `docs/load-tools.md` kalan farkların hepsini tek
  yerde adlandırır. Küçük tanı koşusunda (kayıt değildir) sınama düğümü 12 işlemcide 12 yığınla, ürünün programıyla aynı
  kipte koştu.
  **Liderin kararları (satır 8'in kaydı için):** kayıtlı bir koşuda düğümün toplama kipi sunucu, uyarlanır kipi kapalı,
  yığın ve işlemci sayısı maskesindeki işlemci sayısına eşit olmalıdır; değilse koşu **geçersizdir** (ürünün o
  işlemcilerdeki yapılandırması ölçülmemiştir; maske süreç başladıktan sonra kurulduğu için bu bir yarıştır ve rapor
  kimin kazandığını gösterir). Koşulların satırı sürücünün ortamındaki çalışma zamanı değişkenlerinin adlarını yazar ve
  hangisinin çalışma zamanını değiştirdiğini söyler. Düzeltmeden önceki ilk koşu tabloda "düzeltmeden önce, kayıt dışı"
  olarak kalır; küme düzeltilmiş araçla yeniden başlar (yeni bir kayıt dışı ilk koşu, sonra ilk üç geçerli koşu;
  veritabanının sürüm sınırı altında kalan yeri en çok yedi koşuya yeter). Bölüm A'nın sayıları `260c6bad` yapısında
  kalır (okumalar ve göç sınama düğümünü kullanmaz); B ve C yeni yapıda koşar ve kayıt bunu yazar.
  Masaüstü iş akışının kapsamına sınama düğümü eklendi (kabuğun akışları onu başlatır; kapsamda yoktu).
- **`main` doğrulandı**: `1c573aa2`'nin ağacı, bütün .NET takımının yeşil koştuğu dal ucuyla aynıdır (sözleşme 150,
  bütünleştirme 853, arama 103, birim 812, yük araçları 79; 20 atlanan); web akışları yazarın ucunda 45 / 45 geçti
  (sonraki tek değişiklik belge ve küme aracının rapor yazıcısıdır); kabuğun akışları CI'da ve ölçümün C bölümünde koşar.
- **CI, `72e61cc5`: baştan sona yeşil**, masaüstü iş akışı dahil (kabuğun akışları koşucuda düzeltilmiş sınama düğümüyle
  geçti; teker teker koşan sunucu işi: yedi yeşil, bir kırmızı).
- **Kayıtlı ölçüm yapıldı (`m4-measure`, 2026-12-09 12:55Z – 21:19Z; kayıt `docs/m4-measurements.md`, raporlar
  `docs/m4-runs/`; üç bölüm sırayla, kaydın tamamını bağımsız bir okuyucu ham dosyalarla karşılaştırdı ve bütün sayıları
  doğruladı; itirazları kurallara ve hükümlere ilişkindi, aşağıdaki kararlar onların yanıtıdır).**
  *Veri adımları (yapı `260c6bad`):* yedek her şeyden önce alındı ve doğrulandı (38,6 GB, sıkıştırmasız: bu sürüm
  sıkıştırmayı reddeder; sistem diskinde, M4 kapanınca silinir). Tutulan veritabanında 115,5 milyon mesaj vardı. **M4
  göçü 6,749 sn** sürdü (üyelik dizininin yeniden kurulması en çok 4,75 sn; günlüğe 2,1 MB, veri dosyasına 316 MB; dosya
  büyümedi). Değişen okumalar, göçten önce ve sonra: metin gönderimi, `/sync` ve 500 mesajlık yakalama koşular arası
  yayılımın içinde (yakalamanın mantıksal okuması değişmedi: 3.794 / 3.795); geçmiş sayfası yaklaşık 0,03 ms yavaş (p50
  0,396 → 0,421 ms); yeni adım, onar ekli 500 dosya mesajının yakalaması: p50 / p99 12,6 / 15,8 ms, 5.374 mantıksal okuma.
  İki arama dizini biçim 5'e yeniden kuruldu: 115,5 milyon belge, 34,1 GB, **7.322 sn** (kaydın 8. bölümündeki 30–45
  dakikalık tahmin 50 milyon mesaja göreydi ve yanlıştı).
  *Satır 8, sıcak yol dosya yükü altında (yapı `72e61cc5`'in kodu):* düzeltilmiş araçla yapılan dokuz koşunun dokuzu da
  aracın bütün denetimlerini geçti. Yükleme evresinin ilk üç geçerli örneği (M1, M2, M3), en kötüsü M3: fan-out ack /
  sohbet ack / canlı fan-out p99 **5,51 / 8,00 / 7,57 ms**; kararlı pencerenin geri kalanının ilk üç geçerli örneği (M1,
  M2, N1), en kötüsü N1: **2,97 / 4,29 / 4,38 ms**; sınırlar 30 / 30 / 150. Her koşuda 360 / 360 yükleme bağlandı (telde
  124,5–125,0 MB/sn, her an en az on yükleme uçuşta), 6.000 dosya mesajının hiçbiri başarısız olmadı, 13.560 taramanın
  hepsi gerçek sağlayıcıdan temiz döndü (evrede p99 178–185 ms), pay hiç kullanılamaz sayılmadı, durgun parça yok; düğüm
  ürünün kipinde koştu (sunucu toplaması, 16 yığın, toplam duraklama yaklaşık 1,4 sn).
  *Satır 7, masaüstü bütçeleri:* üç geçerli koşunun en kötüsü: ılık açılış ortancası **0,724 sn** (sınır 1,0), özel
  çalışma kümeleri toplamı **137,8 MB** (sınır 300).
  *Satır 2, yükleme kesintiden kurtulur:* masaüstünde ve web'de art arda beşer gürültülü koşu ilk koşudan itibaren geçti,
  sessiz kesinti iki yüzeyde bir koşuda geçti (kesilen parçanın yeniden gönderimi 54,2 ve 60,8 saniyede kabul edildi;
  sınır 91). On iki ayağın hepsinde parça baytları 104,19–104,32 MB (sınır 116,78), her parça düğüme bir kez kabul
  ettirildi, paydaki dosyanın SHA-256'sı kaynağınkine eşit, tek bir mesaj dosyayı taşıdı ve tarama temiz bitti.
- **Liderin ölçüm kararları (2026-12-09 akşamı verildi, 2026-12-10'da gerekçeleriyle buraya yazıldı; okuyucunun haklı
  itirazı: bir kısmı sonuçlar görüldükten sonra verildi ve yazılı kaynağı yoktu).**
  1. *Geçerliliğin birimi evredir* (bu planın 6. bölümü "yabancı süreç kuralı evre başına" der; M3'ün yeniden ölçümü de
     böyle karara bağlandı, `docs/m3-plan.md` P20 (ho) (1)). Satır 8'in koşu başına iki evresi vardır; her evre, koşuların
     yapıldığı sıradaki ilk üç geçerli örneği geçtiğinde sağlanır. Atılan ve geçen evre "bozulma altında tuttu" diye
     yazılır ve üçe sayılmaz.
  2. *Defender'ın motoru ölçülen yolun parçasıdır*, yabancı süreç değildir: yükü ürünün kendi taramasından (AMSI
     sağlayıcısı) ve koşunun paya yazdığı dosyaların gerçek zamanlı korumasından gelir, ikisini de koşu doğurur. Evre
     başına yüküyle listelenir, evre atmaz. Üretimde yazma tarafındaki koruma dosya sunucusundadır; burada pay ölçülen
     makinenin kendi klasörüdür ve motor düğümün işlemcilerine sınırlı değildir: ikisi de koşunun aleyhinedir. Motor
     yabancı sayılsaydı bu makinede hiçbir yükleme evresi geçerli olamazdı (her koşuda 3–21 örnek).
  3. **Adlı sapma: koşu sınırı aşıldı.** M3 kaydının 8.1'i bir kümeye en çok sekiz koşu tanır; üç geçerli çıkmazsa satır
     "bu makinede belirlenemedi" olur. Düzeltilmiş araçla küme yedi koşuda durduruldu (M0 kayıt dışı, M1–M6), çünkü lider
     veritabanının yerini koşu başına 589 MB sayarak "en çok yedi" demişti (gerçek büyüme 316–343 MB'tı; yer vardı).
     Yedi koşuda pencerenin geri kalanının yalnız iki geçerli örneği vardı; öbür dört koşuyu makinenin başka işleri
     geçersiz kıldı (Windows Search, .NET yerel görüntü derlemesi, sistem geri yükleme görevi, laboratuvar sanal
     makineleri). Lider bunu gördükten sonra en çok dört koşu daha tanıdı. Örnek ve arama süreçleri o arada durdurulmuş
     olduğu için ilki kayda girmedi (N0, durum değişikliğinden sonraki ilk koşu), ikincisi (N1) geçerliydi ve sayıldı:
     N1 düzeltilmiş kümenin dokuzuncu koşusudur ve bir yeniden başlatmadan sonra alınmıştır. Yazılı kuralın dar okumasıyla
     satır 8'in bu evresi "belirlenemedi"dir; kayıt bunu söyler. Liderin gerekçesi: sınır, geçen koşu seçilmesin diyedir.
     Geçerlilik koşunun sonucuna bakmaz (başka süreçlerin işlemci kullanımına bakar), sayılan örnek sırayla gelen ilk
     geçerli örnektir ve durma kuralı sonuca bağlı değildir; N1 kalsaydı satır "tutmadı" olurdu. Yapı, veritabanı, düzen,
     araç ve koşullar N1'de aynıydı; değişen yalnız yeniden başlatmaydı ve onu kayıt dışı N0 karşıladı. Düzeltilmiş araçla
     alınan dokuz koşunun hepsi sınırların çok altında geçti (en kötü p99 8,3 ms; sınır 30). **Çıkış kriterinin 8. satırı
     bu kayıtla, bu adlı sapmayla karşılandı.**
  4. *Satır 2'nin "önizleme görünür" cümlesi ve düğüm değişimi ayrı gösterilir.* Kesinti akışının 100 MB'lık dosyası resim
     değildir; önizleme yalnız resimler içindir ve göndericinin istemcisi üretir (K12). Kesinti akışı mesajın oluştuğunu
     ve taramanın bittiğini gösterir. Yüklemeden sonra önizlemenin görünmesi web akışı F2'dedir
     (`clients/apps/web/e2e/flows/files-verdicts.flow.ts`, kesintisiz; her doğrulamada ve CI'da koşar). Düğüm değişimi
     sunucu bütünleştirme testindedir (`UploadTwoNodeTests`: kesilen parça ve parçanın ortasında giden düğüm, tamamlama
     öteki düğümde; düzgün durdurma). Adlı sınır: küçük resmin kendi yüklemesi kesinti altında gösterilmedi (aynı yükleme
     modülünün tek parçalı yoludur). **Çıkış kriterinin 2. satırı bu üç kanıtla karşılandı.**
  5. *"Durum değişikliğinden sonraki ilk koşu kayda girmez" kuralı* süre ölçen koşular içindir (soğuk önbellek sayıyı
     bozar). Masaüstü bütçelerinde aracın kendi saymadığı soğuk ilk açılışı bu kuralı karşılar; iki koşunun bir derlemeden
     saniyeler sonra başlaması yalnız aleyhe işler (en kötü koşu zaten odur). Geçti/kaldı diyen kesinti akışlarına kural
     uygulanmaz: soğuk başlangıç yalnız başarısızlığı kolaylaştırır.
  6. *Satır 7'nin belleği ölçüldüğü koşulla yazılır:* 26 kullanıcılı tohumda beş doğrudan konuşma açıldıktan sonra,
     ekranda konuşma başına 3–4 satır çizilmişken (konuşmaların gerçek uzunluğu raporda yoktur; tohumun ortalaması
     yaklaşık 33 mesajdır). Satırın yazımı ("beş konuşma açıldıktan sonra") karşılanmıştır; uzun geçmişle ve medyayla marj
     ölçülmedi (adlı sınır). Ölçüm aracının açtığı konuşmaların mesaj sayısını yazması ve uzun geçmişli konuşmaları açması
     sonraki masaüstü paketinin işidir; sayı sınırın yarısını geçerse satır yeniden açılır. **Çıkış kriterinin 7. satırı
     bu kayıtla karşılandı.**
  Küçük borçlar: bütçe aracı "20 tohum kullanıcı" yazar, düzenek 26 tohumlar (eski metin); masaüstü düzeneği koşan
  düğümün toplama kipini göstermez (kanıt yalnız bayt bayt aynı yapılandırma dosyasıdır). İki mühendis, koşuların dışında,
  yanlışlıkla ölçüm klasörünün tamamını kapsayan birer metin araması başlattı (yalnız okudu; hiçbir şey yazılmadı, hiçbir
  araç dizini açmadı); ortak brife "karalama kökünde ve ölçüm klasöründe özyineli arama yapılmaz" cümlesi eklendi.
  Makinede kalan (liderin, M4 kapanınca silinir): yedek dosyası, ölçümün çalışma ağacı ve derlemeleri. Tutulan
  veritabanında sürüm sınırının altında yaklaşık dört koşuluk yer kaldı; daha fazlası yedekten dönmeyi gerektirir.
- **CI, `1cf4d18c`: baştan sona yeşil** (teker teker koşan sunucu işi: sekiz yeşil, bir kırmızı).
- **`m4-desktop-budgets-history` birleşti: masaüstünün belleği kişi gerçekten yazışırken ölçüldü** (yazıldı, bağımsız
  okundu, düzeltildi). Karar 6'nın adlı sınırını (uzun geçmiş ve medya ölçülmedi) kapatır. Bütçe aracı artık ölçülen
  kişinin beş konuşmasının her birine gerçek gönderim yolundan 2.000 mesaj daha yazar, birine ürünün kendi yükleme yolundan
  yirmi resimli mesaj gönderir, her konuşmada fare tekerleğiyle en az on sayfa geçmişe gidip en yeniye döner ve belleği
  ilk kümedeki gibi okur; ürüne hiçbir kanca eklenmedi. Rapor konuşma başına düğümdeki mesajı, istemcinin yerel
  deposundaki mesajı, gidilen sayfayı ve çözülmüş resmi yazar. **İkinci kayıtlı küme (2026-12-09 gecesi, üç geçerli
  koşunun en kötüsü): ılık açılış ortancası 0,769 sn (sınır 1,0), özel çalışma kümeleri toplamı 185,4 MB (sınır 300).**
  Dördüncü koşu gerekti (biri sanal makinelerin yüküyle geçersizdi). Konuşma başına düğümde 2.013–2.097 mesaj, istemcinin
  deposunda 550; yirmi resmin yirmisi çizildi. Artışın çoğu en büyük WebView2 sürecindedir (89–97 MB; ilk kümede 61–64).
  **Liderin kararları (2026-12-10):**
  1. *Karar 6'nın "sayı sınırın yarısını geçerse satır yeniden açılır" cümlesi yerine getirildi:* sayı 150 MB'ı geçti,
     lider satıra yeniden baktı. Sayı liderin "mesajlaşmada" tanımıyla alınmıştır ve sınırın 115 MB altındadır; kayıtlı
     ya da kayıt dışı hiçbir okuma 220,4 MB'ı geçmedi (en yüksek iki okuma aracın daha kaba kaydıran, commit'lenmemiş bir
     sürümündendir; bugünkü araçla en yüksek okuma resimsiz bir tanı koşusunun 195,5 MB'ıdır). Ayar yapılmadı. **Çıkış
     kriterinin 7. satırı iki kümeyle karşılandı**; kayda geçen sayı ikinci kümeninkidir.
  2. *Tanımdaki "istemci birkaç yüz mesaj tutar" koşulu kişinin yaptığıdır* (on sayfa geri gidip en yeniye dönmek);
     yerel depodaki 550 mesaj bunun yapıldığını gösterir. Bellekte kalan, ürünün zaman çizelgesi penceresinin tuttuğudur
     (konuşma başına en çok yaklaşık 200 satır, ürünün tasarımı) ve ölçülen de odur; ayrı bir sinyal istenmez.
  Gözlemler (hüküm değildir): bellek, geçmişin nasıl kaydırıldığına göre yaklaşık 35 MB oynadı (bütün okumalar 176–220 MB
  arasında); resimlerin payı ayrılamadı; ikinci kümenin açılışı ilkinden 0,03–0,045 sn yavaş ve farkın çoğu tohumdan
  değildir (aynı yapılarda ilk kümenin koşuluyla tanı koşusu 0,742 sn okudu). **İzleme listesine (M7 ve pilot):** bu
  bütçe bir iş günü boyunca açık kalan uygulamanın belleğini ölçmez (uzun oturum, onlarca konuşma, sızıntı); gerçek
  kişilerle pilot bunu gösterir.
  Ayrıca: her düzenek başlattığı düğüm programını ve onun çöp toplama kipini sonuç dosyalarına yazar (koşan sürecin iş
  parçacığı adlarından okunur; kaynağı çıktıda yazılıdır); `Read-Shortcut`'ın hatası Windows PowerShell 5.1'de de çağırana
  döner (CI yalnız başarılı yolu çalıştırır; hata yolu iki sürümde elle gösterildi); "20 tohum kullanıcı" metni düzeltildi;
  `measure.ts`'in varsayılanı ikinci kümenin koşuludur, ilk kümeninki `--short` ile alınır. Düzeneğin kendi protokol
  istemcisi kimlikleri UUIDv7 olarak üretir.
- **`main` doğrulandı**: `46d09bc5`'in ağacı dal ucuyla aynıdır; değişen yalnız masaüstü düzeneği (TypeScript), bir
  kurulum sınama betiği, kayıt ve raporlardır; paketin ucunda biçim, tip ve lint denetimleri temizdi, düzeneğin son hâli
  kayıt dışı bir koşuyla çalıştırıldı (0,760 sn; 183,4 MB; yirmi resmin yirmisi çözüldü). Sunucu, ürünün web ve kabuk
  kodu değişmedi; kabuğun akışları CI'da koşar.
- **M3 kapandı (2026-12-10).** Pilotun son satırı kesinleşti ve temiz; haftanın hükmü, bağımsız okuyucunun kanıta karşı
  okuması ve M3'ün kapanış kaydı `docs/m3-pilot.md` §4–§5 ile `docs/m3-plan.md` P22 (E)'dedir. M4'e geçenler: pilotun
  haftalık arayüz başarısızlıklarından biri yeniden üretiliyor (`m4-pilot-findings`, aşağıda); gerçek kişilerle pilot
  sahibin yer kararını bekler. Pilotun klasörü ve LocalDB örneği silindi; M3'ün ölçüm klasörlerinin temizliği süren
  paketler bitince yapılır (tutulan çift ve yedeği M4 kapanana kadar kalır).
- **CI: `fd440da4` ve `96a7292f` baştan sona yeşil. `271fe0c6`'da CI yeşil, masaüstü iş akışı bir kez kırmızı**
  (kabuğun dosya akışı, bırakılan resmin açma düğmesini beklerken zaman aşımına uğradı), aynı commit'te ikinci denemede
  yeşil. Liderin ilk tahmini (satır küçük zaman çizelgesinde ekrandan kayıyor) yanlıştı; neden aşağıdaki ürün kusurudur.
  O gönderim yerel tam doğrulama koşulmadan yapılmıştı (ağaç paketin doğruladığı uçla aynıydı; değişen yalnız masaüstü
  düzeneği ve belgelerdi) ve kusuru o gönderim getirmedi: yarış M4'ün dosyalarından beri üründedir.
- **`m4-shell-files-flow` ve `m4-timeline-file-state` birleşti: temiz bir dosya artık "Taranıyor"da takılı kalmaz**
  (ikisi de yazıldı, bağımsız okundu, düzeltildi; ikincisi birincisini içererek birlikte alındı). *Kusur:* dosyanın ve
  küçük resminin tarama sonuçları kişi mesajı göndermeden önce yazılmışsa düğümün ilk olayı (rev 0) kesin durumu zaten
  taşır ve ardından değişiklik olayı gelmez. İstemcinin deposu kesin durumu tutar; ama zaman çizelgesi bir satırın
  görünümünü kimlik, rev ve seq aynıysa aynı sayıyor ve eklere bakmıyordu (`packages/hooks/src/timeline.ts`, `sameView`).
  Onayın tahminiyle ("Taranıyor", o da rev 0) çizilen satır öyle kalıyordu: kişi kendi temiz dosyasını pencere yeniden
  kurulana kadar açamıyor ve indiremiyordu; web'de ve masaüstünde. *Nasıl bulundu:* ilk paket akışı dört işlemcide
  yeniden üretti (42 koşuda 6; belirleyici senaryoyla 5'te 5), başarısızlık anındaki zaman çizelgesini, soket karelerini
  ve deponun satırını okudu; öbür adaylar (kayan satır, hâlâ taranan önizleme, adı uymayan düğme) kanıtla elendi. Akış
  artık bırakılan resmin kendi açma düğmesini bekler, kusur dönerse adıyla düşer ve başarısız adımda zaman çizelgesini
  sonuç dosyasına yazar (yeni CI çıktısı yok); zaman aşımı uzatılmadı, yineleme eklenmedi. *Düzeltme:* görünüm, satırın
  çizdiği herhangi bir şey aynı rev'de değiştiğinde de yenilenir: görünümün, saklanan durumunun ve her dosyanın bütün
  alanları karşılaştırılır (tipli tablolar: yeni bir alan nasıl karşılaştırılacağını söylemeden derlenmez; iç içe üç tip
  elle karşılaştırılır ve tipli bir testle korunur). Aynı karşılaştırmayı kullanan yanıt bölmesi ve Etkinlik listesi de
  düzeldi ve kendi testlerini aldı; saklanan durumun öbür alanları (örneğin onayın yerel saatinin yerine sunucunun
  saatinin gelmesi) aynı düzeltmeyle kapandı. Bakılıp bulunmayan yerler: sohbet listesinin son satırı, arama sonuçları,
  tutulan listeler, kabuk. *Kanıt:* düzeltmesiz düşen testler; kabuğun akışı dört işlemcide art arda 30 / 30 (önce 20'de 4
  ve 20'de 2 düşüyordu); belirleyici senaryo 5 / 5 temiz; web akışları 45 / 45.
  *Ölçüm ve liderin kararı:* web hız aracıyla iki önce/sonra çifti alındı (üçer koşu). "50 satırlık pencerede gönderim"
  satırı birinci çiftte yayılımını aştı (11,8 → 14,6 ms; önceki aralık 10,7–13,9), ikinci çiftte aşmadı (12,2 → 11,8);
  öbür satırlar iki çiftte de yayılımın içinde kaldı (kaydırma, konuşma değiştirme, 100 bin mesajlı açılış, büyümüş
  pencerede gönderim). Görev "yayılımı aşan satırda dur" diyordu; yazar ikinci çifti aldı ve "aşan satır yok" yazdı,
  okuyucu bunu düzeltti. Lider kabul etti, gerekçesiyle: yeni karşılaştırmanın ölçülen maliyeti 50 eşit satırda 31
  mikrosaniyedir (önce 0,7), yani o 2,8 ms'lik farkın yaklaşık yüzde biri; fark karşılaştırmadan gelemez. Satır bir
  sonraki kayıtlı web bütçesi ölçümüne kadar **izleme listesindedir**. İlk yük 247,05 / 250 kB oldu (önce 246,84; kalan
  2,95 kB: izleme listesi).
  Pilotun 14. bulgusu (bahsetmeden sonra kendi mesajında satır işlemlerinin görünmemesi) bu kusur değildir (okuma ve bir
  birim testi): `m4-pilot-findings` gerçek tarayıcılarda yeniden üretiyor.
  *Ders (liderin):* koşucuda bir kez düşen akış, nedeni adlandırılana kadar "arada bir düşen akış" sayılmaz; bu kez
  arkasından bir ürün kusuru çıktı.
- **`main` doğrulandı** (2026-12-10 03:52Z, `549a5ae8`: .NET 1.997 test ve 20 atlanan (sözleşme 150, bütünleştirme 853, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 68 test iki kez, ilk yük 247,05 / 250 kB, bildirim denetimi; kalan yok).
- **`m4-pilot-findings` birleşti: duran imlecin altında çizilen kendi mesajı artık işlemlerini gösterir** (yazıldı,
  bağımsız okundu, düzeltildi). Pilot haftasının 14. bulgusu gerçek tarayıcılarda (kurulu Edge ve Chrome) yeniden üretildi
  ve **ürün kusuru** çıktı; iki adayın ikisi de tam doğru değildi. *Koşul:* konuşma eski bir mesajda açılmışken (Etkinlik'ten
  ya da aramadan) zaman çizelgesinin altında yüzen "En yeni mesajlara git" düğmesi durur; imleçle seçilen bahsetme
  seçeneği o düğmenin üstüne denk gelir; gönderince liste en yeniye gider, düğme kalkar ve yeni satır duran imlecin altında
  çizilir. Tarayıcı satıra, imlecin hiç ayrılmadığını söylediği bir kaptan "üzerine geldi" olayı yollar; arayüz kitaplığı
  bunu işlenmiş sayar ve satırın üzerine gelme durumu kurulmaz. **İmleci satırın içinde oynatmak yetmiyordu**; ancak
  satırdan çıkıp geri gelmek ya da klavye odağı işlemleri gösteriyordu. Düzeltmesiz oranlar: Etkinlik'ten açılınca Edge'de
  5'te 3, Chrome'da 3'te 2; aramadan Edge'de 5'te 2; konuşma en yenideyken 100'de 0. `@herkes` adayı çürütüldü (yalnız
  seçeneği düğmenin üstüne geldiğinde düşer). *Düzeltme:* satır, içindeki imleç hareketini de üzerine gelme sayar (hiç
  kımıldamayan imleç yine bir şey göstermez; klavye yolu, düzenleme penceresi, arşiv ve silinmiş kuralları değişmedi).
  Düzeltmesiz düşen bir bileşen testi ve bahsetme akışına (B6) eklenen bir adım vardır; adım, seçeneğin ortasının düğmenin
  kutusunda olduğunu doğrular, yoksa sessizce geçmek yerine düşer. İlk yük 246,84 → 246,87 kB (bu paketin payı).
  *Düzenek:* pilotun düzeneği başarısız eylemde yargı için gerekeni yazar: Playwright'ın çağrı günlüğü (hafta boyunca
  renk kodları yüzünden kayboluyormuş), konuşmanın türü, çizilen satır sayısı, açık pencere ve menüler, hedef satırın
  anahtarı ve türü, imlecin gerçekten hedefin üstünde olup olmadığı; mesaj metni ve kişi adı taşımaz. Yanıt eyleminin üç
  beklemesi adını söyler; gönderilemeyen satırlara yanıt bölmesinde de bakılır; satırlar anahtarıyla tutulur; başarısız
  düzenleme ve silme bilerek aynı mesajda yinelenir ve bunu yazar. Tur bilerek yapılan bir başarısızlıkla biter (alanları
  göstermek için; sayıma girmez). 5. bölümün 14–18. bulgularının karar hücreleri yazıldı. Açık: gerçek bir tarayıcıda
  hedefi bahsetme ya da yanıt dizisi kökü olan bir başarısızlık henüz görülmedi (alanların o okumaları kanıtsız); 18.
  bulgunun bir kısmı 14'le aynı nedenden olabilir, sonraki koşu gösterir; düzeneğin işlemci sınırı LocalDB'nin kabul
  ettiği bir aralık ister (`0-23` reddedildi, `16-23` çalıştı).
  Böylece pilot haftasının arayüz başarısızlıkları iki ürün kusuru çıkardı (bu ve yukarıdaki "Taranıyor"); ikisi de mesaj
  kaybı değildi ve ikisini de denetim değil, düzeneğin ve akışların kendi başarısızlıkları gösterdi. **İzleme listesine
  (M7 ve gerçek kişilerle pilot):** betikli istemcilerin başarısız eylemleri artık her gün ayıklanır (5. bölümün sözü);
  hafta sonuna bırakılmaz.
- **CI ve masaüstü iş akışı, `324a463d`: baştan sona yeşil** (kabuğun dosya akışı, kusurun ilk göründüğü dört işlemcili koşucuda düzeltmeyle geçti). **`main` doğrulandı** (2026-12-10 04:28Z, `40a53cb5`: .NET 1.997 test ve 20 atlanan (sözleşme 150, bütünleştirme 853, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 68 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **CI, `348a7c55`: baştan sona yeşil** (masaüstü işleri bu gönderimde kapsam dışıydı: değişen web kaynağı ve pilot
  düzeneğiydi; kabuğun akışları web kaynağındaki her değişiklikte koşmaz, tarayıcıdaki akışlar koşar. Teker teker koşan
  sunucu işi 2026-12-08'den beri: on üç yeşil, bir kırmızı).
- **M3'ün ölçüm temizliği yapıldı (2026-12-10, lider; K9).** Silinenler, her biri silinmeden önce bakılarak ve tam adıyla:
  arama kümesi (LocalDB örneği, ikinci diskteki iki veritabanı dosyası, 500 milyonluk dizini taşıyan küme klasörü), uç
  biçimli çiftin kümesi ve örneği, öbür mühendislerin eski sınama örneği, iki ölçüm çalışma ağacı ve birleşmiş dalı,
  pilotun klasörü ve örneği. Sistem diskinde 244 GB, ikinci diskte 17 GB boşaldı. **M4 kapanana kadar kalanlar:** tutulan
  çiftin kümesi (`m3pair`: örneği, ikinci diskteki iki dosyası, iki arama dizini), göçten önce alınan 38,6 GB'lık yedek,
  koşu sırrı, ölçümün ve masaüstü paketlerinin çalışma ağaçları. Bakılmayan: LocalDB'nin kullanıcı profilinin kökünde
  bırakmış olabileceği sahipsiz veritabanı dosyaları (neyin bizim olduğu ayrıca denetlenmeden silinmez).
- **Kapanış denetimi, ikinci bölüm** (2026-12-10; ölçüm ya da laboratuvar isteyen satırlar: 2, 3 ve 10'un laboratuvar
  yarıları, 5, 7, 8, 11, 12; her satıra bir bağımsız okuyucu, her eksiğe onu çürütmeye çalışan ikinci bir okuyucu; yalnız
  okudular, `07b07a15` üzerinde). **Yedi satırın hepsi "karşılanıyor, eksikleri var"**: 36 eksikten 19'u ikinci okumada
  durdu, ikinci okuyucular 9 tane ekledi. Hiçbiri bir satırın sayısını ya da hükmünü değiştirmiyor; hepsi kanıtın
  söylediğinden fazlasını söyleyen ya da kanıtı depoda olmayan cümlelerdir. Satır 6 ve satır 5'in laboratuvar ayağı
  denetimin dışındadır: istemci makinesi ister (K2b, sahibin yanıtını bekliyor).
  *Önemlisi (yüksek; 8, 7 ve 12'de üç kez):* hangi koşunun ve evrenin sayıldığı, depoda olmayan işlemci örneklerine ve
  bir yargı betiğine dayanıyor; kayıt bunu kendisi de söylüyordu. M2'nin kaydı pencere özetlerini depoya koymuştu.
  *Öbürleri, kısaca:* satır 8'in kalan-pencere örnekleri iki kümeden geliyor ve adlı sapma bunu söylemiyor; "değişen her
  okuma önce/sonra" ölçümünün okuduğu sayfalarda dosya mesajı yok; satır 7'nin "mesajlaşmada" tanımı depoda yazılı
  değildi; satır 5'in reddedilen paketi yalnız kabuğun günlüğüne düşüyor, eski sürüm "güncel" satırıyla aynı görünüyor,
  tur koşucuda yükseltilmiş süreçte koşuyor ve kanıtı süresi dolan bir CI günlüğü; satır 2'nin düğüm değişimi testinin
  bayt sınırı hiçbir zaman düşemez; laboratuvarın sahnelediği her pay kesintisi hemen hata veren türdendi, sağlayıcının
  100 MiB'lik arabelleği gerçekten okuduğu gösterilmedi; kaydın durum paragrafı, bir koşu adı, bir tablo hücresi.
  **Liderin kararları:**
  1. *Geçerlilik kanıtı depoya girer* (`m4-audit2-validity`): kaydın saydığı her deneme için evre pencerelerinin özeti
     (eşiği geçen yabancı süreçler yalnız Windows bileşeni ya da kendi programımızsa adıyla, değilse sınıfıyla; süreç
     kimliği, yol, makine adı yok) ve yargı betiği. Yargı ham örneklerden yeniden koşulur; kayıtla her fark lidere
     bildirilir, kayıt sessizce düzeltilmez.
  2. *Satır 8, iki küme:* kalan-pencerenin üç geçerli örneği M1 ve M2 (küme 2) ile N1'dir (küme 3; SQL örneği ve iki arama
     süreci yeniden başlatıldıktan sonra). Küme sınırı bu evre için aşılmıştır ve **aynı adlı sapmanın parçasıdır**
     (koşu üst sınırıyla birlikte). Gerekçe: yeniden başlatmanın iki yanında aynı ikili ve aynı veritabanı vardı, durum
     değişikliğinden sonraki ilk koşu (N0) kuralın istediği gibi kayıt dışı kaldı, üç koşunun değerleri birbirini tutuyor (fan-out
     ack / sohbet ack / canlı fan-out p99: M1 2,71 / 3,98 / 4,16, M2 2,84 / 4,18 / 4,32, N1 2,97 / 4,29 / 4,38 ms; sınırlar
     30 / 30 / 150; *düzeltme, 2026-12-13:* ilk yazımda N1'in üç ölçüsü üç koşunun değeri gibi ve tek sınırla yazılmıştı),
     yükleme evresinin üç örneği tek kümedendir. Yeni koşu yapılmaz (veritabanında beş koşuluk
     yer kaldı; yeni bir küme için ilk koşu yine kayıt dışı olurdu ve kazanılacak şey sınırın yedide biri kadar olan bir sayının
     dördüncü örneğidir). Yazılı kuralın dar okuması değişmedi ve kayıtta durur: "bu makinede belirlenemedi".
  3. *Satır 8, önce/sonra okumalar:* karşılaştırma tanı amaçlıdır (derleme başına tek koşu, yabancı süreç örneklemesi
     yok) ve kayıt bunu söyleyecek. Biçimi değişen okumanın, elli dosya mesajı taşıyan geçmiş sayfasının, önce/sonra
     ölçümü değişiklik yapılırken alınmıştır (`docs/data-model.md`); kayıt onu koşullarıyla anar. 115 milyon mesajda
     bu biçim ölçülmedi: **izleme listesi (M7'nin performans turu)**.
  4. *Satır 5, "bildirilir":* M4'te bu, kabuğun kendi günlük satırıdır (`update.refused`, adım ve neden), BT okur;
     kişi bir şey görmez (yapabileceği bir şey yoktur), sunucuya haber gitmez (masaüstü M4'te sunucuya bir şey
     bildirmez). Geçerli imzalı ama çalışandan **eski** sürüm sunan bildirim artık "güncel" değil, kendi nedeniyle
     "reddedildi" yazar (`m4-audit2-code`); BT'nin bir sürümü eskisini yeniden yayınlayarak geri alması da böyle
     görünür: masaüstü geri gitmez ve bunu söyler. **İzleme listesi (M7):** reddedilen güncellemenin makineye gitmeden
     görülmesi.
  5. *Satır 5, koşucunun gösterdiği:* 2026-12-06 kararındaki "koşucuda bütünüyle gösterilir" fazlaydı (aşağıda
     düzeltildi). Turun her adımı koşucuda yükseltilmiş bir süreçte koşar; standart hesabın yükseltme istemi olmadan
     kullanıcı kapsamlı güncellemesi gösterilmemiştir ve **K2b'nin listesine girer**. Turun kanıtı kayda bir bölüm ve
     günlükten bir alıntı olarak girer (`m4-audit2-record`); CI günlüğünün süresi dolar.
  6. *Satır 7, "mesajlaşmada":* tanım ikinci kümeden önce paketin görev yazısında verilmişti (2026-12-09) ve depoya bu
     girdiyle giriyor: beş konuşma, her birinde en az 2.000 mesajlık geçmiş, sırayla açılır, her birinde on sayfa geri
     gidilir, yirmi resim çizilir; istemci bir konuşmanın birkaç yüz mesajını yerel deposunda tutar *(2026-12-14, kapanış denetiminin üçüncü
     bölümünden: koşudan önceki görev metni "istemci o konuşmanın birkaç yüz mesajını tutar, tek sayfayı değil" diyordu ve
     nerede tuttuğunu söylemiyordu; bellek okunurken tutulan mesaj sayısını da istiyordu ve o sayı ölçülmedi. "Yerel
     deposunda" okuması koşudan sonra liderin kararıdır: "`m4-desktop-budgets-history` birleşti" girdisi, karar 2)*. İlk küme (boş
     konuşmalar) tanı olarak kalır.
  7. *Satır 2:* düğüm değişimi testi yalnız gösterdiğini iddia eder (düğümler arası sunucu durumu; istemcinin
     "bitmiş parça yeniden gönderilmez"i tek düğümde kesinti koşularıyla gösterilmiştir); önizlemenin masaüstü kanıtı
     kabuğun dosya akışıdır, kayıt onu anar ya da gösterilmediğini söyler; kesinti raporları bundan sonra derleme
     kimliğini kendisi yazar (kayıtlı on iki rapor yeniden koşulmaz; *düzeltme, 2026-12-13:* "on" yazılmıştı).
  8. *Laboratuvar, üçüncü tur* (`m4-lab3`; sahibin 2026-12-09 izniyle iki makinede): hiç yanıt vermeyen dosya sunucusu
     (düğüm makinesinde, dosya sunucusunun adresine ve tek bağlantı noktasına bizim eklediğimiz ve kaldırdığımız bir
     giden engel kuralıyla), o sırada sohbetin süreleri; sağlayıcı çağrısının 1 ve 100 MiB'deki süresi ve tek çağrının
     tavanında sınama metninin bulunması (*düzeltme, 2026-12-13:* bu adım yalnız başarısız olabilirdi; sınama metni tanımı
     gereği kısa bir dosyanın başında tanınır ve kayıt 10.3 (b) bunu göstermişti; `m4-lab3` girdisi, karar 2); geçerli kanıt yokken zararsız dosyanın bugünkü derlemedeki sonu; gerçek payda
     yedek sırası. **Sahnelenmeyen:** gerçek zamanlı koruma kapalı ya da edilgen kipteyken sağlayıcının yanıtı (bir
     Defender anahtarı ister; kimse izin vermedi): adıyla gösterilmeyenler listesine girer, kılavuzun sözü düzeltilir.
  **Bu planda düzeltilen cümleler** (yerlerinde, tarihleriyle): `m4-lab-carryover` girdisindeki "arama tabanının
  dışındaki kullanıcı"; masaüstü CI kararındaki "bütünüyle".
- **Ara (2026-12-10 → 2026-12-13).** Denetimin dört düzeltme paketi 2026-12-10'da başladıktan birkaç dakika sonra haftalık
  kullanım sınırına takılıp durdu (hiçbiri bir şey kaydetmemişti; laboratuvar paketi yalnız durum denetimini koşturmuştu,
  laboratuvara dokunulmadı). Sahibin sözüyle ("başlayın", 2026-12-13) dördü de temiz çalışma ağaçlarında, `238bea2d`
  üzerinde yeniden başlatıldı.
- **K2b yanıtlandı (sahip, 2026-12-13): "sunucu işletim sisteminde deneyin"; ardından laboratuvardaki geliştirme makinesi
  de verildi.** Masaüstünün laboratuvar denetimleri (çıkış kriterinin 6. satırı, 5. satırın laboratuvar ayağı, önceki
  paketlerin "K2b'de elle bakılır" diye bıraktıkları) Windows 10/11 istemcisinde değil, laboratuvarın sunucu
  makinelerinde yapılır. **Liderin kararları:**
  1. *Makineler:* düğüm her zamanki sınama düğümündedir; **istemci, sahibin verdiği geliştirme makinesidir** (Windows
     Server 2025, alan üyesi, WebView2 çalışma zamanı kurulu); SQL makinesine masaüstünden hiçbir şey kurulmaz (başka
     projelerin veritabanlarını taşır; veritabanımız dışında orada işimiz yoktur).
  2. *Adlı sapmalar (kayda en başta yazılır):* sunucu işletim sistemi; üç ağ düzeni ve iki kurulum kapsamı için tek
     istemci makinesi (K2b'nin "tek makinede üç yapılandırma" seçeneği); makinede etkileşimli oturum yok, yani ekrana
     bakan bir kişi isteyen hiçbir şey gösterilmez (tepsi tıklaması ve ön plan, ilk tıklamadaki yeniden çizim, gerçek
     bildirimler, sistem tarayıcısı, kişinin kendi oturumunda Yeniden Başlatma Yöneticisi): bunlar "gösterilmedi" diye
     adlarıyla kalır, kişi taklit edilmez; deneme sertifikası ve tek kullanımlık güncelleme anahtarı.
  3. *Alan üyesi olmayan makine yok:* verilen üç makinenin üçü de alan üyesidir (lider sahibe SQL makinesini "alan dışı"
     diye yazmıştı; yanlıştı, alan dışı olan sanallaştırma sunucusudur). 6. satırın "alan üyesi değilse form" cümlesi için
     makine yoktur: form yolu, ürünün kendi belgelenmiş yoluyla dürüstçe ulaşılabiliyorsa alan üyesi makinede bir kez
     gösterilir ve sapma her durumda adlandırılır.
  4. *İstemci makinesinde, yalnız koşu süresince, bizim ekleyip kaldırdığımız ve doğruladığımız şeyler:* betikle üretilen
     deneme kökünün açık sertifikası makinenin güvenilen köklerinde (6. satırın (a) düzeni tam bunu ister; kökün özel
     anahtarı yaprak sertifikalar çıkınca silinir); ürünün ve WebView2'nin ilke anahtarları; vekil ayarları; internete
     çıkışı kesen tek bir giden güvenlik duvarı kuralı; yönetici olmayan bir sınama kullanıcısı için gerekiyorsa bir
     yerel grup üyeliği. Araçlar kopyalanıp çalıştırılır, kurulmaz; kurulan yalnız ürünün kendisidir.
  5. *İmza:* geliştirme makinesinde hiçbir şey imzalanmaz, sertifika ya da anahtar üretilmez; kimlik laboratuvarda
     üretilir, açık yarıları derleme için buraya gelir, her imza adımı laboratuvarda atılır.
  6. *Standart kullanıcı (denetimin maddesi):* yönetici olmayan sınama kullanıcısıyla, yükseltilmemiş oturumda
     kullanıcı kapsamlı kurulum ve A'dan B'ye güncelleme; "yükseltme istemi çıkmadı" ekransız denetlenebilir kanıtla
     yazılır. Böyle bir oturum etkileşimli giriş olmadan elde edilemezse bu, gösterilmedi diye bildirilir; yükseltilmiş
     gösterilip "standart kullanıcı" diye yazılmaz.
  7. *Sıra:* paket (`m4-lab-desktop`) laboratuvara `m4-lab3` döndükten ve temizliği doğrulandıktan sonra girer
     (laboratuvarda aynı anda tek mühendis).
  Sahip aynı gün Exchange makinesini de, yalnız bir Outlook eklentisi sınanacaksa kullanılmak üzere verdi; M4'te böyle
  bir iş yoktur, izin o iş gelene kadar kullanılmaz.
- **Kapanış denetiminin düzeltmeleri (2026-12-13): `m4-audit2-record` ve `m4-audit2-validity` birleşti** (ikisi de yazıldı,
  bağımsız okundu, düzeltildi; yalnız belge ve veri). *Kayıt:* denetimin kayıtta bulduğu eksikler yazıldı (satır 8'in
  sapmasının ikinci yarısı ve hükmün başlığı "koşu ve küme sınırı"; önce/sonra okumaların sınırları ve `/sync` satırının
  M4'teki gerçek değişikliğinin, `joinedAt`'in, o iki satırda önce ve sonra ölçülmüş olduğu; düğüm değişimi testinin
  gösterdiği; önizlemenin masaüstü kanıtı; sessiz kesintinin taban sayısının koşulları; satır 7'nin tanımı ve ikinci kümenin
  pilot bittikten sonra koştuğu; satır 5 için 7A bölümü ve CI günlüğünden alıntı). Yazan ve okuyan, liderin denetim
  girdisinde üç yanlış buldu; üçü de yerinde ve tarihiyle düzeltildi (üç koşunun sayıları ve üç sınır, on iki kesinti
  raporu, işletim belgesinin bölüm numarası). *Geçerlilik kanıtı:* kaydın saydığı her deneme için işlemci örneklerinin
  pencere özeti (satır 8: on koşu; masaüstü: on beş) ve yargı betikleri depodadır (`docs/m4-runs/**/*-cpu.json`,
  `docs/m4-runs/tools/`). **Yargı ham örneklerden yeniden koşuldu: satır 8'in on sekiz evre hükmü ve masaüstünün on üç
  hükmü kayıtla aynıdır**; en yüksek bellek okuması 220,4 MB'tır (liderin 2026-12-10 cümlesi doğrulandı). Hüküm
  değiştirmeyen farklar betiklerin yanındaki tabloda durur. **Liderin kararları** (kayda `m4-audit2-validity`'nin karar
  turuyla işlenir):
  1. *Motorun trafikten önceki sayısı:* kayıttaki "0,06–0,10" yeniden türetilemedi ve betiği yoktur; yerine özetlerin
     taşıdığı sayı tanımıyla yazılır (trafik başlamadan önceki altmış saniye, listelenmeyen örnekler sıfır: 0,11–0,18).
  2. *Kesinti akışları ve yabancı süreç kuralı:* **kural satır 2'nin kesinti akışlarına uygulanmaz.** Kural, süre
     ölçümlerini başka süreçlerin yükünden korur; kesinti akışı sonuç ister (gönderilen bayt, her parçanın bir kez
     kabulü, eşit SHA-256, tek ve tam mesaj) ve sürelere üst sınır koyar; başka bir sürecin yükü böyle bir akışı ancak
     düşürebilir, geçiremez. Adıyla: karar koşular görüldükten sonra verildi; kural koşunun bütününe uygulansaydı w02, w03
     ve s02 atılırdı (on bir örnek dosyasının üçü; s02'nin masaüstü ve web raporları tek dosyayı paylaşır, rapor sayısıyla on
     ikinin dördü; *düzeltme, 2026-12-13:* "on iki koşunun üçü" yazılmıştı); on iki rapor da geçti.
  3. *Bellek okuması ve kural:* **kural bellek penceresine uygulanmaz.** Kural süreli pencereden çalınan işlemci
     zamanıyla ilgilidir; bellek sayısı kendi süreç ağacımızın özel çalışma kümelerinin toplamıdır. Bellek penceresinde
     eşiği geçen yabancı süreç olan koşular kayıtta adlarıyla yazılır; raporlar boş belleği okuma anında değil, bellek
     penceresinin iki ucunda kaydeder (adlı eksik; *düzeltme, 2026-12-13:* ilk yazım raporların boş belleği hiç
     kaydetmediğini söylüyordu).
  4. *M4'ün atılması neye dayanıyordu:* çalışma zamanının arka plan derleyicisinin tam 1,00 mantıksal işlemcilik
     örneklerine (örnekleyici iki haneye yuvarlar; süreç o pencerelerde 1,00'ı hiç aşmadı; *düzeltme, 2026-12-13:* "tek iş
     parçacıklı" yazılmıştı, örnekler iş parçacığı sayısını kaydetmez). Kural "bir ve üstü" der ve harfiyle
     uygulandı; **M4 atılmış kalır, hiçbir şey yeniden yargılanmaz.** Ama kayıt şunu da yazar: M4'ün kalan-penceresi
     sayılsaydı sekiz koşunun içindeki üçüncü geçerli örnek olurdu ve N1'e, yani adlı sapmaya gerek kalmazdı. Sapmanın
     nedeni bu kadar dardır.
  5. *Okumaya göre değişen sayılar (bölüm 7):* h03'ün örnek sayısı ve m02 ile m03'ün yük aralıkları örneklerin
     gösterdiğiyle, tarihiyle düzeltilir; yabancı yük tepeleri hangi okumayla yazıldıklarını söyler. Hüküm değişmez.
  6. *Sistem diskinde boşalan ~21 GB:* örnekler Windows'un kendi disk temizliğinin M3'ün sonunda ve M4'ün sakin
     dakikasında çalıştığını gösterir; kayda gözlem olarak girer (neden olarak kanıtlanmış değildir).
  *Ders (liderin):* denetim girdisindeki üç yanlışın üçü de özetten yazılmış sayıydı; plana giren sayı kayıttan okunur.
- **CI 2026-12-13'te kırmızıydı: bir .NET güvenlik duyurusu; `m4-deps-advisory` birleşti** (yazıldı, bağımsız okundu,
  düzeltildi). *Olan:* 2026-12-13'teki beş gönderimin (hepsi yalnız belge) CI'ı derlemeye başlamadan düştü: sunucu işi
  "Restore"da, duman işi "Build the server"da, `NU1903` ile. Neden depoda değildi: Microsoft 2026-12-10'da yüksek önemde bir
  duyuru yayınladı (GHSA-jhxf-6qff-p2jg: JSON ve CBOR doğrulamasında hizmet engelleme; 10.0.16'da düzeltildi). Duyuru
  çalışma zamanını (10.0.0–10.0.15) ve ayrıca dağıtılan üç paketi adlandırır; bizde `Microsoft.Bcl.Cryptography` 10.0.2,
  belirteç kitaplığı üzerinden dolaylı olarak yedi projenin grafiğindeydi. Derleme, bilinen açığı olan paketi bilerek hata
  sayar; kırmızı, derlemenin işini yapmasıydı. *Liderin hatası:* o beş gönderimin CI sonucu okunmadan bir sonraki gönderim
  yapıldı ("yalnız belge"); sahip durumu GitHub'ın başarısızlık postalarından öğrendi. **Kural (2026-12-13):** `main`'e
  her gönderimin CI sonucu, yalnız belge de olsa, bir sonraki gönderimden önce okunur; CI depo dışı bir nedenle
  kırmızıysa düzeltme birleşene kadar gönderim yapılmaz.
  *Düzeltme:* `Microsoft.Bcl.Cryptography` 10.0.16'ya, kimlik projesindeki doğrudan başvuruyla çekildi (geçişli sabitleme
  kapalıdır; açmak sekiz grafikte başka kitaplıkları ana sürüm yukarı taşıyacaktı, o yüzden açılmadı); çözülen sürüm yedi
  grafiğin varlık dosyalarından okundu. 10.0 hattındaki on yedi Microsoft paketi aynı bakım sürümüne (10.0.16), SQL
  istemcisi EF sağlayıcısının çözdüğü sürüme (6.1.8) çıktı. Bildirimler yeniden üretildi. İşletim belgesi (1. bölüm) bir
  .NET duyurusu çıktığında yöneticinin ne yapacağını söyler: `yanki.exe` çalışma zamanını kendi taşır, Windows Update onu
  yamamaz; düzeltme yeni bir Yankı sürümüdür ve `yanki version`'ın `runtime` satırı kurulu olanı gösterir. Denetimi
  susturan hiçbir şey yoktur (`NoWarn`, `NuGetAudit`: dokunulmadı). Bu makinede ve CI'da bugün yapılan yayın 10.0.16
  taşır. **Liderin kararları:** (1) *Çalışma zamanı için koruma:* bugün derleme, eski bir SDK ile ya da bir sürüm
  geçersiz kılmasıyla 10.0.15 ve altını taşıyan bir sunucu yayınlayabilir ve bunu hiçbir şey durdurmaz; paket denetimi
  yalnız paket düzeyine bakar. Kendi çalışma zamanını taşıyan yayın, deponun tek bir yerde adlandırdığı en düşük bakım
  sürümünün altındaysa derleme durur (`m4-runtime-guard`, küçük ayrı paket). (2) *Rust paketleri:* GitHub'ın bağımlılık
  grafiği masaüstü kabuğunun 459 Rust paketini zaten görüyor (uyarılar oradan gelir; `dependabot.yml` yalnız güncelleme
  isteklerini yönetir ve sınırı sıfırdır): yapılandırma değişmez. NuGet grafiği yalnız doğrudan başvuruları görür (37
  paket); bu duyuruyu GitHub'ın uyarıları değil derlemenin kendi denetimi yakaladı.
- **`m4-audit2-code` birleşti** (yazıldı, bağımsız okundu, düzeltildi; denetimin üç kod maddesi). *Güncelleme reddi:*
  geçerli imzalı, sırası kabul edilen ve **çalışandan eski** sürüm sunan bildirim kabuğun günlüğüne artık
  `update.refused` (adım `manifest`, neden "older than the running version", sunulan ve çalışan sürüm) olarak düşer;
  hiçbir şey indirilmez, durum boşa döner. Çalışan sürümün yeniden sunulması ve geri çekme `update.current` kalır.
  Karşılaştırma güncelleyicinin kendi sürüm sırasıdır. İşletim belgesi 15.7 reddedilen paketin günlükte nasıl
  göründüğünü ve BT bir sürümü eskisini yeniden yayınlayarak geri alırsa masaüstlerinin geri gitmediğini, bunu her
  bakışta söylediğini yazar. Yerel turda yeni bir durum, CI turunun onuncu durumunda yeni satırın şartı vardır; **gerçek
  kurulu yapıda yalnız CI koşucusu sınar.** *Düğüm değişimi testi:* hiçbir zaman düşemeyen bayt sınırı kaldırıldı;
  yerine düğümlerin kendi yazmalarından okunan bir denetim: bir düğümün kaydettiği parça öbür düğüme yeniden
  gönderilince 204 döner ve o parçanın aralığına hiçbir düğüm yeniden yazmaz. *Kesinti raporları:* koşulduğu commit'i,
  derlemenin özetini ve sürümünü, tarayıcıyı, WebView2'yi, kesinti kipini ve düğümü kendileri yazar; başka bir derleme
  gösterildiyse bunu söyler. Küçük borç: bütçe raporları (`measure.ts`) aynı işareti taşımaz.
- **`main` doğrulandı** (2026-12-13 11:26Z, `198fc186`: .NET 1.997 test ve 20 atlanan (sözleşme 150, bütünleştirme 853, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 69 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok). İlk deneme istemci zincirinde durmuştu: üretilen bir dosya yazılamadı (o an başka bir süreçte açıktı); dosya geri alındı ve doğrulama baştan koşuldu.
- **`m4-runtime-guard` birleşti: yayın, taşıyacağı çalışma zamanı tabanın altındaysa durur** (yazıldı, bağımsız okundu,
  düzeltildi; yukarıdaki 1. kararın paketi). Taban tek yerdedir (`server/Directory.Build.props`,
  `YankiMinimumRuntimeVersion`, bugün 10.0.16; onu koyan duyuru ve ne zaman yükseltileceği yanında yazılıdır). Hedef
  (`server/Directory.Build.targets`) kendi çalışma zamanını taşıyan her çalıştırılabilir yayında, SDK çalışma zamanı
  paketlerini çözer çözmez, derlemeden önce çalışır: tabanın altındaki ya da tabandan başka bir sürüm hattındaki paket
  tek bir iletiyle hata verir (bulunan sürüm, taban, ne yapılacağı); hiç çalışma zamanı paketi çözülmemişse de durur
  (denetim bakmadan geçmesin). Sürümler sürüm olarak karşılaştırılır (10.0.9 < 10.0.16). Kendi çalışma zamanını
  taşımayan derleme ve testler denetlenmez ve yavaşlamaz (ikili günlükte hedef sıfır kez başlar); çerçeveye bağlı araçlar
  makinenin çalışma zamanıyla koşar ve denetlenmez. Gösterilenler: iki kurulum yolunun yayın komutu bu makinede geçer ve
  yayınlanan `yanki.exe`'nin `runtime` satırı 10.0.16 der; taban komut satırından 10.0.99 yapılınca ikisi de iletiyle
  durur; 10.0.9 ile geçer. **Liderin kararları:** (a) okuyucunun bulduğu sınır: hiçbir gönderim işi bu hedeften
  geçmiyordu (yayın yalnız etiketlerde ve elle koşan MSI işindedir). CI'ın sunucu işine son adım olarak, derlemeden
  yalnız paketleri çözüp denetimi koşturan bir adım eklendi; SDK'nın karşılayamadığı bir taban ya da bir SDK
  güncellemesinin bozduğu denetim artık her gönderimde görünür. (b) Başka sürüm hattındaki çalışma zamanının da hata
  vermesi onaylandı: hedef çerçeveyi taşıyan, tabanı yeni hat için koyar. (c) Tabanın komut satırından geçersiz
  kılınabilmesi bilerek bırakıldı (görünür bir eylemdir). **İzleme listesi (M7, sürüm süreci):** tabanı yükseltmek elle
  yapılır; paket denetimi çalışma zamanı duyurularını kendiliğinden yakalamaz, sürüm adayından önce .NET'in bakım
  sürümüne bakmak sürüm listesine girer.
- **CI ve masaüstü iş akışı, `9869590c`: baştan sona yeşil** (duyurudan sonraki ilk yeşil; güncelleme turu koşucuda eski sürümü kendi ret satırıyla gösterdi: "update.refused at manifest: older than the running version", paket isteği 0; alıntısı `docs/m4-runs/desktop/update-round-ci-9869590c.txt`, kayıt 7A). **`main` doğrulandı** (2026-12-13 11:54Z, `c9625d52`: .NET 1.997 test ve 20 atlanan (sözleşme 150, bütünleştirme 853, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 69 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **`m4-lab3` birleşti: üçüncü laboratuvar turu** (2026-12-13; kayıt `docs/m4-measurements.md` 12. bölüm; yazıldı, bağımsız
  okundu, düzeltildi; okuyucu laboratuvara yalnız durum denetimi için girdi). Laboratuvar temiz bırakıldı; kalanlar
  aşağıda. *Görülenler:* **(a) Susan dosya sunucusu** (düğüm makinesinde dosya sunucusuna giden tek bağlantı noktasını
  kesen, bizim ekleyip kaldırdığımız kuralla): düğüm kesintiyi 11,9 ve 18,6 sn'de fark etti; o ana kadar paya dokunan
  dosya çağrıları SMB'yi bekledi (indirme açılışı 30–33 sn, yükleme açılışı 18,6 sn, uçuştaki parça 37 sn) ve sonra 503
  aldı; fark edildikten sonra 503 hemen geldi; tarayıcı uçuştaki parçadan sonra bayt göndermedi. Sessizlik boyunca sohbet
  çalıştı (28 mesaj, gönderim onayı ortancası 3 ms), hazır olma uçları 200 verdi; düğüm yeniden başlatılmadan 5,0 ve 26,5
  sn'de toparlandı, yükleme kendiliğinden sürdü. **Bu, en çok iki bekleyen dosya isteğiyle görüldü.** (b) **Sağlayıcı
  çağrısının süresi** boyutla doğrusal büyür (1 MiB ~6 ms, 100 MiB ~145 ms, 128 MiB 176 ms; çağrı başına ~4 ms sabit):
  sağlayıcı arabelleği okuyor; bu bir zamanlama çıkarımıdır, bir algılama değil. (c) **Geçerli kanıt yokken** zararsız
  dosya bugünkü derlemede "taranmadı" olur (gönderen ve üye indiremez, üye olmayan hiçbir şey görmez, yönetici listede
  görür). (d) **Gerçek payda yedek sırası** belgenin söylediği gibi çalıştı. İşletim belgesinin iki yanlış cümlesi
  düzeltildi (pay denetiminin beklemeyi isteklerden aldığı; dönüşün tek denetim aralığında fark edildiği).
  **Liderin kararları:**
  1. *Susan pay ve iş parçacıkları (okuyucunun yüksek önemli bulgusu): ürün düzeltilir* (`m4-share-silence`). Pay deposu
     dosyaları eşzamanlı açar; susan bir sunucuda, düğüm kesintiyi fark edene kadar (12–19 sn) paya dokunan her istek bir
     iş parçacığı havuzu iş parçacığını SMB'nin bekleme süresince tutar. İki bekleyen istekle bile hazır olma uçları iki
     kez yarım saniye gecikti ve havuz kuyruğu dokuza çıktı; yüzlerce eşzamanlı dosya isteğinde bunun sohbeti durdurması
     beklenir, yani 10. satırın sözü ("dosya payının kesintisi sohbetin kesintisi olmaz") en olası üretim kesintisinde
     tutmayabilir. Paket önce bunu yerelde, SMB gibi bekleten bir depoyla gösterir; sonra düzeltir: paya giden çağrılar
     sınırlı sayıda ayrı işçide koşar, süresini aşan ilk çağrı isteğe hemen 503 verdirir ve payı o an "kullanılamaz"
     yapar, bilinen kesintide kapanış da beklenmez (uçuştaki parçanın ikinci bekleyişi). Olağan yolun maliyeti ölçülür.
     Laboratuvarda çok istekli tekrar, düzeltmeden sonra kararlaştırılır.
  2. *Sınama metni ve tavan (liderin tasarım hatası):* denetim girdisindeki "tek çağrının tavanında sınama metninin
     bulunması" adımı yalnız başarısız olabilirdi: standart sınama metni tanımı gereği kısa bir dosyanın başında tanınır
     ve kayıt 10.3 (b) bunu zaten göstermişti; 128 MiB'lik dosyanın sonundaki metin iki kez "temiz" çıktı, beklendiği
     gibi. Kriter 3 yazıldığı haliyle karşılanır (gerçek sağlayıcı, bellekte sınama metni, K5, bitmeyen tarama); **risk
     6'nın "ikili veriyi taramıyor" yarısı zararsız bir metinle gösterilemez**: elde olan zamanlama çıkarımıdır ve kayıt
     öyle yazar. Tavanın dayanağı (128 MiB'in üstündeki arabelleğin okunmadan geçtiği) eski bir motorla ölçülmüştü;
     bugünkü motorda zararsız bir arabellekle yeniden ölçülmesi bir sonraki laboratuvar girişine eklendi.
  3. *SQL makinesinde kalan güvenlik duvarı kuralları:* pay oluşturulunca Windows dosya paylaşımı kurallarını yine
     ekledi (SQL makinesinde 44 → 55 kural: etki alanı profilinde etkin 11 yeni gelen kuralı ve 11 kuralda profil
     değişikliği; düğüm makinesinde bir yeni kural, bir değişiklik). Görev buna izin vermiyordu; kayıt bunu olduğu gibi
     yazar. Kaldırmak da bir güvenlik duvarı değişikliğidir: **sahibe soruldu**; yanıta kadar durur. Bundan sonraki
     laboratuvar girişleri pay oluşturmaz (masaüstü turu düğümün dosyalarını yerel klasörde tutar); pay gereken bir
     giriş kuralları önce kaydeder, sonunda eski haline getirir.
  4. *Adlı kalanlar (kayıt 12.6, 11.5):* açık bir oturumda yanıt vermeyi kesen sunucu (kuralımız bağlantıları 1–4 sn'de
     kopardı; görülen "bağlantı koptu, sonra sessizlik"tir); tavanın üstündeki dosyanın reddi; gerçek zamanlı koruma
     kapalıyken sağlayıcının yanıtı.
- **`m4-lab-desktop` birleşti: masaüstünün laboratuvar turu, istemci olarak bir sunucu makinesinde** (2026-12-13; kayıt
  `docs/m4-measurements.md` 13. bölüm; yazıldı, bağımsız okundu, düzeltildi). Laboratuvar temiz bırakıldı: üç makinenin
  güvenlik duvarı listeleri öncesiyle aynı, istemcinin güvenilen kökleri, ilkeleri ve vekil ayarları eski halinde; pay
  oluşturulmadı. Yazan sonucu "kısmi" diye bildirdi; doğrusu da budur.
  *Gösterilenler (makine kapsamında kurulum, internet kesikken, üç ağ düzeninde: doğrudan ve özel kökle, açık vekil, PAC):*
  sessiz Windows oturumu (`kerberos`, üç düzende de), mesaj, iki yönde dosya (SHA-256 eşit), vekil ve PAC düzenlerinde
  trafiğin vekilden geçtiği, güncelleme bildiriminin aynı yoldan alındığı, BT'nin makine güncellemesinden sonra oturumun ve
  yerel verinin durduğu; sunucu adresinin ilke anahtarından okunması; form yolu (belgeli çıkış yoluyla); eski sürüm reddi
  gerçek düğümle. *12. bölümden kalan ölçüm:* sağlayıcı bugünkü motorda da 128 MiB'a kadar okur (176–181 ms), 129 ve 192
  MiB'lık zararsız arabellekleri 3–5 ms'de geçirir; ürün tavanın üstündeki dosyayı hiç içeri almaz (400 ve 422). Tavanın
  dayanağı böylece bugünkü motorda yinelendi (`m4-lab3` girdisinin 2. kararındaki açık madde kapandı).
  *Gösterilmeyenler ve bulgular; **liderin kararları:***
  1. *Varsayılan vekil çözümleyicisiyle sayfa hiç yüklenmedi (ürün bulgusu).* Kabuğun varsayılanı
     (`--use-system-proxy-resolver`) açıkken istemcide sayfa hiçbir düzende, vekilsiz doğrudan durumda da, yüklenmedi;
     ürünün kendi ilkesiyle (`UseSystemProxyResolver = 0`) hemen yüklendi ve yukarıdaki her şey o ilkeyle gösterildi.
     Nedeni bilinmiyor: görülen makinede etkileşimli oturum yoktu (oturum 0), işletim sistemi sunucuydu; CI koşucusunda
     aynı varsayılanla akışlar geçer. **Bir kurumda böyle olursa uygulama açılmaz; neden bilinmeden masaüstü dağıtılmaz.**
     İkinci bir laboratuvar girişi nedeni arar (`m4-lab-desktop2`); varsayılanın ne olacağı ondan sonra kararlaştırılır.
  2. *6. satırın kullanıcı kapsamı ve kabuğun kendi güncelleme turu gösterilmedi; gösterilebilirdi.* Yazan bunu "sunucuda
     olanaksız" diye yazmıştı; okuyucu düzeltti: sunucu Windows'unun varsayılanı yalnız **yükseltilmemiş** kullanıcı
     kapsamlı kurulumu engeller. Yükseltilmiş kullanıcı kapsamlı kurulumla üç düzende kabuğun kendi güncellemesi (iki indirme
     yolu, iki imza denetimi, devir, B olarak açılış) ve başka imzalayanın reddi aynı ikinci girişte gösterilir; öyle
     yazılır ve yalnız 6. satır için sayılır.
  3. *5. satırın laboratuvar ayağı (standart kullanıcının yükseltme istemeden kurulumu ve güncellemesi) sunucu Windows'unda
     gösterilemez:* Windows Installer'ın `DisableMSI` ilkesi sunucuda anahtar yokken de 1 sayılır ve kurulum 1625 ile
     biter. İstemci makinede ilkeyi koşu süresince 0 yapmak bir güvenlik varsayılanını gevşetmektir: **sahibe soruldu**;
     yanıt yoksa ya da hayırsa bu ayak, kriterin kendi cümlesiyle, adlı sapmadır. İşletim belgesi 17.1 artık sunucu
     Windows'unda kullanıcı kapsamının standart kullanıcıya kapalı olduğunu ve o kurumların makine kapsamını kuracağını
     söyler.
  4. *BT'nin makine güncellemesi, uygulama aynı etkileşimsiz oturumda çalışırken:* Yeniden Başlatma Yöneticisi uygulamayı
     kapatamadı (351), kurulum 0 ile bitti ve dosyayı değiştirdi, eski süreç çalışmayı sürdürdü; kişi uygulamayı kapatıp
     açınca yeni sürüm çalıştı. Kişili bir oturumda bakılmadı; kayıtta gözlem olarak durur, işletim belgesine kişili
     bir oturumda görülmeden cümle yazılmaz.
  5. *Kişi gerektiren her şey* (tepsi tıklaması ve ön plan, ilk tıklamadaki yeniden çizim, gerçek bildirimler, sistem
     tarayıcısı, kişinin kendi oturumunda yeniden başlatma) ve Windows 10/11, alan üyesi olmayan makine, WPAD, kimlik
     soran vekil: gösterilmedi, adlarıyla durur (13.6).
- **`m4-share-silence` döndü** (yazıldı, bağımsız okundu, düzeltildi; karar turunda, henüz birleşmedi): açık yerelde
  gösterildi ve düzeltildi; okuyucunun bulduğu yan risk (sınırlı işçi sayısının yoğun ama sağlıklı bir payda denetimi
  düşürebilmesi) için liderin kararları tura verildi: pay denetimi kendi ayrı işçisinde koşar, sınırın varsayılanı 64
  olur, "boş işçi yok" hiçbir yerde pay hakkında kanıt sayılmaz. Sayılar birleşince bu plana işlenir.
- **`m4-share-silence` birleşti: susan dosya sunucusu artık düğümün iş parçacıklarını tutmaz** (yazıldı, bağımsız
  okundu, düzeltildi; liderin karar turu da bağımsız okundu ve düzeltildi; `m4-lab3` girdisinin 1. kararının paketi).
  *Açık, yerelde gösterildi* (SMB gibi bekleten bir depoyla, 20 sn'lik sessizlik, gerçek SQL'li düğüm; aynı makine,
  sayılar tanı amaçlıdır): sessizliğe 2 dosya isteği girince sohbet etkilenmedi (onay en çok 1,9 ms); **50 istekle
  sohbetin onayı 10,5 sn'ye, hazır olma ucu 8,0 sn'ye çıktı, havuz kuyruğu 50 oldu; 200 istekle 16,4 sn, 13,3 sn ve 157.**
  Dosya istekleri yanıtlarını 18–20 sn sonra aldı. Laboratuvarın iki istekle gördüğü "sohbet etkilenmedi" doğruydu
  ve yanıltıcıydı.
  *Düzeltme:* pay deposunun dosya sistemine giden her çağrısı (oluşturma, yazmaya ve okumaya açma, bilgi, taşıma, silme,
  listeleme, boşaltma, kapatma) çağıranın iş parçacığında değil, deponun kendi sınırlı işçilerinde koşar
  (`Yanki:Files:ShareCallWorkers`, varsayılan 64); açık tutamaktaki okuma ve yazma iş parçacığı tutmayan örtüşmeli G/Ç'dir.
  Her çağrının sınırı pay denetiminin sınırıdır (`ShareProbeTimeoutSeconds`, 5 sn): sınırı aşan ilk çağrı isteğe o an 503
  verdirir ve payı o an "kullanılamaz" yapar (yeni olay 4003; bir sonraki geçen denetimin 4001'i kapatır), sonraki istekler
  paya dokunmadan reddedilir. Çağıranı gittikten sonra dönen sonuç temizlenir (geç açılan tutamak kapanır). Pay yine yalnız
  geçen bir denetimle "kullanılabilir" olur.
  *Liderin kararları (okuyucunun bulduğu yan risk üzerine):* sınırlı işçi sayısı, yoğun ama sağlıklı bir payda denetimi
  kuyruğun arkasında bırakıp düşürebiliyordu (16 işçi, 200 istemci, 500 ms'lik boşaltma: her denetim düştü, 38 istek 503
  aldı). (1) **Pay denetimi kendi ayrı işçisinde koşar**; istek kuyruğu onu ne geciktirir ne düşürür. (2) **"Boş işçi
  yok" hiçbir yerde pay hakkında kanıt değildir**: istek 503 alır, pay işaretlenmez; denetimin kendi işçisi önceki
  denetimin takılı çağrısıyla doluysa denetim "koşmadı" der ve durum olduğu gibi kalır. (3) **Varsayılan 64**: sınır,
  fırtınada iş parçacığı sayısını tutmak içindir, sağlıklı payı kısmak için değil. Ölçüm (depoda, boşaltmaya gecikme
  eklenerek, 15 sn, saniyede bir denetim): 200 istemci ve 500 ms'lik boşaltmada 15 denetimin 15'i geçti (en çok 521 ms),
  hiçbir istek "işçi yok" yüzünden 503 almadı, parçaların p99'u 2,2 sn; öbür üç koşu daha rahat.
  *Düzeltmeyle aynı sınama* (200 istek, 20 sn sessizlik, 64 işçi): sohbetin onayı en çok 2,3 ms, hazır olma ucu en çok
  3,1 ms, her dosya isteği 503'ünü en geç 5,05 sn'de aldı, pay tarafından tutulan iş parçacığı en çok 65 (64 işçi ve
  denetiminki), hiçbiri havuzdan değil; düğüm kendiliğinden toparlandı. Sınama düzeltmesiz yapıda düşer.
  *Sağlıklı yolun maliyeti* (yazanın ölçümü, üçer koşu, yerel klasör): çağrı başına ~20 µs'lik bir işçi geçişi (açma ve
  kapama 21–32 µs → 60–62 µs); 100 MiB'lık yükleme ve indirmenin uçtan uca süresinde görünür fark yok. 8. satırın
  ölçümü işçiler yokken yapıldı ve yinelenmedi: sohbetin sıcak yolu depoyu hiç çağırmaz ve işçiler havuzdan iş parçacığı
  almaz.
  *Adlı kalanlar:* (a) **dosyayı uzatan bir yazmanın susan bir SMB sunucusunda isteğin iş parçacığını tutup tutmadığı
  ölçülmedi** (yerel klasörle gösterilemez); laboratuvarda çok parça uçuştayken bakılacak, bunun için düğüm havuzun iş
  parçacığı sayısını, kuyruğunu ve deponun kullanılan işçilerini (yeni ölçü `yanki.files.share.workers_in_use`) dışarıdan
  okutur. (b) Yavaş ama yaşayan bir bağlantı (1 MiB'lık yazma ya da 8 MiB'lık boşaltma 5 sn'yi aşarsa) susmuş sayılır;
  belgede yazılıdır, çaresi sınırı yükseltmektir. (c) Denetimin işçisi beş dakikadan uzun takılı kalırsa `yanki doctor`
  hizmetin kaydını "eski" gösterir (ölçülmedi). (d) Laboratuvarda çok istekli doğrulama, pay oluşturmayı ve Windows'un
  eklediği kuralları geri almayı gerektirir: sahibin yanıtını bekler.
- **`main` doğrulandı** (2026-12-13 15:11Z, `c3622015`: .NET 2.009 test ve 20 atlanan (sözleşme 150, bütünleştirme 865, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 69 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **`m4-lab-desktop2` birleşti: boş sayfanın nedeni daraltıldı; 6. satırın kullanıcı kapsamı devire kadar gösterildi**
  (2026-12-13; kayıt `docs/m4-measurements.md` 14. bölüm; yazıldı, bağımsız okundu, düzeltildi; yazan sonucu yine "kısmi"
  bildirdi). Laboratuvar temiz: üç makinenin güvenlik duvarı kuralları, istemcinin kökleri, grupları, ilkeleri öncesiyle
  aynı. **Kalan tek şey** istemcide Windows Güvenlik Duvarı'nın engellenenler günlüğüdür (`pfirewall.log`, 12 570 bayt, ve
  klasörü): günlük ayarı eski değerine döndü ama hizmet dosyayı açık tutuyor; istemcinin bir sonraki yeniden başlatmasından
  sonra silinir (bunun için makineyi biz yeniden başlatmayız; sahibe söylendi).
  *Bulgu (14.2):* kabuğun varsayılan anahtarı (`--use-system-proxy-resolver`) açıkken motor, Windows'a soran ayrı ve kum
  havuzlu bir yardımcı süreç başlatır; **bu süreç istemcide her açılışta başlarken öldü** (Windows'u hiç çağırmadan), motor
  onu ne yeniden başlattı ne de kendi çözümleyicisine döndü: ilk istek vekil çözümlemesinde sonsuza dek bekledi (606 sn
  görüldü, uygulamadan çıkılınca bitti). Aynı oturumda Windows'un kendi çözümlemesi 2 ms'de yanıt verdi; kurulu Edge aynı
  anahtarla aynı biçimde takıldı (kabuk değil, motor); teşhis için kum havuzu kapatılınca sayfa yüklendi. **Gösterilmeyen:**
  etkenin kişisiz oturum (oturum 0) olup olmadığı; CI koşucusunda (aynı işletim sistemi, kişili oturum) aynı varsayılan
  çalışır; laboratuvarda kişili oturum açılamaz. Yani bir kişinin oturumunda olup olmayacağını kimse bilmiyor.
  *6. satır, kullanıcı kapsamı (14.3; her şey yükseltilmiş kurulumla ve ilke 0'la):* üç ağ düzeninde sessiz kurulum, sessiz
  oturum, kabuğun kendi güncelleme turu **devire kadar** (bildirim ve 4 112 384 baytlık paket motorun yolundan, vekil ve
  PAC'ta vekilden; iki imza denetimi geçti; başka imzalayanın paketi üçünde de reddedildi); devri Windows 1625 ile reddetti
  (100 ms'de), uygulama açık kaldı, oturum ve yerel veri durdu. Kurulumun kendisi ve yeni sürümün açılışı kullanıcı
  kapsamında gösterilmedi. İnternetsizliğin kanıtı artık güvenlik duvarının kendi günlüğüdür de (136 düşürme, hepsi internet
  adreslerine).
  **Liderin kararları:**
  1. *Anahtar varsayılan olarak açık kalır ve kabuk ona artık güvenmez.* Anahtarın nedeni duruyor: otomatik vekil
     algılaması açık makinelerde (Windows'un varsayılanı) açılışta yaklaşık bir saniyelik beklemeyi kaldırır ve masaüstünün
     açılış hedefi 1,0 sn'dir (`docs/plan-v1.md` §6); varsayılanı kapatmak o makinelerin hepsinde hedefi bırakmaktır.
     Ama T1'in "anahtar kalkarsa sonuç beklemenin dönmesidir, bozulma değil" cümlesi yalnız anahtarın kalkmasını tartmıştı;
     çalışmaması tam bozulmadır. Karar: **kabuk boş pencerede kalamaz.** Motor çözümleyici sürecinin öldüğünü bildirirse ya
     da ilk gezinme belirli bir sürede hiçbir yanıt almazsa kabuk web görünümünü anahtarsız yeniden kurar, bunu o makine ve
     o çalışma zamanı sürümü için hatırlar (sonraki açılışlar beklemez) ve günlüğüne yazar; ilke 0 eskisi gibi anahtarı
     kapatır. Paket: `m4-resolver-fallback`. Önceki girdinin "neden bilinmeden masaüstü dağıtılmaz" kararı şuna döner:
     **geri çekilme birleşmeden ve arızanın yeniden üretildiği laboratuvar istemcisinde görülmeden masaüstü dağıtılmaz.**
  2. *WebView2 kurulamayınca kabuk iz bırakmadan bitiyordu* (yükseltilmiş kişisiz oturumda görüldü; hata yalnız standart
     hata akışında, o sırada başlatılan `--quit` dönmedi): aynı pakette düzeltilir (günlükte nedeniyle bir satır, sıfırdan
     farklı çıkış kodu, `--quit` her durumda döner).
  3. *Motorun satıcısına giden bağlantı:* internet açıkken yapılan ilk açılışta WebView2'nin bir süreci bir internet adresine
     bağlıydı (büyük olasılıkla çökme raporu; doğrulanmadı). Kurum içinde çalışan bir ürünün motoru dışarıya döküm
     göndermemelidir: aynı paket satıcının belgesinden varsayılanı okur ve desteklenen tek bir ayarla kapatılabiliyorsa
     kapatır; değilse işletim belgesine yazar.
  4. *Yedek ayak ayrı bir giriş olmaz.* Son masaüstü laboratuvar girişi (`m4-lab-desktop3`) geri çekilme birleşince koşar:
     (a) ürünün varsayılanıyla laboratuvar istemcisinde sayfanın yüklendiği (hangi tetikle, kaç saniyede, ikinci açılışta
     beklemeden); (b) sahip istemcide `DisableMSI` = 0'a bir koşu süresince izin verirse standart kullanıcının kurulumu ve
     kabuğun bütün güncelleme turu (5. satırın laboratuvar ayağı ve 6. satırın kalanı); izin yoksa okuyucunun adını verdiği
     yedek ayak (kabuğun doğrulayıp tuttuğu paket yükseltilmiş oturumdan kurulur, yeni sürüm yükseltilmemiş açılır, oturum
     ve yerel veri denetlenir) ve 5. satırın o ayağı adlı sapma olur.
  5. *Bir sürüm bir kez yayımlanır* (laboratuvarda olumsuz ve olumlu tur iki sürüm ister): tasarımdır, yalnız bir sonraki
     tur için nottur.
- **Karar (2026-12-13, lider): `m4-share-silence`'ın (a) açık noktası laboratuvarı beklemez, tasarımla kapatılır**
  (paket `m4-share-writes`). Açık tutamaktaki okuma ve yazmayı başlatan çağrı da deponun işçisinden yapılır; Windows çağrıyı
  bekletmeden döndürürse işçi hemen boşalır, bekletirse bekleyen deponun işçisidir, sınırı vardır ve isteğin iş parçacığı
  tutulmaz. Gerekçe: dosyayı uzatan yazmanın susan bir SMB sunucusunda nasıl davrandığını bir laboratuvar turuyla öğrenmek,
  "bekletiyor" çıkarsa aynı değişikliği ve ikinci bir turu gerektirir; değişikliğin bilinen bedeli çağrı başına yaklaşık
  20 µs'dir (1 MiB'lık okuma ya da yazma başına bir işçi geçişi) *(2026-12-13, lider: bu sayı boş depoda ölçülmüştü ve
  asıl bedeli göstermiyordu; yoğun bir payda başlatma boşaltmaların arkasında kuyrukta bekledi ve indirmeler çöktü;
  okuyucu buldu, düzeltmesi "`m4-share-writes` birleşti" girdisindedir)*. Paket bedeli ölçer (100 MiB'lık yükleme ve indirme, yazmaya
  da gecikme eklenmiş yoğun yük) ve kapıyı zorla açan bir sınamayla (başlatan çağrının kendisi bekler) hiçbir havuz iş
  parçacığının tutulmadığını gösterir. Gerçek bir susan SMB sunucusunun çok istekle görülmesi yine laboratuvarın işidir ve
  M4'ün kapanışından önceki son laboratuvar girişlerine kalır; pay oluşturmak gerektirir (SQL makinesinde Windows'un eklediği
  paylaşım kuralları duruyor: yeni bir pay kural eklemez, öncesi ve sonrası listeyle doğrulanır; sahibin "kaldırın" yanıtı
  gelirse tur bittikten sonra hepsi birlikte kaldırılır).
- **CI `542ebbb4`'te kırmızıydı: bir sınamanın zamanlama alt sınırı** (2026-12-13; masaüstü iş akışı yeşildi). Düşen tek
  sınama yeni depo sınamalarından biriydi (`ShareBlobStoreSilenceTests`, "boş işçi bulamayan çağrı"): çağrının 300 ms'lik
  sınırdan **önce** yanıtlanmadığını tam 300 ms'ye göre denetliyordu ve koşucuda 298,99 ms ölçtü. Çalışma zamanının
  zamanlayıcıları sistemin tik'leriyle, sınama yüksek çözünürlüklü saatle sayar; ürün davranışı değişmedi. Aynı alt sınır dört
  yerdeydi; dördü de 50 ms'lik payla denetler (sınırı hiç beklemeyen bir yanıt yine düşer). Lider düzeltti (yalnız sınama
  dosyası), sınıf yerelde üç kez geçti. Yerel doğrulama bunu yakalamadı: aynı sınama bu makinede hep geçmişti.
- **`m4-resolver-fallback` birleşti: masaüstü kabuğu vekil çözümleyici anahtarı yüzünden boş sayfada kalmaz** (yazıldı,
  bağımsız okundu, düzeltildi; "`m4-lab-desktop2` birleşti" girdisinin 1.–3. kararlarının paketi).
  *Ne yapar:* anahtar varsayılan olarak açık kalır. Kabuk düğüme ilk gezinmeyi izler ve iki durumda web görünümünü aynı
  profille, anahtarsız yeniden kurar (aynı süreçte; tepsi, tek örnek kilidi ve güncelleyici yerinde kalır; koşuda en çok bir
  kez): (1) motor çözümleyici sürecinin bittiğini bildirirse hemen; (2) gezinmeden 3 sn sonra motor hiçbir isteği ağa
  koymamışken Windows'un kendisi düğümden 2xx alıyorsa ve 1 sn sonraki ikinci okumada durum aynıysa. Windows da düğüme
  ulaşamıyorsa bu bir ağ meselesidir: geri çekilme yok, kayıt yok, denetim 10 sn, 30 sn ve sonra dakikada bir yinelenir
  *(2026-12-13, lider: bu kural yalnız süre tetiği içindir; motorun olayı Windows'a sormadan geri çekilir ve kaydı yazar,
  laboratuvarda düğüm durdurulmuşken öyle görüldü ve kabul edildi, "`m4-lab-desktop3` birleşti" girdisinin 2. kararı)*.
  Geri çekilen kabuk bunu çalışma zamanı sürümüyle kullanıcının veri klasörüne yazar; aynı sürümle sonraki açılışlar
  anahtarsız başlar, sürüm değişince anahtar yeniden denenir. İlke: yok = bu davranış; 1 = kayıt yok sayılır (her açılış
  anahtarı dener); 0 = kapalı. Yönetici bir makinenin etkilendiğini yalnız `shell.jsonl`'den görür.
  *Sayılar* (bu makine, sınama derlemesi; arıza, motoru gerçekten vekil çözümlemesinde bekleten bir dikişle üretildi):
  etkilenen makinenin ilk açılışında geri çekilme süreç başlangıcından 4,3 sn sonra, sayfa 5,9 sn'de yüklendi (oturum ve
  yerel veri yerinde); ikinci açılış beklemeden 1,3 sn'de; süreç öldürülerek üretilen olayda geri çekilme 2 ms sonra;
  yavaş ama sağlıklı bir sayfada geri çekilme yok ("istek ağda"); düğüme ulaşılamayınca geri çekilme ve kayıt yok.
  *İkinci bölüm:* web görünümü kurulamayan kabuk günlüğe `webview.create-failed` yazar ve 3 koduyla biter; çalışan bir
  örneğe devredilen başlatma (`--quit` dahil) en geç 8 sn'de döner.
  **Liderin kararları:**
  1. *İzlemenin bedeli kabul edildi ve gürültü diye yazılmaz.* Her varsayılan açılışta gezinme başlangıcından ilk yanıta
     kadar olan süre yaklaşık 10 ms uzar (eşli koşular, onar açılış: taban 43 ve 46 ms, yeni 55 ve 55 ms); ilk boyamada fark
     ölçülemedi (taban 733 ve 762 ms, yeni 733 ve 746 ms; hedef 1,0 sn). Karşılığı, yavaş bir sayfayı arızadan ayıran
     işarettir ("istek ağa kondu"); o olmadan sağlıklı makinede haksız geri çekilme görüldü (yazanın ilk sürümü). Daha ucuz
     bir izleme, açılış bütçesi daralırsa izleme listesindedir.
  2. *Motorun çökme dökümleri satıcısına gider ve bugün kapatılamıyor* (3. bölüm yapılmadı): desteklenen tek ayarı kabuğun
     kullandığı web görünümü kitaplığı dışarı açmıyor. İşletim belgesi 16 bunu ve kurumun ne yapabileceğini söyler (internete
     çıkışı olmayan makinede bağlantı zaten kurulamaz; ötekinde adresler vekilde ya da güvenlik duvarında engellenir). M7'nin
     listesine: kitaplık ayarı açtığında kapatılır; her kitaplık güncellemesinde bakılır.
  3. *Laboratuvarda bakılacaklar* (`m4-lab-desktop3`): gerçek arızada hangi tetik çalışıyor (sürecin en başta ölümünde
     motorun olayı gelir mi, gösterilmedi), 3 sn'lik sürenin gerçek istemcide yanlış ateşlemediği, sayfanın kaç saniyede
     yüklendiği, ikinci açılış.
  4. *Bu makinede bir masaüstü senaryosu (`useraddress`) paketten önceki derlemeyle de düşüyor* (yalnız koşulduğunda üçte
     iki): paketin işi değil; koşucudaki sonucu bu gönderimin masaüstü iş akışından okunur ve nedeni ayrıca aranır.
- **`main` doğrulandı** (2026-12-13 17:38Z, `c93d6287`: .NET 2.009 test ve 20 atlanan (sözleşme 150, bütünleştirme 865, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 75 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok). Kabuğun senaryoları (`fallback` ve `nowebview` dahil) bu doğrulamada koşmaz; koşucudaki masaüstü iş akışından okunur.
- **`m4-share-writes` birleşti: açık tutamaktaki okuma ve yazma da isteğin iş parçacığını tutamaz** (yazıldı, bağımsız
  okundu, düzeltildi; liderin karar turu da bağımsız okundu ve düzeltildi).
  *İlk hali birleştirilmedi; lider kararının bedelini yanlış tartmıştı.* Paket istenileni yaptı (okuma ve yazmayı başlatan
  çağrı deponun işçisinden yapılır), ama okuyucu bunun yoğun ve sağlıklı bir paydaki bedelini buldu: başlatma, açma, boşaltma
  ve kapatmayla aynı kuyrukta bekliyordu. 200 istemci 200 ya da 500 ms'lik boşaltmalarla yüklerken 100 MiB'lık bir indirme
  357–389 / 136–143 MiB/s'den 0,8 / 0,3 MiB/s'ye iniyor, 8 MiB'lık parçanın ortancası iki katına çıkıyordu. Liderin "çağrı
  başına yaklaşık 20 µs" hesabı boş depoda ölçülen sayıydı; asıl bedel kuyrukta beklemekti. Dosya sunucusunun susması
  nadirdir, yoğun olması her iş günüdür.
  *Liderin kararları ve sonuçları:*
  1. **Okuma ve yazmayı başlatmanın kendi yolu var** (üçüncü bir iş parçacığı kümesi; istek çağrılarının işçilerinden ve
     denetimin işçisinden ayrı; boyu `ShareCallWorkers` kadar, yeni ayar yok): başlatma hiçbir zaman bir boşaltmanın
     arkasında beklemez. Kurallar aynı (sınır, sınırda 503 ve payın işaretlenmesi, "boş işçi yok" hiçbir şeyi işaretlemez).
     Susan bir sunucu en çok ayarın iki katı artı bir iş parçacığı tutabilir (varsayılanla 129).
  2. **Koşul: yoğun ve sağlıklı payda eski deponun %15'i içinde.** Aynı oturumda, eski depoyla (`aa1c69a1`) yan yana ölçüldü
     (50 ve 200 istemci, 200 ve 500 ms'lik boşaltma, yanında art arda 100 MiB'lık indirmeler ve 8 MiB'lık parçalar):
     indirme her satırda %15'in içinde ya da daha iyi (200 istemcide 385–419'a karşı 359–394 ve 146–164'e karşı 148–157
     MiB/s; 50 istemcide daha iyi); 8 MiB'lık parçanın ortancası **bir satır dışında** içinde. Her denetim geçti (en kötüsü
     582 ms, sınır 5 sn), hiçbir istek "boş işçi yok" yüzünden 503 almadı.
  3. **Kaçan satır kabul edildi, adıyla:** 200 istemci, 500 ms'lik boşaltma ve her yazmanın başlatanını 10 ms beklettiği
     varsayımıyla parçanın ortancası 1.820 ms'den 3.254 ms'ye çıktı (%79). Bu satır, sağlıklı bir payda yazmanın kendini
     başlatanı beklettiği varsayımını doygunlukta sınar; orada eski depo yalnızca havuzdan sınırsız iş parçacığı ödünç aldığı
     için hızlıydı, ki paketin kaldırdığı tam da budur. Aynı satır gecikmesiz tutar (1.630'a karşı 1.602 ms). Gerçek bir
     payda yazmanın başlatanı bekletip bekletmediği laboratuvarda ölçülecek; bekletiyorsa bu satır yeniden ele alınır.
  4. **Okuyucunun ileri okuma penceresi 256 KiB'la sınırlı kaldı** (düzeltme turu 1 MiB'la eklemişti): kuralla karar verildi
     (penceresiz indirme yan yükte %10'dan fazla yavaş: 2.327–2.507'ye karşı 3.181–3.451 MiB/s). Açık bir indirme en çok
     256 KiB tutar.
  *Kapı zorla açılınca* (başlatan çağrının kendisi bekler; 200 dosya isteği sessizliğe girer): hiçbir havuz iş parçacığı
  tutulmadı, sohbetin onayı en çok 2,3 ms, pay tarafından tutulan iş parçacığı en çok 129; aynı sınama eski depoda düşer
  (32 havuz iş parçacığı tutuldu, sohbetin onayı 6,6 sn, havuz kuyruğu 296).
  *Sağlıklı yolun bedeli, boşta:* 1 MiB'lık okumanın ortancası yaklaşık 72'den 89 µs'ye, var olan baytların üzerine yazmanın
  105'ten 128 µs'ye, dosyayı uzatan yazmanın 318'den 350 µs'ye; 100 MiB'lık yükleme ve indirmede görünür fark yok.
  *Adlı kalanlar:* gerçek bir susan SMB sunucusunun çok istekle görülmesi ve gerçek payda yazmanın başlatanı bekletip
  bekletmediği (laboratuvar); yük altında bir kez düşen ve tek başına geçen bir sınama
  (`MigrationTests`, SQL'in 2 sn'de yanıt vermesini bekleyen sağlık denetimi): izleme listesinde.
- **`main` doğrulandı** (2026-12-13 18:01Z, `40f7048d`: .NET 2.013 test ve 20 atlanan (sözleşme 150, bütünleştirme 869, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 75 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **CI ve masaüstü iş akışı, `a2c7141f`: baştan sona yeşil** (kabuğun senaryoları koşucuda geçti: `fallback` 65,9 sn,
  `nowebview` 22,5 sn, bu makinede düşen `useraddress` 2,5 sn; kurulum, imza ve güncelleme turu da yeşil). `useraddress`'in
  bu makinede düşmesi makineye özgüdür; nedeni aranmadı, izleme listesinde.
- **CI `89d8eb37`'de kırmızıydı: eski bir sohbet sınaması, koşucunun yavaş SQL'i** (2026-12-13; masaüstü iş akışı yeşildi).
  Düşen tek sınama `ConcurrentMixSeamTests`'in yüz aktörlü karışımıydı: koşucuda o anın deyimleri beş saniyeyi aştı (üç
  düğümün günlüğü: konuşmanın satır kilidinde 2–4 sn bekleme, 363 ms'ye varan günlük yazması, 226 ms'lik sayfa okuması),
  düğümler düzenleme, silme, tepki ve bir gönderime "kullanılamıyor" yanıtı verdi (olay 1091) ve sınama onay olmayan her
  yanıtı hata sayar. Gönderim sohbet ya da SQL koduna dokunmamıştı (yalnız dosya deposu); aynı sınama aynı gün bu makinede
  yük altında bir kez düşmüş, tek başına geçmişti. Ürünün yanıtı protokolün yanıtıdır (istemci aynı kimlikle yeniden
  gönderir); yanlış olan sınamadır: istemci gibi davranmıyor. **Liderin kararı:** (1) düşen iş yeniden koşturuldu ve geçti
  (ikinci deneme yeşil); (2) sınama istemci gibi yeniden dener ve yeniden denemenin hiçbir şeyi kaybettirmediğini ya da iki
  kez uygulamadığını da doğrular, bugün eklenen ağır dosya sınamalarının koşucuda bu sınamayla aynı anda koşup koşmadığına
  bakılır (paket `m4-ci-mix-flake`); (3) düzeltme birleşene kadar `main`'e gönderim yapılmaz (her kırmızı koşu sahibe bir
  e-posta demektir).
- **`m4-lab4` birleşti: gerçek bir SMB sunucusu, iki yüz dosya istemcisi, iki düzeltmeden sonra** (2026-12-13; kayıt
  `docs/m4-measurements.md` 15. bölüm; yazıldı, bağımsız okundu, düzeltildi). Laboratuvar temiz: üç makinenin güvenlik
  duvarı listeleri öncesiyle aynı (pay oluşturmak SQL makinesine kural eklemedi), bizim tek kuralımız dört kez eklenip
  kaldırıldı; kalan yalnız düğümde Defender geçmişinde bir öğedir.
  *10. satırın laboratuvar yarısı artık çok istekle gösterildi* ("dosya payının kesintisi sohbetin kesintisi olmaz"): 100
  yükleyen ve 100 indiren istemci sürerken dosya sunucusuna bağlantılar düşürüldü, iki kez. Payı sınırı aşan ilk çağrı
  4,8 ve 4,9 sn'de işaretledi (4003); uçuştaki parçalar 503'ünü sessizliğin 4,8–6,0. saniyeleri arasında aldı *(2026-12-14, kapanış denetiminin üçüncü
  bölümünden: hepsi değil; uçuştaki 196 parçanın 185'i 503, 11'i 204 aldı, çünkü onların yazması ve boşaltması bitmişti ve
  yalnız kapanışları sınırı aştı; gövdesi akan indirmeler ise 503 alamaz, bağlantıları kesilir; kayıt 15.4)*; her sessizlikte başlayan 2.200'den
  fazla dosya isteğinin hiçbiri 1 sn'den uzun sürmedi; **sohbetin onayı ortanca 2,3 ms (en çok 248 ms), hazır olma ucu hep
  200**; depo SMB vazgeçene dek (yaklaşık 35 sn) 64 + 64 + 1 iş parçacığı tuttu, havuzun hiçbir iş parçacığı paya giden bir
  çağrıda görülmedi (iki dayanak: havuzun kendi ölçüleri ve dışarıdan alınan yığınlar; yığın aracının sınıflandırıcısı
  istek işçilerinin 23'ünü göremedi, kayıt bunu söyler); düğüm sunucu dönünce 15,1 ve 25,9 sn'de kendiliğinden toparlandı.
  *İkinci düzeltmenin yanıtsız sorusu ölçüldü:* bu sunucuda, sunucu sustuğunda bir tutamaktaki ilk okuma ve dosyayı uzatan
  ilk yazma **kendini başlatan çağrıyı 16,5–33 sn bekletir**; var olan baytların üzerine yazma hemen döner. Yani kapı
  gerçekti: `m4-share-writes` olmasaydı uçuştaki her parça bir havuz iş parçacığı tutacaktı. Sağlıklı payda dosyayı uzatan
  yazmayı başlatan çağrı boşta 1 ms, yük altında ortanca 33–36 ms sürdü.
  **Liderin kararları:**
  1. *Kesintide gövdesi akan indirme günlüğe hata yağdırıyor* (indirme başına yığınlı iki Error ve bir Warning; her
     sessizlikte yarım saniyede 300 satır): ürün kusurudur. Bağlantının kesilmesi doğrudur; ama beklenen bir kesinti
     "yakalanmamış kural dışı durum" olarak günlüğe düşmez, bir oran sınırının arkasından tek satırla sayılır. Düzeltilir.
  2. *`yanki doctor` kendi denetimi için düğümün günlüğüne 4003 yazıyor:* teşhis aracı düğümün durum olayını yazmaz;
     kendi çıktısında söyler. Düzeltilir.
  3. *Kesintide iptal 204 verir ve geçici nesne payda bir güne dek kalır:* istemciye yanıt doğrudur (kişi iptal etti; pay
     yok diye yeniden denetilmez). Yanlış olan artığın ömrüdür: işletim belgesi 13.6 "iptal bitiremediyse bir sonraki
     turda" der, kod oturumun süresini bekler. Süpürücü iptal edilmiş oturumun artığını pay erişilebilir olduğu ilk turda
     kaldırır; protokolün "İptal sırası" cümlesi bunu söyler. Üçü tek pakettir: `m4-share-outage-polish`.
  4. *Kaçan satır artık varsayım değil, yine kabul.* `m4-share-writes`'ın %15'i kaçıran satırı her yazmanın başlatanını
     10 ms beklettiğini varsayıyordu; gerçek payda yük altında ortanca 33–36 ms ölçüldü. Aynı turda G/Ç yolu sınırına (64)
     değdi ve hiçbir istek reddedilmedi; yükleme 466, indirme 116 MiB/s'ydi ve sınır düğümün iki işlemcisiydi. Bedel
     doygunlukta bir parçanın gecikmesidir, kazanç susan sunucuda sohbetin ayakta kalmasıdır. İzleme listesine: geçici
     nesnenin boyu baştan ayrılırsa parça yazmaları "uzatan" olmaktan çıkar (üzerine yazmayı başlatmak yükte 0,25 ms);
     M7'nin yük çalışmasında ölçülmeden değiştirilmez.
  5. *Kapasite notu, M7'ye:* iki işlemcili düğümde 200 dosya istemcisi işlemciyi doldurdu ve sohbetin onayı ortanca
     110–125 ms'ye çıktı (boşta 2 ms). Bu bir kesinti etkisi değildir; dosya trafiğinin küçük bir düğümde sohbeti
     işlemcide sıkıştırdığını gösterir. Üretim boyunda bir düğümde ölçülür; gerekirse eşzamanlı dosya işine sınır konur.
  6. *Gösterilmeyenler adlarıyla kalır:* açık bir SMB oturumunda yanıt vermeyi bırakan sunucu (kuralımız bağlantıları
     düşürtüyor), DFS, çok kanallı SMB, birden çok düğüm, gMSA, sessizlikte tamamlanan ya da taranan yükleme. Sunucu
     döndükten sonraki ilk denetim, SMB istemcisi yeniden bağlanırken düşebilir (işletim belgesi 13.3 düzeltildi).
- **`m4-ci-mix-flake` birleşti: yüz aktörlü sohbet sınaması istemci gibi davranır** (yazıldı, bağımsız okundu, düzeltildi;
  yalnız iki sınama dosyası). Aktörler "kullanılamıyor" yanıtını aynı istekle yeniden gönderir (gönderim kimliğini korur;
  düzenleme, silme ve tepki içeriğiyle aynıdır), istemci çekirdeğinin beklemesiyle (1 sn, iki katına, en çok 30 sn), istek
  başına en çok beş kez; başka her yanıt eskisi gibi hatadır. Sınama bununla güçlendi: yeniden denemenin hiçbir şeyi
  kaybettirmediği ve iki kez uygulamadığı denetlenir (yeniden denenen değişikliğin `rev`'i SQL'den kendi mesajına bağlanır;
  yeniden yayımlanan bir ekleme izleyicinin tuttuğu boşluğu artık kapatmaz). Okuyucu, yeniden denenen düzenleme ve
  tepkilerin başka bir değişikliğin `rev`'iyle onaylanabildiğini ve ilk halin bunu hata sayacağını buldu; düzeltildi.
  *Kanıt ve sınırı:* koşucudaki arıza bu makinede yeniden üretilemedi (dört işlemciye kapatılmış süreç ve SQL yükü
  altında değişiklikten önce 20 koşunun 0'ı düştü, sonra 20'nin 20'si geçti, hiç yeniden deneme olmadı); yeniden deneme
  yolu sınamaya geçici olarak eklenen kayıp yanıtlarla çalıştırıldı ve sınamanın yakalaması gerekenleri yakaladığı
  gösterildi (yeni kimlikle yeniden gönderilen ileti, yeni gövdeyle yeniden gönderilen düzenleme, düşürülüp yeniden
  yayımlanan ekleme: üçü de düşer). Yani düzeltmenin koşucudaki arızayı giderdiği oradaki koşularla görülecektir.
  *Öteki sınama:* SQL sağlık denetiminin sınaması, ürünün iki saniyelik süresi yük altında dolunca düğümün yaptığı gibi
  yeniden yoklar; ürünün süresi değişmedi.
  *Ağır dosya sınamaları suçsuz:* düşen koşunun sınama sonuçlarına göre koşucuda sınamalar birer birer koşar; sessizlik
  sınamaları on dakika sonra koşmuştu. Küme değişikliği yapılmadı.
- **`main` doğrulandı** (2026-12-13 20:25Z, `0a466514`: .NET 2.013 test ve 20 atlanan (sözleşme 150, bütünleştirme 869, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 75 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **`m4-lab-desktop3` birleşti: geri çekilme arızanın gerçek olduğu istemcide görüldü; 6. satırın kalanı yedek ayakla
  gösterildi** (2026-12-13; kayıt `docs/m4-measurements.md` 16. bölüm; yazıldı, bağımsız okundu, düzeltildi). Laboratuvar
  temiz (üç makinenin güvenlik duvarı listeleri, istemcinin kökleri, grupları ve ilkeleri öncesiyle aynı); istemcide 14.
  bölümden kalan güvenlik duvarı günlüğü duruyor, çünkü makine o zamandan beri yeniden başlamadı.
  *Geri çekilme, ürünün varsayılanıyla, gerçek arızada:* düğüm ayaktayken yapılan **17 ilk açılışın 17'sinde** kabuk geri
  çekildi ve sayfa yüklendi: geri çekilme süreç başlangıcından 4,22–4,35 sn sonra (ortanca 4,26), sayfa 5,52–5,80 sn'de
  (ortanca 5,63); Windows'un kendi isteği 21–34 ms'de 200 aldı. Tetik her seferinde süreydi, motorun olayı değil: çözümleyici
  süreci bu kez başında bir çökme raporu yazdı ama geri çekilmeye dek yaşadı. İkinci açılış kayıt yüzünden anahtarsız başladı
  ve 0,28 sn'de yüklendi; ilke 1 kaydı yok saydı ve yeniden geri çekildi; ilke 0'da izleme kurulmadı. **Üç ağ düzeninde de
  (doğrudan, açık vekil, PAC) ürünün varsayılanıyla:** sessiz Kerberos oturumu, iki yönde mesaj, iki yönde dosya (özetler
  eşit), bildirim aynı yoldan; vekil düzenlerinde Windows'un kendi isteği de vekilden geçti. 6. satırın maddeleri artık yalnız
  ilke 0'la değil, ürünün varsayılanıyla da gösterilmiştir.
  *Yükseltilmiş kabuk:* web görünümünü kuramayan kabuk 16 ms içinde `webview.create-failed` (0x8000401a) yazdı ve 3 koduyla
  bitti.
  *6. satır, kullanıcı kapsamı, yedek ayak* (yükseltilmiş kurulum; yalnız 6. satıra sayılır): kabuğun kendi turu devire kadar
  (1625), sonra kabuğun doğrulayıp tuttuğu paket (özeti yayımlananla eşit, imzası geçerli) yükseltilmiş oturumdan kabuğun
  argümanlarıyla kuruldu (`RELAUNCH=1` dışında: kurucu yeni sürümü yükseltilmiş başlatırdı ve o oturumda web görünümü
  kurulamaz), yeni sürüm yükseltilmemiş olarak `--after-update` ile açıldı: `update.applied`, **aynı oturum, yerel veri
  yerinde**. Gösterilmemiş kalan: kabuğun kendi kurucu çağrısının başarması ve 5. satırın standart kullanıcısı; ikisi de
  istemcide Windows Installer ilkesinin değişmesini ister (sahibe soruldu, yanıt yok).
  **Liderin kararları:**
  1. *Dağıtım koşulu karşılandı:* geri çekilme birleşti ve arızanın yeniden üretildiği istemcide görüldü. Masaüstünün
     dağıtımını bu konu artık tutmaz (sürüm etiketi ve paket dağıtımı için öteki koşullar yerinde durur).
  2. *Olay tetiği Windows'a sormaz; kabul.* Düğüm durdurulmuşken etkilenen istemci yine geri çekildi ve kaydı yazdı:
     çözümleyici süreci 5,28 ve 5,38 sn'de öldü ve motorun olayı geldi. Sonuç doğrudur (süreç gerçekten öldü; o tarayıcı
     süreciyle anahtar çalışamaz) ve kayıt doğrudur. "Windows da ulaşamıyorsa geri çekilme ve kayıt yok" kuralı yalnız süre
     tetiği içindir; `m4-resolver-fallback` girdisinin cümlesi tarihli notla düzeltildi. Gerçek bir istemcide görülmemiş
     kalanlar: süre tetiğinin "ağ" kararı ve yinelemeleri, ve sağlıklı bir makinede 3 sn'lik sürenin yanlış ateşlemediği
     (koşucudaki senaryolar bunu her gönderimde sınar; laboratuvarda sağlıklı, anahtarlı bir istemci yok).
  3. *`--quit`, çalışan örnek yokken 8 sn bekleyip 4 koduyla bitiyor* (hemen 0 ile bitmeliydi): ürün kusurudur, küçük bir
     paketle düzeltilir (`m4-desktop-quit`); bir yöneticinin kaldırma betiği çıkış koduna bakar.
  4. *5. satırın laboratuvar ayağı (standart kullanıcının yükseltme istemeden kurulumu ve güncellemesi):* sahibin yanıtı
     gelmediği için M4'ün kapanışında **adlı sapma** olarak yazılır: sunucu Windows'unda gösterilemez; CI koşucusunda
     yönetici hesabıyla gösterilmiştir; istemci Windows'unda ya da ilke değişikliğine izinle ilk fırsatta gösterilir.
- **`m4-share-outage-polish` birleşti: gerçek kesintinin gösterdiği üç küçük kusur** (yazıldı, bağımsız okundu, düzeltildi;
  "`m4-lab4` birleşti" girdisinin 1.–3. kararları).
  1. *Kesintide gövdesi akan indirme artık günlüğe hata yağdırmaz:* depo "kullanılamıyor" derse gönderim sarmalayıcısı
     yakalar, bağlantıyı keser (yarım gövde bütün sanılmaz) ve isteği dosya uçlarının var olan oran sınırının arkasından
     sayar (olay 4040, sonuç "connection cut"); henüz hiçbir bayt gitmemişse istek öteki reddedilenler gibi 503 alır. Başka
     her kural dışı durum eskisi kadar gürültülüdür (sınamayla gösterildi).
  2. *`yanki doctor` düğümün olayını yazmaz:* teşhis akışında sınırı aşan çağrı 4003 yazmaz ve durumu işaretlemez; sonucu
     kendi satırında söyler.
  3. *İptal edilmiş oturumun artığı bir sonraki turda gider:* süpürücünün oturum geçişi, süresi dolmamış iptal edilmiş
     oturumları da okur ve içeriği, sonra satırları kaldırır; pay erişilemezse geçiş durur ve işaret kalır. Protokolün
     "İptal sırası" bir cümle kazandı. Okuma kümelenmiş anahtarda tek sınırlı bir aralık aramasıdır; okuyucu ilk halinde
     imlecin yalnız süzgeç olduğunu ve her sayfanın aralığı baştan okuduğunu buldu, düzeltildi (300.000 oturumluk tabloda
     aralığın tamamı 4.913 mantıksal okuma, aralığın dörtte üçündeki sayfa 4.176 yerine 494). Yeni dizin yok.
  **Liderin kararı (okuyucunun bıraktığı):** kesilen indirmenin istek satırı bugün 200 ve Information görünür; kesinti
  boyunca verilen her 503'ün istek satırı ise Error'dır (laboratuvar düğümünün günlüğünde iki kesintide 2.600 Error satırı).
  İkisi de yanlış yerde durur: bilerek verilen "sonra deneyin" beklenmeyen bir hata değildir, kesilen aktarım ise temiz bir
  200 değildir. İstek günlüğünde 503 Warning olur, kesilen yanıt işaretlenir ve Warning yazılır; Error beklenmeyene kalır.
  Küçük bir değişikliktir ve M4'ün kapanış borçları paketine girer; o zamana dek işletim belgesi 13.3 bugünkü halini söyler.
  Zararlı dosya geçişinin iki okumasının ayrı ayrı 5.000'lik sınırı (belge "en çok 5.000" der) aynı pakette belgede
  düzeltilir.
- **`main` doğrulandı** (2026-12-13 20:51Z, `d19201ab`: .NET 2.018 test ve 20 atlanan (sözleşme 150, bütünleştirme 874, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 75 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **`m4-desktop-quit` birleşti: çalışan uygulama yokken `--quit` hemen ve 0 ile biter** (yazıldı, bağımsız okundu,
  düzeltildi; "`m4-lab-desktop3` birleşti" girdisinin 3. kararı). `--quit` başında tek örnek kilidini bir kez okur; kilit
  yoksa bir satır yazar ve Tauri, pencere ya da web görünümü kurulmadan çıkar (bu makinede yaklaşık 20 ms; taze ikilinin ilk
  açılışında 175 ms). Bekçi yalnız kilit görüldüğünde kurulur. *Laboratuvardaki neden:* uygulamanın kendi çıkışı olay
  döngüsüne yalnız bir uyandırma iletisi yollar ve iletinin ulaştığını hiçbir şey denetlemez; kişisiz oturumda hangi halkanın
  koptuğu o istemci olmadan bilinemez, yol artık ona bağlı değildir.
  *Okuyucunun bulduğu:* kilit var ama açılamıyorsa (uygulama başka bir yetkiyle çalışıyor: yükseltilmiş kabuk, standart
  kullanıcının `--quit`'i) ilk hal bunu "çalışan yok" sayıp 0 ile bitiyordu. Düzeltildi: kendi satırı
  (`instance.quit-denied`) ve sıfırdan farklı bir kod; olağan bir açılış ise eskisi gibi ilk örnek olur.
  **Liderin kararı:** bu durumun **kendi çıkış kodu vardır, 5.** 0 değil (uygulama hâlâ çalışıyor), devrin 4'ü de değil
  (4, ulaşılan uygulamanın sekiz saniyede yanıt vermemesidir; burada beklemek yaramaz, komut uygulamanın yetkisiyle yeniden
  verilir). İşletim belgesi 17 üç kodu söyler.
  *Yanında:* günlük bir satırı ve satır sonunu tek yazmayla yazar (iki süreç aynı dosyaya eklerken satırlar karışmasın);
  `resolver.rs`'in açıklaması süre tetiğiyle olay tetiğini ayırır. *`useraddress` senaryosunun bu makinede düşmesi:* düşen
  koşuların günlüklerinde aranan satır vardı; sınama aracı kendi saatini kabuğun saatiyle karşılaştırıyordu. Neden
  günlüklerden çıkarımdır, yeniden üretilemedi (şimdi iki saat arasındaki fark 0,5–1,4 ms); araç artık satırları sayar ve
  kabuğun kendi zamanlarıyla karşılaştırır. Yeni `quit` senaryosu masaüstü iş akışında koşar.
- **CI ve masaüstü iş akışı, `5c3267d4`: baştan sona yeşil** (yeniden deneyen sohbet sınamasının koşucudaki ilk koşusu). **`main` doğrulandı** (2026-12-13 21:07Z, `8e55a2ef`: .NET 2.018 test ve 20 atlanan (sözleşme 150, bütünleştirme 874, arama 103, birim 812, yük araçları 79), web 45 akış, kabuk 76 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok). Kabuğun `quit` senaryosu bu doğrulamada koşmaz; koşucudaki masaüstü iş akışından okunur.
- **CI ve masaüstü iş akışı, `357ff52a`: baştan sona yeşil** (2026-12-14; kabuğun senaryoları koşucuda geçti: yeni `quit`
  10,3 sn, `fallback` 68,6 sn, `nowebview` 22,9 sn, `useraddress` 2,8 sn; kurulum, imza ve güncelleme turu da yeşil).
- **`m4-closing-debts` birleşti: istek günlüğünün düzeyleri ne olduğunu söyler, kesinti Windows Uygulama günlüğünü istek
  satırlarıyla doldurmaz** (yazıldı, bağımsız okundu, düzeltildi; liderin karar turu da bağımsız okundu ve düzeltildi).
  *İstek günlüğü:* 503 ile yanıtlanan istek Warning'dir (bilerek verilen "sonra deneyin" beklenmeyen bir hata değildir);
  başka her 5xx ve yakalanmamış her kural dışı durum Error kalır; düğümün bilerek kestiği yanıt işaretlenir (`ResponseCut`)
  ve Warning'dir. *Süpürücü:* zararlı dosya geçişinin iki okuması tek sınırı paylaşır ve hiçbir geçiş 5.000'i aşmaz.
  *Masaüstü ölçüm raporu* hangi derlemeyi koşturduğunu yazar.
  **Liderin kararları (okuyucunun bulduğu iki sonuç üzerine):**
  1. *Beklenmeyen kural dışı durum, yakalandığı yerde Error'dır.* Üç yer geniş yakalayıp 503 verir (LDAP oturumu 2404,
     Negotiate oturumu 2415, oturum sorgusu 2109); 503 Warning olunca oradaki bir kod hatası hiçbir yerde Error bırakmazdı.
     Şimdi yerin kendi satırı, kural dışı durum bağımlılıktan beklenenlerden değilse (açık bir liste: SQL ve istemcisi, dizin
     ve taşıması, zaman aşımı, iptal) Error yazılır; beklenenler Warning kalır; yanıtlar değişmez. SQL istemcisinin kendi
     attığı `InvalidOperationException` (havuz tükendi) kaynağından tanınır; okuyucu bunu gerçek istemciyle sınadı.
  2. *Oturum açma yerlerinde beklenmeyen kural dışı durumun iletisi yazılmaz, onaylandı:* tür ve yığın yazılır. İleti
     kullanıcı adını ya da parolayı taşıyabilir (var olan bir sınama bunu yakaladı); kural, parola ve kişisel verinin
     günlüğe girmemesidir.
  3. *503'ün ve kesilen yanıtın istek satırı Windows Uygulama günlüğüne gitmez,* düğümün kendi günlüğünde kalır; kesintinin
     Uygulama günlüğündeki anlatımı yanıt veren yerlerin kendi olaylarıdır. Başka 5xx'lerin ve yakalanmamış kural dışı
     durumların istek satırı eskisi gibi oraya gider.
  4. *İzleme listesine (M7, işletilebilirlik), bu pakette değişmedi:* (a) 2109, 2404/2407, 2415/2417 ve aramanın "yanıt veren
     düğüm yok" satırı oran sınırının arkasında değildir: SQL ya da dizin kesintisinde istek başına bir Uygulama günlüğü
     kaydı yazarlar (M1'den beri böyle; işletim belgesi artık söyler); 1091 gibi sınırlanmaları kimlik yolunun hata dalında
     bir değişikliktir ve ölçülerek yapılır. (b) Kendi Uygulama günlüğü satırı olmayan dört 503 kaynağı: istemci hata
     alımının dolması, düğüm dururken sohbet yetişme yuvası, yöneticinin mesaj kaldırmasının hız sınırı, yapılandırmayla
     kapalı OIDC kapısı; istek satırları artık yalnız düğüm günlüğündedir.
- **`main` doğrulandı** (2026-12-13 22:00Z, `66a64553`: .NET 2.024 test ve 20 atlanan (sözleşme 150, bütünleştirme 878, arama 103, birim 814, yük araçları 79), web 45 akış, kabuk 76 test iki kez, ilk yük 247,08 / 250 kB, bildirim denetimi; kalan yok).
- **M4 KAPANDI (2026-12-14, liderin kararı).** Kapanış denetiminin üçüncü ve son bölümü okundu, kayıt ona göre
  düzeltildi, on iki çıkış satırının hükmü aşağıdadır. Hükümlerin tam metni ve her birinin kanıtının yeri kaydın başındaki
  2026-12-14 tarihli durum bloğundadır (`docs/m4-measurements.md`).
  *Denetimin üçüncü bölümü:* dört bağımsız okuyucu (dosya deposunun satırları 3 ve 10; masaüstünün satırları 5 ve 6;
  ikinci bölümün bıraktığı 28 maddenin her biri; öteki satırlar ve kaydın durum paragrafı), her bulgu ikinci bir okuyucuya
  çürüttürüldü: 28 bulgunun 27'si ayakta kaldı. **Hiçbir satır, taşımayan bir kanıtla "sağlandı" sayılmamıştır.** Ayakta
  kalanların hepsi kaydın, planın ve işletim belgesinin defter tutmasıdır: durum paragrafı on iki satırın üçünde ve
  2026-12-10'da kalmıştı; bazı bölümler sonradan değişeni tarihli not olmadan açık gösteriyordu; bazı sayılar aynı yoldaki
  bir değişiklikten önce ölçülmüştü ve kayıt bunu söylemiyordu; işletim belgesinin "ölçüldü" dediği yerel ölçümler kaydın
  hiçbir bölümünde yoktu. İkinci bölümün 28 maddesinin hepsinin akıbeti izlendi (kapandı ya da adıyla açık). Düzeltmeler
  `m4-audit3-record` paketindedir (yazıldı, bağımsız okundu, düzeltildi); iki yanlış cümlem yerinde, tarihli notla
  düzeltildi (`m4-lab4` girdisi; ikinci bölümün 6. kararındaki tanım alıntısı).
  *Bu planın kendi girdilerinde denetimin düzelttikleri (o girdiler bu notlarla okunur):*
  - "`m4-measure` birleşti": "değişen okumalar koşular arası yayılımın içinde" bir sonuç değil tanıdır: yapı başına tek
    koşunun iki turu, önce soğuk sonra ılık, yabancı süreç örneklemesi yok (kayıt 4.3).
  - `m4-lab-carryover` (11. satır): gösterilmeyenler de yazılmalıydı: günlük yedeği zinciri, Kerberos'un yalnız açık
    kimlik bilgisiyle sınanması, tarayıcıdan sessiz Windows oturumu, OIDC.
  - "`m4-lab-desktop` birleşti": sağlayıcının 128 MiB'a kadar "okuması" süreden çıkarımdır, algılama değil.
  - "`m4-lab4` birleşti": karar 6'nın gösterilmeyenlerine ayrı bir dosya sunucusu, başka Windows ve SMB sürümleri ve yavaş
    bağlantı eklenir; karar 4'ün kaçan satırı 10 ms varsayar, gerçek payda yük altında ortanca 33–36 ms ölçüldü ve deponun o
    gecikmedeki bedeli ölçülmedi.
  - "`m4-share-outage-polish` birleşti": üç düzeltme yalnız sınamalarla gösterildi; laboratuvar turu bu paketten önceydi.
  - "`m4-share-writes` birleşti": 8. satırın yinelenmeme gerekçesi bu paketin G/Ç yolu için de geçerlidir (aşağıda).
  - "`m4-lab-desktop3` birleşti": "6. satırın maddeleri ürünün varsayılanıyla da gösterilmiştir" makine kapsamı içindir
    (adresin ilke anahtarından okunması yalnız ilke 0'la gösterildi); yedek ayak yükseltilmiş bir kurulumdur ve yalnız 6.
    satıra sayılır (kayıtta 5. satırın listesinden çıkarıldı). Karar 1 ("dağıtım koşulu karşılandı") tek istemcide 17 ilk
    açılışa dayanır: çözümleyicinin 14. bölümdeki erken ölümü yinelenmedi (olay yolu o durumda gösterilmedi) ve arızanın bir
    kişinin oturumunda olup olmadığı bilinmiyor. Koşul yine karşılanmıştır: koşul, geri çekilmenin gerçek arızada görülmesiydi.
  - "`m4-desktop-quit` birleşti": düzeltme sınama aracıyla ve koşucudaki masaüstü iş akışında gösterildi (`357ff52a`); arızanın
    görüldüğü laboratuvar istemcisinde koşulmadı; 5 kodu hiçbir koşuda görülmedi (yalnız birim sınaması).
  **On iki satır:**
  1. *Sözleşme* — sağlandı.
  2. *Yükleme kesintiden kurtulur* — sağlandı. Kesinti akışları 2026-12-09'da, deponun çağrıları kendi iş parçacıklarına
     taşınmadan önce koştu ve yinelenmedi; **karar: yinelenmez.** Değişen, sunucuda deponun iş parçacığı düzenidir;
     sürdürmenin mantığı ve istemci değişmedi; bugünkü kodda sunucu tarafını her doğrulamanın yükleme bütünleştirme
     sınamaları, masaüstü iş akışının dosya senaryoları ve laboratuvarın gerçek paydaki yüz yükleyicisi taşır.
  3. *Tarama* — sağlandı. Sağlayıcının verileni okuduğu ve 128 MiB tavanı süreden çıkarımdır, algılama değil.
  4. *Yetki* — sağlandı.
  5. *İmzalı güncelleme turu* — **sağlandı, adlı sapmayla.** Tur CI koşucusunda, yükseltilmiş süreçte geçer (son olarak
     geri çekilmeyi ve çıkış düzeltmesini taşıyan kodda). **Sapma: standart kullanıcının yükseltme istemeden kurulumu ve
     güncellemesi hiçbir yerde gösterilmedi** (koşucu yükseltilmiş; laboratuvarın istemcisi sunucu Windows'u ve Windows
     Installer'ın oradaki varsayılanı bunu reddeder; ilkeyi bir koşu için değiştirme iznine sahipten yanıt gelmedi). İlk
     fırsatta gösterilir: istemci Windows'lu bir makinede ya da o izinle.
  6. *Çevrimdışı kurulum, proxy ve CA* — **sağlandı, adlı sapmalarla.** Makine kapsamında üç ağ düzeninde, ilke 0'la ve
     ürünün varsayılanıyla (geri çekilmeyle) gösterildi. Kullanıcı kapsamındaki her kurulum yükseltilmişti; kabuğun kendi
     turu üç düzende devire kadar, kurulum ve yeni sürümün açılışı yalnız doğrudan düzende ve yedek ayakla gösterildi.
     Gösterilmeyenler kayıtta sayılıdır (kabuğun kendi kurucu çağrısının başarması, kurucunun yeniden başlatması, alan
     dışı makinede form, Windows 10/11, kişinin oturumu ve ona bağlı her şey). İki genel sapma: istemci olarak sunucu
     makineleri ve ekran başında kimsenin olmaması (sahibin 2026-12-13 sözü: "sunucu işletim sisteminde deneyin").
  7. *Masaüstü bütçeleri* — sağlandı, iki kümeyle. Ölçülen kabuk kaynakları geri çekilmeden ve çıkış düzeltmesinden
     eskidir; izlemenin bedeli eşli koşularla ölçüldü (ilk boyamada fark yok, ilk yanıta yaklaşık 10 ms).
  8. *Sıcak yol korunur* — sağlandı, liderin kararıyla ve adlı sapmasıyla (koşu ve küme sınırı). Deponun iki paketinden
     önce ölçüldü ve yinelenmedi; **karar: yinelenmez**, gerekçe iki paket için de aynıdır: sohbetin sıcak yolu depoyu hiç
     çağırmaz ve deponun üç iş parçacığı kümesi kendisinindir, hiçbiri havuzdan değildir. M7'nin yük çalışması son yapıda
     yeniden ölçer.
  9. *Web* — sağlandı.
  10. *İşletim* — **sağlandı, bir nitelemeyle.** Kesintide yeni dosya istekleri 503 alır; gövdesi akan indirme 503
      alamaz, bağlantısı kesilir; yazması bitmiş uçuştaki parça 204 alabilir. Dosya payının kesintisi sohbetin kesintisi
      olmadı: gerçek bir SMB sunucusu ve iki yüz istemciyle görüldü. Adlı sınırlar: sessizlik, bağlantıları düşüren bir
      kuraldı (açık oturumda susan sunucu değil); tek düğüm; dosya sunucusu SQL makinesiydi; LocalSystem; DFS yok. Son
      laboratuvar turundan sonra birleşen üç düzeltme yalnız sınamalarla gösterildi.
  11. *Devreden istisnalar* — sağlandı (kaydın 9. bölümü, 9.1'in sapmalarıyla).
  12. *Kayıt* — sağlandı: kapanış üç bölümde bağımsız okuyuculara denetletildi; bulgular düzeltildi ya da adlandırıldı.
  **M4'ten taşınanlar (izleme listesi; hiçbiri bir çıkış satırını açık bırakmaz):**
  - *İlk fırsatta gösterilecekler:* standart kullanıcının kurulumu ve güncellemesi (5. satırın sapması); kişinin oturumuna
    bağlı masaüstü davranışları (tepsi, ön plan, bildirimler, kişinin oturumunda yeniden başlatma); Windows 10/11 ve alan
    dışı makine. Gerçek kişilerle pilot bunların doğal yeridir (yeri ve kişileri sahibindir, K10).
  - *M7'nin dayanıklılık ve yük turuna:* açık bir SMB oturumunda yanıt vermeyi bırakan sunucu, DFS, çok kanallı SMB,
    birden çok düğüm, gMSA; geçici nesnenin boyunu baştan ayırmak (uzatan yazmayı başlatmak yük altında ortanca 33–36 ms);
    küçük düğümde dosya trafiğinin sohbeti işlemcide sıkıştırması; 8. satırın son yapıda yeniden ölçümü; kimlik yollarının
    istek başına yazılan kesinti satırlarının oran sınırı; kendi Uygulama günlüğü satırı olmayan dört 503 kaynağı.
  - *Masaüstü:* motorun çökme dökümlerinin satıcısına gitmesi (web görünümü kitaplığı ayarı açınca kapatılır; her
    kitaplık güncellemesinde bakılır); izlemenin daha ucuz bir biçimi; reddedilen güncellemenin makineye gitmeden
    görünmesi; çalışma zamanı tabanının elle yükseltilmesi.
  - *Sahibin kararını bekleyenler:* laboratuvarın iki makinesinde Windows'un eklediği paylaşım kuralları (kaldırılsın mı);
    pilotun yeri ve kişileri (K10). Lisans kararı beklemez: sahip, karar bekleyen beş paketi 2026-12-08'de koşullarıyla
    kabul etti (yukarıda "Lisans"); sürüm etiketini imza sertifikası (K3) ve M7'nin sürüm adayı tutar.
  **Temizlik yapıldı (2026-12-13 gecesi; K9: mesajlaşma ölçümünün veritabanı 8. satır ölçülene kadar kalırdı; satır
  ölçüldü ve M4 kapandı).** Silinenler: ölçüm kümesi (arama dizini ve düğüm klasörleriyle), LocalDB örneği, veritabanının
  ikinci diskteki iki dosyası ve klasörü (ikinci diskte bizden bir şey kalmadı), yedeği, koşu sırrı ve pilot haftasının
  geçici kopyası. Kümenin koşu klasörlerindeki küçük ham örnekler (91 koşu, 78 MB) geçici klasörde tutuldu; depoya girmez.
  Paketlerin 90 çalışma ağacı kaldırıldı (hepsi temizdi, kaydedilmemiş bir şey yoktu) ve `main`'e birleşmiş 87 dal silindi.
  Birleşmemiş üç dal yerel dal olarak durur ve gönderilmez: `wp/m4-bind-refused` (içeriği `main`'de tek commit olarak
  vardır) ve iki keşif dalı (`wp/m4-desktop-spike`, `wp/m4-files-spike`). Ölçüm düzeneği artık yoktur: sonraki bir ölçüm
  (M7) verisini kendi üretir. Laboratuvarda bizden kalan iki küçük şey (istemcideki güvenlik duvarı günlüğü, düğümdeki üç
  eski kurulum günlüğü) ilk fırsatta silinir.
  **Sırada:** M5 (aramalar, toplantılar, push; `docs/plan-v1.md`). Planı lider yazar; başlamadan önce sahibe sunulur.
- **Dalga 1'in son adımından önce bir bütünleştirme turu** (`m4-files-integration`): her paketin kayıt çağrısı
  (`Modules.cs`, dosya modülünün kaydı), ölçülerin ve olay numaralarının ortak listelere girmesi (dakikalık seriler dahil),
  yukarıdaki (a)–(c) kuralları, bütün M4 akışlarının iki koşucuda koşması ve iki ayrı tam koşuda birer kez düşen, çöp
  toplayıcıya bağlı çalışma zamanı testi. Paketler `main`'e "bağlanmamış" olarak girer (kodu vardır, sunucu çağırmaz); her
  birleşmeden sonra `main` bütün olarak doğrulanır (son: 2026-12-05 23:46Z, tarama, güncelleme sunucusu ve dosya mesajı
  birleştikten sonra: 1.817 .NET testi, web 37 akış, kalan yok). Tura eklenenler: temizliğin bekleme süresi yalnız bir
  mesaja bağlanmış satırlar içindir (bağlanmamış, işaretli satır bir sonraki geçişte gider); tarama işi işaretli ya da
  yok olmuş satırı "bitti" sayar ve duyuru işini kendisi yazmaz; sonuç yazıcısı işaretli küçük resim satırını yok sayar
  (iptal edilmiş küçük resim dosyasına "önizlemesi var" koyduramaz); akışlarda tarama sonucunu belirleyen adım; hiçbir
  paketin tek başına koşamadığı bütün yolun (açılıştan indirmeye, silmeye ve temizliğe) gerçek düğümde birer kez
  sınanması.

### Dalga 0'ın durumu
- `m4-contracts` birleşti (2026-12-05; yazıldı, bağımsız okundu, düzeltildi, sonra liderin kararları için bir tur):
  sözleşme dondu, düzey 3'te kalır. `m4-files-store` da birleşti (aynı sırayla; liderin turu imzalı bildirimler için
  tabloyu, modülün sunucuya bağlanmasını, tarama işinin kendi bayatlık kuralı için iş kuyruğuna eki ve dalga 1'in beş dosya
  paketinin paylaştığı dikişleri getirdi: tamamlamadan sonraki iş, sonucun yazılması, sonucun yayını). **Dalga 0 bitti:**
  `main` bütün olarak doğrulandı (2026-12-05 21:29Z: istemci denetimleri, bütçeler 34,82 / 35 ve 248,07 / 250 kB, web
  uçtan uca 37 akış, sunucu derlemesi 0 uyarı, 1.716 .NET testi geçti, kalan yok). Dalga 1'in dokuz paketi yazılıyor;
  `m4-level4` hepsi birleşince gelir.
- Plan dışı bir onarım birleşti (`m4-validate-cert`, 2026-12-05): geliştirme makinesindeki geliştirme sertifikasının süresi
  dolunca bir test kaldı ve gerçek bir kusuru gösterdi: küme düğümü dinleyicilerini her komutta, denetimden önce
  bağlıyordu; kullanılabilir sunucu sertifikası olmayan düğümde `config validate` ayarı adlandırmak yerine yığın iziyle
  çıkıyordu. Artık `serve`, `config validate` ve `doctor` aynı iletiyle ayarı adlandırır. Sonraki paketler için kural: düğüm
  başlatan her yer önce denetimi, sonra bağlamayı çağırır; hiçbir seçenek geri çağrısı sertifika çözmez.
- M7'nin izleme listesine: güncelleme bildirimine bitiş zamanı (T5); testlerin ve ürünün PFX'i makine anahtar deposuyla
  yüklemesi (yarıda ölen bir test anahtar kabı bırakabilir).
  Arama (2026-12-06): gövdelerin de birleştiricilerden kesilmesi (iki tarafta tek kural; o zaman adın ek biçimleri
  gereksizleşir; dizin biçimi ve ölçüm ister); bir adın ek biçimlerine sözcük bütçesi (kötü niyetli ad 1.800 sözcüğe
  kadar çıkabiliyor). Teslim: yeniden oynatma ve gelen çerçeve yolları yeniden eşitleme çerçevesini kuyruğun onu alıp
  almadığına bakmadan sayıyor (belgede yazılı).
- `m4-desktop-spike`'ın A bölümü bitti (2026-12-05; yazıldı, bağımsız okundu, bir kez düzeltildi; `docs/spike-desktop.md`):
  T1, T3, T7 ve T18 durur, T1 ve T5 yukarıdaki kurallarla; T2 ve T4 burada gösterilemedi (B bölümü: laboratuvar ya da CI).
  İlk sayılar (tanı amaçlı, pilot sürerken): ılık açılış ortancası 0,87 ve 0,95 sn (sınır 1,0; bazı koşularda gezinmenin
  başı ile ilk yanıt arasında nedeni bulunmamış ~0,95 sn'lik bir bekleme var, `m4-desktop-shell` bulur); bellek, çalışma
  kümesi toplamıyla 424 MB, özel baytla 292 MB. **Liderin kararı:** plan-v1'in "RSS ≤ 300 MB" satırı süreçlerin paylaştığı
  sayfaları her süreçte yeniden sayan toplamla değil, Görev Yöneticisi'nin uygulama için gösterdiği sayıyla (özel çalışma
  kümelerinin toplamı) yargılanır; üç sayı da kayda girer. Bu, sayı görüldükten sonra verilmiş bir tanım kararıdır ve
  sahibe öyle bildirildi; satırın payı dardır, ölçüm pilot bittikten sonra yinelenir.
- `m4-files-spike` bitti (2026-12-05; yazıldı, bağımsız okundu, bir kez düzeltildi): sonuçları T8, T10 ve T13'e işlendi.
  Laboratuvara kalanlar: SMB/DFS ayakları (çöken düğümün kalıcı tutamaçları yerine almayı ne kadar bekletir, seyrek dosya,
  boşaltmanın bedeli, paylaşım üzerinde eşleme), 128 MiB eşiğinin sınama metniyle doğrulanması, tek TLS HTTP/2 bağlantısı
  üzerinden on yüklemenin hızı (Kestrel'in pencere varsayılanları ölçülmeden değişmez).

### Sıra, paralellik ve makine
Dalga 0'ın paketleri paraleldir; `m4-desktop-spike`'ın A bölümünün kararı gelmeden masaüstü paketleri, `m4-contracts`
birleşmeden dalga 1 kesilmez. Ön çalışmanın B bölümü K1 ya da K2b'ye bağlıdır; T5 ve bildirim o bölüm görülmeden "gösterildi"
sayılmaz. Bu makinede pilot 2026-12-10'a kadar sürer: kod ve test paketleri onunla birlikte çalışır, yük ölçümleri yük
bayrağıyla ve pilot bittikten sonra alınır; laboratuvar pencereleri ölçüm koşularıyla çakıştırılmaz (aynı bellek). Bu
makineye MSI ve hizmet kurulmaz (K13 başka demedikçe); derlenmiş kabuk kurulmadan çalıştırılabilir. Paket bağımlılıkları
(NuGet, npm, Rust paketleri) her zamanki gibi indirilir; açık dizinlere ve belge sitelerine giden istekler proje ya da sahibi
hakkında bir şey taşımaz.

## 5. İncelemecinin bakacağı noktalar
- **Sözleşme**: dondurulmuş akışlar bayt bayt aynı mı; düzey 3 istemci düzey 4 sunucuyla bozulmadan çalışıyor mu; boş gövde
  kuralı yalnız `FILE` türünde mi gevşiyor; yinelenen gönderim "ek zaten bağlı" hatası alıyor mu.
- **Yetki**: indirme, önizleme ve üstveri için üyelik, görünürlük sınırı ve silinmişlik her yolda; başkasının yüklemesini
  bağlama; zararlı, taranamayan ve taranmamış dosyanın her yolu; küçük resmi taranmamış önizleme.
- **Yükleme**: aynı parçanın iki kez ve sırasız gelişi; iki düğüm arasında sürdürme; tamamlamanın yarıda kalması ve
  yinelenmesi; payda yarım dosya ve SQL'de yetim satır; dosya adından yol üretilmemesi.
- **Tarama**: sonucun gönderimle yarışı (kilit sırası); silinmiş mesaja `rev`; yalnız `worker` taşıyan düğümde yayın; ölen
  işçi ve ölü kutusu; sağlayıcı yokken "temiz".
- **Sıcak yol**: dört okuma ve gönderim ölçülmeden değişmiş mi; büyük gövdeler iş parçacığı havuzunu ve belleği tutuyor mu.
- **Masaüstü**: köprü yalnız `PublicUrl` kökenine mi açık ve kimlik sağlayıcısının sayfasına kapalı mı; köprüde dosya sistemi
  ya da komut var mı; imzasız, yanlış imzalı ya da eski paket kurulabiliyor mu; doğrulanan dosya ile kurulan dosya aynı mı.
- **Boyut**: ilk yük ve çekirdek bütçeleri; tembel parçaların sayısal bütçesi.
- **Açık depo**: imza anahtarı, sertifika, laboratuvar adı, yerel yol yok.

## 6. Ölçüm kuralları (M3 §6'ya ve M3 kaydının 8. bölümüne ek)
- Düzenek M3'ün mesajlaşma düzeneğidir (K9); veritabanı dosyaları ikinci diskte kalır; geçerlilik kuralları M3 kaydının
  8.1'indeki gibidir (yabancı süreç kuralı evre başına, diskin tek yönlü kuralı, üretecin doygunluğu, kayıt dışı ilk koşu).
- Yükleme yükü: yük aracına eklenen kip, LAN hızında on eşzamanlı 100 MB yükleme ve saniyede beş dosya mesajı; ölçülen düğüm
  `api,worker`'dır ve tarayıcı her dosyayı gerçekteki gibi tek arabelleğe okur; pay ölçümde yerel bir klasördür, gerçek SMB
  payı laboratuvardadır ve öyle yazılır.
- Kesinti tatbikatı: kesinti, istemcinin bütün trafiğinin geçtiği sınama proxy'sinin (T17) bağlantıları kesmesidir;
  tarayıcıda da masaüstünde de aynı araç (istemci sürecine verilen proxy; loopback istisnası kaldırılır). DevTools'un
  çevrimdışı kipi kullanılmaz: `fetch`'i keser ama açık WebSocket'i açık bırakır. Her koşunun gönderilen baytı, parça
  sayıları ve SHA-256 karşılaştırması kayda girer.
- Masaüstü bütçeleri: açılış, sürecin başlamasından ilk mesaj satırının boyanmasına; bellek, uygulamanın süreç ağacının
  özel çalışma kümelerinin toplamı (çalışma kümesi toplamı ve özel bayt yanında yazılır); makinenin işlemci sayısı, belleği
  ve çizim kipi yazılır.

## 7. Maliyet tahmini
Yirmi iki planlı paket, üç isteğe bağlı paket ve iki kanıt paketi. M3'ün dersi: 29 paket planlandı, 2026-11-30 ile
2026-12-04 arasında yüze yakın dal birleşti; fazlasının çoğu düzeltme ve izleme paketiydi. Aynı oranla M4'te 60–80 dal beklenir.
Süre iki ile üç
haftadır ve laboratuvar pencerelerine bağlıdır; M4'te M3'ten fazla yeni zemin vardır (Rust kabuk, masaüstü paketi,
güncelleyici, laboratuvar).

## 8. Riskler (önem sırasıyla)
1. **T1 çürüyebilir** (uzak kökenden köprü, CSP, yönlendirme). Karşı önlem: ilk iş ön çalışmanın A bölümüdür; yedek yol
   yazılıdır ve kapsamı büyütür.
2. **Kurulum isteyen kanıtın yeri yok kalabilir**: K1 hayır ve K2b makinesiz olursa 5. ve 6. satırlar ve ön çalışmanın B
   bölümü gösterilemez. Karşı önlem: K1 ve K2 ilk sorulardır; her satırın sapma biçimi yazılıdır; K13 son yoldur.
3. **Laboratuvar belleği**: yeni makineler ölçümle ve pilotla aynı belleği paylaşır. Karşı önlem: pencereler ölçümle
   çakıştırılmaz; M3'ün arama düzeneği kapanışta silinir.
4. **CI'ın hiç koşmamış olması**: masaüstü işi doğrulanmamış bir tabana eklenir. Karşı önlem: gönderimden sonraki ilk koşunun
   bulguları M4'ün ilk işidir.
5. **Rust ve Tauri deneyimi yok.** Karşı önlem: kabuk incedir; güncelleyici ve köprü küçük, kendi kodumuzdur; en riskli
   olgular önce denenir.
6. **Tarama sessizce "temiz" diyebilir** (sağlayıcı yok ya da ikili veriyi taramıyor). Karşı önlem: kriter 3'ün sınama metni,
   K5'in varsayılanı, laboratuvarda gerçek tarama.
7. **Tarama sonucunun yayını ve gönderimle yarışı**: yanlış kurulursa mesaj "taranıyor"da kalır. Karşı önlem: T10'un kilit
   sırası ve yayın kuralı; inceleme noktası; iki rol düzeninde test.
8. **Yüklemeler ve tarama arabellekleri sıcak yolu yavaşlatabilir.** Karşı önlem: kriter 8; gerekirse yükleme ve tarama
   eşzamanlılığına düğüm başına sınır.
9. **Bütçeler dolu** (çekirdek 0,18 kB, ilk yük 1,93 kB boş); ilk yüke bırakma koruması da girmek zorunda. Karşı önlem: T12.
10. **Depolama yükseltmesi geri dönüşü zorlaştırır.** Karşı önlem: T12'nin daha yeni depo kuralı ve işletim notu; pilot
    düğümü `m4-level4` ile tek adımda yükseltilir.
11. **İstemcinin ürettiği küçük resim** yanıltıcı olabilir (K12). Karşı önlem: ad ve tür her zaman görünür; küçük resim de
    taranır; indirilen, taranmış dosyanın kendisidir.
12. **Lisans**: Rust paketleri bildirim üreticisinin dışındadır. Karşı önlem: `m4-notices`, ilk masaüstü MSI'ından önce.
