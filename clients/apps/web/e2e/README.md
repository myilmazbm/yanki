# Uçtan uca akışlar (`m3-quality`)

Web uygulamasının akışları gerçek bir düğüme karşı, kurulu Microsoft Edge'de koşar. Akışların listesi ve neyi sabitledikleri:
`flows.md`. Gerçek tarayıcıda Negotiate, OIDC ve LDAP girişinin laboratuvar denetimi: `lab-signin.md`.

```bash
cd clients && pnpm install --frozen-lockfile
pnpm --filter @yanki/web e2e                     # bütün akışlar
pnpm --filter @yanki/web e2e reconnect tabs      # adında bu sözcükler geçen akış dosyaları
```

Windows'ta koşar (düğüm `yanki.exe`, veritabanı LocalDB). Gerekenler: .NET SDK (`global.json`), SQL Server Express LocalDB,
`sqlcmd`, kurulu Edge. Hiçbir şey indirilmez: `playwright install` çalıştırılmaz, Playwright paketlerinin kurulum betiği
yoktur, tarayıcı `msedge` kanalıyla sürülür.

## Bir koşu ne yapar

`rig/global-setup.ts` (Playwright'ın genel hazırlığı), sırayla:

1. Önceki koşulardan sahibi ve bekçisi ölmüş ne kaldıysa siler (`rig/run-state.ts`, `sweep`).
2. Koşunun klasörünü açar (`%TEMP%\yanki-web-e2e-<checkout>\runs\<koşu>`; `YANKIE2E_WORK` ile başka yer) ve koşucu
   ölürse temizleyecek bekçiyi ayrı süreç olarak başlatır (`rig/watchdog.ts`). Çalışma kökü checkout'a göredir
   (`<checkout>`: checkout yolunun küçük harfli SHA-256'sının ilk 12 onaltılık hanesi): makinedeki iki checkout ya da
   worktree aynı derlemeyi paylaşmaz.
3. Web uygulamasının üretim derlemesini (`vite build`, `rig/web-build.ts`; `clients/tools/web-perf` de bunu kullanır)
   ve `yanki.exe` ile `yanki-seed`'i bu checkout'tan derler (`dotnet build`, artımlı; yapılandırma `YANKIE2E_CONFIGURATION`,
   varsayılan Debug). Koşu web derlemesinin bir kopyasını sunar (A6 ve A16 onu değiştirir). Web derlemesi çalışma kökünün
   `build\web` klasöründedir ve yanında hangi kaynaktan yapıldığının kaydı durur (`build\web.source.json`: checkout,
   commit, commit'ten farklı dosya sayısı ve kaynağın özeti; özet uygulamanın ve paketlerin testler ve akışlar dışındaki
   dosyalarından ve kilit dosyasından çıkar, commit'lenmemiş değişiklikler dahil). Her koşu logda hangi kaynağın derlemesini
   sunduğunu bir satırla söyler (`web build made from …` ya da `web build reused, built from …`).
   Aynı anda **M3'ün web derlemesini** hazırlar (`rig/old-build.ts`, A16'nın eski sekmesi): pilotun M3 derlemesinin commit'i
   (`M3_COMMIT`) `git archive` ile depodan çıkarılır (checkout ve worktree yok), kendi kilit dosyasıyla kurulur (paketler
   çalışma alanının deposundan) ve kendi Vite ayarıyla derlenir; yalnız çıktısı çalışma kökünün `old-builds\<commit>`
   klasöründe, her dosyanın SHA-256'sını taşıyan kaydıyla kalır. Kayıt commit'i söylemiyorsa ya da bir dosya kayda uymuyorsa
   kopya silinir ve yeniden derlenir; yarıda kalan derleme bitmiş sayılamaz (adı ekli bir klasörde yapılır, en son yerine
   taşınır). İlk derleme bu makinede ~31 sn, sonraki koşularda denetim ~0,1 sn. Derlenemezse yalnız A16 bu nedenle düşer;
   commit'i olmayan sığ bir klon (CI'da `fetch-depth`) bunu söyler.
4. Kendi LocalDB örneğini (`YankiWebE2E-<koşu>`) ve dosyaları koşu klasöründe olan veritabanını kurar. Paylaşılan
   `MSSQLLocalDB` kullanılmaz: makinedeki öteki paketlerin yükünden ve adlarından ayrıdır, koşunun sonunda örnekle birlikte
   bütünüyle silinir.
5. `yanki-seed run` ile şemayı, `RIG_USERS` (`rig/rig-info.ts`) kadar yük kullanıcısını (`load-000000` …, uydurma) ve her birinin
   oturumunu yazar; oturum
   belirteçleri koşu başına üretilen sırdan türer (`YANKILOAD_RUN_SECRET`, `docs/load-tools.md`), hiçbir yere yazılmaz,
   düğümün ortamına girmez. Kullanıcı 0 kurum yöneticisidir.
6. Düğümü başlatır: `--environment Production`, roller `api,worker,search`, yalnız `127.0.0.1` üzerinde boş bir port,
   `PublicUrl` o adres, web klasörü koşunun kopyası, indeks, veri ve log klasörleri koşu klasöründe (ProgramData'ya bir şey
   yazılmaz). Üretimin içerik güvenliği politikası ve öteki başlıklar olduğu gibi uygulanır. İki ayar farkı: kapanan
   dakikanın metrikleri 60 sn yerine 10 sn içinde yazılır (`Yanki:Operations:MetricsFlushIntervalSeconds`, seçeneğin en
   küçüğü; satır yine dakikalıktır), B10 düğümün ilk dakikasını en çok ~70 sn bekler; kayıp denetimi pilottaki gibi açıktır
   (`Yanki:Operations:LossAuditEnabled`, varsayılanı kapalı), B12 bir kişinin denetimini panele kadar izler. Uygulama ilk
   denetimini oturum listesi geldikten 1–3 sn sonra koşar; akış bunu kısaltan bir kapı kullanmaz, tamamlanmayı bekler.

Akış bir kişiyi tarayıcı bağlamı olarak açar ve tohumlanmış oturumu çerez olarak koyar (giriş formları geçilmez; dizin
yok). Sunucunun tuttuğunu aynı kişinin belirteciyle HTTP API'den okur.

Koşu bitince (başarılı ya da başarısız) düğüm durdurulur, LocalDB örneği ve koşu klasörü silinir. Düğümün logu
çalışma kökünün `results/node-logs` klasörüne, sınama düğümününki `results/node-logs-test` klasörüne kopyalanır (belirteç,
mesaj gövdesi, kişisel veri taşımaz). Koşucu
öldürülürse bekçi aynısını yapar; ikisi birden öldürülürse bir sonraki koşu başında silinir. Sonuçlar ve hata ekran
görüntüleri çalışma kökünün `results/flows` klasöründedir (checkout'ın dışında; CI'da yüklenecek klasör budur).
İz kaydı (trace) oturum çerezini taşıdığı için yalnız `YANKIE2E_TRACE=1` ile tutulur ve yüklenmez.

**Düşen bir akış aygıtları için ne bırakır** (`rig/device-record.ts`, `m5-rig-device-evidence`): her sayfanın her
`getUserMedia` ve `getDisplayMedia` çağrısı saatiyle, istenenin yalnız adlarıyla (ses, görüntü, kısıt adları; değerleri,
aygıt kimliği ve etiketi yok), verdiği parça türleriyle ya da tarayıcının hata adı ve metniyle; verilen bir parçanın
kendiliğinden bitişi; sayfanın sunucuya gönderdiği `operation_failed` bildirimlerinin gövdesi. Bunlar `[e2e] devices before
the failure` satırları olarak yazılır ve sınamaya `devices` adıyla eklenir; geçen akış hiçbir şey yazmaz. Düşen bir koşunun
LiveKit logu, aşağıdaki kuyrukların süzgecinden geçirilip bütünüyle `results/livekit-logs/<koşu>.txt`'ye konur (sonraki koşu
üzerine yazmaz; CI yüklemez). Mikrofon açılırken kameranın `NotReadableError: Could not start video source` ile hemen
reddinin bilinen nedeni Windows oturumunun kilitlenmesidir: Chromium, oturum kilitlenirken açık olan tarayıcıda kilit
kalkana dek yeni kamera başlatmaz; bunu bir anahtar değiştirmez: kilitlenme anına denk gelen akış düşer ve yeniden koşulur.

**Kilitli oturum ve `--disable-gpu`** (`m5-rig-locked-session`): oturum kilitli kaldıkça tarayıcının görüntü yakalama süreci,
kamera açıldıktan yaklaşık bir saniye sonra ekran sürücüsünde çöküyor (`0xC0000005`) ve her kamera "kendiliğinden bitiyordu".
Bu yüzden akışların bütün tarayıcıları (kişiler, konuklar, yabancılar, ekran paylaşanlar) ve masaüstü düzeneğinin arama
senaryolarındaki Edge, CI koşucularında olduğu gibi grafik işlemcisi olmadan çizer (`flows/fixtures.ts`, `drawing`). Bu
anahtarı **taşımayanlar** ölçüm sürücüleridir: masaüstü düzeneğinin `measure-calls`'ı, uzun koşular (`rig/long.config.ts`,
`drawing: 'hardware'`) ve `clients/tools/web-perf`; onlar kaydedildikleri grafik yolunu korur, medya ölçümü de yalnız oturum
koşunun başından sonuna dek açıksa geçerlidir (kilitli oturumda başlatılan ölçüm, geçse bile sayılmaz). Masaüstü düzeneğinin
arama senaryolarında (`harness/call.ts`) kabuğun kendi WebView2'si de anahtarı taşır: anahtarsızken, oturum kilitliyken
kabuğun kamerası Edge'e ulaşmıyor ve gerçek arama senaryolarının hepsi `edge shows shell's video` beklerken düşüyordu;
`measure-calls` kabuğu kendi başlatır ve anahtarı taşımaz. `call-tray`'in son denetimi kilitli oturumda ayrı bir nedenle
(küçültülmüş pencere geri gelince görünmeyen bir `IME` penceresi) düştü; oturum açıkken koşulana dek nedeni bilinmiyor.

İki sayfanın aygıtlarını aynı anda açan deneme `flows/device-pairs.long.ts`'dir: elle koşar, hiçbir standart koşuda ve
CI'da yoktur; saatler sürdüğü için `YANKIE2E_PAIRS` ya da `YANKIE2E_CALLS` verilmedikçe uzun koşularda da atlanır.

## Gerçek medya (`m5-e2e-rig`)

Arama akışları gerçek bir medya sunucusuna ve tarayıcının sahte aygıtlarına karşı koşar (`docs/m5-plan.md` K3, T18).
Medya sunucusu ürünün kurulum betiğinin sabitlediği LiveKit sürümüdür (`deploy/livekit/Get-LiveKit.ps1`: sürüm ve SHA-256
yalnız orada yazılıdır). Akış koşusu hiçbir şey indirmez; ikilinin yolunu `YANKIE2E_LIVEKIT` verir:

```powershell
# Bir kez: resmî sürüm sayfasından indirir, SHA-256'yı sürümün checksums.txt'si ve sabitle denetler, klasöre koyar
pwsh -NoProfile -File clients/apps/web/e2e/rig/fetch-livekit.ps1 -Folder <checkout dışında bir klasör>
#   ya da daha önce indirilmiş arşivden (ağ yok): ... -Folder <klasör> -SourceDir <arşivin klasörü>
$env:YANKIE2E_LIVEKIT = '<klasör>\livekit-server.exe'
pnpm --filter @yanki/web e2e
```

Değişken yoksa medya akışları atlanır (koşunun başında tek satır söyler) ve öteki akışlar bugünkü gibi koşar. Değişken bir
dosya göstermiyorsa, ikili sabitlenen sürüm değilse ya da yanındaki `livekit-server.exe.sha256` yoksa veya ikilinin
SHA-256'sı onunla aynı değilse medya isteyen akış nedeniyle düşer. O dosyayı betik yazar: arşivi doğruladıktan ve açtıktan
sonra ikilinin kendi özetini; klasörde önceden duran bir ikiliyi sürümü doğru diye olduğu gibi almaz (`-Force`). Düzenek
ikiliyi her başlatmadan önce yeniden özetler.

**Ne zaman ve nasıl başlar** (`rig/media.ts`): koşunun ilk medya isteyen akışında, koşu başına bir kez; medya istemeyen
akışlar bunun bedelini ödemez. Aynı anda çağıran işçiler ikinci bir başlatma yapmaz: ilki koşu klasöründe `media.lock`'u
dışlayıcı olarak alır, ötekiler onun `media.json`'unu bekler (en çok 180 sn). LiveKit ve medya düğümü onları başlatan test
işçisinden bağımsız başlar: Windows'ta ayrık olmayan alt süreç başlatanıyla ölür; bir akış beklenmedik düşüp
Playwright yeni bir işçi açtığında sonraki medya akışları aynı medya bölümünü kullanır (durdurma süreç kimliğiyledir).
LiveKit ayrık (`detached`) başlar; medya düğümü ise kısa ömürlü bir Windows PowerShell'in açtığı gizli, kendine ait bir
konsolla (`rig/console.ts`, `m5-e2e-api-restart`): işçiden yine bağımsızdır, ama ayrık süreçten farklı olarak düzenli de
durdurulabilir (kendi konsolunda Ctrl+C: boşaltma, sonra çıkış; `Yanki.Cluster`'ın `Native.Interrupt`'ı gibi). D11 düğümü
böyle ve bir de öldürerek yeniden başlatır (`restartMediaNode`); konsol çıktısı tutulmaz, düğümün kendi logu tutulur. Sırayla: koşunun LocalDB örneğinde medya düğümünün kendi veritabanı ve aynı tohumlanmış
kişiler; koşu için üretilen LiveKit anahtarı ve sırrı; ürünün kendi `yanki media-node set-key` işleyicisiyle düğüm anahtarı
(sır standart girdiden; ürünün komutu yükseltilmiş yerel yönetici ister: süreç öyleyse, CI koşucusunda olduğu gibi, düzenek
ürünün komutunu `yanki.exe media-node set-key` olarak kendisi koşar; geliştiricinin kabuğu öyle değildir ve orada sınama
düğümü `yanki-testnode --testnode-media-set-key` aynı işleyiciyi yalnız yetki denetimi değiştirilmiş olarak koşar, ürünün
kendi testlerinin yaptığı gibi; denetim ürününkiyle aynıdır, `WindowsPrincipal.IsInRole(Administrator)`, ve log hangi
yolun koştuğunu yazar; medya düğümünün kendisi `yanki.exe`'dir); LiveKit düz bir alt süreç olarak (hizmet değil);
sonra medya düğümü yapılandırılmış üçüncü düğüm. LiveKit'in bütün dinleyicileri `127.0.0.1`'dedir (sinyal ve HTTP boş bir
TCP kapısında, medya boş bir UDP kapısında, `rtc.tcp_port: 0` ile ICE/TCP kapalı, TURN kapalı, dış adres aranmaz:
`docs/spike-media.md` §1). Katılan sayfaya verilen tek ICE sunucusu da loopback'tedir (`rtc.stun_servers`: `127.0.0.2`,
medya kapısının numarasıyla; orada kimse yanıt vermez): yazılmasa LiveKit, TURN kapalıyken, sayfalara internetteki genel
STUN sunucularını verirdi. Her sayfanın eş bağlantılarının ICE sunucuları okunur ve loopback dışında biri akışı düşürür
(`rig/ice-guard.ts`). LiveKit başladıktan hemen sonra sürecin soketleri okunur ve loopback dışında bir soket varsa durdurulur.
Oda kuralları kurulumunkilerdir: `deploy/livekit/livekit.yaml`'ın `room` ve `token_revocation` blokları olduğu gibi alınır
(odayı yalnız ürün kurar, oda süreleri, belirteç iptali; `m5-e2e-calls`).
Düğüm bir kurulumdaki gibidir: `Yanki:Media:Nodes:0` (`media-1`, LiveKit'in adresi), anahtar halkası SQL'de ve DPAPI-NG ile
bu hesaba korumalı (`Yanki:Identity:KeyRing:ProtectionDescriptor=LOCAL=user`; kurulumda düğümlerin grubu), LiveKit'in
webhook'u düğümün `/internal/livekit/webhook/media-1` ucuna, arama işleri çalışır, tarayıcı LiveKit'e yalnız düğümün
`/media/media-1` vekilinden ulaşır. Anahtar ve sır LiveKit'e ortam değişkeniyle (`LIVEKIT_KEYS`) verilir; diskte yalnız
koşu klasöründe (`livekit/room-service.json`, düzeneğin kendi oda okumaları için) bulunur, koşuyla silinir, sonuçlara
kopyalanmaz, hiçbir loga yazılmaz. Medya sunucusu ve medya düğümü koşunun sonunda (başarılı, başarısız ya da yarıda
kesilmiş: kapanış, bekçi, sonraki koşunun süpürmesi) durdurulur: önce durum dosyasındaki süreç kimlikleriyle, sonra komut
satırında koşu klasörünün `livekit` ya da `node-media` yolunu taşıyan her `livekit-server.exe` ve `yanki.exe`. Medya
düğümünün logu `results/node-logs-media`'ya kopyalanır; LiveKit'in logu (info düzeyinde katılımcı kimliklerini, oda
adlarını ve oda hizmeti çağrılarında anahtarın adını yazar; sırrı ve belirteçleri yazmaz) koşu klasöründe kalır ve onunla
silinir; yalnız düşen bir koşununki süzülerek saklanır (yukarıda).

**Akış ne yazar:**

- Medya düğümündeki kişi: `person(n, { node: 'media' })`. Bağlamı sahte aygıtlı ayrı tarayıcıdadır (`MEDIA_BROWSER_ARGS`:
  kurulu Edge, başsız, `--use-fake-device-for-media-stream`, `--mute-audio`, `--allow-loopback-in-peer-connection`,
  yukarıdaki nedenle `--disable-gpu`);
  kamera ve mikrofon bağlama izin olarak verilir (ekranda soru yok). `--use-fake-ui-for-media-stream` konmaz: bir ekran
  yakalaması kendiliğinden "evet" almasın (ekran paylaşımı akışı kendi tarayıcısını `--auto-accept-this-tab-capture` ile
  açar, `docs/spike-media.md` §9). Bildirim izni verilmez. İkinci kişi aynı çağrıyla açılır; her biri kendi bağlamıdır.
- Sunucunun görüşü: `serverAs(n, 'media')` ya da kişinin `api`'si. Düğümün adresi ve LiveKit'in süreci: fikstür
  `media.node()` (`nodeUrl`, `liveKitPid`).
- Atlamak: dosyanın başında `test.skip(mediaSkipReason() !== null, …)` (C1 gibi).
- Çözülen görüntü: uzak karonun kendi `<video data-call-video="<kişinin kimliği>">` öğesinin
  `getVideoPlaybackQuality().totalVideoFrames` sayısı ve `videoWidth`'i (`first-call.flow.ts`, `decodes`): kare sayısı
  bir süre sonra yine artmalı (donmuş ilk kare saymaz). Kendi karosu (`data-call-video="self"`) uzak görüntünün kanıtı
  değildir.
- LiveKit'in kendi gördüğü: `liveKitRooms(runDir)` (oda hizmetinin `ListRooms`'u; oda adı aramanın kimliğidir),
  `nonLoopbackSockets(liveKitPid)` (boş olmalı).
- Çalan arama mikrofon açık, kamera kapalı bağlanır (`m5-call-relocate`): görüntü isteyen akış kamerayı açar.
- Tarayıcı konsolu başarısız bir medya WebSocket'inde belirteçli adresi yazar ve iz kaydı istekleri tutar: iz yalnız
  `YANKIE2E_TRACE=1` ile tutulur, konsol kaydedilmez.
- Gerçek arama akışlarının yardımcıları (`flows/calls-real.ts`, `m5-e2e-calls`): sayfanın kendi WebRTC istatistiği
  (`watchPeers` sayfanın `RTCPeerConnection`'larını kurucuda yalnız hatırlar; `mediaReading`, `keepsRising`, `standsStill`:
  alınan ses enerjisi, çözülen kare, sesin kodeki), pencere, zil, kart ve bant bulucuları ve **medya sunucusunun yeniden
  başlaması**: `restartLiveKit(runDir, kesinti)` koşunun kendi LiveKit'ini (durum dosyasındaki süreç kimliğiyle, başka hiçbir
  şeye dokunmadan) çöker gibi durdurur, istenen süre bekler ve aynı ikiliyi (özeti yeniden denetlenir), yapılandırmayı,
  kapıları ve anahtarı kullanarak, ilk başlatmanın aynı işleviyle (`rig/media.ts`, `launchLiveKit`: ayrık, yani yeniden
  başlatmayı yapan işçi düştüğünde de yaşar) yeniden başlatır; yeni süreç durum dosyasına ve `media.json`'a yazılır, böylece kapanış,
  bekçi ve süpürme onu da durdurur; loopback dışında soket açarsa durdurulur. Fikstürün `media.node()`'u LiveKit'in o anki
  sürecini verir.

**Yalnız medya akışları** (`YANKIE2E_FLOWS=media`, `rig/flow-selection.ts`): bir akış dosyası, başında
`mediaSkipReason()` ile kendini atlıyorsa medya akışıdır; onu ikilisiz koşuda atlatan satır, medyalı koşuda seçen
satırdır, ayrı bir liste yoktur. Bu ayarla yalnız o dosyalar koşar, M3'ün web derlemesi (A16) yapılmaz; değişken yoksa
ayar reddedilir (her şey atlanıp koşu yeşil bitmesin). İşaretsiz olup medya düğümünü doğrudan kullanan bir akış dosyası
(`node: 'media'`, `serverAs(…, 'media')`, `media.node()`, `liveKitRooms`, `restartLiveKit`, `YANKIE2E_LIVEKIT`'in kendisi)
iki ayarda da koşu başlamadan reddedilir; işaretsiz ama medyayı bir yardımcıdan isteyen bir akış ikilisiz koşuda medya
bölümü kurulamadığı için düşer. Taramanın göremediğini bütün akışların koşusu sonunda `rig/media-skip-guard.ts` yakalar:
ikili yok diye atlanan (atlama metni `YANKIE2E_LIVEKIT`'i anar, `mediaSkipReason()`'ınki gibi) ama dosyası işaretsiz bir
sınama, örneğin atlamayı bir yardımcıdan alan, koşuyu adıyla düşürür. Böylece hiçbir medya akışı iki koşunun ikisinin de
dışında kalamaz; tek istisna, değişkene bakıp onu anmayan bir metinle atlayan bir yardımcıdır (yazmayın).

### CI'da (`m5-ci-media`)

- `ci.yml`'nin `e2e` işi bütün akış dosyalarını ikilisiz koşar: medya akışları orada kendini atlar.
- `ci.yml`'nin `e2e-media` işi ikiliyi `rig/fetch-livekit.ps1` ile resmî sürümden alır (arşivin SHA-256'sı sürümün
  `checksums.txt`'si ve sabitle hiçbir şey açılmadan önce denetlenir; başka bir şey indirilmez, önbellek yok) ve medya
  akışlarını `YANKIE2E_FLOWS=media` ile koşar. Yalnız doğruluk: koşucuda ölçülen hiçbir sayı bir sınırla karşılaştırılmaz.
- Masaüstü iş akışının "The shell in a real call" adımı kabuğun gerçek arama senaryolarını aynı biçimde alınan ikiliyle koşar
  (`clients/apps/desktop/README.md`, "Gerçek arama").
- **Medya akışlarının işi 2026-12-20'den beri sayılır** (koşucuda üst üste üç kez yeşil: 19 akış, 12,5 dakika): bir hata
  koşuyu kırmızıya çevirir. **Kabuğun gerçek arama adımı 2026-12-21'den beri sayılır** (art arda üç yeşil koşudan
  sonra; ondan önce `call-real` bir kez düşmüştü, yinelenmedi).
- Tanı logdan yapılır: getirme adımı arşivin doğrulanmış özetini, ikilinin bildirdiği sürümü ve ikilinin kendi özetini;
  iş Edge'in ve Node'un sürümünü; düzenek ilk medya akışından önce ikilinin yolunu ve özetini, sürüm satırını, LiveKit'in
  dinlediği kapıları ve anahtarı hangi yolun koyduğunu yazar; düşen akışın nedeni Playwright'ın listesindedir.
- `YANKIE2E_MEDIA_TAIL` bir klasör adıysa düzenek medya bölümünü durdururken (`stopMedia`, koşu başına bir kez) LiveKit'in
  ve medya düğümünün logunun son 80 satırını oraya yazar (`<koşu>-livekit.txt`, `<koşu>-media-node.txt`), süzülmüş olarak:
  koşunun anahtar adı ve sırrı, JWT biçimli her dize, `access_token`/`token` sorgusunun ve `Bearer` başlığının değeri
  `<redacted>` olur ve ilk satır kaç değerin değiştirildiğini söyler. İşler bunları yalnız bir hatadan sonra basar,
  **yüklemez**: LiveKit'in logu info düzeyinde katılımcı kimliklerini, oda adlarını ve oda hizmeti çağrılarında koşunun API
  anahtarının adını yazar (bu makinede bir C1 koşusunun son 80 satırında 11 kez, hepsi bir `apiKey` alanı: dokuzu oda
  hizmeti çağrılarında, ikisi katılımcının bağlantı satırında); sırrı ve belirteçleri yazmaz. Adımın süre sınırında öldürülen (asılan) bir koşu kapanışa varmaz: o zaman işler aynı süzgeçle
  iş kökünde kalan koşu klasörlerini okur (`rig/keep-media-tails.ts`; Playwright'ın `globalTimeout`'u yardım etmez, kapanışı
  aynı, geçmiş süreye karşı yarışır), bekçi de temizlerken aynı kuyrukları bırakır. Bir hatada `e2e-media` işi
  `results/flows`, `results/node-logs` ve `results/node-logs-media`'yı, kapanışa varmamış bir koşununsa klasöründeki
  `logs*` klasörlerini yükler; iz kaydı kapalıdır. Masaüstünden hiçbir şey yüklenmez.

**Süre:** bu makinede (paylaşılan, sıcak derleme) medyayı başlatmak ~7 sn (veritabanı ve tohum ~3 sn, anahtar ~2 sn,
LiveKit ve düğüm ~2 sn), C1'in kendisi ~7 sn: medyalı bir koşu ~14 sn uzar.

## Süre

Bu makinede (16 çekirdek, öteki paketlerin derlemeleriyle paylaşılan): bütün koşu M3'te yaklaşık 3 dk idi (27 akış); bugün 71 akış (23'ü gerçek medyalı) medyayla yaklaşık 19 dk sürer (gerçek medyalı akışlar 5 sn–1,9 dk; D6–D8 medya sunucusunu, D11 iki kez düğümü yeniden başlatır ve ürünün 45 sn'lik süresini ve mutabakatı bekler). Hazırlık yaklaşık
20 sn (web derlemesi 9 sn, artımlı sunucu derlemesi 2 sn, LocalDB 2 sn, tohum 2 sn, düğüm 1 sn); akışların her biri 1–7 sn;
bilinen kusuru `test.fail` ile sabitleyen akışlar beklenen öğe gelmediği için zaman aşımına kadar ~16 sn sürer.
`YANKIE2E_SKIP_BUILD=1` son derlemeleri yeniden kullanır: sunucunun ikilileri bu checkout'un kendi `bin` klasöründedir; web
derlemesi ise yalnız aynı kaynaktan yapılmışsa yeniden kullanılır, değilse koşu nedenini söyleyip yeniden derler (kaydı
olmayan ya da başka bir ağacın derlemesi asla sunulmaz).

## Akış yazarken

- Öğeler rol ve erişilebilir adla bulunur; adlar uygulamanın kendi kataloglarından gelir (`flows/text.ts`), kelime
  değişirse akış izler.
- Sabit süre beklenmez (`waitForTimeout` yok); beklenen şeyin görünmesi ya da `expect.poll` beklenir.
- Kayıp ve çift ekranla birlikte sunucunun tuttuğuyla denetlenir (`serverHistory`).
- Her akışın kendi kişileri vardır (`flows/people.ts`); bir akış başkasının sohbetini görmez, başkasının oturumunu bitirmez.
- Bağlantı kesmek: `person(n, { cuttable: true })` ve `cut()` / `restore()`; uygulamanın WebSocket'i bir Playwright
  rotasından geçer ve kesilince anormal kapanır (`setOffline` açık WebSocket'i kapatmaz). `deafen()` düğümün çerçevelerini
  ve HTTP yanıtlarını düşürür (istek düğüme varır, yanıtı gelmez; yalnız soket düşseydi uygulamanın HTTP üzerinden
  uzlaşması, ör. kayıp denetiminin doldurması, kaybolan çerçevenin söylediğini öğrenirdi), `hold()` iki yönü de bekletir (takılan bağlantı: soket açık kalır, hiçbir şey geçmez; `restore` sırayla bırakır,
  arada kapanan soketin çerçevesi düğüme hiç varmaz).
- Medyalı bir kişinin bağlantısını kesmek: `guest(n, { cuttable: true })` (`flows/meetings.ts`); ayrıca sayfanın eş
  bağlantılarını da kapatır (çevrimdışı anahtarı WebRTC'ye ulaşmaz). Kesilebilir konuk **kendi tarayıcı sürecindedir**:
  Playwright'ın çevrimdışı anahtarı (`setOffline`, CDP `Network.emulateNetworkConditions`) tek bir bağlamı hedefler, ama
  aynı tarayıcı sürecindeki başka kişilerin sayfalarını da tıkıyordu (medya sunucusunun iletileri, kendi medyaları ve
  uygulamanın soketi onlarca saniye gecikiyordu; bire bir aramada kalan taraf bu yüzden medya oturumunu kaybediyordu,
  `m5-calls-peer-cut`). Aynı kesinti ayrı süreçte ötekilere dokunmaz. Bu yüzden `person(n, { cuttable: true })` de kendi
  tarayıcı sürecini alır (`pair(..., { cuttable: true })` iki kişiye birer süreç); kesilemeyen kişiler ortak tarayıcıda
  kalır.
- Tarama sonucunu tutmak (sınama düğümü): `verdicts.hold()` / `verdicts.release()` (fikstür). Tutulurken sınama düğümünün
  sahte tarayıcısı sonuç vermez (`--scan-hold-file` ile verilen dosya var oldukça bekler); akış dosyayı "taranıyor"
  görür, bırakınca sonucun canlı geldiğini görür. Her akıştan sonra fikstür bırakır; unutulan tutma da düğümde bir dakikada
  kendiliğinden biter, sonraki akışları durduramaz.
