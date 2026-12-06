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
pencere konumu), `downloads.rs`, `links.rs` (`yanki://`), `autostart.rs`, `registry.rs`, `update.rs` (güncelleyicinin dikişi),
`i18n.rs`, `log.rs`, `config.rs`, `shell.rs`.

## Köprü (sürüm 1)

Yalnız sabitlenen kökendeki sayfa çağırabilir (Tauri ACL'i çalışma anında tek kökene verilir; her komut kökeni yeniden
denetler): `desktop_hello`, `desktop_notify`, `desktop_clear_notifications`, `desktop_set_unread`, `desktop_open_external`,
`desktop_update_status`, `desktop_update_check`. Kabuktan sayfaya: `desktop://open { path }` olayı ve
`yanki-desktop-ready` DOM olayı. Dosya sistemi, süreç çalıştırma, sürükle-bırak yoktur. Web tarafı:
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
DESKTOP_OUT=<geçici klasör> node harness/main.ts pin errorpage redirects spelling publicorigin confirmretry useraddress csp links download basics
DESKTOP_OUT=<geçici klasör> node harness/main.ts network stall startup     # gözlem ve ölçüm
```

Bir koşu tek düğüm başlatır (web uçtan uca düzeneğinin `rig`'i: kendi LocalDB örneği, tohum, üretim ortamı ve CSP'si,
yalnız 127.0.0.1, Windows ile oturum açma kapalı). Düğümün önünde bir "ön" (`harness/servers.ts`) durur ve düğümün
`PublicUrl`'i odur: kapanabilir, bir misafir ağı sayfası döndürebilir, ilk ziyareti bir kimlik sağlayıcısına yollayabilir,
`/api/v1/ping`'i geciktirip değiştirebilir. Kabuğun test derlemesi `--test-*` anahtarlarıyla çalışır (`config.rs`): veri klasörü
`DESKTOP_OUT` altındadır, kayıt defteri bellektedir, bildirim, sistem tarayıcısı ve indirme sorusu açılmaz, loga yazılır;
pencere gizlidir (`basics`'in ikinci yarısı birkaç saniye görünür, odak almadan). Her kabuk `--quit` ile kapatılır, düğüm,
LocalDB örneği ve klasörleri silinir. Sonuç: `<DESKTOP_OUT>/results/<senaryo>.json`.

| Senaryo        | Gösterdiği                                                                                                                                                                                                                                                                     |
| -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `pin`          | Ping 4 sn geciktirilince köprü o süre boyunca her komutu reddeder; sabitleme doğrulamadan sonra, kabuğun kendi ping'iyle                                                                                                                                                       |
| `errorpage`    | Düğüm kapalıyken hata sayfası sabitlenmez, kabuğun sayfası gelir ve geri sayar; düğüm açılınca kabuk kendiliğinden yükler                                                                                                                                                      |
| `redirects`    | Yapılandırılan kökende 200 dönen misafir ağı sayfası ve yönlendirmeyle varılan kimlik sağlayıcısı köprü alamaz; geri dönüşte düğüm sabitlenir; sabitlemeden sonra kimlik sağlayıcısında yine ret; hiç varılmamış köken ve kabuğun kendi sayfası gezinmede reddedilir           |
| `spelling`     | `http://localhost:<kapı>` verilir, düğüm `127.0.0.1`'e yönlendirir, sabitlenen köken `PublicUrl`'dir                                                                                                                                                                           |
| `publicorigin` | `publicOrigin` yoksa ya da başka bir kökense köprü yok                                                                                                                                                                                                                         |
| `confirmretry` | Sayfa yüklendikten sonra ping iki kez 503 alırsa kabuk geri çekilmeyle yeniden dener ve kökeni sabitler                                                                                                                                                                        |
| `useraddress`  | Kullanıcının verdiği adres 404 dönerse ya da Yankı düğümü olmayan bir sayfaya çıkarsa "ulaşılamıyor" sayfası gelir; sabitlemeden sonra adres değişince sabitleme düşer, düğüme dönülünce aynı koşuda yeniden sabitlenir                                                        |
| `csp`          | Oturum açık uygulamada köprü çağrıları: sayfada CSP ihlali 0, düğümde rapor 0; köprü dışı komutlar reddedilir                                                                                                                                                                  |
| `links`        | Mesajdaki bağlantı (uygulamanın çizdiği `target=_blank`; tıklama, Enter, Ctrl, Shift, orta tuş) sistem tarayıcısına bir kez verilir, dış adres kabuktan hiç istek almaz; aynı pencerede açılan bağlantı ve betiğin başlattığı gezinme iptal edilir, verilmez, en çok bir istek |
| `download`     | İndirme kabuğun seçtiği klasöre iner (SHA-256 aynı); `.exe` yalnız "evet"te kaydedilir; WebView2'nin indirme penceresi kapalı                                                                                                                                                  |
| `basics`       | Tek örnek, tepsi sayacı, pencere konumu, odak almadan gösterme (büyütülmüş kapatılan pencere de)                                                                                                                                                                               |
| `network`      | Kabuğun ping'i WebView2'nin proxy'sinden geçer; WebView2'nin düğüm dışında denediği adresler (T1 (c))                                                                                                                                                                          |
| `stall`        | Açılıştaki ~1 sn'lik beklemenin teşhisi: kabuğun WinHTTP çözümleyicisi, WebView2'nin kendi çözümleyicisi, proxy'siz                                                                                                                                                            |
| `startup`      | Soğuk ve ılık açılış (beşer koşu), beş konuşmadan sonra süreç ağacının belleği (üç ölçü)                                                                                                                                                                                       |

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
- **`m4-desktop-update`**: `update.rs` dikiştir (`status`, `look`); bildirimi ve paketi WebView2'nin ağ yığınıyla almak için
  `cdp::fetch` ve indirmeyi `webview.rs` hazırdır (hedef dosyayı kabuk seçer; `SaveFileSecurityCheckStarting` işleyicisi
  var, güncelleyicinin kendi indirmesi için bir dal eklenmeli). Köprü komutu değişmeden kalır; sayfa yalnız "bak" der.
  **İkinci yol (liderin kararı, güncelleme paketi kurar):** bildirimin ve paketin alınmasının `Network.loadNetworkResource`'a
  bağlı olmayan ikinci bir yolu olmalıdır. Bu yöntem DevTools protokolünün kendi tanımında deneysel işaretlidir; bir WebView2
  sürümü onu kaldırırsa ya da değiştirirse köken doğrulaması kapalı kalır (köprü yok) ve güncelleyici aynı yöntemi
  kullanıyorsa kabuk kendini de güncelleyemez. Kendini güncelleyemeyen bir kabuk bir güncellemeyle onarılamaz; o yüzden
  güncelleyicinin indirmesi, yöntem yokken ya da hata verirken de çalışan bir yoldan (ör. WebView2'nin indirme işlemi ya da
  sistemin proxy'sini kullanan bir istemci) yapılabilmelidir; imza denetimleri iki yolda da aynıdır.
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
  `msiexec /i <dosya> /qn /norestart RELAUNCH=1` (dosya `.msi` uzantısıyla, `msiexec`'e tam yoluyla; yalnız kullanıcı kapsamında). Kabuk `msiexec`'i başlatır ve
  çıkar; beklemesi gerekmez: paket `InstallValidate`'te Yeniden Başlatma Yöneticisi'yle (`MSIRMSHUTDOWN=1`) hâlâ kapanmakta
  olan süreci bitirir. Başarıdan sonra paket ikiliyi `--after-update` ile başlatır (bugünkü `config.rs` bilinmeyen anahtarı
  yok sayar; anlamını güncelleyici ekler). `msiexec` çıkış kodları: 0 kuruldu; 3010 kuruldu, yeniden başlatma gerekir; 1618
  başka bir kurulum sürüyor (geçici: sonra yeniden dene). **Bunların dışındaki her kod o sürüm için kalıcı başarısızlıktır**:
  güncelleyici "yeni sürüm var, BT'ye başvurun" der ve o sürümü kendiliğinden yeniden denemez. Örnekler: 1603 (daha yeni sürüm
  kurulu, WebView2 yok, başka hata), 1625 (kurulum sistem ilkesiyle yasak: kurumsal makinelerde sık görülen
  `DisableUserInstalls` ya da `DisableMSI`), 1730 ve Windows Installer'ın diğer hata kodları; 1602 kullanıcı iptal etti
  (`/qn`'de olmaz). Başarısız kurulum eski sürümü yerinde bırakır ve `RELAUNCH` hiçbir şey başlatmaz:
  güncelleyici hatayı kendisi gösterir, kabuk o sırada kapandığı için bunu bir sonraki açılışta yapar (ör. `/l*v` ile
  kendi veri klasörüne yazdırdığı logdan ya da sürüm değişmediyse). Paket sürümü kabuğun `CARGO_PKG_VERSION`'ının aynısıdır.
- **CI (`m4-ci-desktop`) için**: derleme `pwsh ./deploy/desktop/Build-DesktopMsi.ps1` (Rust araç zinciri,
  `dotnet tool restore` ile WiX 6.0.2; uzantı yok); denetim `./deploy/desktop/Test-DesktopMsi.ps1` (`msiexec` çalıştırmaz: veritabanını
  salt okunur açar, `wix msi validate` ve `wix msi decompile -x`; çıkış kodu 0/1). Prova: aynı ikili daha düşük sürümle
  bir kez daha paketlenir (`Build-DesktopMsi.ps1 -SkipCargo -RehearsalVersion 0.0.1` → `artifacts/rehearsal/`), sonra
  `Test-DesktopMsi.ps1 -Rehearse -AcknowledgeInstall -OlderMsiPath artifacts/rehearsal/Yanki.Desktop-0.0.1.msi`:
  yükseltilmiş oturum, WebView2 runtime'ı kurulu koşucu (yoksa kurulum WebView2 iletisiyle durur), temiz makine (önceden
  `SOFTWARE\Yanki\Desktop` yok). Prova, makine kopyasının yanına eski sürümün kullanıcı kopyasını kurup yeni paketle
  güncellemeyi dener ve ne olduğunu loga yazar (beklenen: makine ürününün bakım kipi, kullanıcı kopyası eski sürümde);
  ayrıca `REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=...` ile adres değişikliğini sınar. Prova ürün ikilisini gerçekten başlatır (yalnız atılabilir makinede). İmza
  (K3) ancak deneme sertifikası verilirse: `-CertificateFile <pfx> -CertificatePassword <SecureString> -AllowUntrustedRoot`
  (Windows SDK'nın `signtool`'u gerekir; çekme isteklerinde gizli anahtar yoktur, o zaman imzasız derlenir), denetim
  `-RequireSignature -ExpectedSigner <parmak izi> -AllowUntrustedRoot`. Paket ve `artifacts/` yalnız sürüm etiketinde yüklenir.
