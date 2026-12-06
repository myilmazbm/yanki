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
sürüm 1), `address.rs` (adres kaynakları ve sırası), `policy.rs` (tarayıcı argümanları, proxy çözümleyicisi ilkesi, T2 izin listesi), `seams.rs`
(bildirim, sistem tarayıcısı, Gezgin, evet/hayır sorusu; gerçek ve kayıtlı), `ui.rs` (tepsi, sayaç, görev çubuğu işareti,
pencere konumu), `downloads.rs`, `links.rs` (`yanki://`), `autostart.rs`, `registry.rs`, `update.rs` ve `update/` (güncelleyici, aşağıda),
`i18n.rs`, `log.rs`, `config.rs`, `shell.rs`.

## Köprü (sürüm 1)

Yalnız sabitlenen kökendeki sayfa çağırabilir (Tauri ACL'i çalışma anında tek kökene verilir; her komut kökeni yeniden
denetler): `desktop_hello`, `desktop_notify`, `desktop_clear_notifications`, `desktop_set_unread`, `desktop_open_external`,
`desktop_update_status`, `desktop_update_check`. Kabuktan sayfaya: `desktop://open { path }` ve
`desktop://update { state, currentVersion, version? }` olayları ve `yanki-desktop-ready` DOM olayı. Dosya sistemi, süreç çalıştırma, sürükle-bırak yoktur. Web tarafı:
`clients/apps/web/src/platform/desktop.ts` (ilk yükte) ve `desktopBridge.ts` (yalnız kabukta yüklenir).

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
DESKTOP_OUT=<geçici klasör> node harness/main.ts cut-desktop cut-web                        # kesinti akışı, iki yüzey
DESKTOP_OUT=<geçici klasör> node harness/main.ts network stall startup     # gözlem ve ölçüm
DESKTOP_OUT=<geçici klasör> node harness/measure.ts                         # masaüstü bütçeleri (aşağıda)
```

Tek bir senaryo ya da akış adıyla koşar (`node harness/main.ts files`). Senaryolar ve akışlar bütün bir koşudur: bu
makinede `load-running.flag` altında koşulur. Dosyası temiz bitmesi gereken akışlardan (`session`, `message`, `files`,
`reconnect`, `leaving`, `cut-desktop`, `cut-web`) birini adlandıran koşu, içindeki bütün senaryolar için düğüm olarak web
akışlarının **sınama düğümünü** (`yanki-testnode.exe`, sahte tarayıcı, payı koşunun klasöründe) alır; bunlardan hiçbirini
adlandırmayan koşu (yukarıdaki ilk satır, `setup`, `earlylink`, `samename` dahil) ürün düğümünü (`harness/rig.ts`); ikisi de `dotnet build` ile önceden derlenir (`server/tools/Yanki.TestNode`).

Bir koşu tek düğüm başlatır (web uçtan uca düzeneğinin `rig`'i: kendi LocalDB örneği, tohum, üretim ortamı ve CSP'si,
yalnız 127.0.0.1, Windows ile oturum açma kapalı). Düğümün önünde bir "ön" (`harness/servers.ts`) durur ve düğümün
`PublicUrl`'i odur: kapanabilir, bir misafir ağı sayfası döndürebilir, ilk ziyareti bir kimlik sağlayıcısına yollayabilir,
`/api/v1/ping`'i geciktirip değiştirebilir. Kabuğun test derlemesi `--test-*` anahtarlarıyla çalışır (`config.rs`): veri klasörü
`DESKTOP_OUT` altındadır, kayıt defteri bellektedir, bildirim, sistem tarayıcısı ve indirme sorusu açılmaz, loga yazılır;
pencere gizlidir (`basics`'in ikinci yarısı birkaç saniye görünür, odak almadan). Her kabuk `--quit` ile kapatılır, düğüm,
LocalDB örneği ve klasörleri silinir. Sonuç: `<DESKTOP_OUT>/results/<senaryo>.json`.

| Senaryo        | Gösterdiği                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| -------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pin`          | Ping 4 sn geciktirilince köprü o süre boyunca her komutu reddeder; sabitleme doğrulamadan sonra, kabuğun kendi ping'iyle                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `errorpage`    | Düğüm kapalıyken hata sayfası sabitlenmez, kabuğun sayfası gelir ve geri sayar; düğüm açılınca kabuk kendiliğinden yükler                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| `redirects`    | Yapılandırılan kökende 200 dönen misafir ağı sayfası ve yönlendirmeyle varılan kimlik sağlayıcısı köprü alamaz; geri dönüşte düğüm sabitlenir; sabitlemeden sonra kimlik sağlayıcısında yine ret; hiç varılmamış köken ve kabuğun kendi sayfası gezinmede reddedilir                                                                                                                                                                                                                                                                                                        |
| `spelling`     | `http://localhost:<kapı>` verilir, düğüm `127.0.0.1`'e yönlendirir, sabitlenen köken `PublicUrl`'dir                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| `publicorigin` | `publicOrigin` yoksa ya da başka bir kökense köprü yok                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `confirmretry` | Sayfa yüklendikten sonra ping iki kez 503 alırsa kabuk geri çekilmeyle yeniden dener ve kökeni sabitler                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `useraddress`  | Kullanıcının verdiği adres 404 dönerse ya da Yankı düğümü olmayan bir sayfaya çıkarsa "ulaşılamıyor" sayfası gelir; sabitlemeden sonra adres değişince sabitleme düşer, düğüme dönülünce aynı koşuda yeniden sabitlenir                                                                                                                                                                                                                                                                                                                                                     |
| `csp`          | Oturum açık uygulamada köprü çağrıları: sayfada CSP ihlali 0, düğümde rapor 0; köprü dışı komutlar reddedilir                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| `links`        | Mesajdaki bağlantı (uygulamanın çizdiği `target=_blank`; tıklama, Enter, Ctrl, Shift, orta tuş) sistem tarayıcısına bir kez verilir, dış adres kabuktan hiç istek almaz; aynı pencerede açılan bağlantı ve betiğin başlattığı gezinme iptal edilir, verilmez, en çok bir istek                                                                                                                                                                                                                                                                                              |
| `download`     | İndirme kabuğun seçtiği klasöre iner (SHA-256 aynı); `.exe` yalnız "evet"te kaydedilir; WebView2'nin indirme penceresi kapalı                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| `basics`       | Tek örnek, tepsi sayacı, pencere konumu, odak almadan gösterme (büyütülmüş kapatılan pencere de)                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `update`       | Güncelleme turu (`harness/update.ts`): bellekte üretilmiş anahtarla imzalanıp düğümde yayımlanan sürüm iki yoldan (WebView2, WinHTTP) indirilip kurucuya verilir (sahte kurucu komutu kaydeder); yeni sürümün açılışı; değiştirilmiş paket, başka imzalayan (gerçek Authenticode), eski sıra, geri çekilmiş sürüm, başka ürün ve bilinmeyen anahtar reddedilir; BT'nin kopyası indirmez; kurucu 1618 dönerse uygulama açık kalır ve paket sonra indirilmeden yeniden devredilir; 1625'te uygulama açık kalır, durum "kurulamadı", tepsi menüsünden günde bir yeniden deneme |
| `network`      | Kabuğun ping'i WebView2'nin proxy'sinden geçer; WebView2'nin düğüm dışında denediği adresler (T1 (c))                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `stall`        | Açılıştaki ~1 sn'lik beklemenin teşhisi: kabuğun WinHTTP çözümleyicisi, WebView2'nin kendi çözümleyicisi, proxy'siz                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `startup`      | Soğuk ve ılık açılış (beşer koşu), beş konuşmadan sonra süreç ağacının belleği (üç ölçü)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `setup`        | Adres yokken ilk açılış sayfası: adres verilene kadar düğüme hiçbir istek gitmez, sayfada köprü yoktur; https olmayan (loopback dışı) adres sayfanın kendi sözüyle reddedilir; düğümün adresi sabitlenir, `settings.json`'a yazılır, sonraki açılış doğrudan düğüme gider                                                                                                                                                                                                                                                                                                   |
| `earlylink`    | Köken doğrulanmadan (ping 25 sn geciktirilir) uygulama çizilir ve mesajdaki dış bağlantıya dört yoldan (tıklama, Enter, Ctrl, orta tuş) basılır: hiçbir şey açılmaz, dış adres istek almaz, pencere düğümde kalır; köken sabitlendikten sonra da geç bir devir olmaz                                                                                                                                                                                                                                                                                                        |
| `samename`     | Aynı adlı iki indirme aynı anda başlar: ikisi de biter, ikincisi boş bir adla (`ayni (1).bin`) iner, her dosya kendi baytlarını taşır; WebView2'nin indirme penceresi kapalı                                                                                                                                                                                                                                                                                                                                                                                                |

## Ürünün akışları kabukta (`harness/flows.ts`)

Web akışlarının (`clients/apps/web/e2e`) kabukta tarayıcıdan farklı davranabilecek alt kümesi, sınama derlemesinin
WebView2'sinde ve sınama düğümüne karşı; sayfa aynı olduğu yerde web akışlarının kendi adımlarıyla (`e2e/flows/chat.ts`,
`files.ts`, `text.ts`; Node'un `.js` yazılmış `.ts` içe aktarmalarını çözen kanca `harness/ts-resolve.ts`). Konuşmanın öteki
ucu kurulu Edge'de bir kişidir (`harness/people.ts`). Her sayfada web akışlarının bekçisi vardır (CSP ihlali ya da
yakalanmamış sayfa hatası akışı düşürür). Seçim akış sayısına göre değil, kabuğun farkının olduğu yere göredir:

| Akış        | Koruduğu fark                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| ----------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `session`   | Oturum çerezi ve yerel sohbet veritabanı kabuğun WebView2 profilinde durur, kabuğun kendi çıkışından (`--quit`) ve yeni süreçten sonra da: ikinci açılış giriş sayfasına değil uygulamaya gider                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `message`   | Pencere gösterilmezken gelen mesajın bildirimi tarayıcının `Notification`'ına değil köprüden kabuğun bildirim dikişine gider (etiket konuşmanın kimliği, başlık ve gövde uzunlukları); tepsi sayacı sayfanınkini izler, okununca eski değerine döner; yanıt WebView2'den çıkar ve Edge'e varır                                                                                                                                                                                                                                                                                                                                                                                           |
| `files`     | Kabuk kendi bırakma işleyicisini kapatmıştır: WebView2 dışarıdan bırakmayı alır (yoklama; kabuğun payının tek bekçisi budur, çünkü WRY kendi işleyicisi açıkken bu ayarı kapatır). Diskten bırakılan dosya sayfaya ulaşır: DevTools'un sürükleme olayı Chromium'un girdi yoluna girer, pencerenin işletim sistemi bırakma hedefinden geçmez, yani yalnız sayfanın yolunu sınar; ekleme düğmesinin seçicisi WebView2'nindir (DevTools'tan yakalanır, pencere açılmaz); görüntüleyici; indirme kabuğun seçtiği klasöre kabuğun üstünden iner (iki kez: ikincisi `not (1).txt`), WebView2'nin indirme penceresi kapalı. Yapıştırma sayfanın kendi yoludur (yapay olay), kabuğun payı yoktur |
| `reconnect` | Ağ gidince (sınama proxy'si bağlantıları gerçekten keser; kabuk kendi proxy anahtarıyla bütün trafiğini oradan geçirir) WebView2'nin bağlantıları ölür ve uygulama kendiliğinden döner: kesikken öteki kişinin yazdığı gelir, kabukta yazılan gider, her biri bir kez                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `leaving`   | Gözlem, sabitleme değil: yükleme sürerken ikinci başlatma, pencerenin kapatılması (ekran dışında gösterilip `WM_CLOSE`), tepsiden çıkış; kişiye sorulup sorulmadığı, yüklemenin sürüp sürmediği, sonraki açılışın ne gösterdiği `results/leaving.json`'a yazılır                                                                                                                                                                                                                                                                                                                                                                                                                         |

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

Kesintinin iki türü vardır (`CUT_MODE`). **Gürültülü** (`loud`, varsayılan): proxy düğüme giden bağlantılarını da kapatır,
ön de istemcinin ölen isteğini düğüme iletir; düğüm her kesintiyi hemen öğrenir. Akış bugün yalnız bu türde geçer, yani
**yalnız düğüme haber verilen kesintileri** kapsar. **Sessiz** (`silent`): yalnız istemci tarafı ölür, düğüme giden
bağlantılar açık ve boşta kalır (sıfırlama olmadan kaybolan ağ, örneğin ağ değiştiren dizüstü). Bu türde yarısı okunmuş
parça düğümde okunmayı bekler ve parçanın kilidini tutar; istemcinin aynı parçayı yeniden denemesi o kilidin arkasında
bekler ve isteğinin kendi zaman aşımı yoktur. Bu yüzden sessiz koşu bugün ikinci kesintiyi beklerken düşer. Zaman aşımının
nereye konacağı (istemcide parça başına ilerlemesizlik süresi ya da parça yolunda gövde okuma süresi) liderin kararıdır;
karar verilip düzeltme gelene kadar kriterin 2. satırı için kaydedilen koşular bu sınırı taşır, düzeltmeden sonra sessiz
türde de en az bir koşu yapılır (`CUT_MODE=silent node harness/main.ts cut-desktop`).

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
sayının hangi pencere durumunda alındığını yazar. Koşulları kendisi yazar: commit, derlemenin özeti ve ürün
derlemesinden farkı, WebView2 sürümü, çizimin donanımla mı yazılımla mı yapıldığı, işlemci, bellek, işletim sistemi,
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

## Proxy çözümleyicisi

Kabuk varsayılan olarak WebView2'ye `--use-system-proxy-resolver` verir (`policy.rs`): proxy WinHTTP'nin çözümleyicisiyle
çözülür. "Ayarları otomatik algıla" açık makinede (kurumlarda Windows'un varsayılanı) WebView2'nin kendi çözümleyicisi her
yeni süreçte WPAD aramasını baştan yapar ve ilk isteği ~1 sn bekletir (`stall` senaryosu: gezinmeden ilk yanıta ~0,95 sn
yerine ~0,05 sn). WebView2'nin tarayıcı bayrakları sayfası şunu söyler: "For production apps, do not use these flags."
Sonraki bir WebView2 bayrağı kaldırırsa bedeli o bekleme olur, arıza değil. İşletmen yeni derleme olmadan kapatır: makine
ilkesi `HKLM\SOFTWARE\Policies\Yanki\Desktop`, `UseSystemProxyResolver` (REG_DWORD; yok ya da 1 = açık, 0 = kapalı, başka sayı
açık sayılır ve loglanır, başka tür yok sayılır). Kabuk değeri yalnız okur. PAC ve WPAD bayrak açıkken ve kapalıyken sürüm
adayından önce laboratuvarda sınanır. Bayrak açıkken WebView2 komut satırındaki `--proxy-server`'ı kullanmaz: kendi proxy'sini
veren test koşuları `--test-own-proxy-resolver` da verir.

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
  `--test-update-busy-retry-ms <n>` (1618'den sonraki 15 dakika yerine). İkinci bir test başlatması `--test-tray-item <kimlik>`
  ile tepsi menüsünde o an bulunan bir öğeyi kullanıcı seçmiş gibi seçer. Sınama derlemesi `msiexec`'i hiçbir zaman
  çalıştırmaz: devri loga yazar (`update.installer-recorded`), kayıt defterine dokunmaz (kurulum türü anahtardan gelir).
- **CI'daki gerçek tur** (`updatereal`, yalnız `CI=true` ve `DESKTOP_UPDATE_REAL=1`; `.github/workflows/desktop.yml`'nin
  `desktop-install` işi, `docs/operations.md` 17.8): A sürümünün MSI'ını koşucunun kullanıcısına kurar, kurulu ürün
  derlemesini `--background` ile açar ve tohumlanmış bir kullanıcıyla oturum açar (oturum çerezi, yalnız o açılışta
  `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` ile açılan DevTools kapısından); sırayla değiştirilmiş paketi, bilinmeyen
  anahtarı, sabitlenmemiş imzalayanı, makine ilkesiyle reddeden kurucuyu, B'ye güncellemeyi (oturum ve yerel veri
  durmalı) ve B'ye sunulan eski sürümü dener. Güvenilen anahtarın bütün zarflarını ürünün komutu yazar
  (`yanki updates sign --thumbprint`, anahtar Windows'un deposunda, dışa aktarılamaz). Her durum
  `<out>/updatereal/cases.json`'a yazılır, `harness/summary.ts` işin özetine çevirir. Girdiler `updateReal`'in başında
  yazılıdır (üç MSI, iki sürüm, güvenilen açık anahtar ve anahtarın sertifika parmak izi). Bu makinede koşturulmaz.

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
  `msiexec /i <dosya> /qn /norestart RELAUNCH=1` (dosya `.msi` uzantısıyla, `msiexec`'e tam yoluyla; yalnız kullanıcı kapsamında). Kabuk `msiexec`'i başlatır, beş
  saniye izler ve (kurulum sürüyorsa) çıkar; sonunu beklemesi gerekmez: paket `InstallValidate`'te Yeniden Başlatma Yöneticisi'yle (`MSIRMSHUTDOWN=1`) hâlâ kapanmakta
  olan süreci bitirir. Başarıdan sonra paket ikiliyi `--after-update` ile başlatır (bugünkü `config.rs` bilinmeyen anahtarı
  yok sayar; anlamını güncelleyici ekler). `msiexec` çıkış kodları: 0 kuruldu; 3010 kuruldu, yeniden başlatma gerekir; 1618
  başka bir kurulum sürüyor (geçici: sonra yeniden dene). **Bunların dışındaki her kod o sürüm için kalıcı başarısızlıktır**:
  güncelleyici "yeni sürüm var, BT'ye başvurun" der ve o sürümü kendiliğinden yeniden denemez. Örnekler: 1603 (daha yeni sürüm
  kurulu, WebView2 yok, başka hata), 1625 (kurulum sistem ilkesiyle yasak: kurumsal makinelerde sık görülen
  `DisableUserInstalls` ya da `DisableMSI`), 1730 ve Windows Installer'ın diğer hata kodları; 1602 kullanıcı iptal etti
  (`/qn`'de olmaz). Başarısız kurulum eski sürümü yerinde bırakır ve `RELAUNCH` hiçbir şey başlatmaz:
  güncelleyici hatayı kendisi gösterir: kurulum başlamadan dönen kodu (1618, 1625 gibi) devirden sonraki beş saniyelik
  izlemede görür ve kapanmaz; kabuk kapandıktan sonraki bir hatayı bir sonraki açılışta, sürüm değişmediyse. Paket sürümü kabuğun `CARGO_PKG_VERSION`'ının aynısıdır.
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
  (yalnız atılabilir makinede). İmza (K3) bir sertifika adıyla: CI'da koşucuda üretilen deneme sertifikasının parmak
  iziyle (`-CertificateThumbprint`), elle `-CertificateFile <pfx> -CertificatePassword <SecureString> -AllowUntrustedRoot`
  (Windows SDK'nın `signtool`'u gerekir; çekme isteklerinde imza yoktur); denetim
  `-RequireSignature -ExpectedSigner <parmak izi>`. Paket ve `artifacts/` yalnız sürüm etiketinde yüklenir.
