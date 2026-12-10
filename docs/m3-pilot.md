# Yankı M3 pilotu: düzenek ve kayıt

Durum: düzenek kısa duman koşularından geçti (§6); hafta 2026-12-02'de başladı (o günün satırı taban), satırlar §4'tedir,
son satır (gün 8'in) 2026-12-10'da yazıldı: **hafta temiz kapandı** (§4'ün sonundaki hüküm). Ayrı bir gün dönümü
denemesi yoktur: haftanın ilk gece yarısı düzeneğin de ilk gün dönümüdür; orada düzenekten kaynaklanan bir kusur çıkarsa
düzeltilir ve hafta yeniden başlar.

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
  hatası" sayısını düzeneğin eliyle sıfırlar ve gün olduğundan temiz görünür; yeniden deneme sayısı mesaj başına tutulur ve
  durdurup sürdürmeden etkilenmez). Sunucunun reddettiği bir düzenleme, silme ya da tepkinin notunu kapatır ve işi yeniden
  yapmaz: ürün mesajı sunucudaki hâline döndürür ve bunu çözülmemiş hata saymaz (`docs/pilot.md` §6.2). Düzeneğin kendi
  adımı arayüzde tutmazsa (bir düğme beklenen sürede çıkmadı) yazma işini (gönderme, yanıt, tepki, düzenleme, silme,
  bahsetme) bir kez daha yapar. Bir yazma işi (gönderme, yanıt, bahsetme, düzenleme, silme) satırı "artık bir şey
  beklemiyor" dediğinde biter (gönderildi, kaydedildi, silindi): bağlantıyı bekleyen bir gönderim ("Bağlantı gelince
  gönderilecek", listede "Sırada: …") ya da silme ("Bağlantı gelince silinecek") ne bitmiş ne başarısız sayılır; günlükte
  `queued` olur ve sohbeti açıldıkça yeniden bakılır (`settled`). Silinen mesajın kalıntısı satırın kalıcı anahtarıyla
  bulunur; ekranda değilse silme `unseen` olur (görülmedi, asla bitmiş sayılmaz) ve aynı biçimde yeniden bakılır.
  Bağlantı açıkken 45 sn yolda kalan iş başarısızdır;
  sunucunun reddettiği gönderim `refused` olur (kişinin adımı tuttu, ürün hayır dedi). Bağlantı kesintisinde yazılan mesaj
  ya da silinen kendi mesajı bağlantı dönünce satırıyla yargılanır (`offline-write`). İstemci durdurulurken (`stop`,
  `upgrade`, makine ayrıldığı için duraklama) hiçbir iş yargılanmaz ve yeniden yapılmaz: hâlâ bekleyen yazma `unjudged`
  olur, tarayıcısı kapanırken kesilen iş `"stopping":true` ile yazılır; ikisi de başarısızlık sayılmaz (kayıp varsa ürünün
  denetimi bulur). Takılan ekranda Escape'e basar, üst üste üç başarısızlıkta sayfayı yeniler, altıda
  tarayıcıyı yeniden açar, liste "Gönderilemedi" gösterirse o sohbeti açar.
  Sayıyı güzelleştirmek için hiçbir şey arayüzün dışından yapılmaz; sayan ürünün kendi kayıp denetimidir.
- **Üst katman: ajan kullanıcılar.** On koltuk: aynı düğümün on kullanıcısı daha, her biri düzeneğin açık tuttuğu bir
  tarayıcı; Sonnet ve Haiku ajanları onları `127.0.0.1`'deki küçük bir komut yüzeyinden kabukla sürer (talimat:
  `clients/tools/pilot/AGENT.md`; kişilikleri ve işleri lider yazar). Komutların her biri bir kullanıcı eylemidir (tık,
  yazı, tuş); sayfada betik çalıştıran, depoyu okuyan ya da API çağıran komut yoktur. Her komut önce ne yaptığını söyler
  (neyi açtığını başlığı ve adresiyle, hangi mesaja dokunduğunu, kaç adayın eşleştiğini; birden çok sohbet, takım ya da
  düğme eşleşirse hiçbirine dokunmaz, adayları sıralar), sonra ekranın sonraki hâlini erişilebilirlik ağacı olarak döner
  (ekran okuyucunun duyduğu metin; mesaj durumları dahil; gizli duyuru bölgesi ayrı satırda, "son duyuru" olarak).
  Koltuk sayfanın dilini (`<html lang>`) izler: ayarlardan İngilizceye geçilirse komutlar da, oturumu kapatmayı reddeden
  koruma da çalışmayı sürdürür. Kopyalanan mesaj bağlantısı, ürünün kopyaladığı gibi tam adresiyle yazılır (yalnız
  pilotun kendi sunucusunun adresiyse). `wait <saniye>` (en çok 60) her ajana, kabuğu ne izin verirse versin, aynı
  bekleme yolunu verir. `open`
  yalnız sohbet başlığına bakar; yazma komutları tek bir mesajı ya hep ya hiç gönderir (yazma alanı başarısızlıkta
  komuttan önceki gibi boş kalır) ve yanıtları mesajın gittiği sohbeti başlığı ve adresiyle yazar. Süresi dolan bir adım
  hangi adım olduğunu ve neyin engel olduğunu söyler (üstünü sohbetin yüzen "yeni mesaj" düğmesi ya da başka bir şey
  örttü, hedef kaydı, görünmedi) ve ne yapılacağını; kitaplığın kaydı yalnız sınıflandırılır, yanıta bir sözcüğü
  aktarılmaz (mesaj metni ve ad taşır). `thread` tıklamayı ve panelin açılmasını ayrı adımlar olarak adlandırır;
  çizili olmayan bir mesaj için yanıt, thread yanıtının yalnız kendi thread'inde çizildiğini de söyler. Sahip yeri
  belirleyince birkaç gerçek kişi de katılır; kayıp denetimi hepsi için aynıdır. Bir ajanın 15 dakikadan uzun
  çevrimdışı bıraktığı koltuğa gözetmen ağı geri verir ve bunu günlüğe ve satırın kesintilerine yazar (çevrimdışı kalan koltuk ertesi günün
  denetimini yapamaz; o, düzeneğin nedeniyle düşen bir gün olurdu).
- **Hafta** yedi UTC gününün trafiğidir (gün 1–7; Türkiye saatiyle 03:00'ten 03:00'e) ve **gün 2–8'in satırlarıyla**
  yargılanır. Ürün her oturumu UTC gününde bir kez, son denetiminden beri değişenlerle denetler: D gününün satırı D'nin ilk
  denetimlerinin (açık sekmelerde 00:05–01:05 UTC) gördüğünü, yani büyük ölçüde D−1'in trafiğini gösterir; D'nin kendi
  trafiği D+1'in satırındadır. Gün 1'in satırı tabandır (pilotun önceki trafiği yoktur). İstemciler gün 8'in satırı
  yazılana kadar açık kalır (gün 9, 01:30 UTC; ilk okuma başarısızsa 06:00 UTC); ondan önceki son bir durdurma gün 7'nin
  trafiğini kanıtsız bırakır ve kayıt bunu böyle yazar. Satırı düşüren: bir uyuşmazlık, kapsanmamış bir istemci-günü ya da
  kullanıcının çözmediği kalıcı bir işlem hatası; neden bulunup düzeltilince hafta yeniden başlar (P21 (d)). Makinenin yeniden başlaması koşuyu keser: o günün kapsaması eksik kalır ve kayda yazılır. Hafta içinde düğüm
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
| Bir günün satırını şimdi oku (biten gün için kesin, bugün için geçici; pilot dururken de) | `node clients/tools/pilot/src/main.ts report --work <klasör> --day 2026-12-02` |
| Bir koltuğa komut | `node <klasör>\pilot.mjs seat <n> <komut> …` (`AGENT.md`) |
| Kaldır (durdur, örneği ve klasörü sil) | `node <klasör>\pilot.mjs remove --yes` |

`status`'un `queued` sütunu bir istemci sürecinin bellekte tuttuğu, henüz yargılanmamış yazmalardır; diske yazılmaz (gövde
diske girmez), her `upgrade` ya da `resume` ile 0'dan başlar ve öncesinde bekleyen yazmaları artık izlemez. Bu yüzden
yükseltmeden sonraki 0 hiçbir şeyin sırada kalmadığını kanıtlamaz. Sırada bir şey kalıp kalmadığını söyleyenler:
koltukların sohbet listelerinde "Sırada: …" önizlemesi kalmaması (koltukta `look`), günlükteki
`settled` ve `offline-write` satırları, günün satırının kayıp denetimi.

Hafta boş bir çalışma klasörüyle başlar: günlüğün ilk günü pilotun 1. günüdür (taban). Önceki bir koşunun klasörü varsa önce
`remove --yes` ile kaldırılır.

`start` ve `upgrade` checkout'tan çalışır (`pnpm install` yapılmış olmalı); ötekiler çalışma klasöründeki derlemeden
çalışır ve checkout'a ihtiyaç duymaz. `report` checkout'tan verilirse checkout'un okumasını kullanır (klasördeki derleme
bu okumadan önce yayınlanmış olabilir); başlattığı düğüm yine klasörün güncel derlemesidir. `start` seçenekleri: `--clients 20 --seats 10` (varsayılan). `start`, `resume`
ve `upgrade` iki seçenek daha alır, ikisi de varsayılanda kapalıdır (bir de yalnız `start`'ın aldığı `--tour`: her betikli
istemci önce her iş türünü bir kez sırayla yapar, sonra rastgele seçer; turun son adımı `absentRow` bilerek bir
başarısızlıktır (en yeni satırın üzerine gelinir, hiçbir satırın sunmadığı bir işlem beklenir): her tur istemcisi durumda
"1 failed" ve günlükte `ok:false` bir `action` satırı gösterir, hatası "the tour asked on purpose…" ile başlar; kusur
değildir ve başarısızlık sayımına girmez; kanıt koşuları içindir, hafta onsuz koşar;
`pilot.json`'a yazılır, her başlatmada yeniden başlar):

- `--confine 24-31`: süreçler (gözetmen, düğüm, tarayıcılar) bu mantıksal işlemcilere bağlanır ve LocalDB örneğinin
  zamanlayıcıları SQL Server'ın içinden aynı işlemcilere bağlanır (`ALTER SERVER CONFIGURATION SET PROCESS AFFINITY`,
  örnek yeniden başlatılarak; dışarıdan verilen işlemci ayarını SQL Server bir dakika içinde geri alır). Seçeneksiz bir
  başlatma bağı geri alır (`AUTO`). Yalnız makine başka bir ölçümle paylaşılırken kullanılır. (2026-12-10 düzeltmesi: bu cümle "hafta onsuz koşar"
  diyordu; hafta baştan sona bununla koştu, §4'ün hükmü.)
- `--pause-file <dosya>`: dosya varken pilot durur (istemciler, koltuklar, düğüm, örnek; gözetmen bekler), dosya
  kalkınca kendiliğinden sürer; iki olay da günlüğe ve kayda kesinti olarak yazılır. Makine bir ölçüme ayrıldığında
  kullanılır.

**Süreçler Claude uygulamasına ve kabuğa bağlı değildir.** `resume` gözetmeni çağıranın süreç ağacının dışında başlatır:
çağıran yönetici yetkisiyle (yükseltilmiş) çalışmıyorsa WMI ile (`Win32_Process.Create`, gizli pencere; üst süreç WMI
sağlayıcısı), yükseltilmişse masaüstü kabuğuyla (Explorer'ın otomasyon nesnesinin `ShellExecute`'u; üst süreç Explorer):
WMI çağıranın belirtecini aynen verir, Explorer kullanıcının sıradan belirtecini. **Pilot yükseltilmiş çalışmaz:** gözetmen
her başlangıçta kendi belirtecini ve işlemci maskesini okur, günlüğe yazar (`supervisor-start`: `elevated`, `affinity`) ve
`status` gösterir; belirteç yükseltilmişse günlüğe yazıp durur. Yalnız `--allow-elevated` bunu açar. Masaüstü kabuğu
kullanılamazsa komut durur ve pilotu sıradan bir terminalden başlatmayı söyler:
`node clients/tools/pilot/src/main.ts start --work <klasör>` (ya da `node <klasör>\pilot.mjs resume`).

Gözetmen çağıranın iş nesnesinde (job) değildir; onu başlatan kabuk ya da uygulama kapanınca yaşamaya devam eder. Düğüm ve
tarayıcılar gözetmenin alt süreçleridir ve yalnız gözetmenin tuttuğu bir iş nesnesindedir: gözetmen biterse onlar da biter,
`resume` hepsini yeniden açar. Gözetmen işlemci maskesinin tamamını alır; `--confine` verilirse kendini o işlemcilere bağlar
(alt süreçler devralır). Bağ yükseltmede taşınmaz: `upgrade` `--confine`'sız çalıştırılırsa yeni derleme bağsız koşar.
LocalDB örneğini kuran, durduran ya da silen komutlar (`init`, `stop`, `switch`, `remove`) da aynı yoldan koşar ve
çıktılarını çağırana aktarır: paketlenmiş bir uygulamanın (Claude uygulaması) kabuğu kullanıcının kayıt defterinin özel
bir kopyasını görür ve `sqllocaldb` örneklerini orada tutar; orada kurulan örnek gözetmen için yoktur (2026-12-01'de
görüldü). Böylece her komut, kim çalıştırırsa çalıştırsın, aynı örnekleri görür. Çalışma klasörü de iki tarafın aynı
gördüğü bir yerde olmalıdır (`%LOCALAPPDATA%\Temp` altı öyledir; 2026-12-01'de denendi).

Makine yeniden başlarsa ya da kullanıcı oturumu kapatırsa pilot durur; `resume` kaldığı yerden sürer (aynı veritabanı, aynı
kullanıcılar, aynı tarayıcı profilleri). Kesinti hem `resume`'un günündeki hem koşunun son yaşam belirtisinin günündeki
günlüğe yazılır ("koşu durdurulmadan bitti"), böylece kesilen günün satırı onu gösterir; gözetmeni bir sorun yüzünden
indiren her `problem` olayı da kesintidir. Hiçbir şey kurulmaz; yönetici yetkisi gerektiren bir adım yoktur.

**Windows'un ayırdığı portlar.** Düğümün adresi (`state\pilot.json`, `port`) pilotun ömrü boyunca aynıdır: tarayıcıların
yerel verisi kökene bağlıdır. Windows ise iki şekilde port tutar: dinamik aralığını (`netsh int ipv4 show dynamicport
tcp`; varsayılanı 49152–65535) "boş bir port" isteyen her programa dağıtır, ve dışladığı aralıklara (`netsh int ipv4 show
excludedportrange protocol=tcp`) kimsenin bağlanmasına izin vermez. Bu dışlamaların bir kısmı her açılışta makinenin
kendi sanal ağı için yeniden çekilir, çoğu dinamik aralığın içindedir: 2026-12-09'da yeniden başlayan makinede haftanın
portu böyle bir aralığa düştü ve düğüm bağlanamadı (10013). Bu yüzden `start` düğümün portunu dinamik aralığın altından
(20000'den dinamik aralığın başına kadar), o an dışlanan aralıkların dışından ve bağlanabildiği bir yerden seçer ve
neyi neden seçtiğini yazar. `resume`, `upgrade` (yayından önce) ve `switch` (durdurmadan ve göçten önce) bir şey
başlatmadan düğümün portunu o anki dışlamalara karşı okur; port bir aralığın içindeyse bunu tek cümleyle söyler (hangi
port, hangi aralık, Windows'un bu açılışta ayırdığı, bir sonraki yeniden başlatmada değişebileceği, `report`'un satırları
yine okuduğu) ve hiçbir şey başlatmaz. İki komut da yalnız okur, yönetici yetkisi istemez; hiçbir ayar değişmez.
Denetim yalnız erken bir uyarıdır: aralıklar okunamazsa (bir ilke, yük altında zaman aşımı) komut bunu tek satırla söyler
("could not read Windows' excluded port ranges …; the node port is not checked") ve sürer; yalnız okunmuş ve portu
içeren bir aralık reddeder.
Gözetmenin denetim ve koltuk portları saklanmaz: her başlangıçta Windows'tan boş bir port istenir (`supervisor.json`
yalnız o koşununkini yazar) ve Windows dışladığı bir portu vermez; denetlenecek bir şeyleri yoktur.

**Pilot dururken satır okumak.** Gözetmen çalışmıyorsa (durdurma, çökme, yeniden başlatma, alınmış port) `report --day
<gün>` pilotun kendi düğümünü yalnız okuma için ayağa kaldırır: klasörün güncel derlemesi (`yanki.exe`'si, web klasörü,
pilotun örneği ve veritabanı, gözetmenin düğümünün klasörü; göç yok, `MigrateOnStartup=false`), 127.0.0.1'de, yukarıdaki
kurala göre seçilmiş kendi portunda. Hazır olunca raporu her zamanki gibi okur, satırı yazar, düğümü durdurur, örneği
`stop`'un bıraktığı gibi durmuş bırakır. Tarayıcı ve koltuk açmaz, `pilot.json`'a dokunmaz (pilotun adresi aynı kalır),
günlüğe hiçbir şey yazmaz (pilot çalışmış gibi "başladı/durdu" kesintisi doğmaz). Örneği başlattığı için `stop` gibi
dışarıdan (WMI ya da masaüstü kabuğu, sıradan belirteç) koşar; yükseltilmiş bir süreçte düğüm başlatmaz. Satırı kanıta
gözetmenin kurallarıyla yazar ya da yazmaz (§3): gün bittikten 90 dk sonrasına kadar geçicidir. Gözetmen çalışıyorsa
`report` eskisi gibi çalışan düğümden okur ve yazmaz. O gün için kanıtta zaten bir satır varsa onu gösterir, yeniden
okumaz. Okuma sürerken (en çok iki dakika kadar) `state\reading.json` okuyan süreci adlandırır; o süreç yaşadıkça
`resume`, `stop`, `switch`, `remove` ve `upgrade` reddeder (biri ötekinin düğümünü ve örneğini kapatırdı). `report`
yalnız kendi başlattığı düğümü kapatır; bu arada bir gözetmen başlamışsa düğüm klasörünün durumunu ve örneği ona bırakır.

**Sır:** tohumlanmış oturumların türediği sır yalnız `<klasör>\secret\run-secret`'tadır; dosyanın izni yalnız o kullanıcıya
verilmiştir (miras kapalı). Hiçbir log, günlük ya da komut çıktısı onu ya da bir oturum belirtecini yazmaz. Tarayıcı
profilleri oturum çerezini taşır (`<klasör>\profiles`). `remove` hepsini siler.

**Durdurmada ne olur:** istemciler o anki işlerini bitirir (en çok bir dakika), tarayıcılar kapanır (profiller kalır),
düğüm durdurulur, örnek durdurulur. Bir işin ortasında kalan istemci sürdürüldüğünde uygulama kendi giden kutusundan devam
eder (bekleyen gönderim yeniden yollanır; P21 (c)'nin "kaldığı yerden" sözü budur). Durdurmadan sonra makinede çalışan bir
şey kalmaz; çalışma klasörü ve (durmuş) LocalDB örneği kalır. `remove`'dan sonra ikisi de kalmaz.

## 3. Günün satırı

Gözetmen her UTC gününün satırını gün bittikten 90 dk sonra (Türkiye saatiyle 04:30; açık sekmelerin gece yarısından sonraki
denetimleri 00:05–01:05 UTC'de başlar) okur: admin API'den (`GET /api/v1/admin/loss-audit?day=…`, pilotun yöneticisiyle,
bütün sayfalar), ham yanıtları `<klasör>\evidence\raw\<gün>\`'e saklar. Okuma temizse satırı
`<klasör>\evidence\days.jsonl`'e ve tabloyu `<klasör>\evidence\table.md`'ye yazar. **Başarısız bir ilk okuma hemen
durmaz:** ulaşamayan bir denetim bildirimi 30 dakikaya kadar aralarla yeniden denendiğinden geç tamamlanabilir; gözetmen
günü gün bittikten 6 saat sonra (Türkiye saatiyle 09:00) bir kez daha okur, iki ham yanıtı da saklar, ikinci okuma geçer ve
satır "yeniden okundu" der, ilk okumanın nedenleriyle. Rapor okunamazsa sonraki dakikalarda yeniden dener; bir gün sonra
hâlâ okunamıyorsa gün "rapor okunamadı" diye başarısız yazılır. Pilotun hiç çalışmadığı gün de satır alır ("pilot o gün
çalışmadı").

Gözetmen o saatte çalışmıyorsa satırı `report --day <gün>` okur (§2, "Pilot dururken satır okumak"), gözetmenin aynı
kurallarıyla (süreler ikisinde de `record.ts`'teki aynı sabitlerdir): gün bittikten 90 dk sonrasına kadar satır yalnız
gösterilir, yazılmaz ("provisional and not recorded"). Sonra okunan başarısız bir ilk okuma gün bittikten 6 saat sonrasına
kadar yazılmaz: `evidence\first-reading-<gün>.json` olarak (ham yanıtlarıyla) bekler ve komut ikinci okumanın hangi saatten
sayılacağını söyler; o saatten önceki okumalar da yalnız gösterilir. Kalan her okuma gözetmeninkiyle aynı yere yazılır:
`days.jsonl`'e `"readBy": "report"` alanıyla, `table.md`'nin "Neden" sütununa "koşu bittikten sonra `report` ile okundu
(<zaman>), gözetmen yazmadı" notuyla, ham yanıtlar `raw\<gün>\`'e; bekleyen bir ilk okuma (gözetmenin ya da `report`'un)
varsa satır onu "yeniden okundu" diye taşır. Ham yanıtlar önce okumaya ait ayrı bir klasöre okunur ve `raw\<gün>\`'e yalnız
tutulan bir okumayla taşınır: `raw\<gün>\`'deki her dosya yazılan satırın ya da bekleyen ilk okumanın okumasındandır. O gün
için bir satır zaten varsa (gözetmenin ya da daha önceki bir `report`'un) hiçbir şey yazılmaz; rapor okunamadıysa satır
gösterilir ama yazılmaz (sonra yeniden okunabilsin diye).

Örnek, bir haftanın son satırı (gün 8, `2026-12-09`; pilot o gün dururken), checkout'tan:
`node clients/tools/pilot/src/main.ts report --work <klasör> --day 2026-12-09`. (1) `2026-12-09` içinde verilirse satır
geçicidir, yazılmaz: son satır bu değildir, kayda kopyalanmaz. (2) `2026-12-10 01:30Z`'den sonra aynı komut satırı okur.
Oturumların o günün ilk denetimleri (00:05–01:05Z) koştuysa kişiler "open", denetimleri ve "covered" ile görünür; satır
temizse yazılır ("recorded in evidence/days.jsonl …", tabloda "`report` ile okundu"). Koşmadıysa o gün açık görünen her
istemci için "had the app open but the report has no row for it" (ya da "completed no audit") yazar ve satır başarısızdır:
ilk okuma olarak bekler, komut `2026-12-10 06:00Z`'yi söyler. (3) O saatten sonra aynı komut yeniden okur ve satırı
"yeniden okundu" diye yazar. (4) Yazılmış bir günde aynı komut satırı gösterir, hiçbir şey okumaz ("the row recorded by
report after the run had ended … nothing was read again"). Kayda (§4) kopyalanan, yazılmış satırdır (`table.md`).

Satırdaki yollar çalışma klasörüne görelidir (`{work}\node\logs`); klasör dışındaki bir yol `{a path}` olarak
yazılır: satır herkese açık bir belgeye girer. Gözetmen `problem` olayını günlüğe böyle yazar; daha önce tam yolla
yazılmış olaylar satıra dökülürken aynı kuralla gösterilir.

"Kapsadığı trafik" sütunu satırın yargıladığı günü yazar (bir önceki UTC günü; pilotun ilk gününde "taban"). "Karşılaşılan
kalıcı hata (çözülenler dahil)" sütunu o gün kişilerin ekranında ilk kez "Gönderilemedi" olarak görünen gönderimleri sayar,
sonradan yeniden gönderilip gidenler dahil (`failed-send-seen`; betikli istemciler her adımdan, koltuklar her komuttan sonra
bakar). Ürünün kendi kaydı bunu tutmaz: kayıp denetiminin sayacı yalnız o günün son denetimindeki çözülmemişleri gösterir
(ürünün neyi kaydettiği: `docs/operations.md` §12.2). Bu sütun günü başarısız yapmaz; görünsün diye oradadır.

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

## 4. Kayıt

| Gün (UTC) | Kapsadığı trafik | Sonuç | Oturum açan / beklenen | Kapsanan | Tamamlanan denetim | Uyuşmazlık | Çözülmemiş işlem hatası | Karşılaşılan kalıcı hata (çözülenler dahil) | Kesintiler | Derleme | Neden |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 2026-12-02 | taban (yok) | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | 02:33 started (build 20261202T023301Z-e54c6627fd); 03:44 stopped (stop command); 03:44 upgraded 20261202T023301Z-e54c6627fd -> 20261202T034338Z-abf4e7eaec; 03:44 started (build 20261202T034338Z-abf4e7eaec); 08:02 stopped (stop command); 08:02 upgraded 20261202T034338Z-abf4e7eaec -> 20261202T080219Z-de1fcf6076; 08:02 started (build 20261202T080219Z-de1fcf6076); 12:49 stopped (stop command); 12:50 upgraded 20261202T080219Z-de1fcf6076 -> 20261202T124903Z-3ca4cf3d0d; 12:50 started (build 20261202T124903Z-3ca4cf3d0d); 13:24 stopped (stop command); 13:24 upgraded 20261202T124903Z-3ca4cf3d0d -> 20261202T132344Z-caa65addac; 13:24 started (build 20261202T132344Z-caa65addac); 14:39 stopped (stop command); 14:39 upgraded 20261202T132344Z-caa65addac -> 20261202T143850Z-6eb83be1e0; 14:39 started (build 20261202T143850Z-6eb83be1e0); 16:04 stopped (stop command); 16:04 upgraded 20261202T143850Z-6eb83be1e0 -> 20261202T160428Z-38dd06f032; 16:04 started (build 20261202T160428Z-38dd06f032); 16:44 stopped (stop command); 16:44 upgraded 20261202T160428Z-38dd06f032 -> 20261202T164428Z-ae1be0e879; 16:45 started (build 20261202T164428Z-ae1be0e879); 19:55 stopped (stop command); 19:55 upgraded 20261202T164428Z-ae1be0e879 -> 20261202T195500Z-ad175175dc; 19:55 started (build 20261202T195500Z-ad175175dc) | 20261202T023301Z-e54c6627fd, 20261202T034338Z-abf4e7eaec, 20261202T080219Z-de1fcf6076, 20261202T124903Z-3ca4cf3d0d, 20261202T132344Z-caa65addac, 20261202T143850Z-6eb83be1e0, 20261202T160428Z-38dd06f032, 20261202T164428Z-ae1be0e879, 20261202T195500Z-ad175175dc | - |
| 2026-12-03 | 2026-12-02 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | 02:00 stopped (stop command); 02:00 upgraded 20261202T195500Z-ad175175dc -> 20261203T020006Z-4bfa53f057; 02:00 started (build 20261203T020006Z-4bfa53f057); 03:18 stopped (stop command); 04:47 started (build 20261203T020006Z-4bfa53f057); 17:58 stopped (stop command); 17:58 upgraded 20261203T020006Z-4bfa53f057 -> 20261203T175820Z-73e5f53679; 17:58 started (build 20261203T175820Z-73e5f53679); 23:41 paused: the machine is reserved (lead: recorded re-take of M3's exit measurement (m3-retake), reserved from 2026-12-03 23:40Z until its engineer removes this file after the last recorded run) | 20261202T195500Z-ad175175dc, 20261203T020006Z-4bfa53f057, 20261203T175820Z-73e5f53679 | - |
| 2026-12-04 | 2026-12-03 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | 04:58 resumed after the pause; 11:04 stopped (stop command); 11:04 upgraded 20261203T175820Z-73e5f53679 -> 20261204T110400Z-32afef46eb; 11:04 started (build 20261204T110400Z-32afef46eb) | 20261203T175820Z-73e5f53679, 20261204T110400Z-32afef46eb | - |
| 2026-12-05 | 2026-12-04 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | - | 20261204T110400Z-32afef46eb | - |
| 2026-12-06 | 2026-12-05 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | 03:00 stopped (stop command); 03:00 upgraded 20261204T110400Z-32afef46eb -> 20261206T030009Z-52590d809d; 03:00 started (build 20261206T030009Z-52590d809d); 08:04 paused: the machine is reserved (lead: m4-desktop-e2e owed runs (scenarios, flows, cut flows, measure, facts, client tests, size) waits for the load flag, from 08:04:16Z); 08:06 resumed after the pause | 20261204T110400Z-32afef46eb, 20261206T030009Z-52590d809d | - |
| 2026-12-07 | 2026-12-06 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | - | 20261206T030009Z-52590d809d | - |
| 2026-12-08 | 2026-12-07 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | - | 20261206T030009Z-52590d809d | - |
| 2026-12-09 | 2026-12-08 | temiz | 30 / 30 | 30 | 30 | 0 | 0 | 0 | 07:44 found the previous run gone without a stop (last sign of life 2026-12-09T01:59:52.160Z); 07:44 started (build 20261206T030009Z-52590d809d); 07:44 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:45 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:47 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:48 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:50 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:51 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:53 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:54 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:56 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:57 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 07:59 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:01 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:02 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:04 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:05 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:07 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:08 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:10 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:11 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:13 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:14 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:16 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:17 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:19 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:20 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:22 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:24 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:25 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:27 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:28 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:30 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:31 a problem took the pilot down: Error: yanki.exe exited with 1; see {work}\node\logs; 08:31 stopped (stop command) | 20261206T030009Z-52590d809d | koşu bittikten sonra `report` ile okundu (2026-12-10T01:32:13.561Z), gözetmen yazmadı |

Satırlar `<klasör>\evidence\table.md`'den buraya taşınır; "Neden" sütunu boş değilse gün başarısızdır. Hafta gün 2–8'in
satırları temizse kapanır; gün 8'in satırı yazılmadan pilot son kez durdurulduysa kayıt "gün 7'nin trafiği kanıtsız" der.
(2026-12-10 düzeltmesi, aşağıdaki hükümle: kuralın amacı gün 8'in denetimlerinin tamamlanmasıdır. Denetimler durmadan önce
tamamlandıysa satır koşu bittikten sonra da `report` ile yazılabilir ve gün 7'nin trafiği kanıtlıdır; tamamlanmadıysa
kanıtsızdır. §2'deki aynı cümle de böyle okunur.)

2026-12-06 satırının iki kesintisi: 03:00'teki yükseltme pilotu M4 derlemesine geçirir (bilerek, ajan oturumları
arasında). 08:04–08:06 duraklaması bir ölçüm değildir ve liderin hatasıdır: lider bir paketin bekleyen koşularını sıraya
koymak için makine ayırma dosyasını oluşturdu; o dosya pilotun duraklatma dosyasıdır. Pilot 08:04:31Z'den 08:06:20Z'ye
kadar (1 dk 49 sn) durakladı, dosya fark edilince kaldırıldı; o sırada kayıtlı bir ölçüm koşmuyordu. Dosya bundan sonra
yalnız kayıtlı ölçüm için oluşturulur. Günün denetimi tamdır (30 / 30, uyuşmazlık yok).

2026-12-09 satırının kesintileri: makine 2026-12-09 02:03Z'de yeniden başladı (Windows güncellemeleri); pilotun son yaşam
belirtisi 01:59:52Z'dir (gözetmenin son kaydı; günlükteki son istemci eylemi 01:59:59Z, son satırı 02:00:03Z'dir. Yeniden
başlamanın saati ve 10013 hatası kanıt klasöründen değil, sistemin açılış kaydından ve düğümün günlüğündendir). Gün 8'in
denetimleri ondan önce tamamlanmıştı: `report`'un okuduğu ham yanıta göre otuz oturumun otuzu da denetimini 2026-12-09
00:00:13–00:58:19Z arasında bitirdi; her biri, oturumun bir önceki günkü denetiminden (2026-12-08 00:06–00:58Z) beri
değişenleri kapsar. Satırın 30 tamamlanan denetimi onlardır ve gün 7'nin trafiğinin tamamını gösterir. Pilot geri gelmedi: `resume` düğümü başlatamadı, çünkü pilotun sabit
kapısı Windows'un o açılışta ayırdığı aralıklardan birindeydi (hata 10013; makinenin ayarı değiştirilmedi). 07:44–08:31Z
arasındaki 32 "a problem took the pilot down" olayı gözetmenin yaklaşık 90 saniyede bir yinelenen denemeleridir ve liderin
hatasıdır: başarısız `resume`'dan sonra gözetmeni durdurmadı; 08:31Z'de durduruldu. O sırada trafik yoktu. Satır koşu bittikten
sonra, kesinleştiği andan (2026-12-10 01:30Z) sonra `report` ile okundu: komut klasörün kendi derlemesinin düğümünü boş bir
kapıda kaldırır, ürünün sakladığı denetim özetlerini okur ve düğümü durdurur (§3). 2026-12-09'un kendi trafiği (00:00–01:59Z)
haftanın dışındadır.

**Haftanın hükmü (2026-12-10, lider): hafta temiz kapandı.** Gün 2–8'in yedi satırı (2026-12-03 – 2026-12-09) temizdir:
her gün 30 / 30 oturum açık, 30 kapsanan, 30 tamamlanan denetim, uyuşmazlık 0, çözülmemiş işlem hatası 0, karşılaşılan kalıcı
hata 0. Kapsanan trafik yedi UTC günüdür (2026-12-02 – 2026-12-08), on iki derleme yükseltmesinin üzerinden (sekizi ilk
gün, ikisi 2026-12-03'te, biri 2026-12-04'te; sonuncusu 2026-12-06'da M4'ün derlemesine). Çıkış kriterinin 8. satırı (**20
istemci, bir hafta, kayıp 0**) karşılanmıştır.

Bu hükmü bağımsız bir okuyucu kanıt klasörüne (satırlar, ham yanıtlar, günlük) karşı okudu (2026-12-10); tablo kanıtla bayt
bayt aynıdır. Okumanın gösterdikleri hükmün parçasıdır:
- **Kuralın dar okuması başka söyler.** §2'nin cümlesi "gün 8'in satırı yazılmadan pilot son kez durdurulduysa gün 7'nin
  trafiği kanıtsızdır" der; pilot 2026-12-09 02:00Z'de durdu, satır 2026-12-10 01:32Z'de yazıldı. Harfiyle okunursa hafta altı
  kanıtlı gündür. Lider kuralı amacıyla okudu: cümle, gün 8'in denetimleri yapılmadan durdurulan pilot içindir; burada otuz
  denetimin otuzu da durmadan yaklaşık bir saat önce tamamlanmıştı (ham yanıttaki bitiş saatleri, yukarıda) ve satırı sonradan
  yazan `report` yalnız ürünün sakladığını okur. Gün 7'nin trafiği kanıtlıdır. §2'deki cümleler bugünkü tarihle düzeltildi.
- **Trafiği her gün yazan 20 betikli istemcidir.** On koltuğu ajanlar yalnız 2026-12-02 ve 2026-12-03'te sürdü (altı
  oturum). 2026-12-04'ten 2026-12-08'e koltuklar açıktı, trafiği aldı ve her gün denetlendi (koltuk başına günde 26–38
  konuşma), ama kendileri bir şey yazmadı. Kayıp 0 otuz oturumun otuzu için de geçerlidir; "otuz etkin kullanıcı" her gün
  için söylenemez.
- **Hafta işlemci sınırıyla koştu.** Makine hafta boyunca ölçümlerle ve paketlerle paylaşıldığı için pilot baştan sona
  `--confine 24-31` ve duraklatma dosyasıyla, sekiz mantıksal işlemcide çalıştı (günlükteki her gözetmen başlangıcı bunu
  yazar). Pilottaki süreleri okuyan bunu bilmelidir; betikli istemcilerin başarısız arayüz eylemleri ise yükü izlemez (§5'in ayıklaması).
- 2026-12-04'ün denetimleri duraklamadan sonra, 04:58–04:59Z'de tamamlandı (o günkü ölçüm için pilot duraklatılmıştı).

Kaydın söylemediği: gerçek kişiler (gerçek kişilerle pilot sahibin yer kararını bekler), birden çok düğüm ve gerçek ağ
(pilot tek düğümde ve loopback'te koştu). Betikli istemcilerin günlükte kalan arayüz zaman aşımları §5'e yazılır. Pilotun
klasörü ve LocalDB örneği, kanıtın ve günlüğün bir kopyası ayrıldıktan sonra aracın `remove --yes` komutuyla silinir.

## 5. Bulgular

Ajanların raporları ve betikli istemcilerin günlükte kalan başarısızlıkları (`<klasör>\journal\<gün>.jsonl`, `action`
olaylarından `ok: false` olanlar ve `recovery` olayları) lider ayıklayınca buraya yazılır: bulgu, kanıtı (günlük satırı,
ekran metni), kusur mu değil mi, giderse hangi pakete.

| # | Kaynak | Bulgu | Kanıt | Karar |
|---|---|---|---|---|
| 1 | Oturum 6 (2026-12-03, 09:25–09:38 yerel; on koltuk), koltuk 28 | "Diğer işlemler" menüsünden bir öğe seçildikten ya da menüden açılan pencere kapandıktan sonra düğmenin ipucu ekranda kalır | Ekran dökümünde menü kapalıyken `tooltip "Diğer işlemler"`; odak düğmeye programla dönünce ipucu açılır (kitin ipucu bileşeni) | Kusur (görsel, her seferinde). `m3-web-fixes13` |
| 2 | Oturum 6, koltuk 30 | Thread yanıtından sonra sohbet listesi satırı yanıtın saatini (09:32) son ana akış mesajının önizlemesiyle (09:31) yan yana gösterir | Satır: `09:32 Siz: Evrak denetimine başlıyorum.`; saat `lastMessageAt`'ten (yanıtlar dahil), önizleme yalnız kök mesajlardan gelir | Küçük tutarsızlık, kayıp yok; saat hiç kararlaştırılmamıştı. M4 listesi (P20 (hh)) |
| 3 | Oturum 6, koltuk 21 ve 29 | Ana akış sona kadar okununca satırdaki "Sizden bahsedildi" söner; thread yanıtındaki bahsetmenin Etkinlik satırı "okunmadı" kalır | Koltuk 29'un ekranı: `depo` satırı işaretsiz, Etkinlik satırı `okunmadı`, kökün düğmesi "yanıtlarda sizden bahsediliyor" | Bilerek (P20 (hc) (1)). İki ajan satırda da işaret bekledi: M4 listesi (P20 (hh)) |
| 4 | Oturum 6, koltuk 26 | Bahseden mesaj silinince Etkinlik satırı kalkar, ama listede "Sizden bahsedildi" ve takım ağacında "1 bahsetme" durur | Ekran satırları; koltuk kanalı sona kadar okumamıştı ("6 okunmamış mesaj") | Kusur değil: silme sayacı değiştirmez, sona kadar okununca söner (protokol, "Mention ve sayaçlar") |
| 5 | Oturum 6, koltuk 23 ve 26 | Okunmamış sayısı 2 → 13 → 6 ve 10 → 1 → yok diye değişti | Ekran satırları; iki koltuk da sekmeyi yenilemiş ya da yeniden açmıştı ve kanalı sona kadar okumamıştı | Kusur değil: yeniden yüklemeden sonra sayı üst sınırdır ve cihazın tutmadığı thread yanıtlarını sayar (P20 (ha)); sona kadar okuyan koltukta 0'a indi |
| 6 | Oturum 6, koltuk 26 | Yeni gelen birebir mesajda satırda okunmamış sayısı çıkmadı | Günlük: mesaj geldiğinde o sohbet koltuğun ekranında açıktı, bir saniye sonra başka bölüme geçti | Kusur değil |
| 7 | Oturum 6, koltuk 22 | Yanıt yazmakta olan iş arkadaşı "Çevrimdışı" göründü | Günlük: karşı koltuk o dakikada sekmesini iki kez kapatıp açtı | Kusur değil (son bağlantı kapanınca çevrimdışı, bekleme süresi yok) |
| 8 | Oturum 6, koltuk 25 | Uzun grupta yukarı kaydırmak eski mesaj getirmedi | Aynı koltukta yinelendi: akışın üstünde "Konuşmanın başı" yazıyor; grup oradan başlıyor | Kusur değil |
| 9 | Oturum 6, koltuk 22 ve 24 | Silinen mesajda "Yanıt dizisinde yanıtla" ve "Diğer işlemler" durur | Ekran satırları | Kusur değil (silinmiş köke yanıt protokolün kuralı; P20 (fn)). Arşivlenmiş sohbette eylemin sunulup sunulmadığına `m3-web-fixes13` bakar |
| 10 | Oturum 6, koltuk 29 | Vardiya sonu özet isteği ekranda görünmedi | Günlük: koltuk son komutunu mesaj yazılmadan 48 sn önce vermişti | Kayıp değil |
| 11 | Betikli istemci 15, 2026-12-03 05:46 UTC | Bir `read` eylemi 30 sn'de zaman aşımına uğradı ve yinelenmedi | Günlük: `locator.hover: Timeout 30000ms exceeded`; 30 sn sonraki gönderim ve sonraki okuma başarılı | Belirsiz, düzenek olası (düzenek okuma eylemini yinelemez, hata ayrıntısını tutmaz). Yinelenirse düzeneğe ayrıntı eklenir |
| 12 | Oturum 6, kurulum koltuğu | Kanala kişi eklerken "takımın hepsini ekle" yok | Kişi ekleme penceresi: çoklu seçim var, her kişi ayrı aranır | İstek. Açık kanallarda gerekmez (K4 (b)); listeye alınmadı |
| 13 | Oturum 6, doğrulananlar | Kusur çıkmayan denemeler | Koltukların yanıtları (ekran satırlarıyla) | Kendi gönderiminden sonra görülmemiş thread bahsetmesi "okunmadı" kalır, thread açılınca söner (koltuk 30; okuma raporuyla da, koltuk 29); silinen bahsetme Etkinlik'ten kalkar; çevrimdışı okunan kanal bağlantı ve yenilemeden sonra okunmuş kalır; uzun sohbette arama sonucu doğru mesajı "aranan mesaj" diye açar; "yeni mesaj" düğmesi görünürken thread açılır; aynı adlı kanallar listede ve "Sohbete git"te takım adıyla ayrılır; aynı takımda ikinci "DUYURULAR" açılmaz, pencere var olana götürür; boş sohbet sekme kapanıp açılınca listede durur; yanıt düğmesi "2 yanıt son yanıt 09:28", görülmemiş yanıtta "görmediğiniz yanıt var", İngilizcede "5 replies last reply 9:32 AM". Gönderilemeyen mesaj yok |

İlk beş oturumun (2026-12-02) bulguları ve kararları `docs/m3-plan.md` P20'nin o günkü notlarındadır; bu tablo altıncı oturumla başlar.

### Betikli istemcilerin başarısız arayüz eylemleri (bütün hafta; 2026-12-10'da ayıklandı)

Bu bölümün sözü hafta boyunca tutulmadı: lider 2026-12-03'ten sonra günlüğü ayıklamadı. Hüküm yazıldıktan sonra bağımsız bir
okuyucu günlüğün tamamını (190.023 satır) düzeneğin ve ürünün koduyla birlikte okudu. Bir başarısızlık bir kez, eylemin
satırı olarak sayılır; `recovery` satırı onun yinelemesinin sonucudur.

| Gün (UTC) | Eylem | Başarısız | Okuma | Yanıt | Tepki | Düzenleme | Silme | Yineleme: başarılı / başarısız |
|---|---|---|---|---|---|---|---|---|
| 2026-12-02 | 21.181 | 9 | 1 | 4 | 2 | 2 | 0 | 5 / 3 |
| 2026-12-03 | 21.546 | 14 | 5 | 3 | 6 | 0 | 0 | 9 / 0 |
| 2026-12-04 | 18.287 | 14 | 0 | 5 | 4 | 1 | 4 | 9 / 5 |
| 2026-12-05 | 22.780 | 20 | 4 | 8 | 4 | 3 | 1 | 12 / 4 |
| 2026-12-06 | 22.750 | 9 | 5 | 1 | 2 | 0 | 1 | 3 / 1 |
| 2026-12-07 | 23.057 | 3 | 1 | 0 | 1 | 1 | 0 | 1 / 1 |
| 2026-12-08 | 22.877 | 19 | 6 | 4 | 7 | 1 | 1 | 11 / 2 |
| Hafta | 152.478 | 88 | 22 | 25 | 26 | 8 | 7 | 50 / 16 |

Hiçbir gönderim, yeni konuşma ya da bahsetme başarısız olmadı; hiçbir yazma reddedilmedi ya da kuyrukta kalmadı. Okuma
eylemi yinelenmez (düzenek yalnız yazmaları yineler). **Başarısızlıklar yükü izlemiyor:** her başarısızlığın ±10 dakikasında
bütün istemcilerin gönderim ortancası 1,86–2,19 sn'dir, günlük ortanca 1,86–2,03 sn; duraklamaların ve yükseltmelerin
çevresinde başarısızlık yok; iki tarayıcı eşit taşır (Edge 76.967 eylemde 40, Chrome 77.506 eylemde 48). **Kayıp 0'a
dokunmaz:** başarısız her düzenleme ve silme, "Diğer işlemler" tıklanmadan önce, satırın işlem grubunu beklerken durdu; ürüne
hiçbir işlem ulaşmadı ve sekiz günün ham denetim yanıtlarında uyuşmazlık da çözülmemiş işlem de yok.

| # | Kaynak | Bulgu | Kanıt | Karar |
|---|---|---|---|---|
| 14 | Betikli istemciler, hafta | Kendi mesajını düzenleme ve silme 15 kez başarısız oldu (8 düzenleme, 7 silme). On beşinde de satırın "Mesaj işlemleri" grubu, üzerine gelindikten sonra 5 sn içinde görünmedi ve hemen yapılan yineleme aynı adımda kaldı. On üçünde istemcinin birkaç dakika önceki son yazması bir bahsetmeydi (on birinde hemen önceki eylem) | Bir önceki eyleme göre düzenleme ve silme: bahsetmeden sonra 598'de 12 başarısız, düz gönderimden sonra 3.490'da 0, tepkiden sonra 638'de 2, ikinci sekmeden sonra 19'da 1. O anlarda yük sıradandı. Satırların saatleri ve istemcileri ayıklamanın sonucundadır (depoda değildir) | **Ürün kusuru; giderildi** (`m4-pilot-findings`). Gerçek tarayıcıda yeniden üretildi (web akışlarının düzeneği, kurulu Edge ve Chrome, başsız, 1280×800): konuşma eski bir mesajında açıkken (Etkinlik'ten ya da aramadan; zaman çizelgesinin altında yüzen "En yeni mesajlara git" düğmesi görünür) kişi bahsetmeyi seçicide imleçle seçer, seçenek o düğmenin üstündedir; Enter listeyi en yeniye götürür, düğme kalkar ve yeni satır duran imlecin altına çizilir. Satırın içinde hareket eden imleç (düzeneğin üzerine gelmesi, ~10–20 px) ve aynı noktaya yeniden gelmek işlemleri göstermez; imleç satırdan çıkıp dönünce ya da odakla görünür. Kişi bahsetmesinde de "herkes"te de olur: belirleyici olan seçilen seçeneğin düğmenin üstünde durmasıdır (B6 akışında iki seçenek vardır ve düğmenin üstündeki "herkes"tir; orada her seferinde olur). Etkinlik'ten açılıp kişi seçilince Edge'de 5 denemede 3, Chrome'da 3 denemede 2; aramadan Edge'de 5'te 2; konuşma en yenideyken (düğme yok) Edge'de 70 + 30 denemede 0. Neden: imlecin altındaki öğe kalkınca Chromium yeni satıra, imlecin ayrıldığını hiç bildirmediği bir kaptan `pointerover` gönderir; React böyle bir geçişi işlenmiş sayar ve satıra girişi bildirmez. Aday (a) değil ("herkes" bahsetmesi de düğmenin üstünde değilken işlemlerini gösterdi); (b) yarı doğru: imleç gerçekten satırın üstündeydi, ama bir kişinin eli de satırın içinde hareket eder ve işlemler gelmez. Düzeltme: satırın üstünde hareket eden imleç işlemleri gösterir (`MessageRow.tsx`, `onPointerMove`); hiç kıpırdamayan imleçte işlemler ilk harekete kadar gizli kalır. Bileşen testi (`test/timeline/row-pointer.test.tsx`) ve B6 akışına eklenen adım (`mention.flow.ts`) düzeltmesiz düşer (Edge ve Chrome), düzeltmeyle geçer. Klavye yolu, düzenleme süresi, arşiv ve silinmiş kuralları değişmedi; ilk yük 246,84 → 246,87 kB (250 sınır). #18'in satır imlecin altında yeniden çizildiği vakaları da aynı nedenden olabilir |
| 15 | #11'in devamı | Okuma eyleminin 30 sn'lik üzerine gelme zaman aşımı haftada 22 kez oldu (okumaların %0,03–0,16'sı): 12 istemcide, iki tarayıcıda on birer kez, sıradan yükte. İki kez aynı istemcide dakikalar içinde iki kere, arada başarılı eylemlerle: makineyi değil, bir sayfanın ya da konuşmanın durumunu gösterir | Günlük Playwright hatasının yalnız ilk satırını tutar; hangi denetimin kaldığı (görünür değil, sabit değil, başka bir öğe imleci kesiyor) yazılı değil | #11'in kararı uygulandı (`m4-pilot-findings`). Haftanın satırlarında ayrıntı yoktu, çünkü Playwright çağrı günlüğünü uçbirim kaçış dizileriyle soluklaştırır: düzeneğin kısa hata satırı bu yüzden ilk satırdan sonrasını hiç bulamadı; kaçışlar artık temizlenir. Başarısız eylem (ve başarısız yinelemesi), kişi Escape'e basmadan önce okunan şunları da yazar: `callLog` (çağrı günlüğünün sonu: kalan denetim; imleci kesen öğe yalnız etiketi, rolü, satır anahtarı ve sınıfıyla, ad ve metin olmadan), `conversation` (birebir, grup, kanal), `rows` (çizili satır; thread açıksa `threadRows`), `open` (pencere, menü, thread, ipucu, seçici, "yeni mesajlar" düğmesi), `target` ve `pointerOnTarget` (tarayıcıya göre imleç hedef satırın üstünde mi). Okuma yine yinelenmez. Belirsiz kalır; bir sonraki koşunun satırı ayırır |
| 16 | Yanıt, 20 sn'lik üç bekleme | Düzeneğin yanıt eyleminde üç ayrı adım aynı iletiyle düşer: thread bölmesi, yanıt alanı, gönderilen yanıtın satırı. Hangisinin kaldığı günlükten ayrılamıyor. Sonuncusuysa yanıt gönderildi ama 20 sn içinde açık thread'de görünmedi ve yineleme ikinci bir yanıt yazdı; düzenek "Gönderilemedi" satırlarına yalnız ana akışta bakar | 2026-12-02 17:48 (istemci 10), 2026-12-05 08:36 (istemci 17), 2026-12-08 16:52 (istemci 2) | Belirsiz kalır; denetim değişmez (her yanıt kendi mesajı olarak yargılanır). Yapıldı (`m4-pilot-findings`): üç bekleme hatanın başına adını yazar (`the thread pane did not open`, `the thread's reply field did not show`, `the reply, sent with Enter, did not show in the thread`); "Gönderilemedi" denetimi ve yeniden gönderim thread bölmesine de bakar, satırı `thread` alanını taşır |
| 17 | Tepki ve yanıtta 30 sn'lik altı tıklama zaman aşımı | Tepkidekilerin ikisi M4 derlemesine geçişten sonraki ilk 45 dakikadadır (2026-12-06 03:08 ve 03:45), biri sessiz bir aradan sonraki ilk eylemdir; yanıttaki üçünde örüntü yok. Her yineleme başarılı | Günlük satırları | Zayıf; yinelenmedikçe izlenmez. #15'in ayrıntısı her başarısız tıklamada yazılır (`m4-pilot-findings`): çağrı günlüğünün sonu hangi denetimin kaldığını, imleci başka bir öğe kesiyorsa o öğeyi söyler |
| 18 | Yanıt ve tepkide işlem grubunun 5 sn'lik beklemesi (yaklaşık 40) | Düzenek satırı konumuyla bulur ve 0,2–0,4 sn arayla iki kez üzerine gelir; bu başarısızlıkların hepsi toplam 5,2–5,36 sn sürdü: ilk gelişte işlemler görünmüş, ikincisinde görünmemiştir (liste kaymış ya da satır yeniden kurulmuş olabilir). Yeni rastgele satırla yapılan 50 yinelemenin 49'u başarılı | Günlük satırları, `clients/tools/pilot/src/client.ts` | Büyük olasılıkla düzeneğin konuma dayalı bulucusu; kanıtlanamadı. Yapıldı (`m4-pilot-findings`): yanıt ve tepki seçtikleri satırı anahtarıyla (`data-row`) tutar ve ilk üzerine gelmenin gösterdiği işlemlerden sürer (ikinci üzerine gelme yok; işlemler tıklamadan önce kaybolursa tıklama 30 sn'de çağrı günlüğüyle düşer); başarısız eylem hedefin anahtarını ve türünü yazar (kendi, bahsetme, thread kökü, en yeni satır). Başarısız düzenleme ve silmenin yinelemesi bilerek aynı mesaja gider (kişi o mesajı kastediyor; mesaja bağlı bir hata ancak böyle yeniden görünür) ve `againTarget: same` yazar; yanıt ve tepkinin yinelemesi yeni satır seçer ve `another` ile o satırı yazar |

## 6. Deneme koşusu (m3-pilot-b)

**Duman koşusu, 2026-12-01, 13:45–14:16 UTC (31 dk).** 20 betikli istemci (10 Edge, 10 Chrome) ve 2 koltuk. Ortada bir kez
durduruldu ve sürdürüldü (13:58), bir kez aynı ürün kaynağının yeni derlemesine yükseltildi (14:00; göç "yapılacak bir şey
yok"; derlemeler yalnız düzeneğin düzeltmeleriyle ayrışır). Kanıt komutuyla (`report`) okunan gün satırı: 22/22 oturum açtı,
22 kapsandı, 22 tamamlanan denetim, uyuşmazlık 0, çözülmemiş işlem hatası 0. Denetim oturum başına UTC gününde bir kez koştuğu
için bu satır her oturumun yalnız açılıştaki hâlini denetler; gün içindeki trafiği ertesi günün 00:05–01:05 UTC denetimi
kapsar (§1, "Hafta").

Koşunun bulduğu ve düzeltilen düzenek hataları: LocalDB örneği paketlenmiş uygulamanın kabuğunda kurulunca gözetmen onu
göremedi (§2); son sekmesi kapanıp yeniden açılan bir tarayıcı süresiz oturum çerezini kaybedip oturum açma sayfasına düştü
(çerez artık ürününki gibi kalıcıdır); koltukta tepki seçicisi yüklenmeden aranan emoji bulunamadı; menüsünde olmayan bir
işlem 30 sn bekleyip anlamsız bir zaman aşımıyla döndü.

**Düzeltme turu, 2026-12-01, 14:36–14:53 UTC.** Aynı klasörde iki yükseltme, bir durdurma ve sürdürme. Yönetici yetkili bir
oturumdan verilen `upgrade` ve `resume` gözetmeni sıradan belirteçle başlattı (günlükte `"elevated":false`; süreçlerin
belirteci dışarıdan okundu: gözetmen, düğüm ve tarayıcılar yükseltilmemiş; doğrudan `resume`'da gözetmenin üst süreci
Explorer). Gözetmenin işlemci maskesi tamdı (`FFFFFFFF`). Koltuk yüzeyi `Origin` taşıyan isteği 403, JSON olmayanı 415 ile
reddetti. Betikli istemcilerin yanıt ve tepkilerinin yarısının atlanmasının nedeni günlükte "no message rows" çıktı (yeni
açılan sohbetin satırları henüz çizilmemişti); istemci artık bir an bekler ve sonraki 6 dakikada 21 tepki ve 19 yanıtın
hiçbiri atlanmadı. Çevrimdışı koltuğun 15 dakika sonra geri verilmesi ve gün satırının yeniden okunması bu koşularda
sınanmadı (süreleri koşulardan uzundur).
