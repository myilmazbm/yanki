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
şifreli birim yerine düğümün varsayılan veri klasörü; dosya payı yok ve **dosyalar kapalı** (tek düğümde yerel klasör
olurdu, ama dosyaların tarama kanıtı standart sınama metnidir ve M5'te laboratuvarda hiç yazılmaz); push kapalı (A5);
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
| 3.5 | AD kaynağı (`identity-source add`), `doctor` (0 Error, 3 Warning), `readyz` 200, hata bayrağı TRUE | Evet | Yapılandırmanın tek düğümde yerel klasörü de kabul ettiği (denenmedi; kılavuzda sınırlarıyla, pilot biçimi olup olmadığı açık) |
| 3.6 | `qfailure` ve `qfailureflag`; bakım penceresi gibi, süreci zorla bitirip yeniden başlamayı görmek | Bayrak evet; kılavuz pilot düğümünde başka bir denetim yolu vermiyordu | Pilot düğümünde nasıl denetleneceği (çökme yolu: 7031, 5 sn sonra 7036, `readyz` 200 6,9 sn sonra; tatbikat A2'ye göre yapılmaz) |
| 3.7 | Kabul testi iki kez (`docs/m5-measurements.md` §21), `Get-LiveKit.ps1 -SourceDir`, `-NoStart`, `livekit.yaml`, başlatma, `set-key`, `doctor` | Evet: `media-nodes` OK, webhook geldi; 0 Error, 2 Warning (dosyalar kapalı) | PEM'lerin konacağı klasörü 2. adımın açtığı; `-NoStart`'ın kuralları şimdiden açtığı |
| 3.8 | (b-ii): Yankı 8443'te, TURN/TLS aynı adresin 443'ünde; 443 boştu | Evet (7. satırın iki yönü TLS aktarımında) | — |
| 4 | Formla ilk giriş: bir yönetici, iki sıradan kişi; admin paneli; sıradan kişiye `/admin` "bulunamadı" | Evet | — |
| 6.1 | "Kayıp denetimi" ekranı (12 satır, 0 başarısız) | Evet | **Web oturumlarında Platform "unknown", Sürüm "—"** (SQL'de 0 ve boş; kılavuzda açık A13, kusur mu sınır mı açık) |
| 6.3 | İstemci hataları (kayıt yok), Düğümler, Metrikler, Arama dizini, Medya düğümleri, Süren aramalar (boş); Uygulama ve Sistem günlükleri | Evet | Kendi başına sorun olmayan Warning'ler: 61496 (kurulum), 2302 (3.4'ten önce), **4303 her açılışta** (dosyasız düğüm: tarama açık, kanıt yok; tasarım gereği, `docs/operations.md` §14 ve §12.5'te vardı, dosyasız düğümdeki hâli artık `docs/pilot.md` §6.3'te) |
| 6.4–6.6 | Kılavuzun SQL sorguları, logdaki arama olayları, LiveKit'in günlükleri | SQL'inki evet; **log komutu ve kişinin aranması hayır** | **6.5'in log komutu tek dosya adıyla günün hiçbir olayını bulmadı** (`*` gerekir); **6.6'da `user_name` UPN tutar**, kısa adla sorgu boş döner |
| 7–9 | Okundu; yükseltme ve kaldırma yapılmadı (kurulum ayakta kalır) | — | 1. bölümün 10. maddesine güncelleme turunun eksiksiz listesi eklendi |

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

## Yapılamayanlar

Kişi gerektiren her şey (yukarıdaki tablo); dosyalar (kapalı); push (kapalı); kurulu masaüstü uygulaması ve güncelleme turu;
yükseltme ve kaldırma (kurulum pilot için ayakta).
