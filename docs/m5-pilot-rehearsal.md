# Pilot provası (laboratuvar, 2026-12-21, `m5-pilot-rehearsal`)

Sınanan şey `docs/pilot.md`'dir: pilot, laboratuvarda, yalnız o kılavuzu okuyan bir yöneticinin yapacağı gibi kuruldu;
kılavuzun söz verdikleri kişisiz koşabildiği kadar koşturuldu; kılavuzun yanlış, eksik ya da sessiz olduğu her yer
kılavuzda düzeltildi. Kurulum sahibin kendi denemesi ve pilot için **ayakta bırakıldı**. Ölçümler `docs/m5-measurements.md`
§21'dedir.

Laboratuvar geliştirme makinesinin üstündeki üç Hyper-V sanal makinesidir (düğüm: sekiz işlemci, 16 GB; SQL: sekiz işlemci,
16 GB; istemci: dört işlemci, 6 GB), hepsi Windows Server 2025 ve etki alanı üyesi; **istemciler sunucu işletim
sistemidir ve hiçbir ekranda kimse yoktu**. Tarayıcılar başsız Edge 159, masaüstü uygulaması kabuğun sınama derlemesidir
(kopyalanıp çalıştırıldı, kurulmadı); aygıtlar sahte, ses kapalı.

## Şirketin sağlayacaklarının yerine konanlar (adlı yerine koymalar; kılavuza karşı bulgu değildir)

Hizmet hesabı gMSA yerine LocalSystem; DNS adı yerine düğümün adresi (SPN yok, Windows ile sessiz giriş yok: herkes formla
girdi); kurumun yetkilisi yerine betikle üretilmiş bir sınama kökü (açık sertifikası düğümün ve istemcinin güvenilen
köklerinde; sertifikalar 120 gün geçerli); boş veritabanını DBA yerine biz açtık (düğümün makine hesabına okuma ve yazma);
şifreli birim yerine düğümün varsayılan veri klasörü; dosya payı yok ve **dosyalar kapalı** (dosyaların
tarama kanıtı standart sınama metnidir ve M5'te laboratuvarda hiç yazılmaz); push kapalı (A5);
TURN/TLS kılavuzun (b-ii) biçiminde düğümün adresinde; medya düğümü ürünle aynı makinede; medya düğümünün kabul testi
pilot sunucusunda koştu (kılavuz bunu atılabilir bir makineye söyler; burada kurulumdan önce aynı makinede koştu ve kendi
izlerini temizledi).

## Kılavuzun bölüm bölüm yürütülmesi

| Bölüm | Ne yapıldı | Yazıldığı gibi çalıştı mı | Bilinmesi gereken, kılavuzda yazmayan (düzeltildi) |
| --- | --- | --- | --- |
| 2 | `Test-YankiPrerequisites.ps1` | Evet: 8 Pass, 3 Warn, 0 Fail | `Warn` satırlarının durdurmadığı; betiğin medya düğümünü denetlemediği |
| 3.1 | Yayın klasörü (web, `dotnet publish`, lisanslar) | Evet | — |
| 3.2 | `Install-Yanki.ps1 -WhatIf`, sonra gerçek kurulum (11 sn, 0) | Evet | Kuru çalıştırmanın `Set Alias` satırları; **kurulumun sonundaki `doctor`'ın `keyring` Error ve dört Warning vermesi ve betiğin "not healthy" deyip 0 ile bitmesinin bu noktada beklendiği** |
| 3.3 | `yanki search status` | Evet: hazır | — |
| 3.4 | `appsettings.Local.json`, `config validate`, `Restart-Service`, 3805 | Evet | Yeniden başlatmanın boşaltma yüzünden ~30 sn sürmesi; bir günün logunun birden çok dosyada olması |
| 3.5 | AD kaynağı (`identity-source add`), `doctor` (0 Error, 3 Warning), `readyz` 200, hata bayrağı TRUE | Evet | Prova dosyasız koştu: dosyaların tarama kanıtı standart sınama metnidir ve M5'te laboratuvarda hiç yazılmaz |
| 3.6 | `qfailure` ve `qfailureflag`; bakım penceresi gibi, süreci zorla bitirip yeniden başlamayı görmek | Bayrak evet; kılavuz pilot düğümünde başka bir denetim yolu vermiyordu | Pilot düğümünde nasıl denetleneceği (çökme yolu: 7031, 5 sn sonra 7036, `readyz` 200 6,9 sn sonra; tatbikat A2'ye göre yapılmaz) |
| 3.7 | Kabul testi iki kez (`docs/m5-measurements.md` §21), `Get-LiveKit.ps1 -SourceDir`, `-NoStart`, `livekit.yaml`, başlatma, `set-key`, `doctor` | Evet: `media-nodes` OK, webhook geldi; 0 Error, 2 Warning (dosyalar kapalı) | PEM'lerin konacağı klasörü 2. adımın açtığı; `-NoStart`'ın kuralları şimdiden açtığı |
| 3.8 | (b-ii): Yankı 8443'te, TURN/TLS aynı adresin 443'ünde; 443 boştu | Evet (7. satırın iki yönü TLS aktarımında) | — |
| 4 | Formla ilk giriş: bir yönetici, iki sıradan kişi; admin paneli; sıradan kişiye `/admin` "bulunamadı" | Evet | — |
| 6.1 | "Kayıp denetimi" ekranı (12 satır, 0 başarısız) | Evet | **Web oturumlarında Platform "unknown", Sürüm "—"** (SQL'de 0 ve boş; kusurdu, düzeltildi: kılavuzda kapanan A13) |
| 6.3 | İstemci hataları (kayıt yok), Düğümler, Metrikler, Arama dizini, Medya düğümleri, Süren aramalar (boş); Uygulama ve Sistem günlükleri | Evet | Kendi başına sorun olmayan Warning'ler: 61496 (kurulum), 2302 (3.4'ten önce), **4303 her açılışta** (dosyasız düğüm: tarama açık, kanıt yok; tasarım gereği, `docs/operations.md` §14 ve §12.5'te vardı, dosyasız düğümdeki hâli artık `docs/pilot.md` §6.3'te) |
| 6.4–6.6 | Kılavuzun SQL sorguları, logdaki arama olayları, LiveKit'in günlükleri | SQL'inki evet; **log komutu ve kişinin aranması hayır** | **6.5'in log komutu tek dosya adıyla günün hiçbir olayını bulmadı** (`*` gerekir); **6.6'da `user_name` UPN tutar**, kısa adla sorgu boş döner |
| 7–9 | Okundu; kaldırma yapılmadı (kurulum ayakta kalır). §7 aynı gün sonra, ayrı bir koşuda yürütüldü: aşağıda "Yükseltme (§7)" | — | 1. bölümün 10. maddesine güncelleme turunun eksiksiz listesi eklendi |

Bir yöneticiyi durduracak üç düzeltme: kurulumun sonundaki `doctor`'ın beklenen hatası (3.2), 6.5'in log komutunun tek
dosyaya bakması ve 6.6'nın kısa adla kişi araması. Toplam on dört düzeltme (`docs/pilot.md`, bu dalın farkı) ve
`docs/operations.md` §4.2'de kabul testinin cümlesi.

## Kılavuzun söz verdikleri, kişisiz

- **Giriş ve admin paneli**: üç kişi formla girdi (giriş sayfası Windows düğmesini ve formu gösterdi); yönetici grubunun
  üyesi panelin on dört ekranını listede gördü ve sekizini açtı (6.3 ve 6.5'in ekranları, Oturumlar).
- **Mesajlar**: gönderildi ("Gönderildi"), karşıda göründü, okundu (sayfa odaklıyken; sunucuda okuma imleci son mesajda),
  bahsetme seçiciden yapıldı ve karşıda "sizden bahsediyor" ile göründü, arama sayfası mesajı buldu. Dosyalar kapalıydı.
- **Bire bir arama**: kabuk ile tarayıcı arasında iki yönde ses ve görüntü, kapatıldı (üç arama); 7. satırın serileri 70
  arama daha (Edge ve kabuk).
- **Üç kişilik toplantı**: konuşmanın başlığından başlatıldı, ikisi banttan ve ön izleme ekranından katıldı; iki kamera
  açıldı; üçüncü kişi kendi sekmesini paylaştı, öteki ikisi 1256×660 paylaşımı ve birbirinin görüntüsünü aldı; paylaşım
  durduruldu, herkes ayrıldı. (Paylaşan tarayıcının mikrofonu düzenekte verilemedi; arayüz "Yeniden dene" gösterdi.)
- **Reddedilen arama** iki yanda "Arama, reddedildi" kartı; **cevapsız arama** 30 sn çaldı, iki yanda "Arama, yanıtlanmadı"
  kartı.
- **3.6**: süreç zorla bitirildi, servis 5 sn sonra yeniden başladı, `readyz` 6,9 sn sonra 200.
- **Günün işi** (bir "sabah", bugünün UTC günüyle): 6.1, 6.3 ve 6.5 yazıldığı gibi; SQL'de günün aramaları türe ve sonuca göre
  (bire bir: 73 tamamlandı, 1 cevapsız, 1 reddedildi; toplantı: 5 tamamlandı), başarısız (5) 0, asılı arama 0.

## 6.7'nin listesi

| Madde | Laboratuvarda gösterilen | Kişiye kalan |
| --- | --- | --- |
| Gerçek zil bildirimi ve düğmeleri | Kabuğun kaydettiği bildirim ve Yanıtla dikişi (`docs/m5-measurements.md` §19); bu provada 38 arama kabukta böyle yanıtlandı | Windows'un çizdiği bildirim, iki düğme, pencerenin öne gelmemesi, "Rahatsız etmeyin" (yedi adım) |
| Masaüstünden ekran paylaşımı | Yok (WebView2'nin seçicisi kişi ister); tarayıcıdan sekme paylaşımı gösterildi | Seçicinin listesi, öteki tarafta görüntü, durdurma |
| Tarayıcıda zilin sesi | Görsel zil (gelen arama kutusu) her aramada; ses yok (sessiz, kulak yok) | Üç durum, tıklanmış ve tıklanmamış sekme |
| Yönetici olmayan kişinin kurulumu ve güncellemesi | Denenmedi (sunucu işletim sistemi, kurulum ilkesi değişmez). Pilota özel güncelleme anahtarı üretildi, düğüm ona güveniyor | Kurulum, güncellemenin yayımı ve gelişi (`docs/pilot.md` §1 madde 10'daki liste) |
| Kişinin oturumuna bağlı davranışlar | Yok (oturum 0'da pencere görünür sayılmaz, §19) | Bir haftalık kullanım |
| Arama kalitesi | İlk çözülen karelerin zamanı ve kare sayıları | Kulakla ve gözle |
| Tarayıcı kısayolları | Yok | Katılımcılara sorulur |
| Windows parola sordu mu | Hiçbir tarayıcı ve kabuk bir kimlik penceresi açmadı (oturum 0'da görülemezdi de) | İlk açılışlar |
| Masaüstü sayfasının çökmesi | Kışkırtılmadı | Kendiliğinden olursa |

## Sahibin kendi denemesi için

Düğüm sahibin bilgisayarından adresiyle ve 8443'ten ulaşılır (TCP bağlantısı 9 ms). Sahibin tarayıcısı sınama köküne
güvenmez: uyarıyı geçmek gerekir. Kökü tanımayan bir laboratuvar tarayıcısıyla aynısı denendi: uyarı geçildikten sonra
formla giriş çalıştı, sayfa güvenli bağlamdır, kamera ve mikrofon verildi ve bir arama iki yönde ses ve görüntü taşıdı
(UDP). O tarayıcıdan TURN/TLS çalışmaz (sertifikaya güvenmez): kısıtlı ağ sahibin tarayıcısından denenemez. Laboratuvarda bir
**yanıtlayan katılımcı** ayakta bırakıldı: bir sınama kullanıcısı, gelen her aramayı iki saniye sonra sahte kamerayla
yanıtlar ve karşı taraf kapatana kadar kalır. İstemci VM'inin bir yeniden başlatılmasından sağ çıkmaz (sıradan bir
süreçtir; ne görev ne servis): sahibin denemesinden önce durumu denetlenir ve gerekirse yeniden başlatılır (komutlar
laboratuvarın devir notundadır). Sınama kullanıcılarının parolaları hiçbir yerde yazılı değildir; sahip girmek
için kendi dizin araçlarıyla bir sınama kullanıcısına parola verir.

## Yükseltme (§7)

Aynı gün (17:52Z), provanın ayakta bıraktığı kurulum `docs/pilot.md` §7'nin yazdığı gibi, o günün `main`'ine yükseltildi
(`m5-lab-upgrade`): yeni yayın §3.1'deki gibi kuruldu, `Stop-Service Yanki`, sonra yeni sürümün
`.\deploy\windows\Install-Yanki.ps1 -SourceDir <yeni-yayın> -DataDir <veri klasörü>`. İki yapı arasında göç ve sunucu kodu
farkı yoktu (fark: istemcinin kayıp denetimi raporları, A13); kılavuz yedek söylemediği için yedek alınmadı. Yükseltme
boyunca bir bire bir arama sürdü: SQL VM'indeki tarayıcı yanıtlayan katılımcıyı aradı, iki sayfa da saniyede bir okundu
(çözülen kare, ses örneği, bağlantıların durumu, sayfanın gösterdiği yazılar, sayfanın WebSocket açılış ve kapanışları).
Düğümün `readyz`'i yarım saniyede bir yoklandı.

| Ne | Görülen |
| --- | --- |
| Düğümün yokluğu | `Stop-Service` 30,1 sn (boşaltma; `readyz` 503); hiç yanıt yok ~5 sn; komut 11 sn, 0; `readyz` 200 `Stop-Service`'ten **36 sn** sonra (3857) |
| `migrate` | "Database exists. Applied: 10, pending: 0. Nothing to do; the database is up to date." |
| `doctor` (komutun sonunda ve sonra) | 23 denetim, 0 Error, 2 Warning (dosyasız düğümün `files-share` ve `files-scanner`'ı); `media-nodes` OK, webhook geldi; hata bayrağı TRUE |
| Güvenlik duvarı | Var olan kural "updated"; üç makinenin kural listesi önce ve sonra aynı |
| Süren arama: ses ve görüntü | İki yanda da hiç durmadı: yanıttan kapatmaya her saniye yeni kare ve yeni ses örneği; medya bağlantısı hep bağlı |
| Süren arama: sayfalar | Boşaltmanın başında medya sinyali ve uygulama bağlantısı kapandı; arama penceresinde "Yeniden bağlanıyor…", üstte "Bağlanıyor…" (~40 sn, başka ileti yok). Medya sinyali her denemede 503 aldı, sekizinci deneme `readyz` 200'den 0–1,5 sn sonra tuttu; uygulama bağlantısı 4–6 sn sonra döndü, yazılar kalktı |
| Süren arama: sunucu | Arama "sürüyor", iki koltuk "katıldı" kaldı, "ayrıldı" sayılan olmadı (5119 yok); kapatınca "tamamlandı" (koltuklar 155 ve 153 sn) |
| Sonra | Yeni bir arama yanıtlayan katılımcıya gitti (ses 2,7 sn, görüntü 2,9 sn); admin panelinde düğümün "Başlama" zamanı yeni, sürümü yine "0.1.0" |
| Eski sekme | Yeniden yüklenmeden Ayarlar ve Arama açıldı (parçaların adı değişmemişti): "parça yüklenemedi" iletisi çıkmadı |
| Kayıp denetimi | Yükseltmeden sonra formla açılan üç web oturumunun satırı Platform "web", Sürüm "0.1.0"; önceki satırlar "unknown" / "—" kaldı |

Kılavuzda düzeltilenler (`docs/pilot.md` §7, §0 A13, §6.1; `docs/operations.md` §6): pencereden önce veritabanı yedeği ve
yeni sürümün `deploy\windows`'u (sessizdi); beklenen süreler, `migrate`'in göçsüz çıktısı, güvenlik duvarı satırı ve
çıktının yığın yığın gelmesi (inceydi); **admin panelinin ve `doctor`'ın sürümü aynı numaralı iki yapıyı ayırmaz**, yapıyı
`yanki.exe`'nin `ProductVersion`'ı söyler (yanlıştı: "sürüm yeni sürüm" denetlenemiyordu); **açık sekme eski kodu yeniden
yüklenene kadar çalıştırır** ve yalnız değişmiş bir parçayı isteyince bir şey der, istemci düzeltmesi yeniden yüklemeyle gelir
(yanlıştı); yükseltme günü açık oturumların kayıp denetimi satırı eski istemcinin değerleriyle kalır (sessizdi); süren arama
cümlesinin yerine bu ölçüm, temkinli biçimde, ve medya istemcisinin yeniden deneme bütçesi (~45 sn) aşılırsa ne olacağının
denenmediği; işletim kılavuzunun 6. adımındaki `doctor`'a `--data-dir` ve `ProductVersion`. Toplam sekiz düzeltme.

**İkinci koşu (2026-12-25, `m5-lab-owner-desk`).** Kurulum §7'nin bugünkü hâliyle o günün `main`'ine bir kez daha
yükseltildi, yine süren bir bire bir aramayla ve aynı okumalarla; bu kez pencereden önce yalnız kopya (`COPY_ONLY`) tam yedek
alındı ve doğrulandı (geri yüklenmedi). Aynı kalanlar: `Stop-Service` 30,3 sn; komut 11 sn, 0; `readyz` 200 36,2 sn sonra,
hiç yanıt yok ~6 sn; `migrate` "Applied: 10, pending: 0"; `doctor` 0 Error, 2 Warning; kural listeleri aynı; ses ve görüntü
iki yanda hiç durmadı; sunucuda arama ve iki koltuk sürdü (koltuklar 124 ve 122 sn, "tamamlandı"). Farklı olanlar: arayanın
sayfasında medya sinyalini **onuncu ve son deneme** geri getirdi (`readyz` 200'den 0,5 sn sonra; yanıtlayanda sekizincisi, 2 sn
sonra); arayanın uygulama bağlantısı `readyz` 200'den 23 sn sonra döndü ("Bağlanıyor…" 60 sn; yanıtlayanda 2 sn). `docs/pilot.md` §7'nin
sayıları artık iki koşunun aralığıdır ve deneme payının inceliğini söyler. Sonra yeni bir arama kuruldu (ses 2,7 sn, görüntü
3,0 sn).

## Masaüstü oturumu yönetim ekranlarında (2026-12-25)

P76'nın laboratuvara bıraktığı bakış. Kabuğun sınama derlemesi istemci VM'inde, ekranında kimse olmayan bir oturumda, yönetici
olmayan bir sınama kullanıcısıyla formla oturum açtı:

- **Kayıp denetimi**: yeni oturumun satırı Platform "windows", Sürüm "0.1.0" (denetim girişten 2 sn sonra tamamlandı); aynı
  günün tarayıcı satırları "web". **İstemci hataları**: kayıt yok, yani kabuktan gelen bir satır görülemedi.
- **Oturumlar**: "Tarayıcı ya da uygulama" sütunu tarayıcı metninin tamamını gösterir ve kabuğunki
  `Mozilla/5.0 (Windows NT 10.0; Win64; x64) … Chrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0`'dır. Uygulamanın adı ya da
  sürümü geçmez. Laboratuvarın Edge'inden tek farkı, onun başsız çalıştığı için `HeadlessChrome` demesidir; yani P76'nın
  dediği gibi liste masaüstü oturumunu ayırt etmez.
- **Başlangıç ekranının kendiliğinden yenilemesi**: görülmedi; açık sayfalar yükseltme boyunca oturumlarını korudu,
  yapay bir düzen kurulmadı.
- **Windows'un kimlik penceresi** (P51 f): kabuğun giriş sayfası sessiz Windows girişini denerken aynı saniyede makinenin
  etkileşimli oturumunda Windows'un kimlik penceresinin süreci başladı. Pencere görülmedi ve dokunulmadı; formla giriş yine de
  yapıldı. Düğüme adresle gidilen ve `AuthServerAllowlist` verilmeyen bir kurulumda kişinin ilk açılışta bir Windows kimlik
  penceresi görmesi beklenmelidir ("İptal", sonra form).

## Yapılamayanlar

Kişi gerektiren her şey (yukarıdaki tablo); dosyalar (kapalı); push (kapalı); kurulu masaüstü uygulaması ve güncelleme turu;
kaldırma (kurulum pilot için ayakta). Yükseltmede: göçlü bir yükseltme, medya istemcisinin denemelerinden uzun bir pencere, toplantı ve masaüstü
uygulaması süren aramada, MSI yolu ve geri alma denenmedi.
