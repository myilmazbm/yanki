# Masaüstü ön çalışması (M4, `m4-desktop-spike`, A bölümü)

Bu belge `docs/m4-plan.md`'nin T1, T2, T5, T7 ve T18 kararlarının dayandığı olguları, geliştirme makinesinde **hiçbir şey
kurmadan** çalıştırılmış en küçük Tauri 2 kabuğuyla sınar. Kabuk ve sınama düzeneği atılır dalda durur
(`wp/m4-desktop-spike`, `clients/apps/desktop-spike`); yalnız bu belge `main`'e girer. Tarih: 2026-12-05.

## Kısaca

| Karar | Hüküm |
|---|---|
| T1 | **Durur, şu değişiklikle**: Tauri'nin köprüsü ilk çağrıda `fetch('http://ipc.localhost/…')` dener ve sunucunun CSP'si bunu ihlal olarak raporlar; kabuk bu denemeyi istek çıkmadan reddederse (başlatma betiğinde 6 satır) bütün çağrılar `postMessage` yolundan ihlalsiz gider. Sunucunun CSP'si değişmez. Kökenin hangi anda ve neye göre sabitleneceği **açıktır** (lider kararı; aşağıda "T1" satırı): bu kabuğun "ilk `ContentLoading`" kuralı gerçek kabuğa taşınmaz. |
| T1 (a) | **Durur.** Başka yazımla verilen adres (`localhost`, noktasız kısa ad, ikinci bir FQDN; son ikisi düzeneğin proxy'siyle) yönlendirmeyle `PublicUrl`'e iner; köprü yalnız orada yanıt verir; ikinci kökendeki sayfada her komut "not allowed by ACL" ile reddedilir (köprü nesnesi orada da vardır). |
| T2 | **Karara bağlanamaz (B).** Gösterilen yalnız alt olgudur: DevTools'tan (CDP) loopback kökenine konmuş kalıcı bir oturum çerezi, kabuğun kendi profil klasöründe yeniden başlatmadan sonra geçerli kalır. Sunucunun gerçek bir girişten sonra pencerede (https üzerinde) kendi `Set-Cookie`'si ile verdiği çerez hiç gösterilmedi; formla giriş, sessiz Windows girişi ve pencerede OIDC B bölümündedir (aşağıda 1. madde). |
| T3 | **Durur (sınanan kadarıyla).** Web'in IndexedDB deposu WebView2 profilinde oluşur ve yeniden başlatmadan sonra yerindedir (aşağıda "T3" satırı). |
| T4 | **Sınanmadı (B).** MSI kurulum ister. |
| T5 | **Durur, şu değişiklikle**: paket `.msi` ya da `.exe` uzantılı bir adresten indirilirse WebView2'nin dosya türü denetimi indirmeyi %100'de bekletir, hiç bitirmez. Gösterilen iki çıkış var, seçim liderin: paketi çalıştırılabilir sayılmayan bir adla sunmak (`/updates/<sürüm>/package` gibi), ya da kabuğun `SaveFileSecurityCheckStarting`'de yalnız kendi güncelleme indirmesi için `SuppressDefaultPolicy` vermesi (sınandı, `.exe` ve `.msi` biter). İmzalayan kimlikle sabitlenmeli, bildirim süreli olmalı (Tuzaklar). Kurma ve yeniden açma B bölümüdür. |
| T7 | **Durur.** Tauri'nin bırakma işleyicisi kapalıyken WebView2 dışarıdan bırakmayı kabul eder (`AllowExternalDrop = true`); açıkken kapatır. Sayfa tarafında bırakma, seçme ve yapıştırma okunabilir `File` verir. İşletim sisteminden gerçek fareyle bırakma gösterilmedi (sahibin faresi). |
| T18 | **Durur, iki uyarıyla**: Playwright bağlandığında indirmeleri kendi üstüne alır (kabuk hiç görmez; düzenek geri vermeli); DevTools'un "çevrimdışı" kipi açık WebSocket'i kesmez, gerçek kesinti için sürecin kendi proxy'si kullanılmalı. |

## Sürümler ve koşullar

- Tauri 2.13.0 (tauri-build 2.8.0, tauri-runtime-wry 2.13.0), wry 0.58.2, tao 0.38.0, tauri-plugin-single-instance 2.5.5,
  webview2-com 0.39.1, windows 0.62.2; ed25519-dalek 3.0.0, sha2 0.11.3. `Cargo.lock` dalda.
- WebView2 Evergreen Runtime 158.0.4370.61. Rust 1.99.1 (stable, MSVC). Playwright (playwright-core) 1.65.1, Node 24.16.
- Makine: 32 mantıksal işlemci, 127 GB bellek, ayrık ekran kartı; çizim donanımla
  (`gpu_compositing: enabled`). Pilot haftası aynı makinede 24–31. işlemcilerde sürüyordu; kabuk, düğüm ve düzenek 0–23.
  işlemcilere bağlıydı. Sayılar bu yüzden tanı amaçlıdır.
- Düğüm: depodaki `yanki.exe` (Debug), `--environment Production`, roller `api,worker,search`, yalnız 127.0.0.1, üretim
  CSP'si ve başlıkları değişmeden; web uygulamasının üretim derlemesi; kendi LocalDB örneği ve veritabanı (web uçtan uca
  düzeneğinin `rig`'i), 12 tohum kullanıcısı, kişi başına 6–8 DM, 3.000 mesaj. Negotiate kapalı
  (`Yanki:Identity:Negotiate:Enabled=false`, uç 404): pencere hiçbir zaman makine kullanıcısının kimliğiyle meydan okumaya
  yanıt vermez.

## Nasıl tekrarlanır

```bash
cd clients && pnpm install --frozen-lockfile
cd apps/desktop-spike/src-tauri && CARGO_BUILD_JOBS=12 cargo build --release     # kabuk (kurulmaz, yerinde çalışır)
cd ../../../../server && dotnet build src/Yanki.Server/Yanki.Server.csproj -c Debug && dotnet build tools/Yanki.Seed/Yanki.Seed.csproj -c Debug
cd ../clients/apps/desktop-spike
SPIKE_OUT=<geçici klasör> node harness/spike.mjs window bridge bridgenames csp files downloads update driver basics startup idb updateprobe
SPIKE_VARIANTS=exe-hidden-log,exe-hidden-suppress,msi-hidden-suppress,bin-hidden-suppress node harness/spike.mjs updateprobe
```

Uzun işler `cmd /c start /b /wait /affinity FFFFFF …` ile 0–23. işlemcilerde koşturuldu. Her senaryo
`<SPIKE_OUT>/results/<senaryo>.json` ve kabuğun JSON satırlı logunu (`<SPIKE_OUT>/logs`) yazar; her kabuğu `--quit` ile
kapatır, WebView2'nin profili bırakmasını bekler, düğümü durdurur, LocalDB örneğini ve klasörleri siler. Kabuğun
seçenekleri `src-tauri/src/main.rs`'in başındadır (`--url`, `--profile`, `--ipc-mode`, `--debug-port`, `--proxy-server`,
`--proxy-pac`, `--update-*`, …); ikinci bir başlatma (`--quit`, `--tick n`, `--badge n`, `--bounds`, `--probe`,
`--check-update`) tek örnek kanalından ilkine iletilir.

## Dokuz madde

### 1. T1: pencere, oturum ve yeniden başlatma — pencere durur; T2 bakımından karara bağlanamaz (B)
Gözlenen (`window`): pencere düğümün kökeninden (`http://127.0.0.1:<port>`) uygulamayı yükledi; oturumsuz `GET
/api/v1/auth/session` 401, giriş sayfası açıldı. Form doldurulup gönderildiğinde uygulama **parolayı göndermedi**:
"Parolayla giriş yalnız güvenli (https) bağlantıda yapılabilir" uyarısı çıktı, `/api/v1/auth/` isteği yok. Bu, web
uygulamasının tarayıcıdaki kuralıdır; burada https sertifikası (sertifika deposu) ve dizin (LDAPS ya da imzalı Negotiate
bind) olmadığı için formla ilk giriş bu makinede gösterilemez (B). Oturum bu yüzden tohum oturumunun çerezi olarak
profile kondu (sunucunun kendi çereziyle aynı öznitelikler: `HttpOnly`, `Secure`, `SameSite=Lax`, mutlak bitiş zamanı;
yani kalıcı çerez); sayfa yenilenince `/chat` açıldı, oturum 200. Kabuk `--quit` ile kapatılıp aynı profille açıldığında
oturum 200 ve `/chat` (çerez diskte kaldı). Profil `--profile` klasöründeydi (`EBWebView` alt klasörü); varsayılan yere
(`%LOCALAPPDATA%\<kimlik>`) hiçbir şey yazılmadı.
Bunun sınırı: çerez sunucunun giriş yanıtından gelmedi, Playwright'ın `addCookies`'i (DevTools, CDP) ile kondu, ve köken
`http://127.0.0.1` idi. Chromium loopback'i güvenilir köken sayar ve `Secure` çerezi http üzerinde de tutar; gerçek
düğümde köken https'tir ve çerezi sunucunun kendi `Set-Cookie`'si verir. Yani gösterilen yalnız "kalıcı bir çerez özel
profil klasöründe yeniden başlatmayı atlatır"dır; T2'nin risk taşıyan kısmı (pencerede gerçek giriş ve sunucunun çerezi)
gösterilmedi.
Not: Chromium çerezleri diske arada bir yazar; kabuğun zorla öldürülmesinden sonra son çerezin kalıp kalmadığı
sınanmadı (zorla öldürme tepside hayalet simge bırakırdı). Gerçek kabuk her zaman düzgün kapanmalıdır.

### 2. T1 (a): köprü ve köken — durur
Gözlenen (`bridge`): kabuğa `http://localhost:<port>/` verildi; düğüm `307` ile `http://127.0.0.1:<port>/`'a yönlendirdi;
kabuk ilk içerik yüklemesinde (`ContentLoading`, sayfa betiklerinden önce) kökeni `http://127.0.0.1:<port>` olarak sabitledi
ve köprü yetkisini **çalışma anında** yalnız `http://127.0.0.1:<port>/*` desenine verdi (`CapabilityBuilder::remote`,
`local(false)`). (Bu sabitleme kuralı hata sayfasına ve önce kimlik sağlayıcısına yönlendiren adrese karşı korumasızdır;
gerçek kabuk için kural açıktır, "T1" satırı.) Sayfadan kabuğa: `spike_ping` yanıt verdi (kabuk sayfanın adresini doğru gördü). Kabuktan sayfaya:
ikinci başlatmayla gelen `--tick 7` olay olarak sayfaya ulaştı (`plugin:event|listen` ile). Verilmemiş çekirdek komutu
(`plugin:window|set_title`) reddedildi. Pencere ikinci yerel kökene (kimlik sağlayıcısının yerine konan form sayfası)
gitti: orada `window.__TAURI_INTERNALS__` **vardır** (Tauri başlatma betiklerini her belgeye ekler), ama `spike_ping`,
`plugin:event|listen` ve `spike_check_update` "Command … not allowed by ACL" ile reddedildi. Formla düğüme dönünce köprü
yeniden yanıt verdi. İzinli iki kökenin dışına yeni pencere (`target=_blank`) ve aynı pencerede gezinme istek çıkmadan
durduruldu ve logda adres olarak kaldı (`external.new-window`, `external.navigation`); `spike_open_external` köprü
komutu adresi logladı (sistem tarayıcısı açılmadı).
Başka yazımlar (`bridgenames`): düğümün `PublicUrl`'i DNS'te olmayan `http://yanki.corp.example:<port>` yapıldı; düzeneğin
127.0.0.1'deki proxy'si (yalnız kabuk sürecine `--proxy-server` ile verildi) her adı düğümün loopback dinleyicisine eşledi.
Noktasız kısa ad `http://yanki:<port>/` ve ikinci bir FQDN `http://chat.corp.example:<port>/` ayrı ayrı verildi: ikisinde de
proxy'den `307` ile `PublicUrl`'e inildi, köken `http://yanki.corp.example:<port>` olarak sabitlendi, köprü yalnız oraya
verildi, `spike_ping` ve `--tick` olayı orada yanıt verdi. Kısa ad için Chromium'un intranet ve `<local>` davranışı bu kurguda
proxy sabit verildiği için devreye girmedi; proxy'siz ya da PAC'li bir ağda kısa adın çözümü (DNS son eki, WPAD) burada
gösterilmedi. Yan gözlem: WebView2, verilen proxy üzerinden kendi yapılandırma sunucusuna (`config.edge.skype.com:443`)
`CONNECT` açtı; kapalı ağda bu bağlantının düşmesi beklenir, etkisi sınanmadı.
Dayandığı belge: Tauri, "Capabilities — Remote API Access" (uzak kökene `remote.urls` ile komut verilir; varsayılan
yalnız paketlenmiş koddur). ACL davranışı Tauri 2.13.0 kaynağında (`webview/mod.rs`, `on_message`): uzak kökenden gelen
her komut, eşleşen yetki yoksa reddedilir.

### 3. T1 (b): köprü ve CSP — durur, değişiklikle
Gözlenen (`csp`), oturum açık uygulama sayfasında, düğümün üretim CSP'si değişmeden (`connect-src 'self' ws://…`):
- Tauri'nin varsayılanı (`--ipc-mode fetch`): ilk çağrı `fetch('http://ipc.localhost/spike_ping')` dener; konsolda
  "violates … connect-src", sayfada bir `securitypolicyviolation` olayı ve **düğümde bir `csp_violation` istemci hatası**
  (`blocked: http://ipc.localhost`; bu kipin sayfası açıkken düğümden ayrıca okundu). Tauri sonra `postMessage`'a düşer, çağrılar başarılıdır, sonraki çağrılar ihlal
  üretmez. Yani bir sayfa yüklemesi başına bir ihlal.
- Kabuğun yolu (`--ipc-mode postmessage`): kabuğun başlatma betiği `window.fetch`'i sarar ve yalnız
  `http(s)://ipc.localhost/` adresine giden çağrıyı **istek yapılmadan** reddeder; Tauri bunu "özel protokol başarısız"
  sayıp `window.ipc.postMessage`'a (WebView2 `chrome.webview.postMessage`) geçer. Altı köprü çağrısı ve bir olay başarılı;
  ihlal sayısı 0, düğüme rapor 0. Raporlar her kipin sayfası açıkken, çağrılardan 12 sn sonra ayrı ayrı okundu; iki sayfa da
  kapandıktan 12 sn sonra gelen geç rapor da 0. Konsolda Tauri'nin bir uyarısı kalır ("IPC custom protocol failed…"), ihlal değildir.
- Yanıtlar `postMessage` yolunda `ExecuteScript` ile sayfaya döner; bu da ihlal üretmedi.
Taşıma: `postMessage` (WebView2 web mesajı). Onu zorlayan şey Tauri 2.13'ün `scripts/ipc-protocol.js`'idir: Android dışında
her zaman önce özel protokolü dener ve yalnız o başarısız olunca `postMessage`'a geçer; bunu kapatan bir ayar yoktur. CSP'yi
değiştirmek gerekseydi kaynak ifadesi `connect-src http://ipc.localhost` olurdu; bu, köprünün özel protokolünü sayfadaki her
betiğe (ve `fetch`'e) açmak demektir; önerilmez.

### 4. T7: dosyalar sayfaya ulaşır — durur (işletim sisteminden gerçek bırakma gösterilmedi)
Gözlenen (`files`), düğümün kökeninden sunulan küçük bir sayfa (üretim CSP'si altında): DevTools'un sürükle-bırak olayıyla
(`Input.dispatchDragEvent`, gerçek dosya yolu) bırakılan 300 kB'lık dosya HTML5 `drop` olarak geldi; `File` okunabilirdi
(boyut ve SHA-256 kaynağınkiyle aynı). Dosya seçici yolu (`<input type=file>`, DevTools'tan dosya verilerek) ve görsel
yapıştırma (`paste` olayı, `clipboardData` içinde `File`) aynı. Bu yol renderer'a doğrudan girer, Tauri'nin işleyicisi
açıkken de geçer; aradaki farkı gösteren denetim WebView2'nin kendi ayarıdır: işleyici kapalıyken
`ICoreWebView2Controller4.AllowExternalDrop = TRUE`, açıkken (`--drag-drop-handler`) `FALSE` (kabuğun `--probe`'u okur).
Dayandığı belge: WebView2 `ICoreWebView2Controller4` ("dragging objects from outside … and dropping into webview2 is
allowed or disallowed") ve Tauri `disable_drag_drop_handler` ("required to use HTML5 drag and drop APIs on the frontend on
Windows"). Gerçek fareyle Gezgin'den bırakma, sistem dosya seçici penceresi ve gerçek panodan yapıştırma burada
yapılmadı: sahibin faresini, ekranını ve panosunu kullanırdı. `enable_clipboard_access` yalnız eşzamansız pano API'si
(`navigator.clipboard.read`) için gerekir; `paste` olayı için gerekmez (Tauri belgesi).

### 5. T11: indirme — durur
Gözlenen (`downloads`): aynı kökenden `application/octet-stream` dosyası (2 MB) bağlantıyla ve `download` öznitelikli
bağlantıyla indi. WebView2 `DownloadStarting`'de kendi önerisini (kullanıcının İndirilenler klasörü) verdi; kabuk hedefi
kendi klasörüne çevirdi; iki dosya tam ve SHA-256'ları kaynakla aynı. Kabuk olayı işlediğinde (`Handled = TRUE`, wry
bunu yapar) WebView2'nin varsayılan indirme penceresi açılmadı (`IsDefaultDownloadDialogOpen` önce 0, sonra 0): kullanıcı
hiçbir şey görmez, gösterilecekse kabuk ya da sayfa gösterir. Sayfanın `Range: bytes=1048576-1048675` isteği 206,
`Content-Range: bytes 1048576-1048675/2097152`, 100 bayt, doğru baytlar; kurulu Edge'de (başsız) aynı istek aynı sonucu
verdi. Düğümde bugün `Content-Disposition: attachment` veren uç yoktur (`m4-files-download` yazacak); WebView2 ikisini aynı
`DownloadStarting` yolundan geçirir (belge), ama `attachment` başlığı burada ayrıca sınanmadı.
Tuzak: Playwright DevTools'tan bağlandığında `Browser.setDownloadBehavior` ile indirmeleri kendi klasörüne alır; o
sırada kabuk `DownloadStarting` almaz (gözlendi). Düzenek bağlandıktan sonra `behavior: default`'a döndürmelidir.

### 6. T5: güncelleme taşıması — durur, değişiklikle (kurma B'dir)
Gözlenen (`update`): düğümün `PublicUrl`'i `http://yanki.corp.example:<port>` yapıldı; bu ad DNS'te yoktur, düğüm yalnız
düzeneğin 127.0.0.1'deki küçük proxy'si üzerinden ulaşılabilir (proxy adı düğümün dinleyicisine eşler). Proxy yalnız kabuk
sürecine WebView2 tarayıcı argümanıyla verildi (`--proxy-server=…` bir koşuda, `--proxy-pac-url=…` öteki koşuda; PAC
`*.corp.example` için proxy'yi döndürür); sistem proxy ayarına dokunulmadı. Sayfa, bildirim ve paket proxy'den geçti
(PAC dosyası çekildi; uygulamanın istekleri, açık proxy koşusunda 36 tanesi, proxy logunda). Akış: sayfa yalnız "bak" der (`spike_check_update`);
kabuk bildirimi sayfanın ağ yığınıyla alır, Ed25519 imzasını bellekte üretilmiş anahtarın açık yarısıyla doğrular, sürümü
karşılaştırır, paketi WebView2'ye indirtir (`<a download>`, hedefi kabuk seçer) ve **aynı dosyayı**, yazmaya kapalı tek bir
tanıtıcıyla açıp önce SHA-256'yı, sonra `WinVerifyTrust`'ı (gömülü imza, arayüz yok, iptal denetimi yok) ve imzalayanın
adını denetler. Ad denetimi yalnız kod yolunu gösterir, tasarım değildir: imzalayan adla sabitlenmez, bildirim yeniden
oynatılabilir (ikisi de aşağıda "Tuzaklar"da). Sonuçlar (açık proxy; PAC'te ilk iki durum aynı):

| Durum | Sonuç | İndirme |
|---|---|---|
| 15 MB imzasız paket | SHA-256 tutar; Authenticode reddi `0x800B0003` (tanınmayan biçim) | 0,30 sn (PAC 0,21) |
| Windows'un gömülü imzalı aracı (MRT, 227 MB, imzalayan "Microsoft Windows") | doğrulandı; denetim 0,72 sn | 1,17 sn (PAC 1,37) |
| Sürüm 0.1.0, çalışan 0.1.0 | reddedildi (sürüm); paket istenmedi | — |
| Bildirim başka anahtarla imzalı | reddedildi (imza); paket istenmedi | — |
| Bildirimdeki özet gerçek dosyanın, sunulan dosyada bir bayt farklı | reddedildi (SHA-256) | 1,23 sn |
| Bir baytı değişmiş dosya, bildirimde kendi özeti | reddedildi, Authenticode `0x80096010` (özet bozuk) | 1,01 sn |
| Geçerli imzalı ama başka imzalayan ("Microsoft Corporation") | reddedildi (imzalayan) | 0,07 sn |

**Bulunan engel** (`updateprobe`): paket adresi `.exe` ya da `.msi` ile bitince WebView2 indirmeyi tamamen alıp (%100)
`inProgress`'te bekletir, hiç bitirmez; görünür ve gizli pencerede, Playwright bağlıyken ve bağlı değilken aynı. `.bin` ve
`.zip` hemen biter. Hedef dosyanın uzantısını kabuğun değiştirmesi yetmedi.
Nedeni WebView2'nin kaydetmeden önceki dosya türü denetimidir (`ICoreWebView2_26.SaveFileSecurityCheckStarting`,
webview2-com 0.39.1'de var). Kabuğa bu olayın işleyicisi eklenip (`--save-check`) `updateprobe` yeniden koşturuldu, 1 MB'lık
paket, gizli pencere, Playwright bağlı:
- Yalnız loglayan işleyiciyle (`.exe`): olay geldi, `SuppressDefaultPolicy` false kaldı; indirme yine %100'de `inProgress`
  kaldı, 15 sn içinde bitmedi.
- İşleyici güncelleyicinin kendi bekleyen indirmesi için `SuppressDefaultPolicy = TRUE` verince (`.exe`, `.msi`, `.bin`):
  üçü de hemen `completed` oldu, kabuk dosyayı açıp SHA-256'yı geçirdi ve Authenticode'da (paket imzasız rastgele bayt
  olduğu için, beklendiği gibi) `0x800B0003` ile reddetti. Yani indirme adresinin uzantısı değişmeden de güncelleme
  akışı tamamlanır.
- Olayın verdiği değerler: `FileExtension` kabuğun seçtiği hedef dosyanınkiydi (`.download`), `FilePath` o hedef dosya,
  `DocumentOriginUri` ise sayfanın değil paket adresinin kendisiydi. Denetim yine de engelledi: karar hedef dosyanın
  uzantısına değil, kaynağa (adres ya da içerik) bakıyor. Bu kabuk bastırmayı yalnız bir güncelleme indirmesi beklerken ve
  adres sabitlenen kökendeyken verir; başka her indirme varsayılan politikaya kalır.
Sonuç: iki seçenek var, karar liderin (sözleşmeyi `m4-contracts` taşır): (1) `/updates` paketi çalıştırılabilir sayılmayan
bir adla sunar (`/updates/<sürüm>/package` gibi), kabuk doğrulanmış dosyayı kurulumda `.msi` adıyla verir; (2) adres
`.msi` kalır, kabuk `SaveFileSecurityCheckStarting`'de yalnız kendi bekleyen güncelleme indirmesi için varsayılan politikayı
bastırır. İkincisi adres biçimini serbest bırakır ama kabuğa bir WebView2 arayüzü (`ICoreWebView2_26`, çalışma zamanının
bunu sağlaması) bağımlılığı ekler. Her iki seçenekte de aynı denetim kullanıcının sohbette indirdiği `.exe` ya da `.msi`
eklerini (T11) bekletir: gerçek kabuk bu olay için bir politika seçmelidir (eki reddetmek, kullanıcıya göstermek ya da
bastırmak); bu çalışma o politikayı sınamadı. Gömülü imzalı bir Windows ikilisi seçildi çünkü bu makinedeki 15 MB civarı Windows
ikilileri katalogla imzalıdır; katalog imzası güncelleyicide kabul edilmemelidir.

### 7. T18: sınama sürücüsü — durur, iki uyarıyla
Gözlenen (`driver`): DevTools kapısı yalnız `127.0.0.1:<port>`'ta dinledi (netstat); kapı yalnız bu sürece
`--remote-debugging-port` tarayıcı argümanıyla verildi. Playwright `connectOverCDP` ile bağlandı (belge: Playwright
"WebView2"), bir web akışını sürdü (konuşmayı aç, klavyeyle mesaj gönder, satırı gör, sunucuda gör). Kesinti:
- DevTools'un `Network.emulateNetworkConditions(offline)`'ı: `fetch` hata verdi, `navigator.onLine` false, **açık WebSocket
  açık kaldı**. Tek başına yetmez (web e2e README'sinin `setOffline` gözlemiyle aynı).
- Kabuğa verilen kendi proxy'sini kesmek (`--proxy-server` + `--proxy-bypass-list=<-loopback>`): açık WebSocket hemen
  kapandı, yeni bağlantılar reddedildi, `fetch` hata verdi; kesintide gönderilen mesaj proxy geri gelince 2,6 sn içinde
  sunucuya ulaştı, yeni WebSocket açıldı. M4'ün yükleme kesintisi akışı için doğru araç budur. (Chromium 127.0.0.1'i
  varsayılan olarak proxy'siz gönderir; `<-loopback>` bunu kaldırır. PAC'te bu istisna kaldırılamaz: Chromium
  "net/docs/proxy.md".)
Uyarılar: indirmeler (5. madde); Playwright'ın tıklaması görünürlük ve kararlılık bekler, kabuk gizliyken sayfa yine de
`visible` bildirir ve kare üretir (9. madde), bu yüzden gizli pencerede sürmek mümkündür.

### 8. Kabuğun temelleri — durur (tepsi ve işaret ekranda bakılmadı)
Gözlenen (`basics`): ikinci başlatma (başka profil klasörüyle bile) hemen 0 ile çıktı, argümanları ilkine iletti, ikinci
profil klasörü hiç oluşmadı. Tepsi simgesi sayaçla (4, 12 → "9+", 0) ve görev çubuğu simgesi üstündeki işaret
(`set_overlay_icon`) API'leri başarıyla döndü; sahibin ekranına bakılmadı. Pencere 120,140 900×640'a alındı, kapatılıp
açılınca aynı konum ve boyutla geldi (profil klasöründe `window-state.json`, fiziksel piksel). Dış bağlantı: 2. madde.
Pencere `focused(false)` ile odak almadan gösterildi.

### 9. Açılış ve bellek — ölçüldü (tanı amaçlı, bütçe satırı kapanmaz)
Tanım: kabuk sürecinin başlatılmasından ilk mesaj satırının (`[role=feed] [data-row]`) çizilmesine (DOM'a girdikten iki
kare sonra); pencere satır DOM'a girene kadar gizli, sonra odak almadan gösterilir; doğrudan bir konuşmanın adresi açılır.
Soğuk: yalnız oturum çerezi ve pencere durumu olan yeni profil kopyası (önbellek, kod önbelleği, IndexedDB yok). Ilık: aynı
profille yeniden açılış. Beş koşu, ortanca:

| Koşu | Soğuk (ms) | Ilık (ms) |
|---|---|---|
| 1. kayıt (yalnız bu senaryo) | 1781 (1779, 884, 1786, 1783, 1781) | 868 (1671, 834, 847, 900, 868) |
| 2. kayıt (bütün senaryolar tek koşuda) | 930 (1891, 863, 899, 930, 979) | 951 (997, 954, 951, 636, 863) |

Yavaş koşuların hepsinde aradaki fark aynı yerdedir: gezinmenin başlamasından ilk yanıtın gelmesine ~0,95 sn (hızlılarda
~0,05 sn); neden belirlenmedi (adaylar: yeni yazılmış profil dosyalarının taranması, ağ hizmetinin ilk açılışı). Pencere hiç
gösterilmediğinde de sayfa `visibilityState = visible` bildirir ve satırı çizer (643 ms'de DOM, 820 ms'de çizim): gizli
pencere çizimi durdurmaz.
Bellek (ılık profil, beş konuşma açıldıktan sonra): süreç ağacının çalışma kümesi toplamı **424 MB** (WebView2 süreçleri
397 MB, kabuk 27 MB; yedi süreç), özel bayt toplamı 292 MB. Planın tanımıyla (çalışma kümesi toplamı ≤ 300 MB) **bütçe bu
koşulda aşılır**. Çizim donanımla (GPU bileşimi açık).

## T kararları için satırlar

- **T1**: durur, şu değişiklikle: kabuk köprünün özel protokol denemesini (`ipc.localhost`'a `fetch`) istek yapılmadan
  reddeder; köprü yetkisi çalışma anında, sabitlenen tek köken için verilir. **Kökenin nasıl sabitleneceği açıktır (lider
  kararı).** Bu kabuğun yaptığı (ilk `ContentLoading`'de, sayfa ne olursa olsun) gerçek kabuk için önerilmez: wry 0.58.2'de
  `PageLoadEvent::Started` WebView2'nin `ContentLoading`'idir, hata sayfalarında da gelir ve kabuk `IsErrorPage`'e bakmaz;
  sabitlemeden önce `on_navigation` her gezinmeye izin verir. Sonuçları: ağ gelmeden açılan kabukta hata sayfası verilen
  adın kökenini sabitler, köprüyü oraya verir, düğümün sonraki `PublicUrl` yönlendirmesi reddedilir ve pencere yeniden
  başlatmaya kadar takılır; verilen adres önce kimlik sağlayıcısına yönlendirirse (ADFS'te otomatik yönlendirme gibi) köprü
  kimlik sağlayıcısının kökenine verilir, T1 (a)'nın yasakladığı tam budur. Önerilen kural: köken yalnız hata olmayan bir
  sayfada (`ContentLoading` ile `IsErrorPage` false, ya da `NavigationCompleted` ile `IsSuccess`) ve yalnız düğüm o kökenin
  kendisi olduğunu doğruladıktan sonra (`PublicUrl`'i, düğümden ya da yapılandırmadan) sabitlenir; o zamana kadar köprü
  hiçbir kökene verilmez ve gezinme verilen adresin kökeniyle (`PublicUrl` biliniyorsa onunla) sınırlı kalır. Kabuğun `PublicUrl`'i nereden öğreneceği liderindir
  (`m4-contracts`'ta anonim bir uç gerekebilir). Bu kural bu çalışmada sınanmadı.
- **T2**: karara bağlanamaz (B). Alt olgu: DevTools'tan loopback kökenine konmuş kalıcı çerez, kabuğun profil klasöründe
  yeniden başlatmayı atlatır. Sunucunun pencerede gerçek girişten sonra https üzerinde verdiği çerez, formla giriş, sessiz
  Windows girişi ve pencerede OIDC B bölümündedir.
- **T3**: durur (sınanan kadarıyla). Web'in IndexedDB deposu WebView2 profilinde çalışır (`idb`): oturum açık pencerede
  konuşma açılınca uygulamanın veritabanı oluştu (profilde `EBWebView\Default\IndexedDB`), kabuk kapatılıp aynı profille
  açılınca aynı ad ve sürümle listelendi. Açılış koşularının ılık profili de bu depoyu taşır (9. madde). Depo içeriğinin
  çevrimdışı okunması ve büyüklüğü sınanmadı.
- **T5**: durur, şu değişiklikle: çalıştırılabilir uzantılı indirme için iki çıkıştan biri (uzantısız ad ya da kabuğun
  `SaveFileSecurityCheckStarting`'de kendi indirmesi için bastırması; seçim liderin); doğrulama aynı tanıtıcı üstünde,
  yalnız gömülü imza, imzalayan görünen adla değil kimlikle (veren ve konu, açık anahtar ya da parmak izi) sabitlenir;
  imzalı bildirim veriliş ve bitiş zamanı (ya da geri gitmeyen sıra) taşır; kurma ve yeniden açma B'de.
- **T7**: durur (Tauri'nin bırakma işleyicisi kapalı, WebView2 dışarıdan bırakmayı kabul eder).
- **T18**: durur, şu değişiklikle: kesinti kabuğun sürecine verilen proxy ile yapılır (DevTools'un çevrimdışı kipi
  WebSocket'i kesmez); düzenek bağlandıktan sonra indirme davranışını varsayılana döndürür.

## Liderin kararları (2026-12-05)

Bu belgenin "açıktır" ve "lider seçer" dediği yerler karara bağlandı; kararların metni `docs/m4-plan.md`'dedir.
- **Kökenin sabitlenmesi (T1 (a)):** yalnız https (geliştirme için loopback hariç); köken, hata olmayan bir sayfa yüklendikten
  ve o kökendeki düğüm kökenin kendi `PublicUrl`'i olduğunu oturumsuz bir uçtan doğruladıktan sonra sabitlenir; o ana kadar
  köprü hiçbir kökene verilmez. Ucu `m4-contracts` getirir.
- **Paketin adresi (T5):** paket `/updates` altında çalıştırılabilir uzantısı olmayan bir adla sunulur; imzalayan kimlikle
  sabitlenir; imzalı bildirim geri gitmeyen bir sıra numarası taşır ve geri çekme daha büyük sıralı yeni bir imzalı
  bildirimdir (bitiş zamanı M4'te yoktur, M7'nin sıkılaştırma listesindedir); bildirimi kabuk alır.
- **Sohbetten indirilen çalıştırılabilir ekler (T7):** kabuk kullanıcıya sorar; sessizce askıda kalmaz, sessizce kaydedilmez.
- **Kesinti (§6):** tarayıcıda da masaüstünde de istemcinin trafiğinin geçtiği sınama proxy'sinin kesilmesidir.
- **Bellek satırı (çıkış ölçütü 7):** uygulamanın süreç ağacının özel çalışma kümelerinin toplamıyla yargılanır (Görev
  Yöneticisi'nin gösterdiği sayı); çalışma kümesi toplamı ve özel bayt yanında yazılır; ölçüm pilot bittikten sonra yinelenir.
- **WebView2'nin kendi yapılandırma hizmetine bağlantısı:** kabuk belgeli yollarla kapatır; kapatamadığını işletim belgesi
  ilke ayarıyla birlikte söyler (T1 (c)).

## Gözlemlerin çeliştiği plan cümleleri (lider kararı)

Bu belge plan metnini değiştirmez; aşağıdaki cümleler değişmeden kalırsa sonraki paketler gözlemlerle çelişen bir tanıma
göre kurar.
- `docs/m4-plan.md` §6, "Kesinti tatbikatı: kesinti tarayıcı bağlamında ağın kapatılmasıdır". DevTools'un çevrimdışı kipi
  (Playwright'ın `setOffline`'ı da aynı yoldur) `fetch`'i keser ama açık WebSocket'i açık bırakır (7. madde; web e2e
  README'sinin gözlemi de aynı). Masaüstünde hem `fetch`'i hem WebSocket'i kesen yol kabuğun sürecine verilen kendi proxy'sidir
  (`--proxy-server` ile `--proxy-bypass-list=<-loopback>`). Önerilen: §6 masaüstü kesintisini bu yolla tanımlasın; tarayıcı
  bağlamındaki tatbikat yalnız yüklemenin `fetch`'ini kesmeyi amaçlıyorsa öyle yazsın. `m4-desktop-e2e` ve `m4-measure` bu
  cümleye göre kurar.
- `docs/m4-plan.md` çıkış ölçütü 7, "bellek ≤ 300 MB (WebView2 süreç ağacının toplamı, beş konuşma açıldıktan sonra)" ve §6'nın
  "WebView2 süreç ağacının çalışma kümesi" tanımı. Bu yapılandırmada ölçülen çalışma kümesi toplamı 424 MB, özel bayt toplamı
  292 MB'tır (9. madde, tanı amaçlı, pilot sürerken). Çalışma kümesi toplamı süreçlerin paylaştığı sayfaları birden çok sayar.
  Lider seçer: satırı özel baytla (ya da paylaşılanı bir kez sayan bir ölçüyle) yeniden tanımlamak, ya da 300 MB'ı koruyup
  bu satırı beklenen adlı sapma olarak yazmak. Ölçüm pilot bittikten sonra yinelenmeden karar kesinleşmez.
- T5'in paketi `/updates`'ten alırken adının uzantısı (6. madde, "Bulunan engel"): iki seçenek, karar `m4-contracts`'ın.

## B bölümü (gösterilmedi; kurulum, kayıt ya da sertifika deposu ister)

T4 (elle yazılmış WiX 6 MSI'ı, iki kapsam, `SERVER_URL` ve ilke anahtarı, Başlat menüsü kısayolu) bütünüyle burada
sınanmadı. MSI ile kurma, güncellemenin kurulup yeniden açılması (doğrulanan dosyanın `msiexec`'e verilmesi dahil); bildirimin
uygulamanın adıyla çıkması (Başlat menüsü kısayolu ve AUMID); `yanki://` kaydı; oturum açılışında başlama; özel CA ile https
ve erişilemeyen iptal listesiyle indirme ve Authenticode; alan üyesi makinede sessiz Windows girişi (bölge ayarıyla ve ilke
anahtarıyla, ADFS turu dahil) ve alan dışında kimlik penceresi çıkmaması; https düğümde formla (LDAP) ilk giriş; gerçek
fareyle bırakma, sistem dosya seçicisi ve gerçek panodan yapıştırma.

## Gerçek kabuğu yazacak mühendise

Tuzaklar:
- **İlk köprü çağrısı CSP ihlalidir** (3. madde). Başlatma betiğinde `ipc.localhost`'a giden `fetch`'i reddet; ihlali
  bildiriciden ya da akış düzeneğinden gizleme.
- **`__TAURI_INTERNALS__` her belgede vardır**, kimlik sağlayıcısının sayfasında da. Güvenlik ACL'dedir: uygulama komutları
  için `build.rs`'te `AppManifest::commands` (her komut `allow-<ad>` izni alır) ve çalışma anında tek uzak köken. `frontendDist`'i
  sunucu adresi yapma: Tauri o adresi "yerel" sayar ve her komuta izin verir. Çağırma anahtarı sayfa betiklerinden gizli
  değildir (`fetch` ya da `ipc.postMessage` sarılarak okunabilir); ona güvenme.
- **`.msi`/`.exe` indirmeleri bitmez** (6. madde), WebView2'nin dosya türü denetimi yüzünden. Ya paket adı çalıştırılabilir
  olmaz ya da kabuk `SaveFileSecurityCheckStarting`'de yalnız kendi indirmesi için `SuppressDefaultPolicy` verir; sohbetten
  indirilen çalıştırılabilir ekler de aynı denetime takılır, kabuğun bunlar için politikası olmalı.
- **Beklenen imzalayan adla değil, kimlikle sabitlenir** (6. madde). Bu kabuk yaprak sertifikanın yalnız görünen adını
  (`CERT_NAME_SIMPLE_DISPLAY_TYPE`, konunun CN'i) `--update-signer` ile düz metin olarak karşılaştırır. Makinenin güvendiği
  herhangi bir CA'nın aynı CN ile verdiği her kod imzalama sertifikası bu denetimi geçer; T5'in ikinci imzası böyle
  zayıflar. Gerçek güncelleyici imzalayanı veren ve konuyla birlikte, ya da sertifikanın açık anahtarıyla veya parmak iziyle
  (SHA-256) sabitlemeli, sertifika yenilemesi için bir geçiş listesi taşımalıdır; görünen ad tek ölçüt olmaz.
- **İmzalı bildirim yeniden oynatılabilir** (6. madde). Bu kabukta bildirim kabuğa bir köprü komutuyla
  (`spike_update_manifest`) gelir; kökendeki her betik onu istediği metinle çağırabilir. İmzalı bildirimde süre ve sıra
  yoktur: T6'nın "geri çekme"siyle geri çekilmiş bir sürümün doğru imzalı bildirimi sonsuza dek geçerli kalır, sayfa
  betiği (kökende bir XSS ya da önbellekte kalmış eski bildirim) onu kabuğa verebilir, kabuk çalışandan yeni olduğu sürece
  geri çekilmiş sürümü indirip kabul eder. `m4-updates-server` ve `m4-desktop-update` için: imzalı bildirim veriliş zamanı
  ve bitiş zamanı (ya da kabuğun saklayıp hiç geri gitmediği bir sıra numarası) taşımalı, kabuk süresi geçmiş bildirimi
  reddetmeli; güncelleme turunun olumsuz durumlarına yeniden oynatma eklenmeli. Bildirimi sayfa yerine kabuğun kendisi
  çekerse köprü komutu da kalkar.
- **Playwright indirmeleri ele geçirir** (5. madde); `Browser.setDownloadBehavior { behavior: 'default' }`.
- **WebView2 süreçleri kabuktan sonra bir süre yaşar** ve profili yazar; aynı profille hemen açmadan ya da profili
  kopyalamadan önce bırakılmasını bekle (düzenek bekliyor).
- **Chromium 127.0.0.1'i proxy'siz gönderir**; yerel sınamada `<-loopback>` gerekir, PAC'te bunun yolu yoktur.
- `additional_browser_args` wry'ın varsayılanını ezer: `--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection`
  elle yeniden eklenmeli. Farklı argümanlı WebView2 örnekleri ayrı profil klasörü ister.
- Pencereyi `visible(false)` ve `focused(false)` ile kur; `show()` o zaman odak çalmaz (`SW_SHOWNOACTIVATE`).
- Pencere durumu fiziksel pikseldir; farklı ölçekli ekranlar arasında taşınma sınanmadı.
- Düğüm Negotiate açıkken giriş sayfası sessiz Windows girişini dener; geliştirme makinesinde düğümü Negotiate kapalı
  çalıştır, yoksa pencere makine kullanıcısının kimliğiyle yanıt verebilir.

Önemli ayarlar: `disable_drag_drop_handler()`, `data_directory(<profil>)`, `additional_browser_args(...)`,
`on_navigation` (iki köken), `on_new_window` (reddet, adresi kabuğa ver), `on_download` (hedefi kabuk seçer),
`on_page_load` (`Started` = `ContentLoading`; bu kabuk kökeni burada sabitler, gerçek kabuk için kural açıktır: "T1"
satırı), `CapabilityBuilder::remote(<köken>/*).local(false)`, tek örnek eklentisi.

Farklı yapacaklarım: kökeni sabitleme ve yetki vermeyi ilk `ContentLoading`'de yapmak yerine hata olmayan sayfada ve düğümden
ya da yapılandırmadan gelen `PublicUrl`'le karşılaştırarak yapmak (yönlendirme zincirine güvenmek yerine; "T1" satırı); güncelleyicide doğrulanan
dosyayı aynı tanıtıcı açıkken `msiexec`'e vermek (B'de sınanacak); bellek bütçesini planla birlikte yeniden konuşmak
(çalışma kümesi toplamı paylaşılan sayfaları birden çok sayar; özel bayt 292 MB).
