# `@yanki/web`

Yankı'nın web uygulaması (M3, `docs/m3-plan.md` T13). Üretimde `yanki.exe` `dist/`'in yayımlanmış bir kopyasını kendi
kökeninden sunar; geliştirmede Vite sunucusu `/api` ve `/ws`'i yerel bir düğüme iletir. Ürüne geliştirme için hiçbir uç ya
da köken istisnası eklenmez.

## Komutlar (`clients/` içinden)

| Komut                            | Ne yapar                                                                                                                                                                          |
| -------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pnpm --filter @yanki/web dev`   | Geliştirme sunucusu, `http://localhost:5173`                                                                                                                                      |
| `pnpm --filter @yanki/web build` | Üretim derlemesi `dist/`'e (özetli adlar `assets/` altında; her sıkıştırılabilir dosyanın yanında `.br` ve `.gz`); kaynak haritaları `dist`'in dışına, `sourcemaps/`'e            |
| `pnpm --filter @yanki/web size`  | Derlemenin ilk yükleme parçaları, gzip; bütçe 250 kB, aşımda sıfır olmayan çıkış. Derlemez: kaynaklardan eski bir `dist`'i reddeder; derleyip ölçen `clients/`'ta `pnpm size`'dır |
| `pnpm --filter @yanki/web test`  | Bileşen testleri (jsdom; tarayıcı indirilmez; React derleyicisi derlemedeki gibi koşar, `react-compiler.ts`)                                                                      |

## Geliştirme döngüsü

1. Yerel bir düğüm: Development ortamında `https://localhost:8443` dinler. Düğümün `Yanki:Server:PublicUrl`'i vekilin
   hedefiyle aynı köken olmalıdır (`YANKI_Server__PublicUrl=https://localhost:8443`): vekil `Origin`'i yalnız geliştirme
   yapılandırmasında bu kökene çevirir, düğümün çerez ve `Origin` kuralları değişmeden uygulanır. Başka bir düğüm için
   `YANKI_DEV_NODE=https://…` verin. Vekil düğümün geliştirme sertifikasını doğrulamaz (yalnız `vite.config.ts`).
2. Oturum: düğümün veritabanı `yanki-seed` ile tohumlandıysa, Vite'ı tohumlamadaki sırla başlatın
   (`YANKILOAD_RUN_SECRET`, `docs/load-tools.md`) ve tarayıcıda `http://localhost:5173/__dev/session?user=<sıra>` açın:
   geliştirme sunucusu o kullanıcının oturumunu, yük araçlarının türettiği gibi türetip düğümün çerezi olarak koyar ve `/`'e
   yönlendirir. Belirteç hiçbir yere yazılmaz. Bu yol yalnız `pnpm dev`'de vardır. LDAP'ı yapılandırılmış bir düğümde giriş
   sayfası da kullanılabilir (parolayla giriş `http://localhost`'ta yalnız geliştirme derlemesinde açıktır).

## Yapı

- `src/platform/`: web `Platform`'u (`createWebPlatform`; IndexedDB deposunu tek etkin sekme koruması verir), HTTP
  hizmetleri, oturum durumu (`session.ts`), bağlantı durumu (`connection.ts`) ve uygulamanın yaşam döngüsü kaydı
  (`lifecycle.ts`, aşağıda).
- `src/router/`: yönlendirici yalnız toplar. Özellikler yollarını `features/<x>/routes.ts`'te `rootRoute`'a (açık sayfalar)
  ya da `appRoute`'a (oturum gerektiren, kabuğun içi) bağlar ve `router/routes.ts`'e bir satır ekler. `/admin` tembel bir
  parçadır.
- `src/shell/`: kabuk (üst çubuk, gezinme şeridi, bağlantı durumu, tembel parça yüklenemezse yeniden yükleme önerisi),
  bölümlerin üç bölmeli düzeni (`SectionLayout`) ve "başka sekmede açık" ekranı (`OtherTabScreen`).
- `src/features/<x>/`: her özellik kendi klasöründedir ve başka bir özelliğin dosyasını içe aktarmaz (ESLint). Ekranlar
  bileşen paketinden (`src/ui`, `index.ts`'teki kurallar) kurulur; metinler `i18n.tr.ts` (kaynak, `defineCatalog`) ve
  `i18n.en.ts`'tedir (`satisfies TranslationOf`), `messages.ts`'te `defineMessages` ile bağlanır, `useT` ile okunur.
  Büyük-küçük harf ve sıralama `@yanki/i18n`'den geçer (ESLint çıplak `toUpperCase`, `toLowerCase`, `localeCompare` ve
  karşılaştırıcısız `sort`'u reddeder).

## Sohbet ekranı

Sohbet bölümü tek ekrandır (K3): solda konuşma listesi, yanında açık konuşma (başlık, zaman çizelgesi, yazıyor satırı,
yazma alanı). Yollar: `/chat` (hiçbir konuşma açık değil), `/chat/$conversationId` (açık konuşma) ve `/chat/new` (yeni
sohbet). Liste `features/sidebar`'ın `chatRoute`'udur; açık konuşmanın yolu kabuktadır (`shell/conversationRoute.ts`),
çünkü birbirini içe aktaramayan iki özelliği (zaman çizelgesi ve yazma alanı) birleştirir.

- **Bir mesaja atlamanın tek giriş noktası** konuşmanın yoludur: `/chat/<conversationId>?seq=<seq>` (P19 (f)). Arama
  sonucu, Etkinlik öğesi ya da mesaj bağlantısı oraya gider (`search: { seq: String(seq) }` ile); cihazda olmayan
  mesajın çevresini zaman çizelgesi `ChatClient.loadAround` ile okur. Atlama okundu imlecini ve okunmamış sayısını
  değiştirmez; okuyucu oradan en yeni mesaja varıp onu görünce atlama biter ve görülen yine okundu sayılır. Thread
  yanıtına atlama ana akışta kökünü gösterir; arama sonucu ve Etkinlik öğesi bir yanıtta `thread=<kök>` da taşır, panel
  yanıtı (gerekirse eski sayfalarını okuyarak) gösterir (P20 (gb)). Atlanan satır `aria-current`, etiketinde "aranan
  mesaj" ve renk dışı bir çerçeve taşır, listenin sekme durağı olur ve odağı alır; odak bir alandan ya da pencereden
  alınmaz. "En yeni mesajlara dön" ve atlamanın bitişi adresten `seq`'i kaldırır (geçmiş girdisinin yerine); Geri
  düğmesi `seq`'li bir adrese dönerse yeniden atlar. Mesajın içindeki bir uygulama adresi (aynı köken; mesaj bağlantısı,
  sohbet, kanal ya da takım yolu; `src/text/appLink.ts`) aynı sekmede yönlendiriciyle izlenir ve mesaja atlar; öteki her
  bağlantı yeni sekmede açılır (P20 (gi)).
- **Konuşmanın adı** tek kuraldır (`data/hooks.ts`, P20 (fz)): DM'de karşıdaki kişi, grup ve kanalda başlık, Genel kanalda
  "Genel". Takım ağacının dışında (liste satırı ve menüsü, Ctrl+K, başlık, thread paneli, Etkinlik, arama, masaüstü
  bildirimi, kanal ayrıntıları) kanalın adından sonra soluk ikinci metin olarak takımın adı gelir: "Genel · Operasyon";
  erişilebilir ad da bu sıradadır. Takım listesi gelene kadar yalın ad görünür. Ağacın ve takım sayfasının içinde yalın ad
  kalır. Arama süzgeci `in:` iki biçimi de tanır.
- **Zaman çizelgesi penceresi** `@yanki/hooks`'un `useTimeline`'ıdır: yalnız ana akış (kök ve düz mesajlar; thread yanıtı
  satır değildir, T1), mesaj görünümleri (kuyruktaki kendi düzenleme ya da silme hemen görünür), sınırlı (yaklaşık 200
  satır; ekrandan uzak satırlar büyüdüğü yönün karşısından düşer). Okunmamışı çok geride olan konuşma ilk okunmamış
  mesajda, sayfa sayfa yüklenmeden açılır. Pencere en yeni mesaja ulaşmıyorken gelen mesajlar "Yeni mesajlar var"
  düğmesiyle söylenir; motor açık konuşmada büyük bir boşluğu atlarsa pencere en yenilere yerleşir ya da okuyucu yukarıdaysa
  bu düğmeyi gösterir (P20 (gm), `docs/client-core.md`). "Konuşmanın başı" yalnız ilk satır çizilmişken okunur (P20 (gj)).
  Az önce açılan konuşmaya dönüşte pencere bellekten gelir (`m3-web-switch2`) ve liste ayrılırken ölçtüğü satır boylarıyla
  kurulur (`features/timeline/keptList.ts`, `m3-web-switch3`): en yeni satırlar ilk boyanan karede yerindedir. Satırlar,
  genişlik, yazı boyu, tema ya da dil değiştiyse liste ilk açılıştaki gibi ölçer. İlk açılış, atlama ve en yenilere dönüş
  de gizli evresizdir (`features/timeline/measuredOpen.ts`, `m3-web-open`): açıldığı yerin çevresindeki satırlar bir kez
  boyanmadan çizilip ölçülür, liste bu boylarla kurulur ve ilk karede yerindedir (en yeni mesaj altta, ilk okunmamış üstte,
  atlama hedefi ortada). Ana zaman çizelgesi bir satırı "aranan mesaj" diye yalnız istenen mesajın kendisiyse işaretler:
  yanıta atlamada kök işaretsiz ortalanır, işaret ve odak konu panelindeki yanıttadır (P20 (gy) 5).
- **Mesaj biçiminin tek ayrıştırıcısı** `src/text/format.ts`'tir: zaman çizelgesi düğümlerini çizer, liste satırı ve
  bildirim metni (`src/text/plainText.ts`) ile arama parçacığı (`features/search/snippet.ts`) aynı düğümlerden türetilir;
  mention belirteci her yerde tek kuralla okunur. Blok kuralı (tembel devam yoktur, P20 (gl)) yalnız burada vardır: yazma
  alanının önizlemesi yoktur, mention taraması (`features/composer/mentionText.ts`, çekirdeğin gönderim denetimi)
  belirteç düzeyindedir ve blok kuralı taşımaz. Herkese seslenmenin sözcüğü ("@kanal" / "@channel") tek yerdedir
  (`src/text/i18n.*.ts`, `textMessages`): zaman çizelgesi, liste satırı, bildirim, Etkinlik, bahsetme listesi ve arama
  parçacığı onu okur (P20 (ha) 4).
- **Kısayollar** kabuğun kapılarıdır, her bölümde çalışır: "Sohbete git" Ctrl+G ile her yerden (mesaj ve yanıt alanı
  dahil; tarayıcının "sonrakini bul"u orada çalışmaz), Ctrl+K ile yazı alanı dışından açılır; açık bir iletişim
  kutusunda, menüde ya da liste kutusunda ikisi de onu açmaz (P20 (gm), (ha) 3). "Sohbete git" her açılışta boştur:
  her kapanış (seçim, Escape, dış tık) alanı boşaltır (P20 (hc) 3). Arama Ctrl+E ile yazı alanı dışından,
  Ctrl+Shift+F ile her yerden açılır.
- **Satırların erişilebilir dili** (P20 (hc) 3): zaman çizelgesi satırının etiketi kişiye özel bahsetmede "sizden
  bahsediyor" (mesaj herkese de seslense), yalnız herkese seslenen mesajda "herkese sesleniyor"dur; işaret çizgisi iki
  durumda aynıdır. Kendi mesajının durumu yardımcı teknolojiye tek ifadedir ("düzenlendi, Gönderildi", "Kaydediliyor,
  Gönderildi"), göze "düzenlendi" ve onay işareti görünür. Sohbet listesi yalnız görünen satırları çizer; her satır
  toplam içindeki yerini söyler (`aria-posinset`, `aria-setsize`).
- **Açık kanalın başlığı** (P20 (hc) 3) "Kanal ayrıntıları" düğmesi taşır (takımı istemcinin bilmediği kanalda yoktur):
  takım sayfasındaki iletişim kutusunu `/teams/<takım>?channel=<kanal>&back=chat|teams` ile açar (kutu Takımlar
  parçasında kalır). Kapanış başlığın açtığı geçmiş girdisinden geri adım atar, yani tarayıcının Geri'siyle aynı yere,
  konuşmaya döner; sayfa yeniden yüklendiyse konuşma bu girdinin yerine açılır. Kullanıcı kanaldan çıktıysa (burada ya
  da başka yerde) kapanış takım sayfasında kalır; takım sayfasından açılan kutu yine takım sayfasına kapanır
  (`shell/channelDetails.ts`).
- **Sırada bekleyen gönderim** ("Bağlantı gelince gönderilecek") satırında "Vazgeç" taşır: çekirdeğin sıradan silmesi
  `clientMsgId` ile çağrılır; çerçevesi hiç çıkmamışsa kayıt kalkar ve mesaj gönderilmez, çıkmış olabilirse ardına bir
  silme sıraya girer (P20 (gy) 3). Sıradaki gönderim düzenlenmez.
- **Aynı adlı kanal** (P20 (fz), (gy) 1; sunucu kuralı M4'tedir): kanal oluşturma ve yeniden adlandırma, yazarken
  bilinen listeye, gönderirken takımın o an yeniden okunan listesine bakar (okuma başarısızsa hiçbir şey yapılmaz);
  oluşturmadan sonra okunan listede aynı adlı başka bir kanal varsa oluşturan bunu iletişim kutusunda "Kanala git" ya
  da "Katıl" ile görür; hangisinin önce açıldığı bilinmediğinden (kanal kimlikleri zaman sıralı değildir) çiftin iki
  oluşturanına da söylenir (`features/teams/sameName.tsx`).
- **Taslaklar** kullanıcının yerel deposundadır (`useDrafts()`, `Storage.kv`): yerel veriyi silen her yol (oturumu
  kapatma, iptal, sayfa açılışında bulunan iptal, başka kullanıcının girişi) onları da siler.
- **Bildirim tercihi** tarayıcıda kullanıcı başına tutulur ve o kullanıcı açana kadar kapalıdır; gösterilmiş bildirimler
  oturum kapatılınca ya da iptal edilince kapanır. Dil ve tema tarayıcı başınadır. Sekme başlığındaki sayaç bildirim
  düzeyine uyar (`countsAsUnread`).

## Dosyalar (M4, `src/files`)

`docs/m4-plan.md` T9–T12; yükleme kuralları çekirdeğin `@yanki/core/uploads` girişindedir (`docs/client-core.md` "Dosyalar (M4)").

- **İlk yükte yalnız**: ekleme düğmesi (`Attach.tsx`), sohbette ve thread panelinde bırakma alanı, yazma alanına yapıştırma,
  pencere düzeyinde dosya bırakmanın sayfayı terk ettirmesini önleyen iki dinleyici (`attach.ts`) ve verilen dosyaları tembel
  parça yüklenene kadar tutan liste (`hand.ts`; parça yüklenemezse dosyalar sayfa boyunca bekler). Yükleme parçası, düğüm
  düzey 4 ya da üstünü duyurunca sayfa başladıktan sonraki ilk boşta bir kez istenir (`attach.ts`; ilk yükün dışında ve
  ölçüsüne girmez); bu erken istek başarısız olursa ses çıkarmaz, parça dosyalar ilk verildiğinde yeniden istenir. Bir mesajın dosyalarının
  kapladığı yer de ilk yüktedir (`box.tsx`): görselin kutusu mesajdaki boyutlardan önceden bellidir, kod yüklenirken boş kutular
  çizilir, hiçbir şey kaymaz. Tembel parçalar gerekeni `FilesBridge` ve bileşen özellikleriyle alırlar (ilk yükün modülünü doğrudan içe aktarmak
  M4'te ilk yükü bölüyordu; `m5-web-diet`'ten beri bölmez, aşağıdaki "İlk yük").
- **Tembel parçalar** ve bütçeleri (`scripts/measure-size.mjs`): yüklemeler, küçük resim üretimi ve yazma alanının parçası
  (`runtime/`, 14,5 kB), dosya kutuları (`view/`, 5,5 kB), görsel görüntüleyici (`viewer/`, 2,5 kB), blurhash (1,25 kB).
- **Bir seçim, bırakma ya da yapıştırma bir mesajdır.** On dosyadan fazlası, boş dosya ve M4'ün tavanından (128 MiB) büyük
  dosya hiçbir şey açılmadan nedeniyle reddedilir; sözler bu bağlantının bildiği sınırı, tavandan küçükse, yoksa tavanı
  "bilinen sınır" diye söyler (25 MB'lık düğümde 200 MB'lık dosyaya 25 MB). Bağlantı açılırken duyurulan sınır eski olabilir (yöneticinin değişikliği
  bağlantıya ancak bir sonraki bağlantıda ulaşır): ondan büyük ama tavanın altındaki dosya için açma isteği gider (dosyanın
  hiçbir baytı gitmez) ve sunucunun yanıtı geçerlidir. `422 limit_exceeded`'in iki anlamını protokolün kuralı ayırır (dosya
  bilinen sınırdan büyük mü). Büyükse sözler dosyanın izin verilenden büyük olduğunu söyler ve bilinen sınırı adıyla verir
  ("bilinen sınır: 100 MB"), "yeniden dene" yoktur. Değilse iki olası nedeni de söyler (gönderilmemiş yüklemeler sınırda ya da
  dosya sunucunun şu an kabul ettiğinden büyük) ve sırayla önerir: bekleyen gönderimleri bitirin ya da iptal edin; yetmezse
  sayfayı yenileyip yeniden deneyin (yenilenen sayfa güncel sınırı bilir, dosya o sınırdan büyükse sözler onu söyler). Kabul
  edilen ender yanlış ad: sınır yükseltilmiş ve gönderilmemiş yüklemeler sınırdayken bilinen sınırdan büyük dosya "büyük"
  denir; daha küçük bir dosya iki nedenli sözleri alır. Yasaklı tür politikası duyurulmaz, açmada sunucu reddeder ve dosya yalnız "çıkar" seçeneğiyle kalır.
- **Dosyalar kişi gönderince gider** (T12). Seçim alanında bir **taslak kümedir**: yüklemeleri hemen başlar (çekirdekte
  `select(…, { hold: true })`), mesajı kişi Enter'a ya da gönder düğmesine basana kadar sıraya girmez. Gönderimde alanın o anki
  metni (boş olabilir: dosyalar tek başına mesajdır, alanda taslak küme varken gönder düğmesi metinsiz de açıktır) alanın en eski
  taslak kümesinin açıklaması olur, bahsetmeleriyle; sonraki kümeler açıklamasız gider; alan hemen boşalır (`send`). Yüklemesi
  süren küme **giden** olur: alanda açıklamasının kısaltılmış tek satırı, ilerlemesi ve iptaliyle "yükleme bitince
  gönderilecek" der, yüklemeler bitince sıraya girer. Alan o sırada serbesttir: düz metin hemen düz mesaj olarak gider (dosya
  mesajından önce varabilir). Tek ret: alanın bir taslak kümesinde başarısız dosya varsa hiçbir şey gönderilmez, metin kalır ve
  tepsi o dosyada önce yeniden denenmesi ya da çıkarılması gerektiğini söyler (yardımcı teknolojiye de). Giden kümenin dosyası
  başarısız olursa küme "yeniden dene / çıkar" ile kalır ve hiçbir şeyi engellemez; son dosyası çıkarılır ya da kümeden
  vazgeçilirse (sıraya giremeyen küme dahil) açıklaması alana, o arada yazılanın **üstüne** döner (alan sayfada değilse saklı
  taslağa); yazılan hiçbir şey sessizce kaybolmaz. **Enter kaybolmaz ve metni dosyasız göndermez:** küçük resmi hazırlanan
  seçimde basılan Enter o seçime uygulanır. Yükleme parçası bağlanmadan alanın ilk yükteki listede bekleyen dosyası varsa
  gönderim reddedilir (`hand.ts`'in `sendFiles`'ı `null`): Enter bir şey yapmaz, metin alanda ve saklı taslakta kalır, kişinin
  yazdığı hiçbir şey yalnız ilk yük kodunun belleğinde tutulmaz; parça bağlanınca dosyalar alanın taslağı olur, sonraki Enter
  onları metinle gönderir. Parça boşta önceden istendiğinden bu pencere pratikte görülmez. Gönder düğmesi parçayı bekleyen
  dosyaları saymaz. Yazma alanı metni dosya kısmına köprüden verir ve
  alınıp alınmadığını öğrenir; kuralın kendisi tembel parçadadır.
- **Önizleme ve indirme kuralı** (`view/rule.ts`): dosyanın baytları yalnız temiz ya da (politika izin verirken) taranmadı
  durumunda; önizleme yalnız "önizlemesi var" iken ve dosya temizken ya da politika izin verirken taranıyor/taranmadı iken
  istenir; önizlemenin `404`'ü o görünüm için kesindir (durum ya da politika değişmedikçe yeniden istenmez). Önizleme kutusu
  ekranda görününce istenir ve `blob:` adresiyle çizilir; yer tutucu (blurhash) tuvale çizilir. Duyurulan politika taranmamış
  dosyayı yasaklarken kutu "taranmadı" sözlerini korur, önizleme istemez, görüntüleyici açmaz ve tek eylem sunar: "İndirmeyi
  dene". Basılınca sunucuya tek küçük istek gider (ilk baytın aralıklı okuması, `Range: bytes=0-0`); izin varsa asıl indirme
  başlar ve kutu "bu sunucu indirmeye izin verdi, dikkatle açın" der, `409`'da bu sunucunun taranmamış dosyaların
  indirilmesine izin vermediğini söyler (paydaki nesnesi satırıyla uyuşmayan dosya da `409` alır, T11; ayırt edilmez),
  `401`'de oturumun bittiğini, `403`/`404`'te dosyaya artık erişilemediğini; ağ hatası ve `5xx` "yeniden deneyin" der. Soru
  sürerken düğme "Soruluyor" der ve ikinci basış bir şey sormaz. İzinli yanıttan sonraki asıl indirme ikinci bir istektir;
  arada oturum biter ya da başka bir düğüm eski politikayı tutarsa başarısızlığı tarayıcının indirme listesi söyler, kutu
  görmez (kabul edilen boşluk). Basılmadan hiçbir şey istenmez; politika izin verirken her şey yukarıdaki gibidir.
- **Küçük resim** (`runtime/thumbnail.ts`): `createImageBitmap` yön bilgisini uygular ve tarayıcının görsel çözücüsünde çözer ve
  küçültür; JPEG (en uzun kenar 480 px) ve blurhash (4 × 3) üretilir; dosyalar sırayla, bellekte bir görselin çözülmüş hâli
  durur; 50 MiB'tan büyük ya da çözülemeyen görsel önizlemesiz gider. Çözmeden önce boyut görsel öğesinin başlık okumasıyla
  (`naturalWidth`/`naturalHeight`, çizilmeyen öğe çözülmez) alınır; 100 megapikselden büyük görsel (birkaç MB'lık bir tarama
  ya da harita 20000 × 20000 olabilir, çözülmüşü 1,6 GB) hiç çözülmez, boyutlarıyla ve küçük resimsiz gider. Edge'de (bu makine, başsız) 6000 × 4000 bir fotoğraf
  (19 MB JPEG) 181 ms, 4000 × 3000 ~110 ms sürdü; sayfanın iş parçacığındaki en uzun bekleme ~30 ms, uzun görev yok; geçici
  bellek çözülmüş görsel kadardır (6000 × 4000 × 4 = 96 MB).
- **Aramada dosya mesajı** (T15, `m4-search-files`) eklerinin adlarındaki sözcüklerle de bulunur (`rapor_2024.final.xlsx`
  "rapor", "final" ve "xlsx" ile). Sonuç dosyaları taşır; satır onları listelerin dosya satırının sözleriyle söyler ("Dosya:
  ad" ya da "N dosya: ad, ad"), adın eşleşen kısmı işaretli, açıklama varsa ardından; "metni olmayan mesaj" yalnız ne metni ne
  dosyası olan sonuçta kalır. Süzgeç alana `has:file` yazılarak ya da süzgeçlerdeki "Yalnız dosyası olan mesajlar" kutusuyla
  verilir; kutu adreste `has=file` olarak durur. Satırın kodu tembel arama parçasındadır; adın yön işaretleri dosya arayüzünün
  tembel `shownName`'iyle görünür kılınır (ilk yükteki kopyası arama parçasına dışa aktarılsa ilk yüke ~0,07 kB eklerdi; ilk
  yük 249,98 / 250 kB).
- **PDF M4'te yalnız iner** (liderin kararı; pdf.js yok). Uygulama içi çizici (pdf.js 6.5, npm paketinden ölçüldü) tembel olarak 504 kB (gzip; ana parça
  133,5 + çalışan 370,4 kB) getirirdi: dosya arayüzünün bütün tembel parçalarının 20 katından fazla; önerilen bütçe 25 kB'tı.
  Bütçe koşulu tutmadığı için üretim CSP'si altında çalıştırılmadı (çalışan dosyası ve WebAssembly çözücüleri ayrıca
  sınanmalıydı); bağımlılık eklemek de kilit dosyası donmuş olduğundan bu paketin dışında.
- **Ayrılırken ve yenilerken**: taslak ve giden kümeler ve küçük resmi hazırlanan seçim çıkış uyarısında ve sekme devrinde
  bekleyen iş sayılır, sayfadan ayrılırken tarayıcı sorar (tembel parçanın henüz almadığı dosyalar yalnız çıkış uyarısında ve
  sekme devrinde sayılır; parça yüklenmeden sayfadan ayrılırken soran yoktur, metin alanda ve taslakta kalır); yenilemeden sonra yeni sayfa
  yüklemeyi sunucuda iptal eder ve "yükleme iptal oldu, yeniden ekleyin" der (dosya adlarıyla). Oturum kapatma yüklemeleri
  sunucuda da siler. Sekme devrinde eski sekme aktarımları durdurur ve kaydı bırakır; devralan sekme, yenilemedeki gibi,
  yüklemeleri sunucuda iptal eder ve hangi dosyaların yeniden ekleneceğini söyler. Bilinen sınırlar (kabul edildi): giden
  kümenin açıklaması, kişinin onayladığı bir yenilemede (ya da sekme devrinde) kaybolur, yalnız dosya adları söylenir; devir
  anında küçük resmi hazırlanan ya da tembel parçayı bekleyen seçim (dosyayı seçtikten sonraki bir iki saniye) kayıtta
  değildir ve sessizce düşer.
- **İlk yük**: aşağıdaki "İlk yük" bölümü (tembel parçaların kullandığı metinler tembel kataloglara taşındı; lider kabul etti).

## İlk yük (bütçe 250 kB gzip)

Tarayıcının ilk ekrandan önce indirdiği: giriş betiği, `index.html`'in `modulepreload` ettiği parçalar ve stil dosyası
(`scripts/measure-size.mjs`). **243,38 / 250 kB**, 4 dosya: uygulamanın betiği, kütüphanelerin betiği, rolldown'ın 0,4 kB'lık
yardımcısı ve stil dosyası (`m5-web-diet`, 2026-12-14, `clients/`'tan `pnpm size --force`; öncesi 249,81, 13 dosya). Toplantı
bağlantısının yolu ve toplantıya giriş yollarıyla (`m5-web-meeting`, `m5-web-meeting-entry`) aynı gün **243,67 kB** oldu;
aşağıdaki döküm `m5-web-diet`'in ölçümüdür. Sınır yükseltilmez: ilk yüke bir şey ekleyen önce yer açar.

- **İlk yük iki betiktir** (`vite.config.ts`, `codeSplitting`): girişin statik içe aktarmalarla ulaştığı her modül
  (rolldown'ın `$initial` etiketi) girişin parçasına, bunlardan `node_modules`'tekiler `vendor` parçasına girer. Rolldown kendi
  başına girişin tembel parçalarla paylaştığını bir düzine küçük ilk yük parçasına bölüyordu (`ui`, `data`, `useNavigate`,
  `PartBoundary` …); az dosya daha iyi sıkışır ve parçalar arasında daha az içe ve dışa aktarma satırı taşır: 6,43 kB daha az,
  13 yerine 4 istek. Kullanıcının gördüğü hiçbir şey değişmedi; ilk yüke tek bir modül girdi (`featureLevel.ts`, aşağıda).
  Tek betik (4,85 kB daha az, 2 istek) denendi ve bırakıldı: web-perf'in iki geçişinde doğal hızda soğuk açılışı 30–140 ms
  yavaşlattı (büyük olasılıkla tarayıcı ayrı betikleri paralel derliyor); iki betik iki geçişte öncekiyle aynı ölçüldü. Tembel
  parçalar ilk yükle paylaştıklarını bu iki parçadan alır (zaten yüklüdür); yalnız tembel parçaların paylaştığı kod paylaşılan
  tembel parçalarda kalır.
- **Döküm** (kaynak haritalarıyla, `m5-web-diet` sonrası; her dosyanın gzip'i kaynaklarına, her kaynağın kendi kodunun tek başına
  sıkıştırılmış boyu oranında bölündü, yaklaşıktır):

| Ne                                          |    kB | Ne                                     |   kB |
| ------------------------------------------- | ----: | -------------------------------------- | ---: |
| react-dom (scheduler ile)                   | 55,74 | `features/composer`                    | 5,01 |
| radix-ui (floating-ui, kaydırma kilidi ile) | 35,67 | `features/auth` (oturum açma sayfası)  | 3,96 |
| TanStack Router                             | 26,52 | kataloglar, Türkçe                     | 3,74 |
| react-virtuoso                              | 17,13 | `text` (biçimli metin)                 | 3,67 |
| `features/timeline`                         | 12,64 | kataloglar, İngilizce                  | 3,35 |
| `shell`                                     |  9,43 | react                                  | 2,93 |
| `data`                                      |  9,31 | `platform`                             | 2,47 |
| `@yanki/hooks`                              |  8,92 | `@yanki/core`                          | 2,20 |
| `ui`                                        |  7,89 | `files`, `@yanki/i18n`                 | 3,29 |
| CSS                                         |  7,50 | öteki özellikler (tepkiler, ayarlar …) | 6,89 |
| lucide-react                                |  6,31 | kalan (eşleşmeyen, zustand, …)         | 3,37 |
| `features/sidebar`                          |  6,05 |                                        |      |

- **Girişten statik içe aktarma zinciriyle ulaşılan modül ilk yüke bütünüyle girer**, yalnız tembel parçaların kullandığı
  dışa aktarımlarıyla birlikte. Neyin "ulaşmak" sayıldığı pakete göre değişir:
  - Uygulamanın kendi dizin dosyaları (`ui/index.ts`, `data/index.ts`; `sideEffects: false` yok): dizin dosyasının dışa aktarması
    ulaşmak sayılır. Dışa aktardığı bir modül, ilk yükte kullanılmasa da herhangi bir parça (tembel olsa da) onu kullanınca ilk
    yüke girer: etiket ağaç sallamadan önce okunur. Yalnız tembel parçaların kullandığı modül kendi yolundan içe aktarılır:
    `ui/RadioGroup.tsx`, `ui/Switch.tsx`, `data/people/UserPicker.tsx`, `data/paged.ts`, `data/messageLink.ts`
    (`m5-web-diet`'te taşındı, 0,29 kB).
  - `@yanki/core` ve `@yanki/hooks` (`sideEffects: false`): girişin dışa aktarması ulaşmak sayılmaz; çekirdeğin girişinin
    dışa aktardığı `text/foldName.ts`, `text/emoji.ts`, `api/admin.ts` tembel parçalardadır. Sayılan, ilk yük kodunun modülden bir
    şey içe aktarmasıdır, derlemede satır içine alınan bir sabit bile. `sync/featureLevel.ts` böyle girdi: ilk yükteki
    `data/featureGate.ts` ve `features/timeline/Timeline.tsx` `FEATURE_LEVEL_M3`'ü içe aktarır; önceki bölmede sabit satır içine
    alınıyor, modülün kendisi tembel bir parçada kalıyordu, şimdi ilk yükün betiğinde olduğundan bütünüyle girer, yalnız tembel
    parçaların kullandığı `YankiFeatureLevelError` ile (0,27 kB). Tembel kullanıcıların modülü kendi yolundan alması bir şey
    değiştirmez (ilk yük ona zaten ulaşır; çekirdeğin `exports`'u o yolu sunmaz da). O 0,27 kB ancak çekirdek
    `YankiFeatureLevelError` ve `isYankiFeatureLevelError`'ı kendi modüllerine taşırsa geri gelir: çekirdeğin sahibinin işi,
    lider üzerinden.
  - Tuzak: ilk yük kodunun bir şey (bir sabit bile) içe aktardığı bir modüle eklenen yalnız tembel kod ilk yükü uyarısız
    büyütür. Böyle modüllere tembel kod eklenmez; ayrı bir modüle konur.
- **Yalnız bir etkileşimden sonra gereken tembel parçadır**: "Sohbete git" (`features/sidebar/parts.ts`, kendi kataloğu
  `jump/`; kısayol kapısının ilk boş anında, her bölümde yüklenir; kodu beklenen bir istekte Enter tutulur, yazılan gönderilmez)
  ve sekmenin mesaj bildirimleri (`features/settings/parts.ts`, sayfanın ilk boş anında yüklenir, kodu gelince çizilir;
  başlangıç noktası ilk çizimde alınır, kodu gelmeden varan mesaj da bildirilir; yüklenemeyen kod 5 sn'den 5 dk'ya artan
  aralıklarla, bağlantı gelince hemen yeniden denenir ve o anki durumdan başlar, arada birikenleri topluca bildirmez). Sayfa başlığı, masaüstü köprüsünün başlatılması ve oturum kapanınca bildirimlerin kapatılması ilk yükte kaldı.
- **Bilerek ilk yükte kalanlar**: oturum açma sayfası (oturumu olmayanın ilk ekranı), öteki sekme ekranı, oturum kapatırken
  gönderilmemiş işler sorusu (çevrimdışıyken çıkar), hata ekranları ve hata raporlayıcı (parça yüklenemediğinde de çalışmalı),
  menüler ve ipuçları (açılınca odak ilk öğeye hemen gider), ikinci dil (dil çalışırken bilinir; CSP satır içi betiğe izin
  vermediğinden yalnız gösterilen dili önceden yükletmenin yolu yok, tembel katalog İngilizce ekranı bir gidiş dönüş geciktirirdi).
- **Tembel parça ilk yükün modülünü içe aktarınca ilk yük artık bölünmez** (`m5-web-diet`'ten beri): modül hangi yoldan
  içe aktarılırsa aktarılsın ilk yükün iki betiğinden birinde kalır (denendi: "Sohbete git" `Dialog`'u ve `data/hooks.ts`'i kendi
  yollarından alınca ilk yük aynı kaldı). Önceden bölünüyordu (M3'te "Sohbete git" ve bildirimler 13 yerine 16 parça yapmıştı);
  o yüzden kurulan props köprüleri (`openConversation`, `open`, `lines`, `FilesBridge`, `CallsContext`) yerinde kalır,
  zararsızdır. İlk yükte `index`, `vendor` ve `rolldown-runtime` dışında bir betik görünürse kural bozulmuştur: `pnpm size`
  bunu hata sayar ve başarısız olur.
- **Aramalar (M5, `features/calls`)**: ilk yükte yalnız yükleyici (`loader.tsx`, kabuk kapısı) ve yuva kaydı (`slots.tsx`)
  durur. Çekirdeğin arama girişi, zil, arama penceresinin yeri ve sonraki paketlerin başlık düğmeleri ile "sürüyor, katıl"
  bandı tek bir parçadadır (`calls.lazy.tsx`, bütçesi "calls: idle chunk"): sohbet bağlantısını taşıyan sekmede, istemci
  başladıktan sonra ve sayfa boştayken, aramalar bağlantıya duyurulmuşsa (etkin özellik düzeyi 5 ve `Welcome`'da
  `callsEnabled`) yüklenir; düzey 4'te ve medya düğümü olmayan düğümde hiç yüklenmez (B22 ve B23 akışları). Bir kez yüklenen parça
  yeniden bağlanmada kalır, ikinci kez yüklenmez ve başlatılmaz. Parça ilk yükten
  gerekeni içe aktarmaz, yükleyiciden alır (`CallsContext`: sohbet istemcisi, hizmetler, yönlendirici, yuva kaydı). Kişinin
  bildirim tercihi ayarlar özelliğinindir; zil ona `platform/notifyPolicy.ts` üzerinden ulaşır (ayarların bildirim parçası
  yüklenince kaydeder). Web push açıkken zilin ve cevapsız aramanın bildirimi de hizmet işçisinin kaydı üzerinden gösterilir
  (aynı aramanın push'u kutunun yerini alsın diye); kayda da aynı dosyadan ulaşır, push parçası kaydeder.
- **Hizmet işçisi** (`src/sw/`, web push, M5): uygulamanın kökünde kendi dosyasıdır (`/sw.js`), ilk yükün parçası değildir ve
  sayfanın parçalarıyla kod paylaşmaz: Vite yapılandırmasındaki `serviceWorker` eklentisi onu uygulamadan sonra, ayrı ve tek
  parça bir betik olarak derler. Yalnız push'u ve bildirime tıklamayı işler (istek yakalamaz, önbellek tutmaz). Bütçesi kendinedir
  ("web push: service worker", 9 kB gzip; `pnpm size` ölçer). Sayfanın push kodu (`features/settings/push/`) bildirimler
  parçasıyla boşta yüklenir.
- **Arama yüzeyleri** (`m5-web-surfaces`, `features/calls/surfaces`): kabuk konuşma ekranına üç yuva koyar (başlıkta
  `conversation-header`, zaman çizelgesinin hemen üstünde `conversation-banner`, arama kartının satırında `call-back`;
  özellikler birbirini içe aktarmadığı için başlık yuvayı `actions` olarak, satır `MessageSlots.CallBack` olarak alır). Parça
  yüklenmeden ve girişin `available`'ı `false` iken yuvalar boştur. Bant, geldiğinde, gittiğinde ve boyu değiştiğinde altındaki
  listeyi kendi boyu kadar kaydırır: ekrandaki satırlar yerinde kalır. Bant gittiğinde liste sonundaysa kaydırılmaz (tarayıcı
  onu düzende zaten sona sıkıştırmıştır; geri kaydırmak en yeni satırları ekrandan iter ve listenin yeni mesajları izlemesini
  keser); konuşma değişince önceki konuşmanın bant boyu yeni listeye uygulanmaz. Bir grubun çaldırılıp çaldırılamayacağı üye
  sayısına bağlıdır (`ringMaxMembers`); konuşma görünümü sayıyı taşımadığı için üye listesi oturumda grup başına bir kez, üyeler
  değişince yeniden okunur. Başarısız ilk okuma bir kez daha denenir; başarısız yeniden okuma son bilinen sayıyı korur.
  Bu cihaz başka bir aramadayken bu düğmelerin hepsi (başlat, katıl, bandın "yanıtla"sı, "geri ara") önce sorar: soru
  (`surfaces/question/`) toplantı bağlantısının sözleridir, basınca yüklenen kendi parçasındadır ve bandın yuvasında çizilir;
  yüklenemezse hiçbir şey yapılmaz, ağ cümlesi görünür. Zil kutusundaki "Yanıtla" sormaz.
- **Başlayan toplantının bildirimi** (`features/calls/ring/starts`): konuşmada başlayan toplantı kimseyi çaldırmaz; düzeyi
  "bütün mesajlar" olan üyelere arama başına bir kez, zilin bildirim yolundan sıradan bir bildirim gösterilir. Başlatana,
  toplantıdakine ve o konuşmayı okuyana gösterilmez; sayfanın bağlantısı açılmadan önce başlamış toplantı duyurulmaz. Aramalar
  başlayınca yüklenen kendi parçasıdır ve boş anda yüklenen arama parçasından çalışan kod içe aktarmaz (ihtiyacını özellik
  olarak alır): aktarırsa o parça bölünür ve bütçe satırı bölünen kısmı saymaz.
- **Devralma sorusu** ("öteki sekmede arama sürüyor"; `data/takeover/`) ilk yükte değildir: öteki sekme "aramada" dediğinde
  yüklenir. Yüklenemezse hiçbir şey alınmaz: soru düşer, öteki sekme uygulamayı ve aramayı tutar, bu sekme devrin "açılamadı,
  yeniden deneyin" notunu gösterir; sonraki "burada kullan" yeniden sorar.

## Veri katmanının bağlanması (P17 (g))

`main.tsx`, varsa `src/data/attach.ts`'i ilk çizimden önce içe aktarır; o modül `platform/lifecycle.ts` üzerinden kaydolur
(her kayıt kendini kaldıran bir işlev döndürür):

- `registerSignInStep(({ session, services, signal }) => …)`: oturum açılınca, kabuk görünmeden bir kez koşar. Hata
  atarsa uygulama "yeniden dene" ve "oturumu kapat" sunan bir hata ekranı gösterir; kullanıcıya nedeni söylenebilecek
  bir hata `new SignInStepError('<tanı>', (locale) => createTranslator(dataMessages, locale)('<anahtar>'))` ile atılır,
  ekran o metni gösterir. Adım sürerken `endSession` çağrılırsa adımın hatası yok sayılır, giriş sayfası açılır.
- `registerSignOutStep(() => …'continue' | 'cancel')`: sunucu oturumu kapanmadan önce koşar. `'cancel'` oturum
  kapatmayı sessizce durdurur (yalnız henüz hiçbir adım hata atmadıysa). Hata atan bir adımdan sonraki adımlar yine
  koşar, sunucu oturumu yine kapanır ve giriş sayfası işin bu tarayıcıda tamamlanmadığını söyler.
- `registerShellGate(Gate)`: kabuğu saran bileşen; yerine kendi ekranını (`OtherTabScreen`) gösterebilir, bağlam verebilir.
- `registerConnectionSource({ getState, subscribe })`: bağlantı göstergesini tarayıcının ağ işaretinden devralır.
- `endSession('revoked' | 'expired', { cleanupIncomplete })`: sunucu oturumu bitirdi; uygulama oturum açma sayfasına
  geçer, nedenini söyler ve yeniden girişten sonra aynı sayfaya döner. `cleanupIncomplete: true`, silinmesi gereken yerel
  verinin silinemediğini söyler; sayfa önceki oturumun verisinin hâlâ bu cihazda olduğunu ve ne yapılacağını (öteki
  sekmeleri kapatıp yeniden giriş yapmak) bir cümleyle bildirir.
- `markCleanupIncomplete()`: oturum yokken (sayfa açılışında ya da kabuktan çıkıldıktan sonra) bir silme borçlu kaldı;
  oturum açma sayfası aynı cümleyi bir sonraki girişe kadar gösterir (giriş borcu öder ya da adım görünür biçimde
  başarısız olur).
- `registerRenderErrorReporter(report)`: bir rotanın hata bileşeninin yakaladığı her çizim hatası buraya bir kez gelir
  (yönlendiricinin `defaultOnCatch`'i, `platform/errors.ts`); yüklemesi başarısız olan rotanın hatası (oturum sorusu, bir
  oturum açma adımı) çizim hatası sayılmaz, gelmez. Kendi `onCatch`'ini veren bir rota bu yolu kapatır; vermeyin.
- `subscribeSession(listener)` ve `getSessionState()`: oturum durumunun her değişimi; hiçbir adımın görmediği durum da
  dahil: sayfa açıldı ve sunucu oturum tanımıyor (`signed-out`, `ended` yok, `check` uygulamanın oturum sorusunun
  yanıtı). Böyle bir açılışta bulunan yerel depo için kural `docs/m3-plan.md` P18 (b)'dir: `check.reason` `revoked` ise
  (oturum bilerek sonlandırıldı) yerel veri hemen silinir; neden yoksa (süre dolmuş, çerez yok) veri bir sonraki oturum
  açmaya kadar durur: aynı kullanıcı sürdürür, başka kullanıcı girerse motor başlamadan silinir. Uygulaması
  `src/data/controller.ts`'tedir ve sunucuya ikinci kez sormaz; yarım kalan silme borç olarak kaydedilir, oturum açma
  sayfasında söylenir ve sonraki oturum açma motoru başlatmadan önce öder.

Veri katmanı motoru her yolda (oturum kapatma, oturumun bitmesi, başka sekmeye devir, başarısız başlatma)
`ChatClient.shutdown` ile durdurur ve biten oturumu motorun `sessionEnded` olayından öğrenir; oturumu yoklayan bir şey
yoktur.
