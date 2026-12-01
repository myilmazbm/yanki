# Yankı M3 pilotu: düzenek ve kayıt

Durum: düzenek hazır ve kısa bir duman koşusundan geçti (aşağıda "Deneme koşusu"); UTC gün dönümünü içeren deneme ve hafta
henüz başlamadı, tablo boştur.

Bu belge M3'ün çıkış kriterinin 8. satırının (`docs/m3-plan.md` §1.3: **20 istemci, bir hafta, kayıp 0**) kaydıdır. Biçim
sahibin 2026-12-01 yanıtlarından sonra liderin P21 kararıdır; kuralın kendisi `docs/protocol.md` "Kayıp denetimi özeti
(T12)", raporun okunuşu `docs/pilot.md` §6'dır. Gerçek bir sunucuya kurulum ve dizinle oturum açma bu biçimde sınanmaz:
ikisi gerçek pilotla birlikte M4'ün başına adlandırılmış istisna olarak geçer (P21 (b)).

## 1. Biçim (P21)

- **Yer:** sahip başka bir yer seçene kadar geliştirme makinesi. Tek düğüm (roller `api,worker,search`, `Production`
  ortamı, kayıp denetimi açık: `Yanki:Operations:LossAuditEnabled=true`), depodan yayınlanmış bir derlemeden **süreç
  olarak** çalışır: hizmet yok, MSI yok, ProgramData'ya yazma yok, güvenlik duvarı ya da başka bir sistem ayarı yok.
  Düğüm yalnız `127.0.0.1`'de dinler. Veritabanı pilotun kendi LocalDB örneğindedir; dosyaları çalışma klasöründedir.
- **Taban katman: 20 betikli istemci.** Her biri web uygulamasının üretim derlemesini gerçek bir tarayıcıda koşturur
  (kurulu Edge ve Chrome, başsız, yarı yarıya; hiçbir şey indirilmez): gerçek `@yanki/core`, gerçek yerel depo, web veri
  katmanının kendi kayıp denetimi zamanlaması. Her istemcinin kalıcı bir tarayıcı profili vardır; durdurma, sürdürme ve
  yükseltme profili korur (yerel depo, giden kutusu, ayarlar). Oturum uçtan uca düzeneğin yolundan açılır: tohumlanmış
  oturum, oturum çerezi olarak (`clients/apps/web/e2e/flows/fixtures.ts`). İstemciler insan hızında, gün boyu ve
  aralarla çalışır: doğrudan, grup ve kanal sohbetlerinde mesaj, thread yanıtı, tepki, düzenleme, silme, bahsetme, okuma,
  arada arama, arada yeni grup, takım ve kanal; bağlantının kopup dönmesi, sekmenin kapanıp açılması, ikinci sekme
  (bazen devralarak). Her şey arayüzden yapılır; düzenek kişi adına API çağırmaz, uygulamanın deposuna dokunmaz.
- **Bir şey başarısız olunca** istemci bir insanın yapacağını yapar ve olay günlüğe yazılır: gönderilemeyen mesajı
  "Yeniden gönder" ile yeniden gönderir (aynı mesaj için en çok üç kez; sonra olduğu gibi bırakır ve günlüğe
  `failed-send-left` yazar: düzenek gönderilemeyen bir mesajı **asla silmez**, çünkü silmek ürünün "çözülmemiş işlem
  hatası" sayısını düzeneğin eliyle sıfırlar ve gün olduğundan temiz görünür), reddedilen
  düzenleme, silme ya da tepkinin notunu kapatıp işi bir kez daha yapar, takılan ekranda Escape'e basar, üst üste üç
  başarısızlıkta sayfayı yeniler, altıda tarayıcıyı yeniden açar, liste "Gönderilemedi" gösterirse o sohbeti açar.
  Sayıyı güzelleştirmek için hiçbir şey arayüzün dışından yapılmaz; sayan ürünün kendi kayıp denetimidir.
- **Üst katman: ajan kullanıcılar.** On koltuk: aynı düğümün on kullanıcısı daha, her biri düzeneğin açık tuttuğu bir
  tarayıcı; Sonnet ve Haiku ajanları onları `127.0.0.1`'deki küçük bir komut yüzeyinden kabukla sürer (talimat:
  `clients/tools/pilot/AGENT.md`; kişilikleri ve işleri lider yazar). Komutların her biri bir kullanıcı eylemidir (tık,
  yazı, tuş); sayfada betik çalıştıran, depoyu okuyan ya da API çağıran komut yoktur. Her komut ekranın sonraki hâlini
  erişilebilirlik ağacı olarak döner (ekran okuyucunun duyduğu metin; mesaj durumları dahil). Sahip yeri belirleyince
  birkaç gerçek kişi de katılır; kayıp denetimi hepsi için aynıdır.
- **Hafta** yedi UTC günüdür (Türkiye saatiyle 03:00'ten 03:00'e). Satırı düşüren: bir uyuşmazlık, kapsanmamış bir
  istemci-günü ya da kullanıcının çözmediği kalıcı bir işlem hatası; neden bulunup düzeltilince hafta yeniden başlar
  (P21 (d)). Makinenin yeniden başlaması koşuyu keser: o günün kapsaması eksik kalır ve kayda yazılır. Hafta içinde düğüm
  yeni bir derlemeye geçebilir; kayıt hangi gün hangi derlemenin koştuğunu yazar, kayıp 0 yükseltmenin üzerinden de
  tutmalıdır.
- **Ajanların bulguları** ürün geri bildirimidir: lider ayıklar, kusur olanlar düzeltme paketine gider. Satırı yalnız
  kayıp denetimi kapatır (P21 (e)).

## 2. Komutlar

Düzenek `clients/tools/pilot`'tadır. Çalışma klasörü depo dışındadır ve `--work <klasör>` ya da `YANKIPILOT_WORK` ile
seçilir. Pilotun her şeyi oradadır: yayınlanmış derlemeler, veritabanı dosyaları, düğümün verisi, logu ve indeksi,
tarayıcı profilleri, günlük, kanıt. Klasör dışında kalan tek şey LocalDB örneğinin kendi klasörüdür
(`%LOCALAPPDATA%\Microsoft\Microsoft SQL Server Local DB\Instances\YankiPilot-…`); `remove` onu da siler.

| Ne | Komut |
|---|---|
| Başlat (yayınla, kur, çalıştır) | `node clients/tools/pilot/src/main.ts start --work <klasör>` |
| Durum | `node <klasör>\pilot.mjs status` |
| Durdur | `node <klasör>\pilot.mjs stop` |
| Sürdür (durdurma, çökme ya da yeniden başlatmadan sonra) | `node <klasör>\pilot.mjs resume` |
| Yükselt (bu checkout'u yayınla, durdur, göç, yeni derlemeyle başlat) | `node clients/tools/pilot/src/main.ts upgrade --work <klasör>` |
| Bir günün satırını şimdi oku (biten gün için kesin, bugün için geçici) | `node <klasör>\pilot.mjs report --day 2026-12-02` |
| Bir koltuğa komut | `node <klasör>\pilot.mjs seat <n> <komut> …` (`AGENT.md`) |
| Kaldır (durdur, örneği ve klasörü sil) | `node <klasör>\pilot.mjs remove --yes` |

`start` ve `upgrade` checkout'tan çalışır (`pnpm install` yapılmış olmalı); ötekiler çalışma klasöründeki derlemeden
çalışır ve checkout'a ihtiyaç duymaz. `start` seçenekleri: `--clients 20 --seats 10` (varsayılan). `start`, `resume`
ve `upgrade` iki seçenek daha alır, ikisi de varsayılanda kapalıdır:

- `--confine 24-31`: süreçler (gözetmen, düğüm, tarayıcılar) bu mantıksal işlemcilere bağlanır ve LocalDB örneğinin
  zamanlayıcıları SQL Server'ın içinden aynı işlemcilere bağlanır (`ALTER SERVER CONFIGURATION SET PROCESS AFFINITY`,
  örnek yeniden başlatılarak; dışarıdan verilen işlemci ayarını SQL Server bir dakika içinde geri alır). Seçeneksiz bir
  başlatma bağı geri alır (`AUTO`). Yalnız makine başka bir ölçümle paylaşılırken kullanılır; hafta onsuz koşar.
- `--pause-file <dosya>`: dosya varken pilot durur (istemciler, koltuklar, düğüm, örnek; gözetmen bekler), dosya
  kalkınca kendiliğinden sürer; iki olay da günlüğe ve kayda kesinti olarak yazılır. Makine bir ölçüme ayrıldığında
  kullanılır.

**Süreçler Claude uygulamasına ve kabuğa bağlı değildir.** `resume` gözetmeni WMI ile (`Win32_Process.Create`, gizli
pencere) başlatır: gözetmenin üst süreci WMI sağlayıcısıdır, çağıranın iş nesnesinde (job) değildir, onu başlatan kabuk ya
da uygulama kapanınca yaşamaya devam eder. Düğüm ve tarayıcılar gözetmenin alt süreçleridir ve yalnız gözetmenin tuttuğu bir
iş nesnesindedir: gözetmen biterse onlar da biter, `resume` hepsini yeniden açar. WMI'nin başlattığı süreç çağıranın işlemci
bağını devralmaz; düzenek çağıranınkini ona hemen verir (paylaşılan makinede kısıtlanmış bir kabuktan başlatılan pilot aynı
işlemcilerde kalır). LocalDB örneğini kuran, durduran ya da silen komutlar (`init`, `stop`, `switch`, `remove`) da WMI ile
koşar ve çıktılarını çağırana aktarır: paketlenmiş bir uygulamanın (Claude uygulaması) kabuğu kullanıcının kayıt defterinin
özel bir kopyasını görür ve `sqllocaldb` örneklerini orada tutar; orada kurulan örnek gözetmen için yoktur (2026-12-01'de
görüldü). Böylece her komut, kim çalıştırırsa çalıştırsın, aynı örnekleri görür. Makine yeniden başlarsa ya da kullanıcı
oturumu kapatırsa pilot
durur; `resume` kaldığı yerden sürer (aynı veritabanı, aynı kullanıcılar, aynı tarayıcı profilleri) ve kesinti kayda
"önceki koşu durdurulmadan bitti" olarak geçer. Hiçbir şey kurulmaz ve yükseltme gerekmez (yönetici yetkisi gerektiren bir
adım yoktur).

**Sır:** tohumlanmış oturumların türediği sır yalnız `<klasör>\secret\run-secret`'tadır; dosyanın izni yalnız o kullanıcıya
verilmiştir (miras kapalı). Hiçbir log, günlük ya da komut çıktısı onu ya da bir oturum belirtecini yazmaz. Tarayıcı
profilleri oturum çerezini taşır (`<klasör>\profiles`). `remove` hepsini siler.

**Durdurmada ne olur:** istemciler o anki işlerini bitirir (en çok bir dakika), tarayıcılar kapanır (profiller kalır),
düğüm durdurulur, örnek durdurulur. Bir işin ortasında kalan istemci sürdürüldüğünde uygulama kendi giden kutusundan devam
eder (bekleyen gönderim yeniden yollanır; P21 (c)'nin "kaldığı yerden" sözü budur). Durdurmadan sonra makinede çalışan bir
şey kalmaz; çalışma klasörü ve (durmuş) LocalDB örneği kalır. `remove`'dan sonra ikisi de kalmaz.

## 3. Günün satırı

Gözetmen her UTC gününün satırını gün bittikten 90 dk sonra (Türkiye saatiyle 04:30; açık sekmelerin gece yarısından sonraki
denetimleri 00:05–01:05 UTC'de biter) bir kez yazar: admin API'den (`GET /api/v1/admin/loss-audit?day=…`, pilotun
yöneticisiyle, bütün sayfalar) okur, ham yanıtları `<klasör>\evidence\raw\<gün>\`'e saklar, satırı
`<klasör>\evidence\days.jsonl`'e ve tabloyu `<klasör>\evidence\table.md`'ye yazar. Rapor okunamazsa sonraki dakikalarda
yeniden dener; bir gün sonra hâlâ okunamıyorsa gün "rapor okunamadı" diye başarısız yazılır. Pilotun hiç çalışmadığı gün de
satır alır ("pilot o gün çalışmadı").

Gün şu durumların **her birinde** başarısızdır ve nedeni düz sözle yazılır (`docs/pilot.md` §6.2):

- rapor okunamadı ya da denetimin düğümde kapalı olduğunu söylüyor;
- bir istemci ya da koltuk o gün hiç çalışmadı (düzenek açık tutamadı);
- bir istemci ya da koltuk o gün açıktı (günlükte `open`/`alive`) ama raporda satırı yok, ya da satırı tamamlanmış bir
  denetim göstermiyor;
- bir satırda uyuşmazlık > 0 ya da çözülmemiş kalıcı işlem hatası > 0;
- pilotun kişilerinden olmayan bir oturumun satırı (paneli açan biri) aynı ölçüte uymuyor.

Kesintiler (durdurma, çökme, düğümün kendiliğinden düşüp yeniden başlatılması, makine ayrılması, yükseltme) satırda
yazılır; günü kendiliğinden başarısız yapmaz, kapsamayı bozduysa yukarıdaki maddeler yapar. "Derleme" sütunu o gün koşan
derlemeleri (yayın zamanı ve commit) yazar.

## 4. Kayıt (hafta başlayınca dolar)

| Gün (UTC) | Sonuç | Oturum açan / beklenen | Kapsanan | Tamamlanan denetim | Uyuşmazlık | Çözülmemiş işlem hatası | Kesintiler | Derleme | Neden |
|---|---|---|---|---|---|---|---|---|---|

Satırlar `<klasör>\evidence\table.md`'den buraya taşınır; "Neden" sütunu boş değilse gün başarısızdır.

## 5. Bulgular

Ajanların raporları ve betikli istemcilerin günlükte kalan başarısızlıkları (`<klasör>\journal\<gün>.jsonl`, `action`
olaylarından `ok: false` olanlar ve `recovery` olayları) lider ayıklayınca buraya yazılır: bulgu, kanıtı (günlük satırı,
ekran metni), kusur mu değil mi, giderse hangi pakete.

| # | Kaynak | Bulgu | Kanıt | Karar |
|---|---|---|---|---|

## 6. Deneme koşusu (m3-pilot-b)

**Duman koşusu, 2026-12-01, 13:45–14:16 UTC (31 dk).** 20 betikli istemci (10 Edge, 10 Chrome) ve 2 koltuk. Ortada bir kez
durduruldu ve sürdürüldü (13:58), bir kez aynı ürün kaynağının yeni derlemesine yükseltildi (14:00; göç "yapılacak bir şey
yok"; derlemeler yalnız düzeneğin düzeltmeleriyle ayrışır). Kanıt komutuyla (`report`) okunan gün satırı: 22/22 oturum açtı,
22 kapsandı, 22 tamamlanan denetim, uyuşmazlık 0, çözülmemiş işlem hatası 0. Denetim oturum başına UTC gününde bir kez koştuğu
için bu satır her oturumun yalnız açılıştaki hâlini denetler; gün içindeki trafiği ertesi günün 00:05–01:05 UTC denetimi
kapsar. Bunu gösterecek olan gün dönümlü deneme henüz yapılmadı.

Koşunun bulduğu ve düzeltilen düzenek hataları: LocalDB örneği paketlenmiş uygulamanın kabuğunda kurulunca gözetmen onu
göremedi (§2); son sekmesi kapanıp yeniden açılan bir tarayıcı süresiz oturum çerezini kaybedip oturum açma sayfasına düştü
(çerez artık ürününki gibi kalıcıdır); koltukta tepki seçicisi yüklenmeden aranan emoji bulunamadı; menüsünde olmayan bir
işlem 30 sn bekleyip anlamsız bir zaman aşımıyla döndü.
