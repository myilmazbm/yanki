# Arama ölçümleri (`m5-measure-calls`)

M5'in gerçek tarayıcı, masaüstü kabuğu ve gerçek medya sunucusu isteyen çıkış satırlarının ölçüm sürücüsü
(`docs/m5-plan.md` 1.3'ün 2., 3., 5. ve 6. satırları, §6'nın kuralları). Kayıt: `docs/m5-measurements.md` (bölüm 4–7).
Sürücü masaüstü düzeneğinin senaryolarıdır (`harness/main.ts` onları başlatır); web akışlarının medya bölümünü
(`clients/apps/web/e2e/rig/media.ts`: düğüm, LiveKit, tohumlanmış kişiler) masaüstü düzeneğinin `callrig.ts`'i üzerinden
kullanır. Hiçbir şey indirmez, CI'da koşmaz.

## Dosyalar

| Dosya        | Ne yapar                                                                                                                                                                                                                                                                                                                                                                                                                             |
| ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `probe.ts`   | Sayfanın kendi söyledikleri ve "ilk çözülen ses / görüntü karesi" kararı. **Tarayıcı başlatmaz**: betik (`PROBE_SCRIPT`) sayfaya hangi bağlantı varsa onunla konur (burada Playwright; laboratuvarda DevTools kapısından `Page.addScriptToEvaluateOnNewDocument` ve `Runtime.evaluate`), okumalar düz JSON döner. `setupOf` iki sayfanın okumasından kurulum sürelerini çıkarır (iki makinede saat farkı `calleeOffset` ile verilir) |
| `parties.ts` | Kişiler: kurulu Edge'de (başsız, sahte aygıt, sessiz; kişi başına kendi süreci ya da toplantıda sekiz kişilik bir tarayıcının bir bağlamı) ya da kabuğun sınama derlemesinde (gizli başlar, ekranların dışında etkinleştirmeden gösterilir; kamerayı ve mikrofonu kabuğun kendi işleyicisi verir). Çizim kipini okur                                                                                                                 |
| `calls.ts`   | 2. ve 3. satır: art arda tam döngüler                                                                                                                                                                                                                                                                                                                                                                                                |
| `meeting.ts` | 5. ve 6. satır: 25 kişilik toplantı                                                                                                                                                                                                                                                                                                                                                                                                  |
| `machine.ts` | Koşu boyunca makine örnekleri (10 sn'de bir: işlemci, boş bellek, bizim ve başkalarının süreçleri)                                                                                                                                                                                                                                                                                                                                   |
| `livekit.ts` | Medya sunucusunun kendi görüşü (oda hizmetinin `ListParticipants`'ı, koşunun anahtarıyla)                                                                                                                                                                                                                                                                                                                                            |
| `index.ts`   | Senaryolar                                                                                                                                                                                                                                                                                                                                                                                                                           |

## Koşturmak

Gerekenler: `clients/`'ta `pnpm install --frozen-lockfile`; sunucu (`yanki.exe`, `yanki-seed`, `yanki-testnode`)
`YANKIE2E_CONFIGURATION` yapılandırmasıyla derlenmiş (kayıt Release'tir); kabuğun sınama derlemesi (`src-tauri`'de
`cargo build --release --locked --features test-run --target-dir target/test-run`); LiveKit'in sabitlenen sürümü ve yanında
özet dosyası (`clients/apps/web/e2e/README.md`, "Gerçek medya"). Çıkış klasörü depo dışında, koşunun kendi klasörüdür.

```powershell
cd clients/apps/desktop
$env:DESKTOP_OUT = '<koşunun klasörü>'          # profiller, kabuğun verisi, sonuçlar; kısa bir yol
$env:YANKIE2E_LIVEKIT = '<klasör>\livekit-server.exe'
$env:YANKIE2E_CONFIGURATION = 'Release'
$env:TEMP = $env:TMP = '<başka bir klasör>'  # toplantının ortak Edge'i geçici profilini buraya açar; DESKTOP_OUT'un içinde olamaz
node harness/main.ts measure-calls-web                 # 2. ve 3. satır, web–web: 100 döngü
node harness/main.ts measure-calls-shell-answers       # 2. ve 3. satır, kabuk yanıtlar: 100 döngü
node harness/main.ts measure-calls-shell-calls         # 2. satır, kabuk arar: 55 döngü
node harness/main.ts measure-meeting                   # 5. ve 6. satır, donanım çizimi
$env:MEASURE_DRAWING = 'software'; node harness/main.ts measure-meeting   # yazılım çizimi (WebView2 --disable-gpu)
```

Ayarlar (yalnız deneme koşusu için değiştirilir; kayıt varsayılanlarladır): `MEASURE_CYCLES` (döngü sayısı),
`MEASURE_VIEW_MINUTES` (görünüm başına süre, 10), `MEASURE_PUBLISHERS` (yayıncı sayısı, 24), `MEASURE_VIEWS`
(`grid,speaker,share,small`), yalnız tanı için `MEASURE_HANGUP` (`caller` | `callee`: her aramayı hep aynı taraf
kapatır), `MEASURE_MEDIA_SECONDS` (medya penceresi, 5), `MEASURE_DEVICE_LOG=1` (her döngüden sonra iki sayfanın aygıt
olayları `devices.jsonl`'a), `MEASURE_CALLEE_CAMERA_AT` (ms: yanıtlayan kamerasını kabulden bu kadar sonra açar ve aldığı görüntü o andan 3 sn boyunca donmaya karşı izlenir; `cycles.jsonl`'da `lateCamera`, özette `lateCameraFrozenAtCallee`). Düşen bir döngünün dökümünde (`cycles.jsonl`'ın son satırı, `seen[].devices`) sayfanın son
60 aygıt olayı vardır: `getUserMedia` istekleri ve tarayıcının kendi hata adı ve iletisi, her `MediaStreamTrack.stop`
çağrısı (hangi koddan geldiğiyle), kendiliğinden biten (`track-ended`) ve kaynağınca susturulan izler. Her senaryo `DESKTOP_OUT\<senaryo>\` altına ham dosyalarını yazar: `conditions.json`
(tarayıcı ve WebView2 sürümü, çizim, işlemci sayısı, LiveKit sürümü), `cycles.jsonl` (her döngü biter bitmez bir satır:
iki sayfanın bütün okumaları, kurulum süreleri, beş saniyelik medya, kapanış), `summary.json`, `meeting.json`,
`machine.json`; düzenek `DESKTOP_OUT\results\<senaryo>.json`'a sonucu yazar. Koşu bitince (ya da öldürülünce, düzeneğin
bekçisiyle) kabuk, tarayıcılar, düğüm, LiveKit ve LocalDB örneği kalmaz.

## Ne ölçülür

**Kurulum süresi (2. satır).** Başlangıç: yanıtlayan sayfanın kabul isteği (`POST /api/v1/calls/{id}/accept`), sayfanın
`fetch`'i çağırdığı an (istek sayfadan bu andan sonra çıkar). Bitiş: **iki yanda da** ilk çözülen ses ve ilk çözülen görüntü
karesi, sayfaların kendi `RTCPeerConnection` istatistiklerinden: sesin gizleme dışı çözülen örneği
(`totalSamplesReceived − concealedSamples > 0`), görüntünün `framesDecoded > 0`'ı. İstatistik önceki okuma bittikten 50 ms
sonra yeniden okunur; yazılan an koşulun ilk görüldüğü okumanın bittiği andır (üst sınır; bir önceki okumanın bitişi
alt sınır olarak ham dosyadadır). İki okuma arasındaki en büyük boşluk her aramada yazılır (çözünürlük). Tek saat: iki
sayfa da bu makinededir (`performance.timeOrigin + performance.now()`). Sayı, iki yanın geç kalanıdır (`both`); her yan
ayrıca yazılır.

**İlk kareden sonra donan görüntü.** İki sayfa da ilk çözülen görüntü karesinden sonra 3 sn daha (`FROZEN_WINDOW_MS`) aynı
50 ms'lik okumayı sürdürür; çözülen kare sayısının artmadığı en uzun aralık her aramada her yan için yazılır
(`cycles.jsonl`, `frozen`; iki okuma arasının çözünürlüğüyle). Bu aralığı 500 ms (`FROZEN_MS`) ya da daha uzun olan arama,
görüntüsü ilk karesinden sonra donmuş aramadır: `summary.json`'da yön başına `pictureFrozenAtCallee` ve
`pictureFrozenAtCaller` (sayı ve aralığın p50 / p95 / en kötüsü; ilk beş arama da sayılır). Saniyelik medya penceresinin
boş saniyesi (`callsWithMediaStall`) bu donmanın ancak bir kısmını görür: pencere iki yanın ilk sesi ve görüntüsünden sonra
başlar, bir saniyelik donma çoğu kez onun öncesine düşer.

**Kameranın yeri.** Çalan arama kamera kapalı bağlanır (P40 c). Arayanın kamerası çalarken açılır (yanıtlayanın
kabulünden itibaren çözülecek görüntü vardır); yanıtlayanın kamerasını düzenek, arama penceresi gelir gelmez açar.
Arayanın yanındaki "ilk görüntü" bu yüzden düzeneğin basışını ve kameranın açılışını içerir; kabulden yanıtlayanın kamera
istemesine kadar geçen süre (`calleeCamera`) ayrı yazılır.

**Çalma.** Arayanın davet isteğinin (`POST /api/v1/conversations/{id}/calls`) `fetch`'inden karşı cihazda zilin görünmesine
kadar: web'de gelen arama kutusunun (`[data-incoming-call]`) belgeye girdiği an; kabukta zil kabuğun bildirimidir
(pencere hiç önde değildir, T14 a): kabuğun kaydettiği bildirimin (`seam.ring`) anı.

**Döngü (3. satır).** Arar, çalar, yanıtlanır, iki yan kamerasını açar, iki yönde medya: art arda beş saniyenin her
birinde iki yan da ötekinden görüntü karesi ve ses örneği çözer (bu beş saniyeden önce gelen boş saniyeler, örneğin
ilk kareden hemen sonra alınan katmanın değişmesi, sayılır ve yazılır; 20 sn içinde beş iyi saniye gelmezse hata). Sonra
bir yan kapatır (döngüden döngüye sırayla); iki pencere kapanır; sunucu aramayı `ENDED`/`COMPLETED` tutar, iki kişinin
`GET /api/v1/calls`'u boştur, veritabanında açık arama (`calls.state < 2`) yoktur; LiveKit'in oda listesinde oda ve
`ListParticipants`'ta katılımcı yoktur; iki sayfada zil ve arama penceresi kalmamıştır. Her adımın sınırı 30 sn'dir. **Bir
hata koşuyu durdurur**; neden `cycles.jsonl`'in son satırında ve sonuçtadır. Özet her yönün ilk beş aramasını dışarıda
bırakır.

**Toplantı (5. satır).** Kabuk toplantıyı başlatır (sahibi), 24 kişi bağlantıyla katılır; her biri kamerasını (üç katman)
ve mikrofonunu açar, sonra kendi arama penceresini küçültür: küçük pencere görüntüye abone olmaz, yani yayıncılar yalnız
yayınlar ve ses alır (bu tek makinede 24 sayfanın kod çözmesi kabuğun ve kodlayıcıların işlemcisini paylaşırdı). Medya
sunucusu 25 kişiyi, 24 üç katmanlı kamerayı ve 24 mikrofonu tutmadan ölçüm başlamaz. Paylaşan yayıncı kendi Edge'indedir,
ötekiler sekizer bağlamlık Edge süreçlerinde: bir Edge süreci en çok 16 mikrofon akışı açar (16. bağlam mikrofonunu
alamadı). Kabuğun penceresi 1920×1080'dir, ekranların dışında (1200×800'de ızgaraya 16 değil 12 karo sığar). Kabukta ızgara, sonra konuşmacı
görünümü: beş saniyede ekrandaki her kamera kare gönderir ve çözülür, ekranda olmayan hiç kimseden görüntü baytı gelmez
(P43), herkesin sesi gelir. Bir yayıncı kendi sekmesini paylaşır (kendi Edge'inde, `--auto-accept-this-tab-capture`):
kabuk paylaşımı büyük gösterir ve çözer. Sahip denetimleri kabuğun katılımcı listesinden: biri susturulur (LiveKit
mikrofonu `muted` tutar), ortak sahip yapılır ve geri alınır (sunucu her birini tutar), en sonda biri çıkarılır (sunucu
koltuğu `REMOVED` tutar, LiveKit kişiyi bırakır). Kabuktan paylaşımın otomatik denetimi yoktur (P54): kişinin denetimidir.

**Bellek (6. satır).** Her görünüm (ızgara, konuşmacı, ekranda paylaşım, küçültülmüş pencere) `MEASURE_VIEW_MINUTES`
boyunca tutulur; sonunda kabuğun süreç ağacının özel çalışma kümeleri toplanır (M4'ün yöntemi, `budgets.ts`
`processTree`); okurken kabuğa hiçbir DevTools istemcisi bağlı değildir (Playwright bekleme boyunca ayrılır; pencere
ekranların dışında gösterilidir, sayfa `visible` kalır). Profilin bütün WebView2 süreçleri ağaçta olmalıdır. Sonra
görünüm yeniden denetlenir ve yayıncıların sağlığı okunur. Donanım ve yazılım çizimi ayrı koşulardır.

## Geçerli koşu

- **Yayıncıların sağlığı** (toplantı): her bekleme sonunda 10 sn boyunca her yayıncının kendi gönderim istatistiğinden:
  üç kamera katmanı vardır; etkin her katman hedef kare hızının en az %80'iyle gönderir (q ve h 20, f 30 kare/sn:
  livekit-client'ın ön ayarları; kameranın kendi hızıyla sınırlı, sahte kamera 20 kare/sn verir; paylaşılan ekranın
  katmanları yargılanmaz); hiçbir katmanın sınırlama nedeni işlemci değildir ve işlemci sınırlaması süresi
  artmaz; ses gönderilir. Kimsenin almadığı katmanı LiveKit durdurur (dynacast): etkin olmayan katman sağlıksızlık
  değildir, sayısı yazılır. Bir görünümün bekleyişi ancak 24 yayıncının hepsi sağlıklıyken sayılır; değilse makine bu
  sayıyı taşıyamıyordur ve kayıt bunu sayılarla söyler.
- **Makine**: 10 sn'lik her örnekte başkalarının süreçleri birlikte dört mantıksal işlemciye (bu makinenin sekizde biri) ya
  da fazlasına vardıysa örnek "bozulmuş"tur (`machine.ts`, `DISTURBED_PROCESSORS`; ilk sınır bir işlemciydi ve ilk koşunun
  örneklerinin %45'ini bozulmuş saydı: sahibin sanal makineleri ve sistemin hizmetleri sürekli bir iki işlemci kullanır).
  "Bizim" süreçler **süreç kimliğiyle** ayrılır: düzeneğin kendisi ve altındaki her süreç (tarayıcılar, kabuk ve
  WebView2'si, PowerShell sorguları), koşunun durum dosyasının tuttuğu düğüm, medya düğümü ve LiveKit ile başlattıkları,
  ve komut satırı koşunun kendi LocalDB örneğinin klasörünü anan `sqlservr`. Başkasının Edge'i, node'u, PowerShell'i ya da
  SQL Server'ı başkasınındır. Ada göre bizim sayılan tek süreç `WmiPrvSE`'dir (örnekleyicinin kendi sorgularına o yanıt
  verir; başkasının WMI sorgularına da yanıt verdiğinden dış yükün bir parçası orada hâlâ bizim sayılabilir). 2026-12-20'nin
  kayıtlı koşuları ayrımı süreç adıyla yapıyordu (kayıt, bölüm 4, bunun neyi gizleyebileceğini söyler). Kurulum süresi koşusu, sayılan aramaların %5'inden fazlası bozulmuş bir örneğin 10 sn
  yakınındaysa yinelenir; bellek bekleyişi, örneklerinin %10'undan fazlası bozulmuşsa yinelenir. Bozulmuş örnekler ve
  süreç adları ham dosyadadır; kayıt ad vermez.
- Hata alan koşu yinelenmeden önce nedeni bulunur ve kayda yazılır. Düşen döngü `cycles.jsonl`'e iki sayfanın arama
  pencerelerini, sorun cümlelerini, düğme durumlarını ve gönderilen ve alınan akışları yazar (konsol yazılmaz: bir medya
  soketinin adresi belirtecini taşır); `YANKIE2E_MEDIA_TAIL` bir klasörse düzenek LiveKit'in ve medya düğümünün logunun
  süzülmüş son satırlarını oraya bırakır (`clients/apps/web/e2e/README.md`, "CI'da").
