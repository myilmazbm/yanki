# `@yanki/desktop`

Yankı'nın Windows masaüstü uygulaması (M4, `docs/m4-plan.md` T1, T2, T7): web uygulamasını kurumun kendi düğümünden yükleyen
ince bir Tauri 2 kabuğu ve web uygulamasının tarayıcı sekmesinin yapamadığı birkaç şey için kullandığı küçük köprü. İşletim
tarafı (adres, ilkeler, dışarıya giden bağlantılar, kullanıcı verisi): `docs/operations.md` bölüm 16.

## Klasörler

| Yol                       | Ne                                                                                                  |
| ------------------------- | --------------------------------------------------------------------------------------------------- |
| `src-tauri/`              | Kabuk (Rust). `Cargo.lock` depodadır, sürümler sabittir; `target/` git dışıdır                      |
| `src-tauri/src/`          | Modüller, aşağıda                                                                                   |
| `src-tauri/capabilities/` | Yerel sayfaların yetkisi (yalnız `local_*` komutları; uzak kökene asla)                             |
| `local/`                  | Kabuğun kendi iki sayfası: sunucu adresi (`setup.html`), sunucuya ulaşılamıyor (`unreachable.html`) |
| `harness/`                | Senaryolar: derlenmiş kabuk ve gerçek bir düğüm, Playwright WebView2'nin hata ayıklama kapısından   |

`src-tauri/src/`: `origin.rs` (T1 (a) kuralı, saf mantık ve birim testleri), `webview.rs` (WebView2 olayları: gezinme,
doğrulama ve sabitleme, yerel sayfalar ve yeniden deneme, indirmeler, izinler, ilk boyama), `cdp.rs` (WebView2'nin kendi
DevTools çağrısı: `Network.loadNetworkResource` ile ağ yığınından GET, ilk boyama olayı), `bridge.rs` (köprünün komutları,
sürüm 1), `address.rs` (adres kaynakları ve sırası), `policy.rs` (tarayıcı argümanları, proxy çözümleyicisi ilkesi, T2 izin listesi),
`resolver.rs` (proxy çözümleyicisi anahtarı ve ondan geri çekilme, aşağıda), `instance.rs` (web görünümü kurulamayınca ve
çalışan kabuğa devir sınırı), `seams.rs`
(bildirim, sistem tarayıcısı, Gezgin, evet/hayır sorusu; gerçek ve kayıtlı), `ui.rs` (tepsi, sayaç, görev çubuğu işareti,
pencere konumu, düzenli çıkış), `presence.rs` (kişinin pencereyi görüp kullanıp kullanamadığı, aşağıda), `restart.rs`
(bir kurulum kapattıktan sonra geri gelme, "Çıkış" altında), `downloads.rs`,
`links.rs` (`yanki://`), `autostart.rs`, `registry.rs`, `update.rs` ve `update/` (güncelleyici, aşağıda), `i18n.rs`, `log.rs`,
`config.rs`, `shell.rs`, `media.rs` (kamera, mikrofon ve ekran yakalama kararları, ilke; aşağıda), `ring.rs` (gelen
aramanın zili ve cihazın içinde olduğu arama, köprü 2; aşağıda "Arama"), `crash.rs` (sayfanın süreci çökünce ne yapılır,
döngü koruması; aşağıda "Sayfa süreci çökerse").

## Köprü (sürüm 2)

Yalnız sabitlenen kökendeki sayfa çağırabilir (Tauri ACL'i çalışma anında tek kökene verilir; her komut kökeni yeniden
denetler): `desktop_hello` (yanıtında `version`, `active`, `seq` ve sürüm 2'de `screenShare`), `desktop_notify`, `desktop_clear_notifications`,
`desktop_set_unread`, `desktop_open_external`, `desktop_update_status`, `desktop_update_check`,
`desktop_set_pending { pending }` (yanıtı `{ active, seq }`). Kabuktan sayfaya: `desktop://open { path }`,
`desktop://update { state, currentVersion, version? }` ve `desktop://presence { active, seq }` olayları ve
`yanki-desktop-ready` DOM olayı. `seq` kabuğun kararlarını sayar: olay ile bir komutun yanıtı ayrı yollardan gelir ve
birbirini geçebilir, sayfa son uyguladığından eski bir sözü yok sayar. Dosya sistemi, süreç çalıştırma, sürükle-bırak
yoktur. Web tarafı: `clients/apps/web/src/platform/desktop.ts` (ilk yükte) ve `desktopBridge.ts` (yalnız kabukta yüklenir).

**Sürüm 2 (M5, `docs/m5-plan.md` T14 e).** Sürüm 1'in komutları ve yanıtları değişmedi; eklenenler: `desktop_ring { ring:
{ callId, title, body, answer, decline, video, remainingMs } }` → `{ owner: "shell" | "page", reason }`, `desktop_ring_end
{ callId, reason }` → `{ rang }`, `desktop_set_in_call { callId | null }` ve `desktop://call { callId, action, reason? }`
olayı (aşağıda "Arama"); hello'ya `screenShare` (WebView2 çalışma ortamı medya kurallarının istediğinden eskiyse `false`:
kabuk ekran yakalamayı ana çerçeveye bağlı tutamaz, web uygulaması ekran paylaşımı sunmaz). Sayfa kabuğun ne yapabildiğini
hello'nun `version`'ından öğrenir: M4 kabuğu (sürüm 1) yeni komutları ACL'de reddeder ve olayı hiç göndermez; sürüm 1
sayfası yeni alanları okumaz, yeni komutları çağırmaz, eskisi gibi çalışır. Web tarafı: `desktopCall.ts` (yalnız tembel
parçalar içindir; ilk yük onu hiç yüklemez).

## Pencereye bakılıyor mu (`presence.rs`)

Kişinin pencereyi görüp görmediğine **kabuk karar verir, sayfa uyar** (`docs/m4-plan.md`, "Kabukta bulunan kusur").
WebView2 pencereyi kendiliğinden izlemez: tepsiye kapanan pencerede sayfa `visible` ve odakta kalıyordu, etkinleştirilmeden
gösterilen pencerede sayfa `focus` olayı alıyordu; açık sohbete gelen mesaj okundu sayılıyordu.

- **WebView'in görünürlüğü pencereyi izler**: pencere gizlenince (tepsi) ya da simge durumuna küçülünce WebView görünmez
  yapılır (`ICoreWebView2Controller::put_IsVisible`), sayfa `hidden` olur (elindekini kaydeder, motor onu arka plan sekmesi
  gibi tutar); yeniden gösterilince görünür. Pencere bu çalışmada hiç gösterilmediyse WebView görünür kalır (ilk boyama
  pencereyi gösterir; gizli sayfa boyamaz), tepsi için başlayan çalışma (`--background`, güncellemeden sonra) dışında.
- **Etkin**: pencere gösterilmiş, küçültülmemiş, öndeki pencere (ya da öndeki pencerenin kök sahibi: kabuğun sorduğu bir
  soru), oturum kilitli değil ve bağlı, uygulama kapanmıyor. Her değişiklik sayfaya söylenir; sayfa yalnız **görünür VE
  kabuk etkin dediğinde** "bakılıyor" sayılır (`clients/apps/web/src/data/hooks.ts`, `readable`). Motorun kendi odağına
  kabukta güvenilmez; kabuğun sözü gelmeden (köprü verilmeden) ve tarayıcıda kural eskisi gibidir (görünür ve odakta).
- **Okunan**: pencerenin durumu (`IsWindowVisible`, `IsIconic`, `GetForegroundWindow`) ve oturumunki
  (`WTSRegisterSessionNotification` ile `WM_WTSSESSION_CHANGE`: kilit, kilit açma, uzak ya da konsol bağlantısının kopması
  ve dönmesi; başlangıçta ve oturum kilitli ya da kopuk sanıldığı sürece `WTSQuerySessionInformationW`, böylece gelmeyen bir
  bildirim sayfayı "etkin değil"de bırakamaz). Pencerenin alt sınıfı etkinleşme, boyut, gösterme, oturum ve güç
  iletilerinde, ayrıca saniyede bir yeniden bakar. Log: `presence` (her değişiklik), `presence.session`, `webview.visible`.
- **Sınama anahtarı** (ikinci bir test başlatması): `--test-presence foreground|background|auto` (öndeki pencere yerine;
  test penceresi odağı hiç almaz), `lock|unlock|disconnect|connect` (Windows'un oturum olayıyla aynı işleyiciden),
  `minimize|restore` (etkinleştirmeden), `session-query|session-end|session-called-off` (oturumun bitişi; "Çıkış").

## Pencerenin gösterilmesi ve ön plan (`ui::show_plan`)

Pencere kişinin istediği yerde öne gelmeyi ister; kimsenin istemediği gösterme ön planı istemez. Bir sohbet uygulaması, kişi
başka bir programda yazarken klavyeyi kendiliğinden almamalıdır. **Kabuk ön planı hiçbir yolda zorlamaz ve yapay girdi
göndermez:** Windows'a yalnız olağan çağrılarla sorar ve her birine Windows karar verir. Gizli ya da küçültülmüş pencereyi
göstermek ya da geri almak (`SW_SHOW`, `SW_RESTORE`) Windows'un izin verdiği ölçüde etkinleştirir; kişinin eylemi bunlara en
sonda tek bir açık `SetForegroundWindow` ekler. Windows reddederse pencere
olduğu yerde kalır ve Windows bunu kendi yoluyla, görev çubuğu düğmesini yakıp söndürerek bildirir; kabuk reddedilen isteği yeniden denemez,
başka bir iş parçacığının girdisine bağlanmaz, ön plan kilidini değiştirmez, tuş göndermez. Windows ön planı, kişinin son girdisi yakınsa arka plandaki
bir sürece vermez; birkaç dakikadır klavyeye ve fareye dokunulmamış bir masaüstünde (ön plan kilidinin süresi dolmuştur,
`SetForegroundWindow`, "Remarks") her isteği verir. CI koşucusu da böyledir.

**Sürecin başlatıldığı yollar** (ilk boyamadaki gösterme `ui::first_paint_cause` ile komut satırından seçilir; kural
`ui.rs`'in birim sınamasında):

| Başlatan                                                                                                                         | Anahtarlar                                         | Kişi istedi mi | İlk boyamada öne gelmeyi ister mi                                                                                                                                                                                                                                                          |
| -------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------- | -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Başlat menüsü kısayolu (paketin `StartMenuShortcut`'ı, hedef `yanki-desktop.exe`)                                                | yok                                                | Evet           | Evet: tao'nun `show()`'u bir kez ister, Windows karar verir                                                                                                                                                                                                                                |
| Kabuk çalışmıyorken tıklanan `yanki://` bağlantısı (paketin protokol kaydı: `"<exe>" --open-link "%1"`)                          | `--open-link`                                      | Evet           | Evet, aynı yoldan                                                                                                                                                                                                                                                                          |
| Oturum açılışında başlama (`autostart.rs`, `Run` değeri; tepsi menüsünden kişi açar)                                             | `--background`                                     | Hayır          | Gösterilmez (tepside)                                                                                                                                                                                                                                                                      |
| Güncelleyicinin yeniden başlatması, devir pencere görünürken yapıldıysa (`msiexec … RELAUNCH=1`, paketin `LaunchAfterUpdate`'i)  | `--after-update`                                   | Hayır          | Hayır: `SW_SHOWNOACTIVATE`                                                                                                                                                                                                                                                                 |
| Aynısı, devir pencere tepsideyken yapıldıysa (`update::starts_in_tray`, kayıttaki `hidden`)                                      | `--after-update`                                   | Hayır          | Gösterilmez (tepside)                                                                                                                                                                                                                                                                      |
| Kabuğun kendi güncellemesi kurulum hatasıyla bittiyse (paketin `LaunchAfterFailedUpdate`'i, kurulu kalan eski sürüm)             | `--after-update`                                   | Hayır          | Devirdeki gibi: tepside ya da `SW_SHOWNOACTIVATE`; hata notu                                                                                                                                                                                                                               |
| Kişinin ya da BT'nin kurulumu kabuğu kapattıysa (Yeniden Başlatma Yöneticisi'nin yeniden başlatması, `restart.rs`)               | `--restarted` (pencere gizliyse `--background` da) | Hayır          | Kapandığı gibi: tepside ya da `SW_SHOWNOACTIVATE`; eski devir kaydı okunmaz                                                                                                                                                                                                                |
| İkinci başlatma (yukarıdakilerden biri, kabuk çalışırken)                                                                        | ne verildiyse                                      | —              | Pencere kurmaz: anahtarlarını çalışan kabuğa devreder ve çıkar (aşağıdaki tablo)                                                                                                                                                                                                           |
| `--quit`, kabuk çalışmıyorken                                                                                                    | `--quit`                                           | —              | Hiçbir şey göstermeden, Tauri başlamadan 0 koduyla çıkar (`instance.quit-none`)                                                                                                                                                                                                            |
| `--quit`, kilit var ama bu süreç açamıyor (başka belirteçle çalışan kabuk: yükseltilmiş kabuk, standart kullanıcının `--quit`'i) | `--quit`                                           | —              | Hiçbir şey göstermeden, Tauri başlamadan çıkar (`instance.quit-denied`); kabuk çalışmaya devam eder. Çıkış kodu 5: 0 değil (kabuk hâlâ çalışıyor), 4 de değil (4, ulaşılan kabuğun süresinde yanıt vermemesidir; burada beklemek yaramaz, komut kabuğun belirteciyle yeniden verilmelidir) |

Kabuk `RegisterApplicationRestart`'ı yalnız bir kurulumun kapatma isteği sırasında çağırır (`WM_QUERYENDSESSION`,
`ENDSESSION_CLOSEAPP`; kendi devrettiği güncellemede hiç), bayrakları `RESTART_NO_CRASH | RESTART_NO_HANG |
RESTART_NO_REBOOT`: Windows onu bir çökmeden, donmadan ya da güncelleme yeniden başlatmasından sonra başlatmaz; oturum
kapatma ve kapanışta kayıt yoktur, "oturum açılınca uygulamaları yeniden başlat" ayarının bulacağı bir şey kalmaz
("Kurulum uygulamayı kapatınca", aşağıda). Kabuk kapandıktan
sonra Eylem Merkezi'nde kalan bir bildirime tıklamak, Windows bir şey başlatırsa kişinin eylemidir (kabuk COM etkinleştiricisi
kaydetmez; bu yol denenmedi). Kimsenin istemediği ve iki anahtardan birini taşımayan bir başlatma bulunmadı.

**Çalışan kabukta pencerenin gösterildiği yollar:**

| Yol                                                                    | Öne gelmeyi ister mi | Neden                                                                                     |
| ---------------------------------------------------------------------- | -------------------- | ----------------------------------------------------------------------------------------- |
| İlk boyama                                                             | Yukarıdaki tablo     | `ShowCause::PersonStart` ya da `UpdaterRelaunch`                                          |
| Sayfanın yüklenmesi, gezinme, köken doğrulaması                        | Hayır                | Pencereye ya da WebView'e hiçbir odak çağrısı yoktur                                      |
| Tepsi simgesine tıklama, menüde "Aç" ya da "Adresi değiştir", bildirim | Evet                 | Kişinin kendi eylemi (`ShowCause::PersonAct`): tek `SetForegroundWindow`                  |
| İkinci başlatma, onun getirdiği `yanki://` bağlantısı                  | Evet                 | Kişinin eylemi; ikinci süreç ön plan hakkını ilkine devreder (`AllowSetForegroundWindow`) |
| Sınama derlemesinin `--test-show`'u                                    | Hayır                | `ui::show_without_activation`                                                             |

Kişinin açılışı (`PersonStart`) bu paketten önceki ilk boyama gibidir: tao'nun `show()`'u (`SW_SHOW`) ön planı bir kez
ister; kaydedilmiş büyütülmüş durum ikinci bir istek olmadan uygulanır. Yankı'yı başlatıp başka bir pencereye geçen kişi,
Windows'un kendi ön plan kuralıyla klavyesini korur. Kişinin çalışan kabuktaki eylemi (`PersonAct`: tepsi, menü, bildirim,
ikinci başlatma) pencereyi tao'dan gösterir (`show()`; sessiz gösterilmiş pencerede tao'yu yeniden uyumlu yapar), küçültülmüşse
geri alır (`SW_RESTORE`; gösterme ve geri alma da Windows'un izin verdiği ölçüde etkinleştirir), kaydedilmiş büyütülmüş durumu
etkinleştirmeden uygular ve en sonda ön planı **bir kez daha, açıkça**, olağan
`SetForegroundWindow` ile ister (`ui::ask_foreground`; sonucu logda `window.shown`'un `foregroundGranted`'ı). tao'nun
`set_focus()`'u hiçbir yerde çağrılmaz: Windows reddedince yapay bir Alt tuşu basışıyla (`SendInput`) yeniden dener (tao 0.38
`force_window_active`). `src-tauri/clippy.toml` bu çağrıyı, `SendInput`/`keybd_event`/`mouse_event`'i, ön plan kilidini ve
`SwitchToThisWindow`'u yasaklar; `SetForegroundWindow`'a yalnız `ui::ask_foreground` izinlidir (`allow` ile).

Windows'un olağan isteği neden verdiği (`SetForegroundWindow`, "Remarks": son girdiyi alan, ön plandaki süreç, ön plandaki
sürecin başlattığı süreç, `AllowSetForegroundWindow` ile hak devredilen süreç ister ve alır; ön plan kilidinin süresi
dolmuşsa her süreç):

- **Tepsi simgesi:** tıklamayı Gezgin alır ve simgenin penceresine iletir. Üreticinin örneği (Windows SDK, NotificationIcon)
  seçimde açılır pencereyi gösterip düz `SetForegroundWindow` çağırır; `TrackPopupMenu`'nun açıklaması simge sahibinin
  menüden önce kendi penceresini aynı çağrıyla öne almasını ister. tray-icon da menüden önce bunu yapar (zorlamadan).
  Gezgin'in hakkı nasıl devrettiği bu sayfalarda yazılı değildir; olağan durumda verildiği üreticinin örneklerine dayanır.
- **Tepsi menüsü:** menünün komutu `TrackPopupMenu` döndükten sonra gelir; o an menü kapalıdır ve ön plandaki süreç kabuğun
  kendisidir (tray-icon menüden önce gizli penceresini öne almıştır): "ön plandaki süreç" koşulu.
- **Bildirim:** üreticinin hızlı başlangıcı ("Sending a toast notification from the desktop") etkinleştirme geri çağrısında
  pencerenin öne getirilmesini ister; Windows App SDK'nın geçiş kılavuzundaki yardımcı `SW_RESTORE` ve düz
  `SetForegroundWindow` kullanır. Kabuk aynısını yapar.
- **İkinci başlatma:** kişinin başlattığı süreç (Başlat menüsü, Gezgin) ön plandaki sürecin başlattığı süreçtir; tek örnek
  eklentisi (2.5.5, `platform_impl/windows.rs`, ilk örneğe iletiden önce) `AllowSetForegroundWindow(pid)` ile hakkı ilk
  örneğe devreder.
- **Tarayıcıdan ya da başka bir programdan bağlantı:** tıklamayı alan ön plandaki program protokolün komut satırını başlatır;
  kabuk çalışıyorsa bu bir ikinci başlatmadır (yukarıdaki devir), çalışmıyorsa kişinin açılışıdır.

Etkinleşmeden sonra klavye sayfadadır, kabuğun bir odak çağrısı olmadan: etkinleşen ve küçültülmemiş pencereye
`DefWindowProc` klavye odağını verir (`WM_ACTIVATE`, "Remarks"; tao `WM_ACTIVATE`'i işlemez), wry'nin pencereye taktığı alt
sınıf o `WM_SETFOCUS`'ta odağı WebView'e taşır (wry 0.58, `webview2/mod.rs`, `parent_subclass_proc`:
`MoveFocus(PROGRAMMATIC)`), sayfada odaklı öğe (yazma alanı) onu alır. tao'nun `set_focus()`'u da aynı etkinleşmeden geçerdi;
klavye için bir şey katmıyordu.

Güncelleyicinin yeniden başlattığı pencere tao'dan değil kabuğun kendi çağrısıyla gösterilir
(`ShowWindow(SW_SHOWNOACTIVATE)`): tao 0.38, `focused(false)` ile kurulan pencerenin "odak verme" işaretini kurulumun
sonunda siler, sonraki her `show()` `ShowWindow(SW_SHOW)`'dur ve bu pencereyi etkinleştirir. Kapatma ve çıkış pencereyi önce
kendisi gizler (`ui::hide_window`), çünkü böyle gösterilen pencereyi tao gizli sanar. Sınama derlemesi göstermeden önce,
sonra, bir saniye sonra, WebView kurulunca ve ilk sayfa yüklenince öndeki pencerenin kimde olduğunu loga yazar
(`focus.trace`); `basics` başarısız olunca bu satırları iletisine ekler. Ürün derlemesinde bu yoktur.

Sessiz gösterilen pencerede tao'nun bayraklarıyla gerçek pencere ayrıdır ("görünür" bayrağı kapalı kalır). tao bir bayrağı
değiştiren her çağrıda, "görünür" kapalıysa pencereyi gizler; bayrak değişmezse hiçbir şey yapmaz. DPI değişimi (başka ekrana
taşıma, ölçek değişimi, uzak oturumun yeniden bağlanması) büyütülmemiş pencerede bayrak değiştirmez, büyütülmüş pencerede
boyutu korur: pencere görünür kalır. Kabuk bu durumda bayrak değiştiren hiçbir tao çağrısı yapmaz
(`ui::show_without_activation`'ın açıklaması). Kişinin sonraki gösterme isteği tao'dan geçer ve tao'yu yeniden uyumlu yapar; o
an pencere bir kez yeniden boyanabilir (bilinen sınır): gerçek masaüstünde henüz görülmedi. `presence` dosyasının `focus` akışı
bu yoldan geçer (kabuk güncelleyicinin yeniden başlatmasıyla açılır, ardından ikinci başlatma gelir); CI koşucusunda koşar
(`desktop.yml`, "The window and leaving flows"), bu makinede kendini atlar. Tepsiye sol tıklamanın ön plan hakkı (tray-icon sol
tıklamada `SetForegroundWindow` çağırmaz; hak yalnız Explorer'ın devrine dayanır) koşucuda sınanamaz: sonraki laboratuvar
penceresinde tepsiye bir tıklamayla bakılır.

## Çıkış

Tepsiden "Çık", ikinci başlatmanın `--quit`'i ve güncelleyicinin yeniden başlatması aynı yoldan biter (`ui::quit_app`):
aramadaki sayfaya önce "ayrıl" denir ve hiçbir zil bildirimi geride kalmaz (`ring::leaving`; aşağıda "Arama"), pencere gizlenir, WebView görünmez yapılır (sayfa `hidden` olur ve taslaklarını yerel depoya yazar), sayfaya sınırlı bir an
tanınır (`LEAVE_GRACE_MS`, 300 ms), sonra süreç biter. Soru sorulmaz: kişi seçmiştir (yalnız tepsinin "Çık"ı, cihaz bir
aramadayken, önce bir kez sorar; K7). Sınır kabuğun kendi zamanlayıcısıdır:
meşgul ya da bozuk bir sayfa çıkışı tutamaz; ana iş parçacığı takılmışsa süreç beş saniye sonra yine biter. Sayfanın ihtiyacı
ölçüldü (`draftquit` akışı): boştaki sayfa gizlendiğini çıkış komutundan ~40 ms sonra öğrenir ve taslağın yazmasını hemen
başlatır; yazmayı WebView2'nin tarayıcı süreci kabuktan sonra da bitirir (sınır 0 ms iken de taslak kaldı). Önemli olan,
sayfanın betiği yazmayı başlatana kadar yaşamasıdır: gizlenince 150 ms meşgul olan sayfa eski çıkışta (gizlenmeden ~110 ms
sonra süreç bitiyordu) taslağını yitirir, 300 ms'lik sınırla korur. Sınır bu yüzden meşgul bir sayfaya pay bırakır ve yarım
saniyenin altındadır. Sınama anahtarı: `--test-leave-grace-ms <n>`.

Windows'un oturum kapatması ve kapanışı ile bir kurulumun kapatma isteği (Yeniden Başlatma Yöneticisi aynı iki iletiyi
`lParam`'da `ENDSESSION_CLOSEAPP` ile gönderir) de düzenli çıkışın adımlarını atar (`presence.rs`, `SessionEnd`): Windows
oturumun bitip bitemeyeceğini sorduğunda (`WM_QUERYENDSESSION`) ve bittiğini söylediğinde (`WM_ENDSESSION`, `wParam`
doğru) kabuk sayfaya "bakılmıyor" der ve WebView'i görünmez yapar; sayfa elindekini yazar. Doğru `WM_ENDSESSION`'ı
geçirmeden önce (geçirdikten sonra süreç her an bitebilir) sayfaya "Çık"taki anı tanır: ilk iletiden sayılarak
`LEAVE_GRACE_MS` (`ui::session_grace_ms`; sınama anahtarı ne derse desin en çok bir saniye). Windows her iletiye beş saniye
tanır ("Shutdown Changes for Windows Vista"), Yeniden Başlatma Yöneticisi bir uygulamayı otuz saniye sonra zorla kapatır
(`RmShutdown`, `RmForceShutdown`): 300 ms bunun çok içindedir; iki ileti arasında zaten o kadar geçtiyse kabuk bir şey
eklemez. İlk gerçek güncellemede iki ileti 0,3 ms arayla geldi ve sayfaya bu an hiç kalmıyordu. Logda
`presence.session-grace` (`waitedMs`, `sinceFirstMs`) görünür. Kabuk bitişi reddetmez ve bir şey göstermez. Bitiş iptal
edilirse (`WM_ENDSESSION`, `wParam` yanlış) sayfa geri gelir: görünür olur ve pencere öndeyse
yeniden etkindir; sürmekte olan bir çıkış iptalle geri alınmaz; o kapatma için yapılmış yeniden başlatma kaydı silinir.
Sınama anahtarı (`--test-presence session-query|session-end|session-called-off`) iletilerin çağırdığı işleyicinin aynısını
çağırır (sayfanın anı dahil); Windows'a hiçbir şey gönderilmez (`sessionend` akışı).

Sayfa bu anda ne yapar: gizlendiğini öğrenince taslakları hemen yazar (`DraftStore.flush`). Taslaklar yazıldıkça da
saklanır, son değişiklikten 400 ms sonra (`@yanki/hooks` `DraftStore`); an olmadan yitebilecek olan, pencere açıkken
kapanıştan önceki son 400 ms'de yazılanlardır (tepside bekleyen sayfa gizlenirken zaten yazmıştır). Sayfanın betiği,
deposu ve sunucuyla bağlantısı WebView2'nin kendi süreçlerinde yürür ve an boyunca sürer; yalnız sayfanın kabuğa
çağrıları (`desktop_set_pending` gibi) kabuğun ana iş parçacığını ister ve an sırasında yanıtlanmaz (o iş parçacığı
bekler).

### Kurulum uygulamayı kapatınca (`restart.rs`)

Bir kurulum çalışan Yankı'yı kapattıysa Yankı kendiliğinden yeniden açılır; her yolda tek örnek, ve kimsenin istemediği
bir pencere olarak (tepsideyse tepside, değilse öne gelmeden):

- **Kabuğun kendi güncellemesi** (bu çalışma paketi `msiexec`'e verdi): yalnız paketin eylemleri. Başarıda
  `LaunchAfterUpdate` yeni sürümü, kurulum hatasında `LaunchAfterFailedUpdate` (InstallExecuteSequence -3, ölümcül hata
  eylemi) kurulu kalan eski sürümü `--after-update` ile başlatır; ikisi de yalnız `RELAUNCH=1` ile ve kullanıcı
  kapsamında. Bu çalışma Yeniden Başlatma Yöneticisi'ne kaydolmaz, Windows Installer ondan bir şey başlatmaz. Eski sürüm
  hata notunu gösterir, o paketi kendiliğinden yeniden devretmez, tepsi menüsü günde bir kez bir deneme daha sunar.
- **Kabuğun başlatmadığı bir kurulum** (BT, paketi elle çalıştıran kişi): kapatma isteğinde (`ENDSESSION_CLOSEAPP`) kabuk
  `RegisterApplicationRestart`'la kaydolur ("the last opportunity ... is while processing WM_QUERYENDSESSION"), komut
  satırı `--restarted` (pencere gizliyse `--background` da; `--after-update` gibi bir kurucu başlatmasıdır, ama penceresini
  yalnız kendi komut satırı belirler: kabuğun kendi güncellemesinden kalan, örneğin başarısız bir devrin kaydı okunmaz).
  Windows Installer kayıtlı uygulamaları kurulumdan sonra yeniden başlatır ("Using Windows Installer with Restart
  Manager"); hatalı kurulumdan sonra da yapıp yapmadığı belgede yazmıyor. Windows yalnız en az 60 saniyedir çalışan
  uygulamayı yeniden başlatır, yükseltilmiş çalışanı ve oturumdaki kullanıcıdan başkasının çalıştırdığını hiç başlatmaz
  (`RegisterApplicationRestart`, `RmRestart`). Koşucu yükseltilmiş uygulama için bunun tersini gösterdi: 2026-12-08'de
  (`bf741c46`) `machineclose`'ta kabuk da kurulum da koşucunun tek oturumunda yükseltilmiş çalışırken Windows Installer
  Yankı'yı yeni sürümle ve tek örnek olarak yeniden başlattı (`docs/operations.md` 17.5); pencerenin gösterilip
  gösterilmediğini o koşunun çıktısı ayırt etmiyordu. Bu, koşucudaki tek bir yükseltilmiş koşudur; yükseltilmemiş bir
  kişinin oturumu laboratuvarda bakılacaktır. `machineclose` bu yeniden başlatmayı artık şart koşar: msiexec döndükten
  sonra 60 s içinde gelmezse durum düşer; pencere kapanırken gösteriliyordu, bu yüzden yeniden başlatılan örneğin
  penceresi de başlamasından sonra 90 s içinde öne gelmeden gösterilmelidir (kendi `window.shown` satırı,
  `UpdaterRelaunch`), gösterilmezse durum yine düşer. SYSTEM olarak başka bir oturumdan (oturum 0) çalışan dağıtım aracı
  kişinin oturumundaki uygulamayı ne kapatabilir ne yeniden başlatabilir (`RmShutdown`, "Remarks"): Yankı açık kalır,
  dosya yeniden başlatmada değişir (3010).
- **Çalışan bir kabuğa ulaşan `--after-update`** (tek örnek kanalıyla): hiçbir şey değiştirmez, pencere göstermez. Kabuk
  zaten çıkış yolundaysa (paketi devretmiş ve izliyor ya da ayrılıyor) çıkarken bir halef başlatır: `--after-update
--wait-pid <pid>`; halef bu süreç bitene kadar (en çok 10 s) bekler, sonra tek örnek kilidini alır. Bir kez.

Kayıt sürecin kendisinindir ve süreçle biter; kalıcı hiçbir şey yazılmaz. Kaldırma sırasında da kabuk kaydolur (istek
kaldırma ile güncellemeyi ayırmaz): kaldırmadan sonra Windows silinmiş dosyayı başlatmayı dener ve bir şey açılmaz. Sınama
çalışması hiç kaydolmaz ve halef başlatmaz, logladığıyla yetinir.

## Denetimler

`pnpm` görevleri (typecheck, lint) Rust istemez; CI onları her yerde koşar. Rust denetimleri ve senaryolar elle:

```bash
cd clients/apps/desktop/src-tauri
CARGO_BUILD_JOBS=12 cargo fmt --check
CARGO_BUILD_JOBS=12 cargo clippy --release --all-targets -- -D warnings
CARGO_BUILD_JOBS=12 cargo clippy --release --all-targets --features test-run -- -D warnings
CARGO_BUILD_JOBS=12 cargo test --release
CARGO_BUILD_JOBS=12 cargo test --release --features test-run
CARGO_BUILD_JOBS=12 cargo build --release        # ürün: target/release/yanki-desktop.exe (kurulmaz, yerinde çalışır)
CARGO_BUILD_JOBS=12 cargo build --release --features test-run --target-dir target/test-run   # senaryoların derlemesi
```

`--test-*` anahtarları yalnız `test-run` özelliğiyle derlenen ikilide vardır; senaryolar onu kendi hedef klasöründen
(`target/test-run/release`) çalıştırır. Ürün ikilisi bir `--test-*` anahtarı görürse hiçbir şey başlatmadan ve hiçbir şey
yazmadan çıkar (kod 2); `--open-link <bağlantı>`'dan sonraki her argümanı da okumaz (kayıtlı komut
`"<exe>" --open-link "%1"`'dir, bağlantının `%1`'den taşırdığı anahtarlar orada kalır).

Bu makinede (pilot haftası 24–31. işlemcilerde) ağır işler `cmd /c start /b /wait /affinity FFFFFF …` ile koşar.

## Senaryolar

Önce düğüm ve tohum aracı (`dotnet build server/src/Yanki.Server/Yanki.Server.csproj -c Debug` ve
`server/tools/Yanki.Seed`), sonra `clients/` içinde `pnpm install --frozen-lockfile`:

```bash
cd clients/apps/desktop
DESKTOP_OUT=<geçici klasör> node harness/main.ts pin errorpage redirects spelling publicorigin confirmretry useraddress csp links download basics update setup earlylink samename
DESKTOP_OUT=<geçici klasör> node harness/main.ts session message files reconnect leaving    # ürünün akışları (aşağıda)
DESKTOP_OUT=<geçici klasör> node harness/main.ts presence draftquit sessionend updatewait traylong focus # pencere ve çıkış (aşağıda)
DESKTOP_OUT=<geçici klasör> node harness/main.ts cut-desktop cut-web                        # kesinti akışı, iki yüzey
DESKTOP_OUT=<geçici klasör> node harness/main.ts fallback nowebview quit    # proxy çözümleyicisinden geri çekilme, kurulamayan web görünümü, --quit
DESKTOP_OUT=<geçici klasör> node harness/main.ts media-grant media-saved media-frames media-capture ring ring-fail ring-front quit-call ring-update crash-reload   # düğümsüz: medya, arama, çöken sayfa
DESKTOP_OUT=<geçici klasör> YANKIE2E_LIVEKIT=<doğrulanmış livekit-server.exe> node harness/main.ts call-real call-tray call-quit call-update call-second call-front call-crash   # gerçek arama (aşağıda)
DESKTOP_OUT=<geçici klasör> node harness/main.ts network stall startup     # gözlem ve ölçüm
DESKTOP_OUT=<geçici klasör> node harness/measure.ts                         # masaüstü bütçeleri (aşağıda)
```

Tek bir senaryo ya da akış adıyla koşar (`node harness/main.ts files`). Senaryolar ve akışlar bütün bir koşudur: bu
makinede `load-running.flag` altında koşulur; kabuk tek örneklidir, yani aynı makinede iki koşu yan yana yapılamaz (ikincinin
kabuğu birincininkine devreder ve çıkar). Tek örnek kanalı veri klasörüne değil uygulamanın kimliğine bağlıdır
(`tauri.conf.json`'daki `yanki.desktop`: oturumdaki bir muteks ve bir ileti penceresi); bu yüzden düzenek her başlatmadan
önce herhangi bir `yanki-desktop.exe` çalışıyor mu diye bakar (sınama ya da ürün derlemesi; başka bir koşunun, önceki bir
koşunun geride bıraktığı ya da bu koşunun bitmemiş kabuğu: devralan kabuk sınama komutu olmayan bir başlatmayı kişinin
eylemi sayar ve ön planı ister) ve varsa hiçbir şey başlatmadan düşer; sorgu başarısız olursa da düşer, boş yanıtı "yok"
saymaz (`lib.ts`, `noRunningShell`). Dosyası temiz bitmesi gereken akışlardan (`session`, `message`, `files`,
`reconnect`, `leaving`, `updatewait`, `cut-desktop`, `cut-web`) birini adlandıran koşu, içindeki bütün senaryolar için düğüm olarak web
akışlarının **sınama düğümünü** (`yanki-testnode.exe`, sahte tarayıcı, payı koşunun klasöründe) alır; bunlardan hiçbirini
adlandırmayan koşu (yukarıdaki ilk satır, `setup`, `earlylink`, `samename` dahil) ürün düğümünü (`harness/rig.ts`); ikisi de `dotnet build` ile önceden derlenir (`server/tools/Yanki.TestNode`).

Bir koşu tek düğüm başlatır (web uçtan uca düzeneğinin `rig`'i: kendi LocalDB örneği, tohum, üretim ortamı ve CSP'si,
yalnız 127.0.0.1, Windows ile oturum açma kapalı). Düğümün sunduğu web derlemesi `<DESKTOP_OUT>\e2e-work\build\web`'dedir
(`YANKIE2E_WORK` ile başka yer) ve yalnız bu checkout'un şimdiki kaynağından yapılmışsa yeniden kullanılır; değilse koşu
önce onu derler. Log hangi kaynağın derlemesinin sunulduğunu söyler (`[rig] web build …`; web düzeneğinin README'si,
"Bir koşu ne yapar" 3). Düğümün önünde bir "ön" (`harness/servers.ts`) durur ve düğümün
`PublicUrl`'i odur: kapanabilir, bir misafir ağı sayfası döndürebilir, ilk ziyareti bir kimlik sağlayıcısına yollayabilir,
`/api/v1/ping`'i geciktirip değiştirebilir. Kabuğun test derlemesi `--test-*` anahtarlarıyla çalışır (`config.rs`): veri klasörü
`DESKTOP_OUT` altındadır, kayıt defteri bellektedir, bildirim, sistem tarayıcısı ve indirme sorusu açılmaz, loga yazılır;
pencere gizlidir (`basics`'in ikinci yarısı birkaç saniye görünür: güncelleyicinin yeniden başlatması olarak, odak almadan;
bu yüzden `basics` yalnız düzeneğin kendi masaüstünde koşar, başka yerde sonucuna not düşerek atlanır). Her kabuk `--quit` ile kapatılır, düğüm,
LocalDB örneği ve klasörleri silinir. Sonuç: `<DESKTOP_OUT>/results/<senaryo>.json`.

| Senaryo        | Gösterdiği                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| -------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pin`          | Ping 4 sn geciktirilince köprü o süre boyunca her komutu reddeder; sabitleme doğrulamadan sonra, kabuğun kendi ping'iyle                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `errorpage`    | Düğüm kapalıyken hata sayfası sabitlenmez, kabuğun sayfası gelir ve geri sayar; düğüm açılınca kabuk kendiliğinden yükler                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `redirects`    | Yapılandırılan kökende 200 dönen misafir ağı sayfası ve yönlendirmeyle varılan kimlik sağlayıcısı köprü alamaz; geri dönüşte düğüm sabitlenir; sabitlemeden sonra kimlik sağlayıcısında yine ret; hiç varılmamış köken ve kabuğun kendi sayfası gezinmede reddedilir                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `spelling`     | `http://localhost:<kapı>` verilir, düğüm `127.0.0.1`'e yönlendirir, sabitlenen köken `PublicUrl`'dir                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `publicorigin` | `publicOrigin` yoksa ya da başka bir kökense köprü yok                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| `confirmretry` | Sayfa yüklendikten sonra ping iki kez 503 alırsa kabuk geri çekilmeyle yeniden dener ve kökeni sabitler                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `useraddress`  | Kullanıcının verdiği adres 404 dönerse ya da Yankı düğümü olmayan bir sayfaya çıkarsa "ulaşılamıyor" sayfası gelir; sabitlemeden sonra adres değişince sabitleme düşer, düğüme dönülünce aynı koşuda yeniden sabitlenir                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `csp`          | Oturum açık uygulamada köprü çağrıları: sayfada CSP ihlali 0, düğümde rapor 0; köprü dışı komutlar reddedilir                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `links`        | Mesajdaki bağlantı (uygulamanın çizdiği `target=_blank`; tıklama, Enter, Ctrl, Shift, orta tuş) sistem tarayıcısına bir kez verilir, dış adres kabuktan hiç istek almaz; aynı pencerede açılan bağlantı ve betiğin başlattığı gezinme iptal edilir, verilmez, en çok bir istek                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `download`     | İndirme kabuğun seçtiği klasöre iner (SHA-256 aynı); `.exe` yalnız "evet"te kaydedilir; WebView2'nin indirme penceresi kapalı                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `basics`       | (Yalnız düzeneğin kendi masaüstünde: CI koşucusu ya da `DESKTOP_REAL_FOCUS=1`; başka yerde `skipped` notuyla atlanır.) Tek örnek, tepsi sayacı, pencere konumu; güncelleyicinin yeniden başlatması (`--after-update`, devrin kaydı kabuğun bıraktığı gibi, pencere devirde görünür: kabuk kaydı uygulanmış sayar ve tepsiye değil pencereye açılır) pencereyi eski yerinde odak almadan gösterir (büyütülmüş kapatılan pencere de). Kişinin kendi açılışı tasarım gereği ön planı ister ve burada yargılanmaz. CI koşucusunda (`DESKTOP_REAL_FOCUS=1`; orada önde başka pencere yoktur ve girdi olmadığı için Windows ön plan isteğini her zaman verir) önce başka bir program (`notepad.exe`) öne konur; kabuğun kendi yoklaması önün onda olduğunu söylemeden yargılanmaz, yargıda da önün hâlâ onda olduğu aranır; program sonunda, başarısızlıkta da kapatılır; başarısızlığın iletisi kabuğun `focus.trace` satırlarını taşır. Öne konamazsa senaryo bunu söyleyerek düşer (sahneyi kuramayan düzenektir, odağı alan kabuk değil). Anahtar yokken (bu makine) hiçbir program başlatılmaz |
| `update`       | Güncelleme turu (`harness/update.ts`): bellekte üretilmiş anahtarla imzalanıp düğümde yayımlanan sürüm iki yoldan (WebView2, WinHTTP) indirilip kurucuya verilir (sahte kurucu komutu kaydeder); yeni sürümün açılışı; değiştirilmiş paket, başka imzalayan (gerçek Authenticode), eski sıra, geri çekilmiş sürüm, başka ürün ve bilinmeyen anahtar reddedilir; çalışandan eski bir sürüm "güncel" değil kendi nedeniyle reddedilir (`update.refused`, `older than the running version`); BT'nin kopyası indirmez; kurucu 1618 dönerse uygulama açık kalır ve paket sonra indirilmeden yeniden devredilir; 1625'te uygulama açık kalır, durum "kurulamadı", tepsi menüsünden günde bir yeniden deneme                                                                                                                                                                                                                                                                                                                                                                                         |
| `network`      | Kabuğun ping'i WebView2'nin proxy'sinden geçer; WebView2'nin düğüm dışında denediği adresler (T1 (c))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `stall`        | Açılıştaki ~1 sn'lik beklemenin teşhisi: kabuğun WinHTTP çözümleyicisi, WebView2'nin kendi çözümleyicisi, proxy'siz                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| `fallback`     | Proxy çözümleyicisinden geri çekilme (`harness/fallback.ts`, aşağıda "Proxy çözümleyicisi"): takılan motorda son tarihle geri çekilme, sayfa, oturum ve yerel veri, kayıt; ikinci açılış beklemeden anahtarsız; ilke 1 yeniden dener; başka çalışma zamanı sürümü yeniden dener; ilke 0 hiçbirini yapmaz; Windows'un da ulaşamadığı düğümde geri çekilme ve kayıt yok; gerçek anahtarla yavaş sayfa geri çekilme değildir, çözümleyici süreci sonlandırılınca olayla geri çekilme                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `nowebview`    | Web görünümü kurulamaz (profil klasörünün yerinde bir dosya): `webview.create-failed` satırı ve çıkış kodu 3; UI iş parçacığı yanıt vermeyen ilk örneğe `--quit` sınırı içinde döner (`instance.handoff-timeout`, kod 4)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `quit`         | `--quit` (`harness/quit.ts`): kabuk yokken 1 sn içinde 0 koduyla biter, `instance.quit-none` satırını yazar, Tauri'nin döngüsüne girmez, web görünümü kurmaz, geride süreç bırakmaz; çalışan kabuğa devredilir ve o 0 koduyla kapanır; ilk başlatmayla birlikte verildiğinde (0, 25, 100, 400 ms arayla) iki sıradan biri kazanır, hiçbiri asılı kalmaz                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `startup`      | Soğuk ve ılık açılış (beşer koşu), beş konuşmadan sonra süreç ağacının belleği (üç ölçü)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `setup`        | Adres yokken ilk açılış sayfası: adres verilene kadar düğüme hiçbir istek gitmez, sayfada köprü yoktur; https olmayan (loopback dışı) adres sayfanın kendi sözüyle reddedilir; düğümün adresi sabitlenir, `settings.json`'a yazılır, sonraki açılış doğrudan düğüme gider                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `earlylink`    | Köken doğrulanmadan (ping 25 sn geciktirilir) uygulama çizilir ve mesajdaki dış bağlantıya dört yoldan (tıklama, Enter, Ctrl, orta tuş) basılır: hiçbir şey açılmaz, dış adres istek almaz, pencere düğümde kalır; köken sabitlendikten sonra da geç bir devir olmaz                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `samename`     | Aynı adlı iki indirme aynı anda başlar: ikisi de biter, ikincisi boş bir adla (`ayni (1).bin`) iner, her dosya kendi baytlarını taşır; WebView2'nin indirme penceresi kapalı                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |

## Ürünün akışları kabukta (`harness/flows.ts`)

Web akışlarının (`clients/apps/web/e2e`) kabukta tarayıcıdan farklı davranabilecek alt kümesi, sınama derlemesinin
WebView2'sinde ve sınama düğümüne karşı; sayfa aynı olduğu yerde web akışlarının kendi adımlarıyla (`e2e/flows/chat.ts`,
`files.ts`, `text.ts`; Node'un `.js` yazılmış `.ts` içe aktarmalarını çözen kanca `harness/ts-resolve.ts`). Konuşmanın öteki
ucu kurulu Edge'de bir kişidir (`harness/people.ts`). Her sayfada web akışlarının bekçisi vardır (CSP ihlali ya da
yakalanmamış sayfa hatası akışı düşürür). Seçim akış sayısına göre değil, kabuğun farkının olduğu yere göredir:

| Akış        | Koruduğu fark                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| ----------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `session`   | Oturum çerezi ve yerel sohbet veritabanı kabuğun WebView2 profilinde durur, kabuğun kendi çıkışından (`--quit`) ve yeni süreçten sonra da: ikinci açılış giriş sayfasına değil uygulamaya gider                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `message`   | Pencere gösterilmiş ama önde değilken (kabuğa öyle söylenir) gelen mesajın bildirimi tarayıcının `Notification`'ına değil köprüden kabuğun bildirim dikişine gider (etiket konuşmanın kimliği, başlık ve gövde uzunlukları); tepsi sayacı sayfanınkini izler, okununca eski değerine döner; yanıt WebView2'den çıkar ve Edge'e varır                                                                                                                                                                                                                                                                                                                                                     |
| `files`     | Kabuk kendi bırakma işleyicisini kapatmıştır: WebView2 dışarıdan bırakmayı alır (yoklama; kabuğun payının tek bekçisi budur, çünkü WRY kendi işleyicisi açıkken bu ayarı kapatır). Diskten bırakılan dosya sayfaya ulaşır: DevTools'un sürükleme olayı Chromium'un girdi yoluna girer, pencerenin işletim sistemi bırakma hedefinden geçmez, yani yalnız sayfanın yolunu sınar; ekleme düğmesinin seçicisi WebView2'nindir (DevTools'tan yakalanır, pencere açılmaz); görüntüleyici; indirme kabuğun seçtiği klasöre kabuğun üstünden iner (iki kez: ikincisi `not (1).txt`), WebView2'nin indirme penceresi kapalı. Yapıştırma sayfanın kendi yoludur (yapay olay), kabuğun payı yoktur |
| `reconnect` | Ağ gidince (sınama proxy'si bağlantıları gerçekten keser; kabuk kendi proxy anahtarıyla bütün trafiğini oradan geçirir) WebView2'nin bağlantıları ölür ve uygulama kendiliğinden döner: kesikken öteki kişinin yazdığı gelir, kabukta yazılan gider, her biri bir kez                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `leaving`   | Yükleme sürerken ikinci başlatma ve pencerenin kapatılması (ekran dışında gösterilip `WM_CLOSE`) yüklemeyi durdurmaz, soru sorulmaz; tepsiden çıkış yüklemeyi bitirir ve sonraki açılış dosyayı nedensiz sözle ("Yükleme yarıda kaldı…") yeniden eklemeyi ister; `results/leaving.json`                                                                                                                                                                                                                                                                                                                                                                                                  |

`files` görüntüleyiciden önce bırakılan resmin kendi açma düğmesini, içinde kendi önizlemesiyle bekler (sayfanın herhangi bir
önizlemesini değil), indirmeden önce de indirme bağlantısını. Bekleme düşer ve düğüm dosyayı temiz tutarken satırı hâlâ
"taranıyor" derse akış bunu geri dönmüş bir ürün kusuru olarak adlandırır: gönderimin `Ack`'i yüklemenin tahminini
(taranıyor) taşır, kendi `MessageAppended`'ı aynı rev 0'da kesin durumu; istemcinin deposu kesini alır, ama zaman çizelgesi
`Ack`'ten çizdiği satırı tutuyordu, çünkü `sameView` (`packages/hooks/src/timeline.ts`) ekleri karşılaştırmıyordu
(`m4-shell-files-flow` buldu). `m4-timeline-file-state` bunu düzeltti: `sameView` artık görünümün, saklı durumun ve her
dosyanın bütün alanlarını karşılaştırır; bu denetim kusurun geri dönüşüne karşı bekçi olarak kalır. Bu ad yalnız düğümdeki
ileti hâlâ rev 0'dayken verilir; daha ileri bir rev'de "taranıyor" kalan satır adsız, rev'iyle bildirilir (başka bir bayat
satır). Akışın düşen
adımı zaman çizelgesinin o anki hâlini (çizilmiş satırlar, listedeki ve ekrandaki yerleri, her dosyanın durum sözü, düğmeleri ve
önizlemesi, kaydırma konumu) koşu klasörüne `files/files-dump.json` olarak yazar ve kısa biçimini hata iletisine ekler; CI'nin
zaten yüklediği sonuç dosyası onu taşır, yeni bir yükleme yoktur. Yalnız kendi penceremizin sayfası okunur, ekran görüntüsü alınmaz.

**Pencere ve çıkış** (`harness/presence.ts`; `docs/m4-plan.md`, `m4-desktop-leave`). Sayfanın neye inandığı kendi DevTools
bağlantımızla okunur (`harness/observer.ts`; Playwright bağlandığı sayfanın odağını taklit eder); mesajın okunup okunmadığını
sunucunun okuma konumu söyler (`/api/v1/sync`). Her akış değişiklik olmadan düşer: `DESKTOP_SHELL_EXE` önceki bir sınama
derlemesini adlandırır.

| Akış         | Gösterdiği                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| ------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `presence`   | Pencere gösterilmiş ama önde değilken, oturum kilitliyken, uzak oturum koptuğunda, pencere küçültülmüşken ve tepsideyken gelen mesaj okundu sayılmaz, tepsi sayacı artar, bildirim çıkar; pencere yeniden etkin olunca açık sohbet okunur ve sayaç eski değerine döner. Tepside ve küçültülmüşken sayfa `hidden`'dır                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `traylong`   | Tepside on dakika (`TRAY_MINUTES`): gerçek zamanlı bağlantı aynı bağlantıdır (önün gördüğü `/ws` yükseltmeleri), mesaj hemen gelir (bildirim ve sayaç), okunmaz                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `draftquit`  | Çıkıştan hemen önce yazılan taslak sonraki açılışta yerindedir; sayfanın gizlendikten sonraki yerel depo yazmaları ölçülür (`DRAFT_GRACE_MS` başka bir sınırla koşturur)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| `sessionend` | Oturumun bitişi kabuğun işleyicisinden (sınama anahtarı; Windows'a bir şey gönderilmez): soruda sayfa `hidden` ve etkin değil, iptalde yeniden görünür ve etkin. Bitişte: taslak yazılır, soru, 300 ms sonra bitiş (`SESSION_GAP_MS`: Windows bitişi her program yanıtlayınca söyler; kabuk yalnız sorudan beri geçen sürenin 300 ms'ye eksiğini bekler, burada sıfır), sonra süreç Windows'un yaptığı gibi sert bitirilir; gizlenince 150 ms meşgul olan sayfanın (`SESSION_BUSY_MS`) taslağı sonraki açılışta yerindedir, işleyicisiz derlemede kaybolur. Aralık 0 iken meşgul sayfanın taslağı iki derlemede de kaybolur; boştaki sayfanınki iki derlemede de kalır (WebView2 sahibi gidince sayfayı gizler). Bu akış kabuğu `--quit` ile değil sert bitirir |
| `updatewait` | Yükleme sürerken güncelleyici yeniden başlatmayı erteler (sayfa "elimde iş var" der) ve yükleme bitince devreder, çıkış düzenlidir; işi hiç bitmeyen sayfa yeniden başlatmayı yalnız sınıra kadar tutar (burada 15 sn, üründe dört saat), sonraki açılış dosyayı yeniden eklemeyi ister                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `focus`      | Yalnız CI koşucusunda (`DESKTOP_REAL_FOCUS=1`): başka bir program (Not Defteri) kabuktan önce başlatılır ve güncelleyicinin yeniden başlatmasıyla açılan kabuğun sessiz göstermesi boyunca önde kalır; ikinci başlatmayla pencere gerçekten öne gelir ve açık sohbet okunur (kabuğun tek açık ön plan isteği verilmezse, `window.shown`'un `foregroundGranted`'ı, ya da ikinci başlatma devretmezse akış düşer); sonra ikinci bir program öne geçer ve bir sonraki ikinci başlatma boyunca önde kalır, o sırada gelen mesaj okunmaz; iki program sonda, hata olsa da kapatılır; burada pencere odağı hiç almadığı için atlanır ve sonucu bunu yazar                                                                                                             |

Dış bağlantı `links` senaryosundadır (uygulamanın çizdiği bağlantı, beş açılış yolu), bildirim tıklaması ve `yanki://`
`basics`'tedir; burada yinelenmez.

**Kesinti akışı** (`harness/cut.ts`, `harness/cutproxy.ts`; çıkış kriterinin 2. satırı): akışın ürettiği 100 MB'lık dosya
yüklenirken sınama proxy'si istemcinin ağını üç kez 30 sn keser: bir parçanın ortasında (parçanın yarısı alındığında),
iki parça arasında (sonraki parçanın isteği gelince, hiçbir baytı iletilmeden), tamamlama isteğinde (düğüm yanıtlar, yanıt
istemciye verilmez). Kesinti proxy'nin tuttuğu her soketi (istemcinin bağlantıları, WebSocket tünelleri, düğüme giden
bağlantılar) yok eder ve sürdüğü sürece her yeni bağlantıyı reddeder. Akış kendisi sayar ve denetler: proxy'nin aldığı
parça baytları (kesilen istekler dahil) ≤ dosya + iki parça, hiçbir parça düğüme iki kez kabul ettirilmedi, paydaki dosyanın
SHA-256'sı kaynağınkine eşit, dosyayı tek bir mesaj taşır, tarama "temiz" biter ve gönderenin kutusu bunu gösterir, her
kesinti gerçektir (soket yok edildi, istemcinin denemeleri reddedildi). `cut-desktop` kabuğun sınama derlemesiyle
(`--test-own-proxy-resolver --test-proxy-server … --test-proxy-bypass <-loopback>`), `cut-web` kurulu Edge ile (başsız, aynı
proxy) koşar. `CUT_SECONDS` kısa bir bakış için kesintiyi kısaltır (varsayılan 30). Ölçüt her yüzeyde art arda beş
geçen koşudur; kayıtlı koşular `m4-measure`'ındır (pilot haftasından sonra).
Her bacağın raporu bütçe raporlarındaki gibi bir koşullar bloğu (`conditions`) taşır: commit ve çalışma ağacında
kaydedilmemiş değişiklik olup olmadığı, kabuğun sınama derlemesi (hangi dosyanın koştuğu, SHA-256, sürüm, derleme
zamanı; `DESKTOP_SHELL_EXE` başka bir derlemeyi seçtiyse blok bunu `overridden` ile söyler ve commit ile sürümü
derlemenin değil çalışma ağacının diye adlandırır) ya da web yüzeyinde
tarayıcı ve sürümü, kabuğun sayfasının çalıştığı WebView2 sürümü, kesintinin türü ve süresi, düğüm (program, virüs
tarayıcısının türü ve düğümün açılışta kanıtladığı sağlayıcı, düzeneğin okuduğu çalışma zamanı bilgisi). Blok eklenmeden
önce yazılmış raporlarda (`docs/m4-runs/desktop`) yoktur; onların koşulları kayıttadır.

Kesintinin iki türü vardır (`CUT_MODE`). **Gürültülü** (`loud`, varsayılan): proxy düğüme giden bağlantılarını da kapatır,
ön de istemcinin ölen isteğini düğüme iletir; düğüm her kesintiyi hemen öğrenir. **Sessiz** (`silent`): yalnız istemci
tarafı ölür, düğüme giden bağlantılar açık ve boşta kalır (sıfırlama olmadan kaybolan ağ, örneğin ağ değiştiren dizüstü).
Bu türde yarısı okunmuş parça düğümde okunmayı bekler ve parçanın kapısını tutar; istemcinin aynı parçayı yeniden
göndermesi o kapıda bekler. Kapıyı düğümün durgun parça kuralı açar (`m4-upload-stall`: gövdesi 30 sn bayt getirmeyen
parçanın isteği biter, olay 4012). Sessiz tür bunu denetler: düğüm bu bacağın süresinde durgun bir parça logladı, yarıda
kesilen ilk isteği kesintiden en geç 46 sn sonra (31 sn + 15 sn pay) bitirdi ve yeniden gönderilen parça kesintiden en geç
`max(kesinti, 31 sn) + 60 sn` sonra kabul edildi (`silentAcceptBoundMs`; `CUT_SILENT_BOUND_MS` değiştirir; 30 sn'lik
kesintide sınır 91 sn'dir, ölçülen en yavaş kabul 65,1 sn: pay yaklaşık 26 sn). Kural yokken (geçici olarak kapatılmış
düğüm, 10 sn'lik kesintiler) ilk istek ancak kesintiden **324 sn** sonra bitti ve yeniden gönderme 69 ms sonra kabul edildi: kapıyı açan, düzeneğin kendi
önüydü (Node sunucusunun `requestTimeout`'u, 300 sn, 30 sn'lik denetim aralığıyla; 408 döndü), ne istemci ne düğüm; yeni
denetim o koşuda düştü. Ön ve proxy artık bu zaman aşımını taşımaz (ön düğümün kendi dinleyicisinin, proxy ağın
yerindedir); kural olmadan tatbikat hiç geçmez. Kuralla (30 sn'lik kesintiler, yük altındaki geliştirme makinesinde, her
yüzeyde üç koşu): ilk istek 31,0–31,03 sn'de bitti; yeniden gönderilen parça masaüstünde 33,3 / 32,6 / 65,1 sn'de, web'de
31,0 / 58,5 / 55,8 sn'de kabul edildi; parça baytları masaüstünde 104,19–104,21 MB, web'de 104,32 MB.

Bir parçanın iki kez kabul edilmediği düğümün yanıtından sayılır (`acceptedPerPart`: düğüm 2xx döndü, istemci yanıtı alsa da
almasa da); istemciye ulaşan yanıtlar ayrıca yazılır (`deliveredPerPart`).

**Masaüstü bütçeleri** (`harness/measure.ts`, `harness/budgets.ts`; çıkış kriterinin 7. satırı): kendi düğümünü başlatır,
sınama derlemesinin taze profiline tohumlanmış bir kullanıcıyla girer, sayılmayan bir açılışla ısıtır, beş ılık açılış
(sürecin başlatılmasından zaman çizelgesinin ilk satırının boyanmasına, ortanca; pencere gizli, ürünün de ilk boyamaya kadarki
durumu) ve beş konuşma açılan bir koşu (kabuğun süreç ağacının özel çalışma kümeleri toplamı; çalışma kümesi toplamı ve özel
bayt yanında; WebView2 süreçlerinin hepsinin ağaçta olduğu profilin süreçleriyle karşılaştırılır) yapar. Bellek koşusunda
pencere, kişi yazışırken olduğu gibi gösterilir: ilk boyamadan sonra, zamanlanan aralığın dışında, ikinci bir başlatmayla
ekranların dışına konur (`--test-bounds`) ve etkinleştirilmeden gösterilir (`--test-show`, `leaving` akışındaki gibi); kabuğun
yoklaması gösterildiğini ve odağı almadığını söyler. Gösterilemezse pencere gizli kalır ve neden çıktıya yazılır. Çıktı her
sayının hangi pencere durumunda alındığını yazar. Koşulları kendisi yazar: commit, derleme (kesinti raporlarındaki
alanlarla: hangi dosyanın koştuğu, özeti, sürümü, derleme zamanı; `DESKTOP_SHELL_EXE` başka bir derlemeyi seçtiyse ya da
koşan dosya çalışma ağacının kendi sınama derlemesi değilse `overridden` bunu söyler ve commit ile sürüm çalışma ağacınınki
diye adlandırılır) ve ürün derlemesinden farkı, WebView2 sürümü, çizimin donanımla mı yazılımla mı yapıldığı, işlemci, bellek, işletim sistemi,
koşunun işlemci maskesi ve her açılıştan önce ve sonra makinenin durumu (işlemci doluluğu, boş bellek, en meşgul beş süreç
adı). `--recorded` verilmezse çıktı tanı amaçlı diye işaretlenir. Bu araç sınama derlemesini ölçer (ortak kural: ürün ikilisi
bu makinede başlatılmaz, kullanıcının profiline yazar). Ürün derlemesinden farkı aynı kod ve aynı `release` profilidir, artı:
`--test-*` anahtarları (veri klasörü koşunun altında, ilke anahtarlarının okunması yerine bellekte kayıt defteri, bildirim ve
bağlantılar loga), her açılışta açılan DevTools hata ayıklama kapısı (`--test-debug-port`; düzenek ilk boyamadan sonra
oradan bağlanıp zamanı okur ve konuşmaları açar), ilk satırı zamanlayan bir sayfa betiği (`main.rs`, `TEST_MEASURE_SCRIPT`),
adres taşıyan log satırları; pencere `--test-hidden` ile başlar, kabuk onu ürün gibi ilk boyamada göstermez (ürün
etkinleştirmeden gösterir, yani gösterilen pencereye çizim ölçülen süreye girmez; bellek için düzenek sonradan gösterir). Araç
bunları çıktısına yazar, ama hiçbirinin etkisini ölçmez. Liderin kararı (çıkış kriterinin 7. satırı): kayıtlı ölçüm de bu
sınama derlemesiyle yapılır; ürün derlemesi bu makinede başlatılmaz ve onu sürecek bir kapısı yoktur.

**Uzun geçmişle bellek** (`m4-desktop-budgets-history`; liderin "mesajlaşmada" tanımı, `docs/m4-plan.md` "Liderin ölçüm
kararları" 6). `measure.ts` varsayılan olarak kişinin beş konuşmasına (`/sync`'in sırasıyla ilk beşi: açılış ilkini, bellek
koşusu beşini açar, ilk kayıttaki gibi) ürünün gönderim yolundan 2.000'er mesaj daha yazar: gerçek zamanlı protokolün
`SendMessage`'ı, her gönderenin kendi WebSocket'i (`harness/history.ts`). Mesajların onda dokuzunu karşı taraf, onda birini
kişi yazar; her konuşmanın son mesajı kişinindir, konuşma açılışta okunmamışsız açılır. Gönderenler düğümün kişi başına gönderim
bütçesine uyar (saniyede 10; `RATE_LIMITED` beklenir, aynı `clientMsgId` yeniden gönderilir). Bu yazma yaklaşık üç dakika
sürer, ölçülen aralıkların dışındadır. Beşinci konuşmaya kişinin kendi kabuğundan yirmi resim mesajı gider. Her resim
sayfanın çizdiği bir resimdir (web akışlarının `picture`'ı), kısa bir yazıyla yazma alanına yapıştırılır ve Enter'la
gönderilir; yükleme ürünün yoludur, önizlemeyi gönderenin istemcisi üretir. Dosyaya pay ve tarayıcı gerektiği için düğüm web
akışlarının sınama düğümüdür. Eklenen mesajların son 200'ü resimlerden sonra yazılır, resimler böylece geri gidilen kısımdadır.
Bellek koşusu her konuşmada farenin tekerleğini zaman çizelgesinin üstünde yukarı çevirir. Durduğu yer iki koşulun ikisinin de
tuttuğu yerdir: düğümden en az on eski sayfa okunmuştur ve çizilen en eski mesaj en yeninin on sayfa (500 mesaj) altındadır.
Sonra tekerleği, en yeni mesaj altta yeniden çizilene dek aşağı çevirir. Tekerlek 100 ms'de bir 250 px döner (saniyede
yaklaşık 2.000 px). Bu, zaman çizelgesinin görünen yüksekliğinden azdır: iki bakış arasında hiçbir satır görünmeden geçmez.
Geri giderken görünür olan her resim mesajında kişi, resmi çizilene dek durur (en çok beş saniye). Resim, pikselleri çözülünce
(`img.complete` ve `naturalWidth > 0`) çizilmiş sayılır; öğenin varlığı yetmez. Ürüne kanca eklenmez: eski sayfaları zaman çizelgesi,
kişide olduğu gibi, üstüne yaklaşıldıkça kendisi ister. Rapor konuşma başına şunları yazar (`result.memory.history`):
düğümdeki mesaj, bellek okunurken istemcinin yerel deposunun (IndexedDB) tuttuğu mesaj, geri gidilen sayfa, düğümden okunan
eski sayfa ve mesaj, en yenide çizilen satır, resimlerin kaçının resmiyle çizildiği ve kaçında beş saniye beklenip
geçildiği. Zaman çizelgesinin kendi penceresi
konuşma başına en çok yaklaşık 200 satır tutar (`packages/hooks/src/timeline.ts`, `DEFAULT_MAX_ENTRIES`); yerel depo okunan her
sayfayı tutar. `--no-pictures` resimsiz koşar (ürün düğümüyle). `--short` ilk kaydın koşuludur: tohum olduğu gibi kalır,
geçmişe gidilmez. `startup` senaryosu kısa koşuldadır.

**Düğüm programı ve toplayıcısı.** Ölçüm raporu (`conditions.nodeRuntime`) ve senaryoların sonuçları (`results/<senaryo>.json`,
`nodeRuntime`) düzeneğin başlattığı düğümü yazar (`harness/noderuntime.ts`). Yazılanlar programın adı, çalışma zamanı
yapılandırmasının istedikleri (`System.GC.Server`, `System.GC.DynamicAdaptationMode`) ve düğümün ortamında toplayıcıyı ezen
değişkenlerin adlarıdır (değerleri yazılmaz). Koşan sürecin toplayıcısı da yazılır. Düğüm kipini koşarken okunabilecek bir yere
yazmaz: aygıt dökümü (`docs/load-tools.md`) yalnız istenen bir durdurmada yazılır, düzenek ise düğümü öldürür. Bu yüzden kip
sürecin iş parçacığı adlarından, dışarıdan, düğüm `/readyz`'e yanıt verdikten hemen sonra okunur. .NET sunucu toplayıcısının iş
parçacıklarına ".NET Server GC" (yığın başına bir tane) adını verir, iş istasyonu toplayıcısında bu ad yoktur. Hiçbir iş
parçacığında çalışma zamanının adı okunamazsa kip "okunamadı" yazılır.

## Proxy çözümleyicisi

Kabuk varsayılan olarak WebView2'ye `--use-system-proxy-resolver` verir (`policy.rs`): proxy WinHTTP'nin çözümleyicisiyle
çözülür. "Ayarları otomatik algıla" açık makinede (kurumlarda Windows'un varsayılanı) WebView2'nin kendi çözümleyicisi her
yeni süreçte WPAD aramasını baştan yapar ve ilk isteği ~1 sn bekletir (`stall` senaryosu: gezinmeden ilk yanıta ~0,95 sn
yerine ~0,05 sn). WebView2'nin tarayıcı bayrakları sayfası şunu söyler: "For production apps, do not use these flags."
Sonraki bir WebView2 bayrağı kaldırırsa bedeli o bekleme olur. Bayrağın kendisi laboratuvar istemcisinde arızalandı
(`docs/m4-measurements.md` 14.2: motorun çözümleyici süreci başlarken öldü, ilk istek sonsuza dek bekledi), bu yüzden kabuk ona
güvenmez (`resolver.rs`; liderin kararı, `docs/m4-plan.md`, "`m4-lab-desktop2` birleşti"):

- **Ne zaman**: yalnız bayrakla başlamış bir çalışmada ve düğüme giden ilk gezinme için. _Olay_: WebView2'nin `ProcessFailed`'ı bir
  yardımcı süreç için ve açıklaması çözümleyiciyi adlandırıyorsa (`WinHttp` ya da İngilizce "proxy resolver"; açıklama çevrilir:
  bu makinede Türkçe WebView2 158 "WinHttp Proxy Çözümleyici" der) hemen; başka bir yardımcı süreç biterse aşağıdaki denetim hemen
  yapılır. _Son tarih_: `nav.start`'tan 3 sn sonra motordan hiçbir yanıt yoksa (ne yönlendirme ne içerik ne tamamlanma) kabuk düğümün
  ping'ini WinHTTP'den (güncelleyicinin ikinci yolu) ister ve motorun gezinmenin isteğini hiç ağa çıkarıp çıkarmadığına bakar
  (bayraklı çalışmada ilk gezinmeden önce açılan ve ilk yanıtla kapanan DevTools `Network` olayları: belge isteği için
  `requestWillBeSentExtraInfo`; `Network.enable` 1 sn'de yanıt vermezse gezinme izlemesiz başlar, `proxy-resolver.watch-failed`);
  **yalnız Windows ping'in kendi yanıtını (2xx; proxy'nin 407'si ya da 5xx'i değil) alırken motor isteği hiç göndermemişse ve
  1 sn sonraki ikinci okumada da göndermemişse** geri çekilir. Olay bağlantı, proxy tüneli ve TLS kurulduktan sonra gelir:
  "sessiz" yavaş bir tüneli de kapsar; ikinci okuma motora Windows'un bütün turunu ve bir saniye daha verir. Bu,
  görevin "Windows ulaşıyor mu" sorusundan keskindir: yavaş bir sunucu ya da ağ (istek gönderildi) geri çekilme olmaz, takılan
  motor (istek proxy çözümlemesinden hiç çıkmadı) olur. İlk deneme motora da ping sorduruyordu (`Network.loadNetworkResource`):
  gezinmesi bekleyen çerçeve için yavaş bir sayfada ping'in kendisi yavaş değilken 1,5 sn'de yanıt gelmedi ve sağlıklı makine
  geri çekildi (`fallback` senaryosu bunu yakaladı); o yol bırakıldı. Windows da ulaşamazsa ağ sorunudur: geri çekilme yok, kayıt
  yok; sayfa yanıt bekledikçe denetim 10, 30, sonra 60 sn arayla yinelenir.
- **Nasıl**: aynı süreçte. Pencere (gizli, hiçbir şey boyamamış) kapatılır, ilk tarayıcı sürecinin bittiği WebView2'nin
  `BrowserProcessExited` olayıyla bilinir (en çok 10 sn beklenir), pencere başlangıçtaki gibi bayraksız yeniden kurulur (aynı
  profil, aynı veri klasörü); kurulamazsa yarım saniye arayla on deneme, sonra son çare olarak ilk web görünümünün argümanlarıyla
  (bayrakla; yaşayan ilk tarayıcı süreciyle aynı) kurulur: `proxy-resolver.rebuild-failed`, `proxy-resolver.restored`, bugünkü
  davranış, süreç ve tepsi kalır. Neden süreç içinde: tepsi, tek örnek kilidi, güncelleyici ve log sürecindir ve kalır; ardıl bir
  başlatma (`restart.rs`'in yolu) tepsi simgesini söküp yeniden kurar, başlatmanın anahtarlarını (bağlantı, `--after-update`)
  ikinci kez işler ve yine de tarayıcı sürecinin bitmesini beklemek zorundadır. Yeni ortam eskisinin olayının içinden
  kurulamaz (hiç bitmedi, görüldü): kurulum olay döngüsünden yapılır. Tauri son pencere kapanınca çıkmak ister: geri çekilme
  sürerken `ExitRequested` engellenir. Bir kişi o arada pencereyi tepsiden açtıysa yeni pencere ilk boyamada öne geçmeden
  gösterilir; yoksa başlangıcın kendi kuralı (`ui::first_paint_cause`).
- **Kayıt**: `<veri klasörü>\proxy-resolver.json` (WebView2 sürümü, tetik: `deadline`, `event` ya da `event-check`, zaman). Aynı sürümle sonraki açılış beklemeden bayraksız
  (`proxy-resolver.skipped`), başka sürümde yeniden dener (`proxy-resolver.retry`). İlke `UseSystemProxyResolver`: yok = açık,
  geri çekilme ve kayıtla; 1 = açık, geri çekilmeyle, kayıt yok sayılır (`proxy-resolver.record-ignored`); 0 = kapalı, hiçbiri.
  Sürüm yalnız bir kayıt varken okunur (sıradan açılış bunu ödemez).
- **Sınama**: gerçek arıza burada üretilemez. Test derlemesi `--test-stuck-pac <adres>` alır: anahtarın verileceği yerde motora,
  düzeneğin hiç yanıt vermeyen bir proxy betiği adresi verilir; motor gerçekten proxy çözümlemesinde bekler (betiği kendisi
  getirmeye çalışır, ~30 sn), Windows düğüme doğrudan ulaşır. Anahtarla birlikte verilemez (anahtar açıkken WebView2 komut
  satırının proxy ayarlarını kullanmaz). Bayraksız kurulan web görünümü onu da almaz. `--test-proxy-resolver-policy <n>` ilkeyi
  sınama koşusunun bellekteki kayıt defterine yazar.

İşletmen yeni derleme olmadan kapatır (ilke 0). PAC ve WPAD bayrak açıkken ve kapalıyken sürüm adayından önce laboratuvarda
sınanır. Bayrak açıkken WebView2 komut satırındaki `--proxy-server`'ı kullanmaz: kendi proxy'sini veren test koşuları
`--test-own-proxy-resolver` da verir; böyle bir koşu bayraksız başlamış sayılır ve geri çekilmez.

**Web görünümü kurulamazsa** (`instance.rs`; laboratuvarda yükseltilmiş, kişisiz oturumda `0x8000401A` ve iz yok): `webview.create-failed`
satırı (adım ve kod; kurulum 30 sn'de bitmezse `timeout`), çıkış kodu 3, pencere ve iletişim kutusu yok. Bu makinede profil
klasörünün yerinde bir dosya varken WebView2'nin kurulumu hiç bitmedi ve tarayıcı süreci kabuktan sonra da kaldı (`nowebview`
onu kendisi kapatır). Çalışan kabuğa bir komut veren başlatma (`--quit`, bağlantı, ikinci açılış) eklentinin kendi 10 sn'sinden
önce, 8 sn'de biter (`instance.handoff-timeout`, kod 4): eklentinin göndermesi beklerken de, başka bir şey takılırsa da.
Çalışan kabuk yokken `--quit`'in devredecek bir şeyi yoktur: kilide bir kez bakar, `instance.quit-none` satırını yazar ve
Tauri başlamadan 0 koduyla biter (bu makinede ~20 ms). Kilit var ama açılamıyorsa (başka belirteçle çalışan bir kabuk)
ona da bir şey devredilemez: eklentinin `CreateMutexW`'i orada `ERROR_ALREADY_EXISTS` değil `ERROR_ACCESS_DENIED` ile
döner ve süreç kendi ilk örneği olurdu. `--quit` orada da Tauri başlamadan `instance.quit-denied` satırıyla çıkar, "kabuk
yok" demez; sıradan bir başlatma eskisi gibi ikinci bir kabuk olarak açılır (devir değildir, gözcü kurulmaz). Tauri'nin kendi çıkışına (`AppHandle::exit`) bırakılmaz: o, isteği
olay döngüsüne tao'nun gizli penceresine giden bir iletiyle bildirir ve ne pencerenin kurulduğu ne iletinin ulaştığı
denetlenir; laboratuvarda kişisiz oturumda süreç 8 sn'lik sınıra kadar yaşadı (kod 4; hangi halkanın koptuğu o makine
olmadan bilinemez). Not:
WebView2 çalışma zamanı hiç yoksa Tauri kendisi bir hata penceresi gösterir (`tauri-runtime-wry`, "Could not find the WebView2
Runtime"); kurulum WebView2'yi önkoşul saydığı için (K6) değiştirilmedi.

## Güncelleyici

`update.rs` (düzen, zamanlama, iki yol, devir), `update/verify.rs` (bildirimin kuralı, saf mantık; sunucunun
`ReferenceShellVerifier.cs`'iyle adım adım ve gerekçe gerekçe aynı), `update/store.rs` (kabul edilen sıra, son deneme ve indirildikten
sonra reddedilen paket, `update-state.json`), `update/rules.rs` (kurulum türü: makinede makine kurulumu varsa yalnız "yeni
sürüm var"; bakış zamanları, sayfanın "bak"ının sınırı, devrin nasıl bittiği, sürümü değiştirmemiş bir devrin tekrarlanmaması
ve kullanıcının tepsi menüsünden yeniden denemesi, 1618'den sonraki bekleme, reddedilen paketin yeniden indirilmesi, sessiz an),
`update/package.rs` (kilitli tanıtıcı, SHA-256, Authenticode ve imzalayan, `msiexec` devri ve izlenmesi), `update/winhttp.rs`
(ikinci yol). İşletim tarafı ve günlük satırları: `docs/operations.md` 15.7.

- **Devrin sonu**: kabuk başlattığı `msiexec`'i paket hâlâ açıkken beş saniye izler (`rules::WATCH_INSTALLER_MS`). Hâlâ
  çalışıyorsa ya da 0, 3010, 1641 ile bittiyse kurulum sürüyordur, kabuk kapanır. 1618 (başka bir kurulum sürüyor):
  uygulama açık kalır, paket saklanır, deneme sayılmaz, en erken 15 dakika sonraki bir bakışta yeniden devredilir. Başka
  her kod: uygulama açık kalır, durum `failed` olur, kod `update-state.json`'a ve loga yazılır. Kodların anlamı Windows
  Installer'ın "MsiExec.exe and InstMsi.exe error messages" sayfasındadır; 1618'in beklemeden döndüğünü "_MSIExecute
  Mutex" sayfası söyler (kilit yalnız yürütme sırası boyunca tutulur, tutulurken kurulum 1618 döner).
- **Elde iş varken yeniden başlatma yok**: sayfa elinde iş olduğunu (süren yükleme, bekleyen dosya kümesi, gönderilmemiş
  mesaj: oturum kapatma uyarısının saydığı) ve bittiğini köprüden söyler (`desktop_set_pending`; açılışta, istemcinin
  deposu her değiştiğinde, beş saniyede bir ve gizlenirken bakar). İş varken güncelleyici devri erteler
  (`update.postponed`), dakikada bir yeniden bakar; teklifi yeniden doğrulayıp paketi denetledikten sonra, devirden hemen
  önce bir kez daha bakar ve iş varsa beklemeye döner (`update.postponed`, `at: hand-over`); en çok dört saat
  (`rules::held_by_work`; takılı bir öğe güncellemeleri sonsuza dek tutamaz), sonra yine devreder
  (`update.postpone-ended`, `reason` `work done` ya da `bound`); sonraki açılış dosyaları bugünkü gibi adıyla yeniden
  eklemeyi ister. Sayfa değişince (yeni belge yüklenmeye başlayınca) kabuğun kopyası silinir, yeni sayfa
  kendininkini söyler; çöken sayfanın kopyası en çok sınıra kadar tutar. Tepsiden yeniden deneme de aynı yoldan geçer.
  Sınama anahtarları: `--test-update-pending-poll-ms <n>`, `--test-update-pending-bound-ms <n>`.
- **Kullanıcının yeniden denemesi**: durum `failed` iken (yalnız kullanıcı kopyasında) tepsi menüsünde "Güncellemeyi yeniden
  dene" / "Try the update again" (`update-retry`) bulunur; seçilince o paketin bir devrine daha izin verilir ve kabuk hemen
  bakar. Aynı paket için günde en çok bir kez (`rules::retry_offered`). Sayfaya yeni komut yoktur.

- **Anahtarlar ve imzalayanlar derlemede verilir**: `YANKI_UPDATE_KEYS` (P-256 SubjectPublicKeyInfo DER, base64, virgülle) ve
  `YANKI_UPDATE_SIGNERS` (imzalayan sertifikanın SubjectPublicKeyInfo'sunun SHA-256'sı, virgülle). Depoda değer yoktur:
  bu depodan yapılan sıradan derleme hiç bakmaz (anahtar yok) ve hiçbir şey kurmaz (imzalayan yok). Sürüm derlemesi
  (CI) ikisini ortamdan verir; `build.rs` biçimi denetler.
- **Kütüphaneler**: imza `p256` 0.14.0 (RustCrypto, `ecdsa` özelliği, yalnız doğrulama yolu kullanılır; Apache-2.0 OR MIT),
  özet `sha2` 0.11.3 (zaten ağaçtaydı). İkinci yol ve Authenticode Windows'un kendi arayüzleridir (`windows` kutusunun
  WinHTTP, WinTrust ve Cryptography özellikleri).
- **Sınama anahtarları** (yalnız `test-run` derlemesinde; ürün ikilisi `--test-*` görünce başlamaz):
  `--test-update-key <base64 SPKI>`, `--test-update-signer <sha256>`, `--test-update-trust-package` (Authenticode yapılmaz),
  `--test-update-install-kind user|machine|none`, `--test-update-no-devtools` (birinci yol hemen başarısız),
  `--test-update-first-look-ms <n>`, `--test-update-version <x.y.z>`, `--test-update-installer-exit <kod|running>` (her
  devir için sırayla; sahte kurucu o kodla biter ya da çalışmayı sürdürür, liste bitince sürdürür),
  `--test-update-busy-retry-ms <n>` (1618'den sonraki 15 dakika yerine). Proxy çözümleyicisi ve kurulamayan web görünümü için:
  `--test-stuck-pac <adres>`, `--test-proxy-resolver-policy <n>`, `--test-hang-ui-ms <n>` (ilk örneğin UI iş parçacığı kurulumdan
  önce o kadar uyur), `--test-create-bound-ms <n>` (web görünümü kurulumunun 30 sn'lik sınırı yerine). İkinci bir test başlatması `--test-tray-item <kimlik>`
  ile tepsi menüsünde o an bulunan bir öğeyi kullanıcı seçmiş gibi seçer. Sınama derlemesi `msiexec`'i hiçbir zaman
  çalıştırmaz: devri loga yazar (`update.installer-recorded`), kayıt defterine dokunmaz (kurulum türü anahtardan gelir).
- **CI'daki gerçek tur** (`updatereal`, yalnız `CI=true` ve `DESKTOP_UPDATE_REAL=1`; `.github/workflows/desktop.yml`'nin
  `desktop-install` işi, `docs/operations.md` 17.8): A sürümünün MSI'ını koşucunun kullanıcısına kurar, kurulu ürün
  derlemesini `--background` ile açar ve tohumlanmış bir kullanıcıyla oturum açar (oturum çerezi, yalnız o açılışta
  WebView2'nin makine ilkesiyle, `HKLM\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments`, açılan
  DevTools kapısından; ilk koşuda `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` kapıyı açmadı: belgelenmiş ve olası neden
  yükseltilmiş süreçtir, ama değişken yükseltilmemiş süreçte de açmadı ve bunun nedeni bilinmiyor; ilke yolu ilk
  koşusunda, 2026-12-08, kapıyı açtı, `docs/operations.md` 17.8); bir durum düşerse kabuğun o anki hâlini (süreç, `shell.jsonl`'nin sonu, WebView2 komut satırları) günlüğe
  yazar; sırayla değiştirilmiş paketi, bilinmeyen
  anahtarı, sabitlenmemiş imzalayanı, makine ilkesiyle reddeden kurucuyu, geç başarısız olan paketi (`failingpackage`,
  `installfailed`), B'ye güncellemeyi (oturum ve yerel veri durmalı; A'yı kurucunun mu kapattığını, kendi izlemesinden
  sonra mı çıktığını yazar, ikisi de doğrudur), B'ye sunulan eski sürümü (kendi nedeniyle reddedilir: `update.refused`, `older than the running version`, paket istenmez) ve makine kurulumunun dışarıdan güncellenmesini
  (`machineclose`) dener. Güvenilen anahtarın bütün zarflarını ürünün komutu yazar
  (`yanki updates sign --thumbprint`, anahtar Windows'un deposunda, dışa aktarılamaz). Başarısız paketi değiştiren betik
  kendi sürecinde koşar ve imzadan önce biter: Windows Installer nesnelerinin tuttuğu tanıtıcıları süreç biterken Windows
  kapatır; kopya sonra başka bir süreçte salt okunur geri okunup B ile karşılaştırılır (paket kodu, eylemin satırı ve
  yeri, tabloların satır sayıları), başka bir süreçte paylaşımsız açılabilmeli, imza da ayrı bir süreçtedir (ilk koşuda aynı süreçte
  imzalanınca signtool dosyayı kullanımda buldu). Tur hangi durumda biterse bitsin sonunda paketin UpgradeCode'una ait
  kurulu kalan her ürünü ürün koduyla kaldırır ve iki makine ilkesinden kalanı siler (`clean-up:` satırları). Her durum
  `<out>/updatereal/cases.json`'a yazılır, `harness/summary.ts` işin özetine çevirir. Girdiler `updateReal`'in başında
  yazılıdır (üç MSI, iki sürüm, güvenilen açık anahtar ve anahtarın sertifika parmak izi). Bu makinede koşturulmaz;
  başarısız paketin imzasız kopyası (`makeFailingCopy`) bu makinede bir MSI üzerinde denenebilir.

## Kamera, mikrofon ve ekran paylaşımı (`media.rs`, M5)

`docs/m5-plan.md` K6 ve T14 (a), (b); dayandığı ön çalışma `docs/spike-shell-media.md`. Kararlar `media.rs`'te saf ve
birim testlidir; `webview.rs` WebView2 olaylarını okur ve uygular. İşletim tarafı: `docs/operations.md` 16.

- **Kamera ve mikrofon.** Web görünümünün `PermissionRequested`'i bir çerçevenin isteğini **sayfanın** kökeniyle bildirir
  (gözlendi), bu yüzden kabuk her çerçeveye (`ICoreWebView2_4::FrameCreated`) kendi işleyicisini koyar ve kamera ile
  mikrofonu çerçevenin kendi olayında (`ICoreWebView2Frame3`; çerçevenin bütün torunlarını da kapsar) kökene bakmadan
  reddeder ve `Handled` der: web görünümünün olayı onu hiç görmez. Web görünümünün olayına böylece yalnız ana çerçevenin
  isteği gelir: sabitlenen kökendeyse ilke açıkken sorusuz verilir (`answer: grant`), kapalıyken WebView2'nin kendi sorusuna
  bırakılır (`ask`), başka kökende reddedilir (`deny`, `reason: origin`). Bir çerçeveye işleyici konamadıysa o web görünümü
  kamera ve mikrofonu kimseye vermez (`frames-unguarded`). Hiçbir yanıt profile kaydedilmez (`SavesInProfile(false)`; her
  karar bir `permission` satırı: aygıt, düzey, yanıt, neden, köken). Profilde kalmış kamera ve mikrofon yanıtları her
  açılışta silinir ve ilk gezinme bunu bekler (en çok 2 sn; `permission.saved`, `permission.cleared`,
  `permission.clear-timeout`): kaydedilmiş bir "izin ver" varken olay hiç gelmez ve ilke de log da atlanır. İki güvence de
  kapalı başarısız olur: silme bitene dek (2 sn'yi aşarsa gezinme sürer, kamera ve mikrofon silme bitince açılır) ve silme
  başarısız olduysa ya da desteklenmiyorsa o web görünümü için kalıcı olarak (`permission.clear-failed`) kamera ve mikrofon
  reddedilir (`reason: uncleared`); `SavesInProfile(false)` kurulamazsa da (`unsaved`). Silmenin kuşağı (`CLEAR_GEN`)
  vardır: bir geri dönüş yeniden kurulumunda eski web görünümünün zamanlayıcısı ya da geç tamamlanan silmesi yenisinin
  kapısını açmaz. İlke kapalıyken WebView2'nin kendi sorusuna verilen yanıtın aynı oturumda saklanıp saklanmadığı
  doğrulanmadı: yoklamanın `ask` adımı gösterir.
- **En düşük çalışma ortamı.** Kurallar WebView2 130.0.2903.40'ı ister (`ICoreWebView2_27`, SDK 1.0.2903.40; `Frame3`,
  `Profile4`, `PermissionRequestedEventArgs3` daha eskidir). Eksikse açılışta `media.runtime-too-old` satırı
  (`severity: warning`, eksik arabirimler) yazılır; kamera ve mikrofon kapalı başarısız olur, ekran yakalamanın başlangıcı
  ise izlenemez (`capture.unsupported`) ve bir çerçeveninki de seçiciye ulaşır (katı kural liderin kararıdır).
- **İlke.** `AutoGrantCameraMicrophone` (REG_DWORD, `SOFTWARE\Policies\Yanki\Desktop`, önce HKLM sonra HKCU): yok ya da 1
  açık, 0 kapalı; başka sayı ya da tür yok sayılır ve `policy.media-invalid` yazılır; okunan `policy.media`. Kabuğun
  ilkeleri arasında kullanıcı kovanından da okunan tek değerdir (görevin sözü: "makine önce, sonra kullanıcı").
- **Ekran yakalama.** `ICoreWebView2_27::ScreenCaptureStarting`; `OriginalSourceFrameInfo` isteyen çerçevenin kendi türünü
  ve kökenini verir. Sabitlenen kökenin ana çerçevesi dışındaki her istek seçiciden önce iptal edilir (sayfa
  `NotAllowedError` görür); ana çerçeveninki WebView2'nin kendi seçicisine geçer. `capture.starting` satırı.
- **Sınama derlemesi.** `--test-media-policy <n>` (ilke değeri, bellekteki kayıt defterinde), `--test-media-saved-allow`
  (eski bir sürümün kaydı: açılışta silmek yerine yapılandırılan kökene kamera ve mikrofon "izin ver" yazılır),
  `--test-capture-picker` (ana çerçevenin yakalaması seçiciye geçer; **yoksa** sınama derlemesi kararı yazar ve olayda
  durdurur, `held: true`: bu makinede seçici hiç açılmaz), `--test-title <ad>`, `--test-real-toast`, `--test-ring <çağrı>` /
  `--test-ring-end <çağrı>` (zil anahtarları: aşağıda "Arama"). `--test-browser-arg`
  `--ad` ya da `--ad=değer` alır; değerde boşluk varsa kabuk onu tırnaklar (`--ad="a b"`, sondaki ters bölüler ikilenir),
  tırnak ya da denetim karakteri taşıyan değer ve `--use-fake-ui-for-media-stream` (izin işleyicisini atlar) verilmez
  (`test.browser-arg-refused`). İlk başlatmanın `--test-bounds`'u artık uygulanır (pencere kurulur kurulmaz, hiçbir
  gösterimden önce; önceden yalnız ikinci başlatmanınki okunuyordu ve bir ön çalışma koşusunda pencere ekranda göründü).
  `--test-offscreen-only`: pencereyi bir monitörle kesişen ya da bir monitöre büyütülecek her gösterim reddedilir
  (`window.show-refused`).
- **Düzenek.** `harness/lib.ts` kendi masaüstü olmayan makinede (`DESKTOP_REAL_FOCUS=1` ya da GitHub'ın barındırdığı koşucu
  değilse) her kabuğa `--test-offscreen-only` verir, ilk başlatmada `--test-bounds` taşımayan görünür bir başlatmayı ve
  `--use-fake-ui-for-media-stream` geçen her başlatmayı başlatmadan reddeder, `window.show-refused` satırında koşuyu durdurur.
  `basics`'in ikinci yarısı eski yerinde görünür bir pencere açtığı için `basics` yalnız düzeneğin kendi masaüstünde koşar
  ve başka yerde `focus` gibi sonucuna not düşerek atlanır (liderin `m5-shell-media`'dan sonraki kararı; `m5-shell-call`).
- **Senaryolar** (`harness/media.ts`, düğümsüz: iki loopback kökeni `harness/probe/servers.ts`, sayfa `probe/page.ts`; gizli,
  sessiz, yalnız sahte aygıt; çalışma klasörleri `DESKTOP_OUT`'un hemen altında `mg`, `ms`, `mf`, `mc`):
  `media-grant` (ana çerçeveye sorusuz, kaydedilmeden; aynı profille ilke kapalı ikinci açılışta işleyiciye yeniden sorulur
  ve soruya bırakır), `media-saved` (eski sürümün kaydı varken kamera işleyicisiz verilir; sonraki açılış kaydı ilk gezinmeden
  önce siler ve işleyici yeniden sorulur), `media-frames` (aynı kökenden çerçeve, başka kökenden çerçeve, aynı kökenden
  çerçevenin içindeki başka kökenden çerçeve: üçü de çerçeve olayında reddedilir ve web görünümünün işleyicisine ulaşmaz;
  yönlendirmeyle varılan başka kökenin sayfası kökenden reddedilir), `media-capture` (iki çerçeveden iptal, ana çerçeveden
  seçicinin başlangıcına kadar). Bir koşu: `node harness/main.ts media-grant
media-saved media-frames media-capture` (düğüm başlatılmaz, ~20 sn).
- **CI yoklaması** (`harness/probe/media-probe.ts`, `uia.ps1`, `.github/workflows/desktop-media-probe.yml`): elle başlatılır,
  her adımı başarısız olabilir, iş yeşil biter, hiçbir şey yüklemez, sır okumaz; iki betik GitHub'ın barındırdığı koşucu
  dışında hiçbir şey yapmaz. `facts`, `ring` (üç kayıtla gerçek zil, "Probe Answer"a UI Automation ile basış, basışın
  çalışan sürece bağımsız değişkenleriyle ulaşıp ulaşmadığı, pencerenin ön planı alıp almadığı, geri çekme; sonra ikinci
  bir zilde "Probe Decline"a basış, `decline-reached-shell`), `picker` (seçicinin sekmeleri, girdileri, ses seçeneği;
  kabuğun kendi penceresi seçilip paylaşılır; aynısı `--auto-select-desktop-capture-source` ile kişisiz), `ask` (ilke
  kapalı: WebView2'nin kendi sorusuna "Allow" basılır, kamera yeniden istenir; `ask.answer-kept-for-session` yanıtın
  oturum boyunca saklanıp saklanmadığını söyler). 2026-12-14 koşusunda seçici ve WebView2'nin sorusu bulunamadı: arama
  yalnız kabuğun kendi üst düzey penceresine, UI Automation'ın denetim görünümünde ve üç denetim türüne bakıyordu.
  `m5-shell-scenarios` aramayı genişletti (bu makinede seçici açılmadığı için yalnız kod ve sözdizimi okuması; betik
  koşucu dışında hiçbir şey yapmaz): kabuğun ve altındaki WebView2 süreçlerinin bütün üst düzey pencereleri (seçici ve soru
  WebView2'nin tarayıcı sürecinin, kabuğun penceresine bağlı pencereleridir), ham görünüm, ince bir ilk okumadan sonra yeniden
  okuma (Chromium ağacını ilk istekte kurar), girdi ve anahtarın türe ek olarak desene göre eşleşmesi (seçilebilir öğe,
  `Toggle` deseni olan her öğe), seçme ve basmanın desenden yapılması; ne bulursa bulsun gördüğü ağacı sınırlı olarak
  `PROBE picker-node` satırlarıyla yazar (ad, tür, sınıf, kimlik, desenler), "Allow" bulunamazsa da `press-node` satırlarıyla.
  Seçme ve basma yalnız seçicinin penceresinde yapılır: pencere gelmezse kabuğun kendi penceresi (sayfanın ağacı) yalnız
  yazılır (`picker-shell-node`), hiçbir öğesi seçilmez; girdi seçildikten sonra ağaç yeniden okunur ve "Paylaş" o okumada
  aranır (Chromium seçimden sonra düğümü yeniden kurabilir).

## Arama (`ring.rs`, M5)

`docs/m5-plan.md` K7, K8, T14 (a), (c), (d), (e); ön çalışma `docs/spike-shell-media.md` 6 ve 7. İşletim tarafı:
`docs/operations.md` 16, "Gelen arama".

- **Kim çalar.** Sayfa her zil için bir kez `desktop_ring` der; kabuk o anda bir kez karar verir ve yanıtında söyler.
  Pencere önde ve etkinse (`presence.rs`'in kararı, zilin başında yeniden bakılarak) **sayfa** çalar (gelen arama kutusu ve
  sesi). Değilse kabuk Windows'un gelen arama bildirimini kurar: önce `ToastNotifier.Setting` (kişi, uygulamanın ayarı ya da ilke
  bildirimleri kapattıysa kurulmaz), sonra `Show`; ikisinden biri olmazsa yine **sayfa** çalar (`reason`:
  `disabled-for-user` gibi ya da `failed`; CI koşucusunda `Show` `0x8000ffff` ile düşüyor). Kurulduysa **kabuk** çalar:
  `scenario="incomingCall"`, sayfanın metinleri (iki satır, iki düğme), Windows'un döngülü arama sesi, ikisi de ön plan
  etkinleştirmesi olan Yanıtla ve Reddet; etiket çağrının kimliği, grup `calls`, sona erme zilin kalan süresi artı 5 sn
  (kabuk ölse de Windows bildirimi kaldırır). Karar zil boyunca değişmez, ikisi birlikte çalmaz; aynı çağrı için ikinci
  `desktop_ring` ikinci bildirim kurmaz ve o an kimin çaldığını yanıtlar (`repeat`): kabuğun bildirimi hâlâ çalıyorsa
  `shell`, gösterilmediyse, kapatıldıysa ya da basıldıysa `page` (sayfaya hangisi olduğu olayla söylenmişti); böylece
  tekrar hiçbir zaman sessizliğin üstüne `shell` demez. Bildirimdeki her metin sayfanındır, kabuk kendi
  metnini eklemez ve hiçbirini loga yazmaz (`ring.decided`: çağrı kimliği, karar, neden, `video`, kalan süre).
- **Basış.** Yanıtla ve bildirimin gövdesi kişinin eylemidir: pencere `ShowCause::PersonAct` ile gösterilir ve sayfaya
  `answer` / `open` denir; Reddet yalnız sayfaya söylenir, pencereye dokunulmaz. Kabuk zil için ön planı hiç istemez.
  Basış süreç içi `ToastNotification.Activated`'la gelir (T14 c belgeden; kuruluma etkinleştirici eklenmedi). Gelmediği
  görülürse eklenecek yer tektir: `seams::DesktopRinger` (bildirim aynı kalır) ve kurulum paketi (`ToastActivatorCLSID` ile
  `LocalServer32` COM kaydı); kabukta ayrıca o COM sınıfını kaydedip basışı aynı `ring::ToastEvent::Activated`'a veren küçük
  bir sınıf gerekir.
- **Sayfaya söylenenler** (`desktop://call`): `dismissed` (`user`, `timeout`, `hidden`, `other`; bildirim gitti, arama
  çalıyor olabilir: sayfa karar verir), `not-shown` (`ToastNotification.Failed`: sayfa o andan sonra kendisi çalar),
  `leave` (aşağıda). Zilin süresi sayfanın ve sunucunundur; kabuk zili zamanlamaz.
- **Geri çekme ve iki arama.** Sayfa zili `desktop_ring_end` ile bitirir (yanıtlandı, başka yerde yanıtlandı, iptal, süre
  doldu): zil önce unutulur, sonra bildirimi `History.RemoveGroupedTagWithId` ile kaldırılır; artık çalmayan (kapatılmış
  ya da basılmış, bildirim merkezinde düğmeleriyle duruyor olabilen) bildirim de. Her zil çağrı kimliği ve bir
  sıra numarasıyla tutulur; bildirimin olayları ikisini de taşır ve yalnız kendi zilleri güncelse sayfaya ulaşır: geri
  çekilmiş bir bildirimin geç olayı (`ring.event-stale`) ve aynı çağrının önceki zilininki kimseye gitmez; bir çağrının
  bitişi ötekinin bildirimine dokunmaz (K8'in sessiz ikinci araması zaten zil istemez). Yeni bir belge (yeniden yükleme)
  ve her çıkış bütün zilleri geri çeker.
- **Arama ve çıkış (K7).** Sayfa cihazın içinde olduğu aramayı `desktop_set_in_call` ile söyler (ve aynı zamanda "elimde
  iş var" olarak: güncellemenin yeniden başlatması bunu bekler, kurulu M4 kabukları da; güncelleme kuralları değişmedi).
  Aramadayken tepsinin "Çık"ı bir kez sorar ("Aramadasınız; ayrılıp çıkılsın mı?", Windows'un dilinde), soru kendi iş
  parçacığında sorulur, açıkken ikinci "Çık" yeniden sormaz, yalnız "evet"te çıkılır. `--quit`, güncelleyicinin yeniden
  başlatması, oturumun bitişi ve kurulumun kapatma isteği soramaz: sayfaya önce `leave` (`quit` ya da `session-end`;
  kurulumun sorusunda hemen, oturum kapatmada bitişte, çünkü başka bir program onu iptal edebilir) denir, sonra bugünkü an
  (`LEAVE_GRACE_MS`) tanınır. Windows'un oturum kapatması geciktirilmez.
- **Sınama derlemesi.** Zil kaydedilir (`seam.ring`: etiket, grup, düğme sayısı, `expiresInMs`; XML yalnız sınama logunda);
  ikinci başlatma Windows'un yerine geçer: `--test-toast-activate "call=<id>&action=answer|decline|open"`,
  `--test-toast-dismiss <id>:user|timeout|hidden`, `--test-toast-not-shown <id>`; `--test-toast-fail` her kurmayı düşürür
  (`seam.ring-failed`); `--test-quit-answer yes|no` tepsinin sorusunun kaydedilen yanıtı (ilk ya da ikinci başlatma;
  `seam.prompt { question: "quit-in-call" }`). CI yoklaması için `--test-real-toast` ile gerçek bildirim ve `--test-ring <id>`
  / `--test-ring-end <id>` (sayfasız; ürünün zil yolu, yoklamanın sabit İngilizce metinleri: "Probe Answer", "Probe
  Decline"). Ürün ikilisinde bunların hiçbiri yoktur.
- **Senaryolar** (`harness/ring.ts`, düğümsüz, medya senaryolarının iki kökeni; çalışma klasörleri `rg`, `rf`, `rr`, `q1`–`q4`,
  `ru`): `ring` (gizli pencerede kabuk çalar, bildirimde sayfanın metinleri, iki düğme ve çağrının kimliği; Yanıtla
  pencereyi kişinin eylemi olarak gösterir ve sayfa duyar; Reddet pencereye dokunmaz; başka yerde yanıtlanan geri çekilir ve
  geç olayı kimseye gitmez; iki arama ayrı; `timeout` ve `not-shown` sayfaya söylenir; tekrar o an kimin çaldığını söyler; hatalı istek
  reddedilir; arayanın adı hiçbir log satırında yok), `ring-fail` (bildirim kurulamaz: sayfa çalar), `ring-front` (pencere
  önde ve etkin: sayfa çalar, bildirim yok; ekranda pencere ister, yalnız düzeneğin kendi masaüstünde, başka yerde not
  düşerek atlanır), `quit-call` (aramadayken tepsinin sorusu, iki yanıt; `--quit` ve oturumun bitişi sorusuz, sayfanın
  "ayrıl" isteği süreç bitmeden kökene ulaşır; aramasız soru yok), `ring-update` (arama "elimde iş var" olarak bildirilince
  güncellemenin devri arama bitene kadar bekler).

### Kişinin ekranında beş dakika (gerçek bildirim)

CI koşucusunda bildirim hiç kurulamadı; gerçek bildirimi ve düğmelerini bir kişi görür (laboratuvarın istemcisinde
etkileşimli oturumda ya da pilotta). Gereken: Başlat menüsünden kurulu Yankı (kısayol uygulama kimliğini taşır), aynı
sunucuda oturum açmış ikinci bir cihaz (tarayıcı yeterli), iki kullanıcı arasında birebir konuşma.

1. Yankı'yı açın, pencereyi simge durumuna küçültün. İkinci cihazdan arayın: sağ altta Yanıtla ve Reddet düğmeli gelen arama
   bildirimi çıkar ve çalar; pencere öne gelmez, sayfa ayrıca çalmaz.
2. **Yanıtla**'ya basın: pencere açılır, arama bağlanır. Kapatın.
3. Pencere tepsideyken yeniden arayın, **Reddet**'e basın: bildirim kalkar, pencere açılmaz, arayan reddedildiğini görür.
4. Aranan kullanıcı aynı hesapla bir tarayıcı sekmesi de açsın; yeniden arayın ve aramayı o sekmeden yanıtlayın: masaüstündeki
   bildirim ve sesi bir iki saniyede kalkar.
5. Pencere önde ve etkinken arayın: Windows bildirimi çıkmaz, gelen arama kutusu sayfada çalar.
6. Windows'ta "Rahatsız etmeyin"i açın (Ayarlar > Sistem > Bildirimler) ve pencere küçültülmüşken arayın: "Aramalar ve
   anımsatıcılar" seçiliyse bildirim yine çıkmalı, değilse yalnız bildirim merkezine düşmeli. Ne olduğunu yazın, sonra
   ayarı eski haline getirin.
7. Arama sürerken pencereyi simge durumuna küçültün, 10 saniye bekleyin, geri getirin: arama sürer, ses kesilmez, görüntü
   hemen gelir. Küçükken sayfa gizlidir: `shell.jsonl`'de `webview.visible` `false`, geri gelince `true`.
8. Arama sürerken pencereyi simge durumuna küçültün, sonra geri getirmeden kapatın (görev çubuğundaki simgede sağ tık,
   "Pencereyi kapat"): pencere tepsiye gider, arama sürer, sayfa yine gizlidir (`webview.visible` `false`); tepsiden
   açınca görüntü hemen gelir. 3. adımda da (pencere tepside) sayfa zilden önce gizli olmalıdır.
9. Arama sürerken tepsiden "Çık": "Aramadasınız; ayrılıp çıkılsın mı?" bir kez sorulur; "Hayır"da hiçbir şey olmaz, "Evet"te
   uygulama aramadan ayrılıp kapanır. `shell.jsonl`'de `process.quit`'ten sonra `process.exit` görünmeli, kabuğun sert
   durdurması `process.exit-forced` değil (laboratuvarda, ekranında kimse olmayan oturumda, süreç 5,3 sn sonra zorla
   bitti).

Her adımda görüleni ve `%LOCALAPPDATA%\Yanki\Desktop\logs\shell.jsonl`'deki `ring.*`, `presence`, `webview.visible` ve
`process.*` satırlarını not edin (satırlarda kişi adı yoktur). Pencere öndeyken sayfanın kendi zili 5. adımdadır.

İlk açılışta, düğüm `AuthServerAllowlist`'te değilse, Windows bir kimlik penceresi açabilir (sayfa önce sessiz Windows girişini
dener): "İptal", sonra form.

**Kurulu uygulama yerine sınama derlemesiyle** (`test-run`; kopyalanıp çalıştırılır) adımlar şöyle değişir:

- Gerçek bildirim yalnız `--test-real-toast` ile istenir (yoksa kaydedilir) ve kişinin Başlat menüsünde `Yanki.Desktop` kimlikli
  bir kısayol ister. Kurulamazsa log `ring.failed` der ve sayfa çalar (ekransız oturumda `0x803e0105`).
- 9. adımın sorusu **gösterilmez**: yanıtı kaydedilmiştir ve verilmezse "hayır"dır, yani arama sürerken "Çık" hiçbir şey yapmaz.
     `--test-real-toast` ile başlatmada verilen `--test-quit-answer` okunmaz; yanıt çalışan kabuğa ikinci bir başlatmayla verilir
     (`--test-quit-answer yes`). O zaman "Çık" sormadan ayrılıp kapatır ve yalnız çıkışın kendisi görülür.
- Mesaj bildirimleri, dış bağlantılar ve ekran paylaşımının seçicisi açılmaz (kaydedilir).
- Log, `--test-data-dir`'in altındaki `logs\shell.jsonl`'dedir ve adresleri de taşır.

## Gerçek arama (`harness/call.ts`, M5)

`docs/m5-plan.md` K6, K7, T14, T18, P26, P40; `m5-shell-scenarios`. Kabuk gerçek bir aramanın bir yanıdır: düğümde gerçek
medya vardır (`harness/callrig.ts`: web akış düzeneğinin `rig/media.ts`'i, düz Node'dan; sabitlenen sürümde resmî
`livekit-server.exe` koşunun düz alt süreci olarak, bütün dinleyicileri 127.0.0.1'de, sayfalara verdiği tek
ICE sunucusu loopback'te (başkasını `people.ts`'in `guard`'ı düşürür), ikilinin yolu `YANKIE2E_LIVEKIT`'ten ve
yanındaki özetle her başlangıçtan önce doğrulanır; anahtar ve giz koşu için üretilir ve yalnız koşunun klasöründe durur).
Kabuk doğrudan medya düğümüne bakar (`PublicUrl`'i kendi loopback kökenidir; düğümün verdiği sinyal adresi o kökende olduğu
için başka kökenli bir "ön" olmaz). Öteki kişi kurulu Edge'dedir (başsız, web akışlarının medya tarayıcısının anahtarları:
sahte kamera ve mikrofon, sessiz, loopback adayları). Kabuğa da aynı sahte aygıtlar, sessizlik ve
`--allow-loopback-in-peer-connection` verilir; kamera ve mikrofonu kabuğun kendi işleyicisi verir (sahte soru anahtarı yok).

**Windows ile oturum açma kapalı.** Kabuğun ilk sayfası giriş sayfasıdır ve o sayfa sessiz Windows girişi dener. Medya
düğümü bunu açık bırakıyordu (web akışlarının tarayıcıları çerezlerini ilk sayfadan önce taşır, giriş sayfasını hiç
görmez): ilk koşularda kabuğun WebView2'si Negotiate sorusu aldı ve Windows'un kimlik bilgisi penceresi kabuğun
penceresine bağlı olarak açıldı (pencere devre dışı kaldı, `WM_CLOSE` geri çevrildi). Düzenek artık medya düğümünün veri
klasörüne `appsettings.Local.json` yazar (`Yanki:Identity:Negotiate:Enabled=false`; düğüm `--data-dir`'den bunu okur) ve
hiçbir kabuk başlamadan önce düğümün `POST /api/v1/auth/negotiate`'e `WWW-Authenticate` döndürmediğine bakar (önce 401
`Negotiate`, şimdi 404). Bu, düzeneğin sahibi olduğu klasöre yazan bir geçici çözümdür: anahtarın web düzeneğinin
`rig/media.ts`'inde medya düğümünün ayarlarına eklenmesi (oturum açmadan gelen kişinin akışları da o düğümdedir) o dosyanın
sahibinin ya da liderin işidir; eklenince buradaki yazma kalkar, 404 denetimi kalır. Her senaryo kabuğun penceresinin üstünde başka bir sürecin penceresi (WebView2'nin ya da
Windows'un bir sorusu) olmadığını da denetler.

**Medya yalnız sayfanın kendisinden okunur:** uzak kutunun kendi `<video>`'su (gösterilen kare ve boyutu,
`getVideoPlaybackQuality`) ve sayfanın eş bağlantılarının istatistikleri (çözülen kare, alınan ses paketi, gizleme dışı çözülen
ses örneği), uygulamanın betiğinden önce her belgeye konan bir kaydedicinin (`MEDIA_STATS`) okuduğu. Hiçbir adım bir öğenin
var olmasıyla geçmez. Pencere ekranda hiç görünmez: gizli başlar, yalnız bütün monitörlerin dışında ve etkinleştirmeden
gösterilir; zilin bildirimi kaydedilir, Windows'un basışı ikinci başlatmadır (`--test-toast-activate`); tepsinin sorusunun
yanıtı kaydedilmiştir. Girdi üretilmez (sayfalar yalnız DevTools'tan sürülür), ses hoparlöre gitmez, ekran yakalanmaz.

**Playwright ve tepsi.** Playwright bağlandığı sayfanın odağını taklit eder ve bağlıyken sayfa pencere tepsiye gidince de
`visible` kalır (görüldü). Bu yüzden pencere tepsideyken Playwright ayrılır, sayfa taklit yapmayan kendi DevTools
bağlantımızla okunur (`observer.ts`; o arada yakalanmamış sayfa hatası senaryoyu düşürür) ve pencere döndükten sonra yeniden
bağlanır.

| Senaryo       | Gösterdiği                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| ------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `call-real`   | Pencere tepsideyken (sayfa `hidden`) Edge arar: kabuk çalar (`ring.decided` `shell`, bildirim kaydedilir, iki düğme; arayanın adı yalnız kaydedilen bildirimin XML'inde), Yanıtla basışı kişinin eylemidir (gösterim burada bastırılır, pencere ekran dışında gösterilir); iki yan ötekinin görüntüsünü gösterir ve sesini çözer, süre sayar, kabuk kapatır, ikisi de bitişi ve kartı görür, sunucu aramayı "tamamlandı" tutar, LiveKit odayı bırakır. Sonra kabuk arar, Edge sayfasından yanıtlar, Edge kapatır; arayan kabuk zil bildirimi kurmaz. Kamera ve mikrofon kabuğun işleyicisince düğümün kökenine verilmiştir, hiç reddedilmez |
| `call-tray`   | Arama sürerken pencere önce simge durumuna küçültülür (test yapısının kendi dikişi, `--test-presence minimize`, sonra `restore`: etkinleştirmeden `ShowWindow`, pencere ekranların dışında; `CALL_MINIMISED_SECONDS`, varsayılan 15), sonra tepsiye gider (`CALL_TRAY_SECONDS`, varsayılan 30). İkisinde de her beş saniyede Edge kabuğun görüntüsünü gösterir ve sesini çözer, kabuk ötekinin sesini çözer, bağlantılar açık, sayfa `hidden` kalır, süre sayar; pencere dönünce resim hemen gelir (sınır 5 sn) ve sayfa yeniden `visible` olur                                                                                             |
| `call-quit`   | Arama sürerken tepsinin "Çık"ı bir kez sorar, "evet"te sayfaya önce "ayrıl" denir, sayfanın `leave` isteği süreç bitmeden çıkar ve başarıyla (2xx) yanıtlanır, sunucu aramayı süreç bitmeden bitirir (kabuğun koltuğu `LEFT`, arama `COMPLETED`: kayıp değil, ayrılmış), Edge bitişi 10 sn içinde görür. Medyanın gitmesi tek başına koltuğu bitirmezdi (P48: koltuk 45 sn bekler, Edge bitişi ancak sonra görürdü)                                                                                                                                                                                                                         |
| `call-update` | Medya düğümünde yayımlanan sürüm (bellekte üretilmiş anahtar) arama sürerken bulunur: sayfanın kendisi aramayı "elimde iş var" diye bildirmiştir (düzenek hiçbir şey koymaz), güncelleme bekler (`update.postponed`), medya iki yönde sürer; arama bitince sayfa söyler, bekleme biter ve paket kurucuya devredilir                                                                                                                                                                                                                                                                                                                         |
| `call-second` | Arama sürerken ikinci başlatma ve konuşmaya bağlantıyla ikinci başlatma çalışan kabuğa ulaşır: yeni belge yok, yeni medya bağlantısı yok, koltuk yerinde, medya sürer (bağlantı uygulama içinde gezinmedir ve arama penceresini şeridine küçültür: tasarım). Sayfanın yeniden yüklenmesinde koltuk kalır ve sayfa aramaya kendiliğinden döner (aşağıda)                                                                                                                                                                                                                                                                                     |
| `call-front`  | Yalnız koşucuda (pencere gerçekten ekranda ve önde; burada tek satırla atlanır, hiçbir şey başlatmaz): Edge arar, kabukta zil sayfanındır (`ring.decided` `page`, `active`, bildirim kaydı yok), kişi WebView2'deki sayfanın zil kutusunda Yanıtla'ya basar, iki yan kamerasını açar ve ötekini iki yönde çözer, kabuk kapatır. Yalnız CI adımında koşar (`m5-ci-media`); koşucuda ilk kez 2026-12-20'de geçti (11 sn)                                                                                                                                                                                                                      |

**Kabuk sayfayı ne zaman yeniden yükler?** Arama sürerken hiçbir zaman, kendiliğinden (kod okuması, `webview.rs`, `ui.rs`,
`bridge.rs`): gezinme yalnız açılışta, ulaşılamayan adresin yeniden denemesinde (ana belge yüklenemediyse), proxy
çözümleyicisinden geri çekilmede (açılışta, sayfa kullanılmadan), tepsinin "Adresi değiştir"inde (kişinin eylemi; kurulum
sayfasına gider) ve sayfa dinlemiyorken ya da sabitlenen kökende değilken açılan bir bağlantıda olur. Sayfa hazırken bağlantı
ve bildirim basışı sayfaya olayla gider. Sayfanın süreci çökerse (`webview.process-failed`) kabuk sayfayı yeniden yükler
(`m5-shell-crash-reload`'dan beri; aşağıda "Sayfa süreci çökerse").
WebView2 tarayıcı kısayollarını açık bırakır, yani kişinin F5'i sayfayı yeniler: `call-second` bunu DevTools'un
yeniden yüklemesiyle sınar. Yeniden yükleme bir medya ayrılışıdır ve ayrılış değildir (`docs/m5-plan.md` P48, P52 a): önce
koltuk kalır (yüklemeden sonra 10 sn boyunca arama sunucuda sürer, kabuğun koltuğu `LEFT` olmaz, Edge aramada kalır), sonra
yüklenen sayfa koltuğunu kendiliğinden geri alır (katılım isteği, pencere aramada), mikrofonu sayfa giderkenki gibi açık ve
kamerası kapalıdır; medya iki yönde akar, sonra Edge kapatır. Koltuk geri alınmaz da 45 sn'lik süre dolarsa adım düşer.

Ölçülen (tanı amaçlı; geliştirme makinesi, başka paketlerin koşularıyla paylaşılan, işlemci maskesi yok, LiveKit 1.14.0,
WebView2 158, Edge 158): tepside kabuğun gönderdiği görüntü Edge'de saniyede 20 kare çözülür ve gösterilir, ses iki yönde
saniyede 50 paket, gizleme payı 0; kabuğun aldığı görüntü ~10 sn sonra 0 kareye iner (LiveKit'in uyarlanır akışı görünmeyen
kutunun aboneliğini durdurur, Edge de o katmanı kodlamayı bırakır; T14 f bunu kabul eder); pencere dönünce resim 1,4 sn'de
gelir. Tepsiden "Çık": sorudan çıkışa ~410 ms, sayfanın `leave` isteği çıkıştan ~310 ms önce, sunucunun bitişi çıkıştan ~330
ms önce, Edge bitişi sorudan ~550 ms sonra görür. Güncelleme aramayı ~11 sn bekledi ve arama bitince ~0,8 sn'de devredildi.

**CI (`m5-ci-media`).** Masaüstü iş akışının "The shell in a real call" adımı ikiliyi web düzeneğinin kendi betiğiyle
alır (`clients/apps/web/e2e/rig/fetch-livekit.ps1`: resmî sürüm sayfası, arşivin SHA-256'sı sürümün `checksums.txt`'si ve
`deploy/livekit/Get-LiveKit.ps1`'in sabitiyle hiçbir şey açılmadan önce denetlenir; başka hiçbir şey indirilmez, önbellek
yok), `YANKIE2E_LIVEKIT`'i ona çevirir ve yedi senaryoyu koşar. Çıkış klasörü kendinindir (`desktop-call-scenarios`):
senaryoların yüklemesine girmez, adımın hiçbir şeyi yüklenmez; özeti ayrı bir adımda iş sayfasına yazılır. Medya
düzeneği logda ikilinin yolunu ve özetini, sürüm satırını, LiveKit'in dinlediği kapıları ve medya düğümünün anahtarını hangi
yolun koyduğunu yazar (koşucu yükseltilmiş yöneticidir: ürünün kendi `yanki media-node set-key` komutu; bu makinede sınama
düğümünün fiili). Bir senaryo düşerse adım, düzeneğin koşu bitince `YANKIE2E_MEDIA_TAIL` klasörüne bıraktığı LiveKit ve
medya düğümü loglarının süzülmüş son satırlarını basar (web akışlarının README'si, "CI'da"). **Adım 2026-12-21'den beri
sayılır** (koşucuda art arda üç yeşil koşudan sonra): bir hata işi kırmızıya çevirir. Ondan önce `call-real` bir kez düşmüştü
(aramanın kartı bir dakikada görünmedi); o zamandan beri yinelenmedi ve bir hata artık sayfanın, gerçek zamanlı çerçevelerinin
ve sunucunun tuttuğunu döker. Bildirim koşucuda gösterilemez (yoklama, 2026-12-14): zil senaryoları kabuğun kayıtlı bildirim dikişini
kullanmayı sürdürür. Değişken yerel koşuda yoksa düzenek gerçek arama senaryolarını tek satırla atlar ve sonuçlarına
`skipped` yazar. **Kabukta ekran paylaşımının M5'te otomatik bir sınaması yoktur** (P54): paylaşım WebView2'nin kendi
seçicisinden geçer, bu makinede seçici hiç açılmaz ve seçiciyi dürüstçe süren bir senaryo yazılmadı. Kabuktan ekran
paylaşımını laboratuvar gününde bir kişi (`m5-lab`) ve pilotta kullanıcılar sınar; elle başlatılan yoklama iş akışı
(`desktop-media-probe.yml`, yukarıda "CI yoklaması") seçicinin listesini okur. **Sayfanın
kendi zili** de burada sınanamaz (pencere hiç önde olmadığı için T14 a zili hep kabuğa verir; `call-real`'de kabuğun kişisi
bildirimin dikişiyle yanıtlar, ikinci yönde kabuk arayandır): `call-front` bunu koşucuda yapar (adımın senaryo
listesindedir; yazıldı, burada hiç koşmadı).

**Bir koşu öldürülürse** `harness/watchdog.ts` (koşunun başında ayrık başlatılır, koşu kendisi bitince durdurulur): koşunun
çıkış klasörünü komut satırında taşıyan kabuklara `--quit`, bitmeyenlere sonlandırma, aynı klasörü taşıyan Edge ve WebView2
süreçlerine sonlandırma, sonra web düzeneğinin sahibi ölmüş bütün koşularının (düğüm, LiveKit, LocalDB örneği, klasör)
temizliği. Kabuk ve Edge Node'un ayrık olmayan alt süreçleridir ve Node ölünce Windows'ça zaten sonlandırılır (libuv'nin iş
nesnesi; bu yüzden öldürülen bir koşunun kabuğu tepsi simgesini geride bırakabilir, fare üstünden geçince kaybolur). Web
düzeneğinin medya düğümü ve LiveKit ise `m5-e2e-meetings`'ten beri ayrık başlatılır ve öldürülen koşuyu yaşar: onları
yalnız gözcünün süpürmesi durdurur (`run-state.ts` temizliği, `stopMedia`). Gözcü süreçleri çıkış klasörü ve ardından bir yol
ayırıcısıyla eşler (`harness/outfolder.ts`); kullanıcı profili, AppData ya da geçici klasörün kendisi (ya da üstü) gibi
genel bir `DESKTOP_OUT` ile düzenek hiç başlamaz, gözcü de böyle bir klasör için hiçbir süreci durdurmaz.

**Arama ölçümleri** (M5'in 2., 3., 5. ve 6. çıkış satırları) aynı düğümle bu düzeneğin `measure-*` senaryolarıdır:
`harness/measure-calls/README.md`.

## Sayfa süreci çökerse (`crash.rs`, M5)

`m5-shell-crash-reload`'dan (P51 d) önce kabuk WebView2'nin `ProcessFailed` olayını yalnız günlüğe yazıyordu: sayfanın süreci
ölünce pencere WebView2'nin hata sayfasında ya da boş kalıyordu, kişi uygulamayı tepsiden kapatıp açana dek; aramadaysa öteki
taraf bekliyordu. Şimdi kabuk, WebView2'nin "Handling process-related events in WebView2" sayfasındaki ayrıma göre davranır
(sayfa her türün ne zaman uygulamanın işi olduğunu söyler):

| Tür (`ProcessFailedKind`)                                                     | Sayfa ne der                                                          | Kabuk ne yapar                                                                                          |
| ----------------------------------------------------------------------------- | --------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------- |
| `RenderProcessExited` (ana çerçevenin işleyicisi)                             | İçerik hata sayfasıyla değişir; uygulama `Reload` ya da yeniden kurar | Sayfayı yeniden yükler: ölen sayfanın adresi sabitlenen kökendeyse oraya, değilse yapılandırılan adrese |
| `RenderProcessUnresponsive`                                                   | Sürdükçe yinelenir (~15 sn); eşiği uygulama seçer, `Reload` "might"   | İkinci bildirim 40 sn içinde gelirse ölü sayar ve yeniden yükler                                        |
| `BrowserProcessExited`                                                        | Bütün web görünümleri kapanır, "need to be recreated"                 | Pencereyi açılıştaki gibi yeniden kurar (aynı profil, öncekinin proxy çözümleyicisi anahtarı)           |
| Çerçeve işleyicisi, GPU, yardımcı, kum havuzu yardımcısı, eklenti, bilinmeyen | Sayfa yaşar, uygulamanın bir şey yapması gerekmez                     | Yalnız log (yardımcı süreç proxy çözümleyicisinin geri çekilmesini hâlâ besler)                         |

**Döngü koruması.** Bir dakikadaki çöküşler sayılır: birincisi hemen, ikincisi 3 sn sonra yeniden yükler, üçüncüsü durur.
Kabuk o zaman kendi "ulaşılamıyor" sayfasını `crashed` biçimiyle gösterir ("Uygulama gösterilemiyor", yalnız "Şimdi dene";
geri sayım yok, ulaşılamayan adresin yeniden denemesi durdurulur) ve kendiliğinden hiçbir şey yüklemez; kişinin düğmesi bütçeyi
yeniler ve yapılandırılan adresi yükler, uygulamanın başka bir gezinmesi (bir bağlantı) dinlenmeyi bitirir ama geçmişi
silmez. Dinlenirken kendi sayfasının işleyicisi çökerse hiçbir şey yapılmaz; WebView2'nin ana süreci çökerse (web görünümünü
ve kabuğun sayfasını o da kapatır) pencere aynı sayfayla, hâlâ `crashed` biçiminde yeniden kurulur. Çıkış başladıysa
(`presence.leaving`) yeniden yükleme ya da yeniden kurma yapılmaz. Güncelleme devredildiyse (`update::handed_over`) bekler
(`page.reload-held`, `webview.recreate-held`) ve 2 sn'de bir yeniden bakar: kurucu meşgul ya da başarısız bitip devir geri
dönerse yapılır, kurucu sürüyorsa uygulama zaten çıkar. Bekleyen bir yeniden yükleme araya giren bir gezinmeyle düşer. Proxy
çözümleyicisinin geri çekilmesi pencereyi kuruyorsa yeniden kurma yapılmaz; yeniden kurulan web görünümünün ilk gezinmesi,
öncekininki yanıt almadan gittiyse, açılıştaki gibi yeniden izlenir (`proxy-resolver.rearmed`).

**Yanıt vermeyen işleyici ölçülmedi.** Yol birim sınamasıyla (`crash.rs`) sabitlenir, bir senaryoyla değil. Chromium bu
bildirimi yalnız görünür bir sayfada ve sayfaya bir girdi gidip yanıtı gelmeyince verir, bir DevTools istemcisi bağlıyken hiç
vermez (`WebContentsImpl::ShouldIgnoreUnresponsiveRenderer`, `DevToolsAgentHost::IsDebuggerAttached`). Bu makinede sayfayı
kilitleyip ekran dışında gösterip DevTools'tan girdi göndermek 50 sn'de tek bildirim getirmedi; işletim sistemi girdisi bu
makinede gönderilmez. Kabuğun kendisi de sayfaya DevTools protokolüyle bağlanır (`Page.lifecycleEvent`, proxy izlemesi), bu
yüzden bu bildirimin üründe hiç gelmeyebileceği açık bir sorudur; o durumda donan sayfayı kabuk görmez.

**Ölen sayfayla giden.** Süreç gidince kabuk sayfanın söylediklerini unutur, yeni bir belgede olduğu gibi: zilleri ve
araması (`ring::document_gone`; tepsinin "Çık"ı artık sormaz), "elimde iş var"ı (güncelleyici ölen bir sayfa yüzünden
beklemez), merhabası. Geri gelen sayfa kendininkini söyler. Köken sabitlemesi, köprünün yetkisi (pencerenin etiketine bağlı,
yeniden kurulan pencerede de geçerli), izin işleyicisi, çerçeve korumaları ve ekran yakalama dinleyicisi geri gelen sayfa için
ilk sayfadakinin aynısıdır: yeniden kurulan web görünümü bütün işleyicilerini açılıştaki yoldan yeniden kaydeder ve profildeki
kamera ve mikrofon yanıtlarını ilk sayfadan önce yeniden siler.

**Aramadaki kişi.** Geri gelen sayfa koltuğunu kendiliğinden geri almaz (P55): P52 a'nın yeniden katılması sayfanın düzenli
ayrılırken yazdığı işarete dayanır ve çöken süreç onu yazamaz (sayfa değişmedi). Ölen sayfanın medya oturumu bir medya
ayrılışıdır, ayrılış değildir (P48): medya sunucusu oturumu kapatıp bildirince koltuk işaretlenir, 45 sn içinde aynı koltuğun
yeni bir medya oturumu gelmezse sunucu koltuğu "ayrıldı" bulur. Bekleme boyunca kişi uygulamayı görür; 1:1 ve grup aramasında
konuşmanın bandını da görür ve isterse banttan aramayı yeniden alır, bağlantıyla girilen toplantıda bant yoktur ve kişi
bağlantıyı yeniden açar; 1:1 aramada öteki taraf aramada kalır ve karşısındakinin bağlantısının koptuğunu okur.
`call-crash`'in ölçtüğü (tanı amaçlı; bu makine, başka paketlerin koşularıyla paylaşılan, LiveKit 1.14.0, WebView2 ve Edge
159, art arda üç koşu; süreler çöküş olayından): **1:1 aramada** sayfa 1,0–1,4 sn sonra geri gelir (merhaba), 1,1–1,5 sn'de
konuşmanın bandı görünür: "Bu aramadasınız, başka bir cihazınızda. Burada katılırsanız arama bu cihaza taşınır" ve "Buraya
taşı" (sayfa ölen sayfanın koltuğunu başka bir cihaz sanar). Medya sunucusu ölen oturumu 20,5–22,3 sn'de kapatır
(`PEER_CONNECTION_DISCONNECTED`); Edge "bağlantısı koptu" cümlesini 20,7–22,8 sn'de okur. Kişi basmazsa koltuk "ayrıldı"
olur ve 1:1 arama iki yan için "tamamlandı" biter: sunucunun bitiş zamanı bildirimden 61,3–64,2 sn sonradır, Edge bitişi
çöküşten 84,0–85,1 sn sonra görür, kabukta bandın yerine aramanın kartı gelir. **Toplantıda** (bağlantıyla girilmiş) sayfa
1,0–1,1 sn'de geri gelir, ama `/chat`'e: toplantı sayfası bağlantının sırrını okuduktan sonra adresini değiştirmiştir;
bağlantıyla girilen toplantının konuşması olmadığı için bant da yoktur, kişi toplantıya ancak bağlantıyı yeniden açarak döner.
Medya sunucusu oturumu 21,9 sn'de kapatır; koltuk bildirimden 65,8–66,2 sn sonra (çöküşten 87,7–88,1 sn) "ayrıldı" görülür,
toplantı Edge için sürer. Senaryo P48'in kuralını sınar, fazlasını değil: koltuk bildirimden 45 sn geçmeden "ayrıldı" olmaz
(1:1'de sunucunun kendi bitiş zamanıyla, toplantıda onu ilk gören yoklamayla) ve en geç bildirimden 127 sn sonra olur (45 sn,
mutabakatın iki geçiş arasındaki 30 sn'si ve 2 sn'lik yoklaması, iki geçişin 25'er sn'lik bütçesi: yüklü bir koşucuda doğru
kural bunu aşamaz; dar sınırı web akışı D10 sabitler); 1:1 arama sonra "tamamlandı" biter ve Edge bitişi görür, toplantı
sürer; geri gelen sayfa katılma isteği göndermez. Bildirimin zamanı LiveKit'in kendi günlüğündeki, gerekçesi
`PEER_CONNECTION_DISCONNECTED` olan "participant closing" satırından okunur (D10 gibi; başka gerekçeli bir kapanış satırı
daha erken bir başlangıç verip alt sınırı gevşeteceği için atlanır). P51 d bu paketin P48'inkinden sonra başlamasını "arama da geri gelsin" diye istemişti; lider bunu
P55 ile karara bağladı: M5'te çöken sayfa aramaya kendiliğinden dönmez, kişi banttan ya da bağlantıdan döner (kabuk ölen
sayfanın arama kimliğini bilir, ama onu geri gelen sayfaya vermez; bunu vermek köprüyü ve sayfayı değiştirir). "Yanıt
vermeyen işleyici" sorusu da M5'te kovalanmaz (P56). Sayfanın kendisi bu pakette değişmedi.

| Senaryo        | Gösterdiği                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| -------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `crash-reload` | Düğümsüz (medya senaryolarının iki kökeni). Sayfanın işleyicisi DevTools'un `Page.crash`'iyle çöker: kabuk hemen yeniden yükler, ölen sayfanın araması ve "elimde iş var"ı unutulmuştur (yoklama), geri gelen sayfada tek sabitleme, köprü 2, ana çerçeveye kamera ve mikrofon sorusuz ve kaydedilmeden, her çerçeveye ret, ekran yakalama ana çerçeveden sürer, çerçeveden iptal. İkinci çöküş 3 sn bekler, üçüncüsü durur: kabuğun sayfası `crashed` biçiminde, 8 sn boyunca hiçbir yükleme yok; dinlenirken ana süreç sonlandırılır, pencere aynı sayfayla `crashed` biçiminde yeniden kurulur; "Şimdi dene" uygulamayı getirir. Sonra WebView2'nin ana süreci sonlandırılır (yalnız `msedgewebview2.exe`, komut satırında senaryonun kendi profil klasörü `--user-data-dir` olarak, `--type=` yok): pencere yeniden kurulur, profil yanıtları önce silinir, aynı denetimler geçer; hiçbir pencere gösterilmez |
| `call-crash`   | Gerçek medya (aşağıda): kabuğun yaptığı 1:1 aramada, sonra bağlantıyla girilen toplantıda kabuğun sayfası çöker; kabuk yeniden yükler, sayfa kendiliğinden katılmaz (P55), 1:1'de bant ya da kart görünür; koltuk medya sunucusunun bildiriminden 45 sn geçmeden "ayrıldı" olmaz ve en geç 127 sn'de olur (P48), 1:1 arama sonra "tamamlandı" biter ve Edge bitişi görür, toplantı Edge için sürer; bildirimin, koltuğun, bitişin ve Edge'in "bağlantısı koptu"sunun zamanları kaydedilir                                                                                                                                                                                                                                                                                                                                                                                                                         |

## Bilinen ve kabul edilenler

- **Dışarıya giden gezinmeler.** Kabuk, sabitlenen kökenden (ve yönlendirmeyle varılan kimlik sağlayıcısından) başka bir
  adrese gezinmeyi NavigationStarting'de iptal eder: belge hiç yüklenmez; sayfanın kendisinin başlattığı bir gezinmede
  WebView2 o tek isteği zaten göndermiş olabilir (WebView2 158'de gözlendi). Mesajdaki bağlantılar bundan etkilenmez: web
  uygulaması onları `target="_blank"` ile çizer, köprü tıklamayı gezinme başlamadan yakalar ve adresi sistem tarayıcısına
  verir (değiştirici tuşlu tıklama ve orta tuş yeni pencere isteğine döner, kabuk onu da gezinmesiz verir). `links`
  senaryosu: beş yolun hiçbirinde dış adres kabuktan istek almaz, tek kullanımlık bir bağlantı kullanılmadan ulaşır.
- **Pencere olayları.** Sabitlenen kökendeki sayfa Tauri'nin kendi pencere olaylarını da dinleyebilir (taşıma, boyut,
  odak gibi): `core:event:allow-listen` izninin olay başına kapsamı yoktur. Kabul edildi; sayfa bunlarla bir şey
  değiştiremez, yalnız görür.
- **Köken doğrulamasının yöntemi.** Kabuk `publicOrigin`'i DevTools protokolünün `Network.loadNetworkResource` yöntemiyle
  alır (WebView2'nin ağ yığını, çerezsiz, sayfa betiği olmadan). Protokolün kendi tanımı bu yöntemi deneysel işaretler.
  Yöntem yoksa ya da hata verirse kabuk kapalı kalır: köken sabitlenmez, köprü verilmez; uygulama çalışır ama yerel
  bildirim, tepsi sayacı ve sistem tarayıcısına bağlantı olmadan. Kabul edildi; her WebView2 ana sürümünde senaryolarla
  yeniden sınanır.

## Sonraki paketler için

- **`m4-desktop-msi`**: adres kurulumda `HKLM\SOFTWARE\Yanki\Desktop\ServerUrl` (makine) ya da
  `HKCU\Software\Yanki\Desktop\ServerUrl` (kullanıcı) olarak yazılır, ilke `HKLM\SOFTWARE\Policies\Yanki\Desktop` (`ServerUrl`,
  `AuthServerAllowlist`). Başlat menüsü kısayolunun uygulama kimliği `Yanki.Desktop`'tır (`seams.rs`, `AUMID`): kabuk sürecine
  bunu verir, kısayol başka kimlik taşırsa bildirim çıkmaz. `yanki://` kaydının değerleri `links.rs`'deki `registration`'dır
  (`--open-link "%1"`). Kabuk kendisi kayıt defterine yalnız oturum açılınca başlatma değerini yazar (HKCU `Run`, `Yanki`).
- **`m4-desktop-e2e`**: `harness/lib.ts` (kabuğu başlatma, ikinci başlatma, `attach`) ve `harness/servers.ts` (ön, ileri
  proxy) yeniden kullanılabilir. Playwright bağlanınca indirmeler `Browser.setDownloadBehavior default` ile kabuğa geri
  verilir (`attach` yapar). Kesinti için ileri proxy `--test-proxy-server` ve `--test-proxy-bypass <-loopback>` ile verilir, **ve** `--test-own-proxy-resolver` ile: kabuk proxy'yi WinHTTP çözümleyicisiyle çözer (`policy.rs`) ve o kipte WebView2 komut satırındaki proxy'yi hiç kullanmaz (gözlendi). Kabuğu senaryolar gibi test derlemesinden (`--features test-run`, ayrı hedef klasörü) çalıştırın; ürün ikilisi `--test-*` ile başlamaz.

## Kurulum paketi (`m4-desktop-msi`)

`deploy/desktop`: `Yanki.Desktop.wxs` (tek paket, kullanıcı ya da makine kapsamı), `Build-DesktopMsi.ps1`,
`Test-DesktopMsi.ps1`, `Sign-DesktopPackage.ps1`, `policy/` (ADMX ve iki ADML). İşletim tarafı: `docs/operations.md` bölüm 17.
Paketin yazdıkları yukarıdaki değerlerin aynısıdır: `SOFTWARE\Yanki\Desktop` altında `InstallDir` (ikilinin klasörü, sonda
`\` ile) ve `ServerUrl`, kullanıcı kapsamında `HKCU`'da, makine kapsamında `HKLM`'de (64 bit görünüm); `yanki://` için
`registration`'ın dört değeri; Başlat menüsünde `Yanki.Desktop` kimlikli "Yankı" kısayolu.

- **Güncelleyici (`m4-desktop-update`) için**: kurulum türü `InstallDir`'den okunur; kabuk kendi `current_exe()` klasörünü
  `HKCU` ve `HKLM`'deki `InstallDir` ile karşılaştırır (büyük-küçük harf duyarsız, sondaki `\` yok sayılarak); `HKCU`'daki
  eşleşirse kullanıcı kopyasıdır ve kendini günceller, `HKLM`'deki eşleşirse yalnız "yeni sürüm var" der, hiçbiri eşleşmiyorsa
  (kurulmadan çalışan ikili) güncellemez. **İki kural (liderin kararı; güncelleyici uygular)**: (1) Makinede makine kurulumu
  varsa (`HKLM\SOFTWARE\Yanki\Desktop\InstallDir` mevcut) kullanıcı kopyası kendini güncellemez, yalnız yeni sürüm olduğunu
  söyler. (2) Sonunda sürümü değişmemiş bir güncelleme denemesi, o sürüm için kullanıcı istemeden yeniden denenmez. Neden:
  iki kurulum türü aynı makinede desteklenmez (bölüm 17.1); her derlenen paketin tek bir `ProductCode`'u vardır ve Windows
  Installer bir ürünü kurulduğu bağlamda sürdürür ("Single Package Authoring"), bu yüzden yeni sürüm makineye kurulmuşken
  kullanıcının aynı paketle `msiexec /i`'si büyük olasılıkla makine ürününün bakım kipine girer: çıkış 0, kullanıcı kopyası
  eski sürümde kalır, hiçbir şey başlatılmaz (prova bunu kaydeder, aşağıda). Eski bir kullanıcı kopyası olan kişi, BT
  uygulamayı makineye kurduktan sonra Başlat menüsünde iki "Yankı" görür; kendi kopyası açılınca güncellenmez, yalnız yeni
  sürüm olduğunu söyler, ve `yanki://` bağlantıları onun kopyasını açar (`HKCU`'daki kayıt `HKLM`'dekinden önce gelir). BT
  makine kurulumundan önce, olmadıysa hemen sonra, kullanıcı kopyalarını kaldırır (bölüm 17.1 nasıl bulunacağını söyler).
  Güncelleme:
  `msiexec /i <dosya> /qn /norestart RELAUNCH=1` (dosya `.msi` uzantısıyla, `msiexec`'e tam yoluyla; yalnız kullanıcı kapsamında). Kabuk `msiexec`'i başlatır ve beş
  saniye izler. Çalışan kabuğu Windows Installer kendisi kapatır: `InstallValidate`'te Yeniden Başlatma
  Yöneticisi'yle (`MSIRMSHUTDOWN=1`; `DisableAutomaticApplicationShutdown` ilkesinin açık olduğu makinede kapatmaz ve
  güncelleme 3010 isteyebilir, `docs/operations.md` 17.5); kabuk isteği oturum sonu işleyicisinden alır, sayfaya "Çık"taki
  anı tanır, logunda `presence.session-end`, `presence.session-grace` ve `process.exit` görünür (ilk gerçek koşuda
  devirden yaklaşık 0,3 saniye sonra, o zaman sayfaya an tanınmadan). İzlemenin sonunda kurulum sürüyor ve kabuk hâlâ
  açıksa kabuk kendisi çıkar (`update.installer-running`); sonunu beklemesi gerekmez. Başarıdan sonra paket ikiliyi `--after-update` ile başlatır (bugünkü `config.rs` bilinmeyen anahtarı
  yok sayar; anlamını güncelleyici ekler). `msiexec` çıkış kodları: 0 kuruldu; 3010 kuruldu, yeniden başlatma gerekir; 1618
  başka bir kurulum sürüyor (geçici: sonra yeniden dene). **Bunların dışındaki her kod o sürüm için kalıcı başarısızlıktır**:
  güncelleyici "yeni sürüm var, BT'ye başvurun" der ve o sürümü kendiliğinden yeniden denemez. Örnekler: 1603 (daha yeni sürüm
  kurulu, WebView2 yok, başka hata), 1625 (kurulum sistem ilkesiyle yasak: kurumsal makinelerde sık görülen
  `DisableUserInstalls` ya da `DisableMSI`), 1730 ve Windows Installer'ın diğer hata kodları; 1602 kullanıcı iptal etti
  (`/qn`'de olmaz). Başarısız kurulum eski sürümü yerinde bırakır; güncelleyici hatayı kendisi gösterir: kurulum
  başlamadan dönen kodu (1618, 1625 gibi) devirden sonraki beş saniyelik izlemede görür ve kapanmaz; kabuk kapandıktan
  sonraki bir hatada paketin `LaunchAfterFailedUpdate`'i eski sürümü `--after-update` ile başlatır ve o hatayı gösterir
  (yukarıda, "Kurulum uygulamayı kapatınca"). Paket sürümü kabuğun `CARGO_PKG_VERSION`'ının aynısıdır.
- **CI**: `.github/workflows/desktop.yml`'deki `desktop` ve `desktop-install` işleri; neyi gösterip neyi göstermedikleri
  `docs/operations.md` 17.8'dedir. Derleme `pwsh ./deploy/desktop/Build-DesktopMsi.ps1` (Rust araç zinciri,
  `dotnet tool restore` ile WiX 6.0.2; uzantı yok); denetim `./deploy/desktop/Test-DesktopMsi.ps1` (`msiexec` çalıştırmaz:
  veritabanını salt okunur açar, `wix msi validate` ve `wix msi decompile -x`; çıkış kodu 0/1). Prova
  `Test-DesktopMsi.ps1 -Rehearse -AcknowledgeInstall -OlderMsiPath <daha eski paket>`: yükseltilmiş oturum, WebView2
  runtime'ı kurulu koşucu (yoksa kurulum WebView2 iletisiyle durur), temiz makine (önceden `SOFTWARE\Yanki\Desktop` yok).
  CI'da eski paket gerçekten daha eski bir ikilidir (`Set-DesktopVersion.ps1 -BelowCurrent` ile koşucunun kopyasında
  derlenen A); elle prova için `Build-DesktopMsi.ps1 -SkipCargo -RehearsalVersion 0.0.1` aynı ikiliyi düşük sürümle
  paketler. Prova, makine kopyasının yanına eski sürümün kullanıcı kopyasını kurup yeni paketle güncellemeyi dener ve ne
  olduğunu loga yazar (beklenen: makine ürününün bakım kipi, kullanıcı kopyası eski sürümde); ayrıca
  `REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=...` ile adres değişikliğini sınar. Prova ürün ikilisini gerçekten başlatır
  (yalnız atılabilir makinede). Her `msiexec` ayrıntılı log yazar (`%TEMP%\yanki-desktop-rehearsal-<adım>.log`); adımın
  beklemediği bir kodla biterse prova o logun söyleyen satırlarını basar (kullanılan dosyalar, yeniden başlatmaya
  bırakılanlar, Yeniden Başlatma Yöneticisi, numaralı hatalar, başarısız eylemler, son kod; en çok 40 satır, komut satırı
  ve Windows Installer'ın kendi yeniden başlatma anahtarları dışında hiçbir özellik değeri yok). Prova, bir `msiexec`
  başladığında paketi ya da kurulumun bir dosyasını kendisi tutmaz: veritabanı nesneleri kullanıldıkları yerde bırakılır,
  kısayol bitmiş bir alt PowerShell sürecinde okunur. Adres değişikliği adımı yine yalnız 0'ı kabul eder: atılabilir
  koşucuda bir 3010 aranacak bir nedendir ve basılan satırlar onu adlandırır (3010'un yöneticiye anlamı
  `docs/operations.md` 17.2). İmza (K3) bir sertifika adıyla: CI'da koşucuda üretilen deneme sertifikasının parmak
  iziyle (`-CertificateThumbprint`), elle `-CertificateFile <pfx> -CertificatePassword <SecureString> -AllowUntrustedRoot`
  (Windows SDK'nın `signtool`'u gerekir; çekme isteklerinde imza yoktur); denetim
  `-RequireSignature -ExpectedSigner <parmak izi>`. Paket ve `artifacts/` yalnız sürüm etiketinde yüklenir.
