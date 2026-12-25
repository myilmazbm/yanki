# M6 Mobil — iş paketi planı

Durum: **taslak; sahibin onayı bekleniyor (2026-12-25).** M5 kapanmadı (pilotunu bekliyor) ve bu planın hiçbir işi sahibin
§2'deki kararlarından önce başlamaz. Lider yazdı; sekiz okuyucunun bugünkü kod ve belgeler üzerine çıkardığı haritaya, üç
ayrı açıdan yazılmış üç plan önerisine ve üç hakemin puanlarına dayanır (hakemlerin ikisi "önce riskleri dene" önerisini,
biri "en küçük kullanışlı uygulama" önerisini öne koydu; bu plan birincisini temel alır, ikincisinin sırasını ekler). Taslağı
dört okuyucu ürün planına, koda, sahibin gözüne ve "ne ters gider" sorusuna göre inceledi: 40 bulgu; kanıtıyla gösterilenler
bu metne işlendi. Kapsamın kaynağı `docs/plan-v1.md` §1, §3.9, §3.10, §4.1, §4.4, §6, §7, §11 ve §9'un M6 satırıdır; bu
belge onu bugünkü koda göre böler ve plan-v1'den ayrıldığı yerleri §1.5'te adıyla söyler. Uygulama ayrıntısı tasarlanmaz:
her paket hedefi, kısıtı ve doğrulamayı alır; yöntemi yazan seçer.

> **Sizden şimdi istenen (takvimi kod değil, bunlar belirler):**
> 1. **Apple kuruluş hesabını başlatmak.** Önce şirketin D-U-N-S numarası gerekir (Apple'ın şirketleri doğrulamak için
>    istediği numara); haftalar sürebilir. iPhone için en uzun bekleyiş budur.
> 2. **Bir Google Firebase projesi açmak** (Google'ın Android bildirimleri için istediği proje kaydı; ücretsiz).
> 3. **Bir Android telefon** ve onun sunucuya ulaşacağı bir ağ yolu (K3, K4).
> 4. **Bir Mac ve bir iPhone'u kimin verebileceğini** söylemek (K3).
> 5. §2'deki sekiz kararı yanıtlamak; özellikle K7'deki kabul (kayıp ve bir daha bağlanmayan telefon).
>
> Hesap ve telefon istemeyen ilk deneme (S1) ile sunucu işleri yalnız onayınızı bekler.

**Söz verdiğim şey ve sınırı:** hiçbir ekran, S1'in sonucu ve o güne dek bitmiş denemeler size gösterilmeden yazılmaz;
o gün açık kalan denemeler adıyla yazılır. Sonraki her iş grubu kendi denemesini bekler (§4, "Kapılar").

## 0. Plan yazılırken elimizde ne vardı (koddan ve belgelerden; 2026-12-25)

Bu tablo planın yazıldığı günün fotoğrafıdır ve güncellenmez.

| Alan | Durum |
|---|---|
| plan-v1'in M6 satırı | React Native uygulaması, SQLite önbelleği, push, callkeep, biyometri, MDM yapılandırması, Maestro. Çıkış: push gecikmesi < 5 sn; kapatılmış iOS uygulaması VoIP push ile çalar (< 4 sn); arka plandan dönüşte kayıp 0; pilotta çökmesiz oturum ≥ %99,5. Süre "altı hafta" yazılıdır; bu plan o süreyi yinelemez (§7) |
| plan-v1'in mobil yığını (§4.4) | Expo (dev client, prebuild), Expo Router, `@livekit/react-native`, callkeep, VoIP push, Android ön plan hizmeti, op-sqlite (FTS5), güvenli depo, biyometrik kilit (5 dk); EAS ve JS OTA yok; dağıtım MDM ile (Apple Business Manager özel uygulamaları, yönetilen Google Play); derleme kurum içi bir Mac'te, Fastlane ile. Arka planda kalıcı WebSocket yok: uygulama öne gelince bağlanır ve kaldığı yerden sürer |
| Uygulama | `clients/apps/mobile` yok. Ortak çekirdek (`@yanki/core`) hiç React Native altında (Hermes) çalışmadı. Tarayıcıya dayanan parçalar çekirdeğin dışındadır (IndexedDB depo paketi, web uygulamasının veri katmanı ve hizmet işçisi). Bir istisna: dosya yüklemenin varsayılan SHA-256'sı Web Crypto ister; telefon kendininkini vermelidir |
| Oturum açma | Web'de oturum çerezdir; sunucu ve çekirdek, tarayıcı dışı istemci için Bearer belirtecini M1'den beri destekler ve telefon bunu kullanır. Çekirdek belirteci, başka bir depo verilmezse kendi anahtar-değer deposuna yazar: telefon güvenli depoyu vermelidir. Sunucu Windows tümleşik girişi, ADFS ile OIDC ve LDAP formunu bilir. `yanki://` dönüşü ve tek kullanımlık kod M1'de sahte sağlayıcıya karşı yazıldı; gerçek ADFS'e, gerçek bir telefona ve ikinci bir ormana karşı hiç denenmedi (M1'den beri adlı kalan) |
| Push | Web push yazıldı ve varsayılan olarak kapalıdır (M5, K4). Yük yalnız kimlik taşır ve iç düğümde şifrelenir; aktarıcı ve bildirim hizmeti kimlikleri göremez. Aktarıcı yalnız altı başlığı taşır (Apple'ın başlıkları yoktur) ve sağlayıcıdan yalnız durum ile yeniden deneme süresi döndürür. Doğrudan gönderici bugün HTTP/1.1 konuşur (APNs HTTP/2 ister). Push kuralı bir zil için bir kez karar verir ve bağlı görünen oturuma push göndermez. APNs ve FCM göndericileri yok; `devices` tablosunda `push_kind` / `push_token` ayrılmıştır. Yankı bugüne dek gerçek bir bildirim hizmetine hiç bağlanmadı |
| Aramalar | Arama istemcisi ortak çekirdektedir (`@yanki/core/calls`); medya, aygıtlar ve zil katmanı yalnız web'dedir. Bir kişi bir aramada tek cihazladır; zil 30 sn sürer. 125 sn'lik yeniden bağlanma kuralı (M5 P79) çekirdekte değil, web'in medya katmanındadır ve yalnız istemcinin düğüme kendi bağlantısı kapalıyken uygulanır: telefon onu miras almaz. Çekirdek ilk `Welcome` gelmeden yanıtlamayı reddeder (soğuk açılış); sonradan kopan bağlantı engel değildir |
| M5'in ve öncekilerin M6'ya bıraktıkları | (1) Kalıcı cevapsız arama kaydı: kuralın sahibi düğüm çökerse son 30 sn'de başlayan bir aramanın bildirimi yitebilir ya da iki kez gidebilir; "telefonlar gelmeden önce" kalıcı kayıttan üretilecek → `m6-missed-record`. (2) Apple ve Google hesapları → K2. (3) Telefonun bağlantısı kurulmadan HTTP ile yanıtlayabilmesi → D4. (4) Telefonun kendi cihaz kaydı kuralı (web yalnız push'a abone olurken kaydeder) → `m6-devices`: oturum açılınca, push açık olsun olmasın. (5) İndirme için imzalı adres (M4) → `m6-files`: önce Bearer ile indirme (protokol kabul eder); imzalı adres ancak bir yerel görüntüleyici başlık gönderemiyorsa yapılır. (6) React Native'in eksik `Intl` parçaları (M3) → S1 |
| Belgelerdeki çelişkiler | (a) Android arka planı: plan-v1 §3.10 "ön plan hizmetiyle çıkış olmadan çalabilir" der, §4.4 "arka planda kalıcı bağlantı yok" der. (b) Aktarıcının yükü: mimari belgesi cihaz belirteci, sessiz uyandırma ve rozet sayısından söz eder; plan-v1 ve M5 yalnız kimliklerden. (c) Google'ın belirteç adresi: plan-v1 §3.10 yalnız iki adres sayar; M5 (T15) bu adresin M6'da listeye ekleneceğini söyler; aktarıcı ise yanıt gövdesi döndürmediği için belirteci geri taşıyamaz (D9). (d) İşletim belgesi "aktarıcının kodu ve sözleşmesi M6'da değişmez" der; D9 başlık adları, bir hata nedeni ve gerekirse tek bir çağrı ekler. Dördü de dalga 0'da tek metne bağlanır (`m6-docs-align`) |
| Kanıtlanmamış olanlar | §9'daki liste: bu planın dayandığı ama kimsenin doğrulamadığı olgular. Denemeler (§4) onları sırayla ya doğrular ya da planı değiştirir |

## 1. Kapsam

### 1.1 M6'da yapılır

**A. Temel (deneme S1'in "devam" kararına bağlı)**
- `clients/apps/mobile` (Expo, React Native) ve çekirdeğin depolama sözleşmesini SQLite ile karşılayan paket; ortak çekirdek,
  kancalar, tasarım belirteçleri ve i18n paylaşılır, ekranlar mobilin kendisidir (plan-v1 §4.1).
- Oturum açma: parola formu ve sistem tarayıcısıyla OIDC; oturum belirteci güvenli depoda; "cihazlarım" ve uzaktan oturum
  kapatma; 5 dakika sonra biyometrik kilit; oturum sona erince yerel verinin silinmesi.
- Sohbet: liste, zaman akışı, çevrimdışı kuyruk, konular, tepkiler, düzenleme ve silme, anmalar, yeni sohbet, kanallara
  göz atma ve katılma, sunucu araması, sessize alma.
- Dosyalar: kamera, fotoğraflar, belgeler, küçük resim, görüntüleyici.
- Uygulama açıkken aramalar: başlatma, zil, yanıtlama, toplantıya katılma, kendi kamerası, paylaşılan ekranı izleme, ses
  yolları (hoparlör, kulaklık, Bluetooth). Yanıtlanmış arama ekran kilitliyken sürer.
- Çökme ve oturum sayımı (D13): pilotun %99,5 satırı başka türlü gösterilemez.

**B1. Kapalı telefona mesaj bildirimi (hesaplara ve çıkışa bağlı: K2, K5; her platform ayrı)**
- APNs ve FCM göndericileri, aktarıcıya eklenenler, mesaj bildirimleri, rozet.
- **Kalıcı cevapsız arama kaydı ne olursa olsun yapılır**: M5 planı bunu telefonlardan önce şart koşar.

**B2. Kapalı telefonun çalması (deneme S5'in "devam" kararına bağlı; her platform ayrı)**
- Sistemin arama ekranı, soğuk açılışta yanıtlama ve reddetme.

**C. Rahatlık; zaman daralırsa ilk kesilen:** toplantı sahibinin denetimleri, grup yönetimi, paylaşım sayfası, bildirimden
yanıt, Etkinlik sekmesi.

### 1.2 M6'da yapılmaz
- Telefonun ekranını paylaşmak (gönderme), federasyon, SAML, kayıt, misafirler ve bekleme odası (v1.1); yönetim paneli
  (web'de kalır); Windows tümleşik girişi; kablosuz betik güncellemesi (JS OTA); tablet düzeni; Android'de kalıcı arka plan
  bağlantısı bir ürün özelliği olarak (bir kez ölçülür, söz verilmez); cihazda tam metin arama (§1.5); M7'nin ağ matrisi.
- **Yeni bir üretim ürünü eklenmez.** Sunucu tarafında yeni olan, var olan `yanki.exe` rollerinin içindedir; hazır bir çökme
  ya da ölçüm hizmeti kullanılmaz.

### 1.3 Eksik bir ön koşul ya da bir "dur" kararı neyi kaldırır

| Durum | Sonucu |
|---|---|
| S1 "dur" (çekirdek React Native altında çalışmıyor) | İş durur. Kilitli karar (React Native) hiçbir ekran yazılmadan size döner |
| Android telefon yok (tarih: ekransız zemin bitene dek) | Ekranlar öykünücüde yazılır; Android aramaları (dalga 3) başlamaz; gerçek telefon isteyen satırlar açık kalır |
| Telefondan sunucuya ağ yolu yok (aynı tarih) | Aynısı; gerçek telefon denemeleri pilot sunucusunun ağını bekler |
| S3: kurumun kendi sertifika yetkilisi telefonda kabul edilmiyor | Telefonlar için genel bir sertifika koşul olur; yalnız medya bağlantısı düşüyorsa yalnız medya adı için |
| S4 "dur" (arama sesi kilitli ekranda sürmüyor) | Aramalar ilk uygulamadan çıkar, adı konmuş bir çare bulunana dek; sohbet sürer |
| Google hesabı ya da Google'a çıkış yok | Android kapalıyken bildirim almaz ve çalmaz; sohbet ve açık uygulamada arama sürer |
| S5 Android "dur", push çalışıyor | Yüksek sesli "gelen arama, açmak için dokunun" bildirimi; buna "çalıyor" denmez |
| Apple hesabı ya da derleme yolu (Mac) yok (tarih: günlük Android uygulaması bitene dek) | iPhone uygulaması hiç dağıtılamaz (deneme dağıtımı da MDM de hesap ister): iPhone M6'dan çıkar, sonraki aşamaya adıyla yazılır |
| Apple hesabı var, Apple'a çıkış yok | iPhone'da sohbet ve açık uygulamada arama var; kapalıyken bildirim ve zil yok |
| Apple hesabı var, S5 iOS "dur" | Mesaj bildirimi sürer; iPhone yalnız uygulama açıkken çalar |

**Tarihler ve anlamı.** Android'in ön koşulları (telefon, ağ yolu, Firebase projesi, Google'a çıkış) ekransız zeminin
(dalga 1) sonuna; Apple'ın ön koşullarının hepsi (hesap, Mac, iPhone, Apple'a çıkış) günlük Android uygulamasının (dalga 2)
sonuna kadar hazır olmalıdır. Her tarihten en az iki hafta önce size takvim günüyle yazılı haber veririm. Tarih geçince **iş o
kalem olmadan sürer**; ama plan-v1'in ilgili çıkış koşulu kendiliğinden düşmez: her kesinti size ayrıca sorulur ve yazılı
kabulünüzle adıyla sonraki aşamaya taşınır. K1'e "evet" bu kabul değildir.

### 1.4 Çıkış kriterinin açık yazımı

**Kapanış kuralı:** M6, aşağıdaki her satır ya karşılanınca ya da sizin sözünüzle adıyla başka bir aşamaya taşınınca kapanır;
her platform kendi satırlarıyla.

Her satır nasıl gösterileceğini söyler. 3–9 ve 11–13. satırlar gerçek telefon ister. Android'de turların çoğu kabloyla ve
betikle koşar; kilitleme, yanıtlama ve dinleme (7, 8, 9 ve 11. satırlar; iOS'ta 5 ve 6 da) bir kişinin elini ister. Tahmin
(doğrulanmadı): platform başına iki–üç tam gün. Telefon ya da kişi yoksa satır "gösterilemedi" diye adıyla açık kalır.

1. **Sözleşme**: eski akışlar değişmez; yeni akışlar (belirteç kaydı, cihazlarım, erken yanıt) dondurulur; iki koşucuda.
2. **Çekirdek telefonda**: depolama uygunluk sınamaları iki platformda %100; tek React sürümü; web'in ilk yüklemesi ≤ 250 kB,
   medya parçası bütçesinde.
3. **Oturum açma**: kabul edilen her yol platform başına 20/20; bilinmeyen sertifika 5/5 reddedilir. Tek ormanda gösterilir;
   gerçek ADFS ile güvenilen ve güvenilmeyen orman durumları, ikinci bir orman ve bir sınama ADFS'i var olana dek, M1'den beri
   olduğu gibi adıyla açık alt satırlardır.
4. **Kayıp telefon**: (a) oturumu uzaktan kapatılan telefonun bağlantısı ≤ 1 sn'de kesilir ve bildirim belirteci aynı işlemde
   silinir; (b) oturumu kapatılmış, çevrimdışı kalmış ve sunucu o oturumun kaydını sildikten sonra (8. gün; sunucu biten
   oturumu yedi gün tutar) dönen telefon hiçbir şey göstermeden verisini siler; (c) oturumu geçerli bir telefon sekiz gün
   sonra verisini korur ve kaldığı yerden sürer; (d) oturum belirteci hiçbir veritabanına ve günlüğe düz yazılmaz (sunucuda
   da, telefonun SQLite'ında da); bildirim belirteci günlüğe yazılmaz ve oturumla silinir. Hiç bağlanmayan telefonun sınırı
   K7'dedir.
5. **Kaldığı yerden sürme**: ekransız istemciyle 1.000, gerçek telefon başına 50 uyut-uyandır turu; kayıp 0, çift 0; dönüşte
   yeni mesajlar p95 < 2 sn'de görünür.
6. **Mesaj bildirimi**: mesajın yazılmasından telefonun metni sunucudan istemesine p95 < 5 sn; platform başına 100; uygulama
   kapalı. Kişinin başka bir cihazı bağlıyken uygulanan 10 sn'lik gecikme hariçtir: ölçümde başka cihaz bağlı değildir.
7. **Kapalı telefon çalar**: platform başına 30 deneme; uygulama D7'deki anlamda kapatılmış, ekran kilitli; aramanın
   yazılmasından sistemin ziline p95 < 4 sn, en geç 8 sn, çalmayan yok (§1.5: plan-v1'in düz "< 4 sn"sinden ayrılık).
8. **Yanıt**: kilit ekranından iki yönlü sese ≤ 5 sn, 30'da 28; uygulama açıkken p95 < 2 sn.
9. **Sessiz kaçırma ve hayalet zil yok**: aramadan 5, 30 ve 60 sn önce arka plana alınmış telefon, her biri 20/20; başka
   cihazda yanıtlanan arama, telefona ulaşılabiliyorsa ≤ 2 sn'de, ulaşılamıyorsa zil süresinin bitiminden en çok 2 sn sonra
   susar; aynı arama bir telefonda iki kez çalmaz; kuralın sahibi düğüm 20 kez öldürülür, cevapsız arama bildirimi ne yiter
   ne yinelenir.
10. **Gizlilik**: sağlayıcılara giden isteklerde okunabilir ad, metin ya da kimlik yok (yakalanan isteklerle); push kapalıyken
    dışarıya hiçbir istek çıkmaz.
11. **Aramalar**: art arda 20 arama hatasız; 30 dk'lık arama, 10 dk'sı kilitli, 2 sn'yi aşan ses boşluğu yok; ağ değişiminde
    (Wi-Fi → mobil veri) 10'da 9'u ≤ 10 sn'de döner; araya giren telefon araması sessize alır ve sonra sürdürür.
12. **Hız** (öneri; S1'den sonra bir kez düzeltilir): soğuk açılıştan listeye p95 < 2 sn; elde tutulan sohbet p95 < 300 ms'de
    açılır; 10.000 mesajlık kaydırmada geciken kare < %5.
13. **Dosyalar**: 100 MB'lık yükleme 30 sn'lik kesintiden aynı özetle çıkar; fotoğraf web'de doğru yönde açılır; taranmamış
    dosya açılamaz.
14. **Paketler**: imzalı, K2'deki yoldan kurulmuş, adres MDM'den (yoksa adlı sapma); depoda ve CI'da anahtar yok.
15. **Sıcak yol**: telefon push'u açıkken gönder→onay p99 < 30 ms, yayılım p99 < 150 ms.
16. **Pilot**: çökmesiz oturum ≥ %99,5 ve kayıp mesaj 0. Oturum = uygulamanın bir açılışından kapanışına; çökme = temiz bitiş
    işareti olmadan biten açılış (D13). 1.000 oturumun altında "karşılandı" denmez; çalmayan her arama açıklanır.
17. **Kayıt**: işletim bölümünü yazmayan biri izler; `yanki doctor` eksik anahtarı, engellenen adresi ve reddedilen belirteci
    ayırır.

Bir deneme "devam" deyip 7. ya da 9. satır sonda tutmazsa §1.3'ün ilgili satırı uygulanır. Sağlayıcının kabul ettiği ama
telefona geç ulaşan ya da hiç ulaşmayan bildirimler (pil tasarrufu) ayrı sayılır ve açıklanır.

**Asla kesilmez:** 4, 5, 9, 10. **İlk kesilenler:** C bölümü, kendi kamerası, grup araması başlatmak.

### 1.5 plan-v1'den ayrılıklar (onayınızla geçerli olur)

| plan-v1 | Bu plan | Neden |
|---|---|---|
| Kapatılmış iOS uygulaması "< 4 sn"de çalar | p95 < 4 sn, en geç 8 sn, 30 denemede çalmayan yok; Android için de | Tek bir geç zil bütün satırı düşürmesin; üst sınır yine yazılı |
| EAS (Expo'nun derleme hizmeti) yok | Mac bulunamazsa yedek olarak, ayrı bir evetle (K3) | plan-v1 bunu dışlar; imzalama dosyaları üçüncü tarafa gider |
| Dağıtım MDM ile | Üretimde MDM; pilotta Android doğrudan kurulum, iPhone Apple'ın deneme dağıtımı (K2) | Pilot MDM'i beklemesin |
| callkeep | S5 karşılaştırır: callkeep, expo-callkit-telecom ya da kendi küçük yerel modülümüz | Hangisinin bugünkü sürümlerle çalıştığı bilinmiyor |
| op-sqlite (FTS5) | S1 seçer: op-sqlite ya da expo-sqlite; cihazda tam metin arama ilk sürümde yok, arama sunucudan yapılır | Yerel arama ayrı bir dizin ve ayrı sınamalar ister; ağ varken sunucu araması yeter |
| Push yükü `{cid, msgId}` | Şifreli yük ya da anlamsız bir başvuru (D2) | Apple'da ve Google'da okunabilir hiçbir şey kalmasın |
| Altı hafta, M3'ten sonra paralel | Süre verilmez (§7); M5 pilotunun bulguları önce gelir | Takvimi dış kalemler belirler |
| iPhone ve Android birlikte | Önce Android, sonra aynı aşamada iPhone; her platform kendi satırlarıyla kapanır | Apple'ın ön koşulları haftalar sürebilir |

## 2. Sahibin kararları (her birinde önerim ve "hayır" derseniz ne olacağı yazılı)

Burada "sonraki aşamaya yazılır" demek: M6'da yapılmaz, adıyla ve nedeniyle bir sonraki aşamanın listesine girer.

- **K1. Sıra.** Önce kısa denemeler; sonra Android; sonra aynı aşamada iPhone. **Önerim: evet.** Hesap ve telefon istemeyen
  deneme (S1) ile sunucu işleri onayınızla başlar. M5 pilotunun bulguları her zaman önce gelir. **Hayır derseniz:** iki
  platform birlikte kapanacaksa aynı iş yapılır ama M6, Apple hesabı, Mac ve iPhone gelene dek açık kalır; yalnız Android
  isterseniz iPhone ayrı bir aşamaya, plan-v1'den adlı bir ayrılık olarak geçer.
- **K2. Hesaplar ve yayıncı.** **Önerim:** uygulama sizin şirketinizin adına, tek uygulama kimliğiyle yayınlanır. Apple
  hesabını şirket adına imza yetkisi olan biri açar (önce D-U-N-S numarası; Apple'daki tüzel kişi sonradan zor değişir);
  Google Firebase projesini şimdi, Google Play hesabını sonra açarsınız. Hesapları siz öder, anahtarları siz tutarsınız;
  hiçbir anahtar depoya ya da CI'a girmez. Yaklaşık maliyet (doğrulanmadı, ödemeden önce yeniden bakılır): Apple yılda
  yaklaşık 99 $, Google Play bir kez yaklaşık 25 $. Pilotta Android paketi telefona doğrudan kurulur; imzayı siz, kendi
  bilgisayarınızda, tek komutla atarsınız (anahtarın yedeği sizdedir); iPhone Apple'ın deneme dağıtımını (TestFlight)
  kullanır; üretimde dağıtım MDM (kurumun telefonları yönettiği ürün) ile olur. Google'ın 2027'de başlayacağı bildirilen
  geliştirici doğrulaması doğrudan kurulumu etkiliyorsa Google kaydı pilottan önce gerekir (doğrulanmadı). **Hayır
  derseniz:** Firebase yoksa Android kapalıyken bildirim almaz ve çalmaz. Apple hesabı yoksa iPhone uygulaması hiç
  dağıtılamaz ve iPhone M6'dan çıkar. İki durumda da Android'de sohbet ve açık uygulamada arama sürer.
- **K3. Telefonlar, Mac ve eller.** **Önerim:** şimdi Google hizmetleri olan bir Android telefon; günlük Android uygulaması
  bitmeden bir iPhone ve bir Mac (sizin ya da ödünç). Olursa pil tasarrufu sert bir üreticiden ikinci bir Android ve eski
  bir iPhone. Ölçüm turları için adı belli bir kişi (platform başına tahminen iki–üç gün; kilitlemek, yanıtlamak ve dinlemek
  uzaktan yapılamaz). **Hayır derseniz:** telefon yoksa öykünücüler yalnız ekranları ve mesaj doğruluğunu gösterir, gerçek
  telefon satırları açık kalır. Mac yoksa Expo'nun derleme hizmeti kalır: plan-v1 bunu dışlar ve imzalama dosyaları üçüncü
  tarafa gider, bu yüzden ayrı bir evet ister; o da yoksa iPhone M6'dan çıkar.
- **K4. Ağ, sertifika, MDM.** Dört ayrı soru:
  (a) **Yol:** telefonlar sunuculara nereden ulaşacak? Önerim: şirket Wi-Fi'ı ya da var olan VPN, sunucuların tam adlarıyla.
  (b) **Sertifika:** MDM'in kurduğu yerde kendi sertifika yetkiliniz; yönetilmeyen telefon varsa genel bir sertifika. Genel
  sertifika da olmazsa yönetilmeyen telefonlar kullanılamaz.
  (c) **MDM:** bir MDM ürününüz var mı? Yoksa sunucu adresi telefona elle yazılır (pilotta serbest; üretimde adlı sapma).
  (d) **Denemeler için laboratuvar:** bir telefonun laboratuvardaki sunucuya ulaşması sizin yapacağınız bir ağ değişikliği
  ister. Önerim: telefon laboratuvarla aynı yerel ağda; yalnız o ağdan, yalnız sunucunun ve medya sunucusunun kapılarına;
  denemeler bitince kaldırılır; deneme telefonuna bir sınama kök sertifikası konur, sonra silinir. Seçenek: denemeler pilot
  sunucusunun ağını bekler. Apple'ın incelemesi dışarıdan ulaşılabilen bir deneme sunucusu isteyebilir (doğrulanmadı;
  §8).
- **K5. Bildirim için dışarı çıkış.** Dört ayrı izin:
  (a) laboratuvardaki aktarıcıdan Microsoft'un Edge için bildirim hizmetine: **M5'in hâlâ açık kalemi** (2026-12-21'de
  sormuştum; adres `docs/operations.md`'dedir);
  (b) laboratuvardaki aktarıcıdan Apple ve Google'a;
  (c) pilottaki aktarıcıdan Apple ve Google'a;
  (d) telefonların kendi ağından Apple'ın ve Google'ın bildirim kapılarına (Apple 5223, Google 5228–5230, ikisi için 443).
  **Önerim:** dördüne evet; yalnız aktarıcıdan, yalnız 443'ten: `api.push.apple.com`, Apple'ın sınama adresi,
  `fcm.googleapis.com` ve yalnız deneme gerektiğini gösterirse `oauth2.googleapis.com`. Push her kurulumda varsayılan olarak
  kapalı kalır. **Hayır derseniz:** o platformda kapalı telefonun bildirim göstermediğini ve çalmadığını yazılı kabul
  edersiniz; (a) reddedilirse M5'in 10 b satırı "laboratuvarda denenmedi" diye yazılır.
- **K6. Parola ve ADFS.** Kişiler dizin parolalarını telefon uygulamasına yazabilir mi; bir sınama ADFS'i sağlayabilir
  misiniz? **Önerim:** pilot için evet, güvenilen şifreli bağlantı üzerinden; parola saklanmaz. Tarayıcıyla ADFS girişi de
  yapılır ve kanıtlanınca ana yol olur; günlük Android uygulaması bitmeden bir sınama ADFS'i rica ederim. **Hayır
  derseniz:** parola formu reddedilirse telefon kullanımı gerçek bir ADFS'i bekler; sınama ADFS'i yoksa tarayıcı yolu yalnız
  sahte sağlayıcıya karşı kanıtlanır. Gerçek ADFS ve ikinci orman, M1'den beri olduğu gibi, adıyla açık kalır.
- **K7. Kayıp telefon, oturum süresi, kilitli ekran.** **Önerim:** bugünkü süreler (kullanılmazsa 30 gün, en çok 90 gün);
  5 dakika sonra parmak izi, yüz ya da PIN kilidi; kişi kendi cihazlarının oturumunu uzaktan kapatabilir, BT de yönetim
  panelinden kapatabilir; oturum bitince telefon bir sonraki bağlanışında mesajlarını siler. Kilitli telefon yalnız sohbetin
  adını gösterir; arama ekranı önce "Yankı araması", sonra arayanı gösterir. Saklanan mesajlar telefonun kendi şifrelemesine
  dayanır. Ortak kullanılan telefonlar v1'de desteklenmez. **Kabulünüzü isteyen sınır:** bir daha ağa bağlanmayan
  telefondaki mesajlar uzaktan silinemez; onları yalnız telefonun kendi kilidi ve şifrelemesi korur. Ağ yokken telefon elindeki
  mesajları gösterir (çevrimdışı okuma kapsamdadır). Önerim: 30 gün sunucuya ulaşamayan telefon, açıldığında verisini siler
  (oturumu zaten bitmiş olur). **Başka isterseniz:** saklanan mesajlara ek şifreleme, depolama kitaplığı seçilmeden önce
  kararlaştırılmalı; sohbetin adı bile fazlaysa varsayılan "Yeni mesaj" olur; 30 gün yerine daha kısa bir süre seçilebilir.
- **K8. İlk sürümün amacı ve telefon pilotu.**
  (a) **Amaç:** ilk telefon sürümü Yankı'yı kullanmak içindir, yönetmek için değil: sohbet, dosyalar, arama, aramalar,
  toplantıya katılma. Önerim: evet; grup ve toplantı yönetimi yalnız zaman kalırsa; yönetim web'de kalır. Hayır derseniz
  grup ve toplantı yönetimi son dalgadan önce yapılır, pilot o kadar gecikir.
  (b) **Pilot:** iki platformda en az 10 kişi, en az iki Android üreticisi, bir hafta, 1.000 oturum sayılana dek uzar. Yer
  ve kişiler sizin; adlar pilottan iki hafta önce gerekir. Dış misafir ancak bir dizin hesabıyla katılabilir (bu sürümde
  misafir yoktur). Daha küçük olursa: bir hafta beş Android kullanıcısı en küçük anlamlı pilottur; %99,5 satırı o zaman
  kaydedilir ama "karşılandı" denmez ve adıyla M7'ye geçer.

**Sorulmayan, bildirilen lider kararları:** tek React sürümü Expo'nunkini izler; ayrı bir mobil CI iş akışı, sır okumaz,
itmelerde koşmadan önce elle yeşil görülür (her kırmızı koşu size posta getirdiği için); araya giren normal telefon araması
Yankı'yı sessize alır, kişi aramada kalır; en düşük sürümler iOS 16.4 ve Android 8 (S1 ve S5 düzeltebilir).

## 3. Liderin tasarım kararları (denemeler bozabilir)

- **D1. Sessiz kaçırma yok; iki savunma.** Uygulama arka plana geçince bağlantısını kapatır (arama sırasında değil); ve zil
  başladığından beri yaşam belirtisi göstermeyen telefona zil ayrıca push ile gider. Çiftler arama kimliğiyle ayıklanır.
  **Bedeli:** bugünkü kural bir zil için bir kez karar verir ve bağlı görünen oturumu atlar; ikinci savunma zil süresince
  yeniden değerlendirme, düğümler arası bir yaşam işareti ve protokolün push kuralında bir değişiklik ister (`m6-push-rule`).
  S2, bu bedeli görerek, ikincinin yerine "zili her zaman push'la" biçimini seçebilir.
- **D2. Apple'da ve Google'da okunabilir hiçbir şey yok.** İlk seçenek: web push'un yük şifrelemesi (M5'in web push'u zaten
  böyle çalışır), anahtarı telefonda üretilerek. Yedek: rastgele, anlamsız bir başvuru.
- **D3.** Bildirim kodu mesaj deposunu açmaz; metni HTTP ile okur.
- **D4.** Yanıtlama ilk `Welcome`'dan önce de (soğuk açılış) çalışır. Protokolün düzey kuralı (T16) bildirimden yanıtlayan
  telefon için bir istisna ister; düzey denetiminin yerini neyin alacağı `m6-core-early-answer`'da kararlaştırılır.
- **D5.** Telefonun medya katmanı 125 sn kuralının kendi kopyasını ya da ortaklaştırılmış biçimini alır (D11) ve "ağ yok"
  ile "koltuk bitti" durumlarını ayırır.
- **D6.** iOS'ta her VoIP push (aramalara özel bildirim) bir arama gösterir, bitmiş olsa bile; VoIP push yalnız zil
  içindir. Doğrulanmamış bir üretici kuralına dayanır (§9; yeni iOS sürümlerinde istisnalar bildiriliyor).
- **D7.** "Kapatılmış" = kaydırılıp atılmış ya da sistemce sonlandırılmış uygulama; Android'in "Zorla durdur"u hariç.
- **D8.** Oturum belirteci, yeniden başlatmadan sonraki ilk kilit açılışından itibaren okunabilir; ondan önce yanıt yok
  (adlı sınır).
- **D9. Aktarıcı.** Kesin eklenenler: Apple'ın başlık adları, izinli listeye Apple'ın ve Google'ın adresleri, kapalı bir
  hata nedeni kodu. Koşullu olan: Google belirteci. Önce kendi imzaladığımız belirtecin kabul edildiği kanıtlanır;
  edilmezse sözleşmeye tek, dar bir çağrı eklenir. Bu, işletim belgesinin "aktarıcının kodu ve sözleşmesi değişmez"
  cümlesinden adıyla ayrılıktır.
- **D10.** Firebase değerleri, kanıtlanırsa, çalışma anında sunucudan verilir: depoya proje dosyası girmez, her kurulumun
  kendi Google projesi olur.
- **D11.** Web'in arama medya mantığı ancak web'in medya bütçesi tutuyorsa ortaklaştırılır.
- **D12.** Tek, yalnız ekleyen bir şema göçü ve sözleşme imzaları erkenden; push ve erken yanıt akışları ancak gerçek bir
  telefon çaldıktan sonra dondurulur.
- **D13. Çökme ve oturum sayımı.** Uygulama her açılışta bir başlangıç işareti, temiz kapanışta bir bitiş işareti yazar
  ve bir sonraki açılışta kendi sunucumuza bildirir; işletim sisteminin verdiği çıkış nedeni eklenir. Yerel koddaki (medya,
  arama ekranı) çökmeler böyle de görünür. Hazır bir çökme hizmeti kullanılmaz.
- **D14.** Apple'a giden bildirim yalnız HTTP/2 konuşan yoldan gider: doğrudan gönderici HTTP/2 isteyecek biçimde
  düzeltilir ya da Apple bildirimleri yalnız aktarıcıdan geçer; S5 hangisi olduğunu gösterir.

## 4. Denemeler ve iş paketleri

### Denemeler (dalga 0)
Sınırlar ölçümden önce yazılır; adı konmuş bir değişiklikle bir yeniden deneme; karar "devam / sınırla devam / dur" olarak
`docs/m6-measurements.md`'ye yazılır.

- **S1 çekirdek** (hesap ve telefon istemez; onayla başlar). "Devam": çekirdek Android ve iOS'ta Hermes altında, mobile özel
  mantık olmadan yüklenir (`Intl`'in eksik parçaları ve yükleme özeti dahil); depolama uygunluğu %100; tek React; pnpm
  düzeni değişmez; web ve masaüstü sınamaları ve boyut sınırları tutar; 50 duraklat-sürdür turunda kayıp 0, çift 0. Çareyle
  birlikte izin verilen sınır: 100 MB'lık yükleme 100 MB bellek artışı içinde.
- **S2 varlık** (Android telefon; iPhone sonra). Askıya alınmış telefon ne kadar süre bağlı görünüyor; kapatma tamamlanıyor
  mu; "bağlı kal" hizmeti bir kez ölçülür. Çekirdek değişiklikleri kesinleşmeden ve D1'in biçimi seçilmeden önce.
- **S3 güven ve oturum açma** (K3, K4). Yedi yer: uygulamanın HTTP'si, soket, sistem tarayıcısı, `yanki://` ile dönüş,
  bildirim kodu, arama sinyalleşmesi, medya bağlantısı (TURN/TLS). Kurumun kendi kökü, denetim olarak genel sertifika,
  bilinmeyen kök reddedilir. "Devam": hepsi çalışır, tarayıcıyla giriş platform başına 20/20.
- **S4 arama medyası** (telefon ister, push hesabı istemez; en geç dalga 1'in yanında). On dakika kilitli ekran, ses
  yolları, araya giren telefon araması, Wi-Fi'dan mobil veriye geçiş.
- **S5 bildirim ve zil.** Önce Android ayağı; Mac ve hesap gelince iOS. Önce bildirimin ulaşması (D14'ün sorusuyla), sonra
  zil. callkeep ile expo-callkit-telecom karşılaştırılır; üçüncü yol kendi küçük yerel modülümüzdür. "Devam": durum başına
  19/20 zil 4 sn içinde, yanıttan sonra 19/20'de ses 5 sn içinde, soğuk açılışta reddetme çalışır. (Çıkış satırı 7 daha
  serttir: bkz. §1.4'ün sonu.)

### Kapılar (hangi iş hangi denemeyi bekler)
- **Ekransız zemin (dalga 1):** onayınız ve S1'in başlamış olması; S1 "dur" derse durur.
- **Ekranlar (dalga 2):** S1 "devam" ve sizin sözünüz (size tek sayfa: biten denemelerin sonucu, açık kalanların adı).
  Oturum açma paketi S3'ün Android ayağını; bildirim paketleri hesapları, çıkışı ve S5'in Android bildirim ayağını bekler.
- **Android aramaları (dalga 3):** S4 ve S5'in Android zil ayağı.
- **iPhone (dalga 4):** Apple'ın ön koşulları ve S5'in iOS ayağı.

### Dalgalar (40 paket, ayrıca pilot ve denetim; aynı anda en çok iki ağır paket)
- **Dalga 0, kanıt (8):** `m6-docs-align` (lider: §0'ın dört çelişkisi), `m6-ci-mobile`, `m6-spike-core`, `-presence`,
  `-trust`, `-media`, `-ring-android`, `-ring-ios`.
  *Biter:* imzasız Android ve iOS derlemeleri yeşil, S1 kararı yazılı.
- **Dalga 1, ekransız zemin (8):** `m6-schema-contracts`, `m6-missed-record`, `m6-devices`, `m6-core-lifecycle`,
  `m6-core-early-answer`, `m6-core-oidc`, `m6-storage-sqlite`, `m6-headless`.
  *Biter:* ekransız bir telefon istemcisi (gerçek çekirdek, SQLite) Windows koşucusunda gerçek bir düğüme karşı 1.000
  uyut-uyandır turunu kayıpsız yapar ve bağlantısı kurulmadan bir aramayı yanıtlar.
- **Dalga 2, günlük Android uygulaması (11):** `m6-shell`, `m6-signin-lock`, `m6-lists-find`, `m6-chat`, `m6-files`,
  `m6-crash-count`, `m6-push-senders`, `m6-push-relay-provider`, `m6-push-rule`, `m6-notify-android`, `m6-hand-check`.
  *Biter:* birkaç gün elde kullanılır, bulgular düzeltilir.
- **Dalga 3, Android aramaları (5):** `m6-call-media`, `m6-call-screens`, `m6-meeting-view`, `m6-ring-android`,
  `m6-call-network`. *Biter:* ilk tam zil ve arama ölçümü.
- **Dalga 4, iPhone (4):** `m6-ios-build`, `m6-ios-parity`, `m6-ios-notify`, `m6-ios-ring`.
  *Biter:* aynı ölçüm iPhone'da, ya da §1.3'ün ilgili satırı.
- **Dalga 5, kanıt (4):** `m6-integration` (Maestro, sözleşmenin dondurulması, bildirimler), `m6-packaging-mdm`,
  `m6-measure`, `m6-operations`; sonra pilot ve bağımsız denetim. C bölümü ancak hepsi tutarsa.

Arayüz akışları CI'da sahte bir sunucuyla konuşur; gerçek düğümle yalnız ekransız akış karşılaşır.

## 5. İncelemecinin bakacağı noktalar
Telefonun askıdayken "bağlı" görünmesi yüzünden kaçan zil; aynı aramanın iki kez çalması; bildirim yükünde okunabilir veri;
güvenli deponun kilit açılmadan okunması; oturum bitince verinin silinmemesi; çekirdekte mobil için açılan her dikişin web
ve masaüstü akışlarını bozmaması (her adımda onların akışları koşar); gönderim ve yayılım sıcak yollarına telefon push'unun
eklediği yük.

## 6. Ölçüm kuralları
M3–M5'in kuralları geçerlidir (sınır ölçümden önce yazılır; bir koşu bir kez yapılır ve ne gösterirse o kalır; gerçek aygıt
ölçümü telefon modeli ve ağ türüyle birlikte kaydedilir; kayıtlarda makine, kişi ve adres adı yer almaz).

## 7. Maliyet ve süre
- **Tarih verilemez.** Takvimi dış kalemler belirler: Apple kuruluş hesabı ve D-U-N-S numarası haftalar sürebilir; Mac ve
  telefonlar; ağ yolu; çıkış izni.
- **Büyüklük:** 40 paket, M5'in planlanan 32'sinden büyük. plan-v1'in "altı hafta"sı yinelenmez.
- **Para (ödemeden önce yeniden bakılacak, doğrulanmadı):** Apple yılda yaklaşık 99 $, Google Play bir kez yaklaşık 25 $;
  ödünç alınamıyorsa bir Mac ve telefonlar. Bulut harcaması ancak sizin kararınızla (K3'ün yedeği).
- **Bir kişinin zamanı:** ölçüm turları için platform başına tahminen iki–üç gün (doğrulanmadı).

## 8. Riskler (önem sırasıyla)
1. Dış kalemler gelmez ya da geç gelir: §1.3'ün tablosu ve tarihleri bunun içindir.
2. Çekirdek React Native altında çalışmaz ya da tek React sürümü pnpm düzeniyle bağdaşmaz: S1, ilk iş.
3. Kapalı iPhone 4 sn'de çalmaz (aktarıcı üzerinden bunun ulaşılabilir olduğuna dair kanıt yok): S5; olmazsa §1.3.
4. Sağlayıcı bildirimi kabul eder ama telefona geç ulaştırır ya da hiç ulaştırmaz (üreticilerin pil tasarrufu): ölçümlerde
   ayrı sayılır; ikinci bir Android üreticisi bunun için istenir (K3).
5. Kurumun kendi sertifika yetkilisi uygulamanın her parçasında (özellikle medya bağlantısının yerel kodunda) kabul edilmez: S3.
6. Aynı VPN adresinin arkasındaki çok telefon oturum açma sınırını paylaşır (bugünkü ayar adres ve düğüm başına beş dakikada
   20 deneme; doğrulanacak): toplu geçiş sabahında parola formu kilitlenebilir. `m6-signin-lock` ölçer ve bilinen VPN
   adresleri için ayarı önerir; `m6-operations` yazar.
7. Çekirdek değişiklikleri web ve masaüstü aramalarına dokunur: her adımda onların akışları.
8. Android imzalama anahtarı yitirilirse uygulama yeniden kurulmak zorunda kalır: yedeği sizdedir (K2).
9. Google'ın geliştirici doğrulaması doğrudan kurulumu engelleyebilir (doğrulanmadı): K2'den önce bakılır.
10. Apple'ın incelemesi dışarıdan ulaşılabilen bir deneme sunucusu isteyebilir; şirket içi bir ürünün bunu nasıl sağlayacağı
    kararlaştırılmadı.

## 9. Bu planın dayandığı, kimsenin doğrulamadığı olgular
Aşağıdakiler okuyucuların üretici sayfalarından ve genel bilgiden aktardıklarıdır; hiçbiri burada denenmedi. Denemeler
bunları sırayla ya doğrular ya da planı değiştirir.

- Hiçbir belge bir Apple hesabının, D-U-N-S numarasının, Firebase projesinin, Mac'in, iPhone'un, Android telefonun, MDM'in
  ya da sınama ADFS'inin var olduğunu söylemez. Bir telefonun laboratuvar ya da pilot düğümüne ulaşabildiği bir ağ yolu
  bugün yoktur.
- Çekirdek Hermes'te hiç çalışmadı: `TextDecoder`, 64 bit sayılar, düzenli ifadelerin bazı özellikleri, Web Crypto ve
  `Intl`'in çoğul, göreli zaman ve liste parçaları varsayımdır. Expo ve React Native'in güncel sürümleri ile çalışma
  alanının React sürümü arasındaki uyum, Metro'nun paketlerin içe aktarma yollarını çözmesi ve TypeScript 5.9 ile Expo
  şablonları denenmedi.
- SQLite kitaplığının seçimi (op-sqlite ya da expo-sqlite), 64 bit sayıları ve toplu yazmaları çekirdeğin depolama
  sözleşmesine göre.
- 8 MiB'lik yükleme parçalarını React Native'in `fetch`'iyle göndermenin belleği ve hızı.
- Google'ın FCM için kendi imzaladığımız belirteci kabul edip etmediği; Firebase değerlerinin çalışma anında verilebilmesi;
  telefonun arka plan ya da bildirim kodunun web push biçimli yükü zamanında çözebilmesi.
- Aktarıcıdan Apple'a HTTP/2 yalnız koddan okundu, denenmedi; doğrudan gönderici bugün HTTP/1.1 konuşur.
- Askıdaki telefonun yaklaşık 75 sn bağlı göründüğü, 25 sn'lik ping ve 50 sn'lik zaman aşımından türetildi; ölçülmedi.
- Apple'ın kuralları (her VoIP push bir arama göstermeli; yinelenen ihlaller uygulamanın push'unu keser; yeni iOS
  sürümlerinde istisnalar) üretici sayfalarından okundu, denenmedi.
- callkeep'in güncel React Native ve LiveKit ile çalışması; expo-callkit-telecom'un bildirilen kusurları (iOS'ta LiveKit
  ile bağlama hatası, soğuk açılışta reddetmenin yitmesi); LiveKit sesinin kilitli ekranda sürmesi, ses yolları, araya giren
  arama ve ağ değişiminden sonra toparlanma.
- Android'in doğrudan kurulan paketlere tam ekran arama izni; üreticilerin pil tasarrufu davranışı; güvenli deponun ilk
  kilit açılışından önceki ve sonraki erişimi; Android'in 2027'de başlayacağı bildirilen geliştirici doğrulaması.
- Fiyatlar, sınırlar ve süreler (Apple, Google Play, TestFlight, Expo derleme hizmeti, D-U-N-S, Apple incelemesi).
- Ücretsiz macOS ve Android koşucuları deponun herkese açık kalmasına bağlıdır; iş süreleri ve öykünücü kararlılığı tahmindir.
- Bütün telefon hız sınırları (soğuk açılış, sohbet açılışı, kaydırma), 5 sn'lik yanıt sınırı ve 7. satırın 8 sn'lik üst
  sınırı öneridir; plan-v1 §6'da telefon satırı yoktur.
- Sunucunun biten oturumun kaydını yedi gün tuttuğu ve oturum açma sınırının beş dakikada 20 deneme olduğu okuyucuların
  koddan aktardığıdır; ilgili paketler ilk iş olarak doğrular.
- Bir kişinin ölçümlere ayıracağı süre (platform başına iki–üç gün) ve 40 paketlik büyüklük tahmindir.
