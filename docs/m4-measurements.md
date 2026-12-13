# M4 ölçüm kaydı

Durum (2026-12-14, kapanış denetiminin üçüncü bölümünden sonra; `m4-audit3-record`). Çıkış ölçütü on iki satırdır
(`docs/m4-plan.md` 1.3). Her satırın hükmü liderindir ve denetimin üçüncü bölümünün bulgularıyla verildi; yanında kanıtının
yeri yazılıdır. Aşağıdaki tarihli paragraflar ölçümün gidişidir; tarihleriyle olduğu gibi durur, bugünkü durum bu bloktadır.

- **Satır 1 (sözleşme): sağlandı.** Her `main` doğrulamasının ve CI'ın sözleşme testleri taşır; dondurulan akışlar planın
  1.3'ünde adlarıyla yazılıdır, doğrulamalar planın "`main` doğrulandı" girdilerindedir (son yazılı olanı `66a64553`,
  2026-12-13: sözleşme 150 test). Bu kaydın bir bölümü değildir.
- **Satır 2: sağlandı**, üç kanıtla (6): kesinti akışları bu kayıttadır; yüklemeden sonra önizleme web akışı F2'de ve kabuğun
  dosya akışındadır; düğüm değişimi sunucu bütünleştirme testindedir. Kesinti akışları 2026-12-09'da koştu, pay deposunun
  çağrıları kendi iş parçacıklarına taşınmadan (2026-12-13; `m4-share-silence`, `m4-share-writes`) önce, ve yeniden koşulmadı
  (CI'da yoklar). Bugünkü kodda sunucu yanını her doğrulamanın yükleme bütünleştirme testleri (`UploadStallTests`,
  `UploadTwoNodeTests`, `UploadEndpointTests`), masaüstü iş akışının dosya senaryoları ve laboratuvarın gerçek bir paya karşı
  yüz yükleyicisi (15.3) taşır. Küçük resmin kendi yüklemesi kesinti altında gösterilmedi.
- **Satır 3: sağlandı.** Yerel yarısı (sahte tarayıcıyla zararlının hiçbir yoldan verilmemesi, süresinde bitmeyen taramanın
  "taranamadı"ya geçmesi) her doğrulamanın bütünleştirme testleridir (planın "Kapanış denetimi, birinci bölüm" girdisi).
  Laboratuvar yarısı: gerçek sağlayıcı kanıt verdi, zararsız dosyalar temiz bitti, sınama metni zararlı bitti (11.4);
  sağlayıcının kendisine verileni okuduğu ve 128 MiB'lık tavan süreye dayanır, bir algılamaya değil (12.3, 13.4); bir
  arabelleğin içindeki zararlı içeriğin bulunduğu zararsız bir örnekle gösterilemez; gerçek zamanlı koruma kapalıyken ya da
  edilgen kipteyken sağlayıcının yanıtı sahnelenmedi (12.6).
- **Satır 4 (yetki): sağlandı.** Sunucu bütünleştirme testleri ve sözleşme akışları (`m4_download_authorization`,
  `m4_preview_rules`, `m4_file_message_read`) her `main` doğrulamasında taşır; satırı kapanış denetiminin birinci bölümü okudu
  ve bulduğu eksikler iki paketle kapandı (planın "Kapanış denetimi, birinci bölüm" girdisi ve sonraki iki girdi). Bu kaydın
  bir bölümü değildir.
- **Satır 5: sağlandı**, CI koşucusunda, yönetici hesabıyla yükseltilmiş bir süreçte (7A; `324a463d`, `9869590c`, `a2c7141f`
  ve `357ff52a` turları, sonuncusu geri çekilmeli ve çıkış düzeltmeli kodda). **Adlı sapma: standart bir kullanıcının
  yükseltme istemi olmadan kurulumu ve güncellemesi hiçbir yerde gösterilmedi**: koşucu yükseltilmiştir, laboratuvarın
  istemcisi Windows Installer varsayılanı bunu reddeden bir sunucu Windows'udur, sahip o ilkenin bir koşu süresince
  değiştirilmesine yanıt vermedi (planın "`m4-lab-desktop3` birleşti" girdisi, karar 4). Laboratuvarın eklediği (13–16):
  Authenticode'un gerçek bir makinenin deposunda geçerli okunması (13.3), eski sürümün ve başka imzalayanın gerçek bir düğümle
  reddi (13.3, 14.3), kabuğun turunun devire kadar yürümesi (14.3, 16.3). Yedek ayak (16.3) yükseltilmiş bir kurulumdur
  ve yalnız 6. satıra sayılır.
- **Satır 6: adlı sapmalarla sağlandı.** Makine kapsamı: üç yapılandırma, ilke 0'la (13.2) ve ürünün varsayılanıyla, geri
  çekilme üzerinden (16.2); adresin ilke anahtarından okunması yalnız ilke 0'la (13.2). Kullanıcı kapsamı: kurulumlar yalnız
  yükseltilmiş. Kabuğun turu üç yapılandırmada ilke 0'la (14.3) ve doğrudan yapılandırmada varsayılanla (16.3) devire ulaştı.
  Kurulum, B'nin açılması, oturum ve yerel veri yalnız doğrudan yapılandırmada, `RELAUNCH=1`'siz yükseltilmiş bir kurulumdan
  gösterildi (16.3). Gösterilmeyenler: kabuğun kendi `msiexec`'inin başarması, kurucunun yeniden başlatması, kullanıcı
  kapsamında proxy ve PAC'ta devrin ötesi, paketin WinHTTP yolu, alan üyesi olmayan bir makinede form, Windows 10/11 ve bir
  kişinin oturumu. İki genel sapma: istemci olarak kullanılan sunucu makineleri ve ekranda kimsenin olmaması (13.1, 14.1,
  16.1).
- **Satır 7: iki kümeyle sağlandı** (7): ikinci küme ("uzun geçmişle") en kötü açılış 0,769 sn, bellek 185,4 MB; birinci küme
  tanı olarak kalır. İki küme de geri çekilmeden ve çıkış düzeltmesinden eski kabuk kaynaklarıyla (`5d4d914d`) ölçüldü.
  Geri çekilmenin izlemesi eşli koşularla ölçüldü: ilk boyama ölçümün içinde değişmedi, gezinmenin ilk yanıtına yaklaşık
  10 ms eklendi (17.5). Çözümleyicisi arızalı bir istemcide ilk açılış yaklaşık 5,6 sn'de, sonrakiler 0,28 sn'de yüklenir
  (16.2). "Mesajlaşmada" tanımı: koşudan önceki görev yazısı (2026-12-09) istemcinin bir konuşmanın birkaç yüz mesajını
  tuttuğunu söyledi, nerede tuttuğunu söylemedi, ve bellek okunurken tutulan sayıyı istedi; o sayı ölçülmedi; lider koşudan
  sonra koşulu yerel depoyla (550 mesaj) okumaya karar verdi (7, "İkinci küme"; planın "`m4-desktop-budgets-history`
  birleşti" girdisi, karar 2).
- **Satır 8: liderin kararıyla sağlandı**, adlı sapmasıyla (koşu ve küme sınırı; 3.4). Kaydın andığı yapıda (`eb4f86b5`), iki
  depo paketinden önce ölçüldü ve yeniden ölçülmedi; liderin gerekçesi ikisi için de geçerlidir: sohbetin sıcak yolu depoyu
  hiç çağırmaz, deponun üç iş parçacığı kümesi kendisinindir, hiçbiri havuzdan değildir. Geliştirme makinesinde, düğüm
  işlemcilerinin yarısına (32'nin 16'sı) kapatılmışken ölçüldü. Başka bir yük altında (iki işlemcili laboratuvar düğümünde
  200 dosya istemcisi) sohbetin onay ortancası 110–125 ms'ye çıktı (15.7, 4. madde): bu satırın dışındadır, M7'nin kapasite
  listesindedir.
- **Satır 9 (web): sağlandı.** Web akışları ve ilk yük bütçesi her `main` doğrulamasında taşır (planın "`main` doğrulandı"
  girdileri; son yazılı olanı `66a64553`: 45 akış, ilk yük 247,08 / 250 kB). Bu kaydın bir bölümü değildir.
- **Satır 10: sağlandı, bir nitelemeyle ve adlı sınırlarıyla.** Kesintide yeni dosya istekleri 503 alır; gövdesi akmakta olan
  bir indirme 503 alamaz, bağlantısı kesilir; yazması bitmiş, yoldaki bir parça yine 204 alabilir (15.4: 196 parçanın 185'i
  503, 11'i 204). Gerçek bir SMB sunucusu ve iki yüz istemciyle sohbet ve hazır olma etkilenmedi (15.4). Adlı sınırlar:
  sessizlik Windows'un bağlantıları düşürmesine yol açan bir kuraldı (açık bir oturumda yanıt vermeyi bırakan sunucu değil);
  tek düğüm; dosya sunucusu SQL makinesiydi; hizmet LocalSystem, DFS yok, tek Windows ve SMB sürümü, yavaş bağlantı yok
  (15.1, 15.6). Son laboratuvar koşusundan sonra birleşen üç düzeltme (`m4-share-outage-polish`) yalnız testlerle
  gösterilmiştir (15.4 ve 15.7'nin tarihli notları).
- **Satır 11: sağlandı**, bölüm 9 ile ve 9.1'in sapmalarıyla. Ayrıca gösterilmeyenler: günlük yedeği zinciri (9.4, 12.5);
  Kerberos yalnız açık kimlik bilgileriyle, `kerberos-ticket` denetimi atlandı (9.5 (a)); tarayıcıdan sessiz Windows oturumu
  ve OIDC (planın "`m4-lab-carryover` birleşti" girdisi).
- **Satır 12: bu denetimle sağlandı.** Kapanış denetimi üç bölümdür (2026-12-06, 2026-12-10, 2026-12-14); üçüncü bölümün
  bulgularının kayda ve işletim belgesine düşenleri burada düzeltildi ya da adlandırıldı; planda kalanlar (C2, A4 ve A8'in
  plan cümleleri, C1'in plandaki aktarımı, B5, `m4-closing-debts`'in birleşme girdisi) liderin planındaki kapanış
  girdisindedir.

Bu kaydın bölümleri: 1–8 bu makinedeki kayıtlı ölçümler ve CI turu, 9–16 laboratuvar, 17 işletim belgesinin andığı ve
başka bölümde olmayan yerel ölçümler (2026-12-14'te eklendi).

Durum (2026-12-10, `m4-desktop-budgets-history`): satır 7'nin iki kümesi vardır (7). Birincisi "boş konuşmalarla"dır ve
değişmedi. İkincisi "uzun geçmişle"dir. Onda kişinin beş konuşmasının her biri 2.000'i aşkın mesaj tutar, birinde 20 resim
vardır. Kişi her konuşmada en az on sayfa geri gidip en yeniye döner. Geçerli üç koşunun (h01, h02, h04) en kötüsüyle açılış
0,769 sn'dir, bellek 185,4 MB'tır: ikisi de sınırın (1,0 sn; 300 MB) içinde, **bu kümeyle de sınırlara karşı tuttu**. Bellek sınırın yarısını (150 MB) geçtiği için planın karar 6'sı satıra yeniden
bakılmasını istiyordu; lider baktı ve karara bağladı (2026-12-10, planın "`m4-desktop-budgets-history` birleşti" girdisi):
**satır 7 iki kümeyle sağlandı**, ayar yapılmadı. Dördüncü koşu gerekti, çünkü h03
`vmmem` yüzünden geçersizdi.

Durum (2026-12-10, liderin kararlarından sonra): kayıtlı sıranın bütün adımları yapıldı ve kayıtlıdır: veri adımları (yedek,
4.3, 5, bölüm 1), satır 8 (3.4), satır 2 (6), satır 7 (7). **Satır 8: sağlandı (liderin kararıyla; adlı sapma: koşu
sınırı)** *(2026-12-13, kapanış denetiminin ikinci bölümünden: sapma koşu ve küme sınırıdır; 3.4, "Adlı sapmanın ikinci
yarısı")*; yazılı kuralın dar okumasıyla bu makinede belirlenemedi, kayıt bunu da yazar (3.4). **Satır 2: sağlandı**, üç
kanıtla: kesinti akışları bu kayıttadır, yüklemeden sonra önizleme web akışı F2'de, düğüm değişimi sunucu bütünleştirme
testindedir; küçük resmin kendi yüklemesi kesinti altında gösterilmedi (6). **Satır 7: sağlandı**, ölçüldüğü koşulla: beş
birebir konuşma, kısa geçmiş; uzun geçmiş ve medya ölçülmedi (7). *(Düzeltme, 2026-12-13, kapanış denetiminin ikinci
bölümünden: bu cümle satır 7'nin birinci kümesini, "boş konuşmalarla"yı anlatır. Satırın bugünkü hükmü ikinci kümeyledir,
"uzun geçmişle": açılış 0,769 sn, bellek 185,4 MB; uzun geçmiş ve yirmi resim ölçüldü, lider satırı iki kümeyle sağlanmış
saydı (planın "`m4-desktop-budgets-history` birleşti" girdisi, karar 1). Yukarıdaki paragraf ve bölüm 7, "İkinci küme";
birinci küme tanı olarak kalır, planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 6.)* Kararlar ve gerekçeleri planın "Liderin ölçüm kararları"
girdisindedir (`docs/m4-plan.md`, 2026-12-10; başlığı "Liderin ölçüm kararları (2026-12-09 akşamı verildi, 2026-12-10'da
gerekçeleriyle buraya yazıldı …)"); kayıt onları bu girdiyle anar. Bu kayıtta yazılmayan: laboratuvar bölümlerinin açık
kalanları (9–11). Çıkış tablosu liderindir. Aşağıdaki tarihli paragraflar ölçümün gidişidir. *(2026-12-14, kapanış
denetiminin üçüncü bölümünden: bu paragraf yalnız 8, 2 ve 7. satırlara hükmeder. Laboratuvar bölümleri artık 9–16'dır; açık
kalanlar bölümlerin kendi alt bölümlerindedir (11.5, 12.6, 13.6–13.7, 14.6, 15.6, 16.4), 9 ve 10'un böyle ayrı bir alt
bölümü yoktur; on iki satırın bugünkü durumu en üstteki 2026-12-14
bloğundadır.)*

Durum (2026-12-09, `m4-measure` bölüm A): kayıtlı sıranın veri adımları yapıldı. Yedek alındı ve doğrulandı, "önce" ve
"sonra" okumaları (4.3), M4 göçü (5) ve iki arama dizininin biçim 5'e yeniden kurulması (bölüm 1) kayıtlıdır. Satır 8
(3.4) ile masaüstü satırları (6, 7) henüz kaydedilmedi.

Durum (2026-12-09, `m4-measure` bölüm B): satır 8'in kayıt dışı ilk koşusu (L0) sınama düğümü ürünün çöp toplayıcı ayarıyla
koşmadığı için durduruldu (3.4). Araç düzeltildikten sonra (`m4-testnode-runtime`) küme baştan koşuldu: yeni bir kayıt dışı
ilk koşu (M0) ve altı koşu (M1–M6). Yedi koşunun hepsinde aracın bütün denetimleri geçti.

Durum (2026-12-09, `m4-measure` bölüm B'nin devamı): liderin kararıyla geçerliliğin birimi evredir ve Defender'ın tarama
motoru ölçülen yolun parçasıdır (bölüm 2). M1–M6 evre evre yeniden yargılandı: yükleme evresi M1, M2, M3, M5, M6'da, kararlı
pencerenin geri kalanı yalnız M1 ve M2'de geçerli. Liderin tanıdığı ek koşularla örnek yeniden başlatıldı, kayıt dışı N0'dan
sonra ilk kayıtlı koşu N1 iki evresiyle geçerli ve geçti. Satır 8'in hükmü yukarıda ve 3.4'tedir.

Durum (2026-12-09, `m4-measure` bölüm C): masaüstü satırları kayıtlıdır. Satır 7: üç geçerli `measure.ts --recorded`
koşusunun (m01–m03) en kötüsü, açılış ortancalarının en yükseği 0,724 sn, özel çalışma kümelerinin en büyüğü 137,8 MB (beş
birebir konuşmada, açılışlarda akışta 3–4 satırla; bölüm 7; aşağıdaki "en az üç geçerli koşu" kuralı bu satıra da uygulandı,
liderin 10. kararındaki "bir kez"i lider düzeltti). Satır 2: masaüstünde ve web'de art arda beşer gürültülü koşu ve birer
sessiz koşu, hepsi geçti (bölüm 6). İki satırın hükmü yukarıda ve 6, 7'dedir.

İskelet `m4-measure-tools`'tandır (2026-12-06); bölüm 9 ve 10 laboratuvarındır (2026-12-08). *(2026-12-14: 11–16 da
laboratuvarındır, 7A CI turunundur, 17 işletim belgesinin andığı yerel ölçümlerindir.)* Ölçümü alacak komutlar, koşulların
yazılacağı tablolar, geçerlilik kuralları ve boş sonuç tabloları buradadır. Kayıtlı koşular `m4-measure` paketinde yapılır.
Plan onları pilot haftasından sonraya koymuştu, yalnız pilot yüzünden. Pilot 2026-12-09 02:03Z'de kalıcı olarak durdu ve
liderin kararıyla ölçüm aynı gün yapıldı; koşullar "pilot durmuş" yazar. Her bölüm, sonucu yazılana kadar "henüz
kaydedilmedi" der.
Araçların ayrıntısı `docs/load-tools.md` "M4 eklemeleri" bölümündedir. Küçük ölçekteki tanı koşuları da oradadır, kayda
girmez.

Ortak kurallar M3 kaydının 8.1'indeki gibidir (`docs/m4-plan.md` §6). Bir satır ancak en az üç **geçerli** koşunun en
kötüsüyle "sağlandı" olur (satır 8'de geçerliliğin birimi evredir: bölüm 2, liderin 2026-12-09 kararı). Durum değişikliğinden sonraki ilk koşu kayda girmez (bu kural süre ölçen koşular içindir;
masaüstü bütçelerinde ve kesinti akışlarında nasıl okunduğu 6 ve 7'dedir, planın girdisiyle). Geçersiz koşuda görülen sayı sonuç değildir.
Yapılamayan ölçüm "yapılamadı" diye nedeniyle yazılır.

## 1. Ortak koşullar

Her kayıtlı kümeden önce doldurulur. Küme boyunca değişen olursa yeni küme başlar. Bir sütun bir kümedir; "Ne yazılır"
sütunu kuraldır. Satır 8'in kararlı pencere geri kalanı bu kuralı aşar: üç geçerli örneği küme 2'den (M1, M2) ve küme
3'ten (N1) gelir; bu, adlı sapmanın parçasıdır (3.4, "Adlı sapmanın ikinci yarısı").

| Kalem | Ne yazılır | Veri adımları (bölüm A: yedek, 4, 5, bölüm 8 adım 7; 2026-12-09 12:55–15:04 UTC) | Satır 8, küme 1: L0 (düzeltmeden önce, kayıt dışı; 3.4) | Satır 8, küme 2: M0–M6 (düzeltilmiş araç; 3.4) | Satır 8, küme 3: N0–N1 (ek koşular, liderin 2026-12-09 akşamki kararı, bölüm 2; 3.4) | Masaüstü (6, 7; satır 7'nin iki kümesi: önce birincinin koşulları, ikincininki "İkinci küme" diye) |
|---|---|---|---|---|---|---|
| Yapı | commit, Release, `server/Yanki.slnx` 0 uyarı; "önce" ölçümünün yapısı ayrıca, bölüm 4 | `main` `260c6bad`, Release, `dotnet build server/Yanki.slnx -c Release -m:1 -p:NodeReuse=false`, 0 uyarı 0 hata, bir kez derlendi. Daldaki sonraki commit'ler yalnız belge ve rapordur, kodu değiştirmez; sonraki bölümler yeniden derlemez. "Önce" aracı: 4.3 | Bölüm A'nın yapısı (`260c6bad`) | `main` dala birleştirildi (`eb4f86b5`; kodu `main` `72e61cc5` ile aynı, `260c6bad`'den yalnız sınama düğümünün projesi, yük araçlarının rapor alanları ve bir sınama ile ayrılır, `m4-testnode-runtime`), aynı komutla bir kez yeniden derlendi (Release, 0 uyarı 0 hata, 16:25Z). Bölüm A'nın sayıları (okumalar, göç, dizin yeniden kurma) `260c6bad`'de alındı ve geçerlidir: sınama düğümünü kullanmazlar. Derlenmiş `yanki-testnode.runtimeconfig.json` `yanki.runtimeconfig.json` ile bayt bayt aynıdır (`System.GC.Server` `true`, `System.GC.DynamicAdaptationMode` 0). Düğüm sınama düğümü `yanki-testnode`'dur (3.1, `docs/load-tools.md` "Sınama düğümü ürün gibi koşar"). | Küme 2'nin yapısı (`eb4f86b5`), yeniden derlenmeden | Sunucu: bölüm B'nin Release yapısı (`eb4f86b5`, kodu `main` `72e61cc5`), yeniden derlenmedi; düzenek onu `YANKIE2E_CONFIGURATION=Release` ile kullandı (varsayılanı Debug'dır; Debug yapısı yapılmadı). Kabuğun sınama derlemesi dalın ucunda (`5d4d914d`; `eb4f86b5`'ten sonraki commit'ler yalnız belge ve rapor) bir kez: `cargo build --release --locked --features test-run --target-dir target/test-run` (`CARGO_BUILD_JOBS=12`, 0-23), 20:36:44–20:38:13Z, hiçbir şey indirilmedi; sürüm 0.1.0, SHA-256 `300cc7b3…` (raporda tam). İstemci: `pnpm install --frozen-lockfile` (20:36Z), web'in üretim yapısı (`vite build`, düzeneğin kendi yardımcısıyla) bir kez düzeneğin ortak iş klasörüne (20:37Z), m01'den s02'ye bütün koşular onu kopyaladı; kısa klasör 21:10Z'de silindiğinden m02 ve m03'ten önce aynı kaynaktan aynı yardımcıyla bir kez daha yapıldı (21:15:51–21:16:00Z; dalın ucu `d57e9783`, `5d4d914d`'den sonraki commit'ler yalnız belge ve rapor). Sunucu ve kabuk m02 ve m03 için yeniden derlenmedi. Düğüm: bütçelerde ürün düğümü `yanki.exe`, kesinti akışlarında sınama düğümü `yanki-testnode.exe` (düzeneğin çıktısı: "test node at …"). Derlenmiş `yanki-testnode.runtimeconfig.json` `yanki.runtimeconfig.json` ile bayt bayt aynıdır (`System.GC.Server` `true`, `System.GC.DynamicAdaptationMode` 0); çalışan düğümün toplama kipi okunmadı: düzenek onu yazmaz, düğümün logu koşunun klasörüyle silinir. **İkinci küme (7, uzun geçmişle):** sunucu bu paketin dalının tabanında (`1cf4d18c`) aynı komutla, Release, 0 uyarı 0 hata (21:53Z); kaynakları birinci kümenin yapısınınkiyle aynıdır. Kabuğun sınama derlemesi aynı komutla 21:55Z'de bitti, dalın o anki ucu `afc4c7ea`'nın kaynaklarından (`src-tauri` `5d4d914d`'den beri değişmedi), SHA-256 `8e059d55…`; kaynağı birinci kümeninkiyle aynıdır, özeti başka klasörde derlendiği için farklıdır. Koşular düzeneğin `f0ea548a` commit'iyle koştu (raporların `conditions.commit`'i; o commit derlemeden sonra yapıldı ve yalnız düzeneği değiştirdi). Web'in yapısını düzenek kendisi bir kez yaptı (22:00–22:01Z). Düğüm sınama düğümü `yanki-testnode.exe`'dir (resimler için pay ve tarayıcı gerekir). Koşan sürecin toplayıcısı okundu: sunucu, 24 yığın (iş parçacığı adlarından; raporun `conditions.nodeRuntime`'ı, bölüm 7) |
| Makine | mantıksal işlemci ve fiziksel çekirdek sayısı, bellek; model adı yazılmaz | 32 mantıksal işlemci, 16 fiziksel çekirdek, 127 GiB bellek (136.592.662.528 bayt) | aynı | aynı | aynı | aynı. İkinci küme: aynı |
| İşlemci düzeni | M3 kaydının 5.1'indeki gibi: üreteç 0-7, SQL 8-15 iş nesnesiyle, düğüm ve arama süreçleri 16-31; koşu başında ve sonunda geri okunur | Yük yok. Okumalar (4.3): araç 0-7, SQL sınırsız (örnek bu bölümde yeni başlatıldı, iş nesnesi yok). Göç: sınır yok. Yeniden kurma: iki arama süreci 16-31 (`cluster.json`, `0xFFFF0000`), SQL sınırsız | Üreteç 0-7 (`0xFF`), SQL 8-15 (`0xFF00`, `load`'un iş nesnesi; örnek 12:55Z'de sınırsız başlatılmıştı, iş nesnesine L0 koydu; L0'ın sonunda süreç maskesi `0xFF00`, `sqlAffinityAtEnd` `0xFF00`, 8 zamanlayıcı çevrimiçi), sınama düğümü ve iki arama süreci 16-31 (`0xFFFF0000`). `cluster.json` ve süreç maskeleri koşudan önce ve sonra geri okundu. | Küme 1'in düzeni. Örnek 16:26:00Z'de yeniden başlatıldı (sınırsız); M0 onu iş nesnesine koydu, her koşunun başında ve sonunda SQL süreç maskesi `0xFF00` (M0'ın başında `0xFFFFFFFF`), `sqlAffinityAtEnd` `0xFF00`, 8 zamanlayıcı çevrimiçi; üreteç `0xFF`, sınama düğümü ve iki arama süreci `0xFFFF0000` (sürücü düğümün maskesini her koşuda süreç başladıktan ~10 sn sonra okudu). | Küme 1'in düzeni. Örnek M6'dan sonra durdurulmuştu (19:30:47Z), 19:38:53Z'de yeniden başlatıldı (sınırsız, `0xFFFFFFFF`); N0 onu iş nesnesine koydu; N0'ın sonunda ve N1'in başında ve sonunda SQL süreç maskesi `0xFF00`, `sqlAffinityAtEnd` `0xFF00`, 8 zamanlayıcı çevrimiçi; üreteç `0xFF`, sınama düğümü ve iki arama süreci `0xFFFF0000`; `cluster.json` ve süreç maskeleri arama süreçleri hazır olduktan sonra (19:40Z) ve her koşudan önce ve sonra geri okundu | Düzenek ve başlattıkları 0-23'te (`cmd /c start /b /wait /affinity FFFFFF`; bütçe raporu `harnessAffinity` `0xffffff`); örnekleyicinin okuduğu maskeler: düğüm, kabuk, kabuğun WebView2 süreçleri ve `cut-web`'in Edge'i `0xFFFFFF`. Düzeneğin LocalDB örneğinin `sqlservr`'ı sınırsızdı (`0xFFFFFFFF`): LocalDB onu düzenekten devralmadan başlatır. İkinci küme: aynı düzen (`harnessAffinity` `0xffffff`); örnekleyicinin okuduğu maskeler: sınama düğümü, kabuk ve kabuğun WebView2 süreçleri `0xFFFFFF`, düzeneğin LocalDB `sqlservr`'ı `0xFFFFFFFF` |
| Yazılım | Windows yapısı, .NET SDK ve çalışma zamanı, SQL Server LocalDB sürümü ve baskısı, WebView2 sürümü (bölüm 7), Edge sürümü (bölüm 6) | Windows 11 26H2, yapı 26300.10248; .NET SDK 11.0.101, çalışma zamanı 10.0.16 (hedef `net10.0`); SQL Server LocalDB 17.0.4025.3, "Express Edition (64-bit)" (örnekten okundu) | bölüm A ile aynı | bölüm A ile aynı | bölüm A ile aynı | bölüm A ile aynı; WebView2 158.0.4370.61 (bütçe raporu, `Edg/158.0.4370.61`), Edge 158.0.4370.61 (kurulu `msedge.exe`'nin sürümü); Node 24.16.0, Rust 1.99.1. İkinci küme: aynı (Windows yapısı 26300.10248, SDK 11.0.101, çalışma zamanı 10.0.16, WebView2 158.0.4370.61, Node 24.16.0, Rust 1.99.1) |
| Veritabanı | K9: `m3pair`, 15.050 kullanıcı; koşu başındaki mesaj sayısı; veri ve günlük dosyalarının diski ve boyutları; `AUTO_CLOSE`, kurtarma modeli | `m3pair`, 15.050 kullanıcı; başta 115.502.727 mesaj, bölüm A'nın sonunda 115.516.927 mesaj ve 10.000 ek (okumaların yazdığı); veri dosyası 44.000 MB ayrılmış (başta 36.770, sonda 36.750 MB dolu), günlük 3.136 MB, ikisi de ikinci diskte; `AUTO_CLOSE OFF`, `SIMPLE`. 7 göç (bölüm 5) | L0'ın başında 115.516.927 mesaj, 10.000 ek; veri dosyası 44.000 MB ayrılmış, 36.751 MB dolu; günlük 3.136 MB. L0'ın sonunda 116.447.887 mesaj (+930.960), 23.560 ek, 37.340 MB dolu (+589 MB). Baskının veritabanı tavanı örnekten okundu: 51.200 MB (bu örnekte tavanın üstünde bir `CREATE DATABASE` denendi, Msg 1827 "licensed limit of 51200 MB per database" ile reddedildi; veritabanı ya da dosya oluşmadı). Veri dosyasının büyüme adımı 8.192 MB'tır: 44.000 + 8.192 > 51.200 olduğundan dosya büyüyemez, kullanılabilir alan ayrılmış 44.000 MB'tır. Karar 7'nin hesabı: (44.000 − 36.751 − 2.048) / koşu başına ~600 MB ≈ 8 koşu sığar; L0'dan sonra ölçülen 589 MB ile (44.000 − 37.340 − 2.048) / 589 ≈ 7,8, yani L0'dan sonra en çok yedi koşu (görevin 8. kararındaki sekiz denemenin kalanı) sığar. `tempdb` L0'dan önce M3 kaydının 8.1'indeki gibi 256 / 128 MB'a getirildi (15:09:43Z; örneğin başlatılmasından sonra 9 MB'tı); L0'ın sonunda aynıydı. `AUTO_CLOSE OFF`, `SIMPLE` | M0'ın başında 116.447.887 mesaj, 23.560 ek, 37.340 MB dolu; M6'nın sonunda 122.964.607 mesaj, 118.480 ek, 39.621 MB dolu. Bir koşu 930.960 mesaj ve 13.560 ek ekledi; veri dosyasında 316–343 MB (karar 7'nin hesabındaki 589 MB'tan az). Karar 7'nin hesabı her koşudan önce yeniden yapıldı (koşudan önceki dolu alan, sığan koşu): M0 37.340 MB, 7,8; M1 37.683, 7,3; M2 38.011, 6,7; M3 38.327, 6,2; M4 38.651, 5,6; M5 38.978, 5,1; M6 39.303, 4,5; M6'dan sonra 39.621 MB, 3,96. Liderin düzeltmeden sonraki kararı (planın 2026-12-09 girdisi: veritabanının yeri en çok yedi koşuya yeter) bu kümeye en çok yedi koşu verdi: M0–M6; L0 ile birlikte görevin 8. kararındaki sekiz deneme dolar. `tempdb` örneğin yeniden başlatılmasından sonra (16:26:00Z, 8 MB) aynı komutla yeniden 256 / 128 MB'a getirildi (16:26:01Z); her koşunun başında ve sonunda 256 / 128 MB okundu. `AUTO_CLOSE OFF`, `SIMPLE` | Sekiz denemenin ötesinde, liderin 2026-12-09 akşamki ek koşular kararıyla (bölüm 2). N0'ın başında 122.964.607 mesaj, 118.480 ek, 39.621 MB dolu; N0'dan sonra 123.895.567 mesaj, 132.040 ek, 39.943 MB (+322); N1'den sonra 124.826.527 mesaj, 145.600 ek, 40.269 MB (+326). Karar 7'nin hesabı her koşudan önce, M0'dan beri görülen en büyük büyümeyle (343 MB, M0; L0'ın 589 MB'ı değil): N0 (44.000 − 39.621 − 2.048) / 343 ≈ 6,80; N1 (44.000 − 39.943 − 2.048) / 343 ≈ 5,86; N1'den sonra (44.000 − 40.269 − 2.048) / 343 ≈ 4,91. `tempdb` örneğin yeniden başlatılmasından sonra (8 MB) aynı boyutlara getirildi (19:38:54Z); N0 ve N1'in başında ve sonunda 256 / 128 MB. `AUTO_CLOSE OFF`, `SIMPLE` | `m3pair` kullanılmadı. Her koşu düzeneğin kendi LocalDB örneğini ve veritabanını koşunun klasöründe kurar, tohumlar (`rig.ts`: 26 kullanıcı, kişi başına 6–8 birebir sohbet, 3000 mesaj, grup ve kanal yok) ve sonunda siler. Bütçenin bellek adımı beş birebir konuşma açar; her açılışta akışta 4, 4, 4, 3, 4 mesaj satırı çizildi (üç koşuda da, raporun `result.memory.opened`'ı; sanal listede sayfadaki satır, konuşmanın uzunluğu değil). Bütçe raporunun koşul metni "20 seeded users" yazar, düzeneğin tohum komutu 26 verir (aracın metni eskimiş; sayıyı etkilemez). İkinci küme: aynı tohum. Ayrıca kişinin beş konuşmasına ürünün gönderim yolundan 2.000'er mesaj, birine 20 resim mesajı yazılır (bölüm 7): koşu başına 10.000 metin ve 20 resim mesajı. Düzenek koşunun sonunda siler |
| Yedek | (liderin kararı 3) | Göçten ve "önce" okumalarından önce, sistem diskinde, küme klasörünün dışında: kopya-yalnız tam yedek, `CHECKSUM`. Sıkıştırma baskıca reddedildi (Msg 1844, Express), sıkıştırmasız alındı: 12:56:25–12:57:04, 38,2 sn; 38.564.691.968 bayt. `RESTORE VERIFYONLY … WITH CHECKSUM` geçti (8,3 sn). Geri yükleme yapılmadı | Kümeden önce yeni yedek alınmadı. Tek yedek veri adımlarınınkidir (sol sütun): göçten ve "önce" okumalarından önceki durumu tutar (115.502.727 mesaj, 0 ek), L0'ın başındaki durumu değil (115.516.927 mesaj, 10.000 ek). Geri yükleme yapılmadı | L0 ile M0 arasında yedek alınmadı; tek yedek veri adımlarınınkidir. Geri yükleme yapılmadı | M6 ile N0 arasında yedek alınmadı; tek yedek veri adımlarınınkidir. Geri yükleme yapılmadı | — |
| Oturumlar | tohum oturumlarının geçerlilik sonu; gerekirse koşulardan önce `yanki-seed sessions` | Göçten sonra SQL'den okundu (13:01Z): 15.050 oturum, hiçbiri iptal edilmemiş, hepsi 2026-12-10 07:15:34Z'ye dek geçerli (90 günlük mutlak ömür; son görülme 2026-12-04, 30 günlük kayan ömür içinde). Yenilenmedi | Her koşudan önce ve sonra SQL'den okundu: 15.050, hiçbiri iptal edilmemiş, hepsi 2026-12-10 07:15:34Z'ye dek; yenilenmedi | Her koşudan önce ve sonra SQL'den okundu: 15.050, hiçbiri iptal edilmemiş, hepsi 2026-12-10 07:15:34Z'ye dek; yenilenmedi | Her koşudan önce ve sonra SQL'den okundu: 15.050, hiçbiri iptal edilmemiş, hepsi 2026-12-10 07:15:34Z'ye dek; yenilenmedi | Düzeneğin tohumu her koşuda 12 saatlik oturumlar yazar (`--session-hours 12`). İkinci küme: aynı |
| Dosya payı | sistem diskinde kümenin klasöründe aracın kendi klasörü, her koşudan sonra silinir; kayıtlı koşu varsayılan tabanla başlar, `--min-free-gb` verilmez: koşu başında boş alan en az 80 GB ve planlanan yazmanın iki katı, varsayılanlarla ~81 GB; rapor planlanan yazmayı ve tabanı yazar: `files.config.plannedWriteGb`, `requiredFreeGb` | — | Kümenin klasöründe `files\<koşu>` (sistem diski). L0: başta 222,6 GB boş, planlanan yazma 40,3 GB, gerekli boş alan 80,7 GB (`--min-free-gb` verilmedi); sonda pay 39,5 GB tutuyordu ve silindi (`shareFolder.removed`). | Küme 1 ile aynı: başta 214,6–234,7 GB boş (M3'ün sonu, 213,8 GB, ile M4'ün başı, 234,6 GB, arasında sistem diskinde ~21 GB boşaldı; o arada bu bölümün sürücünün okumalarından başka komutu yoktu), planlanan yazma 40,3, gerekli 80,7 GB; her koşunun sonunda pay 39,5 GB tutuyordu ve silindi; sürücü her koşudan önce ve sonra payın klasörünü yok okudu. | Küme 1 ile aynı yer ve kural. Başta 225,4 ve 226,4 GB boş, planlanan ve gerekli aynı; sonda pay 39,5 GB tutuyordu ve silindi | Sınama düğümünün payı koşunun klasöründedir (sistem diski), düzenek koşunun sonunda siler; bütçeler pay kullanmaz. İkinci küme: sınama düğümünün payı koşunun klasöründedir; 20 resim önizlemeleriyle oraya yüklenir, düzenek koşunun sonunda siler |
| Tarayıcı | gerçek sağlayıcı mı yedek mi; sağlayıcının kimliği ve sürümü `scanner_proofs`'tan; Defender'ın durumu yalnız ürünün okuduğu kadar | — | Gerçek sağlayıcı, aracın ölçüm tarayıcısıyla (`--scanner amsi`): `scanner_proofs`'tan "Windows Defender IOfficeAntiVirus implementation", `4.18.26100.4 MpOav.dll`. Defender'ın ayarı okunmadı ve değişmedi. | Küme 1 ile aynı sağlayıcı ve sürüm (her raporun `files.config`'i); Defender'ın ayarı okunmadı ve değişmedi | Küme 1 ile aynı sağlayıcı ve sürüm (her raporun `files.config`'i); Defender'ın ayarı okunmadı ve değişmedi | Kesinti akışlarında sınama düğümünün sahte tarayıcısı (düzeneğin tasarımı, `rig.ts`); gerçek AMSI kullanılmadı. Bütçeler dosya taramaz. İkinci küme: resimler sınama düğümünün sahte tarayıcısından geçer; gerçek AMSI kullanılmadı |
| Arama süreçleri | iki `search` süreci çalışıyor, dizinleri biçim 5'e yeniden kuruldu ve hazır; bölüm 3.1 ve 8, adım 7 | Bölüm 8, adım 7 (`search up --name m3pair --root <küme klasörü> --count 2 --ready-timeout 8h`, M4'ün yapısı; `--ready-timeout` varsayılan 4 sa yerine verildi, ~115M belge için): 13:02:09'da başladı. İki süreç de açılışta biçim 4 dizini reddetti ("format 4, this version reads 5", olay 3616) ve SQL'den yeniden kurdu (3603, 3604, 3605). İkisi de 15:03:58'de bitti: 115.516.927 belge (veritabanının o anki mesaj sayısı), tarama 7.306 sn, kurma 7.307–7.308 sn; `up` ikisini de 7.322 sn sonra hazır buldu. Yeni dizinler 34.136.897.584 bayt (her biri); eski biçim 4 dizinleri 34.127.016.527 ve 34.574.319.104 bayttı, ürün yeniden kurmadan sonra onları sildi. Olay numaraları, tarama ve kurma süreleri ve eski boyutlar arama süreçlerinin küme klasöründeki loglarından okundu (bölüm A'nın notlarına alındı; depoda yoktur); `search up`'ın kendi çıktısı ve durum okuması yalnız 7.322 sn'yi, belge sayılarını ve yeni boyutları taşır. Sistem diskinde boş alan başta 220,5 GB, sonda 223,0 GB. Yeniden kurma iki süreçte yan yana koştu (16-31), yanında yük yoktu. Süreçler hazır ve canlı beslemeyle çalışır bırakıldı (mesh kapalı, sorgu almaz) | Bölüm A'nın bıraktığı iki süreç (biçim 5, hazır, mesh kapalı; `load` yalnız api düğümünü durdurur). L0: başta 115.516.927, sonda 116.447.887 belge, besleme gecikmesi sonda 160 / 207 ms, ikisi de sonda çalışıyordu. L0'dan sonra yeniden derleme için durduruldular (15:43Z) | M0'dan önce aynı yapıyla `search up --name m3pair --root <küme klasörü> --count 2` ile başlatıldılar (16:26:22Z): ikisi de biçim 5 dizinini (bölüm A'nın 13:02'deki kuşağı) yeniden kurmadan açtı (olay 3601, 116.447.887 belge) ve 72 sn sonra hazırdı; koşular arasında yeniden başlatılmadılar. Her koşunun sonunda ikisi de çalışıyor ve hazırdı, belge sayısı veritabanının mesaj sayısına eşitti (M6'nın sonunda 122.964.607), besleme gecikmesi sonda 14–286 ms. Kümenin sonunda durduruldular (19:30:46Z). | N0'dan önce aynı komutla yeniden başlatıldılar (19:38:58Z): ikisi de aynı biçim 5 kuşağını yeniden kurmadan açtı (olay 3601, 122.964.607 belge) ve 73 sn sonra hazırdı; N0 ile N1 arasında yeniden başlatılmadılar; N1'in sonunda ikisi de çalışıyor ve hazırdı, 124.826.527 belge, besleme gecikmesi 29 / 13 ms. 20:31:28Z'de durduruldular, örnek 20:31Z'de | Yok: `m3pair`'in iki arama süreci ve örneği bölüm B'den beri durmuş, bu bölümde başlatılmadı. Düzeneğin düğümü `api,worker,search` rolleriyle kendi küçük dizinini koşunun klasöründe kurar. İkinci küme: aynı |
| Yanında çalışan | pilotun durumu; laboratuvar sanal makineleri; başka paket; `machine-reserved.flag` | Pilot durmuş (2026-12-09 02:03Z'den beri, kalıcı). Sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu. Başka paket yoktu; `machine-reserved.flag` liderin, bu paket için | Pilot durmuş; sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu; başka paket yoktu; `machine-reserved.flag` liderin, bu paket için; `load-running.flag` bu bölümce her koşu için alındı. Koşunun yanında yalnız iki örnekleyici (işlemci, `sample-cpu.ps1`, 5 sn; disk sayaçları, 1 sn) ve sürücü; yükten önce bir sessiz dakika. | Küme 1 ile aynı; koşular arka arkaya, aralarında yalnız sürücünün okumaları ve bu kaydın yazılması. Makinenin kendi işleri koşuların içinde görüldü (3.4): Windows Search (`SearchIndexer`, M3), .NET'in yerel görüntü derlemesi (`ngen`/`mscorsvw`, 18:03Z'den ~18:39Z'ye, M4; M5 o bittikten sonra başlatıldı), Sistem Geri Yükleme görevi (`SrTasks`, M5). Hiçbiri durdurulmadı, sınırlanmadı. | Küme 1 ile aynı. N0 ve N1'den önce (liderin ek koşular kararı, bölüm 2) sürücüden ayrı bir dakika aynı örnekleyiciyle bakıldı (19:40:48–19:41:48, 20:05:57–20:06:57Z): ikisinde de 0,5 mantıksal işlemcinin üstünde yabancı süreç yoktu, beklenmedi; N0 ve N1 arka arkaya koştu | Pilot durmuş; sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu; başka paket yoktu; `machine-reserved.flag` liderin, bu paket için; `load-running.flag` bu bölümce alındı (20:38:26Z) ve bırakıldı (21:10Z); m02 ve m03 için yeniden alındı (21:15:51Z) ve bırakıldı (21:18:59Z). Her koşunun yanında yalnız işlemci örnekleyicisi (`sample-cpu.ps1`, 5 sn, `-Watch 0xFFFFFF`). Sahibin oturumunda açık bir Edge (7 süreç) ve başka bir uygulamanın WebView2 süreçleri (6) vardı, ikisi de 0,3 mantıksal işlemcinin altında. Tüm makineye yayılan (`0xFFFFFFFF`) yabancı süreçlerin 5 sn'lik örneklerdeki en yüksek yükü: `vmmem` (laboratuvar sanal makineleri) koşu başına 0,20–2,38 mantıksal işlemci, `svchost` w02, w03, w05 ve s02'de 0,65–1,08; ayrıntı 6 ve 7'de. İkinci küme: pilot durmuş; sahibin laboratuvar sanal makineleri çalışıyordu (`vmmem` h03'ü geçersiz kıldı, bölüm 7); `machine-reserved.flag` yoktu; `load-running.flag` bu paketçe 22:00:37Z'de alındı (önce tanı koşuları), kayıtlı koşular boyunca tutuldu ve 23:36:41Z'de bırakıldı. Her koşunun yanında yalnız işlemci örnekleyicisi vardı. Sahibin oturumundaki Edge'in ve başka bir uygulamanın WebView2 süreçlerinin örneklerdeki yükü 0,0 mantıksal işlemciydi |
| Güç planı | okunur, değiştirilmez | "Yüksek performans" (okundu) | "Yüksek performans" (okundu) | "Yüksek performans" (okundu) | "Yüksek performans" (okundu) | "Yüksek performans" (okundu). İkinci küme: "Yüksek performans" (okundu) |
| Günlük düzeyi | `Information` | `Information` (arama süreçleri ve `yanki migrate`) | `Information` | `Information` | `Information` | Ürünün varsayılanı (düzenek düzey vermez). İkinci küme: aynı |

## 2. Geçerlilik ve başarısızlık

M3 kaydının 8.1'indeki kurallar (yabancı süreç kuralı evre başına, diskin tek yönlü kuralı, üretecin doygunluğu, kayıt dışı
ilk koşu) aynen geçerlidir. Satır 8'in kendi kuralları araçtadır (`docs/load-tools.md` "M4 eklemeleri"). Liderin ilkesi
(2026-12-06): koşu **yalnız** yük üretecin ya da makinenin bir nedeniyle uygulanmadığında geçersizdir; düğüm yükü almadığında
ya da taşımadığında koşu başarısızdır. Kayıt "ölçülemedi"yi "tutmadı"nın yerine yazmaz ve bir şeyi dışarıda bırakarak geçmez.
Ayrım şudur:

- **Geçersiz** (yük üretecin ya da makinenin nedeniyle uygulanmadı, ya da ölçülemedi): üreteç geç kaldı, yani M3'ün doygunluk
  kuralı düştü (zamanlayıcı gecikmesi p99 ya da işlemci), yükleme saatinin kendi gecikmesinin evredeki p99'u 50 ms'yi aştı,
  ya da üretecin kendi duraklamaları kaçan bir hızı açıklayabilecek kadar uzundu: evre penceresinde yükleme saatinin
  tıklarının 100 ms'yi aşan gecikmesinin toplamı, M3'ün zamanlayıcı gecikmesi yoklamasının aynı toplamı, ya da iş
  parçacığı havuzu yoklamasının aynı toplamı, nominal pencerenin %0,5'ini (beş dakikada 1,5 sn) aştı (liderin ikinci
  kararları, 2026-12-06; üçüncü toplam liderin aynı günkü kararıdır: yükleme yuvaları üretecin iş parçacığı havuzunda
  koşar, havuzun kuyruğu tıkandığında diğer iki toplam bunu görmez); iş parçacığı havuzu yoklaması evrede hiç örnek almadı (`threadPoolStallMs` `null`: üretecin duraklayıp duraklamadığı bilinmiyor); dosya mesajlarının hızı ±%1'in dışında (başarısız mesaj sunulmuş sayılır, bu kural onunla düşmez); bir ek "taranmadı"
  bitti (tarama koşmadı: kanıt yok ya da tarama kapalı); temiz sonuç sayısından az tarama ölçüldü; sınama düğümü dosya
  ölçülerini ya da payın durumunu yazmadı; kayıtlı koşuda düğümün raporladığı çöp toplayıcı `server` değil, uyarlamalı kipi
  (`gcDynamicAdaptationMode`) 0 değil, ya da yığın sayısı (`gcHeaps`) ya da işlemci sayısı (`processorCount`) düğümün
  maskesindeki işlemci sayısına eşit değil (2026-12-09, liderin kararı: o çekirdeklerde ürünün yapılandırması ölçülmemiştir;
  maske süreç başladıktan sonra verildiğinden bu bir yarıştır ve rapor kimin kazandığını gösterir). M3'ün geçersizlik
  nedenleri de geçerlidir. Üreteç geç kaldıysa yükleme evresinin
  belirtileri (aşağıdaki ilk madde) de geçersizlik nedeni olarak yazılır, denetim olarak yazılmaz: geç kalmış üreteç ne geçen
  ne kalan bir karar verir.
- **Başarısız** (ürün tutmadı):
  - Üreteç zamanındayken yükleme evresinin yükü tutmadı: bir an bile yapılandırılan sayıda yükleme uçuşta değildi
    (`files.upload.inFlight`), yuvaların birlikte telde ulaştığı hız hedefin ±%1'inin dışında (`files.upload.pace`), bir
    yükleme evrenin penceresinden sonra bağlandı (`files.upload.boundInWindow`). Düğüm saniyede bir gigabiti taban yükün
    yanında almadı demektir. Yuva saatlerinin bıraktığı açık bir denetim değildir, raporlanır (atlama sayısı, bayt, en büyük
    tek atlama): üretecin 150 ms'lik tek bir duraklaması birkaç megabayt bıraktırır, hız yine tutar. Yüklemeler başarısız
    olup beklemeleri hızı düşürdüyse koşu başarısız yüklemelerle başarısızdır; hız onu geçersiz yapmaz. Hangi kuralın karar
    verdiği raporda yazar (`generator.files.uploadPhase.loadDecision`).
  - Uçuştaki yükleme yalnız bir yuva hoş gelmiş ve serbest bir sohbet göndereni bulamadığında plandan aşağı düşer. Üreteç,
    başta hoş gelmiş sohbet gönderenleri `--upload-concurrency`'nin iki katından azsa trafiği başlatmadan reddeder (yükü
    uygulayamayan yapılandırma koşu değildir). Bu yüzden koşu sırasında boşta kalan yuva yalnız bağlantısını yitiren
    göndericilerden olabilir; bu düğümündür ve üreteç zamanındaysa `files.upload.inFlight` başarısız kalır. Boşta kalış
    sayılır ve raporlanır (kaç kez, toplam ve en uzun süre), özet satırı onu adıyla söyler.
  - Bir yükleme başarısız oldu ya da bitmedi; bir dosya mesajı başarısız oldu ya da kayboldu (bitmedi): bu bir denetimdir,
    koşuyu geçersiz yapmaz.
  - Taban akışların sınırı yükleme evresinde ya da dışında aşıldı (her biri ayrı denetim; içinde hiç örnek olmayan evre de
    kalır); dosya akışlarında hata, zaman aşımı ya da atlanan gönderim var; bir ek boşaltma beklemesinden sonra hâlâ
    taranıyor, ya da taranamadı ya da zararlı bitti; durgun parça sayısı 0 değil; koşunun bir dosyası hiçbir mesaja
    bağlanmadı. M3'ün başarısızlık nedenleri de geçerlidir.
- **Pay.** Koşunun özet satırı, düğüm payı koşu içinde kullanılamaz saydığında ya da üreteç 503 aldığında bunu her kararda
  yazar: kaç kez, toplam ve en uzun kaç saniye, üretecin adım adım (`open`, `part`, `state`, `complete`, `bind`, `cancel`)
  aldığı 503'ler. Kaynak düğümün kendi pay durumudur (uç noktaların 503 vermeden önce sorduğu nesne), sınama düğümünün içinden
  10 ms'de bir okunur; pencere üretecin trafiğinin başından sonuna kadardır, kararlı pencere ve yükleme evresi ayrıca yazılır
  (`files.share`). Yüklemede hangi adımda gelirse gelsin 503 başarısız yüklemedir.
- **Geçerliliğin birimi evredir (liderin kararı, 2026-12-09; planın "Liderin ölçüm kararları" girdisi, 2026-12-10).** Planın §6'sı "yabancı süreç kuralı evre başına" der; M3'ün
  yeniden ölçümü de böyle karar verdi (`docs/m3-plan.md` P20 (ho) (1); M3 kaydının 8.3'ü ve karar tablosu). Satır 8'in koşu
  başına iki evresi vardır: **yükleme evresi** ve **kararlı pencerenin geri kalanı**. Bir evrenin denetimleri, o evrenin
  koşuların yapıldığı sıradaki ilk üç geçerli örneğinin üçü de geçtiğinde sağlanır; satır iki evresi de sağlandığında
  "sağlandı" olur. Yabancı süreç kuralıyla atılan ve geçen bir evre "bozulma altında tuttu" diye yazılır (M3 kaydının 4.2'si):
  bir mutlak sınırın tuttuğuna kanıttır, üçe hiç sayılmaz. Tablo her koşuda her evrenin geçerliliğini nedeniyle yazar.
  Üretecin geçersizlik nedenleri (yukarıda) koşunun bütününe bakar; bu kümenin hiçbir koşusunda olmadı.
- **Defender'ın tarama motoru ölçülen yolun parçasıdır (liderin kararı, 2026-12-09; planın "Liderin ölçüm kararları" girdisi,
  2026-12-10).** Motorun (`MsMpEng`) yükü ürünün kendi
  taraması (AMSI sağlayıcısı, 3.1) ile makinenin gerçek zamanlı korumasının koşunun paya yazdığı dosyaları okumasıdır; ikisi
  de koşunun neden olduğu yüklerdir. Birincisi bir üretim düğümünde de bulunur. İkincisi üretimde çoğunlukla dosya
  sunucusundadır: pay orada durur ve yazma tarafındaki gerçek zamanlı tarama orada koşar (`docs/operations.md` "Sunucunun
  gerçek zamanlı koruması ve pay klasörü"; düğüm payı ancak dışlanmamışsa, dosyayı açtığında ağ dosyası olarak tarar). Burada
  pay ölçülen makinedeki yerel bir klasördür, o yük de bu makinededir: koşunun lehine değil, aleyhine işler. Her evrede yüküyle
  listelenir, hiçbir evreyi atmaz.
  Motor düğümün işlemcileriyle (16-31) sınırlı değildir, üretecin ve SQL'in işlemcilerinde de koşabilir: bu koşunun lehine
  değil, aleyhine işler.
- **Bölüm B'nin devamına verilen kararlar (liderin, 2026-12-09 akşamı, M0–M6 görüldükten sonra).** Yukarıdaki iki madde ve
  aşağıdakiler bölüm B'nin mühendisine iletide verildi; lider yukarıdaki iki maddeyi ve ek koşuları tarihleri ve
  gerekçeleriyle planın "Liderin ölçüm kararları" girdisine yazdı (`docs/m4-plan.md`, 2026-12-10); gözlemler maddesi
  yalnız bu kayıttadır. Girdi, bir kısmının sonuçlar görüldükten sonra verildiğini
  kendisi söyler. Kayıt onları o girdiyle ve adlarıyla anar, iletinin numaralarıyla anmaz.
  - *Ek koşular ve koşu sınırı (adlı sapma).* M3 kaydının 8.1'i bir kümeye en çok sekiz koşu tanır; üç geçerli çıkmazsa satır
    "bu makinede belirlenemedi" olur. Düzeltilmiş küme yedi koşuda durduruldu (M0 kayıt dışı, M1–M6; L0 ile görevin 8.
    kararındaki sekiz deneme doldu), çünkü lider veritabanının yerini koşu başına 589 MB sayarak hesaplamıştı (gerçek büyüme
    316–343 MB'tı; bölüm 1). Lider M0–M6'yı gördükten sonra en çok dört koşu daha tanıdı: örnek yeniden başlatılır, ilki kayıt
    dışıdır, eksik örneği veren ilk kayıtlı koşuda durulur. N1 sekiz denemenin ötesindeki ek koşudur, ayrı bir kümededir
    (küme 3; 3.4, "Adlı sapmanın ikinci yarısı") ve kararlı pencerenin geri kalanında M1 ve M2 ile birlikte ilk üçe sayılır.
    Planın girdisi bunu adlı sapma olarak yazar ve satır 8'i bu sapmayla karşılanmış sayar; dar okuma ve liderin gerekçesi 3.4'tedir.
  - *Gözlemler:* evre dışındaki ack p99'unun M3'ün kümeleriyle karşılaştırması tanı değil gözlem olarak yazılır (3.4). Bu bir
    hüküm değildir; planın girdisinde ayrıca yazılı değildir.
- **Değişmeyen (yeniden açılmasın diye).** Ürünün pay yoklaması değişmez: beş saniyelik tek bir zaman aşımı payı, bir
  yoklama geçene kadar kullanılamaz sayar. Sohbeti korur: en küçük işlemi beş saniyeyi aşan bir pay dosya sisteminde iş
  parçacıklarını bloklar, 503 alan dosya trafiği yeniden gönderilir. Tam ölçekte olup olmadığını kayıtlı koşular gösterir ve
  yukarıdaki satırla adını koyar. *(2026-12-14, kapanış denetiminin üçüncü bölümünden: "iş parçacıklarını bloklar" bu
  ölçümlerin yapısını anlatır. 2026-12-13'ten beri (`m4-share-silence`, `m4-share-writes`) paya giden her çağrı deponun kendi
  iş parçacıklarında koşar ve sınırı aşan ilk çağrı payı o an erişilemez yapar; 15.4, 17.2, 17.3.)*

## 3. Satır 8: sıcak yol, dosya yükü altında

### 3.1 Yükün tanımı (liderin kararı, 2026-12-06)

- **Taban.** M3 kaydının 5. bölümündeki madde 3 yükü: 15.000 istemci, `load-1k-0`'a 200 msg/s (50 gönderen), sohbet 500 msg/s,
  ısınma 2 dk, kararlı pencere 20 dk. İşlemci düzeni ve geçerlilik kuralları M3'teki gibidir. Düğüm `api,worker` rollerinde
  koşar, dosyalar açık, düzey 4. M3'ün 5. bölümü gibi **arama rolü çalışırken** koşar (liderin kararı, 2026-12-06): iki `search`
  süreci canlı beslemeyi uygular, sorgu almaz (`load --files --search`). `m3pair`'in iki dizini biçim 4'tür, M4'ün yapısı
  biçim 5 okur: dizinler ilk yük koşusundan önce biçim 5'e yeniden kurulur. Bu, kayıtlı sıranın sabit bir adımıdır, isteğe
  bağlı değildir (bölüm 8, adım 7).
- **Dosya mesajları.** Bütün kararlı pencere boyunca saniyede beş dosya mesajı, metin mesajlarının kanal ve sohbet oranında
  (200 : 500). Her biri bir istemcinin yaptığı gibi gider: 256 KiB'lık sıkıştırılamayan bir dosya ve birkaç KiB'lık küçük
  resim açılır, parçaları gönderilir, tamamlanır, ardından eki bağlayan mesaj gider. Gönderimden onaya süresi ve canlı teslimi
  kendi akışları olarak kaydedilir. Bu akışların kendi sınırı yoktur.
- **Yükleme evresi.** Kararlı pencerenin içinde beş dakika, her an on adet 100 MiB yükleme uçuştadır. Biten yükleme aynı
  adımda yenisiyle değişir. Her biri telde 12,5 MB/sn hızındadır, onu birlikte saniyede bir gigabittir. Her yükleme tamamlanır
  ve bir mesaja bağlanır. Evre, kararlı pencerenin geri kalanından ayrı değerlendirilir: taban akışların p99 sınırları
  (send→ack < 30 ms, canlı fan-out teslimi < 150 ms) evrenin içinde ve dışında ayrı denetimlerdir. Evrenin penceresi nominal
  başlangıçtan nominal sona, artı bir yüklemenin kendi hızındaki süresi ve 5 sn'dir. Koşu başına yaklaşık 38 GB yazılır.
- **Tarama.** Ürünün tarama yolu kendi gerçek arabelleğiyle çalışır. Bu makinede gerçek sağlayıcı kullanılır ve kayıt onun
  adını yazar. Ürünün kanıtı standart sınama metnini ister. Bu metin bu makinede oluşturulmaz (K8). Bu yüzden ölçüm,
  araçtaki sınama düğümünün ölçüm tarayıcısıyla koşar. Her dosyanın bütün arabelleği ürünün `AmsiScanner`'ından gerçek
  sağlayıcıya gider ve yanıtı değiştirilmez. Kanıtı yalnız arabelleğinin sonunda zararsız işaret olan tarama yapar (sapma,
  `docs/load-tools.md`). Gerçek sağlayıcı kullanılamazsa koşu `--scanner stand-in` ile yapılır. Bu yedek her baytı okur,
  hiçbir sağlayıcıyı çağırmaz ve sapma olarak adıyla yazılır.
### 3.2 Komut

```powershell
$env:YANKILOAD_RUN_SECRET = '<koşunun sırrı>'
$c = 'server\tools\Yanki.Cluster\bin\Release\net10.0\yanki-cluster.exe'
& $c load --name m3pair --root <küme klasörü> --files --search
```

Varsayılanlar satır 8'inkilerdir. Bunlar: `--users` 15.000 (en çok), `--fanout-rate 200`, `--chat-rate 500`, `--warmup 2m`,
`--duration 20m`, `--file-rate 5`, `--upload-duration 5m`, `--upload-at 7m30s` (kararlı pencerenin ortası),
`--upload-concurrency 10`, `--upload-bytes 104857600`, `--upload-rate 12500000`, `--scanner amsi`, boş alan tabanı 80 GB.
Kayıtlı koşu varsayılan tabanla başlar: `--min-free-gb` verilmez (taban 80 GB ile planlanan yazmanın iki katının büyüğüdür;
rapor ikisini de yazar). Üretecin saat sınırı varsayılanındadır (`--wsload:max-clock-lateness-ms` verilmez, 50 ms).

### 3.3 Raporun alanları

`load-report.json` (`yanki-e2e-load/2`) M3'ünkilere ek olarak şunları taşır:

- `generator.files`: dosya mesajları (başarısız, bitmemiş, gönderilen gövde baytı, yükleme süresi), yükleme evresi (nominal
  ve kesim pencereleri, başlayan, bağlanan, başarısız, pencereden sonra bağlanan yükleme, gövde baytları, nominal penceredeki
  bayt ve ulaşılan hız, gönderilen ve yeniden gönderilen parça, en az uçuştaki yükleme ve saniye başına, yerine koyma
  aralığının en büyüğü, yuva saatlerinin 100 ms'yi aşan gerilemede bıraktığı açık (`clockSkips`, `clockShortfallBytes`, en
  büyük tek atlama `maxClockSkipBytes`; denetim değil), serbest gönderen bulamayan yuva (`noFreeSender`: kaç kez, saniye, en
  uzun), yükleme süresi, blok başına gecikme (`pacerLatenessMs`) ve saatin kendi gecikmesi evrede (`releaseClockLatenessMs`),
  yükleme başına hız, yükün kararını veren kural (`loadDecision`: `rule`, üretecin gecikmesi `generator`, saatin p99'u, üç
  duraklama toplamı `releaseClockStallMs`, `schedulerLagStallMs` ve `threadPoolStallMs`, havuz yoklamasının gecikmesinin
  p99'u ve en büyüğü `threadPoolLatenessP99Ms`, `threadPoolLatenessMaxMs`, sınırları `stallBoundMs`)), evrenin içinde
  ve dışında taban akışların ack ve canlı teslim dağılımları, başarısızlıklar aşamalarına göre, üretecin aldığı 503'ler
  adıma göre (`unavailableAnswers`).
- `generator.streams.fileFanout`, `fileChat`, `upload`: dosya akışlarının hedef ve ulaşılan hızı, ack ve canlı teslim
  dağılımları.
- `files`: tarayıcı ve kanıtlanmış sağlayıcı, boşaltma süresi, koşunun bütün ekleri türe, duruma, ayrıntıya, bağlanmışlığa
  göre, taramalar (sayı, p50, p99, en büyük; evrenin içinde ve dışında), sonuçlar, durgun parçalar, düğümün çalışma kümesi
  ve özel belleği, tarama kuyruğunun derinliği, çöp toplama (iki evrede), saniyelik zaman çizelgesi, payın sondaki boyutu
  ve silindiği; `files.share`: düğümün payı kullanılamaz saydığı aralıklar (koşu, kararlı pencere, yükleme evresi: kaç kez,
  toplam ve en uzun saniye), koşu içindeki durum değişiklikleri, üretecin 503'leri adıma göre.
- Raporun başında `summary`: karar ve, pay kullanılamaz sayıldıysa ya da 503 alındıysa, bunu söyleyen cümle; bir yuva serbest
  sohbet göndereni bulamadıysa onu söyleyen cümle (konsoldaki özet satırı da aynıdır).

### 3.4 Sonuçlar

**Satır 8: sağlandı (liderin kararıyla; adlı sapma: koşu ve küme sınırı).** Yükleme evresinin ilk üç geçerli örneği M1, M2, M3;
kararlı pencerenin geri kalanının ilk üç geçerli örneği M1, M2, N1. Altısı da her denetimi geçti. Hükmün kaynağı planın
"Liderin ölçüm kararları" girdisidir (`docs/m4-plan.md`, 2026-12-10): geçerliliğin birimi evredir, Defender'ın motoru ölçülen
yolun parçasıdır ve koşu sınırının aşılması, küme sınırıyla birlikte (aşağıda "Adlı sapmanın ikinci yarısı"), adlı bir
sapmadır (bölüm 2).

*(2026-12-14, kapanış denetiminin üçüncü bölümünden, liderin hükmü: bu sayılar `eb4f86b5`'te alındı, yüklemenin pay
çağrılarını deponun kendi iş parçacıklarına taşıyan iki paketten (`m4-share-silence`, `m4-share-writes`, 2026-12-13) önce,
ve yeniden ölçülmedi. Liderin gerekçesi ikisi için de geçerlidir: sohbetin sıcak yolu depoyu hiç çağırmaz; deponun üç iş
parçacığı kümesi (isteklerin işçileri, G/Ç yolu, denetimin işçisi) kendisinindir, hiçbiri havuzdan değildir. Depo
değişikliğinin kendi bedeli yalnız depo düzeyinde, yerel bir klasörle ölçüldü (17.4). Satır geliştirme makinesinde, düğüm işlemcilerinin
yarısına (32'nin 16'sı, bölüm 1) kapatılmışken ölçüldü. Başka bir yük altında (iki işlemcili laboratuvar düğümünde 200 dosya
istemcisi) sohbetin onay ortancası 110–125 ms'ye çıktı (15.7, 4. madde): o yük bu satırın dışındadır ve M7'nin kapasite
listesindedir.)*

*Yazılı kuralın dar okuması ve liderin gerekçesi.* Planın §6'sı M3 kaydının 8.1'ini uygular: küme en çok sekiz koşu, sekizde üç
geçerli yoksa satır "bu makinede belirlenemedi" olur; görevin 8. kararı da sekiz deneme der ve planın 2026-12-09 girdisi
düzeltilmiş kümeye en çok yedi koşu verir. L0 ile M0–M6 sekiz denemedir ve evre evre okumayla bile kararlı pencerenin geri
kalanının bu kümede yalnız iki geçerli örneği vardır (M1, M2). N1 sekiz denemenin ötesindeki ek koşudur ve ayrı bir kümededir
(küme 3; aşağıda "Adlı sapmanın ikinci yarısı"): bir yeniden başlatmadan sonra alınmıştır (örnek M6'dan sonra durdurulup
19:38:53Z'de yeniden başlatıldı, arama süreçleri yeniden başlatıldı, N0 kayıt dışı ısınmaydı; bölüm 1, küme 3).
Yazılı kuralın dar okumasıyla satır 8'in bu evresi bu makinede belirlenemedi. Lider başka karar verdi; gerekçesi, planın girdisinden kısaltılarak: sınır, geçen koşu seçilmesin diyedir;
geçerlilik koşunun sonucuna değil başka süreçlerin işlemci kullanımına bakar, sayılan örnek sırayla gelen ilk geçerli örnektir,
durma kuralı sonuca bağlı değildir ve N1 kalsaydı satır "tutmadı" olurdu; yapı, veritabanı, düzen, araç ve koşullar N1'de
aynıydı, değişen yalnız yeniden başlatmaydı ve onu kayıt dışı N0 karşıladı; düzeltilmiş araçla alınan dokuz koşunun hepsi
sınırların çok altında geçti (en kötü p99 8,29 ms, sınır 30).

*Adlı sapmanın ikinci yarısı: küme sınırı (2026-12-13'te yazıldı, kapanış denetiminin ikinci bölümünden).* Sapma yalnız koşu
sınırının aşılması değildir. Bölüm 1'in kuralıyla ("Küme boyunca değişen olursa yeni küme başlar") N0–N1 ayrı bir kümedir
(küme 3): SQL örneği M6'dan sonra durdurulup yeniden başlatıldı, iki arama süreci de. Kararlı pencerenin geri kalanının üç
geçerli örneği bu yüzden iki kümedendir: M1 ve M2 küme 2'den, N1 küme 3'ten. Küme başına okunursa (M3 kaydının 8.1'indeki
gibi) bu evrenin küme 2'de iki, küme 3'te bir geçerli örneği vardır ve hiçbir küme satırı tek başına karşılamaz. **Liderin
kararı** (2026-12-10; planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 2): küme sınırı bu evre için aşılmıştır ve koşu
sınırıyla birlikte aynı adlı sapmanın parçasıdır; yeni koşu yapılmaz. Girdinin gerekçesi: yeniden başlatmanın iki yanında
aynı ikili ve aynı veritabanı vardı; durum değişikliğinden sonraki ilk koşu (N0) kuralın istediği gibi kayıt dışı kaldı; üç
değer birbirini tutar (N1'in 2,97 / 4,29 / 4,38 ms'si M1'in 2,71 / 3,98 / 4,16 ve M2'nin 2,84 / 4,18 / 4,32 ms'sinin yanındadır;
sınırlar 30 / 30 / 150); yükleme evresinin üç geçerli örneği (M1, M2, M3) tek kümedendir, küme 2. Katı okuyucuya kalan yazılı
durur: kuralın harfiyle satır 8'in bu evresi "bu makinede belirlenemedi"dir.

Bu bölümün ilk yazımı (aynı gün, M6'dan sonra) bir evresi atılan koşuyu bütün olarak geçersiz saymış ve satırı "yapılamadı" diye
yazmıştı. Lider evreyi birim yaptı; dayanağı M3'ün yeniden ölçümündeki karardır (`docs/m3-plan.md` P20 (ho) (1), M3 kaydının
8.3'ü) ve planın §6'sındaki "yabancı süreç kuralı evre başına". M1–M6 aynı yargı betiğiyle, kural değiştirilmeden evre evre
yeniden yargılandı. Ama evre okuması tek başına sonucu değiştirmez: M0–M6'da geri kalanın geçerli örneği yine ikidir. Sonucu
değiştiren, liderin tanıdığı ek koşulardır (adlı sapma, bölüm 2). Bu kararla geri kalanın üçüncü örneği için örnek yeniden
başlatıldı; kayıt dışı N0'dan sonraki ilk kayıtlı koşu (N1) iki evresiyle geçerliydi ve geçti. Koşular orada durdu: ek koşular
kararı en çok dört koşuya izin veriyordu ve eksik örneği veren ilk kayıtlı koşuda durulmasını istiyordu. Ham dosyalar `docs/m4-runs/line8/<koşu>-load.json` (aracın raporları,
değiştirilmeden). Koşullar bölüm 1'in "Satır 8" sütunlarındadır (küme başına bir sütun: L0; M0–M6; N0–N1). Komut her koşuda 3.2'deki gibidir (`load --name m3pair
--root <küme klasörü> --files --search`, başka seçenek yok).

| Koşu | Başlangıç (UTC) | Karar | Yükün kuralı | Fan-out ack p99 içinde / dışında (ms) | Sohbet ack p99 içinde / dışında (ms) | Canlı fan-out p99 içinde / dışında (ms) | Yükleme bağlanan / başarısız | Telde hız (MB/sn) | En az uçuşta | Saat gecikmesi p99 (ms) | Pay kullanılamaz (kez / sn), 503 | Tarama p50 / p99 (ms) | Durgun parça | Not |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| L0 | 15:10:47 | düzeltmeden önce, kayıt dışı (durum değişikliğinden sonraki ilk koşu); aracın kararı "başarısız" | `held` (üreteç zamanında) | 34,05 / 34,02 | 33,73 / 33,86 | 36,86 / 36,64 | 360 / 0 | 124,71 (hedef 125,00) | 10 | 0,70 | 0 / 0, 0 | 4,87 / 173,47 (evrede 4,97 / 180,18, dışında 4,84 / 16,18) | 0 | Kalan denetimler: bütün pencerenin fan-out ve sohbet ack p99'u (34,05 / 33,79) ve iki evrede ikisi. Düğüm: `serverProgram` alanı yok (araç düzeltmeden önce), `gcMode` `workstation`, `gcHeaps` 1 (aşağıda). Üreteç: zamanlayıcı gecikmesi p99 0,80 ms, 8 işlemcinin %43,3'ü, port tükenmesi 0, geçersizlik nedeni yok; 6.000 dosya mesajı, 0 başarısız; 13.560 tarama hepsi temiz; kuyruk boşaldı (0 sn); taşma, düşen çerçeve, `RATE_LIMITED` 0. Yabancı süreç kuralı uygulanmadı (kayıt dışı koşu) |
| M0 | 16:28:59 | kayıt dışı (araç düzeldikten sonraki ilk koşu); aracın kararı "geçti" | `held` | 3,76 / 2,71 | 6,21 / 4,08 | 5,74 / 4,19 | 360 / 0 | 124,46 | 10 | 0,73 | 0 / 0, 0 | 4,87 / 173,86 (evrede 5,02 / 179,85, dışında 4,83 / 12,27) | 0 | Düğüm: `yanki-testnode`, `server`, 16 yığın, uyarlamalı kip 0, 16 işlemci (maske 16); 33 gen0 / 4 gen1 / 2 gen2, duraklama 1.468 ms, en uzunu 252 ms. Yabancı süreç kuralı uygulanmadı (kayıt dışı); uygulansaydı iki evre de `vmmem` ile atılırdı |
| M1 | 16:53:16 | iki evre geçerli; geçti | `held` | 4,80 / 2,71 | 7,64 / 3,98 | 7,04 / 4,16 | 360 / 0 | 124,93 | 10 | 0,72 | 0 / 0, 0 | 4,82 / 172,56 (evrede 4,96 / 181,53, dışında 4,78 / 13,64) | 0 | Düğüm: `yanki-testnode`, `server`, 16 yığın, uyarlamalı kip 0, 16 işlemci (maske 16); 32 / 4 / 2 toplama, 1.471 ms, en uzunu 288 ms. Bütün pencere: fan-out ack 3,15, sohbet ack 4,88, canlı fan-out 4,86 ms. Yabancı süreç: tutulan tek örnekler `vmmem` 1,17, 1,18, 1,18 (evrede), 1,19, 1,30 (dışında); Defender motoru (`MsMpEng`) evrede ortalama 0,81, en çok 1,07, dışında 0,50 / 0,67 |
| M2 | 17:17:49 | iki evre geçerli; geçti | `held` | 4,00 / 2,84 | 6,63 / 4,18 | 6,01 / 4,32 | 360 / 0 | 124,98 | 10 | 0,70 | 0 / 0, 0 | 4,87 / 171,55 (evrede 4,99 / 177,56, dışında 4,83 / 13,94) | 0 | Düğüm: `yanki-testnode`, `server`, 16 yığın, uyarlamalı kip 0, 16 işlemci (maske 16); 31 / 3 / 1, 1.411 ms, en uzunu 277 ms. Bütün pencere: 3,12, 4,84, 4,78 ms. Yabancı süreç: tutulan tek örnekler `vmmem` 1,17–1,29 (dışında, beş); Defender motoru (`MsMpEng`) evrede 0,79 / 1,09, dışında 0,50 / 0,68 |
| M3 | 17:42:14 | yükleme evresi geçerli, geri kalanı atıldı (`SearchIndexer`); geçti | `held` | 5,51 / 2,94 | 8,00 / 4,37 | 7,57 / 4,54 | 360 / 0 | 124,74 | 10 | 0,75 | 0 / 0, 0 | 4,86 / 175,11 (evrede 4,97 / 181,59, dışında 4,83 / 13,84) | 0 | Evrenin dışı atıldı: `SearchIndexer` ardışık iki örnekte 1,62 ve 1,21 (18:03:24, 18:03:29). Evre tutuldu (`vmmem` 1,05 tek). Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 4 / 2, 1.440 ms, en uzunu 283 ms |
| M4 | 18:06:34 | iki evre atıldı (`mscorsvw`); geçti | `held` | 5,56 / 3,03 | 8,29 / 4,50 | 7,95 / 4,57 | 360 / 0 | 124,54 | 10 | 0,71 | 0 / 0, 0 | 4,99 / 178,36 (evrede 5,10 / 185,24, dışında 4,96 / 14,15) | 0 | İki evre de atıldı: .NET'in yerel görüntü derleyicisi (`mscorsvw`, `ngen`'in alt süreçleri) evrede 11, dışında 21 örnekte 1,00 (katı kural). Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 4 / 2, 1.464 ms, en uzunu 276 ms |
| M5 | 18:42:22 | yükleme evresi geçerli, geri kalanı atıldı (`vmmem`, `SrTasks`); geçti | `held` | 5,48 / 2,94 | 8,21 / 4,30 | 7,79 / 4,39 | 360 / 0 | 124,78 | 10 | 0,75 | 0 / 0, 0 | 4,85 / 173,20 (evrede 4,97 / 178,83, dışında 4,82 / 12,89) | 0 | Evrenin dışı atıldı: bir `vmmem` ardışık 1,48 ve 1,68 (18:52:23–28), başka bir `vmmem` ardışık dört örnekte 1,01–1,16 (19:00:23–38), `SrTasks` 1,07 (19:04:43, katı kural); `System` 1,40 (listelenir). Evre tutuldu (`vmmem` 1,68 ve 1,17 tek). Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 3 / 1, 1.456 ms, en uzunu 302 ms |
| M6 | 19:07:11 | yükleme evresi geçerli, geri kalanı atıldı (`vmmem`); geçti | `held` | 4,12 / 2,88 | 6,73 / 4,21 | 6,21 / 4,38 | 360 / 0 | 124,99 | 10 | 0,85 | 0 / 0, 0 | 4,89 / 173,64 (evrede 5,01 / 179,89, dışında 4,87 / 12,11) | 0 | Evrenin dışı atıldı: iki `vmmem` ardışık örneklerde 1,01–1,58 (19:10:02–12) ve 1,01–2,65 (19:10:37–52). Evre tutuldu (`vmmem` 1,19 tek). Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 4 / 2, 1.417 ms, en uzunu 277 ms |
| N0 | 19:42:55 | kayıt dışı (örneğin yeniden başlatılmasından sonraki ilk koşu: soğuk örnek; liderin ek koşular kararı, bölüm 2); aracın kararı "geçti" | `held` | 3,34 / 2,83 | 5,41 / 4,21 | 5,24 / 4,31 | 360 / 0 | 124,90 | 10 | 0,73 | 0 / 0, 0 | 4,91 / 173,19 (evrede 5,02 / 179,29, dışında 4,87 / 12,70) | 0 | Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 4 / 2, 1.433 ms, en uzunu 238 ms. Yabancı süreç kuralı uygulanmadı (kayıt dışı); uygulansaydı iki evre de tutulurdu (`vmmem` tek örnekler 1,00–1,74, dışında) |
| N1 | 20:08:01 | iki evre geçerli; geçti | `held` | 3,75 / 2,97 | 5,97 / 4,29 | 5,57 / 4,38 | 360 / 0 | 124,89 | 10 | 0,74 | 0 / 0, 0 | 4,86 / 172,65 (evrede 5,00 / 179,16, dışında 4,83 / 12,82) | 0 | Düğüm: `yanki-testnode`, `server`, 16 / 0 / 16 (maske 16); 32 / 3 / 1, 1.418 ms, en uzunu 282 ms. Bütün pencere: 3,15, 4,71, 4,68 ms. Yabancı süreç: tutulan tek örnekler `vmmem` 1,16 (evrede), 1,04, 1,21 (dışında); Defender motoru evrede 0,79 / 1,12, dışında 0,49 / 0,73 |

M0–M6 ve N0–N1'in hepsinde: üretecin geçersizlik nedeni yok (zamanlayıcı gecikmesi p99 0,78–0,83 ms, 8 işlemcinin %40,7–44,8'i, port
tükenmesi 0; yükleme saatinin ve iş parçacığı havuzunun duraklama toplamları 0); 15.000 bağlantı; 6.000 dosya mesajı, 0 başarısız,
0 bitmemiş; 360 yükleme başladı ve evrenin penceresinde bağlandı; 13.560 tarama, hepsi temiz; kuyruk boşaldı (0 sn); taşma,
`ResyncRequired` ve `RATE_LIMITED` 0; SQL maskesi sonda `0xFF00`; iki arama süreci sonda çalışıyor ve hazır. Liderin çalışma zamanı kuralı
(bölüm 2; planın 2026-12-09 girdisi) dokuz koşunun hepsinde sağlandı: `serverProgram` `yanki-testnode`, `gcMode` `server`, `gcHeaps` 16,
`gcDynamicAdaptationMode` 0, `processorCount` 16, düğümün maskesi `0xFFFF0000` (16 işlemci). `conditions.runtimeOverrideVariables`
dokuz raporun hepsinde boştur: sürücünün ortamında hiçbir `DOTNET_*` ya da `COMPlus_*` değişkeni yoktu, çalışma zamanını
değiştiren de yoktu.

**Evre evre geçerlilik** (`line8judge.py`, bu bölümün yargı betiği; kural değiştirilmeden; liderin kararı 2026-12-09). Defender
motoru her evrede listelenir, hiçbir evreyi atmaz (bölüm 2): sütun evredeki ortalamasını, en çok değerini ve ≥ 1 mantıksal
işlemcilik örnek sayısını verir.

| Koşu | Yükleme evresi | Kararlı pencerenin geri kalanı | Defender motoru: evrede / geri kalanında (ortalama, en çok, ≥ 1 örnek) |
|---|---|---|---|
| M0 | kayıt dışı (kural uygulansaydı atılırdı: `vmmem` 1,36 ve 3,00, 16:39:04–09; başka bir `vmmem` ardışık 1,07–1,19) | kayıt dışı (atılırdı: `vmmem` ardışık 1,85 ve 1,36, 16:38:59–16:39:04) | 0,79, 1,01, 3 / 0,49, 0,69, 0 |
| M1 | **geçerli** (`vmmem` tek örnekler 1,17, 1,18, 1,18) | **geçerli** (`vmmem` tek örnekler 1,19, 1,30) | 0,81, 1,07, 7 / 0,50, 0,67, 0 |
| M2 | **geçerli** (≥ 1 yabancı süreç yok) | **geçerli** (`vmmem` tek örnekler 1,17–1,29, beş) | 0,79, 1,09, 9 / 0,50, 0,68, 0 |
| M3 | **geçerli** (`vmmem` tek örnek 1,05) | atıldı: `SearchIndexer` ardışık 1,62 ve 1,21 (18:03:24–29) | 0,81, 1,18, 8 / 0,51, 1,01, 1 |
| M4 | atıldı: `mscorsvw` 11 örnekte 1,00 (katı kural) | atıldı: `mscorsvw` 21 örnekte 1,00 (katı kural) | 0,87, 1,16, 21 / 0,62, 1,25, 6 |
| M5 | geçerli (`vmmem` tek örnekler 1,68 ve 1,17; aşağıdaki not) | atıldı: `vmmem` ardışık 1,48 ve 1,68 (18:52:23–28), başka bir `vmmem` ardışık 1,01–1,16 (19:00:23–38), `SrTasks` 1,07 (19:04:43, katı kural); `System` 1,40 listelenir | 0,81, 1,16, 14 / 0,51, 0,98, 0 |
| M6 | geçerli (`vmmem` tek örnek 1,19) | atıldı: `vmmem` ardışık 1,01–1,58 (19:10:02–12) ve 1,01–2,65 (19:10:37–52) | 0,80, 1,08, 9 / 0,51, 0,73, 0 |
| N0 | kayıt dışı (≥ 1 yabancı süreç yok) | kayıt dışı (`vmmem` tek örnekler 1,00–1,74) | 0,79, 1,19, 4 / 0,50, 0,70, 0 |
| N1 | geçerli (`vmmem` tek örnek 1,16) | **geçerli** (`vmmem` tek örnekler 1,04, 1,21) | 0,79, 1,12, 4 / 0,49, 0,73, 0 |

Kalın olanlar her evrenin koşuların yapıldığı sıradaki ilk üç geçerli örneğidir. Yükleme evresinin sonraki geçerli örnekleri
(M5, M6, N1) de geçti; üçe sayılmazlar. M5'in yükleme evresi: `vmmem`'in 18:52:23–28'deki ardışık iki örneği evrenin
başlangıcının (18:52:25) iki yanındadır; 5 sn'lik bir örnek örtüştüğü her evreye girdiğinden 18:52:28 iki evrededir, 18:52:23
yalnız geri kalanındadır. Betik ardışıklığı evrenin kendi örneklerinde aradığı için yükleme evresi bunu tek örnek olarak tutar,
geri kalanı atar. M5'in yükleme evresi ilk üçün içinde değildir; karar değişmez.

**Hükmün sayıları.** Her evrenin ilk üç geçerli örneği (geri kalanında üçüncüsü ek kümeden, N1; fan-out ack / sohbet ack / canlı fan-out p99, ms; sınırlar 30 / 30 / 150):
yükleme evresi M1 4,80 / 7,64 / 7,04, M2 4,00 / 6,63 / 6,01, M3 5,51 / 8,00 / 7,57 (en kötüsü M3); kararlı pencerenin geri
kalanı M1 2,71 / 3,98 / 4,16, M2 2,84 / 4,18 / 4,32, N1 2,97 / 4,29 / 4,38 (en kötüsü N1). Satırın öteki denetimleri (uçuştaki
yükleme, hız, pencerede bağlanma, başarısız ya da bitmemiş yükleme ve dosya mesajı, tarama, durgun parça, bağlanmamış dosya,
pay) koşunun bütününe bakar ve dokuz koşunun hepsinde geçti. **Bozulma altında tuttu** (atılan evreler; karar vermez, üçe
sayılmaz): yükleme evresi M4 5,56 / 8,29 / 7,95; geri kalanı M3 2,94 / 4,37 / 4,54, M4 3,03 / 4,50 / 4,57, M5 2,94 / 4,30 /
4,39, M6 2,88 / 4,21 / 4,38. Bütün koşuların en kötüsü evrede sohbet ack p99 8,29 ms'dir (M4, atılmış evre).

**Daha katı okuma (koşu bütün olarak geçerli olmalı).** Bu bölümün ilk yazımının okumasıdır, kuralın metni değildir. Onunla
kayıtlı koşulardan üçü iki evresiyle geçerlidir (M1, M2, N1) ve üçü de geçti; ama üçüncüsü yine N1'dir, yani bu okuma da ek
koşulara (adlı sapma, bölüm 2) dayanır. M0–M6'nın içinde iki geçerli koşu vardır (M1, M2). İki okuma da Defender
motorunu dışarıda tutar (liderin motor kararı, bölüm 2). Motor yabancı süreç sayılsaydı katı kural (tek örnekte ≥ 1) hiçbir
koşunun yükleme evresini geçerli bırakmazdı (her koşuda evrede ≥ 1 olan 3–21 örnek, aşağıda): yükleme evresinin kararı bütünüyle
o karara dayanır.

**Yabancı süreç kuralı nasıl uygulandı.** M3 kaydının 4.2'si evre başına, M3'ün yeniden alınmasındaki yargı betiğinden
uyarlanan bir betikle (`docs/m4-runs/tools/line8judge.py`; ham örnekler depoda değildir, her koşunun evre özeti
`docs/m4-runs/line8/<koşu>-cpu.json`'dadır ve `docs/m4-runs/tools/judge.py` hükmü yalnız özetlerden yeniden kurar; araçların
okuduğu ve kuramadıkları `docs/m4-runs/tools/README.md`'de) her koşunun `cpu.jsonl`'ine uygulandı (`sample-cpu.ps1`,
5 sn'lik örnekler; bizim süreçler kimlikle ayrılır: SQL, iki arama süreci, sürücü, `load` ve bütün alt süreçleri, örnekleyiciler).
Evreler: yükleme evresi `[nominalFromUtc, phaseToUtc)` (`generator.files.uploadPhase`), geri kalanı kararlı pencerenin geri
kalanı (trafiğin başı + 2 dk ısınmadan 20 dk; iki parça). Bir örnek kapsadığı 5 sn bir evrenin aralığıyla örtüşürse o evrenindir.
`vmmem` ve `SearchIndexer`: ardışık iki örnekte ≥ 1 ya da tek örnekte ≥ 2 mantıksal işlemci evreyi atar, 1–2 arasındaki tek örnek
tutar ve yazılır; `System` listelenir, atmaz; öteki her yabancı süreç tek örnekte ≥ 1 ile evreyi atar. Defender'ın tarama motoru
(`MsMpEng`) liderin kararıyla (bölüm 2) ölçülen yolun parçasıdır: bu bölüm onu M6'dan önce kendi kararıyla böyle saymıştı, lider
2026-12-09'da onayladı (planın "Liderin ölçüm kararları" girdisi). Motorun yükü koşunun dosya yükünü izler: trafikten önceki dakikada ortalama 0,11–0,18 mantıksal işlemci (M0–M6; trafiğin
başında biten altmış saniye, özetlerin `minuteBeforeTraffic` penceresi, bu bölümün örtüşme okumasıyla, örnekleyicinin
listelemediği örnekler sıfır sayılarak; yalnız damgası pencerenin içinde olan örneklerle 0,09–0,15; motor o dakikada
üç ya da dört örnekte listelenir ve tek örneklerinin en yükseği koşuya göre 0,53–1,05'tir, 1,05 M5'te. Düzeltme, 2026-12-13:
ilk yazım 0,06–0,10 diyordu; o sayı yeniden türetilemedi ve onu veren bir betik yoktur; planın "Kapanış denetiminin
düzeltmeleri" girdisi, karar 1), kararlı pencerenin geri kalanında 0,49–0,62 (saniyede beş dosya mesajı), yükleme evresinde 0,79–0,87 (saniyede bir gigabit), en
çok 1,25 (M4). Katı kuralla okunsaydı dokuz koşunun her yükleme evresi atılırdı (evrede ≥ 1 olan 3–21 örnek). Motor düğümün
işlemcileriyle sınırlı değildir; bu koşunun aleyhine işler. Diskin tek yönlü kuralı geçen evreyi atmaz; bütün evreler geçtiği
için uygulanacak yer olmadı. N0 ve N1'den önce birer dakika aynı örnekleyiciyle bakıldı (bölüm 1, "Yanında çalışan"): ikisinde de
yabancı yük yoktu, beklenmedi. M4'ün iki evresini .NET'in yerel görüntü derleyicisinin (`mscorsvw`) tam 1,00 mantıksal
işlemcilik örnekleri attı: yükleme evresinde 11, geri kalanında 21 örnek; aynı evrelerde öteki örnekleri 0,98–0,99'dur (15 ve
24 örnek), hiçbiri 1,00'ı geçmez; örnekleyici değeri iki ondalığa yuvarlar (`sample-cpu.ps1`). Kural "tek örnekte ≥ 1" der ve
harfiyle uygulandı: M4 atılmış kalır, hiçbir şey yeniden yargılanmaz. M4'ün geri kalanı sayılsaydı sekiz denemenin içindeki
üçüncü geçerli örnek olurdu ve N1'e gerek kalmazdı (2026-12-13'te eklendi; planın "Kapanış denetiminin düzeltmeleri" girdisi,
karar 4).

**Ne görüldü.** Yükleme evresinde ack ve canlı teslim p99'ları her koşuda dışarıdakinden yüksektir (fan-out ack 3,34–5,56'ya
karşı 2,71–3,03 ms, sohbet ack 5,41–8,29'a karşı 3,98–4,50 ms); tarama p99'u evrede 177,56–185,24, dışında 12,11–14,15 ms'dir.
Düğümün çöp toplama duraklamasının evredeki payı 223–282 ms, dışındaki 814–924 ms'dir (`files.node`).

**Gözlemler (tanı değil; liderin gözlemler kararı, bölüm 2).**
- *Evrenin dışındaki ack p99'u ve M3'ün aynı taban yükü.* Bu kümenin geçerli geri kalan evreleri (M1, M2, N1): fan-out ack
  2,71–2,97, sohbet ack 3,98–4,29, canlı fan-out 4,16–4,38 ms. M3'ün madde 3 yükünün (aynı 15.000 istemci, 200 + 500 msg/s,
  dosyasız) kayıtlı sayıları: `m3pair`'de 5.3'ün temel kümesi (2026-12-01, `a5bc29d`, 50M mesaj, veritabanı dosyaları sistem
  diskinde) 2,18–8,82 / 5,22–11,21 / 5,37–11,45 ms; `m3pair`'de 8.3'ün `rev` kümesinin sürekli evresi (2026-12-03/04, `83a50d7`,
  96–103M mesaj, dosyalar ikinci diskte; yükün üstünde saniyede 20 tepki ve 5 düzenleme) 3,28–3,68 / 3,80–4,60 / 4,71–5,15 ms;
  8.2'nin arama satırının beslemesi (aynı yük, ama `m3search` kümesinde: 500M'lik indeks, 50.021 kullanıcı, `83a50d7`) 1,37–1,43 /
  1,65–1,69 / 1,84–1,89 ms. Bu kümenin evre dışı p99'ları 8.2'nin beslemesinden yüksektir, `m3pair`'in kendi M3 kümelerinden
  değil. Bu bölümün önceki metni karşılaştırmayı yalnız 8.2'nin beslemesiyle (`docs/m3-runs/retake/M1-load.json`) yapmış ve onu
  "aynı taban yükteki düğüm" diye anmıştı; o koşu `m3search` kümesindedir. Bu kümeyle M3'ün kümeleri arasında farklı olanlar:
  saniyede beş dosya mesajı ve taramaları (ve Defender motorunun yükü), veritabanının boyutu (bu kümede 122,96–124,83M mesaj),
  yapı (`eb4f86b5`), 8.2 için ayrıca küme ve veri. Nedeni bu raporlarda ayrılmadı.
- *Sistem diskinde boşalan yer.* M3'ün sonu (213,8 GB boş) ile M4'ün başı (234,6 GB) arasında sistem diskinde ~21 GB boşaldı; o
  arada bu bölümün sürücünün okumalarından başka komutu yoktu. Bizim olmayan bir şey boşalttı; ne olduğu bakılmadı. Örneklerin
  gösterdiği (2026-12-13'te eklendi; gözlemdir, neden olarak kanıtlanmadı; planın "Kapanış denetiminin düzeltmeleri" girdisi,
  karar 6): örnekleyici Windows'un kendi disk temizliğini (`cleanmgr`) M3'ün son dakikasında (18:03:39–18:04:34Z, en çok 0,40
  mantıksal işlemci; `docs/m4-runs/line8/M3-cpu.json`, geri kalanın yabancı tepeleri) ve M4'ün sakin dakikasında
  (18:05:45–18:06:35Z, en çok 0,96; `M4-cpu.json`, `quietMinute`) listeledi. Sürücünün boş alan okumaları: M3'ten sonra
  18:05:06Z'de 213,8 GB, M4'ün sakin dakikasından önce 18:05:34Z'de 231,3 GB; M4'ün raporu yükün başında 234,6 GB yazar.

**L0.** Düzeltmeden önceki kayıt dışı koşu bu tabloda "düzeltmeden önce, kayıt dışı" olarak kalır (aşağıda).

**Koşular neden durdu.** L0'da düğüm (`yanki-testnode`) iş istasyonu çöp toplayıcısıyla, tek yığınla koştu: raporun
`server.runtime` alanı `gcMode` `workstation`, `gcHeaps` 1; 801 gen0, 265 gen1, 12 gen2 toplaması, toplam duraklama
33.344 ms (düğümün ~1.362 sn'lik ömründe), en uzunu 124 ms. Ürünün `yanki.exe`'si sunucu çöp toplayıcısıyla ve DATAS
kapalı koşar: derlemenin `yanki.runtimeconfig.json`'ı `System.GC.Server: true` ve `System.GC.DynamicAdaptationMode: 0`
taşır (`Yanki.Server.csproj`: Web SDK'nın varsayılanı ve `GarbageCollectionAdaptationMode` 0; `docs/operations.md` "Çöp
toplayıcı"). `yanki-testnode.runtimeconfig.json` ikisini de taşımaz (`Yanki.TestNode.csproj` `Microsoft.NET.Sdk`'dır ve
ayarı vermez). M3'ün aynı yükteki düğümü 16 yığınla koştu (`docs/m3-runs/retake/M1-load.json`: `gcMode` `server`, 34 gen0,
toplam duraklama 1.965 ms; fan-out ack p99'ları 8.2'nin besleme satırında 1,37–1,43 ms). L0'da ack p99 yükleme evresinin
içinde ve dışında aynıdır (34,05 / 34,02 ms), yani aşım yükleme evresinden gelmiyor; çöp toplayıcının duraklamaları en olası
nedendir, ama bu koşuda ayrıca ayrılmadı. 3.1 düğümü satır 8'in düğümü olarak tanımlar ve `docs/load-tools.md` sınama
düğümünü "ürünün komut satırı ve bileşim kökü" diye anlatır; çalışma zamanı ayarı ürününkinden farklıdır. Görevin kuralıyla
(kaydın aracı kaydın metninin dediğini yapmıyorsa durulur) kayıtlı koşu başlatılmadı. Önerilen en küçük değişiklik:
`Yanki.TestNode.csproj`'a `<ServerGarbageCollection>true</ServerGarbageCollection>` ve
`<GarbageCollectionAdaptationMode>0</GarbageCollectionAdaptationMode>`, sonra yeniden derleme (liderin 2. kararındaki tek
yapı değişir) ve yeni bir kayıt dışı ilk koşu. Lider aracı `m4-testnode-runtime` ile düzeltti (proje ürünün Web SDK'sıyla
derlenir, `GarbageCollectionAdaptationMode` 0; rapor düğümün çalışma zamanını yazar); küme M0'dan baştan başladı (yukarıda). L0
bu tabloda "düzeltmeden önce, kayıt dışı" olarak kalır.

## 4. Eklerin mesaja girmesiyle değişen okumalar, önce ve sonra

### 4.1 Yöntem

`m4-files-message`'ın tanı ölçümünün yöntemi (`HotPathBenchmark`) komut olarak `yanki-seed reads`'tedir. Ölçüm süreç içinde,
ürünün veri katmanından (`IChatMessageWriter`, `IConversationReader`, `IDeliveryReader`) yapılır. Her adımda önce ısınma
gelir, sonra ölçülen çağrılar tek tek koşar. Adımlar şunlardır: en çok mesajlı gruba metin gönderimi, en çok üyelikli
kullanıcının `/sync` satırları, o grubun son geçmiş sayfası, 500 mesajlık yakalama okuması ve 500 dosya mesajlık (her biri on
ekli) yakalama okuması. Sonuncusu yalnız sonra ölçülür. Yakalama okumalarının mantıksal okumaları da kaydedilir. "Önce"
ölçümü M3'ün yapısıyla, göç edilmemiş veritabanında yapılır. "Sonra" ölçümü M4'ün yapısıyla, göçten sonra yapılır.
Komut veritabanına yazar: her turda gönderimler grubun sonuna eklenir, dosya adımı 5.000 temiz ek satırı ve 500 dosya mesajı
ekler. Rapor bunların sayısını yazar.

### 4.2 Komutlar

```powershell
# Önce: M3'ün yapısı (6dae480 ya da liderin seçtiği M3 commit'i), aracın bu komutuyla.
git archive -o m3.tar 6dae480 .editorconfig global.json api server      # kendi klasöründe açılır
git show <bu dal>:server/tools/Yanki.Seed/ReadsBench.cs > server\tools\Yanki.Seed\ReadsBench.cs
git diff 85bb01b~1 85bb01b -- server/tools/Yanki.Seed/SeedProgram.cs | git apply   # yalnız 'reads' satırı
dotnet build server\tools\Yanki.Seed\Yanki.Seed.csproj -c Release -m:1 -p:NodeReuse=false
$env:YANKILOAD_CONNECTION = '<m3pair bağlantı dizesi>'
<o klasör>\server\tools\Yanki.Seed\bin\Release\net10.0\yanki-seed.exe reads --report reads-before.json

# Sonra: M4'ün yapısı, bölüm 5'teki göçten sonra.
server\tools\Yanki.Seed\bin\Release\net10.0\yanki-seed.exe reads --report reads-after.json
```

### 4.3 Sonuçlar

2026-12-09, `m4-measure` bölüm A. Ham dosyalar `docs/m4-runs/reads-before.json` ve `docs/m4-runs/reads-after.json`
(aracın kendi raporları, değiştirilmeden).

**Koşullar.**

| Kalem | Önce | Sonra |
|---|---|---|
| Zaman (UTC) | 12:57:50–12:58:42 | 12:59:11–13:01:28 |
| Yapı | M3'ün `6dae480`'ı, bölüm 4.2'deki gibi: `git archive` ile ayrı bir klasöre açıldı, `ReadsBench.cs` bu dalın tabanından (`260c6bad`) alındı, dağıtım satırı `85bb01b`'nin farkından uygulandı (yalnız `reads` satırı); `Yanki.Seed.csproj` Release, 0 uyarı | `main` `260c6bad`, Release, `server/Yanki.slnx` 0 uyarı (bölüm 1) |
| Veritabanının durumu | Göç edilmemiş (6 göç, son `20261201002435_M3TextLengths`); 115.502.727 mesaj (okumadan önce sayıldı), 0 ek; yedekten hemen sonra | M4 göçünden 13 sn sonra (7 göç, bölüm 5); 115.509.327 mesaj ("önce"nin 6.600 gönderimi dahil), 0 ek |
| Komutun yazdığı | 6.600 metin mesajı | 6.600 metin mesajı, 1.000 dosya mesajı, 10.000 ek satırı (raporun `written`'ı) |
| Ortak | `m3pair`, 15.050 kullanıcı; veri ve günlük dosyaları ikinci diskte, `AUTO_CLOSE OFF`, kurtarma modeli `SIMPLE`. Varsayılanlar: ısınma 300, ölçülen 3.000 çağrı, 2 tur. Aynı nüfus: 122 üyeli grup ("önce" 38.235, "sonra" 44.835 mesaj), 1.138 üyelikli `/sync` kullanıcısı. SQL örneği makinenin yeniden başlamasından sonra bu bölümde ilk kez başlatıldı (12:55Z) ve iki okumada da işlemci sınırı yoktu (iş nesnesi yok, 32 mantıksal işlemci); araç işlemci 0-7'de (`start /affinity FF`). Düğüm ve arama süreci çalışmıyordu. Yanında: sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu, pilot durmuştu, başka paket yoktu (`machine-reserved.flag` bu paketindi). | aynı |

**Sonuçlar** (ms; her hücrede 1. tur ve 2. tur).

| Okuma | Önce p50 / p99 | Sonra p50 / p99 | Mantıksal okuma önce / sonra (okuma başına) | Not |
|---|---|---|---|---|
| Metin gönderimi | 0,542 / 0,794; 0,320 / 0,609 | 0,406 / 0,660; 0,307 / 0,550 | — | |
| `/sync` satırları (1.138 satır) | 3,474 / 4,294; 3,506 / 5,444 | 3,665 / 5,089; 3,499 / 4,370 | — | |
| Geçmiş sayfası (son 50) | 0,396 / 0,564; 0,395 / 0,546 | 0,421 / 0,592; 0,423 / 0,571 | — | |
| Yakalama, 500 mesaj | 3,275 / 4,118; 3,147 / 5,078 | 3,213 / 3,968; 3,294 / 4,747 | 3.794; 3.795 / 3.795; 3.794 (her turda 3.300 okumanın hepsi sayıldı) | |
| Yakalama, 500 dosya mesajı × 10 ek | — | 12,567 / 15,777; 12,378 / 15,380 | — / 5.374; 5.374 (sayılan 2.538 ve 2.747 / 3.300) | yalnız sonra |

Okuma: metin gönderimi, `/sync` ve 500 mesajlık yakalama göçten sonra iki turun kendi yayılımı içindedir; yakalamanın
mantıksal okuması aynıdır. Geçmiş sayfası iki turda da ~0,03 ms (p50 ve p99) yavaştır; turlar arasındaki fark bundan
küçüktür (0,001–0,02 ms). Bu sayılar paylaşılan makinede tanı niteliğindedir: bir gerilemeyi ya da yokluğunu gösterirler.

**Bu okumaların sınırları** (2026-12-13'te yazıldı, kapanış denetiminin ikinci bölümünden).
- *Kaydın kuralları bu okumalara uygulanmadı.* Her yapıyla tek koşu vardır (iki tur); "en az üç geçerli koşu" kuralı yoktur.
  Yabancı süreç örneklemesi yapılmadı (laboratuvar sanal makineleri çalışırken). SQL yük kümelerinin işlemci düzeni olmadan,
  sınırsız koştu. Durum değişikliğinden sonraki ilk koşu kuralı da uygulanmadı: "önce" örneğin başlatılmasından (12:55Z)
  sonraki ilk okuma yüküdür (arada yalnız yedek ve doğrulaması koştu); "sonra" aynı örnekte "önce"den ve göçten sonra,
  göçten 13 sn sonra koştu. Bu sıra "önce"yi soğuk, "sonra"yı ılık tarafa koyar ve "gerileme yok" okumasının lehine işler.
  Raporlarda soğukluğun izi metin gönderiminin 1. turundadır (p50 "önce" 0,542, 2. turda 0,320; "sonra" 0,406 ve 0,307);
  geçmiş sayfasında iki tur arasında fark yoktur. Karşılaştırma bu yüzden tanı amaçlıdır ve satır 8'in "değişen her okuma
  önce ve sonra ölçülür" yan cümlesi ona tanı olarak dayanır.
- *Geçmiş sayfası "sonra"da dosya mesajı okumadı.* "Sonra"nın başında veritabanında ek yoktu (0 ek, yukarıdaki tablo). Her
  turda adımlar sırayla gönderim, `/sync`, geçmiş, yakalama, dosya adımıdır (`server/tools/Yanki.Seed/ReadsBench.cs`,
  `ReadsBenchFiles.cs`). 1. turda geçmiş sayfası ve `/sync` dosya adımından önce koşar. Dosya adımının 500 dosya mesajı en çok
  mesajlı grubun sonuna 1. turun sonunda girer; 2. turun gönderim adımı aynı gruba onların üstüne 3.300 metin mesajı yazar
  (300 ısınma, 3.000 ölçülen). "Son 50" sayfası bu yüzden iki turda da yalnız metin mesajıdır. Ölçülen, eklerin sütununu
  taşıyan yeni okumanın eksiz satırlardaki bedelidir. `/sync` satırları `messages`'a dokunmaz ve dosya mesajıyla
  değişmez (`docs/data-model.md`, "Dosya mesajı"). M4'teki değişikliği `joinedAt` ve indeksin INCLUDE'una eklenen
  `joined_at`'tir (`docs/data-model.md`, `conversation_members`; T16). "Önce" M3'ün yapısıyla göç edilmemiş veritabanında,
  "sonra" M4'ünküyle göçten sonra okuduğundan bu değişiklik tablonun `/sync` satırında önce ve sonra ölçülmüştür. Ek taşıyan satırların okunması bu ölçümde yalnız yakalamada ölçüldü (tablonun son
  satırı, yalnız sonra).
- *Biçimi değişen okuma, elli dosya mesajı taşıyan geçmiş sayfası,* değişiklik yapılırken önce ve sonra ölçüldü
  (`docs/data-model.md`, "Dosya mesajı (M4, `m4-files-message`)", **Ölçüm**): p50 0,42–0,44 ms'den 0,68–0,75 ms'ye, p99
  0,59–0,65 ms'den 0,96–1,09 ms'ye. Koşulları o belgenin yazdığı gibidir: 2026-12-05, LocalDB, aynı makinede pilot 24–31'de
  çalışırken ölçüm 0–23'te; veritabanı 2.033.000 mesaj (1M mesajlı bir sıcak konuşma), 206.700 bağlı ek, 1,6 GB; önceki yapı
  (`f3347ec`) ve paketin yapısı sırayla önce, sonra, önce, sonra koşuldu; her koşuda iki tur, her ölçümde 300 ısınma ve 3.000
  ardışık çağrı, tek bağlantı; aralıklar belgenin dediği gibi "dört koşunun en düşüğü ile en yükseği"dir; sayılar orada da tanı
  amaçlıdır. `yanki-seed reads` bu adımı taşımaz (`HotPathBenchmark`'ın "history page, 50 of 1M, file messages" adımı); 115,5
  milyon mesajlık veritabanında bu biçim ölçülmedi.

**Liderin kararı** (2026-12-10; planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 3): karşılaştırma tanı amaçlıdır;
satır 8'in yan cümlesi yukarıdaki üç maddeye birlikte dayanır ve bu kayıt onu adlı sınır olarak yazar. Dosya mesajlı geçmiş
sayfasının tam boyuttaki ölçümü M7'nin performans turuna gider (izleme listesi). Yeni ölçüm yapılmadı.

## 5. M4 göçünün süresi

Göç `20261205190737_M4Files`'tır. Yeni tabloları kurar ve `IX_conversation_members_user_id`'yi `joined_at` ile yeniden
kurar. Büyük tablo göçleri listesindedir. 100.000 üyelik satırının üstünde düğüm onu açılışta uygulamaz, `yanki migrate`
ister. Kayıtlı koşu tutulan tek kopyayı değiştirir. Bu yüzden bir kez yapılır, yedek kararından sonra ve liderce.

```powershell
& $c migration --name m3pair --root <küme klasörü> --report migration.json
```

Komut düğümleri durdurur, bu yapının bekleyen göçünün tam olarak M4'ünki olduğunu denetler (değilse hiçbir şey uygulamaz) ve
ürünün kendi `yanki migrate`'ini çalıştırır. Kaydettikleri şunlardır: toplam süre, adımlar (`master`'dan 250 ms'de bir okunan
`sys.dm_exec_requests`; her deyim için görüldüğü ilk ve son an, işlemci, okuma, yazma, işleminin kullandığı günlük), önce ve
sonra günlük ve veri dosyalarına yazılan bayt (`sys.dm_io_virtual_file_stats`), günlüğün boyutu ve kullanımı, dosya boyutları,
yeniden yazılan tabloların satırları.

2026-12-09 12:58:50–12:58:58 UTC, `m4-measure` bölüm A, bu görevin sırasıyla (yedek ve "önce" okumalarından sonra; liderin
"göç liderce" kuralı görevin bu sırayı vermesiyle karşılandı). Yapı `main` `260c6bad`, Release. Ham dosya
`docs/m4-runs/migration.json` (aracın raporu, değiştirilmeden). Araç bekleyen kümeyi tam olarak `20261205190737_M4Files`
buldu ve uyguladı (`yanki migrate` çıkış 0; sonra 7 göç, 0 bekleyen).

Veritabanının durumu: `m3pair`, 15.050 kullanıcı, 115.509.327 mesaj, 2.194.962 konuşma, 4.492.963 üyelik satırı, 0 ek;
veri dosyası 44.000 MB ayrılmış (göçten önce ~36,8 GB dolu), günlük 3.136 MB; ikisi de ikinci diskte; `AUTO_CLOSE OFF`. Düğüm
ve arama süreci çalışmıyordu; SQL örneğinde işlemci sınırı yoktu (4.3 ile aynı). Örnek başlatıldıktan sonra göçten önce
yalnız yedek, doğrulaması ve "önce" okumaları çalışmıştı.

| Kalem | Değer |
|---|---|
| Toplam süre | 6,749 sn (`yanki migrate` sürecinin başından sonuna; yoklama 250 ms) |
| Üyelik dizininin yeniden kurulması | Tek görülen adım `CREATE INDEX [IX_conversation_members_user_id] … INCLUDE (…, [joined_at]) WITH (…`: başlangıçtan 2,0 sn sonra ilk görüldü, en çok 4,75 sn (yoklamanın üst sınırı, 19 yoklama); işlemci 4.463 ms, fiziksel okuma 51.910, mantıksal okuma 128.164, yazma 32.007 sayfa, işleminin günlüğü en çok 1,26 MB; bekleme `PAGEIOLATCH_SH`. Raporda başka adım yok: yoklamadan kısa deyimler görünmez |
| Günlüğe yazılan | 2.146.304 bayt (2,1 MB) |
| Veri dosyalarına yazılan | 316.194.816 bayt (316 MB) |
| Günlüğün büyümesi | 0 (dosya 3.136 MB kaldı; kullanılan 43,1 → 45,2 MB); veri dosyası da büyümedi |
| Kurtarma modeli | `SIMPLE` (önce ve sonra) |

Göçten sonra dizinin tanımı okundu: anahtar `user_id`, içerilen sütunlar `joined_at`, `last_read_seq`, `mention_count`,
`muted`, `notify_level`, `role`, `visible_from_seq`. Göçten önce veritabanının kopya-yalnız tam yedeği alındı (bölüm 1).

## 6. Satır 2: yükleme kesintiden kurtulur (web ve masaüstü)

Masaüstü düzeneğinin kesinti akışları (`clients/apps/desktop/README.md` "Kesinti akışı"): 100 MB'lık dosya yüklenirken
sınama proxy'si ağı üç kez 30 sn keser. Kesintiler parçanın ortasında, iki parça arasında ve tamamlama isteğinde olur. Ölçüt
her yüzeyde art arda beş geçen koşudur. Sessiz kesinti her yüzeyde en az bir koşudur.

```bash
cd clients/apps/desktop
DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-desktop        # beş kez
DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-web            # beş kez
CUT_MODE=silent DESKTOP_OUT=<kısa geçici klasör> node harness/main.ts cut-desktop cut-web
```

Kaydedildi (2026-12-09, `m4-measure` bölüm C, 20:40–21:11Z). Koşullar bölüm 1'in "Masaüstü (6, 7)" sütunundadır. Komutlar
yukarıdakilerdir; her koşu kendi kısa `DESKTOP_OUT` klasörüyle (kısa geçici klasörün altında koşunun etiketi), ortak web yapısıyla
(`YANKIE2E_WORK`) ve `YANKIE2E_CONFIGURATION=Release` ile, 0-23'te ve yanında işlemci örnekleyicisiyle koştu. Gürültülü koşular
yüzey başına art arda yapıldı ve beşinci art arda geçen koşuda durdu (en çok on); sessiz koşu iki yüzeyi bir koşuda alır
(yukarıdaki üçüncü komut). Kesinti 30 sn'dir (`CUT_SECONDS` verilmedi), dosya 100.000.000 bayt, 12 parça (8 MiB); sınır dosya
artı iki parça, 116,78 MB. "Parça baytları" proxy'nin aldığı parça gövdeleridir (kesilen istekler dahil). "Her parça bir kez"
düğümün 2xx yanıtından sayılır (`acceptedPerPart`). Tarama sınama düğümünün sahte tarayıcısıdır (`clean`).

**Satır 2: sağlandı** (planın "Liderin ölçüm kararları" girdisi, `docs/m4-plan.md`, 2026-12-10). Satır üç kanıtla
karşılanır; bu kayıt yalnız birincisini taşır:
- *Yükleme kesintiden kurtulur (bu kayıt): sağlandı*, masaüstünde ve web'de, aşağıdaki koşularla.
- *Yüklemeden sonra önizleme görünür:* web'de akış F2'de gösterilir (`clients/apps/web/e2e/flows/files-verdicts.flow.ts`,
  kesintisiz; her doğrulamada ve CI'da koşar). Masaüstünde kabuğun dosya akışında gösterilir
  (`clients/apps/desktop/harness/flows.ts`, akış `files`): sürüklenip bırakılan küçük bir resmin (640×360
  PNG) kesintisiz yüklemesinden sonra akış, o resmin açma düğmesinin içinde önizlemenin `blob:` kaynaklı resim öğesini bekler,
  sonra görüntüleyicide resmin tamamını (doğal genişliği 640) bekler. Akış kabuğun sınama derlemesiyle, masaüstü iş akışında
  koşar (`.github/workflows/desktop.yml`, "The product's flows in the shell"); önizleme öğesinin pikselleri ayrıca denetlenmez.
  (Masaüstünün bu cümleleri 2026-12-13'te eklendi; akışın kendisi ölçümlerden öncedir.)
  Bu kaydın akışında gösterilmedi: akışın dosyası rastgele baytlardır, önizleme yalnız resimler içindir ve göndericinin
  istemcisi üretir (K12); akış mesajın oluştuğunu ve taramanın bittiğini (kutunun "temiz" durumu) denetler.
- *Düğüm değişimi:* sunucu bütünleştirme testinde gösterilir (`UploadTwoNodeTests`: kesilen parça ve parçanın ortasında giden
  düğüm, tamamlama öteki düğümde; düzgün durdurma). Bu kaydın konusu değildir. Testin gösterdiği (2026-12-13'te eklendi; liderin
  kararı, planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 7): düğüm değişiminde sunucunun durumu, yani öbür düğümün
  alınmış saydığı parçalar (önce 1, sonra 1 ve 2), tamamlamanın öbür düğümde olması ve geri gelen ilk düğümdeki yinelemesinin
  aynı eki döndürmesi, paydaki dosyanın SHA-256'sı. Dosyası 19 MiB'tır (19.922.944 bayt, üç parça); istekler testin kendi HTTP
  çağrılarıdır ve neyin yeniden gönderileceğine test karar verir. Göstermedikleri: ürünün istemcisinin (çekirdeğin yükleme
  modülü) düğüm değişiminde sürdürme mantığı ve bir bayt sınırı. Testin kendi gönderdiğini sayarak denediği sınır (dosya artı
  iki parça) düşemez; o doğrulama `m4-audit2-code`'da kaldırılır. İstemcinin "bitmiş parça yeniden gönderilmez"i tek düğümde,
  bu kaydın kesinti koşularıyla gösterilir.

Adlı sınır: küçük resmin kendi yüklemesi kesinti altında gösterilmedi (aynı yükleme modülünün tek parçalı yoludur).

*(2026-12-14, kapanış denetiminin üçüncü bölümünden, liderin hükmü: aşağıdaki on iki kesinti raporu 2026-12-09'da, pay
deposunun çağrıları kendi iş parçacıklarına taşınmadan önce alındı (2026-12-13: `m4-share-silence` ve `m4-share-writes`
yükleme ve indirme yolunu, `m4-share-outage-polish` kesilen indirmeyi değiştirdi) ve yeniden koşulmadı; kesinti akışları
CI'da yoktur (`.github/workflows/desktop.yml`'ın senaryo listesi). Bugünkü kodda satırın sunucu yanını her doğrulamanın
yükleme bütünleştirme testleri (`UploadStallTests`, `UploadTwoNodeTests`, `UploadEndpointTests`; planın "`main` doğrulandı"
girdileri), masaüstü iş akışının dosya senaryoları ve laboratuvarın gerçek bir paya karşı yüz yükleyicisi (15.3) taşır; deponun
yerel bedeli 17.4'tedir. Küçük resmin kendi yüklemesi kesinti altında gösterilmedi. Yukarıdaki "`m4-audit2-code`'da
kaldırılır": o paket birleşti ve doğrulama kaldırıldı.)*

Kesinti akışlarının sonuçları. Masaüstünde d01–d05, web'de w01–w05 ilk koşudan başlayarak art arda beş
gürültülü koşu geçti; başarısız ya da yinelenen koşu yok. Sessiz koşu (s02) iki yüzeyde de geçti: düğüm durgun parçayı logladı
(olay 4012), yarıda kesilen ilk istek kesintiden 31,0 sn sonra bitti, yeniden gönderilen parça masaüstünde 54,2, web'de 60,8 sn'de
kabul edildi (akışın sınırı 91 sn; kural yokken, 10 sn'lik kesintilerle, ilk istek ancak 324 sn sonra bitmişti: README, koşulları aşağıda). On iki koşunun hepsinde: parça baytları en çok
104,32 MB (sınır 116,78), on iki parçanın her biri düğüme bir kez kabul ettirildi, paydaki dosyanın SHA-256'sı kaynağınkine eşit,
dosyayı tek bir mesaj taşır, tarama `clean` bitti ve gönderenin kutusu "temiz" gösterdi.

*Sessiz kesintinin yan cümlesi neye dayanır* (2026-12-13'te eklendi, kapanış denetiminin ikinci bölümünden). Kural doğrudan
gösterilir: düğüm durgun parçayı logladı (olay 4012) ve yarıda kalan ilk isteği akışın sınırı (kesintiden en geç 46 sn) içinde,
31,0 sn'de bitirdi; yeniden gönderilen parçanın kabulü akışın mutlak sınırına karşı ölçülür (54,2 ve 60,8 sn, sınır 91).
"Kural yokken" ile karşılaştırma niteldir. Karşılaştırmanın sayısı `clients/apps/desktop/README.md` "Kesinti akışı"ndadır ve
kayıtlı bir koşu değildir: README'nin yazdığı bir koşu, düğümde kural geçici olarak kapatılmışken, 30 değil 10 sn'lik
kesintilerle. Orada yarıda kalan ilk istek kesintiden 324 sn sonra bitti ve yeniden gönderilen parça bundan 69 ms sonra kabul
edildi. İsteği bitiren ne düğümdü ne istemci: düzeneğin kendi önünün zaman aşımıydı (Node sunucusunun `requestTimeout`'u,
300 sn, 30 sn'lik denetim aralığıyla; 408 döndü). README'ye göre ön ve proxy artık bu zaman aşımını taşımaz ve kural olmadan
tatbikat hiç geçmez.

**İlk koşu kuralı bu akışlara uygulanmaz (planın girdisi).** Kaydın baştaki "durum değişikliğinden sonraki ilk koşu kayda
girmez" kuralı süre ölçen koşular içindir; geçti/kaldı diyen kesinti akışlarında soğuk başlangıç yalnız başarısızlığı
kolaylaştırır. Bu yüzden bir yapıdan ya da durum değişikliğinden sonraki ilk koşular da sayıldı: d01 (kabuğun ve web'in
yapılarından ve m01'den sonra), w01 (web yüzeyinin ilk koşusu) ve s02 (sessiz kipin ilk ve tek koşusu).

Hiçbir kabuk sert bitirilmedi (kesinti akışları kabuğu `--quit` ile kapatır); her koşudan sonra çalışan `yanki-desktop.exe`,
`yanki-testnode.exe` ya da `yanki.exe` yoktu. Kayda girmeyen bir çağrı: 21:04:30Z'de sessiz koşunun ilk çağrısı (s01; bölüm 7'de
aynı ad başka bir koşunundur: 23:29Z'deki `--short` tanı koşusu), benim
betiğimin akış adlarını tek bir argüman olarak vermesi yüzünden düzeneğin argüman denetiminde durdu (akış listesini yazdı; düzenek
bu durumda 2 ile çıkar, betiğin okuduğu kod 0'dı: geçme kararı kodla değil `results/*.json`'un `ok`'uyla verildi); düğüm, kabuk ya da tarayıcı başlamadı. Betik düzeltildi ve sessiz koşu s02 olarak yapıldı.
Raporlar: `docs/m4-runs/desktop/<koşu>-cut-desktop.json`, `<koşu>-cut-web.json` (yerel yollar ve süreç kimlikleri taşımazlar);
işlemci örnekleri karalama klasöründe kalır. Kayıtlı on iki kesinti raporu (d01–d05, w01–w05, s02'nin iki yüzeyi) kendi derleme
kimliğini taşımaz: commit, sınama derlemesinin SHA-256'sı, WebView2 ya da Edge sürümü yoktur; yalnız düğümün türünü (`node`:
`test`) ve başlangıç zamanını taşırlar. Raporla derleme arasındaki bağ bölüm 1'in "Masaüstü (6, 7)" sütunudur. Araç bundan
sonra her rapora koşulların bloğunu yazar (`m4-audit2-code`); kayıtlı raporlar yeniden koşulmaz (liderin kararı, planın
"Kapanış denetimi, ikinci bölüm" girdisi, karar 7). (2026-12-13'te eklendi.)

| Yüzey | Koşu | Tür | Sonuç | Parça baytları (MB) | Her parça bir kez | SHA-256 aynı | Tarama | Not |
|---|---|---|---|---|---|---|---|---|
| masaüstü | d01 (20:40Z) | gürültülü | geçti | 104,19 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,25 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 158,6 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,58 |
| masaüstü | d02 (20:43Z) | gürültülü | geçti | 104,19 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,24 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 129,6 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,58 |
| masaüstü | d03 (20:45Z) | gürültülü | geçti | 104,21 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,26 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 148,4 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,51 |
| masaüstü | d04 (20:48Z) | gürültülü | geçti | 104,19 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,24 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 100,1 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,98 |
| masaüstü | d05 (20:50Z) | gürültülü | geçti | 104,19 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,24 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 118,0 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,98 |
| web | w01 (20:52Z) | gürültülü | geçti | 104,32 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,37 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 121,7 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,53 |
| web | w02 (20:55Z) | gürültülü | geçti | 104,32 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,37 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 133,8 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 1,78, `svchost` 1,08 |
| web | w03 (20:57Z) | gürültülü | geçti | 104,32 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,37 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 130,7 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `svchost` 1,07, `vmmem` 0,69 |
| web | w04 (21:00Z) | gürültülü | geçti | 104,26 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,30 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 113,4 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 0,60 |
| web | w05 (21:02Z) | gürültülü | geçti | 104,26 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,31 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 126,3 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `svchost` 0,65, `vmmem` 0,47 |
| masaüstü | s02 (21:05Z) | sessiz | geçti | 104,19 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,25 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 154,9 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; sessiz: parça 3, ilk istek kesintiden 31,0 sn sonra bitti, yeniden gönderim 54,2 sn'de kabul edildi (sınır 91 sn), düğüm 1 durgun parça logladı (4012); yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 2,38, `svchost` 1,02 |
| web | s02 (21:05Z) | sessiz | geçti | 104,26 (sınır 116,78) | evet (12/12) | evet | clean | 14 parça isteği (12 parça), istemcinin proxy'ye gönderdiği 104,31 MB; kesintiler 30,0/30,0/30,0 sn; seçimden temize 170,0 sn; tamamlama istekleri 2, sonuncusu 200 ve iletildi; dosyayı taşıyan mesaj 1; sessiz: parça 3, ilk istek kesintiden 31,0 sn sonra bitti, yeniden gönderim 60,8 sn'de kabul edildi (sınır 91 sn), düğüm 1 durgun parça logladı (4012); yanında en yüksek yabancı yük (5 sn'lik örnek, mantıksal işlemci): `vmmem` 2,38, `svchost` 1,02 |

**Yabancı süreç kuralı kesinti akışlarına uygulanmaz** (2026-12-13'te eklendi; liderin kararı, planın "Kapanış denetiminin
düzeltmeleri" girdisi, karar 2). Kural süre ölçen pencereleri başka süreçlerin yükünden korur. Kesinti akışı sonuç doğrular
(gönderilen parça baytları sınırına karşı, her parçanın bir kez kabulü, eşit SHA-256, tek ve tam mesaj, sessiz kipte durgun
isteği düğümün bitirmesi) ve sürelere üst sınır koyar; başka bir sürecin yükü böyle bir akışı düşürebilir, geçiremez. Karar
koşular görüldükten sonra verildi. Kural koşunun bütününe uygulansaydı (düzeneğin işlemcileri `0xFFFFFF` dışında koşan her
süreç, `sqlservr` ve `System` hariç) w02 (`svchost` 1,08), w03 (`svchost` 1,07) ve s02 (`svchost` 1,02, ayrıca `vmmem` 18
örnekte 1,68–2,38, on yedisi ≥ 2) atılırdı; öteki sekiz koşunun (d01–d05, w01, w04, w05) örneklerinde ≥ 1 yabancı örnek yoktur. s02'nin iki yüzeyi tek bir örnek
dosyasındadır; ≥ 1 örneklerinin damgalarının hepsi web yüzeyinin süresindedir (21:07:49–21:09:59Z; web yüzeyi 21:07:46Z'de
başladı). Tablonun "yanında en yüksek yabancı
yük" sütunu yalnız dört süreç adına (`vmmem`, `svchost`, `MsMpEng`, `SearchIndexer`) bakan bir betikten gelir
(`docs/m4-runs/tools/foreign.py`; girdileri `docs/m4-runs/tools/README.md`'de).

## 7. Satır 7: masaüstü bütçeleri

`clients/apps/desktop/README.md` "Masaüstü bütçeleri". Kabuğun sınama derlemesiyle ölçülür. Açılış ≤ 1,0 sn'dir (ılık açılış,
beş koşunun ortancası). Bellek ≤ 300 MB'dır (süreç ağacının özel çalışma kümeleri toplamı, beş konuşmadan sonra). Çalışma
kümesi toplamı ve özel bayt yanında yazılır, çizim kipi de yazılır.

```bash
cd clients/apps/desktop
DESKTOP_OUT=<kısa geçici klasör> node harness/measure.ts --recorded
```

Bölümde iki küme vardır. Birincisi "boş konuşmalarla"dır (`m4-measure`, aşağıda olduğu gibi). İkincisi "uzun geçmişle"dir
(`m4-desktop-budgets-history`, birincinin altında). `m4-desktop-budgets-history`'den beri komut ikinci kümenin koşuluyla
ölçer. Birinci kümenin koşulu bugün `--short` ile alınır.

*(2026-12-14, kapanış denetiminin üçüncü bölümünden, liderin hükmü: iki küme de kabuğun `5d4d914d` kaynaklarıyla ölçüldü,
iki sonraki değişiklikten önce: `m4-resolver-fallback` (her varsayılan açılış ilk gezinmeyi izler) ve `m4-desktop-quit` (her
açılış tek örnek kilidini okur). Geri çekilmenin izlemesi eşli koşularla ölçüldü: ilk boyama ölçümün içinde değişmedi, gezinme
başlangıcından ilk yanıta yaklaşık 10 ms eklendi (17.5); kilidin okunması ayrıca ölçülmedi. Sistem proxy çözümleyicisi
arızalı bir istemcide ilk açılış yaklaşık 5,6 sn'de (5,52–5,80), sonraki açılışlar 0,28 sn'de yüklenir (16.2): satırın
sınırının çok üstündedir ve satır o makine için ölçülmedi. Satır sağlıklı bir makinede ölçülmüştür.)*

### Birinci küme: boş konuşmalarla

Kaydedildi (2026-12-09, `m4-measure` bölüm C: m01 20:38:31–20:39:43Z; m02 21:16:05–21:17:16Z, m03 21:17:24–21:18:34Z). Koşullar
bölüm 1'in "Masaüstü (6, 7)" sütunundadır. Komut yukarıdakidir (`DESKTOP_OUT` kısa geçici klasörün altında koşunun etiketi,
`YANKIE2E_CONFIGURATION=Release`, 0-23'te, yanında işlemci örnekleyicisi); üç koşu aynı sunucu yapısı ve aynı kabuk derlemesiyle
(`300cc7b3…`, m02 ve m03'ten önce yeniden okundu), aynı ortamla koştu. Her koşunun kendi beş ılık açılışı ve bir bellek koşusu
vardır. Liderin 10. kararı "bir kez" demişti; lider bunu düzeltti: kaydın baştaki kuralı bu satıra da uygulanır, karar üç geçerli
koşunun her bütçe için en kötüsüyle verilir (açılışta üç ortancanın en yükseği, bellekte üç toplamın en büyüğü). m02 ve m03 m01'in
aynısı olarak yapıldı; m01 liderin kararıyla üçe girer. Kayıt dışı ilk koşu kuralının bu satırdaki okuması liderindir ve
onaylıdır (planın "Liderin ölçüm kararları" girdisi): kural süre ölçen koşular içindir (soğuk önbellek sayıyı bozar); bütçelerde
aracın kendi saymadığı soğuk ilk açılışı kuralı karşılar, bir derlemeden saniyeler sonra başlayan koşu yalnız aleyhe işler. m01
kabuğun derlemesi bittikten 18 sn sonra (20:38:13 → 20:38:31Z), m02 web'in ikinci yapısından 5 sn sonra (21:16:00 → 21:16:05Z)
başladı; açılışta en kötü koşu m01'dir. Düğüm ürün düğümüdür (`yanki.exe`, `api,worker,search`). Raporlar: `docs/m4-runs/desktop/m01-budgets.json`,
`m02-budgets.json`, `m03-budgets.json` (işlemci ve grafik kartı model adları ve örneklerdeki öteki süreçlerin adları çıkarıldı; tam
kopya karalama klasöründe).

**Geçerlilik.** Bir bütçe koşusu, aracın ölçtüğünü uygulayamadığında geçersizdir: araç kayıtlı kipte bitmedi ya da beş ılık açılışı
ve beş konuşmalı bellek koşusunu yazmadı, pencere bölümün yazdığı durumda değildi (açılışlarda gizli, bellekte ekran dışında
odaksız), ya da M3'ün yabancı süreç kuralı düştü: beş ılık açılış boyunca örnekleyicinin 5 sn'lik bir örneğinde koşuya ait olmayan
bir süreç bir mantıksal işlemci ya da daha fazlasını kullandı. `vmmem` ve Windows Search için M3 kaydının 4.2'sindeki kural
geçer: ardışık iki örnekte ≥ 1 ya da tek örnekte ≥ 2 mantıksal işlemci koşuyu atar, 1–2 arasındaki tek örnek tutar ve yazılır.
Bu geçerlilik tanımı m01–m03 görüldükten sonra yazıldı (bölüm C'nin devamı; önceki metin ne geçersiz kıldığını söylemiyordu);
ilk yazımı `vmmem` ve Windows Search'ü yükleri ne olursa olsun istisna sayıyordu, bu M3'ün kuralı değildir ve düzeltildi. Hiçbir
koşunun kararı değişmez: açılışlarda örnekleyicide `vmmem` en çok 0,47'dir. Üç koşu da geçerlidir: üçü de bitti ve bütün alanlarını yazdı, pencereler yukarıdaki durumdaydı, açılışlar
sırasında örnekleyicinin örneklerinde 0,5 mantıksal işlemciye varan yabancı süreç yoktu (aracın kendi anlık örneklerinde
istisnalardan başka en yükseği ~0,51, m02; ayrıntı aşağıda). Geçersiz koşu olmadı; dört ve beşinci koşu
gerekmedi. Örnekleyicinin her koşudaki açılış ve bellek pencerelerinin özeti `docs/m4-runs/desktop/<koşu>-cpu.json`'dadır;
bu bölüm koşuları `docs/m4-runs/tools/cpusum.py` ile yargıladı (`validity.py` ikinci kümenin betiğidir), `docs/m4-runs/tools/judge.py`
hükmü yalnız özetlerden yeniden kurar (ham örnekler depoda değildir; girdileri ve özetlerle ayrılan sayılar
`docs/m4-runs/tools/README.md`'de).

**Satır 7: sağlandı**, belleği aşağıdaki koşulla ölçülmüş olarak (planın "Liderin ölçüm kararları" girdisi, `docs/m4-plan.md`,
2026-12-10). Açılış: üç koşunun ılık açılış ortancaları 0,724, 0,695, 0,717 sn; en kötüsü **0,724 sn** (m01; sınır
1,0). Açılış süreç başlatmadan ilk satırın boyanmasınadır (sürecin kendi başlangıç zamanından ölçülen ortancalar 706, 676,
699 ms). Bellek: beş konuşma açıldıktan sonra süreç ağacının özel çalışma kümeleri toplamı 135,4, 137,8, 136,6 MB; en büyüğü
**137,8 MB** (m02; sınır 300). Koşulu: beş birebir konuşma; her açılışta akışta çizilen mesaj satırı 4, 4, 4, 3, 4 (üç koşuda
da aynı, raporun `result.memory.opened`'ı; akış sanal listedir, bu sayı sayfadaki satırdır, konuşmanın uzunluğu değildir);
düzeneğin tohumu 26 kullanıcı, kişi başına 6–8 birebir sohbet, 3000 mesaj, grup ve kanal yok (`rig.ts`). Açılan konuşmaların kaç
mesaj tuttuğu raporda yoktur (tohumun ortalaması konuşma başına yaklaşık 33 mesajdır). Liderin kararıyla satırın yazımı ("beş
konuşma açıldıktan sonra") karşılanmıştır. Adlı sınır: uzun geçmişle ve medyayla 300 MB'a kalan aralık ölçülmedi. Sonraki
masaüstü paketi ölçüm aracına açtığı konuşmaların mesaj sayısını yazdırır ve uzun geçmişli konuşmaları açtırır; sayı sınırın
yarısını geçerse satır yeniden açılır. *(2026-12-13'te eklendi: bu yapıldı. Sınır ikinci kümeyle ölçüldü, aşağıda "İkinci küme:
uzun geçmişle": açılış 0,769 sn, bellek 185,4 MB. Bellek sınırın yarısını geçti, lider satıra yeniden baktı ve karara bağladı:
satır iki kümeyle sağlandı, kayda geçen sayı ikinci kümeninkidir, ayar yapılmadı (planın "`m4-desktop-budgets-history`
birleşti" girdisi, karar 1). Birinci küme tanı olarak kalır (planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 6).)* Her koşuda 8 süreç (kabuk ve 7 WebView2 süreci; profilin WebView2 süreçlerinin hepsi ağaçtaydı).
Pencere: her koşuda açılışlarda gizli (`--test-hidden`; sayfa ilk satırda `visibilityState=visible` dedi), bellekte ekranların
dışında odaksız gösterilmiş (kabuğun yoklaması: görünür, önde değil, konum 20000, 20000). Çizim üçünde de donanımla (WebView2'nin
GPU birleştirmesi `enabled`).

Açılışlar sırasında makine. m01 (20:38:51–20:39:20Z): örnekleyicinin 5 sn'lik örneklerinde 0-23. işlemcilerin toplam yükü 0,5–2,8
mantıksal işlemciydi (koşunun kendi süreçleri dahil); 0,5 mantıksal işlemciye varan süreç yoktu; yabancı süreçlerin en yükseği
`vmmem` (laboratuvar sanal makineleri) 0,47, Defender'ın motoru (`MsMpEng`) 0,29, bir donanım yardımcı hizmeti 0,22. Aracın kendi
anlık örnekleri her açılıştan önce ve sonra makinenin %8–19'unu meşgul okudu; en meşgul öteki süreç `vmmem`, en çok makinenin
%3,9'u (~1,25 mantıksal işlemci, 20:39:08Z, üçüncü ılık açılıştan sonra), `SearchIndexer` en çok %1,9 (20:39:14Z, dördüncüden
sonra). Beşinci açılışın (507 ms) ötekilerden kısa olmasının nedeni bu kayıtta bilinmiyor; ortancayı değiştirmez. m02
(21:16:24–21:16:53Z): 0-23'ün toplam yükü 0,97–2,88 mantıksal işlemci (düzeltme, 2026-12-13: ilk yazım 1,0–2,2 diyordu; ilk
betik en meşgul süreçler listesi boş olan (0,2 mantıksal işlemciye varan süreç yok) 21:16:39Z örneğini atlamıştı); yabancıların en yükseği `MsMpEng` 0,30, donanım yardımcı
hizmeti 0,24, `vmmem` 0,20; aracın anlık örnekleri makineyi %1–24 meşgul okudu, en meşgul öteki süreç en çok %1,6 (~0,51 mantıksal
işlemci, donanım yardımcı hizmeti). m03 (21:17:42–21:18:11Z): 0-23'ün toplam yükü 0,38–2,69 mantıksal işlemci (düzeltme, 2026-12-13: ilk yazım 0,4–1,7 diyordu;
ilk betik en meşgul süreçler listesi boş olan (0,2 mantıksal işlemciye varan süreç yok) 21:17:57Z örneğini atlamıştı); yabancıların en
yükseği `MsMpEng` 0,32, donanım yardımcı hizmeti 0,23; aracın anlık örnekleri makineyi %0–13 meşgul okudu, en meşgul öteki süreç en
çok %1,4 (~0,45 mantıksal işlemci, aynı hizmet).

Sınama derlemesinin ürün derlemesinden farkı, aracın yazdığı gibi:

> test switches (data folder under the run, in-memory registry in place of the policy key reads, recorded notifications and links), a DevTools debugging port opened on every start (--test-debug-port; the harness attaches through it after the first paint to read the time and to open the conversations), one more page script that times the first row (main.rs TEST_MEASURE_SCRIPT), log lines with addresses; the window is started with --test-hidden, so the shell does not show it at the first paint as the product does (for memory the harness shows it afterwards, off-screen, see window). None of these differences is quantified by this tool. The product build is not used: it is never started on this machine and has no port to drive it.

| Koşu | Açılış ortancası (sn) | Özel çalışma kümeleri (MB) | Çalışma kümesi toplamı (MB) | Özel bayt (MB) | Çizim | Not |
|---|---|---|---|---|---|---|
| m01 (20:38Z) | 0,724 (746, 724, 735, 721, 507 ms) | 135,4 | 471,6 | 289,5 | donanım | `--recorded`; açılışta pencere gizli, bellekte ekran dışında odaksız gösterilmiş; WebView2 158.0.4370.61; açılışlar sırasında 0,5 mantıksal işlemciye varan süreç yok (yabancıların en yükseği `vmmem` 0,47); sınama derlemesi `300cc7b3…`; geçerli |
| m02 (21:16Z) | 0,695 (751, 775, 695, 652, 673 ms) | 137,8 | 470,3 | 290,0 | donanım | `--recorded`; m01 gibi; açılışlar sırasında 0,5 mantıksal işlemciye varan süreç yok (yabancıların en yükseği `MsMpEng` 0,30); geçerli |
| m03 (21:17Z) | 0,717 (780, 717, 689, 712, 760 ms) | 136,6 | 469,1 | 290,8 | donanım | `--recorded`; m01 gibi; açılışlar sırasında 0,5 mantıksal işlemciye varan süreç yok (yabancıların en yükseği `MsMpEng` 0,32); geçerli |
| **en kötüsü** | **0,724** (m01) | **137,8** (m02) | | | | karar bunlarla verilir |

### İkinci küme: uzun geçmişle

Kaydedildi (2026-12-09, `m4-desktop-budgets-history`: h01 22:52:28–23:01:25Z, h02 23:01:28–23:10:45Z, h03 23:10:48–23:19:50Z,
h04 23:20:00–23:29:11Z). Komut yukarıdakidir, `--recorded` ile (`DESKTOP_OUT` kısa geçici klasörün altında koşunun etiketi,
`YANKIE2E_CONFIGURATION=Release`, 0-23'te, yanında işlemci örnekleyicisi `sample-cpu.ps1`, 5 sn, `-Watch 0xFFFFFF`). Ortam
birinci kümeninkidir, ayrıldığı yerler bölüm 1'in "Masaüstü (6, 7)" sütununda "İkinci küme" diye yazılıdır. Raporlar:
`docs/m4-runs/desktop/h01-budgets.json` … `h04-budgets.json`. Birinci kümeninki gibi temizlendiler: işlemci ve grafik kartı
model adları ile örneklerdeki öteki süreçlerin adları çıkarıldı, tam kopya karalama klasöründedir. Planın özel çalışma
kümesi kararı ("Dalga 0'ın durumu", `m4-desktop-spike`) "ölçüm pilot bittikten sonra yinelenir" demişti: ikinci küme (22:52–23:29Z)
de birinci küme (20:38–21:18Z) de pilotun trafiği kalıcı olarak durduktan sonra koştu (son yaşam belirtisi 2026-12-09 01:59:52Z,
makine 02:03Z'de yeniden başladı ve pilot geri gelmedi; haftanın son satırı ise 2026-12-10 01:32Z'de okundu; `docs/m3-pilot.md`
§4) (2026-12-13'te eklendi).

**Koşul: liderin "mesajlaşmada" tanımı.** Tanımı lider bu kümeden önce, paketin görev yazısında verdi (2026-12-09); depoya
ancak planın 2026-12-10 girdisiyle girdi ("Kapanış denetimi, ikinci bölüm", karar 6): beş konuşma, her birinde en az 2.000
mesajlık geçmiş, sırayla açılır, her birinde on sayfa geri gidilir, yirmi resim çizilir; istemci bir konuşmanın birkaç yüz
mesajını yerel deposunda tutar (bu koşularda 550, aşağıdaki tablo). Bu kaydın önceki metni tanımı planın "Liderin ölçüm
kararları" girdisinin 6. kararıyla anıyordu; o karar tanımı değil, birinci kümenin adlı sınırını ve onu kapatacak paketi yazar
(düzeltme, 2026-12-13). Ölçülen kişi birinci kümeninkidir
(tohumun 4. kullanıcısı). Açılış ve bellek koşusu kişinin aynı konuşmalarını aynı sırayla açar: `/sync`'in sırasıyla ilk beşi,
açılış ilkini açar. Tohum birinci kümeninkidir (26 kullanıcı, kişi başına 6–8 birebir sohbet, 3000 mesaj). Ayrıca araç bu beş
konuşmanın her birine ürünün gönderim yolundan 2.000 mesaj daha yazar: gerçek zamanlı protokolün `SendMessage`'ı, her
gönderenin kendi WebSocket'i (`harness/history.ts`). Mesajların onda dokuzunu karşı taraf, onda birini kişi yazar. Her
konuşmanın son mesajı kişinindir, bu yüzden konuşmalar okunmamış mesajsız açılır. Beşinci konuşmaya kişinin kendi kabuğundan
yirmi resim mesajı gider. Her biri sayfanın çizdiği bir resimdir (1024×768 ile 1920×1080 arası, PNG), kısa bir yazıyla yazma
alanına yapıştırılır ve Enter'la gönderilir. Yükleme ürünün yoludur, önizlemeyi gönderenin istemcisi üretir. Eklenen 2.000
mesajın son 200'ü resimlerden sonra yazılmıştır. Böylece resimler (`seq` 1878–1897) geri gidilen kısımdadır. Tohumun geri
kalanı değişmedi: kişinin öteki konuşmaları ve öteki kullanıcılar birinci kümedeki gibidir. Bellek koşusu her konuşmada şunu
yapar. Kişi, farenin tekerleğini zaman çizelgesinin üstünde 100 ms'de bir 250 px yukarı çevirir. Durduğu yerde iki koşul da
tutmuştur: düğümden en az on eski sayfa okunmuştur ve çizilen en eski mesaj en yeninin en az on sayfa (500 mesaj) altındadır.
Görünür olan her resim mesajında resmi çizilene dek durur (en çok beş saniye). Sonra tekerleği, en yeni mesaj altta yeniden
çizilene dek aşağı çevirir. Beşinci konuşmadan sonra bellek birinci kümedeki gibi okunur: tarayıcı bağlantısı kapatılır, 3 sn
beklenir, süreç ağacının toplamları alınır. Pencere de birinci kümedeki durumdadır: açılışlarda gizli, bellekte ekranların
dışında odaksız gösterilmiş. Kabuğun yoklaması dört koşuda da şunu söyledi: görünür, önde değil, konum 20000, 20000, boyut
1200×800. Sayfa `visibilityState=visible` dedi. Ürüne kanca eklenmedi: eski sayfaları zaman çizelgesi, üstüne yaklaşıldıkça
kendisi ister. Araç yalnız hata ayıklama kapısından fare olayı gönderir ve belgeyi okur.

*(Düzeltme, 2026-12-14, kapanış denetiminin üçüncü bölümünden: yukarıdaki "Koşul" paragrafı tanımı koşudan önce verilmiş
gibi "istemci bir konuşmanın birkaç yüz mesajını yerel deposunda tutar" diye aktarır; "yerel deposunda" koşudan sonraki
okumadır. Koşudan önceki görev yazısı (2026-12-09) istemcinin o konuşmanın birkaç yüz mesajını tuttuğunu söyledi (bir sayfa
değil), nerede tuttuğunu söylemedi; rapordan bellek okunurken istemcinin tuttuğu mesaj sayısını da istedi. O sayı ölçülmedi
(aşağıda: zaman çizelgesinin penceresi konuşma başına yaklaşık 200 satır tutar, ürün bu sayıyı dışarı söylemez). Lider
koşudan sonra koşulu yerel depoyla (550 mesaj) okumaya karar verdi: planın "`m4-desktop-budgets-history` birleşti" girdisi,
karar 2. Planın "Kapanış denetimi, ikinci bölüm" girdisinin 6. kararı aynı aktarımı taşır; plan liderindir.)*

Konuşma başına (üç geçerli koşu, h01, h02, h04; raporun `result.memory.history`'si):

| Konuşma | Düğümde mesaj | Bellek okunurken istemcinin yerel deposunda | Geri gidilen sayfa (çizilen en eski `seq`) | Düğümden okunan eski sayfa / mesaj | En yenide çizilen satır | Resim |
|---|---|---|---|---|---|---|
| 1 (açılışın konuşması) | 2.017 | 550 | 10 (1513) | 10 / 500 | 5, 6, 5 | — |
| 2 | 2.025 | 550 | 10 (1521–1525) | 10 / 500 | 7, 6, 7 | — |
| 3 | 2.017 | 550 | 10 (1511–1516) | 10 / 500 | 5, 5, 4 | — |
| 4 | 2.013 | 550 | 10 (1509–1513) | 10 / 500 | 6, 3, 4 | — |
| 5 | 2.097 (20'si resim) | 550 | 10 (1595–1597) | 10 / 500 | 5, 6, 6 | 20'sinin 20'si resmiyle çizildi (aşağıdaki okumayla); 2, 4, 4'ünde beş saniye beklenip geçildi, sonra çizildiler |

"Düğümde mesaj" `/sync`'in `lastSeq − visibleFromSeq + 1`'idir (düzenekte silinen mesaj yoktur). "Yerel depoda" sayfanın
IndexedDB deposunda o konuşmanın tuttuğu mesajdır. Bellek okunmadan hemen önce sayfanın içinden bir kez sayılır (açılışların
doldurduğu ilk sayfa 50 ile on eski sayfa 500). Zaman çizelgesinin kendi penceresi konuşma başına en çok yaklaşık 200 satır
tutar (`packages/hooks/src/timeline.ts`, `DEFAULT_MAX_ENTRIES`). Bellekteki satır sayısını ürün dışarıya söylemez, araç da
okumaz. Liderin tanımındaki "istemci bir konuşmanın birkaç yüz mesajını yerel deposunda tutar" koşulu (planın "Kapanış
denetimi, ikinci bölüm" girdisi, karar 6; bu cümlenin önceki metni tanımı depoda olmayan bir sözle anıyordu, düzeltme
2026-12-13) bu kayıtta yerel depoyla (550) okunmuştur;
belleğin (zaman çizelgesinin penceresinin) bellek okunurken kaç mesaj tuttuğu ölçülmedi. Lider bu okumayı onayladı (2026-12-10, planın "`m4-desktop-budgets-history` birleşti" girdisi): tanımın koşulu kişinin yaptığıdır (on sayfa geri gidip en yeniye dönmek) ve yerel depodaki sayı bunun yapıldığını gösterir; bellekte kalan, ürünün kendi penceresinin tuttuğudur ve ölçülen de odur. "En yenide çizilen satır" sanal listenin belgede tuttuğu satırdır (zaman çizelgesinin görünen yüksekliği 324 CSS px,
sayfa 1,5 ölçekte 800×534 CSS px). Kayıtlı koşularda araç, satırında bir `img` öğesi olan resmi "çizildi" saydı; öğe önizlemenin kaynağı olunca
konur, pikselleri o an çözülmüş olmayabilir. Bu yüzden "20'nin 20'si" WebView2'nin çözüp tuttuğu resmi fazla gösterebilir.
Araç bu kayıttan sonra resmi yalnız pikselleri çözülünce (`complete` ve `naturalWidth > 0`) sayar; kayıtlı koşular yeniden
alınmadı. Değişmiş araçla bir tanı koşusu (f01, kayda girmez; ham örnekleri karalama klasöründe, örnekleyici özeti `docs/m4-runs/desktop/f01-cpu.json`; aynı yapılar, sınama düğümü,
2026-12-09 23:48–23:58Z) yirmi resmin yirmisini çözülmüş saydı (dördünde beş saniye beklenip geçildi, sonra çizildiler),
açılışta 0,760 sn, bellekte 183,4 MB okudu: kayıtlı koşuların aralığındadır. Konuşma başına geri gidip dönmek 21–23 sn, beşincide resimlerle 37–47 sn sürdü. Mesajları ve
resimleri yazmak koşu başına 343–353 sn sürdü; bu süre ölçülen aralıkların dışındadır (açılışlardan önce).

**Geçerlilik** bölümün yukarıdaki tanımıyladır. h03 geçersizdir: beş ılık açılış boyunca (23:16:54–23:17:24Z) örnekleyicinin
ardışık altı örneğinde (damgası aralığın içinde olanlar; örtüşme okumasıyla yedi, en çok 1,16) `vmmem` (laboratuvar sanal
makineleri) 1,01–1,14 mantıksal işlemci kullandı (düzeltme, 2026-12-13: ilk yazım "ardışık beş örnek" diyordu; beş, ilk
betiğin yazdığı örneklerin sayısıdır, dizinin ilk örneği 1,14 o listeye girmemişti). M3'ün kuralında ardışık iki
örnekte ≥ 1 koşuyu atar. Bu yüzden dördüncü koşu (h04) yapıldı. h01, h02 ve h04 geçerlidir: üçü de bitti ve bütün alanlarını
yazdı, pencereler yukarıdaki durumdaydı. Açılışlar sırasında örnekleyicinin örneklerinde 0,5 mantıksal işlemciye varan yabancı
süreç yoktu. Yabancıların en yükseği: h01'de `vmmem` 0,32, `MsMpEng` 0,26, bir donanım yardımcı hizmeti 0,22; h02'de `MsMpEng`
0,27, aynı hizmet 0,20; h04'te `MsMpEng` 0,27, aynı üreticinin iki hizmeti 0,23 ve 0,22. Bu bölümün iki kümede yazdığı
yabancı yük tepeleri, damgası açılışların aralığına düşen örneklerle okunmuştur; örtüşme okumasıyla (3.4'ün okuması, özetlerin
`maxLp`'si) motorun (`MsMpEng`) tepeleri daha yüksektir: m01 0,32, m02 0,39, m03 0,35, h01 0,28, h04 0,28 (h02'de ikisi de
0,27); hepsi eşiğin ve 0,5'in altındadır (2026-12-13'te eklendi; okumaya göre ayrılan sayılar `docs/m4-runs/tools/README.md`'de).
Durum değişikliğinden sonraki ilk koşu
kuralı karar 5'in okumasıyladır: aracın saymadığı ilk açılış onu karşılar. h01, son kayıt dışı tanı koşusunun (t05, aynı
yapılar) bitişinden 2 dk 30 sn sonra başladı; arada istemcinin denetimleri (`typecheck`, `lint`) koştu. Dört koşunun ve bu
bölümün andığı tanı koşularının (t01–t05, s01, n01, f01; belleği okuyanlar okumalarıyla) örnekleyici özetleri
`docs/m4-runs/desktop/<koşu>-cpu.json`'dadır; yargı betiği `docs/m4-runs/tools/validity.py`'dir, özetlerden yeniden kuran `judge.py`
birinci kümedeki gibidir.

*Bellek okuması ve yabancı süreç kuralı* (2026-12-13'te eklendi; liderin kararı, planın "Kapanış denetiminin düzeltmeleri"
girdisi, karar 3). Kural iki kümede de bellek penceresine (beşinci ılık açılışın bitişinden koşunun sonuna) uygulanmaz: kural
süreli bir pencereden alınan işlemci zamanıyla ilgilidir; bellek sayısı kendi süreç ağacımızın özel çalışma kümelerinin
toplamıdır ve başka bir sürecin işlemci kullanımına bağlı değildir. Özetlere göre bellek penceresinde eşiğe varan yabancı süreç
iki koşuda vardı: h02'de `vmmem` ardışık iki örnekte 1,16 ve 2,45 (23:10:07–12Z), h03'te `vmmem` altı örnekte 1,06–1,16
(23:17:26–56Z; ilk dördü ve son ikisi ardışık). Öteki koşuların (m01–m03, h01, h04 ve belleği okuyan tanı koşuları) bellek pencerelerinde
yoktur. Raporlar makinenin belleğinin büyüklüğünü (127 GB) ve boş belleği bellek penceresinin iki ucunda (`samples`'ın
`availableMB`'si) yazar; bellek okunduğu andaki boş belleği yazmaz.

**Yapılar.** Sunucu: bu dalın tabanında (`1cf4d18c`) `dotnet build server/Yanki.slnx -c Release -m:1 -p:NodeReuse=false`, 0
uyarı 0 hata, 21:53Z'de bitti. Sunucunun kaynakları birinci kümenin yapısınınkiyle aynıdır (`eb4f86b5..1cf4d18c` arasında
`server/src` ve `server/tools` değişmedi). Kabuk: sınama derlemesi, `cargo build --release --locked --features test-run --target-dir
target/test-run` (`CARGO_BUILD_JOBS=12`, 0-23), 21:53:45Z'de başladı, 21:55Z'de bitti, hiçbir şey indirilmedi. Kaynağı dalın o
anki ucu `afc4c7ea`'dır (`src-tauri` `5d4d914d`'den beri değişmedi); düzeneğin o sırada commit'lenmemiş değişiklikleri kabuğun
derlemesine girmez. Dört koşu düzeneğin `f0ea548a` commit'iyle koştu (raporların `conditions.commit`'i; commit 22:50:45Z'de, tanı
koşularından sonra yapıldı).
Sürüm 0.1.0, SHA-256 `8e059d55…` (raporda tam). Kabuğun ve web'in kaynakları birinci kümeninkiyle aynıdır (`5d4d914d`'den beri
`src-tauri`, `clients/apps/web/src`, `clients/packages` değişmedi). Özet farklıdır, çünkü derleme başka bir klasörde yapıldı.
Web'in üretim yapısını düzenek kendisi bir kez yaptı (ilk tanı koşusu t01 içinde, 22:00–22:01Z), dört koşu da onu kopyaladı. Düğüm web
akışlarının sınama düğümüdür (`yanki-testnode.exe`), çünkü resimler için pay ve tarayıcı gerekir. Sınama düğümü ürünün giriş
noktası ve bileşimidir, yalnız tarayıcısı sahtedir. Çöp toplayıcısı raporun `conditions.nodeRuntime`'ındadır
(`harness/noderuntime.ts`). Dört koşuda da şunlar okundu: sunucu toplayıcısı, 24 yığın. Kaynağı, düğüm `/readyz`'e yanıt
verdikten sonra koşan sürecin iş parçacığı adlarıdır: 24 ".NET Server GC" iş parçacığı; 48 iş parçacığının 42'sinde çalışma
zamanının adı okundu. Programın yapılandırması da yazıldı: `yanki-testnode.runtimeconfig.json`'da `System.GC.Server` `true`,
`System.GC.DynamicAdaptationMode` 0. Düğümün ortamında toplayıcıyı ezen değişken yoktu. 24, düzeneğin 0-23 maskesinin işlemci
sayısıdır.

| Koşu | Açılış ortancası (sn) | Özel çalışma kümeleri (MB) | Çalışma kümesi toplamı (MB) | Özel bayt (MB) | Çizim | Not |
|---|---|---|---|---|---|---|
| h01 (22:52Z) | 0,759 (764, 759, 764, 740, 710 ms) | 185,4 | 542,0 | 380,9 | donanım | `--recorded`; açılışta pencere gizli, bellekte ekran dışında odaksız gösterilmiş; WebView2 158.0.4370.61; sınama derlemesi `8e059d55…`; geçerli |
| h02 (23:01Z) | 0,769 (769, 755, 736, 776, 772 ms) | 183,7 | 535,3 | 384,7 | donanım | h01 gibi; geçerli |
| h03 (23:10Z) | (0,757) | (172,7) | (522,9) | (353,5) | donanım | h01 gibi; **geçersiz** (`vmmem`, yukarıda); sayıları sonuç değildir |
| h04 (23:20Z) | 0,757 (739, 757, 746, 762, 757 ms) | 176,1 | 526,0 | 370,0 | donanım | h01 gibi; geçerli |
| **en kötüsü** | **0,769** (h02) | **185,4** (h01) | | | | karar bunlarla verilir |

Sürecin kendi başlangıç zamanından ölçülen ortancalar 740, 750 ve 734 ms'dir. Her koşuda 8 süreç vardı: kabuk ve 7 WebView2
süreci; profilin WebView2 süreçlerinin hepsi ağaçtaydı.

**Satır 7, ikinci küme: sağlandı (liderin kararı, 2026-12-10).** Geçerli üç koşunun en kötüsüyle açılış 0,769 sn'dir
(sınır 1,0), bellek 185,4 MB'tır (sınır 300). **Bellek sınırın yarısını (150 MB) geçti.** Planın karar 6'sı bu durumda satıra yeniden
bakılmasını ister. Lider baktı: sayı liderin "mesajlaşmada" tanımıyla alınmıştır, sınırın 115 MB altındadır ve kayıtlı ya da
kayıt dışı hiçbir okuma 220,4 MB'ı geçmemiştir; ayar yapılmadı, satır sağlanmıştır (planın "`m4-desktop-budgets-history` birleşti" girdisi). Bu kayıt sayıyı ve
raporun belleğin nerede durduğu hakkında gösterdiğini yazar. Araç süreçleri adlarıyla listeler. Ağaçtaki her WebView2 süreci
`msedgewebview2.exe`'dir; araç türlerini (tarayıcı, işleyici, GPU ve ötekiler) ayırmaz. Özel çalışma kümeleri, aracın
listesindeki sırayla (h01 / h02 / h04):

| Süreç (aracın sırası) | İkinci küme (MB) | Birinci küme, m01 / m02 / m03 (MB) |
|---|---|---|
| `yanki-desktop.exe` | 4,8 / 4,6 / 4,8 | 4,7 / 4,7 / 4,7 |
| WebView2 1 | 34,0 / 33,8 / 33,3 | 28,8 / 28,7 / 28,7 |
| WebView2 2 | 1,8 / 1,8 / 1,8 | 1,6 / 1,6 / 1,6 |
| WebView2 3 | 34,9 / 35,4 / 34,3 | 25,4 / 25,6 / 25,5 |
| WebView2 4 | 7,4 / 7,2 / 7,2 | 7,6 / 7,6 / 7,7 |
| WebView2 5 | 2,8 / 2,8 / 2,8 | 2,8 / 2,8 / 2,8 |
| WebView2 6 | 2,9 / 2,8 / 2,9 | 3,0 / 3,0 / 3,0 |
| WebView2 7 (en büyüğü) | 96,8 / 95,3 / 89,1 | 61,4 / 63,7 / 62,6 |

Artışın çoğu en büyük süreçtedir: birinci kümeye göre +25 ile +35 MB. Onu WebView2 3 (+~9 MB) ve WebView2 1 (+~5 MB) izler. Öteki
süreçler değişmedi. Hangi sürecin hangi WebView2 türü olduğunu araç yazmaz. Bu kayıt da onu ölçmeden söylemez.

**Kümelerin karşılaştırması.** Açılış ortancaları birinci kümede 0,695–0,724 sn'dir, ikincide 0,757–0,769 sn; en kötüler 0,724
ve 0,769 sn. İkinci kümede tohumdan başka iki şey daha değişti: düğüm (sınama düğümü) ve kabuğun derlemesi (aynı kaynak). Kayıtlı
koşular bu üç değişikliği birbirinden ayırmaz. Kayıt dışı iki tanı koşusu, aynı yapılarla ve kayıtlı koşulardan hemen sonra,
şunu gösterir (tek koşu, kayda girmez). s01 (`--short`: birinci kümenin koşulu, ürün düğümü, 23:29Z; bölüm 6'daki s01 başka bir
çağrıdır: 21:04:30Z'de hiçbir şey başlatmadan duran sessiz kesinti çağrısı) açılışta 0,742 sn, bellekte
135,6 MB okudu. n01 (`--no-pictures`: uzun geçmiş, resimsiz, ürün düğümü, 23:30Z) açılışta 0,753 sn, bellekte 195,5 MB okudu.
Buna göre iki küme arasındaki açılış farkının (en kötülerde 45 ms) çoğu tohumdan gelmez: birinci kümenin koşulu bu yapılarla
ve bu saatte 0,742 sn okudu (birinci kümenin en kötüsü 0,724). Uzun geçmişli tohumla ürün düğümü n01'de 11 ms, sınama düğümüyle
kayıtlı en kötü (h02) 27 ms daha yüksektir. Tek koşuların bu farkları ölçüm gürültüsünden ayırmaya yetmediği de yazılır. Kayıtlı koşulardan önceki tanı koşuları
t01–t05 de kayda girmez; ham örnekleri karalama klasöründedir (oradaki klasör adları `d01`–`d05`'tir; bölüm 6'daki kesinti
koşuları d01–d05 başka koşulardır), örnekleyici özetleri `docs/m4-runs/desktop/<koşu>-cpu.json`'dadır. Üçü belleği okudu, aynı tohumla ve resimlerle, henüz commit'lenmemiş araçla: t03 214,2 MB
(tekerlek 1200 px'lik adımlarla döndü, satırlar atlandı; 20 resmin 4'ü çizildi), t04 220,4 MB (resim beklemesi görünürdeki
değil belgedeki satırlara bakıyordu; 20'nin 2'si çizildi), t05 178,1 MB (kayıtlı koşulardaki 250 px / 100 ms adımlar ve görünürdeki resimde
durma; 20'nin 20'si). Araç resimler çizilsin diye değiştirildi, bellek için değil; sayı geçmişin nasıl kaydırıldığıyla yaklaşık
35 MB oynadı ve kayıtlı en kötüden (185,4 MB) yüksek iki okuma bu eski araç sürümlerindendir. Kayıtlı koşuların aracıyla (`f0ea548a`) kayıtlı en kötüden
yüksek tek okuma resimsiz n01'dir (195,5 MB, aşağıda). Bellekte birinci kümenin koşulu bugün de aynı sayıyı verdi: s01 135,6 MB, birinci küme 135,4–137,8 MB. Uzun
geçmiş resimsiz de belleği ikinci kümenin aralığına taşıdı (n01 195,5 MB). Yirmi resmin payı bu koşularla ayrılamaz: tek bir
resimsiz koşu resimli üç koşunun en büyüğünden yüksektir.

## 7A. Satır 5: imzalı güncelleme turu (CI koşucusu)

2026-12-13'te yazıldı (kapanış denetiminin ikinci bölümü: satırın tek kanıtı süresi dolan bir CI günlüğüydü ve kayıtta bölümü
yoktu). Bu kayıt turu yeniden koşmadı; bölüm o günlüğü okur.

**İddia** (planın 1.3'ü, 5. satır): kullanıcı kapsamında kurulu sürüm N çalışırken sunucuda N+1 yayınlanır; uygulama onu
bulur, güncelleme imzasını ve paketin Authenticode imzasını doğrular, kurar ve N+1 olarak açılır; oturum ve yerel veri durur.
Kurulmaz ve bildirilir: bozulmuş paket; yanlış anahtarla imzalanmış paket; geçerli imzalı ama eski sürüm. İmza M4'te deneme
sertifikasıyladır (K3). Tek kullanımlık CI koşucusunda.

**Nasıl gösterilir.** `.github/workflows/desktop.yml`'ın "desktop install, signing and update round (windows)" işi; turu
`clients/apps/desktop/harness/update.ts` koşar (`node harness/main.ts updatereal`, adım "Signed update round"). İşin ne
yaptığı ve ne göstermediği `docs/operations.md` 17.8'dedir. Kanıt işin günlüğüdür ve GitHub'da süresi dolar; kayda giren
koşunun günlüğünden alıntı `docs/m4-runs/desktop/update-round-ci-324a463d.txt`'tedir: her durumun hüküm satırı ve koşulları
taşıyan satırlar, değiştirilmeden (koşucunun kimliği ve yeri, yollar, anahtar ve sertifika izleri alınmadı).

**Koşullar.**

| Kalem | Değer |
|---|---|
| Koşu | `Desktop` iş akışı, koşu 48467700267, `main`'e gönderim, commit `324a463d` (2026-12-10; iş 03:52:55–04:19:13Z, tur 04:03:10–04:19:07Z). İşin koştuğu son `main` koşusudur: `238bea2d`'ye kadarki sonraki gönderimlerde iş atlandı (`desktop-scope`) |
| Koşucu | GitHub'ın barındırdığı tek kullanımlık Windows koşucusu: görüntü `windows-2025-vs2026` 20261207.335.1, Windows Server 2025 Datacenter 10.0.26100; WebView2 158.0.4370.61 makine kapsamında (kullanıcı kapsamında yok); Rust 1.99.1 |
| Yükseltme | Düzenek yükseltilmiş (yüksek bütünlüklü) bir süreçte koştu (turun ilk satırı: "the harness runs elevated (high integrity)"); turun her adımı bu süreçten başlar, koşucunun kabuğu da yükseltilmiş çalışır (`docs/operations.md` 17.8; planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 5) |
| İmza | Yalnız o koşu için üretilip onunla yok olan bir imza kimliği (K3'ün deneme sertifikası; üretim anahtarı değil): yalnız o koşucuda güvenilen bir kök, altında iki kod imzalama sertifikası (koşunun imzalayanı ve "başka imzalayan"), Windows'un tuttuğu, dışa aktarılamayan bir güncelleme anahtarı (CNG, P-256, `CurrentUser\My`). Kabuğun derlemesi bir anahtara güvenir ve bir imzalayanı sabitler |
| Sürümler | A 0.0.65535 (depo sürümünün bir altı, yalnız koşucunun kopyasında), B 0.1.0; imzalı B'nin kurmadan denetimi geçti ("All desktop MSI checks passed.") |
| Düğüm | Ürün düğümü `yanki.exe` (sunucu toplayıcısı, 4 yığın), 127.0.0.1 üzerinde http (`docs/operations.md` 17.8) |

**Sonuç: tur geçti** ("passed in 921.7 s"). Her durum sert denetimdir: biri düşseydi iş kırmızı olur, tur orada dururdu
(`docs/operations.md` 17.8). Satırın cümleleri durum durum:

| Durum (günlükteki adı) | Satırın neresi | Günlüğün dediği |
|---|---|---|
| `installed` | N kullanıcı kapsamında kurulu | `msiexec` 0, 0.0.65535 bu kullanıcıya kuruldu |
| `signedin` | N çalışırken oturum açık | Oturum 200, o kullanıcı olarak; uygulamanın veritabanı 1; işaret yazıldı |
| `published` | N+1 sunucuda yayınlanır | Bildirim ürünün komutuyla, koşunun dışa aktarılamayan anahtarıyla imzalandı (0); yayın 0 |
| `positive` | Bulur, doğrular, kurar, N+1 olarak açılır | Oturumu açık A'da 0.1.0 devredildi (indirme yolu `devtools`); A'yı kurucu kapattı (süreç 0 koduyla); kurucu 0.1.0'ı devirden 2.635 ms sonra `--after-update` ile tepside başlattı, kurulum türü `user`, kurulu dosya 0.1.0; sabitlenen köken ve WebView2 profili yerinde; 10 sn sonra tek `yanki-desktop.exe`. Doğrulama ayrı bir satır yazmaz: kabuk imzaları doğruladıktan sonra devreder (`docs/operations.md` 17.8); aşağıdaki retler doğrulamanın işlediğini gösterir |
| `sessionkept` | Oturum durur | B, oturumu açan kullanıcının çereziyle oturumunu sordu: 200; o andan beri oturum açma sayfası ya da oturum açma isteği 0 |
| `localdatakept` | Yerel veri durur | IndexedDB'de ve localStorage'da işaret yerinde; uygulamanın veritabanı önce 1, şimdi 1; oturum 200, aynı kullanıcı, aynı oturum; sürüm 0.1.0 |
| `changedpackage` | Bozulmuş paket kurulmaz | `update.refused`, adım `package`, neden `sha256`; devredilmedi |
| `unknownkey` | Yanlış anahtarla imzalanmış (bildirim) kurulmaz | `update.refused`, adım `manifest`, neden `unknown key`; devredilmedi |
| `othersigner` | (Satırın listesinden fazlası) güvenilir ama sabitlenmemiş imzalayanla imzalanmış paket | `update.refused`, adım `package`, neden `signer`; devredilmedi |
| `olderversion` | Geçerli imzalı ama eski sürüm kurulmaz | `update.current (offered 0.0.65535)`; paket isteği 0; devredilmedi |
| `installrefused` | (Satırın dışında) kurucunun reddi | Kurucu 1625 ile bitti; uygulama açık; durum "failed" |
| `failingpackage`, `installfailed` | (Satırın dışında) kabuk kapandıktan sonra kurulum hatası | A geri geldi (0.0.65535, `--after-update`, tepside); durum "failed", bir deneme daha sunuldu, yeniden devredilmedi; Windows Installer'ın kaydı `YankiCiFailLate`, 1603; kurulu dosya 0.0.65535 |
| `machineclose` | (Satırın dışında: makine kapsamı) dışarıdan güncelleme | `msiexec` 0, kurulu dosya 0.1.0; A kurucunun kapatma isteğiyle bitti, Yeniden Başlatma Yöneticisi 0.1.0'ı yeniden başlattı |
| `uninstalled`, `clean-up` | — | Kaldırma 0; paketin kurulu ürünü kalmadı, `yanki-desktop.exe` 0 |

**"Bildirilir."** **Liderin kararı** (2026-12-10; planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 4): M4'te
"bildirilir", kabuğun kendi günlük satırıdır (`update.refused`, adım ve neden; `docs/operations.md` 15.7, "Bir masaüstü neden
güncellenmedi"), onu BT okur; kişi bir şey görmez, sunucuya haber gitmez (masaüstü M4'te sunucuya bir şey bildirmez). Bu
koşunun günlüğü üç reddi `update.refused` satırıyla gösterir. Eski sürümü kendi ret satırıyla göstermez: `update.current`
yazar, yani işletim belgesinin "kurulacak bir şey yok" dediği, olağan bir bakışla aynı satırı. Kararın eski sürüme kendi
nedeniyle "reddedildi" yazdıran yarısı `m4-audit2-code`'un işidir; bu koşuda yoktu. *(2026-12-13: o paket birleşti.
`9869590c` üzerindeki koşu, 49103798548, eski sürümü kendi ret satırıyla gösterir: `update.refused at manifest: older than the
running version (offered 0.0.65535, running 0.1.0)`, paket isteği 0, devredilmedi; öbür durumların hepsi yine geçti. Alıntısı
`docs/m4-runs/desktop/update-round-ci-9869590c.txt`. Yukarıdaki tablo 324a463d koşusunundur ve olduğu gibi durur.)*

*(2026-12-14, kapanış denetiminin üçüncü bölümünden: sonraki iki tur. `324a463d` ve `9869590c` kabuğun iki sonraki
değişikliğinden öncedir: `m4-resolver-fallback` (her varsayılan açılış ilk gezinmeyi izler, gerekirse web görünümünü yeniden
kurar) ve `m4-desktop-quit` (her açılış tek örnek kilidini okur ve devre ondan karar verir; kurucunun `--after-update` ile
başlattığı açılış da). `a2c7141f`'in turu (koşu 49141752559; geri çekilmeli kod) yeşildi; bunu yalnız planın "CI ve masaüstü
iş akışı, `a2c7141f`" girdisi yazar, günlüğünden alıntı alınmadı. **`357ff52a`'nın turu** (koşu 49164024954, `main`'e
gönderim, 2026-12-13, iş 21:08:12–21:30:28Z; geri çekilmeli ve çıkış düzeltmeli kodda turun ilk koşusu) geçti ("passed in
811.3 s"): bu tablonun bütün durumları ve eski sürümün kendi ret satırı (`older than the running version`) yine geçti,
düzenek yine yükseltilmiş bir süreçte koştu; alıntısı `docs/m4-runs/desktop/update-round-ci-357ff52a.txt` (`9869590c`'ninkiyle aynı
seçim: iki paket sürümü, yükseltme satırı ve turun her hüküm satırı, değiştirilmeden; koşucunun adı ve yeri, yollar, anahtar ve
sertifika izleri alınmadı). Aynı koşunun "desktop shell
and installer (windows)" işinde kabuğun `quit` senaryosu geçti (10,3 sn; günlükten okundu, alıntısı alınmadı): senaryo
çalışan kabuk yokken `--quit`'in 0'ını, çalışan kabuğa devri ve bir açılışla eşzamanlı `--quit`'i sınar. 5 koduyla biten bir
`--quit` hiçbir koşuda yoktur (yalnız kilidin durumunun birim testi), ve düzeltme 8 sn ile 4 kodunun görüldüğü laboratuvar
istemcisinde koşulmadı (16.2).)*

**Adlı sınırlar** (`docs/operations.md` 17.8, "Gösterilmeyenler"; planın "Kapanış denetimi, ikinci bölüm" girdisi, karar 5):
- Her durum yükseltilmiş bir süreçte koştu (koşucunun hesabı yöneticidir). Standart (yönetici olmayan) bir hesabın yükseltme
  istemi olmadan kullanıcı kapsamlı güncellemesi gösterilmedi; K2b'nin listesine girer. Yükseltmenin bu yolda önemsiz olduğu
  varsayılamaz: turun ilk gerçek koşusu WebView2'nin ortam değişkeniyle açılması beklenen kapıyı kapalı buldu ve belgelenmiş
  olası neden yükseltmedir (tek açıklama değildir; `docs/operations.md` 17.8, `signedin`). *(2026-12-14, kapanış denetiminin
  üçüncü bölümünden: K2b'nin üç turu bunu gösteremedi; laboratuvarın istemcisi sunucu Windows'udur ve Windows Installer
  varsayılanı standart kullanıcının kullanıcı kapsamlı kurulumunu 1625 ile reddeder (13.3, 14.3, 16.3). Sahip o ilkenin bir
  koşu süresince değiştirilmesine yanıt vermedi; liderin kararıyla bu, M4'ün kapanışında 5. satırın **adlı sapmasıdır**
  (planın "`m4-lab-desktop3` birleşti" girdisi, karar 4; en üstteki 2026-12-14 bloğu): koşucuda yalnız yönetici hesabıyla
  yükseltilmiş süreçte gösterildi, istemci Windows'unda ya da ilke değişikliğine izinle ilk fırsatta gösterilir.)*
- İmza o koşunun deneme kimliğiyledir; üretim anahtarı ve onun donanım modülünde (akıllı kart, HSM) durup PIN sorması
  gösterilmedi (koşucudaki anahtar Windows'un yazılım anahtar deposundadır).
- Tek bir koşucu görüntüsü: Windows sürümü ve WebView2 çalışma zamanı GitHub'ın görüntüsününkidir.
- Düğüm 127.0.0.1 üzerinde http'dir: özel CA'lı https düğüm, kurumsal proxy, PAC ve WPAD gösterilmedi; indirme `devtools`
  yolundan yapıldı, ikinci yol (WinHTTP) bu turda kullanılmadı. 1618 (başka bir kurulum sürerken) gösterilmedi.
- Laboratuvar ayağı (gerçek bir istemci makinesi, K2b) yapılmadı; sahibin yanıtını bekliyor. *(2026-12-14: K2b
  2026-12-13'te yanıtlandı ve üç masaüstü turu koştu (13, 14, 16). 5. satıra eklediklerini 13.3, 14.3 ve 16.3 yazar:
  Authenticode'un gerçek bir makinenin deposunda geçerli okunması, eski sürümün ve başka imzalayanın gerçek bir düğümle reddi,
  kabuğun turunun devire kadar yürümesi ve beş saniyelik izlemenin gerçek bir 1625'i yakalaması (16.3'ün yedek ayağı
  yükseltilmiş bir kurulumdur ve yalnız 6. satıra sayılır). Standart
  kullanıcının ayağı yukarıdaki ilk maddenin notundaki adlı sapmadır.)*
- Bu kayıt bir koşuyu anar; günlüğün kendisi GitHub'da süresi dolunca gider, alıntı depoda kalır.

## 8. Kayıtlı koşuların sırası

Sıra şudur: önce yapı ve "önce" ölçümünün aracı, sonra okumalar, göç, okumalar, satır 8 ve masaüstü satırları. Süreler ve disk
kullanımı tahmindir. Küçük ölçekteki tanı ve M3'ün kaydı bunlara dayanır.

| Adım | Komut | Süre | Disk |
|---|---|---|---|
| 1 | Pilotun bittiğini ve durduğunu denetlemek; `machine-reserved.flag` (liderin) | — | — |
| 2 | `dotnet build server/Yanki.slnx -c Release -m:1 -p:NodeReuse=false` (main) ve bölüm 4.2'deki M3 aracı | ~10 dk | ~1 GB (sistem diski) |
| 3 | `m3pair`'in örneğini başlatmak, oturumların süresini okumak, gerekirse `yanki-seed sessions` | ~2 dk | — |
| 4 | `reads` (önce, M3 yapısı) | ~2 dk | ~6.600 mesaj |
| 5 | Yedek kararı (liderin), sonra `migration` | ~1–10 dk | Günlükte geçici büyüme (rapor yazar) |
| 6 | `reads` (sonra) | ~3 dk | ~7.600 mesaj, 10.000 ek satırı |
| 7 | **Sabit adım** (liderin başlattığı): arama dizinlerini biçim 5'e yeniden kurmak, M4'ün yapısıyla `& $c search up --name m3pair --root <küme klasörü> --count 2` (süreçler biçim 4 dizini reddeder, SQL'den yeniden kurar; `up` ikisi de hazır olana kadar bekler). İlk yük koşusundan önce | ~30–45 dk | Dizin başına ~1 kez dizin boyutu |
| 8 | `load --name m3pair --root <küme klasörü> --files --search` × 4 (`--min-free-gb` verilmez; ilki kayıt dışı; üç geçerli gerekir, en çok sekiz) | Koşu başına ~25 dk | Koşu başına ~38 GB geçici, en çok ~40 GB (silinir; ≥ ~81 GB boş), veritabanına koşu başına ~0,93M mesaj |
| 9 | Masaüstü `measure.ts --recorded` | ~5 dk | — |
| 10 | `cut-desktop` × 5, `cut-web` × 5, sessiz birer | Koşu başına ~3–5 dk | Koşu başına ~0,2 GB geçici |

## 9. Laboratuvar: devreden beş denetim (K2a)

`docs/m4-plan.md` çıkış kriterinin 11. satırı ve K2a: M3'ten devreden beş denetim, sahibin açtığı laboratuvar penceresinde
(2026-12-08, 07:36–08:05 UTC), laboratuvarın var olan sınama düğümünde koşuldu. Ham günlükler ve yardımcı betikler
laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir; bu bölüm onların özetidir. Laboratuvar iş
bitince bulunduğu gibi bırakıldı (laboratuvarın kendi "kalan yok" denetimi ve paketin durum denetimi, ikisi de temiz).

### 9.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` d0b2d18; `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish` (yayın `Build-Msi.ps1`'in yaptığı `dotnet publish`'tir: aynı argümanlar, ek olarak `-p:Version` ve `-m:1`), MSI 0.1.0 ve yükseltme alt adımı için 0.1.1; derleme bu makinede işlemci 0-23'te |
| Düğüm | Tek sanal makine: Windows Server 2025 Datacenter (değerlendirme), etki alanı üyesi, 2 sanal işlemci, 4 GB bellek, tek disk (C:); aynı makinede başka bir projenin IIS sitesi çalışıyor (dokunulmadı, iş boyunca çalışır kaldı) |
| SQL | Ayrı sanal makinede SQL Server 2022 Developer (16.0.1000.6), yalnız Windows kimlik doğrulaması; veritabanı yalnız bu iş için açıldı ve sonunda kaldırıldı |
| Dizin | Tek forest; etki alanının kökünde bu iş için açılan tek bir birim, içinde üç deneme kullanıcısı ve bir grup (sonunda kaldırıldı); kaynağın arama tabanı bu birimdi |
| İstemci | Bu makinenin kurulu Edge'i (158.0.4370.45), başsız, her bağlam için atılan profil, laboratuvar anahtarı üzerinden; düğüm adı tarayıcının kendi çözümleyici anahtarıyla düğümün adresine eşlendi, sertifika yalnız deneme bağlamınca kabul edildi |
| Sapma: hizmet hesabı | LocalSystem (kılavuz laboratuvar için izin verir). gMSA, SPN'i ve anahtar halkasının `SID=` tanımlayıcısı gösterilmedi; anahtar halkası `LOCAL=machine` |
| Sapma: şifreli birim | Yok. Veri klasörü `C:\YankiData` (kılavuzun `D:\YankiData`'sının yerine; düğümün ikinci diski yok), BitLocker yok |
| Sapma: SQL Server | 2022 (kılavuz 2025 önerir); SQL sunucusunun sertifikası düğümün güvendiği bir CA'dan değil: bağlantı dizesine `TrustServerCertificate=true` eklendi (9.2) |
| Sapma: sertifika | Düğümün kendi DNS adı için kendinden imzalı, iki günlük, yalnız `LocalMachine\My`'de; istemciler onu kendi süreçleri için sabitledi. `New-SelfSignedCertificate` aynı sertifikanın bir kopyasını `LocalMachine\CA`'ya (ara CA deposu) da koydu: hemen silindi (9.2) |
| Sapma: ölçek | Tek düğüm, tek forest; dosya payı yok (dosyalar kapalı), tarayıcı kanıtı alınmadı (sonraki paket) |

### 9.2 Denetim 1: kurulum

**(a) Deponun kurulum sınaması** (`deploy\windows\Test-YankiInstall.ps1`, betik yolu, MSI yolu ve yükseltme alt adımı
0.1.0 → 0.1.1, sınama düğümünde yükseltilmiş oturumda): **bütün denetimler geçti** (`Install smoke PASSED`, 0 başarısız).
M3'te eklenip bir sanal makinede hiç koşmamış olanlar ilk kez geçti: iki yolda gecikmeli otomatik başlatma, 5/10/30 sn
kurtarma ve hata bayrağı (`FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE`); `Stop-Service` 0 ile bitti ve 15 sn sonra hâlâ
durmuştu (iki yolda); arıza tatbikatında SCM 1067'yi kaydetti, hizmet yeni bir süreçte yeniden çalıştı, düğüm logu tatbikatı
adlandırdı (3853, 3851), yeniden başlayan düğümün istenen durdurması 0 ile bitti; indeks klasörünün ACL'i korumalı ve
`BUILTIN\Users`'sız; `msalruntime.dll` kurulmadı; `LICENSE.txt` ve `THIRD-PARTY-NOTICES.md` kuruldu. Ardından
`msi\Test-Msi.ps1 -RehearseService` (`main`'in ilk CI koşusunda MSI işi koşmaz: yalnız etiket ve elle tetikleme) aynı düğümde
geçti (0 başarısız; tablo denetimleri, gerçek kurulum, bayrak, temiz durdurma, tatbikatla yeniden başlatma, `msiexec /x`).

**(b) Kılavuzun yolu** (`docs/pilot.md` 2–3.5, yönetici gibi, sırayla). Komutların sonuçları:

| Adım | Sonuç |
|---|---|
| 2, `Test-YankiPrerequisites.ps1` (kılavuzdaki bağlantı dizesiyle) | `Sql` **Fail**: SQL sunucusunun sertifikası güvenilen bir CA'dan değil. `TrustServerCertificate=true` ile yine **Fail**: veritabanı henüz yok (kılavuza göre onu `yanki migrate` kurar), betik bunu bağlanamama sayıyordu. Betik düzeltildi (9.7); düzeltmeden sonra 15 denetim, 0 Fail: `ServiceAccount` Warn (LocalSystem), `Sql` Warn (SQL Server 2022, "Yankı 2025'i hedefler"; veritabanının henüz olmadığı ve `migrate`'in kuracağı yazılır), `Certificate` Warn (30 günden kısa). Betik şifreli birimi denetlemez: eksikliği hiçbir satırda görünmedi |
| 3.2, `Install-Yanki.ps1 -WhatIf` | Beklenen adımlar; değişiklik yok. Gürültü: başta 12 satır "Set Alias" (`CimCmdlets` modülünün yüklenmesi) ve sonda "Install complete." (kuru çalıştırmada da) |
| 3.2, aynı komut gerçekten | 10 sn; `migrate` veritabanını kurup 7 göçü uyguladı, hizmet kaydedildi, güvenlik duvarı kuralı (8443, Domain), hizmet başladı, `doctor`, "Install complete." **Ama hizmetin kimliği veritabanına giremiyordu**: kılavuzun hizmet hesabına verdiği roller ancak veritabanı varken verilebilir, veritabanını ise bu komut kurar ve hemen ardından hizmeti başlatır. Düğüm logunda `Login failed for user '<etki alanı>\<düğüm>$'`, `/readyz` 503 (`sql`: "SQL Server did not answer within 2 s; if the database has not been created yet, run 'yanki migrate'"); `doctor`'ın `sql` satırı OK, çünkü `doctor` yöneticinin kimliğiyle bağlanır |
| SQL izinleri (pilot.md 2, operations.md 4.1) | Kurulumdan sonra düğümün makine hesabına veritabanında yalnız `db_datareader` + `db_datawriter`; `Restart-Service` 31 sn (30 sn boşaltma), `/readyz` 200. Belgenin rolleri yeterli çıktı: sonraki bütün denetimler bu rollerle koştu |
| 3.4, `appsettings.Local.json` (kılavuzdaki metin) | `config validate` çıkış 0 (`LossAuditEnabled true`, `ProtectionDescriptor LOCAL=machine` görünür); yeniden başlatmadan sonra 3805 satırı ("The loss audit is on") logda |
| 3.5 adım 1, `yanki identity-source add --file` (operations.md 11.3) | Çıkış 0, 449 ms; arama tabanı deneme birimi, yönetici grubu deneme grubu, taşıma `ldaps`, ek olarak `userFilter` üçüncü deneme kullanıcısını kapsam dışında tuttu (denetim 4) |
| 3.5 adım 2 | Yönetici grubundaki deneme kullanıcısı LDAP formuyla girdi (200), oturumu `isOrgAdmin=true`, admin ucu 200 |
| 3.5 adım 3, `doctor` | 18 denetim, **1 Error, 2 Warning**: `files-scanner` Error ("No valid scanner proof on this node … Run 'yanki doctor --prove-scanner'"), `files-share` Warning (pay yazılmamış: dosyalar kapalı), `certificate` Warning (süre). `keyring` OK (DPAPI-NG), `ad` OK, `oidc` OK ("not verified against a real ADFS"), `sql` OK |
| 3.5 adım 3, `/readyz` ve `sc.exe qfailureflag Yanki` | 200; `FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE` |

Kılavuzun yazıldığı gibi çalışmayan, belirsiz kalan ya da söylemediği yerler (bu denetimin asıl ürünü):

1. **M4 yapısıyla `doctor` dosyalar kapalıyken de Error verir** (`files-scanner`, kanıt yok). Kılavuz (M3 için yazıldı)
   "Error satırı olmamalı" der ve dosyalardan söz etmez. Satırı temizleyen adım `docs/operations.md` 14.2'dir (her
   `worker` düğümünde `doctor --prove-scanner`); laboratuvarda gerçek tarayıcıyla ilgili her şey sonraki pakete kaldığı için
   koşulmadı. `pilot.md` 3.5'e bu durum yazıldı; pilotun dosyalı mı dosyasız mı koşacağı ve dosyasızsa ne yapılacağı
   liderin kararıdır.
2. **Hizmet hesabının veritabanı kullanıcısının zamanı** (yukarıda): kılavuz sırası, hizmetin ilk açılışını veritabanına
   giremeden yapar ve kurulum "complete" der. `pilot.md` 3.2'ye kullanıcının kurulumdan hemen sonra eklenip hizmetin yeniden
   başlatılacağı yazıldı.
3. **SQL sunucusunun sertifikası** güvenilmeyen bir CA'dansa kılavuzun bağlantı dizesi (`Encrypt=true`) bağlanamaz.
   `pilot.md` 2'ye yazıldı.
4. `Test-YankiPrerequisites.ps1` yeni kurulumda (veritabanı yokken) `Sql`'i Fail sayıyordu: düzeltildi (9.7).
5. Kılavuzun `Invoke-WebRequest https://…/readyz` satırı kendinden imzalı sertifikada çalışmaz (beklenen; laboratuvarda
   sertifika sabitlenerek okundu).

### 9.3 Denetim 2: hizmet arızadan sonra geri gelir, istenen durdurma yeniden başlatılmaz

Kurulu hizmette (kılavuzun yolu, bütün roller, gerçek SQL ve dizin kaynağıyla) `deploy\windows\Invoke-YankiFaultDrill.ps1`
iki kez koşuldu; ayrıca tam açılmış hizmet bir kez `Stop-Service` ile durduruldu.

- Arıza: tatbikat 10 sn sonra düğümü düşürdü; SCM 1067'yi kaydetti, kurtarma eylemi hizmeti 5 sn sonra yeni bir süreçte
  başlattı; düğüm logu ve Uygulama günlüğü tatbikatı adlandırdı. Gerçek satırlar (`docs/pilot.md` 3.6 ve
  `docs/operations.md` 12.5'e "şuna benzer"in yerine yazıldı):
  - Sistem günlüğü, Service Control Manager, **7023**: *"The Yanki service terminated with the following error: The process
    terminated unexpectedly."* ve aynı saniyede **7031**: *"The Yanki service terminated unexpectedly. It has done this 1
    time(s). The following corrective action will be taken in 5000 milliseconds: Restart the service."*
  - Düğüm logu **3851** (Fatal): `The host stops because "FaultDrillService" failed; the process ends with exit code 4 so
    that the service manager restarts it.`; önce 3852 (açılışta) ve 3853 (tatbikat düşürüyor).
  - Uygulama günlüğünde (kaynak `Yanki`) aynı metin, ama **olay numarası 3851 değil** (bu düğümde 62525; 3852'nin satırı
    154, 3853'ünkü 10081): Uygulama günlüğünün olay numarası düğümün olay numarası değildir.
- Tam açılmış hizmetin istenen durdurması: 30 sn (boşaltma) sonra durdu, çıkış kodu 0, 20 sn sonra hâlâ durmuş, yeni
  olay yalnız 7036 ("entered the stopped state"). Kurulum sınaması ve MSI provası da bunu iki yolda gösterdi (9.2).
- **Görülen kusur (lidere bildirildi):** iki tatbikat koşusunda da betiğin "yeniden başlayan düğümü durdur" adımı düğümün
  açılışının ilk saniyesine denk geldi. Açılırken istenen durdurma düğümü **hata koduyla** bitirdi: Kestrel bağlanırken
  iptal edildi ("Hosting failed to start … TaskCanceledException"), bir arka plan hizmeti (`SessionEndPoller`) "failed"
  sayıldı, süreç 4 ile çıktı, SCM 7023 + 7031 yazdı ve hizmeti 10 sn (ikinci koşuda 30 sn) sonra yeniden başlattı.
  Tatbikatın `CleanStopExitCode` değeri iki koşuda da 1067'ydi. Kurulum sınamasında ve MSI provasında (yalnız http,
  SQL'siz ya da küçük yapılandırma) aynı adım geçti; burada düğümün açılışı daha uzundu. Yani "istenen durdurma 0 ile
  biter" tam açılmış düğüm için gösterildi, açılmakta olan düğüm için tutmadı.

### 9.4 Denetim 3: yedek ve geri yükleme

Sıra `docs/pilot.md` 8 ve `docs/operations.md` 7 (ve 13.4'ün veritabanı kısmı). İçerik gerçek tarayıcıdan, ürünün kendi
yolundan yazıldı (denetim 4'ün iki deneme kullanıcısı, bir doğrudan sohbet).

| Adım | Sonuç |
|---|---|
| Yedekten önce | 3 mesaj (yönetici iki, kullanıcı bir), arama üçünü de buluyor |
| `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM, INIT` (örneğin varsayılan yedek klasörüne tek dosya) | 480 ms; 7,4 MB, sıkıştırılmış 0,63 MB; `RESTORE VERIFYONLY … WITH CHECKSUM` geçti |
| Yedekten sonra | 1 mesaj daha (4); arama onu da buluyor |
| 1. `Stop-Service Yanki` | 30 sn (boşaltma), çıkış kodu 0 |
| 2. `RESTORE DATABASE … WITH REPLACE, RECOVERY` (yalnız bizim veritabanımız; önce `SINGLE_USER WITH ROLLBACK IMMEDIATE`, sonra `MULTI_USER`) | 753 ms; mesaj sayısı 4 → 3 |
| 3. Pay | Dosya payı yok (sonraki paket): 13.4'ün payla ilgili sırası gösterilmedi |
| 4. İndeks klasörünün içini silmek | 6 girdi (9,6 KB) silindi; klasörün korumalı ACL'i kaldı |
| 5. `Start-Service`, `doctor` | `/readyz` 200 3 sn sonra; düğüm logunda yeni bir kuşağa yeniden kurma (3603 → 3605, 3 belge, 0,48 sn); `doctor` 1 Error (`files-scanner`, 9.2), 3 Warning (o an `search-retention`: arama düğümü henüz sorgu almıyordu; 20 sn sonra `yanki search status` "ready") |
| Sonra, gerçek tarayıcıda | Oturum açma aynı makinede çalıştı (anahtar halkası `LOCAL=machine`); geçmiş 3 mesaj: yedekten öncekilerin hepsi var, sonraki yok; arama yedekten önceki sözcüğü buldu (1 sonuç), sonrakini bulmadı (0) |

Gösterilemeyen: log yedeği zinciri (`NORECOVERY` + log) koşulmadı, tek tam yedek geri yüklendi; payın yedek sırasındaki
yeri ve dosyalı mesajların geri yüklemeden sonraki hâli dosya payı olmadan gösterilemez (sonraki paket).

### 9.5 Denetim 4: gerçek dizinle oturum açma

**(a) API, `deploy\lab\Test-YankiSignIn.ps1`** (sınama düğümünün içinden; Negotiate açık bir deneme hesabıyla, M1'deki
gibi): **9 geçti, 0 başarısız**. `negotiate-sign-in` 200; `session-auth-method` admin listesinde `kerberos`; `ntlm-refused`
adresle giriş 403 `sign_in_refused`, bu isteğin audit satırı `ntlm_not_allowed`; `ldap-sign-in` 200; `non-admin-forbidden`
403; `sign-out` 204 ve token sonra 401; `revoke-one-node` 3/3, iptalden kapanışa ortanca 5,6 ms, en çok 13,6 ms (sınır
1000). `kerberos-ticket` açık kimlik bilgisiyle beklendiği gibi atlandı (kanıt oturumun yöntemi ve audit). İki düğümlü
iptal koşulmadı (tek düğüm).

**Arama kapsamı dışındaki kullanıcı reddedilir.** Birimin dışında hesap açılmadığı ve başka bir hesabın parolası
kullanılmadığı için kapsam dışı kullanıcı, birimdeki üçüncü deneme kullanıcısıdır ve kaynağın `userFilter`'ı onu dışarıda
tutar (adlı sapma: arama tabanının dışında değil, kaynağın kapsamının dışında; oturum açmanın dizinde bulamama yolu
aynıdır). Doğru parolayla LDAP formu 401 `sign_in_failed` (yanlış parolanın gövdesiyle aynı; audit `invalid_credentials`);
açık kimlik bilgisiyle Negotiate 403 `sign_in_refused` (audit `unknown_user`, yöntem `kerberos`). Düğüm o an yalnız iki kullanıcıyı
tanıyordu.

**(b) Gerçek tarayıcıda LDAP formu** (`clients/apps/web/e2e/lab-signin.md` bölüm 3 ve "Her yöntemden sonra"). Tarayıcı bu
makinenin kurulu Edge'i (başsız), istemci yine bu makine; Windows girişi bu tarayıcıdan denenmedi (Negotiate isteği
tarayıcıda kesildi, bu makinenin kimliğiyle hiçbir el sıkışma olmadı). Görülenler:

- Form doğru parolayla açıldı: sohbet listesi sayfayı açmaktan 0,3–1,4 sn sonra görünür (yedi giriş).
- Yanlış parola, bilinmeyen kullanıcı, kapsam dışı kullanıcı ve (denetim 5'ten sonra) devre dışı hesap: dördünde de aynı
  ileti, "Kullanıcı adı ya da parola yanlış.".
- Aynı ada dört yanlış denemeden sonra "Çok fazla deneme yapıldı. 899 saniye sonra yeniden deneyin." (bilinmeyen bir adla;
  gerçek bir deneme hesabına tek yanlış deneme yapıldı, `badPwdCount` okunmadı).
- `DOMAIN\ad` biçimi için istek gitmedi; parola alanı `type="password"`, `autocomplete="current-password"`; adreste parola yok.
- Yöneticinin bağlamında başlatılan doğrudan sohbetin ilk mesajı kullanıcının bağlamında göründü (Enter'dan, sohbeti
  açmak dahil 954 ms); kullanıcının yanıtı yöneticinin açık sohbetine canlı geldi (106 ms).
- Hesap menüsünden "Oturumu kapat": giriş sayfası "Oturum kapatıldı." der, oturum ucu sonra 401.

**(c) Gösterilemeyenler (denenmedi):** tarayıcıdan sessiz Windows girişi (etki alanı üyesi ikinci bir makinede bir kişinin
oturumu ister: K2b'nin istemci makineleri); OIDC (laboratuvarda ADFS yok, adlı istisna).

### 9.6 Denetim 5: admin panelinden dizin eşitlemesi

Önce kaynağın `userFilter`'ı admin API'siyle kaldırıldı ve bir eşitleme üçüncü kullanıcıyı açtı (`created 1`). Sonra gerçek
tarayıcıda: üçüncü kullanıcı bir bağlamda oturum açtı; yönetici grubundaki kullanıcı öbür bağlamda **Yönetim → Kimlik
kaynakları**'nı açtı. Hemen önce dizinde üç değişiklik yapıldı (dördüncü hesap yok): bir kullanıcının görünen adı
değiştirildi, aynı kullanıcı yönetici grubuna eklendi, üçüncü kullanıcı devre dışı bırakıldı.

| Panelde | Görülen |
|---|---|
| "Şimdi eşitle" | Bant: "… için eşitleme istendi (iş …); … Durumu Arka plan işleri ekranındadır." |
| Arka plan işleri | En yeni `ad-sync` satırı "Başarılı", deneme 1 / 3 |
| Denetim kaydı (`directory.sync`) | `"status":"succeeded"`, `"seen":3`, `"updated":2`, `"disabled":1`, `"adminMembers":2` (önceki eşitlemede 1), `"errorCount":0`, süre 25 ms |
| Oturumlar ekranının kullanıcı araması | Yeni görünen ad |
| Devre dışı kullanıcının açık sayfası | Düğmeden 9,1 sn sonra giriş sayfası, "Oturumunuz kapatıldı. Devam etmek için yeniden giriş yapın." (iş, işçinin 10 sn'lik yoklamasıyla 8 sn sonra koştu; rapordan sayfanın dönüşüne 0,6 sn) |
| Gruba eklenen kullanıcı | Yeniden girişte `isOrgAdmin=true`, Yönetim bağlantısı görünür |

### 9.7 Laboratuvarın düzelttiği belge ve betikler

- `deploy/windows/Test-YankiPrerequisites.ps1`: veritabanı henüz yokken (SQL 4060) `Sql`'i Fail sayıyordu; şimdi sunucuyu
  `master` üzerinden denetler ve veritabanını `migrate`'in kuracağını yazar. Düzeltme sınama düğümünde koşuldu: önce Fail,
  sonra Warn (yalnız SQL Server 2022 için).
  SQL Server 4060'ı veritabanı var ama hesabın orada kullanıcısı yokken de verir; bu yüzden betik sonradan `master`'da
  `DB_ID` ile bakar: veritabanı yoksa yukarıdaki satır, varsa **Fail** (hesap onu açamıyor). Bu ikinci hâl laboratuvarda
  değil, geliştirme makinesinin LocalDB'sinde (çevrimdışı bırakılmış bir deneme veritabanıyla, 4060) görüldü.
- `deploy/windows/Test-YankiInstall.ps1`'in başlığı: M3 denetimlerinin bir sanal makinede koştuğu yazıldı.
- `docs/pilot.md` (0, A2; 2; 3.2; 3.5; 3.6), `docs/operations.md` (4.1 "Kabul testi" ve "Bilinen açıklar", 10, 11.2, 12.5),
  `clients/apps/web/e2e/lab-signin.md` (bölüm 3 ve iptalden sonraki ileti).

## 10. Laboratuvar: pay (SMB'siz, yerel klasör) ve gerçek tarayıcı

`docs/m4-plan.md` çıkış kriterinin 3. satırı (gerçek tarayıcı bir kez, K8) ve 10. satırının laboratuvar yarısı (payın
denetimleri ve kesintisi) için yapılan deneme, aynı gün aynı sınama düğümünde (2026-12-08, 08:27–09:38 UTC), bölüm 9'daki
kurulumun aynısıyla (kılavuzun betik yolu, bütün roller, LocalSystem, HTTPS 8443) ve bu kez dosyalarla. **İkisi de bu
denemeyle kapanmaz.** Kriter 10'un laboratuvar yarısı açık kalır: pay bir SMB payı değil düğümün yerel klasörüydü (10.1),
UNC, SMB, makine hesabının pay erişimi ve paylaşım izni hiç sınanmadı, kesinti de yerel bir NTFS klasörüne eklenen Deny
girdisiydi, bir dosya sunucusunun ya da payın gitmesi değil; yalnız pay kısmı, dosya sunucusu rolü zaten olan bir sunucuda
yeniden koşulmalıdır. Kriter 3 bu Defender sürümüyle geçerli bir kanıt alınamadığı için gösterilemedi (10.3 b; kanıtın
kuralı liderin kararını bekler, 10.5). Ham günlükler ve yardımcı betikler
laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir; bu bölüm onların özetidir. Standart
antivirüs sınama metni yalnız sınama düğümünün içinde, bir sürecin belleğinde bayt olarak kuruldu; geliştirme makinesinde
kurulmadı, yazılmadı, gönderilmedi.

### 10.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` 7380ba0; `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish`; derleme bu makinede işlemci 0-23'te |
| Düğüm, SQL, dizin | Bölüm 9.1'deki gibi (tek düğüm, 2 sanal işlemci, 4 GB; SQL Server 2022; tek forest, deneme birimi, üç deneme kullanıcısı, bir grup). Kaynağın kullanıcı süzgeci yok: üç kullanıcı da kapsamda |
| İstemci | Bu makinenin kurulu Edge'i (158.0.4370.45), başsız, bağlam başına atılan profil, laboratuvarın iç anahtarı üzerinden; düğüm adı tarayıcının kendi çözümleyici anahtarıyla eşlendi, sertifika yalnız deneme bağlamınca kabul edildi. Bu makinede pilot sürüyordu (işlemci 24-31) |
| Defender (düğüm) | Sunucunun Defender'ı: platform 4.18.26100.4, motor 1.1.26100.4, imzalar 1.463.660.0 (önceki gece). Platformun ve motorun en güncel sürüm olup olmadığı bakılmadı (imzalardan ayrı güncellenirler); M4'ün ön çalışması geliştirme makinesinde aynı platform ve motor sürümünü kaydetmişti; `AMRunningMode Normal`, gerçek zamanlı koruma, erişimde koruma, IOAV ve davranış izleme açık; kurcalama koruması kapalı; kayıtlı tek AMSI sağlayıcısı Defender. Yalnız okundu, hiçbir ayarına dokunulmadı |
| Sapma: pay | **SMB payı kurulmadı, düğüm payın klasörünü yerel yol olarak kullandı** (`Yanki:Files:ShareUnc = C:\…\share`; tek düğümde buna izin verilir). Gizli bir SMB payı açıldığında Windows Server 2025 **dosya sunucusu rol hizmetini kurulu işaretledi** (`FS-FileServer`: önce `Available`, sonra `Installed`) ve güvenlik duvarına 13 kural ekledi (Domain profilinde açık on "File and Printer Sharing (Restrictive)" kuralı ve her profilde açık üç "File Server Remote Management" kuralı; var olan on "Restrictive" kuralın profili `Any`'den `Private, Public`'e geçti). Laboratuvarın kuralı rol kurulmasını yasakladığı için pay iki dakika içinde kaldırıldı ve iş paysız sürdü; payı kaldırmak rol hizmetini ve kuralları geri almadı; işin sonunda laboratuvarda kaldılar (bölüm 10.7). Gösterilemeyenler: UNC yolu, SMB üzerinden yazma ve yeniden adlandırma, makine hesabının pay erişimi, paylaşım izni, DFS, bir SMB payının ya da dosya sunucusunun gitmesi |
| Sapma: hizmet hesabı | LocalSystem; `doctor`'ın gördüğü hizmet kimliği `NT AUTHORITY\SYSTEM` |
| Sapma: ölçek | Tek düğüm; parçalar, tamamlama ve tarama aynı düğümde |

### 10.2 Pay (kriter 10, laboratuvar yarısı: açık)

Bu bölümdeki her şey düğümün **yerel klasöründe** görüldü: SMB, UNC ve paylaşım izni yoktu (10.1). Kriteri kapatmaz; pay
kısmının UNC üzerinden yeniden koşusunda `doctor files-share`, makine hesabının erişimi, kesinti (paylaşım erişimini almak
ya da payı durdurmak), sınama metninin yüklenmesi (10.3 d) ve bağlamanın anı (aşağıda) yeniden alınır.

**Kurulum.** `Test-YankiPrerequisites.ps1 -FileShare <klasör>` `FileShare` Pass ("reachable and writable by the current
identity"; 15 denetim, 0 Fail). `Install-Yanki.ps1 … -FileShare <klasör>` `Yanki:Files:ShareUnc`'u yazdı (`ScanWithAmsi true`).
Kurulumun sonundaki `doctor` (hizmet veritabanına henüz giremiyordu, bölüm 9.2): `files-share` Warning ("the service has
recorded no share check yet"); hizmet veritabanına girdikten sonra OK:
`checkedAs` yönetici 23–40 ms, `serviceIdentity NT AUTHORITY\SYSTEM` 9–43 ms; `/readyz` 200, `files-share` Healthy.

**Gerçek tarayıcıda 100 MiB.** Gönderen deneme kullanıcısı web uygulamasında rastgele baytlardan oluşan 100 MiB'lık bir
dosyayı ve tarayıcının çizdiği 1600 × 1000 bir PNG'yi (1,47 MiB) seçip açıklamayla Enter'a bastı; öteki deneme kullanıcısı
açık sohbetinde gördü.

| Ölçülen | Değer |
|---|---|
| Parça istekleri | 15 `PUT` (100 MiB'ın 13'ü, resmin 1'i, küçük resmin 1'i), hepsi 204; tarayıcının bildirdiği protokol `h2` (tek kökene tek bağlantı) |
| İlk parçadan son parçanın yanıtına | 8,84 sn; 101,5 MiB / 8,84 sn = **11,5 MiB/sn** |
| İlk parçadan okuyanın satırına (bağlama ve teslim dahil) | 8,92 sn. Görevin istediği "ilk parçadan bağlamaya" süresi **ölçülmedi**: bağlamanın (`SendMessage`'ın yanıtı) anı yakalanmadı, tarayıcının WebSocket'i dinleyici eklenmeden açılmıştı. Bu satır onun yerine geçmez; yeniden koşuda dinleyici sayfa soketi açmadan eklenir |
| Sonuç | İkisi de **taranmadı** (10.3: bu düğümde geçerli kanıt alınamadı), son parçadan en çok 1 sn sonra; resmin `hasPreview` `true` |
| SHA-256 | Paydaki dosya = kaynak = indirilen (100 MiB ve resim) |
| Okuyanın görünümü | "taranmadı" yazısı, küçük resim, görüntüleyici resmi 1600 piksel genişliğinde açtı; indirme bağlantısı 100 MiB'ı 0,45 sn'de kaydetti. İndirme ve önizleme, yönetici panelin yolundan "taranmadan indirilebilir"i açtığı için mümkündü (K5). Varsayılan politikada (temiz bir dosyayla) küçük resim ve görüntüleyici gösterilmedi |

Koşullar: bu makinenin Edge'i, laboratuvarın iç sanal anahtarı, düğüm 2 sanal işlemci, kendinden imzalı TLS, tarayıcı
işlemci 0-23'te, makinede pilot çalışırken. Sayılar tanı amaçlıdır. Düğümün içinden, ağsız, aynı 100 MiB 13 parçada 0,37 sn'de
gitti (PowerShell, tek bağlantı): tarayıcıdaki süreyi düğümün pay yazması değil yol ve istemci belirliyor.

**Payın kesintisi** (`docs/operations.md` 13.2, 13.3). Pay klasörünü yeniden adlandırma, düğüm onu açık tuttuğu için
reddedildi; erişim bunun yerine hizmetin kimliği (`SYSTEM`) için klasöre eklenen tek bir Deny girdisiyle alındı ve girdi
silinerek geri verildi. Hizmet yeniden başlatılmadı. Bu, yerel bir klasörde bir ACL reddidir: bir SMB payının ya da dosya
sunucusunun gitmesi değildir (SMB'nin zaman aşımları bir erişim reddinden çok daha uzun olabilir); aşağıdaki süreler ve
yanıtlar o durumu göstermez.

| An | Görülen |
|---|---|
| Erişim alındı (08:45:10,9Z) | 3,7 sn sonra düğüm logunda **4000** (Warning, adım `Write`, `0x80070005`); `/readyz` 4,2 sn sonra (0,5 sn yoklama) **200**, `"status":"Degraded"`, `files-share` Degraded: "uploads and downloads answer 503; chat is not affected" |
| İndirme / yükleme açma | 100 MiB'ın indirmesi **503** `unavailable`; yükleme açma (`POST /api/v1/uploads`) **503** |
| Sayfada dosya seçmek | Yükleme bölmesi beş saniye sonra "%0 yüklendi" dedi; payın yokluğunu söyleyen bir yazı yoktu (10.5) |
| Sohbet | Kesinti sürerken gönderilen metin mesajı okuyanın açık sohbetine Enter'dan **72 ms** sonra geldi |
| `doctor` | `files-share` **Error**: "The service (NT AUTHORITY\SYSTEM) cannot use the file share: its last check failed at step Write" (`doctor`'ın kendi kimliğiyle denetimi geçti: yönetici erişebiliyordu) |
| Erişim geri verildi (08:45:23,7Z) | 5,9 sn sonra **4001**; `/readyz` 6,2 sn sonra Healthy; aynı 100 MiB yeniden indi (200, SHA-256 aynı); `doctor` `files-share` OK |

İki yönün süresi denetim aralığına (15 sn) bağlıdır; burada 4–6 sn çıktı.

**Yedek sırası** (`docs/operations.md` 13.4 ve 7).

| Adım | Sonuç |
|---|---|
| Önce | 7 mesaj, 9 ek satırı (100 MiB ve resim dahil); payda 8 son dosya, 202,5 MiB |
| 1. `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM, INIT` | 457 ms; `RESTORE VERIFYONLY` geçti (08:46:06Z) |
| 2. Ondan sonra payın kopyası | `robocopy /MIR` çalışma klasörüne: 8 dosya, 202,5 MiB, 0,1 sn (08:46:07Z) |
| Sonra | Web uygulamasından bir dosya mesajı daha (300.000 bayt): 8 mesaj, 10 ek; payda 9 dosya |
| Geri yükleme 1. `Stop-Service` | 30 sn (boşaltma), çıkış kodu 0 |
| 2. `RESTORE DATABASE … WITH REPLACE` | 766 ms; 7 mesaj, 9 ek |
| 3. Pay kopyadan (`robocopy /MIR`) | Yeni dosya "fazla" olarak silindi; payda yine 8 dosya |
| 4. İndeks klasörünün içi | 6 girdi silindi; korumalı ACL kaldı |
| 5. `Start-Service`, `doctor` | `/readyz` 200 3 sn sonra; yeni indeks kuşağı; `doctor` 1 Error (`files-scanner`, 10.3) |
| Sonra, gerçek tarayıcıda | Yedekten önceki dosya mesajı görünür ve 100 MiB'ı doğru baytlarla iner (200, SHA-256 aynı); yedekten sonraki mesaj yok, dosyasının kimliğiyle indirme **404** |

Belgelerin söylediği oldu: veritabanından sonra alınan pay kopyası yedekteki her ek satırının dosyasını taşıdı; yedekten
sonra yazılanın hem satırı hem dosyası gitti. Gösterilemeyen: iki yedek arasında tamamlanan dosyanın satırsız kalması ve
süpürücünün onu sayması (olay 4072, son dosyaların listesi açılıştan bir saat sonra okunur); log yedeği zinciri.

### 10.3 Tarayıcı (kriter 3, K8)

**(a) Defender'ın durumu.** Windows'un bildirdiği (yalnız okundu, `MSFT_MpComputerStatus`): 10.1'deki satır; son yedi günde
Operational günlüğünde algılama yoktu (yalnız 1000/1001 tarama, 1013, 1150/1151 sağlık, 2000 imza, 5007 yapılandırma
olayları), algılama geçmişi ve karantina boştu. Ürünün gördüğü (`doctor` `files-scanner`): `defenderStatus: active
(AMRunningMode Normal, real-time protection on)`, sağlayıcı `{2781761E-…} Windows Defender IOfficeAntiVirus implementation`,
`4.18.26100.4 MpOav.dll`, kanıt yok → **Error**.

**(b) Kanıt** (`docs/operations.md` 14.2, 3. adım; sınır her seferinde yönetici API'siyle, panelin yolundan yazıldı).

| Dosya sınırı | `doctor --prove-scanner` | Defender |
|---|---|---|
| 104.857.600 (varsayılan) | **algılanmadı** (sağlayıcı 1, `NoDetection`), çıkış 1, 1,8 sn | hiçbir olay |
| 134.217.728 (ürünün izin verdiği en büyük) | **algılanmadı**, çıkış 1 | hiçbir olay |
| 1.048.576 | algılanmadı | hiçbir olay |
| 4.096 | algılanmadı | hiçbir olay |
| 69 (sınama metninden önce bir sıfır bayt) | algılanmadı | hiçbir olay |
| 68 (arabellek yalnız sınama metni) | **algılandı**, çıkış 0 (iki kez) | her seferinde 1116 ve 1117 (10.3 e) |

Her deneme `scanner_proofs`'a yazıldı (sağlayıcı, sürüm, boyut, `detected`) ve düğüm logunda 4310 oldu. **Bu Defender
sürümü sınama metnini yalnız arabelleğin başındayken algıladı**: kanıtın kuralı (metin, dosya sınırı büyüklüğündeki
arabelleğin **sonunda**; `docs/m4-plan.md` T13 b) 68 bayttan büyük hiçbir sınırda geçerli kanıt veremedi. Bu düğümde dosyalar
ancak sınır 68 bayt iken "temiz" olabildi; varsayılan sınırda her dosya **taranmadı** bitti (`doctor` Error, olay 4303, K5'in
durumu). Bu, sınama dosyasının yayımlanan tanımıyla uyumludur: tanım metnin dosyanın **başında** durmasını ister.
Sonda algılama hiçbir yerde gösterilmemişti: ön çalışma geliştirme makinesinde sınama metni kullanmadı (sınırın üstündeki
arabelleğin taranmadığını süreden çıkardı, `docs/operations.md` 14.1), ve aynı platform ve motor sürümünü kaydetti. Başka
bir sürümün sonda algılayıp algılamadığı bilinmiyor. Kanıtın kuralı liderin kararını bekler (10.5).

**(c) Zararsız dosya.** Düğümün içinden, ürünün yükleme yolundan, bir deneme kullanıcısı rastgele baytları yükledi, mesaja
bağladı, öteki üye indirdi.

| Dosya | Sınır, kanıt | Sonuç | Son parçadan sonuca | İndirme |
|---|---|---|---|---|
| 60 bayt | 68 bayt, geçerli | **temiz** (gerçek AMSI çağrısı, algılama yok) | 875 ms | 200, SHA-256 aynı |
| 68 bayt | 68 bayt, geçerli | **temiz** | 769 ms | 200, SHA-256 aynı |
| 6.068 bayt | 68 bayt, geçerli | taranmadı (kanıt dosyayı kapsamıyor) | 1.115 ms | 409 `file_unavailable` (taranmadan indirme kapalıyken) |
| 1 MiB | 100 MiB, geçersiz | taranmadı (AMSI çağrılmadı, yalnız SHA-256) | 558 ms | 200 (taranmadan indirme açıkken), SHA-256 aynı; paydaki de aynı |
| 100 MiB | 100 MiB, geçersiz | taranmadı | 453 ms | 200, 0,23 sn, SHA-256 aynı; paydaki de aynı |

Süreler 100 ms'lik yoklamayla, sonuç yazılıp `GET /api/v1/uploads/{id}`'de görünene kadardır. 1 MiB ve 100 MiB için "son
parçadan temize" süresi **ölçülemedi**: bu Defender'la o boyutlarda geçerli kanıt yoktur.

**(d) Sınama metninin yüklenmesi.** Düğümün içinde bir PowerShell süreci metni belleğinde bayt olarak kurdu (yayımlanan
SHA-256'sıyla denetlendi, yazdırılmadı, diske yazılmadı), bir deneme kullanıcısı (gönderen) ürünün yükleme yolundan
`lab-sample.txt` (68 bayt, `text/plain`) olarak öteki deneme kullanıcısıyla doğrudan sohbetine yükledi; üçüncü deneme
kullanıcısı üye değildi. Varsayılan sınır, geçerli kanıt yok (yapılandırılmış hâliyle düğüm). Sırasıyla:

| An (UTC) | Taraf | Ne oldu |
|---|---|---|
| 08:36:43,313 | Gönderen | `POST /api/v1/uploads` **201** |
| 08:36:43,354 | Pay | Parça geçici dosyaya yazıldı (`tmp\<kimlik>`, 68 bayt) |
| 08:36:43,370 | Gönderen | `PUT …/parts/1` **204** (parça yazıldı, diske boşaltıldı, SQL'e kaydedildi) |
| 08:36:43,377 | Defender | **Gerçek zamanlı koruma** geçici dosyayı algıladı: Operational 1116, `Virus:DOS/EICAR_Test_File`, yol `file:_C:\…\share\tmp\<kimlik>`, kaynak Real-Time Protection, süreç `yanki.exe`, kullanıcı `NT AUTHORITY\SYSTEM` |
| 08:36:43,393 | Düğüm | Tamamlama ek satırını ve son anahtarı SQL'e yazdı, yerine alma (yeniden adlandırma) başarısız: olay **4010** (Warning, adım `complete`, `BlobStoreException`) |
| 08:36:43,412 | Gönderen | `POST …/complete` **503** `unavailable` (protokolde "pay ulaşılamıyor"; pay erişilebilirdi) |
| 08:36:53,110 | Defender | 1117: eylem **karantina**, başarılı; dosya paydan gitti, karantinada bir öğe |
| 08:36:43–… | Gönderen | Yüklemenin durumu 200, `completed` yok, ek nesnesi yok; `SendMessage` (WebSocket, düzey 4) **`ATTACHMENT_REJECTED`**: dosya hiçbir mesaja bağlanamadı |
| 08:40:23 | Gönderen | İstemcinin yapacağı gibi tamamlama yeniden: yine **503**; düğüm logunda **4011** (Error, "neither the temporary nor the final object", `missing`) |
| 08:37–09:36 | Düğüm | Ek satırı `scan_status` 0 (taranıyor), `stored_at` boş, SHA-256 yok kaldı; kuyruk bakımı her 30 sn'de ona yeni bir `file-check` işi verdi, iş sonuç yazmadan "başarılı" bitti (olay 4308 "1 pending file"); süpürücü 08:59'dan beri her 10 dakikada **4073** yazdı (`unstored` geçişi, "neither" 1) |
| 09:36:48 | Düğüm | Tarama süresi (60 dk) doldu: **taranamadı (süre)**, olay **4300** ("could not be scanned (timed_out)"); admin panelinin **taranamayan** listesinde (`detail timed-out`); zararlı listesi boş kaldı; bağlama yine `ATTACHMENT_REJECTED` |
| … | Ürünün kendi taraması | Hiç çalışmadı: AMSI çağrılmadı, sonuç yazılmadı, **olay 4301 yok, `file.harmful` denetim satırı yok**, admin panelinin zararlı listesi boş |

Okuyanlar (her biri kendi oturumuyla, dosyanın kimliğiyle):

| Okuyan | Mesaj | İndirme | Önizleme | Arama `lab-sample` | Yükleme durumu |
|---|---|---|---|---|---|
| Gönderen | yok (bağlanamadı) | 404 | 404 | 0 sonuç | 200 (tamamlanmamış) |
| Öteki üye (kurum yöneticisi) | yok | 404 | 404 | 0 sonuç | 404 |
| Üye olmayan | geçmiş 404 | 404 | 404 | 0 sonuç | 404 |
| Admin paneli | — | — | — | — | o an zararlı ve taranamayan listeleri boş; bir saat sonra taranamayan listesinde |

İçerik paydan Defender'ın karantinasıyla gitti (pay boş: ne `tmp` ne `files` altında dosya). **Ürünün zararlı yolu bu
düğümde hiç işlemedi; işleyen Defender'ın kendi korumasıydı.** Kişinin gördüğü "pay ulaşılamıyor" (503, yeniden dene)
oldu, yöneticinin gördüğü düğüm logunda 4010, 4011 ve 4073 ile Defender'ın günlüğündeki algılamadır; denetim satırı yok,
panelde dosya ancak bir saat sonra "taranamadı (süre)" olarak görünür. Ek satırı bir saat "taranıyor" kaldı, sonra
"taranamadı (süre)" oldu. Bu bir ürün kusurudur ve protokolün kararını bekler (10.5); belgelenmiş davranış değildir.

**Gösterilmeyen:** geçerli bir kanıtla ve gerçek bir UNC payında aynı denemenin ne olacağı. Burada pay düğümün kendi yerel
klasörüydü; parçayı `yanki.exe`'nin yerel yazmasından 23 ms sonra (parça isteğinin yanıtından 7 ms sonra) algılayan düğümün kendi Defender'ıydı. Gerçek bir payda dosyayı
SMB üzerinden yazılırken dosya sunucusunun koruması görür; yarışın olup olmadığı ve süresi orada farklı olabilir. Geçerli
kanıtla deneme yapılmadı (bu sürümde ancak 68 baytlık sınırda geçerlidir). Sınama metninin yüklenmesi, pay kısmının UNC
üzerinden yeniden koşusuna (10.2) dahildir.

**(e) Bir algılamanın bıraktıkları.** Bu işin bütün algılamaları (08:27–09:38 UTC):

| Ne | Görülen |
|---|---|
| Operational günlüğü | Her geçerli kanıt: **1116** (Warning; kaynak AMSI; yol `amsi:_\Device\…\Program Files\Yanki\yanki.exe`; kullanıcı **komutu çalıştıran yönetici hesabı**) ve 9–12 sn sonra **1117** (Information; "Action: Quarantine", başarılı, ama karantinaya bir öğe girmedi; `yanki.exe` yerinde kaldı, hizmet çalışmayı sürdürdü). Algılamayan kanıt denemesi hiçbir olay bırakmadı. Gerçek zamanlı korumanın algılaması da aynı çift (yol `file:_…`, karantina gerçek) |
| Algılama geçmişi (`Get-MpThreatDetection`) | Her algılama ayrı bir öğe: iki kanıt ve bir dosya, üç öğe; durum "remediated" |
| Karantina | Yalnız dosyanın öğesi (`MpCmdRun -Restore -ListAll`); kanıtlar karantinaya bir şey koymadı |
| Bildirim | Sunucuda masaüstü bildirimi görülemedi (oturum açık bir masaüstü yok); System ve Application günlüklerinde Defender kaynaklı satır yok |
| İkinci kanıt | Birinciyle aynısını ekledi: bir 1116, bir 1117, bir geçmiş öğesi; birikmeyi sınırlayan bir şey görülmedi |

Laboratuvarda bu öğeler Defender'ındır ve bizce silinmedi (sınama düğümünde kaldılar: üç geçmiş öğesi, bir karantina
öğesi, altı Operational olayı).

### 10.4 Laboratuvardaki eski izlerimiz

- Sınama düğümünün ara sertifika deposunda (`LocalMachine\CA`) düğümün kendi adına, kendi imzalı, süresi 2026-11-29'da
  dolmuş, geçerliliği 2026-11-26'da başlamış **yedi sertifika** vardı (M1 koşusu); üç koşulu da tuttukları için silindi.
  Depoda başka bir şeye dokunulmadı (önce 11, sonra 4 sertifika; parmak izleri karalama günlüğünde).
- Laboratuvar hesabının geçici klasöründeki üç MSI günlüğü (`yanki-smoke-msi-*.log`) **silinmedi**: adları tutuyor, ama
  tarihleri iş tanımının söylediği gibi 2026-11-25 değil 2026-11-26 08:23–08:48 UTC (günlüklerin ilk satırı da 26
  Kasım). Lidere bırakıldı.
- SQL sunucusunda bu adların yedek ve geri yükleme geçmişi `msdb.dbo.sp_delete_database_backuphistory` ile silindi:
  laboratuvarın veritabanının önce 2 yedek ve 2 geri yükleme satırı (biri bölüm 9'un, biri bu işin), M2'nin ölçüm
  veritabanının 1 yedek satırı vardı, sonra ikisinin de 0; M0'ın duman sınaması veritabanının satırı yoktu, ona dokunulmadı.

### 10.5 Görülen ürün kusurları ve açıklar (lidere bildirildi)

1. **Kanıtın kuralı bu Defender sürümünde hiç karşılanamıyor** (10.3 b; plan kararı, açık): kural metni arabelleğin sonuna
   koyuyor, motor onu yalnız başta tanıyor (sınama dosyasının tanımı da başta olmasını ister). Bu sürümle kurulan her düğümde
   dosyalar "taranmadı" biter; yönetici K5'in ayarını açmadıkça kimse indiremez. T13 (b)'nin kuralı liderin kararıdır; karar
   verilene kadar kriter 3 kapanmaz ve 1 MiB ile 100 MiB için "son parçadan temize" süresi ölçülemez.
2. **Tasarım sorusu (K5, T13 b): geçerli kanıtı olmayan düğüm AMSI'yi hiç çağırmıyor** (`FileCheckProcessor`: kanıt yoksa
   yalnız SHA-256). Bu planın kendi tasarımıdır, bir kodlama hatası değil; ama "taranmadan indirilebilir" açıkken zararlı bir
   dosya da herkese verilir ve tek koruma sunucunun gerçek zamanlı korumasıdır. Soru: kanıtı olmayan düğüm de AMSI'yi
   çağırıp bir algılamayı uygulamalı mı (hiçbir zaman "temiz" yazmadan)?
3. **Gerçek zamanlı koruma dosyayı aldığında tamamlama `503 unavailable` diyor** (protokol kararı, açık): protokolün
   tamamlama sırasında "ne geçici ne son nesne var" için bir yanıt yok; `503` protokolde "pay ulaşılamıyor; geri çekilmeyle
   yeniden dene" demektir. Protokole göre istemci geri çekilmeyle yeniden dener ve kişi nedenini öğrenmez (bu, protokolden
   okundu; laboratuvarda yükleme PowerShell'den yapıldı, bir istemcinin yeniden denemesi gözlenmedi). Yönetici 4010 ve 4011
   görür, denetim satırı yoktur; panel dosyayı bir saat sonra "taranamadı (süre)" diye gösterir, zararlı diye değil.
   Tamamlanmamış yüklemenin ek satırı o saat boyunca "taranıyor" kalır, kuyruk bakımı ona her 30 sn'de boşuna bir iş verir
   ve süpürücü her 10 dakikada 4073 yazar.
4. **Kesintide web uygulaması "%0 yüklendi"de bekliyor**, payın yokluğunu söylemiyor (10.2).
5. Bir SMB payı açmak Windows Server 2025'te dosya sunucusu rol hizmetini kuruyor ve güvenlik duvarı kurallarını açıyor
   (10.1): kurulum belgesi bunu söylemiyordu (`docs/operations.md` 13.1'e eklendi). Laboratuvarda kalanlar 10.7'dedir.

### 10.6 Laboratuvarın düzelttiği belgeler

`docs/operations.md` 13.1 (SMB payının Windows Server 2025'te kurduğu rol hizmeti ve kurallar; gerçek zamanlı korumanın
yüklemeyi önce alması, bilinen kusur olarak), 14 (bu Defender sürümünde kanıtın sonucu; kanıtın Defender'da bıraktığı;
kanıt yokken AMSI'nin çağrılmaması; "taranmadan indirilebilir"in o durumda anlamı), `docs/pilot.md` 3.5 (`-FileShare` ile
3.2'deki komut; kanıtın bu Defender sürümüyle alınamaması).

### 10.7 Laboratuvarda kalanlar

Temizlikten sonraki durum denetimi (09:38Z) ürünün hiçbir izini bulmadı; şunlar kaldı:

- **Dosya sunucusu rol hizmeti** (`FS-FileServer`) sınama düğümünde `Installed`: SMB payını açmak onu kurulu işaretledi (10.1).
- **Güvenlik duvarında 13 yeni kural**: Domain profilinde açık on "File and Printer Sharing (Restrictive)" kuralı ve her
  profilde açık üç "File Server Remote Management" kuralı (DCOM, WMI, SMB); var olan on "Restrictive" kuralın (kapalı)
  profili `Any`'den `Private, Public`'e geçti. Kural adları karalama günlüğündedir.
- Defender'ın öğeleri (10.3 e): üç algılama geçmişi öğesi, bir karantina öğesi, Operational olayları.
- Silinmeyen üç eski MSI günlüğü (10.4).

Rol hizmetinin ve kuralların geri alınıp alınmayacağı (rolü kaldırmak bir yeniden başlatma isteyebilir) liderin kararıdır;
laboratuvarın sahibine söylenir. Rol kalırsa sınama düğümü, pay kısmının UNC üzerinden yeniden koşusu (10.2) için dosya
sunucusu rolü olan bir sunucu sayılabilir.

## 11. Laboratuvar: gerçek pay, kesintisi ve gerçek tarayıcının listesi

`docs/m4-plan.md` çıkış kriterinin 10. satırının laboratuvar yarısı (SMB payı, makine hesabının erişimi, payın gitmesi) ve
3. satırı (gerçek tarayıcı bir kez, K8), ayrıca 2026-12-08'den beri değişen kurulum iddiaları; 2026-12-09, 08:27–09:20 UTC,
aynı sınama düğümünde ve bu kez ikinci bir makinedeki gerçek bir SMB payıyla. Bölüm 10'un gösteremediklerinin çoğu burada
yeniden alındı; ikisi alınmadı: hiç yanıt vermeyen bir dosya sunucusu (buradaki iki kesinti de hatayı hemen döndürür) ve
yedek sırasının gerçek bir SMB payında koşusu (10.2'de yerel klasördeydi). İkisi bölüm 12'de alındı. (Bu cümle 2026-12-13'te
düzeltildi; önce "Bölüm 10'un gösteremediği her şey burada yeniden alındı" diyordu.) Ham günlükler ve yardımcı betikler laboratuvarı adlandırdıkları için depoda değil, paketin karalama
klasöründedir; bu bölüm onların özetidir. Yardımcıların döküm dosyaları çoğu adımda yalnız başlıklarını tuttu (çıktı
çağıranın borusundan geçtiği için); o adımların çıktısı karalama klasöründe konsoldan kopyalandı ve aynı koşuların bağımsız
kaynakları yanında durur: düğümün kendi JSON logları (kaldırmadan önce kopyalandı), temizlikten sonra iki makineden geri
okunan Windows günlükleri (Defender, Service Control Manager, Uygulama günlüğü) ve tarayıcı koşularının notları, istek
kayıtları ve ekran görüntüleri. Standart antivirüs sınama metni yalnız sınama düğümünün içinde, bir sürecin belleğinde bayt
olarak kuruldu; geliştirme makinesinde kurulmadı, yazılmadı, gönderilmedi.

### 11.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` 2be8803e (`yanki 0.1.0+2be8803e`); `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish`; derleme bu makinede işlemci 0-23'te |
| Düğüm, dizin, istemci | Bölüm 9.1 ve 10.1'deki gibi (tek düğüm, 2 sanal işlemci, 4 GB; tek forest, deneme birimi, üç deneme kullanıcısı, bir grup; bu makinenin Edge'i başsız, laboratuvarın iç anahtarı üzerinden). Bu makinede pilot sürüyordu (işlemci 24-31) |
| SQL | SQL sunucusu sanal makinesinde SQL Server 2022 Developer (16.0.1000.6); veritabanı DBA'nın yolundan boş kuruldu (`docs/operations.md` 4.1), hizmet hesabının girişi açıldı; kullanıcısı bilerek sonra verildi (11.2) |
| Pay (bölüm 11.3) | **SQL sunucusu sanal makinesinde gizli bir SMB payı**, düğüm onu UNC yoluyla ve makine hesabıyla (hizmet LocalSystem) kullandı. Paylaşım izni: Administrators ve laboratuvar yöneticisi tam, düğümün makine hesabı değiştirme; NTFS: SYSTEM, Administrators, laboratuvar yöneticisi tam, makine hesabı Modify |
| Pay (bölüm 11.4) | Sınama düğümünün kendi gizli payı, **UNC yoluyla** (`\\<düğüm>\<pay>$`), aynı izinler. Kopyası `robocopy` ile ilk paydan alındı, `Yanki:Files:ShareUnc` `appsettings.json`'da değiştirildi, servis yeniden başlatıldı (`docs/pilot.md` 3.5) |
| Defender | İki makinede de platform 4.18.26100.4 (sağlayıcı DLL'i `MpOav.dll` 4.18.26100.4), **motor 1.1.26110.6** (dün 1.1.26100.4'tü; arada kendiliğinden güncellendi), imzalar 1.465.8.0; `AMRunningMode Normal`, gerçek zamanlı koruma açık, kurcalama koruması kapalı. SQL makinesinde yalnız okundu; düğümde tek değişiklik 11.4'teki dışlamaydı |
| Sapma: hizmet hesabı | LocalSystem; paya makine hesabıyla gidildi. gMSA'nın pay erişimi gösterilmedi |
| Sapma: ölçek ve pay | Tek düğüm; DFS ad alanı yok; 11.4'te pay düğümün kendisinde (düğüm hem istemci hem dosya sunucusu) |

### 11.2 Kurulumun 2026-12-08'den beri değişen iddiaları

Kurulum kılavuzun yoluyla: DBA olarak boş veritabanı ve hizmet hesabının girişi, ön koşul betiği, `-WhatIf`, sonra
`Install-Yanki.ps1` (bütün roller, HTTPS 8443, `-PublicUrl` düğümün adı ve kapısı, `-FileShare` SQL makinesindeki payın UNC
yolu), seçenek dosyası, kimlik kaynağı, ilk yönetici.

| İddia | Nasıl gösterildi | Sonuç |
|---|---|---|
| Ön koşullar UNC payını denetler | `Test-YankiPrerequisites.ps1 -FileShare \\<sql>\<pay>$` | 15 denetim, 9 Pass, 3 Warn (LocalSystem, SQL Server 2022, iki günlük sertifika), 0 Fail; `FileShare` Pass ("reachable and writable by the current identity") |
| Çıkış kodu 1 | Bilinmeyen bir rolle (`-Roles chat`) | "Unknown role 'chat'…", çıkış 1, hiçbir şey kurulmadı (servis, program ve veri klasörü yok) |
| Çıkış kodu 2 ve nedeni | Seçilen neden: hizmet hesabının veritabanında kullanıcısı yok (DBA adımının ikinci yarısı bilerek ertelendi) | Betik 120 sn bekledi, düğümün düşen denetimlerini yazdı: `sql: Unhealthy … (SQL error 4060): the service account has no user in the database …`, `sessions: Unhealthy` (oturum sonu yoklaması henüz başarılı olmadı), `search: Degraded`; `doctor` yöneticinin kimliğiyle `sql` OK dedi; "Installed, NOT READY … Exit code 2" (133 sn) |
| Yetki sonradan gelince yeniden başlatma gerekmez | DBA kullanıcıyı ve iki rolü verdi (08:33:17,17Z); `/readyz` saniyede bir | 6,8 sn sonra 200, bütün girdiler Healthy; **aynı süreç** (yeniden başlatma yok). `docs/pilot.md` 3.2'deki "sonra `Restart-Service`" gerekmedi (düzeltildi) |
| Kurulum hazır biter | Seçenek dosyası, kimlik kaynağı ve ilk yöneticiden sonra | `doctor` 0 Error (tek Warning: iki günlük sertifika); `/readyz` 200; `FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE`. Betiğin kendisinin 0 ile bittiği bugün **gösterilmedi**: tek tam kurulum, 2'yi göstermek için kullanıcı ertelenmiş hâlde koştu |
| `/readyz` `sessions` denetimini listeler | Yukarıdaki yanıtlar | `drain`, `sql`, `files-share`, `sessions`, `search`, `files-scanner` |
| Açılırken gelen durdurma istenmiş durdurmadır | Tam açılmış düğüm durduruldu; `Start-Service`'ten **771 ms** sonra `Stop-Service` | Servis durdu, çıkış kodu 0, düğüm logunda 3851 yok; Sistem günlüğünde yalnız 7036 (çalışıyor, durdu), 7023 ve 7031 yok; 30 sn sonra hâlâ durmuştu. Uygulama günlüğünde çerçevenin "Hosting failed to start" satırı (`TaskCanceledException`, numarası 61167), belgede yazdığı gibi. Bölüm 9'daki kusur bu sürümde görülmedi |
| Uygulama günlüğü düğümün numaralarını taşır | Kurulumdan temizliğe kadar kaynak `Yanki`'nin satırları | Düğümün satırları kendi numarasıyla: 1093, 2103, 2302, 3606, 3613, 3614, 3854, 4000, 4002, 4010, 4040, 4121, 4301, 4303, 4306, 4311, 4320, 4701; çerçevenin ve kütüphanelerin satırları 50.000–65.535 aralığında (53780, 54408, 56921, 61167, 61496, 61726, 64059) |
| `doctor`'ın `listen-ports` satırı | Kurulumdan sonra | OK: "Every listen port lies outside Windows' dynamic range and outside every range Windows has reserved now", `client:8443` dinamik aralığın dışında, `dynamicRange 49152-65535`. Windows'un o an ayırdığı TCP aralıkları: IPv4'te 3, IPv6'da 3; 8443 hiçbirinde değil |

**Reddedilen dinleme kapısı, servis olarak.** Bir PowerShell sürecinin kendi dinleyicisi `[::]:8443`'ü (çift kip, Kestrel'in
`https://+:8443`'ü gibi) tuttu, servis başlatıldı; dinleyici 101 sn sonra kapatıldı.

| Ne | Görülen |
|---|---|
| Düğüm logu ve `yanki-startup.log` | Her denemede olay **3854** (JSON logda `Fatal`): *"Yanki cannot listen on [::]:8443 (Yanki:Server:Urls entry 'https://+:8443') and does not start: another program already listens on TCP port 8443 (socket error 10048, address in use). Find it with 'Get-NetTCPConnection -LocalPort 8443 -State Listen' (OwningProcess) or 'netstat -ano -p tcp', then stop it or give Yanki another port."* |
| Uygulama günlüğü | Aynı metin, kaynak `Yanki`, olay **3854**, düzey Error. **Ardından her denemede üç satır daha, yığın iziyle** (Error): "BackgroundService failed" (`OperationCanceledException`, `PeriodicTimer` host kapatılırken), çerçevenin "BackgroundServiceExceptionBehavior is configured to StopHost" satırı ve "An error occurred stopping the application" (`ObjectDisposedException: IServiceProvider`). Düğüm logunda da aynı üç satır vardır. Belgenin "tek satır, yığın izi yok" sözü servis olarak tutmadı: ürün kusuru, lidere bildirildi (11.6) |
| Hizmet Denetim Yöneticisi | Her denemede yalnız **7031**: *"The Yanki service terminated unexpectedly. It has done this 1 time(s). The following corrective action will be taken in 5000 milliseconds: Restart the service."* (sonra 2/10000, 3/30000, 4/30000, 5/30000); 7023 yok; `Win32_Service.ExitCode` 1067 |
| Kurtarma | Süreç 0'da, +6,4, +17,9, +49,3, +80,8 sn'de yeniden başladı ve her seferinde ~1 sn sonra bitti (5, 10, 30, 30 sn aralıklar, `docs/operations.md` 12.5'teki gibi) |
| Kapı bırakılınca | Servis bir sonraki denemede kendiliğinden açıldı: kapı bırakıldıktan 13,0 sn sonra `/readyz` 200 (kimse `Start-Service` demedi). Dinleyici güvenlik duvarına kural eklemedi |

Not: kurtarma sayacı 24 saat boyunca sıfırlanmadığı için, aynı gün sonraki bir düşüş (11.3'teki süreç sonlandırma) 6. düşüş
sayıldı ve 5 sn yerine **30 sn** sonra yeniden başlatıldı.

### 11.3 Pay ikinci bir makinede (kriter 10, laboratuvar yarısı)

**Payı açmak.** SQL makinesinde gizli payı açmak (79 ms) orada da dosya sunucusu rol hizmetini kurulu işaretledi
(`FS-FileServer`: `Available` → `Installed`) ve paylaşım kurallarını değiştirdi: 29 kuraldan 42'ye; on yeni kural **Public**
profilinde açık (düğümde dün Domain'deydi), üç "File Server Remote Management" kuralı (DCOM, WMI, SMB) her profilde açık, var
olan on "V2" kuralın (kapalı) profili `Any`'den `Domain, Private`'a geçti. Laboratuvarda kaldılar (11.7).

**`doctor` ve hazır olma.** `files-share` OK: "The file share can be written, renamed, read and deleted."; yöneticinin kimliğiyle
140 ms, hizmetin kimliğiyle (`NT AUTHORITY\SYSTEM`, ağda makine hesabı) 118 ms; `/readyz` `files-share` Healthy.

**Gerçek tarayıcıda 100 MiB.** Gönderen deneme kullanıcısı web uygulamasında rastgele baytlardan 100 MiB'lık bir dosyayı ve
tarayıcının çizdiği 1600 × 1000 bir PNG'yi (1,47 MiB) seçip açıklamayla Enter'a bastı; öteki deneme kullanıcısı açık
sohbetinde gördü. Varsayılan politika ("taranmadan indirilebilir" kapalı), geçerli kanıt.

| Ölçülen | Değer |
|---|---|
| Parça istekleri | 15 `PUT` (106.398.877 gövde baytı), hepsi 204; protokol `h2` |
| Seçimden ilk parçaya | 242 ms |
| 100 MiB'ın ilk parçasından tamamlamasına | 100 MiB'ın ilk `PUT`'unun başından tamamlama isteğinin başına **7,28 sn** (tarayıcı), **13,7 MiB/sn**; düğümün logunda aynı ilk parçanın başlangıcından son parçanın sonuna 7,28 sn, tamamlamanın başına 7,29 sn |
| İlk parçadan bağlamaya | Kümenin ilk parçasından (resmin parçası): `SendMessage` 7,83 sn'de gitti, yanıtı (**bağlama**) **7,89 sn**'de geldi; okuyanın satırı 7,94 sn'de (dinleyici sayfa soketi açmadan eklendi). 100 MiB'ın ilk parçasından bağlamaya 7,37 sn |
| Sonuç | İkisi de **temiz** ("Tarandı"); 100 MiB'ın tamamlanmasından temize 703 ms (satırın zamanları). Tarayıcının son parça bitiş saatine göre "en çok 428 ms" de okundu, ama o saat güvenilir değil (aşağıda) |
| Küçük resim, görüntüleyici | Okuyanın satırında küçük resim; görüntüleyici resmi 1600 piksel genişliğinde açtı |
| SHA-256 | Paydaki dosya = kaynak = indirilen (100 MiB ve resim); indirme 100 MiB'ı 358 ms'de kaydetti |

Koşullar: bu makinenin Edge'i, laboratuvarın iç sanal anahtarı, düğüm 2 sanal işlemci, kendinden imzalı TLS, tarayıcı işlemci
0-23'te, makinede pilot çalışırken. Sayılar tanı amaçlıdır. Tarayıcının ve düğümün saatleri arasında yaklaşık 0,75 sn fark
vardır; her süre tek bir saatten okundu. Tarayıcının bu koşudaki parça bitiş saatleri de güvenilir değildi: 100 MiB'ın son
parçası (13) tarayıcıya göre tamamlama isteğinin yanıtından 284 ms sonra bitti (düğüm tamamlamayı ancak parçalar kaydedilince
kabul eder); süreler bu yüzden isteklerin başlangıçlarından ve bağlamadan okundu, hız 104.857.600 bayt / 7,28 sn'dir.

**Payın kesintisi, iki yoldan, ikisi de yükleme sürerken ve boştayken.** (a) *Erişim alındı*: SQL makinesinde paylaşım
düzeyinde makine hesabına Deny (`Block-SmbShareAccess`) ve o hesabın açık SMB oturumları kapatıldı; geri vermek Deny'ın
kaldırılmasıdır. (b) *Pay kaldırıldı*: `Remove-SmbShare -Force` (klasör yerinde kaldı); geri vermek aynı adla, yolla ve
izinlerle yeniden açmaktır. "Sürerken": tarayıcının yükleme hızı Chromium'un ağ öykünmesiyle 2 MiB/sn'ye indirildi (40 MiB,
8 MiB'lık parçalar), ilk parça 204 aldıktan sonra kesinti başlatıldı. "Boştayken": kesinti başlatıldı, düğüm fark etti, kişi
sonra 5 MiB'lık bir dosya seçip Enter'a bastı. Her biri yaklaşık 80 sn sürdü. İstek sayıları tarayıcının ağ kaydından
(`request.timing()` ve gövde boyutu) ve düğüm logunun istek satırlarından; ikisi aynı sayıyı verdi.

| | Erişim, sürerken | Erişim, boştayken | Pay, sürerken | Pay, boştayken |
|---|---|---|---|---|
| Düğümün fark etmesi | Parça adımında 4010, değişiklikten ~2,7 sn sonra; denetimin 4000'i (adım `Root`) 11,6 sn sonra | 4000, 2,9 sn | 4010, 0,4 sn; 4000 9,3 sn | 4000, 2,4 sn |
| `/readyz` | 200, `Degraded`, `files-share` Degraded: "uploads and downloads answer 503; chat is not affected" (dördünde de) | | | |
| İndirme, yükleme açma | 503 `unavailable` (dördünde de) | | | |
| Kesintide giden parça baytı | Kesinti başlarken yoldaki parça 2 yazıldı (204); parça 3 (8 MiB) **bir kez** gitti, 503 aldı; **sonra hiç parça baytı yok** | **Hiç**: yalnız 7 yükleme açma isteği (149 baytlık JSON), hepsi 503 | Yoldaki parça 2 (8 MiB) **bir kez** gitti, 503 aldı; **sonra hiç** | **Hiç**: 8 açma isteği (148 bayt JSON), hepsi 503 |
| Bekleyişin istekleri | 7 durum okuması (yalnız başlıklar), aralar 1,6 / 3,8 / 8,1 / 18,3 / 29,6 / 32,7 sn | açma istekleri aynı katlanan aralıklarla (0,9 … 34,0 sn) | 6 durum okuması kesintide (pay dönünce 2 daha), aynı katlanma | aynı |
| Sayfanın sözü | "Sunucu şu anda dosya alamıyor; yükleme kendiliğinden sürecek." (dördünde de, ekran görüntüleri karalama klasöründe) | | | |
| Sohbet | Öteki kişinin metin mesajı açık sohbete 58 ms'de geldi | 55 ms | 54 ms | 60 ms |
| `doctor` | 11 sn'de `files-share` **OK** (hizmetin kaydı henüz eskiydi, aşağıda) | Error: "The service (NT AUTHORITY\SYSTEM) cannot use the file share: its last check failed at step Root" | Error: yöneticinin kimliğiyle de `Root` ("root is missing or cannot be reached"); hizmetin kaydı sonra `Root` | aynı |
| Geri verilince düğüm | 4001, 0,9 sn | 4,3 sn | 12,9 sn | 3,7 sn |
| Yükleme kendiliğinden sürdü | Sonraki durum okuması 16 sn sonra, parça 3 o an yeniden gitti; dosya mesajı okuyana 30,6 sn'de | açma 201 16 sn sonra; mesaj 17,2 sn | durum okuması 6,6 sn sonra hâlâ "alamıyorum", bir sonraki 39,3 sn'de; parça 40,2 sn'de; mesaj 59,3 sn | açma 201 33 sn sonra; mesaj 34,0 sn |
| Sonra | Dört dosya da **temiz**; daha önceki 100 MiB yeniden indi (200, SHA-256 aynı); yeniden başlatma yok | | | |

Okunan: (1) düğüm payın gittiğini çoğu kez bir dosya çağrısında (yoldaki parçanın paya dokunduğu anda) öğrenir, denetimi
(15 sn) ise sonra; `doctor` hizmetin denetim kaydını okuduğu için o arada "OK" diyebilir (ilk koşuda 11. saniyede; ürün kusuru, 11.6).
(2) Düğüm payın gittiğini parçanın başında bildiği hâlde (4010 isteğin başında) parçanın gövdesini sonuna kadar okuyup
sonra 503 verdi: kesinti başlarken yolda olan ya da hemen ardından giden parça baytları bir kez gider (belgede yazdığı gibi).
(3) İstemcinin bekleyişi, protokolün söylediği gibi (`docs/protocol.md` "Pay beklerken" ve hata tablosunun 503 satırı:
azami aralık) doğrudan azami aralıkta değil, katlanarak (1–2 sn'den 30 sn ±%20'ye) büyüdü; durum okumalarında da yükleme
açmalarında da. Bu istemcinin protokolden sapmasıdır, belge değil (11.6); istekler gövdesizdir, dosya baytı gitmedi
(`docs/operations.md` 13.3 protokolün sözünü korur ve sapmayı bilinen sapma olarak yazar). (4) Pay bir kez dönünce (bu koşulardaki gibi) payın dönüşünden sonraki
toparlanma, denetim aralığı ile istemcinin bekleme aralığının toplamıdır (yaklaşık 45 sn'ye dek); kesinti ne kadar uzun
sürerse sürsün bu sayı değişmez. Bu bir üst sınır değildir: durumun "alabilirim" dediği bir parça yine 503 alırsa (bir yanılma:
gidip gelen pay, bir an anlaşamayan iki düğüm) istemci parçayı yeniden göndermeden önce en az 2, 4, 8, en çok 16 kez durumu
sorar (`docs/protocol.md` "Pay beklerken"), yani toparlanma en çok 16 aralığa (yaklaşık 8 dk) uzayabilir. Bu koşularda
yanılma görülmedi.

**Dosyaların çalışma çizgisi: on yükleme, düğümün sert sonu, seyrek dosya** (tanı).

| Ne | Görülen |
|---|---|
| On yükleme bir anda (10 × 8 MiB, tek mesaj) | 10 parça aynı anda, tek `h2` bağlantısında; ilk parça isteğinden bağlamaya **3,88 sn** (80 MiB, ~20,6 MiB/sn), okuyanın satırı 3,91 sn; düğümün logunda on parça 08:55:01,36–03,46 arasında yanıtlandı. Tek dosyanın sırayla giden parçalarından (13,7 MiB/sn) hızlı. Tarayıcının bu koşudaki parça bitiş saatleri güvenilir değildi (tamamlamalardan önce görünüyorlardı); süre bağlamadan okundu |
| Düğüm bir parçanın ortasında sert sonlandırıldı | 2 MiB/sn'lik yüklemede parça 3 yoldayken `Stop-Process -Force`. Tarayıcının isteği yaklaşık 21 sn sonra `ERR_CONNECTION_TIMED_OUT` ile bitti; SCM 30 sn sonra yeniden başlattı (yukarıdaki sayaç), düğüm sonlandırmadan 31,4 sn sonra dinliyordu; istemci durumu okudu ve parça 3'ü yeniden gönderdi: **ilk denemede 204** (dinlemeye başlamasından ~8 sn sonra); bekleme ya da paylaşım ihlali yok. Mesaj sonlandırmadan 54 sn sonra okuyandaydı, dosya temiz |
| Gösterilmeyen | Bu, sürecin ölümüdür: düğümün işletim sistemi açık dosyayı kendisi kapattı. **Makinenin kendisinin gitmesi** (dosya sunucusunda sahipsiz kalıcı tutamaçlar ve yerine almayı ne kadar beklettikleri) bir sanal makineyi kapatmayı ister; yapılmadı |
| Geçici dosya seyrek mi | Hayır: `fsutil sparse queryflag` "NOT set as sparse"; uzunluk parçalarla büyüdü (birinci parçadan sonra 8 MiB, ikinciden sonra 16 MiB). Parçalar sırayla geldiği için boşluk oluşmadı; sırasız bir parçanın bedeli ölçülmedi |

**Sınama metni bu payda** (SQL makinesindeki payın klasörü gerçek zamanlı korumanın kapsamında, varsayılan). Bir deneme
kullanıcısı düğümün içinden, ürünün yükleme yolundan 68 baytlık `text/plain` dosyayı öteki deneme kullanıcısıyla doğrudan
sohbetine yükledi; üçüncü deneme kullanıcısı üye değildi. Geçerli kanıt, varsayılan politika.

| An (UTC) | Taraf | Ne oldu |
|---|---|---|
| 08:57:05,128 | Gönderen | `POST /api/v1/uploads` 201 |
| 08:57:05,452 | Gönderen | `PUT …/parts/1` **204** (300 ms: bugünkü bütün parçaların en yavaşı) |
| 08:57:05,458 | Dosya sunucusu | Defender **1116**: kaynak Real-Time Protection, süreç `System`, yol payın `tmp\<kimlik>`'i |
| 08:57:05,466 | Düğüm | Olay **4320**: "The file system refused the content … as infected at the **complete** step: the server's real-time protection detected it"; ardından **4301** |
| 08:57:05,502 | Gönderen | `POST …/complete` **404** `not_found`; yüklemenin durumu 404 |
| 08:57:10,463 | Dosya sunucusu | Defender **1117** "Action: Quarantine", başarılı; karantina listesi yine **boş** (Yankı içeriği daha önce silmişti); koruma geçmişinde bir öğe |

Denetim satırı `file.harmful`: `cause` `file-system`, `site` `complete`, SHA-256 yok (dosyanın bütünü hiç oluşmadı). Admin
panelinin zararlı listesi dosyayı gösterdi (`contentDeleted: true`); taranamayan listesi boş. Bağlama (`SendMessage`)
`ATTACHMENT_REJECTED`. Okuyanlar: gönderen ve öteki üye için mesaj geçmişte yok (bağlanamadı), indirme, önizleme ve yükleme
durumu 404, arama 0 sonuç; üye olmayan için geçmiş dahil her şey 404, arama 0. İçerik payda yok. Bir saat "taranıyor" yok,
yeniden deneme yok; yöneticiye 4320 nedenini söyler.
**Hangi Windows kodu geldi (225 ya da 226)**: görünmedi; 4320 yalnız adımı (`complete`) yazar, kodu yazmaz. Algılama
tamamlamadan 8 ms önceydi ve karantina 5 sn sonraydı, yani dosya o an yerinde ve kilitliydi: 225 (`ERROR_VIRUS_INFECTED`)
olması beklenir, ama bu çıkarımdır (11.6).

### 11.4 Tarayıcının listesi (kriter 3, K8), pay düğümün kendisinde, UNC yoluyla

**(i) Pay klasörü gerçek zamanlı korumanın kapsamında (varsayılan).**

| Madde | Görülen |
|---|---|
| İlk kanıt | Hizmet veritabanına girebildiği ilk anda kanıtı kendisi yaptı (08:33:23Z, neden "no proof on this node", 4310 + 4318); öncesinde 4303 |
| Yöneticinin kanıtı (`doctor --prove-scanner`) | "The scanner detected the test sample (68 bytes, the whole buffer): this node may call files clean for 30 day(s)"; çıkış 0, 1,4 sn. Saklanan: sağlayıcı (CLSID ve adı), sürüm `4.18.26100.4 MpOav.dll`, `proven_size_bytes` 68, `detected` true, an. Boyut hakkında bir şey söylemez; dosya sınırı (100 MiB) değişmedi. `files-scanner` OK |
| Sağlayıcıya uymayan kanıt kendiliğinden yenilenir | Saklı kanıtın sürümü (kendi veritabanımızda) sağlayıcıda olmayan bir değere çevrildi: **7,1 sn** sonra yeni kanıt, 4310 ve 4318 ("the provider or its version changed") |
| Her açılışta değil | Geçerli kanıtla yeniden başlatma, 90 sn: kanıt değişmedi, 4310/4318 yok, Defender'da yeni olay yok |
| Kapatma anahtarı | `Yanki:Files:ScannerProofAutomatic = false` (`appsettings.Local.json`), yeniden başlatma, kanıt silindi: 90 sn kanıt yok; 4303 30 sn'de bir kez; `doctor` `files-scanner` Error ("… Run 'yanki doctor --prove-scanner'"), `proofRenewal: off`; `/readyz` 200 Healthy. Anahtar kaldırılınca açılışta hemen yeniden kanıt (4318) |
| Zararsız dosya "temiz" | 1 MiB: son parçanın yanıtından temize **147 ms**; 100 MiB: **1.320 ms** (100 ms yoklama); indirme ve paydaki kopya SHA-256 aynı |
| Sınama metni | Parça 204, tamamlama **404**; düğümün Defender'ı (bu kez dosya sunucusu olarak) yerel yoldaki geçici dosyayı algıladı (1116, Real-Time Protection, süreç `System`); 4320 `site` `complete`, 4301; denetim satırı `cause` `file-system`; okuyanlar 11.3'teki gibi; içerik yok. **Karar dosya sisteminin korumasınındır**, ürün onu kaydetti: bir saat "taranıyor" yok, yeniden deneme yok |
| Denetim sırasında pay kesintisi | On tane 100 MiB tamamlandı, son tamamlamadan 1,1 sn sonra pay kaldırıldı: ikisi az önce temiz bitmişti, sekizi denetimi açarken payı bulamadı (8 × 4311, "checked again shortly") ve 20 sn'lik kesinti boyunca "taranıyor" kaldı; **hiçbiri "içerik kayboldu" (4321) ya da "taranamadı" (4300) olmadı**. Pay dönünce (4001, 6 sn) sekizi 53–54 sn sonra temiz bitti |
| Takılan kanıt çağrısı (4323) | **Gösterilmedi**: AMSI çağrısını takılmaya zorlamak Defender'a dokunmayı ister |

**(ii) Pay klasörü gerçek zamanlı taramanın dışında (tek Defender değişikliği).** Önce klasörün yerel yolu dışlandı.

| Madde | Görülen |
|---|---|
| Yalnız yerel yol dışlanmışken sınama metni | Tamamlama 200, dosya hemen mesaja bağlandı (seq 14), sonuç 0,2 sn içinde **zararlı**; ama kararı yine Defender'ın gerçek zamanlı koruması verdi: **düğümün kendisi** `yanki.exe` dosyayı denetim için **UNC yolundan** açınca (1116: yol `\\<düğüm>\<pay>$\files\…`, "Detection Origin: Network share", süreç `yanki.exe`). 4320 `site` `check`, denetim satırı `cause` `file-system`. Yani dosya sunucusundaki dışlama, payı okuyan `api`/`worker` düğümünün kendi taramasını kapatmaz (`docs/operations.md` 13.1'e eklendi) |
| Aynı klasör UNC adıyla da dışlanınca | Aynı deneme: tamamlama 200, bağlama (seq 15), tamamlamadan 0,35 sn sonra **zararlı**, bu kez **ürünün kendi taraması**: denetim satırı `cause` `scanner`, `amsiResult` 32768, sağlayıcı ve sürümü, SHA-256; olay **4301** (4320 yok); Defender'da 1116 kaynak **AMSI**, kullanıcı `NT AUTHORITY\SYSTEM`, süreç `yanki.exe` |
| Her okuyanın görünümü (iki deneme de) | Gönderen ve öteki üye: geçmişte `FILE` mesajı, eki **zararlı**, `hasPreview` false; indirme **409** `file_unavailable`; önizleme 404; arama mesajı dosyanın adıyla bulur. Üye olmayan: geçmiş, indirme, önizleme, yükleme durumu 404, arama 0. Admin panelinin zararlı listesi dosyayı gösterir (`contentDeleted: true`). İçerik payda yok (`files\` ve `tmp\`'de yok) |
| Geçerli kanıtı olmayan düğüm de tarar | Kendiliğinden yenileme kapalı, kanıt silinmiş (4303): sınama metni yine **zararlı**, `cause` `scanner`, `amsiResult` 32768, 4301 |
| Zararsız dosya "temiz" | 1 MiB 466 ms, 100 MiB **555 ms** (gerçek zamanlı koruma okumayı ayrıca taramadığı için 100 MiB'da (i)'den kısa) |
| Dışlamanın kendisi | Yerel yol 09:10:33,7Z'de, UNC adı 09:11:06,5Z'de eklendi; ikisi 09:14:37,9Z ve 09:14:38,6Z'de kaldırıldı; önce 0, sonra 0 dışlama; Defender her biri için bir **5007** ("Configuration has changed") yazdı |

**Defender'da kalanlar** (düğüm, bugün; hepsi Defender'ındır ve silinmedi). Her algılama bir **1116** ve 5–12 sn sonra bir
**1117** ("Action: Quarantine", başarılı) ve koruma geçmişinde bir öğe bıraktı: beş kanıt (dördü hizmetin, kullanıcı `SYSTEM`;
biri yöneticinin `doctor`'ı, 1116'da kullanıcı komutu çalıştıran hesap, 1117'de `SYSTEM`), iki ürün taraması (kaynak AMSI), iki
gerçek zamanlı koruma algılaması (biri yerel yolda dosya sunucusu olarak, biri UNC yolunda istemci olarak). Karantina listesine
**hiçbiri girmedi** (kanıtta dosya yoktur; gerçek zamanlı algılamalarda Yankı içeriği karantinadan önce silmişti). Ayrıca dört
5007. Algılamayan bir şey Defender'da iz bırakmadı. SQL makinesinde: bir 1116/1117 çifti ve bir geçmiş öğesi, karantina boş.

### 11.5 Kriterlerin durumu

- **Satır 10, laboratuvar yarısı**: SMB payı ikinci bir makinede, makine hesabının erişimiyle, `doctor`'ın iki kimlikli satırı,
  hazır olma, gerçek tarayıcıda 100 MiB, kesintinin iki yolu (erişim, pay), her biri yükleme sürerken ve boştayken: düğüm
  hazır kaldı, dosya uçları 503 verdi, sohbet sürdü, kesintide (ilk 503'ten sonra) hiçbir parça baytı gitmedi, pay dönünce
  yükleme kendiliğinden sürdü, düğüm yeniden başlatılmadı. Gösterilmeyen (2026-12-13'te tamamlandı; bölüm 12'nin
  gösterdikleri listeden çıktı): DFS ad alanı ve hedef değişimi; gMSA'nın erişimi; düğüm makinesinin kendisinin gitmesi;
  birden çok düğüm; açık bir SMB oturumunda yanıt vermeyi bırakan sunucu (12.1); dosya sunucusu sessizken aynı anda çok
  sayıda dosya isteği (her biri beklerken havuzdan bir iş parçacığı tutar; 12.2 (1), 12.7). Bağlantılarını kaybedip sessiz
  kalan bir dosya sunucusu, aynı anda en çok iki bekleyen dosya isteğiyle, ve yedek sırasının gerçek payda koşusu artık
  gösterildi (12.2, 12.5). *(2026-12-14, kapanış denetiminin üçüncü bölümünden: "dosya sunucusu sessizken aynı anda çok sayıda
  dosya isteği" ve onun parantezi ürünü iki düzeltmeden önce anlatır. `m4-share-silence` ve `m4-share-writes`'tan (2026-12-13)
  beri hiçbir istek paya giden bir çağrıda havuzun iş parçacığını tutmaz; bu, gerçek bir SMB sunucusunda 200 istekle 15.4'te
  gösterildi (sohbetin onay ortancası 2,3 ms, havuzun hiçbir iş parçacığı paya giden bir çağrıda görülmedi), yerelde 17.2 ve
  17.3'te. Açık bir SMB oturumunda yanıt vermeyi bırakan sunucu, DFS, gMSA ve birden çok düğüm açık kalır (15.6).)*
- **Satır 3, K8**: gerçek tarayıcı kanıtı verdi, kendiliğinden yeniledi, temiz dosyalar 1 MiB ve 100 MiB'da temiz bitti,
  sınama metnini ürünün kendi taraması zararlı bitirdi (kanıtla ve kanıtsız), gerçek zamanlı koruma kararı önce verdiğinde
  ürün onu belgelenen zararlı yolundan kaydetti. Gösterilmeyen (2026-12-13'te tamamlandı): 4323 (takılan kanıt çağrısı,
  Defender'a dokunmayı ister); gerçek zamanlı koruma kapalıyken ya da edilgen kipteyken sağlayıcının yanıtı (bir Defender
  anahtarı ister, kimse izin vermedi); sağlayıcının bir arabelleğin **içindeki** zararlı içeriği bulduğu: sınama metni
  128 MiB'lık bir arabelleğin sonundayken bulunmadı ve dosya "temiz" bitti (12.3); tavanın üstündeki bir dosyaya ne olduğu ve
  sağlayıcının bu motorda (1.1.26110.6) 128 MiB'ın üstündeki arabelleği hâlâ okumadan geçirip geçirmediği (tavan ön çalışmanın
  geliştirme makinesindeki ölçümüne dayanır ve bu motorla yeniden ölçülmedi; 12.3, 12.6). Sağlayıcı çağrısının 1 MiB ve 100 MiB'daki
  süresi ve geçerli kanıt yokken zararsız dosyanın bugünkü derlemedeki sonu artık gösterildi (12.3, 12.4). *(2026-12-14,
  kapanış denetiminin üçüncü bölümünden: tavanın üstündeki dosyanın reddi ve bu motorda 128 MiB'ın üstündeki arabelleğin
  geçirilmesi 13.4'te ölçüldü: 129 MiB'lık ilke yazması 400, 129 MiB'lık yükleme açılışı 422 `limit_exceeded` aldı; 129 ve
  192 MiB'lık zararsız arabellekler 3–5 ms'de geçti, 128 MiB 176–181 ms sürdü. Bu bir süre çıkarımıdır, algılama değil.
  Listede açık kalanlar: 4323, gerçek zamanlı koruma kapalıyken ya da edilgen kipteyken sağlayıcının yanıtı, bir arabelleğin
  içindeki zararlı içerik.)*

### 11.6 Görülen ürün kusurları ve açıklar (lidere bildirildi)

1. **Reddedilen kapıda "tek satır" tutmuyor** (servis olarak): 3854'ün ardından her denemede üç Error/Fatal satırı yığın
   iziyle gelir ("BackgroundService failed" `OperationCanceledException`, "StopHost", "An error occurred stopping the
   application" `ObjectDisposedException`); Uygulama günlüğünde 56921, 61726, 53780. Host durdurulurken bir arka plan
   hizmetinin `PeriodicTimer`'ı iptalle çıkıyor ve çerçeve onu "başarısız" sayıyor.
2. **4320 Windows kodunu yazmıyor**: 225 mi 226 mı olduğu (görev bunu soruyordu) logdan okunamıyor; satıra kodun eklenmesi
   önerilir.
3. **Hazır olmayan düğüm Uygulama günlüğünü dolduruyor**: her `/readyz` 503'ü iki Error satırı yazar (sağlıksız her denetim
   için 54408 ve "HTTP GET /readyz responded 503", 64059); kurulumun 2 dakikalık beklemesinde 81 + 27 satır. Bir yük dengeleyici
   hazır olmayan düğümü saniyede bir yoklarsa günlük hızla dolar.
4. **Dosya sunucusundaki dışlama düğümün taramasını kapatmıyor** (belge açığı, 11.4 (ii)): "kurum pay klasörünü gerçek zamanlı
   taramanın dışında tutar" düzeni ancak klasör hem dosya sunucusunda (yerel yolu) hem payı okuyan her düğümde (UNC yolu)
   dışlanırsa olur; yoksa düğümün gerçek zamanlı koruması denetim okumasında karar verir. Ürün iki durumda da doğru davrandı.
5. **`Install-Yanki.ps1` göreli bir `-InstallDir`'i kabul ediyor**: iki rolü `powershell.exe -File` ile verirken ikinci sözcük
   (benim hatam) konumuyla `-InstallDir`'e bağlandı; betik programı çalışma klasörünün altına kopyaladı, servisi göreli yolla
   (`"chat\yanki.exe"`) kaydetti, SCM 7000 ("cannot find the file") ve betik 1 ile bitti. Betik göreli yolu reddetmeli ya da
   tam yola çevirmeli (öneri; burada düzeltilmedi). Kurulum kaldırma betiğiyle geri alındı.
6. **Web istemcisi payı beklerken protokolden sapıyor** (11.3 (3)): `503 unavailable`'dan sonra durum okumaları ve
   dosya seçilmeden önce başlayan kesintide yükleme açma istekleri azami aralıkta değil, katlanarak (laboratuvarda 1,6, 3,8, 8,1,
   18,3 sn, sonra 30 sn ±%20) gelir; `docs/protocol.md` "Pay beklerken" ("azami aralık, yayılımıyla") ve hata tablosunun 503
   satırı ("azami aralıkla denemeyi sürdürür") azami aralığı söyler. Kod: `clients/packages/core/src/uploads/transfer.ts`,
   `backOff` her beklemede adımı bir artırır (`this.waits`, 1 sn'den 30 sn'ye), oysa aynı yerin yorumu "the wait goes on at the
   cap" der. Dosya baytı gitmez; fark yalnız kesintinin ilk yarım dakikasındaki birkaç gövdesiz istektir. **Liderin kararı**:
   istemci protokole uyar (503 `unavailable`'da adım doğrudan azami aralığa) ya da protokolün cümlesi istemcinin katlanmasına
   göre değişir. `docs/operations.md` 13.3 protokolü yazar, sapmayı bilinen sapma olarak ekler. **Karar (2026-12-09,
   m4-lab2-findings):** istemcinin katlanması kuraldır (yaklaşık 1 sn'den 30 sn'ye, ilerlemeden sonra yeniden kısadan);
   `docs/protocol.md` "Pay beklerken" ve 503 satırı ile `docs/operations.md` 13.3 buna göre düzeltildi, istemcinin davranışı
   değişmedi ve çekirdeğin testi sırayı sabitler.
7. **`doctor` kesintiyi bir denetim aralığı geç görebilir** (11.3 (1), "Erişim, sürerken" sütunu): düğüm payın gittiğini bir
   dosya çağrısında öğrenir (4010/4040, `/readyz` hemen `Degraded`), ama `file_share_checks` satırını yalnız bir sonraki
   denetimde yazar (`server/src/Yanki.Files/FileShareMonitor.cs`: kaydı yalnız `ProbeOnceAsync` yazar). O arada `doctor`'ın hizmet
   kısmı eski "OK"u gösterir; erişimin alındığı durumda yöneticinin kendi denetimi de geçtiği için `doctor` 11. saniyede her
   şeyi OK dedi. Kriter 10'un "`doctor` payı hizmetin kimliğiyle denetler" sözünde küçük bir açık. **Liderin kararı**: belgelenen
   davranış kabul edilir (`docs/operations.md` 13.2 bilinen kusur olarak yazar) ya da düğüm, bir dosya çağrısı payı erişilemez
   bulunca satırını da yazar (küçük bir sunucu değişikliği). **Karar (2026-12-09, m4-lab2-findings):** düğüm, bir dosya
   çağrısı bildiği durumu "erişilemez"e çevirdiğinde `file_share_checks` satırını o an, değişimde bir kez yazar
   (`FileShareMonitor`, `FileShareStatus`); denetimin kuralı değişmedi, `docs/operations.md` 13.2 buna göre düzeltildi.
8. Belgede düzeltilenler (11.7): yetki sonradan gelince yeniden
   başlatmanın gerekmemesi (`docs/pilot.md` 3.2 ve `docs/operations.md` 10'un 4060/18456 satırı). `Install-Yanki.ps1`'in 2
   koduyla biterken yazdığı yol ("… then Restart-Service …") hâlâ yeniden başlatmayı söyler; zararsızdır, betik bu paketin
   değildir: `deploy/**`'un sahibi olan bir paket metni belgelere uydurur.

### 11.7 Laboratuvarın düzelttiği belgeler ve laboratuvarda kalanlar

Belgeler: `docs/operations.md` 12.5 (açılırken durdurma ve reddedilen kapı gerçek serviste; SCM'nin gerçek satırları),
13.1 (ikinci makinedeki rol ve kurallar; gerçek UNC payında gerçek zamanlı koruma; düzen (ii) için iki dışlama), 13.2
(`doctor`'ın gecikmesi, bilinen kusur olarak), 13.3 (istemcinin bekleyişi: protokolün sözü durur, sapması bilinen sapma olarak), 14.1 ve 14.2 (bugünkü kanıt ve Defender'daki izleri), 10 (4060/18456 satırı: yeniden başlatma gerekmez); `docs/pilot.md`
0 (A2), 3.2, 3.5, 3.6.

Temizlikten sonra (09:16Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi ürünün hiçbir izini bulmadı (servis,
klasörler, kural, sertifika, iki pay, dışlama, veritabanı, giriş, birim yok; yedek dosyası ve yedek geçmişi satırı hiç
oluşmadı). Şunlar kaldı:
- **SQL makinesinde dosya sunucusu rol hizmeti** (`FS-FileServer` `Installed`) ve paylaşımın açtığı kurallar (on yeni kural
  Public'te açık, üç "File Server Remote Management" kuralı her profilde açık, on "V2" kuralın profili `Domain, Private`).
  Rolün kaldırılması için Windows'un kendi yanıtı "the target server may need to be restarted" (RestartNeeded: Maybe);
  SQL makinesi yeniden başlatılmaz, bu yüzden bırakıldı. Kurallar rolündür ve onunla bırakıldı.
- Sınama düğümünde dünden kalan rol ve kurallar (sahibin kararıyla; bugün değişmedi).
- Defender'ın öğeleri (11.4): düğümde dokuz yeni geçmiş öğesi (toplam 12), on sekiz 1116/1117 olayı ve dört 5007; SQL
  makinesinde bir geçmiş öğesi ve bir 1116/1117 çifti.
- Laboratuvar hesabının geçici klasöründeki üç eski MSI günlüğü (bölüm 10.4; liderin).

## 12. Laboratuvar, üçüncü tur: yanıt vermeyen dosya sunucusu, sağlayıcının okuduğu, kanıtsız düğüm, gerçek payda yedek

M4'ün kapanış denetiminin ikinci bölümünün laboratuvar maddeleri (`docs/m4-plan.md`, "Laboratuvar, üçüncü tur"): kriter
10'un "dosya payının kesintisi sohbetin kesintisi olmaz" sözü, yanıt vermeyen bir dosya sunucusunda; kriter 3'te
sağlayıcının kendisine verilen arabelleği okuduğu ve tek çağrının tavanı; K5 bugünkü derlemede; `docs/operations.md` 13.4'ün
yedek sırası gerçek bir SMB payında. 2026-12-13, 10:12–12:10 UTC, aynı sınama düğümü ve SQL sunucusu sanal makinesi.
Ham günlükler ve yardımcı betikler laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir; bu
bölüm onların özetidir. Bu turda yardımcıların her adımı çıktısını ayrıca bir dosyaya yazdı (11'deki "yalnız başlık"
sorunu yoktur). Standart antivirüs sınama metni yalnız sınama düğümünün içinde, bir sürecin belleğinde bayt olarak
kuruldu; geliştirme makinesinde kurulmadı, yazılmadı, gönderilmedi.

### 12.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` 238bea2d (`yanki 0.1.0+238bea2d`); `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish`, bu makinede işlemci 0-23'te. **`dotnet publish` 238bea2d'de NU1903 ile düştü** (`Microsoft.Bcl.Cryptography` 10.0.2 için yeni yayımlanan yüksek önemli bir güvenlik bildirimi; uyarılar hata sayılır); laboratuvar yapısı `-p:NuGetAudit=false` ile alındı (NuGet denetimi derlenen kodu değiştirmez; 12.7) |
| Kurulum | Kılavuzun yolu, 11.2'deki gibi (bütün roller, HTTPS 8443, LocalSystem, `-FileShare` SQL sunucusundaki payın UNC yolu); bu kez DBA adımı kurulumdan önce tamamlandı: `Install-Yanki.ps1` **0** ile bitti (12 sn, "the node answers ready"); `doctor` 0 Error |
| SQL | SQL Server 2022 Developer, bu tur 16.0.4325.4 (laboratuvarın kendi güncellemesi; 11'de 16.0.1000.6) |
| Defender | İki makinede platform 4.18.26100.4, motor 1.1.26110.6, imzalar 1.465.72.0; `AMRunningMode Normal`, gerçek zamanlı koruma açık. SQL makinesinde yalnız okundu |
| İstemci | Bu makinenin kurulu Edge'i başsız, laboratuvarın iç anahtarı üzerinden (bölüm 9-11'deki gibi) |
| Ölçüm aracı | Düğümün kendi ölçerleri süreç dışından okundu: karalama klasöründe derlenmiş, kendi içinde çalışan küçük bir EventPipe okuyucusu (`dotnet-counters`'ın kullandığı `System.Diagnostics.Metrics` sağlayıcısı, saniyelik), düğümün çalışma klasöründen çalıştırıldı, temizlikte silindi. Kurulum yok |
| Sapma: sessizlik | Sessizlik düğüm makinesinde, dosya sunucusunun adresine ve TCP 445'e giden **bir engelleme kuralıyla** kuruldu (bizim ekleyip kaldırdığımız tek kural). Windows kural eklenince var olan SMB bağlantılarını da düşürdü (düğümün TCP 445 bağlantıları yükleme sürerken 1 sn içinde, boştayken 3,6 sn içinde yok oldu); sonraki her bağlantı denemesinin paketleri yanıtsız kaldı. Yani bu, "bağlantı kopar ve sunucu bir daha yanıt vermez" durumudur; açık bir oturumda yanıt vermeyi bırakan bir sunucu (paketleri ulaşan ama yanıtı gelmeyen istek) değildir. NetBIOS (139) kapısına giden bağlantı da görülmedi |
| Sapma: ölçek | Tek düğüm; LocalSystem (paya makine hesabıyla gidildi); 12.3 ve 12.4'te pay düğümün kendisinde (UNC yoluyla) |

### 12.2 Yanıt vermeyen dosya sunucusu (kriter 10)

İki koşu: (a) gerçek tarayıcıda 100 MiB'lık bir yükleme sürerken (yükleme hızı Chromium'un ağ öykünmesiyle 2 MiB/sn, 8 MiB'lık
parçalar; kural ilk parça yoldayken eklendi), 242 sn sessizlik; (b) düğüm boştayken, 182 sn sessizlik, kişi sessizliğin
17,5. saniyesinde 5 MiB'lık bir dosya seçip Enter'a bastı. İkisinde de önce 1 MiB'lık bir dosya mesajı gönderildi ve
sessizliğin 3. saniyesinde indirilmek istendi. Sohbet: okuyanın sayfasından öteki kişinin açık sohbetine metin mesajları,
önce 5, sessizlikte 15 saniyede bir, sonra 3; her mesajda `SendMessage` çerçevesinden yanıtına (send→ack) ve öteki kişinin
soketine ilk varışına kadar süre (tarayıcının kendi çerçeve olayları, tek saat). `/readyz` ve `/healthz` okuyanın sayfasından
2 sn'de bir. Düğümde saniyede bir: SMB bağlantıları, sürecin iş parçacıkları, ölçerler (etkin HTTP istekleri, iş parçacığı
havuzunun iş parçacığı sayısı ve kuyruğu, Kestrel bağlantıları). İstek sayıları ve süreleri tarayıcının ağ kaydından ve
düğüm logunun istek satırlarından.

| | (a) Yükleme sürerken | (b) Boştayken |
|---|---|---|
| Düğümün fark etmesi | Denetimin **4000**'i (adım `Timeout`) kuraldan **11,9 sn** sonra; `/readyz` `Degraded` 12,6 sn'de | 4000 (`Timeout`) **18,6 sn** sonra; `/readyz` `Degraded` 20,3 sn'de |
| Yoldaki parça (`PUT`, 8 MiB) | Kuraldan 2,4 sn önce başladı; düğümün yazması kuraldan 16,6 sn sonra başarısız oldu (**4010**, `BlobStoreUnavailableException`), yanıt **503**, istek düğümde **37,2 sn** sürdü | — |
| İndirme (sessizliğin 3. sn'sinde) | Açma **30,3 sn** bekledi, sonra **503** (4040 "open failed") | **33,0 sn**, sonra 503 |
| Yükleme açma | — | Sessizliğin 17,5. sn'sinde: **18,6 sn** bekledi (düğüm henüz bilmiyordu), sonra 503 (4010 "upload open"); sonraki sekiz açma 5–6 ms'de 503 |
| `doctor` | 25. sn'de: komut 7,6 sn; kendi denetimi 6,9 sn bekledi, sonra `files-share` **Error** `Root` (`0x80131620`); hizmetin satırı `serviceFailedStep: Timeout`. 150. sn'de: komut 1,4 sn, kendi denetimi `Root` 17 ms'de | 25. sn'de: 10,5 sn; kendi denetimi 9,7 sn sonra `Root` Error; hizmetin satırı `Timeout`. 150. sn'de: 1,4 sn, `Root` 22 ms'de |
| Sohbet, sessizlikte | **16 mesaj**: send→ack ortanca 3 ms (en çok 4), öteki kişiye varış ortanca 5 ms (en çok 7); hepsi gitti ve geldi | **12 mesaj**: send→ack ortanca 3 (en çok 4), varış ortanca 3 (en çok 5) ms |
| Sohbet, önce ve sonra | Önce 5: ack ortanca 4 (en çok 14), varış 4 (13) ms; sonra 3: 2 ve 2 ms | Önce 5: 3 (4) ve 4 (5) ms; sonra 3: 3 ve 4 ms |
| `/readyz`, `/healthz` sessizlikte | 119'ar yanıt, hepsi **200** (`Healthy`, sonra `Degraded`); ortanca 5 ve 4 ms, en uzun 520 ms (bir kez, ikisi aynı anda, sessizliğin 4. sn'sinde) | 90'ar yanıt, hepsi 200; ortanca 5 ve 4 ms, en uzun 573 ms (bir kez) |
| Aynı anda bekleyen | Etkin HTTP istekleri en çok 2 (biri yoldaki parça ya da indirme); iş parçacığı havuzu en çok 8 iş parçacığı, kuyruk en çok 3; süreç 27'den en çok 33 iş parçacığına | Etkin istek en çok 2, havuz en çok 7 iş parçacığı, kuyruk en çok 9 (bir an); süreç en çok 31 iş parçacığı |
| Sayfanın gösterdiği | Bekleyen parça yanıt alana kadar (yaklaşık 35 sn) "%0 yüklendi"; 503'ten sonra "Sunucu şu anda dosya alamıyor; yükleme kendiliğinden sürecek." | Seçimden sonra açma beklerken "%0 yüklendi", 503'ten sonra aynı cümle |
| Sessizlikte giden dosya baytı | Yalnız yoldaki parça (bir kez, 503); sonra **hiç**: 11 durum okuması (yalnız başlıklar), aralar 2, 4,7, 8,1, 16,8 sn, sonra 24–35 sn | **Hiç**: 9 açma isteği (145 baytlık JSON), hepsi 503, aralar 2,1 … 34,5 sn |
| Kural kalkınca düğüm | **4001** 5,0 sn sonra; `/readyz` `Healthy` 6,5 sn'de; yeniden başlatma yok | 4001 **26,5 sn** sonra; `/readyz` `Healthy` 28,2 sn'de |
| Yükleme kendiliğinden sürdü | Parça 1 kuraldan 24,5 sn sonra yeniden gitti, 204; dosya mesajı öteki kişiye 87,8 sn'de (12 parçanın her biri ~5 sn sürdü; tanı) | Açma 201 31 sn sonra, mesaj 31,6 sn'de |
| Sonra | Önceki 1 MiB'lık dosya 200, SHA-256 aynı; iki dosya da temiz | Aynı |

Okunan. (1) **Aynı anda en çok iki bekleyen dosya isteğiyle sohbet sessizlikten etkilenmedi**: mesaj süreleri sessizlik
öncesiyle aynı aralıkta ve hepsi sessizliğin içinde (kural eklendikten sonra, kaldırılmadan önce) gönderildi; dosya istekleri
beklerken de. Hazır olma 200 kaldı, `/readyz` ve `/healthz` kendi süresinde yanıt verdi, iki tek an dışında: (a)'da
sessizliğin 4,2. sn'sinde (indirmenin açılışı bloklanmaya başladıktan hemen sonra) ikisi de 520 ms sürdü, `/readyz`'in kendi
denetimleri 0,6 ms; yani istek işlenmeden önce bekledi. (b)'de 26,4. sn'de (yükleme açılışının beklediği sırada) 573 ms sürdü,
bunun 564 ms'i SQL denetimiydi. Ortanca 4–5 ms'dir; iş parçacığı havuzunun kuyruğu (b)'de bir an 9'a çıktı. Bunlar iş
parçacığı havuzunun kısa bir sıkışmasının ilk izleridir: payın dosyaları eşzamanlı açılır (`ShareBlobStore`: `File.OpenHandle`
ve `FileStream`'in kurucusu; hata yolunda yazıcının kapatılması da eşzamanlıdır), yani sessiz bir payda dosya açan (ya da kapatan) her istek
SMB beklediği sürece havuzdan bir iş parçacığı tutar. Sohbet 15 sn'de bir örneklendi; yarım saniyelik bir duraklamayı göremezdi.
**Aynı anda çok sayıda dosya isteği beklerken** (meşgul bir düğümde, düğüm payın gittiğini öğrenmeden önceki 12–20 sn'de)
sohbetin ve hazır olmanın etkilenmediği gösterilmedi (12.6, 12.7). Bu koşularda sohbeti, hazır olmayı ya da sessizlik
bittikten sonra süren bir beklemeyi gösteren bir ürün kusuru görülmedi. (2) Denetim belgelendiği gibi çalıştı: 5 sn'lik zaman aşımıyla düştü (`step Timeout`) ve düğüm bir denetim
aralığı artı zaman aşımı içinde (11,9 ve 18,6 sn) "erişilemez"e geçti. (3) **Ama düğüm bunu öğrenene kadar paya dokunan
dosya istekleri SMB'nin kendi süresi kadar bekledi** (indirme açma 30–33 sn, yükleme açma 18,6 sn, parçanın yazması 16,6 sn,
parça isteğinin tamamı 37 sn) ve sonra 503 aldı. Parçanın yazması 10:22:37,6Z'de başarısız oldu (4010), ama yanıt
10:22:55,7Z'de gitti: yazma hatasından 18 sn, düğümün 4000'inden 23 sn sonra. Bu 18 sn'yi log açıklamaz. Hata yolu
(`FileUploads`, parçanın alınması) yazıcıyı kapatır, yani ölü paydaki tutamacı eşzamanlı kapatır, sonra gövdenin kalanını
okur. Gövdenin kalanı 2 MiB/sn'lik öykünmeyle birkaç saniyedir; en olası açıklama kapatmanın ikinci bir SMB beklemesidir
(gösterilmedi). Yoldaki bir parça böylece bir değil yaklaşık iki SMB beklemesi öder; `docs/operations.md` 13.2'deki "o bekleyişi istekler değil denetim öder"
sözü bu ilk saniyeler için doğru değildi (düzeltildi). Düğüm bildikten sonra dosya istekleri 503'ü hemen alır. Bu bekleyiş
o anda paya dokunan istekleri ve her biri için havuzdan bir iş parçacığını tutar (1); bu koşularda aynı anda en çok iki istek
bekledi. (4) Dönüşte düğüm bir koşuda
5,0 sn'de, ötekinde 26,5 sn'de (bir denetim aralığından uzun) öğrendi; belge "en geç bir denetim aralığında" diyordu
(düzeltildi). Kodda (`FileShareMonitor.ProbeOnceAsync`) önceki denetim SMB'de hâlâ bloklanmışken gelen tik yeni bir denetim
başlatmaz ve payı erişilemez tutar; dönüş, bloklanmış çağrı SMB'nin kendi süresiyle dönene kadar, sonra en çok bir aralık
gecikir. (b)'de kural 10:36:01,3Z'de kalktı, 10:36:12,8Z'deki tik geçmedi, 10:36:27,8Z'deki 31 ms'de geçti; o tikte
denetimin atlandığı mı, yeni bir denetimin zaman aşımına mı düştüğü logdan ayrılamaz. Üst sınırı bizim zaman aşımımız değil
SMB'ninkidir. İstemcinin bekleyişi buna en çok bir bekleme aralığı
ekler (bu koşularda 24,5 ve 4 sn). (5) `doctor`'ın kendi kimliğiyle denetiminin süre sınırı yoktur: sessizliğin başında 6,9 ve
9,7 sn bekledi, sonra Windows'un olumsuz önbelleğinden 17–22 ms'de döndü.

### 12.3 Sağlayıcının okuduğu ve tek çağrının tavanı (kriter 3, K8)

Pay düğümün kendi payıydı (UNC yoluyla) ve **ürünün kendi taramasının karar verdiği düzendeydi** (11.4 (ii)): klasör
gerçek zamanlı taramanın dışında, yerel yoluyla ve UNC adıyla (tek klasör için iki dışlama girdisi; 10:42:16Z ve 10:42:17Z'de
eklendi, 10:45:26Z ve 10:45:27Z'de kaldırıldı, önce 0, sonra 0 dışlama). Dosyalar düğümün içinden, ürünün yükleme yolundan bir
deneme kullanıcısınca yüklendi ve mesaja bağlandı. Süre, düğümün kendi ölçerinden: `yanki.files.scan_duration` (yalnız
sağlayıcı çağrısı) ve `yanki.files.check_duration` (okuma, SHA-256 ve tarama), her dosya ayrı bir saniyelik aralıkta tek
değer (`count=1`).

| Dosya (rastgele, zararsız) | Sağlayıcı çağrısı | Denetimin tamamı | Sonuç |
|---|---|---|---|
| 1 MiB, üç kez | **13,8 / 5,7 / 5,8 ms** | 28,5 / 15,1 / 14,3 ms | temiz (üçü) |
| 100 MiB, üç kez | **146,0 / 146,4 / 142,2 ms** | 275,7 / 281,6 / 273,0 ms | temiz (üçü) |
| 128 MiB (134.217.728 bayt), bir kez | **175,8 ms** | 342,5 ms | temiz |

Sağlayıcı çağrısının süresi arabelleğin boyutuyla doğrusal büyüdü: çağrı başına birkaç ms sabit, sonra yaklaşık
0,7–0,9 GiB/sn (ortancalarla 1 MiB'tan 100 MiB'a 0,7, 100'den 128 MiB'a yaklaşık 0,9 GiB/sn; sabit kısım yaklaşık 4 ms; doğru orantılı değil: 100 kat bayt yaklaşık 25 kat süre); ön çalışmanın tavanın üstünde
gördüğü 3–5 ms'lik "okumadan geçirme" bu boyutlarda yoktur. Bu, sağlayıcının arabelleği okuduğunun süreden çıkarımıdır,
bir algılama değildir.

**Tavanda sınama metni.** Dosya sınırı yönetici API'siyle (panelin yolu) en büyük değere, 134.217.728 bayta çevrildi.
Rastgele baytlardan, son 68 baytı sınama metni olan 134.217.728 baytlık bir dosya yüklendi ve mesaja bağlandı (iki kez: ilk
denemede yardımcı betiğim yüklemeden ve bağlamadan sonra okuyanlar adımında bir değişken hatasıyla durdu, aynı yükleme bir kez
daha yapıldı; iki dosyanın sonucu aynı).

| Ne | Görülen |
|---|---|
| Sonuç | **İkisi de temiz** (`scan_status` 1, `scanned_by` düğüm; kayıt 10:43:16,7Z ve 10:44:09,8Z, sonuç 0,7 ve 0,9 sn sonra); ikisi de bir mesaja bağlandı ve indirilebilir durumdaydı (indirilmedi) |
| Olay 4301, `file.harmful` denetim satırı | **Yok** |
| Defender (düğüm) | Hiçbir olay; koruma geçmişi değişmedi |
| Payda | İki dosya `files\` altında, 134.217.728 bayt (temizlikte payla birlikte silindi) |
| Bu iki çağrının süresi | Kaydedilmedi (ölçer çıktısı yardımcının hatasıyla kayboldu); aynı boyuttaki zararsız dosyanınki 175,8 ms |

**Sonuç: ürünün kendi taraması, dosyanın sonundaki sınama metnini tek çağrının tavanında bulmadı ve dosyayı "temiz"
bitirdi.** Bulunan: arabelleğin tamamı sınama metniyken (68 bayt) her kanıt (10:17:30Z hizmetin, 10:48:30Z yöneticinin).
Bulunmayan: 134.217.728 baytlık arabelleğin son 68 baytı (bu tur); 69 bayt, 4 KiB, 1 MiB, 100 MiB ve 128 MiB'ın sonu (10.3 (b),
motorun önceki sürümüyle, `doctor`'ın kanıtı olarak). Bu, sınama dosyasının yayımlanan tanımıyla uyumludur (metin dosyanın
başında durur) ve `docs/operations.md` 14.1'in "hiçbir sınama, bir arabelleğin içindeki zararlı bir parçanın her boyutta
algılandığını göstermez" sözünü doğrular; ama kriter 3'ün ve planın 6. riskinin ("tarama sessizce temiz diyebilir")
laboratuvarda gösterilmesini istediği şey **gösterilemedi**: sağlayıcının büyük bir arabelleğin içindeki zararlı içeriği
bulduğu, zararsız sınama metniyle gösterilebilen bir şey değildir. Görevin kuralı gereği bu bölüm burada durdu: tavanın
üstündeki dosyanın ne olduğu (politika yazımı `400`, açma `422 limit_exceeded`, `docs/operations.md` 13.8) bu turda
sınanmadı. Lidere bildirildi (12.7).

### 12.4 Geçerli kanıt yokken zararsız dosya, bugünkü derleme (K5)

Pay düğümün kendisinde, gerçek zamanlı koruma kapsamında (dışlama kaldırılmıştı). `Yanki:Files:ScannerProofAutomatic` =
`false` (`appsettings.Local.json`), yeniden başlatma, saklı kanıt silindi (10:46:06Z); 30 sn sonra olay **4303** ("no proof
was made on this node"); `doctor` `files-scanner` **Error** ("No valid scanner proof on this node … Run 'yanki doctor
--prove-scanner'"), `proofRenewal: off`. Varsayılan politika ("taranmadan indirilebilir" kapalı).

| Adım | Görülen |
|---|---|
| 1 MiB'lık zararsız dosya (10:47:44Z) | **taranmadı** (`scan_status` 4, ayrıntı `no-proof`), son parçadan 0,9 sn sonra; bağlandı (FILE mesajı) |
| Gönderen ve öteki üye | Geçmişte FILE mesajı, eki **taranmadı**, `hasPreview` false; indirme **409** `file_unavailable`; önizleme 404 |
| Üye olmayan | Geçmiş, indirme, önizleme, yükleme durumu 404 |
| Yönetici | Admin panelinin **taranmayan** listesi dosyayı gösterdi (`detail no-proof`, düğüm); `doctor` `notScannedLast24h: 1` |
| Kanıt yenilendi | `doctor --prove-scanner` (yönetici, 10:48:30Z): algılandı, çıkış 0, 1,5 sn; `scanner_proofs` yeni satır; Defender'da 1116 (kaynak AMSI, kullanıcı komutu çalıştıran hesap); `files-scanner` OK |
| İkinci 1 MiB'lık dosya | **temiz**, 0,24 sn; iki üye de indirdi (200) |
| İlk dosya sonra | Yine **taranmadı**, indirme yine 409: kanıttan önceki dosya yeniden taranmaz (`docs/operations.md` 14.5) |

Kendiliğinden yenileme sonra yeniden açıldı (anahtar kaldırıldı, yeniden başlatma; geçerli kanıt durduğu için yeni kanıt
yapılmadı). Bu, 10.3 (c)'nin tarama paketinden önceki derlemedeki gösterimini bugünkü derlemede yeniler: kanıtsız düğüm dosyayı
"taranmadı" bitirdi. Dosyanın kanıtsız düğümde de sağlayıcıya verildiği bu koşuda **gözlenmedi** (o dosya için ölçer ya da
log satırı alınmadı); kodun (`FileCheckProcessor`: kayıtlı bir sağlayıcı varsa kanıt olsun olmasın tarar, "algılanmadı"yı
kanıtsız `no-proof` sayar) ve `docs/operations.md` 14.1'in ("Kanıt yokken de tarama yapılır") söylediğidir.

### 12.5 Yedek sırası gerçek bir SMB payında (`docs/operations.md` 13.4, 7)

Pay yeniden SQL sunucusundaki paydı (`ShareUnc` geri çevrildi, yeniden başlatma). 300.000 baytlık üç zararsız dosya mesajı:
"önce" yedekten önce, "arada" veritabanı yedeğiyle payın kopyası arasında, "sonra" ikisinden sonra.

| Adım | Sonuç |
|---|---|
| 1. `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM, INIT` (10:50:18,6Z) | 348 ms (10,1 MiB, sıkıştırılmış 0,8 MiB); `RESTORE VERIFYONLY` geçti |
| Arada | "arada" dosya mesajı (10:50:21Z), temiz |
| 2. Payın kopyası, UNC yolundan | `robocopy \\<sql>\<pay>$ <düğümde bir klasör> /MIR /COPY:DAT /DCOPY:DAT`: 6 dosya, 107,6 MiB, 0,19 sn |
| Sonra | "sonra" dosya mesajı (10:50:23Z); 62 mesaj, 18 ek satırı; üç dosya da payda ve iner (SHA-256 aynı) |
| Geri yükleme 1. `Stop-Service` | 30,3 sn (boşaltma), çıkış kodu 0 |
| 2. `RESTORE DATABASE … WITH REPLACE, RECOVERY` | 520 ms (tek tam yedek, log zinciri yok) |
| 3. Pay kopyadan (`robocopy … /MIR` UNC yoluna) | "sonra"nın dosyası fazla (`*EXTRA File`) olarak silindi |
| 4. İndeks klasörünün içi | 6 girdi silindi; korumalı ACL kaldı |
| 5. `Start-Service`, `doctor` | `/readyz` 200 2 sn sonra; yeni indeks kuşağı; `doctor` 0 Error (iki Warning: iki günlük sertifika, arama düğümü yeniden kuruyor) |
| Sonra | 60 mesaj, 16 ek satırı |
| "önce" | Satır var, dosya payda, öteki üye indirdi: **200**, SHA-256 aynı |
| "arada" | **Satır yok, dosya payda** (SHA-256 aynı); indirme 404. Satırsız bir son dosya (13.4, 2. madde) |
| "sonra" | Satır yok, dosya yok; indirme 404 |
| Süpürücünün sayması | Açılıştan bir saat sonraki ilk listede (11:54:16Z) olay **4072** (Warning): "found 1 files under files/ that no attachment row names; they are kept"; dosya silinmedi |

Belgenin söylediği oldu: veritabanından sonra alınan pay kopyası, geri yüklenen veritabanındaki her ek satırının dosyasını
taşıdı; iki yedek arasında tamamlanan dosya satırsız kaldı ve indirilemez; ikisinden sonra yazılanın hem satırı hem dosyası
gitti. Log yedeği zinciri gösterilmedi.

### 12.6 Gösterilmeyenler (bu turdan sonra)

- Gerçek zamanlı koruma kapalıyken ya da edilgen kipteyken AMSI'nin yanıtı: bir Defender anahtarı ister, kimse izin vermedi
  (`docs/operations.md` 14.3 buna göre düzeltildi).
- Sağlayıcının bir arabelleğin içindeki zararlı içeriği bulması (12.3): zararsız sınama metniyle gösterilemez.
- Tavanın üstündeki dosyanın reddi (12.3'te görev gereği durdu); sağlayıcının bu motorda (1.1.26110.6) 128 MiB'ın üstündeki
  arabelleği okumadan geçirmesi (tavan ön çalışmanın ölçümüne dayanır; 12.7); takılan kanıt çağrısı (4323).
  *(2026-12-13, lider: ilk ikisi aynı gün bir sonraki turda ölçüldü ve kapandı, 13.4; takılan kanıt çağrısı açık kalır.)*
- Açık bir SMB oturumunda yanıt vermeyi bırakan sunucu (12.1: kural bağlantıları düşürdü); düğüm makinesinin kendisinin gitmesi.
- Dosya sunucusu sessizken aynı anda çok sayıda dosya isteği: her biri beklerken havuzdan bir iş parçacığı tutar (12.2 (1));
  bu turda aynı anda en çok iki istek bekledi. *(2026-12-14, kapanış denetiminin üçüncü bölümünden: bu, ürünü iki
  düzeltmeden önce anlatır. `m4-share-silence` ve `m4-share-writes`'tan (2026-12-13) beri paya giden her çağrı deponun kendi
  iş parçacıklarındadır; gerçek bir SMB sunucusunda 200 istekle 15.4'te gösterildi (havuzun hiçbir iş parçacığı paya giden bir
  çağrıda görülmedi, sohbetin onay ortancası 2,3 ms), yerelde 17.2 ve 17.3'te.)*
- DFS ad alanı ve hedef değişimi; birden çok düğüm; gMSA (hizmet LocalSystem).

### 12.7 Lidere bildirilenler

1. **Tavanda sınama metni bulunmadı, dosya "temiz" bitti** (12.3): kriter 3'ün ve risk 6'nın laboratuvar karşı önlemi
   (`docs/m4-plan.md` bölüm 4, 8. madde: "tek çağrının tavanında sınama metninin bulunması") bu yoldan gösterilemez; 10.3 (b)
   bunu önceden gösteriyordu (68 bayttan büyük hiçbir arabelleğin sonundaki metin bulunmadı), yani bu adım yalnız düşebilirdi.
   Sağlayıcının okuduğu yalnız süreden görünür, ve tavanın kendisi (128 MiB) hâlâ ön çalışmanın ölçümüne dayanır: 175,8 ms
   tavanda bir okumayı gösterir, tavanın üstünde okumadan geçirmeyi bu motorda hiçbir şey göstermez. Karar liderindir: planın
   maddesinin ve kriterin laboratuvar yarısının dili (okumayı süreyle göstermek), ve 128 MiB'ı tutmak için tavanın üstünde
   zararsız bir süre ölçümünün (örneğin düğümde 129 MiB'lık zararsız bir arabellekle doğrudan bir AMSI çağrısı) gerekip
   gerekmediği. Plan ve kriter bu kararı bekler; bu kayıt onu verilmiş saymaz. *(2026-12-13, lider: karar planın "`m4-lab3`
   birleşti" girdisindedir, karar 2; tavanın üstündeki ölçüm 13.4'te yapıldı: 129 ve 192 MiB 3–5 ms'de geçirilir.)*
2. Sessizliğin ilk saniyelerinde dosya istekleri SMB'nin süresi kadar bekler ve her biri bu sürede havuzdan bir iş parçacığı
   tutar (12.2 (1), (3)). Aynı anda en çok iki bekleyen istekle sohbet ve hazır olma etkilenmedi, ama `/readyz`'in iki
   yarım saniyelik yanıtı ve havuz kuyruğunun 9'a çıkması sıkışmanın ilk izleridir; meşgul bir düğümde çok sayıda eşzamanlı
   dosya isteğiyle sohbetin durmadığı **gösterilmedi**, bu yüzden "ürün kusuru değil" denemez. Karar liderindir: eşzamanlı
   istekli bir koşu mu, ürün değişikliği mi (paya açma ve yazmayı denetimin zaman aşımıyla sınırlamak, ya da bir dosya çağrısı
   bu süreyi aşınca payı hemen "erişilemez" saymak), ya da ikisi. Belge (`docs/operations.md` 13.2) yalnız gösterileni söyler.
   *(2026-12-14, kapanış denetiminin üçüncü bölümünden: lider ürün değişikliğini seçti ve ikisi birleşti: `m4-share-silence`
   (paya giden her çağrı deponun işçilerinde, sınırı aşan ilk çağrı 503 verdirir ve payı o an işaretler) ve `m4-share-writes`
   (okuma ve yazmayı başlatan çağrı da kendi G/Ç yolunda). Yerelde 17.2 ve 17.3'te, gerçek bir SMB sunucusunda 200 istekle
   15.4'te gösterildi: sohbet ve hazır olma etkilenmedi, havuzun hiçbir iş parçacığı paya giden bir çağrıda görülmedi.)*
3. Dönüşü fark etmek bir denetim aralığından uzun sürebilir (26,5 sn; 12.2 (4)): SMB'de bloklanmış bir denetim dönene kadar
   yenisi başlamaz, yani sınır SMB'nin zaman aşımıdır; belge düzeltildi.
4. **238bea2d derlenmiyordu**: `dotnet publish` (ve CI'ın derlemesi) NU1903 ile düştü, `Microsoft.Bcl.Cryptography`
   10.0.2 için yeni bir güvenlik bildirimi. Paket sürümleri bu paketin değil. (`main`'de `m4-deps-advisory` ile, 198fc186,
   paket 10.0.16'ya çekilerek düzeltildi.)
5. Gözlem: yoldaki parçanın yazması başarısız olduktan sonra yanıt 18 sn daha gecikti (12.2 (3)); büyük olasılıkla hata
   yolunda yazıcının ölü paydaki tutamacı kapatması ikinci bir SMB beklemesidir. Düğüm payın gittiğini zaten bildiği halde paya
   bir çağrı daha yapılır. Ürün değişikliği gerekip gerekmediği liderindir. *(2026-12-14, kapanış denetiminin üçüncü
   bölümünden: `m4-share-silence`'tan (2026-12-13) beri pay bilinen kesintideyken tutamacın kapatılması işçiye bırakılır ve
   beklenmez, yani ikinci SMB beklemesi yoktur (`docs/operations.md` 13.2). Bu yalnız sınamayla gösterildi
   (`ShareBlobStoreSilenceTests`); 15.4'ün laboratuvar koşusu bu davranışı ayrıca okumadı.)*
6. **Laboratuvarda güvenlik duvarı değişikliği kaldı** (12.8): pay açılınca Windows SQL makinesine on bir açık gelen kural
   ekledi ve on bir kuralın profilini değiştirdi, düğümde birer. Görevin izin vermediği bir değişikliktir; geri almak sahibin
   sözünü ister. Karar liderindir.

### 12.8 Laboratuvarda kalanlar

Temizlikten sonra (12:07Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi ürünün hiçbir izini bulmadı: bizim
güvenlik duvarı kuralımız, iki dışlama girdisi (önce 0, sonra 0), servis, klasörler, ürünün kuralı, sertifika, iki pay ve
klasörleri, veritabanı, yedek dosyası ve yedek/geri yükleme geçmişi satırları (1 ve 1, sonra 0), giriş, birim yok. Kalanlar:
- **Bu turun bıraktığı bir güvenlik duvarı değişikliği**: payları açınca Windows'un eklediği ya da değiştirdiği paylaşım
  kuralları. SQL makinesinde on bir yeni, GUID adlı, Domain profilinde açık gelen kural ve on bir "V2_1" kuralın profil
  değişikliği (29'dan 40 açık kurala; 44'ten 55 kurala); düğümde bir yeni kural ve bir profil değişikliği (44'ten 45 kurala).
  Görev SQL makinesinde hiçbir güvenlik duvarı değişikliğine izin vermiyordu ve önceki turların kurallarının bulunduğu gibi
  bırakılmasını istiyordu: laboratuvar bu bakımdan bulunduğu gibi bırakılmadı. Kaldırmak da bir güvenlik duvarı değişikliğidir
  ve sahibin sözünü ister; karar liderindir (12.7). Sonraki bir tur kuralları `New-SmbShare`'den önce kaydedip temizlikte geri
  koyabilir ya da kilometre taşı boyunca tek bir payı tutabilir. Rol hizmeti iki makinede zaten kuruluydu (11.7) ve kuruludur.
- Defender'ın öğeleri: düğümde iki yeni koruma geçmişi öğesi (hizmetin ve yöneticinin kanıtı; toplam 14), onların 1116/1117
  olayları ve dışlamaların dört 5007 olayı. SQL makinesinde yeni öğe yok (toplam 1).
- Laboratuvar hesabının geçici klasöründeki üç eski MSI günlüğü (bölüm 10.4; liderin).
## 13. Laboratuvar: masaüstü uygulaması bir sunucu istemcisinde (çıkış kriterinin 6. satırı, 5. satırın laboratuvar ayağı)

Kriterin 6. satırı (internete çıkışı olmayan makinede sessiz kurulum, üç ağ yapılandırması, CA'lı https düğüm) ve 5. satırın
laboratuvar ayağı (gerçek bir makinede imzalı güncelleme; standart hesabın yükseltme istemeden kullanıcı kapsamlı
güncellemesi) ilk kez bir CI koşucusu olmayan makinede denendi (K2b; sahibin yanıtı 2026-12-13: "sunucu işletim sisteminde
deneyin", ardından laboratuvarın geliştirme makinesi verildi). 2026-12-13, 12:29–13:40 UTC. Ham günlükler ve yardımcı
betikler laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir; bu bölüm onların özetidir.

### 13.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| **Sapma: işletim sistemi** | İstemci **Windows Server 2025 Datacenter** (26100), Windows 10/11 değil: laboratuvarda istemci sürümü yoktur |
| **Sapma: tek istemci** | Üç yapılandırma ve iki kurulum türü için tek istemci makinesi (alan üyesi, 6 GB); her durum temiz başladı (ürün kaldırıldı, kullanıcının veri klasörü silindi) |
| **Sapma: etkileşimli oturum yok** | İstemcide kimse oturum açmamıştır (`quser`: "No User exists"). Uygulama, bir PowerShell Direct oturumundan sınama kullanıcısı olarak başlatıldı ve **oturum 0'da** çalıştı (pencere kurulur, kimse görmez); sürülmesi WebView2'nin DevTools kapısından (127.0.0.1) oldu. Ekranda kişi gerektiren hiçbir şey gösterilmedi (13.6) |
| **Sapma: sertifika ve anahtar** | Betikle üretilmiş atılabilir bir kök (CA, yol uzunluğu 0; sertifika hizmeti yok); altında düğümün https sertifikası ve iki kod imzalama sertifikası; P-256 güncelleme anahtarı (Windows'un yazılım anahtar deposunda, dışa aktarılamaz). Hepsi düğüm makinesinin `LocalMachine\My`'sinde; kökün özel anahtarı yapraklar üretilir üretilmez silindi. İstemci kökün açık sertifikasına **yalnız makine deposunda** (`LocalMachine\Root`) güvendi. İmzalar (ikililer, paketler, güncelleme zarfları) yalnız laboratuvarda atıldı; geliştirme makinesine yalnız açık değerler (anahtarın SubjectPublicKeyInfo'su, imzalayanın sabiti) geldi |
| **Sapma: anahtarın yeri** | Güncelleme anahtarı imza için düğüm makinesindeydi (`yanki updates sign --store LocalMachine`); `docs/operations.md` 15.1 anahtarın düğümde durmamasını ister. CI koşucusunda da anahtar düğümle aynı makinededir |
| **Sapma: alan** | Üç makine de alan üyesidir: "alan üyesi olmayan makinede form" için makine yoktur (13.3'te form, belgeli oturum kapatma yoluyla) |
| **Sapma: sunucu** | Tek düğüm, LocalSystem, SQL Server 2022 (16.0.4325.4); dosyalar düğümün yerel klasöründe (bu turda SMB payı açılmadı: Windows'un paylaşım kurallarına dokunulmasın diye); sınama düğümü `docs/pilot.md` 3'teki yolla kuruldu, `Install-Yanki.ps1` 0, `doctor` 0 Error (yalnız sertifikanın kısa ömrü uyarı) |
| Yapı | `main` 317062c2. Düğüm: `pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish` (denetim anahtarı verilmeden derlendi). Masaüstü: ürün derlemesi (deneme özelliği yok), araç zinciri 1.99.1; **A = 0.0.65535** (sürüm bu çalışma ağacında indirildi, derlemeden hemen sonra `git` ile geri alındı), **B = 0.1.0**; ikisine de turun açık değerleri derlendi |
| **Sapma: derleme ve imza yolu** | CI işinde (`Build-DesktopCiPackages.ps1`) derleme, paketleme ve imza tek makinede, SDK'nın `signtool`'uyla (`/fd SHA256`, zaman damgasız) yürür. Burada iş bölündü: iki ikili geliştirme makinesinde derlendi (imzasız), laboratuvarda PowerShell'in `Set-AuthenticodeSignature`'ıyla (SHA-256, **zaman damgası yok**) imzalandı, geri getirilip burada `wix` ile paketlendi (`Build-DesktopMsi.ps1`'in 4. adımı gibi), paketler (A, B ve B'nin öteki imzalayanla imzalanmış kopyası) yine laboratuvarda aynı komutla imzalandı. İmzanın türü (SHA-256 Authenticode, zaman damgasız, aynı zincir yapısı) işinkiyle aynıdır; aracı farklıdır |
| İstemci | WebView2 Runtime 158.0.4370.61 (makine kapsamında, önceden kurulu); kabuğun ürün ikilisi; Node 24 ve depodaki `playwright-core` kopyalanıp kendi klasöründen çalıştırıldı (kurulum yok) |
| İnternetsiz | İstemcide bizim tek giden engelleme kuralımız: laboratuvarın kendi alt ağı dışındaki her IPv4 adresi ve 2000::/3 (13.2'nin her durumu bu kural açıkken koştu) |
| Ürün ilkeleri | `AuthServerAllowlist` = düğümün adı (bölge ayarı yerine, `docs/operations.md` 16); `UseSystemProxyResolver` = **0** (13.5 (1): varsayılanla sayfa yüklenmedi); bir durumda `ServerUrl`. WebView2'nin `AdditionalBrowserArguments` ilkesi DevTools kapısı için (CI turundaki gibi). Hepsi turdan önce yoktu, sonra yine yok |

### 13.2 Kriter 6: üç yapılandırma, internetsiz, makine kapsamında

Her durum: (1) laboratuvar hesabı (yükseltilmiş) `msiexec /i A /qn ALLUSERS=1 SERVER_URL=https://<düğüm>:8443/` (PAC durumunda
`SERVER_URL` yok, adres `ServerUrl` ilkesinden); (2) standart sınama kullanıcısı (yönetici değil, orta bütünlük; kendi PowerShell
Direct oturumu) kendi `HKCU` İnternet ayarlarına yapılandırmayı yazar (açık proxy: `ProxyServer 127.0.0.1:8888`; PAC:
`AutoConfigURL http://127.0.0.1:8889/lab.pac`; PAC yalnız düğümün adını proxy'ye gönderir), deponun sınama proxy'si
(`harness/cutproxy.ts`'in kopyası: düğümün adına izin veren ve her tüneli günlüğe yazan küçük bir uyarlama) çalışır, uygulama
başlar; (3) sürücü: oturum, sohbet, bir mesaj her yöne (öteki kişi düğüm tarafında başka bir sınama kullanıcısının API ve
WebSocket oturumu), bir dosya her yöne, IndexedDB ve localStorage'a bir işaret; (4) kabuğun kendi güncelleme bakışı; (5) BT'nin
güncellemesi: `msiexec /i B /qn ALLUSERS=1` A çalışırken; (6) B'de oturum, işaret ve eski mesaj.

| | (a) Doğrudan | (b) Açık proxy | (c) PAC, adres ilkeden |
|---|---|---|---|
| Sessiz kurulum | 0, ~1,0 sn | 0, ~1,0 sn | 0, ~1,0 sn; kurulum `ServerUrl` yazmadı, uygulama adresi ilkeden aldı |
| Sertifika | Düğümün sertifikası yalnız makine deposundaki köke zincirlendi (kök eklenmeden önce istemciden `/readyz` "trust relationship" hatası, sonra 200; hiçbir istisna yok) | aynı | aynı |
| Sessiz oturum | Düğüm oturumu kabuğun `process.start` satırından ~0,45 sn sonra açtı; düğümün oturum listesinde `authMethod` **`kerberos`**, istemcinin adresinden, oturum açma sayfası görülmeden | aynı (`kerberos`) | aynı (`kerberos`) |
| Mesaj | Masaüstünden giden düğümün geçmişinde (gönderen sınama kullanıcısı); öteki kişinin WebSocket'le gönderdiği masaüstünün açık sohbetinde göründü | aynı | aynı |
| Dosya, masaüstünden | 3 MiB (istemcide üretilmiş rastgele bayt) uygulamanın dosya seçicisiyle yüklendi, mesajla gitti; öteki kişinin indirdiği **SHA-256 eşit**, durum `CLEAN` | eşit | eşit (öteki kişinin indirmesi tarama bitene kadar üç kez 409 aldı, sonra 200) |
| Dosya, masaüstüne | 2 MiB (düğümde üretilmiş) mesajla geldi; uygulamanın indirme bağlantısıyla kabuğun indirme yolundan kullanıcının İndirilenler klasörüne indi, **SHA-256 eşit** | eşit | eşit |
| Trafiğin yolu (istemcinin TCP bağlantıları ve sahip süreçleri) | Düğüme 8443'ten bağlantılar WebView2'nin süreçlerinde; proxy'ye hiç | Düğüme bağlantılar **yalnız proxy sürecinde** (node), WebView2'nin bağlantıları yalnız 127.0.0.1:8888'e; proxy günlüğü: düğüme 12 tünel (kapananlarda ~3,2 MB yukarı, ~2,6 MB aşağı), başka hedefe tünel yok | Düğüme bağlantılar yalnız proxy sürecinde; PAC dosyası 5 kez istendi (WebView2'nin kimliğiyle); 11 tünel, hepsi düğüme |
| Düğümün gördüğü | Her oturum ve istek istemcinin adresinden (oturum listesi) | aynı adres (proxy istemcide çalıştı; ayrım yukarıdaki süreç sahipliğidir) | aynı |
| İnternetsiz | Kural açıktı; kural eklendikten sonra bir internet adresine TCP ve bir adla HTTPS denemesi başarısız, düğüm 200. Kanıt **anlık örneklemelerdir**: her durumda birkaç anda (oturum, mesaj, dosya, bakıştan sonra, B gibi adımlarda) istemcinin TCP bağlantı listesi; bunlarda bizim hiçbir sürecimizin laboratuvar ağı dışına bağlantısı yok. Kuralın sayaçları ya da güvenlik duvarı günlüğü kullanılmadı: iki örnek arasında açılıp kapanan kısa bir bağlantı görülmezdi (kural engellemiş olurdu, ama engellenen denemeler de kaydedilmedi). Kuraldan önce kurulmuş iki Windows bağlantısı (svchost, Defender çekirdek hizmeti) kural eklendikten sonra bir süre açık kaldı (kural yalnız yeni bağlantıları keser, kurulmuş akışları kesmez), sonra görülmedi | Örneklemeler ve proxy'nin günlüğü: WebView2'nin Microsoft'a bağlanma denemeleri proxy'ye geldi ve reddedildi (`config.edge.skype.com` 4, `odc.officeapps.live.com` 4, `edge.microsoft.com` 1) | PAC'ın "DIRECT" dediği aynı denemeler kurala takıldı |
| Güncelleme bakışı | Açılıştan 79–110 sn sonra (üç durumda); bildirim **WebView2'nin yolundan** (`route: devtools`), 200, sıra 1, B'yi sunuyor; makine kurulumu olduğu için `update.not-installing` "installed for the machine" (tasarım, `docs/operations.md` 15.7 adım 4); hiçbir şey indirilmedi | aynı (`devtools`, proxy'den) | aynı (`devtools`, PAC'la proxy'den) |
| BT'nin güncellemesi A çalışırken | `msiexec /i B /qn ALLUSERS=1` **0** (~1,0 sn), kurulu dosya 0.1.0; **A kapatılmadı**: MSI günlüğü "RESTART MANAGER: Failed to shut down all applications in the service's session. Error: 351"; A eski görüntüsüyle çalışmayı sürdürdü (3010 yok) | aynı | aynı |
| B | Kullanıcı A'dan çıkıp yeniden açınca süreç 0.1.0 (`process.start`); **aynı oturum** (oturum kimliğinin özeti A'dakiyle aynı, yeniden giriş yok), **işaret** IndexedDB'de ve localStorage'da, uygulamanın kendi veritabanı yerinde, eski mesaj görünüyor | aynı | aynı |

Aynı kurulumla 13.3'te bir kez daha (B makinede, doğrudan) form ve eski sürüm reddi görüldü. Önceki denemeler (betik hataları:
anahtarın yanlış iletilmesi, kökenin büyük harfi, eski proxy kopyası; ve 13.5 (1)'in takılması) aynı yerde yeniden koşuldu ve
bu tabloya girmedi; PAC'ın ilk denemesinde PAC dosyası sunulmadı ve WebView2 doğrudan gitti (PAC alınamayınca doğrudan).

### 13.3 Kriter 5'in laboratuvar ayağı ve form

- **Standart hesabın kullanıcı kapsamlı kurulumu gösterilemedi.** Yönetici olmayan sınama kullanıcısının
  `msiexec /i … /qn SERVER_URL=…` (kullanıcı kapsamı, varsayılan) kurulumu **1625** ile bitti ("This installation is
  forbidden by system policy"). MSI günlüğü: `Machine policy value 'DisableMsi' is 1` (ilke anahtarı istemcide yoktu),
  "MSI_LUA: Package is a dual mode package and is being installed in Per-User mode. No elevation is required." ardından 1625.
  Microsoft'un "DisableMSI" sayfası: değer 1'de "Non-elevated per-user installations are blocked. Per-user elevated and
  per-machine installs are allowed"; ilke yokken sunucu Windows'unda yönetilmeyen kurulumlar engellidir, istemci
  Windows'unda değil. Yani **Windows Server'da yükseltilmemiş bir kullanıcı paketi kendine kuramaz** ve kendini
  güncelleyemez; bu, Windows 10/11'deki davranışın sınaması değildir. İlkeyi değiştirmek (DisableMSI = 0) görevin izin
  verdikleri arasında değildi; yapılmadı. Bu yüzden standart kullanıcının kullanıcı kapsamlı kurulumu, kendi güncellemesi
  ve "yükseltme istemi olmadan" **gösterilmedi**. Kanıt: kurulumun günlüğü; oturumun belirteci (Administrators üyesi değil,
  "Medium Mandatory Level").
- **Yükseltilmiş kullanıcı kapsamlı kurulum denenmedi.** Aynı sayfaya göre değer 1'de yükseltilmiş kullanıcı kapsamlı kurulum
  engelli değildir; bu turdaki tek kullanıcı kapsamlı deneme yukarıdaki yükseltilmemiş denemedir, 13.2'nin bütün durumları
  makine kapsamındadır. Yani 6. satırın kullanıcı kapsamlı kurulumu ve kabuğun kendi güncelleme turu üç yapılandırmada (bulma,
  iki imzanın ve sabitlenmiş imzalayanın doğrulanması, iki indirme yolu, `msiexec` devri, B olarak açılma) ile öteki
  imzalayanın reddi bu makinede yükseltilmiş bir hesapla **gösterilebilirdi, gösterilmedi**; bunun için yeniden bir koşu
  gerekir ve kararı liderindir (13.7). Öyle bir koşu yükseltilmiş diye yazılır ve yalnız 6. satıra sayılır, 5. satırın
  standart kullanıcı maddesine sayılmaz.
- **İmzalar istemcide**: üç paketin Authenticode imzası istemcide `Valid` (A ve B turun imzalayanı, B'nin kopyası öteki
  imzalayan); düğümde (köke güvenmeyen) okunduğunda "UnknownError". Kabuğun paket denetimi (imzalayanın sabiti) indirme
  olmadığı için çalışmadı.
- **Eski sürüm reddi** (makine kapsamı, doğrudan): B çalışırken A, güncelleme anahtarıyla sıra 2 olarak imzalanıp yayımlandı
  (`yanki updates publish` 0; komutun kendi notu: "desktops already on it or above do not install 0.0.65535"). B'nin bakışı:
  `update.refused`, `step: manifest`, `reason: older than the running version`, `offered 0.0.65535`, `running 0.1.0`;
  hiçbir şey indirilmedi (kabuğun indirme klasörü yok). Değiştirilmiş paket, bilinmeyen anahtar ve öteki imzalayan
  **gösterilmedi**: ilk ikisini düğüm yayımlamaz (boyut, SHA-256 ve `TrustedKeyIds` denetimi), üçüncüsü indirme ister (yükseltilmiş
  kullanıcı kapsamlı kurulumla erişilebilirdi, denenmedi); CI'daki
  tur bunları düğümün önüne konan bir ara katmanla verir, burada öyle bir katman yoktu.
- **Form**: sessiz oturumdan sonra hesap menüsünden "Oturumu kapat"; sayfa `/signin?signout=done`, oturum 401, sessiz deneme
  yapılmadı (ürünün belgeli yolu: kapatmadan sonra sayfa Windows oturumunu kendiliğinden denemez); kullanıcı adı ve parolayla
  form 0,6 sn'de oturum açtı, düğümün listesinde `ldap-bind`. Alan üyesi olmayan makinede form **gösterilmedi** (makine yok).

### 13.4 Tavanın üstü bu motorda (12'den kalan ölçüm)

Düğüm makinesinde, ön çalışmanın yoluyla: `AmsiInitialize`, `AmsiOpenSession`, `AmsiScanBuffer` doğrudan (Windows PowerShell
5.1'den P/Invoke; kurulum yok), **zararsız** rastgele arabellekler, her boyut üç çağrı, yalnız `AmsiScanBuffer`'ın süresi;
Defender platform 4.18.26100.4, motor 1.1.26110.6, imzalar 1.465.72.0, gerçek zamanlı koruma açık. Sınama metni kullanılmadı.

| Boyut | Süre (ms) | Sonuç |
|---|---|---|
| 1 MiB | 15,3 / 2,0 / 1,7 | `S_OK`, `AMSI_RESULT` 1 (algılanmadı) |
| 128 MiB | 181,3 / 176,6 / 175,9 | aynı |
| 129 MiB | 4,0 / 3,2 / 2,8 | aynı |
| 192 MiB | 5,4 / 3,3 / 3,1 | aynı |

128 MiB'ta okumaya zaman harcanır (12.3'ün ürün içinden 175,8 ms'siyle aynı), 129 MiB ve üstünde arabellek birkaç ms'de
geçirilir: ön çalışmanın gözlemi (128 MiB'a kadar okur, üstünü 3–5 ms'de geçirir) bugünkü motorda yinelendi (süreden çıkarım;
bir algılama değil). Bu ve aşağıdaki ret, 12.6'nın açık bıraktığı iki maddeyi (tavanın üstündeki dosyanın reddi; sağlayıcının bu motorda
128 MiB'ın üstünü geçirmesi, 12.7 (1)'in lidere koyduğu) yanıtlar; 12 ve plan bu paketin değildir, maddeyi kapatmak liderindir; `docs/operations.md` 14.1'in "yeniden ölçmedi" cümlesi bu bölümden eskidir (14 bu paketin değil: lidere).
Ürün (bu düğüm, yönetici sınama kullanıcısı): politikaya 129 MiB yazmak **400** (sınır "1 to 134217728"),
128 MiB yazmak 200; politika 128 MiB'ken 128 MiB'lık yükleme açılır (201, sonra iptal), 129 MiB'lık açma **422**
`limit_exceeded`; politika eski değerine (100 MiB) döndü. Tavanın üstündeki bir dosya ürüne hiç giremez.

### 13.5 Görülen ürün kusurları ve açıklar (lidere bildirildi)

1. **Varsayılan proxy çözümleyicisiyle sayfa hiç yüklenmedi.** Kabuğun varsayılanı (`--use-system-proxy-resolver`,
   `docs/operations.md` 16) açıkken, istemcide WebView2'nin düğüme hiçbir bağlantısı olmadı: sayfa `about:blank`'te kaldı
   (`nav.start` var, `nav.done` yok, 45 sn), sayfa içi bir `fetch` 20 sn'de dönmedi, kabuğun güncelleme bakışının WebView2 yolu
   zaman aşımına düştü (`firstPathError: timeout`) ve bildirim WinHTTP'den alındı. Kural kapalıyken (internet açık) de aynı.
   Ürünün kendi ilkesiyle `UseSystemProxyResolver = 0` olunca sayfa hemen yüklendi ve her şey çalıştı (13.2 bu ilkeyle koştu).
   Nedeni bilinmiyor: oturum 0'a, etkileşimli olmayan oturum açmaya ya da sunucu Windows'una özgü olabilir; etkileşimli bir
   oturumda sınanmadı. Bir kurumda böyle olursa uygulama açılmaz; ilke çaredir. Karar liderindir (bayrağın varsayılanı,
   belge, ya da kişili bir makinede yeniden bakmak).
2. **Standart kullanıcı Windows Server'da kendine kuramaz** (13.3): sunucu Windows'unun `DisableMSI` varsayılanı.
   `docs/operations.md` 17.5 1625'i `DisableUserInstalls` ya da `DisableMSI` ilkesine zaten bağlar; eksik olan yalnız sunucu
   Windows'unda ilke anahtarı yokken de bunun böyle olduğudur. Asıl yanlış cümle 17.1'in tablosundaki "yönetici hakkı
   gerekmez, UAC sorusu çıkmaz"dır: sunucu Windows'unda standart kullanıcı için geçmez, bir sunucu notu ister. Uzak Masaüstü
   sunucularında masaüstü uygulamasını kullanacak kurumlar için makine kapsamı gerekir. Belgeye eklenmesi liderindir (17 bu
   paketin değil).
3. **Aynı oturumda (oturum 0) BT'nin makine güncellemesi çalışan uygulamayı kapatamadı** (Yeniden Başlatma Yöneticisi
   351) ama kurulum 0 ile bitti ve dosyayı hemen değiştirdi; eski süreç çalışmayı sürdürdü. `docs/operations.md` 17.5 bu iki
   yol için 3010 ya da kapatıp yeniden başlatma der; burada üçüncü bir durum görüldü (kurucu yönetici hesabı, uygulama başka
   bir kullanıcı, ikisi aynı etkileşimsiz oturumda). Kişi uygulamadan çıkıp açınca yeni sürüm çalıştı. Kişili bir oturumda
   bakılmadı.

### 13.6 Gösterilmeyenler (bu turdan sonra)

- Kullanıcı kapsamlı kurulum ve kabuğun kendi güncellemesi bir sunucu istemcisinde: standart kullanıcıyla `DisableMSI`
  engeller (13.3); yükseltilmiş bir hesapla engel yoktur ama denenmedi (13.3); dolayısıyla 6. satırın "güncelleme turu aynı yoldan geçer"inin paket indirme kısmı (yalnız bildirim aynı yoldan geçti), iki
  indirme yolunun proxy ve PAC'tan geçmesi, WinHTTP yolunun proxy'den geçmesi, kimlik soran proxy (407).
- Değiştirilmiş paket, bilinmeyen anahtar ve öteki imzalayanın reddi (CI'da gösterildi; burada ara katman yok).
- Kabuğun varsayılan çözümleyicisiyle (`--use-system-proxy-resolver`) hiçbir yapılandırma: sayfa proxy'siz doğrudan
  durumda da yüklenmedi (13.5 (1)); WPAD hiç sınanmadı.
- Kişi gerektirenler: tepsiye tıklamada öne gelme, sessiz gösterimden sonraki ilk tıklamada yeniden çizim, gerçek
  bildirimler, sistem tarayıcısı, Yeniden Başlatma Yöneticisi'nin kişinin yükseltilmemiş oturumundaki yeniden başlatması,
  1618 (başka kurulum sürerken). Oturum 0'da bunların hiçbiri anlamlı değildir; gösterilmiş sayılmaz.
- Windows 10/11 istemcisi; alan üyesi olmayan makinede form; ADFS (OIDC); imza anahtarının gerçek bir donanım modülünde
  durması; Grup İlkesi ile dağıtım.

### 13.7 Kriterlerin durumu (bu turun bıraktığı)

- **6. satır**: aşağıdaki her "gösterildi", (a) ve oturum, mesaj ve dosya maddeleri dahil, **yalnız ürünün
  `UseSystemProxyResolver = 0` ilkesiyle** geçerlidir: kabuğun varsayılanıyla sayfa hiçbir yapılandırmada, proxy'siz doğrudan
  durumda da, yüklenmedi (13.5 (1)). "İnternete çıkışı olmayan makinede sessiz kurulum" — makine kapsamında üç
  yapılandırmada gösterildi (13.2; "internetsiz"in kanıtı kural, kuraldan sonraki denemeler, anlık bağlantı örneklemeleri ve
  proxy'nin günlüğüdür, sürekli bir kayıt değil); kullanıcı kapsamında gösterilmedi (standart kullanıcıya `DisableMSI` kapalı;
  yükseltilmiş kullanıcı kapsamı açıktı ama denenmedi, 13.3). "(a) sunucu sertifikası yalnız makine deposundaki özel CA'ya
  güvenilerek" — gösterildi. "(b) açık proxy", "(c) PAC" — gösterildi. "Bir kez de makine kapsamında, sunucu adresi ilke
  anahtarından" — gösterildi (PAC durumu). "Oturum açar (alan üyesinde sessiz, değilse form)" — sessiz `kerberos` her
  durumda; form belgeli kapatma yoluyla, alan dışı makine yok. "WS bağlanır, mesaj gider ve gelir, dosya yüklenir ve
  indirilir" — gösterildi, SHA-256 eşit. "Güncelleme turu aynı yoldan geçer" — yalnız bildirim ve BT'nin makine güncellemesi;
  kabuğun kendi güncellemesi gösterilmedi. Bu makinede yükseltilmiş kullanıcı kapsamlı kurulumla gösterilebilirdi; yeniden
  koşmak ya da satırı böyle adlandırmak liderin kararıdır. Adlı sapmalar 13.1'dedir.
- **5. satır, laboratuvar ayağı**: gerçek bir makinede imzalı kurulum ve güncelleme turu **gösterilmedi** (kullanıcı kapsamı
  sunucu Windows'unda standart kullanıcıya kapalı); "eski sürüm" reddi gerçek düğümle bir kez gösterildi; paketlerin
  Authenticode imzası gerçek bir makinenin deposunda geçerli okundu. Standart hesabın yükseltme istemeden güncellemesi açık
  kalır: Windows 10/11 bir istemci ya da istemci makinede `DisableMSI = 0` ister (sahibin sözü). *(2026-12-14, kapanış
  denetiminin üçüncü bölümünden: sahip yanıt vermedi; liderin kararıyla standart hesabın ayağı M4'ün kapanışında 5. satırın
  **adlı sapmasıdır** (planın "`m4-lab-desktop3` birleşti" girdisi, karar 4): tur yalnız CI koşucusunda, yönetici hesabıyla
  yükseltilmiş süreçte gösterildi (7A). Bugünkü durum en üstteki 2026-12-14 bloğundadır.)*

### 13.8 Laboratuvarda kalanlar

Temizlikten sonra (13:40Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi bizim hiçbir izimizi bulmadı. Üç
makinenin bütün güvenlik duvarı kuralları turdan önceki listeyle **aynı** (düğüm 340, SQL makinesi 346, istemci 324; fark yok);
istemcinin güvenilen kök listesi aynı (28); ilke anahtarları turdan önceki gibi yok; WinHTTP proxy "Direct access"; istemcide
ürün, araç klasörü, profil ve grup üyeliği yok; düğümde servis, klasörler, kimliğin dört sertifikası ve anahtarları yok; SQL
makinesinde veritabanı ve giriş yok (yedek alınmadı, geçmiş satırı 0); birim yok. SQL makinesine hiçbir şey kurulmadı ve masaüstü
oraya hiç gitmedi. Kalanlar: düğümde Defender'ın koruma geçmişinde iki yeni öğe (kurulumdaki kanıtlar; toplam 16) ve olayları;
istemcide ve düğümde Windows'un kendi günlüklerindeki kurulum ve oturum açma olayları.

## 14. Laboratuvar, ikinci masaüstü turu: varsayılan proxy çözümleyicisinde sayfanın neden yüklenmediği ve 6. satırın kullanıcı kapsamı

13. bölümün liderce verilen iki açığı (planın "`m4-lab-desktop` birleşti" girdisi, karar 1 ve 2): kabuğun varsayılanıyla
(`--use-system-proxy-resolver`) sayfanın istemcide hiç yüklenmemesinin nedeni ve 6. satırın kullanıcı kapsamlı kurulumu ile
kabuğun kendi güncelleme turu. Aynı üç makine, aynı kurallar (13. bölümün girişi ve 13.1). 2026-12-13, 13:55–14:58 UTC. Ham
günlükler ve betikler laboratuvarı adlandırdıkları için depoda değil, paketin karalama klasöründedir.

### 14.1 Koşullar ve adlı sapmalar

13.1'in bütün satırları geçerlidir (Windows Server 2025 istemci, tek istemci, etkileşimli oturum yok, betikle üretilmiş kök ve
atılabilir anahtar, üç makine alan üyesi, tek düğüm, LocalSystem, SQL Server 2022, dosyalar düğümün yerel klasöründe, derleme
burada ve imza yalnız laboratuvarda). Bu turun farkları:

| Kalem | Değer |
|---|---|
| Yapı | `main` a5c0b058. **A = 0.0.65535**, **B = 0.1.0** (13.1'deki gibi). B'nin öteki imzalayanla imzalanmış kopyası 0.1.0 olarak yayımlandığı için (14.3) olumlu tur için **C = 0.1.1** de aynı yolla derlendi (sürüm bu çalışma ağacında yazıldı, derlemeden hemen sonra `git` ile geri alındı), laboratuvarda imzalandı |
| **Sapma: yükseltme** | 14.3'ün kurulumları, sınama kullanıcısı istemcinin yerel Administrators grubuna **yalnız o adım için** eklenerek, yükseltilmiş PowerShell Direct oturumunda yapıldı (belirteç: Administrators etkin, "High Mandatory Level"); ekleme ve çıkarma her durumda günlükte, sonunda grup turdan önceki listeyle aynı |
| **Sapma: uygulama yükseltilmemiş çalıştı** | Oturum 0'da yükseltilmiş bir kabuk WebView2'sini kuramaz (14.2, sonuncu madde): uygulama her durumda aynı kullanıcının grup üyeliği kaldırıldıktan sonra açılan **yükseltilmemiş** oturumunda çalıştı ("Medium Mandatory Level", Administrators belirteçte yok) |
| Ürün ilkeleri | `AuthServerAllowlist` = düğümün adı; 14.3'te `UseSystemProxyResolver` = **0** (14.2: bu makinede varsayılanın çalıştığı bir durum bulunmadı); 14.2'de varsayılan (değer yok) ve bir karşılaştırmada 0. WebView2'nin `AdditionalBrowserArguments` ilkesi DevTools kapısı için; 14.2'nin teşhis açılışlarında aynı değere motorun ağ günlüğü ve hata ayıklama günlüğü anahtarları eklendi, ayrıca birer kez: `--no-sandbox` (varsayılan çözümleyiciyle), `--enable-features=RendererAppContainer` (ilke 0'la, standart kullanıcı) ve `--do-not-de-elevate` (yükseltilmiş kullanıcı, varsayılan çözümleyici); her açılıştan sonra değer geri yazıldı |
| İnternetsiz | 13.2'deki kural, 14:13Z'den temizliğe kadar; **14.3'ün bütün süresince** Windows Güvenlik Duvarı'nın etki alanı profilinde engellenen paketlerin günlüğü açıktı (14.4) |
| Hizmetler | Hiçbir hizmetin başlangıç türü ya da durumu değiştirilmedi, hiçbiri başlatılmadı (14.2: gerekmedi) |

### 14.2 Bulgu: varsayılan çözümleyiciyle sayfa neden yüklenmiyor

Her açılış: A makineye kuruldu, standart sınama kullanıcısı uygulamayı kendi PowerShell Direct oturumundan başlattı (oturum 0,
"Medium Mandatory Level"), ilke `UseSystemProxyResolver` yok (kabuğun varsayılanı). Bulgu, kanıtıyla:

- **Yeniden üretildi ve kendiliğinden bitmez.** İnternet açıkken bir açılış 10 dakika kendi hâline bırakıldı: sayfa +20, +60,
  +180, +300 ve +600 sn'de `about:blank`; düğüme hiç bağlantı yok; kabuğun günlüğünde `nav.start` var, `nav.done` yok. Motorun
  kendi ağ günlüğünde (`--log-net-log`) düğüme giden ana çerçeve isteği açılıştan 0,14 sn sonra **proxy çözümlemesine girdi ve
  hiç çıkmadı**: çözümleme 606,2 sn sonra, uygulamadan çıkılınca "CANCELLED" ile bitti; bir sonuç, bir hata, doğrudan bağlantıya
  geri dönüş yok. Motorun kendi yapılandırma istekleri de çözümlemede kaldı ve kendi çağıranlarınca 60 sn sonra iptal edildi.
  10 dakikalık gözlem internet açıkken yapıldı; internet kapalıyken (kural açık) aynı durum 30 sn boyunca görüldü (sayfa
  `about:blank`, düğüme bağlantı yok, `nav.done` yok), daha uzun bırakılmadı.
- **Takılan, motorun Windows'a soran süreci değil; o süreç hiç yaşamıyor.** Motorun hata ayıklama günlüğü her açılışta bir
  yardımcı sürecin başlayıp hemen "Child Process Crashed" ile öldüğünü yazdı (birinci açılışta 5,6 sn, ikincide 0,21 sn sonra);
  WebView2 profilinde her açılışta bir çökme dökümü oluştu. Dökümün komut satırı: `--utility-sub-type=proxy_resolver.mojom.SystemProxyResolver
  --service-sandbox-type=proxy_resolver`, yani `--use-system-proxy-resolver`'ın açtığı çözümleyici süreci. Dökümün kural dışı
  durumu `0x80000003` (bir denetimin bilerek düşürdüğü kesme), adresi motorun `msedge.dll`'inde (WebView2 158.0.4370.61);
  süreçte yüklü yalnız 20 modül var, `winhttp.dll` aralarında değil: süreç Windows'un çözümlemesini **hiç çağırmadan** ölüyor.
  Hangi denetimin düştüğü sembolsüz okunamadı. Motor süreci yeniden başlatmıyor ve bekleyen çözümlemeyi yanıtsız bırakıyor;
  sonraki örneklemelerde öyle bir süreç yok.
- **Kum havuzu.** Chromium'un kaynağında bu süreç `proxy_resolver` kum havuzu türüyle, en düşük ayrıcalıklı bir AppContainer
  (LPAC; `internetClient`, `lpacServicesManagement`, `lpacEnterprisePolicyChangeNotifications` yetenekleri) ve ayrı bir pencere
  istasyonu içinde başlatılır (`sandbox/policy/win/sandbox_win.cc`). Teşhis için bir açılışta WebView2 ilkesiyle `--no-sandbox`
  eklendi: çözümleyici süreci +20 sn'de yaşıyordu, sayfa hemen yüklendi (`/chat`, düğüme 8 bağlantı). Neden, bu makinede bu
  oturumda **kum havuzlu çözümleyici sürecinin başlarken ölmesidir**; ölümün iç nedeni (hangi kum havuzu adımı) bilinmiyor.
  (`--no-sandbox` bir teşhis anahtarıdır, çare değildir: bütün süreçlerin kum havuzunu kapatır.) Bir başka teşhis açılışında
  (ilke 0, standart kullanıcı, oturum 0) WebView2 ilkesiyle `--enable-features=RendererAppContainer` ("görüntüleyiciler bir
  AppContainer'da") verildi: sayfa hemen yüklendi (`nav.done` 200, düğüme 8 bağlantı), çökme dökümü yok. Bu açılış çözümleyiciyi
  sınamaz (ilke 0'dı) ve görüntüleyicilerin gerçekten bir AppContainer'da çalıştığı **denetlenmedi** (sürecin belirtecine
  bakılmadı); ayrıca görüntüleyicinin AppContainer'ı, çözümleyicinin en düşük ayrıcalıklı AppContainer'ı (LPAC) ile aynı şey
  değildir. Çalıştıysa, "oturum 0'da AppContainer kurulamaz" açıklamasını zayıflatır (LPAC'a ya da ayrı pencere istasyonuna
  özgü bir adım kalır); çalışmadıysa bir şey göstermez.
- **Windows'un kendi çözümlemesi aynı oturumda çalışıyor.** Aynı kullanıcı, aynı oturum: `WinHttpGetIEProxyConfigForCurrentUser`
  "otomatik algıla açık, PAC yok, proxy yok"; motorun yaptığı çağrının aynısı (`WinHttpGetProxyForUrlEx`, zaman uyumsuz oturum,
  `ALLOW_STATIC | ALLOW_CM | AUTO_DETECT`, DHCP ve DNS) **2 ms'de** "DIRECT" döndü, `ALLOW_CM`'siz 0 ms'de aynı; eski eşzamanlı
  çağrı WPAD bulamadı (12180) ve hemen döndü. Makinenin WinHTTP proxy'si "Direct access"; `WinHttpAutoProxySvc` çalışıyor (el ile
  başlar), `NlaSvc` durmuş (el ile başlar), `Dnscache` ve `iphlpsvc` çalışıyor. Bunlara dokunulmadı: Windows yanıt verdiği için bir
  hizmeti başlatmak bir şey kanıtlamazdı. Elenenler: WinHTTP'nin, otomatik algılamanın, makinenin ya da kullanıcının proxy
  ayarının, durmuş bir hizmetin beklenmesi.
- **Kabuk değil, motor.** Kurulu Edge (159.0.4402.55), aynı kullanıcı, aynı oturum, başsız, `/readyz` için: bayrakla 60 sn'de
  sayfa yok (ağ günlüğünde çözümleme başladı, bitmedi), bayraksız 0,65 sn'de yanıt. Kullanıcı yükseltilmişken Edge'de de aynı.
- **Yükseltilmiş hesap.** Kullanıcı Administrators'a eklenip yükseltilmiş oturumdan başlatılınca kabuk WebView2'sini hiç
  kuramadı. Kod iki açılışta yakalandı: `0x8000401A` ("The server process could not be started because the configured identity
  is incorrect"), uygulama açılışta bitti; biri ilke 0'la, öteki varsayılan çözümleyici ve WebView2 ilkesiyle verilen
  `--do-not-de-elevate` ile (anahtar bir şey değiştirmedi). Varsayılan çözümleyiciyle anahtarsız bir yükseltilmiş açılışta ve
  aynı oturumun SAFER ile kısılmış belirteciyle (varsayılan çözümleyici) yapılan bir açılışta da WebView2 ayağa kalkmadı
  (DevTools kapısı yanıtsız, kabuk günlüğünde gezinme satırı yok; birincisinde örneklemede WebView2 süreci de yok); bu ikisinde
  hata kodu ve standart hata akışı yakalanmadı. Bu yüzden varsayılan çözümleyici yükseltilmiş bir kabukla sınanamadı; yükseltilmiş Edge'de çözümleyici aynı
  biçimde takıldı.

**Kalan ve kanıtın taşımadığı.** CI koşucusunda (Windows Server 2025 26100, WebView2 158.0.4370.45, yönetici hesabı, **etkileşimli
oturum**) aynı varsayılanla akışlar geçer; burada (aynı işletim sistemi, WebView2 158.0.4370.61, oturum 0) hem standart hem
yükseltilmiş kullanıcıda, hem uygulamada hem Edge'de düşer. Yani "sunucu Windows'u" tek başına neden değildir. Kalan farklar
oturum 0 (etkileşimli pencere istasyonu yok, PowerShell Direct oturum açması), alan üyeliği ve küçük WebView2 sürüm farkıdır;
etkileşimli oturum burada açılamadığı için hangisi olduğu **gösterilmedi**. En olası etken oturum 0'dır (kum havuzu ayrı bir
pencere istasyonu ve AppContainer kurar; ikisi de oturuma bağlıdır), ama bu bir çıkarımdır ve `RendererAppContainer` açılışı
(yukarıda, "Kum havuzu") onu ne destekler ne çürütür. **Kişili bir oturumda** (bir
istemcide ya da sunucuda Uzak Masaüstüyle) aynı şeyin olup olmadığını bu kanıt söyleyemez; söyleyebildiği: olursa belirtisi
budur (sayfa boş, kabuk günlüğünde `nav.start` var `nav.done` yok, WebView2 profilinde `Crashpad\reports` altında bir döküm) ve
`UseSystemProxyResolver` = 0 onu giderir.

**Ürün için seçenekler ve bedelleri** (karar liderindir; burada yalnız ölçülen ya da okunan bedeller):

1. *Varsayılan kapalı* (yok = 0, ilke 1 ile açılır): bu arıza hiç görülmez. Bedeli `docs/operations.md` 16'nın ölçtüğü ilk istek
   beklemesi: "Ayarları otomatik algıla" açık kurumlarda açılışta ~0,95 sn (bayrakla ~0,05 sn). Kod: kabukta varsayılanın
   çevrilmesi, ADMX'in metni, CI'ın senaryoları (bayraklı ve bayraksız ikisi de koşar), belge.
2. *Varsayılan açık, arızada geri çekilme*: WebView2'nin tarayıcı bayrakları ortam kurulurken verilir: geri çekilmek WebView2'yi
   bayraksız yeniden kurmak demektir (yeni tarayıcı süreci, aynı profil). İki tetik var:
   - (2a) *Olayla*: WebView2'nin `ProcessFailed` olayı beklenmedik biten bir yardımcı süreç için
     `COREWEBVIEW2_PROCESS_FAILED_KIND_UTILITY_PROCESS_EXITED` türünü ve çalışma zamanının sürece verdiği bir açıklamayı
     (`ProcessDescription`) taşır (Microsoft'un WebView2 Win32 başvurusu: `COREWEBVIEW2_PROCESS_FAILED_KIND` ve
     `ICoreWebView2ProcessFailedEventArgs2`). Motor günlüğündeki `[Child Process Crashed]` satırı WebView2'nin bu olayı üreten
     katmanından (`embedded_browser_impl.cc`) gelir. Kabuk bu olaya bugün abone değildir; bu durumda olayın çözümleyici süreci için
     gelip gelmediği, açıklamasının ne olduğu ve ölüm (bir açılışta başlangıçtan 0,21 sn sonra) aboneliğin kurulmasından önce olursa
     olayın yine ulaşıp ulaşmadığı **denetlenmedi**; olayı günlüğe yazan bir test derlemesiyle tek bir teşhis açılışı gösterir. Olay
     gelirse bedeli: süre sınırı yok, yavaş ağda yanlış geri çekilme yok, oturum 0 tahmini yok; etkilenen makinede her açılışta bir
     yeniden kurulum (süresi ölçülmedi; sonucu saklanırsa yalnız ilk açılışta) ve sınanması gereken yeni bir yol.
   - (2b) *Süreyle*: ilk gezinmenin (`nav.start`) belli bir sürede `nav.done` ya da sayfa içeriği vermemesi. Bedeli: etkilenen
     makinede her açılışta o süre kadar boş pencere (sonucu saklanırsa yalnız ilk açılışta), yavaş bir ağda yanlış geri çekilme
     riski, sınanması gereken yeni bir yol. 2a'nın olayı gelmezse kalan yol budur; ikisi birlikte de kurulabilir.
3. *Açılışta algılama*: örneğin süreç oturum 0'daysa ya da etkileşimli bir pencere istasyonunda değilse bayrağı vermemek. Ucuz,
   ama yalnız etken oturum 0 ise doğrudur ve bu gösterilmedi (2a gerçek arızaya bakar, bu bir tahmine).
4. *Yalnız belge*: işletim belgesi belirtiyi ve ilkeyi söyler. Bedeli: etkilenen bir kurumda uygulama BT ilkeyi yazana kadar boş
   açılır; kullanıcı bir hata görmez, BT'nin günlükten okuması gerekir.

### 14.3 Kriter 6, kullanıcı kapsamı: yükseltilmiş kurulum, kabuğun kendi turu

**Bu bölümdeki her kurulum yükseltilmiş bir hesapla yapıldı ve yalnız 6. satıra sayılır; 5. satırın standart kullanıcı
maddesine hiçbir zaman sayılmaz.** Bütün durumlar `UseSystemProxyResolver` = 0 ilkesiyle ve kural açıkken (internetsiz) koştu.

Her durum: (1) sınama kullanıcısı Administrators'a eklenir, yükseltilmiş oturumundan `msiexec /i A /qn SERVER_URL=https://<düğüm>:8443/`
(ALLUSERS yok: kullanıcı kapsamı); üyelik kaldırılır. (2) Aynı kullanıcının yeni, yükseltilmemiş oturumu yapılandırmayı kendi
`HKCU`'suna yazar (13.2'deki gibi), sınama proxy'si çalışır, A oturum açılınca başlatılır gibi (`--background`, pencere tepside:
devir sessiz anı beklemez, CI'daki gibi) açılır, sessiz oturum, IndexedDB ve localStorage'a bir işaret. (3) Kabuğun kendi bakışı
(açılıştan 20 sn–3 dk sonra) ve devamı. (4) Devirden sonra uygulama, oturum ve işaret. (5) Temizlik: üyelik yeniden eklenir,
ürün yükseltilmiş oturumdan kaldırılır, üyelik kaldırılır.

| | (a) Doğrudan | (b) Açık proxy | (c) PAC |
|---|---|---|---|
| Kullanıcı kapsamlı kurulum, yükseltilmiş | 0, ~1,0 sn; `HKCU\Software\Yanki\Desktop\InstallDir` = kullanıcının `Programs` klasörü, HKLM'de ürün anahtarı yok; MSI günlüğü: `DisableMsi` 1, "MSI_LUA: Credential prompt not required, user is an admin", "Setting MsiRunningElevated property to 1", `MSIINSTALLPERUSER = 1` | aynı | aynı |
| Uygulama ve sessiz oturum (yükseltilmemiş oturum) | `update.start`'ta `installKind: user`; sürücü bağlandığında oturum sessizce açılmıştı (sohbet listesi, oturum isteği 200); işaret yazıldı | aynı | aynı |
| Öteki imzalayanın paketi (0.1.0) | İndirildi (`route: devtools`, 99–156 ms), **`update.refused`, `step: package`, `reason: signer`**, hiçbir şey devredilmedi (`msiexec` yok), durum boşa döndü | aynı ret, paket proxy'den indi | aynı ret, paket PAC'la proxy'den indi |
| Bildirim (C, sıra 2) | `update.manifest`, `route: devtools`, 200, ilk yolda hata yok | aynı, proxy'den | aynı, PAC'la proxy'den |
| Paket (C, 4 112 384 bayt) | `update.package`, `route: devtools`, 121 ms; boyut ve SHA-256 bildirimle eşit, Authenticode ve sabitlenmiş imzalayan geçti (`update.state` "ready": bunlar geçmeden "ready" yazılmaz; ret satırı yok) | 116 ms, aynı | 100 ms, aynı |
| Devir | Devirden önce bildirim yeniden alındı (`trigger: hand-over`), **`update.handed-over`** (`attempt: 1`), `msiexec /i … /qn /norestart RELAUNCH=1` başladı | aynı | aynı |
| Beş saniyelik izleme | **`update.install-refused`, `code: 1625`**, 100 ms'de; Windows Installer'ın Uygulama günlüğü: 1040 (işlem başladı, paket kabuğun `updates\` klasöründeki dosya), 1033 "Installation success or error status: 1625", 11708 "Installation failed"; durum "failed" | aynı (1625, 100 ms) | aynı (1625, 100 ms) |
| Devirden sonra | A çalışmayı sürdürdü (aynı süreç), kurulu dosya hâlâ 0.0.65535, **aynı oturum** (oturum kimliğinin özeti açılıştakiyle aynı), **işaret** IndexedDB'de ve localStorage'da, uygulamanın veritabanı yerinde | aynı | aynı |
| Trafiğin yolu | Düğüme bağlantılar WebView2'nin süreçlerinde; proxy yok | Düğüme bağlantılar **yalnız proxy sürecinde**, WebView2'ninkiler yalnız 127.0.0.1:8888'e; proxy günlüğü: paketi taşıyan tünel düğüme, ~4,1 MB aşağı; başka hedefe tünel yok, WebView2'nin Microsoft'a iki denemesi reddedildi | Aynı süreç sahipliği; PAC dosyası istendi (WebView2'nin ve Windows'un otomatik proxy hizmetinin kimliğiyle); paketi taşıyan tünel düğüme, ~4,1 MB |
| Düğümün gördüğü | `GET /updates/desktop/manifest` 200, `GET /updates/desktop/packages/0.1.1` 200, devirden önce yine `manifest` 200 | aynı | aynı |

**Ne gösterildi, ne gösterilmedi.** Gösterilen: kullanıcı kapsamlı sessiz kurulum (yükseltilmiş) üç yapılandırmada; kabuğun kendi
turu gerçek bir makinede devire kadar: bulma, bildirim imzası, iki indirme yolundan **WebView2'ninki** (üç yapılandırmada,
proxy ve PAC'ta proxy'den), boyut, SHA-256, Authenticode ve sabitlenmiş imzalayan, öteki imzalayanın reddi (üç yapılandırmada),
paketi tutarken `msiexec`'e devir ve beş saniyelik izlemenin gerçek bir ret kodunu yakalaması (1625; uygulama açık kaldı, oturum
ve yerel veri durdu). **Gösterilmeyen**: kurulumun kendisi, A'nın kapanması, B'nin `--after-update` ile açılması ve B'de oturumun
ve yerel verinin durması. Neden: devri yapan kabuktur ve kabuk ancak yükseltilmemiş çalışabildi (oturum 0'da yükseltilmiş kabuk
WebView2'sini kuramaz, 14.2); yükseltilmemiş bir kullanıcı kapsamlı kurulumu sunucu Windows'unun `DisableMSI` varsayılanı 1625
ile reddeder (13.3). Bu ikisinin birleşimi bu makinede kişisiz bir oturumla aşılamaz: ya etkileşimli bir oturum (yükseltilmiş
kabuk WebView2'yi kurabilir; CI koşucusunun durumu) ya da istemcide `DisableMSI` = 0 (sahibe sorulan) gerekir. **Denenmeyen bir
yedek ayak vardı**: reddedilen devirden sonra kabuğun doğrulayıp tuttuğu paket (`updates\yanki-desktop-update.msi`) yükseltilmiş
oturumdan kabuğun kendi argümanlarıyla (`/qn /norestart`; `RELAUNCH` olmadan ya da A önce kapatılarak) kurulabilir, sonra B
yükseltilmemiş oturumda `--after-update` ile başlatılıp oturum kimliğinin özeti ve işaret denetlenebilirdi. Bu tur onu denemedi.
Geçerse "B açılır, oturum ve yerel veri durur" maddesini kullanıcı kapsamında gösterir; gösterilmemiş kalan yalnız "kabuğun
kendi `msiexec`'i başarır" olur (o da zaten `DisableMSI`'a ya da etkileşimli bir oturuma bağlıdır). Ayrı bir laboratuvar
girdisidir; yapılıp yapılmayacağı liderin kararıdır. WinHTTP indirme yolu gösterilmedi: birinci yol hiç başarısız olmadı.

### 14.4 "İnternetsiz"in kanıtı

13.2'nin anlık örneklemelerine ek olarak, 14.3'ün bütün süresince (14:34–14:56 UTC) Windows Güvenlik Duvarı'nın **etki alanı
profilinde** (istemcinin etkin profili) engellenen paketlerin günlüğü açıktı (`LogBlocked` = True; önceki değer False, dosya adı
ve boyut sınırı değiştirilmedi; öteki profillere dokunulmadı; sonunda False'a döndü). Günlükte 136 düşürme satırı var, hepsi
`DROP TCP … SEND`, hepsinin hedefi laboratuvarın ağı dışında bir internet adresi (443 ve 80). İzin verilen trafik günlüğe
yazılmadı (`LogAllowed` False kaldı): günlük kuralın düşürdüklerini gösterir, hiçbir şeyin geçmediğini göstermez. "Geçen yok"un
dayanağı örneklemelerdir: her durumda iki kez (oturum açıldıktan sonra ve devirden sonra) istemcinin **bütün süreçlerinin**
kurulu ya da kurulmakta olan TCP bağlantıları okundu ve laboratuvarın ağı dışında hiçbiri yoktu. Düşenlerin sahipleri Windows'un
kendi hizmetleri (ağ profili, bildirim, Defender, tanılama) ve günlük okunduğunda bitmiş kısa ömürlü süreçlerdir. 14.2'nin
açılışlarında (14:13–14:31) kural açıktı ama günlük henüz açık değildi; orada kanıt yine örneklemelerdir.

### 14.5 Görülen ürün kusurları ve açıklar (lidere bildirildi)

1. **Varsayılan çözümleyici (14.2).** Motorun sistem proxy çözümleyicisi süreci bu makinede başlarken ölür, motor ne yeniden
   başlatır ne geri döner; sayfa sonsuza dek boş kalır. Seçenekler 14.2'de.
2. **WebView2 kurulamayınca kabuk günlüğe hiçbir şey yazmadan biter.** Yükseltilmiş oturum 0'da kabuk `0x8000401A` ile panikledi;
   iz yalnız standart hata akışında (kurulu uygulamada görünmez) ve `shell.jsonl`'de `process.start`'tan sonra hiçbir satır yok.
   Kişi bir şey görmez, BT günlükte bir neden bulamaz. Aynı durumda o sırada başlatılan `--quit` dönmedi (birkaç dakika sonra
   durduruldu).
3. **Bir sürüm bir kez yayımlanır.** Öteki imzalayanın paketi 0.1.0 olarak yayımlanınca gerçek 0.1.0 artık yayımlanamadı ("A
   version is published once"; tasarım, `docs/operations.md` 15.5). Laboratuvarda olumsuz ve olumlu tur bu yüzden iki sürüm ister;
   CI'daki tur bunu düğümün önündeki ara katmanla çözer. Ürün kusuru değil, bir sonraki laboratuvar turu için not.

### 14.6 Kriterlerin durumu (bu turdan sonra)

13.7'nin yerine geçmez, onu bu turun gösterdikleriyle tamamlar.

- **6. satır.** "İnternete çıkışı olmayan makinede sessiz kurulum": makine kapsamında 13.2; **kullanıcı kapsamında, yükseltilmiş
  hesapla, üç yapılandırmada gösterildi** (14.3; internetsizliğin kanıtı kural, engellenenlerin günlüğü ve bağlantı örneklemeleri, 14.4). "Oturum açar
  (alan üyesinde sessiz)": kullanıcı kapsamlı kurulumla da `installKind: user` ve sessiz oturum. "Güncelleme turu aynı yoldan
  geçer": kabuğun kendi turu üç yapılandırmada **devire kadar** aynı yoldan geçti (bildirim ve paket WebView2'nin yolundan, proxy
  ve PAC'ta proxy'den; iki imza denetimi; öteki imzalayanın reddi); kurulumun kendisi, B'nin açılması ve B'de oturum ve yerel
  verinin durması kullanıcı kapsamında **gösterilmedi** (14.3'ün nedeni; 14.3'ün adını verdiği yedek ayak denenmedi, açık); makine kapsamında BT'nin güncellemesiyle 13.2'de
  gösterilmişti. Her satır yalnız `UseSystemProxyResolver` = 0 ilkesiyle geçerlidir: kabuğun varsayılanıyla bu makinede sayfa
  hiçbir yapılandırmada yüklenmez (14.2). Adlı sapmalar 13.1 ve 14.1'dedir.
- **5. satır, laboratuvar ayağı.** Değişmedi (13.7): standart hesabın yükseltme istemeden kurulumu ve güncellemesi sunucu
  Windows'unda gösterilemez. Bu turdan eklenen ve 5. satırın standart kullanıcı maddesine sayılmayan: kabuğun gerçek bir makinede
  Authenticode ve sabitlenmiş imzalayan denetimi (geçen ve öteki imzalayanı reddeden) ve beş saniyelik izlemenin gerçek bir
  1625'i yakalaması. *(2026-12-14: standart hesabın ayağı M4'ün kapanışında 5. satırın adlı sapmasıdır; 13.7'nin notu.)*

### 14.7 Laboratuvarda kalanlar

Temizlikten sonra (14:58Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi: üç makinenin bütün güvenlik duvarı
kuralları turdan önceki listeyle **aynı** (düğüm 340, SQL makinesi 346, istemci 324); istemcinin güvenilen kök listesi aynı (28);
Administrators ve Remote Management Users grupları turdan önceki gibi (bizden üye yok); ilke anahtarları turdan önceki gibi yok;
WinHTTP proxy "Direct access"; güvenlik duvarı profillerinin günlük ayarları turdan önceki değerlerinde; istemcide ürün (iki
kapsamda), araç klasörü ve profil yok; düğümde servis, klasörler, kimliğin dört sertifikası ve anahtarları yok; SQL makinesinde
veritabanı ve giriş yok; birim yok. Temizlik betiğinin Remote Management Users'tan çıkarması hata verdi (`net localgroup` 2);
üyelik, hesap silindikten sonra SID'iyle kaldırıldı ve doğrulandı. **Kalan bir şey var:** istemcide
`%SystemRoot%\System32\LogFiles\Firewall\pfirewall.log` (12 570 bayt, bu turun engellenen paket satırları) ve klasörü. Klasör turdan
önce yoktu; günlük kapatıldıktan sonra da dosya güvenlik duvarı hizmetince açık tutuluyor ve silinemedi. Hizmeti yeniden başlatmak
bir güvenlik ayarına dokunmak olacağı için yapılmadı; istemcinin bir sonraki yeniden başlatmasından sonra silinebilir (lidere).
Ayrıca: 14.2'nin açılışlarında WebView2 profilinde oluşan çökme dökümleri profil ile birlikte silindi; internet açıkken yapılan
ilk açılışta WebView2'nin bir süreci, motorun ağ günlüğünde görünmeyen bir internet adresine 443'ten bağlıydı (+20 ve +60 sn; büyük
olasılıkla çökme raporunun gönderilmesi, doğrulanmadı). Düğümde Defender'ın koruma geçmişinde tarayıcının kanıtının öğeleri (`yanki doctor --prove-scanner`, 13.8'deki gibi) ve
Windows'un kendi günlüklerindeki kurulum ve oturum açma olayları kalır.

## 15. Laboratuvar, dördüncü tur: gerçek bir SMB sunucusu çok istekle susarken (iki düzeltmeden sonra)

12.2, susan bir dosya sunucusunun bir isteğin iş parçacığını SMB'nin kendi süresince tuttuğunu buldu; aynı anda en çok iki
istek bekliyordu. O günden beri iki paket bunu değiştirdi (planın "`m4-share-silence` birleşti" ve "`m4-share-writes`
birleşti" girdileri; `docs/operations.md` 13.2, 13.3): deponun her bloklayan çağrısı kendi sınırlı işçilerinde koşar, açık
tutamaktaki okuma ve yazma ayrı bir G/Ç yolundan başlatılır, her çağrının denetimin sınırı vardır, sınırı aşan ilk çağrı
503 verdirir ve payı işaretler (olay 4003). Bunların hepsi geliştirme makinesinde, bloklanmaya zorlanan bir depoyla
gösterilmişti. Bu tur aynı şeyi gerçek bir SMB sunucusuna karşı, çok istekle okur ve deponun dayandığı soruyu (Windows bu
çağrılarla ne yapıyor) yanıtlar. Ürün kodu değişmedi. 2026-12-13, 18:05–19:05 UTC; düğüm, SQL makinesi ve istemci makinesi
(13. bölümdeki üç makine). Ham günlükler, araçlar ve betikler laboratuvarı adlandırdıkları için depoda değil, paketin karalama
klasöründedir; bu bölüm onların özetidir. Sayılar tek düğümlü, iki işlemcili bir laboratuvarındır: tanı amaçlıdır.

### 15.1 Koşullar ve adlı sapmalar

| Kalem | Değer |
|---|---|
| Yapı | `main` 89d8eb37 (`yanki 0.1.0+89d8eb37`); `docs/pilot.md` 3.1'deki gibi web derlemesi ve `dotnet publish`, bu makinede işlemci 0-23'te |
| Kurulum | Kılavuzun yolu, 12.1'deki gibi: bütün roller, HTTPS 8443, LocalSystem, `-FileShare` SQL makinesindeki gizli payın UNC yolu; DBA adımı kurulumdan önce; `Install-Yanki.ps1` **0** ile bitti (11 sn); seçenekler dosyasından sonra `doctor` 0 Error. `ShareCallWorkers` 64, `ShareProbeTimeoutSeconds` 5, `ShareProbeIntervalSeconds` 15 (varsayılanlar) |
| Makineler | Düğüm 2 sanal işlemci, 4 GB, Windows Server 2025 (10.0.26100); dosya sunucusu SQL makinesi (8 işlemci, 16 GB), pay onun sistem biriminde; yükün istemcisi istemci makinesi (4 işlemci, 6 GB). Üçü bu geliştirme makinesindeki aynı sanal anahtarda |
| SQL | SQL Server 2022 Developer 16.0.4325.4 |
| Araçlar | Karalama klasöründe derlenmiş, kendi içinde çalışan dört küçük program; makinelere kopyalandı, temizlikte silindi, kurulum yok: `smbprobe` (deponun çağrılarını gerçek payda yapar, 15.2), `yload` (istemci makinesinde yük, sohbet ve hazır olma ölçümü; her istek bir satır), `metrictap` (12.1'deki EventPipe okuyucusu, düğümün ölçerleri saniyede bir), `stacksnap` (düğüm sürecinin bütün yönetilen iş parçacıklarının adı ve yığını, çalışma zamanının satıcısının ClrMD kütüphanesiyle bir süreç anlık görüntüsünden, 15.4) |
| Sapma: sessizlik | 12.1'deki gibi: düğümde dosya sunucusunun adresine TCP 445'i engelleyen bizim tek kuralımız. Kural eklenince düğümün TCP 445 bağlantıları kuraldan sonraki ilk örnekte (en geç 1,6 sn içinde) yok oldu. Yani yine "bağlantı kopar ve sunucu bir daha yanıt vermez" durumudur; açık bir oturumda yanıt vermeyi bırakan sunucu değildir |
| Sapma: yük | Yüklemeler tamamlanmadı: her yükleme 64 MiB (8 parça) olarak açıldı, parçaları sırayla `Content-Digest` ile gönderildi, sonra `DELETE` ile iptal edildi (tamamlama ve tarama yok, bağlanmamış dosya birikmez). İndirmeler önceden yüklenmiş dört 100 MiB'lık dosyanın tamamıdır (dosya sunucusunun ve düğümün önbelleği bunları tutabilir). 200 istemci üç deneme kullanıcısına dağıldı. 503'te istemci aynı isteği 1, 2, 4 … 16 sn sonra yineler (web istemcisinin kuralı değil, aracın) |
| Sapma: 15.2'nin kimliği | `smbprobe` laboratuvar hesabının PowerShell Direct oturumunda koştu, paya o hesabın SMB oturumuyla gitti; hizmet makine hesabıyla |

### 15.2 Windows deponun çağrılarıyla ne yapıyor (bu payda)

`smbprobe` deponun yaptığı çağrıları yapar: tutamaç `File.OpenHandle` ile `FileOptions.Asynchronous` açılır (`ShareBlobStore`
gibi); 1 MiB'lık dosyayı uzatan yazma, var olan baytların üzerine 1 MiB'lık yazma, 64 KiB ve 1 MiB'lık okuma, 8 MiB'lık
boşaltma, kapatma. Her okuma ve yazma iki kez yapılır: çalışma zamanının `RandomAccess`'i ile (depo gibi) ve ikinci bir
tutamakta (aynı biçimde açılmış) `kernel32`'nin `WriteFile`/`ReadFile`'ı ile; ikincisinin dönüş değeri G/Ç'nin çağrının
içinde tamamlanıp tamamlanmadığını (TRUE) ya da beklemeye geçtiğini (`ERROR_IO_PENDING`) kesin söyler. Okunan dosyalar dosya
sunucusunun kendi yazdığı dosyalardır (düğümün önbelleğinde hiç olmadılar). Her çağrı için: başlatan çağrının dönmesi,
tamamlanma ve sonuç.

**Sağlıklı payda.** Boşta 20 tekrar; yük altında (15.3'ün yükü, düğümün işlemcisi %100) iki kez 10 tekrar.

| Çağrı | Boşta: başlatan çağrı (`RandomAccess`), ortanca / en çok | Boşta: tamamlanma, ortanca | Yükte: başlatan çağrı (`RandomAccess`), ortanca / en çok | Yükte: tamamlanma, en çok | Çağrının içinde tamamlanan (`kernel32`) |
|---|---|---|---|---|---|
| 1 MiB, dosyayı uzatan yazma | 1,02 / 5,65 ms | 1,05 ms | 33–36 / 115 ms | 347 ms | 0 / 160 (yükte 0 / 160) |
| 1 MiB, var olan baytların üzerine | 0,18 / 0,30 ms | 0,96 ms | 0,25 / 19 ms | 125 ms | 0 / 160 (0 / 160) |
| 64 KiB okuma | 0,01 / 1,05 ms | 0,40 ms | — | — | 0 / 320 |
| 1 MiB okuma | 0,03 / 0,29 ms | 1,51 ms | 0,13 / 71 ms | 311 ms | 0 / 160 (0 / 160) |
| 8 MiB boşaltma | 6,1–6,5 / 42,9 ms | — | 10–68 / 205 ms | — | — (eşzamanlı çağrı) |
| Yazıcının kapatılması | 4,9 / 5,4 ms | — | 35–103 / 151 ms | — | — |
| Okuyucunun açılması | 5,5 / 6,2 ms | — | 78–288 / 470 ms | — | — |

Bu payda hiçbir okuma ya da yazma çağrının içinde tamamlanmadı, hepsi beklemeye geçti; ama dosyayı uzatan yazmayı başlatan
çağrı boşta yaklaşık 1 ms, yük altında ortanca 33–36 ms (en çok 115 ms) sürdü (`kernel32` yolunda iki koşunun ortancası
1,9 ve 35 ms), üzerine yazma ve okumalarınki milisaniyenin altında kaldı (yükte birkaç uç dışında).

**Susan sunucuda.** İki geçiş; düğümün hizmeti boştaydı. Sessizlikten önce on tutamaç açıldı (dördü 8 MiB yazılıp boşaltılmış
yazıcı, biri boşaltılacak yazıcı, biri kapatılacak yazıcı, dördü dosya sunucusunun yazdığı dosyalara okuyucu); kuraldan
0,3 sn sonra her çağrı kendi iş parçacığında aynı anda başlatıldı.

| Çağrı | Başlatan çağrının dönmesi | Sonuç (başlatmadan sonra) |
|---|---|---|
| 1 MiB uzatan yazma, `RandomAccess` | **16,5 sn bloklandı** (iki geçişte 16,49 ve 16,49 sn) | dönüşte hata `0x80070035` (Windows 53, "ağ yolu bulunamadı") |
| 1 MiB uzatan yazma, `kernel32` | **33,3 sn bloklandı**, sonra `ERROR_IO_PENDING` | hemen 53 |
| 1 MiB üzerine yazma (iki yol) | 0,1–1,7 ms, beklemede | 33,3 sn'de 53 |
| 64 KiB ve 1 MiB okuma (iki yol) | **33,3 sn bloklandı** | 53 |
| 8 MiB yazma (boşaltma için), sonra boşaltma | yazma 33,3 sn bloklandı | yazma 53; boşaltma 0,3–0,5 ms'de 53 |
| Yazıcının kapatılması | 33,3 sn bloklandı | başarılı (tutamaç kapandı) |
| Var olan nesneyi açma, yeni nesne, bilgi | 33,3 sn bloklandı | 53 |

İkinci geçişte aynı tutamaklarda +8 ve +25 sn'de başlatılan okuma ve yazmalar 0,2 ms içinde beklemeye geçti, açma, oluşturma ve
bilgi çağrıları bloklandı; hepsi birinci dalgayla aynı anda, kuraldan yaklaşık 33,6 sn sonra 53 ile bitti. Ondan sonra (+40 ve +90 sn)
her çağrı 1,3 ms içinde 53 aldı. Kural kalktıktan 19 ve 39 sn sonra, sessizlikten önce açılmış tutamaklardaki her çağrı yeniden
başarılı oldu (en çok 33 ms): SMB istemcisi tutamakları yeniden bağladı.

Okunan: **bu sunucuda, bu ağda, bu Windows sürümünde ve bağlantıyı düşüren bu kuralla**, bir tutamaktaki ilk okumayı ve uzatan
yazmayı başlatan çağrı SMB'nin yeniden bağlanma süresince (16,5 ya da 33 sn) bloklanır; "bir yazma kendisini başlatanı
bloklar" burada gerçektir (okumalar için de), yani başlatmayı isteğin iş parçacığından deponun G/Ç yoluna taşımak
gerekiyordu. Göstermediği: yanıt vermeyi açık bir oturumda bırakan (bağlantıyı koparmayan) bir sunucu, başka Windows ve SMB
sürümleri, DFS, çok kanallı SMB, yavaş bir bağlantı.

### 15.3 Meşgul, sağlıklı pay (200 istemci)

İstemci makinesinden 100 yükleyen ve 100 indiren istemci, yanında sohbet (bir kişi saniyede bir mesaj gönderir, öteki
alır) ve saniyede bir `/readyz` ve `/healthz`; 240 sn, ilk 30 sn'de istemciler sırayla başladı. Sayılar sürekli bölümden
(210 sn). Aynı düzende önceki bir koşu (sohbet ölçümünde aracın bir hatası vardı, sohbeti kullanılmadı) aynı yükleme ve
indirme hızlarını verdi.

| Ne | Görülen |
|---|---|
| Parçalar (8 MiB) | 12.075, hepsi 204; ortanca 1.663 ms, p99 2.346, en çok 2.888 ms. Açma 1.507 (ortanca 170 ms), iptal 1.521 |
| İndirmeler (100 MiB) | 200, hepsi bütün; ortanca 78 sn, p90 94 sn |
| Hız | Yükleme ortalama 466 MiB/sn, indirme 116 MiB/sn |
| 503 ya da başka hata | **Yok** (düğümün istek logunda iki koşu boyunca hiçbir 5xx yok) |
| Payın denetimi | Hepsi geçti (4000 ya da 4003 yok); `/readyz`'in bildirdiği son denetimin süresi ortanca 1.299 ms, en çok 1.771 ms (bir sonraki koşunun sessizlikten önceki yükünde en çok 2.629 ms); sınır 5 sn. Yükün 150. sn'sinde `doctor`'ın kendi kimliğiyle denetimi 6.613 ms sürdü (`files-share` Warning "yavaş"), hizmetin son denetimi 1.772 ms |
| Deponun iş parçacıkları | G/Ç yolu en çok **64** (sınır; ortanca 24), istekler yolu en çok 45 (ortanca 15), denetiminki en çok 1. 19 anlık görüntüde deponun iş parçacıklarından en çok 53'ü (G/Ç) ve 19'u (istekler) bir dosya çağrısında görüldü (açmaları görmeyen süzgeçle, 15.4); havuzdan hiçbiri paya giden bir çağrıda değil |
| İş parçacığı havuzu | 3–4 iş parçacığı; kuyruk ortanca 130, en çok 204 |
| Sınırı ne koydu | Düğümün iki işlemcisi (makinenin işlemcisi %100, `yanki` yaklaşık %77). Yük aracı istemci makinesinin işlemcisinin yaklaşık %10'unu kullandı, kendi kuyruğu en çok 2 |
| Sohbet | 210 mesaj, hepsi gitti ve geldi; onay ortanca 110 ms, p99 314, en çok 420 ms; varış ortanca 120 ms. `/readyz` ortanca 76 ms, en çok 244 ms |

13.2'deki boşaltma tablosunun laboratuvardaki karşılığı: gerçek 8 MiB'lık boşaltma boşta yaklaşık 6 ms, bu yük altında ortanca
10–68 ms, en çok 205 ms sürdü (15.2), yani tablonun +200 ms satırının altında. Parçanın 1,7 sn'si burada çoğunlukla 8 MiB'ın
yüz eşzamanlı yükleme arasında taşınmasıdır (466 MiB/sn ÷ 100), boşaltma değil. Sohbetin ve hazır olmanın buradaki süreleri dosya
yükünün iki işlemciyi doyurmasının sonucudur, paya beklemenin değil (15.7).

### 15.4 Susan sunucu, aynı yük altında (iki koşu)

Aynı 200 istemci; kural yükün 121. sn'sinde eklendi, yaklaşık 140 sn sonra kaldırıldı, yük kural kalktıktan sonra 100 sn
daha sürdü. `doctor` sessizliğin yaklaşık 15. ve 89. saniyesinde. Yığınlar 4 sn'de bir.

| | (a) | (b) |
|---|---|---|
| Kural | 18:44:11,6Z; 139,9 sn | 18:53:45,5Z; 140,2 sn |
| Kuraldan önce yolda | 200 istek: 96 parça, 2 açma, 2 iptal, 100 indirme | 200: 100 parça, 100 indirme |
| Sınırı aşan ilk çağrı | **4003 +4,8 sn** (`OpenWrite`, bir parça) | **4003 +4,9 sn** (`Write`, bir parça) |
| Denetimin 4000'i | +10,0 sn (adım `Timeout`) | +6,1 sn |
| Yoldaki parçalar | 96'sı **503**, +4,8…+5,8 sn'de (en uzun istek 7,3 sn) | 89'u 503, +4,9…+6,0 sn'de (en uzun 6,8 sn); 11'i **204**, +4,9…+5,4 sn'de: yazma ve boşaltmaları kuraldan önce bitmişti, tutamacın kapatılması sınırı aştı, istek 6,2–7,1 sn |
| Yoldaki indirmeler (gövde akarken) | 100'ü de +4,9…+5,35 sn'de **kesildi** (bağlantı kapandı; 503 değil) | 100'ü +5,1…+5,4 sn'de kesildi |
| Yoldaki açma ve iptal | 2 açma 503 (+5,4 sn); 2 iptal 204 (+5,3 sn) | — |
| Sessizlikte başlayan dosya istekleri | 2.202, hepsi 503; **hiçbiri 1 sn sürmedi**: indirme ortanca 5,9 ms (en çok 39), parça 80 ms (en çok 657; 8 MiB'lık gövde), açma 3,7 ms (en çok 295) | 2.212: 2.211'i 503, bir iptal 204 (52 ms); hiçbiri 1 sn sürmedi: indirme 11,5 (49), parça 85 (993), açma 13,5 (562) ms |
| Deponun iş parçacıkları (ölçer) | G/Ç yolu +2 sn'den, istekler yolu +7 sn'den +34 sn'ye dek **64'te**, denetiminki 1: toplam 129 = 2 × 64 + 1; +35 sn'de üçü de 0 | G/Ç +1 sn'den, istekler +6 sn'den +34 sn'ye dek 64, denetiminki 1; +35 sn'de 0 |
| Yığınlarda | G/Ç yolunun 64'ü `WriteFile`'ı başlatırken, istekler yolunun 37'si `CloseHandle`'da ve 4'ü `GetFileAttributesEx`'te, denetiminki `GetFileAttributesEx`'te; ölçerin istekler yolunda saydığı 64'ün öteki **23'ü sınıflandırılmadı** (aşağıda) | G/Ç 64 `WriteFile`, istekler 41 `CloseHandle` (öteki 23 sınıflandırılmadı), denetiminki `GetFileAttributesEx` |
| İş parçacığı havuzu | 3'ten 6'ya; kuyruk ortanca 0 (en çok 159, toplu yanıtın saniyesinde); 34 anlık görüntünün **hiçbirinde havuzun bir iş parçacığı paya giden bir dosya çağrısında değil**; dördünde biri arama dizininin yerel dosyalarında (açma, boşaltma) | 3'ten 6'ya; kuyruk ortanca 0 (en çok 185); 35 görüntüde yok; dördünde biri arama dizininin yerel dosyalarında (boşaltma, bellek eşlemesi) |
| Sohbet, sessizlikte | 140 mesaj, hepsi gitti ve geldi; onay ortanca 2,3 ms, p99 242, en çok 248 ms; varış ortanca 2,3, en çok 294 ms | 140: onay 2,3 / 167 / 176 ms; varış 2,4, en çok 242 ms |
| Sohbet, önce (yük altında) ve sonra | Önce 90: onay ortanca 125, en çok 418 ms; sonra (kural kalktıktan 30 sn sonra) 69: 107 / 267 ms | Önce 91: 124 / 396 ms; sonra 68: 136 / 290 ms |
| `/readyz`, `/healthz`, sessizlikte | 140'ar, hepsi 200 (önce `Healthy`, +5 sn'den `Degraded`); ortanca 1,6 ve 0,5 ms, en çok 223 ve 75 ms (önce ortanca 71 ve 37 ms) | Ortanca 1,7 ve 0,5 ms, en çok 145 ve 84 ms (önce 79 ve 38) |
| `doctor` (+14,5 / +15,1 sn) | Komut 5,5 sn; `files-share` **Error** `Timeout` ("A file share call (Info) did not return within 5 s", 5.055 ms); hizmetin satırı `serviceFailedStep: Timeout` | Aynı, 5.069 ms |
| `doctor` (+89,3 / +89,6 sn) | 1,4 sn; `Root` (`0x80131620`) 307 ms'de | 1,5 sn; `Root` 198 ms'de |
| Kural kalkınca | **4001 15,1 sn sonra** (denetim 26 ms); `/readyz` aynı saniyede `Healthy`; yeniden başlatma yok | **4001 25,9 sn sonra** (28 ms) |
| Yükleme ve indirme kendiliğinden | İlk parça 204 kural kalktıktan 24,5 sn sonra (aracın bekleme aralığı en çok 16 sn), ilk bütün indirme 93 sn sonra; kural kalktıktan sonra başlayan 150 indirmenin hepsi bütün indi | 26,0 sn; 104 sn; 100 indirme |
| Bırakılan geçici nesneler | Kural sırasında yoldaki 2 iptal: `204`, oturum "iptal" (2) olarak kaldı, 64 MiB'lık geçici nesneleri payda | Sessizlikte gelen 1 iptal, aynı biçimde |

Okunan. (1) **`docs/operations.md` 13.2'nin ve 13.3'ün iddiaları gerçek bir SMB sunucusunda, 200 istekle tuttu.** Sınırı aşan
ilk çağrı 503'ü ve payın işaretini 5 sn'de getirdi; sonraki istekler paya dokunmadan milisaniyelerde 503 aldı; susan sunucu
tam olarak `2 × ShareCallWorkers + 1` (129) iş parçacığı tuttu, havuzdan hiçbirini; sohbet ve hazır olma sessizlikte boştaki
hızlarında koştu (yükteki hızlarından iyi, çünkü dosya yükü durdu); düğüm yeniden başlatılmadan döndü, yükleme ve indirme
kendiliğinden sürdü. 12.2'de 16–37 sn bekleyen istekler burada en geç 6 sn'de yanıt aldı. (2) **Geliştirme makinesinin
bloklanan deposundan farkları:** SMB'nin kendisi bağlantının kopmasından yaklaşık 33–35 sn sonra bütün bekleyen çağrıları 53
ile bitirdi, deponun iş parçacıkları sessizliğin tamamı boyunca değil, +35 sn'ye kadar tutuldu; ondan sonra Windows çağrıların
çoğuna 53'ü hemen verdi (`doctor` 89. sn'de 200–300 ms'de `Root`), ama denetimin işçisi sessizlik boyunca iki kez daha 8–15
sn bloklandı. Denetimler sabit 15 sn'lik düzende başlar (4000 ve 4001 hep saniyenin x1,6 ya da x6,6'sında; başlamanın kendisi
logda yazmaz, düzenden çıkarıldı). İşçi yığınlarda (a)'da +69,1 ve +73,2 sn'de (+65,0'daki denetim; +77,3'te boştu) ve
+110,1…+118,3 sn'de (+110,0'daki denetim; +122,3'te boş), (b)'de +78,6…+86,8 sn'de (+76,1'deki denetim; +91,0'da boş) ve
+123,6…+131,8 sn'de (+121,1'deki denetim; +135,9'da boş) bir dosya çağrısında göründü: bloklar planlı bir denetimle başladı,
(a)'da 8–12, (b)'de 11–15 sn sürdü; kural kalkarken işçi boştaydı. Dönüş: (a)'da kural 18:46:31,49'da kalktı, 0,1 sn sonraki
denetim (18:46:31,6) geçmedi, bir sonraki (46,6) geçti, yani tam bir aralık; (b)'de kural 18:56:05,73'te kalktı, 10,9 sn
sonraki denetim (18:56:16,6) de geçmedi, bir sonraki (31,6) geçti: 25,9 sn, işçi boşken bir aralıktan uzun. Geçmeyen denetimin
adımı durum değişmediği için logda yazmaz; en olası neden SMB istemcisinin sunucuya henüz yeniden bağlanmamış olmasıdır
(15.2'de açık tutamaklar kural kalktıktan 19 ve 39 sn sonra yeniden bağlandı), gösterilmedi. `docs/operations.md` 13.3 buna
göre düzeltildi. (3) **Gövdesi akan indirmeler 503 alamaz**, bağlantıları sınırda kesildi; her biri düğüm logunda üç
satır bıraktı, ikisi Error ("An unhandled exception …", yığınıyla), sessizlik başına 300 satır (15.7, 1. madde). *(2026-12-14,
kapanış denetiminin üçüncü bölümünden: bu turdan sonra değişti. `m4-share-outage-polish`'ten (2026-12-13) beri kesilen
indirme yığın yazmaz, dosya uçlarının oran sınırının arkasından olay 4040 ile sayılır (`Outcome: connection cut`); gövdesi
başlamamış indirme 503 alır; `m4-closing-debts`'ten (`66a64553`) beri kesilen yanıtın istek satırı Warning'dir, `ResponseCut`
taşır ve yalnız düğüm logundadır (`docs/operations.md` 13.3). Yeni davranış yalnız sınamalarla gösterildi; bu turun yapısı
(`89d8eb37`) iki paketten öncedir ve laboratuvarda yeniden koşulmadı.)* (4) Kısa sıçramalar:
sohbetin onayı ve `/readyz` 200 isteğin aynı saniyede yanıtlandığı ya da kesildiği anda (+5 sn) 248 ve 223 ms'ye çıktı (iki
işlemci); sessizliğin geri kalanında ortanca 2 ms. (5) Düğüm logunda dosya çağrıları dışında payı bekleyen bir şey yok: iki
sessizlikte de yalnız 4003, 4000, 4001, bir 4010, oranla sınırlanmış 4040 satırları ve indirmelerin satırları; arka plan
işleri (Defender durumu, dizin eşitlemesi) olağan zamanlarında yazdı. (6) Sessizlikte iptal edilen yüklemeler `204` aldı, oturumları
"iptal" kaldı ve 64 MiB'lık geçici nesneleri payda durdu. Hangi kuralın geçtiği kodun okunmasıyladır, görülmedi: iptal pay
erişilemezken nesneyi silmeye girişmez, oturumu "iptal" işaretler ve 204 döner (`FileUploads.CancelAsync`); süpürücü
oturumları yalnız süreleri geçince okur, yani bu nesneler `docs/operations.md` 13.6'nın tablosunun ilk satırıyla (açılıştan
24 + 1 saat sonra) gider; ikinci satır ("iptalde; iptal bitiremediyse bir sonraki turda") tamamlanmış yüklemelerin işaretli
satırlarınındır. Süpürme görülmedi (nesneler temizlikte payla birlikte silindi). `docs/protocol.md`'nin "İptal sırası" bu
durumu söylemez (15.7, 5. madde). Payın `probe/` klasöründe nesne kalmadı. *(2026-12-14, kapanış denetiminin üçüncü
bölümünden: bu turdan sonra değişti. `m4-share-outage-polish`'ten (2026-12-13) beri süpürücünün oturum geçişi süresi
dolmamış iptal edilmiş oturumları da okur ve içeriklerini pay erişilebilir olduğu ilk turda kaldırır (pay erişilemezse geçiş
durur, işaret kalır); "24 + 1 saat" artık geçerli değildir ve `docs/protocol.md`'nin "İptal sırası" bunu bir cümleyle söyler.
İptalin kendisi değişmedi (yine `204`). Yeni davranış yalnız sınamalarla gösterildi; laboratuvarda görülmedi.)*

**"Havuzdan hiçbir iş parçacığı paya giden bir çağrıda beklemedi" ne kadar sağlam.** İki dayanağı var, ağırlıkları eşit.
*Ölçerler:* havuzun iş parçacığı sayısı sessizlikte 3'ten 6'ya çıktı, kuyruğu ortanca 0 (en çok 159 ve 185, 200 isteğin aynı
saniyede yanıtlandığı anda); `docs/operations.md` 13.2'nin "kuyruğun boşalmaması ve sayının saniye saniye artması" işareti yok.
12.2'nin yapısında bekleyen her istek havuzun bir iş parçacığını SMB'nin süresince tutuyordu; burada 200 istek yoldayken sayı
6'yı geçmedi. *Yığınlar:* düğüm sürecinin 4 sn'de bir anlık görüntüsü (Windows'un `PssCaptureSnapshot`'ı, süreç her seferinde
15–53 ms durdu); her yönetilen iş parçacığının Windows'taki adı (`GetThreadDescription`: çalışma zamanının havuzu kendi iş
parçacıklarına ".NET TP Worker" ve ".NET ThreadPool IO", depo kendi iş parçacıklarına "yanki-share", "yanki-share-io",
"yanki-share-check" adını verir) ve ClrMD'nin okuduğu yığını. Araç bir iş parçacığını, yığınının üstteki 12 çerçevesinden
biri dosya sisteminin bir çağrısıysa "dosya çağrısında", yığınında `Yanki.Files.` çerçevesi de varsa "paya giden" saydı.
**Bu süzgecin ölçülmüş bir kör noktası var.** İmleri (`Interop+Kernel32.CreateFile`, `…FlushFileBuffers` …) çalışma zamanının
ürettiği çağrı kalıplarının adlarına (`Interop+Kernel32.<CreateFilePrivate>g____PInvoke`, `<FlushFileBuffers>g____PInvoke`)
uymaz; bir çağrı ancak altındaki bir `System.IO` ya da `SafeFileHandle` çerçevesi bir ime uyarsa görüldü (kapatmalar,
yazmalar ve bilgi çağrıları öyle görüldü). Sonuçları: (i) ölçerin +7…+34 sn'de istekler yolunda 64 saydığı işçiden yığınlarda yalnız 37–41'i bir
dosya çağrısında göründü, **23'ü görünmedi**; araç sınıflandırmadığı deponun iş parçacıklarının yığınını yazmadı, ne
beklediklerini söyleyemeyiz. Bütün koşular boyunca deponun hiçbir iş parçacığı `CreateFile`'da sınıflandırılmadı (sağlıklı
yükte 1.507 açma varken) ve (a)'nın 4003'ünü bir açma (`OpenWrite`) yazdı: 23'ün açmada beklemesi en olası açıklamadır,
gösterilmedi. (ii) Aynı süzgeç havuzun iş parçacıklarını da kaçırdı: sessizliklerde havuzun bir iş parçacığı her koşuda dört
görüntüde arama dizininin yerel dosyalarındaydı (Lucene'in açması ve boşaltması, `SearchIndexRoot`'un boşaltması, bir bellek
eşlemesi); araç bunlardan yalnız birini saydı. Havuz için kapatan şey: araç **her** havuz iş parçacığının üst dört çerçevesini
her görüntüde, sınıflandırsın ya da sınıflandırmasın, yazdı. Düzeltme turunda bu satırlar üretilmiş kalıpların adlarını da
tanıyan bir desenle yeniden okundu (betik ve çıktısı paketin karalama klasöründe): sessizliklerde havuzun 155 ve 181 örneğinin
140 ve 163'ü boş bekliyordu (`GetQueuedCompletionStatus`), ötekiler soket, TLS, özet hesabı ve yukarıdaki yerel dosya
çağrılarındaydı ya da yönetilen kod çalıştırmıyordu (8 örnek: yerel bir çerçeve doğrudan `WorkerThreadStart`'ın üstünde ya
da hiç yönetilen çerçeve yok); hiçbiri paya giden bir çağrıda değil. Kaçırabileceği: 4 sn'den kısa bir bekleyiş (bu
sessizlikte paya giden çağrılar yaklaşık 30 sn bloklandı) ve üst dört çerçevesinde dosya çağrısı görünmeyen bir bekleyiş.

### 15.5 Yavaş bağlantı: gerçek süreler 5 sn'lik sınıra karşı

`docs/operations.md` 13.2, 1 MiB'lık bir okuma ya da yazmanın ya da 8 MiB'lık bir boşaltmanın 5 sn'yi aşacağı kadar yavaş bir
bağlantının susan bir sunucu sayılacağını söyler. 15.3'ün 200 istemcilik yükü altında (düğümün işlemcisi %100) iki kez 10
tekrarla (15.2'nin tablosu): en uzun tek çağrı okuyucunun açılması 470 ms, 1 MiB'lık bir yazmanın tamamlanması en çok 347 ms,
1 MiB'lık okuma 311 ms, 8 MiB'lık boşaltma en çok 205 ms. Payın kendi denetimi (oluşturma, yazma, boşaltma, yeniden
adlandırma, okuma, silme bir arada) en çok 2,6 sn. Pay: her çağrıda en az yaklaşık 10 kat, boşaltmada en az 24 kat; bu
laboratuvarda, bu yükte. Trafik biçimlendirilmedi, araç eklenmedi.

### 15.6 Gösterilmeyenler (bu turdan sonra)

- Açık bir SMB oturumunda yanıt vermeyi bırakan sunucu (kural bağlantıları düşürdü; 12.6'daki gibi açık); başka Windows ve SMB
  sürümleri, DFS ad alanı, çok kanallı SMB, ayrı bir dosya sunucusu makinesi, yavaş bir bağlantı.
- Sessizlikte tamamlanan ve taranan yüklemeler (yük yüklemeleri iptal etti), önizleme ve küçük resimler.
- Birden çok düğüm; gMSA (hizmet LocalSystem).
- Ölçerin istekler yolunda 64 saydığı işçilerden 23'ünün, yığınlarda dosya çağrısında görünmediği sırada neyi beklediği
  (yığınları yazdırılmadı; en olası açıklama açma, 15.4).

### 15.7 Lidere bildirilenler

1. **Gövdesi akan indirme, sessizlikte log satırı yağdırır.** Okuması sınırı aşan her indirmenin bağlantısı kesildi (istemci
   için doğru davranış: yarım gövde bütün sanılmaz) ama hata ara katmanına "yakalanmamış kural dışı durum" olarak ulaştı: her
   indirme için Error düzeyinde iki satır (`An unhandled exception has occurred while executing the request` ve Kestrel'in
   `An unhandled exception was thrown by the application`, ikisi de `BlobStoreUnavailableException` yığınıyla) ve bir Warning
   (`The response has already started`); iki sessizlikte 300'er satır, yarım saniye içinde. 4040'ın oran sınırı bunları
   kapsamaz. Ürün değişikliği gerekip gerekmediği liderindir. *(2026-12-14: lider değiştirdi, `m4-share-outage-polish`
   (2026-12-13): kesilen indirme 4040'ın oran sınırının arkasından sayılır, yığın yazılmaz; istek satırının düzeyi
   `m4-closing-debts`'te (`66a64553`) Warning oldu. Yalnız sınamalarla gösterildi; 15.4 (3)'ün notu.)*
2. `yanki doctor`'ın kendi denetimi sınırı aşınca kendi süreci aynı log klasörüne bir 4003 yazar (`Call: Info`, istek yok):
   bir kesintide `doctor` çalıştırılırsa yönetici iki 4003 görür. Belgede yazmıyor. *(2026-12-14: lider değiştirdi,
   `m4-share-outage-polish` (2026-12-13): `doctor`'ın akışında sınırı aşan çağrı 4003 yazmaz ve durumu işaretlemez, sonucu
   kendi satırında söyler. Yalnız sınamalarla gösterildi; laboratuvarda görülmedi.)*
3. Sağlıklı yükte G/Ç yolu sınırına (64) değdi, 503 olmadı; uzatan yazmayı başlatan çağrı bu yükte ortanca 33–36 ms. Daha
   büyük bir düğümde ya da daha çok eşzamanlı parçada `ShareCallWorkers`'ın payının ne olduğu ölçülmedi.
4. İki işlemcili laboratuvar düğümü 200 dosya istemcisiyle işlemcide doydu: sağlıklı dosya yükü altında sohbetin onayı
   ortanca 110–125 ms (boşta 2 ms). Çıkış kriterinin 8. satırı geliştirme makinesinde ölçülmüştü; bu bir kapasite notudur,
   pay kesintisinin sonucu değil. *(2026-12-14: lider M7'nin kapasite listesine aldı (planın "`m4-lab4` birleşti" girdisi,
   karar 5); 3.4'ün notu ve en üstteki 2026-12-14 bloğu 8. satırda bunu anar.)*
5. **Kesintide iptal `204` verir, içerik payda kalır.** Pay erişilemezken `DELETE /uploads/{id}` `204` döndü, oturum "iptal"
   işaretlendi ve 64 MiB'lık geçici nesne payda kaldı (iki koşuda üç iptal; biri sessizlikte başlayıp 52 ms'de yanıt aldı). Kodun
   okunmasıyla nesneyi süpürücü açılıştan 24 + 1 saat sonra kaldırır (`docs/operations.md` 13.6'nın ilk satırı); süpürme
   görülmedi. `docs/protocol.md` "İptal sırası" `204`'ü "oturum, parçalar ve paydaki dosya kaldırılır" diye tanımlar; 503'ü
   ya da ertelenmiş silmeyi anmaz. Protokole göre istemci için sonuç aynıdır (iptal edilmiş yükleme sonra her istekte `404`);
   fark payda bir güne dek kalan içerik ve protokolü okuyanın beklediğidir. Protokole bir cümle mi eklenir, davranış mı
   değişir (pay erişilemezken iptale 503, ya da süpürücünün iptal edilmiş oturumu süresini beklemeden alması), liderindir;
   `docs/protocol.md` dondurulmuş dosyadır, bu turda değişmedi. *(2026-12-14: lider davranışı değiştirdi,
   `m4-share-outage-polish` (2026-12-13): iptal yine `204` verir, artık süpürücü iptal edilmiş oturumun içeriğini pay
   erişilebilir olduğu ilk turda kaldırır ve protokolün "İptal sırası" bunu bir cümleyle söyler. Yalnız sınamalarla
   gösterildi; 15.4 (6)'nın notu.)*

### 15.8 Laboratuvarda kalanlar

Temizlikten sonra (19:02Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi: üç makinenin bütün güvenlik duvarı
kuralları turdan önceki listeyle **aynı** (düğüm 340, SQL makinesi 346, istemci 324; aynı özetler); payı açmak SQL makinesinde
hiçbir kuralı değiştirmedi (paylaşım kuralları önce ve sonra 55). Bizim engelleme kuralımız iki geçişten ve iki koşudan sonra
her seferinde kaldırıldı. Düğümde servis, klasörler, ürünün kuralı, sertifika, araçlar yok; istemci makinesinde araç klasörü
yok; SQL makinesinde pay, klasörü (bırakılan üç geçici nesneyle birlikte), veritabanı, giriş ve yedek geçmişi yok; dizinde
birim yok. Kalanlar: düğümde Defender'ın koruma geçmişinde bir yeni öğe (hizmetin ilk açılışta kendiliğinden yaptığı tarayıcı
kanıtı; 18'den 19'a), laboratuvar hesabının geçici klasöründeki üç eski MSI günlüğü (10.4) ve Windows'un kendi günlükleri.

## 16. Laboratuvar, üçüncü masaüstü turu: gerçek arızada geri çekilme ve 6. satırın kalan kullanıcı ayağı

14.2'nin bulduğu arıza (kabuğun varsayılan çözümleyici bayrağıyla sayfa bu istemcide hiç yüklenmiyordu) yalnız bu istemcide
gerçektir; kabuğun geri çekilmesi (planın "`m4-resolver-fallback` birleşti" girdisi, `docs/operations.md` 16 "Proxy") geliştirme
makinesinde bir dikişle ve süreç öldürülerek gösterilmişti. Liderin kararı: masaüstü, geri çekilme burada görülmeden dağıtılmaz.
Bu tur onu gerçek arızada gördü (16.2) ve 14.3'ün denemediği yedek ayağı koştu (16.3). Ürün kodu değişmedi. Aynı üç makine,
aynı kurallar (13. bölümün girişi, 13.1 ve 14.1). 2026-12-13, 19:27–19:58 UTC. Ham günlükler ve betikler laboratuvarı
adlandırdıkları için depoda değil, paketin karalama klasöründedir.

### 16.1 Koşullar ve adlı sapmalar

13.1'in ve 14.1'in bütün satırları geçerlidir (Windows Server 2025 istemci, tek istemci, etkileşimli oturum yok, uygulama
standart sınama kullanıcısının PowerShell Direct oturumunda, **oturum 0'da**; betikle üretilmiş kök ve atılabilir anahtar; üç
makine alan üyesi; tek düğüm, LocalSystem, SQL Server 2022; dosyalar düğümün yerel klasöründe; derleme burada, imza yalnız
laboratuvarda). Bu turun farkları:

| Kalem | Değer |
|---|---|
| Yapı | `main` 6c1117ca (geri çekilme bu yapıda). **A = 0.0.65535** (sürüm bu çalışma ağacında indirildi, derlemeden hemen sonra `git` ile geri alındı), **B = 0.1.0**; ikisine de turun açık değerleri derlendi. Düğümde yalnız B yayımlandı (sıra 1); öteki imzalayanın paketi imzalandı ama yayımlanmadı |
| Ürün ilkeleri | `AuthServerAllowlist` = düğümün adı. **`UseSystemProxyResolver` yok (ürünün varsayılanı)** her açılışta; yalnız 16.2'de adı geçen iki açılışta 1 ve 0 |
| WebView2 ilkesi | `AdditionalBrowserArguments` yalnız DevTools kapısı için (sürücü, 13.1'deki gibi). Sekiz açılışta aynı değere motorun hata ayıklama günlüğü anahtarları eklendi: 16.2'nin süreç listesi okunan altı teşhis açılışı (paragraf "Motorun olayı") ve yedi ilk açılıştan ikisi (üçüncü geri çekilme koşusunun açılışları); o açılışların süreleri ötekilerle aynı aralıktadır |
| Kurulum türü | 16.2 makine kapsamında (laboratuvar hesabı, yükseltilmiş `msiexec /i A /qn ALLUSERS=1 SERVER_URL=…`), 16.3 kullanıcı kapsamında (16.3'ün ilk satırı) |
| İnternetsiz | 13.2'deki giden engelleme kuralı 19:33Z'den temizliğe (19:56Z) kadar açıktı. Kanıt: kural eklendikten sonra internete iki TCP denemesi ve adla bir HTTPS denemesi başarısız, düğüm 200; her durumda istemcinin **bütün süreçlerinin** kurulu ve kurulmakta olan TCP bağlantılarının birkaç anlık okuması (hiçbirinde laboratuvar ağı dışına bağlantı yok); açık proxy durumunda proxy'nin günlüğü. Güvenlik duvarının engellenen paket günlüğü bu turda açılmadı (14.7'nin dosyası hâlâ hizmetçe tutuluyor) |
| Hizmetler | İstemcide hiçbir hizmete dokunulmadı. Düğümde yalnız kendi `Yanki` hizmetimiz 16.2'nin "düğüm durmuşken" denemesinde iki kez durduruldu ve başlatıldı |
| Tarayıcının kanıtı | Bu turda `yanki doctor --prove-scanner` koşulmadı; düğüm tarayıcının kanıtını kurulumdan sonra kendisi üretti (`doctor`: "Scanning is on and proven on this node") |

### 16.2 Bölüm 1: geri çekilme, gerçek arızada

Her açılış: makineye kurulu A, standart sınama kullanıcısı (yönetici değil, "Medium Mandatory Level", oturum 0) uygulamayı kişi
gibi (`yanki-desktop.exe`, anahtarsız) başlattı; süreler kabuğun kendi günlüğünden (`shell.jsonl`), o açılışın `process.start`
satırına göre. "İlk açılış" kayıt dosyası (`proxy-resolver.json`) silinmiş açılıştır: birincisinde kullanıcının veri klasörü
bütünüyle silindi, ötekilerinde yalnız kayıt (oturum yerinde kaldı); üç yapılandırmanın ve 16.3'ün ilk açılışlarında veri
klasörü bütünüyle silinmişti.

**İlk açılış, düğüm çalışırken: 17 açılışın hepsi geri çekildi ve sayfa yüklendi, tetik her seferinde `deadline`.**

| Ölçü (17 açılış: 7 + 6 teşhis + 3 yapılandırma + 16.3'ün A'sı) | En az | Ortanca | En çok |
|---|---|---|---|
| `process.start` → ilk `nav.start` | 0,19 sn | | 0,32 sn |
| `process.start` → `proxy-resolver.fallback` | 4,22 sn | 4,26 sn | 4,35 sn |
| `process.start` → `proxy-resolver.rebuilt` | 5,43 sn | 5,56 sn | 5,71 sn |
| `process.start` → bayraksız web görünümünde `nav.done` (`Loaded`, 200) | 5,52 sn | 5,63 sn | 5,80 sn |

Her `proxy-resolver.fallback` satırı: `trigger: deadline`, `engine: Silent` (motor isteği ağa hiç koymadı), `windows: {status:
200}` (Windows'un düğümün ping'ine yanıtı 21–34 ms; proxy'de 28, PAC'ta 34), `waitedMs` 4 022–4 036 (gezinmeden 3 sn, Windows'un
turu, 1 sn sonraki ikinci okuma). Ardından `proxy-resolver.recorded` ve `proxy-resolver.rebuilt` (`cause: browser-exited`,
`attempt: 1`, geri çekilmeden 1,2–1,4 sn sonra: ilk tarayıcı sürecinin bitmesi beklendi). `rebuild-retry`, `rebuild-failed`,
`restored` ya da `watch-failed` hiçbir açılışta yok. Kayıt dosyası her seferinde `{"runtime":"158.0.4370.61","trigger":"deadline",
"at":…}`. Geri çekilmeden sonra oturum sessizce açıktı (sürücü bağlandığında oturum isteği 200; düğümün listesinde `kerberos`).

**Motorun olayı (`webview.process-failed`) bu 17 açılışın hiçbirinde gelmedi; çünkü çözümleyici süreci o sürede ölmedi.** Altı
teşhis açılışında, ayrı bir oturumdan ~60 ms arayla okunan süreç listesi ve süreçlerin tutamaçları: çözümleyici süreci
(`--utility-sub-type=proxy_resolver.mojom.SystemProxyResolver`, `--service-sandbox-type=proxy_resolver`) `process.start`'tan
0,2 sn sonra başladı, geri çekilmenin ilk tarayıcı sürecini kapatmasına kadar (~4,3 sn) **yaşadı** ve tarayıcıyla birlikte çıkış
kodu **0** ile bitti. Yine de motorun sayfa isteği o süre boyunca proxy çözümlemesinden çıkmadı (`engine: Silent`). Aynı
açılışlarda ilk tarayıcının kendi hata ayıklama günlüğünde (geri çekilmeden önce dosya adı değiştirildi; yeniden kurulan
tarayıcı ayrı dosyaya yazdı) "Child Process Crashed" satırı yok. WebView2 profilinde çökme raporları oluştu (profil en çok dördünü tuttu; tutulan dördünün oluşma anı, o açılışların
çözümleyici sürecinin başladığı an); biri okundu: süreç kimliği çözümleyici süreçininki, dökümün zamanı sürecin başladığı an, kural dışı durum `0x80000003`,
adres `msedge.dll`'de, 20 modül, `winhttp.dll` yok: 14.2'deki dökümle aynı imza. Yani bu turda süreç başlarken bir rapor yazdı ve
**yaşamayı sürdürdü ama çözümlemeyi hiç yanıtlamadı**; 14.2'de aynı raporlu süreç bir açılışta 0,21, birinde 5,6 sn sonra öldü
(motor günlüğü). Ölümün zamanı için bu turun tek kanıtı aşağıdaki "düğüm durmuşken" açılışlarıdır (`process.start`'tan 5,28 ve 5,38 sn). Sürecin **en
başta** öldüğü bir açılış bu turda görülmedi; o durumda olayın gelip gelmediği gösterilmedi.

**Olay gelince** (aşağıda, düğüm durmuşken; iki açılış): `webview.process-failed` `processKind: 4`
(`UTILITY_PROCESS_EXITED`), `reason: 3`, `exitCode: -2147483645` (`0x80000003`), `description: "WinHttp Proxy Resolver"`,
`phase: Waiting(2)`; aynı milisaniyede `proxy-resolver.fallback` `trigger: event`, kayıt `trigger: event`, `rebuilt` 0,36–0,37 sn
sonra. Olay `process.start`'tan 5,28 ve 5,38 sn sonra, yani 3 sn'lik sürenin **ardından** geldi. Gözlenen bu kadardır: düğüm
çalışırkenki 17 açılışta çözümleyici geri çekilmeden önce ölmedi, o yüzden olay hiç görülmedi ve onlar için olayın zamanı yoktur;
+5,3 sn yalnız bu iki düğüm-durmuş açılışından gelir. Süre (4,22–4,35 sn'de geri çekilme) bu turun açılışlarında olaydan önce
davrandı; ölüm bu iki açılıştaki gibi geç olursa her zaman böyle olacağı bir çıkarımdır. 14.2'deki gibi erken bir ölümde (bir
açılışta 0,21 sn) olayın süreden önce gelip gelmediği gösterilmedi.

**İkinci açılış** (kayıt yerinde, ilke yok): `proxy-resolver.skipped` (`reason: record`, `runtime: 158.0.4370.61`), `window.built`
`systemProxyResolver: false`, geri çekilme ve denetim satırı yok, sayfa `process.start`'tan **0,28 sn** sonra yüklendi. 16.3'te B'nin
açılışı da kayıt yüzünden aynı biçimde bayraksız açıldı.

**İlke.** `UseSystemProxyResolver` = 1 (kayıt yerinde): `proxy-resolver.record-ignored` (`recorded: 158.0.4370.61`), bayrakla
açıldı, yine `deadline` ile geri çekildi (4,24 / 5,43 / 5,51 sn), kayıt yeniden yazıldı. `UseSystemProxyResolver` = 0:
`policy.proxy-resolver` `system: false`, hiçbir `proxy-resolver.*` satırı yok (izleme yok), sayfa 0,28 sn'de yüklendi.

**Üç yapılandırma, ürünün varsayılanıyla** (makine kapsamı; her durumda veri klasörü silinmiş, kayıt yok; 13.2'deki gibi
yapılandırma kullanıcının `HKCU`'sunda, sınama proxy'si kopyalanıp çalıştırıldı ve bu turda her `CONNECT`'in `User-Agent`'ını da
yazdı):

| | (a) Doğrudan | (b) Açık proxy | (c) PAC |
|---|---|---|---|
| İlk açılış | geri çekildi `deadline` 4,28 sn, yüklendi 5,68 sn | 4,25 / 5,53 sn | 4,32 / 5,80 sn |
| Windows'un kendi isteği (denetimin ping'i) | doğrudan; düğümün günlüğünde açılıştan 3,28 sn sonra `GET /api/v1/ping` 200 | proxy'nin günlüğünde açılıştan **3,23 sn** sonra düğüme ilk tünel (`User-Agent`'sız, WinHTTP'nin `CONNECT`'i); ilk web görünümünden düğüme hiç tünel yok, WebView2'nin tünelleri ancak yeniden kurulumdan sonra | açılıştan **3,29 sn** sonra düğüme `User-Agent`'sız ilk tünel (PAC'la proxy'den); WebView2 PAC dosyasını ancak yeniden kurulumdan sonra istedi, tünelleri ondan sonra |
| Sessiz oturum | `kerberos`, istemcinin adresinden | aynı | aynı |
| Mesaj | masaüstünden giden düğümün geçmişinde; öteki kişinin WebSocket'le gönderdiği masaüstünde göründü | aynı | aynı |
| Dosya | 256 KiB yukarı ve 256 KiB aşağı, iki yönde **SHA-256 eşit**, durum `CLEAN` | aynı | aynı |
| Güncelleme bildirimi | `update.manifest` `route: devtools`, 200, sıra 1, B sunuluyor, `update.not-installing` "installed for the machine" | aynı, proxy'den | aynı, PAC'la proxy'den |
| Trafiğin yolu (TCP sahipleri) | düğüme WebView2 ve kabuk (`yanki-desktop`) | düğüme yalnız proxy süreci; WebView2 ve kabuk yalnız 127.0.0.1:8888'e | aynı |
| İnternete denemeler | örneklemelerde dışarı bağlantı yok | proxy Microsoft adreslerine giden denemeleri reddetti (`login.live.com`, `config.edge.skype.com`, `odc.officeapps.live.com`, `edge.microsoft.com`, bir telemetri adresi; WebView2'nin mi, kullanıcının oturumundaki başka bir bileşenin mi olduğu ayrılmadı) | PAC'ın "DIRECT" dediği aynı denemeler kurala takıldı |

**Geri çekilmemesi gereken: düğüm durmuşken** (iki açılış; düğümün hizmeti durduruldu, istemciden .NET'le ping zaman aşımı:
bağlantı reddedilmedi, yanıtsız kaldı). Beklenen (`docs/operations.md` 16, "Yanıt
gelmezse"): Windows da ulaşamadığı için geri çekilme yok, kayıt yok, denetim yinelenir. **Görülen: geri çekildi ve kayıt yazıldı,
ama `deadline`'la değil `event`'le.** 3 sn'deki denetimin Windows isteği düğüme ulaşamadığı için WinHTTP'nin 5 sn'lik süresini
bekliyordu; o beklerken (+5,28 ve +5,38 sn) çözümleyici süreci öldü ve olay tasarım gereği hemen geri çekti (olayda Windows'a
sorulmaz). Denetimin sonucu geri çekilmeden sonra geldi ve atıldı: `proxy-resolver.check` satırı yok. Bayraksız web görünümü
düğümü bekledi: ilk gezinme 21 sn sonra `Failed` (`webError: 7`), kabuğun yerel hata sayfası, kabuğun kendi yeniden denemesi; düğüm
yeniden başlatılıp hazır olunca sayfa **kendiliğinden yüklendi** (birinde `process.start`'tan 57,98 sn sonra, düğüm hazır olur olmaz; ötekinde 43,13 sn). Yani bu istemcide düğüm durmuşken de sonuç doğrudur (motorun çözümleyicisi gerçekten ölmüştür),
ama "düğüme ulaşılamıyorsa geri çekilme ve kayıt yok" kuralı **gösterilmedi**: o yalnız `deadline` tetiği içindir ve burada olay
ondan önce geldi. `deadline`'ın `Network` kararı (ve 10/30/60 sn'lik yinelemeler) gerçek istemcide görülmedi; 3 sn'lik sürenin
sağlıklı bir bayraklı açılışta yanlış ateşlemediği de burada gösterilemez (bu istemcide bayraklı her açılış arızalıdır).

**Web görünümü kurulamayan kabuk** (`m4-resolver-fallback`'in ikinci bölümü, gerçek durumunda). Sınama kullanıcısı istemcinin
Administrators grubuna **yalnız bu adım için** eklendi (belirteç: Administrators etkin, "High Mandatory Level", oturum 0), makineye
kurulu A yükseltilmiş başlatıldı: `process.start`, `proxy-resolver.skipped` (kayıt vardı), sonra **16 ms sonra**
`webview.create-failed` `{"step":"startup","hresult":"0x8000401a","exitCode":3}`; süreç çıkış kodu **3** ile bitti. 1,0 sn sonra
başlatılan `--quit` 8,03 sn'de döndü, çıkış kodu 4, günlükte `instance.handoff-timeout` (`boundMs: 8000`). İlk süreç o sırada çoktan
bitmişti; aynı şey hiç örnek çalışmazken standart kullanıcının `--quit`'inde de görüldü (8,04 sn, kod 4, aynı satır). Bu, 16.5'te
lidere bildirilen bir kusurdur. Grup üyeliği sonra kaldırıldı ve doğrulandı.

### 16.3 Bölüm 2: 6. satır kullanıcı kapsamında, kabuğun doğrulayıp tuttuğu paketle

**Bu bölümdeki iki kurulum (A'nın kullanıcı kapsamlı kurulumu ve kabuğun tuttuğu paketin kurulumu) yükseltilmiş bir hesapla
yapıldı ve yalnız 6. satıra sayılır; 5. satırın standart kullanıcı maddesine hiçbir zaman sayılmaz.** Doğrudan yapılandırma,
**ürünün varsayılan çözümleyicisiyle** (ilke yok), kural açık (internetsiz). Uygulamanın kendisi her adımda aynı kullanıcının
yükseltilmemiş oturumunda çalıştı.

1. Sınama kullanıcısı Administrators'a eklendi; yükseltilmiş oturumundan `msiexec /i A /qn SERVER_URL=https://<düğüm>:8443/`
   (ALLUSERS yok): 0, 1,04 sn; `HKCU\Software\Yanki\Desktop\InstallDir` kullanıcının `Programs` klasörü, HKLM'de ürün anahtarı
   yok; MSI günlüğü: `DisableMsi` 1, "MSI_LUA: Credential prompt not required, user is an admin", `MSIINSTALLPERUSER = 1`. Üyelik
   kaldırıldı.
2. Yükseltilmemiş oturum (Administrators belirteçte yok, "Medium Mandatory Level"): A `--background` ile (oturum açılınca
   başlatılır gibi). İlk açılış: `deadline` ile geri çekildi (4,30 sn), sayfa 5,71 sn'de yüklendi; oturum sessizce açık, oturum
   kimliğinin özeti `cabdd0be…`; IndexedDB ve localStorage'a işaret.
3. Kabuğun kendi turu (açılıştan 32 sn sonra): `update.manifest` `route: devtools` 200, sıra 1, `update.offer` 0.1.0 (4 173 824
   bayt), `update.package` `route: devtools` 161 ms, `update.state` "ready" (boyut, SHA-256, Authenticode ve sabitlenmiş imzalayan
   geçmeden yazılmaz), devirden önce bildirim yeniden (`trigger: hand-over`), `update.handed-over`, beş saniyelik izleme
   **`update.install-refused` `code: 1625`** 100 ms'de (14.3'teki gibi: yükseltilmemiş kullanıcı kapsamlı kurulumu sunucu
   Windows'unun `DisableMSI` varsayılanı reddeder). Kabuğun tuttuğu dosya `…\Yanki\Desktop\updates\yanki-desktop-update.msi`:
   4 173 824 bayt, SHA-256 düğümün yayımladığıyla eşit (`b14ea5ac…`), Authenticode `Valid`, imzalayan turun imzalayanı. A açık,
   aynı oturum, işaret yerinde.
4. A `--quit` ile kapatıldı (5,4 sn): başarılı bir devirde A'nın kendisi çıkardı; burada devir reddedildiği için çıkış elle
   yapıldı. Kullanıcı yeniden Administrators'a eklendi; yükseltilmiş oturumundan **kabuğun tuttuğu dosya** kabuğun argümanlarıyla
   kuruldu: **`msiexec /i <o dosya> /qn /norestart`**. Kabuğun geçtiği `RELAUNCH=1` **bırakıldı**: o, kurucuya uygulamayı kuran
   kullanıcı olarak başlattırır; burada kuran yükseltilmiş oturumdur ve oturum 0'da yükseltilmiş kabuk web görünümünü kuramaz
   (16.2), B'nin ise yükseltilmemiş açılması gerekir. `RELAUNCH` olmadığı için paket `MSIRMSHUTDOWN`'ı da kendisi koymadı (A zaten
   kapalıydı). Sonuç **0**, 1,03 sn; MSI günlüğü: `WIX_UPGRADE_DETECTED` (A), `RemoveExistingProducts`, "Skipping action:
   LaunchAfterUpdate (condition is false)", "Installation completed successfully", sürüm 0.1.0, `MSIINSTALLPERUSER = 1`; kurulu
   dosya 0.1.0, `HKCU` `ServerUrl` yerinde. Üyelik kaldırıldı.
5. Yükseltilmemiş oturum: B, kurucunun başlatacağı gibi **`yanki-desktop.exe --after-update`** ile: `process.start` `version
   0.1.0`, `proxy-resolver.skipped` (A'nın kaydı), `update.start` `afterUpdate: true`, `last: Applied`, **`update.applied`
   `0.1.0`**, `update.state` "updated"; sayfa 0,31 sn'de yüklendi; **aynı oturum** (özet `cabdd0be…`, yeniden giriş yok), **işaret**
   IndexedDB'de ve localStorage'da, uygulamanın sohbet veritabanı yerinde; kabuğun `updates\` klasörü silinmiş. B'nin kendi
   bakışı: `update.current` (`offered 0.1.0`). Düğümün günlüğü: `manifest` 200, `packages/0.1.0` 200, devirden önce `manifest` 200,
   B'den `manifest` 200.

**Ne gösterildi, ne gösterilmedi.** Gösterilen (yükseltilmiş kurulumla, doğrudan yapılandırmada, varsayılan çözümleyiciyle):
kullanıcı kapsamında kabuğun indirip doğruladığı paketin kurulması, B'nin `--after-update` ile açılması, B'de oturumun ve yerel
verinin durması, B'nin güncellemeyi uygulanmış saydığı. **Gösterilmeyen**: kabuğun kendi `msiexec` çağrısının başarması (bu
istemcide `DisableMSI` varsayılanı onu 1625 ile reddeder; etkileşimli bir oturum ya da `DisableMSI` = 0 ister), kurucunun
`RELAUNCH=1` ile B'yi kendisinin başlatması, A'nın devirden sonra kendiliğinden çıkması ve Yeniden Başlatma Yöneticisi'nin
kullanıcı oturumundaki davranışı; 5. satırın standart kullanıcısı (değişmedi, 13.7). Açık proxy ve PAC'ta bu yedek ayak
denenmedi (14.3 onlarda devire kadar gösterdi).

### 16.4 Kriterlerin durumu (bu turdan sonra)

13.7'nin ve 14.6'nın yerine geçmez; onları bu turun gösterdikleriyle tamamlar.

- **6. satır**, maddeler:
  - *"İnternete çıkışı olmayan makinede sessiz kurulum"*: makine kapsamında 13.2 (ilke 0) ve bu tur (16.2, **ürünün
    varsayılanıyla**); kullanıcı kapsamında yükseltilmiş hesapla 14.3 (ilke 0) ve 16.3 (varsayılanla). Kanıt kural, kuraldan
    sonraki denemeler, bütün süreçlerin bağlantı örneklemeleri ve proxy'nin günlüğü (16.1).
  - *"(a) özel CA'lı https", "(b) açık proxy", "(c) PAC"*: 13.2 ilke 0'la; bu turda üçü de **ürünün varsayılanıyla**, her birinde
    ilk açılış gerçek arızada geri çekilerek (16.2). Ürünün varsayılanıyla sayfanın bu istemcide yüklenmemesi (13.5 (1), 14.2)
    artık geçerli değildir: varsayılan, ilk açılışta ~5,6 sn boş pencereden sonra yüklenir, sonraki açılışlar beklemeden.
  - *"Bir kez makine kapsamında, adres ilke anahtarından"*: 13.2 (değişmedi).
  - *"Oturum açar (alan üyesinde sessiz)"*: varsayılanla da her durumda `kerberos`.
  - *"WS bağlanır, mesaj gider ve gelir, dosya yüklenir ve indirilir"*: varsayılanla üç yapılandırmada, SHA-256 eşit.
  - *"Güncelleme turu aynı yoldan geçer"*: bildirim varsayılanla üç yapılandırmada WebView2'nin yolundan (makine kapsamı:
    yalnız "yeni sürüm var"); kullanıcı kapsamında kabuğun turu devire kadar 14.3'te (ilke 0, üç yapılandırma) ve bu turda
    (varsayılan, doğrudan); **kurulum, B'nin açılması, oturum ve yerel veri** kullanıcı kapsamında bu turda gösterildi, yalnız
    doğrudan yapılandırmada ve **kurulum yükseltilmiş oturumdan, `RELAUNCH=1`'siz** (16.3); kabuğun kendi `msiexec`'inin başarması
    gösterilmedi. Paketin WinHTTP yolu gösterilmedi (WebView2'nin yolu hiç başarısız olmadı).
  - Adlı sapmalar 13.1, 14.1 ve 16.1'dedir; hepsi Windows Server 2025, oturum 0, tek istemci.
- **5. satır, laboratuvar ayağı**: değişmedi (13.7, 14.6). Standart hesabın yükseltme istemeden kurulumu ve güncellemesi bu
  istemcide gösterilemez. *(2026-12-14: M4'ün kapanışında 5. satırın adlı sapmasıdır; 13.7'nin notu. 6. satırın bugünkü
  hükmü ve adlı sapmaları en üstteki 2026-12-14 bloğundadır.)*

### 16.5 Lidere bildirilenler

1. **Bu turun gerçek arızasında tetik her seferinde `deadline`'dı, olay değil.** Düğüm çalışırkenki 17 açılışta çözümleyici
   süreci başlarken bir rapor yazdı ama geri çekilmeye kadar (~4,3 sn) yaşadı; ölmediği için olay görülmedi. Olayın zamanı
   yalnız iki düğüm-durmuş açılışından bilinir (+5,28 / +5,38 sn); sürenin (+4,22–4,35 sn) geç bir ölümden hep önce davranacağı
   bir çıkarımdır. 14.2'deki erken ölüm (bir açılışta 0,21 sn) bu turda yinelenmedi; o durumda olayın süreden önce gelip gelmediği
   gösterilmedi. Etkilenen makinenin ilk açılışı
   5,52–5,80 sn (17 açılış, ortanca 5,63 sn); `docs/operations.md` 16'nın "yaklaşık 6 sn"i doğrudur.
2. **Düğüm durmuşken geri çekilme ve kayıt oldu** (olayla, 16.2). Arıza gerçek olduğundan sonuç yanlış değildir, ama işletim
   belgesinin "Windows da ulaşamıyorsa geri çekilme yok, hiçbir şey hatırlanmaz" cümlesi yalnız süre tetiği için doğrudur; olay
   tetiği Windows'a sormaz. Bir bağlantı reddi değil düşürme gören (güvenlik duvarı) bir ağda Windows'un denetimi 5 sn'ye kadar
   sürer ve olay araya girebilir. Belgeye bu ayrım yazıldı (`docs/operations.md` 16); davranışın kendisi liderindir.
3. **Hiç örnek çalışmazken `--quit` 8 sn bekler ve 4 koduyla biter** (16.2: yükseltilmiş ve standart kullanıcıyla birer kez,
   `instance.handoff-timeout`). Kod (`main.rs`, kurulumda `--quit` için `handle.exit(0)`) burada hemen 0 ile bitmesini bekler;
   bu istemcide süreç bekçinin sınırına kadar yaşadı. Bir dağıtım betiği `--quit`'i "uygulamayı kapat" diye her makinede
   koşarsa her seferinde 8 sn ve başarısız kod görür. Yalnız bu istemcide görüldü (geliştirme makinesinde ürün ikilisi
   çalıştırılmaz); düzeltme ya da belge liderindir.
4. 13.5 (1)'in ve 14.5 (1)'in "varsayılanla sayfa yüklenmez"i geri çekilmeyle kapanmıştır (bu istemcide); kayıt dosyası ve
   `proxy-resolver.fallback` satırı belgede yazıldığı gibidir.

### 16.6 Laboratuvarda kalanlar

Temizlikten sonra (19:58Z) durum denetimi ve laboratuvarın kendi "kalan yok" denetimi: üç makinenin bütün güvenlik duvarı
kuralları turdan önceki listeyle **aynı** (düğüm 340, SQL makinesi 346, istemci 324; aynı özetler); istemcinin güvenilen kök
listesi aynı (28); Administrators (3 üye) ve Remote Management Users turdan önceki gibi, bizden üye yok; ilke anahtarları turdan
önceki gibi yok; WinHTTP proxy "Direct access"; istemcide ürün (iki kapsamda), araç klasörü, sınama kullanıcısının profili
(WebView2 profili, kayıt dosyası ve çökme raporlarıyla birlikte) yok; düğümde servis, klasörler, ürünün kuralı, kimliğin dört
sertifikası ve anahtarları yok; SQL makinesinde veritabanı, giriş ve yedek geçmişi yok; dizinde birim yok. SQL makinesine hiçbir
şey kurulmadı. **14.7'nin kalanı yerinde**: istemcide `%SystemRoot%\System32\LogFiles\Firewall\pfirewall.log` (12 570 bayt) ve
klasörü; istemci 14. turdan beri yeniden başlamadı (çalışma süresi turun başında 9 sa 25 dk), dosya hâlâ güvenlik duvarı
hizmetince tutuluyor, silinmedi; bu tur dosyaya bir şey eklemedi (engellenen paket günlüğü kapalı kaldı). Ayrıca: düğümde
Defender'ın koruma geçmişinde hizmetin kendi tarayıcı kanıtının öğesi ve Windows'un kendi günlüklerindeki kurulum ve oturum açma
olayları.

## 17. Bu makinede yerel ölçümler: pay deposu ve kabuğun geri çekilmesi (2026-12-13)

2026-12-14'te yazıldı (kapanış denetiminin üçüncü bölümü: işletim belgesi bu ölçümleri "ölçüldü" diye anıyordu ve kayıtta
bölümleri yoktu; 2. ve 8. satırların yeniden ölçülmemesinin dayanağı da bunlardır). Bu bölüm yeni bir şey ölçmedi. Her sayı
üç paketin (`m4-share-silence`, `m4-share-writes`, `m4-resolver-fallback`) ve karar turlarının günlüklerinden ve sonuç
dosyalarından okundu; ham çıktılar paketlerin karalama klasörlerindedir, depoda yoktur. İşletim belgesinin ve planın sayıları
günlüklerle karşılaştırıldı; aşağıdaki her sayı günlükteki sayıdır. Plan ve belge kimi yerde aynı ölçümün iki koşusundan
farklı birini anar; orada ikisi de yazılır (17.2, 17.4). Günlükle ayrışan iki yuvarlama bulundu ve işletim belgesinde düzeltildi
(13.2, yerel sessizlik paragrafı): ilk düzeltmeden sonra `/readyz` "en çok 1 ms" değil 1,2 ms'dir (50 istek), düzeltmeden önce
dosya istekleri "20 sn" değil 18–20 sn bekledi (200 istekte indirmelerin ortancası 17,8 sn). Saatler UTC'dir, "yerel saat"
diye yazılanlar dışında.

### 17.1 Koşullar

| Kalem | Değer |
|---|---|
| Makine | Geliştirme makinesi (bölüm 1: 32 mantıksal işlemci, 16 fiziksel çekirdek); paylaşılıyordu, pilot durmuştu. Sayılar tanı amaçlıdır: bir gerilemeyi ya da yokluğunu gösterir, hiçbir ölçüt satırını kapatmaz |
| İşlemci | Depo ölçümleri çoğunlukla 0-23'e kapatılmış süreçte (testin yazdığı "24 logical processors"); `m4-share-writes`'ın ilk sürümünün zorla açma koşuları kapatılmadan (testin yazdığı "32 logical processors"); her satırda yazılır |
| Depo ölçümleri | Sunucu bütünleştirme testleri (`Yanki.IntegrationTests`, Debug yapısı, `YANKI_FILES_MEASURE=1` ile açılan ölçüm testleri): gerçek SQL'li (LocalDB) bir düğüm ya da yalnız depo; pay yerel bir klasördür (dosya önbelleğinden). Sessizlik ve yavaşlık bir dikişle üretilir: depo paya giden çağrıyı ya da boşaltmayı bekletir. Gerçek SMB yoktur (gerçek SMB 12 ve 15'tedir) |
| Depo yapıları | `m4-share-silence`: önce = dalın tabanı `317062c2`'nin deposu; sonra = paketin ilk düzeltmesi (16 işçi), sonra karar turu (64 işçi, denetimin ayrı işçisi). `m4-share-writes`: önce = `aa1c69a1`'in deposu (okuma ve yazmayı isteğin iş parçacığında başlatır), ilk sürüm (başlatma isteklerin işçilerinde), karar turunun sürümü (ayrı G/Ç yolu, 256 KiB önden okuma) |
| Kabuk ölçümleri | Kabuğun sınama derlemesi (`--features test-run`); önce = `aa1c69a1`'in kabuğu, sonra = paketin düzeltilmiş derlemesi (`30762671`'in kodu); düğüm ürünün `yanki.exe`'si (sunucu toplayıcısı, 24 yığın); web'in üretim yapısı; düzenek 0-23'te |

### 17.2 Susan pay, yerelde: düzeltmeden önce ve sonra

`ShareSilenceTests.Measure_file_requests_entering_a_silent_share`: düğüm ayaktayken pay 20 sn susar (paya giden her çağrı
sessizlik bitene dek bekler); o sırada 2, 50 ya da 200 dosya isteği (parça, indirme, açma) girer; yanında bir sohbet
göndericisi ve `/readyz` ile `/healthz` yoklaması koşar. Payın denetimi ürünün varsayılanıdır (15 sn'de bir, 5 sn sınır). İşlemci
0-23. Sayılar sessizliğin içindendir.

| İstek | Yapı | Sohbet onayı en çok (ms) | `/readyz` en çok (ms) | Havuz iş parçacığı / kuyruk en çok | Paya giden çağrıda bloklanan iş parçacığı (havuzdan) | Dosya isteklerinin yanıtı |
|---|---|---|---|---|---|---|
| 2 | önce (`317062c2`) | 1,9 | 24,5 | 12 / 2 | 3 (3) | 503, 20,03 sn |
| 50 | önce | 10.489,3 | 7.964,3 | 46 / 50 | 35 (35) | 503, ortanca 20,01 sn |
| 200 | önce | 16.375,0 (sessizlikte 12 mesaj) | 13.292,0 | 75 / 157 | 68 (68) | 503; parça ve açma ortanca 20,01–20,02 sn, indirme 17,8 sn |
| 2 | ilk düzeltme (16 işçi) | 25,8 | 3,4 | 12 / 2 | 4 (0) | 503, 5,02 sn |
| 50 | ilk düzeltme | 2,0 | 1,2 | 24 / 4 | 16 (0) | 503, en geç 5,04 sn |
| 200 | ilk düzeltme | 22,6 | 1,0 | 24 / 3 | 16 (0) | 503, en geç 5,05 sn |
| 200 | karar turu (64 işçi + denetimin işçisi), iki koşu | 2,6 ve 2,3 | 3,6 ve 3,1 | 44 / 4 ve 44 / 3 | 65 (0): 64 + 1 | 503; türlerin ortancaları 5,03–5,07 ve 5,03–5,05 sn, en geç 5,07 ve 5,05 sn |

Önceki yapıda iki istek zararsızdı, elli istek sohbeti 10,5 sn durdurdu: laboratuvarın iki istekle gördüğü "sohbet etkilenmedi"
(12.2) doğruydu ve yanıltıcıydı. Sonraki her yapıda havuzun hiçbir iş parçacığı paya giden bir çağrıda bloklanmadı. Karar
turunun iki koşusu aynı ölçümün iki koşusudur (17:01 ve 17:54 yerel saat): işletim belgesinin 13.2'si birincisini (2,6 / 3,6
ms, 5,03–5,07 sn), planın "`m4-share-silence` birleşti" girdisi ikincisini (2,3 / 3,1 ms, 5,05 sn) anar. Aynı turun 10 sn'lik
sessizlik sınaması (`Two_hundred_file_requests_in_a_silent_share_leave_chat_and_readiness_alone`, düzeltmesiz yapıda düşer)
iki koşuda da geçti: sohbet onayı en çok 2,1 ve 1,9 ms, 503 en geç 2,05 sn.

### 17.3 Kapı zorla açılınca: okuma ve yazmayı başlatan çağrı beklerse

`ShareSilenceTests.Two_hundred_file_requests_in_a_silent_share_whose_writes_block_their_thread_leave_chat_and_readiness_alone`:
okuma ve yazmayı başlatan çağrının kendisi pay sustuğunda bekler (bir sağlıklı payın eşzamanlı tamamladığı yazmanın en kötüsü);
200 dosya isteği, 10 sn sessizlik, 2 sn sınır.

| Yapı | Koşu | İşlemci | Başlatırken bloklanan okuma ve yazma (havuzda) | Sohbet onayı en çok (ms) | `/readyz` en çok (ms) | Havuz kuyruğu en çok | Pay tarafından tutulan iş parçacığı en çok | Dosya isteklerinin yanıtı | Sınama |
|---|---|---|---|---|---|---|---|---|---|
| önce (`aa1c69a1`) | ilk deneme | 32 | 45 (45) | 8.680,4 | 8.680,3 | 263 | 72 | parçalar 204 ya da 400, ortanca 10,0 sn; indirmeler 503, açmalar (ikisi dışında) 503, ortanca ~9,3 sn | düştü |
| önce | karar turu | 24 | 32 (32) | 6.623,4 | 6.622,8 | 296 | 72 | parçalar 204 ya da 400, en geç 10,04 sn; indirme ve açma 503, ~7,3 sn | düştü |
| ilk sürüm (başlatma isteklerin işçilerinde) | iki koşu | 32 | 50 ve 63 (0) | 1,9 ve 3,3 | 1,0 ve 3,4 | 16 ve 93 | 65 | 503, en geç 2,05 ve 2,08 sn | geçti |
| ayrı G/Ç yolu | karar turu | 24 | 64 (0), hepsi G/Ç yolunda | 2,3 | 3,7 | 20 | 129 (64 + 64 + 1) | 503, en geç 2,06 sn | geçti |
| ayrı G/Ç yolu | düzeltme turu | 24 | 64 (0) | 3,5 | 3,4 | 2 | 129 | 503, en geç 2,06 sn | geçti |

Önceki yapının ilk denemesinin sayıları (45, 8,7 sn, 263) işletim belgesinin 13.2'sinde "bir önceki deneme" diye geçer.

### 17.4 Sağlıklı yolun bedeli ve yoğun ama sağlıklı pay

*İşçiye geçiş (açma ve kapama).* `ShareSilenceTests.Measure_the_healthy_path`, yalnız depo, var olan bir nesneyi 20.000 kez açıp
kapatır (2.000 ısınmadan sonra), üç koşu. "Sonra" 0-23'te koştu (aynı koşunun sessizlik ölçümünün başlığı 24 işlemci yazar);
"önce"nin koşusu işlemci sayısını yazmaz.

| | Önce (`317062c2`) | İlk düzeltme |
|---|---|---|
| Açma + kapama, çağrı başına | 32,4 / 28,8 / 20,8 µs | 62,0 / 60,9 / 60,2 µs |
| Aynı anda 200 açma + kapama, sonuncusunun bitişi | 7,1 / 4,3 / 4,5 ms | 8,9 / 5,9 / 8,1 ms |
| 100 MiB yükleme (açma, 13 parça, tamamlama) | 356 / 198 / 178 ms | 211 / 179 / 181 ms |
| 100 MiB indirme | 132 / 120 / 104 ms | 132 / 108 / 103 ms |

*G/Ç'yi başlatmanın yolu* (`m4-share-writes`'ın karar turu, aynı test; önce `aa1c69a1`, sonra ayrı G/Ç yolu; her yan için üçer
koşulu iki tur, aynı oturumda, yani altışar koşu; işlemci 0-23; aralık ve ortanca):

| | Önce | Sonra |
|---|---|---|
| 1 MiB okuma | 52–106 µs (ortanca 72) | 67–124 µs (88,5) |
| Var olan baytların üzerine 1 MiB yazma | 99–113 µs (105) | 80–144 µs (127,5); altı koşunun beşi öncekilerin hepsinden yavaş |
| Dosyayı uzatan 1 MiB yazma | 304–339 µs (318,5) | 318–420 µs (350) |
| 100 MiB yükleme | 178–336 ms | 189–342 ms |
| 100 MiB indirme | 104–158 ms | 86–167 ms |

Bu turda "önce"nin açma + kapaması da (o depo `m4-share-silence`'ın işçilerini zaten taşır) 58–72 µs'tir.

*Yoğun ama sağlıklı pay* (`ShareFlushLoadTests`): istemciler 15 sn boyunca oluşturma, açma, 1 MiB yazma, boşaltma, kapatma,
silme yapar; her boşaltmaya (denetiminkine de) 200 ya da 500 ms eklenir; yanında saniyede bir denetim; sınır 5 sn; işlemci
0-23. `m4-share-silence`'ın karar turu (64 işçi, denetimin ayrı işçisi), iki koşu:

| İstemci | Boşaltma | Denetimler (15'in 15'i geçti), en kısa–en uzun | Parça p50 / p99 | İşçi yokluğundan 503 | Depo iş parçacığı en çok |
|---|---|---|---|---|---|
| 50 | +200 ms | 208–238 ve 208–257 ms | 233 / 266 ve 234 / 250 ms | 0 | 51 + 1 |
| 50 | +500 ms | 507–530 ve 508–524 ms | 516 / 546 ve 515 / 540 ms | 0 | 51 + 1 |
| 200 | +200 ms | 208–224 ve 207–222 ms | 671 / 984 ve 668 / 1.050 ms | 0 | 64 + 1 |
| 200 | +500 ms | 516–526 ve 509–521 ms | 1.574 / 2.606 ve 1.560 / 2.180 ms | 0 | 64 + 1 |

İşletim belgesinin 13.2'sindeki tablo birinci koşudur. İlk düzeltmenin düzeni (16 işçi, denetim isteklerle aynı sırada),
200 istemci ve +500 ms'de: üç denetimin üçü 5 sn'de düştü, 38 istek işçi yokluğundan 503 aldı, parça p50 / p99 5.254 / 11.179
ms; işletim belgesinin "eski düzende her denetim düşmüş, 38 istek" cümlesi budur.

*Yanında indirme ve büyük parçalarla* (`YANKI_FLUSH_SIDE=1`): aynı yükün yanında art arda 100 MiB'lık indirmeler (64 KiB'lık
okumalar) ve 8 MiB'lık parça yazan iki istemci. `m4-share-writes`'ın ilk sürümü (başlatma isteklerin işçilerinde) 200 istemcide
indirmeyi saniyede 357–389 / 136–143 MiB'tan (önce) 0,8 / 0,3 MiB'a indirdi, 8 MiB'lık parçanın ortancası 0,73 / 1,6 sn'den
1,28–1,29 / 2,8–3,2 sn'ye çıktı (+200 / +500 ms; ikişer koşu; paketin düzeltme turu, işlemci 0-23). Karar turunun karşılaştırması (önce
`aa1c69a1`, sonra ayrı G/Ç yolu; aynı oturum; 50 istemcili satırlar ikişer, 200 istemcili satırlar beşer koşu; işlemci 0-23;
indirme MiB/s, parça ortancası ms; "yazma gecikmesi" her yazmanın başlatanını o kadar eşzamanlı tutması):

| İstemci | Boşaltma | Yazma gecikmesi | İndirme önce | İndirme sonra | 8 MiB parça önce | 8 MiB parça sonra |
|---|---|---|---|---|---|---|
| 50 | +200 ms | 0 | 1.797–2.637 | 3.181–3.208 | 219 | 220–223 |
| 50 | +500 ms | 0 | 2.448–2.813 | 3.336–3.451 | 518–521 | 517–539 |
| 200 | +200 ms | 0 | 359–394 | 385–419 | 701–727 | 708–789 |
| 200 | +500 ms | 0 | 148–157 | 146–164 | 1.571–1.648 | 1.563–2.266 (ortanca 1.630) |
| 50 | +200 ms | 10 ms | 2.302–2.476 | 3.113–3.131 | 338 | 342–347 |
| 50 | +500 ms | 10 ms | 2.553–2.764 | 3.352–3.365 | 639 | 642–652 |
| 200 | +200 ms | 10 ms | 271–309 | 270–320 | 773–1.117 (ortanca 1.056) | 984–1.314 (ortanca 1.181) |
| 200 | +500 ms | 10 ms | 119–133 | 115–131 | 1.677–2.232 (ortanca 1.820) | 2.119–3.301 (ortanca 3.254) |

Bütün koşularda 15 denetimin 15'i geçti (en uzunu 582 ms), hiçbir istek, indirme ya da parça işçi yokluğundan 503 almadı;
depo iş parçacığı en çok 64 + 64 + 1. "10 ms" satırlarında önce bütün yazmalar havuzun iş parçacığındaydı, sonra hepsi G/Ç
yolunda. Koşulu (%15) kaçıran tek satır sonuncunun 8 MiB parçasıdır (%79); liderin kararıyla kabul edildi (planın
"`m4-share-writes` birleşti" girdisi, karar 3). 10 ms bir varsayımdır: laboratuvarın gerçek payında yük altında (düğümün
işlemcisi doymuşken) dosyayı uzatan yazmayı başlatan çağrı ortanca 33–36 ms sürdü (15.2) ve deponun o gecikmedeki bedeli
ölçülmedi.

*Önden okuma penceresi* (aynı karar turu, işlemci 0-23): kapalıyken (her okuma istediğini getirir) 100 MiB'lık indirme boşta
120–183 ms (üç koşu), yan yükte 50 istemciyle saniyede 2.327–2.507 MiB; 256 KiB'la boşta 86–167 ms (altı koşu; ortanca 138'e
karşı 116,5 ms), 50 istemciyle 3.181–3.451 MiB/s; 1 MiB'la boşta 90–102 ms, 50 istemciyle 5.326–6.094, 200 istemciyle 392–402 /
164–177 MiB/s (+200 / +500 ms). Pencere 256 KiB'ta kaldı (planın girdisi, karar 4).

### 17.5 Kabuğun geri çekilmesi, yerelde

*Etkilenen açılış* (`fallback` senaryosu, düzeltilmiş derleme, 2026-12-13, 16:51:59Z'de başladı): arıza bir dikişle üretilir (yanıt vermeyen
bir proxy betiği adresi; yalnız sınama derlemesinde). İlk açılışta geri çekilme süreç başlangıcından 4.343 ms sonra (Windows'un
kendi isteği 18 ms'de 200 aldı), web görünümü 4.894 ms'de yeniden kuruldu, sayfa 5.923 ms'de yüklendi (oturum ve yerel veri
yerinde); kayıt `deadline` tetiğiyle yazıldı. İkinci açılış kayıt yüzünden anahtarsız başladı ve 1.284 ms'de yüklendi (WebView2'nin
kendi otomatik proxy algılaması dahil). İlke 1: kayıt yok sayıldı, geri çekilme 4.326 ms'de, sayfa 4.953 ms'de. Düğüme
ulaşılamayınca: karar `Network`, kayıt yok, iki denetim, motorun kendi hatası 30.362 ms'de. Çözümleyici süreci öldürülünce olay
tetiği 2 ms sonra geri çekti. Senaryo 73,7 sn'de geçti. (Gerçek arıza laboratuvarda 16.2'dedir: 17 ilk açılışta sayfa 5,52–5,80
sn'de.)

*Olağan açılışın bedeli* (`stall` senaryosu, "shell" türü: ürünün varsayılan açılışı, anahtar açık; Windows'un otomatik proxy
algılaması açık; koşu başına 10 açılış; önce ve sonra iç içe: önce, sonra, önce, sonra; 16:53–17:00Z):

| Koşu | Derleme | Gezinmeden ilk yanıta, ortanca (en çok) | İlk boyamaya, ortanca (en kısa–en uzun) |
|---|---|---|---|
| xb1 | önce | 43 ms (46) | 733 ms (637–819) |
| xn1 | sonra | 55 ms (93) | 733 ms (641–899) |
| xb2 | önce | 46 ms (54) | 762 ms (628–835) |
| xn2 | sonra | 55 ms (63) | 746 ms (619–862) |

Gezinmeden ilk yanıta yaklaşık 10 ms eklendi (izleme açılışta motorun ağ olaylarını dinler); ilk boyamada fark bu ölçümün
içinde görülmedi. Liderin kararıyla bedel kabul edildi ve gürültü diye yazılmaz (planın "`m4-resolver-fallback` birleşti"
girdisi, karar 1). `m4-desktop-quit`'in her açılışta kilidi okuması ayrıca ölçülmedi.