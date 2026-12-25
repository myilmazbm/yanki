# M5 Aramalar + Toplantılar + Push — iş paketi planı

Durum: **onaylandı (2026-12-14).** Sahip §2'deki on kararı önerildiği gibi kabul etti ("Öneriler kabul"); yanıtın okunuşu
§2'nin sonundadır. **Dalga 0 aynı gün tamamlandı ve dalga 1 başladı** (§4'ün sonundaki durum bölümü). Lider yazdı;
altı okuyucunun bugünkü kod, belgeler ve üreticilerin kendi sayfaları üzerine çıkardığı haritaya dayanır. Taslağı beş okuyucu
koda, ürün planına ve üreticilerin belgelerine karşı inceledi: 68 bulgu (dokuzu yüksek önemde); kanıtıyla gösterilenler bu
metne işlendi, belgelerin karara bağlamadığı olgular ön çalışmaların sınama listesine girdi (§4, dalga 0). M4 kapandı
(`docs/m4-plan.md`, "M4 KAPANDI"). Kapsamın kaynağı `docs/plan-v1.md` §3.9, §3.10, §4.2, §4.3, §4.5, §5–§7, §10, §11 ve §9'un
M5 satırıdır; bu belge onu bugünkü koda göre paketlere böler ve plan-v1'den ayrıldığı yerleri adıyla söyler. Uygulama
ayrıntısı tasarlanmaz: her paket hedefi, kısıtı ve doğrulamayı alır; yöntemi yazan seçer.

## 0. Plan yazılırken elimizde ne vardı (koddan ve üretici sayfalarından; 2026-12-14)

Bu tablo planın yazıldığı günün fotoğrafıdır ve güncellenmez; bugünkü durum §4'ün durum bölümlerine yazılır.

| Alan | Durum | Kaynak |
|---|---|---|
| Sunucuda medya | `Yanki.Media` boş projedir (yalnız proje dosyası). İkilide LiveKit'e dair hiçbir şey yok: ters vekil yok (YARP paketi yok), belirteç üretimi, oda çağrıları, webhook ucu, `yanki doctor` satırı, hazır olma denetimi yok | `server/src/Yanki.Media`, `server/Directory.Packages.props` |
| Sunucuda push | `Yanki.Push` boş projedir. `push-relay` rolü yalnız addır: ayrıştırılır, hiçbir şey başlatmaz. Her rol SQL bağlantısı ister, `/readyz` SQL'e bakar ve her düğüm kendini SQL'e yazar; rol bugünkü haliyle SQL'siz bir DMZ makinesinde çalışamaz. Küme dinleyicisi yalnız `api` ve `search` düğümlerinde açılır ve tek bir izin listesi oradaki her hizmete (yayın, arama) kapı açar | `NodeRole.cs`, `HostingPlan.cs`, `MeshPeerCertificatePolicy.cs`, `docs/cluster.md` |
| Şema | `calls`, `call_participants` ve `devices` ilk göçten beri vardır; okuyan ya da yazan kod yoktur (`devices` satırı hiç yazılmaz, oturumun cihaz kimliği boştur). `push_token` tek dizedir, bir web push aboneliğini tutamaz. Arama durumları sonuçlarla karışıktır ve "iptal" yoktur; aramada medya düğümü, oda kimliği, sürüm, toplantı alanları yoktur | `Yanki.Core/Domain/Calls.cs`, `Identity.cs`, `Enums.cs`, `docs/data-model.md` |
| Tel sözleşmesi | `MESSAGE_KIND_CALL = 3` ayrılmıştır, üreten yoktur; düzey 4 istemci onu "desteklenmeyen mesaj" olarak gösterir. Arama ya da push için çerçeve, uç ya da akış yoktur; `docs/protocol.md` aramalardan söz etmez. Özellik düzeyi 4'tür; `frames.proto` ve OpenAPI belgesi v1 kilidindedir | `api/proto`, `api/fixtures/v1.lock.json`, `NodeFeatureLevel.cs` |
| Gerçek zamanlı yol | Kişiye yönelik ipucu yayını vardır (`EVENT_KIND_USER_HINT`): listelenen kişilerin her `api` düğümündeki her bağlantısına tek kodlanmış çerçeve gider. İpuçları yeniden oynatılmaz; küme bağlantısı kopunca yakalama yalnız mesajları onarır. Giden kuyruk taşınca kalıcı ipucu konuşması için yeniden eşitleme isteğine döner, geçici ipucu düşer. Yayına yalnız `api` düğümleri katılır. İş kuyruğunda yinelenen iş yoktur; boşta yoklama bir saniyedir | `mesh.proto`, `LocalDelivery.cs`, `OutboundQueue.cs`, `CatchUpRunner.cs`, `docs/protocol.md` |
| Mesaj yazma yolu ve durum | Yalnız metin ve dosya mesajı yazılır; yazma gönderenin üyeliğini aynı deyimde kanıtlar; sistem ya da arama mesajı yazan yol yoktur. Durum (çevrimiçi / çevrimdışı) `api` düğümlerinin belleğindedir: `worker` düğümü kimin çevrimiçi olduğunu bilemez; eski istemci bilmediği bir durum değerini çevrimdışı okur | `SqlChatMessageWriter.cs`, `PresenceDirectory.cs`, `clients/packages/core` |
| İstemci çekirdeği ve web | Arama kodu, medya kitaplığı, `getUserMedia` / `getDisplayMedia` çağrısı ve hizmet işçisi yoktur. Motoru ve WebSocket'i tarayıcı profilinde tek sekme taşır (etkin sekme kilidi); bilinmeyen çerçeve gövdesi sessizce yok sayılır. Çerçeve tanımları ilk yükün içindedir: sözleşmeye eklenen her ileti ilk yükü büyütür. İçerik güvenlik politikasında bağlantı yalnız kendi kökenine açıktır; izin politikası kamera, mikrofon ve ekran yakalamayı kendi kökeninde serbest bırakır. Çekirdek 35,60 / 36 kB, ilk yük 247,08 / 250 kB (`66a64553` doğrulaması). Uçtan uca akışlar kurulu Edge ile koşar | `clients/packages/core`, `clients/packages/protocol`, `clients/apps/web`, `SecurityHeaders.cs` |
| Masaüstü kabuğu | Tauri 2.13.0, `webview2-com` 0.39.1. İzin isteğinde sabitlenen köken dışını ve bildirimi reddeder; kamera ve mikrofonu WebView2'nin kendi sorusuna bırakır; ekran yakalamanın başlamasını dinlemez. Bildirimi eylemsizdir (aksiyonlu bildirim M4'te M5'e bırakıldı) ve sınama derlemesi bildirimi göstermez, kaydeder. Güncelleyici, sayfa "elimde iş var" dediği sürece (en çok dört saat) yeniden başlatmaz; arama bunu bugün bildirmez. Tepsiden Çıkış, ikinci başlatmanın `--quit`'i ve bir kurucunun kapatma isteği sormadan kapatır | `clients/apps/desktop/src-tauri` (`webview.rs`, `bridge.rs`, `update/rules.rs`, `ui.rs`, `seams.rs`), `docs/m4-plan.md` 1.2 |
| LiveKit kurulumu | `deploy/livekit` betikleri 1.13.11'e sabitlidir ve TURN/TLS'i 5349'da kurar. M0'ın ön çalışması Windows hizmeti olarak kurulumu, temiz durdurmayı, hesap değişimini ve küçük bir yükü gösterdi; **yük ölçümü hiç koşmadı** (belgenin 4. bölümü boştur) ve "Windows'ta kal ya da Hyper-V cihazı" kararı verilmedi. Şablonda webhook bloğu kapalıdır; Hyper-V yedeği yarımdır | `deploy/livekit`, `docs/livekit-windows-spike.md`, `docs/operations.md` |
| Üreticilerin belgeleri (okuyucular, 2026-12-14) | LiveKit 1.14.0 2026-12-10'da çıktı (güvenlik sürümü; kıran değişikliklerle). Windows derlenen ama üretim için belgelenmeyen bir hedeftir. Redis yokken her düğüm tek başınadır ve oda tek düğümde yaşar. Webhook teslimi garantili değildir. Belirteçte yazılmayan izin verilmiş sayılır; süre yalnız ilk bağlantıda denetlenir; sunucu bağlı istemcinin belirtecini kendiliğinden yeniler ve kendi kurulumumuzda çıkarılanın belirtecini iptal etmez. Bir odada aynı kimlikle tek bağlantı olur. TURN/TLS 443 kapısını ve güvenilen bir yetkiliden sertifika ister. İstemci kitaplığı belirteci bağlantı adresinin sorgusunda taşır. WebView2'de web push yoktur ve ekran seçicisini değiştiren bir API yoktur. Tarayıcının push'u tarayıcı üreticisinin hizmetinden geçer (Edge'de Microsoft'un, Chrome'da Google'ın) | üreticilerin sayfaları; adresleri hazırlık ve inceleme kayıtlarında |
| Ölçüm ve CI | Medya yolunu sınayan hiçbir şey yoktur; yük araçları medyayı bilmez. M3 ve M4'ün mesajlaşma ölçüm düzeneği M4'ün kapanışında silindi (K9): M5 kendi düzeneğini tohumlar. CI'da Windows koşucusu, LocalDB, Edge ve Playwright vardır | `docs/load-tools.md`, `.github/workflows`, `docs/m4-plan.md` |
| Devredenler | Spike A'nın yük ölçümü ve kararı (M0'ın açık çıkış satırı; M0 kapanışı "gerçek sunucu donanımında, M5'ten önce" demişti); gerçek kişilerle pilot (M3'ten beri K10); M4'ün iki adlı sapması (standart kullanıcının kurulumu ve güncellemesi; kişinin oturumuna bağlı masaüstü davranışları); aksiyonlu bildirim, genel kısayol, boşta algılama; admin panelinin medya ekranları (M3 K10); uzun metnin dosyaya çevrilmesi (M2 K10) | `docs/plan-v1.md` §9, `docs/m3-plan.md`, `docs/m4-plan.md` |

## 1. Kapsam

### 1.1 M5'te yapılır
- **Aramalar, sunucu**: arama durum makinesi ve kayıtları (başlat, çaldır, kabul, ret, iptal, zaman aşımı, bitir); her
  cihazda çalma ve "başka cihazda yanıtlandı"; kaybolan iletinin sunucuda ve istemcide onarımı; LiveKit bütünleşmesi (oda,
  belirteç, webhook, katılımcı mutabakatı); medya düğümü kaydı ve seçimi; sinyalleşmenin ikili üzerinden geçmesi; konuşmada
  süren aramanın görünmesi, biten aramanın kartı ve cevapsız arama; `yanki doctor` ve hazır olma satırları; admin panelinde
  medya düğümleri, odalar ve katılımcılar.
- **Toplantılar**: bir konuşmada ya da bağlantıyla başlatılan çok kişili oda; ızgara ve konuşmacı görünümü; ekran paylaşımı
  (tarayıcı ve WebView2); toplantı sahibi denetimleri (sustur, çıkar, herkes için bitir); webinar kipi (izleyici yayınlayamaz).
- **İstemci**: çekirdekte ayrı arama modülü; web'de zil, arama penceresi, katılmadan önce aygıt denetimi ve aygıt seçimi,
  toplantı görünümleri, var olan ekranlardaki arama yüzeyleri (başlat düğmeleri, süren arama bandı, arama kartı); iki dil;
  klavyeyle kullanım. Masaüstünde kamera, mikrofon ve ekran yakalama izinleri, eylemli zil bildirimi (Yanıtla / Reddet),
  arama sürerken güncellemenin ve çıkışın davranışı.
- **Push**: cihaz ve abonelik kaydı; sunucuda bildirim kuralı (kime, ne için, ne zaman push gider); DMZ'de çalışan
  aktarıcı (`push-relay`) ve iç düğümlerden ona giden güvenli yol; web push gönderimi ve tarayıcıda yalnız push'a bakan hizmet
  işçisi. Push kurulumda kapalı gelir (K4).
- **M0'dan devreden**: LiveKit'in 1.14.0 ile yeniden kabulü; Spike A'nın yük ölçümü ve "Windows'ta kal" kararı (K1).
- **M4'ten devreden masaüstü işi**: aksiyonlu bildirim (zil için zorunlu; bildirimden yanıt isteğe bağlı paket).
- **Kanıt**: arama kurulum süresi, art arda yüz arama, toplantı ve masaüstü belleği, kısıtlı ağdan katılım, sıcak yolun
  aramalar altında ölçümü, kurtarma tatbikatları; kayıt `docs/m5-measurements.md`.

### 1.2 M5'te yapılmaz
- Mobil uygulama ve mobil push'un kendisi (M6): APNs ve FCM göndericileri, Apple ve Google hesapları, VoIP push. Aktarıcının
  ileti biçimi M6'yı engellemeyecek biçimde kurulur (T15); hesap açılmaz.
- Lobi ve misafir (kurum dışı) katılımcı: plan-v1 §9 bunları v1.1'e koyar; §3.9'un "lobi backend tarafında" cümlesi o güne
  kalır. Toplantıya yalnız oturum açmış kullanıcı katılır (K9).
- Takvim, zamanlanmış toplantı daveti, Outlook eklentisi (K9); kayıt (Egress), transkripsiyon, SIP, uçtan uca şifreleme
  (plan-v1: v1'de kapalı), arka plan bulanıklığı, gürültü bastırma eklentisi, el kaldırma ve tepkiler, ara odalar.
- Aynı kişinin bir aramada iki cihazla bulunması: ikinci cihazdan katılmak aramayı o cihaza taşır (T5). Ayrı arama
  penceresi ve birden çok sekmede arama da yoktur: arama, motoru taşıyan sekmede yaşar (K5). Çok sekmeli motor M7'dir.
- "Aramada" durumunun kişilerin yanında gösterilmesi: isteğe bağlı pakettir (§4, dalga 2). Durum yolunu ve küme sözleşmesini
  değiştirir, çekirdeğin dolu bütçesine girer ve durumun kurumdaki herkese görünmesi sahibin kararıdır; M5'in satırı onu istemez.
- Admin panelinde arama kalitesi (gecikme, titreşim, kayıp) ve TURN kullanımı (plan-v1 §4.5): istemcinin kalite bildirmesini
  ister; M7'nin sertleştirmesine. Gecelik `lk load-test` (otuz paralel oda), aramalar için ağ bozulma matrisi, katılım
  başarısının (≥ %99,5) ölçekte ölçümü, iki gerçek medya düğümüyle düğüm öldürme tatbikatı ve 50k kapasite yükü de M7'dir;
  M5 yeniden yerleştirmeyi yazar ve sahte düğümle sınar (T6).
- Federasyon (v1.1): oda adı ve kimlik biçimi onu engellemeyecek biçimde seçilir (T5).
- Genel kısayol ve boşta algılama: isteğe bağlı paketlerdir; kararı dalga 2 başında lider verir.
- Üretim imza sertifikası (M4 K3; M7'nin sürüm adayından önce). Spike B (iki orman; sahibin donanımına bağlı).

### 1.3 Çıkış kriterinin açık yazımı
plan-v1 §9'un M5 satırı dört cümledir: "1:1 kurulum <2 s; 100 sıralı arama 0 hata; 25 katılımcılı toplantı bellek tavanında;
UDP kapalı istemci TURN/TLS ile <3 s katılır". Ölçülebilir yazımı (her satırda kanıtın nerede üretildiği yazılıdır):

1. **Sözleşme**: M2, M3 ve M4 akışları dosyaları değişmeden iki koşucuda geçer. M5'in akışları eklenir ve dalga 1'in
   sonunda düzey 5 ile dondurulur: çaldırma ve kabul, ret, iptal, zaman aşımı; başka cihazda yanıtlanınca çalmanın durması;
   yeniden bağlanan istemcinin çalan aramayı geri alması; üye olmayanın 404 alması; konuşmada süren aramanın görünmesi ve
   geçmişte arama kartı; toplantıya katılım ve webinar izleyicisinin belirteci; cihaz ve abonelik kaydı, oturum iptalinde
   aboneliğin silinmesi (yerel koşu ve CI).
2. **1:1 kurulum**: kabul isteğinin gönderilmesinden iki yanda ilk çözülen ses ve görüntü karesine kadar geçen süre p95 < 2 sn
   (plan-v1 §6: ilk medya p95 < 2 sn). Ürünün yolundan (ikilinin vekili üzerinden sinyalleşme, UDP medya), yerel ağda; web–web
   ve masaüstü–web çiftlerinde, §6'daki kurallarla. Davetin gönderilmesinden karşı cihazda çalmaya kadar geçen süre de aynı
   koşularda yazılır (ölçüm düzeneği; iki makineyle laboratuvar).
3. **Art arda yüz arama, sıfır hata**: gerçek tarayıcılar ve gerçek medya sunucusuyla yüz tam döngü (çaldır, kabul, iki yönde
   en az beş saniye medya, kapat); yüz katılımın yüzü başarılıdır; hiçbirinde hata, asılı kalan çalma, kapanmayan oda ya da
   yetim katılımcı kalmaz. Bir kez web–web, bir kez masaüstü–web (ölçüm düzeneği).
4. **Doğruluk yayına dayanmaz**: (a) çalarken on saniye bağlantısı kopan istemci döndüğünde aramayı (ya da bittiğini)
   görür; (b) bir cihazda kabul, bağlı öteki cihazlarda çalmayı bir saniye içinde durdurur; hiçbir cihaz sunucunun verdiği
   sürenin iki saniye ötesinde çalmaz; (c) kaybolan bir webhook aramayı asılı bırakmaz: mutabakat 60 saniye içinde kapatır;
   (d) çalma sırasında aramayı yayımlayan `api` düğümü ölünce ya da düğümler arası bağlantı kopunca, bağlantısı ayakta kalan
   karşı taraf yine çalar (on saniye içinde); (e) arama sürerken `api` düğümünün yeniden başlaması medyayı kesmez
   (sinyalleşme yeniden bağlanır). Bütünleştirme testleri, akışlar ve bir tatbikat koşusu (ölçüm düzeneği).
5. **Toplantı**: 25 katılımcılı toplantıda ızgara ve konuşmacı görünümü, ekran paylaşımı (tarayıcıdan ve masaüstünden) ve
   toplantı sahibi denetimleri çalışır (ölçüm düzeneği, 6. satırın yapay katılımcılarıyla). Webinar izleyicisinin yayını
   gerçek LiveKit'te reddedilir (yalnız arayüzde değil). Çıkarılan katılımcı, elindeki son belirteçle geri dönmeyi denediğinde
   en geç otuz saniye içinde yeniden çıkarılır ve bizden yeni belirteç alamaz (gerçek LiveKit'e karşı akış).
6. **Masaüstü belleği**: 25 katılımcılı toplantıda masaüstü uygulamasının belleği, ürünün sunduğu her görünümde 600 MB'ı
   geçmez (plan-v1 §6; ölçüm M4'ün yöntemiyle). Izgara aynı anda en az dokuz görüntü gösterir; sınır bu ölçümle seçilir (T9)
   ve dokuzun altına inmesi gerekirse satır karşılanmış sayılmaz, sahibe adıyla götürülür.
7. **Kısıtlı ağ**: medya düğümüne yalnız TURN/TLS kapısından (TCP 443) ulaşabilen ve UDP'si kapalı bir istemci 3 sn'den kısa
   sürede katılır; seçilen yolun TURN/TLS olduğu tarayıcının istatistiğinden yazılır. Yalnız UDP'si kapalı istemcinin ne
   yaptığı (ICE/TCP) ayrıca ölçülür (laboratuvar; K2; kısıtlamanın tam biçimi §6'da).
8. **Masaüstü davranışı**: gelen arama pencereyi öne zorlamadan, Yanıtla ve Reddet düğmeli bildirimle çalar; kamera ve
   mikrofon izni K6'daki gibi işler; ekran paylaşımı WebView2'nin seçicisiyle çalışır; güncelleme arama sürerken yeniden
   başlatmaz; çıkış K7'deki gibi davranır. CI senaryoları sayfadan bildirime giden yolu kayıtlı dikişle gösterir; gerçek
   bildirimin görünmesi ve düğmelerinin çalışması ön çalışmanın bulduğu yerde (CI koşucusunun etkileşimli oturumu) ya da
   pilotta gösterilir; gösterilemezse adlı sapmadır.
9. **Sıcak yol korunur**: M3 madde 3'ün mesajlaşma yükü, saniyede beş arama kurulurken ve yüz arama sürerken tutar
   (send→ack p99 < 30 ms, fan-out p99 < 150 ms). Aramaların değiştirdiği her okuma önce/sonra ölçülür: bağlantı açılışındaki
   kurtarma okuması yeniden bağlanma dalgasında ve arama kartının yazılması. Giden kuyruğun ve durum yolunun kodu değişmez;
   değişirse bu satıra girer.
10. **Push**: (a) sahte push hizmetiyle, `api` ve `worker` ayrı düğümlerdeyken: kural doğru işler (bağlantısı açık cihaza,
    sessize alınmış konuşmaya ve kayıtsız cihaza push gitmez; yeni mesaj ve cevapsız arama gider; mesajın yazılmasından
    aktarıcıya isteğe p95 < 5 sn); aktarıcı izinli listenin dışındaki adresi reddeder, anahtar ve kullanıcı verisi tutmaz,
    SQL'siz başlar; push kapalıyken `yanki.exe` dışarı istek atmaz ve web uygulaması abone olmaz. (b) Laboratuvarda web push
    Edge'de uçtan uca görülür (K4 çıkışa izin verirse; vermezse adlı sapma).
11. **Web**: arama ve toplantı akışları gerçek düğüme ve gerçek medya sunucusuna karşı, sahte aygıtlarla uçtan uca çalışır;
    yanıtlama ve arama denetimleri yalnız klavyeyle yapılabilir; iki dil eksiksizdir; ilk yük ≤ 250 kB kapı olarak kalır
    (sözleşmenin büyümesi dahil); tembel medya parçasının sayısal bütçesi konur ve tutulur.
12. **İşletim**: `yanki doctor` medya düğümünü denetler. Sağlıklı medya düğümü kalmayınca `api` düğümü hazır kalır (bozulmuş
    durum, 200) ve aramalar 503 verir: medyanın kesintisi sohbetin kesintisi olmaz. `docs/operations.md` medya düğümünün
    kurulumunu, anahtarları ve değişimini, TURN sertifikasını (ad, yetkili, yenileme), kapıları, ikinci düğümü, tek sunuculu
    kurulumda ikinci adres gereğini, aktarıcının DMZ kurulumunu ve çıkış adreslerini, Windows'un kamera ve mikrofon gizlilik
    ayarlarını, zil bildiriminin "Rahatsız etmeyin" altındaki davranışını, Edge'in uyuyan sekmelerini, BT'nin ittiği
    güncellemenin aramayı kestiğini ve ses için DSCP önerisini anlatır. **M0'ın açık satırı**: Spike A koşar ve karar yazılır;
    satır ancak gerçek sunucu donanımındaki koşuyla kapanır, laboratuvar koşusuyla kapanırsa adlı sapmadır (K1).
13. **Devredenler**: gerçek kişilerle pilot aramalarla yapılır (K10); M4'ün iki adlı sapması orada gösterilir. Pilot
    yapılamazsa her biri sahibin kararıyla, adıyla taşınır.
14. **Kayıt**: her sayı `docs/m5-measurements.md`'de ölçüm koşullarıyla durur; kapanış bağımsız okuyuculara depodaki kanıta
    karşı denetletilir.

## 2. Sahibin kararları (her birinde önerim yazılı)

- **K1. LiveKit'in yükü nerede ölçülsün (Spike A)?** M0'ı kapatırken koşulunuz şuydu: ölçüm gerçek sunucu donanımında ve
  M5'ten önce yapılır. Belgedeki profil 16 çekirdekli, 32 GB'lık, 10 GbE'li bir sunucu, ayrı bir yük üreteci ve UDP'si kapalı
  bir istemcidir. Böyle bir makine bugün yok. **Önerim bu koşulu değiştirir**, o yüzden açık yazıyorum: ölçümü şimdi
  laboratuvarda, sizin ayıracağınız en büyük sanal makinede yapalım ve M5'in kodu onu beklemesin. Laboratuvar bu
  geliştirme makinesinin üstünde çalıştığı için o ölçüm işlemciyi ve ağı yük üreteciyle paylaşır: "çalışıyor mu, nerede
  zorlanıyor" sorusunu yanıtlar, "bir sunucu kaç toplantı taşır" sorusunu yanıtlamaz. "Windows'ta kal" kararı o yüzden geçici
  olur; gerçek donanımdaki ölçüm M7'den önce yapılır ve M5 bu konuda adlı sapmayla kapanır. Ölçüm kötü çıkarsa yedek yol
  (Hyper-V üstünde Linux medya cihazı) "yalnız Windows Server" kararınıza dokunur; o durumda size ayrıca gelirim.
- **K2. Laboratuvarın M5'te kullanımı.** M4'teki üç makine ve aynı özen. Yeni olanlar: (a) sınama düğümünde (ya da sizin
  ayıracağınız bir makinede) LiveKit hizmeti kurulur ve iş bitince kaldırılır; (b) TURN'ün 443'te dinlemesi için o makineye
  ikinci bir adres ya da ayrı bir makine gerekir; (c) TURN'ün sertifikasına istemcinin güvenmesi gerekir: M4'teki gibi betiğin
  ürettiği bir sınama kökünün koşu süresince istemcinin güvenilen köklerine eklenip kaldırılmasına izin; (d) kısıtlı ağ
  denemesi için istemciye koşu süresince giden trafik kuralı; (e) aktarıcı laboratuvarın bir makinesinde DMZ'nin yerine
  geçerek kurulur ve kaldırılır; (f) istemciler yine sunucu işletim sistemidir (adlı sapma). *Öneri: evet.* Makineye işlemci
  ya da adres vermek sizin işleminizdir; ben makine oluşturmam. M4'ten kalan iki soru da buradadır: Windows'un iki makineye
  eklediği dosya paylaşımı kuralları kaldırılsın mı (önerim: evet), ve yönetici olmayan kullanıcının kurulumunu göstermek için
  istemcide Windows Installer ilkesi bir koşu süresince gevşetilsin mi (önerim: hayır; bunu pilotta, gerçek bir istemci
  bilgisayarında gösterelim).
- **K3. LiveKit bu makinede de çalışsın mı?** Geliştirme döngüsü ve arama akışları için LiveKit'in resmî Windows ikilisi
  (ürünün üç parçasından biri) ve yük aracı, hizmet olarak kurulmadan, yalnız bu makinenin kendi içinde (loopback) çalışır;
  sürüm sabittir ve dosyanın özeti doğrulanır; güvenlik duvarı kuralı ve sistem ayarı değişmez. LiveKit'in ses ve görüntü
  kapılarını yalnız loopback'e bağlayabildiği üreticinin belgesinde yazmıyor; ön çalışma bunu dener ve **bağlanamıyorsa
  burada çalıştırılmaz**. *Öneri: evet.* Hayır denirse ya da bağlanamazsa medya akışları yalnız CI'da ve laboratuvarda
  koşar; iş yavaşlar.
- **K4. Push'un kapsamı ve dışarı çıkış.** Tarayıcı push'u her zaman tarayıcı üreticisinin internetteki hizmetinden geçer
  (Edge'de Microsoft, Chrome'da Google); interneti olmayan ağda çalışmaz ve Microsoft kendi hizmetinin vekil sunucu ardında
  çalışmayabileceğini söyler. Masaüstü uygulaması push'a ihtiyaç duymaz (bağlantısı açıktır, Windows bildirimi gösterir).
  Mobil push M6'dadır ve Apple ile Google hesapları ister. *Öneri:* M5'te aktarıcı, kural ve kayıt ile web push yazılsın,
  **kurulumda kapalı** gelsin; yönetici açarsa içeriksiz bildirim gider; hesap M6'dan önce açılmaz. Açıldığında dışarıya
  yalnız DMZ'deki aktarıcı çıksın (iç sunucuların doğrudan internete çıkması ayrı bir ayar olsun ve kapalı gelsin).
  Laboratuvarda bir kez uçtan uca görmek için aktarıcının `*.notify.windows.com`'a, istemcinin `*.wns.windows.com`'a
  çıkmasına izin gerekir; izin yoksa o adım adlı sapma olur.
- **K5. Tarayıcıda arama nerede çalar (bilgi; itirazınız yoksa böyle).** Tarayıcıda Yankı tek sekmede çalışır: arama yalnız
  açık bir Yankı sekmesi varken çalar ve o sekmede yaşar; ayrı arama penceresi M5'te yoktur. Edge kullanılmayan sekmeyi
  uyutursa o sekme de çalmaz (BT bunu ilkeyle önleyebilir; işletim belgesine yazılır). Bir kişi bir aramada tek cihazla
  bulunur; ikinci cihazdan katılmak aramayı oraya taşır. Sekme kapalıyken güvenilir çalan istemci masaüstü uygulamasıdır.
- **K6. Masaüstünde kamera ve mikrofon izni.** *Öneri:* masaüstü uygulaması kamera ve mikrofonu yalnız şirketin kendi Yankı
  sunucusuna, kullanıcıya her seferinde sormadan versin (Teams gibi); her veriliş günlüğe yazılsın; BT bunu ilkeyle
  kapatabilsin. Windows'un kendi gizlilik ayarı yine geçerlidir. Öteki yol uygulamanın içinde tarayıcı tarzı bir sorudur.
- **K7. Arama sırasında çıkış ve güncelleme.** *Öneri:* güncelleme arama sürerken uygulamayı yeniden başlatmasın (var olan
  dört saatlik üst sınırla: dört saati aşan kesintisiz bir aramada güncelleme daha fazla beklemez); tepsiden Çıkış arama
  sürerken bir kez sorsun ("Aramadasınız; ayrılıp çıkılsın mı?"). Windows oturumunu kapatma geciktirilmez. BT'nin uzaktan
  ittiği bir kurulum uygulamayı sormadan kapatır ve aramayı keser; BT'ye bunu mesai dışında yapması yazılır.
- **K8. Kimde çalar, arayan ne görür?** *Öneri:* birebir konuşmada ve küçük grupta (en çok sekiz kişi; ayar) herkesin
  cihazları çalsın; daha büyük grupta ve kanalda kimse çalmasın, konuşmanın üstünde "toplantı sürüyor, katıl" bandı görünsün.
  Aranan kişi başka bir aramadaysa zil çalmadan sessiz bir bildirim görsün; arayana "meşgul" denmesin, süre dolunca
  cevapsız arama düşsün.
- **K9. Toplantıların M5 kapsamı.** *Öneri:* toplantıya yalnız oturum açmış kullanıcılar katılsın: bir konuşmanın üyeleri ya
  da bağlantıyı bilen kurum kullanıcıları. Lobi ve misafir plan-v1'deki gibi v1.1'de; kayıt, takvim ve Outlook eklentisi
  M5'te yok. Outlook eklentisini 2026-12-13'te anmıştınız: M5'ten sonra ayrı küçük bir iş olarak mı istersiniz?
- **K10. Gerçek kişilerle pilot.** M3'ten beri taşınıyor. *Öneri:* M5'in sonunda, aramalarla birlikte, bir hafta; yeri ve
  kişileri sizindir. M4'ün iki adlı sapması (yönetici olmayan kullanıcının kurulumu, kişinin oturumundaki masaüstü
  davranışları) ve aramanın insan kulağıyla ve gözüyle kalitesi orada görülür. Pilot sunucusu tek makineyse kısıtlı ağdan
  katılım için ikinci bir adres ve sertifika ister; yoksa pilot yalnız açık ağda yapılır.

### Sahibin yanıtı (2026-12-14): "Öneriler kabul"
On kararın her biri yukarıda önerildiği gibi geçerlidir. Yanıtın okunuşu (liderin; yanıtın kapsamadığı yerler adıyla):

- **K1**: Spike A şimdi, laboratuvarda koşar; M5'in kodu onu beklemez. "Windows'ta kal" kararı geçicidir, gerçek sunucu
  donanımındaki ölçüm M7'den önce yapılır ve M5 bu konuda adlı sapmayla kapanır. Ölçülecek makineyi ve ona verilecek işlemci
  ile belleği sahip söyler (kendi işlemidir): `m5-livekit-qualify` sınama düğümünün bugünkü boyutuyla koşar, `m5-spike-a`
  sahibin ayıracağı boyutu bekler.
- **K2**: (a)–(f) evet. Adres vermek sahibin işlemidir; o yüzden önce sınama düğümünde 443'ün boş olup olmadığına bakılır
  (laboratuvarda ikili 8443'te dinler): boşsa ikinci adres istenmez, doluysa sahibe gidilir. Windows'un iki makineye eklediği
  dosya paylaşımı kuralları ilk laboratuvar girişinde, önce ve sonra alınan listelerle kaldırılır. Windows Installer ilkesi
  gevşetilmez: yönetici olmayan kullanıcının kurulumu pilotta, gerçek bir istemci bilgisayarında gösterilir.
- **K3**: evet, yazılan koşullarla (sabit sürüm, doğrulanmış özet, hizmet yok, yalnız loopback, güvenlik duvarı ve sistem
  ayarı değişmez); ses ve görüntü kapıları yalnız loopback'e bağlanamıyorsa LiveKit bu makinede çalıştırılmaz.
- **K4**: aktarıcı, kural, kayıt ve web push yazılır ve kurulumda kapalı gelir; hesap M6'dan önce açılmaz; açıldığında
  dışarıya yalnız aktarıcı çıkar. **Laboratuvardan push hizmetlerine çıkış bu yanıtla verilmiş sayılmaz** (öneri onu
  istememiş, gereğini söylemişti): `m5-lab` gününde ayrıca sorulur; izin yoksa 10. satırın (b) ayağı adlı sapmadır.
- **K5**: itiraz gelmedi; yazıldığı gibi.
- **K6, K7, K8**: önerildiği gibi.
- **K9**: önerildiği gibi; lobi, misafir, kayıt, takvim ve Outlook eklentisi M5'te yok. Eklentinin M5'ten sonra ayrı bir iş
  olup olmayacağı bir soruydu, öneri değildi: yanıtsızdır ve M5'in kapanışında yeniden sorulur.
- **K10**: pilot M5'in sonunda, aramalarla, bir hafta; yerini ve kişilerini sahip söyler.

## 3. Liderin verdiği tasarım kararları

Her biri ön çalışmayla ya da bağımsız incelemeyle çürütülebilir; çürütülürse burada düzeltilir.

- **T1. Aramanın doğrusu SQL'dedir; çerçeveler ipucudur; kaybolan ipucunu hem istemci hem sunucu onarır.** Arama ve katılımcı
  satırları durumu taşır; her geçiş durum korumalı tek bir güncellemedir (ilk kabul kazanır, yineleme zararsızdır) ve
  aramanın artan sürüm sayısını yükseltir. İstemciye giden arama çerçevesi küçük bir ipucudur (kimlikler, durum, sürüm,
  çalmanın kalan süresi); ayrıntı HTTP okumasındadır; istemci eski sürümü yok sayar. İpuçları yeniden oynatılmadığı için:
  (a) istemci **her bağlantı açılışından ve her yeniden eşitleme isteğinden sonra** "çalan ve süren aramalarım" okumasını
  yapar; (b) çalmanın bitişi sunucudan gelir ve istemcinin saatine dayanmadan hesaplanır: istemci o an geçince kendiliğinden
  susar; (c) konuşmaya bağlı aramanın ipucu kalıcı ipucu olarak konuşmasının kapsamıyla yayımlanır: giden kuyruk taşarsa
  var olan kural onu o konuşma için yeniden eşitleme isteğine çevirir (kuyruğun kodu değişmez); konuşmasız toplantıda çalma
  yoktur, ipucu düşebilir; (d) **sunucu yanı:** düğümler arası bağlantı her yeniden kurulduğunda düğüm, yerel bağlantısı
  olan katılımcıların canlı aramalarını yeniden okur ve özetlerini yeniden gönderir; çalan arama, çaldığı sürece birkaç
  saniyede bir yeniden duyurulur (yayımlayan düğüm yazdıktan sonra ölse de karşı taraf çalar); (e) süren aramada medya
  bağlantısı ikinci tanıktır: oda kapanınca istemci bunu LiveKit'ten de görür. Bağlantı açılışındaki okumanın yeniden
  bağlanma dalgasındaki bedeli `m5-calls`'ta, düzey dondurulmadan önce ölçülür: istemcinin HTTP okuması ile sunucunun
  açılıştan sonra kendiliğinden gönderdiği çerçeve karşılaştırılır ve ucuz olan sözleşmeye yazılır.
- **T2. İstekler HTTP'den, olaylar WebSocket'ten gider.** plan-v1 §3.9 arama iletilerinin sohbet WebSocket'inden geçtiğini
  söyler; olaylar için doğrudur. İstekler (başlat, kabul, ret, iptal, ayrıl, toplantıya katıl) HTTP uçlarıdır: konuşma sırasına
  bağlı değildirler; üyelik denetimi, kişi başına hız sınırı ve yineleme var olan kalıplarla gelir; kabul yanıtı medya
  belirtecini taşır; WebSocket'in gelen istek yolu (sıcak yol) değişmez; M6'da telefon, bağlantısı kurulmadan push'tan
  yanıtlayabilir. Her istek istemcinin verdiği kimlikle yinelenebilir.
- **T3. Durum makinesi.** `çalıyor → sürüyor → bitti`; sonuç ayrı yazılır (tamamlandı, cevapsız, reddedildi, iptal,
  başarısız). Şemadaki karışık sayım sadeleştirilir (bugün okuyan kod ve satır yoktur). Bir konuşmada aynı anda tek canlı
  arama vardır ve bunu veritabanı zorlar: süren aramaya "başlat" diyen ona katılır. Çalma süresi 30 sn'dir (ayar; bağlantı
  açılışında duyurulur). Aramadaki kişiye gelen ikinci arama sessiz gösterilir, arayan "meşgul" görmez (K8). Üye olmayan 404
  alır; arama başlatma ayrı bir hız sınırı kovasındadır.
- **T4. Zaman aşımı, yeniden duyuru ve mutabakat `api` düğümlerinde iş olarak koşar.** Yayına yalnız `api` düğümleri katıldığı
  için bunlar, M4'ün tarama sonucu yayıncısı gibi `api` düğümünün sahiplendiği işlerdir. İş kuyruğunda yinelenen iş
  olmadığından iş kendini yeniden kuyruğa koyar (tekilleştirme anahtarıyla); sahipsiz kalan işin devralınma süresi çalma
  süresinden kısa tutulur. Mutabakat otuz saniyede bir, süren aramaların katılımcılarını LiveKit'in oda ve katılımcı
  listesiyle karşılaştırır: webhook teslimi garantili olmadığından bu zorunludur. Webhook geçişleri yinelenebilirdir.
- **T5. LiveKit bütünleşmesi.** Oda adı aramanın kimliğidir; katılımcı kimliği kullanıcının kimliğidir (federasyon için ev
  alanı üstveride taşınabilir); belirteci konuşmanın ev sunucusunun (kümesinin) herhangi bir `api` düğümü üretir. **Bir kişi
  bir aramada tek cihazla bulunur:** LiveKit aynı kimlikle ikinci bağlantıda ilkini düşürür; bunu "aramayı bu cihaza al"
  davranışı olarak kullanırız, ilk cihaz ne olduğunu söyler; webhooklar katılımcının oturum kimliğiyle eşleştirilir ki eski
  oturumun ayrılışı yenisini kapatmasın. Belirteç her izni açıkça yazar (yazılmayan verilmiş sayılır) ve kısa sürelidir.
  **Çıkarılanı dışarıda tutan süre değil, sunucudur:** LiveKit bağlı istemcinin belirtecini kendiliğinden yeniler ve
  çıkarılanınkini iptal etmez; o yüzden arama, çıkarılanların listesini tutar, arka uç onlara belirteç vermez ve katılım
  webhook'u ile mutabakat listedeki birini görünce yeniden çıkarır (1.14.0'ın iptal listesi kendi kurulumumuzda çalışıyorsa
  ön çalışma bunu söyler ve o kullanılır). Toplantı sahibi denetimleri arayüzden değil sunucudan, LiveKit'in oda hizmeti
  çağrılarıyla uygulanır; uzaktan susturma vardır, uzaktan açma yoktur. Arama bitince arka uç odayı siler (LiveKit boş odayı
  kendi süresi kadar açık tutar). Webhook isteğinin denetimi imzası ve gövde özetidir; kaynak adresi koşul değildir (yük
  dengeleyicinin ardında adres medya düğümününki olmaz). LiveKit anahtarı var olan korumalı anahtar halkasında durur
  (yapılandırmada düz metin sır yoktur), günlüğe ve tanılama çıktısına yazılmaz; belirteç günlüğe yazılmaz.
  *Ön çalışmanın düzelttikleri (2026-12-14, `docs/spike-media.md`):* 1.14.0'ın belirteç iptali kendi kurulumumuzda
  çalışır: açılır ve **her çıkarma isteği iptal anını yazar** (yazılmazsa son bir dakikada üretilen ya da yenilenen
  belirteç yine girer); iptal kaydı LiveKit'in belleğindedir ve yeniden başlayınca kaybolur, o yüzden sunucunun
  çıkarılanlar listesi ve yeniden çıkarma ikinci kalkan olarak kalır. "Yazılmayan izin verilmiş sayılır" yayın, abonelik
  ve veri için doğrudur; gizli katılımcı ve kaydedici izinleri yazılmazsa verilmez (belirteç yine her izni yazar).
  Belirtecin süresi ilk bağlantıda altmış saniyelik payla denetlenir: "kısa süre" bu kadar uzar.
- **T6. Düğüm seçimi Redis'siz, oda tek düğümde.** Medya düğümleri yapılandırmada listelenir; ikili sağlıklarını yoklar ve
  odayı katılımcısı en az olana kurar (Windows'ta LiveKit işlemci yükünü vermez; sayım bizim kayıtlarımızdan ve mutabakattan
  gelir). Seçilen düğüm ve LiveKit'in verdiği oda kimliği arama satırına yazılır; **başka düğümden ya da başka oda
  kimliğinden gelen webhook ve mutabakat sonucu yok sayılır** (aynı ad iki düğümde iki ayrı odadır). Düğüm ölürse odayı,
  yeniden yer soran ilk istemci sağlıklı bir düğüme taşır (durum korumalı; ötekiler aynı düğümü alır); eski düğüme
  ulaşılabiliyorsa oda orada silinir. İstemci kuralı: medya kitaplığı "yeniden bağlanıyor" dediğinde arama modülü arka uca
  yerini sorar, kitaplığın kendi kırk saniyelik denemesini beklemez. M5 bunu yazar ve sahte düğümle sınar (geri gelen eski
  düğüm dahil); iki gerçek düğümle tatbikat M7'dir. **Hazır olma:** sağlıklı medya düğümü yokken `api` düğümü hazır kalır
  (bozulmuş, 200) ve aramalar 503 verir; plan-v1 §5'in "hazır olmak için en az bir LiveKit" cümlesi, M4'ün dosya payı için
  verdiği kararla aynı nedenle uygulanmaz.
  *İstemci kuralının düzeltilmiş yazımı (2026-12-14, ön çalışmanın ölçümüyle):* kitaplığın "yeniden bağlanıyor" olayı tek
  başına tetik olamaz: ölü kalan medya düğümünde kitaplık önce yalnız sinyalin koptuğunu söyler (~0,1 sn), "yeniden
  bağlanıyor"u ancak ~16 sn'de, vazgeçtiğini ~86 sn'de bildirir; `api` düğümünün ya da vekilin yeniden başlaması da yalnız
  sinyalin koptuğunu söyler, ama medya akmaya devam eder. Kural: sinyal bağlantısı **iki saniyeden uzun** kopuk kalırsa
  ya da kitaplık "yeniden bağlanıyor" derse arama modülü arka uca yerini sorar ve durum sürdükçe birkaç saniyede bir
  yeniden sorar. Yanıt aynı yerse bekler (kitaplık kendiliğinden sürdürür); başka yerse yeni adres ve belirteçle oraya
  bağlanır. Düğümün ölümüne arka uç kendi yoklamasıyla karar verir; yoklama aralığı bu kuralın birkaç saniyede sonuç
  vermesine göre seçilir. Yeni yere bağlanınca kameranın yeniden yayınlanması ön çalışmada üç koşunun ikisinde gelmedi:
  `m5-web-call` yayını kendisi yeniden kurar ve bunu sınar.
- **T7. Sinyalleşme ikilinin kendi adresinden geçer; medya doğrudan medya düğümüne gider.** Tarayıcı LiveKit'in sinyal
  bağlantısını `yanki.exe`'nin adresinden, ikilinin içindeki ters vekil üzerinden kurar (plan-v1 §3.9; YARP bir kitaplıktır,
  ayrı ürün değildir): tek ad ve tek sertifika, içerik güvenlik politikası değişmez, LiveKit'in yönetim kapısı istemcilere
  açılmaz. Vekil yalnız yapılandırılmış düğümlere ve yalnız adıyla sayılan sinyal yollarına iletir (bağlantı yolu, yeni
  sürümünün yolu ve ikisinin doğrulama isteği; hangilerinin gerektiğini ön çalışma kesinleştirir); istemcinin gönderdiği
  iletim başlığını aktarmaz, kendisininkini yazar. **İstemci kitaplığı belirteci adresin sorgusunda taşır: medya yollarında
  vekilin ve istek günlüğünün hiçbir satırı sorguyu yazmaz** (testi: vekilli bir katılımdan sonra günlükte belirteç aranır).
  Medya (UDP, ICE/TCP) ve TURN doğrudan medya düğümüne gider. **TURN/TLS medya düğümünün kendi adresinde 443'te dinler** ve
  şirketin sertifika yetkilisinden bir sertifika ister (üreticinin koşulu; betiklerdeki 5349 kalkar). `yanki.exe` ile aynı
  sunucuda çalışan medya düğümü bunun için ikinci bir adres ister. Vekilin bedeli (her arama boyunca `api` düğümünde bir
  bağlantı; katılım süresine eki) ön çalışmada ölçülür; 2. satırı tehdit ederse yedek yol sinyal adresinin politikaya
  adıyla yazılmasıdır.
  *Ön çalışma (2026-12-14): T7 durur.* Yollar dörttür (bağlantı yolu, yeni sürümünün yolu ve ikisinin doğrulama isteği)
  ve önekin `HEAD`'i; hepsi belirteci sorguda taşır. Vekilli katılım doğrudan katılımdan ayırt edilemedi (p95 218'e 222 ms,
  loopback): 2. satırı tehdit etmez. Eklenen kurallar: vekil kitaplığının kendi iletme günlüğü adresi belirteçle yazar,
  kapatılmadan vekil açılmaz; `/media` altındaki hiçbir istek web uygulamasının geri dönüş sayfasına ya da `PublicUrl`
  yönlendirmesine düşmez (yönlendirme belirteci dışarı taşırdı); çerez ve istemcinin iletim başlıkları üst akışa
  geçmez; düğüm düzgün dururken vekilli bağlantılar boşaltma başlarken kapatılır (kapatılmazsa duruşu sonuna dek tutar).
  *TURN'ün adı (2026-12-14, `m5-lab-turn`):* TURN dinleyicisine **`.local` ile biten bir ad verilmez**. Chromium, WebRTC
  için böyle bir adı yalnız çok noktaya yayın DNS'iyle arar ve üç saniye sonra vazgeçer; TURN/TLS ile her katılım o kadar
  gecikir. Dizin alanı `.local` ile biten kurum medya düğümüne başka bir bölgeden ad verir ya da adres ve adresi taşıyan
  bir sertifika kullanır. Kurulum betiği böyle bir adı görünce uyarır (`m5-spike-a` getirir); işletim belgesi yazar.
- **T8. LiveKit 1.14.0 ve Spike A.** Kurulum betiklerinin sabit sürümü, tam kabul koşusundan sonra 1.14.0 olur (güvenlik
  sürümü); belirteç ve webhook kodu ona karşı yazılır. Spike A, K1'in profiliyle ve kabul edilmiş kurulumla koşar: tek UDP
  kapısıyla ve çekirdek sayısı kadar kapıyla (üretici ikincisini önerir; plan-v1 tek kapı der), kayıp ve işlemci belgenin
  ölçütleriyle okunur; karar `docs/livekit-windows-spike.md` §4'e ve plan-v1'e yazılır. Geçemezse yedek yol ayrı bir
  pakettir ve sahibe götürülür (K1).
  *Kabul (2026-12-14):* 1.14.0 laboratuvar düğümünde üç tam kabul koşusunu geçti; betikler ona sabitlendi. Gömülü TURN
  kendi düğümünün özel adresine aktarmayı ancak o adres açıkça izinli yazılınca yapar (şablonda); UDP TURN kapatılırsa
  LiveKit istemciye internetteki genel STUN sunucularını verir, o yüzden açık kalır. Dolu bir düğümde hizmetin durdurulması
  otuz saniye bekler ve süreç öldürülür: istemciye neden gitmez, ayrılış ve oda olayları gönderilmez; işletim belgesi
  düğümü boşaltıp durdurmayı anlatır ve aramaları yine T4'ün mutabakatı kapatır.
- **T9. Toplantı modeli.** Toplantı, türü "toplantı" olan bir aramadır: ya bir konuşmaya bağlıdır (üyeleri katılır) ya da
  bağlantılıdır (bağlantıdaki sırrı bilen kurum kullanıcısı katılır). Başlatan toplantı sahibidir ve başkasını ortak sahip
  yapabilir. Webinar kipinde sahipler dışındakiler izleyicidir: belirteçleri yayına izin vermez. Izgara aynı anda sınırlı
  sayıda görüntü gösterir, fazlası sayfalanır; sınır 6. satırın ölçümüyle seçilir (başlangıç on altı; en az dokuz) ve
  görünmeyen görüntüye abone olunmaz. Katılımcı üst sınırı ayardır ve Spike A'dan sonra konur.
- **T10. Arama kartı.** Konuşmaya bağlı arama bittiğinde (ya da cevapsız kaldığında) konuşmaya türü "arama" olan tek bir
  mesaj yazılır (sonuç, süre, başlangıç). Gönderen aramayı başlatandır; kart, üyelik kanıtı istemeyen ayrı bir yazma
  girişiyle yazılır (başlatan o arada konuşmadan ayrılmış olabilir) ve arama başına bir kez yazıldığı başlatan ile arama
  kimliğinden türetilen anahtarla sağlanır. Sıra numarası alır ve geçmişle, eşitlemeyle, aramayla her mesaj gibi akar;
  cevapsız aramanın bildirimi ve sayacı bu mesajdan doğar. Metin ve dosya yolu değişmez; gönderim önce/sonra ölçülür.
  Bağlantılı toplantı kart bırakmaz. Açık kalmış eski sekmeler kartı "desteklenmeyen mesaj" olarak gösterir (M4'ün dosya
  mesajındaki geçiş gibi; kabul edildi).
- **T11. Süren arama konuşmada görünür.** Kart bitişte yazıldığı için süren aramayı mesaj değil canlı durum gösterir: T1'in
  okuması kişinin üyesi olduğu konuşmalardaki canlı aramaları da döner ve başlangıç ile bitiş konuşmaya yönelik ipucuyla
  duyurulur; web konuşmanın üstünde "sürüyor, katıl" bandını bundan çizer (K8'in çalmayan büyük grubu ve kanalı dahil).
  Toplantının başladığı, konuşmanın bildirim düzeyine göre sıradan bir bildirimle duyurulur; zil değildir.
- **T12. Çekirdekte ayrı giriş.** Arama durum makinesi `@yanki/core`'un ayrı bir girişidir (yüklemeler gibi): çerçeveleri
  dinler, istekleri yapar, T1'in okumasını her bağlantı açılışında ve her yeniden eşitleme isteğinde yapar, süreleri ve
  T6'nın yer sorma kuralını yönetir, oturum bittiğinde (çıkış, iptal ya da süre dolması) aramayı bitirir; platformdan
  bağımsızdır (M6 aynısını kullanır) ve kendi boyut satırını taşır. Eşitleme motoru ve `createChatClient` bütçesi büyümez.
- **T13. Web.** Sözleşmenin eklediği çerçeve tanımları ilk yüke girer; o yüzden **M5'in ilk yüke toplam eki** (sözleşme,
  dinleyici ve var olan ekranlardaki arama yüzeyleri) sayılır ve 250 kB kapısının içinde kalır; `m5-contracts` üretimden
  sonra ilk yük kapısını koşar ve büyümeyi yazar; yer kalmazsa aynı pakette ilk yükten bir şey tembelleştirilir, kapı
  yükseltilmez. Zil arayüzü boşta, medya parçası (LiveKit istemcisi ve arama penceresi) ancak arama açılırken yüklenir ve
  kendi sayısal bütçesini taşır. LiveKit'in hazır bileşen kitaplığı alınmaz: görünümler kendi arayüz kitimizle yazılır;
  istemci kitaplığı doğrudan kullanılır. Arama motoru taşıyan sekmede yaşar; başka sekmenin "burada kullan" demesi arama
  sürerken yanıt bekler ve onay ister (sekmeler arası yeni bir yanıt iletisi; eski sürüm sekme soramaz ve bekler). Zil sesi
  tarayıcının kendiliğinden çalma kuralına takılırsa bildirim ve görsel zil kalır (ön çalışma ölçer). Aygıt seçimi,
  katılmadan önce denetim ve izin hatalarının anlaşılır iletileri (Windows gizlilik ayarı dahil) kapsamdadır.
  *Ön çalışma (2026-12-14):* medya parçası 145,59 kB'dir (gzip) ve ilk yüke girmez; **bütçesi 150 kB**'dir. Zil sesi:
  sayfa yüklendiğinden beri hiç tıklanmamış bir sekmede Edge sesi her yoldan reddeder (öndeki sekmede de; ilk
  tıklamada başlatıp tutmak ve Web Audio bunu değiştirmez); görsel zil ve bildirim her zaman kalır. Kişi sekmeye bir kez
  tıkladıysa ses çalar. BT, Yankı'nın adresi için Edge'in kendiliğinden çalma ilkesiyle sese her zaman izin verebilir;
  işletim belgesi bunu yazar, laboratuvarda ya da pilotta doğrulanır. Kullanılmış gerçek bir profil, arka sekme ve
  uyuyan sekme geliştirme makinesinde ölçülemedi (sürücü sayfayı hep önde gösterir): pilota kalır.
- **T14. Masaüstü.** (a) Kamera ve mikrofon sabitlenen kökene K6'daki gibi verilir, başka her kökene reddedilir. Yanıt
  profile kaydedilmez (kaydedilirse sonraki verilişler günlüğe düşmez ve sonradan kapatılan ilke etkisiz kalır).
  *Ön çalışmanın düzelttikleri (2026-12-14, `docs/spike-shell-media.md`):* WebView2 yanıtı kendiliğinden kaydeder ve
  kaydedilmiş bir yanıt varken olay hiç gelmez; o yüzden işleyici kaydetmeyi açıkça kapatır ve profilde kalmış kamera ile
  mikrofon yanıtları **her açılışta** silinir. Web görünümünün olayı başka kökenden bir çerçeve için sayfanın kökenini
  bildirir; o yüzden kamera ve mikrofon **çerçeve düzeyindeki her istekte, kökene bakılmadan** reddedilir (web uygulaması
  aygıtı yalnız ana çerçevesinden ister). **Kökene verilecek bir kendiliğinden çalma izni yoktur; ilk yazılan cümle
  kurulamadı.** Yerine: zili kimin çalacağına zil başlarken kabuk karar verir ve köprünün yanıtıyla sayfaya söyler.
  Pencere önde ve etkinse sayfa çalar (gelen arama kutusu ve sesi; ses reddedilirse görsel zil kalır) ve bildirim
  gösterilmez; değilse Windows'un gelen arama bildirimi kendi yinelenen sesiyle çalar ve sayfa susar. İkisi birden çalmaz;
  karar zil sürerken değişmez.
  (b) Ekran yakalamanın başlaması dinlenir: sabitlenen kökenin ana çerçevesi dışındaki her istek iptal edilir; kaynak seçimi
  WebView2'nin kendi seçicisidir (ne listelediği ve ses paylaşımı ön çalışmada görülür). (c) Gelen arama Yanıtla ve Reddet
  düğmeli bildirimle çalar; kabuk pencereyi öne zorlamaz; düğmeye basmak kişinin eylemidir ve pencere o zaman gösterilir.
  Kurulmamış uygulamada düğmelerin etkinleşmesi için gereken (kısayoldaki etkinleştirici dahil) ön çalışmada belirlenir.
  *Ön çalışma bunu yalnız belgeden yanıtlayabildi (2026-12-14):* iki düğme de ön plan etkinleştirmelidir, basış çalışan
  süreçteki olayla gelir ve kurulum paketine ek gerekmez. Gerçek bildirim ve basış CI koşucusundaki yoklamayla görülür
  (`m5-shell-media` yoklamayı `main`'e getirir, lider koşar); olay gelmezse kurulum paketine etkinleştirici kaydı eklenir.
  *Yoklamanın sonucu (2026-12-14):* GitHub'ın koşucusunda oturum etkileşimlidir ama **orada hiç bildirim
  gösterilemiyor** (bildirim, üç kayıt biçiminin üçünde de aynı hatayla düştü; Windows'un bildirim arayüzünü taşıyan süreç
  o oturumda çalışmıyor). Koşucu gerçek bildirim için iki yönde de bir şey söylemez. Karar: `m5-shell-call` belgedeki
  yolu kurar (kurulum paketine ek yok; ekleneceği yer küçük ve adlı kalır); gerçek bildirim ve düğmesine basış bir kişiye
  gösterilir: sahip laboratuvardaki istemci makinede oturum açarsa orada, yoksa pilotta (8. satır hangisi olduysa onu
  adlandırır). Bildirim gerçek makinede de gösterilemeyebilir: kabuk bunu fark eder ve zili sayfaya bırakır; arama sessiz
  kalmaz.
  (d) Arama, sayfanın var olan "elimde iş var" bildirimiyle güncellemeyi bekletir (köprünün bugünkü komutu; kurulu M4
  kabuklarıyla da çalışır; dört saatlik sınır kalır); çıkışın sorusu yeni kabuk işidir. (e) Köprü sürümü 2 olur (zil
  komutları); eski sayfa ile yeni kabuk ve tersi bozulmadan çalışır. (f) Pencere simge durumunda ya da tepsideyken ses sürer;
  görüntünün durması kabul edilir. WebView2'de web push yoktur: masaüstü bildirimi açık bağlantısından alır.
- **T15. Push.** (a) *Kural sunucudadır, gönderim yolunun dışındadır ve `api` düğümünde koşar* (kimin çevrimiçi olduğu yalnız
  orada bilinir; M4'ün yayıncısı gibi `api` düğümünün sahiplendiği iştir). Adaylar yeni mesajların zaman sıralı okumasından
  (arama dizinleyicisinin kalıbı; `message_changes` yalnız düzenleme ve silme tutar) ve arama geçişlerinden gelir; gönderim
  (send) yolu değişmez; kayıtlı cihazı olmayan kişi için iş yapılmaz. Kural plan-v1 §3.10'daki gibi cihaz başınadır:
  bağlantısı açık cihaza push gitmez; kişinin başka bir cihazı açıkken öteki cihazlarına push on saniye gecikir ve mesaj o
  arada okunduysa gitmez; sessize alma ve bildirim düzeyi gözetilir (`docs/protocol.md`'nin bu ayarları yalnız istemciye
  bırakan cümlesi değişir); birebir ve grupta her mesaj, kanalda anma; cevapsız ve gelen arama. M6'nın beş saniyelik hedefi
  tasarımı yönetir. İçerik gitmez: yük yalnız konuşma ve mesaj kimliğidir. (b) *Kayıt:* cihaz satırı ilk kez yazılır; web
  push aboneliği kendi tablosundadır ve oturuma bağlıdır: çıkışta ve oturum iptalinde silinir (ortak bilgisayarda sonraki
  kişiye bildirim gitmez); push hizmetinin "yok" dediği abonelik silinir. (c) *Anahtarlar içeride kalır:* web push'un imza
  anahtarını `yanki` üretir ve korumalı anahtar halkasında tutar (değişimi abonelikleri geçersiz kılar; istemci yeniden abone
  olur); imza ve şifreleme iç düğümde yapılır. DMZ'deki aktarıcı **anahtar ve kullanıcı verisi tutmayan, yalnız izinli
  adres listesine ileten** bir geçittir: liste son ek olarak, bütün etiketlerle eşleşir, yalnız https ve 443 kabul eder,
  yönlendirme izlemez ve hem içeride hem aktarıcıda denetlenir (abonelik adresi tarayıcıdan gelir). Çağrı tekildir ve push
  hizmetinin yanıt kodunu geri taşır. **Aktarıcı küme yayınının eşi değildir:** bağlantıyı her zaman iç düğüm kurar;
  aktarıcının kimliği yalnız bu bağlantı için tanınır ve küme kapısında istemci olarak kabul edilmez; aktarıcı yalnız
  aktarma hizmetini sunar; iç düğümler onu yapılandırmadaki adresinden bulur; gönderen rolün istemci sertifikası küme
  yayını kapalı tek sunuculu kurulumda da çalışır. Aktarıcı SQL'e bağlanmaz: SQL'siz kip yalnız rol tek başına
  `push-relay` iken geçerlidir. M6 için: aktarıcıdan geçen istek, içeride tek bir sahibin üretip ömrü boyunca yeniden
  kullandığı taşıyıcı belirteci taşır; izinli listeye o gün Apple'ın ve Google'ın adresleri (Google'ın belirteç ucu dahil)
  eklenir. (d) *Web:* hizmet işçisi yalnız push ve bildirime tıklamayı işler, istek yakalamaz; tarayıcılar her push'ta
  bildirim göstermeyi şart koştuğundan işçi içeriği kendi sunucusundan almayı dener, alamazsa genel bir metin gösterir;
  kişinin bildirim içeriği tercihi işçinin okuyabildiği yerde tutulur. (e) Push kurulumda kapalıdır; kapalıyken sunucu
  dışarı istek atmaz, web uygulaması abone olmaz. Açık olduğu ve açık anahtar bağlantı açılışında duyurulur.
- **T16. Düzey 5.** M3 ve M4'ün kalıbı: eklemeler yeni numaralarla; istemci düzey 5'in uçlarını ancak düzey 5 duyuran
  bağlantıdan sonra çağırır; eski istemci bilmediği çerçeveyi yok sayar; küme tek düzeydedir. Arama ipucu var olan yayın
  türleriyle taşınır; küme sözleşmesine eklenen tek şey aktarıcının hizmetidir. Düzey dalga 1'in sonunda, arayüz paketlerinin
  taslak sözleşmeye karşı kuru koşusundan sonra açılır; akışları lider dondurur; kilit ayrı commit'tir.
- **T17. Medya kalitesi** plan-v1 §3.9'daki gibidir: VP8, eşzamanlı üç katman, görünmeyene abone olmama ve uyarlanır akış
  açıkça açılır, konuşma için Opus (DTX ve RED), ekran için ayrıntı öncelikli kodlama. Uçtan uca şifreleme kapalıdır.
  *Ön çalışma (2026-12-14):* üç katman, uyarlanır akış, görünmeyene abone olmama ve DTX açık ve etkili görüldü; **RED
  istendi ama istatistikte görülmedi**: `m5-web-call` gerçekten seçildiğini doğrular, seçtirilemezse cümle "RED istenir" olur.
- **T18. Sınama.** Birim ve bütünleştirme testleri sahte bir LiveKit'e karşı koşar (oda hizmeti, webhook, düğüm ölümü).
  Uçtan uca akışlar gerçek LiveKit'e ve tarayıcının sahte aygıtlarına karşı koşar (K3). CI yalnız doğruluğu ölçer (arama
  kuruldu, iki yanda kare çözüldü; cömert bir bekleme sınırıyla): plan-v1 §7'nin CI'daki süre kapısı ("≤ 5 sn") süre
  ölçümünün CI'da güvenilmez olduğu için uygulanmaz, süreler ölçüm düzeneğinde ve laboratuvardadır. Kabuğun sınama derlemesi
  bildirimi göstermez, kaydeder; bu makinede kabuk bildirim göstermez ve öne gelmez (var olan kurallar).

### Dalga 0 başlarken liderin ek kararları (2026-12-14)
- **P1. Koltuğun ardındaki oturum.** Katılımcı satırı, aramadaki yerini (koltuğunu) tutan oturumu kaydeder. O oturum
  bitince (çıkış, iptal, süre dolması, hesabın kapatılması) kişiyi aramadan yalnız iyi niyetli istemci değil sunucu
  çıkarır; en geç T4'ün mutabakatı yapar.
- **P2. Telde cihaz kimliği yoktur.** Kabul ve katılım, istemcinin ürettiği bir istek kimliği taşır; katılımcı satırı
  koltuğu tutan isteği hatırlar. Aynı istek yinelenirse aynı koltuk için yeni belirteç döner; başka bir istek koltuğu
  devralır (T5). Kişinin kendi cihazlarına giden ipucu koltuğu tutan isteğin kimliğini taşır (kendi isteğini görmeyen
  cihaz susar ya da "başka cihazda sürüyor" der); başkalarına giden ipucu bunu taşımaz.
- **P3. Başlatan ne istediğini söyler.** Başlatma isteği "çaldır" ya da "toplantı" der. "Çaldır" yalnız birebirde ve üye
  sayısı sınırı aşmayan grupta kabul edilir (K8); öteki yerde kendi koduyla reddedilir ve istemci orada sunmaz. Süren
  araması olan konuşmada başlatma hata değildir: o aramayı döner (T3).
- **P4. Bağlantı sırrı** olduğu gibi saklanır (parola değildir; oturum açmış kurum kullanıcıları arasında bir yetenektir),
  sabit zamanlı karşılaştırılır, günlüğe yazılmaz ve yalnız toplantının içindekilere geri verilir. Bağlantılı toplantının
  isteğe bağlı bir başlığı vardır.
- **P5. Sözleşme ile şema aynı sözlükten yazılır.** `m5-contracts` ve `m5-schema` paralel yazıldığı için adlar, kümeler ve
  sınırlar (durum, sonuç, katılımcı durumu, rol, işlemlerin listesi, cihaz ve abonelik alanları, aktarıcı çağrısı, ayar
  bölümleri) liderin ortak sözlüğünde sabitlendi. Sözlük iki paketin görevinin ekidir; paketler birleşince içeriği
  `docs/protocol.md` ve `docs/data-model.md`'de durur ve orası geçerlidir.
- **P6. Günlük olay numaraları**: 5000–5099 aramalar; 5100–5199 arama işleri ve arama kartı; 5200–5299 toplantılar;
  5300–5399 LiveKit bütünleşmesi; 5400–5499 sinyal vekili; 5500–5599 push; 5600–5699 aktarıcı; 5700–5799 admin medya
  ekranları.
- **P7. Ön çalışmaların belgeleri.** `m5-media-spike` `docs/spike-media.md`'yi, `m5-shell-spike`
  `docs/spike-shell-media.md`'yi yazar; atılır dallardan `main`'e yalnız bu belgeler alınır. Gerçek bildirim ve WebView2'nin
  ekran seçicisi geliştirme makinesinde gösterilmez (sahibin ekranıdır): kabuk ön çalışması bunlar için CI koşucusunda elle
  başlatılacak bir yoklama hazırlar, lider koşar.
- **P8. Geliştirme makinesinde medya sınamaları** yalnız sahte aygıtla yapılır; ekran ve başka programların pencereleri
  yakalanmaz (ekran paylaşımı sınaması kendi sekmesini ya da penceresini paylaşır), ses kapalıdır, bildirim gösterilmez.
  `m5-livekit-qualify` laboratuvara ürünü kurmaz; ilk işi M4'ten kalan dosya paylaşımı kurallarını kayıttaki listelere göre
  geri almaktır (K2).
- **P9. Geçerli belirteci olmayan istek medya düğümüne dokunmaz (2026-12-14, T7'ye ek).** Vekil, üst akışa bir şey
  açmadan önce belirtecin imzasını ve süresini o düğümün anahtarıyla denetler; tutmayan istek hemen yanıtlanır ve
  sayılır. İmzasız bir istek ikiliye medya düğümüne bağlantı açtıramaz. Her isteğin asıl kararını yine medya düğümü
  verir; vekil izinlerin anlamına bakmaz.
- **P10. Zil kişinindir (2026-12-14).** Çalan aramada her üyenin satırı, o kişi kabul edene, reddedene ya da çalma süresi
  dolana dek "çalıyor"dur. Grupta ilk kabul aramayı "sürüyor" yapar ve **ötekiler süre dolana dek çalmaya devam eder**;
  süre dolunca satırları "cevapsız" olur, arama sürer; satırı cevapsız ya da reddetmiş olan da süren aramaya sonradan
  katılabilir. İstemci, türü birebir ya da grup olan, kendi durumu "çalıyor" olan ve bitmemiş aramada çalar. Arayan yalnız
  kimse yanıtlamamışken iptal edebilir; sonra herkes gibi ayrılır. (Sözleşmenin okuyucusu protokolde iki ayrı kural buldu.
  Öteki seçenek, ilk kabulde herkesin susması, grubun kalanına yanıt verme fırsatı bırakmıyordu.)
- **P11. Koltuk (P2'nin düzeltilmiş yazımı; 2026-12-14).** Kabul boş koltuğu alır ve ilk kabul kazanır; başka bir istek
  kimliğiyle gelen kabul "başka cihazda yanıtlandı" yanıtını alır: ikinci cihazın zilini susturan budur. Koltuğu yalnız
  katılım (kişinin açık "burada sürdür" eylemi) devralır; yer sorma isteği devralmaz. Sözleşme ve şema bunu ayrı ayrı,
  sözlüğün yazımına karşı böyle kurmuştu; kural budur.
- **P12. Arama kartı kimsenin okuma yerini oynatmaz (2026-12-14).** Kart başlatanın adına yazılır (T10) ama başlatanın
  okuma imlecini ve anma sayacını değiştirmez; "kendi gönderdiğim okunmuştur" istemci kuralı arama türündeki mesaja
  uygulanmaz (düzey 5'ten; düzey 4 sekme bir sonraki eşitlemeye dek ayrışır, kabul edildi). Aksi halde uzun bir
  toplantının sonunda başlatan, o arada yazılan her şeyin okunmamış işaretini sessizce yitirirdi.
- **P13. Cevapsız arama kişinindir (2026-12-14; T10'un "bildirimi ve sayacı bu mesajdan doğar" cümlesi düzeltilir).** Push
  kuralının cevapsız araması kişinin kendi satırının "cevapsız" bitmesinden doğar; açık istemci bunu kendi cihazlarına
  giden ipucundan öğrenir. Kartın metni aramayı anlatır (şu kadar sürdü; yanıtlanmadı; arayan vazgeçti), okuyanı değil.
  Ayrı bir cevapsız arama sayacı yoktur: kart her mesaj gibi okunmamış sayılır.
- **P14. Herkes için bitirme (2026-12-14).** Birebir aramada arayan; toplantıda sahip ve ortak sahipler; grup aramasında
  kimse: arayan çalarken ve yanıtlanmamışken iptal eder, arama sürerken ayrılır ve arama kalanlarla sürer.
- **P15. Kart mesaj satırında durur (2026-12-14).** Arama türündeki mesaj kartını (aramanın kimliği, türü, sonucu,
  başlangıcı, süresi) satırın kendisinde, Core'da bir kez tanımlanmış kısa bir biçimde taşır: geçmiş, eşitleme ve zaman
  çizelgesi onu birleştirme yapmadan okur ve okuma yollarının SQL'i değişmez. Arama dizini kartın içeriğini dizinlemez.
- **P16. Küçükler (2026-12-14).** Tele ya da HTTP yanıtına çıkan her sınırın tek yeri sözleşme sabitleridir; ayarların
  doğrulaması onlara bakar. Arama başlatmanın ve öteki arama isteklerinin hız sınırı kovaları `Yanki:Media` altında
  ayarlanır. Zil ve gelen arama push'u konuşmanın sessize alınmasını ve bildirim düzeyini gözetmez (arama, mesaj
  değildir). Bağlantı sırrı, satırı "çıkarıldı" olmayan her katılımcıya verilir. M5'in göçü hiçbir kalıcı veritabanına
  uygulanmadığı için dalga 0 içinde yerinde düzeltilebilir; ikinci göç yazılmaz.
- **P17. Süre dolduktan sonra gelen ret (2026-12-14).** Kabulde olduğu gibi rette de sunucunun saati belirler: çalma
  süresi dolduğu anda ya da sonra gelen ret (ve çalan satırdaki ayrılma, ki rettir) çalan bir satır bulmaz; satır
  "cevapsız"dır, ret bir şey değiştirmez ve bugünkü durumu yanıtlar. Önceki yazım ("ret kişinin yanıtıdır, hiç cevapsız
  olmaz") yalnız süre adımı henüz çalışmamışsa tutuyordu: aynı istek, bir işin zamanlamasına göre iki ayrı sonuç
  veriyordu ve reddeden kişiye bazen cevapsız arama bildirimi gidiyordu. `m5-late-decline` uygular; telde değişiklik yok.
- **P18. T1'in açık seçeneği kapandı: istemci okur (2026-12-14).** Bağlantı açılışından sonra "çalan ve süren
  aramalarım"ı istemci HTTP ile okur (protokolün 6. kuralı, yazıldığı gibi); sunucunun kendiliğinden göndereceği çerçeve
  düzey 5'te kurulmaz, numarası ayrılmış kalır. `m5-calls` iki biçimi 5.000 bağlantılı yeniden bağlanma dalgasında
  dönüşümlü sırayla ölçtü: düğümün ve SQL'in bedeli, `Welcome` süresi ve dalga sırasındaki onay süreleri iki biçimde
  koşudan koşuya değişimin içinde kaldı; istemci aramalarını `Welcome`'dan 1–2 ms sonra biliyor. Çerçeve, bağlantı
  açılışının sıcak yoluna bir SQL okuması eklerdi ve ölçülebilir bir kazancı yok.
- **P19. Konuşmadan çıkan aramadan da çıkar (2026-12-14).** Konuşmanın canlı aramasında satırı "çalıyor" ya da "katıldı"
  olan kişi konuşmanın üyesi olmaktan çıkarsa (çıkarılır ya da ayrılır), sunucu onu aramadan da çıkarır: toplantı
  sahibinin çıkarmasıyla aynı yoldan (satır "çıkarıldı" olur, belirteç verilmez, LiveKit'ten düşürülür, mutabakat yeniden
  görürse yeniden çıkarır), çıkaran "sistem"dir. Aksi halde gruptan çıkarılan kişi grubun aramasını dinlemeyi
  sürdürebiliyordu; `m5-calls`'ın okuyucusu bunu tutarsız görünürlük olarak buldu (liste ve ipuçları aramayı gösteriyor,
  uçlar 404 diyordu). Durum makinesindeki çıkarma bugün yalnız toplantıdadır; `m5-meetings` onu konuşmaya bağlı her
  aramaya açar ve üyelik değişiminden sonraki adımı kurar.
- **P20. Yerleştirilemeyen başlatma kimseye duyurulmaz (2026-12-14).** Başlatmada aramanın oluştuğu ipuçları, oda medya
  düğümüne yerleştirildikten sonra yayımlanır. Yerleştirme başarısız olursa arama "başarısız" biter, arayan 503 alır,
  **kart yazılmaz**; bitiş ipucu yine gider (o arada aramayı bir okumayla görmüş cihaz sussun diye; görmemiş cihaz için
  zararsızdır). Önceki sıra, arayana "olmadı" denen bir başlatma için herkesi bir an çaldırıp konuşmaya "başarısız" kartı
  bırakıyordu; yineleme ikinci kartı yazıyordu.
  *Düzeltme (aynı gün, `m5-calls-finish`):* hiç duyurulmamış aramanın bitişi yalnız konuşmaya yönelik ipucuyla gider,
  kişiye ipucu gitmez: kişiye giden ipucu "cevapsız" durumunu taşır ve istemci, hiç çalmamış bir arama için cevapsız
  arama bildirimi çıkarırdı. "Hiç duyurulmadı"nın işareti aramada medya düğümünün yazılı olmamasıdır (yerleşim bir kez
  yazılınca kaldırılmaz). Böyle bir arama hiçbir listede görünmez, yeniden duyurulmaz, onarılmaz; konuşmasındaki bir
  sonraki başlatma ya da kabul onu yerleştirir. Süresi dolunca zil geçişi onu sessizce bitirir; süresi olmayan
  yerleşmemiş toplantıyı mutabakat bir dakika sonra "başarısız" bitirir; push kuralı onu hiç görmez (son üçü
  `m5-calls-jobs-finish`'tedir).
- **P21. Anahtarın duyurulmaması abonelikten çıkarmaz (2026-12-14; protokolün "Düzey 5" maddesi düzeltilir).** Açılışta
  web push anahtarı duyurulmadıysa web istemcisi abone olmaz, ama tarayıcıdaki var olan aboneliğine dokunmaz. Abonelik
  üç yerde bırakılır: çıkışta, sunucu abonelik isteğine "push kapalı" dediğinde ve duyurulan anahtar değiştiğinde
  (yeniden abone olunur). Düğümün anahtarı SQL'den ilk okuyuşu başarısız olursa o birkaç saniyede bağlanan herkes
  aboneliğini bırakıp uygulamayı yeniden açana dek bildirim alamaz kalıyordu; kullanılmayan bir abonelik ise zararsızdır
  (push kapalıyken sunucu dışarı istek atmaz).
- **P22. Bağlı cihaza push gitmez: hangi `api` düğümüne bağlı olursa olsun (2026-12-14).** Push kuralı tek bir `api`
  düğümünde koşar ve bugün bir oturumun bağlı olduğunu yalnız kendi düğümü için bilir; düğümler arası durum bilgisi kişi
  kimliği taşır, oturum taşımaz. Birden çok `api` düğümünde (her gerçek kurulum) açık ve zaten çalan bir sekmeye ayrıca
  işletim sistemi bildirimi gidiyordu. Karar: düğümler arası durum bilgisi **oturum kimliklerini de taşır** (küme
  sözleşmesine ekleme; anlık görüntüde tam liste, sonrasında oturumun o düğümdeki ilk bağlantısı ve son kopuşu); kural
  "bu oturum herhangi bir düğüme bağlı mı" diye sorar. Bağlantı açılışına dokunduğu için önce/sonra ölçülür. Oturum
  kimliği göndermeyen eski sürüm düğümün oturumları "bağlı değil" sayılır (yalnız sürüm yükseltme sırasında).
  `m5-push-presence` kurar.
- **P23. Push hizmetlerine giden iletişim adresi ayardır (2026-12-14).** İmzalı kimliğin (VAPID) iletişim alanı için
  sunucunun kendi adresi kullanılmaz: kurumun iç sunucu adı her istekte Google, Microsoft, Mozilla ve Apple'a giderdi.
  `Yanki:Push:Subject` (bir `mailto:` ya da `https:` adresi) push açıkken zorunludur; yoksa push "çalışamaz" durumdadır,
  `doctor` söyler, açılışta anahtar duyurulmaz. Safari ilke olarak desteklenir (Apple bu alanı zorunlu tutar); görülene
  dek "belgeden" sayılır.
- **P24. Push hizmetine bizden kimlik gitmez (2026-12-14; protokolün "Yük" maddesi düzeltilir).** `Topic` başlığı
  konuşmanın ya da aramanın kimliğini taşımaz: aynı konuşmanın üyelerine giden isteklerde aynı değer, push hizmetine
  hangi cihazların aynı konuşmada olduğunu kalıcı bir kimlikle söylerdi. Başlık, aboneliğe özgü anahtarlı bir özettir
  (abonelik ile konuşma ya da aramadan türetilir; anahtar sunucunun push anahtarından): aynı abonelikte aynı konuşmanın
  bekleyen bildirimleri yine birbirinin yerine geçer, abonelikler arasında hiçbir şey eşleşmez. Şifreli yükler tek
  uzunluğa doldurulur (tür uzunluktan okunmasın).
- **P25. Abonelik, oturumun iptaliyle aynı işlemde silinir (2026-12-14).** Protokol böyle yazıyor; kod iptalden sonra ayrı
  bir ifadeyle siliyor ve silme başarısız olursa yalnız günlüğe yazıyordu (ortak bilgisayarda bir sonraki kişi aynı
  adresi kaydederken eski satırla karşılaşabilirdi). Silme iptalin SQL işlemine girer. Akış çıkışı HTTP ile yapar;
  protokolün akış tablosundaki satır buna göre düzeltilir; yöneticinin iptali ve dizinden devre dışı bırakma
  bütünleştirme testindedir.
- **P26. Masaüstünde kişinin kapattığı bildirim sessiz kalır (2026-12-14; T14 a'ya ek).** Kabuğun gösterdiği arama
  bildirimini kişi kendisi kapattıysa zil sayfaya geçmez: o cihazda kişi zili susturmuştur (pencere açıksa sessiz kutu
  kalır, arama oradan yine yanıtlanabilir). Zil sayfaya yalnız Windows bildirimi gösteremediğinde geçer. Tepsideki "çık"
  sorusu, tepsi menüsü gibi kabuğun dilinde (Windows'un görüntü dili) sorulur; K7'nin "kişinin dili" yazımı buna göre
  okunur (kabuğun kendi arayüzü M4'ten beri böyledir).
- **P27. Bayrak hiçbir zaman üzerine yazılmaz (2026-12-14; ölçüm kurallarına ek).** Bütün takımların ve yük koşularının
  sırasını tutan bayrak yalnız yokken oluşturulur. Bugün bir paket bayrağı başkası tutarken üzerine yazdı: iki paketin yük
  ölçümleri üst üste bindi ve ikisi de yeniden koşmak zorunda kaldı (biri koştu, öteki `m5-calls-finish`'te). Bundan
  sonra her görev dosyası bayrağın alınış biçimini (var olanın üzerine yazmayan tek komut) açıkça yazar.
- **P28. Yayın hakkı geri alınan kişi odadan düşürülüp izleyici olarak geri alınır (2026-12-14; T5'e ek).** LiveKit'te
  bir katılımcının yayın hakkını kapatmak yalnız o anki bağlantıyı etkiler ve son bir dakikada üretilmiş belirteçleri
  iptal etmez (kaynağından ve gerçek 1.14.0 sunucusunda görüldü): hakkı alınan kişi elindeki yeni belirteçle yeniden
  bağlanıp yayın hakkıyla girebilir. Karar: webinar'da yayın hakkının geri alınması (ortak sahiplikten izleyiciye)
  çıkarmayla aynı yoldan yapılır: kişi iptal anı yazılarak odadan düşürülür, koltuğu durur, istemcisi "aramam nerede"
  yoluyla (taşınan aramadaki gibi) izleyici belirteciyle geri gelir; o kişi için bir saniyelik kesinti kabul edilir.
  Hak verme (izleyiciden ortak sahibe) canlı bağlantıda yapılır. Mutabakat ikinci kalkandır: izleyici koltuğundaki
  birinin yayın hakkı açık görünürse kapatılır. `m5-meetings` kurar; istemcinin "odadan düşürüldüm ama koltuğum duruyor"
  durumunu bitiş değil yer sorma nedeni sayması `m5-web-call`'ın ve çekirdeğin işidir.
- **P29. Odası kaybolan canlı arama yeniden kurulur (2026-12-14; T6'ya ek).** Medya düğümü iki yoklama arasında yeniden
  başlarsa sağlıklı görünür ama odalarını yitirmiştir: istemciler aynı adrese dönüp "oda yok" yanıtı alıyor, otuz saniye
  içinde mutabakat aramayı "başarısız" bitiriyordu (bir hizmet yeniden başlatması ya da güncelleme de böyledir). Karar:
  canlı bir aramanın odası düğümünde yoksa ya da kimliği kayıttakinden farklıysa oda yeniden kurulur (aynı düğüm
  olabilir) ve herkes yeni yeri alır; bunu ilk fark eden yapar: "aramam nerede" isteği (arama başına birkaç saniyelik
  önbellekle, medya düğümüne tek bir oda sorgusu) ya da mutabakat. Mutabakat kaybolan oda yüzünden aramayı bitirmez;
  geri gelmeyen katılımcılar sonraki geçişlerde her zamanki gibi "ayrıldı" bulunur. `m5-calls-jobs` kurar.
- **P30. Yalnız gerçek çıkarma belirteç iptal eder (2026-12-14).** Medya dikişinin tek "katılımcıyı düşür" çağrısı her
  seferinde iptal anını yazıyordu; oysa bu çağrı üç iş görüyor: çıkarma, oturumu bitenin düşürülmesi ve koltuksuz bir
  bağlantının kapatılması. Son ikisinde kişi hemen yeniden katılabilmelidir; iptal, o saniyede üretilen yeni belirteci
  bir kez reddettiriyordu. Dikişe iptal yazmayan ikinci bir çağrı eklenir (lider izin verir); çıkarma çağrısı değişmez.
  `m5-calls-jobs` kurar; `m5-meetings` yalnız çıkarma çağrısını kullanır.
- **P31. Arama kartıyla ilgili iki açıklık (2026-12-14).** (a) Kart arşivlenmiş konuşmaya da yazılır: kart olanın
  kaydıdır, arşivleme geçmişi değiştirmez. (b) Kartı tek yapan, aramanın satırına kartın mesajının aynı işlemde
  yazılmasıdır; başlatan ile aramadan türetilen anahtar boşsa kullanılır, başlatanın istemcisi o anahtarı kullanmışsa
  kart yeni bir anahtar alır (protokolün cümlesi buna göre düzeltilir). (c) Yayın hakkı geri alınan kişinin iptali
  (P28) geçişin "odadan düşür" listesinden geçmez: o liste koltuğu duran kişiyi iptal yazmadan düşürür (P30). İptal
  yazan çağrıyı, SQL kararından sonra toplantı paketinin kendisi yapar.
- **P32. Bayrak bir koşu içindir, bir oturum için değil (2026-12-14; P27'ye ek).** Bugün öğleden sonra iki paket
  bayrağı yarım saati aşan ölçüm oturumları boyunca tuttu; arkalarında liderin doğrulaması ve iki paketin bütün takım
  koşuları bir saatten uzun bekledi, biri hiç koşamadan bitti. Kural: bayrak tek bir koşu (bütün takımlar ya da bir yük
  koşusu) için alınır ve koşular arasında bırakılır; aynı anda yalnız bir paket ölçüm yapar (lider sıralar); paketler
  sınama veritabanını yalnız adından kendisinin olduğunu bildiğinde siler (bugün bir paket iki veritabanını yalnız
  oluşturulma zamanına bakarak sildi; başkasının olabilirdi).
- **P33. Push'ta iki küçük kural (2026-12-14).** (a) Gelen aramanın bildiriminde `TTL` çalmanın kalan saniyesi değil,
  ayarlı çalma süresidir: kalan süre, aynı aramanın bütün arananlarında aynı anda neredeyse aynı küçük sayıydı ve push
  hizmetine onları birbirine bağlayan bir değer veriyordu. Geç ulaşan bildirimin doğrusunu hizmet işçisi kendi
  sunucumuzdan okur (arama bittiyse "cevapsız arama" gösterir); gönderen her denemeden önce satıra yine bakar. Aynı anda
  gönderim (bir mesajın üyelere birlikte gitmesi) ortamın doğasıdır: belgede yazılıdır, gizlenmeye çalışılmaz. (b) Kural
  işinin sakladığı imleç bir dakikadan eskiyse (push kapalıydı ya da sahipsiz kaldı) kural şimdiden başlar: eski mesajlar
  yeniden oynatılmaz. Bir dakikadan yeni imleç (sahip değişimi) kaldığı yerden sürer. Ölçümde eski bir imleç, açılışta bir
  dakikalık mesajı on binlik gönderim kuyruğuna boşaltıp 60 bin bildirimi düşürtmüştü. İkisini de `m5-push-presence`
  kurar (kural motoruna zaten dokunuyor).
- **P34. Yeniden bağlanmada ikinci teslim: M5'ten eski, kendi paketiyle ele alınır (2026-12-14).** `m5-calls-finish`'in
  taban commit'e karşı koştuğu yeniden bağlanma dalgası, yük aracının "yinelenen canlı teslim" sayacının tabanda da
  sıfır olmadığını gösterdi (koşu başına 1–64; hepsi kopuştan sonraki 0,1–2,1 saniyede, yeniden oynatma penceresinde).
  Koddan okunan neden: bir konuşmanın yeniden oynatması bitince kapısı açılır ve ondan sonra gelen canlı olaylar sıra
  sınırına bakılmadan geçer; yeniden oynatılmış bir mesajın hâlâ kuyrukta bekleyen yayını aynı bağlantıya ikinci kez
  ulaşır. Sunucunun gerçek bir ikinci teslimidir, aracın yanlış sayımı değildir; istemci aynı sıra numarasını yok
  saydığı için kullanıcı çift mesaj görmez (doğruluk yayına dayanmaz), ama ölçüm koşuları bu yüzden "düştü" yazar.
  Karar: kendi paketi (`m5-replay-duplicates`): önce protokolün ve M2/M3 kayıtlarının ne söz verdiği okunur; sonra ya
  kapı, bağlantı başına kısa süreli bir sınır tutup altındakini düşürür (bağlantının ömrü boyunca konuşma başına sınır
  50 bin bağlantıda bellek ister: önerilmez), ya da protokol yeniden oynatma penceresinde "en az bir kez" der ve araç o
  pencereyi ayrı sayar. Sıcak yoldur; makine ayrılmışken ölçülür.
  *Sonuç (aynı gün, `m5-replay-duplicates`):* kayıtlar okundu ve bu madde düzeltildi: bu, yeni bulunmuş bir kusur
  değildir. M2'nin kaos kaydı bu tekrarı adıyla yazmış ve "ürüne bağlantı başına taban eklenmez" kararını vermişti;
  M2 de M3 de "bağlantı, oynatma sınırının altındaki canlı olayı bir daha almaz" diye söz vermemişti. Sunucu
  değişmedi. Protokolün kapı paragrafı artık açıkça söyler; yük aracı bu tekrarı kendi adıyla sayar ve koşuyu
  düşürmez (başka her tekrar düşürür); çekirdekte bir test, eski bir canlı kopyanın hiçbir mesajı, konuşma satırını,
  okunmamış ya da başlık durumunu değiştirmediğini ve mesaj düzeyinde olay çıkarmadığını sabitler.
- **P35. Odadan düşürmenin nedeni kararın etkisinde taşınır (2026-12-14).** `m5-meetings` yayın izni geri alınan
  webinar yardımcı sunucusunu "odadan çıkar" listesine koyup iptal yazan çıkarmayı bekliyordu (P28); bu arada birleşen
  `m5-calls-jobs` nedeni kişinin satırından okuyordu (P30/P31: yalnız "çıkarıldı" satırı iptal yazar). Birleşik ağaçta
  geri alma düz bir bağlantı kesmeye dönüştü ve yayın izni taşıyan eski belirteç yaşamaya devam etti; paketin kendi
  testi bunu yakaladı, birleştirme geri alındı. Karar: durum makinesi kimi neden düşürdüğünü bilir ve etki bunu söyler;
  dağıtım satıra bakmaz. **İptal yazarak:** sunucunun çıkarması, webinar'da geri alma, üyeliğin bitmesi (P36),
  "çıkarıldı" satırı olan kişinin bulunan bağlantısı. **İptalsiz:** ayrılma, oturumu biten koltuk, başka cihaza taşınan
  koltuk, koltuğu olmayan bağlantı. P31'in "geri almanın iptalini toplantılar paketi doğrudan yazar" cümlesi bununla
  kalkar.
  *Ek (aynı gün, P37 a, `m5-calls-shields`):* koltuğu olmayan bağlantının bir istisnası vardır: konuşmaya bağlı
  aramada kişisi o konuşmanın artık üyesi olmayan koltuksuz bağlantı, her bulunduğunda (webhook'ta ve mutabakatta)
  iptalle düşürülür.
- **P36. Konuşmadan ayrılan aramadan ayrılmış olur; "çıkarılmış" olmaz (P19'un düzeltmesi, 2026-12-14).** Kurulduğu
  hâliyle P19 kişinin satırını "çıkarıldı" yapıyordu; bu durum arama boyunca kalıcıdır. Gruptan yanlışlıkla çıkarılıp
  geri eklenen kişi süren aramaya bir daha giremiyor ve kendisine "toplantıdan çıkarıldınız" deniyordu. Karar:
  "çıkarıldı" yalnız bir sunucunun çıkarmasıdır. Üyeliğin bitmesi koltuğu ayrılma olarak bitirir (çalan satır, kişisi
  ayrılan çalan satır gibi biter: artık konuşmada olmayan kişiye cevapsız arama bildirilmez), odadan düşürme iptal
  yazar (P35), kişiyi dışarıda tutan başka bir şey yoktur: katılmanın kendi üyelik denetimi üye olmayanı reddeder,
  yeniden üye olanı oturtur. **Kalıcı güvence:** üyelik değişikliğini işleyen adım, değişikliği yazan düğümün
  belleğindeki bir kuyruktur (düğüm durursa, kuyruk dolarsa ya da değişiklik arama modülü olmayan düğümde yazılırsa kişi
  koltukta kalır); kuyruk hızlı yol olarak kalır, arama işlerinin mutabakatı konuşmaya bağlı canlı aramalarda üyeliği
  kalmamış çalan ya da oturan satırlar için aynı olayı üretir (geçiş başına tek küme ifadesi). **Protokole üç cümle:**
  aramayı göremeyen kişinin katılma isteğinde önce arama kovası (429), sonra 404 (bedelsiz 404 tahmini sınırsız
  bırakırdı); bağlantıyla katılma arama isteği kovasını paylaşır, ayrı ayarı yoktur; webinar'da geri alınan kişi
  odadan iptalle düşer, koltuğu ve istek kimliği kalır, istemci aynı kimlikle aramasının yerini sorar ve izleyici
  belirteci alır (belirteçlerin reddedildiği iki saniye boyunca saniyede bir yineler). Sessize almanın yarışı (yetkisi
  o anda geri alınan yardımcı sunucu bir kez sessize alabilir) kabul edilmiştir: kalıcı bir şey değişmez.
- **P37. Üyeliği biten kişinin iptali tek denemeye bağlı kalmaz; son çalan kişi konuşmadan çıkınca arama "reddedildi"
  biter (2026-12-14).** `m5-meetings-merge`'in incelemesinden. (a) Konuşmadan ayrılan oturan kişinin odadan
  düşürülmesi iptalle bir kez denenir; o çağrı medya düğümüne ulaşmazsa satır artık "ayrıldı"dır ve mutabakat koltuğu
  olmayan bağlantıyı yalnız keser (P30), iptal bir daha yazılmaz. Karar: konuşmaya bağlı bir aramada, koltuğu olmayan
  ve kişisi o konuşmanın üyesi olmayan bağlantı her bulunduğunda iptalle düşürülür; öteki herkesin koltuksuz
  bağlantısı bugünkü gibi yalnız kesilir. Üyelik okuması tek anahtar aramasıdır ve yalnız koltuksuz bağlantı için
  yapılır. (b) Üyeliğin bitmesi çalan satırı "reddedildi" yapıyor ama çalacak kimse kalmayan aramayı "cevapsız"
  bitiriyordu; son reddin bitirdiği arama ise "reddedildi" biter. Karar: tek kural, son reddin yolu. (c) P28'in ikinci
  kalkanının testi (geri alması medya düğümüne ulaşmayan yardımcı sunucu) kalkanı kuran `m5-calls-jobs-finish`
  birleşene dek atlanır. Üçü de `m5-calls-shields`'tedir; iki paket `main`'e girince başlar.
- **P38. Web push'un üç açık noktası (2026-12-14).** `m5-web-push`'un incelemesinden. (a) **Cihaz kaydı push içindir.**
  Protokol "istemci, oturumun ilk düzey 5 `Welcome`'ından sonra cihazını kaydeder" diyordu; M5'te cihaz kaydını
  kullanan tek şey push aboneliğidir. Karar: web, cihazını abone olmadan hemen önce (ve sürümü değişince) kaydeder;
  push kullanmayan oturum kayıt isteği atmaz. Protokolün cümlesi buna çekilir (`m5-integration`); mobil kendi kuralını
  M6'da yazar. (b) **Bildirim metninde adlar.** İçerik ucu metni ham bahsetme işaretleriyle döndürüyor ve işçi kişiyi
  "@Kullanıcı" diye gösteriyor; sayfa gerçek adı gösterir. Karar: ucun yanıtı, metinde bahsedilen kişilerin görünen
  adlarını da taşır (kimlik → ad; kişinin görebildiği adlar) ve işçi onları yazar. Sözleşme değişikliğidir (OpenAPI
  ve kilit, ayrı commit); düzey 5'ten önce yapılır. (c) **Aramanın sayfa bildirimi ile push'u aynı kutuda.** Tarayıcı,
  sayfanın gösterdiği bildirim ile işçinin gösterdiğini ayrı tutar: aynı etiket ikisi arasında yer değiştirmez; zilin
  ve cevapsız aramanın sayfa bildirimi push'unkinin yanında ikinci bir kutu olarak kalır. Karar: push açıkken sayfa,
  arama bildirimlerini de işçinin kaydı üzerinden gösterir (mesajlarda yapıldığı gibi). (b) ve (c) ile web
  belgesinin işçi satırı `m5-push-polish`'tedir; `m5-push-presence` ve `m5-web-surfaces` birleşince başlar.
- **P39. Kural imlecinin "eskiliği" SQL saatiyle, önceki sahibin son yenilemesinden ölçülür; oturumların varlık
  bedeli ayrılmış makinede ölçülür (2026-12-14).** `m5-push-presence`'ın incelemesinden. (a) P33 b'nin bir dakikası,
  işin yükündeki yazım anından ölçülüyor: o an, ölen düğümün kendi saatiyle yazılır ve SQL'in saatiyle karşılaştırılır;
  yük 30 saniyede bir yenilendiği için olağan bir sahip değişimi (30 sn yazım + 20 sn bayatlama + 2 sn teklif) sınırın
  52. saniyesine gelir: saat kayması ya da yavaş bir SQL sınırı aşırır ve o aradaki mesajların push'u düşer. Karar:
  "eski", işin satırındaki son yenileme anından, SQL saatiyle ve sahiplenme ifadesinin içinde okunarak ölçülür
  (olağan sahip değişimi ~22. saniyede kalır; "push kapalıydı ya da işin uzun süre sahibi yoktu" durumu ayrışır);
  yük içindeki yazım anı ölçü olmaktan çıkar. `m5-push-polish`'e yazıldı. (b) Dalga ölçümü kesin değildir: kişi
  başına tek oturumla çerçeve sayısı tanım gereği aynıdır, düğümlerin dalganın ilk on saniyesindeki işlemci süresi
  iki çiftte de baş tarafta yüksek çıktı (0,68–0,72 çekirdeğe karşı 1,05 ve 0,79; paylaşılan makine) ve açıklanmadı.
  Karar: `m5-integration`'ın ayrılmış makinedeki dalga ölçümü üç ağacı karşılaştırır (bu paketten önceki `main`,
  sonraki `main`, bütünleştirmenin ucu; iki düğüm, küme bağlantısı açık); kişi başına iki cihazlı dalga (yük
  aracına oturum sayısı, sıfır bekleme ve küme bağlantısının bayt ve kuyruk derinliği ölçüleri gerekir) `m5-measure`'dadır:
  iki cihazlı bir dalga düğüm başına çerçeve sayısını ikiye katlar ve eş kuyruğunun 16.384'lük sınırına karşı
  ölçülmemiştir. (c) `mesh.proto` sözleşme kilidinde değildir ve eklenmez: düğümler arası protokolü `buf breaking`
  korur; kilit istemci sözleşmesi içindir.
- **P40. Bağlantısı giden cihaz, adresi aynı olsa da yeni çift alır; çalan arama hemen bağlanır (2026-12-14).**
  `m5-web-call`'un incelemesinden. (a) Çekirdeğin arama girişi, "aramam nerede"nin döndürdüğü çifti yalnız sinyal
  adresi yerindekinden farklıysa yerleştiriyor; adres medya düğümü başınadır. Yanıt aynı düğümü gösterdiğinde
  (webinar'da geri alınan kişi, P28; hızlı yeniden başlayan düğümde yeniden yapılan oda, P29; sağlıklı düğümde
  başarısız ya da zaman aşımına uğrayan katılma; kitaplığın kendi denemelerinden vazgeçmesi) kişi koltukta ve
  medyasız kalıyor, pencere süresiz "yeniden bağlanıyor" diyor. Karar: medya kapısı girişe "bağlantım gitti" der
  ("kopuk, deniyorum"dan ayrı bir sinyal); giriş o andan sonra dönen ilk çifti adresine bakmadan yerleştirir ve
  çift yerleşene ya da aramanın durumu kişinin dışarıda olduğunu söyleyene dek sormayı sürdürür; 503 aramanın sonu
  değildir. Düzey 5'ten önce yapılır. (b) Aramanın süresi cihazın saatine göre sayılıyor: giriş, her okumada aldığı
  sunucu saatinden pencerenin tekdüze saatle sayabileceği değeri verir. (c) **Çalan arama hemen bağlanır:** kişinin
  "ara" ile başlattığı ya da yanıtladığı arama, hatırlanan aygıtlarla, mikrofon açık ve kamera kapalı olarak hemen
  bağlanır; aygıt sorunu pencerede söylenir, katılmayı durdurmaz. Katılmadan önceki denetim toplantıya katılırken ve
  banttan süren aramaya katılırken gösterilir (kişi kapatmadıysa). Kurulduğu hâliyle denetim yanıtlanan zilden sonra
  da çıkıyor ve kişi ikinci kez basana dek ne yayın yapıyor ne duyuyordu; 2. satırın ölçümü artık düzenek ayarı
  gerektirmez. (d) RED'in gerçekten seçildiği bu pakette doğrulanamadı (gerçek sunucu ve istatistik ister):
  doğrulama `m5-e2e-media`'nındır; seçilemiyorsa T17'nin cümlesi "RED istenir" olur. (a), (b), (c) ve artık
  kullanılmayan yer tutucunun kaldırılması `m5-call-relocate`'tedir.
- **P41. Arama işlerinin zincirleri iş tablosunda iz bırakmaz ve arama olamayacakken dinlenir (2026-12-14).**
  `m5-integration`'ın incelemesinden (yüksek önemde). Arama işlerinin her geçişi iş satırını tamamlayıp ardılını
  ekliyor: zil zinciri üç saniyede, mutabakat otuz saniyede bir. Üründe kayıtlı olunca bu, medya düğümü olmayan ve
  aramaların kapalı olduğu kurulumda da çalışır: iş tablosuna günde ~31.700 tamamlanmış satır, tamamlanan işlerin
  saklandığı yedi günde ~220.000; yöneticinin iş listesi (en yeni önce) başka bir şey göstermez; bir web akışı bu
  yüzden düşer. Karar: (1) iş tablosunda zincir başına her an en çok bir satır bulunur; biten geçiş ardılından (ya da
  yenilediği satırdan) başka bir şey bırakmaz (push kuralının sürekli işindeki kalıp koddadır); geçişin ne yaptığı
  bugünkü gibi ölçülerde ve günlüktedir; kümede tek koşucu, düğüm ölünce devralma ve yeniden duyurunun sınırı aynı
  kalır. (2) Medya düğümü yapılandırılmamışken ve çalan ya da süren arama yokken koşucu geçiş koşmaz ve satır tutmaz
  (dakikada bir yeniden bakar; yapılandırma değişmeden önce kalmış bir arama önce sonuna getirilir). (3) Aramaları
  kullanan kurulumda yöneticinin listesinin bu sürekli satırları nasıl göstereceği `m5-admin-media`'nındır.
  `m5-integration-merge` (1) ve (2)'yi kurar ve bütünleştirmeyi `main`'in ucuna getirir.
  *Kuruldu (aynı gün):* zincir tek satırdır; düğüm her geçişten sonra kendi satırını bir sonraki durumla yeniden
  "bekliyor" yapar (push kuralının yenileme kalıbı kullanılmadı: mutabakat geçişten geçişe durum taşır ve satırı
  elinde tutan bir sahip devralma ve aralık sınırlarını değiştirirdi). Dinlenen düğüm yalnız bir dakikadır kimsenin
  sahiplenmediği zincir satırını siler (ayarları karışık bir kümede çalışan düğümün satırı silinmesin). Medya düğümü
  eklemek düğümün yeniden başlatılmasını ister; bütün `api` düğümleri aynı medya düğümü listesini taşımalıdır.
  *Ek karar:* yapılandırmadan çıkarılmış bir medya düğümüne yerleşmiş canlı aramayı bugün hiçbir şey bitirmez
  (mutabakat yalnız yapılandırılmış düğümleri listeler; o düğümün webhook'u 404 alır) ve zincirler o arama sürdükçe
  uyanık kalır. Karar: mutabakat, medya düğümü yapılandırılmış düğümler arasında olmayan canlı aramayı kısa bir
  bekleme (bir dakika) sonunda "başarısız" bitirir (yerleşmemiş aramanın korumalı geçişiyle; kendi günlük olayıyla).
  Küçük bir paketin işidir (`m5-calls-orphan-node`); düzey 5'i bekletmez.
- **P42. Medya düğümü UDP kapı aralığı kullanır (geçici; 2026-12-14).** T8'in sorusu: tek UDP kapısı mı, işlemci
  sayısı kadar kapı mı. Laboratuvar ölçümünde (`m5-spike-a`) tek kapıda `livekit-server` aynı 433 Mbps için bir
  çekirdeğin ~%100'ünü, sekiz kapıda %35–39'unu kullandı; düğümün toplamı %15–17'ye karşı %7–8; iki tekrarda da aynı
  yön. Karar: şablon `rtc.udp_port "7882-7897"` ile gelir (işlemci başına en az bir kapı); kurulum betiği medya
  kuralını yapılandırılan kapılardan açar; plan-v1 §3'ün cümlesi değişti. **Müşterinin güvenlik duvarında açılan UDP
  kapısı bir yerine on altıdır**: sahibe söylendi. Karar geçicidir: gerçek donanımdaki ölçüm (M7'den önce) doğrular
  ya da geri alır. Yedek yolun (Hyper-V üstünde Linux medya cihazı) betiği kendi paketi olursa o zaman uyar; kabul
  testinin aralığı okuması (`Test-LiveKitInstall.ps1` bugün yalnız ilk kapıya bakar) ve TURN/TLS'in aralıkla, yük
  altında ve yüksüz ölçümü `m5-lab`'dadır.
- **P43. Toplantı bağlantısının çevresi (2026-12-14).** `m5-web-meeting`'in incelemesinden lidere kalanlar. (a)
  *Toplantı başlatmanın yeri:* yeni sohbet sayfasıdır (tembel yol: ilk yükte yer tutmaz), yalnız aramalar bu
  bağlantıya duyurulmuşsa görünür; gezinme şeridine yeni bir şey eklenmez. (b) *Uygulamanın içindeki bağlantı:* ileti
  gövdesinde bu kökenin `/meet` adresi uygulamanın kendi bağlantısıdır; tarayıcıda ve masaüstü kabuğunda aynı sekmede
  açılır ve arama parçası onu hemen açar. (c) *Motoru başka sekme tutarken açılan bağlantı:* öteki-sekme ekranı
  bekleyen bağlantıyı bir cümleyle söyler; kişi istemeden hiçbir şey devralınmaz (K5 değişmez). (d) *Toplantıların
  olmadığı yerde* (aramalar duyurulmamış) bağlantıyı açan kişiye bir kez söylenir ve saklanan bağlantı silinir
  (gizli parça sekmenin deposunda beklemez). (e) Bağlantı kancasının boşta yüklenen parçaya eklediği 0,14 kB kabul
  edildi (24,86 / 25 kB); bu parçaya bundan sonra yer açılmadan ekleme yapılmaz, bütçesi yükseltilmez. (f) İki yeni
  boyut satırı kabul edildi: toplantı görünümleri 14 kB, toplantı bağlantısı 4,5 kB. (g) Yazarın kararları kabul
  edildi: aynı anda tek paylaşım (iki kişi aynı anda başlarsa en küçük kimlik kalır), konuşmacı kuralı (sabitleme,
  sonra paylaşım, sonra 1,5 saniye kesintisiz konuşan; en az 4 saniyede bir değişir; kişinin kendisi büyük
  gösterilmez), ızgarada 16 karo, küçük düzende 4 kişi. (a)–(d) `m5-web-meeting-entry`'nindir; `m5-web-diet`
  birleştikten sonra başlar ve ilk yüke en çok 0,3 kB ekleyebilir.
  *Kuruldu (aynı gün, `m5-web-meeting-entry`):* (a)–(d). Uygulamanın içindeki bağlantı yönlendirilmez, sekmeye
  bırakılır (yönlendirme kişiyi konuşmasından çıkarırdı); adres ve geçmiş değişmez. *İki ek karar:* (h) bekleyen
  bağlantı aynı sekmede oturum kapatılınca silinmelidir (bugün sekmeyle yaşar ve sonraki oturum açana açılır; katılmadan
  önce aygıt denetimi gösterildiği için sessiz bir katılma olmaz, yine de çıkış oturumun bıraktığını temizlemelidir):
  web'e dokunan sıradaki pakete yazılır. (i) Bağlantı parçasının (4,06 kB) aramaların olduğu yerde oturum başına bir
  kez, bildirim parçasının (0,81 kB) öteki yerlerde sayfa başına bir kez boşta alınması kabul edildi: iki bütçenin
  içinde kalmanın bedeliydi.
- **P44. Bildirim metni belirteçleri K12'ye göre çizer (2026-12-14).** `m5-push-names`'in incelemesinden. Hizmet
  işçisi metindeki her kişi belirtecini ve her "herkes" belirtecini mention sayıyordu, çünkü içerik yanıtı hangilerinin
  saklanan listede olduğunu söylemiyordu; K12 ise belirtecin yalnız saklanan liste öyle diyorsa mention, değilse kaynak
  metni olduğunu söyler (yetkisi olmayan üye herkese seslenmeyi taklit edemesin diye). Bildirimde o taklit çalışıyordu
  (davranış `m5-web-push`'tan beri vardı). Karar: düzey yükselmeden düzeltilir. Yanıtta `mentionNames` saklanan
  listenin, belirteci dönen metinde geçen her kişisidir (dizinde satırı yoksa `displayName` yazılmaz) ve
  `mentionsEveryone` saklanan bayraktır; işçi yalnız bunları mention çizer. `m5-push-k12` kurdu.
- **P45. Mutabakat, yapılandırmada olmayan medya düğümündeki canlı aramaya dokunmaz (2026-12-15; P41'in ek kararı
  geri alındı).** Ek karar "bir dakika sonra başarısız bitirilir" diyordu; `m5-calls-orphan-node` onu kurdu ve
  incelemesi yanlış olduğunu gösterdi: geçiş, onu koşan tek `api` düğümünün listesine göre yargılar; `api` düğümleri
  bir medya düğümü EKLEMEK için sırayla yeniden başlatılırken (aramaların ilk açıldığı gün de böyledir) henüz
  başlamamış düğümler yeni medya düğümünü bilmez ve oradaki sağlıklı aramayı bitirir. İkinci deneme
  (`m5-calls-orphan-move`: bitirmek yerine taşı; düğüm yalnız kendisinden önce başlamış aramaya dokunsun) daha derin
  bir şeyi ortaya çıkardı: **bir taşıma ötekilere haber vermez** ve eski düğüm yapılandırmada yoksa eski oda da
  silinemez; hâlâ eski odada olan kişiler bir sonraki geçişte "yok" bulunur ve bire bir arama biter. Bu, istemcinin
  kendi "aramam nerede" taşımasında da (T6) böyledir ve paketten eskidir. Geçişin taşıması, kişileri hâlâ orada olan
  aramayı bölerdi; yalnız terk edilmiş aramayı ayırt etmenin güvenilir yolu bugün yoktur. Karar: **iki dal da
  birleştirilmez**; mutabakat böyle bir aramayı ne bitirir ne taşır. Arama, koltukları ayrılınca ya da oturumları
  bitince biter, ya da biri ona dokununca (katılma) taşınır ve her zamanki mutabakata girer; o zamana dek zincirler
  uyanık kalır (boş geçişin bedeli küçüktür). Medya düğümünü çıkarmak bugün "sakin saatte yapılır" işidir: işletim
  belgesi doğrusunu söyler (`m5-calls-move-grace` yazar). **M7'nin izleme listesine:** (1) yerleşim değişince her
  koltuğa haber (ipucuna eklemeli bir alan; koltuklu cihaz çiftinin geldiği yerleşim değiştiyse "aramam nerede" der):
  medya düğümünü aramaları bölmeden çıkarmanın ön koşulu; (2) medya düğümü için "yeni arama yerleştirme" anahtarı
  (boşaltma); (3) `api` düğümlerinin medya düğümü listelerinin karşılaştırılması (doctor ya da küme bağlantısı);
  (4) terk edilmiş aramanın koltuklarının, oturumun küme genelinde bağlantısı kalmadığında bitirilmesi.
- **P46. Yerleşim değişince koltuklara zaman tanınır (2026-12-15).** Aynı incelemeden, P29 için de geçerli: oda yeniden
  kurulduktan ya da taşındıktan sonra koşan ilk geçiş, yeni odaya henüz dönmemiş koltuğu beklemeden "yok" bulur; bire
  bir aramada bu aramayı bitirir (medya düğümü yeniden başlayınca istemciler birkaç saniye arayla döner; otuz saniyede
  bir koşan geçiş o aralığa düşerse). Karar: bir aramanın yerleşimi değiştikten sonra 45 saniye boyunca hiçbir koltuğu
  "yok" diye bitirilmez (sözleşme değişmez; yalnız sunucu). `m5-calls-move-grace` kurar; düzey 5'i bekletmez.
  *Kuruldu (aynı gün):* açık tabanda testle gösterildi (üç test: arama bitiyor, koltuk "ayrıldı" oluyor). Yerleşim
  yazımı, var olan bir yerleşim değişince aramayı damgalar (`calls.media_moved_at`, eklemeli ve boş bırakılabilir sütun,
  hiçbir indekste yok; göç `M5CallsMovedAt`); mutabakat damgadan sonraki 45 saniyede "yok" bildirmez (geçişin saatinin
  iki yanında sınırlı). Ayrılma, çıkarma, medya sunucusunun bildirdiği ayrılış ve biten oturum eskisi gibi hemen
  işler. *Açık kalan iki nokta, gerçek medya sunucusuyla karar verilir (`m5-e2e-media`):* (a) LiveKit odayı kendi
  süreleriyle kapatır (son kişi ayrıldıktan 15 sn, kimse katılmadıysa 60 sn sonra); o an hâlâ "katıldı" görünen
  korunmuş bir koltuk varsa arama protokolün satırı gereği "başarısız" biter. İki seyrek durumda kart "tamamlandı"
  yerine "başarısız" yazar: dönenlerin hepsi 45 saniye içinde kapatırsa (grup araması) ve hiç kimse dönmezse
  (yaklaşık yarısında). Çare adayı: ürünün kurduğu odaya kendi sürelerini vermek (ürün odayı zaten kendisi siler).
  (b) Süre 45 mi, ~90 saniye mi: henüz yeniden başlamamış bir `api` düğümü eski odayı iki geçişte (30–60 sn)
  "hayalet" diye siler ve orada kalanlar o zaman yerini sorar; 45 saniyede bu, yokluk yargısından ancak yarı yarıya
  önce gelir. Uzun süre (a)'yı ağırlaştırır; ikisi birlikte ölçülüp karar verilir. *Kabul edilen:* ikinci bir medya
  düğümü, aramalar sürerken `api` düğümleri sırayla yeniden başlatılarak eklenirse yeni düğüme yerleşen yeni bir
  arama, henüz başlamamış bir `api` düğümüne düşen bir istekle oradan taşınabilir (bilinmeyen düğüm sağlıksız
  sayılır; T6) ve bölünebilir: işletim belgesi söyler, ekleme de sakin saatin işidir (aramaların ilk açılışında bu
  olmaz: medya düğümü olmayan düğümün taşıyacak yeri yoktur). Kökten çaresi P45'in izleme listesindedir (1 ve 3).
  İstemcinin "aramam nerede" taşıması günlüğe yazmıyor ve sayılmıyor (kendi kopyası): `m5-admin-media`'ya not.
- **P47. Yöneticinin ekranlarından çıkan üç karar (2026-12-15).** `m5-admin-media`'nın incelemesinden. (a) *Push
  kuralının işi de tek satır olur.* P41 (1) "push kuralının kalıbı iz bırakmaz" diye varsaymıştı; yanlıştı: kural her
  otuz saniyede işini tamamlayıp yenisini ekliyor (push açıkken günde ~2.880 tamamlanmış satır, yedi gün saklanır;
  yöneticinin iş listesini doldurur). Arama zincirlerinin yaptığı gibi aynı satırı yeniden zamanlar; el değiştirme
  kuralı (P39 a) ve testleri aynı kalır. (b) *Yöneticinin yanıtlarına iki eklemeli alan:* canlı arama listesinde
  çıkarılan kişinin satırında çıkaran (plan söz vermişti; yalnız yöneticinin kaydında, kullanıcıya dönen ortak kayıtta
  değil) ve medya düğümünde sağlıksızlığın nedeni (kapalı küme; sunucu ikisini de biliyor). OpenAPI belgesi ve kilit
  kendi commit'lerinde. (c) *Bekleyen toplantı bağlantısı (P43 h) yalnız o sekmedeki çıkışta silinir.* Oturumu başka
  yerden biten sekmede (başka sekmedeki çıkış, iptal, süre dolması) bağlantı kalır: süresi dolmuş oturum, e-postadan
  bağlantıya tıklayan kişinin en olağan hâlidir ve oturum açınca toplantıya girebilmelidir. Paylaşılan bilgisayarda
  kalan durum (başkasının bekleyen sekmesinde oturum açan kişi) katılmadan önceki denetimle karşılaşır; kabul edildi.
  (a) ve (b) `m5-admin-followups`'ındır.
- **P48. Medyanın gitmesi ayrılış değildir (2026-12-15).** Gerçek medyalı toplantı akışlarının bulduğu en önemli
  kusur. Protokolün durum makinesi "bu koltuğun LiveKit oturumunun ayrıldığı (webhook ya da mutabakat)" olayını kişinin
  ayrılışıyla aynı satırda tutar: koltuk hemen "ayrıldı" olur ve bire bir arama biter. Oysa medya kitaplığı, kısa
  kesinti kurtarması tutmayınca yaptığı tam yeniden bağlanmada önce eski oturumu bırakır, sonra yeniden katılır (ağ
  değişimi, uzunca kesinti; sayfa yenileme de aynı olayı doğurur): sunucu koltuğu bitirir, yeniden katılan oturumun
  koltuğu kalmaz, kişi aramanın dışındadır; bire bir aramada arama iki taraf için de biter. P40'ın ("bağlantısı giden
  cihaz geri gelir") sözü bu yüzden tutmuyor. Karar: **koltuk yalnız kişinin kendi isteğiyle (ayrıl), çıkarmayla,
  üyeliğin ya da oturumun bitmesiyle, koltuğu başka cihazın almasıyla ve aramanın bitmesiyle hemen biter.** Medya
  sunucusunun bildirdiği ayrılış ya da geçişin gördüğü yokluk koltuğu bitirmez: koltuk "medyası şu andan beri yok"
  diye işaretlenir ve aynı koltuğun yeni bir medya oturumu katılmazsa **45 saniye** sonra "ayrıldı" olur (P46'nın
  süresiyle aynı tek sayı; P46 bu kuralın özel hâlidir). Bire bir aramada öteki kişi o süre boyunca aramada kalır ve
  karşı tarafın bağlantısının koptuğunu görür. Medya sunucusunun kendi oda süreleri bu süreden kısa olmamalıdır
  (P46'nın açık noktası a ile birlikte çözülür). Protokolün satırı buna göre değişir (tel biçimi değişmez).
  `m5-calls-media-gone` kurar; gerçek medyalı arama akışlarının sonucu geldikten sonra başlar.
- **P49. Rolü değişen kişi bunu okumayla öğrenir, okumayı da ipucu başlatır (2026-12-15).** Olağan bir toplantıda
  yardımcı sunucu yapılan kişi denetimlerini görmüyordu: ipucu rol taşımaz (rol HTTP'dedir), toplantı görünümü de
  yalnız sunucular için ya da kişiler paneli açıkken okur. Karar: sözleşme değişmez. Kişinin kendi satırı değişince
  giden ipucu (durumu, kendi durumu ve koltuğu değişmemiş, sürümü yeni) çekirdeğe "satırımda ipucunun göstermediği bir
  şey değişti" der: çekirdek aramayı bir kez okur ve rol geçerli aramanın görünümünde güncellenir; toplantı görünümü
  rolü oradan alır. Başkalarının satır değişiklikleri kişiye ipucu göndermediği için kalabalık toplantıda okuma
  dalgası doğmaz (paket bunu gösterir). `m5-call-role-read` kurar.
- **P50. P49'un yolu tutmadı; rol değişikliği kişiye medya sunucusundan ulaşır (2026-12-15).** P49 "sürümü yeni,
  gösterdiği hiçbir şey değişmemiş kendi ipucu = satırım değişti" diyordu. Liderin varsayımı yanlıştı: ipucundaki
  sürüm bütün aramanındır; başkalarının her katılışı, ayrılışı ve medya yazımı onu yükseltir ve bu değişiklikler
  cihaza ipucu göndermez. Toplantıdaki cihaz bu yüzden hemen her zaman eski bir sürüm tutar. Düğümler arası bağlantı
  yeniden kurulunca sunucunun onarımı her katılımcıya kendi ipucunu güncel sürümle yeniden gönderir: o düğümdeki
  bütün toplantıların bütün cihazları kuralı geçer ve aramayı (bütün katılımcı listesiyle) aynı anda okur; her düğüm
  yeniden başlatmasında bir okuma dalgası. Aynı kural kişinin kendi medyası her bağlandığında da bir okuma doğurur.
  `m5-call-role-read` bunu kurdu, okuyucusu buldu; **paket birleştirilmedi.** Karar: rol değişikliği, webinardaki
  yükseltmenin zaten izlediği yoldan gider. Koltuğu olan bir kişinin rolü değişip medya izinleri değişmiyorsa
  (olağan toplantıda yardımcı sunucu yapma ve geri alma) sunucu, değişiklik işlendikten sonra medya sunucusuna o
  katılımcının üst verisini (yalnız rolün adı) yazar; kitaplık bunu kişinin kendi sayfasına bildirir ve sayfa aramayı
  **bir kez** okur. Gösterilen rol hep okumadan gelir, üst veriden değil. Medya sunucusuna yazılamazsa rol yine
  değişmiştir, kişi sonraki okumasında öğrenir; sunucunun isteği bu yüzden düşmez. Çekirdeğin P49 kuralı kaldırılır:
  ipucu yeniden hiçbir okuma başlatmaz. Sözleşme değişmez. Medyası o anda yeniden bağlanan kişinin rolü de birkaç
  saniyede doğru olmalıdır (paket nasıl olduğunu gösterir). `m5-call-role-signal` kurar; `m5-call-role-read`'in
  ucundan başlar ve onun kuralın çevresinde kurduklarını (toplantı görünümünün cümlesi, kimin ipucu aldığını
  sabitleyen sunucu testi, panel adımı olmayan akış) korur.
- **P51. Kabuğun gerçek aramadaki senaryolarından çıkanlar (2026-12-15).** (a) *Düzeneğin medya düğümünde Windows
  oturum açması kapatılır.* Web düzeneğinin medya düğümü onu açık bırakıyordu; kabuğun ilk sayfası oturum açma
  sayfasıdır ve sessiz Windows denemesi WebView2'ye bir kimlik sorusu getirdi: yazarın ilk altı koşusunda Windows'un
  kimlik penceresi kabuğun penceresinin üstünde, sahibin ekranında açıldı (dokunulmadı; kabukla birlikte kapandı;
  sahibe söylendi). Kabuk düzeneği kendi düğümünde kapattı ve düğüm hâlâ soru soruyorsa kabuk başlatmayı reddediyor;
  web düzeneğinin dosyasındaki ayarı lider, o dosyaya dokunan arama akışları birleşirken ekler. (b) *Arama sırasında
  sayfa yenilenirse:* P48'den sonra koltuk kalır; yenilenen sayfanın kendi koltuğunu bulup kendiliğinden geri
  dönmesi P48'in paketinde (`m5-calls-media-gone`) karara bağlanır; senaryo ikisini de kabul edecek biçimde yazıldı
  ve bugünkü kusuru adıyla sabitler. (c) *Tarayıcı kısayolları (F5 ve ötekiler) şimdi kapatılmaz:* P48'den sonra
  yenileme aramayı götürmez; kısayolların masaüstünde tümden kapatılması (bul, yazdır, yenile) pilotun geri
  bildirimiyle karar verilecek bir kullanım sorusudur. (d) *Sayfa süreci çökerse kabuk bugün yalnız günlüğe yazar,
  sayfayı yeniden yüklemez:* pencere boş kalır. Küçük bir paket (`m5-shell-crash-reload`) kabuğa, döngü korumasıyla
  bir kez yeniden yüklemeyi öğretir; P48'in paketinden sonra başlar ki arama da geri gelsin. (e) Pencere gerçekten
  öndeyken sayfada yanıtlanan zil ve ekran paylaşımı yalnız CI koşucusunda sınanabilir: `m5-ci-media`'nındır.
  (f) Sessiz Windows oturum açmasının, bölgenin otomatik oturuma izin vermediği yerde Windows'un kimlik penceresini
  göstermesi bilinen bir sorudur (M1; sahibin pilot yeri konuşmasındaki kararı); burada değişmedi.
- **P52. Gerçek arama akışlarından çıkan kararlar (2026-12-15).** (a) *Yenilenen sekme koltuğunu kendiliğinden geri
  alır.* Koltuğu kendi yenilenmesine dek tutan sekme (gerçek bir yenileme; sayfa gittikten sonraki 60 sn içinde)
  aramayı okur ve sormadan bir kez yeniden katılır: yenileme kişinin o sekmedeki kendi eylemidir ve aramada kalma
  isteği varsayılır. Protokolün koltuk kuralı 5 bir cümle alır. Geri dönüşte **mikrofon sayfa giderkenki hâlindedir
  ve hiçbir zaman ondan açık değildir; kamera kapalıdır** (paketin kodu mikrofonu açık döndürüyor: `m5-calls-media-gone`
  düzeltir; sessizdeki kişi yenileyince sesi açılmamalı). Kopyalanan sekme ve tarayıcının geri getirdiği oturum koltuk
  almaz (kurulu). (b) *Kapanan sekme:* sayfa giderken medya sunucusuna "ayrıldım" demesi bugün kapalıdır (yenilemenin
  aramayı bitirmemesi için) ve bire bir arama, medya sunucusu kişiyi gitmiş bulunca biter (~21 sn). P48 kurulunca bu
  bildirim yeniden açılır: öteki taraf gidişi hemen görür ve koltuk 45 sn sonra ayrılmış sayılır. Kabul edildi: sekmesini
  kapatan kişinin karşısındaki, kendisi kapatmazsa o süre boyunca "bağlantı koptu" görür. (c) *P46'nın iki açık noktası
  kapandı:* ürünün kurduğu odalar kendi sürelerini taşır (120 sn; medya sunucusunun 15/60 sn'lik süreleri ürünün
  yargısından önce odayı kapatıp aramayı "başarısız" bitiriyordu: üç koşuda üç); 45 sn kalır (kalanlar medya sunucusu
  döndükten en çok 27,9 sn sonra ve birbirinden en çok 1,4 sn arayla döndü; istemcinin geri çekilmesi aralığı 36 sn ile
  sınırlar). ~90 sn'nin gerekçesi olan iki `api` düğümlü "hayalet silme" durumu bu düzenekte üretilemez: M7 tatbikatı.
  (d) *RED (T17):* pazarlık edilir ve gönderilir (paket başına ses yükü RED kapalı koşunun yaklaşık iki katı: 187,5 B
  ve 91,9 B); T17'nin denetimi kapandı. (e) *Grup aramasında bandın kimin içeride olduğunu söylemesi M5'te yapılmaz:*
  aramanın görünümü katılımcı taşımaz ve aramaların boşta parçası dolmak üzeredir (24,29 / 25 kB); bant aramanın
  sürdüğünü ve "bu cihazda"yı söyler. Sonraki kullanım listesine. (f) *Testler derlemenin koştuğunu koşmalıdır:* grup
  başlığındaki "ara" düğmesi derlenmiş uygulamada hiç gelmiyordu ve birim testleri yeşildi, çünkü testler React
  derleyicisini koşmaz. `m5-web-test-compiler` testleri derleyiciyle koşturur ve düşenleri onarır; aynı paket bir
  akıştaki yarışı (A18'in yuva sayımı; üç tam koşuda bir düştü) ve düzeneklerin eski derlemeyi yeniden kullanma
  tuzaklarını da kapatır (web düzeneğinin paylaşılan varsayılan klasörü; masaüstü düzeneği klasöründe derleme varsa
  yenisini yapmıyor: lider birleşik ağaçta eski derlemeyle koşup yanlış sonuç okudu, sonra silip yeniden koştu).
- **P53. Rol bildiriminin incelemesinden çıkan kararlar (2026-12-20).** `m5-call-role-signal` yazıldı ve incelendi
  (yeni yardımcı sunucu 75–91 ms'de haberdar oluyor; kendisiyle ilgili bir şey değişmeyen cihaz toplantıda hiç okuma
  yapmıyor). Okuyucunun liderlik bulguları: (a) *İlk medya oturumundan önce değişen rol kayboluyordu* (katılım yanıtı
  ile kişinin ilk medya oturumu arasında yapılan değişiklik hiçbir oturuma ulaşmaz) *ve yeniden katılan her oturumun
  yaptığı okuma bütün katılımcı listesini taşıyordu.* Karar, ikisi birlikte: sayfa, kendi **her** medya oturumu
  bağlandıktan sonra (ilki dahil) bir kez okur; bu okuma da, rol bildiriminin başlattığı okuma da **ucuz okumadır**:
  kişinin çalan ve süren aramalarının listesi (koltuk ve rolüyle; katılımcı listesi yok). Toplantının büyüklüğü
  okumanın boyutunu değiştirmez; medya düğümü yeniden başlayınca katılımcı başına bir ucuz okuma olur. (b) *Bildirimin
  değeri her yazımda değişir:* rolün adı, iki nokta ve değişiklik anındaki arama sürümü (iki isteğin yazımları medya
  sunucusuna ters sırayla varırsa sonraki gerçek değişiklik aynı değeri yazıp hiçbir olay doğurmayabiliyordu). Sayfa
  değeri yine okumaz: canlı oturumda kendi üst verisinin her değişmesi "oku" demektir. (c) Boyutlar birleşik ağaçta
  ölçülür (medya kitaplığı parçası 149,51 / 150 kB: dar).
- **P54. CI'daki medya işinin incelemesinden çıkan kararlar (2026-12-20).** (a) *M5'te kabuktan ekran paylaşımının
  otomatik sınaması yoktur:* WebView2'nin seçicisini dürüstçe süren bir senaryo yazılmadı (P51 e bunu yanlışlıkla
  `m5-ci-media`'ya vermişti; o paket senaryo yazmaz). Kabuktan paylaşımı laboratuvar gününde (`m5-lab`) ve pilotta
  bir kişi sınar; elle başlatılan yoklama iş akışı seçicinin listesini okur (*düzeltme, 2026-12-21, kapanış denetimi:*
  yoklama yalnız gözlemdir ve hiçbir koşusunun seçici listesi kayıtlı değildir; listeyi ilk kez bir kişi görür, pilot
  6.7). (b) *Masaüstü iş akışının kapsamı*
  `deploy/livekit/` (sabit sürüm yükselince) ve `clients/apps/web/src/features/calls/` (gerçek arama adımının
  koşturduğu kod) ile genişler; sunucunun medya ve arama kodunu her gönderimde web'in medya işi korur.
- **P55. Çöken sayfa aramaya kendiliğinden dönmez (2026-12-20).** `m5-shell-crash-reload` yazıldı ve incelendi:
  sayfanın süreci çökünce kabuk sayfayı kendisi geri getiriyor (aşağıdaki durum kaydı). P51 d bu paketi "arama da geri
  gelsin" diye P48'in paketinden sonraya koymuştu; yazıldığı hâliyle geri gelen sayfa koltuğunu almaz, çünkü P52 a'nın
  yeniden katılması sayfanın düzenli giderken yazdığı işarete dayanır ve çöken süreç onu yazamaz. *Karar:* M5'te böyle
  kalır. Sayfa yaklaşık bir saniyede geri gelir; 1:1 ve grup aramasında konuşmanın bandı aramayı buraya almayı sunar
  (tek tıklama), bağlantıyla girilen toplantıda kişi bağlantıyı yeniden açar. *Gerekçe:* çöküş seyrektir; kabuğun ölen
  sayfanın aramasını geri gelen sayfaya vermesi köprüyü ve sayfayı değiştirir ve yeni bir "kendiliğinden katılma" yolu
  açar (mikrofonun ve kameranın hâli, 60 sn sınırı, iki kez katılmama yeniden düşünülür). P51 d'nin o cümlesi bu
  kararla değişir. *Sonraki UX listesine:* pilot çöküş görürse, sayfa işaretini arama sürerken tutar ve kabuk çöken
  sayfayı yenileme olarak yükler; köprü değişmeden P52 a'nın yolu çalışır. `call-crash`'in süreleri P48'in paketi
  birleşince yeniden ölçülür ve iki belgedeki sayılar yenilenir.
- **P56. "Yanıt vermeyen sayfa" yolu ölçülemedi ve M5'te kovalanmaz (2026-12-20).** Kabuk, sayfanın işleyicisi 40 sn
  içinde iki kez "yanıt vermiyor" diye bildirilirse sayfayı yeniden yükler; bu yol yalnız birim sınamasıyla sabittir.
  Düzeltme turu gerçek sayfada denedi: sayfa kilitlendi, 85 sn'de tek bildirim gelmedi. Chromium bu bildirimi sayfa
  görünmüyorken ve bir DevTools istemcisi bağlıyken vermez; kabuk kendi sayfasına her açılışta DevTools protokolüyle
  bağlanır. Bunun "bağlı" sayılıp sayılmadığı geliştirme makinesinde sınanamaz (işletim sisteminden girdi gönderilmez).
  *Karar:* kod kalır, belgeler "ölçülmedi" der. **M7'nin izleme listesine:** donan sayfayı kabuk duyuyor mu (gerçek
  masaüstü olan bir makinede bakılır); duymuyorsa kabuğun kendi nöbetçisi (süreli bir betik yoklaması).
- **P57. `m5-calls-media-gone`'ın incelemesinden ve dalga 3'ün biçiminden çıkan kararlar (2026-12-20).**
  (a) *Ölçüm iki pakettir, art arda, makine ayrılmışken:* `m5-measure-calls` (2., 3., 5. ve 6. satırlar: gerçek
  tarayıcılar, kabuk, gerçek medya sunucusu) ve `m5-measure-load` (9. satır, 4. satırın tatbikat koşusu ve
  devredilenler: kişi başına iki cihazlı dalga, çok düğümlü yeniden duyuru aralığı, onay almayan iki gönderim, kaos
  raporunun yeni sayacı). Laboratuvar da ikiye ayrılır: `m5-lab` medyadır (7. satır, 2. satırın iki makineli ayağı,
  8. satırın gerçek WebView2 istemcisi); push'un laboratuvar ayağı (10. satır b) sahibin çıkış yanıtını bekleyen küçük
  bir pakettir. (b) *5. ve 6. satırların yapay katılımcıları yük aracından değil, web düzeneğinin sahte aygıtlı gerçek
  tarayıcı sayfalarıdır* (§6'nın cümlesi buna göre değişti): tarayıcı yayıncısı anahtar kare isteğini yanıtlar
  (Spike A'nın aracı yanıtlamıyordu) ve geliştirme makinesine yeni bir şey indirilmez. Koşu, yayıncılar sağlıklıyken
  sayılır (kendi gönderim istatistiklerinden yazılı bir kuralla); makine 24 sağlıklı yayıncıyı kabuğun yanında
  taşıyamıyorsa paket bunu sayılarla söyler, yayıncıları sessizce inceltmez. (c) *9. satırın arama yükü:* saniyede beş
  arama kurulur, her biri yaklaşık yirmi saniye yaşar (yüz canlı arama); istemciler bir cihazın telde yaptığını yapar
  ve medya taşımaz; medya sunucusu kurulumdaki gibi yapılandırılmış ve çalışır durumdadır (düğümün oda, belirteç ve
  mutabakat işi ölçümün içindedir). P48'e göre medya oturumu hiç olmayan koltuk alındıktan 45 sn sonra yargılanır;
  yirmi saniyelik arama ondan önce biter. Tohum sistem diskindedir (150 GB'ın altında; başka diske yazılmaz), ölçeği
  kayda yazılır. (d) *4. satırın (c) ayağı P48 ile yeniden okunur:* kaybolan bir ayrılış bildirimi aramayı asılı
  bırakmaz, ama sınır artık altmış saniye değildir: mutabakat yokluğu bir geçişte görür ve koltuğun 45 saniyesi ondan
  sonra işler; arama en geç 30 + 45 + 30 saniyede kapanır. Tatbikat bunu ve kaybolan oda bitişinin kendi yolunu ölçer;
  kapanış denetimi satırı bu sınırla okur ve sahibe kapanışta söylenir. (e) *Sessiz kesintide süre medya sunucusunun
  bildiriminden sayılır.* İnceleme, mutabakatın hâlâ listelenen eski oturumu görüp işareti sildiğini ve sürenin iki
  kipli olduğunu düşünmüştü; ölçüm bunu reddetti (dört koşu: LiveKit 1.14 kapanan oturumu listelemez; sunucu koltuğu
  bildirimden 64–70 sn sonra bitirdi, protokolün 45–75 sn'sinin içinde). Aynı oturumu gösteren liste işareti
  kaldırmaya devam eder: kısa kesintide sürdürülen oturum kimliğini korur ve onu koruyan budur. (f) *Aramada kalan
  kişinin yaşadığı ayrı bir pakettir (`m5-calls-peer-cut`).* P48'in "öteki kişiye bir iki saniyede söylenir" kuralı
  sayfası kapanan kişide tutuyor (27–34 ms), sessizce kopanda tutmuyor: kalan kişinin sayfası bunu medya sunucusu
  bildikten 20–30 sn sonra söylüyor ve kendi medya oturumu da 36–40 sn sonra düşüp yaklaşık 19 sn'de geri geliyor
  (üç koşu; süreler koşudan koşuya aynı). Neden bilinmiyor: ürün, kitaplık, medya sunucusu ya da akış düzeneğinin
  kesme biçimi olabilir; paket önce bunu ayırır. Bunun için sözleşme değişmez (ipucu alanı, proto, OpenAPI yok);
  onarımdan sonra not hâlâ geç kalıyorsa kabul ile kendi sinyalimiz arasındaki seçim liderindir. (g) *Medya kitaplığı
  parçasının 150 kB'lik sınırı bir paketle yükseltilmez* (birleşik ağaçta 149,51): sığmayan onarım ölçümüyle ve
  parçadan neyin çıkabileceğiyle lidere gelir.
- **P58. Yarım kalan paketlerin sonuncularının ve pilot kılavuzunun incelemesinden çıkan kararlar (2026-12-20).**
  (a) *Pilotta kısıtlı ağ, tek sunucu:* yalnız TCP 443'e çıkabilen istemci Yankı'nın kendisine de oradan ulaşmalıdır
  (web uygulaması ve aramanın sinyali ikilinin adresinden gelir). K10'un cümlesi (tek makinede kısıtlı ağ ikinci bir
  adres ister) doğrudur; kılavuzun ilk yazımındaki "Yankı 8443'te kalırsa ikinci adres gerekmez" kısaltması yanlıştı
  (inceleme buldu, düzeltildi). Kılavuz üç yolu sahibin kararı olarak koyar: kısıtlı ağ pilotun dışında; Yankı 443'te
  ve TURN ikinci bir adreste (K10'un biçimi; laboratuvarda denenmedi); Yankı 8443'te kalır ve ağ ekibi kısıtlı ağdan
  8443'ü de açar. *Liderin önerisi:* katılımcılar kurumun kendi ağındaysa ilki; kısıtlı ağdan da katılınacaksa
  üçüncüsü, çünkü laboratuvarın 7. satırda ölçtüğü biçim odur (istemci ikilinin adresine ulaşır, medya düğümüne
  yalnız 443'ten); ikincisi, sahibin vereceği ikinci adresle laboratuvarda denenmeden önerilmez. Seçim, pilotun yeri
  konuşulurken sahibindir. (b) *Pilot haftasında bir masaüstü güncellemesi yayımlanır:* M4'ün adlı sapması standart
  kullanıcının kurulumu **ve güncellemesidir**; kılavuz bunu planlı adım yapar. Hangi anahtarla imzalanacağı sahiple
  açıktır (üretim anahtarı M7 adayından önce kararlaştırılır). (c) *İş parçacığı havuzu tükenince zamanlayıcılar
  gecikir.* Çok düğümlü testlerin avında, havuzun bütün iş parçacıkları meşgulken (işlemciye bağlı yerel bir arama
  gibi) arama süre sınırının ve küme bağlantısının zamanlayıcılarının 0,75–0,85 sn geç ateşlendiği ölçüldü; bir
  turda "hiçbir düğüm yanıt vermiyor" testi makinede duraklama yokken sınırını 46 ms aştı. Kalıcı denetim artık
  çalışma zamanına dört işlemci söyler (koşucunun sayısı) ve bu duyarlılığı kapsamaz. Arama sıcak yoldur ve ölçümsüz
  değiştirilmez: **M7'nin izleme listesine** girer (iki ile dört işlemcili bir düğümde, işlemci sayısından çok
  eşzamanlı yerel aramada arama süre sınırı ve küme kalp atışı). (d) *B13 açık madde olarak taşınır:* "geri dönüş"
  akışı kısıtlı koşullarda yaklaşık yetmiş koşuda bir düştü, nedeni bulunamadı (tek başına yirmi, bütün olarak otuz
  koşuda yinelenmedi); akış artık gördüğü her okumayı yazar. Yeniden düşerse o çıktıyla küçük bir pakete verilir;
  CI'da düşerse lider işi bir kez yeniden koşturur. (e) *Arama ve medya ölçerleri dakikalık seride yoktur*; yönetim
  ekranı onları göstermez ve pilot her sabah günlük olaylarını ve SQL'i okur. M7'nin "yönetimde arama kalitesi" işine
  eklenir. (f) *12. satırın üç konusu işletim belgesinde yoktu* (Edge'in uyuyan sekmeleri, sesin tıklamasız
  çalması, ses için DSCP): `m5-ops-line12` yazar ve satırın bütün konularını belgeye karşı denetler. (g) *Arama
  yüzeylerinin React derleyicisinden muafiyeti M5'te kalır;* yerine konuşma başına bir seçici görüntüsü, arama
  paketleri bittikten sonraki bir işin konusudur (sonraki liste). (h) *Test veritabanı artıklarını lider siler:*
  paylaşılan LocalDB örneğindeki `yanki_test_` ve `yanki_hosttest_` adlı artıkların adı hangi paketin olduğunu
  göstermez; paketler silmez, lider hiçbir paket takım koşturmuyorken siler.
- **P59. Medya düğümünün anahtarı değiştikten sonraki dakika M5'te kabul edilir (2026-12-20).** `m5-ops-line12`'nin
  incelemesi buldu: birden çok `api` düğümlü kümede `yanki media-node set-key`'den sonra en çok altmış saniye boyunca
  `api` düğümleri o medya düğümü için farklı anahtar tutar (anahtar süreç başına altmış saniye önbelleklenir); bir
  düğümün verdiği belirteç, sinyali öteki düğümün vekiline düşerse 401 alır ve kitaplık yeniden denemez: o dakikada o
  medya düğümünde yeni başlayan bir arama katılamayabilir. Karar: M5'te ürün değişmez. Kural "anahtar, düğümde arama
  yokken ve sakin bir saatte değiştirilir"dir ve işletim belgesi dakikayı açıkça söyler (`m5-media-proxy`'nin birinci
  kararının devamıdır). Dakikasız değişim (vekilin bir önbellek ömrü boyunca önceki anahtarı da kabul etmesi ya da
  önbelleğin küme üzerinden düşürülmesi) M7'nin izleme listesindeki iki anahtarlı geçişle birlikte ele alınır.
- **P60. Pilot ortamı: sahibin yanıtları ve liderin okuması (2026-12-20).** Pilot kılavuzunun koyduğu kararlara
  sahibin yanıtı: pilot senaryoları **önce laboratuvarda** denenir (liderin erişebildiği yer orasıdır); olmazsa
  şirketin sınama ağı (lider oraya erişemez) ya da çok ucuz bir bulut ortamı. Seçilen yere "pilot ortamı" denir;
  medya sunucusu oradadır; katılımcılar dizin kullanıcılarıdır, çoğu şirket ağındadır, misafirler de olacaktır;
  tarih "hazır olunduğunda"dır; kendi kuran kişi için dışarıda bir bilgisayar gerekirse sahip ayarlamaya çalışır.
  *Liderin sahibe söyledikleri:* (a) hesabı olmayan dış misafir bu sürümde toplantıya giremez (K9: misafir ve lobi
  v1.1'dedir); pilotta misafire geçici bir dizin hesabı açılır; (b) laboratuvar sahibin bilgisayarının arkasındadır:
  sahibin kendi tarayıcısı oraya değişiklik olmadan ulaşır, başka bilgisayarlar ancak o bilgisayardan yönlendirmeyle
  (sahibin kararı ve işlemi) ya da bulutta ulaşır. *Sıra:* ölçümler ve laboratuvar günü; laboratuvarda **pilot
  provası** (her şey kılavuza göre kurulur, 6.7'nin çizelgesi istemci makinesinde gerçek tarayıcı ve kabukla
  koşturulur); sahibin kendi bilgisayarından gerçek kamera ve kulaklıkla denemesi; başka kişiler ve misafirler için
  yol (yönlendirme ya da bulut) o gün birlikte seçilir. *Sahibin izni (aynı gün, "lab ortamında istediğini
  yapabilirsin. artır ve ekle"):* lider sınama düğümünü laboratuvar günü ve pilot süresince büyütür (sekiz işlemci,
  16 GB; iş bitince eski boyutuna döndürür ve doğrular) ve dizindeki sınama biriminde kullanıcı sayısını artırır
  (liderin kendi sınırı: en çok on iki kullanıcı ve iki grup; parolalar bellekte üretilir, iş bitince silinir).
  Laboratuvardaki özen kuralları yerinde durur; paketler makine boyutu değiştirmez (lider yapar). Bu izin
  laboratuvarın dışını kapsamaz: sahibin bilgisayarında yönlendirme ya da güvenlik duvarı değişikliği, bulut hesabı
  ve harcaması, laboratuvardan push hizmetlerine çıkış (push ayağından önce ayrıca sorulur). *Güncelleme anahtarı
  (P58 b'nin açık sorusu):* pilot için pilot ortamında betikle üretilen, yalnız pilota özel bir anahtar kullanılır
  (liderin kararı; sahipten bir şey istenmez); üretim anahtarı M7 adayından önce kararlaştırılır. *Bakım penceresi:*
  laboratuvarda lider seçer.
- **P61. Sessiz kesintide kalan kişinin yaşadığı ürünün değil, akış düzeneğinindi (2026-12-20).** `m5-calls-peer-cut`
  P57 f'nin sorusunu ayırdı. Düzeneğin kesmesi, kopan kişinin tarayıcı bağlamında "çevrimdışı" anahtarını açar; iki
  sayfa aynı tarayıcı sürecini paylaşınca bu, öteki sayfanın bütün trafiğini onlarca saniye duraklatıyordu: ayrılış
  bildirimi 26 sn, onun başlattığı yeniden pazarlığın yanıtı 27 sn geç geldi; kitaplığın 15 sn'lik pazarlık süresi
  dolunca sayfa oturumunu bırakıp yeniden katıldı. Kanıt üç saatli bir zaman çizelgesidir (medya sunucusunun günlüğü,
  düğümün günlüğü, kalan sayfanın kendi kaydı) ve iki karşı deneydir: kopan kişi kendi tarayıcı sürecindeyken aynı
  kesmede, ve o süreç kimliğiyle öldürüldüğünde (düzeneğin bozamayacağı kesme), kalan kişi medya sunucusunun
  kapanışından on milisaniye sonra haber alır ve tek oturumda kalır. Kabuğun çöken sayfa senaryosu da aynısını
  göstermişti. Karar: **ürün değişmez**; P48'in dördüncü kuralı sessiz kesintide de tutuyor (ölçülen 24–104 ms; akış
  D10 en çok 2 sn'yi ve arama boyunca tek medya oturumunu sınar). Düzenekte kesilebilen her kişi ve misafir kendi
  tarayıcı sürecindedir. Kişinin gördüğü şudur: medya sunucusu sessizce kopan bağlantıya 20–22 sn'de karar verir,
  kalan kişi o süre donmuş görüntüye bakar, sonra cümleyi okur. O yirmi saniyeyi kısaltmak (bağlantı kalitesi "kayıp"
  olunca erken bir not) sonraki kullanım listesindedir. Açık bırakılanlar: bir bağlamın çevrimdışı öykünmesinin öteki
  bağlamı neden duraklattığı saptanmadı (tarayıcının işi; bildirilmedi); gerçekten duraklayan bir ağda kitaplığın
  15 sn'lik pazarlık süresi aynı ayrılıp yeniden katılmayı yapar (kitaplığın davranışı; dokunulmadı). Pilot
  kılavuzunun A9 maddesi ve 6.6'nın dördüncü adımı birleştirmede lider tarafından düzeltildi.
- **P62. Daha az kota, aynı kalite (2026-12-20; sahibin kararı).** Sahip: "kaliteden ödün verilmeyecek ve kota
  tüketimi azaltacak maddelerin varsa onları onaylıyorum." Uygulanan: (1) commit mesajları ve plan kayıtları kısadır;
  (2) paketler yalnız dokunduklarını doğrular, bütün takımlar birleşik ağaçta lider tarafından bir kez koşar;
  (3) ajanlar uzun koşuları az adımla bekler ve yarıda kalırsa devralınsın diye kısa bir ilerleme notu tutar;
  (4) çok küçük iş (tek test, birkaç satır) tek ajandır, farkı lider okur; (5) aynı anda en çok iki ağır paket;
  (6) paketler tek oturumda bitecek boydadır. Değişmeyen: ürün kodunun ve komut içeren belgelerin bağımsız
  incelemesi, gerçek medya sunucusuyla akışlar, gönderim öncesi tam doğrulama ve tarama. Denenecek, ölçülmeden
  söz verilmeyen: düzeltme turunu üçüncü ajan yerine yazanın yapması.
- **P63. İlk ölçüm paketinin dört açık noktası (2026-12-20).** (a) Kabuğun yanıtladığı yüz aramalık koşu 87. döngüde
  nedeni bulunmadan düşmüş ve yinelenmişti. §6'nın kuralına adı konmuş tek istisna olarak, sayfa dökümüyle bir koşu daha
  alındı ve sonucu tutuldu: 11. döngüde düştü ve neden göründü (arayanın kamerası başlatılamadı; bu çiftte 198 döngüde
  2). 3. satır bu çiftte karşılanmadı; nedeni `m5-call-camera-start` arar, koşu ondan sonra yeniden alınır. (b)
  Geçerlilik kuralı sabittir: başkalarının süreçleri için 4 mantıksal işlemci, sayılan aramaların %5'i; sayılar
  görüldükten sonra değişmez. Üç çift, süreçleri kimlikle ayıran sürücüyle yeniden koştu; hüküm o koşulardadır. (c)
  Toplantının 24 yayıncısının çoğu, izleyeni olmadığı için görüntü kodlamadı (LiveKit'in olağan davranışı): yazıldığı
  gibi kabul. 5. ve 6. satır kabuğu yargılar; 25 tam izleyiciye dağıtımı Spike A'nın sayıları ve pilot gösterir. (d) Web
  yanıtlayanda ilk kareden sonraki yaklaşık 1 sn'lik duraklama (yüz aramada 24–41): 2. satırın hükmü metniyle durur;
  küçük bir inceleme işi açılır (`m5-call-first-frames`), sahibe söylendi.
- **P64. Arama kartının zamanı ve kamera koşusunun kuralı (2026-12-21).** (a) Arama kartı bitişi izler: bitiş
  kaydedildikten sonra kart, isteğin iptaline bağlı kalmadan (düğümün kendi ömründe, kendi süre sınırıyla) ve medya
  sunucusu çağrılarını beklemeden yazılır. Uzlaştırma geçişi ağ olarak kalır, protokol değişmez
  (`m5-realtime-missed-message`). (b) Arayanın kamerasının başlamaması 708 deneme döngüsünde ve bizim kodumuz olmadan
  2.900 tarayıcı döngüsünde yinelenmedi; neden açık. Kabuğun yanıtladığı koşu makine ayrılmışken bir kez daha alınır ve
  kural koşudan önce konmuştur: kamera başlamazsa koşu düşer. Sonrasını dökümün adlandırdığı neden belirler: parçayı
  bizim kodumuz durdurduysa ürün hatasıdır ve onarılır; tarayıcı sahte aygıtı kendisi reddettiyse test aracının
  sınırıdır ve 3. satır o çiftte pilotta gerçek kamerayla gösterilir.
- **P65. İki onarımın kararları (2026-12-21).** (a) Okunmamışla ya da atlamayla açılan liste, satırları sonradan
  büyüyünce sonu yalnız yerleştirildiği satırın üstü ekranda kaldıkça izler: M3'ün iniş kuralı önce gelir, liste o
  durumda sonda olmadığını bilir. (b) Arama bitişini izleyen işler isteğin belirtecine değil düğümün ömrüne bağlıdır
  (durdurma başlarken değil, durduktan sonra kesilir); süre sınırı 30 sn ve medya çağrısı başına 7 sn; kartın yazımı
  hiçbir belirteçle kesilmez. (c) Bu onarımın, görülen "canlı mesaj ulaşmadı" kusurunun nedeni olduğu koddan
  çıkarılmıştır, gözlenmemiştir; CI'daki görülüşte istek kesilmiyordu. Eski kodda düğüm kaydıyla yapılan doğrulama
  (`m5-missed-frame-confirm`) sonuçlanana dek kusur kapanmış sayılmaz.
- **P66. İlk karede duraksama: tek bağlantı kalır (2026-12-21).** Neden bulundu (`m5-call-first-frames`): medya
  kitaplığı varsayılan olarak tek eş bağlantısı kullanır; katılan taraf kamerasını katıldığı anda yayınlarsa aynı
  bağlantının yeniden pazarlığı gelen ilk karelerden birini düşürür ve görüntü yaklaşık 1,3 sn durur (web yanıtlayanda
  yüz aramanın 66'sı). İki bağlantıyla yüzde sıfır; ama kamera aramanın 5. saniyesinde açılınca tek bağlantıda da
  yirmide sıfır. Duraksamayı ölçüm düzeneği üretiyordu (kamerayı kabulden yaklaşık 85 ms sonra açar); kişi yanıtladığı
  aramaya kamerası kapalı bağlanır (P40 c) ve bu kadar çabuk basamaz. Karar: aynı gün verdiğim "iki bağlantıya geç"
  kararını geri aldım; kitaplığın varsayılanı kalır (iki bağlantılı kip tam yeniden bağlanmada yakalanmayan iki
  kitaplık hatası üretiyor ve yanıtlayanın ilk sesini yaklaşık 115 ms geciktiriyor). Sürücünün donma sayımı ve geç
  kamera ayarı ana dalda (`c4079195`, `e97e4e09`); iki bağlantılı deneme yerel dalda durur
  (`wp/m5-call-first-frames`, gönderilmez). Açık kalan, sonraki UX listesinde: toplantıya ya da süren aramaya ön
  denetimden kamerası açık katılan kişi ilk saniyede öbürlerinin görüntüsünü durmuş görebilir (denenmedi). 2. satırın
  hükmü değişmez. (*düzeltme, 2026-12-21, kapanış denetimi:* sayılar koşullarıyla kayıt bölüm 22'dedir, paylaşılan
  makinede ve tanıdır; "yaklaşık 85 ms" sonuç dosyalarında p50 89–105 ms, paketin notunda donan aramalarda 83 ms.)
- **P67. Yalnız sekmeye "başka sekmede açık" ekranı: hafifletme (2026-12-21).** `8d83c947`'nin CI'ında ve tek
  yeniden koşusunda aynı akış aynı adımda düştü: sekmenin ikinci belgesi (ilk yüklemeden 0,04–0,6 sn sonra yeniden
  yükleme ya da adres değişimi; *düzeltme, 2026-12-21, kapanış denetimi:* bu aralık paket raporundandır, ölçüm kaydında
  yoktur; paketin notu CI kaydından 0,5–0,8 sn yazar) kilidi dolu buldu. Burada gerçek uygulamayla 3.200 denemede
  yinelenmedi; çıplak bir sayfada, değiştirilmekte olan belgeye kilidin verildiği ve 0,3–13 ms sonra bırakıldığı görüldü
  (700'de 17; *düzeltme, 2026-12-21, kapanış denetimi:* üç sayı koşullarıyla kayıt bölüm 22'dedir; 0,3–13 ms 400'lük
  koşunun on retinindir). CI'daki düşüşün bu olduğu çıkarımdır. İlk onarımı (sayfa giderken bırakılan iz) okuyucu
  reddetti: iz geç kalır ve gerçek ikinci sekmeyi bekletirdi. Karar: (a) belge, kilidi istemeden önce ve alınca sekmenin
  oturum deposuna kayıt yazar. Kilidi dolu bulan yeni belge, kayıt yoksa ekranı hemen gösterir; kayıt varsa en çok 3 sn
  gerçek bir istekle bekler ve tutana yaşayıp yaşamadığını sorar: yanıt gelirse ekran hemen (kopya sekme de böyle),
  kilit gelirse etkin olur. 3 sn'yi yalnız donmuş tutucu, eski sürümün tutucusu ve yayın kanalı olmayan tarayıcı bekler.
  T13'ün kuralları durur: iki motor hiçbir an birlikte çalışmaz, yalnız sekme ek bekleme ödemez. (b) Bir belgenin ilk
  isteği açıkken gelen ikinci isteği onu paylaşır (ayrı, gerçek bir kusurdu; CI'ın nedeni değil). (c) Düşen akış, açık
  her sayfanın kilit durumunu yazar: koşucudaki bir sonraki düşüş kendini açıklar. Etkiyi yalnız koşucu gösterir.
- **P68. "Canlı mesaj ulaşmadı" doğrulaması (2026-12-21).** Eski kodda, düğüm kaydıyla, her biri yeni konuşmada ve taze
  düğümde 434 ilk arama (218'i CI'ın biçiminde; *düzeltme, 2026-12-21, kapanış denetimi:* taze düğüm başına üç arama,
  145 düğüm; 218 arayanın ayrıldığı biçimin sayısıdır; koşullar kayıt bölüm 22'de): kusur bir kez bile görülmedi; kartın
  yazımı, duyurusu ve iki üyenin bağlantılarına yazılışı her döngüde kayıtta. Gözlenen başka bir biçim: kapatırken
  başka yere giden sayfanın isteği medya adımında kesilince kart hiç yazılmıyor, uzlaştırma 18–38 sn sonra yazıyordu;
  P65 b bunu kapatır. Hüküm: onarım,
  okunan mekanizmayı ve gözlenen gecikmeyi kapatır; CI'daki tek görülüş "yinelenemedi, açık" olarak kalır. Masaüstü
  senaryosunun dökümü, yeniden olursa mesajın sayfaya ulaşıp ulaşmadığını gösterir; düğüm tarafına kayıt o zaman
  eklenir.
- **P69. Yük ölçümünün kuralları ve 9. satırın hükmü (2026-12-21).** (1) *Dalgalı koşuda Defender:* yeniden bağlanma
  dalgası olan koşuda Defender'ın ağ denetimi ve tarama motoru, dalganın kendi [−5, +15] sn'sinde rakamlarıyla
  listelenir, evreyi atmaz. Yük koşunun kendi bağlantılarının denetimidir, koşunun aleyhine işler ve karşılaştırmanın
  iki kolunda da vardır. M3 aynı süreci katı yargılamıştı (P20 (ho) 2); buradaki dalgalar üç–altı kat büyük ve süreç her
  birinde görünüyor. Pencere genişletilmez: iki cihazlı dalgalar onu aşar ve "bozulma altında" okunur. (2) *Hüküm kuralı
  değişmez:* 9. satır M3'ün kuralıyla, aramalı üç geçerli geçen koşuyla yargılanır. Paket bir çiftle dönmüştü; sayılar
  görüldükten sonra kural gevşetilmedi, iki koşu daha alındı. (3) İlk aramalı koşu sayılır (dalga koşularından sonraki
  ilk `load`; tohum ve örnek değişmemişti). (4) Üretecin hız kuralı değişmedi, kaydın 10. ve 11. bölümü için koşu
  eklenmedi: tam dalga fan-out göndericilerini de düşürür ve atlanan gönderimler hızı %1'in kenarında bırakır (dalga
  sürücüsü bunu henüz saymıyor). (5) **9. satır tutar.** Saniyede beş arama kurulurken ve yaklaşık yüz arama sürerken üç
  geçerli koşunun en kötüsü: fan-out onayı p99 1,45 ms, sohbet onayı 3,27 ms (sınır 30), canlı teslim 3,25 ms (sınır
  150); aramasız 1,26 / 3,16 / 3,16. Önce/sonra: kart kendi toplu işinde yazılır (yaklaşık 39 okuma, sıradan gönderimin
  1,4 katı) ve sohbet onayını ölçülebilir değiştirmedi; bağlantı açılışındaki okuma dalgada fark göstermedi (bir geçerli
  okumalı koşuya karşı üç okumasız; *düzeltme, 2026-12-21, kapanış denetimi:* kaydın sözüyle fark gösterilemedi: tek
  geçerli okumalı koşu, boş arama listesi, 5.000 istemci); aramalardan önceki ağaca karşı kopuş sonrası düğüm
  işlemcisi geçerli koşularla anlamlı değil (U = 4, n = 4/6). Yön gerçekse yeniden bağlanma başına yaklaşık 0,6 ms
  düğüm işlemcisidir: arama modüllerinin bedeli sayılır, izlenmez. (6) *Devredilenler:* kişi başına iki cihazla küme
  bağlantısında düşen çerçeve ve taşma 0, kuyruk tepesi sayılan koşularda %25–40 (*düzeltme, 2026-12-21, kapanış
  denetimi:* sayılan koşular tek cihazlıdır, tepe %39–40; kişi başına iki cihaz yalnız bozulma altında koştu, %25 ve
  kayıt dışı bir koşuda %68; geçerli iki cihazlı koşu yoktur, M7'ye). 30.000 bağlantının beklemesiz dalgasında sohbet
  onayının pencere p99'u 29–35 ms (sonda kapalıyken de); o koşuların hiçbiri geçerli değil: M7'nin gerçek donanım
  koşusuna. Onay almayan gönderimler aracın kendi kopardığı bağlantılardadır. Düzenleme senaryosunun dalga içi muafiyeti
  kalır.
- **P70. Tatbikatın bulduğu: çalma yayına dayanıyordu; her düğüm kendi bağlantılarını SQL'den çaldırır (2026-12-21).**
  Tatbikatta (kayıt bölüm 14–15) sınırın içinde kalanlar: kabul öteki cihazı 25 ms'de durdurdu (1 sn); kayıp ayrılış 85
  sn'de, kayıp oda bitişi 90 sn'de kapandı (koddaki sınır 105 sn); yayımlayan düğüm ölünce aranan 1,5 sn'de yeniden
  çaldı (10 sn); yeniden duyuru aralığı 1.890 çalan aramada en kötü 3,4 sn (5 sn). Üç bulgu: (1) düğümler arası bağlantı
  20 sn kopuk kalınca öteki düğümdeki aranan üç denemenin ikisinde hiç çalmadı (*düzeltme, 2026-12-21, kapanış
  denetimi:* yeniden yazılmış araçla, kaydın ana satırında, üç denemenin hiçbirinde çalmadı, P71 de öyle der; "üçün
  ikisi" önceki aracındır). Zil geçişini tek düğüm üstlenir ve küme bağlantısıyla duyurur; bağlantı dönünce çalışan
  onarım da bağlantıya muhtaçtır. Kopukken iptal edilen arama arananı uyarmaz. (2) 2.000'den çok arama aynı anda
  çalarken geçiş en erken biten 2.000'i okur, yenileri 11–16 sn bekler (ürünün ölçeğinin çok üstü, ama yapısal). (3) (e)
  ayağının kanıtı yoktu: akışlar medya sunucusunu yeniden başlatıyor, `api` düğümünü değil; görev dosyasına yanlış
  yazmıştım. Kararlar: (a) protokolün sunucu kuralı (i)'yi her `api` düğümü kendi bağlantıları için SQL'den yürütür: üç
  saniyede bir çalan satırları okur, yalnız kendi bağlantılarına duyurur; üstlenme ve küme yayını yok. (b) Düğüm,
  duyurduğu satır artık çalmıyorsa o kişinin güncel ipucunu bir kez gönderir: kopukken iptal ve başka cihazdaki kabul de
  çalmayı durdurur. (c) Üstlenilen geçiş yalnız süre dolumunu yapar. (d) Okuma bütün çalan aramaları kapsar; 2.000
  sınırı duyuruyu aç bırakmaz. (e) Tel biçimi ve şema değişmez. (f) Kapsanmayan, adlı: bağlantı kopukken oturmuş kişi
  öteki değişiklikleri geç öğrenir; kart ve mesajlar bağlantı dönünce gelir (M2'den beri sohbetin özelliği). Paket
  `m5-ring-own-node`; (e) için akış `m5-e2e-api-restart`.
- **P71. 4. satırın hükmü; çalma onarımının ölçüsü ve adlı kalanlar (2026-12-21).** `m5-ring-own-node` birleşti
  (`5cf46700`; bağımsız okuma ve düzeltme turuyla). Önce/sonra (kayıt bölüm 14–15): bağlantı 20 sn kopukken öteki
  düğümdeki aranan üç denemenin üçünde çalmıyordu, şimdi 2,84–2,89 sn'de çalıyor (sınır 10). Kopukken iptal edilen arama
  29,8 sn çalmaya devam ediyordu, şimdi 2,9 sn'de susuyor. Yeniden duyuru aralığı 1.900 çalan aramada en kötü 3,05 sn,
  3.150'de 3,09 sn (önce 16,6; sınır 5; *düzeltme, 2026-12-21, kapanış denetimi:* 16,6 kaydın attığı bir koşudandır,
  yalnız tanıdır). Bedel: boşta bağlantısı olan her düğüm dakikada 20 deyim, 0 okuma; 1.900 çalan aramada geçiş başına
  yaklaşık 12.550 okuma ve 7,5 ms SQL işlemcisi, küme bağlantısına 0 çerçeve (önce geçiş başına 1.900; *düzeltme,
  2026-12-21, kapanış denetimi:* bedelin ölçüsü ve koşulları `docs/data-model.md`'dedir, Aramalar (M5), "Her düğümün
  yeniden duyurusu"). Kabul ettiklerim: (a) paketin eklediği "bağlantı düşünce hemen bir geçiş" (P70 b'nin sözünün
  ötesinde; kopuştan önce bağlantıdan gelmiş çalmayı hatırlamak için gerekti). (b) Kapanmayan pencere: bağlantıdan
  gelen çalma düğümün kendi geçişinden önce (en çok 3 sn) durur ve durmanın ipucu da kaybolursa (sessizce ölen bağlantı)
  cihaz kendi süresinin sonuna dek çalar, sonra aramayı okur. Kapatmak teslim yoluna dokunmayı gerektirirdi; protokole
  yazıldı. (c) Bağlantı kopukken başka düğümdeki kabul öteki cihazı bir geçişte (yaklaşık 3 sn) susturur; 4 (b)'nin bir
  saniyesi olağan işleyiştir. (d) Son çalma ipucundan bitiş ipucuna süre 7 sn'ye kadar çıkar (duyuru ve süre dolumu
  artık ayrı takvimlerde); cihaz kendi süresinde durduğu için kişi fark görmez; ölçüm aracının eşiği 8 sn oldu. **(e)
  ayağı:** D11 akışı (`calls-node-restart.flow.ts`; düzgün durdurma ve öldürme, onar koşu, 20/20): düğüm 2,5–4,9 sn
  yokken görüntüde en uzun boşluk 0,54 sn (izin 1 sn), sayfalar en geç 5,7 sn'de kendiliğinden bağlandı, arama 80 sn
  sonra da sürüyordu. **Hüküm: 4. satır tutar** ((c)'nin sınırı P48 ile 105 sn'dir; kapanışta sahibe söylenir;
  *düzeltme, 2026-12-21, kapanış denetimi:* koddaki sınır 30 + 45 + 30 sn artı yoklamalar ve geçişlerin kendi
  süreleridir, bir uzlaştırma geçişi 25 sn'ye kadar sürebilir; ölçülen 85 ve 90 sn; 105 sn kesin bir üst sınır
  değildir). Ayrıca: CI'da bir akış düşünce sonraki medya akışlarının da düşmesinin nedeni bulundu ve onarıldı (akışın
  yeniden başlattığı medya sunucusu test sürecine bağlı kalıyordu; `8fe660d3`). İlk düşüşün kendisi koşucunun
  yavaşlığıydı: bir sayfanın oturum sorgusu 2 sn sınırını aştı ve sayfa "Sunucuya ulaşılamıyor" ekranında tıklama
  bekledi (sonraki UX listesine: ekran kendiliğinden yeniden denesin).
- **P72. Laboratuvar günü: 7. ve 2. satırın hükmü, 8. satırın laboratuvar ayağı (2026-12-21).** `m5-lab` iki oturumda
  koştu ve birleşti (`fc4299ff`; bağımsız okuma ve düzeltme turuyla; kayıt bölüm 16–20). Laboratuvar baştan sona
  temizlendi; üç makinenin güvenlik duvarı listeleri başlangıçtakiyle birebir aynı. **7. satır tutar** (istemcinin
  aldığı yön): medya düğümüne yalnız TURN/TLS'ten ulaşan istemcide ilk ses ve görüntü p95 272–320 ms, en kötü 329 ms
  (sınır 3 sn); Edge ve WebView2, yüksüz ve yük yanında; her seride 30 katılımın 30'u TLS aktarımında (*düzeltme,
  2026-12-21, kapanış denetimi:* kısıtlama §6'dan bir yerde ayrılır: etki alanı denetleyicisine giden UDP'nin yalnız ad
  çözümü değil tamamı açıktı, kaydın adlı sapması, bölüm 16; medya düğümüne giden yola dokunmaz). Yalnız UDP kapalıyken
  25 katılım ICE/TCP, 5'i TURN/TLS, en kötü 283 ms. `.local` ile biten TURN adı WebView2'yi de 3,2 sn bekletir (kural
  sürer: böyle ad verilmez). Adlı kalanlar: (a) istemcinin gönderdiği yön ölçülmedi (görev dosyam tek yönü yazmıştı):
  bir sonraki laboratuvar oturumunda istemcinin kamerası açık kısa bir seri koşar, 3 sn'yi aşarsa hüküm yeniden açılır.
  (b) "Yük" hafifti (sekiz yayıncı, düğüm yaklaşık %4; sınır yük üretecinindi): sınıra yakın düğümde TURN/TLS M7'nin
  gerçek donanım koşusuna. **2. satır tutar**: iki makinede p95 383 ms (Edge ile Edge) ve 391 ms (kabuk yanıtlar), en
  kötü 428 ms; tek makinede 507 ve 585 ms (bölüm 4); sınır 2 sn. Davetten zile p95 9–12 ms; iki makinenin saat farkı
  seri boyunca 0,4 ms'den az oynadı. **8. satırın laboratuvar ayağı**: kişisiz koşabilen 24 adımın 21'i geçti; düşen üçü
  ekranında kimse olmayan oturumun sonucudur (Windows pencereyi görünür saymaz, sayfa gizlenmez). Hüküm pilottadır;
  kişiye kalanlar kayıt bölüm 19'da (gerçek bildirim ve düğmeleri, "Rahatsız etmeyin", ekran seçici ve kabuktan
  paylaşım, tepside ve simge durumunda gizli sayfa, çıkışın zorlamasız bitmesi: o oturumda süreç 5,3 sn sonra kabuğun
  kendi sert durdurmasıyla bitti, ayrılış ve sunucudaki durum doğruydu). Kararlarım: (c) webhook ilk oturumda gelmedi
  (medya sunucusu ürünün sınama sertifikasına güvenmiyordu); laboratuvar kurallarına ekledim: sınama kökünün açık
  sertifikası düğümün de güvenilen köklerine konur (temizlikte kaldırıldı). Kılavuza yazıldı: medya düğümü ürünün
  sertifika zincirine güvenmezse aramalar çalışır ama katılma ve ayrılma ürüne 30 sn'lik uzlaştırmayla ulaşır; `doctor`
  söyler. (d) SQL VM'inin kök deposu ilk oturumda bir sertifika kazandı (bizim değil; büyük olasılıkla Windows'un kök
  güncellemesi, başsız Edge'imiz tetikledi): bırakıldı, sahibe söylenir; sonraki ikinci uçlarda Edge arka plan ağı
  kapalı başlar ve sayım yinelenir. (e) Kabul testinin düzeltme turundaki biçimi (etkin güvenlik duvarı deposu, yerel
  kuralları kapatan ilke, bağlı port denetimi yalnız `rtc.udp_port` ile) laboratuvarda koşmadı: provanın kurulumunda
  koşar. (f) `Install-Yanki.ps1` `-Urls`'te virgülü reddeder (ayırıcı `;`). (g) Ürünün arama başlatma sınırı
  (dakikada 10, ani 5) hızlı bir test serisinin her sekizinci aramasını reddetti: kişi için sorun değil; sürücüler 7 sn
  arayla başlatır.
- **P73. Pilot provası laboratuvarda; 7. satırın gönderme yönü; küçük düzeltmeler (2026-12-21).** `m5-pilot-rehearsal`
  birleşti (`2b0be9c8`; bağımsız okuma ve düzeltme turuyla; `docs/m5-pilot-rehearsal.md`, kayıt bölüm 21). Pilot
  `docs/pilot.md` ile baştan sona kuruldu ve **ayakta bırakıldı** (sahibin kendi denemesi ve pilot için; dökümü ve devir
  notu depo dışındadır, sonraki bir paket onlarla kaldırır). `doctor`: 23 denetim, 0 hata, 2 uyarı (dosyalar bilerek
  kapalı); webhook geliyor. Kılavuz 14 yerde düzeltildi; yöneticiyi durduracak üçü: kurulumun sonundaki `doctor` o
  noktada "sağlıklı değil" der ve bu beklenir; bir günün logu birden çok dosyadadır (tek dosyaya bakan komut günün arama
  olaylarını bulamadı); kişi sorgusunda `user_name` UPN'dir. **7. satır iki yönde de tutar** (P72 a kapandı): kısıtlı
  istemcinin gönderdiği medyanın karşı uçtaki ilk karesi p95 390 ms (Edge) ve 536 ms (kabuk), en kötü 556 ms; sayılan 60
  katılımın hepsi TLS aktarımında; sınır 3 sn (*düzeltme, 2026-12-21, kapanış denetimi:* kısıtlama bölüm 16'nınkidir:
  denetleyiciye giden UDP'nin tamamı açıktı, yalnız ad çözümü değil; medya düğümüne giden yola dokunmaz). P72 d: ikinci
  ucun Edge'i arka plan ağı kapalı başlayınca SQL VM'inin kök depoları değişmedi. P72 e: kabul testinin bugünkü biçimi
  laboratuvarda koştu (132 denetim geçti; kapatılan portta düştü ve kuralı adıyla söyledi). Kararlarım: (a) kayıp
  denetiminde web oturumunun platformu ve sürümü boş çıkıyordu: ürün kusuruydu (denetimin bildirimleri ikisini
  taşımıyordu); `m5-small-fixes` düzeltti (bir Opus ajanı, farkı ben okudum; `e60b0e80`), kılavuzun A13'ü kapandı. (b)
  Kılavuz dosyalar için düğümün yerel klasörünü önermez: biçim paydır (M4'ün gösterdiği); provanın eklediği cümle
  çıkarıldı. (c) Prova dosyasız koştu (tarama kanıtı M5'in laboratuvar kurallarında yok): sahibin denemesinde dosya
  gönderimi kapalıdır; istenirse ayrı bir adımda pay ve kanıtla açılır. (d) Kimlik kaynağı yalnız sınama birimine bakar:
  sahip denemesi için bir sınama kullanıcısına parolayı kendisi verir (parola hiçbir yere yazılmaz); kaynağı bütün
  dizine açmak sahibin sözüyle olur. (e) Yanıtlayan katılımcı (istemci VM'inde başsız tarayıcı) sahibin tek başına arama
  denemesi içindir; o makine yeniden başlarsa yeniden başlatılır. (f) CI'da bir kez düşen küme zamanlama testi (5.000
  gönderimin en yavaşı 51,6 ms, sınır 50) artık döngünün tamamını (2,5 sn) ve p99'u (50 ms) sınar: yayıncıyı tıkayan bir
  eş döngüyü bitirtmez, tek bir duraklama yalnız en yavaşı oynatır. Adlı kalanlar: kabuğun içindeki sayfa sunucuya
  kendini web olarak tanıtır (masaüstü oturumu yönetim ekranında web sayılır; pilot hazırlığında karara bağlanır);
  güncelleme turu pilot kabuk derlemesi, Authenticode sertifikası ve yayın ister (K3); Edge serisinde bir kez 5402 (bir
  sinyal isteği sıfırlandı, 3,99 sn sonra yanıtlandı; katılım 522 ms'de tamamlandı; *düzeltme, 2026-12-21, kapanış
  denetimi:* 522 ms serinin en kötü katılımıdır, serinin 35 katılımı da başarılı; kesilen isteğin bir katılımın yolunda
  olup olmadığı ayrılmadı): izlenir. (*Düzeltme, 2026-12-25:* satır Edge serisinde değil kabuk serisindedir; 3,99 sn yanıt süresi
  değil, kurulmuş bir sinyal bağlantısının ömrüdür: bağlantı medya sunucusu tarafında kapandı ve vekil bunu
  `upgrade` diye sınıflar; olağan kapatmalarda da görülür. Kayıt bölüm 21, P78.) Kişiye kalanlar kılavuzun 6.7'sindedir.
- **P74. Kapanış denetimi, birinci bölüm: kararlar ve kişi gerektirmeyen satırların hükümleri (2026-12-21).** Altı
  bağımsız okuyucu 1, 2, 3, 4, 5, 6, 7, 9, 10 (a), 11, 12 ve 14. satırları `ae3aa7f7`'de depodaki kanıta karşı okudu;
  her bulguyu ikinci bir okuyucu çürütmeyi denedi: 38 bulgu, hiçbiri çürütülemedi; "satır karşılanmadı ve adı konmadı"
  ağırlığında bulgu yok. Metin olanlar plan girdilerine yerinde düzeltme olarak ve kayda yazıldı (`m5-audit-docs`; kayıt
  bölüm 22 ve 23). Eksik testler eklendi (`m5-audit-tests`): `doctor`'ın medya denetiminin yedi başarısızlık dalı;
  aktarıcının anahtar deposu çözmediği; yalnız klavyeyle arama ve toplantı akışı, İngilizce ekranlarla; medya sunucusu
  yeniden başladıktan sonra çıkarılan katılımcı; başka cihazdaki kabulün sınırı kabul isteğinin gönderilmesinden. Yeni
  testler üründe kusur bulmadı. Üç ölçüm yeniden alındı (`m5-measure-recheck`, kayıt bölüm 24).
  **Hükümler** (2, 4, 7 ve 9'unkiler P69–P73'tedir ve düzeltmeleriyle geçerlidir):
  **1. satır tutar.** Adı: webinar izleyicisinin akışı rolü doğrular; belirtecin yayın izni taşımadığı bütünleştirme
  testlerinde ve gerçek medya sunucusuna karşı akışta gösterilir (protokol belgesi böyle der).
  **3. satır tutar, adlı bir istisnayla.** Web ile web yüzde yüz. Kabuğun yanıtladığı çift dördüncü koşusunda yüzde yüz;
  önceki düşüşlerin nedeni (arayanın kamerası başlamadı, kayıtlı 298 döngüde 2) bulunamadı. §6'nın "nedeni bulunmadan
  yinelenmez" kuralına P63 a'dan sonraki ikinci istisnadır (koşunun kuralını P64 b koşudan önce koymuştu); neden pilotta
  gerçek kamerayla ve M7'nin izleme listesinde aranır. (*Sonradan, 2026-12-25:* neden bulundu: oturum kilidi, P80 e.)
  **5. satır tutar; bir cümlesi kişiyi bekler.** Izgara, konuşmacı görünümü, tarayıcıdan paylaşım, toplantı sahibi
  denetimleri, gerçek medya sunucusunun izleyicinin yayınını reddetmesi ve çıkarılanın geri alınmaması gösterildi (medya
  sunucusu yeniden başladıktan sonra eski belirteçle dönen kişi 0,1 sn içinde yeniden çıkarılır; sınır 30 sn).
  **Masaüstünden paylaşım gösterilmedi** (P54): pilotta bir kişi gösterir (kılavuz 6.7). Toplantı koşularının geçerlilik
  sayıları süreçleri adla ayıran sürücüdendir, kimlikle ayıranla yinelenmedi: kabul ediyorum.
  **6. satır tutar** (ölçü M4'ün yöntemidir, özel çalışma kümesi): en büyük 234,8 MB (ızgara, donanım çizimi), sınır 600;
  ızgara 16 karoda kalır. Adı: (i) çalışma kümelerinin toplamı donanım çiziminde her görünümde 600'ü geçer (602–622 MB;
  yazılımda 564–641): paylaşılan sayfalar birden çok kez sayılır; sahibe söylendi (2026-12-21). (ii) Kabuğun kendisinin
  paylaştığı görünüm ölçülmedi: pilotta paylaşım sırasında okunur (6.7).
  **10. satır (a) tutar.** Yazımdan aktarıcıya giden isteğe p95 1,21–1,24 sn (üç koşu, kayıt 24; çoğu kuralın 1 sn'lik
  bekleme payıdır; sınır 5 sn). (b) sahibin çıkış yanıtını bekler.
  **11. satır tutar.** Yalnız klavyeyle yanıtlama ve denetimler artık gerçek tarayıcıda bir akışla gösterilir; İngilizce
  arama ve toplantı ekranlarında Türkçe kalıntı aranır; ilk yük 244,24 / 250 kB, medya kitaplığı 149,46 / 150 (kayıt 23).
  **12. satır tutar, K1'in adlı sapmasıyla.** Spike A laboratuvarda koştu, karar geçicidir ("Windows'ta kal"); gerçek
  sunucu donanımındaki koşu M7'den öncedir ve M0'ın satırı o koşuya dek açık kalır.
  **14. satır:** denetimin bu bölümü yapıldı; ikinci bölüm (8, 10 b, 13 ve aşağıda açık kalanlar) pilottan sonradır.
  **Açık kalanlar ve kararlarım:** (a) **9. satırın çalma onarımından sonraki doğrulama koşusu geçerli alınamadı**: üç
  denemenin üçü de 8. bölümün yabancı süreç kuralıyla atıldı (sahibin sanal makineleri). Kendi denetimlerinden geçen
  üçüncü denemenin sayıları (1,47 / 3,25 / 3,27 ms) önceki geçerli koşularla aynı yerdedir ama sayılmaz. Karar (üçüncü
  denemenin sonucu gelmeden verildi): aynı kuralla başka bir saatte en çok üç deneme daha; o da geçerli koşu vermezse
  madde "paylaşılan makinede doğrulanamadı" diye M7'nin gerçek donanım koşusuna taşınır. Onarımın bedeli ayrıca ölçülüdür
  (P71; bu koşularda duyurunun okuması dakikada 20 kez, yaklaşık 19 satır, 0,4–0,9 ms). (b) İkinci denemede yük üreteci,
  yanıtlanması planlanmış bir aramada kapatmadan önce "cevapsız" bitişi gördü; SQL plana birebir uyar (5.280 tamamlanan,
  383 cevapsız). Aracın eşleştirmesi mi ürünün ipucu mu, ayrılmadı: küçük bir inceleme açıldı (`m5-ring-missed-hint`);
  sonucu gelene dek açık bir kusur olasılığı sayılır. (c) 4 (d): çalarken yayımlayan düğüm ölünce karşı taraf onarımdan
  sonra 17–25 ms'de yeniden çalar (üç koşu; sınır 10 sn; onarımdan önce 1,53 sn). (d) 4 (c): P48 ile koddaki sınır 30 +
  45 + 30 sn artı yoklamalar ve geçişlerin süresidir, ölçülen 85 ve 90 sn; satırın "60 sn"si karşılanmaz: adlı sapmadır,
  sahibe söylendi (2026-12-21). P70'teki "koddaki sınır 105 sn" de böyle okunur. (e) 9. satırın son cümlesi: durum
  yolunun kodu değişti (P22) ve yük üreteci durum aboneliği açmadığı için abonelere dağıtımın önce/sonrası yoktur (kayıt
  9): adlı eksik; M7'nin yük koşusu durum aboneleriyle alınır. (f) 7. satırın örneklemi seri başına 30 sayılan
  katılımdır (35'in ilk beşi dışarıda): görev dosyamın kuralıdır; 2. satırın 50'si burada aranmaz. (g) İki makineli
  ölçümlerin sürücüsü ve ham günlükleri depo dışındadır (laboratuvarı adlandırırlar); depoda duran bir sürücü M7'den önce
  istenir. (h) CI'da iki zamanlama testi birer kez düştü (küme yayınında en yavaş gönderim; indirme kesintisinin günlük
  kapısında sayının iki satıra bölünmesi): ikisi de ürünün güvence verdiğini sınayacak biçimde düzeltildi; üründe
  değişiklik yok. (i) Laboratuvardaki pilot kurulumu kılavuzun 7. bölümüyle bugünkü sürüme yükseltildi
  (`m5-lab-upgrade`): düğüm 36 sn yoktu, süren aramanın sesi ve görüntüsü durmadı; kılavuza sekiz düzeltme, en önemlisi
  açık sekmenin yeniden yüklenene dek eski kodu çalıştırdığı.
- **P75. 9. satır bugünkü ağaçta doğrulandı; "cevapsız" belirtisi araçtandı (2026-12-21).** (a) P74 (a)'nın ikinci
  setinin ilk denemesi geçerlidir ve sınırların içindedir (kayıt bölüm 24): fan-out onayı p99 1,45 ms, sohbet onayı
  3,22 ms, canlı teslim 3,26 ms (kural 30 ve 150; önceki geçerli koşular 1,41–1,45 / 3,23–3,27 / 3,16–3,25). 6.600
  aramanın hepsi planlandığı gibi bitti; duyurunun okuması dakikada 20 kez, 19,5 satır ve 0,9 ms; SQL'in okuması önceki
  koşularla aynı yerde (dakikada 1,428 milyon). Koşudan önce konan kuralla **9. satır çalma onarımından sonraki ağaçta
  doğrulanmıştır** (tek doğrulama koşusu; hüküm P69'unkidir). (b) P74 (b): inceleme (`m5-ring-missed-hint`) belirtiyi
  yük aracına bağladı. Araç arama çerçevelerini konuşmaya göre eşleştiriyor, arama kimliğine bakmıyordu; aynı ikili
  konuşmada cevapsız biten aramanın geç gelen çalma durdurması (doğru ve kendi kimliğiyle; P70 b'nin zararsız tekrarı)
  üç saniye içinde başlayan yeni aramaya sayıldı. Ürünün ipucu doğrudur; web istemcisi aramaları kimliğiyle tutar ve
  bitmiş aramanın eski ipucunu yok sayar: kişi bir şey görmez. Hüküm zamanlamaya ve koda dayanır, çerçevenin kendisi
  günlükte yoktu. Araç onarıldı (`m5-wsload-call-id`, `3b28fe83`): kimliği tutmayan ipucu uygulanmaz,
  `hintsForAnotherCall` diye sayılır ve ilk beşi iki kimlikle yazılır; doğrulama koşusunda 0'dı. Kusur olasılığı
  kapanmıştır.
- **P76. Pilot öncesi iki iyileştirme (2026-12-22).** `m5-pilot-polish` üç oturumda birleşti (`61f18159`; her
  oturumda yazan, bağımsız okuyucu ve düzeltme; üçüncü oturumun okuması bulgusuz). (a) **Masaüstü oturumu ayırt
  edilir**: kabuğun içindeki sayfa kendini `Hello`'da `desktop`, hata ve kayıp denetimi bildirimlerinde `windows`
  diye tanıtır; tarayıcı sekmesi değişmedi. Sunucuda bu değere göre davranan kural, sınır, push, durum ya da ölçü
  etiketi yoktur (değer saklanır ve iki yönetim ekranında gösterilir); tel, şema ve dondurulmuş akış değişmedi. P73'ün
  adlı kalanı kapandı. Kalan: yönetim panelinin Oturumlar listesi masaüstünü ayırt edemez (kabuğun User-Agent'ına ad ve
  sürüm eklemek gerekir: sonraki listeye); laboratuvarda gerçek bir masaüstü oturumunun satırına bir kez bakılır. (b)
  **Başlangıç ekranı oturum sorgusunu kendiliğinden yineler** (P71'in sonraki-UX maddesi): 2, 4, 8, 16, sonra 30 sn,
  her biri 0,5–1,5 arası rastgele çarpanla (sunucu dönünce bekleyen sekmeler 30 sn'ye yayılır); gizli sekmede deneme
  yok, görünür olunca hemen; `Retry-After`'a uyar; 429 dışındaki 4xx ve Yankı'ya ait olmayan tam bir yanıt döngüyü
  bitirir, ileti ve düğme kalır. Kararlarım: ağ dönünce deneme 2 sn içinde rastgele bir andadır ("hemen" yerine: bir
  binadaki sekmeler o sinyali birlikte alır; protokolün soket kuralıyla aynı); oturum sorgusuna yalnız web
  uygulamasında 15 sn'lik sınır (başlık ve gövde birlikte; çekirdeğin açık tipi değişmedi), çünkü yanıtsız kalan sorgu
  yinelemeyi de düğmeyi de kilitliyordu; gövdesi yarıda kesilen yanıt taşıma hatasıdır ve yinelenir (yükseltme anının
  durumu). Kanıt: birim testleri karşı denemeleriyle, kurulu Edge'de ham yanıtlarla bir yoklama, sunucu yokken açılan
  sayfanın tıklamasız girdiği A19 akışı. Ayırt edilemeyen tek durum adıyla kalır: uzunluğu bildirilmemiş bir yanıtın
  akışı hatasız biterse yarım gövde tam sayılır ve kalıcı rettir. İlk yük 244,24 → 245,71 kB (sınır 250). **Yeni Opus
  üzerine ilk gözlem** (sahibin isteği, 2026-12-22): üç oturum toplam 1,19 milyon token ve 46 dakika sürdü (önceki
  Opus'la benzer tek oturumlu paketler 0,7–0,9 milyon token ve bir saatten uzundu). Yazanlar görevin durma noktalarında
  durdu, sığmayanı bildirdi, karşı deneme ve gerçek tarayıcı yoklaması yaptı; okuyucular çoğunlukla okuyarak denetledi
  ve az test koştu, ama bir davranış açığını buldular. Tek paket bir yargı değildir; izlenir.
- **P77. Yeni akışın düşüşü kendi günlük okuyucusundandı (2026-12-22).** P76'dan sonraki tam denetimde 72 web
  akışından biri düştü: çıkarılan katılımcının medya sunucusu yeniden başladıktan sonraki akışı (E6; P74'ün denetim
  testi), "medya sunucusu eski belirteci aldı" doğrulamasında. Göndermedim. `m5-e6-flow-evidence` nedeni saklanan
  günlük satırlarıyla gösterdi: akış günlüğü satır sayısıyla kesiyor, dosya satır sonuyla bittiği için bir fazla
  sayıyor ve denemeden sonraki ilk satırı atlıyordu; araya başka satır girmediğinde atlanan, kişinin oturum başlangıcıydı
  (değişmemiş akış on koşuda iki kez düştü; iki düşüşte de kişi 79 ms içinde yeniden çıkarılmıştı). Ürün her koşuda
  doğruydu. Akış artık günlüğü yeniden başlatmanın hemen ardındaki bayt konumundan okur, sınırı medya sunucusunun kendi
  saatiyle (ilk oturum başlangıcından çıkarmaya) ölçer, katılımcı listesini 100 ms'de bir okur ve iki sekmenin de yeni
  belirteç almadığına bakar: otuz koşunun otuzu geçti (onu başka bir akış koşusu makineyi yüklerken); kişiyi hiç
  çıkarmayan ve 35 sn sonra çıkaran, bilerek bozulmuş düğümlere karşı düşüyor. Benim ilk okumam (günlük satırlarının
  geç gelmesi) yanlıştı; gösterilen neden budur. Bağımsız okuma bulgusuz.
- **P78. Sahibin denemesinden önceki gece: laboratuvar, tarama ve ondan çıkanlar (2026-12-25).** Sahibin sözü:
  "şimdi deneyemeyeceğim. ama yarın denerim. nasıl deneyeceğimi bir dosyaya yaz yarın sorarım dosyayı. onun haricinde
  ekibin devam edebileceği işler varsa yapın." Dosya yazıldı (depo dışında; laboratuvarın adlarını taşır).
  (a) **Laboratuvar** (`m5-lab-owner-desk`): kurulum §7 ile ikinci kez yükseltildi (`fc5a4ebb`): durdurmadan hazır
  olmaya 36,2 sn (ilki 35,9), süren aramada ses ve görüntü yine hiç durmadı; arayanın medya sinyali bu kez medya
  istemcisinin onuncu ve son denemesinde döndü. Masaüstü oturumunun kayıp denetimi satırı `windows` diyor (P76'nın
  bakışı yapıldı); Oturumlar listesi masaüstünü ayırt edemiyor. *Sahibin masası:* istemci makinesinde, ekranında bir
  kişiyle masaüstü uygulamasının dokuz adımı için başlatma dosyası hazırlandı ve yönetici olmayan bir test
  kullanıcımızla ekransız oturumda aramaya kadar doğrulandı; gerçek bildirimi Windows ekransız oturumda reddetti
  (ilk gören sahip olacak); konsolun temel kipi gerekir. Karar: başlatma dosyası gerçek bildirim anahtarını taşır.
  Denetimimiz sahibin o makinedeki açık oturumunda bir Windows kimlik penceresi sürecini başlattı; dokunulmadı, sahibe
  yazıldı (İptal).
  (b) **Tarama** (`m5-pre-pilot-triage`; altı okuyucu, bir ikinci okuyucu; 74 madde): pilottan önce kapatılabilecekler
  ayrıldı. Kararlarım: kabuğun User-Agent'ına ad eklemek pilottan sonradır (kabuktaki her isteği ve medya kitaplığının
  tarayıcı tanımasını değiştirir); 4 (c) adlı sapma olarak kalır (çaresi M7 için tarif edildi: süre dolduğunda
  yargılayan geçiş); kamera için yeniden deneme yapılmaz (nedeni gizler).
  (c) **`m5-call-return`** (iki oturum): "Arama bitti." notu başlığın altında durur, geri arama hemen yapılır; toplantı
  sahibinin menüsü yeni rolü 1.370 ms yerine 30 ms'de gösterir; açılamayan ya da listede dururken biten mikrofon,
  kamera ve ekran paylaşımı hatanın adıyla (ve yalnız aygıtın türüyle) var olan istemci hata bildirimine düşer
  (sözleşme değişmedi; kişinin reddettiği izin, kapattığı seçici ve çektiği aygıt bildirilmez). Böylece 3. satırın adlı
  istisnası (kamera 298'de 2 kez açılmadı) pilotta iz bırakır.
  (d) **`m5-ops-signals`** (iki oturum): P58 (e)'nin dakika serileri M7'den bugüne alındı: Metrikler ekranında sekiz
  arama ve medya serisi (katalog 47 → 55), olaysız dakikalar sıfır çizilir; `doctor` kurulu derlemeyi adıyla yazar
  (`installedBuild`). Okuyucunun bulduğu: `placements{none}` medya düğümü hiç yokken hemen geri çevrilen aramaları
  saymaz; kesintinin göstergesi sağlıklı düğüm sayısıdır (metinler buna göre). Kararlarım: geri çevrilen başlangıçların
  sayılması M7'dedir; hiç medya düğümü yazılmamış kurulumda sayaç satır yazmaz.
  (e) **`m5-call-experiments`** (yalnız akış ve düzenek; bir makine, sahte aygıtlar): Yankı düğümü medya istemcisinin
  denemelerinden uzun süre yokken (denemeler 34–52 sn'de biter, ortalama 44,7) ses ve görüntü iki yanda da durur, oysa
  medya sunucusu ayaktadır; sayfalar düğüm döndükten 2–23 sn sonra kendiliğinden geri gelir (yedi koşunun yedisi; yerler
  korunur, P48 işlemez). 36 sn'lik pencere sayfaların %4,3'ünü, bire bir aramaların %8,5'ini bu duruma düşürür (formülden).
  Sessiz kopuşta "koptu" işareti 10,1–13,2 sn'de, cümle 20,9–22,0 sn'de gelir; işaret küçük bir simgedir. **Kararım:**
  oda kendi yeniden bağlanma kuralını alır (120 sn), işaretin sözü görünür olur (*düzeltme, 2026-12-25:* kural 125 sn'dir, P79) (`m5-call-node-away`, koşuyor).
  (f) **`m5-pilot-guide-refresh`**: kılavuz ve işletim metinleri bugünkü `main`'i söyler (dokuz eskimiş bölüm, yeni
  seriler, aygıt bildirimleri, 5402'nin okunuşu). P58 (a)'nın biçimi `turn.tls_port: 0`'dır (yalnız geri döngüde
  denendi); TURN tümden kapatılırsa medya sunucusu istemcilere internetteki genel STUN sunucularını verir (T8). Akış
  düzeneği sunucuyu öyle başlatıyordu: `m5-rig-own-ice` (koşuyor) bunu gösterir, kapatır ve kalıcı bir denetim koyar.
  Adlı kalanlar: kabul betiği sertifikasız biçimi sınayamaz; denemeler tükendiğinde sayfanın dedikleri. `main`
  `6282c079`'da tam denetimden geçti ve gönderildi.
- **P79. Aynı gecenin devamı: yeniden bağlanma kuralı, düzeneklerin ICE sunucuları, paylaşım testleri (2026-12-25).**
  (a) **`m5-call-node-away`** (iki oturum; ikincisi bulgusuz): oda kendi yeniden bağlanma kuralını alır
  (`room/reconnect.ts`): medya istemcisinin ilk on beklemesi olduğu gibi kalır; sonra, **sayfanın kendi gerçek zamanlı
  bağlantısı düğüme kapalı olduğu sürece**, kayıptan 125 sn geçene dek yaklaşık 7 sn'de bir (±%50) dener. Ayırt edici
  işaret o bağlantıdır, çünkü medya istemcisi kuralına hatayı vermez. *Kararım:* son 120 değil 125 sn'dir; 121 sn'lik
  yokluk her sayfa için tutmalıdır (120'de on sayfadan biri vazgeçiyordu ve akış bu yüzden kısaltılmıştı). Ölçülen
  (bir makine, geri döngü, sahte aygıtlar, bire bir): düğüm 30,7–121,0 sn yokken yedi koşuda iki sayfada da medyasız
  saniye yok, hiçbir sayfa vazgeçmedi, oturum düğüm hazır olduktan 0,5–9,8 sn sonra sürdü; 300,8 sn'de sayfalar 125,9 ve
  130,8 sn'de vazgeçti ve düğümden 9,7 ve 24,3 sn sonra kendiliğinden döndü. Yaşayan düğümün ardındaki ölü medya
  sunucusu yine on denemede biter (önce 86,7 / 92,6 sn, sonra 78,1 / 84,8 sn; birer koşu). "Koptu" işaretinin sözü
  artık görünür (10–13 sn; cümle 21–22 sn; ne zaman çıktığı değişmedi). *Adıyla kabul edilen kalan:* düğüm döndüğünde
  medya sunucusu hâlâ ölüyse (ya da ikisi birlikte dönerse) sayfa kendi bağlantısı açıldıktan sonra en çok iki deneme
  daha yapar, kuralın sonunu geçmez, sonra aramayı yeniden sorar (ikisi birlikte: önce 9,3–14,6 sn, sonra 10,3–17,2 sn).
  Denenmedi: bu kodla gerçek bir yükseltme, grup, toplantı, kabuk. Medya kitaplığı parçası 149,69 / 150 kB (0,31 kB
  kaldı). Sonraki listeye: kural da tükendiğinde sayfanın dedikleri ve sorusunun gecikmesi; kılavuzun katılımcı
  metnine "bekleyin, kapatmayın" satırı eklenmedi (§7 yöneticiye söyler).
  (b) **`m5-rig-own-ice`**: P78 (f)'deki bulgu bir sayfada gösterildi: eski düzenek ayarıyla her eş bağlantısına
  internetteki üç genel STUN sunucusu yazılıyordu; ölçülen aramada dışarıdan yansıyan aday çıkmadı (sayfaya sorması
  söylendiği gösterildi, yanıt geldiği gösterilmedi). Kapatıldı: düzeneğin medya sunucusu kendi STUN adresi olarak
  yalnız geri döngüyü verir (medya adresinin kendisi olamaz: o zaman hiçbir arama bağlanmaz); geri döngü dışında ICE
  sunucusu verilen sayfa akışını ve kabuk senaryosunu düşürür (`rig/ice-guard.ts`); medya sunucusunu başlatan iki .NET
  yeri de aynı satırı aldı. Sahibe yazıldı. Aynı birleştirmede: `m5-call-return`'ün eklediği akış adımındaki yarış
  (ilk istemci bildirimini aygıt bildirimi sanıyordu) düzeltildi.
  (c) **`m5-share-test-limit`** (iki oturum): `70498af0`'ın CI'ı ilk denemede M4'ün iki dosya paylaşımı testinde düştü
  (yeniden koşu yeşil). Neden yeniden üretilerek gösterildi: geçmesi gereken denetimin on bir kadar çağrısının her biri
  gerçek saatle 300 ms'yi geçmemek zorundaydı. Depo testleri (17) test saatine bağlandı, gerçek düğümlü üç test
  kurulum çağrılarını 503'te yineler; yedi bilerek bozma yakalandı. Kalan tek gerçek zaman ölçümü `doctor`'ın 500 ms
  "yavaş" satırıdır (sonraki liste: yoklama `TimeProvider` alsın). (d) Sahibin masası ve laboratuvar bu gecenin ürün
  değişikliklerini taşımaz: kurulum `fc5a4ebb`'de kalır; pilot hazırlığındaki yükseltme hepsini getirir ve 125 sn
  kuralının ilk gerçek yükseltmesi olur.
- **P80. Çok ajanlı gün: ürünün derin incelemesi ve ondan çıkan düzeltmeler (2026-12-25).** Sahibin sözleri: "şuan limit
  var ultracode ye aldım. bir gün çok ajan çalıştırabilirsin" ve, bulgular gelince, "12 yüksek bulguyu düzeltin, devam
  edin".
  (a) **İnceleme.** Yalnız okuyan 409 ajan: 21 alan ve kapanış eleştirmeninin adlandırdığı 10 boşluk alanı; alan başına
  üç okuyucu (gerçek koşullarda doğruluk; güvenilmemesi gereken taraflar; belgelerde verilen sözler; test alanlarında
  zaman, eşleşme, yalıtım), her turun bulgularını çürütmeye çalışan bir okuyucu, alan kuruyana dek en çok üç tur. 876
  doğrulanmış bulgu: 12 "yüksek" (sekiz ayrı kusur), 293 orta, 571 düşük. *Liderin düzeltmesi:* yüksek bulgulara bakan üç
  kişilik kurulun 36 oyunun hepsi "gerçek" dedi, ama ortancaya göre yalnız ikisi (giden kutusunun döngüsü, aygıt
  seçiminin aygıtı açması) "yüksek" kaldı; iş akışındaki bir hata kurulun derecesini sonuca taşımamıştı. Orta bulgular
  ikinci, daha sıkı bir ayıklamadan geçti (bulgu başına çürütmeye çalışan bir okuyucu; "pilottan önce" denenlere ikinci
  bir itirazcı): 35'i pilottan önce (yaklaşık 25 kusur), 210'u sürümden önce (M7'nin girdisi), 34'ü önemsiz, 11'i
  onarımdakilerin parçası, 3'ü kararlaştırılmış. Düşükler ayıklanmadı; listeleri liderin çalışma klasöründedir ve
  dosyasına dokunulduğunda bakılır.
  (b) **Sekiz kusur, her biri önce düşen bir testle gösterildi.**
  `m5-fix-account-expiry`: bitiş tarihi (`accountExpires`) geçmiş dizin hesabı, eşitlemede ve üç giriş yolunda devre dışı
  sayılır; her eşitleme her hesabı yeniden okuduğu için ek düzenek gerekmedi. Kilitlenmiş hesap ve süresi dolmuş parola
  oturumu bitirmez. **Adlı sınır:** global katalogdan okunan kaynak bu özniteliği taşımaz (olay 4110; `yanki doctor`
  uyarır); tarihin her alanın kendi denetleyicisinden okunması M7'nindir.
  `m5-fix-history-grant`: eklenen kişi en çok ekleyenin görebildiği geçmişi alır (K7'nin inceltilmesi; politikanın her
  ayarında; yazıcının deyiminde, konuşma kilidinin altında). Daha önce fazlasını almış üyeler onarılmaz: veri niyeti
  söylemez.
  `m5-fix-push-sender`: bir push'un hatası gönderici işçiyi bitirmez (olay 5509); anahtar okumasının geçici hatası yeniden
  denenir.
  `m5-fix-outbox`: giden kutusu aynı girdiyi araya zamanlayıcı ya da durum değişimi girmeden iki kez denemez (kapanan
  bağlantıda tek pencerede 51 deneme görülmüştü: sekme donuyordu); soket istemcisi kapatmayı kendisi başlatınca "açık"
  demeyi bırakır. Eşi olmayan vekil karakter, yerel satır yapılmadan önce U+FFFD olur ve saklı girdiler iyileşir;
  sunucunun ayrıştıramadığı çerçeveye 1003 vermesi değişmez ve bir testle sabitlenir.
  `m5-fix-call-devices`: "Katılmadan önce" denetiminde yenilenen sayfa denetimi yeniden gösterir (geri alma anahtarı
  kişinin katılıp katılmadığını söyler; işaretsiz eski anahtar her aramada denetimi gösterir); aygıt seçmek aygıtı
  açmaz; seçilen aygıt tam kimliğiyle açılır (Edge çıplak kimlikte varsayılan mikrofonu açıyordu: bulunan üçüncü kusur).
  `m5-fix-restore-lineage`: `/sync` hizmet ettiği geçmiş çizgisini adlandırır (`lineage`); değer değişince istemci
  tuttuğu sohbetleri bırakır, gönderilmemişlerini korur. Düğümler geri yüklemeyi veritabanının kurtarma çatalından
  kendiliğinden görür; göç yoktur. Deney (SQL Server 2025): çatal her RESTORE'da değişir; yeniden başlatma, yedek ve
  ayır-bağla değiştirmez; **dosya kopyasıyla ya da anlık görüntüyle geri dönüş de değiştirmez** ve `yanki lineage renew`
  ister. Kullanılabilirlik grubunda elle (yük devrinin çatalı koruyup korumadığı M7'de görülür). **Adlı kalan:** bu sürüme
  ilk yükseltmenin eski sürüme geri alınması (kılavuz katılımcılara çıkıp girmelerini söyler).
  (c) **Düzeltenlerin bulduğu, incelemenin bulmadığı.** `m5-fix-silent-loops`: durdurma olmayan bir iptal (bir iç
  çağrının zaman aşımı) düğüm kaydının kalp atışını kimse görmeden bitiriyor, bir arka plan hizmetinden çıkınca
  **düğümün tamamını durduruyordu** (testle gösterildi). Yirmiye yakın döngü artık yalnız durdurmayla biter; başka her
  şey başarısız bir turdur (olaylar 1018, 1583, 1621, 3806, 4004). Ödünü: her tikte düşen mesh bakımı düğümü yeniden
  başlatmaz, dakikada bir 1621 yazar. `m5-fix-install-keygrant`: kurulum betiği HTTPS ve mesh sertifikalarının özel
  anahtarına okuma iznini kendisi verir, veremezse hiçbir şeyi değiştirmeden durur (`-SkipKeyGrant`; yükseltme
  komutundaki bayat parmak izi artık kurulumu durdurur). Bu makinede yalnız temsili dosyalarla sınandı; gerçek sertifikayla
  CI'ın iki yeni adımında (yeşil görülene dek işi düşürmezler), gerçek hizmet hesabıyla laboratuvarda sınanır.
  `m5-fix-sync-roles`: ilerlemeyen bir boşluk doldurmanın beklemeden yeniden kurulması (40.000 rastgele koşuda 4; sonra 0;
  kökü: boş bir sayfanın `rangeFrom`'u yok sayılıyordu).
  `m5-fix-convergence-rare`: yakınsama özelliğinin bugünden eski üç seyrek düşüşü (60.000 rastgele koşuda 3; sonra 0).
  İkisi üründeydi. **Kayıp denetimi**, farkı açıklaması için istediği `/sync` başarısız olduğunda da "kayıp" bildiriyordu
  (geçmişsiz çıkarılıp yeniden eklenen kişi, o aralıkta koşan denetim ve düşen bir `/sync`; kayıpsız bir günde uyuşmazlık):
  süren fark artık ancak sonradan yola çıkan bir `/sync` uygulandıktan sonra yargılanır; yargılanamayan sohbet saklanır,
  koşu "tamamlandı" bildirmez ve sonraki koşu yeniden sorar. **Yeniden gönderilen mesajın onayı**, `Wr`'nin zaten kapsadığı
  bir değişikliğin altına mesajın ilk hâlini yazıyordu (kişi kendi mesajının eski hâlini listenin son satırında
  görürdü): onay artık o mesajı önce geçmişten okur. Üçüncüsü düzeneğin kendi hatasıydı.
  (d) **Pilottan önceki orta bulgular.**
  `m5-fix-guides`: sertifika adımı (belgelerden yazıldı: laboratuvarda bir kez koşulur), toplantı ve ekran paylaşımı
  düğmelerinin yeri, bildirim anahtarı, son pilot gününün kayıp denetimi.
  `m5-fix-web-pickers`: Enter yalnız yazılan metnin sonuçlarında işler; vurgulu satır görünür kalır; anmadan sonra Enter
  gönderir; Escape yalnız o `@` için kapatır.
  `m5-fix-web-threads`: süren düzenleme satırı ekrandan kaysa da durur (satırların üstünde çizilir); yanıt bağlantısı
  `thread=<kök>` taşır ve yanıtı işaretler; konu paneli en yeni yanıtlardan açılır; resim görüntüleyici kapanmaz ve
  sohbetin resimlerinde gezer. Zaman akışı önce ve sonra iki çift ölçüldü: belirgin fark yok (geçiş 25,7 / 27,4 ve
  28,6 / 30,2 ms; kaydırma p99 17,6 / 17,8 ve 19,3 / 19,3 ms); kısıtlı işlemci ölçülmedi.
  `m5-fix-web-notify`: aynı sohbetin sonraki mesajı yeniden uyarır (aynı mesajı ikinci kez duyurmaz); birebir sohbette
  ve grupta konu yanıtı push tablosuna göre bildirilir; cevapsız arama bildirimi arayanın sohbetini açar. **Kararlar:**
  okunmamış sayısı değişmez (yanıt satırda işaret oluşturmaz); kanalın kök mesajları "bütün mesajlar" düzeyinde
  bildirilmeyi sürdürür (açık uygulamanın push tablosundan tek adlı ayrılığı).
  `m5-fix-calls-surfaces`: kişiyi süren aramadan çıkaracak her düğme önce sorar (zilin kendi kutusu hariç); kimsenin
  çaldırılmadığı yerde başlayan toplantı düzeye göre bir kez bildirilir; herkese seslenme kökte de yanıtta da yalnız
  "bütün mesajlar" düzeyine ulaşır; küçültülmüş arama penceresi başlığın altında durur.
  `m5-fix-sync-roles`: kanal rolü değişen kişiye sunucu ayrıca haber verir, yalnız o eşitler (protokolün cümlesi
  daraltıldı; dondurulmuş `channel_private_members` akışı bilerek değişti, kilit ayrı kayıtta); çıkılan sohbetin giden
  kutusu girdileri, art arda iki `/sync` yanıtı sohbeti listelemeyince kuyruktan çıkar ve hata sayılmaz; her okundu
  bildirimi bağlantının ilk `/sync`'ini bekler.
  `m5-fix-calls-client`: toplantı sürerken konuşmaya eklenen kişi bandı yeniden yüklemeden görür (kişinin kendi
  `MembershipChanged`'i arama listesini okutur); uzun bir kopuştan sonra koltuğu bırakılan kişiye "arama bitti" denmez:
  "Bağlantınız koptuğu için aramadan çıktınız; arama sürüyor" ve "Yeniden katıl" (dönüşte mikrofon kapalıdır). İstemci
  "bitti" ya da "başka cihazda" demeden önce aramayı okur; protokolün istemci kuralı 6 ve `seat_moved` metni buna göre
  yazıldı.
  `m5-fix-call-polish`: "bulunamadı" yalnız izin verilmişken ve aygıt yokken söylenir; aygıt değişiminde yenisi eskisinin
  yanında açılır, açılamazsa eskisi sürer; seçilmiş aygıt çıkarılınca varsayılan açılır. **Adlı kalan:** kitaplık eski
  yakalamayı yenisini yeniden açmadan hemen önce durdurur (kısa bir boşluk; pilotta gerçek kulaklıkla dinlenir); aynı
  anda çalışamayan iki kamera arasında geçiş reddedilebilir.
  `m5-fix-leftovers-web`, `m5-fix-leftovers-server`: paketlerin dosya listeleri dışında bıraktıkları. `@`'in yanıtı
  yoldayken Enter göndermez (en çok 3 sn; hata hemen bırakır); kaldırılmış mesajın düzenlemesi kaydedilemez, metni
  kopyalanabilir; yarım düzenleme aynı oturumda sohbete dönünce geri gelir; silme sorusu ve "kimler tepki verdi" satırı
  listeden çıksa da açık kalır; `yanki doctor` global katalog kaynağını uyarır; `includeHistory`'nin API açıklaması sınırı
  söyler (kilit ayrı kayıtta).
  (e) **3. satırın açık nedeni bulundu** (`m5-rig-device-evidence`). Windows oturumu kilitlenince, o an açık olan
  tarayıcı yeni kamera başlatmaz (Chromium'un kendi kuralı; `NotReadableError`; mikrofon açılır; kilit sırasında başlayan
  tarayıcı etkilenmez). Kanıt: bugünkü denetimdeki düşüş kilitten 53 sn sonra; 2026-12-20'nin iki düşen koşusu
  (`shellans1`, `shellans3`) kilitten 45 ve 39 sn sonra, o günün öteki iki koşusunda kilit durumu hiç değişmedi; denemedeki
  1.116 reddin tamamı kilit pencerelerinde; kilit bildirimi gönderilen tarayıcı 20'de 20 reddetti, öteki hiç. İki
  sayfanın kamerayı aynı anda açması hiç ret vermedi (koşul başına 2.013 çift). P63 a, P64 b ve P74'ün "neden
  bulunamadı"sı bununla kapanır; o iki koşuda hata adı kaydedilmediği için hüküm eşleşen saatlere dayanır. **Ölçüm
  kuralına ek (§6):** medya ölçümü boyunca oturum ya açık kalır ya da tarayıcı başlamadan önce kilitlenmiştir; kilit
  anına denk gelen medya akışı yinelenir, tanılanmaz. Düşen her akış artık tarayıcının hata adını yazar. Ayrı bir makine
  olayı: oturum kilitli kaldıkça tarayıcının yakalama süreci ekran sürücüsünde çöküyordu ve arama akışları toplu
  düşüyordu; `m5-rig-locked-session` ile akışların tarayıcıları ve masaüstü düzeneğinin arama senaryoları (Edge de kabuk
  da) ekran kartsız koşar (CI'daki gibi), ölçüm sürücüleri ve uzun koşular eskisi gibi. Kilit içinde 23 medya akışı ve
  öteki 49 akış geçti. Açık: `call-tray`'in son denetimi kilitli oturumda ayrı bir nedenle düştü; oturum açıkken bir kez
  koşulunca anlaşılır.
  (f) **Boyutlar.** Çekirdeğin sınırı 36'dan 37 kB'ye çıktı (36,82 kB). İlk yükleme 246,75 / 250 kB. Aramaların boşta
  yüklenen parçası 25,39 / 25,5 kB (sınır 25 idi); medya kitaplığı 149,75 / 150 kB;
  arama penceresi 19,15 / 20 kB. Soru ve toplantı bildirimi için iki yeni tembel parçanın
  sınırı 1,5 ve 2 kB.
  (g) **Ekranda bir kişinin doğrulayacakları** (laboratuvarda ya da pilotta): Edge'de aynı sohbetin ikinci mesajının
  bildirimi ve sesi; masaüstünde cevapsız arama bildirimine tıklamak; toplantı başladı bildirimi. Laboratuvarda:
  sertifika adımı, gerçek hizmet hesabıyla elle izin vermeden kurulum, pilot kaynağının global katalog kullanmadığı.
  (h) **Adıyla bırakılanlar.** Çıkarıldığı sohbette bekleyen metni silinen kişiye bu söylenmez ve kayıp denetimi
  raporunda sayısı yoktur (istemci günlüğünde bir satır). 200'den fazla üyeli sohbette `@`'ten sonraki her harf Enter'ı
  yanıt gelene dek yeniden bekletir, ekranda nedeni yazmaz. Kayıp denetiminde sahte uyuşmazlığın ikinci bir yolu
  (özet yanıtı yoldayken gelen düzenleme, tepki ya da silme; iki denetimde de olursa) protokole dördüncü bir koşul ister:
  karar verildi (istemci özetin önündeyse karşılaştırmaz, en çok iki kez yeniden sorar, sonra kararsız sayar), paketin
  ikinci oturumu yazıyor. HTTP gövdelerindeki yazılan adlar iyi biçimli yapılmaz (sunucu 400 verir; kimse
  kilitlenmez).
  (i) `docs/m6-plan.md` taslak olarak yazıldı ve sahibe verildi (sekiz karar); onaydan önce M6'nın hiçbir işi başlamaz.
  (j) **Model gözlemi (Opus 5.6).** Bir günde yirmi iki paket: yazanlar görevin "dur ve bildir" koşulunda durdu (rol
  çerçevesi, dondurulmuş akış), görev dışı kusurları değiştirmeden listeledi, kök nedene indi (kilit, boşluk doldurma);
  okuyucular yalnız okuyarak gerçek kusurlar buldu (yutulan kısayollar, başarısız aygıt değişimi, tek yanıtla silinen
  mesaj). Gözden kaçan: aynı gün iki paket aynı olay numarasını seçti; yük altındaki zaman aşımlarını kimse kovalamadı
  (istendiği gibi), ama biriktiler: üç arama testi günün sonunda ayrı bir paketle (`m5-fix-calls-test-waits`) makinenin
  hızından bağımsız kılındı.
- **P81. Günün sonu: ilk gönderme, koşucunun gösterdikleri, kayıp denetiminin yargı kuralları (2026-12-25).**
  (a) **Gönderme.** Tam denetim birleşmiş ağaçta (`7dce4777`) hatasız geçti: web akışları 74 (medyayla; oturum baştan
  sona kilitliydi), derleme 0 uyarı, birim 1.028, bütünleşme 1.084 (+11 atlanan), sözleşme 173 (+10), arama 103, yük
  araçları 91, kabuk 96 + 96. `b153aeca` gönderildi (yirmi üç paket). Desktop yeşil; CI'da sunucu işi tek bir arama
  testinde düştü; iş bir kez yeniden koşturuldu ve geçti.
  (b) **O test** (`DeletedTextPurgeTests`, M3'ten): iki duvar saati süresini oranlıyordu; koşucuda bir işlem, silme
  geçişinin kaydının disk eşitlemesini beklerken 681 ms durdu (1.923 ms'lik geçişte). Okuyunca bir şey daha çıktı: test
  hiçbir şeyi korumuyordu (doğal bir birleştirme bütün dilimleri alıyor, geçiş hiçbirini yeniden yazmıyordu; asıl kusur on
  denemenin onunda geçti). `m5-fix-search-purge-test`: test artık her tek dilimlik yeniden yazımı açık tutar ve o sırada
  bir besleme işleminin, yenilemesinin ve kaydının bitmesini ister; süre karşılaştırmaz. *Bilgi:* bir kayıt dosyalarını
  eşitlerken beslemenin yenilemesi bekleyebilir; büyük indekste yavaş diskte bunun ne kadar sürdüğü ölçülmedi (M7).
  (c) **Kurulumun anahtar izni adımları koşucuda ilk kez koştu ve düştü; "başarılı" görünüyorlardı** (işi düşürmeme
  işareti), günlükten okundu. her kabukta 30 denetimin 29'u geçti; gerçek bir CNG anahtarında "bir girdi eklendi, hiçbiri kaybolmadı"
  iki kabukta da düştü (CSP anahtarında geçti; okuma izni verildi). Fazladan neyin değiştiği yazılmamıştı: denetim artık
  karşılaştırdığı girdileri yazar, bir sonraki koşunun günlüğünden okunur. O zamana dek işaret kalır ve laboratuvarda
  gerçek hizmet hesabıyla kurulumdan önce anahtar dosyasının izinleri elle karşılaştırılır. *Ders:* işi düşürmeyen bir
  adımın sonucu rozetten değil günlükten okunur.
  (d) **Yük altında düşen web testleri** (`m5-fix-calls-test-waits`, `m5-fix-web-test-waits`): hepsi testin kusuruydu
  (tembel parçanın ilk içe aktarımı bir saniyelik sınıra karşı; ürünün bir saniyelik bekleyişini gerçekten bekleyen test;
  duyurucunun canlı bölgesindeki ikinci kopyayı bulan sorgu; atlamanın kendiliğinden bittiği 150 ms ile yarışan test).
  Metin sorguları artık her web testinde duyurucunun bölgelerini görmez; uzun sınır yalnız çabukluğu kendisi doğrulayan
  dosyaya verilir. Üç "yok" denetimi hiçbir şeyi denetlemiyordu (gizli alanı görmüyordu; biri "yarım düzenleme başka
  kişiye görünmez"): artık denetliyor. B18 akışının bir adımı da yeniden çizilen listede eski öğeyi tutuyordu.
  (e) **Kayıp denetimi** (`m5-fix-convergence-rare`, ikinci ve üçüncü oturum). Kural: *bir koşu, gördüğü bir farkı
  yargılamadan günü temiz saymaz; yargılayamadığını gizlemez.* (1) Dördüncü karşılaştırma koşulu (protokol T12):
  aralıkta tutulan bir mesajın `rev`'i yanıtın `R`'sinden büyükse istemci özetin önündedir, karşılaştırmaz; aynı aralığı
  doldurma yapmadan en çok iki kez daha sorar. (2) Karara bağlanamayan fark (karşılaştırılabilir yanıt yok, ikinci
  denetim yapılamadı) saklanır; koşu `audit_completed` göndermez; sonraki koşu aynı aralıktan, sonra biner biner `W`'ye
  dek sorar. (3) Tamamlanmayan koşu 1, 2, 4 … 60 dakikayla yinelenir; özet bütçesi reddederse sunucunun dediği süreden
  (yoksa bir saatten) önce denemez. (4) Aralığı tutulan geçmişin dışına düşen fark (500'den büyük bir boşluğun
  atlanması) bir kez, kendi iletisiyle "yargılanamadı" diye bildirilir, sayılır ve kapanır; `/sync`'in sıfırlaması ve
  ayrılma sessizce kapatır (ayırt eden: sohbet satırının `/sync`'te yazılan `heldSince`'i; doldurma yoluna bir şey
  eklenmedi). (5) Sunucuya ulaşmayan `audit_mismatch`, `audit_completed`'i tutar. Seyrek bir yanlış alarm kabul edildi
  (gizlenen bir farka yeğlenir). Çekirdeğin sınırı 38 kB (37,88): bugünün üçüncü ve son yükseltmesi; denetimin
  çekirdeğin tembel bir parçası olması M7'nin izleme listesine. Oraya ayrıca: fazla geniş aralık adlandıran bir
  "yargılanamadı" bildirimi ve yarıda kesilen koşudan sonra atlamayla gelebilen yanlış bildirim (ikisi de kayıp
  gizlemez); kilitli oturumda `call-tray`'in son denetimi.
- **P82. Kurulumun anahtar izni: koşucunun gösterdiği gerçek bir kusur (2026-12-25).** P81 (c)'nin devamı. Tanı satırı
  nedeni gösterdi: gerçek bir CNG anahtar dosyası `CREATOR OWNER` (`S-1-3-0`) için açık bir girdi taşır ve betik listeyi
  yeniden yazınca o girdi kayboluyordu. `m5-fix-keygrant-creator-owner` anahtar oluşturmadan, geçici dosyalarla iki
  kabukta gösterdi: erişim listesi `SetAccessControl`, `Set-Acl` ya da `icacls` ile yeniden yazılınca Windows bu yer
  tutucuyu **dosyanın sahibine kalıcı tam denetime çevirir** (ayrıca "korumalı" işaretini koyar ve devralınan girdileri
  yeniden hesaplar); `SetFileSecurityW` çevirmez. Yani betik (aktarıcının anahtarında 2026-12-14'ten, düğüm ve mesh
  anahtarlarında bugünden beri) ve işletim kılavuzunun elle bloğu (2026-09-05'ten beri) özel anahtarın dosyasında sahibin
  hesabına tam denetim bırakıyordu. **Düzeltme:** betik listeyi diskte olduğu gibi okur ve yazar, yalnız tek okuma
  girdisini ekler; yer tutucu, sahip, işaretler ve sıra değişmez; hiç listesi olmayan dosya hatadır. Elle blok yer
  tutucuyu yazmadan önce siler. Kılavuz, bu sürümden önce izin verilmiş anahtarda sahibin girdisine bakılmasını söyler
  (betik onu göstermez, kaldırmaz: bilerek verilmiş bir girdiden ayıramaz). Test listeyi SDDL ile karşılaştırır, üç
  olasılığı (kaldı, silindi, sahibe çevrildi) ayırır ve koşucuda izinden önce ve sonra anahtarla imza atar.
  **Koşucuda** (üçüncü gönderme, `262da737`): gerçek CNG ve CSP anahtarlarında iki kabukta da bütün denetimler geçti (46'şar;
  sahip, işaretler ve girdiler değişmedi; anahtar izinden sonra imza attı). Adımlar yine de hatayla bitti: testin kendi
  temizliği bir temsili dosyayı silemedi (`Remove-Item -Force` önce dosyanın özniteliklerini yazar; o dosya çalıştıran
  hesaba yalnız sahibin liste değiştirme hakkını bırakıyordu). Bu makinede görünmemişti, çünkü Git Bash başlattığı her
  şeye geri yükleme ayrıcalığını açar ve erişim retlerini gizler. `m5-fix-keygrant-cleanup`: her temsili dosya önce
  silinebilir bir liste ve sahip alır; silinemeyen, yakalanmamış hata değil düşen bir denetimdir. İşi düşürmeme işareti,
  iki adımın hatasız bittiği günlükten okunduktan sonra kalkar. *Kural:* bir erişim reddine dayanan denetim bu makinede
  Git Bash'ten değil PowerShell'den başlatılır.
  **Laboratuvar:** oradaki kurulumun test sertifikası eski yolla izin almış olabilir; yükseltmede anahtar dosyasının
  listesi okunur ve yazılır (kaldırma anahtarı zaten siler). **Adlı sınır:** betik küçük bir sınıfı çalışırken derler
  (`Add-Type`); bunu yasaklayan sunucuda izin, hiçbir şeyi değiştirmeden, hatayla durur. `certlm`'in "Manage Private
  Keys" penceresinin aynı çevirmeyi yapıp yapmadığına bakılmadı. *Ders:* temsili dosyalarla "yalnız bir girdi eklenir"
  kanıtlanmıştı; kusuru gerçek anahtarın kendi listesi gösterdi. "Hiç koşmamış bir CI adımı sayılmaz" kuralı
  burada işini yaptı, ama rozetin arkasını okumak gerekti.

## 4. İş paketleri

Yönetim M4'teki gibidir: lider planlar ve birleştirir; Opus ajanları yazar, bağımsız bir Opus okuyucusu inceler, tek düzeltme
turu; her paket kendi çalışma ağacında; sıcak yol ölçümsüz değişmez; testler yalnız bir gerilemenin fark edilmeyeceği yerde.

### Dalga 0: ön çalışma, sözleşme, şema, ortak dikişler
| Paket | Hedef | Alan |
|---|---|---|
| `m5-livekit-qualify` | 1.14.0'ın tam kabul koşusu (laboratuvar); betiklerin sabit sürümü; şablonda webhook bloğu ve TURN'ün 443'ü; güvenlik duvarı ve denetim betikleri; işletim belgesinin LiveKit, kapı ve sertifika bölümleri; Hyper-V yedeğinin durumu (tamamla ya da dondur); kayıt | `deploy/livekit`, `docs/livekit-windows-spike.md` (§4 dışı), `docs/operations.md` (LiveKit bölümleri) |
| `m5-spike-a` | Kabul edilmiş kurulumla, `m5-livekit-qualify` birleştikten sonra: K1'in profiliyle yük ölçümü (tek kapı ve kapı aralığı), kısıtlı istemcinin katılım süresi; karar | laboratuvar; `docs/livekit-windows-spike.md` §4 |
| `m5-lab-turn` (2026-12-14'te eklendi) | TURN/TLS katılımındaki değişmeyen üç saniyenin teşhisi: süre adımlarına ayrılır, neden bulunur, giderilebiliyorsa giderilmiş ölçüm; kayıt | laboratuvar; `docs/livekit-windows-spike.md` (yeni bölüm), gerekiyorsa `deploy/livekit` ve `docs/operations.md`'nin LiveKit bölümü |
| `m5-media-spike` | Atılır dal; olgular plana: vekil üzerinden sinyalleşme (kitaplığın istediği yollar, katılım süresi vekilli ve doğrudan, üretim politikası altında Edge'de ihlalsiz); medya parçasının bizim derleyicimizle boyutu; Edge'de sahte aygıtlarla `getUserMedia` ve `getDisplayMedia`; LiveKit'in ses ve görüntü kapılarının yalnız loopback'e bağlanması (K3); "çıkar, son belirteçle dön" davranışı ve 1.14.0'ın iptal listesi; webhook yinelemesi; zil sesinin kendiliğinden çalması | atılır dal |
| `m5-shell-spike` | Atılır dal; olgular plana: kabukta izin verilen kamera ve mikrofon, yanıtın profile kaydedilmemesi, kendiliğinden çalma izninin yolu; WebView2 seçicisinin listeledikleri ve ses; ekran yakalama olayının bağlanması; sahte aygıt ve yakalama anahtarları (boşluk içeren değer sorunu); eylemli bildirimin kurulmamış uygulamada etkinleşmesi ve CI koşucusunda görünüp görünmediği; simge durumunda arama | atılır dal |
| `m5-contracts` | T1–T3, T9–T11, T15, T16'nın sözleşmesi: küçük arama ipucu çerçevesi, sınırlar ve hata kodları; arama, toplantı, canlı aramalar okuması, cihaz ve abonelik uçlarının imzaları (501 gövdeli); push'un açık olduğunun ve açık anahtarın duyurulması; aktarıcı hizmeti; `docs/protocol.md` M5 bölümü (bildirim ayarları cümlesi dahil); düzey 5 akış biçimi ve koşuculara sunucu eylemleri (benzetilmiş webhook, çalma saati); **üretimden sonra ilk yük kapısı**; kilit commit'i | `api/**`, `docs/protocol.md`, uç imzaları, üretilen tipler, iki koşucu |
| `m5-schema` | **M5'in tek göçü** (yalnız ekler): aramada sürüm, çalma bitişi, medya düğümü ve oda kimliği, sonuç, istek kimliği, toplantı alanları (roller, webinar, bağlantı sırrı), çıkarılanlar; konuşma başına tek canlı aramayı zorlayan süzülmüş tekil dizin ve "canlı aramalarım" okumasının dizini; cihaz yazma yolu; web push abonelikleri. **Dalga 1'in paylaştığı dikişler:** arama deposunun ve durum makinesinin arayüzü, push göndericisinin dikişi. `docs/data-model.md`; `Yanki:Media` ve `Yanki:Push` ayar sınıfları, sırların anahtar halkasındaki yeri, `docs/configuration.md` | `Yanki.Data`, `Yanki.Core` |

### Dalga 1: sunucu, çekirdek, kabuk
Önce (paralel):

| Paket | Hedef | Alan |
|---|---|---|
| `m5-calls` | Durum makinesi, depo, arama uçları, ipuçlarının teslimi, canlı aramalar okuması ve dalga ölçümü, küme bağlantısı yeniden kurulunca onarım (T1–T3, T11) | `Yanki.Core`, `Yanki.Data/Calls`, `Endpoints/Calls`, `Yanki.Realtime` (yeni eşleme ve onarım) |
| `m5-livekit` | Belirteç, oda hizmeti istemcisi, webhook ucu, düğüm kaydı, seçimi **ve yeniden yerleştirme**, sağlık yoklaması ve hazır olma kuralı, sahte LiveKit, `doctor` satırı, ölçüler (T5, T6) | `Yanki.Media` |
| `m5-media-proxy` | Sinyal vekili ve kuralları, günlükte belirteç testi (T7); sahte üst akışa karşı testler; üçüncü taraf bildirimi | `Yanki.Media/Proxy`, tek eşleme satırı |
| `m5-push-core` | Kayıt uçları, `api` düğümündeki kural işi, web push gönderimi, sahte push hizmeti (T15 a–c) | `Yanki.Push/Sender` |
| `m5-push-relay` | SQL'siz rol, iç düğümden aktarıcıya bağlantı ve kimliği, izinli adres geçidi, alan dışı makinede hizmet kimliği, kurulum yolu, `doctor`, işletim bölümü (T15 c) | `Yanki.Push/Relay`, `Yanki.Server/Hosting`, `Yanki.Data` ve `Yanki.Realtime/Cluster`'ın kayıt satırları, `deploy/windows` |
| `m5-client-core-calls` | Çekirdeğin arama girişi, sahte ve başvuru sunucuları (T12) | `clients/packages/core`, `test-utils` |
| `m5-web-ui-kit` | Aygıt listesi, bildirim kutusu, aç/kapa düğmeleri, görüntü karosu, ızgara ilkeli; iki tema (hemen başlar) | `clients/apps/web/src/ui` |
| `m5-shell-media` | İzinler, ekran yakalama dinleyicisi, ilke değeri ve şablonları (T14 a, b); ön çalışmanın CI yoklaması (elle başlatılan, hep yeşil biten iş akışı) ve sınama derlemesinde gerektirdikleri | `src-tauri` (`webview.rs`, `policy.rs`; sınama derlemesinin anahtarları ve zil kaydı), `deploy/desktop/policy`, `harness`, yoklamanın iş akışı |

Sonra:

| Paket | Hedef | Alan |
|---|---|---|
| `m5-calls-jobs` | Çalma süresi, yeniden duyuru ve mutabakat işleri, çıkarılanın yeniden çıkarılması, arama kartı (T4, T5, T10); önce/sonra ölçümleri (`m5-calls` ve `m5-livekit`'ten sonra) | iş kuyruğu, `Yanki.Data/Chat` (yeni yazma girişi) |
| `m5-meetings` | Toplantı oluşturma ve katılım, sahip denetimleri, webinar kipi (T9) (`m5-calls` ve `m5-livekit`'ten sonra) | `Endpoints/Meetings` |
| `m5-shell-call` | Köprü 2: zil bildirimi ve eylemleri, çıkışın sorusu, aramanın güncellemeyi bekletmesi; masaüstü arama davranışının işletim metni (T14 c–e) (`m5-shell-media`'dan sonra) | `src-tauri` (`build.rs`, `main.rs`, `bridge.rs`, `seams.rs`, `ui.rs`, `webview.rs`'in köprü izin listesi), web köprüsü, gerekirse kurulum paketinin kısayolu, `docs/operations.md` 16 |
| `m5-integration` | Kayıt çağrıları, ortak ölçü ve olay listeleri, rol kapıları, M5 akışlarının iki koşucuda koşması | ortak listeler, `Modules.cs` |
| `m5-level5` | T16'nın son adımı; lider sıralar | düzey sabitleri, kilit |

### Dalga 2: arayüz, düzenekler
| Paket | Hedef | Alan |
|---|---|---|
| `m5-e2e-rig` | Akış düzeneğine sabit sürümlü LiveKit ve sahte aygıtlar (ilk iş; kabuk senaryoları da bunu kullanır) | `clients/apps/web/e2e/rig` |
| `m5-web-ring` | İlk yük dinleyicisi, zil arayüzü ve sesi, bildirim, sekmeler arası yanıt iletisi ve arama sürerken devir kuralı (T13) | `features/calls/attach.ts`, `features/calls/ring`, `data/activeTab.ts`, `data/controller.ts` |
| `m5-web-surfaces` | Var olan ekranlardaki yüzeyler: konuşma başlığında arama ve toplantı düğmeleri, süren arama bandı, zaman çizelgesinde arama kartı, liste önizlemesi ve bildirim metni, cevapsız arama sayacı (T10, T11) | `features/timeline`, `features/sidebar`, `features/settings` (bildirim) |
| `m5-web-call` | Tembel medya parçası: LiveKit sarmalayıcısı, arama penceresi, katılmadan önce denetim, aygıt seçimi, hata iletileri, T6'nın yer sorma kuralı; bütçe satırı | `features/calls/room` |
| `m5-web-meeting` | Izgara ve konuşmacı görünümü, ekran paylaşımı, sahip denetimleri, webinar görünümü (`m5-web-call`'dan sonra) | `features/calls/meeting` |
| `m5-web-push` | Hizmet işçisi, abonelik ve çıkışta iptali, içerik tercihinin işçinin okuyabildiği yere taşınması, ayar anahtarı (T15 d) | `clients/apps/web` (işçi dosyası, ayarlar) |
| `m5-admin-media` | Medya düğümleri, odalar ve katılımcılar, süren aramalar, push'un durumu | `Endpoints/Admin`, web admin |
| `m5-e2e-media` | Arama ve toplantı akışları, webinar ve çıkarma akışları (5. ve 11. satır; arayüz paketlerinden sonra) | `clients/apps/web/e2e` |
| `m5-shell-scenarios` | Kabuk senaryoları: 1:1 arama kabuk–Edge, simge durumunda arama, arama sürerken güncelleme ve çıkış (`m5-e2e-rig`'den sonra) | `clients/apps/desktop/harness` |
| `m5-ci-media` | CI'da medya işi: koşucuda LiveKit, düğüm, iki tarayıcı; yalnız doğruluk | `.github/workflows` |
| isteğe bağlı | `m5-presence-incall` ("aramada" durumu; 1.2'deki nedenlerle ve sahibin görünürlük kararıyla), `m5-notify-reply` (bildirimden yanıt), `m5-shell-hotkey` (genel kısayol), `m5-shell-idle` (boşta algılama), `m5-long-text` (uzun metnin dosyaya çevrilmesi, M2 K10) | kararı dalga 2 başında |

### Dalga 3: kanıt
| Paket | Hedef |
|---|---|
| `m5-measure` | Ölçüm düzeneğinin yeniden tohumlanması; 2., 3., 5., 6. ve 9. satırlar; 4. satırın tatbikat koşusu; kayıt. P57 a ile iki pakettir: `m5-measure-calls` (2., 3., 5., 6.) ve `m5-measure-load` (9., tatbikat, devredilenler) |
| `m5-lab` | Laboratuvar: 7. satır, iki makineyle arama (2. satırın laboratuvar ayağı), gerçek WebView2 istemcisi (8. satır), aktarıcının kurulumu ve web push (10. satır b); kayıt. P57 a ile push ayağı, sahibin çıkış yanıtını bekleyen ayrı küçük bir pakettir |

`m5-lab` için (2026-12-14): laboratuvarın dizin alanı `.local` ile bittiği ve orada DNS kaydı açılmadığı için TURN'ün adı
medya düğümünün adresidir ve sertifika o adresi taşır (T7); gerçek WebView2 istemcisi aynı beklemenin kabukta da olup
olmadığını bir kez `.local` adla dener.
| `m5-pilot-guide` | `docs/pilot.md`'nin arama bölümü: pilot sunucusuna LiveKit, TURN adresi ve sertifikası, katılımcılara söylenecekler |
| pilot | Gerçek kişilerle, aramalarla (K10) |
| kapanış denetimi | On dört satır bağımsız okuyuculara, depodaki kanıta karşı |

### Sıra, paralellik ve makine
`m5-contracts` ve `m5-schema` birleşmeden dalga 1 kesilmez; `m5-spike-a`, `m5-livekit-qualify`'dan sonra koşar ve kodu
bekletmez; `m5-media-spike` vekil kararını doğrulamadan `m5-media-proxy` başlamaz. `m5-shell-media` ön çalışmanın izin ve yakalama
hükümleriyle başlar (sözleşmeye ve şemaya dayanmaz); `m5-shell-call`, yoklamanın gerçek bildirim ve seçici üzerine
hükmünü bekler (ön çalışma bu ikisini geliştirme makinesinde göremezdi: sahibin ekranıdır). `m5-web-ui-kit` hemen başlar. Dalga 1'in "sonra" paketleri adı yazılı paketleri bekler. Laboratuvara
aynı anda tek mühendis girer; ölçüm koşuları laboratuvar pencereleriyle çakıştırılmaz (aynı makinenin işlemcisi ve belleği).
Bu makineye hizmet ve MSI kurulmaz; LiveKit yalnız K3 evet ise ve yalnız loopback'te çalışır. Açık dizinlere ve belge
sitelerine giden istekler proje ya da sahibi hakkında bir şey taşımaz.

### Dalga 0'ın durumu ve liderin kararları
- **Başlangıç (2026-12-14).** Sahibin yanıtıyla aynı gün başladı: `m5-livekit-qualify` (laboratuvar), `m5-media-spike`,
  `m5-shell-spike`, `m5-contracts`, `m5-schema` ve hemen başlayabilen `m5-web-ui-kit`. Her paket bir Opus mühendisi,
  bağımsız bir Opus okuyucusu ve tek düzeltme turu.
- **`m5-web-ui-kit` birleşti (2026-12-14, `d4d046db`).** Arama ve toplantı ekranlarının parçaları
  `clients/apps/web/src/ui/call`'dadır: gelen arama kutusu, arama çubuğunun düğmeleri, aygıt seçici, görüntü karosu,
  sayfalanan ızgara (ekrandaki karoları, kutusunu ölçtükten sonra bildirir), "arama sürüyor" bandı; iki dil, iki tema.
  Yalnız sunumdur ve yalnız tembel parçalar içindir: ilk yük bayt bayt aynıdır (247,08 kB). Okuyucunun beş bulgusundan
  dördü düzeltildi. *Liderin kararları:* (1) ızgaradaki en küçük karo genişliği sabit sayı olarak kalır (kitin "yalnız
  belirteç" kuralına gözden geçirilmiş istisna: temanın değil ızgaranın kuralıdır, 6. satırın ölçümüyle oynar, belirteç
  olsaydı ilk yükün biçem dosyasına girerdi); (2) gelen arama kutusuna odağı taşıyan tuş Ctrl+Shift+Boşluk'tur;
  (3) kipli bir pencere açıkken odak oradan çıkamaz ve tuş kutuya ulaşmaz: `m5-web-ring` bunu çözer (pencereyi kapatır
  ya da tuştan doğrudan yanıtlar); (4) arama biçem dosyası (2,53 kB) ilk yüklenen arama parçasıyla gelir, bölünmez.
- **`m5-shell-spike` bitti (2026-12-14); belgesi `docs/spike-shell-media.md`.** Geliştirme makinesinde, sınama
  derlemesiyle, sahte aygıtla, pencere ekran dışında. *Görülenler:* kamera ve mikrofon sabitlenen kökene sorusuz verilir
  ve kaydedilmez, ama üç değişiklikle (T14 a'ya işlendi); ekran yakalama olayı seçiciden önce gelir ve ana çerçeve
  dışındaki istek iptal edilebilir (T14 b durur); arama sürerken var olan komut güncellemeyi bekletir (T14 d durur);
  yalnız tepsideki Çık sorabilir, ikinci başlatmanın `--quit`'i ve kurulumun kapatma isteği soramaz (K7 zaten böyle);
  pencere küçültülmüş ya da tepsideyken ses ve bağlantı aynı hızda sürer, görüntü çizilmez, zamanlayıcılar saniyede bire
  iner; tepside yedi dakika tutulan aramada da kısma görülmedi (T14 f durur). *Görülemeyenler* (sahibin ekranı): gerçek
  bildirim ve düğmesine basış, WebView2 seçicisinin listesi, ses seçeneği ve kabuğun kendi penceresinin kişisiz seçimi;
  bunlar CI koşucusundaki yoklamaya kaldı. *Kayda geçen kusur:* bir koşuda sınama penceresi birkaç saniye ekranda
  göründü (etkinleşmedi, içinde boş sınama sayfası vardı); neden, ilk başlatmada pencere yeri anahtarının yok
  sayılmasıdır. *Liderin kararları:* (1) zil sesi: T14 (a)'daki yeni kural (kökene izin yok; zili kimin çalacağına kabuk
  karar verir); (2) yoklama ayrı paket olmaz: `m5-shell-media` onu ve sınama derlemesinde gerektirdiklerini `main`'e
  getirir, lider koşar; `m5-shell-call` hükmü bekler (sıra paragrafı düzeltildi); (3) sınama derlemesinin tarayıcı
  bağımsız değişkeni boşluk içeren değeri taşır ve ilk başlatmada pencere yeri uygulanır: ikisi de `m5-shell-media`'nın
  işidir; (4) sahte aygıt arayüzü anahtarı (`--use-fake-ui-for-media-stream`) izin işleyicisini atladığı için kabuk
  düzeneklerinde kullanılmaz; (5) T14 (c) yoklama koşana dek geçicidir.
- **`m5-schema` birleşti (2026-12-14, `f0daac23`).** M5'in tek göçü (`M5Calls`, yalnız ekler), Core'daki dikişler
  (arama deposu, saf durum makinesi, ipuçları, aramalar ile medya arasındaki iki yön, anahtar depoları, cihaz kaydı,
  abonelik deposu, push taşıyıcısı), `Yanki:Media` ve `Yanki:Push` ayarları, günlük numaraları. Konuşma başına tek canlı
  aramayı süzülmüş tekil dizin zorlar. "Canlı aramalarım" okuması dal başına iki dizin aramasıdır (tanı: 243 üyeliği olan
  kişi için ~600 mantıksal okuma, 0,3 ms işlemci; tohumlanmış LocalDB, paylaşılan makine). Okuyucunun yedi bulgusundan
  altısı düzeltildi (geçiş aramanın yerine de bakar; yokluk olayı listenin gördüğü medya oturumunu taşır; ayar aralıkları
  protokolünkilerdir; biten odanın sonucu koltuklardan çıkar; canlı aramalar okuması sayfalıdır; susturma "satır yok"
  ile "katılmamış"ı ayırır). *Liderin kararları:* (1) grup aramasında arayan aramayı herkes için bitiremez: çalarken
  iptal eder, sürerken ayrılır, arama kalanlarla sürer; "herkes için bitir" birebirde arayanın ve toplantıda sahiplerin
  işidir (sözlüğün yazımı; sözleşme birleşince protokolün cümlesi buna çekilir); (2) şemanın ve sözleşmenin sınır
  sabitleri sözleşme birleşince tekleştirilir; (3) ayarların bağlandığı yeri `m5-integration` modüllere taşır;
  (4) aktarıcı yanındaki ayar anahtarları `m5-push-relay`'in onayına kadar taslaktır.
- **`m5-media-spike` bitti (2026-12-14); belgesi `docs/spike-media.md`.** *K3:* LiveKit 1.14.0 (özeti doğrulanmış resmî
  ikili) geliştirme makinesinde yalnız loopback'te çalışır; on altı başlatmanın hepsinde dinleyen yalnız iki loopback
  kapısıydı ve çalışmanın klasörlerini adlandıran güvenlik duvarı kuralı oluşmadı. Koşulu: TCP üzerinden medya kapısı
  kapatılır (o kapı adres almaz, her arayüzde dinler); akış düzeneği LiveKit'i bu yapılandırmayla başlatır. *Hükümler:*
  T5, T6, T7, T13 ve T17'ye yukarıda işlendi. *Sayılar (tanı; loopback, sahte aygıt):* vekilli ve doğrudan katılım p95
  218 ve 222 ms; vekildeki bağlantı başına 150–190 kB, iş parçacığı yok; `api` düğümü öldürülünce medya akmaya devam
  etti, sinyal 7–9 sn'de geri geldi; webhook alıcısı 65 sn kapalıyken dört olay kalıcı olarak kayboldu (dört deneme,
  otuz saniyeyi aşan kuyruk atılır): T4'ün mutabakatı zorunludur. *Görülemeyenler:* arka ve uyuyan sekmede zamanlayıcı
  ve bağlantı, kullanılmış profilde zil sesi, düğümün düzgün duruşu. *Liderin kararları:* (1) T6'nın istemci kuralı
  yukarıdaki yazımdır; (2) zil sesi için T13'ün yeni cümlesi; (3) `m5-media-proxy` başlayabilir; (4) çalışmanın okuyucusu
  geliştirme makinesinde M0'ın LiveKit denemesinden kalmış altı gelen-izin kuralı buldu (bu çalışmanın değil): sahibe
  bildirilir, kuralı sahip kaldırır ya da kaldırmamızı söyler.
- **`m5-livekit-qualify` birleşti (2026-12-14, `005b4acb`); kayıt `docs/livekit-windows-spike.md` 1.9.** LiveKit 1.14.0
  laboratuvar düğümünde üç tam kabul koşusunu geçti (her biri 117 denetim); betikler 1.14.0'a sabit, şablonda TURN/TLS 443,
  webhook ve belirteç iptali açık; internetsiz düğüm ikilileri bir klasörden alır. Gerçek istemciyle görülenler: UDP
  kapalıyken tarayıcı TCP üzerinden ICE'a geçer, o kapı da kapalıyken TLS üzerinden aktarmaya (tarayıcının istatistiğinden);
  güvenilmeyen sertifikayla katılım düşer. Webhook: imza ham bir belirteçtir, gövdenin özetini taşır; alıcı kapalıyken beş
  deneme yapılır, sıradaki olaylar otuz saniyede atılır, sonradan hiçbir şey yeniden gönderilmez; gövde odanın TURN
  parolasını taşır (günlüğe yazılmaz). İlk iş olarak, M4'te Windows'un iki makineye eklediği dosya paylaşımı kuralları
  kayıttaki listelere göre geri alındı (on iki kural kaldırıldı, on iki kuralın profili eski haline döndü; K2). Kayda
  geçen kusur: bu adımın deneme koşusu, betiğin bağımsız değişkeni yanlış okuması yüzünden değişikliği uyguladı; kural
  başına denetimler önce çalıştığı için sonuç planlananın aynısıdır. Okuyucunun yedi bulgusundan altısı düzeltildi.
  *Liderin kararları:* (1) 7. satır ilk kanıtla risk altındadır (risk 6'ya yazıldı); teşhis, yük ölçümünü beklemeden,
  `m5-lab-turn` adlı küçük bir laboratuvar paketidir; (2) anahtar değişimi sırasında webhook imzasının tutmadığı kısa
  aralık M5'te kabul edilir (işletim belgesi anahtarı aramasız düğümde değiştirmeyi söyler; aralıksız değişim M7'nin
  izleme listesine); (3) anahtarı koyan komutun adını `m5-livekit` işletim belgesine yazar; (4) M4'ün ilk paylaşım
  denemelerinden (2026-12-09) kalan daha eski kural değişiklikleri bu görevin listesinde değildi: bir sonraki laboratuvar
  girişi onları da kayıtla karşılaştırır ve kayıt yetiyorsa geri alır; (5) düğümde ağ hizmeti hesabına verilmiş "hizmet
  olarak oturum açma" hakkının kaynağı bilinmiyor (hizmet sarmalayıcısı verir; M0'dan kalmış olabilir): dokunulmadı,
  sahibe bildirilir.
- **`m5-contracts` bitti (2026-12-14); `m5-wave0-unify` ile birlikte girecek.** Tel: küçük arama ipucu çerçevesi,
  mesajda arama kartı, sınırlar; HTTP: on sekiz istemci ucu (aramalar, toplantılar, cihaz, abonelik), üç admin okuması,
  LiveKit'in çağırdığı webhook yolu, hepsi 501 gövdeli; kümeye aktarıcının tek çağrısı; `docs/protocol.md`'nin M5 bölümü;
  düzey 5 akış biçimi ve koşucuların sunucu eylemleri. İlk yük değişmedi (247,08 kB): çerçeve tanımları ilk yükte değil,
  tembel bir parçadadır (T13'ün varsayımı yanlıştı; bütçe riski bu kadar azaldı). Kendi dalında bütün takımlar ve akışlar
  geçti. Okuyucunun sekiz bulgusundan ikisi düzeltildi, beşi liderin kararıydı: P10–P14 ve P16. Şema ile aynı sözlükten
  paralel yazıldığı için iki paketin ayrıştığı yerleri `m5-wave0-unify` tek metne indirir (protokol, durum makinesi,
  sabitler, ayarlar) ve kartın satırdaki biçimini getirir (P15); dalga 1'in kalanı ondan sonra kesilir.
- **`m5-shell-media` birleşti (2026-12-14, `1d98feab`).** Kamera ve mikrofon sabitlenen kökenin ana çerçevesine sorusuz
  verilir ve kaydedilmez; çerçeve düzeyindeki her istek reddedilir; profilde kalmış yanıtlar her açılışta silinir ve ilk
  gezinme bunu bekler; koruma, silme ya da "kaydetme" sağlanamıyorsa yanıt rettir. Ekran yakalama ana çerçeve dışında
  iptal edilir. Yeni ilke değeri otomatik izni kapatır (şablonlarda, iki dilde). Sınama derlemesinin iki kusuru giderildi
  (boşluklu tarayıcı bağımsız değişkeni; ilk başlatmada pencere yeri) ve düzenek, bir kişinin masaüstünde ekranda
  görünecek pencereyi açmayı reddeder. Düğümsüz dört senaryo Desktop iş akışına eklendi (koşucuda yeşil görülene dek işi
  düşürmeyen adım olarak). CI yoklaması `main`'dedir: üç kayıt biçimiyle gerçek zil bildirimi (Yanıtla ve Reddet'e
  basılır), seçicinin listesi, kabuğun kendi penceresinin seçimi, ilke kapalıyken kişinin yanıtının oturum boyunca
  tutulup tutulmadığı. Okuyucunun altı bulgusundan dördü düzeltildi. *Liderin kararları:* (1) medya kurallarının
  gerektirdiği en düşük WebView2 çalışma zamanı 130.0.2903.40'tır; daha eskisinde kabuk ekran paylaşımını koruyamaz, o
  yüzden köprü bunu bildirir ve web uygulaması orada ekran paylaşımı sunmaz (`m5-shell-call` ve `m5-web-call`);
  (2) görünür pencere isteyen `basics` senaryosu yalnız koşucuda koşar ve başka yerde kendini notla atlar
  (`m5-shell-call` getirir); (3) ilke önce makineden, sonra kullanıcıdan okunur; (4) ilke kapalıyken WebView2'nin kendi
  sorusuna verilen yanıtın oturum içinde tutulup tutulmadığı yoklamanın sonucuna bağlıdır: tutuluyorsa azaltma
  `m5-shell-call`'a girer.
- **`m5-lab-turn` birleşti (2026-12-14); kayıt `docs/livekit-windows-spike.md` 1.10.** TURN/TLS katılımındaki üç saniyenin
  nedeni bulundu ve kaldırılarak kanıtlandı (risk 6 ve T7'ye yazıldı). İnternetsiz düğümde hizmet sarmalayıcısının
  klasörden kurulumu ilk kez gerçekten koştu ve belgedeki gibi çalıştı. Laboratuvarda ayrıca, M4'ün ilk paylaşım
  denemelerinin neden olduğu ve öncesi kayıtlı olan altı "dosya sunucusu uzaktan yönetimi" kuralı kaldırıldı; kalan
  paylaşım kuralı değişiklikleri kayıtla eşleştirilemedi (Windows o kuralları sonradan yeniden adlandırmış) ve olduğu
  gibi bırakıldı: sahibe bildirilir. Okuyucunun altı bulgusundan dördü düzeltildi; ikisi planın sonucu taşımasıydı
  (yukarıda).
- **`m5-media-proxy` birleşti (2026-12-14, `fa82027d`).** `/media` altındaki her şey sunucunundur: vekil yalnız
  kitaplığın dört sinyal yolunu, yalnız ayarlarda adı geçen medya düğümüne iletir; önekin `HEAD`'ini kendi yanıtlar;
  gerisini yerinde reddeder. Üst akışa bir şey açmadan önce belirtecin biçimini, imzasını ve süresini o düğümün
  anahtarıyla, LiveKit 1.14.0'ın yaptığı gibi denetler (P9). Başlıklar iki yönde izin listesinden geçer. Belirteç günlüğe
  ulaşamaz: vekil kitaplığının kategorileri her düzeyde susturuldu, istek satırı sorgusuz yazılır ve günlük en ayrıntılı
  düzeydeyken bütün çıkışları arayan bir test vardır. Boşaltma başlayınca vekilli bağlantılar kapanır; ölü düğüm 502,
  SQL yokken 503'tür. Tanı: vekilli bağlantı doğrudan bağlantıdan ~32 kB fazla yönetilen bellek tutar, iş parçacığı
  tutmaz (1000 bağlantı, loopback). YARP 2.3.0 bildirimiyle geldi; `docs/operations.md` 18. bölüm. Okuyucunun dört
  bulgusundan üçü düzeltildi (SQL yokken 500 yerine 503; HTTP/2 üzerinden WebSocket sınandı; uzunluğu yazılmamış gövde
  reddedilir). *Liderin kararları:* (1) medya düğümünün anahtarı arama yokken değiştirilir; iki anahtarın bir süre
  birlikte geçerli olması M7'nin izleme listesine (kabul koşusundaki kararla aynı); (2) kayıt ve eşleme satırlarını
  `m5-integration` ekler; (3) kitaplık katılım isteğini adresin sorgusunda taşır ve sunucunun istek satırı sınırı 8 kB'dir:
  gerçek bir teklifin sığıp sığmadığını `m5-e2e-rig` ölçer, sınır gerekirse lider tarafından yükseltilir.
- **CI, `20b0f770`: sunucu işi kırmızı, tek test, zamanlama (2026-12-14).** Aramanın düzenleme ve silmeyi sonuçlara
  yansıtma süresini sınayan M3 testi on örneğin her birini 2 sn altında istiyordu; koşucuda iki örnek 4,5 ve 2,5 sn
  sürdü (2026-12-08'deki düşüşün aynısı), öteki sekizi 0,1–1,3 sn. Gönderilen değişikliklerin hiçbiri aramaya
  dokunmuyordu. *Liderin kararı:* doğruluk takımı aç kalmış bir koşucunun kuyruğunda düşmez: test doğruluğu aynen sınar,
  süreyi beş düzenleme ve beş silme örneğinin ortancasında ister (`823eb228`; kuyruk M3 kaydında ölçülüdür). Arama
  testlerindeki beş başka üst sınır (bir zaman aşımı artı pay) listelendi ve bırakıldı; biri koşucuda düşerse payı
  genişletilir.
- **`m5-wave0-unify` birleşti; sözleşme `main`'de (2026-12-14, `087a9e21`).** Sözleşme ile şemayı tek metne indiren
  tur: protokolün arama bölümü, çerçeve tanımlarının açıklamaları, durum makinesi, deponun ve ipuçlarının sözleri,
  ayarlar ve belgeler P10–P16'yı aynı biçimde söyler. Çalma bitişi tam olarak bir satır çaldığı sürece tutulur ve çalan
  aramalar dizini buna süzülür (M5'in tek göçünün içinde düzeltildi; göç yine tektir). Kart mesaj satırının üstveri
  sütununda, sürümlü kısa bir biçimde durur; hiçbir okuma yolunun SQL'i değişmedi (eşleme bedeli ölçüldü: fark gürültü
  içinde). Sınırların tek yeri sözleşme sabitleridir; arama hız kovaları `Yanki:Media` altında ayardır. Okuyucunun beş
  bulgusundan dördü düzeltildi (çalan satırda ayrılma rettir; kartın çerçeve terimi bir kez sayılır; çalan aramalar
  taraması dizinin bütün koşulunu yazar; çıkarılmış kişiye biten aramada da çıkarıldığı söylenir); beşincisi P17'dir.
  Birleştirmede lider, sinyal vekilinin medya düğümü adı denetimini sözleşme sabitlerine taşınan yerine bağladı (iki
  satır). *Sonraki paketlere kalanlar:* düzenleme toplu işinin arama türündeki mesajı reddetmesi (`m5-calls-jobs`; sıcak
  yol, önce/sonra ölçümüyle); ipucu çerçevesinin tür etiketi ve eşlemesi (`m5-calls`).
- **`main` doğrulandı (2026-12-14 09:57Z, `087a9e21`):** .NET 2.148 test ve 20 atlanan (sözleşme 159, bütünleştirme 927,
  arama 103, birim 880, yük araçları 79); istemci denetimleri; web 45 akış; ilk yük 247,08 / 250 kB, çekirdek 35,62 / 36
  kB; kabuk 82 ve 83 test; bildirim denetimi. Kalan yok.
- **Dalga 0 tamamlandı (2026-12-14).** Yedi paket ve iki ek (`m5-lab-turn`, `m5-wave0-unify`) birleşti; iki ön çalışmanın
  belgeleri `main`'de. Açık kalanlar: `m5-spike-a` (yük ölçümü; sahibin ayıracağı makine boyutunu bekliyor) ve CI
  koşucusundaki yoklama (lider koşar; `m5-shell-call` onu bekler). Dalga 1'den `m5-web-ui-kit`, `m5-shell-media` ve
  `m5-media-proxy` de birleşti.
- **Dalga 1'in kalanı başladı (2026-12-14, taban `087a9e21`):** `m5-calls`, `m5-livekit`, `m5-push-core`,
  `m5-push-relay`, `m5-client-core-calls` ve küçük `m5-late-decline`. Ortak kural: M5'in akış dosyaları
  `api/fixtures`'a `m5-integration`'dan önce girmez (sunucu koşucusu onları 501 gövdelere karşı koşardı); her paket
  taslak akışını kendi testlerinin yanında tutar. Bağlantı açılışındaki M5 duyurularının tamamı `m5-calls`'ındır.
- **`m5-late-decline` birleşti (2026-12-14, `e66a2100`).** P17 durum makinesinde ve protokolde: süre dolduğu anda ya da
  sonra gelen ret ve çalan satırdaki ayrılma satırı "cevapsız" bulur ve bir şey değiştirmez; yanıtlanmamış arama, süre
  işi önce koşsa da koşmasa da "cevapsız" biter. Aynı geç isteğin iki sırada aynı satırı ve aynı sonucu verdiğini bir
  test sabitler (birebirde ve bir üyesi yanıtlamış grupta). Telde değişiklik yok.
- **CI, `823eb228`: sunucu işi yine kırmızı, bu kez M4'ün tarama testlerinden biri (2026-12-14).** Geç dönen tarayıcı
  yanıtlarından sonra beş karar bekleyen test altı karar buldu. Gönderilen değişikliklerin hiçbiri taramaya dokunmuyordu
  ve yeniden koşturma yeşil bitti; ama bunun yalnız testin zamanlaması mı, yoksa aç kalmış bir düğümde üründe de ortaya
  çıkabilecek bir yarış mı (bir kararın iki kez yazılması, geç bir yanıtın yazılması) olduğu bilinmiyor. *Liderin kararı:*
  tahmin edilmez, gevşetilmez: `m5-ci-filecheck` hatayı yavaşlatılmış koşulda yeniden üretir, hangisi olduğunu kanıtıyla
  söyler ve kaynağında düzeltir. O birleşene dek `main` gönderilmez (aynı test sahibe üçüncü bir kırmızı ileti
  göndermesin); gönderilmeyi bekleyen işlerin hepsi doğrulanmıştır.
- **CI koşucusundaki yoklama koştu (2026-12-14).** Sonuç T14 (c)'ye yazıldı: koşucuda bildirim gösterilemiyor. Ekran
  seçicisi ve WebView2'nin kendi izin sorusu da okunamadı (yoklamanın arayüz araması onları bulamadı; ana çerçevenin
  yakalama isteğinin seçiciye ilerlediği görüldü). *Liderin kararları:* (1) `m5-shell-call` yoklamayı beklemeden başladı;
  (2) seçicinin listesi ve ses seçeneği için yoklamanın araması `m5-shell-scenarios`'ta iyileştirilir; (3) gerçek
  bildirim bir kişiye gösterilir (laboratuvarda sahibin açacağı oturumda ya da pilotta); `m5-shell-call` o kişinin
  izleyeceği beş dakikalık adımları yazar.
- **`m5-ci-filecheck` birleşti: hata üründe değil, testin sahte tarayıcısındaydı (2026-12-14, `9224216a`).** Sahte
  tarayıcı, işaretin yerini bütün çağrıların paylaştığı tek bir alanda tutuyor ve yanıtını oradan veriyordu; takılı iki
  çağrı birlikte bırakılınca işaretsiz dosyanın çağrısı ötekinin az önce yazdığı değeri okuyup "zararlı" diyebiliyordu.
  Ürün de geç gelen "zararlı" yanıtı için kuralının dediğini yaptı: yazdı. Okuma ile yazmaya gecikme konarak yeniden
  üretildi (aynı satırda aynı 5'e karşı 6; altıncı karar ikinci dosyanındı ve geç-zararlı yolundan yazılmıştı). Ürünün
  yolları testin sorduğu soru için okundu: geç gelen ve zararlı olmayan bir yanıtı yazan ya da bir kararı iki kez yazan
  yol bulunmadı. Düzeltme yalnız testtedir: sahte tarayıcı her çağrıyı kendi yerel değerinden yanıtlar; sahte yazıcı ve
  yayıncı kilit altında kaydeder (gerçek bir ikinci karar da kaybolamaz). Sınama gevşetilmedi: ürün yerelde geç "zararsız"
  yazacak ya da iki kez yazacak biçimde bozulunca düzeltilmiş test düşer. Tarama sınıfı art arda yirmi kez geçti.
  *Liderin kararı ve izleme listesi (M7):* okuyucunun bulduğu eski bir kusur: sağlayıcı çağrısı tam süre bitişinde
  dönerse bir kararın sayacı ve günlük olayı iki kez sayılabilir (saklanan karar doğru kalır; yazıcının ikinci yazışı
  hiçbir şey değiştirmez). Düzeltmesi dondurulmuş bir çekirdek arayüzüne dokunur; işletmenin sayılarını az da olsa
  yanıltır, güvenliği etkilemez: M7'nin izleme listesine. *Ders:* işçinin iki yuvasından ve bakım geçişinden çağrılan
  test sahteleri eşzamanlı çağrılır; çağrı başına yanıt yerelde tutulur, kayıt kilit altında yapılır. Bütün .NET
  takımları bu dalda ayrıca koşmadı (takım bayrağı o sırada bir ölçümdeydi); değişiklik tek bir test dosyasıdır, sınıfı
  `main`'de geçti ve gönderimin CI'ı hepsini koşar.
- **`m5-client-core-calls` birleşti (2026-12-14, `283776e3`).** Çekirdeğin arama girişi (`@yanki/core/calls`) kendi
  girişidir ve kendi boyut satırı vardır: 6,02 / 7 kB; `createChatClient` 35,64 / 36 kB; ilk yük değişmedi (247,08 kB).
  Arama ipuçlarını sohbet bağlantısından dinler; her bağlantı açılışından ve her yeniden eşitleme isteğinden sonra "çalan
  ve süren aramalarım"ı okur; sürüm kuralını, biten aramanın geri gelememesi için iz bırakarak uygular; kişinin kendi
  satırına göre çalar ve zili sunucunun verdiği bitişte, tekdüze saatle susturur; koltuğu başka bir isteğin tuttuğunu
  "başka cihazda yanıtlandı" sayar; istekleri kendi kimlikleriyle yineler ve hiç hata fırlatmaz; medya sinyali
  kaybolunca yer sorma kuralını (T6) taşır. Başvuru sunucusu düzey 5 aramaları konuşur; arayüz paketleri için girişin bir
  sahtesi dışa verilir; üç düzey-5 akışı sınama araçlarının yanında taslak olarak durur. Okuyucunun dokuz bulgusunun
  hepsi düzeltildi; önemlileri: yeni koltuk verilmeden önceki aramadan ayrılınmaz (reddedilen bir kabul kişiyi içinde
  olduğu aramadan düşürüyordu); son ipucu kaybolan zil bir kez okunur (cevapsız arama olayı o cihazda da doğar); başka
  düğüme taşınan arama "yeniden bağlanıyor"da kalmaz; kullanılmayan belirteç yirmi saniyede atılır. *Liderin kararları:*
  (1) **çekirdekte tek düzey kapısı vardır:** giriş, etkin düzey 5'in altında kullanılamaz; yani ürün, `m5-level5`
  istemci düzeyini yükseltene dek arama yapmaz ve arayüz paketlerinin testleri düzey 5'i açıkça ister; (2) **kartın
  içeriği istemci deposuna ulaşır:** saklanan mesaja isteğe bağlı tek bir alan eklenir (aramanın kimliği, türü, sonucu,
  başlangıcı, süresi); depo biçiminin sürümü değişmez, eski satır kartsız okunur ve arayüz onu düz "arama" satırı olarak
  çizer (`m5-client-core-card`; aynı paket başvuru sunucusunun reddini P17'ye getirir); (3) zilin yerel bitişinden sonra
  son durum, sunucunun süre işiyle yarışmamak için 5 sn beklenip okunur; (4) arama girişinin bütçesi 7 kB'dir; (5) M5'in
  hata kodları sohbetin dondurulmuş kod listesine eklenmez (giriş kendi küçük HTTP çağırıcısını kullanır; başka bir modül
  isterse yeniden bakılır); (6) üç taslak akışın adları protokol tablosunun `m5-calls` ve `m5-calls-jobs`'a verdiği
  adlardır: `m5-integration` her birinden tek kopya bırakır ve akışların "arayan kendi ipucunu da alır, çerçeveler sırasız
  bir kümeden gelir, akış sırasında yeniden duyuru gelmez" varsayımlarını gerçek sunucuya göre düzeltir.
- **`m5-calls` birleşti (2026-12-14, `7c4e3916`).** Aramalar sunucuda, medya dikişine kadar gerçek: arama deposu (her
  geçiş sürüm ve yerleşim korumalı tek güncelleme; eylemin üyelik kanıtı aynı ifadede; SQL dışına çağrı yapılırken açık
  işlem yok); başlat, okumalar, kabul, ret, iptal, ayrıl, herkes için bitir ve "aramam nerede" uçları protokolün adım
  sırasıyla; ipucu çerçevesi ve eşlemesi; kişiye ve konuşmaya ipuçları (konuşma ipucu kalıcıdır: kuyruk taşması o
  konuşma için yeniden eşitleme isteğine döner; kuyruğun kodu değişmedi); düğümler arası bağlantı geri gelince yerel
  kişilerin canlı aramalarının yeniden gönderilmesi (iki düğümlü test: bağlantı kopukken başlatılan arama, bağlantı
  dönünce 10 sn içinde çalar; onarım kaldırılınca test düşer); medya olaylarının uygulanması (başka düğümün, odanın ya da
  oturumun olayı yok sayılır); düzey 5 bağlantıya açılışta söylenenler. Canlı aramalar okuması ölçüm nüfusunda 149
  mantıksal okuma, çalıştırma başına 0,13–0,15 ms işlemci (tanı). Okuyucunun on bulgusundan yedisi düzeltildi; önemlileri:
  canlı aramalar listesi kişinin kendi satırını her durumda taşır (reddi kaçıran cihaz bir sonraki okumada susar); yalnız
  oluşan arama başlatma kovasından düşer (medya kesintisinde yineleyen kişi sonradan engellenmiyor); süresi dolmuş satıra
  "çalıyor" ipucu gitmez; başarısız bir anahtar yenilemesi iyi anahtarı silmez. Üçü liderin kararıdır: P19, P20, P21;
  T1'in seçimi P18'dir. *Borçlu kalanlar (`m5-calls-finish`):* P20 ve P21'in uygulanması; dalganın taban commit'e karşı
  koşusu ve dalgada her kipte görülen 1–7 yinelenen canlı teslimin tabanda da olup olmadığı (bağlantı açılışı sıcak
  yoldur; "önce" sayısı henüz yok); canlı okumanın yeni planı ve sayısı; oluşturma ile yerleştirme arasında çöken
  isteğin bıraktığı yerleşimsiz aramanın nasıl toparlandığı. Düzeltme turunda bütün takımlar koşmadı (bayrak başka
  paketteydi): lider birleştirmeden sonra `main`'de koşar. *`m5-calls-jobs`'a:* yeniden duyuru yalnız çalan satırlara
  gider ve süresi dolmuş satırı atlar; koltuğun oturumu bitince koltuğun bitmesi (P1) mutabakatın okuduğu olaydan uygulanır.
- **`main` doğrulandı, bir zamanlama testi dışında (2026-12-14 12:13Z, `7a76bb57`; `m5-calls` birleşmiş hâliyle).**
  İstemci denetimleri, web 45 akış, ilk yük 247,08 kB, kabuk testleri, sözleşme 159, arama 103, birim 886, yük araçları 79
  geçti; bütünleştirmede 939 geçti, **biri düştü**: M4'ün "pay susarken sohbet etkilenmez" testinde susma sırasındaki 38
  mesajdan birinin onayı 1.387 ms sürdü (sınır 1 sn). Aynı koşuda susmadan önceki ve sonraki dilimlerde de SQL'e dokunan
  isteklerde (sohbet onayı, hazır olma ucu) birer 390–490 ms'lik sapma vardı; SQL'e dokunmayan sağlık ucu 0,6–10 ms'de
  kaldı. O sırada beş paket aynı makinede derliyor ve sınıyordu; arama modülü o testin sunucusunda kayıtlı bile değildir.
  *Liderin kararı:* geçiştirilmez, sınır da genişletilmez: sınıf, takım bayrağı altında `main`'de üç kez yeniden koştu
  (12:40–12:43Z, `6802bc12`): üçü de geçti, her dilimde en uzun sohbet onayı 19 ms. Düşüş makinenin yüküydü. *Ders:*
  bayrak yalnız bütün takımları ve yük koşularını sıraya koyar; paketlerin derlemeleri ve hedefli testleri onun dışında
  koşar ve zamanlama sınırı olan testleri bozabilir. Bu test bir daha yalnız düşerse önce bayrak altında yeniden koşulur.
- **`m5-client-core-card` birleşti (2026-12-14, `6802bc12`).** Saklanan mesaj kart için isteğe bağlı tek alan kazandı
  (aramanın kimliği, türü, sonucu, başlangıcı ve arama hiç sürdüyse süresi); mesajın istemciye girdiği her yol aynı
  eşlemeden geçer; silinen kart türünü korur, alanı yitirir; iki depo da alanı gidiş-dönüşte korur, depo biçiminin
  sürümü değişmedi, eski satır alansız okunur. Çekirdek karttan metin üretmez. Başvuru sunucusu, süresi dolmuş bir zile
  rastlayabilecek her yazmadan önce (ret, başlat, iptal, bitir, yer sor, medya olayı, oturum bitişi) süreyi uygular.
  `createChatClient` 35,72 / 36 kB; ilk yük 247,12 / 250 kB. Okuyucunun beş bulgusundan dördü düzeltildi. *Liderin
  kararı:* süresi dolmuş zili hiçbir şey duyurmaz (gerçek sunucu zaten atlar; protokol cümlesi `m5-calls-finish`'te);
  başvuru sunucusunun yeniden duyurusu buna `m5-integration`'da getirilir. Dosya listesi dışındaki iki değişiklik kabul
  edildi (IndexedDB deposunun alan alan çevirisi; zaman çizelgesinin tür denetimli eşitlik tablosu).
- **Dalga 2'nin sırası (liderin kararı, 2026-12-14).** Web'in ilk yükünde 2,88 kB yer var; arama girişi 6 kB'dir. O yüzden
  arama girişi, zil arayüzü, konuşma başlığındaki düğmeler ve "sürüyor, katıl" bandı **boşta yüklenen tek bir parçada**
  yaşar ve onu `m5-web-ring` kurar (ilk yükte yalnız küçük bir yükleyici kalır). İlk yüke giren tek arama yüzeyi
  zaman çizelgesindeki kart satırı ve mesajın tek satıra indirildiği yerlerdir: bu, `m5-web-surfaces`'tan ayrılıp
  `m5-web-card` olarak şimdi başladı. Kart kendi başına bildirim ve ses çıkarmaz (çaldırılan kişiye zil ve cevapsız arama
  bildirimi zaten söylemiştir); her mesaj gibi okunmamış sayılır. `m5-web-ring` `m5-shell-call`'dan sonra,
  `m5-web-surfaces` (düğmeler, bant) ve `m5-web-call` `m5-web-ring`'den sonra, `m5-web-push` `m5-push-core`'dan sonra,
  akış paketleri `m5-integration` ve `m5-level5`'ten sonra başlar. Dalga 2 tablosundaki "cevapsız arama sayacı" yoktur
  (P13).
- **`m5-push-core` birleşti (2026-12-14, `ec4b6251`).** Push yazıldı, varsayılanı kapalı (K4). Kural gönderim yolunun
  dışında, tek bir `api` düğümünün sahiplendiği iş olarak koşar: yeni mesajları arama akışının sınırıyla ve geç işlenen
  ya da saati geri kalmış düğümden gelen mesaj için ikinci, gecikmeli bir okumayla okur; çalan satırları izler. Bağlı
  cihaza gitmez; başka yerde çevrimiçi olan kişiye okuması için on saniye verir; sessize alma ve bildirim düzeyi mesaja
  ve cevapsız aramaya uygulanır, zile uygulanmaz; sistem mesajı ve arama kartı push edilmez. Gönderici yalnız
  platformun şifrelemesiyle şifreler ve imzalar (iki RFC'nin örnekleriyle bayt bayt sınandı), izinli adres listesini her
  yolda yeniden denetler, gelen aramanın her denemesinden önce satırı yeniden okur (yanıtlanmış arama duyurulmaz), push
  hizmetinin "yok" dediği aboneliği siler, süresi geçmiş bildirimi göndermez. Kayıt uçları dolu; oturumun bitişi
  aboneliklerini siler; anahtar komutu, `doctor` satırı, sahte push hizmeti ve işletim belgesinin 19. bölümü geldi.
  Ölçüm (tek başına, bayrak altında): gönder→onay p99 push kapalı 3,96 / açık 3,03 ms (sohbet); kural saniyede ~487
  karar verdi; şifreleme ve imza ayrı ölçüldü: bildirim başına ~330 µs işlemci. Okuyucunun sekiz bulgusundan dördü
  düzeltildi; dördü liderin kararıdır: P22, P23, P25 ve gerçek şifrelemeyle yük koşusu (küme aracına sahte push
  hizmetini ve bellekte bir anahtarı açan bir seçenek gerekir). Liderin kendi bulgusu P24'tür. *Bilinen sınır (M6'ya
  girdi):* kuralın sahibi çökerse son yenilemeden beri (en çok 30 sn) çalmaya başlayan arama iki kez bildirilebilir, o
  aralıkta başlayıp biten aramanın cevapsız bildirimi kaybolur; düzenli devirde ikisi de olmaz. Telefonlar gelmeden önce
  cevapsız arama bildirimi, geçişle birlikte yazılan kalıcı bir kayıttan üretilir. *Birleştirmede:* iskelet testinde iki
  paketin doldurduğu uçlar tek test altında toplandı; paketin akış dosyası `api/fixtures/chat`'ten hiçbir koşucunun
  okumadığı `api/fixtures/drafts`'a taşındı (istemcinin başvuru sunucusu düzey 5'i konuşuyor ama push uçlarını
  konuşmuyor; kural zaten akışların `m5-integration`'dan önce girmemesiydi). *`m5-integration`'a:* açılış duyurusu
  anahtarı push'un "çalışabilir" yanıtından alır; `Yanki.Push` ölçer adı ortak listeye girer.
- **`m5-shell-call` birleşti (2026-12-14, `b686fd2a`).** Köprü sürüm 2: sayfa zili kabuktan ister, kabuk zil başına bir
  kez kimin çalacağını söyler (pencere etkinse ya da Windows bildirim gösteremiyorsa sayfa; yoksa kabuk, Windows'un gelen
  arama bildirimiyle); ikisi birlikte çalmaz; kabuk zil için öne geçmez. Yanıtla ya da bildirime basış pencereyi kişinin
  eylemi olarak gösterir; Reddet yalnız sayfaya söyler; zil bitince gösterilmiş her bildirim geri alınır. Arama
  sürerken tepsideki "çık" bir kez sorar; ikinci başlatma, güncelleme, oturum kapanışı ve kurulum paketinin kapatması
  soramaz, önce sayfaya "aramadan ayrıl" der (ölçülen pay ~290–300 ms); güncelleme aramayı bekler. Sürüm 1 iki yönde
  değişmedi; ilk yük değişmedi (247,08 kB). Beş senaryo sınama derlemesinde, kayıtlı dikişlerle geçti; bu makinede
  ekranda bir şey gösterilmedi. Okuyucunun altı bulgusundan dördü düzeltildi (yinelenen zil isteği "şu an kim çalıyor"u
  yanıtlar; sayfa yanı köprü hazır olmadan "kabuk yok" demez); ikisi P26'dır. Masaüstü iş akışına beş senaryoyu koşan
  adım eklendi (koşucuda yeşil görülene dek işi düşürmez). *Açık:* gerçek bildirimi bir kişinin görmesi (README'de beş
  dakikalık adımlar; sahibe soruldu); "Rahatsız etmeyin" bildirimi gizler ve Windows haber vermezse arama o cihazda
  yalnız pencerede, sessiz görünür (üretici belgesinden; görülmedi).
- **`m5-livekit` birleşti (2026-12-14, `b37fcacc`).** İkilinin LiveKit 1.14.0 hakkındaki bütün bilgisi, üreticinin
  protokolü doğrudan konuşularak (SDK ve yeni paket yok): her izni açıkça yazan belirteç ve LiveKit'in yaptığı
  denetimleri yapan doğrulayıcı; en az oturan katılımcısı olan sağlıklı düğüme yerleştirme, düğüm ölünce korumalı
  taşıma, susturma, yayın hakkı, iptal anı yazılarak çıkarma, oda silme ve listeleme (hepsi yinelenebilir); düğüm kaydı
  ve yoklayıcı (düğüm ancak LiveKit'in kendi oda hizmeti yanıt verirse sağlıklıdır: yanlış adresin 404'ü artık sağlıklı
  sayılmıyor; sağlıklı medya düğümü yokken `api` düğümü hazır ama bozuk kalır, aramalar 503 alır); webhook alıcısı
  (yolun düğümü, o düğümün anahtarı, belirteç, gövde özeti; yineleme olay kimliğinden; hemen yanıtlanır, oda başına
  sıraya girer); `doctor` satırı (anahtar, erişim, sürüm, webhook gidiş-dönüşü); anahtarı korumalı depoya koyan komut;
  herkesin testlerinde kullandığı sahte LiveKit; işletim belgesi (birleştirmede 20. bölüm oldu; push 19'da kaldı).
  **Gerçek 1.14.0 sunucusuna karşı bir kez, yalnız loopback'te görüldü:** belirteçlerimiz katılıyor, aynı kimliğin
  ikinci bağlantısı ilkini düşürüyor, çıkarılanın iki belirteci de reddediliyor, biten oda sunucuya ulaşıyor, en
  ayrıntılı günlükte belirteç ve sır yok. Gerçek koşunun bulgusu: LiveKit "katıldı" olayını ancak medya etkin olunca
  gönderir. Okuyucunun beş bulgusundan ikisi düzeltildi; üçü P28, P29 ve P30'dur. *Bilinenler:* iptal, `api` düğümü ile
  medya düğümünün saatlerinin bir saniye içinde uyuşmasına dayanır (ikinci kalkan sunucunun yeniden çıkarmasıdır;
  işletim belgesinde); yoklama aralığı 2 sn, zaman aşımı 1,5 sn, iki başarısızlıkta "sağlıksız", oda hizmeti denemesi
  3 sn ve bir yineleme, webhook yineleme penceresi 10 dk şimdilik sabittir (ayar değil). *`m5-integration`'a:* medya
  modülünün kayıt satırı arama deposunu ister; webhook'un 413 (gövde 64 kB'yi aşar) ve 503 (anahtar okunamıyor, kuyruk
  dolu) yanıtları protokolün webhook paragrafına yazılır. *Birleştirmede:* iki paketin komutları birlikte kayıtlı;
  akışların kancası önce push'u, sonra sahte medya düğümünü kurar; iki eski belge webhook adresini düğüm adıyla verir.
- **`m5-calls-jobs` birleşti (2026-12-14, `968d4f1f`).** İstek gelmeden olanlar: iş kuyruğunda `api` düğümlerinin
  koşturduğu iki zincir (her geçiş ardılını tekilleştirme anahtarıyla kuyruğa koyar; küme başına tek zincir; düğümü ölen
  geçiş 9 sn içinde devralınır, en kısa çalma 10 sn'dir). **Zil geçişi** (3 sn'de bir): süresi dolan çalmayı durum
  makinesinden geçirir, süren çalmayı yeniden duyurur. **Mutabakat** (30 sn'de bir): oturumu biten koltuğu kaldırır
  (P1); her sağlıklı medya düğümünün odalarını ve katılımcılarını koltuklarla karşılaştırıp farkı webhook'un getireceği
  olay olarak bildirir; çıkarılmış kişiyi yeniden çıkarır; kaybolan odayı yeniden kurar (P29); biten aramanın odasını ve
  iki geçişte görülen sahipsiz odayı siler; yabancı odaya dokunmaz; eksik kartı tamamlar. **Kart:** üyelik istemeyen
  kendi yazma girişi; mesajını aynı işlemde aramanın satırına yazar (ikinci yazan sıra numarası harcamaz); kimsenin
  okuma yerini oynatmaz; hiç yerleştirilmemiş başarısız arama kart almaz (P20). **Düzenleme toplu işi kartı reddeder**
  (tek satır). P30 kuruldu. Okuyucunun on bulgusundan beşi düzeltildi (bir aramanın hatası geçişi durdurmaz; akış
  düzeneği iş koşturucusunu başlatmaz; LiveKit'in iki listelemesi arasında kaybolan oda boş oda sayılmaz; kartlar
  medya karşılaştırmasından önce tamamlanır; kart geçmişi akışının taslağı yazıldı). Liderin kararları P31'dir; ayrıca:
  medya dikişine tek odayı soran bir çağrı eklenir ve "aramam nerede" onunla odayı yeniden kurar (P29'un ikinci
  yarısı); katılımcı listesi yayın hakkını da taşır ve mutabakat izleyici koltuğunda açık görülen hakkı kapatır (P28'in
  ikinci kalkanı). **Borçlu kalanlar (`m5-calls-jobs-finish`):** paket bütün .NET takımlarını ve ölçümlerini (boş
  geçiş, çalan aramalarla geçiş, kartın gönderimin yanındaki bedeli, düzenlemenin önce/sonrası) koşamadı: bayrak baştan
  sona başka paketlerdeydi (P32). Hedefli takımlar geçti (43 test); bütün takımları lider `main`'de koşar.
  *`m5-integration`'a:* iş koşturucusunun kayıt satırı; akış düzeneği onu başlatmaz.
- **`m5-push-finish` birleşti (2026-12-14, `aa39cab8`).** P23, P24 ve P25 kuruldu. İletişim adresi `Yanki:Push:Subject`
  ayarıdır (bozuk değer açılışı durdurur; push açık ve ayar yokken push "çalışamaz", `doctor` ayarı adıyla söyler).
  `Topic`, abonelik adresi ile konuşmanın (zilde aramanın) kimliğinden, push özel anahtarından türetilen bir anahtarla
  hesaplanan özettir; kuruluş protokolde yazılıdır ve bilinen-yanıt testiyle sabittir. Her şifreli gövde 358 bayttır.
  İki iptal ifadesi de abonelikleri kendi işleminde siler; iptalle ya da cihazın el değiştirmesiyle yarışan bir abonelik
  yazımı artık oturumundan uzun yaşayamaz (okuyucunun bulduğu ikinci yarış da kapatıldı; yarış testi eski kodda düşer).
  **Gerçek şifrelemeyle yük koşusu** (küme aracına ölçüm seçeneği; bildirimler süreç içindeki bir alıcıya gider ve yüzde
  biri açılıp doğrulanır): 1.500 bağlı kullanıcı, saniyede 500 sohbet ve 200 yayın mesajı, sıra kapalı–açık–açık–kapalı:
  sohbet onayı p99 9,22 / 8,33 / 2,78 / 2,58 ms (ilk çift iki yanda da gürültülü); açıkken saniyede ~500 bildirim
  gerçekten şifrelenip imzalandı (150.771 karar = 150.771 istek, hepsi 358 bayt), düğümde ~0,3 çekirdek ek işlemci.
  Gönderim yolunda koşudan koşuya değişimin ötesinde etki yok. Okuyucunun altı bulgusundan üçü düzeltildi; liderin
  kararı P33'tür. *Kalan, kabul edilen:* push hizmeti her abonelikte aynı sunucu anahtarını, aynı iletişim adresini ve
  aynı anda gönderimi görür; zil olduğunu `Urgency`'den anlar. *`m5-integration`'a:* açılış duyurusu anahtarı push'un
  "çalışabilir" yanıtından alır ve "push açık, iletişim adresi yok: anahtar duyurulmaz" bir testle sabitlenir (bugün
  `main`'deki duyuru bunu bilmiyor; işletim belgesi ve protokol o güne dek ikilinin henüz yapmadığını söylüyor).
  Düzeltme turunda bütün takımlar koşamadı (bayrak başkasındaydı): lider `main`'de koşar.
- **`m5-web-card` birleşti (2026-12-14, `0de5ae95`).** Web arama kartını gösterir: zaman çizelgesinde simgeli, sakin
  tek satır; aramayı anlatır, okuyanı değil ("Arama, 12 dk. 34 sn.", "Arama, yanıtlanmadı", "Arama, reddedildi", "Arama,
  arayan vazgeçti", "Arama, kurulamadı", "Toplantı, 45 dk."), saat aramanın başladığı andır (başka bir günde başladıysa
  tarihiyle). Bilinmeyen tür ya da sonuç ve kartsız satır düz "Arama" okunur; silinen kart her silinen mesaj gibidir.
  Kısa biçimi tek bir işlev üretir (zaman çizelgesi, konuşma listesinin son satırı, thread'in kökü); süre birimleri
  tarayıcının kendi biçimlemesinden gelir. Kartın menüsünde düzenleme yoktur. Kart kendi başına bildirim ve ses
  çıkarmaz, okunmamış sayılır. Ekran okuyucu tam cümleyi bir kez okur. İstemci denetimlerinin tamamı ve 45 web akışı
  paketin ucunda geçti. **İlk yük 248,23 / 250 kB** (kart ~1,1 kB tuttu). Okuyucunun beş bulgusundan üçü düzeltildi.
  *Liderin kararları:* (1) ilk yükte kalan 1,77 kB şöyle paylaştırılır: `m5-web-ring`'in yükleyicisi ve kayıt defteri en
  çok 0,4 kB; `m5-web-surfaces`'ın ekranlara koyacağı yuvalar en çok 0,3 kB; kalan yedektir ve M5'te başka hiçbir şey
  ilk yüke girmez (düğmeler, bant, zil, arama penceresi, push boşta ya da tembel yüklenir); (2) sunucunun gerçekten
  yazdığı bir kartla web akışı `m5-e2e-media`'nındır (başlangıç anının birimi ve canlı eklenen kart dahil); (3) türün
  ve sonucun sayıları web'de yerel sabitlerdir (üretilen sayım paketi web'in bağımlılığı değildir; test sayıları
  sabitler): kabul.
- **`main` doğrulandı ve gönderildi (2026-12-14 15:01Z, `cc137202`).** Push, masaüstü zil, LiveKit, arama işleri, push
  tamamlayıcısı ve web kartı birleşmiş hâliyle: .NET 2.250 test ve 21 atlanan (sözleşme 159, bütünleştirme 972, arama
  103, birim 937, yük araçları 79); istemci denetimleri; web 45 akış; ilk yük 248,23 / 250 kB, `createChatClient` 35,72
  / 36 kB, arama girişi 6,02 / 7 kB; kabuk 90 ve 90 test. Kalan yok. Bu koşu, düzeltme turunda bütün takımları
  koşamayan `m5-calls-jobs` ve `m5-push-finish` için de o koşudur. Doğrulama sırasını bir saatten uzun bekledi (P32).
- **`m5-push-relay` bitti; `main`'e alınması ayrı pakettir (2026-12-14).** Aktarıcı rolü SQL'siz düğüm olarak
  çalışıyor: yalnız izinli son eklere, yalnız https ve 443'e, yalnız DNS adına iletir; adı bir kez çözer ve iç ağa,
  loopback'e ya da ayrılmış aralıklara dönen adresi reddeder; yönlendirme izlemez; kapalı başlık kümesi dışında bir şey
  yazmaz; çağrılar arasında bir şey tutmaz. Ayrı kapıda, karşılıklı TLS ile dinler; küme kapısı aktarıcının kimliğini
  reddeder. Kurulum betiği aktarıcıyı veritabanısız kurar ve güvenlik duvarında `yanki.exe`'yi 443 dışına çıkarmaz.
  Dalında bütün takımlar geçti; okuyucunun sekiz bulgusundan yedisi düzeltildi. **Liderin birleştirme denemesi geri
  alındı:** taban yedi birleştirme eskiydi; işletim belgesinde üçüncü bir "19. bölüm" (aktarıcı 21 oldu), testlerde
  push paketinin sahte hizmetiyle aynı adı taşıyan bir sınıf ve gerçek bir uyuşmazlık çıktı: aktarıcının açılış
  denetimi push açık ve doğrudan gönderim kapalı olan her düğümden küme sertifikası istiyor; push paketinin dört testi
  ve akış düzeneği böyle bir düğümü kendi gönderim yoluyla, sertifikasız başlatıyor. *Liderin kararı:* kural kalır ama
  düğümün gerçekten kullanacağı yola bakar: sertifikayı yalnız aktarıcının istemcisini kullanan düğüm taşımak
  zorundadır. `m5-push-relay-merge` aktarıcıyı `main`'in ucuna getirir. Kabul edilenler: aktarıcının dinleme adresi
  ayarı; gRPC hizmeti ve istemcisinin küme kodunun yanında durması. *Kural ihlali (sahibe söylendi):* paketin düzeltme
  turu betik denetim aracını açık galeriden geçici klasöre indirip çalıştırdı; kurulum yapılmadı; sonraki görevler
  bunu açıkça yasaklar. *`m5-lab`'a:* aktarıcının `doctor` satırı internete çıkar; sahip çıkışa izin verene dek
  aktarıcı `doctor` atlanarak kurulur.
- **`m5-calls-finish` birleşti (2026-12-14).** P20 kuruldu (düzeltmesiyle, yukarıda); yerleşmeden ölen isteğin
  bıraktığı arama toparlanır. Protokol P18'i, P21'i ve "kalan süre taşımayan çalıyor ipucu: sus" kuralını söyler;
  istemci çekirdeği bu ipucunda susar; yük aracının çerçeve kipi kalktı. **Dalganın tabana karşı koşusu** (5.000
  bağlantı, sıra taban–baş–baş–taban, her koşudan önce dört dakika ara): `Welcome` p50/p99 tabanda 1.017/1.990 ve
  1.012/1.991 ms, başta 1.002/1.990 ve 1.018/1.994 ms; dalga sırasındaki onay p99'u bir taban koşusunda 28,6 ms,
  ötekilerde 1,2–1,9 ms. Kopuştan sonraki 15 saniyede düğümün işlemci süresi tabanda 27,7 ve 25,9 sn, başta 27,3 ve
  34,0 sn: ikinci baş koşusu iki taban koşusunun da üstündedir; makine paylaşılıyordu, **sonuç bu sütunda kesin
  değildir** ve makine ayrılmışken yeniden ölçülür (`m5-integration`'ın önce/sonrası; `m5-measure`). Canlı aramalar
  okuması aynı 1.000 kişide eski ve yeni biçimde 38,9 / 39,5 okuma, 0,03 ms. Dalgadaki yinelenen teslimler tabanda
  da var: P34. Okuyucunun beş bulgusundan ikisi düzeltildi; üçü liderin kararıdır (P20'nin düzeltmesi; ikisi
  `m5-calls-jobs-finish`'e yazıldı).
- **`m5-web-ring` birleşti (2026-12-14, `0aa589f5`).** Web çalıyor ve web'in arama yanının yeri kuruldu. İlk yükte
  yalnız küçük bir yükleyici ile adlı yuvaların kayıt defteri var; sohbet bağlantısını tutan sekmede, istemci
  başladıktan, etkin düzey 5 olduktan ve sayfa boşa çıktıktan sonra tek bir parça yüklenir (çekirdeğin arama girişi ve
  zil: 20,03 / 24 kB); düzey 5'in altında hiçbir şey yüklenmez ve çizilmez. Zil, girişin durumundan çizilir ve süreyi
  kendi saymaz; sessiz zil (K8) sessiz kutudur; "başka cihazda yanıtlandı" kısa bir notla söylenir. Masaüstü kabuğunda
  sayfa zil başına bir kez kimin çalacağını sorar ve uyar (P26 dahil). Sayfanın kendi zili: Web Audio ile iki tonlu ses
  (tarayıcı reddederse hata vermez, zil sürerken ilk tıklamada başlar), sayfa görülmüyorken aramanın kimliğiyle
  etiketli bildirim, sekme başlığında işaret; zilin gösterdiği ad kişinin bildirim içeriği tercihine uyar. Cevapsız
  arama bir kez, sessize alma ve bildirim düzeyi gözetilerek bildirilir. Aramadaki sekmeden uygulamayı almak isteyen
  sekmeye "orada arama sürüyor" denir ve kişiye sorulur; eski sürüm sekme soramaz, bekler. İstemci denetimlerinin tamamı
  ve 45 web akışı paketin ucunda geçti. Okuyucunun beş bulgusundan üçü düzeltildi. *Liderin kararları:* (1) **ilk yük
  birleşik hâlde 249,59 / 250 kB**: paket payını aştı (yükleyici ve kayıt defteri 0,59 kB; devralma sorusunun
  iletişim kutusu ve metinleri 0,80 kB). Soru ilk yükten çıkarılır (yalnız öteki sekme "arama sürüyor" dediğinde
  gerekir): `m5-web-surfaces`'ın ilk işi; yuvalar için 0,3 kB kalır; (2) kabuğun içinde sayfa, zili için kabuğun
  mesaj bildirimini kullanmaz (zil bitince geri alınamıyor ve Windows'un sesini çalıyor): kutu ve ses yeter, bildirim
  kabuğun gelen arama bildirimidir; (3) eski sürüm sekme arama bitince uygulamayı sorusuz alır: bu, kişinin o sekmede
  bastığı "burada kullan"dır ve yalnız yükseltme penceresinde olur; kalır; (4) zil, ayarlardaki bildirim anahtarına
  bağlı bir bildirim değildir: bildirimler kapalıyken de arama çalar (kutu, ses, kabuğun gelen arama bildirimi);
  anahtara yalnız gizli sekmedeki tarayıcı bildirimi uyar; (5) zilin metni "arıyor" der, "sesli arama" demez
  (sözleşmede aramanın sesli/görüntülü türü yoktur); (6) boşta yüklenen parçanın bütçesi 24 kB'dir; düğmeler ve bant
  eklenince `m5-web-surfaces` yeni sayıyı ölçümüyle önerir; (7) çekirdeğin arama görünümüne zilin kalan süresi
  eklenmez (kabuğa üst sınır olarak çalma süresi verilir; zili her zaman sayfa bitirir). (2), (4) ve (5)
  `m5-web-surfaces`'a yazıldı. Bu paketle birlikte `m5-web-surfaces` ve `m5-web-call` başladı.
- **`main` doğrulandı (2026-12-14 15:40Z, `b39584d8`; `m5-calls-finish` ve `m5-web-ring` birleşmiş hâliyle).** .NET
  2.257 test ve 21 atlanan (sözleşme 159, bütünleştirme 978, arama 103, birim 938, yük araçları 79); istemci
  denetimleri; web 45 akış; ilk yük 249,59 / 250 kB, boşta yüklenen arama parçası 20,03 / 24 kB; kabuk 90 ve 90 test.
  Kalan yok. `cc137202` gönderiminin CI'ı ve masaüstü iş akışı yeşil bitti; masaüstündeki beş arama senaryosu koşucuda
  da geçti (adımın kendi günlük satırlarından okundu) ve adım artık işi düşürür.
- **`m5-meetings` bitti; `main`'e alınması ayrı pakettir (2026-12-14).** Bağlantıyla toplantı (toplantı başına 32
  rastgele bayt; sabit süreli karşılaştırma; yanlış, eksik ve bilinmeyen için aynı işten sonra aynı 404), katılma
  (katılımcı sınırı sürüm korumalı yazımın bulduğu satırda yeniden kararlaştırılır: sınırda iki katılma birlikte
  kazanamaz), sessize alma, çıkarma, yardımcı sunucu ve webinar rolleri (P28) ile konuşmadan ayrılanı aramadan alan
  adım (P19) kuruldu; M5'in istemci yollarından 501 yanıtlayan kalmadı. Dalında bütün .NET takımları geçti (bir ağ
  zamanlama testi bir kez düştü, tek başına 9/9 geçti); okuyucunun yedi bulgusundan ikisi düzeltildi, beşi liderin
  kararıdır (P36). Olay akışına eklenen sarmalayıcı olay başına 3–6 ns ölçüldü (paylaşılan makinede, tanılama).
  **Liderin birleştirme denemesi geri alındı:** metin çakışması yoktu ve derleme temizdi, ama paketin webinar testi
  birleşik ağaçta düştü (P35). `m5-meetings-merge` toplantıları `main`'in ucuna getirir ve P35 ile P36'yı kurar.
  *`m5-integration`'a:* arama modülü gerçek zamanlı modülden sonra kaydedilir (ters sıra kayıtta hata verir);
  taslak üç toplantı akışı sözleşme klasörüne taşınır.
- **`m5-push-relay-merge` birleşti: aktarıcı `main`'de (2026-12-14).** İşletim belgesinde push 19, medya düğümleri
  20, aktarıcı 21'dir (betiğin kaçırdığı beş gönderme elle düzeltildi). Açılış kuralı tek bir soruya bağlandı: "bu
  düğüm aktarıcı üzerinden mi gönderiyor?" (`api` rolü, push açık, doğrudan gönderim kapalı ve gönderim yolu
  aktarıcının istemcisi). Küme sertifikası yalnız o zaman istenir; soru kayıttan yanıtlanır, böylece istemcinin
  çevresine sarılan bir sarmalayıcı denetimi kapatamaz. Kendi gönderim yolunu koyan düzenek sertifikasız başlar.
  Yalnız-aktarıcı düğümün raporu iletişim adresi ve anahtar tutmadığını söyler; iletişim adresi yokken "aktarıcı
  yoldur" denmez, "push çalışamaz, hiçbir şey gönderilmez" denir. Dalında bütün .NET takımları geçti (sözleşme 159,
  bütünleştirme 992, arama 103, birim 967, yük araçları 79); birleşik ağaçta derleme uyarısız, push, aktarıcı, açılış
  ve arama testleri geçti. Okuyucunun beş bulgusundan dördü düzeltildi. *Liderin kararı:* push açık ve doğrudan
  gönderim kapalıyken aktarıcının adresini ve sabitlenmiş kimliğini isteyen ayar denetimi yerinde kalır: bu bir ayar
  biçimi kuralıdır, ürünün birleşiminde her zaman doğrudur ve `config validate` onu düğümü kurmadan söyleyebilir;
  sınama düzenekleri kimsenin aramadığı bir adres yazar. Betik denetim aracı indirilmedi (kural): 23 betik iki
  PowerShell sürümünde ayrıştırıldı; aktarıcının kendi dalında araçla temiz çıkan betiklerde bu birleştirme yalnız bölüm
  numaralarını değiştirdi. *`m5-integration`'a:* aktarıcının `Modules.cs`, açılış ve küme kaydı satırları paketin
  raporundadır; düzey 5 akış düzeneği arama deposu kaydedilmeden kurulamıyor (medya modülü onu ister). *`m5-lab`'a:*
  aktarıcı `doctor` atlanarak kurulur; sahip çıkışa izin vermeden aktarıcıda `doctor`, gerçek abonelik ve gerçek
  push yoktur; izin gelince push hizmetlerinin kök sertifikalarının aktarıcı makinede bulunduğu denetlenir.
- **`main` doğrulandı ve gönderildi (2026-12-14 16:41Z, `f4d70a0f`; aktarıcı birleşmiş hâliyle).** .NET 2.307 test ve
  21 atlanan (sözleşme 159, bütünleştirme 998, arama 103, birim 968, yük araçları 79); istemci denetimleri; web 45
  akış; ilk yük 249,59 / 250 kB; kabuk 90 ve 90 test. Kalan yok. Gönderim öncesi taramada işletim belgesinin örnek
  adresleri (iç ağ ve DMZ örnekleri) görüldü: depodaki kurulum betiklerinde M4'ten beri duran belge örnekleridir.
- **`m5-meetings-merge` birleşti: toplantılar `main`'de (2026-12-14, `6cd434f2`).** P35 ve P36 kuruldu. Etkiler iki
  liste taşır (iptalle düşürülenler, iptalsiz kesilenler) ve dağıtım satıra bakmaz; ilk birleştirmede düşen webinar
  testi geçer. Konuşmadan ayrılan oturan kişi "ayrıldı", çalan kişi "reddetti" olur (ona cevapsız arama bildirilmez);
  yalnız sunucunun çıkarması kalıcıdır. Üyelik adımı kişiyi almadan önce üyeliği yeniden okur (araya giren geri
  ekleme ve katılma korunur); mutabakat, kartların kurtarılmasından sonra ve geçişin kendi payı içinde, tek küme
  ifadesiyle kalıcı güvencedir (ifade her canlı satırın üyeliğini arar, bütün üyelikleri taramaz: 400 canlı arama ve
  1.600 canlı satırda ~3.500 okuma, ~2,6 ms; paylaşılan makinede, tanılama). Eski tabandan gelen bir P20 hatası
  düzeltildi: bağlantıyla toplantı yerleşiminden önce duyuruluyor, yani kimseye duyurulmuyordu. İşletim belgesinde
  toplantıların paragrafı ve olay tablosu (5200–5206) arama işlerinin sonunda, 21. bölümden önce durur. Birleşik
  ağaçta derleme uyarısız; arama, toplantı, medya ve push testleri geçti (110 ve 77); paket bütün takımları koşamadı
  (bayrak hep başkalarındaydı, P32): onun koşusu liderin `main` doğrulamasıdır. Açık kalan üç nokta P37'dir.
  *İstemci paketlerine:* geri almada ipucu "katıldı" ve aynı istek kimliğiyle gelir, LiveKit düşürür; istemci aynı
  kimlikle yer sorar. Üyelik bitince ipucu "ayrıldı" ya da "reddetti"dir ve katılma, kişi yeniden üye olana dek 404
  yanıtlar; "çıkarıldınız" artık yalnız sunucunun çıkarmasıdır. *`m5-admin-media`'ya:* "çıkarıldı" satırı her zaman
  çıkaranı taşır.
- **`m5-replay-duplicates` birleşti (2026-12-14).** P34'ün sonucu yukarıdadır. *Liderin kararları:* (1) çekirdek,
  değişiklik getirmeyen bir kopyada da "konuşma değişti" sinyalini verir ve gelen her mesaj çerçevesinde gönderenin
  "yazıyor" göstergesini kapatır (eski kopya dahil): görünümler aynı kalır, bildirim yalnız büyüyen son sıra
  numarasına bakar; bilinen ve zararsız olarak kabul edilir, çekirdeğin 36 kB'lik bütçesi bunun için harcanmaz;
  (2) kaos değerlendirmesi yeni sayacı henüz okumaz: `m5-measure` onu rapora "bildirilen sayı" olarak ekler ve
  düzenleme senaryosunun dalga içi muafiyetinin hâlâ gerekip gerekmediğine bakar; (3) aynı bağlantıda bir
  `ResyncRequired`'dan sonra gelen tekrar hata sayılmaya devam eder (protokol orada sınır vermez).
- **`m5-web-push` birleşti (2026-12-14).** Hizmet işçisi uygulamanın kökünde kendi dosyasıdır (7,53 / 9 kB; yalnız
  push'u ve bildirime tıklamayı işler: istek yakalamaz, önbellek tutmaz) ve her push için tam bir bildirim gösterir.
  İçerik tercihi "tam" ya da "gönderen" ise push'un neyle ilgili olduğunu oturum çereziyle ve dört saniyelik sınırla
  sunucuya sorar, olmazsa genel cümleyi gösterir; "gizli"de ya da tercih kaydı yokken hiç sormaz. Sayfa yalnız sunucu
  düzey 5'te anahtar duyurduğunda, bildirimler açıkken, tarayıcı izni verilmişken ve masaüstü kabuğunun dışında abone
  olur; anahtarsız `Welcome` hiçbir şeyi değiştirmez (P21); reddedilen adres o anahtar için hatırlanır. Çıkış ve
  oturumun bitişi aboneliği sunucuda ve tarayıcıda, işçinin kaydını, bildirimlerini ve küçük deposunu kaldırır;
  sürmekte olan bir denemeyi üç saniyeden uzun beklemez. Push açıkken sayfa kendi mesaj bildirimlerini işçinin kaydı
  üzerinden gösterir (P38 c'nin mesaj yarısı). İlk yüke bir şey girmedi: birleşik ağaçta 249,60 / 250 kB. İstemci
  denetimlerinin tamamı ve 45 web akışı paketin ucunda geçti; birleşik ağaçta biçim, tür, lint ve web'in 351 testi
  geçti. Okuyucunun altı bulgusundan üçü düzeltildi; üçü P38'dir. Gerçek bir push hizmetine istek atılmadı ve izin
  sorusu gösterilmedi: gerçek push laboratuvar günündedir (10. satır b). Push, düzey yükselene ve anahtar duyurulana
  dek uykudadır. *`m5-lab`'a:* adımlar paketin raporundadır (https kökeni ve güvenilen sertifika; Edge'in
  `*.wns.windows.com`'a çıkışı; Windows bildirimlerinin Edge için açık olması; Chrome'un push bağlantısının adı
  üreticinin sayfasından doğrulanmadı).
- **`m5-push-presence` birleşti (2026-12-14).** P22 kuruldu: küme bağlantısının varlık çerçevesi kullanıcıların
  yanında oturumları taşır (anlık görüntü bağlı her oturumu sayar; bir oturumun bir düğüme ilk canlı bağlantısı ve son
  kapanışı, kullanıcının kendi geçişiyle aynı çerçevede gider); her düğüm hangi oturumun herhangi bir düğüme bağlı
  olduğunu bilir ve push kuralı bunu mesaj, zil ve cevapsız arama için karar verirken ve geciktirilmiş push'un vakti
  gelince yeniden sorar. P33 a ve b kuruldu (b'nin ölçüsü P39 a ile değişecek); P33'ten önceki bir yapının yükü eskisi
  gibi sürer. İncelemeden: hiçbir okuması temiz kalmayan varlık görüntüsü temiz bir okuma kuyruğa girene dek yeniden
  okunur (okunurken yapılan bir geçiş kalıcı olarak kaybolamaz); "gitti" diye bildirilmiş bir düğüm örneğinin geç
  gelen görüntüsü yok sayılır. Tazelik: düğümler arasında taşınan oturum kısa süre ikisinde de ya da hiçbirinde
  bağlı görünebilir; veda etmeden ölen düğümün oturumları ~20 sn bağlı sayılır ve o sürede onlara push tutulur.
  Dalında bütün .NET takımları geçti (sözleşme 159, bütünleştirme 978, arama 103, birim 944, yük araçları 79);
  birleşik ağaçta derleme uyarısız, küme, varlık ve push testleri geçti (67 ve 255). Ölçümün sayıları ve kesin
  olmayan yanı P39 b'dedir (karşılama süresi ve mesaj onayı tabanla aynı; dalga penceresinde onay p99 1,34–1,51 ms).
  Okuyucunun beş bulgusundan üçü düzeltildi; ikisi P39'dur.
- **`m5-calls-jobs-finish` birleşti (2026-12-14); `m5-integration`'ın dört ön koşulu `main`'de.** P29'un ikinci
  yarısı: sağlıklı düğümde "aramam nerede" odanın hâlâ durduğunu denetler (arama başına tek ortak denetim; yanıtı
  denetimin bitişinden sonra üç saniye geçerlidir; düğümü en çok bir saniye bekler); giden ya da kimliği değişen oda
  aynı korumalı taşımayla yeniden yapılır ve her istemci yürürlükteki yerleşimi alır; yanıt vermeyen düğüm hüküm
  vermez. P28'in ikinci kalkanı: katılımcı listesi bağlantının yayın yapıp yapamadığını söyler; mutabakat yayın
  yapabilen izleyici koltuğunun yayınını kapatır ve bunu yaparken koltuğu yeniden okur (geçiş sırasında yapılan
  yükseltme korunur); toplantıların o güne dek atlanan testi koşuyor (P37 c tamam). P20'nin ikinci yarısı: zil geçişi
  yerleşmemiş aramaya süreyi uygular, yalnız yeniden duyuruyu atlar; mutabakat, zil süresi olmayan ve bir dakikadır
  yerleşmemiş canlı aramayı "başarısız" bitirir; push kuralının iki ifadesi yalnız yerleşmiş aramayı görür.
  **Borçlu sayılar** (paylaşılan makine, tanılama): boş zil geçişi 1 ifade ve 0 okuma, boş mutabakat 2 ifade; boş bir
  kümede iki zincir tek `api` düğümüyle dakikada ~9 ms SQL işlemci süresi ve ~1.500 okuma (iki düğümle ~15 ms ve
  ~2.200); 300 çalan aramayla geçiş ~9 ms; kart yazımı 21 okuma (yanındaki gönderim 14,5); düzenleme önce ve sonra
  aynı (20 okuma). Yeniden duyurunun beş saniyelik sınırı tek düğümde ve küme yayını olmadan ~4 saniye ölçüldü;
  sınıra `api` düğümlerinin saat farkı da girer (düğümlerin saatleri bir saniye içinde uyuşmalıdır: iptal kuralının
  zaten istediği koşul). Dalında bütün .NET takımları bir test dışında geçti: sinyal vekilinin "ölü medya düğümü"
  testi yük altında bir kez düştü (101 yerine 502), tek başına 3/3 geçti; yazarın koşusunda da bir kez düşmüştü.
  Okuyucunun altı bulgusundan beşi düzeltildi. *Liderin kararları:* (1) "aramam nerede"nin oda denetimi protokolün yer
  sorma satırına yazılır (yanıtın düğümü ve odası sağlıklı düğümde de değişebilir; 503 aramayı bitirmez):
  `m5-calls-shields`; (2) işlerin vadesi düğüm saatiyle yazılmaya devam eder (ortak iş kuyruğu değişmez); çok
  düğümlü yeniden duyuru aralığı, binlerce çalan aramayla ve gerçek yayınla `m5-measure`'da ölçülür, P36'nın geçişe
  eklediği ifadeyle birlikte; (3) vekil testinin düşmesi kendi küçük paketine verilir (`m5-proxy-flake`: test mi ürün
  mü yarışıyor). *Birleştirmede:* iki düğüm arasında çaldıran push testi yerleşmiş arama ekler (kural artık başkasını
  görmez); testi bir önce birleşen paket yazmıştı.
- **`m5-web-surfaces` birleşti (2026-12-14).** Konuşma başlığında "ara" (birebirde ve zil sınırı içindeki grupta)
  ve "toplantı başlat" (her grup ve kanalda); arama sürerken "dön", "yanıtla", "buraya al" ya da "katıl"; zaman
  çizelgesinin üstünde süren aramanın bandı (ne olduğu, ne zamandan beri sürdüğü, bu cihazda mı başka cihazda mı;
  buraya almak basmadan önce söylenir); okunabilen kartta "geri ara". Bant gelip giderken ekrandaki satırlar yerinden
  oynamaz (listenin sonunda da; yalnız jsdom'da sınandı, gerçek tarayıcıda `m5-e2e-media` bakar). Konuşma başına aynı
  anda tek başlatma ya da katılma; "çaldırma izinli değil" yanıtı toplantı teklifine döner; öteki her ret iki dilde bir
  cümledir. Parça yüklenmeden, düzey 5'in altında ve arama duyurulmamışken hiçbir şey çizilmez. Zil paketinin üç
  maddesi kuruldu (kabukta sayfa bildirimi yok; "arıyor" ve "gelen arama"; zil bildirim anahtarına bağlı değil).
  İstemci denetimlerinin tamamı ve 45 web akışı paketin ucunda geçti; birleşik ağaçta biçim, tür, lint ve web'in 385
  testi geçti. Okuyucunun beş bulgusundan dördü düzeltildi. *Liderin kararları:* (1) **ilk yük 249,77 / 250 kB; kalan
  0,23 kB'dir.** Devralma sorusunun taşınması 0,8 değil 0,06 kB açtı: liderin zil paketi için yaptığı ayrım yanlıştı,
  payın gerisi sekmelerin "arama sürüyor" yanıtıdır ve ilk yükte kalmak zorundadır. Kapı yükseltilmez. M5'in kalan
  hiçbir paketi ilk yüke bir şey koymaz (arama penceresi, toplantı görünümü ve push'un kalanı boşta yüklenen ya da
  kendi parçalarındadır); M5 kapanmadan ilk yükte yer açan bir paket koşar (`m5-web-diet`: hedef en az 3 kB; M6'nın
  da yere ihtiyacı olacak). (2) Boşta yüklenen arama parçasının bütçesi 25 kB'dir (ölçülen 23,32). (3) Grubun
  çaldırılıp çaldırılamayacağı üye sayısına bağlıdır ve konuşma görünümü sayıyı taşımaz: istemci, açılan her grup
  için oturumda bir kez üye listesini okur (başarısız ilk okumayı bir kez yineler, bilinen sayıyı korur). Sayının
  eşitleme satırına eklenmesi sıcak yola ve sözleşmeye dokunur: M5'te yapılmaz, M7'nin izleme listesine yazıldı.
  (4) Türkçede başlık düğmesinin adı "Arama başlat (çaldır)"dır ("Ara" aramanın da adıdır).
- **`main` doğrulandı ve gönderildi (2026-12-14 17:48Z, `6be6474f`).** Toplantılar, yeniden oynatma tekrarı, web
  push, oturumların varlığı, arama işlerinin tamamlayıcısı ve web yüzeyleri birleşmiş hâliyle: .NET 2.348 test ve 21
  atlanan (sözleşme 159, bütünleştirme 1.025, arama 103, birim 977, yük araçları 84); istemci denetimleri; web 45
  akış; ilk yük 249,77 / 250 kB, boşta yüklenen parça 23,32 / 25 kB, hizmet işçisi 7,53 / 9 kB; kabuk 90 ve 90 test.
  Kalan yok. Bu koşu, kendi dalında bütün takımları koşamayan `m5-meetings-merge`'in de o koşusudur. `f4d70a0f`
  gönderiminin CI'ı yeşildi. `m5-integration` (ölçen tek paket), `m5-calls-shields`, `m5-push-notices` (P38 c, P39 a)
  ve `m5-proxy-flake` bu commit'ten başladı; P38 b (bildirim metninde adlar) sözleşme değişikliğidir ve
  `m5-integration`'dan sonra kendi paketiyle (`m5-push-names`) yapılır.
- **`m5-web-call` birleşti (2026-12-14).** Medya kitaplığı (`livekit-client` 2.26.3, Apache-2.0, tam sürüme sabit;
  bildirimler yeniden üretildi) yalnız arama açılınca yüklenen kendi parçasındadır (148,76 / 150 kB) ve yalnız bizim
  ince sarmalayıcımız onu içe aktarır; arama penceresi yanındaki parçadır (18,19 / 20 kB). Sarmalayıcı çekirdeğin
  beklediği medya kapısıdır: belirteç kitaplığın bağlanma çağrısına verilir ve başka hiçbir yerde tutulmaz; 15
  saniyede bağlanamayan katılmadan vazgeçilir; yeni çiftte aynı yerel izler eski oda onları bıraktıktan sonra yeni
  odada yayımlanır ve sunucunun onları tuttuğu sorulur; aygıtlar ve yayın sunucunun verdiği izne uyar (canlı değişim
  dahil); biten iz kapalı görünür ve yeniden açılabilir. Ön çalışmanın doğruladığı kalite ayarları tek yerdedir.
  Pencere: katılmadan önce denetim, karolar ve konuşan halkası, doğruyu gösteren düğmeler, aygıt ve izin sorunları
  için cümleler, ayrıl ve "herkes için bitir", kişi uygulamada başka yere gidince şeride küçülme, giriş sormayı
  sürdürdükçe kesintisiz "yeniden bağlanıyor", yeniden bağlanan pencerede arama başına tek medya oturumu. İstemci
  denetimlerinin tamamı ve 45 web akışı paketin ucunda geçti; birleşik ağaçta biçim, tür, lint, web'in 440 testi ve
  bildirim denetimi geçti; ilk yük 249,81 / 250 kB, boşta yüklenen parça 24,58 / 25 kB. **Gerçek medya sunucusu
  kullanılmadı** (kitaplık sarmalayıcının ardında sahtedir); gerçek görüşme akış düzeneğindedir. Okuyucunun on
  bulgusundan altısı düzeltildi; dördü P40'tır. *`m5-web-meeting`'e ve akış paketlerine:* pencerenin dikişleri ve
  test kimlikleri paketin raporundadır.
- **`m5-calls-shields` birleşti (2026-12-14); P37 kuruldu.** (a) Medya düğümünün bildirdiği ya da mutabakatın
  bulduğu, koltuğu olmayan bir bağlantının kişisi aramanın konuşmasının üyesi değilse olay bunu taşır ve durum
  makinesi bağlantıyı her bulunuşunda iptalle düşürür; üyenin koltuksuz bağlantısı yalnız kesilir (P30). Üyelik
  okuması tek anahtar aramasıdır ve yalnız koltuksuz bağlantı için yapılır. (b) Üyeliğin bitmesi çalan satırı reddin
  kendi yolundan geçirir: çalacak kimsesi kalmayan arama "reddedildi" biter (birebirde hemen); hiçbir satır "cevapsız"
  olmaz. (c) P28'in ikinci kalkanının testi atlanmadan koşuyor. Protokolün yer sorma satırı P29'u söyler (oda sağlıklı
  düğümde de denetlenir; yanıtın düğümü ve odası değişebilir; 503 "şimdi değil"dir, aramanın sonu değildir; yanıt
  vermeyen düğüm eski yeri verir) ve istemci kuralı "yer sormadan gelen yeni çift aramanın sonu değildir" der. Dalında
  bütün .NET takımları bir test dışında geçti (vekilin bilinen testi; aşağıda). Okuyucunun üç bulgusundan biri
  düzeltildi; ikisi liderindir: P35'in eki yukarıda yazıldı; *karar:* koltuğu "katıldı" ve istek kimliği kendisinin
  olan istemcinin reddedilen belirteci, kişi odadan düşürülmüş olsun ya da belirteç yeni bir katılmadan gelmiş olsun,
  iki saniye boyunca saniyede bir yeniden denenir (geri eklenen kişinin katılması bir iptalin iki saniyelik
  penceresine denk gelebilir): protokolün cümlesi `m5-level5`'in dondurmadan önceki okumasında genişletilir;
  istemcide bunu `m5-call-relocate`'in "bağlantım gitti" yolu zaten karşılar.
- **`m5-proxy-flake` birleşti (2026-12-14): hata testin sahtesindeydi, üründe değil.** Sahte medya düğümü
  karşılamasını yazar yazmaz bağlantıyı kesiyordu; kesme, henüz sokete verilmemiş her baytı (101 yanıtı dahil) atar.
  Yüklü makinede 101 çıkmadan kesilince vekil, el sıkışmadan önce ölen düğüm için doğru yanıtı veriyordu: 502.
  Sahtenin çıkışını geciktiren bir kancayla bilerek yeniden üretildi (aynı ileti, aynı satır). Sahte artık
  istemcinin ilk çerçevesini bekleyip öyle kesiyor; "ölü" kapı testin ömrü boyunca bağlı tutuluyor (paralel bir
  testin dinleyicisine verilemesin). Hiçbir doğrulama gevşemedi; karşılamanın geldiği de artık doğrulanıyor;
  "bağlantıyı kabul edip 101'den önce kesen düğüm 502 alır" durumu kendi adımıyla sabitlendi. Ürün değişmedi. Bu
  test bugün yük altında üç tam koşuda birer kez düşmüştü.
- **`main` doğrulandı ve gönderildi (2026-12-14 18:36Z, `644254dd`).** Arama penceresi, aramaların kalkanları ve
  vekil testinin düzeltmesi birleşmiş hâliyle: .NET 2.349 test ve 21 atlanan (sözleşme 159, bütünleştirme 1.026, arama
  103, birim 977, yük araçları 84); istemci denetimleri; web 45 akış; ilk yük 249,81 / 250 kB; kabuk 90 ve 90 test.
  Kalan yok. `6be6474f` gönderiminin CI'ı yeşildi. `m5-call-relocate` (P40) ve `m5-spike-a` bir önceki commit'ten
  (`a432f7a1`), `m5-web-diet` (ilk yükte en az 3 kB yer; hız ölçümüyle) bu commit'ten başladı.
- **Sahibin üç yanıtı (2026-12-14) ve liderin okuyuşu.** (1) Spike A, önerilen boyutla sınama düğümünde koşar: düğüm
  ölçüm süresince 8 işlemci ve 16 GB'tır (lider uyguladı; ölçüm bitince eski boyutuna döner); sahibin adını vermediği
  istemci makinesi olduğu gibi kalır ve yük üretecidir (üreteç dar boğaz olursa kayıt bunu söyler). (2) Geliştirme
  makinesindeki, M0'daki LiveKit denemesinden kalan altı eski güvenlik duvarı kuralı silinebilir: kurallar doğrulandı
  ve yedeklendi; oturum yönetici olmadığı için silinemedi, komut sahibe verildi. (3) Gerçek zil bildirimi gerçek
  kişilerle yapılacak pilotta ilk kez görülür (T14 c "belgeden" kalır); sahip daha önce görmek isterse istemci
  makinesinde beş dakikalık bir oturum yeter. Açık kalanlar: push için laboratuvardan dışarı çıkış (`m5-lab` günü),
  pilotun yeri ve kişileri.
- **`m5-integration` bitti; `main`'e alınması ayrı pakettir (2026-12-14).** İkili M5'i kaydediyor: ayarlar
  modüllerde bağlanır; aramalar ve toplantılar (gerçek zamanlı modülden ve sohbet uçlarından sonra), medya (arama
  deposundan sonra), sinyal vekili (`api` düğümünde), arama işleri, push ve açılış duyurusunun tek kaynağı. Roller:
  `api` M5'in bütün uçlarını, webhook'u ve vekili sunar ve işleri koşar; `worker` ve `search` M5'ten hiçbir şey
  koşmaz; `push-relay` yalnız aktarıcı kapısıdır (tek rolse SQL'siz); her rol için bir açılış testi neyin etkin ve
  eşlenmiş olduğunu sabitler. Açılış duyurusu: aramalar yalnız arama modülünün koştuğu ve medya düğümünün
  yapılandırıldığı yerde, push anahtarı yalnız push "çalışabilir" olduğunda duyurulur ("push açık, iletişim adresi
  yok: anahtar yok" testle sabit). M5'in on üç akışı `api/fixtures/chat`'tedir (dokuz taslak taşındı, dördü yazıldı)
  ve iki koşucuda da geçer; kilit testinde "henüz dondurulmadı" listesindedir. Başvuru sunucusu çıkışı, cihaz ve push
  uçlarını ve bildirim içeriğini öğrendi. Protokol: düzey 5 duyuruları, cihaz kaydı (P38 a), webhook'un 413 ve 503'ü,
  "M5 ekleri". Dalında .NET 2.376 test geçti (21 atlanan), istemci denetimleri geçti; **web'in 45 akışından biri
  düşüyor** (yöneticinin iş listesi; P41). **Üç ağaçlı dalga ölçümü** (iki `api` düğümü, küme bağlantısı açık, 6.000
  istemci, sohbet 300/sn; sıra önce–taban–baş–baş–taban–önce; 32 çekirdekli paylaşılan makine, bayrak ölçüm boyunca
  tutuldu): mesaj onayı p99 1,47–1,51 ms, yayın onayı p99 1,32–1,47 ms, karşılama p50 1.002–1.043 ms; dalganın ilk on
  saniyesinde iki düğümün işlemci süresi oturumlardan önceki ağaçta 2,82 / 2,84, tabanda 3,07 / 2,78, başta 2,84 /
  2,59 çekirdek; düğüm başına 12.001 varlık çerçevesi. **Hiçbir ağaç koşudan koşuya yayılımın ötesinde yavaş değil:**
  P39 b'nin sorusu (oturumların varlık bedeli) ve "modüller kayıtlı ve boşta" sorusu bu koşullarda kapanmıştır; sayılar
  `docs/m5-measurements.md`'dedir (birleşince). Aynı ağaç içinde kararlı durum işlemcisi 1 ile 1,9 çekirdek arasında
  oynadı: makine paylaşılıyordu; çıkış satırlarının ölçümü `m5-measure`'dadır. *Açık, M5'ten eski:* iki taban
  koşusunda birer sohbet gönderimi 15 saniyede onay almadı (başta yok; incelenmedi): `m5-measure` bakar. *Liderin
  kararları:* P41; push açıkken aktarıcı ayarlarını her rolde isteyen ayar kuralı kalır (yapılandırma belgesi söyler).
  *`m5-level5`'e:* düzeyi okuyan kapılar ve dondurulacak on üç akış paketin raporundadır. *`m5-e2e-rig`'e:* gerçek
  medyalı düğümün ayarları paketin raporundadır.
- **`m5-push-notices` birleşti (2026-12-14); P38 c ve P39 a kuruldu.** Web push açıkken zilin ve cevapsız aramanın
  bildirimi hizmet işçisinin kaydı üzerinden, aramanın kimliğiyle etiketli gösterilir: aynı aramanın push'u sayfanın
  kutusunun yerine geçer, zilin bitişi doğru kutuyu kapatır; böyle gösterilen zil kutusu zilin bitiş anını taşır ve o
  an geçince sayfa ya da işçi onu kapatır (kaydın bildirimi sekmesinden uzun yaşar); cevapsız aramanın bildirimi
  konuşmasını taşır, tıklanınca konuşma açılır. Push kapalıyken, kayıt yokken ve kabukta hiçbir şey değişmez.
  Sunucuda işin sahiplenilmesi, satırın ne kadar süredir sahipsiz kaldığını söyler (kaybedilen sahipliğin son
  yenilemesinden beri, SQL saatiyle; bayatlamış sahipliği bırakan adım o damgayı artık silmez); push kuralının işinin
  her sahibi kendi saatinin SQL saatinden farkını yüke yazar; kural ancak iş gerçekten bir dakikadan uzun sahipsiz
  kaldıysa şimdiden başlar: yenilemeden hemen önce ölen sahibin yerine ~25. saniyede geçilir ve kural imlecinden
  sürer, düğümlerin saatleri ne derse desin. Öteki işler için sahiplenme ifadesinin planı ve okuması önce ve sonra
  aynıdır. Dalında bütün .NET takımları (sözleşme 159, bütünleştirme 1.028, arama 103, birim 977, yük araçları 84),
  istemci denetimleri ve 45 web akışı geçti; birleşik ağaçta derleme uyarısız, push, iş ve arama testleri (108 ve 88)
  ile web'in 444 testi geçti; ilk yük 249,83 / 250 kB, boşta yüklenen parça 24,79 / 25 kB, hizmet işçisi 7,62 / 9 kB.
  Okuyucunun beş bulgusundan dördü düzeltildi. *Liderin kararı:* iş kuyruğunun sahiplenme kaydına eklenen alan
  (`Idle`) ve bırakma adımının son yenilemeyi saklaması kabul edildi: ikisi de eklemedir, başka okuyanı yoktur.
  *Bilinen:* iş kuyruğunun bayatlama kuralı düğüm saatleriyle çalışmaya devam eder; düğümlerin saatleri birbirinden
  ~15 saniyeden az sapmalıdır (etki alanı saat eşitlemesi yeter); işletim belgesi söyler.
- **`m5-call-relocate` birleşti (2026-12-14); P40 a, b ve c kuruldu.** Çekirdeğin arama girişinde medya kapısının
  beşinci sinyali vardır: "bağlantım gitti" ("kopuk, deniyorum"dan ayrı). Giriş o andan sonra aramasının yerini sorar
  ve dönen ilk çifti adresi yerindekiyle aynı olsa da yerleştirir: rapor başına tek çift; belirteçlerin reddedildiği
  iki saniye boyunca saniyede bir, sonra üç saniyede bir; 503 ve 429 aramanın sonu değildir ve onlardan sonra bekleme
  büyür (30 saniyeye dek, sapmayla). Başka bir arama için verilen koltuğun çifti önceki aramanın kapısına gitmez;
  çift başka kapıya gittikten sonra bağlanan kapı yenisini alır. Sarmalayıcı, koltuğun akıbetini açık bırakan her
  kopuşu ve reddedilen ya da zaman aşımına uğrayan katılmayı "gitti" diye bildirir (başarısız katılma başına bir kez).
  Geçerli arama nasıl girildiğini ve girişin tekdüze saatinde ne zaman başladığını taşır (sunucu saatinden
  hesaplanır): pencere süreyi ondan sayar. Çalan arama ("ara" ile başlatılan ya da yanıtlanan) mikrofon açık ve
  kamera kapalı hemen bağlanır; aygıt sorunu söylenir, katılmayı durdurmaz; katılmadan önceki denetim toplantıda ve
  banttan katılmada gösterilir. Pencerenin yer tutucusu kaldırıldı. İstemci denetimlerinin tamamı ve 45 web akışı
  paketin ucunda geçti; birleşik ağaçta bütçeler içinde (ilk yük 249,82 / 250 kB, boşta yüklenen parça 24,72 / 25 kB,
  arama girişi 6,45 / 7 kB, pencere 18,22 / 20 kB), biçim, tür, lint ve testler geçti. Okuyucunun dört bulgusundan
  üçü düzeltildi; biri tutmadı (gösterildi). *`m5-e2e-media`'ya:* gerçek sunucuyla gösterilecek durumlar paketin
  raporundadır (webinar'da geri alınanın izleyici olarak dönmesi, aynı düğümde yeniden başlama, reddedilen katılma,
  kitaplığın vazgeçmesi ve toparlanma; RED). *`m5-web-meeting`'e:* geri almada sarmalayıcı "gitti" der ve pencere
  "yeniden bağlanıyor" gösterir; rol ipucunda değil okumadadır. Düzey 5'in üç ön koşulundan biri tamam; ötekiler
  `m5-integration-merge` ve ondan sonra `m5-push-names`.
- **`main` doğrulandı ve gönderildi (2026-12-14 21:10Z, `b9791678`).** Bildirim tamamlayıcısı ve bağlantı düzeltmesi
  birleşmiş hâliyle: .NET 2.352 test ve 21 atlanan (sözleşme 159, bütünleştirme 1.029, arama 103, birim 977, yük
  araçları 84); istemci denetimleri; web 45 akış; ilk yük 249,82 / 250 kB, boşta yüklenen parça 24,72 / 25 kB; kabuk
  90 ve 90 test. Kalan yok. `644254dd` gönderiminin CI'ı yeşildi. `m5-web-meeting` bu commit'ten başladı.
- **`m5-spike-a` birleşti: Spike A laboratuvarda ölçüldü (2026-12-14; geçici, K1).** Belgenin profili (8 görüntü
  yayıncısı, 100 abone, 3x3 düzeni, on dakika) 8 işlemcili ve 16 GB'lık bir sanal makinede dört kez koştu (tek kapı
  ve aralık dönüşümlü; üreteç aynı makinenin üstündeki ikinci bir sanal makine; her koşu makinede tek başına).
  **Dört ölçütün dördü de tam profilde sağlandı:** düğümün tepe işlemcisi %22,7 (eşik %60), en kötü abonenin kaybı
  %0,001 (eşik %1), 108/108 katıldı ve 800/800 iz alındı, UDP'si kapalı istemci TURN/TLS ile en çok 201 ms'de
  bağlandı ve ilk sesi en çok 232 ms'de aldı (eşik 3 sn; 12/12 katılma). Ne düğüm ne üreteç dar boğazdı (düğüm
  ortalama %7–17, üreteç en çok %70; iki yanda UDP alma hatası ve ağ kartı atması 0). Kapı kararı P42'dedir.
  **Bu koşunun söyleyemediği:** tek bir toplantıdır, sanal makine ana makineyi üreteçle paylaşır, TURN/TLS serisi tek
  kapıda ve düğüm boştayken koştu; `lk`'nin yapay yayıncısı anahtar kare isteklerine yanıt vermediği için ilk görüntü
  karesi düz UDP'de de 1,3–3,5 sn çıktı (yolu değil aracı ölçer: tarayıcı yayıncısıyla ölçüm `m5-lab`'dadır). "Bir
  sunucu kaç toplantı taşır" sorusunun yanıtı gerçek donanımdaki ölçümdür: **M5 bu konuda adlı sapmayla kapanır** ve
  ölçüm M7'den önce yapılır. Kurulum betiği `.local` ile biten TURN adını uyarır; yük betiği üretecin kendi
  işlemcisini kaydeder ve ağ sütunları adının dediği gibi megabittir. Laboratuvar bulunduğu gibidir (hizmet, kural,
  sertifika, klasör ve görev listeleri önce ve sonra eşit). Ölçüm için sınama düğümü 8 işlemci / 16 GB yapılmıştı
  (sahibin sözü); ölçümden sonra eski boyutuna döndürüldü. Okuyucunun dört bulgusundan ikisi düzeltildi; ikisi
  P42'dedir. *Sahibe söylenenler:* bir yoklama komutu ana makinedeki bütün sanal makinelerin adlarını bir kez karalama
  günlüğüne yazdı (kural: paket onları listelemez; depoya girmedi); SQL makinesinin bir biriminde boş yer 0 GB
  görünüyor (bizim işimiz değil; yalnız gözlem).
- **`m5-integration-merge` birleşti: bütünleştirme `main`'de, P41 kurulu (2026-12-14).** Bütünleştirmenin kendisi
  yukarıdaki girdidedir. Bu paket onu `main`'in ucuna getirdi (araya giren paketlerle metin çakışması olmadı) ve
  zincirleri değiştirdi: bin geçiş zincir başına tek satır bırakır (eski zincirde yüzüncü geçişte 101 satır: test
  bunu gösterir); medya düğümü yokken ve arama yokken zincir satırı yoktur, geçiş koşmaz; bırakılmış çalan arama önce
  sonuna getirilir, sonra dinlenilir. Tek koşucu, düğüm ölünce devralma ve yeniden duyurunun sınırı değişmedi (testleri
  geçer). **Boş dakikanın bedeli azaldı:** tek `api` düğümünde 254 → 210 ifade, ~1.480 → ~1.200 okuma; iki düğümde
  416 → 372 ifade, ~2.170 → ~1.900 okuma; dinlenen dakika düğüm başına 5 ifade, 8 okuma (paylaşılan makine, tanılama).
  İş kuyruğuna iki ekleme yapıldı (satırı yeniden zamanlama ve bekleyen satırı kaldırma); sahiplenme, tamamlama, ekleme
  ve bayatlama ifadeleri `main`'dekiyle bayt bayt aynıdır: kabul edildi. Dalında bütün .NET takımları (sözleşme 174,
  bütünleştirme 1.043, arama 103, birim 978, yük araçları 84), istemci zinciri ve **web'in 45 akışının tamamı**
  (yöneticinin iş listesi akışı değişmeden) geçti; son küçük düzeltmeden sonra bütün takımlar koşulamadı (bayrak
  başkasındaydı): o koşu liderin `main` doğrulamasıdır. Birleşik ağaçta derleme uyarısız; M5, iş ve açılış testleri
  (241) ile bütün birim testleri (978) geçti. Okuyucunun iki bulgusundan biri düzeltildi; öteki P41'in ek kararıdır.
  *`m5-admin-media`'ya:* aramalar kullanılırken iş listesi iki sürekli satır gösterir (oluşturulma anı zincirin
  başlangıcı, deneme sayısı geçiş sayısı, sıradaki koşu anı bir sonraki geçiş). Düzey 5'in üç ön koşulundan ikisi
  tamam; kalan `m5-push-names` bu commit'ten başladı.
- **`main` doğrulandı ve gönderildi (2026-12-14 22:37Z, `4e141956`).** Bütünleştirme, P41 ve Spike A'nın
  kaydı birleşmiş hâliyle: .NET 2.383 test ve 21 atlanan (sözleşme 174, bütünleştirme 1.044, arama 103, birim 978, yük araçları 84); istemci denetimleri; web 45 akış (yöneticinin iş listesi akışı dahil); ilk yük 249,82 / 250 kB, boşta yüklenen parça 24,72 / 25 kB; kabuk 90 ve 90 test. Kalan yok. `b9791678` gönderiminin CI'ı yeşildi. `m5-calls-orphan-node`
  (P41'in ek kararı) aynı commit'ten başladı.
- **`m5-web-diet` birleşti (2026-12-14): web'in ilk yükü 249,81 → 243,38 kB, 13 istek yerine 4.** İki küçük
  değişiklik; kişinin gördüğü ve beklediği hiçbir şey değişmedi, hangi kodun tembel olduğu ve ne zaman yüklendiği
  aynı. Derleme ayarında girişin durağan içe aktarmayla ulaştığı her modül girişin parçasına, aralarındaki
  kitaplıklar ayrı bir parçaya gider (uygulama 89,85, kitaplıklar 145,61, derleyicinin yardımcısı 0,42, biçim
  7,50 kB); bir varil dosyası tembel bir modülü artık yeniden dışa aktarmaz. **Hız ölçüldü** (web-perf, düzeltme
  çeşidi, kip başına 5 koşu, önce ve sonra arka arkaya ve sırası değişerek, paylaşılan makine, bayrak tutularak):
  uygulamanın payı doğal hızda 416 → 403 ve 405 → 415 ms, 4 kat yavaşlatılmış işlemcide 1.195 → 1.218 ve 1.215 →
  1.212 ms; farklar iki yöne gider ve aralıklar örtüşür. Tek betikli çeşit 4,85 kB kazandırıyordu ama doğal hızda
  30–140 ms yavaştı (tarayıcı ayrı betikleri koşut derleyemiyor): **bırakıldı**. Yan etki: tembel bir parçanın ilk
  yük modülünü doğrudan içe aktarması artık ilk yükü bölmez (eski tuzak kalktı). Yeni kural: girişten durağan
  zincirle ulaşılan modül ilk yüke bütün girer; `pnpm size` ilk yükte uygulama, kitaplık ve yardımcı dışında bir
  betik görürse düşer. Paketin ucunda istemci denetimleri ve 45 web akışı geçti; düzeltme turunun (belge, yorum ve
  boyut betiğinin denetimi) tam koşusu liderin birleşik ağaçtaki koşusudur. Okuyucunun üç bulgusu da düzeltildi.
  *Alınmayanlar (karar gerektirir; yer varken gerek yok):* çekirdekte düzey hatasının ayrı modüle taşınması (0,27
  kB), İngilizce metinlerin tembel yüklenmesi (3,35 kB; İngilizce ekranı bir gidiş-dönüş geciktirir), yalnız tembel
  parçaların kullandığı biçim sınıflarının ayrılması. İlk yük bütçesi 250 kB kalır; açılan yer M5'in kalan
  işlerinin ve M6'nın payıdır, eklemeler onda bir kB'la raporlanmaya devam eder.
- **`m5-web-meeting` birleşti (2026-12-14): toplantı görünümleri ve toplantı bağlantısı.** Toplantıda ya da dörtten
  çok kişili aramada pencere ayrı bir parça yükler (pencere açılırken alınır; yüklenemezse arama sürer): ızgara (en
  çok 16 karo, kalanı sayfalı), konuşmacı görünümü ve sabitleme, paylaşılan ekranın kendi büyük karosu, kişiler
  paneli (sunucu, yardımcı sunucu, izleyici; mikrofonu kapalı, paylaşıyor, bağlanıyor), sunucu denetimleri yalnız
  protokolün izin verdiği yerde (çıkarma bir kez onaylanır; her yanıt bir cümleyle gösterilir), bağlantıyı kopyalama.
  Ekran paylaşımı yalnız görüntüdür (1080p, saniyede 15 kare), tarayıcının "paylaşımı durdur"uyla biter ve yeni
  bağlantı çiftinde yeniden yayımlanır; ekranda olmayan görüntülerin aboneliği bırakılır (mikrofonlar kalır).
  Webinar izleyicisinde mikrofon, kamera ve paylaşım denetimi çizilmez ve aygıt açılmaz; yükseltilince denetimler
  gelir, geri alınınca "artık izliyorsunuz" denir (P28'in gerçek yolu testte: kopuş, "yeniden bağlanıyor", izleyici
  çifti). Bağlantı: ilk yükteki yol adresi (gizli parçasıyla) sekmenin deposuna koyar ve oturum açma korumasından
  **önce** uygulamaya döner (yoksa koruma gizli parçayı oturum açma isteğinin dönüş yoluna kopyalardı); arama parçası
  bağlantıyı açar: `/meet/<kimlik>#…` katılır (kişi aramadaysa önce sorar), `/meet` oluşturma formunu açar (başlık,
  webinar anahtarı; aramadaysa önce sorar). Çıkarılan kişiye "sunucu sizi toplantıdan çıkardı" denir (P36).
  İstemci denetimlerinin tamamı ve 45 web akışı paketin ucunda geçti (web 501 test). Boyutlar: ilk yük 249,87 / 250
  kB, boşta yüklenen parça 24,86 / 25 kB, medya kitaplığı 149,42 / 150 kB, pencere 18,29 / 20 kB, toplantı
  görünümleri 12,21 / 14 kB, toplantı bağlantısı 3,96 / 4,5 kB. Okuyucunun sekiz bulgusundan beşi düzeltildi; üçü
  P43'tedir. *Bilinen tuzak:* iki tembel düzey arayla paylaşılan modül kendi parçasına ayrılır; bu, boşta yüklenen
  parçayı bölüp ilk yükü 250 kB'ın üstüne çıkarmıştı (paket iki yerde bundan kaçındı; bir test üç kopyayı eşit
  tutar). *`m5-e2e-media`'ya:* sınama kimlikleri ve gerçek sunucu isteyen akışlar paketin raporundadır (karşı yanda
  görülen paylaşım, izleyicinin yayınının LiveKit'çe reddi, çıkarılanın belirtecinin reddi, iki kez geri alma ve
  yükseltme, ağ kesilince paylaşımın yeni çiftte dönmesi, 30 kişide abonelik sayısı). *`m5-shell-scenarios`'a:*
  paylaşım yalnız kabuk "ekran paylaşılabilir" dediğinde sunulur; seçici WebView2'nin kendisidir. Medya kitaplığı
  parçasında yer kalmadı (0,58 kB): ona ekleme lider kararıdır. **İkisi birleşik ağaçta** (bu paket ve
  `m5-web-diet`): ilk yük 243,42 / 250 kB, boşta yüklenen parça 24,70 / 25 kB, medya kitaplığı 149,42 / 150 kB, pencere 18,07 / 20 kB, toplantı görünümleri 12,21 / 14 kB, toplantı bağlantısı 3,96 / 4,5 kB; dondurulmuş kurulum, biçim, tür, lint ve testler geçti.
- **`main` doğrulandı (2026-12-14 23:09Z, `b07b21c7`); gönderim bekletiliyor.** İlk yük diyeti ve toplantı
  görünümleri birleşmiş hâliyle: .NET 2.383 test ve 21 atlanan; istemci denetimleri; web 45 akış; ilk yük 243,42 /
  250 kB; kabuk 90 ve 90 test. Kalan yok; gönderim öncesi tarama temiz. **`4e141956` gönderiminin CI'ı kırmızı bitti**
  (masaüstü iş akışı yeşil): sunucu işinde tek test, M2'nin küme testi
  `MeshFailureTests.NodeBye_triggers_no_catch_up_…`. Bu makinede o gün dört tam koşuda geçmişti. Liderin günlükten
  okuduğu: ayrılan düğüm `NodeBye` gönderip akışı temiz bitirirken bağlantıyı kuran yanda o anda süren bir yazma
  düşer ve yazma döngüsü bağlantıyı "taşıma koptu" diye bitirir (telafi tetiklenir); okuma döngüsü `NodeBye`'ı ve
  temiz bitişi okuyup "denetimli" bitirecekti. Hangi döngü önce varırsa o belirler. Kayıp yok (telafi güvenli yöndür)
  ama M2'nin kuralı "`NodeBye` ile ayrılış telafi tetiklemez"dir: test haklı, kusur üründe. Başarısız iş yeniden
  koşturuldu; `m5-mesh-bye-race` yarışı her seferinde gösteren testle kökünden düzeltir (yazma düşünce bağlantının
  nasıl bittiğine okuma yanı karar verir, kısa bir sınırla). **O birleşip doğrulanana dek hiçbir şey gönderilmez.**
- **`m5-web-meeting-entry` birleşti (2026-12-14): toplantıya üç yol (P43 a–d).** Yeni sohbet sayfasında "Toplantı
  başlat" (yalnız aramalar duyurulmuşsa; bağlantı yeniden kurulurken son yanıtı korur). İleti gövdesindeki `/meet`
  bağlantısı aynı sekmede açılır (tarayıcıda ve kabukta). Motoru başka sekme tutarken açılan bağlantıyı öteki-sekme
  ekranı bir cümleyle söyler; "burada kullan"dan sonra açılır. Toplantıların olmadığı yerde kişiye bir kez söylenir
  ve saklanan bağlantı silinir. Gizli parça hiçbir istekte, konsol satırında, dönüş yolunda ve geçmiş kaydında
  görünmez: dışarıdan açılan bağlantı için yeni bir web akışı (akışların düğümünde medya düğümü yoktur), uygulama
  içindeki için birim testleri bunu doğrular. Paketin ucunda istemci denetimleri ve **46 web akışı** geçti (web 509
  test, sonra iki dosya daha); birleşik ağaçta dondurulmuş kurulum, boyutlar (ilk yük 243,67 / 250 kB: izin verilen
  0,3 kB'ın 0,25'i; boşta yüklenen parça 24,74 / 25 kB; toplantı bağlantısı 4,06 / 4,5 kB), biçim, tür, lint ve
  testler geçti. Web README'sinin ilk yük sayısı güncellendi (liderin satırı). Okuyucunun altı bulgusundan dördü
  düzeltildi; ikisi P43'ün ek kararlarıdır. *Gerçek tarayıcıda denenmedi (yalnız birim testleri):* birinci sekme
  aramadayken ikinci sekmede açılan bağlantı; `m5-e2e-media`'nın listesine.
- **`4e141956`'nın yeniden koşulan CI işi yeşil bitti (2026-12-14 23:54Z).** Aynı commit bir kez düştü, bir kez
  geçti: küme testindeki düşüş zamanlamaya bağlı bir yarıştır (`m5-mesh-bye-race`). Gönderim o birleşene dek bekler.
- **`m5-push-names` ve `m5-push-k12` birleşti (2026-12-15; tek birleştirme): P38 b ve P44 kuruldu.** İçerik
  yanıtı metnin andığı kişilerin adlarını ve "herkese sesleniyor" bayrağını taşır (yalnız metinle birlikte; silinmiş
  ileti, arama ve başlıksız dosyada hiçbiri yoktur); adlar metni okuyan ifadeden gelir (listelenen kişi başına bir
  arama; mention'sız iletinin okuması ve planı öncekiyle aynı: 2 + 2 + 2 + 2 okuma; bir mention'da kullanıcılar 4,
  yirmide 42). Hizmet işçisi yalnız yanıtın adlandırdığını mention çizer; listede olmayan kişi belirteci ve bayraksız
  "herkes" belirteci uygulamadaki gibi kaynak metni kalır. Üye olmayan 404, oturumu bitmiş olan 401 alır (hiçbir şey
  okunmadan); düzenlemeden sonra adlar iletinin bugünkü hâlini izler. OpenAPI belgesi, üretilen tipler, başvuru
  sunucusu ve protokolün içerik paragrafı güncellendi; kilit iki ayrı commit'te (paket başına bir) yenilendi, hiçbir
  akış dondurulmadı. Dalında bütün .NET takımları (sözleşme 174, bütünleştirme 1.045, arama 103, birim 978, yük
  araçları 84) ve istemci zinciri geçti; 45 web akışından biri (yeniden bağlanma) tam koşuda bir kez düştü, tek başına
  geçti (işçiyle ilgisiz; izlenir). Birleşik ağaçta derleme uyarısız; push testleri (35 ve 86), kilit testleri ve
  OpenAPI testi geçti; üretim farksız; boyutlar (hizmet işçisi 7,72 / 9 kB, ilk yük 243,67 / 250 kB), biçim, tür,
  lint ve istemci testleri geçti. **Düzey 5'in üç ön koşulu tamam;** `m5-level5` bu commit'ten başladı.
- **`m5-calls-orphan-node` ve `m5-calls-orphan-move` birleştirilmedi (2026-12-15).** Nedeni ve yerine verilen
  kararlar P45 ve P46'dadır. İki dal yerelde kalır (gönderilmez); `m5-calls-move-grace` onlardan işletim belgesinin
  doğru cümlelerini ve sınama düzeneğinin işe yarayanını alabilir. 5119 numaralı günlük olayı kullanılmadı ve boştur.
- **`m5-calls-move-grace` birleşti (2026-12-15): P46 kuruldu.** Medya düğümü yeniden başlayınca (P29) ya da arama
  taşınınca (T6) bire bir arama artık ilk geçişte bitmez: herkesin dönmesi için 45 saniye vardır; dönmeyen kişi
  süreden sonra "ayrıldı" bulunur ve arama olağan biçimde, tek kartla biter. Oturmuş geçişin bedeli aynıdır (yirmi
  canlı aramada 284 okuma, 3 ifade), yerleşim yazımınınki de (10,1 okuma, 2 ifade; p50 0,29 → 0,28 ms; paylaşılan
  makine, tanılama). İşletim belgesinin "medya düğümünü çıkarma ve ekleme" bölümü ürünün yaptığını söyler (çıkarmada
  sinyali kopan kişi aramayı taşır, ötekiler eski oda hayalet diye silinince ya da kendi `api` düğümleri yeniden
  başlayınca izler; bire bir arama bitebilir; kimsenin sormadığı arama koltuklarının oturumları bitene dek canlı
  görünür; medya hizmetinin durması ~30 saniye sürer). Paketin ucunda bütün .NET takımları geçti (sözleşme 174,
  bütünleştirme 1.049, arama 103, birim 978, yük araçları 84); düzeltme turundan sonraki tam koşu liderin `main`
  doğrulamasıdır. Birleşik ağaçta derleme uyarısız; arama, medya, toplantı ve göç testleri (96) ile bütün birim
  testleri (985) geçti. Okuyucunun altı bulgusundan dördü düzeltildi; ikisi P46'nın açık noktalarıdır. *Veri
  modeli:* yeni bir göç vardır; var olan veritabanı yükseltmede bir sütun kazanır (yalnız üst veri).
- **`m5-mesh-bye-race` birleşti (2026-12-15): CI'ı kırmızıya çeviren yarış kapandı.** Liderin okuması doğruydu.
  Yeni bir test yarışı tabanda her seferinde gösterir (eşin okuması tutulur, düğümün küme bağlantısı ayrılır, eş
  yazar; test düşen yazmayı bir sınama kancasıyla bekler). Artık yazması düşen bağlantı yeni çerçeve almaz ve kendi
  okuma yanını en çok bir saniye bekler: `NodeBye`'dan sonra temiz bitiş denetimli bitiştir (telafi yok); sıfırlama
  ya da hata okuma döngüsünden "taşıma koptu"dur; bir saniyede bitiş yoksa eskisi gibi "taşıma koptu". Yalnız yazma
  döngüsünün hata yolu değişti; çerçevenin olağan yolu aynıdır; ölü eşin fark edilmesi gecikmedi (ölçüldü: öldürmeden
  kopuşa 0,4–1,6 ms, önce ve sonra). Dalında özgün test yük altında 140 koşuda 140 kez, küme testleri 60 koşuda
  geçti; bütün .NET takımları bir kez geçti. Birleşik ağaçta derleme uyarısız, küme testleri art arda üç kez geçti.
  **İkinci, daha dar bir pencere kaldı** (yazmalardan bağımsız, eskiden beri): ayrılan düğümün web sunucusu
  ayrılıştan ~15 ms sonra bağlantıyı kapatır; o ana dek okunmamış bitiş okunamaz ve bağlantı "taşıma koptu" diye biter
  (düzeltme turunun deneyinde 15 denemede 15). Karar: tel davranışını değiştiren yarım kapatma M7'nin izleme
  listesine; şimdi ucuz çare: düğüm ayrıldıktan sonra dinleyicisini yarım saniye açık tutar (`m5-mesh-leave-grace`;
  küme belgesinin cümlesi de onunladır). **Gönderim o da birleşip `main` doğrulanınca yapılır.**
- **`m5-level5` birleşti (2026-12-15): yapı iki yanda da düzey 5'tedir; M5'in on üç akışı donduruldu (T16'nın son
  adımı).** Ürün artık arama yapar: düğüm düzey 5'i ve aramanın alanlarını duyurur (aramaları yalnız medya düğümü
  yapılandırılmışsa, push anahtarını yalnız push çalışabilirse); istemcide arama girişi, zil, toplantılar, "Toplantı
  başlat" ve web push, bağlantının duyurduğu her yerde açıktır. Web arama parçasını yalnız aramalar bağlantıya
  duyurulmuşsa yükler (önceden düzey 5'te Welcome ne derse desin yüklüyordu; ilk yüke 0,07 kB: kabul edildi) ve bir
  kez yüklenince bırakmaz; iki yeni web akışı ikisini de gerçek tarayıcıda gösterir (medya düğümü olmayan düğümde
  aramalardan hiçbir şey istenmez; olan düğümde gerçek Welcome bunu söyler ve parça boşta gelir: akışların sınama
  düğümü anahtarsız bir medya düğümü taşır, hiçbir yere bağlanılmaz). Düzey 5 düğüm düzey 4 küme eşini reddeder:
  M4'ten yükseltme tek bakım penceresidir (işletim belgesinin yeni bölümü; geri dönüşün canlı aramalardan ne bıraktığı
  ile; geri dönüş laboratuvarda denenmedi, bölüm öyle der). Düzey 5 istemci düzey 4 düğüme arama ve toplantı isteği
  göndermez; düzey 4 istemci düzey 5 düğümde eski kart kuralını korur (her biri testle). Protokolün M5 bölümü
  dondurmadan önce kararlara karşı bir kez daha okundu: reddedilen belirtecin genişletilmiş kuralı, medya bağlantısı
  gittikten sonra gelen çiftin adres aynı olsa da kullanılması (P40 a), arşivlenmiş konuşmada kart (P31 a),
  yerleşmemiş aramanın durum satırı (P20; kaybolan oda ve yapılandırmadan çıkan düğüm yerleşmiş aramayı bitirmez:
  P29, P45), düzey 4 duyurusunun uçları kaldırmadığı. Dondurulmuş hiçbir şey değişmedi. **Dondurulan akışlar**
  (protokolün tablosuna eşit): `m5_call_cancel`, `m5_call_card_history`, `m5_call_decline`, `m5_call_group_ring`,
  `m5_call_live_in_conversation`, `m5_call_not_member`, `m5_call_reconnect_ringing`, `m5_call_ring_accept`,
  `m5_call_ring_timeout`, `m5_meeting_link_join`, `m5_meeting_remove`, `m5_meeting_webinar_viewer`,
  `m5_push_subscription_revoke`; kilidin commit'i dalın sonuncusudur ve yalnız kilidi taşır. Düzeyi okuyan kapıların
  listesi paketin raporundadır. Dalında bütün .NET takımları, istemci zinciri, **48 web akışı** ve masaüstü kabuğunun
  denetimleri geçti (küme testi ve yeniden bağlanma akışı düşmedi). Birleşik ağaçta derleme uyarısız; kilit testleri,
  arama, medya, toplantı, küme ve açılış testleri (181) ile bütün birim testleri (985) geçti; üretim farksız; boyutlar
  (ilk yük 243,74 / 250 kB, boşta yüklenen parça 24,74 / 25 kB), biçim, tür, lint ve istemci testleri geçti. Okuyucunun
  dört bulgusu da düzeltildi. **Bir kişi için hâlâ olmayan:** hiçbir akış gerçek bir medya sunucusuyla denenmedi;
  gerçek medyalı akışlar sıradaki paketlerindir (`m5-e2e-rig`, `m5-e2e-media`). *`m5-e2e-rig`'e:* akışların sınama
  düğümü artık aramaları duyurur (anahtarsız medya düğümü; orada başlatılan arama 503 alır); anahtar verilince düğüm
  her iki saniyede medya düğümünü yoklar.
- **`main` düzey 5 ile doğrulandı (2026-12-15 01:59Z, `e2c3a979`).** `b07b21c7`'den sonra birleşenlerin tümüyle
  (toplantıya giriş yolları, bildirim adları ve K12, taşınan aramada süre, küme yarışı, düzey 5): .NET 2.395 test ve
  21 atlanan (sözleşme 173, bütünleştirme 1.050, arama 103, birim 985, yük araçları 84); istemci denetimleri; **web
  48 akış**; ilk yük 243,74 / 250 kB, boşta yüklenen parça 24,74 / 25 kB; kabuk 90 ve 90 test. Kalan yok.
  `m5-e2e-rig` (akış düzeneğine gerçek LiveKit ve ilk gerçek arama) ve `m5-admin-media` bu commit'ten başladı.
- **`m5-mesh-leave-grace` birleşti (2026-12-15).** Ayrılan düğüm, kabul ettiği bir bağlantıyı bitirdiyse web
  sunucusunu ayrılıştan sonra yarım saniye açık tutar (konağın durma öncesi aşamasında; süreç başına bir kez; öldürülen
  düğümde hiç; zorla durdurmada hemen biter). Okuyucusu ~500 ms'ye dek geciken eş artık denetimli bitişi okur
  (önce ~15 ms). Bağlantı kabul etmiş düğümün durması yarım saniye uzadı (düzenekte 0,2 → 0,7 sn); eşi olmayan ya da
  yalnız kendisi bağlanmış düğüm eskisi kadar çabuk durur. İki test iki yarıyı da sabitler: 100 ms geciken okuyucu
  artık denetimli bitiş görür (tabanda her seferinde düşüyordu); web sunucusu durduktan sonraya kalan okuyucu yine
  denetimsiz bitiş görür (pencere daraldı, kapanmadı: yarım kapatma M7'nin izleme listesinde). Dalında CI'ı
  kırmızıya çeviren test iki yeni testle birlikte yük altında 140 koşuda 140 kez, bütün .NET takımları bir kez geçti.
  Birleşik ağaçta derleme uyarısız; küme testleri art arda üç kez, açılış, push ve gerçek zamanlı testler (167) ile
  bütün birim testleri (985) geçti. Okuyucunun tek bulgusu düzeltildi (bekleme, konağın her hizmet için durma öncesi
  aşamasını bitirmeden hiçbirini durdurmamasına dayanır; ayrılış ve bekleme oradan taşınmamalıdır).
- **Düzey 5 gönderildi (2026-12-15 02:07Z, `c2d6bd5c`); CI ve masaüstü iş akışı yeşil.** Sunucu, istemciler, web
  akışları, kurulum betikleri; masaüstü kabuğu ve kurucusu, kurulum–imzalama–güncelleme turu. Bir kez düşen küme testi
  bu koşuda düşmedi. Gönderim öncesi tarama temizdi (65 commit).
- **`m5-e2e-rig` birleşti (2026-12-15): akış düzeneğinde gerçek LiveKit ve sahte aygıtlar; ürün üzerinden ilk gerçek
  arama çalışıyor.** Medya isteyen akış, koşu başına bir kez, kurulum betiğinin sabitlediği sürümde resmî
  `livekit-server`'ı koşunun düz bir alt süreci olarak alır: bütün dinleyiciler 127.0.0.1'de (başlangıç, loopback
  dışında bir yuva görürse reddeder), anahtar ve giz koşu için üretilir ve yalnız koşunun klasöründe durur; üçüncü bir
  düğüm kurulumdaki gibi yapılandırılır (adıyla medya düğümü, ürünün kendi işleyicisiyle düğüm anahtarı, medya
  sunucusunun webhook'u, arama işleri; tarayıcı medya sunucusuna yalnız düğümün sinyal vekilinden ulaşır). İkilinin yolu
  bir ortam değişkeninden gelir ve özeti her başlangıçtan önce doğrulanır; değişken yoksa medya akışları tek satırla
  atlanır, öteki akışlar eskisi gibi koşar. Medya tarayıcısı sahte aygıtlı, sessiz, kamera ve mikrofon izni bağlam
  başına verilen ikinci bir tarayıcıdır (ekran yakalamaya kendiliğinden "evet" diyen anahtar yok). Koşu bitince, koşu
  öldürülünce (bekçi) ve bir sonraki koşunun süpürmesinde her şey durdurulur. **Akış C1:** biri arar, ötekinin zili
  görünür ve yanıtlanır, iki yanın sayfası ötekinin görüntüsünde gerçek genişlikte ve artmayı sürdüren çözülmüş kare
  bildirir, süre sayar, biri kapatır, ikisi de bitişi ve kartı görür, sunucu aramayı "tamamlandı" tutar, medya sunucusu
  odayı arama sırasında taşır ve sonrasında taşımaz. **İlk gerçek arama üründe kusur bulmadı.** Vekilden geçen gerçek
  katılımın en uzun istek satırı ~3,5 kB'tır (sınır 8 kB): sınır yükseltilmez. Dalında web akışları medyayla iki kez
  (49/49) ve medyasız bir kez (48 ve bir atlanan) geçti, hiçbir medya süreci kalmadı; istemci zinciri ve bütün .NET
  takımları geçti. Birleşik ağaçta sunucu uyarısız derlenir; biçim, tür ve lint geçer; lider ilk gerçek aramayı
  birleşik ağaçta kendisi koşturdu (12,7 sn; süreç kalmadı). Okuyucunun beş bulgusundan dördü düzeltildi. *Liderin
  kararları:* (1) ürünün `media-node set-key` komutu yükseltilmiş yönetici ister ve bu makinenin oturumu yükseltilmiş
  **değildir** (ortak talimatın cümlesi yanlıştı; düzeltildi); sınama düğümünün, aynı işleyiciyi yetki denetimi
  olmadan çalıştıran fiili kabul edildi; yükseltilmiş koşucuda düzenek ürünün kendi komutunu kullanır ve hangisinin
  koştuğunu yazar (`m5-ci-media`). (2) Liderin `main` doğrulaması bundan sonra web akışlarını gerçek medyayla
  koşturur. *İzlenen:* yazarın ilk tam koşusu, oturumu kapatılırken süreçlerin başlayamamasıyla öldü
  (`0xC0000142`); düzeltme turunun üç tam koşusunda ve tek akış koşularında görülmedi. *Sonraki paketlere:* medya
  isteyen akış `person(n, {node: 'media'})` der; kabuğun WebView2'si loopback adaylarına izin veren anahtarı ister;
  çalan arama kamera kapalı katılır; LiveKit'in kendi günlüğü oda hizmeti çağrılarında API anahtarının adını (gizini
  değil) yazar ve koşunun klasöründe kalır.
- **`m5-e2e-calls` ve `m5-e2e-meetings` başladı (2026-12-15, `5c566d6e`).** Gerçek medyalı akışlar iki pakete
  bölündü (çıkış ölçütlerinin 5. ve 11. satırı): aramalar (zilin bitiş biçimleri, grup araması, arama içi denetimler,
  ikinci sekme, arama ortasında medya sunucusunun yeniden başlaması ve P46'nın iki açık noktası, RED, bant ve kart
  gerçek tarayıcıda) ve toplantılar (bağlantı, ekran paylaşımı, sunucunun denetimleri, webinar, çok kişi, teklifin
  uzunluğu). İkisi de akışın dürüstçe geçmesi için gereken ürün kusurunu kendi commit'inde onarır ve raporunun başına
  yazar. Kişi numaraları ve düzenek yardımcıları paket başına ayrıdır.
- **`m5-admin-media` birleşti (2026-12-15): yönetici M5'i görür.** Üç ekran ve arkalarındaki üç sunucu yanıtı (bu
  yanıtlar hâlâ 501 dönen iskeletlerdi; görev dosyası "yanıtlıyor" diyordu, yanlıştı: paket yazdı). *Süren aramalar:*
  çalan ve canlı her arama, en yeni önce, sayfalı; türü, durumu, ne zamandır, kişiler adlarıyla (durum ve rol),
  konuşma ya da "bağlantılı toplantı", medya düğümü; bu sunucunun yapılandırmasında olmayan düğümdeki arama öyle
  işaretlenir (P45'ten sonra böyle bir aramanın göründüğü tek yer). *Medya düğümleri:* yapılandırılmış her düğüm, bu
  sunucunun son yoklamasına göre (ekran bunu bir cümleyle söyler); hiç yoklanmamış ya da son yoklaması başarısız düğüm
  sağlıklı gösterilmez. *Push:* kapalıyken tek cümle; açıkken doğrudan mı aktarıcıyla mı, cihaz ve abonelik sayısı.
  İş listesi arama işlerinin ve push kuralının sürekli satırlarını "sürekli" diye işaretler. *Artıklar:* sekmedeki
  çıkış bekleyen toplantı bağlantısını siler (P43 h; P47 c); kişinin "aramam nerede" isteğiyle taşınan arama günlüğe
  yazılır (yeni olay 5020) ve sayılır. Paketin ucunda bütün .NET takımları, istemci zinciri ve 48 web akışı geçti.
  Birleşik ağaçta derleme uyarısız; yönetim, arama, sözleşme ve açılış testleri (473), kilit testleri ve bütün birim
  testleri (985) geçti; üretim farksız; boyutlar (ilk yük 243,76 / 250 kB; yönetim parçası 46,07 kB), biçim, tür,
  lint ve istemci testleri geçti. Okuyucunun dört bulgusundan biri düzeltildi; üçü P47'dir.
- **`main` doğrulandı ve gönderildi (2026-12-15 03:28Z, `de704b4f`).** Gerçek medya düzeneği ve yönetici
  ekranlarıyla: .NET 2.397 test ve 21 atlanan (sözleşme 173, bütünleştirme 1.052, arama 103, birim 985, yük araçları
  84); istemci denetimleri; **web 49 akış, ilk kez gerçek medyayla** (ilk gerçek arama tam koşunun içinde de geçti;
  medya süreci kalmadı); ilk yük 243,76 / 250 kB; kabuk 90 ve 90 test. Kalan yok; tarama temiz. CI'da medya akışı
  atlanır (koşucuda ikili yok): `m5-ci-media`'nın işi.
- **`m5-admin-followups` birleşti (2026-12-15): P47 a ve b kuruldu.** *Push kuralının işi tek satırdır:* yenileme
  ve el değiştirme aynı satırı imleciyle yeniden zamanlar; bin yenileme ve bir el değiştirme aynı kimlikli tek satır
  bırakır (önce: push açıkken günde ~2.880 tamamlanmış satır). P39 a'nın kurduğu her şey durur (el değiştirme
  testleri artık işçinin kendi yenilemesinden geçer; eski yenilemeyle beşi de düşer); eski satırı tamamlamakla yenisini
  eklemek arasındaki, başka düğümün boş bir iş başlatıp imleci yitirebildiği aralık kapandı. Kuralın boş dakikası
  biraz ucuzladı (iki `api` düğümünde 108 → 104 ifade, 457 → 437 okuma; paylaşılan makine, tanılama). *Yöneticinin
  yanıtlarında iki alan:* canlı arama listesinde çıkarılan kişinin satırında çıkaran (yöneticinin kendi katılımcı
  kaydında; kullanıcıya dönen ortak kayıt değişmedi) ve medya düğümünde sağlıksızlığın nedeni (son yoklamanın kapalı
  kümesi: ulaşılamıyor, anahtar reddedildi, anahtar yok, sunucu hatası, LiveKit değil); ekranlar çıkaranı adıyla,
  nedeni iki dilde birer cümleyle gösterir. OpenAPI belgesi ve üretilen tipler güncellendi; kilit dalın son
  commit'idir ve yalnız kilidi taşır. Push açıkken kapatılırsa bekleyen tek satır push yeniden açılana dek kalır: iş
  listesinin ipucu ve işletim belgesi söyler (push'u kapalı düğüme ifade eklenmedi: K4). Paketin ucunda bütün .NET
  takımları geçti; birleşik ağaçta derleme uyarısız; yönetim, push, iş ve sözleşme testleri (398), kilit testleri ve
  bütün birim testleri (985) geçti; üretim farksız; istemci zincirinin tamamı geçti (ilk yük 243,76 / 250 kB).
  Okuyucunun iki bulgusundan biri düzeltildi; öteki metin olarak kaldı. *İzlenen:* içerik ucunun "biten oturum 401
  alır" testi hedefli bir koşuda bir kez 200 gördü (paketin dokunmadığı kod; tek başına ve tam koşuda geçti);
  yinelenirse oturum iptalinin ne kadar çabuk görüldüğüne bakılır.
- **`de704b4f` gönderiminin CI'ı kırmızı bitti; yeniden koşulan iş de (2026-12-15).** Masaüstü iş akışı, istemciler,
  web akışları ve kurulum betikleri yeşil; sunucu işinde iki koşuda da aynı tek test:
  `CallNodeTests.A_call_started_while_the_mesh_link_was_down_…`, olumsuz doğrulamasında (bağlantı kopukken öteki
  düğümdeki kişiye zil gelmemeliydi; arama başladıktan ~0,9 sn sonra gelmiş). Bu makinede her koşuda geçiyor. Liderin
  okuması (doğrulanmadı): zili bağlantı dışında bir yol ulaştırdı (bağlantı olayından sonra SQL'den okuyan onarım, ya da
  bölünme altında yeniden kurulan bağlantı, ya da arama işinin yeniden duyurusu); bu ürünün tasarımıdır ve testin
  beklediği sessizlik söz verilmiş bir şey değildir. `m5-node-tests-race` nedeni gösterir ve kaynağında onarır, sonra
  **iki ve daha çok düğümlü bütün testleri koşucuya benzer koşullarda otuzar kez koşturup** düşen her birini onarır ve
  liderin gönderimden önce koşturacağı kalıcı bir denetim bırakır. O birleşip doğrulanana dek gönderim yok.
- **`m5-e2e-meetings` birleşti (2026-12-15): toplantıların gerçek medyalı akışları ve buldukları.** Altı akış ve
  bilinen bir kusuru sabitleyen bir akış: bağlantıyla toplantı (gizli parça hiçbir istek satırında, yuva adresinde,
  konsol satırında, geçmiş kaydında yok), ekran paylaşımı (akışın kendi sekmesi; büyük karoda kendi boyutunda
  çözülür, ikinci paylaşım reddedilir, tarayıcının "durdur"u, yeniden paylaşım), paylaşan kişinin sinyalinde kısa
  kesinti (kitaplık kaldığı yerden sürdürür), sunucunun denetimleri (susturulan gerçekten duyulmaz; çıkarılanın
  belirtecini medya sunucusunun kendisi reddeder), webinar (izleyicinin sahte yayını medya sunucusunca reddedilir; iki
  kez yükseltme ve geri alma gerçek yoldan), çok kişi (sekiz kişi, yedide dördü görünürde: yalnız görünenlerin
  görüntüsü alınır, herkes duyulur). Vekilden geçen en uzun istek satırı sekiz kişilik toplantıda ve paylaşım
  sürerken de ~3,5 kB'tır. **Düzeneğin medya sunucusu artık kurulumun kurallarını taşır** (belirteç iptali açık; odayı
  yalnız ürün kurar; kurulumun oda süreleri): önceden iptal kapalıydı ve çıkarılan kişinin belirtecini LiveKit kabul
  ediyor, onu ürünün ikinci kalkanı ~80 ms sonra düşürüyordu. Medya parçası ve medya düğümü artık onları başlatan
  sınama işçisinden uzun yaşar. **Üründe bulunan ve burada onarılmayan:** tam yeniden bağlanmanın koltuğu bitirmesi
  (P48; yalnız o adımda düşmesi beklenen bir akışla sabit) ve yardımcı sunucu yapılan kişinin bunu öğrenmemesi (P49).
  Sekiz kişi makinenin sınırı değildir (işlemci %8–45): kabul edildi; kapasite laboratuvarın ve gerçek donanımın
  sorusudur. Dalında istemci zinciri ve web akışları düzeltme turundan önce gerçek medyayla iki kez geçti; birleşik
  ağaçta biçim (bir akış yardımcısını lider biçimlendirdi), tür ve lint geçer; lider toplantı akışlarını ve ilk aramayı
  gerçek medyayla koşturdu: yedisi geçti, sabitlenen akış beklenen adımda düştü, medya süreci kalmadı. Okuyucunun
  dokuz bulgusundan altısı düzeltildi; üçü liderindir (P48, P49, sekiz kişi).
- **`m5-call-role-read` bitti ve birleştirilmedi (2026-12-15).** Kurduğu şey çalışıyordu (yeni yardımcı sunucu
  denetimlerini 0,3–0,5 sn'de görüyordu; gerçek medyayla akış üç kez geçti), ama okuyucu kuralın dayandığı varsayımın
  yanlış olduğunu gösterdi: P50. Dalı yereldedir ve `m5-call-role-signal`'in tabanıdır.
- **`m5-shell-scenarios` birleşti (2026-12-15): kabuk gerçek bir aramanın tarafı.** Masaüstü düzeneğinde, web
  düzeneğinin gerçek medya sunucusuna karşı altı senaryo (sınama derlemesi; pencere gizli, ses kapalı, sahte
  aygıtlar): kabuk ile tarayıcı arasında iki yönde arama (pencere tepsideyken zil kabuğun kayıtlı bildirim dikişinden
  çalar, yanıt ikinci başlatmadır; iki taraf ötekinin görüntüsünü ve sesini çözer; süre sayar; ikisi de bitişi ve
  kartı görür); pencere simge durumunda ve tepsideyken arama (öteki taraf kabuğu tam hızda çözmeyi sürdürür, ses iki
  yönde kesintisiz; pencere dönünce görüntü ~1,4 sn'de gelir); gerçek arama sürerken tepsiden çıkış (bir kez sorar;
  ayrılma isteğini sunucu süreç çıkmadan yanıtlar: koltuk "ayrıldı"dır, "kayıp" değil; öteki taraf bitişi ~0,5 sn'de
  görür); güncellemenin gerçek aramayı beklemesi; arama sırasında ikinci başlatma ve bağlantı (hiçbir şey bozulmaz);
  pencere gerçekten öndeyken sayfada yanıtlanan zil (yalnız koşucuda; henüz hiç koşmadı). **Kabukta gerçek aramada
  kusur bulunmadı.** Kabuk arama sırasında sayfasını kendiliğinden hiç yenilemez (kod okuması). Bulunanlar ve
  kararlar P51'dedir. Öldürülen koşunun ardından bir bekçi temizler ve yalnız koşunun kendi klasörünü taşıyan
  süreçleri durdurur. Ön çalışmanın ekran seçicisi araması genişletildi (yalnız kod ve sözdizimi: seçici bu makinede
  açılmaz). Masaüstü iş akışına, koşucuda medya sunucusu yokken tek satırla atlanan bir adım eklendi. Dalında
  senaryolar art arda üç kez geçti ve öldürme sınaması geride bir şey bırakmadı; birleşik ağaçta biçim, tür ve lint
  geçer; lider sınama derlemesini yapıp senaryoları bir kez koşturdu: beşi geçti (yenileme, bilinen kusur
  sabitlenmiş olarak), biri tasarlandığı gibi atlandı, süreç kalmadı. Okuyucunun sekiz bulgusundan yedisi düzeltildi;
  biri liderindir (P51 a).
- **`m5-e2e-calls` birleşti (2026-12-15): aramaların gerçek medyalı akışları ve üründe onardığı dört kusur.** Dokuz
  akış: zilin bitiş yolları, başka cihazda yanıtlanan zil, grup araması (banttan katılma dahil), arama içinde
  (mikrofon, kamera, aygıt değiştirme, yenileme, kapanan sekme), arama sürerken ikinci sekme, medya sunucusunun bire
  bir aramada, biri dönmeyen grup aramasında ve kimsenin dönmediği aramada yeniden başlaması, bant ve liste. **Üründe
  bulunan ve onarılan** (her biri kendi commit'inde, testiyle): grup başlığı derlenmiş uygulamada "ara"yı hiç
  sunmuyordu (React derleyicisi yüzeylerin okumalarını ezberliyordu; yüzeyler artık derlenmez); sayfa yenilemesi bire
  bir aramayı iki taraf için bitiriyordu (sayfa giderken medya sunucusuna "ayrıldım" demez; yenilenen sekme koltuğunu
  geri alır); arama başlayınca listenin son satırları ~10 piksel oynuyordu; medya sunucusu yeniden başlayınca kurulan
  oda ürünün yargısından önce kapanıp aramayı "başarısız" bitiriyordu (P46 a). Kararlar P52'dedir. Düzeneğin medya
  sunucusu kurulumun oda kurallarını taşır; toplantı akışlarıyla birlikte düzenek 131 kişi eker ve takımda 65 akış
  vardır. *Birleştirmede lider:* toplantı paketiyle beş metin çakışmasını çözdü; düzeneğin medya düğümünde Windows
  oturum açmasını kapattı (P51 a); masaüstü düzeneğinin yenileme adımını yeni davranışa uydurdu (kusur artık
  varsayılan olarak sabitlenmez; dönen sayfada kişi kamerayı yeniden açar). Dalında bütün .NET takımları geçti ve web
  akışları son ağaçta gerçek medyayla art arda iki kez geçti (58 / 58); birleşik ağaçta sunucu uyarısız derlenir,
  medya ve arama testleri (81) ile bütün birim testleri (985) geçer, üretim farksızdır, istemci zincirinin tamamı
  geçer (ilk yük 243,76 / 250 kB; aramaların boşta parçası 24,29 / 25; arama penceresi 18,39 / 20) ve kabuğun gerçek
  arama senaryoları, yenilenen sayfa aramaya dönerek geçer. Okuyucunun yedi bulgusundan beşi düzeltildi; ikisi
  liderindir (P52 a, e).
- **`main` doğrulandı; gönderilmedi (2026-12-15 06:45Z, `edcc2e01`).** Yönetici ekleri, toplantı ve arama akışları,
  kabuk senaryoları birlikte: .NET 2.402 test ve 21 atlanan (sözleşme 173, bütünleştirme 1.057, arama 103, birim 985,
  yük araçları 84); istemci denetimleri; **web 65 akış gerçek medyayla, 13,8 dk** (sabitlenen akış beklenen yerde
  düştü); ilk yük 243,76 / 250 kB; kabuk 90 ve 90 test. Kalan yok. Gönderim, `de704b4f`'in CI'ını kırmızı bitiren
  iki düğümlü testin onarımını (`m5-node-tests-race`) bekliyor: o test koşucuda iki koşuda iki kez düştü ve
  gönderilen her commit sahibe bir kırmızı ileti daha gönderirdi. Bu doğrulamadan sonra başlatılanlar (tabanları bu
  commit): `m5-calls-media-gone` (P48 ve P52 a, b), `m5-ci-media`, `m5-web-test-compiler` (P52 f).
- **İş beş gün durdu ve 2026-12-20'de kaldığı yerden sürüyor.** 2026-12-15 07:10Z dolayında hesabın kullanım sınırı
  doldu ve çalışan altı paketin altısı da kesildi (`m5-node-tests-race`, `m5-calls-media-gone`,
  `m5-web-test-compiler` ve `m5-shell-crash-reload` (P51 d; aynı sabah başlamıştı) yazılırken; `m5-ci-media` ve
  `m5-call-role-signal` yazılıp incelendikten sonra, düzeltme turunda). Ardından geliştirme makinesi yeniden başladı ve
  geçici klasör boşaldı: liderin ve paketlerin ham dosyaları (paket betiği, ortak talimat, görevler, sonuç dosyaları,
  doğrulanmış medya sunucusu dosyası) gitti; depo, çalışma kopyaları ve ajanların kayıtları sağlam kaldı. Her paketin
  işi dalında commit'liydi. *Yapılan:* liderin araçları oturum kaydından geri çıkarılıp çalışma kopyalarının yanındaki
  kalıcı bir klasöre kuruldu (geçici klasöre bir daha kalıcı bir şey konmaz); kesilen her ajanın son notları kaydından
  alınıp devralana verildi; medya sunucusu dosyası sahibin onayıyla aynı sabit sürümden yeniden indirildi (arşivin ve
  ikilinin özetleri öncekilerle aynı); kesilen bir koşunun bıraktığı tek LocalDB örneği silindi. Dört paketi birer
  mühendis devralıp bitiriyor (sonra inceleme ve düzeltme turu); iki paketin düzeltme turu, liderin P53 ve P54
  kararlarıyla yeniden koşuyor. `main` hâlâ `ebbcdb6e`'dir (2026-12-15'te doğrulandı) ve gönderilmedi; `origin`'in
  CI'ı aynı tek testte kırmızıdır.
- **`m5-ci-media` ve `m5-shell-crash-reload` `main`'de (2026-12-20; `6807d485`, `ab4cf108`).** İkisi de
  kesildikleri yerden bitirildi. *CI'da gerçek medya:* yeni bir iş, medya isteyen web akışlarını (65'in 17'si)
  kurulum gibi yapılandırılmış bir düğüme ve arkasındaki sabit sürümlü LiveKit'e karşı koşturur; masaüstü iş akışının
  gerçek arama adımı aynı ikiliyi indirip kabuğun gerçek arama senaryolarını koşturur. İkili resmî sürümden,
  düzeneğin kendi betiğiyle gelir ve açılmadan önce özeti denetlenir. **İkisi de henüz sayılmaz:** koşucuda bir kez
  yeşil görülene kadar hataları iş listesinde ve günlükte görünür, koşunun sonucunu değiştirmez; birer satır
  silinince sayılırlar. Bütün akışların koştuğu iş, medya sunucusu yok diye atlanan bir sınama medya dosyalarının
  dışındaysa düşer (hiçbir medya akışı iki işin de dışında kalamaz). Hatadan sonra medya günlüklerinin süzülmüş
  son satırları yazdırılır (yüklenmez), adım süre sınırında öldürülse de. İnceleme: beş bulgu, hepsi düzeltildi
  (ikisi P54 ile). Dalında bütün istemci zinciri, medyasız tam koşu (48 geçti, 17 atlandı) ve gerçek sunucuyla medya
  akışları (17 akış, 9 dk) geçti. *Çöken sayfa:* sayfanın işleyicisi çıkınca kabuk sayfayı 0,1–0,2 sn'de yeniden
  yükler; tarayıcı süreci çıkınca pencereyi açılıştaki gibi yeniden kurar (0,3–1,3 sn). Bir dakikada ikinci çöküşte
  3 sn bekler, üçüncüde kendi sayfasında "yeniden dene" düğmesiyle durur. Çıkış sırasında yeniden yüklemez;
  güncelleme devrinde bekler. Ölen sayfanın zili, araması ve "elimde iş var"ı unutulur. İki senaryo: `crash-reload`
  (düğümsüz) ve `call-crash` (gerçek medya). İnceleme: beş bulgu, dördü düzeltildi, biri liderin (P55); düzeltme
  turunun bulduğu açık soru P56. Birleştirmede lider: iş akışındaki çakışma; `crash-reload` koşucuda yeşil
  görülene kadar sayılmayan kendi adımında. Birleşik ağaçta: Rust denetimleri iki kipte (96'şar sınama), biçim, tip,
  lint ve `crash-reload` geçti. `call-update` dalında iki kez düştü: nedeni makinenin kullanılıyor olmasıdır
  (görünür pencereyle güncelleme 10 dk girdisizlik bekler), kod değişmedi; koşucuda koşar.
- **Geliştirme makinesinde üç düzeltme (2026-12-20).** (1) Oturum yükseltilmiş çıktı (ortak talimat tersini
  söylüyordu): düzenek medya düğümünün anahtarını ilk kez ürünün kendi komutuyla koydu ve geçti. Kurallar değişmez;
  talimat düzeltildi. (2) Ürünün varsayılan veri klasöründe M4'ten kalma iki küçük günlük dosyası bulundu (veri
  klasörü verilmeden çalıştırılan iki geçiş komutu): silindi; talimat artık her `yanki.exe` çalıştırmasına kendi
  veri klasörünü şart koşuyor. (3) M0'daki LiveKit denemesinden kalan altı eski güvenlik duvarı kuralı, sahibin
  2026-12-14 izniyle, yedeklenip silindi ve sıfır kaldığı doğrulandı (oturum o gün yükseltilmiş değildi).
- **`m5-call-role-signal` `main`'de (2026-12-20; `9f091b65`): P50 ve P53 yapıldı.** Toplantıda yardımcı sunucu
  yapılan ya da bu rolü alınan kişi bunu kendi medya bağlantısından öğrenir: sunucu rol satırı yazıldıktan sonra
  kişinin medya sunucusundaki üst verisini yazar (değer her yazımda farklıdır: rolün adı, iki nokta, arama sürümü);
  sayfa canlı oturumda kendi üst verisinin her değişmesini "oku" sayar ve arama listesini bir kez okur. İpucu okuma
  başlatmaz; P49'un kuralı koddan çıktı. Sayfa ayrıca bağlanan her medya oturumundan sonra (ilki dahil) bir kez okur.
  İki okuma da ucuz olandır (kişinin kendi koltuğu ve rolüyle arama listesi; katılımcı listesi yok); çekirdeğin
  arama girişine bunun için tek bir yeni yöntem eklendi. Medya düğümü yeniden başlayınca katılımcı başına bir ucuz
  okuma olur. *Ölçülen (gerçek medya sunucusu, art arda üç koşu):* yeni yardımcı sunucunun sayfası 81–111 ms'de
  bildirir, denetimler 122–173 ms'de görünür; kendisiyle ilgili bir şey değişmeyen kişinin sayfası başkalarının
  katılması, bir susturma ve bir çıkarma boyunca hiç okuma yapmaz. Dal, geri çekilen P49 paketinin commit'lerini de
  taşıdı (`wp/m5-call-role-read` silindi). İnceleme: altı bulgu, beşi düzeltildi (üçü P53 ile), boyutlar liderin.
  *Birleşik ağaçta:* sunucu uyarısız derlendi; birim (986), sözleşme kilidi, arama/medya/toplantı sınamaları (90)
  geçti; üretilen kodda fark yok; istemci zinciri ve gerçek sunucuyla 17 medya akışı (8,5 dk) geçti. Boyutlar:
  aramaların boşta parçası 24,31 / 25 kB, **medya kitaplığı parçası 149,50 / 150 (dar: sonraki paketler buna
  bakar)**, arama penceresi 18,39 / 20, toplantı görünümleri 12,34 / 14, çekirdek 35,72 / 36, arama girişi
  6,46 / 7, ilk yükleme 243,75 / 250. *Sonraki UX listesine:* "artık yardımcı sunucu değilsiniz" bildirimi
  yaklaşık 1,4 sn'de çıkıyor ("yardımcı sunucu oldunuz" 0,1 sn); bildirimin kendi zamanlaması gibi görünüyor,
  işaretin değil. (*Düzeltme, 2026-12-25:* bildirim geç değildi (49 ms); geciken, toplantı sahibinin sayfasının kişi listesini
  yeniden okumadan önce beklediği 1 sn'ydi ve akış süreyi menü açılmadan başlatıyordu. `m5-call-return` onardı, P78.)
- **`m5-calls-media-gone` `main`'de (2026-12-20; `f2e1b3bb`): P48 ile P52 a ve b yapıldı.** Medyası giden kişi
  aramadan atılmaz: medya sunucusunun bildirdiği ayrılış ya da mutabakatın gördüğü yokluk koltuğu işaretler
  (`call_participants.media_gone_at`, ekleyen tek bir geçiş), aynı koltuğun yeni medya oturumu işareti kaldırır,
  45 sn işaretli kalan koltuğu mutabakatın son adımı "ayrıldı" bulur (işaretten 45–75 sn sonra; kendi zamanlayıcısı
  ve indeksi yok; medya düğümü ne durumda olursa olsun SQL'den yargılar). P46 aynı sayıyı ve aynı düzeneği kullanır
  (yer değişince her koltuk işaretlenir). Herkesin medyası gidip kimse dönmezse arama "başarısız" değil "tamamlandı"
  biter. Sayfa giderken bunu yeniden söyler; yenilenen sayfa koltuğunu kendiliğinden geri alır, mikrofonu
  giderkenki gibidir, kamerası kapalıdır; bire bir aramada kalan kişi "bağlantısı koptu" cümlesini görür ve
  kapatabilir; arayanın bağlantısı çalarken giderse yanıtlayan bunu hemen okur. *Ölçülen (gerçek LiveKit 1.14.0,
  web düzeneği):* kısa kesintide kitaplık oturumunu sürdürür, sunucuda hiçbir şey değişmez; tam yeniden bağlanmada
  arama sürer, bağlantı dönünce medya iki yönde 7,9–27,2 sn'de akar ve paylaşım 17–21 sn'de yeniden çözülür (E2b
  artık bilinen kusur değil); yenilemede kabuğun koltuğu 0,63 sn'de geri gelir; sekme kapanınca öteki kişi 27–34
  ms'de öğrenir ve arama 55–56 sn sonra tamamlanır; sessizce kopan dönmezse LiveKit oturumu ~20 sn'de kapatır ve
  sunucu aramayı ondan 64–70 sn sonra bitirir. Dondurulmuş hiçbir akış eski kuralı söylemiyordu: akış değişmedi,
  kilit commit'i yok. Başvuru sunucusu kuralı izler. Yeni günlük olayları 5119 (koltuk süreyle bitti), 5120
  (bitirilemedi) ve 5121 (mutabakatın düğümlerle karşılaştırması payını doldurdu); yeni sayaç eylemleri
  `media_gone` ve `nodes_share_used`. Akış düzeneği 135 kişi tohumlar; yeni akış D10 iki sınamadır (dönen ve
  dönmeyen) ve 45 sn'yi LiveKit'in kendi günlük satırından iki yönde sınar. İnceleme: yedi bulgu. Dördü düzeltildi
  (mutabakatın düğüm adımı geçişin 25 sn'sinin 20'sinde durur ki yavaş bir medya düğümü koltukların yargılanmasını
  hiç engellemesin; D10'un alt sınırı; işletim tablosu; çalarken giden arayan), biri ölçümle reddedildi (P57 e),
  biri `m5-calls-peer-cut`'a gitti (P57 f), boyutlar liderin. Birleştirmede lider: kabuğun README'sindeki ve akış
  tablosundaki iki çakışma (çöken sayfanın cümlesi ile yenilemenin yeni metni; E3'ün rol bildirimli satırı ile
  E2b'nin onarılmış satırı). *Birleşik ağaçta:* sunucu uyarısız derlendi; birim (988), sözleşme kilidi,
  arama/medya/toplantı sınamaları (93) geçti; üretilen kodda fark yok; istemci zinciri geçti; gerçek sunucuyla 19 medya akışı (12,8 dk) geçti.
  Boyutlar: aramaların boşta parçası 24,32 / 25 kB, **medya kitaplığı parçası 149,51 / 150**, arama penceresi
  17,64 / 20, toplantı görünümleri 12,34 / 14, ilk yükleme 243,76 / 250. *Açık:* E3'ün "çıkarıldınız" cümlesini
  sayfa genelinde arayan satırı duyurucunun yedi saniyelik kopyasıyla çakışıp ara sıra düşüyor (akışın kusuru;
  `m5-calls-peer-cut` onarır); kabuğun `call-crash` senaryosunun süreleri P48'den önce ölçülmüştü, yeniden ölçülür.
- **`m5-web-test-compiler` `main`'de (2026-12-20; `5b38c583`): P52 f yapıldı.** Web uygulamasının ve kanca
  paketinin bileşen testleri React derleyicisini derlemenin aldığı dosyadan alır; iki nöbetçi ikisinin ayrışmasını
  yakalar (derleyici testlerde kapatılırsa biri, derleme yapılandırması ortak eklentiyi taşımıyorsa öteki düşer).
  Derlenmiş uygulamada iki kusur bulundu ve onarıldı: yeni sohbet sayfasındaki "Toplantı başlat", sayfa bağlantının
  karşılamasından önce açıldıysa hiç gelmiyordu; gece açık kalan konuşmada "Bugün" başlığı dünün mesajlarının üstünde
  kalıyordu (ikisi de artık abonelikle izler; ikincisinin testi onarımsız düşer). Derleyicinin değişen bir durumu
  düz okumayla önbelleğe aldığı öteki her yer derlenmiş çıktıdan okundu ve zararsız bulundu. Düzenekler kendi
  ağaçlarının derlemesini sunar ve hangisini sunduklarını yazar (P52 f'nin tuzağı kapandı). Akışlar: A18 yuvayı
  bekler, A16 derlemeyi değiştirmeden önce sekmelerini kapatır (yeniden deneme yok), "sağır" kişi düğümün HTTP
  yanıtlarını da yitirir. Testlerin bedeli: web 18,9 → 27,1 sn, kancalar 4,5 → 6,3 sn. İnceleme: beş bulgu, dördü
  düzeltildi, B13 liderin (P58 d). *Birleşik ağaçta:* sunucu uyarısız derlendi; istemci zinciri geçti; gerçek medya
  sunucusuyla **67 web akışının 67'si** geçti (16,0 dk). İlk yükleme 243,69 / 250 kB. *Açık:* çekirdeğin yakınsama
  özellik testi bütün zincirin yükü altında bir kez 30 sn'de zaman aşımına uğradı (tek başına 3,3 sn; çekirdek bu
  pakette değişmedi).
- **`m5-node-tests-race` `main`'de (2026-12-20; `76d7c553`): CI'ı kıran iki düğümlü test onarıldı.** Koşucuda
  karşı tarafı çaldıran şey ürünün kusuru değildi: öteki düğümün kendi arama işlerinin çalma geçişi (yeniden duyuru),
  küme bağlantısına gerek duymadan kendi bağlantılarına gönderir; test, ürünün söz vermediği bir sessizliği
  bekliyordu. Yazar bunu taban ağaçta zorlayarak gösterdi (aynı ipucu, aynı an). Test artık o geçişi tutar ve iki
  onarım geçişini bekler. Avın bulduğu öteki testler de nedeninde onarıldı (arama yedeklemesi testleri, yükleme test
  düzeneği, küme testlerinin pencereleri, üç düğümlü ısınmanın üç bağlantıyı da beklemesi, yanıtı düşürülen isteğin
  istemcinin yaptığı gibi yeniden gönderilmesi); hiçbir bekleme uzatılmadı, soğuk ilk isteğe beş saniyelik ayrı bir
  sınır kondu. **Kalıcı denetim:** `server/tests/Repeat-MultiNodeTests.ps1` (57 test, en çok dört işçi, her tur tek
  işlemcide ve en düşük öncelikte; çalışma zamanına koşucunun dört işlemcisi söylenir) dal ucunda 30 turda 1.710
  koşuda sıfır hata verdi (51 dk); bağımsız okuyucunun 10 turu da temizdi. Liderin gönderim öncesi düzenine girer
  (çok düğümlü testlere dokunan birleştirmelerden sonra). İnceleme: beş bulgu, ikisi düzeltildi, biri rapor
  düzeltmesi, ikisi liderin (P58 c ve h). *Birleşik ağaçta:* sunucu uyarısız derlendi; birim testleri ve onarılan
  test sınıfları geçti.
- **`m5-pilot-guide` `main`'de (2026-12-20; `c0c04c36`).** `docs/pilot.md` M5'in kılavuzudur: medya düğümünün
  kurulumu ve `doctor` satırları (3.7), TURN/TLS adımları (3.8), kişi başına masaüstü kurulumu (4.1), katılımcılara
  gönderilecek arama metni (5), aramalar için sabah okuması ve kötü bir aramada toplanacaklar (6.5, 6.6), pilotun
  göstermesi istenenlerin çizelgesi (6.7); yükseltme, yedek, kaldırma ve betikli biçim bölümleri aramaları kapsar.
  0. bölüm bugünün açıklarını sayar (push kapalı; kısıtlı ağ; bir sunucunun kapasitesi bilinmiyor, pilot küçük kalır:
  en çok yirmi kişi önerilir; kimsenin henüz görmediği davranışlar; sessiz kesintide geç gelen not; çöken sayfa
  aramaya dönmez). 1. bölüm sahibe beş karar koyar. İşletim belgesinde iki düzeltme (dördüncü masaüstü ilkesi; çöken
  sayfa paragrafı). Hiçbir şey koşturulmadı; kılavuzun adını andığı her komut betiğin kendi parametrelerine, her
  işaret hedef bölümüne karşı denetlendi. İnceleme: yedi bulgu, altısı düzeltildi, kısıtlı ağın seçimi liderin
  (P58 a: öneri kılavuza birleştirmede yazıldı). *Sahibe açık:* pilotun yeri, kişileri ve tarihi; medya düğümünün
  yeri; kısıtlı ağ; kendi kuran katılımcılar; bakım penceresi; güncelleme anahtarı; BT'nin Edge ilkeleri.
- **`m5-shell-crash-p48` `main`'de (2026-12-20; `9a2bcc4e`): çöken sayfa senaryosu P48'le ölçüldü.** `call-crash`
  artık kuralın sonunu görür ve sınar: medya sunucusunun ölü oturumu kapattığı anı LiveKit'in kendi günlük
  satırından alır (D10 gibi), koltuğun bildirimden 45 sn önce bitmediğini ve en geç 127 sn'de bittiğini (süre, bir
  geçişin kaçırması, geçiş aralığı ve yargılayan geçiş), bire bir aramanın "tamamlandı" bittiğini, toplantının
  sürdüğünü ve geri gelen sayfanın kendiliğinden katılmadığını (P55) doğrular. *Ölçülen (dört koşu, gerçek LiveKit
  1.14.0):* sayfa 1,0–1,4 sn'de geri gelir, bant 1,1–1,5 sn'de "Buraya taşı"yı önerir; medya sunucusu ölü oturumu
  20,5–22,3 sn'de kapatır ve **öteki kişi "bağlantısı koptu"yu bundan 0,2–0,5 sn sonra okur**; sunucu bire bir
  aramayı bildirimden 61,0–64,2 sn sonra bitirir (çöküşten 83–85 sn); toplantıda koltuk bildirimden 65,8–66,2 sn
  sonra "ayrıldı" olur ve toplantı sürer. Kabuğun README'si ve işletim belgesi bu sayıları taşır; "karar bekliyor"
  kalktı. `m5-calls-peer-cut` için: çöken sayfada not geç kalmıyor (P57 f'nin 20–30 sn'si akışın kesme biçiminde
  görülmüştü); ayrım o paketin işidir. Senaryo koşu başına yaklaşık yarım dakika uzadı; iş akışının 25 dakikalık
  sınırı değişmedi. İnceleme: üç bulgu, üçü düzeltildi. *Birleşik ağaçta:* kabuk paketinin biçim, tip ve lint denetimleri geçti; `call-crash` gerçek medya sunucusuyla geçti (182,5 sn; düzenek web uygulamasını birleşik ağaçtan derlediğini yazdı).
- **`m5-ops-line12` `main`'de (2026-12-20; `698b0401`): 12. satırın her konusu işletim belgesinde.** Yeni 22. bölüm
  (aramalar için tarayıcı, Windows ve ağ ayarları) satırın her konusunu bölümüne bağlayan bir çizelgeyle açılır ve
  eksik üç konuyu yazar: Edge'in uyuyan sekmesinin zile ve süren aramaya ettiği ve BT'nin ürünün adresini muaf tuttuğu
  ilke; tarayıcı zilin sesini engellediğinde sayfanın yaptığı ve sese izin veren ilke (masaüstü uygulaması buna gerek
  duymaz); tarayıcıdaki kamera ve mikrofon izni; ses için DSCP önerisi (yöneticinin QoS ilkesidir; ürün ve medya
  sunucusu işaretleme yapmaz; hiçbiri ölçülmedi). Her ilke adı satıcının kendi sayfasında denetlendi; doğrulanmayan
  her şey öyle yazıldı ve kimin göreceği söylendi (laboratuvar, pilot). 18. bölümün "anahtar değişimi karar bekliyor"
  cümlesi kuralla değişti (P59). Yalnız belge; hiçbir şey koşturulmadı. İnceleme: dört bulgu, dördü düzeltildi.
  *Sonraki pakete:* laboratuvar paketi kabul betiğinin kapı aralığını okumasını değiştirince 4.2'deki cümle de değişir.
- **Bir birim testi kendisiyle yarışıyordu (2026-12-20; `4bd6b9be`).** Liderin `main` doğrulamasında, makine yük
  altındayken, toplantıda rol değişikliğinin yalnız kişisine söylendiğini sınayan ipucu testi bir kez zaman aşımına
  uğradı. Üründe kusur yok: test, bir ayrılışın ipucunu beklemeden sonraki adımın sayımını okuyor ve tam eşitlik
  bekliyordu; yazıcı iki ipucunu iki yoklama arasında gönderince sayı beklenen değerin üstünden geçiyordu. Onarım
  nedeninde: her adım kendi ipucunu bekler ve kendi sırasındaki ipucunu okur (ayrılışın ipucu da artık sınanıyor);
  hiçbir bekleme uzatılmadı. Tek işlemciye ve en düşük önceliğe bağlanınca test onarımdan önce 40 turun tamamında düştü, onarımdan sonra 60 turun hiçbirinde düşmedi; birim testleri geçti (988). Tek bir Opus ajanı yazdı, farkı lider okudu (paket değil).
- **`m5-calls-peer-cut` `main`'de (2026-12-20; `1b20b351`): P57 f kapandı (P61).** Ürün kodu değişmedi. Akış
  düzeneğinde kesilebilen her misafir ve kişi kendi tarayıcı sürecinde açılır (kesmenin kendisi aynıdır: HTTP eskisi
  gibi düşer); D10 iki sınamasında da kalan kişinin medya sunucusunun kapanışından en geç 2 sn sonra haber aldığını
  (sayfa 0,1 sn'de bir okunur, LiveKit'in kendi günlük satırıyla karşılaştırılır) ve arama boyunca tek medya oturumu
  olduğunu sınar; E3 ile C1'in "çıkış" cümleleri duyurucunun kopyasına değil notun kendisine bakar (akışın ara sıra
  düşmesi kapandı). *Ölçülen (D10, her sınama beş koşu, gerçek LiveKit 1.14.0):* kalan kişi kapanıştan 24–104 ms
  sonra haber alır (kesintiden 20,3–22,2 sn sonra); her koşuda tek oturum; bağlantı dönünce medya iki yönde
  8,9–21,1 sn'de akar; dönmezse arama kapanıştan 60,1–65,1 sn sonra biter. Grup aramasında da aynı: paylaşılan
  tarayıcıda ötekilerin ikisi de duraklıyordu, kendi sürecinde ikisi de aynı milisaniyede haber aldı. İnceleme: üç
  bulgu, ikisi düzeltildi (kesilebilen kişiler de kendi sürecinde; kurulumu yarıda kalan tarayıcı kapanır), pilot
  kılavuzunun düzeltmesi liderin. *Birleşik ağaçta:* sunucu uyarısız derlendi; istemci zinciri geçti; gerçek medya sunucusuyla 67 web akışının hepsi geçti (15,1 dk).
- **`main` doğrulandı (2026-12-20).** Bütün .NET takımları tek koşuda geçti (4bd6b9be üzerinde: sözleşme 173, bütünleştirme 1.061, arama 103, birim 988, yük araçları 84; 2.409 test, sıfır hata). İstemci zinciri ve gerçek medya sunucusuyla 67 web akışı son birleştirmenin ağacında geçti (1b20b351). Kabuğun Rust denetimleri geçti (biçim, clippy, test özelliğiyle ve onsuz 96 test). Gönderim öncesi tarama temiz. İlk tam doğrulama koşusu yukarıdaki birim testinde durmuştu; onarımdan sonra kalan takımlar ayrı koşularla tamamlandı.
- **Gönderildi ve koşucular dört test kusuru gösterdi (2026-12-20; `00a550d9`, onarım `806b8841`).** Ürün kusuru
  yok. CI'ı kıran: yavaş koşucuda tembel yüklenen parçanın ilk derlemesini bir saniye bekleyen bir web birim testi
  (aynı türden beş test daha bulundu; hepsi parçayı önce yükler). Masaüstünün ilk senaryosu bir kez açılışı 30 sn'de
  göremedi, yeniden koşuda geçti; nedeni gösterilemedi, bekleme uzatılmadı, zaman aşımına uğrayan her kabuk beklemesi
  artık kabuğun son günlük satırlarını yazar. Sayılmayan adımlarda: UTC koşucuda LiveKit günlük saatini `Z` ile
  yazar ve iki okuyucu onu tanımıyordu (D10, `call-crash`; tek ortak okuyucu, testiyle); İngilizce arayüzde "Call"
  düğmesi "Call back"le karışıyordu (tam adla eşleme). Çöken sayfa adımı koşucuda iki kez yeşil görüldü ve artık
  sayılır. İki bağımlılık uyarısı (vite, semver) bizi etkilemiyordu; yine de yamalı sürümlere geçildi
  (`m5-deps-alerts`). Tek Opus ajanı yazdı, farkı lider okudu (P62).
- **İlk ölçüm paketi birleşti (2026-12-20; `b21af5a1`).** Tek makinede, sahte aygıtlarla: 1:1 kurulumun p95'i
  web–web'de 507 ms, kabuk ararken 479 ms; art arda yüz arama web–web'de hatasız, her bitişte sunucu, veritabanı ve
  LiveKit boş; 25 kişilik toplantıda ızgara 16 kutu, kabuğun belleği en çok 234,8 MB (donanım çizimi) ve 193,2 MB
  (yazılım çizimi), T9'un sınırı 16'da kalır. Kabuk yanıtlarken geçerli koşu yok (P63 a). Kayıt:
  `docs/m5-measurements.md` bölüm 4–7. Ayrıca: masaüstünün gerçek arama adımı koşucuda bir yeşilden sonra bir kez
  düştü (arama kartı 60 sn'de görünmedi; yeniden koşuda geçti). Adım yeniden sayılmıyor; kural artık art arda üç yeşil
  koşudur; nedeni `m5-call-card-late` arar.
- **İki ürün kusuru, iki araştırma (2026-12-21).** `ec2f9dee`'nin CI'ında medya akışları bir kez düştü:
  `calls-group` akışı kartı bitişten hemen sonra tek kez okuyordu (yeniden koşuda yeşil; akış artık bekliyor,
  `ad9afa2f`). `m5-call-card-late` iki ürün kusuru buldu: konuşması açık ve bağlı bir sayfaya kartın canlı mesajı hiç
  ulaşmadı (yaklaşık 200 döngüde 1; 9–11 dk sonra göründü); adresle açılan konuşma, tam o anda gelen en yeni mesaj
  olmadan çizildi (90'da 6). Onarım paketleri: `m5-realtime-missed-message`, `m5-timeline-open-race`. Kamera
  araştırması nedeni bulamadı (P64 b); sürücü artık düşen döngünün aygıt olaylarını kaydediyor (`6eba026e`). Sonraki
  UX listesine: karşı taraf kapattıktan sonra arama düğmesi 10 sn meşgul kalıyor. (*Düzeltme, 2026-12-25:* düğme meşgul
  değildi; "Arama bitti." notu on saniye boyunca düğmenin üstünde duruyordu. `m5-call-return` onardı, P78.)
- **İki onarım birleşti (2026-12-21; `d2195d56`, `5c59c24e`).** `m5-realtime-missed-message`: arama bitişini
  izleyen bildirimler, kart ve medya işleri, isteği gönderen sayfa gitse de tamamlanır; kart medya sunucusunu beklemez
  (okuyucunun bulduğu: boşaltma sırasında bu işler hiç koşmayacaktı; düzeltildi). `m5-timeline-open-race`: neden yarış
  değildi; satırlar yerleşimden sonra büyüyünce (arama kartı 50 → 60 px) liste sonda kalmıyor, en yeni kart ekranın
  altında kalıyordu; "en altta bile yok" gözlemi aracın yanlış listeyi kaydırmasıydı. Birleşik ağaçta tüm takımlar bir
  kez koştu ve geçti: 67 web akışı (medyalı), .NET 2.411, istemci zinciri, kabuk. `8d83c947`'nin CI'ında medya akışları
  işi düştü: iki akışta yalnız bir sekme "Yankı başka bir sekmede açık" ekranını gösterdi (`m5-tab-lock-alone` arıyor);
  masaüstü işi yeşil (gerçek arama adımı art arda ikinci yeşil).
- **İlk kare araştırması kapandı (2026-12-21).** P66. Ürün kodu değişmedi; sürücü, ilk kareden sonra donan görüntüyü
  kuralla sayıyor (`pictureFrozenAtCallee`, `pictureFrozenAtCaller`).
- **Sekme hafifletmesi birleşti (2026-12-21; `f5b42611`).** P67. Düzeltme turlarını yazan yaptı, aynı okuyucu iki
  kez okudu (P62'nin denemesi: toplam yaklaşık 560 bin token, üç ajanlı paketlerle aynı düzey; iki okuma turu sığdı).
  Birleşik ağaçta istemci zinciri, 67 web akışı (medyalı), sunucu derlemesi ve birim testleri, kabuk: hepsi geçti; ilk
  yük 244,25 / 250 kB.
- **Kabuk yanıtlarken yüz arama geçti (2026-12-21; `shellans4`, `7f12cc08`).** P64 b'nin kuralıyla, makine
  ayrılmışken bir kez: 100 döngünün 100'ü hatasız, koşu geçerli, kurulum p95 585 ms. 3. satır üç çiftte de karşılandı
  (*düzeltme, 2026-12-21, kapanış denetimi:* satır iki yüzlük koşu ister, web ile web ve masaüstü ile web; ikisi de
  karşılandı; kabuğun aradığı çift 55 döngü koştu ve satırın koşularından değildir);
  2. satırın p95'leri 507 / 479 / 585 ms. Kamera hatasının nedeni bulunmadı (bu çiftte 298 kayıtlı döngüde 2).
  Sürücünün yeni sayımı: yanıtlayan kabukta 100 aramanın 35'inde 0,5–0,7 sn duran görüntü (P66'daki düzenek etkisinin
  kısa biçimi). İkinci ölçüm paketi tek oturumda bitsin diye ikiye bölündü (P62): `m5-measure-load` (9. satır ve
  dalga ölçümleri) koşuyor; 4. satırın tatbikatı ve yeniden duyuru aralığı ardından `m5-measure-drill`.
- **9. satır tuttu; tatbikat üç iş açtı (2026-12-21).** Yük paketi birleşti (`f3a32960`; araçlar `server/tools`'ta,
  kayıt bölüm 8–13, ürün kodu değişmedi): P69. Tatbikat koştu: P70. Araçları bağımsız okunuyor, ardından birleşir;
  `m5-ring-own-node` (ürün) ve `m5-e2e-api-restart` (akış) 4. satırın (d) ve (e) ayaklarını kapatır. 4. satırın hükmü
  onlardan sonradır.
- **4. satır tuttu; ölçüm dalgası bitti (2026-12-21).** P71. Tatbikat (`872ebcd1`), D11 akışı (`719ab379`), düzenek
  onarımı (`8fe660d3`), çalma onarımı (`5cf46700`) ve küçük ek işler (`63d08545`) birleşti. Çalma onarımıyla birleşik
  ağaç tam denetimden geçti: 69 web akışı (medyalı), birim 997, bütünleştirme 1.066, sözleşme 173, kabuk. Sırada
  laboratuvar günü (`m5-lab`).
- **Laboratuvar günü bitti; 7. ve 2. satır tuttu (2026-12-21).** P72. `m5-lab` birleşti (`fc4299ff`); betik denetimi
  temiz, laboratuvar temiz. Düğüm VM'i pilot bitene dek sekiz işlemci ve 16 GB'ta kalır. Sırada: push ayağı (sahibin
  çıkış yanıtı; yanıt gelmezse adlı sapma), pilot provası (kurulumunda P72 a ve e), pilot, kapanış denetimi.
- **Pilot provası bitti; kurulum laboratuvarda ayakta (2026-12-21).** P73. `m5-pilot-rehearsal` (`2b0be9c8`) ve
  `m5-small-fixes` (`e60b0e80`) birleşti; 7. satır iki yönde tuttu. Sırada: sahibin kendi denemesi, push ayağı
  (sahibin çıkış yanıtı; yanıt gelmezse adlı sapma), gerçek kişilerle pilot, kapanış denetimi.
- **Kapanış denetiminin birinci bölümü bitti (2026-12-21).** P74. Denetimin metin düzeltmeleri (`fb05de8f`), testleri
  (`d3495869`, `e597dbe1`), indirme testinin düzeltmesi (`f5d9855c`), laboratuvardaki yükseltme (`f0c0338b`) ve
  yeniden ölçümler (`6b05472f`) birleşti. Açık: 9. satırın doğrulama koşusu (ikinci deneme seti), `m5-ring-missed-hint`,
  sahibin kendi denemesi, push ayağı, gerçek kişilerle pilot, denetimin ikinci bölümü.
- **9. satır doğrulandı; denetimin birinci bölümünün iki açığı kapandı (2026-12-21).** P75. Kalan: sahibin kendi
  denemesi, push ayağı (sahibin çıkış yanıtı), gerçek kişilerle pilot, denetimin ikinci bölümü (8, 10 b, 13).
- **Pilot öncesi iyileştirmeler birleşti (2026-12-22).** P76. `m5-pilot-polish` (`61f18159`). Kalan: sahibin kendi
  denemesi, push ayağı (sahibin çıkış yanıtı), gerçek kişilerle pilot (öncesinde laboratuvar kurulumu yükseltilir),
  denetimin ikinci bölümü (8, 10 b, 13).
- **E6 akışının kanıtı düzeltildi (2026-12-22).** P77. Kalanlar bir önceki girdideki gibidir.
- **Sahibin denemesinden önceki gece (2026-12-25).** P78. Laboratuvar kurulumu `fc5a4ebb`'de; sahibin masası hazır.
  Birleşenler: `m5-lab-owner-desk`, `m5-ops-signals`, `m5-call-return` (`6282c079`, gönderildi), `m5-call-experiments`,
  `m5-pilot-guide-refresh`. Koşanlar: `m5-call-node-away`, `m5-rig-own-ice`. Kalan: sahibin denemesi ve oradaki kabuk
  kaydının okunması, push ayağı, gerçek kişilerle pilot (öncesinde kurulum yeniden yükseltilir), denetimin ikinci bölümü.
- **Gecenin devamı birleşti (2026-12-25).** P79. `m5-rig-own-ice`, `m5-share-test-limit`, `m5-call-node-away`. Kalanlar
  bir önceki girdideki gibidir; ayrıca P66'nın denenmemiş kalanı (kamerası açık katılanda ilk saniye) için bir deneme.
- **Çok ajanlı gün birleşti (2026-12-25).** P80. Ürünün derin incelemesi (876 doğrulanmış bulgu), sekiz kusurun ve
  pilottan önceki orta bulguların düzeltmeleri: yirmi iki paket (`m5-fix-*`, `m5-rig-device-evidence`,
  `m5-rig-locked-session`). 3. satırın açık nedeni bulundu (oturum kilidi). `docs/m6-plan.md` taslağı sahipte. Kalan:
  sahibin denemesi ve oradaki kabuk kaydının okunması, push ayağı (sahibin çıkış yanıtı), gerçek kişilerle pilot
  (öncesinde laboratuvar kurulumu yükseltilir; sertifika adımı ve hizmet hesabıyla kurulum orada denenir), denetimin
  ikinci bölümü; ayrıca kayıp denetiminin dördüncü koşulu (`m5-fix-convergence-rare`, ikinci oturum, koşuyor) ve
  sürümden önceki 210 orta bulgunun M7'ye aktarılması.
- **İlk gönderme ve günün sonu (2026-12-25).** P81. `b153aeca` gönderildi; ardından `m5-fix-convergence-rare` (üç
  oturum), `m5-fix-search-purge-test` ve iki küçük düzeltme. Açık: kurulumun anahtar izni adımlarının koşucudaki düşüşü
  (bir sonraki koşunun günlüğü okunur). Kalanlar bir önceki girdideki gibidir.
- **Anahtar izni düzeltildi (2026-12-25).** P82. `m5-fix-keygrant-creator-owner`; üçüncü gönderme `262da737`.
  Kalanlar bir önceki girdideki gibidir; laboratuvar yükseltmesinde test sertifikasının anahtar dosyasına bakılır.
- **Anahtar izni adımları sayılıyor (2026-12-25).** Dördüncü göndermenin (`42ba1174`) günlüğünde iki adım da hatasız bitti
  (47'şer denetim; test klasörü silindi): işi düşürmeme işareti kaldırıldı, adımlar artık işi düşürür.

## 5. İncelemecinin bakacağı noktalar
- **Sözleşme**: dondurulmuş akışlar bayt bayt aynı mı; düzey 4 istemci düzey 5 sunucuyla bozulmadan çalışıyor mu; arama
  çerçevesi eski istemcide zararsız mı; sözleşme ilk yükü ne kadar büyüttü.
- **Doğruluk**: ipucu kaybolunca ne olur (bağlantı kopması, kuyruk taşması, yayımlayan düğümün ölümü, küme bağlantısının
  kopması); iki cihazın aynı anda kabulü; kabul ile iptalin, kabul ile zaman aşımının yarışı; kaybolan, yinelenen ve eski
  odadan gelen webhook; istemci saati yanlışken çalma süresi; ikinci cihazdan katılınca ilk cihazın ayrılışı.
- **Yetki**: üye olmayanın araması, katılması, belirteç alması; çıkarılanın son belirteciyle geri dönmesi; izleyicinin
  yayınlaması; sahip olmayanın sahip denetimi; başkasının aboneliğini silme; oturumu iptal edilenin aboneliği.
- **Sır ve kişisel veri**: LiveKit anahtarı, belirteç (adresin sorgusu dahil), abonelik adresi ve anahtarları günlükte,
  ölçüde, hata iletisinde yok; push yükü içeriksiz; aktarıcıda anahtar ve kullanıcı verisi yok; sırlar anahtar halkasında.
- **Vekil ve aktarıcı**: açık vekil olabiliyor mu (yapılandırılmamış hedef, sayılmayan yol); aktarıcı izinli liste dışına
  istek atabiliyor mu; ele geçirilmiş bir aktarıcı kümenin yayınına ya da aramasına ulaşabiliyor mu; iletim başlığı.
- **Sıcak yol**: gönderim, bağlantı açılışı, giden kuyruk ve durum yolu ölçülmeden değişmiş mi; kural işi gönderim yolunda mı.
- **Masaüstü**: izin başka kökene sızıyor mu ve profile kaydediliyor mu; ekran yakalama başka çerçeveden başlatılabiliyor mu;
  kabuk pencereyi öne zorluyor mu; arama sürerken güncelleme ya da çıkış aramayı kesiyor mu.
- **Boyut**: ilk yük, çekirdek ve tembel medya parçasının bütçeleri.
- **Açık depo**: anahtar, sertifika, laboratuvar adı, yerel yol yok.

## 6. Ölçüm kuralları (M3 §6'ya, M3 kaydının 8. bölümüne ve M4 §6'ya ek)
- **Kurulum süresi (2. satır)**: başlangıç kabul isteğinin tarayıcıdan çıkışı, bitiş iki yanda ilk çözülen ses ve görüntü
  karesidir (tarayıcının kendi istatistiklerinden, yazılı bir yoklama aralığıyla). Tek saat kullanılır: iki tarayıcı aynı
  makinededir; iki makineli laboratuvar koşusunda saat farkı ölçülür ve yazılır. Çift başına en az elli arama, ilk beşi
  kayıt dışı; p50, p95 ve en kötü yazılır; hüküm p95'tedir. Sahte aygıt kullanıldığı, çizim kipi ve işlemci sayısı yazılır.
- **Yüz arama (3. satır)**: tek koşu yüz döngüdür; bir hata koşuyu düşürür ve nedeni bulunmadan yinelenmez. Her döngüde,
  bitiş olayından sonra, sunucuda açık arama ve LiveKit'te açık oda ile katılımcı kalmadığı okunur (arka uç odayı siler; T5).
- **Toplantı ve bellek (5. ve 6. satır)**: 24 yapay katılımcı kamera (üç katmanlı) ve ses yayınlar; masaüstü uygulaması 25.
  katılımcıdır. Bellek M4'ün yöntemiyle (süreç ağacının özel çalışma kümelerinin toplamı) on dakikanın sonunda, her
  görünümde, donanım ve yazılım çizimiyle ayrı ayrı okunur. Yapay katılımcılar web düzeneğinin sahte aygıtlı tarayıcı
  sayfalarıdır ve öyle yazılır (P57 b; ilk yazım "yük aracından" diyordu).
- **Kısıtlı ağ (7. satır)**: kısıtlama istemci makinesindeki giden trafik kuralıdır: etki alanı denetleyicisine ad çözümlemesi
  dışında bütün UDP kapalıdır; medya düğümünün TURN/TLS kapısı (443) dışındaki bütün kapıları kapalıdır; istemci alan üyesi
  olduğu için kalan izinler (ikilinin adresi, dizin) kayda yazılır. Katılım süresi 2. satırdaki gibi ölçülür; seçilen aday
  çiftinin TLS üzerinden aktarma olduğu tarayıcı istatistiğinden yazılır.
- **Sıcak yol (9. satır)**: düzenek M5 için yeniden tohumlanır (ölçeği kayıtta yazılır); geçerlilik kuralları M3 kaydının
  8.1'indeki gibidir; arama yükü yük aracına eklenen bir kiptir ve medya taşımaz (sinyalleşme, kayıt ve ipucu yükü).
- **Laboratuvar**: istemciler sunucu işletim sistemidir, ekranda kimse yoktur, laboratuvar geliştirme makinesinin üstündedir;
  her bölüm bunu ve kendi sapmalarını yazar.

## 7. Maliyet tahmini
Otuz iki planlı paket (dalga 0: altı; dalga 1: on üç; dalga 2: on; dalga 3: üç), beş isteğe bağlı paket ve pilot. M4'ün
dersi: yirmi iki paket planlandı, dokuz günde doksana yakın dal birleşti; fazlası düzeltme, karar turu ve laboratuvar
paketleriydi. Aynı oranla M5'te 100–130 dal beklenir. Süre üç hafta dolayındadır ve laboratuvar pencerelerine, Spike A'nın
donanımına ve pilotun gününe bağlıdır. M5'te M4'ten fazla yeni zemin vardır: medya sunucusu, gerçek zamanlı ses ve görüntü,
tarayıcı izinleri, DMZ'de bir rol.

## 8. Riskler (önem sırasıyla)
1. **LiveKit Windows'ta üretim için belgelenmez ve yükü hiç ölçülmedi; laboratuvar ölçümü kapasiteyi göstermez.** Karşı
   önlem: Spike A ilk iştir (K1); kod onu beklemez; gerçek donanım ölçümü M7'den önce; yedek yol sahibin kararıdır.
2. **Arama iletisi kaybolur ve biri çalmaya devam eder ya da hiç çalmaz.** Karşı önlem: T1 (SQL doğrudur; istemcinin
   okuması; sunucunun yeniden duyurusu ve bağlantı onarımı; sunucunun verdiği süre); 4. satır; inceleme noktası.
3. **Webhook kaybolur ya da eski odadan gelir; arama asılı kalır, hayalet katılımcı olur.** Karşı önlem: T4'ün zorunlu
   mutabakatı; T6'nın düğüm ve oda kimliği; 3. ve 4. satır.
4. **Çıkarılan katılımcı geri döner** (LiveKit belirteci kendi yeniler, iptal etmez). Karşı önlem: T5'in sunucu engeli;
   5. satır son belirteçle dener.
5. **Vekil katılımı yavaşlatır, kitaplığın beklediği bir yolu taşımaz ya da belirteci günlüğe yazar.** Karşı önlem:
   `m5-media-spike`; T7'nin yol listesi ve günlük testi; yedek yol T7'de yazılı.
6. **Kısıtlı ağ satırı gösterilemez** (443'te TURN, güvenilen sertifika, ikinci adres). Karşı önlem: K2 ilk sorulardandır;
   sapma biçimi yazılıdır.
   *İlk kanıt (2026-12-14):* yapılandırma çalışıyor, **süre tutmuyor**: laboratuvarda TURN/TLS ile üç katılımın üçü de
   3,15–3,26 sn sürdü ve her birinde aktarma adayından önce değişmeyen ~3,06 sn geçti; nedeni kanıtlanmadı (istemcinin ad
   çözümlemesi ölçülen farkla uyuşmuyor). Değişmeyen bir süre bir zaman aşımını düşündürür. Karşı önlem: `m5-lab-turn`
   süreyi adımlarına ayırır ve nedeni bulur; neden istemcinin ya da ağın ayarıysa işletim belgesine, LiveKit'in ya da
   tarayıcının davranışıysa sahibe gider (7. satırın sınırı plan-v1'in sayısıdır).
   *Neden bulundu (2026-12-14, `m5-lab-turn`):* üç saniyenin tamamı TURN adının aranmasıdır: laboratuvarın dizin alanı
   `.local` ile biter ve Chromium böyle bir adı WebRTC için önce yalnız çok noktaya yayın DNS'iyle arar (üç saniyelik
   zaman aşımı). Ad yerine adres (ve adresi taşıyan sertifika) kullanılınca on katılımın onunda bekleme kalktı: teşhis
   koşusunda TURN/TLS ile bağlanma ortanca 166 ms, en kötü 260 ms (yalnız bağlanma; sinyalleşme doğrudan). Bu tarayıcının
   davranışıdır, o yüzden sahibe bildirilir; karşı önlemi bir kuraldır (T7). Edge'de ölçüldü; Chrome ve WebView2 aynı
   kodu taşır, denenmedi. **7. satırın kendi ölçümü (vekil üzerinden, ilk kareye kadar) `m5-lab`'ındır**; orada TURN adı
   düğümün adresidir.
7. **WebView2'nin ekran seçicisi ya da ses paylaşımı yetersiz kalır; eylemli bildirim kurulmamış uygulamada çalışmaz ya da
   CI'da görünmez.** Karşı önlem: `m5-shell-spike` ilk iştir; seçici değiştirilemediği için sonuç kullanıcıya yazılır;
   8. satırın sapma biçimi yazılıdır.
8. **Toplantı belleği 600 MB'ı aşar.** Karşı önlem: T9'un görüntü sınırı ölçümle seçilir; alt sınır dokuzdur; görünmeyene
   abone olunmaz.
9. **İlk yük bütçesi dolu** (2,92 kB boş); sözleşmenin kendisi de ilk yükü büyütür; medya kitaplığı tek başına bütçenin
   yarısından büyük. Karşı önlem: T13 (toplam ek sayılır, ipucu çerçevesi küçük tutulur, kapı yükseltilmez).
10. **Düzey 5 arayüz yazılmadan donar; dalga 2'de eksik bir alan çıkar.** Karşı önlem: T16'nın kuru koşusu; eksik çıkarsa
    ekleme yeni numarayla ve adıyla yapılır.
11. **Web push internetsiz ağda çalışmaz; aktarıcı bugünkü haliyle SQL'siz kurulamaz; DMZ'deki bir makine kümeye kapı
    olabilir.** Karşı önlem: K4 (kapalı gelir, beklenti yazılıdır); T15 c (ayrı kimlik, tek yönlü bağlantı).
12. **Sıcak yol**: bağlantı açılışına eklenen okuma, yeniden bağlanma dalgasında yük olur. Karşı önlem: T1'in ölçümü düzey
    donmadan yapılır; 9. satır.
13. **Laboratuvar geliştirme makinesini paylaşır** (LiveKit, 24 yapay katılımcı, masaüstü uygulaması ve sanal makineler aynı
    işlemcide ve bellekte). Karşı önlem: ölçüm ve laboratuvar pencereleri çakıştırılmaz; her kayıt koşulunu yazar.
14. **Medya sınamaları kararsız olur** (koşucuda ekran kartı ve ses aygıtı yok). Karşı önlem: CI yalnız doğruluğu ölçer;
    süreler ölçüm düzeneğinde ve laboratuvarda.
15. **Laboratuvar gerçek kullanıcıyı göstermez** (sunucu işletim sistemi, ekranda kimse yok). Karşı önlem: K10'un pilotu;
    yapılamazsa adlı sapma.
16. **Yeni bağımlılıklar** (LiveKit istemci kitaplığı, YARP): lisans ve bildirim. Karşı önlem: bildirim üreteci her
    birleştirmede koşar; listede olmayan paket sahibin kararını bekler.
