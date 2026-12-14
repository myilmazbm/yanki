# Masaüstü kabuğunda arama ön çalışması (M5, `m5-shell-spike`)

Bu belge `docs/m5-plan.md`'nin masaüstü tarafının dayandığı olguları sınar: T14'ün (a)–(f) maddeleri, sahibin K6 ve K7
kararları, 8. çıkış satırı ve 8. bölümün 7. riski. Her olgu geliştirme makinesinde, kabuğun sınama derlemesine yapılmış en
küçük değişiklikle ve **kabuğun kendi iki loopback kökeniyle** (düğüm yok, veritabanı yok, LiveKit yok) gösterildi; bu
makinede gösterilemeyenler "belgeden" diye işaretlidir ve B bölümündeki CI yoklamasına bırakılmıştır. Değişiklikler atılır
daldadır (`wp/m5-shell-spike`); `main`'e yalnız bu belge ve B bölümünün yoklaması girer. Tarih: 2026-12-14.

## Kısaca

| Karar | Hüküm |
|---|---|
| T14 (a) kamera, mikrofon | **Durur, şu değişikliklerle**: (1) izin işleyicisi `SavesInProfile`'ı açıkça `false` yapmalıdır (WebView2'nin varsayılanı kaydetmektir); (2) kamera ve mikrofonu **her çerçeve düzeyindeki** `PermissionRequested`'te kökene bakmadan reddetmelidir (`SavesInProfile(false)`, `Handled=true`): web görünümünün olayı başka kökenden bir çerçeve için sayfanın kökenini bildirir ve kökene bakan işleyici izni o çerçeveye de verir (gözlendi); çerçevenin kökenini izlemek iç içe çerçevede ve tamamlanmayan gezinmede yanılır (aşağıda 1); (3) her açılışta profilde kalmış kamera ve mikrofon yanıtlarını silmelidir: kaydedilmiş bir yanıt varken olay hiç gelmez, işleyici reddetse de sayfa kamerayı alır (gözlendi). |
| T14 (a) zil sesinin kendiliğinden çalması | **Tutmaz: kökene verilecek bir kendiliğinden çalma izni yoktur.** Planın cümlesi değişmelidir; zil sesini hangi bileşenin ne zaman çaldığı liderin kararıdır (aşağıda 4). WebView2'nin varsayılanı Chromium'un "belgede kullanıcı etkinliği gerekir" kuralıdır (gözlendi: etkinliksiz çerçevede `play()` reddedilir). Sabitlenen kökenin ana çerçevesi ise kabuğun kendi betik çağrısı (`ExecuteScript`: köprünün hazır olayı ve her `emit`) yüzünden etkinleşmiş sayılır ve pencere gizliyken de çalar; bu belgelenmemiş bir yan etkidir, güvence değildir. `AUTOPLAY` izin türü hiç sorulmadı. Öneri: pencere görünmezken zil sesini Windows'un çağrı bildirimi çalar; sayfanın sesi yalnız ektir ve reddedilirse görsel zile düşer. |
| T14 (b) ekran yakalama | **Durur.** `ScreenCaptureStarting` web görünümünde ve her çerçevede gelir, seçiciden önce; ana çerçeve dışındaki istek `Cancel` ile kesilir, sayfa `NotAllowedError` görür, seçici açılmaz. Gerçek bir yakalama başladı: kabuğun kendi sayfası **"bu sekme" olarak** (`--auto-accept-this-tab-capture`), pencere ekran dışında: 3 sn'de 41 kare. Görevin istediği, kabuğun **kendi penceresinin** kişisiz seçilmesi (`--auto-select-desktop-capture-source`) bu makinede gösterilmedi; seçicinin listesi ve ses seçeneği de görülmedi (üçü de B). |
| T14 (c) zil bildirimi | **Belgeden durur (görülmedi); yoklama karara bağlar.** Belgeye ve kaynağa göre: Yanıtla ve Reddet'in ikisi de `activationType="foreground"` olmalıdır; COM etkinleştiricisi olmayan masaüstü uygulamasına basış yalnız süreç çalışırken ve yalnız süreç içi `Activated` ile gelir; buna göre kurulum paketine kısayolun `ToastActivatorCLSID`'si ve COM kaydı gerekmez (çağrı hep çalışan kabukta çalar). Hiçbir bildirim gösterilmedi, hiçbir basış kabuğa ulaşmadı: hüküm B'nin yoklaması koşana dek geçicidir. Yedek, şimdiden: yoklama `Activated`'ın gelmediğini gösterirse (yükseltilmiş kabukta, bildirim merkezinden ya da çağrı senaryosunda) kullanıcı ve makine MSI'ına kısayolun `ToastActivatorCLSID`'si ve `LocalServer32`'li bir COM kaydı eklenir. Kayıtlı dikişte içerik, düğmeler, bağımsız değişkenler, başka cihazda yanıtlanınca geri çekme ve zaman aşımı gösterildi. Gerçek bildirim B'de. |
| T14 (d) güncelleme | **Durur.** Arama sürerken sayfanın bugünkü `desktop_set_pending` komutu yeniden başlatmayı bekletti (pencere gizliyken, yani "sessiz an" koşulu sağlanmışken); arama bitince güncelleme devredildi. |
| T14 (d) çıkışın sorusu | **Durur, yalnız tepsiden Çık için.** İkinci başlatmanın `--quit`'i ve kurulumun kapatma isteği soru soramaz; onlar için yol, sayfaya tanınan anda aramadan düzgün ayrılmaktır (aşağıda 6). |
| T14 (e) köprü 2 | Sınanmadı (bu çalışmanın konusu değil); zil için iki komut ve bir olay bu dalda çalıştı, biçimi aşağıda. |
| T14 (f) pencere uzaktayken | **Durur.** Küçültülmüş ve tepsideki pencerede ses ve bağlantı aynı hızda sürdü; görüntü kodlanıp çözülmeye devam etti, yalnız çizilmedi; zamanlayıcılar saniyede bire indi; tepside yedi dakika tutulan aramada beşinci dakikadan sonra da kısma görülmedi. |
| K6 | Önerildiği gibi uygulanabilir (T14 a'nın üç değişikliğiyle). |
| K7 | Uygulanabilir: güncelleme var olan komutla bekler; tepsiden Çık sorabilir, öteki iki yol soramaz (sahibin kararı zaten böyle). |
| Risk 7 | Seçici: değiştirilemez, yalnız iptal edilebilir (gösterildi); listesi ve ses B'de. Eylemli bildirim (belgeden ve `seams.rs`'in açıklamasından; görülmedi): kurulmamış uygulama için kayıt gerekir (kısayol ya da `AppUserModelId` anahtarı); bu da, CI'da görünüp görünmediği de B'nin yoklamasıyla karara bağlanır. |

## Sürümler ve koşullar

- Tauri 2.13.0 (tauri-build 2.8.0), wry 0.58.2, tao 0.38.0, webview2-com 0.39.1 (bağlamalar `ICoreWebView2_28`'e kadar;
  WebView2 SDK 1.0.3650.58 ya da sonrası, paketin değişiklik günlüğü 0.39.0'da sürümü adlandırmıyor), windows 0.62.2;
  Rust 1.99.1 (MSVC), Node 24.16.0.
- WebView2 Evergreen Runtime 158.0.4370.61. Windows 11 Pro 10.0.26300, ekran ölçeği %150 (pencere 1200×800 mantıksal;
  ekran dışındaki 800×600'lük pencerenin sekme yakalaması 800×600'lük bir iz verdi).
- Kabuk her koşuda sınama derlemesiydi (`--features test-run`, `target/test-run`), veri klasörü çalışma klasöründe, gizli ya
  da **ekran dışında** (`-20000,-20000`'e taşınıp etkinleştirmeden gösterildi; yerini düzenek her seferinde okudu), sessiz
  (`--mute-audio`), yalnız sahte aygıtlarla (`--use-fake-device-for-media-stream`). Bildirim gösterilmedi (kayıtlı dikiş).
  Ekrandan, başka bir programın penceresinden ya da yakalanan kareden diske hiçbir şey yazılmadı; düzenek kareleri yalnız
  saydı.
- Makinenin oturumu 5. maddenin koşusu boyunca kilitliydi (kabuğun kendi `presence` satırı: `locked: true`). Sayılar tanı
  amaçlıdır.
- **Bir kusur, kayda geçsin**: 3. maddenin ilk "bu sekme" koşusunda pencere ekran dışına taşınmadan gösterildi (ilk
  başlatmanın `--test-bounds`'u yok sayılıyor; yalnız ikinci başlatmanınki uygulanıyor). Pencere, etkinleşmeden ve ön
  plana gelmeden, birkaç saniye ekranda kaldı; içinde yalnız düzeneğin boş sayfası vardı ve yakalanan da o sayfaydı.
  Düzenek o andan sonra pencereyi göstermeden önce taşıyor ve yerini okuyor; yer ekran dışında değilse göstermeyi geri
  alıp duruyor.

## Nasıl tekrarlanır

```bash
cd clients && pnpm install --frozen-lockfile
cd apps/desktop/src-tauri && CARGO_BUILD_JOBS=12 cargo build --release --locked --features test-run --target-dir target/test-run
cd .. && SPIKE_OUT=<çalışma klasörü> node harness/spike/media.ts perm args capture autoplay call traylong update ring
SPIKE_CAPTURE_MAIN=tab SPIKE_OUT=<çalışma klasörü> node harness/spike/media.ts capture   # 3d: gerçek yakalama
```

Her parça `<SPIKE_OUT>/results/<parça>.json` yazar, kabuğun JSON satırlı logu `<SPIKE_OUT>/<kısa ad>/logs`'tadır ve koşunun
sonunda silinir (`SPIKE_KEEP=1` bırakır). Düzenek `harness/spike/media.ts`; iki köken (`harness/probe/servers.ts`: A
sabitlenen, `/api/v1/ping`'e kendi kökeniyle yanıt verir; B başka köken) ve sayfa (`harness/probe/page.ts`: A'nın sayfasında
A'dan bir çerçeve, `allow="camera; microphone; display-capture; autoplay"` ile B'den bir çerçeve ve hiçbir yetki verilmemiş B
çerçevesi). Sayfaya düzeneğin kendi DevTools bağlantısıyla bakılır (`harness/observer.ts`; Playwright yok, çünkü o odağı
taklit eder). Kabuğun bu daldaki sınama anahtarları: `--test-media grant|grant-saved|refuse|default|origin-only`,
`--test-media-keep-saved`, `--test-capture allow|allow+frames|cancel`, `--test-title`, `--test-browser-arg-raw`,
`--test-autoplay allow`, `--test-toast-activate`, `--test-toast-dismiss`, `--test-real-toast` (yalnız B'nin yoklaması),
`--test-presence hide`. Koşu süreleri: `perm` ~3 dk, `call` ~7 dk, `traylong` ~8 dk (`SPIKE_TRAY_MINUTES`, varsayılan 7), ötekiler 1–2 dk.

## A bölümü

### 1. Kamera ve mikrofon (T14 a, K6): durur, üç değişiklikle

Gözlenen (`perm`; sahte aygıtlar, `--use-fake-ui-for-media-stream` yok):

| Durum | Sonuç | İşleyicinin gördüğü |
|---|---|---|
| A'nın ana çerçevesi, işleyici izin veriyor (kaydetmeden) | `getUserMedia` başarılı, ekranda soru yok (pencere gizli; soru olsaydı istek askıda kalırdı) | 2 olay (kamera, mikrofon), köken A, `IsUserInitiated=true`, `SavesInProfile` varsayılanı **true** |
| A'nın içindeki A çerçevesi | başarılı | köken A |
| A'nın içindeki B çerçevesi (yetkiyle), işleyici yalnız olayın kökenine bakıyor | **başarılı** | olay kökeni **A** bildirdi (B değil), `IsUserInitiated=false` |
| Aynısı, çerçevenin kendi olayı çerçevenin belgesine bakıyor | `NotAllowedError` | çerçeve olayı önce geldi; çerçevenin belgesi B (çerçevenin kendi `NavigationStarting`'inden), `Handled=true`, web görünümünün olayı gelmedi |
| B'nin sayfası (A'dan yönlendirmeyle varılan üst belge) | `NotAllowedError` | köken B, reddedildi |
| Aynı profil ve köken, sonraki açılışta işleyici reddediyor | `NotAllowedError` (önceki izin taşınmadı) | profilde kayıtlı izin yok (`GetNonDefaultPermissionSettings` boş) |
| Eski sürüm gibi kaydederek verilmiş izin, sonraki açılışta işleyici reddediyor, kayıt silinmiyor | **başarılı** | **hiç olay yok**; profilde kamera ve mikrofon `ALLOW` kayıtlı |
| Aynısı, açılışta kayıtlar `SetPermissionState(DEFAULT)` ile silinince | `NotAllowedError` | kayıt silindi (iki satır, `ok`), olay geldi ve reddedildi; bir sonraki açılışta profil boş |
| `--use-fake-ui-for-media-stream` ve işleyici reddediyor | **başarılı** | **hiç olay yok** |

Sonuçlar:
- **Kaydetmemenin arayüzü**: `ICoreWebView2PermissionRequestedEventArgs3::put_SavesInProfile` (SDK 1.0.1661.34). Belge:
  işleyicinin verdiği durum "varsayılan olarak profile kaydedilir", yeni varsayılan olur ve "tarayıcının sezgileri olayın
  yeniden gelip gelmeyeceğini etkileyebilir"; `FALSE` yanıtı yalnız o isteğe bırakır. Gözlenen: kaydedilmiş bir yanıttan
  sonra olay **hiç** gelmedi; yani kaydedilmiş bir izin T14 (a)'nın "her veriliş günlüğe" ve "kapatılan ilke etkili olur"
  sözlerini sessizce bozar.
- **Eski bir derlemenin kaydı**: M4 kabuğu kamera ve mikrofonda `DEFAULT` bırakır, yani WebView2'nin kendi sorusu çıkar ve
  kişinin "izin ver"i de profile kaydedilir (bu yol koşulmadı: soru sahibin ekranına çıkardı; belgedeki varsayılandan). Yeni
  kabuk her açılışta `ICoreWebView2Profile4::GetNonDefaultPermissionSettings` ile kayıtları okuyup kamera ve mikrofon
  olanları `SetPermissionState(…, DEFAULT)` ile silmelidir (belge: "DEFAULT ... profile kaydedilmiş her durumu siler").
  Silme eşzamansızdır; gerçek kabukta ilk gezinmeden önce bitirilmelidir (bu dalda gezinme ile yarışıyordu, ölçülmedi).
- **Çerçeve**: web görünümünün `PermissionRequested`'i bir alt çerçevenin isteğini üst belgenin kökeniyle bildirir (Chromium
  yetki devrinde izni gömen adına ister). Kökene bakan bugünkü kural başka kökenden bir çerçeveyi yakalayamaz. Üretimde düğüm
  `Permissions-Policy: camera=(self), microphone=(self)` gönderir (bu düzenekte başlık yoktu); o başlık başka kökenden çerçeveye
  devri zaten engeller, kabuğun denetimi ikinci kilittir. Bu daldaki ikinci kilit (`webview.rs` `on_frame`: çerçevenin
  belgesinin kökeni çerçevenin `NavigationStarting`'inden izlenir, sabitlenen köken değilse ret) **yetmez**, iki açığı var:
  (i) çerçeve olayları yalnız `ICoreWebView2_4::FrameCreated` ile, yani ana çerçevenin doğrudan çocukları için kaydedildi;
  `ICoreWebView2Frame3`'ün `PermissionRequested`'i çerçevenin **torunlarının** isteğinde de gelir (belge), bu yüzden aynı
  kökenden bir çerçevenin içindeki başka kökenden çerçeve, çocuğun (sabitlenen) kökenine göre denetlenir ve reddedilmez;
  sonra web görünümünün işleyicisi üst kökeni görür ve izin verir. (ii) Köken gezinme **başlarken** alınır: sabitlenen kökene
  başlayıp hiç tamamlanmayan bir gezinme (204, indirme, iptal) yabancı belgeyi sabitlenmiş sayar. İkisi de sınanmadı
  (koddan ve belgeden). **Önerilen kural, daha basit**: kamera ve mikrofonu her çerçeve düzeyindeki `PermissionRequested`'te
  kökene bakmadan reddet (`DENY`, `SavesInProfile(false)`, `Handled=true`); olay torunları da kapsadığı için köken izlemeye
  gerek kalmaz, web uygulaması medyayı yalnız ana çerçevesinden ister. Aynı kökenden çerçeveler bir gün medya isterse köken
  tamamlanmış gezinmeden (`ContentLoading` ya da `IsSuccess`'li `NavigationCompleted`) alınmalı ve iç içe çerçeveler
  `ICoreWebView2Frame7::FrameCreated` ile kaydedilmelidir.
- **Sınama düzeneği için tuzak**: `--use-fake-ui-for-media-stream` işleyiciyi tümden atlar; 6. çıkış satırının senaryoları onu
  vermemeli, izni kabuğun işleyicisine bırakmalıdır (yalnız `--use-fake-device-for-media-stream`).
- **Windows'un gizlilik ayarı kapalıyken** (belgeden; ayar değiştirilmedi): Microsoft'un "Camera doesn't work in Windows"
  sayfasına göre Edge ve Teams gibi masaüstü uygulamaları "Let desktop apps access your camera" ayarına bağlıdır ve tek tek
  kapatılamaz; WebView2'nin olayı Windows'un denetiminden önce gelir (kabuk izin verir, aygıt sonra açılmaz). Sayfanın göreceği
  hata bu belgelerde yazmıyor; Chromium'un Windows'taki davranışı `NotReadableError` ("Could not start video source") ya da
  `NotAllowedError`'dır, web istemcisi ikisini de "Windows'un gizlilik ayarı" iletisine bağlamalıdır. Laboratuvarda bir kez
  bakılmalı.

### 2. Tarayıcı argümanları ve boşluk içeren değer: neden bulundu, çalışan biçim gösterildi

Gözlenen (`args`; bir klasör ve dosya adında boşluk olan 160×120 bir Y4M dosyası `--use-file-for-fake-video-capture`'a
verildi; WebView2'nin tarayıcı sürecinin komut satırı Windows'tan okundu):

| Verilen | Tarayıcı sürecinin komut satırında | Kamera |
|---|---|---|
| `--test-browser-arg --use-file-for-fake-video-capture=<…>\args dir\fake clip.y4m` | yok | sahte aygıt, 640×480 (dosya okunmadı) |
| aynı değer, düzenekte süzülmeden, tırnaksız | `--use-file-for-fake-video-capture="<…>\args"` (değer ilk boşlukta kesildi, kalanı ayrı argüman) | `NotFoundError` |
| aynı değer, tırnaklı: `--use-file-for-fake-video-capture="<…>\args dir\fake clip.y4m"` | tamamı, tırnaklı | **dosyanın kendisi**, 160×120 |

Neden iki katmandır: (1) kabuğun `config.rs`'i boşluk ya da tırnak taşıyan her `--test-browser-arg` değerini **sessizce
atar** (ikinci bir anahtar kaçırılmasın diye); (2) WebView2 `AdditionalBrowserArguments` dizgesini Windows komut satırı
kurallarıyla argümanlara böler ve her anahtarı yeniden yazar: tırnaksız boşluk değeri keser. Chromium'un kendi ayrıştırması
tırnaklı değeri tek değer olarak alır. Çalışan biçim: **`--anahtar="boşluklu değer"`** tek bir dize olarak. Önerilen değişiklik
(`config.rs`, sınama derlemesi): `--test-browser-arg` `--ad=değer` biçimini kabul etsin, değerde tırnak olmasın, kabuk değeri
kendisi tırnaklasın; boşluksuz değer bugünkü gibi geçsin. `--mute-audio` ve sahte aygıt anahtarları WebView2'ye ulaşır ve
uygulanır (1. ve 5. maddeler). ASCII dışı bir değer (Yankı'nın penceresinin adı "Yankı") sınanmadı; seçici anahtarı için
ASCII bir pencere adı verildi.

### 3. Ekran yakalama (T14 b): durur

Gözlenen (`capture`):

| Kural | İstek | Olaylar (sırayla) | Sayfa |
|---|---|---|---|
| hepsini iptal | ana çerçeve | web görünümü: ana çerçeve (tür 1), iptal | `NotAllowedError` |
| hepsini iptal | A çerçevesi | çerçeve olayı (tür 2, köken A), sonra web görünümü: iptal | `NotAllowedError` |
| hepsini iptal | B çerçevesi | çerçeve olayı (tür 2, köken **B**), sonra web görünümü: iptal | `NotAllowedError` |
| planın kuralı (yalnız sabitlenen kökenin ana çerçevesi) | A ve B çerçeveleri | web görünümünün işleyicisi `OriginalSourceFrameInfo`'dan türü (`ICoreWebView2FrameInfo2::FrameKind`) okudu, ikisini iptal etti | `NotAllowedError` |
| aynısı, çerçevenin kendi işleyicisi iptal ve `Handled=true` | A çerçevesi | yalnız çerçeve olayı; web görünümününki gelmedi | `NotAllowedError` |
| planın kuralı, ana çerçeve, `--auto-accept-this-tab-capture`, `preferCurrentTab: true`, pencere ekran dışında | ana çerçeve | web görünümü: ana çerçeve, köken A, iptal yok | **başarılı**: `displaySurface: browser`, 800×600, 3 sn'de 41 kare alındı |

- İzinden farklı olarak `OriginalSourceFrameInfo` çerçevenin **kendi** kökenini verir; web görünümünün tek işleyicisi
  kuralı tam uygular, çerçeve işleyicisi gerekmez (ama zararsızdır).
- `Cancel` seçiciden önce gelir: belge "iptal edilirse ekran yakalama arayüzü `Handled` ne olursa olsun gösterilmez, betik
  `NotAllowedError` alır" der; gözlenen de budur, hiçbir koşuda seçici açılmadı (koşu sırasında kabuğun ve WebView2'nin
  görünür pencereleri listelendi: yalnız kabuğun penceresi).
- `Handled`, seçiciyi bastırmak ya da değiştirmek **değildir**: yalnız çerçeve işleyicisinden sonra web görünümünün
  işleyicisinin çağrılıp çağrılmayacağını söyler (belge). Ertelemeyle (`GetDeferral`) karar geciktirilebilir; seçici yerine
  kabuğun kendi seçicisini koyacak bir arayüz yoktur. Planın varsayımı doğrudur.
- **Onurlandırılan anahtarlar**: `--auto-accept-this-tab-capture` (gözlendi: seçicisiz "bu sekme" yakalaması). Komut satırına
  geçtiği ama etkisinin görülmediği: yok. **Sınanmayan**: `--auto-select-desktop-capture-source="<pencere adı>"`; bu anahtar
  pencere listesini kurar ve seçiciyi açarsa, seçici kendi küçük resimleri için **sahibin bütün pencerelerini** saniyede bir
  yakalar (WebView2Feedback #5763'ün ölçümü). Kural bunu yasakladığı için B'nin yoklamasına bırakıldı (orada ikinci adım);
  bu daldaki düzenekte (`harness/spike/media.ts`) bu anahtarı koşan bir yol yoktur, yalnız yoklama koşar ve o da GitHub'ın
  barındırdığı bir koşucu dışında çalışmayı reddeder.
  `--use-fake-ui-for-media-stream` ekran yakalamada denenmedi: Chromium'da sahte ekranı mı gerçek ekranı mı verdiği sahte aygıt
  anahtarına bağlıdır, yanlışı sahibin ekranını yakalardı.
- **Seçicinin listesi, ses seçeneği ve görünüşü** (belgeden; görülmedi): WebView2'nin seçicisi tarayıcının kendi "Choose what
  to share" iletişimidir, web görünümünün sınırları **içinde** bir alt pencere olarak açılır (WebView2Feedback #2184: küçük
  web görünümünde kırpılır; #5173: 134. sürümde 600 pikselden kısa pencerede kullanılamaz, 133'te iyiydi); "Window" sekmesi
  kabuğun kendi pencerelerini de listeler ve her listelenen pencereyi saniyede bir `PrintWindow` ile yakalar; kabuğun
  penceresinin yakalanması WebView2'nin arayüz iş parçacığını bekletir, seçici kapanırken nadir bir kilitlenme bildirilmiştir
  (#5763, Tauri 2 ve webview2-com 0.39.1 ile, açık). İkinci ekranın listelenmediği eski bir kayıt vardır (#1850, açık).
  Sistem ya da pencere sesi seçeneği WebView2 için hiçbir belgede yazmıyor; Chrome sekme ve pencereyle ses sunar, ekranla
  sunmaz (Chrome'un "screen-sharing-controls" sayfası), Edge ve WebView2 için bu B'de okunacaktır.

### 4. Kendiliğinden çalma (T14 a, zil): tutmaz (kökene verilecek izin yok)

Gözlenen (`autoplay`; ses kapalı koşu, ölçülen `play()`'in kabulü ve `AudioContext`'in durumu):

| Belge | Etkinlik (`userActivation.hasBeenActive`) | `play()` | `AudioContext` |
|---|---|---|---|
| A'nın ana çerçevesi: hiç gösterilmemiş, gösterilmiş girdisiz, küçültülmüş, tepside | **true** (kabuk hiç girdi almadı) | kabul | `running` |
| A'nın sayfasının kendi betikle yüklediği yeni belge (tepside ve görünür) | true | kabul | `running` |
| B çerçevesi `allow="autoplay"` ile | false | kabul (devredilen izin) | `running` |
| B çerçevesi yetkisiz | false | **`NotAllowedError`** ("the user didn't interact with the document first") | `suspended` |
| B'nin üst belgesi, A'dan gidilmiş | false | kabul (gezinmeden önceki etkinlik taşınır) | `running` |
| Kabuğun kendisinin gittiği ama **hiç sabitlemediği** bir sayfa (köprü yok, kabuk orada betik çalıştırmadı) | false | **`NotAllowedError`** | `suspended` |

- WebView2'nin varsayılanı Chromium'un masaüstü kuralıdır (belgede kullanıcı etkinliği; yetkisiz çerçeve ve sabitlenmemiş
  sayfa reddedildi; koşunun sessiz olması reddi gizlemedi).
- Sabitlenen sayfanın etkinliğinin kaynağı kabuğun kendi `ExecuteScript` çağrılarıdır (köprü verilince hazır olayı, her
  `emit_to`; Tauri ikisini de böyle yapar). WebView2 ekibi bunu bir hata kaydında açıkça yazar: kullanıcı etkinliği "insan
  dokunuşu olmadan, sayfada çalıştırılan betiklerle de" oluşur (WebView2Feedback #3255). Bu belgelenmiş bir arayüz değil,
  yan etkidir; ama bugün kabukta zil sesi pencere gizliyken de çalar.
- `PermissionKind` `AUTOPLAY` hiçbir durumda sorulmadı (reddedilen çerçevede de): izin işleyicisiyle sabitlenen kökene
  kendiliğinden çalma vermenin yolu **yok**. Planın "zil sesinin kendiliğinden çalma izni aynı kökene verilir" cümlesi bu
  yüzden kurulamaz. `--autoplay-policy=no-user-gesture-required` her köken için geçerli olurdu
  (kimlik sağlayıcısının sayfaları ve sabitlemeden önceki her sayfa dahil); sınanmadı, önerilmez.
- Öneri: pencere görünmezken zil sesini **Windows'un çağrı bildirimi** çalar (`scenario="incomingCall"`, döngülü çağrı sesi);
  sayfa yalnız pencere görünür ve etkinken kendi sesini çalar ve reddedilirse görsel zile düşer (plan T13'ün sözü). Kabuğun
  sesi kendisinin çalması (yerel API ile) ikinci bir ses yolu, ses aygıtı seçimi ve "Rahatsız etmeyin" ile çakışma demektir;
  bildirimin kendi sesi daha basit ve Windows'un kurallarına uyar.
- **Açık kalan, liderin kararı: iki zil sesi.** Bildirim düğmeleri için her zilde gösterilir; pencere görünür ve sayfanın sesi
  kabul edilmişken ikisi birlikte çalar. Bir yol (sınanmadı): pencere görünür ve etkinken bildirim `<audio silent="true"/>`
  ile gider ve sesi sayfa çalar, pencere görünmezken bildirim döngülü sesle gider ve sayfa susar; kabuk zilin başında
  pencerenin durumunu bildiği için seçimi kendisi yapar. Plan T14 (a)'nın cümlesi ve T13'ün zil sesi bu karara göre
  yeniden yazılmalıdır.

### 5. Pencere uzaktayken arama (T14 f): durur

Gözlenen (`call`; tek sayfada iki `RTCPeerConnection`, sahte kamera 640×480 ve mikrofon, uzak akış bir `<video>` ve bir
`<audio>`'da, sessiz; her durum 60 sn; saniye başına değerler sayfanın kendi `getStats`'ından ve sayaçlarından; WebSocket
kökene saniyede bir ileti yollar, yankı sunucusu aldıklarını kendisi sayar):

| Durum | Sayfa | Ses gönderilen / alınan paket/sn | Gizlenen örnek payı | Görüntü kodlanan / gönderilen / çözülen / çizilen kare/sn | Zamanlayıcı (100 ms) /sn | WebSocket gönderilen / yankı / sunucunun aldığı /sn | Bağlantı |
|---|---|---|---|---|---|---|---|
| Görünür (ekran dışında) | visible | 50 / 50 | 0 | 20 / 20 / 20 / 20 | 10 | 1 / 1 / 1 | connected |
| Küçültülmüş | hidden | 50 / 50 | 0 | 20 / 20 / 20 / **0** | **1** | 1 / 1 / 1 | connected |
| Geri alınmış | visible | 50 / 50 | 0 | 20 / 20 / 20 / 20 | 10 | 1 / 1 / 1 | connected |
| Tepside gizli | hidden | 50 / 50 | 0 | 20 / 20 / 20 / **0** | **1** | 1 / 1 / 1 | connected |
| Başka bir pencereyle tamamen örtülü (ikisi de ekran dışında) | visible | 50 / 50 | 0 | 20 / 20 / 20 / 20 | 10 | 1 / 1 / 1 | connected |
| Örtü kalkınca | visible | 50 / 50 | 0 | 20 / 20 / 20 / 20 | 10 | 1 / 1 / 1 | connected |

Her durumda kodlayıcının sınırlaması `none`, sayfa yaşam döngüsü olayı 0.

- Ses (gönderilen ve alınan paket, gizlenen örnek payı), bağlantı ve WebSocket hiçbir durumda yavaşlamadı. Görüntü küçültülmüş
  ve tepside **kodlanıp gönderilmeye ve çözülmeye devam etti**, yalnız çizilmedi (`requestVideoFrameCallback` 0): çözme işi ve
  bant genişliği sürer. Medya sunucusunun uyarlanır akışı bunu kendisi azaltır (görünmeyen öğeye abone olmama, T17); bu
  çalışma LiveKit'siz olduğu için bunu göstermez.
- Zamanlayıcılar sayfa gizliyken saniyede bire indi (100 ms'lik `setInterval`); sayfa yaşam döngüsü olayı (`freeze`) yoktu.
  Chromium gizli sayfada beş dakikadan sonra "yoğun kısma" uygular (zincirli zamanlayıcılar dakikada bire); ses çalan ya da
  WebRTC kullanan sayfa bundan muaftır (Chrome'un "timer throttling in Chrome 88" yazısı, belgeden). Bunun için ayrı bir koşu
  (`traylong`: aynı arama, pencere ekran dışında gösterilip tepsiye gizlendi, yedi dakika tepside, dakika dakika; sessiz,
  sahte aygıtlar) yapıldı: yedi dakikanın her birinde ses 50/50 paket/sn, gizlenen örnek payı 0, görüntü 20 kare/sn kodlanıp
  çözüldü (çizim 0), bağlantı `connected`, WebSocket 1/1/1 ileti/sn, 100 ms'lik `setInterval` 1/sn, zincirli 1 sn'lik
  `setTimeout` (bir sinyal canlı tutma döngüsünün biçimi) 0,7/sn, sayfa yaşam döngüsü olayı 0. Yani beşinci dakikadan sonra
  yoğun kısma **görülmedi** (olsaydı zincirli zamanlayıcı dakikada bire, ~0,02/sn'ye inerdi). Muafiyetin nedeni (WebRTC mi,
  sessiz sayfanın "ses çalıyor" sayılması mı) burada ayrılmadı; bu yüzden medya izi olmayan gizli sayfada (yalnız WebSocket)
  davranış belgeden kalır. Aramanın kendi zamanlayıcıları (yeniden bağlanma, ipucu) saniyelik çözünürlükle tasarlanmalı ya
  da çalışma işçisine konmalıdır.
- "Üstü örtülü": WebView2 pencerenin örtülmesini kendisi izlemiyor: başka bir pencere (düzeneğin kendi penceresi, ekran
  dışında, en üstte) kabuğunkini tamamen örtünce de sayfa `visible` kaldı ve görüntü çizildi; oturum kilitliyken de öyle.
  Sayfanın görünürlüğünü yalnız kabuğun `put_IsVisible`'ı değiştirir (README'deki kural). Görünür ekranda gerçek bir örtülme
  bu makinede sahnelenemez; davranışın aynı olması beklenir (Chromium'un kendi pencere örtülme izleyicisi üst düzey tarayıcı
  pencereleri içindir, belgeden).
- Değiştiren ayarlar: kabuğun `put_IsVisible(false)`'u (tepsi ve küçültme) sayfayı gizler; görüntünün çizimi ve zamanlayıcılar
  bundan etkilenir, medya etkilenmez. Yoğun kısma gerekirse `--disable-background-timer-throttling` ile kapatılabilir ama bu
  her kökene uygulanan desteklenmeyen bir anahtardır; gerek görülmedi. `TrySuspend` ve `MemoryUsageTargetLevel`'i kabuk
  çağırmaz; çağırmamalıdır (askıya alınan sayfa aramayı keser).

### 6. Güncelleme ve çıkış (K7, T14 d)

Gözlenen (`update`; düzeneğin kökeni bellekte üretilmiş anahtarla imzalanmış bir sürüm sundu, sınama derlemesinin kurucusu
komutu kaydeder; pencere hiç gösterilmedi, yani güncelleyicinin "sessiz an" kuralı girdiden bağımsız olarak sağlanmıştı):

- Sayfa bir arama başlattı (iki eş, sahte aygıtlar), `desktop_set_pending { pending: true }` dedi ve güncellemeye "bak"
  dedi. Güncelleyici sürümü indirip doğruladı ve `update.postponed` ("work in hand") yazdı; 31 sn boyunca kurucuya hiçbir şey
  devredilmedi ve arama `connected` kaldı.
- Arama bitince sayfa `pending: false` dedi: `update.postpone-ended` ("work done", 31 012 ms tutuldu) ve 11 ms sonra kurucuya
  devir (`update.installer-recorded`); kabuk güncelleme için çıktı. Yani M4 kabuğunun bugünkü komutu K7'nin güncelleme
  yarısını değişiklik olmadan karşılar (kurulu M4 kabuklarıyla da: komut ve kural aynı).

- Kural `update.rs`'tedir ve yalnız sayfanın bayrağına bakar: `quiet && !held` olmadıkça devretmez; `held` pencereden ve
  girdiden bağımsızdır (`rules::held_by_work`, birim sınaması `work_in_hand_holds_the_restart_for_four_hours_at_most`). Yani
  pencere görünürken on dakika girdisiz kalan bir toplantıda da (`quiet` doğru) bayrak yeniden başlatmayı tutar. Dört saatlik
  sınır kalır (K7'nin sözü).
- **Tuzak**: köprüde tek bir "elimde iş var" bayrağı vardır; sayfa yükleme ve aramayı **birlikte** bildirmelidir (birinin
  bitişi ötekinin bayrağını düşürmemeli: web tarafında iki nedenin "ya da"sı gönderilir).
- Çıkışın üç yolu (kod okuması, uygulanmadı):
  - **Tepsiden Çık** (`ui::on_menu("quit")` → `quit_app`): soru sorabilir. Tepsi menüsünün komutu arayüz iş parçacığında
    gelir, `Prompter::ask` arayüz iş parçacığını engellememelidir; soru bir iş parçacığında sorulur, "evet"te `quit_app`
    ana iş parçacığına geri verilir. Soru penceresi kişinin eylemiyle açıldığı için öne gelebilir (`MB_SETFOREGROUND` bugün
    de kullanılıyor).
  - **İkinci başlatmanın `--quit`'i** (`main.rs` `second_instance` → `quit_app`): soramaz. Bir betiğin ya da BT aracının
    komutudur; ikinci süreç devir sınırı kadar bekler (`instance.rs`) ve kimse yanıt vermeyebilir. Yapabileceği: sayfaya
    tanınan an içinde aramadan düzgün ayrılmak (sayfa `hidden` olunca "ayrıl" isteği gönderir; sunucu oturumun bitişini
    zaten T4/P1 ile toplar) ve logda bunu yazmak.
  - **Kurulumun kapatma isteği** (Yeniden Başlatma Yöneticisi'nin `WM_QUERYENDSESSION`'ı, `ENDSESSION_CLOSEAPP`): soramaz
    (Windows her iletiye beş saniye tanır, kurulum çoğu zaman sessizdir). Kabuğun kendi güncellemesi `MSIRMSHUTDOWN=1` ile
    yanıt vermeyeni de kapatır. BT'nin kurulumunda (özellik verilmezse) kapatmayı reddetmek dosyayı yeniden başlatmaya
    bırakır (3010; belgeden, denenmedi); K7 "sormadan kapatır" dediği için önerilmez. Yapabileceği yine düzgün ayrılmaktır.

### 7. Eylemli bildirim (T14 c): kayıtlı dikişte gösterildi; gerçek bildirim belgeden

Kayıtlı dikişte gözlenen (`ring`; sayfa köprünün bu daldaki iki komutunu çağırır: `desktop_ring { callId, title, body,
answer, decline, timeoutMs }` ve `desktop_ring_end { callId, reason }`; kabuktan sayfaya `desktop://call { callId, action,
reason? }`):

| Adım | Kabuğun logu | Sayfanın duyduğu |
|---|---|---|
| Zil (45 sn) | `seam.ring`: etiket çağrı kimliği, grup `calls`, `expiresInMs` 45000, düğme metinleri, XML (kişinin metinleri uzunluklarıyla) | — |
| Windows'un "Yanıtla" basışı yerine dikiş (`--test-toast-activate "call=<id>&action=answer"`) | `seam.ring-simulated` (bildirim vardı), `ring.action answer`, `window.show-suppressed { activate: true }` (gizli sınama koşusu: gerçek kabuk pencereyi kişinin eylemi olarak gösterir ve ön planı bir kez ister) | `{ action: "answer", callId }` |
| İkinci zil, başka cihazda yanıtlandı: `desktop_ring_end { reason: "answered-elsewhere" }` | `seam.ring-withdraw { present: true }` (bildirim geri çekildi) | — |
| Üçüncü zil, Windows süresini doldurdu (`--test-toast-dismiss <id>:timeout`), sonra sayfa `timeout` ile bitirdi | `ring.action dismissed (timeout)`, ardından `seam.ring-withdraw { present: false }` (geri çekilecek bir şey kalmamıştı) | `{ action: "dismissed", reason: "timeout" }` |
| Dördüncü zil, "Reddet" | `ring.action decline`; pencere gösterilmedi | `{ action: "decline", callId }` |
| Çağrı kimliği `a&action=answer` | komut reddedildi (`callId`) | — |

Bildirimin XML'i (`seams::ring_xml`, birim sınaması `the_ring_toast`):
`<toast scenario="incomingCall" useButtonStyle="true" launch="call=<id>&action=open">`, iki ortalanmış metin
(`hint-callScenarioCenterAlign`), iki `<action ... activationType="foreground">` (Yanıtla `hint-buttonStyle="Success"`,
Reddet `Critical`), `<audio src="ms-winsoundevent:Notification.Looping.Call" loop="true"/>`; etiket çağrının kimliği, grup
`calls`, `ExpirationTime` zilin bitiş anı (kabuk ölse de Windows bildirimi kaldırır). Çağrı kimliği yalnız harf, rakam ve tire
olabilir (bağımsız değişkene başka bir alan kaçırılamaz; dikiş `a&action=answer`'ı reddetti).

Belgeden ve kaynaktan (bu makinede bildirim gösterilmedi):
- **Hangi arayüz**: bugünkü `Windows.UI.Notifications.ToastNotificationManager::CreateToastNotifierWithId(AUMID)` ve
  `ToastNotification` (kabuğun kullandığı); düğmeler XML'in `<actions>`'ıdır. Uygulamanın adı ve simgesi bildirimin üst
  alanında Windows'tan gelir (uygulama bildirimi içerik belgesi); kaynağı AUMID'in kaydıdır.
- **Basışın çalışan sürece ulaşması**: `ToastNotification.Activated` "çalışan uygulamaların abone olduğu" olaydır; masaüstü
  uygulaması "en azından buna abone olmalıdır" (Microsoft'un API sayfası). COM etkinleştiricisi olmayan masaüstü uygulamasında
  ön plan etkinleştirmesi süreç içinde bu olayla gelir; arka plan etkinleştirmesi (`activationType="background"`) ve
  bildirim merkezinden geç tıklama COM etkinleştiricisi ister (Microsoft'un "desktop apps" etkinleştirme belgesinin
  karşılaştırması; Windows App SDK'nın kaynağı kurulmamış uygulamayı `HKCU\Software\Classes\AppUserModelId\<AUMID>`
  altında `DisplayName`, `IconUri`, `CustomActivator` ve `CLSID\{…}\LocalServer32` ile kaydeder). Bir zil yalnız kabuk
  çalışırken çalar ve otuz–altmış saniye yaşar: belgeye göre **süreç içi `Activated` yeter, iki düğme de `foreground` olmalı,
  kısayola `ToastActivatorCLSID` ve COM kaydı gerekmez** (görülmedi; B'nin yoklaması karara bağlar, gelmezse yedek yukarıda
  "Kısaca"da). Reddet'in `foreground` olması pencereyi göstermez: kabuk Reddet'te pencereye
  dokunmaz, yalnız sayfaya söyler (dikişte gösterildi). Yükseltilmiş çalışan uygulamada etkinleştirmenin gelmediğine dair
  yalnız topluluk yorumları var (belgeden değil); kabuk yükseltilmiş çalıştırılmamalı.
- **Kurulum paketinin kaydı**: kullanıcı ve makine MSI'ı bugün yalnız Başlat menüsü kısayolunu `System.AppUserModel.ID =
  Yanki.Desktop` ile yazar (`Test-DesktopMsi.ps1` kısayolda tam bir özellik arar). Eklenmesi gereken: belgeye göre yok;
  yoklama `Activated`'ın gelmediğini gösterirse `ToastActivatorCLSID` ve COM kaydı. Kurulmamış bir kopya (geliştiricinin kopyası, CI) kısayol ya da `AppUserModelId` anahtarı olmadan bildirim
  göstermez (`seams.rs`'in açıklaması; B bu ikisini ayrı ayrı sınar).
- **"Rahatsız etmeyin" ve ayarlar**: Windows 11'de "Rahatsız etmeyin" açıkken bildirimler bildirim merkezine düşer, ekrana
  gelmez; "Öncelikli bildirimler"in "Aramalar ve anımsatıcılar" kutusu açıksa VoIP dahil gelen arama bildirimleri yine
  gösterilir; ayrıca uygulama öncelik listesine eklenebilir (Microsoft destek: "Notifications and Do Not Disturb in
  Windows"). `incomingCall` bildirimi ekranda kişi kapatana kadar kalır ve sesi döngülüdür (bildirim şeması). Kişi Yankı'nın
  bildirimlerini kapattıysa ya da ilke kapattıysa `ToastNotifier.Setting` `Enabled` dışında bir değer verir (dört neden,
  en geniş kapsamlısı bildirilir).
- **Gösterilmediğini, kapatıldığını, süresinin dolduğunu öğrenmek**: `ToastNotifier.Setting` göstermeden önce;
  `ToastNotification.Failed` (gösterilemedi); `Dismissed` ve nedeni (`UserCanceled`, `TimedOut`, `ApplicationHidden`). Kabuk
  bunları sayfaya `desktop://call { action: "not-shown" | "dismissed", reason }` olarak iletir; sayfa zili pencerede sürdürür
  (pencere öne zorlanmaz: tepsi simgesi ve görev çubuğu işareti). Gerçek bildirim merkezinin bu olayları hangi durumda
  verdiği (ör. "Rahatsız etmeyin" altında `Dismissed`'in gelip gelmediği) belgede yazmıyor: B ve pilot.

## T14 satır satır

- **(a) kamera ve mikrofon** stands with this change: izin işleyicisinde `SavesInProfile(false)`; kamera ve mikrofonu her
  çerçeve düzeyindeki `PermissionRequested`'te (`ICoreWebView2Frame3`) kökene bakmadan reddet (`SavesInProfile(false)`,
  `Handled=true`; torunları da kapsar, köken izlenmez); her açılışta profildeki kamera ve mikrofon kayıtlarını sil
  (`ICoreWebView2Profile4`).
- **(a) zil sesinin kendiliğinden çalması** fails: kökene verilecek bir kendiliğinden çalma izni yoktur (`AUTOPLAY` izin
  türü hiç sorulmadı); sabitlenen sayfanın çalabilmesi kabuğun `ExecuteScript` çağrılarının belgelenmemiş yan etkisidir, güvence
  değildir. Zil sesi, pencere görünmezken `incomingCall` bildiriminin döngülü sesinden gelmelidir; sayfanın sesi yalnız ektir
  ve reddedilirse görsel zile düşer. Planın cümlesi değişmelidir; hangi bileşenin sesi ne zaman çaldığı (ikisinin birlikte
  çalmaması) liderin kararıdır (yukarıda 4).
- **(b)** stands: `ICoreWebView2_27::add_ScreenCaptureStarting` tek başına yeter (`OriginalSourceFrameInfo` çerçevenin kendi
  türünü ve kökenini verir); `Cancel` seçiciden önce; seçici değiştirilemez.
- **(c)** stands from documentation (not seen); the probe settles it: belgeye göre iki düğme de `foreground`, süreç içi
  `Activated`, kısayola etkinleştirici eklenmez. Hiçbir bildirim gösterilmedi, hiçbir basış görülmedi; hüküm B'nin yoklaması
  koşana dek geçicidir. `Activated` gelmezse yedek: kullanıcı ve makine MSI'ına `ToastActivatorCLSID` ve `LocalServer32`'li
  COM kaydı.
- **(d)** stands: var olan komut güncellemeyi bekletir (gösterildi); soru yalnız tepsiden Çık'ta.
- **(e)** sınanmadı; zil komutlarının bu daldaki biçimi `m5-shell-call`'a girdi olarak yukarıda.
- **(f)** stands: ses ve bağlantı sürer, görüntü çizilmez ama çözülür, zamanlayıcılar saniyede bire iner; arama sürerken
  tepside yedi dakikada da yoğun kısma görülmedi (`traylong`). Arama yokken gizli sayfanın beş dakikadan sonraki davranışı
  belgeden.

## B bölümü: CI koşucusunda elle başlatılacak yoklama

Dosyalar: `.github/workflows/desktop-media-probe.yml` (yalnız `workflow_dispatch`, işin ve her adımın `continue-on-error`'ı
açık, hiçbir şey yüklemez, sır okumaz), `clients/apps/desktop/harness/probe/media-probe.ts` (düzenek),
`clients/apps/desktop/harness/probe/uia.ps1` (UI Automation ve kayıt), `harness/probe/servers.ts` ve `page.ts` (iki köken
ve sayfa). Her olgu işin logunda `PROBE <ad>: <değer>` satırıdır. Gereken kabuk: zil komutları (`desktop_ring`,
`desktop_ring_end`, `desktop://call`, log satırı `ring.action`) ve sınama derlemesinin gerçek bildirimi açan tek anahtarı
`--test-real-toast` (bu dalda; `m5-shell-call` zili yazınca aynı adlarla). Seçici adımı bugünkü `main` kabuğuyla da koşar
(bilinmeyen `--test-*` anahtarı yok sayılır): listeyi okur, ama kabuğun penceresini adıyla seçmek için `--test-title`, ikinci
yarısı için `--test-browser-arg-raw` gerekir (ikisi de bu dalda; yoksa pencere "Yankı" adını taşır ve seçim yapılmaz).

**Sıra sorunu, liderin kararı.** Yoklama bugünkü `main`'e tek başına girerse yalnız `facts` adımını ve seçicinin listesini
verir: zil adımının gerektirdiği komutlar, olay ve `--test-real-toast`, seçicide kabuğun penceresini seçmek için
`--test-title` ve kişisiz yarı için `--test-browser-arg-raw` yalnız bu atılır daldadır; `main`'in kabuğu bilinmeyen `--test-*`
anahtarını sessizce yok sayar. Plan ise (4. bölüm "Sıra, paralellik ve makine", P7) kabuk paketlerinin bu çalışma seçiciyi
ve bildirimi görmeden başlamamasını ister; yoklamanın zil adımı da `m5-shell-call`'ın zilini bekler. Bu döngüdür. İki yol: (1)
yoklama, gerektirdiği sınama derlemesi anahtarlarıyla birlikte (`--test-title`, `--test-browser-arg-raw`, `--test-real-toast`
ve `seams.rs` ile `bridge.rs`'teki zil dikişi, hepsi `test-run` özelliğinin arkasında) `main`'e alınır ve dalga 1'in kabuk
paketlerinden önce koşulur; (2) sıra kuralı değişir: `m5-shell-call` başlar ve yoklama onun kabul adımı olur. Hangisi
seçilirse seçilsin, yoklama koşana dek T14 (c) hükmü ve (b)'nin seçici yarısı geçicidir.

| Adım | Ne yapar | Neyi kapatır |
|---|---|---|
| `facts` | İşletim sistemi, oturum etkileşimli mi, oturum numarası, Gezgin ve bildirim konağı çalışıyor mu, kullanıcının bildirim anahtarı ve ilkesi, WebView2 sürümü | Koşucuda bildirim görülebilir mi; sonraki adımların sonucunun anlamı |
| `ring` (üç kez) | Kayıtsız; Başlat menüsünde `System.AppUserModel.ID` taşıyan kısayol; `HKCU\Software\Classes\AppUserModelId\Yanki.Desktop` anahtarı. Her birinde gerçek zil bildirimi, `ToastNotifier.Setting`, `Probe Answer` düğmesine UI Automation ile basış, kabuğun `ring.action` satırı (basıştan kaç ms sonra), sayfanın duyduğu olay, pencerenin `foregroundGranted`'ı, geri çekme. Kayıt her turdan önce ve sonra ve iş sonunda (adım `always()`) silinir; Windows'un ilk bildirimde yazdığı `Notifications\Settings\Yanki.Desktop` anahtarı da | Kurulmamış uygulamada hangi kaydın yettiği; süreç içi `Activated`'ın düğme basışını bağımsız değişkeniyle getirdiği (T14 c); 8. satırın "Yanıtla ve Reddet düğmeli bildirimle çalar" kısmı |
| `picker` | Kabuk gerçek seçiciyle (`--test-capture` verilmez; `main`'de işleyici yok, bu dalda ana çerçeveye izinli) `getDisplayMedia({ video, audio, systemAudio: 'include' })`; UI Automation ile seçicinin sekmeleri, her sekmenin girdileri ve onay kutuları (ses seçeneği ve durumu), düğmeleri; kabuğun kendi penceresi seçilip paylaşılır; sayfa kare sayar ve ses izi gelip gelmediğini yazar. Sonra aynısı `--auto-select-desktop-capture-source="<ad>"` ile kişisiz | Seçicinin listesi (ekran, pencere, sekme), sistem ya da pencere sesi; 8. satırın "ekran paylaşımı WebView2'nin seçicisiyle çalışır"ı; anahtarın WebView2'de onurlandırılıp onurlandırılmadığı |

Otomatikleştirilemeyen: bildirim merkezinden geç tıklama (kabuk çalışırken bile "Rahatsız etmeyin" ve odak kurallarıyla),
gerçek "Rahatsız etmeyin" altında davranış (ayarı koşucuda değiştirmek gerekir; yoklama yapmaz), kişinin gerçek sesi ve
görüntüsü, görünür ekranda örtülen pencere. Bunlar pilotta gösterilir; gösterilemezse 8. satır onları adıyla sapma olarak
taşır. Yoklamanın koşucuda bıraktığı: hiçbir şey (kayıtlar silinir, profil ve veri klasörü koşucunun geçici klasöründedir,
koşucu atılır). Logda koşucunun kendi pencere adları görünebilir (yalnız koşucunun programları).

## Gerçeğini yazacak mühendislere

- **İzin işleyicisi** (`m5-shell-media`): `SavesInProfile(false)` her kamera ve mikrofon kararında, ret dahil; her çerçeve
  düzeyindeki olayda kamera ve mikrofona kökene bakmadan ret ve `Handled=true` (bu daldaki köken izleyen `on_frame` örnek
  alınmamalı: torun çerçeveyi ve tamamlanmayan gezinmeyi kaçırır); açılışta profil temizliği ilk gezinmeden önce; `--use-fake-ui-for-media-stream`
  senaryolarda yok. İlke kapalıyken kabuk `DENY` vermeli (WebView2'nin kendi sorusu değil) ve log satırı her kararda kalmalı.
- **Ekran yakalama**: tek web görünümü işleyicisi, `FrameKind == MAIN_FRAME` ve köken sabitlenen; ertelemeye gerek yok.
  Seçicinin kilitlenme kaydı (#5763) kabuğun penceresi için geçerli: seçici açıkken kabuğun penceresini yakalamadan dışlamak
  (`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`) kilitlenmeyi önler ama kabuğun kendi penceresini paylaşmayı da
  engeller; karar sizin, ölçün.
- **Zil**: bu daldaki `seams::Ring`, `ring_xml`, `parse_ring_arguments`, `desktop_ring` / `desktop_ring_end` ve
  `desktop://call` biçimi bir başlangıçtır; köprü 2'nin sürüm alanını, eski sayfa ile yeni kabuğun uyumunu ve i18n'i
  (düğme metinleri sayfadan gelir) siz eklersiniz. `Hide` yerine `History.RemoveGroupedTagWithId` kullanıldı (topluluk
  kayıtlarında `ToastNotifier.Hide`'ın iki dakika takıldığı yazılı).
- **Kendiliğinden çalma**: sayfanın sesine güvenmeyin; hangi sesin ne zaman çaldığı liderin kararını bekler (yukarıda 4,
  iki zil sesi); önerilen, pencere görünmezken sesi bildirimin çalmasıdır. Sabitlenen sayfanın
  etkinliği kabuğun betik çağrısının yan etkisidir; bunun değişmesi bir WebView2 sürümüyle olur, `play()`'in reddi görsel
  zile düşmelidir.
- **Arama sürerken**: `desktop_set_pending` yükleme ve aramanın "ya da"sı; `TrySuspend` yok; gizli sayfada zamanlayıcılar
  saniyede bir.
- **Sınama derlemesi**: ilk başlatmanın `--test-bounds`'u uygulanmaz, ikinci başlatmanınki uygulanır; pencereyi ekran
  dışında göstermek için önce taşıyın, sonra `--test-show`, sonra yerini okuyun (bu dalda `showOffscreen`).
- **Farklı ne yapardım**: düzeneği ilk günden kendi iki kökeniyle kurmak (düğümsüz koşu dakikalar sürüyor ve 1–4'ün hepsini
  gösteriyor); pencereyi göstermeden önce yerini doğrulamak (yukarıdaki kusur).
