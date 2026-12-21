# M5 ölçüm kaydı

Durum (2026-12-14): kayıt açıldı. M5'in çıkış satırlarının hükmü kapanışta liderindir (`docs/m5-plan.md` 1.3, satır 14); bu
belge sayıları ve koşullarını tutar. Aşağıdaki tarihli bölümler ölçümün gidişidir ve tarihleriyle olduğu gibi durur.

## 1. M5 modülleri ürüne kaydedilince sıcak yol ve yeniden bağlanma dalgası (2026-12-14, `m5-integration`)

**Ne soruldu.** (a) `m5-integration`'ın kayıtları (aramalar, toplantılar, medya, sinyal vekili, arama işleri ve push modülü
`yanki.exe`'de; arama yok, push aboneliği yok, push kapalı, medya düğümü yapılandırılmamış: modüller boştadır) gönderim
yolunu, fan-out'u ve yeniden bağlanma dalgasını bozuyor mu (planın 1.3 madde 9'u ve "Sıcak yol" kuralı)? (b) P39 b: düğümlerin
dalganın ilk on saniyesindeki işlemci süresi, oturumları küme varlığına koyan pakette (`m5-push-presence`) baş tarafta yüksek
çıkmıştı ve açıklanmamıştı; üç ağaç karşılaştırılır.

**Ağaçlar.** T1 = `3422916e` (push varlığı birleşmeden hemen önceki `main`), TB = `6be6474f` (bu paketin tabanı: push varlığı
içinde, M5 modülleri ürüne kayıtlı değil), TH = bu paketin ucu (modüller kayıtlı ve boşta). Her ağaç kendi kaynağından
`Release` derlendi; düğümleri kendi aracı ve ikilisi başlattı.

**Koşullar** (bütün koşularda aynı; sayılar bu koşullar içinde tanılamadır, bir çıkış satırını kapatmaz):

- Makine: geliştirme makinesi, 32 mantıksal işlemci; **paylaşılır** (başka paketlerin süreçleri koşuyordu; ölçüm boyunca
  takımların bayrağı bu paketteydi, bayrağı almayan işler engellenmedi). Yük üreteci, iki düğüm ve SQL aynı makinede.
- Küme: iki `api` düğümü (`yanki-cluster`, küme bağlantısı açık, yalnız loopback), kendi LocalDB örneği (SQL Server 2025
  Express LocalDB), 6.200 tohumlanmış kullanıcı, 20.000 mesaj, bir adet 1.000 üyeli kanal; ölçümden sonra örnek silindi.
- Yük: tek `yanki-wsload` komutu (TH'nin aracı, her koşuda aynı): 6.000 istemci iki uca dağılmış, saniyede 1.000 bağlanma,
  30 sn ısınma, 120 sn kararlı durum, saniyede 300 sohbet mesajı (DM ve grup), saniyede 20 fan-out mesajı (1.000 üyeli kanala),
  kararlı durumun 60. saniyesinde bütün istemcilerin denetimsiz kopuşu ve yeniden bağlanması (yeniden bağlanma kendi
  0–2 sn'lik rastgele gecikmesiyle), 16 kaynak adresi. Üretecin zamanlayıcı gecikmesi p99 0,40–0,41 ms (bütün koşular).
- Sıra T1 TB TH TH TB T1; her dalgadan önce dört dakika bekleme (`m5-calls-finish`'in bulduğu port beklemesi).
- İşlemci süresi: iki düğüm sürecinin toplam işlemci süresi 250 ms'de bir okundu; "önce" dalgadan önceki 10 sn, "dalga" ilk
  10 sn; değer çekirdek cinsindendir (işlemci süresi / duvar saati). Küme çerçeveleri düğümlerin kapanıştaki ölçü dökümünden.

| Koşu | sohbet ack p99 | sohbet canlı p99 | fan-out ack p99 | fan-out canlı p99 | `Welcome` p50 / p99 / en kötü (dalga) | dalgada öteki sohbet ack p99 | düğüm 0 / 1 çekirdek, önce → dalga | iki düğüm toplamı, kararlı → dalga | varlık çerçevesi (düğüm başına) |
|---|---|---|---|---|---|---|---|---|---|
| T1-1 | 1,51 | 3,50 | 1,47 | 3,98 | 1.033 / 1.991 / 2.019 | 7,75 | 0,92 → 1,36 / 0,93 → 1,47 | 1,94 → 2,82 | 12.001 |
| TB-1 | 1,49 | 3,50 | 1,38 | 3,94 | 1.002 / 1.995 / 2.021 | 2,80 | 0,92 → 1,50 / 1,02 → 1,57 | 1,92 → 3,07 | 12.001 |
| TH-1 | 1,49 | 3,53 | 1,32 | 3,91 | 1.043 / 1.989 / 2.015 | 7,40 | 0,36 → 1,54 / 0,62 → 1,31 | 0,99 → 2,84 | 12.001 |
| TH-2 | 1,49 | 3,50 | 1,42 | 3,94 | 1.016 / 1.991 / 2.017 | 1,48 | 0,85 → 1,40 / 1,13 → 1,18 | 1,94 → 2,59 | 12.001 |
| TB-2 | 1,47 | 3,54 | 1,43 | 3,89 | 1.018 / 1.986 / 2.012 | 4,50 | 0,98 → 1,33 / 0,83 → 1,45 | 1,89 → 2,78 | 12.001 |
| T1-2 | 1,51 | 3,45 | 1,37 | 3,89 | 1.015 / 1.987 / 2.023 | 2,07 | 0,55 → 1,45 / 0,68 → 1,39 | 1,26 → 2,84 | 12.001 |

Süreler milisaniyedir. Her koşuda 6.000 yeniden bağlanmanın hepsi `Welcome` aldı ve eşitlendi; yeniden bağlanmanın `/sync`'i
p99 9,44–9,50 sn (üretecin bekleme kuralı); üretecin saydığı hata yok; zaman aşımları ayrı sayılır: TB-2 ve T1-2'de birer sohbet
gönderiminin yanıtı 15 sn'de gelmedi (TH'nin iki koşusunda yok; açık kalan iş olarak aşağıda); "yinelenen canlı teslim" 0–3 (P34'ün bilinen tekrarı, üç ağaçta da).

**Okuma.**

- (a) Gönderim yolu ve fan-out: sohbet ack p99 1,47–1,51, fan-out ack p99 1,32–1,47, canlı teslim p99 3,45–3,54 ve 3,89–3,98 ms;
  TH'nin iki koşusu öteki ağaçların aralığındadır. Arama modülünün olay akışına koyduğu sarmalayıcı (P19, olay başına
  3–6 ns) ve boştaki arama işleri ölçülebilir bir fark yaratmadı. Dalgada `Welcome` süresi üç ağaçta aynıdır: p50 ve p99'u
  üretecin 0–2 sn'lik yeniden bağlanma gecikmesi belirler.
- (b) P39 b: dalganın ilk on saniyesinde iki düğümün işlemci süresi T1'de 2,82 ve 2,84, TB'de 3,07 ve 2,78, TH'de 2,84 ve 2,59
  çekirdektir; **hiçbir ağaç koşudan koşuya değişimin ötesinde yavaş ya da pahalı değildir**, baş tarafın yüksekliği burada
  görülmedi. İz alınmadı (durma koşulu oluşmadı). Kararlı durumdaki işlemci süresi ağaçtan bağımsız olarak iki düzeyde çıktı
  (iki düğüm toplamı ~1,9 ya da ~1,0–1,3 çekirdek: TH-1 ve T1-2 düşük); aynı iş yükünde (aynı çerçeve ve teslim sayıları)
  görüldüğü için makinenin o andaki durumuna (paylaşılan makinede iş parçacığı havuzunun ve GC'nin boşta dönmesi) bağlanır,
  ağaca değil. Bu yüzden "önce → dalga" farkı tek başına okunmaz; dalga penceresinin kendisi okunur.
- Varlık çerçeveleri üç ağaçta aynıdır: düğüm başına 12.001 (6.000 kopuş, 6.000 bağlanma, bir anlık görüntü); kişi başına tek
  oturumla çerçeve sayısı tanım gereği değişmez. **Bayt sayılmadı**: küme ölçüleri çerçeve sayar, bayt saymaz. P39'un
  ölçtüğü çerçeve boyuyla (T1'de 43, TB ve TH'de oturum kimliğiyle 61 bayt) düğüm başına dalga ~0,52'ye karşı ~0,73 MB'dir
  (hesaplanmış, ölçülmemiş). İki cihazlı dalga `m5-measure`'dadır.
- **Açık kalan (bu paketten önce de var):** TB-2 ve T1-2'de birer sohbet gönderimi 15 sn içinde yanıt (ack) almadı. Sıcak yolda
  bir doğruluk işaretidir; tabanda ve push varlığından önceki `main`'de görüldü, bu paketin ucunda görülmedi, yani bu paket
  getirmedi. Nedeni incelenmedi: `m5-measure`'a ya da küçük bir inceleme paketine kalır.
- Ölçülmeyenler: medya düğümüyle ve aramalarla yük (arama kipi yok; `m5-measure`), çok sayıda çalan aramayla yeniden duyuru
  aralığı (`m5-measure`).

## 2. Gerçek medyayla toplantılar: ekranda az kişi ve katılım isteğinin uzunluğu (2026-12-15, `m5-e2e-meetings`)

**Koşullar.** Bu makine (32 mantıksal işlemci, öteki paketlerin derlemeleri ve koşularıyla paylaşılan), web akış düzeneği
(`clients/apps/web/e2e`), LiveKit 1.14.0 loopback'te düz alt süreç, düğümün sinyal vekili, kurulu Edge başsız ve sahte
aygıtlarla (`--use-fake-device-for-media-stream`, `--mute-audio`), her kişi aynı tarayıcıda kendi bağlamında. Sayılar tanıdır
(paylaşılan makine); bir çıkış satırını kapatmaz.

- **Ekranda az kişi (akış E5).** Sekiz kişi, yedisinin kamerası açık (720p, üç katman); izleyen kişi 820×620'lik pencerede
  konuşmacı görünümündedir: ekranda büyük karo ve şeritte üç kişi, yani yediden dördü. O sayfanın kendi istatistiğinde görüntü
  yalnız ekrandaki dört kişiden gelir (ekranda olmayan üçünden, ekrandakiler 50 kB'tan fazla görüntü gönderirken, tek bayt
  gelmez), ses yedisinden de gelir; şeridin sonraki sayfasında görüntü yeni gelen dörde geçer. İki koşuda aynı (4 ve 4/7).
  **Neden sekiz:** bu paketin kişi aralığında (111–130) öteki dört akışın kişilerinden kalan sekiz kişidir; makinenin sınırı
  değildir. Koşu sırasında makinenin toplam işlemci kullanımı (2 sn'de bir örnek, CIM `PercentProcessorTime`) %8–45 arasında,
  çoğu %15–28; daha çok kişi taşınır, ama her kişi tohumlanmış bir kullanıcı daha ister (düzenek sayısı liderindir).
- **Katılım isteğinin en uzun satırı.** Medya kitaplığı teklifini adresin sorgusunda taşır; düğümün sınırı Kestrel'in 8 kB'ıdır.
  Sekiz kişilik toplantıda (E5) en uzun satır 3.543 bayt (iki koşu); ekran paylaşımı sürerken katılan kişininki dahil paylaşımlı
  toplantıda (E2) 3.541–3.549 bayt. `m5-e2e-rig`'in iki kişilik aramada ölçtüğü 3,5 kB'la aynıdır: satırın uzunluğu kişi sayısıyla ve
  başkasının paylaşımıyla büyümez (teklif kişinin kendi yayınını anlatır). Paylaşımı süren kişinin kendi yeniden katılımı bu
  makinede ölçülemedi: o yol bilinen kusura takılıyor (E2b, `clients/apps/web/e2e/flows.md`).

## 3. Medya sunucusunun yeniden başlaması ve RED, gerçek LiveKit ile (2026-12-15, `m5-e2e-calls`)

**Ne soruldu.** P46'nın gerçek sunucuya bıraktığı iki nokta: (a) LiveKit odayı kendi süreleriyle kapatır; 45 saniyelik koruma
içinde iki seyrek durumda arama "başarısız" biter mi; (b) koruma 45 mi ~90 saniye mi olmalı. Ayrıca T17: RED gerçekten seçiliyor mu.

**Koşullar.** Web akış düzeneği (`clients/apps/web/e2e`, akışlar D4, D6–D8): LiveKit 1.14.0 (kurulum betiğinin sabiti, özeti
denetlenmiş), tek medya düğümü, tek `api` düğümü (roller `api,worker,search`), LocalDB; tarayıcı kurulu Edge 159 başsız, sahte
kamera ve mikrofon; hepsi loopback'te, paylaşılan geliştirme makinesinde. LiveKit'in oda kuralları kurulumunkiler
(`deploy/livekit/livekit.yaml`: `auto_create: false`, `empty_timeout` 60, `departure_timeout` 15; düzenek bu paketle bunları
almaya başladı, önce LiveKit'in varsayılanlarıyla koşuyordu). "Yeniden başlama": düzenek kendi LiveKit sürecini öldürür (çökme ya
da zorla durdurulan hizmet gibi), istenen kesinti kadar bekler, aynı ikili, yapılandırma, kapı ve anahtarla yeniden başlatır.
Dönüş süresi: LiveKit'in HTTP'ye yeniden yanıt verdiği andan sayfanın yeniden görüntü çözdüğü (bir saniyede beşten çok kare)
ana kadar; ölçüm penceresi 1 sn olduğundan sayılar gerçek dönüşten en çok ~1 sn geçtir.

**(a) Oda süreleri.** Ürün değişmeden (tabanda):

| Durum | Koşu | Sonuç |
| --- | --- | --- |
| Grup araması (3 kişi); biri dönmez (sayfası kesintide kapanır), dönen ikisi 45 sn dolmadan kapatır (D7) | 1 | Arama son kapatmadan **15,2 sn** sonra **başarısız** bitti (`departure_timeout`) |
| Bire bir arama; kimse dönmez (iki sayfa da kesintide kapanır) (D8) | 3 | Mutabakat odayı 21–23 sn'de yeniden kurdu; arama her seferinde kurulumdan ~60 sn sonra (dönüşten 81–83 sn) **başarısız** bitti (`empty_timeout`) |

Tek `api` düğümlü bu kurulumda (b) durumu "yaklaşık yarısında" değil **her seferinde** başarısız bitti: odayı yeniden kuran
geçişten 60 sn sonraki geçiş, koltuğu yargılayacağı anda odayı LiveKit'in kapatmasıyla yarışıyor. **Çare (liderin tercih ettiği):**
ürün kurduğu her odaya kendi sürelerini verir: `CreateRoom` `empty_timeout` ve `departure_timeout`'u 120 sn yazar (45 sn + bir
30 sn'lik geçişten uzun; `LiveKitRoomService.RoomTimeoutSeconds`). LiveKit'in kendisi odanın bu süreleri taşıdığını bildirir
(`ListRooms`, D8 denetler). Çareden sonra: D7 son kapatmadan **50,6 sn** sonra **tamamlandı**, D8 dönüşten **84,0 sn** sonra
**tamamlandı** bitti (ürünün kendi yargısı: dönmeyen koltuk ayrıldı); iki odayı da ürün sildi.

**(b) 45 sn mi, ~90 sn mi.** D6, bire bir arama, her satır bir yeniden başlama; iki koşu (ms):

| Kesinti | Koşu 1: A / B (aradaki fark) | Koşu 2: A / B (aradaki fark) |
| --- | --- | --- |
| 0 sn | 1.062 / 2.381 (1.319) | 1.305 / 1.306 (1) |
| 10 sn | 7.122 / 6.355 (767) | 8.255 / 8.254 (1) |
| 30 sn | 16.901 / 15.539 (1.362) | 14.757 / 15.022 (265) |
| 60 sn | 6.598 / 6.598 (0) | 27.875 / 27.876 (1) |

Korumanın ölçtüğü şey kalanların **birbirine göre** dönüşüdür (süre ilk dönüşün yeri değiştirmesiyle başlar): en büyük fark
1,4 sn, en uzun dönüş LiveKit'ten sonra 27,9 sn (istemcinin `locate` geri çekilmesi, en çok 30 sn ±%20). İstemci kuralı gereği iki
kişi arasındaki fark bir geri çekilme aralığını (≤ 36 sn) geçemez; bu da 45 sn'nin içindedir. **Kanıt 45 sn'yi destekler; sabit
değiştirilmedi.** Bu düzeneğin yapamadığı durum: henüz yeniden başlamamış ikinci bir `api` düğümünün eski odayı "hayalet" diye
silmesi (iki `api` düğümü ve iki medya düğümü ister); P46'nın ~90 sn önerisinin gerekçesi odur ve tatbikata (M7) kalır.

**RED (T17).** D4, iki yönlü arama, iki tarayıcı. Tarayıcının teklifi mikrofon bölümünde `opus, red, …` (opus önde);
LiveKit'in yanıtı aynı bölümde `red, opus, pcmu, pcma` (**RED önde**). Gönderenin istatistiği yük türünü **111 (opus)**,
alanınki `audio/opus` diye yazar; bu tek başına bir şey söylemez: RED kapalı bir koşuda da aynı 111 yazılır. İkinci işaret
gönderilen ses yükünün paket başına boyutudur (RTP başlığı hariç `bytesSent / packetsSent`; RED her pakette bir önceki çerçeveyi
de taşır, yükü yaklaşık iki katına çıkar). Aynı akış, A'nın 5 sn'lik penceresi (251 paket, 50 paket/sn), bir de A'nın ve B'nin
aramanın başından o ana kadarki toplamları:

| Koşu | Yanıtın sırası | Yük türü (istatistik) | Paket başına yük, 5 sn | Başından beri, A / B |
| --- | --- | --- | --- | --- |
| RED açık (ürünün ayarı, `red: true`) | `red, opus, …` | 111 | **187,5 bayt** | 180,1 / 184,0 bayt |
| RED kapalı (yalnız bu ölçüm için `red: false`, commit'lenmedi) | `opus, red, …` | 111 | **91,9 bayt** | 87,1 / 89,3 bayt |

RED **görüşülüyor ve kullanılıyor**: kitaplık RED isteyince LiveKit yanıtta RED'i öne alır, tarayıcı da onu gönderir (yük ~2,0
katı). İstatistiğin yük türü RED'in sarmaladığı birincil kodeki (Opus) gösterir; yalnız ona bakan önceki okuma ("kullanılmıyor")
yanlıştı. T17'nin cümlesi değişmez.

## 4. 1:1 kurulum süresi ve çalma (2. satır; 2026-12-20 ve 21, `m5-measure-calls`)

**Ne ölçüldü.** Planın 1.3'ünün 2. satırı ve §6'nın kuralı: yanıtlayanın kabul isteğinin tarayıcıdan çıkışından **iki yanda
da** ilk çözülen ses ve ilk çözülen görüntü karesine kadar geçen süre; aynı koşularda davetin çıkışından karşı cihazda zilin
görünmesine kadar geçen süre. Ölçüm sürücüsü masaüstü düzeneğinin `measure-*` senaryolarıdır
(`clients/apps/desktop/harness/measure-calls/`, nasıl koşulacağı ve geçerli koşu kuralı oradaki README'de).

- **Başlangıç**: yanıtlayan sayfanın `POST /api/v1/calls/{id}/accept` için `fetch`'i çağırdığı an (sayfaya uygulamanın
  betiğinden önce konan bir kaydedici; istek sayfadan bu andan sonra çıkar, yani süre gerçeğinden kısa değildir).
- **Bitiş**: iki sayfanın kendi `RTCPeerConnection` istatistiğinde sesin gizleme dışı ilk çözülen örneği
  (`totalSamplesReceived − concealedSamples > 0`) ve görüntünün ilk çözülen karesi (`framesDecoded > 0`). İstatistik bir
  önceki okuma bittikten **50 ms** sonra yeniden okunur; yazılan an koşulun ilk görüldüğü okumanın bitişidir (üst sınır).
  İki okuma arasında görülen en büyük boşluk hüküm koşularında 83 ms'dir (sayılan bütün aramalarda; her aramanınki ham
  dosyadadır; önceki koşularda da 83 ms). Tek saat:
  iki sayfa da bu makinededir. **Hüküm sayısı "ses ve görüntü, iki yan"dır**: dört andan (iki yanda ses, iki yanda görüntü)
  en geç geleni.
- **Kamera.** Çalan arama kamera kapalı bağlanır (P40 c): "iki yanda ilk görüntü" kişinin kamerayı açmasını ister.
  Arayanın kamerası çalarken açılır (yanıtlayan kabulünden itibaren arayanın görüntüsünü çözebilir); yanıtlayanın kamerasını
  düzenek arama penceresi gelir gelmez açar (düğme "açılıyor" demiyorsa; o sırada basışı ürün bilerek yok sayar). Arayanın
  yanındaki ilk görüntü bu yüzden düzeneğin basışını, kameranın açılışını ve yayınını içerir; kabulden yanıtlayanın kamera
  istemesine kadar geçen süre ayrıca yazılır (p50 77–86 ms).
- **Çalma**: arayanın davet isteğinin (`POST /api/v1/conversations/{id}/calls`) `fetch`'inden karşı cihazda zilin görünmesine
  kadar: web'de gelen arama kutusunun belgeye girdiği an; kabukta zil kabuğun bildirimidir (pencere hiç önde değildir, T14 a)
  ve an kabuğun kaydettiği bildirimin anıdır.
- Her arama 3. satırın tam döngüsüdür (bölüm 5): kurulum süreleri aynı koşulardan gelir. Her yönün ilk beş araması kayıt
  dışıdır.

**Koşullar** (bölüm 5–7 için de geçerli). Geliştirme makinesi, 32 mantıksal işlemci, 127 GB bellek; **makine bu pakete
ayrılmıştı** (liderin `machine-reserved.flag`'i; başka paket koşmadı), sahibin kendi programları ve sahibin laboratuvar sanal
makineleri aynı makinede açıktı. Başkalarının süreçleri birlikte ortanca 0,9–1,4 mantıksal işlemci kullandı (10 sn'lik
örnekler; hüküm koşularında süreç kimliğiyle ayrılmış). İşlemci maskesi yok. Sunucu `Release` (`yanki.exe`, tek `api,worker,search` düğümü ve medya düğümü, web akış
düzeneğinin medya bölümü: LocalDB, 135 tohumlanmış kullanıcı), LiveKit 1.14.0 (sabitlenen sürüm, özeti denetlenmiş, düz alt
süreç, bütün dinleyicileri 127.0.0.1'de; sinyal düğümün vekilinden, medya UDP). Tarayıcı kurulu Edge 159.0.4402.72, başsız,
**donanım çizimi** (GPU birleştirme açık, WebGL Direct3D11); kabuk sınama derlemesi (`--features test-run`), WebView2
159.0.4402.72, **donanım çizimi**, pencere ekranların dışında etkinleştirmeden gösterili (sayfa `visible`). Aygıtlar sahte
(`--use-fake-device-for-media-stream`; sahte kamera saniyede 20 kare verir), ses kapalı (`--mute-audio`). Her kişi kendi Edge
sürecindedir. Sayılar bu makinede tanıdır; laboratuvar ayağı (iki makine) `m5-lab`'dadır.

**Geçerlilik.** 10 sn'de bir makine örneği; başkalarının süreçleri birlikte **4 mantıksal işlemciye** ya da fazlasına
varınca örnek bozulmuştur, sayılan aramaların %5'inden fazlası bozulmuş bir örneğin 10 sn yakınındaysa koşu yinelenir. İlk
yazılan sınır 1 işlemciydi; ilk koşunun örneklerinin %45'ini bozulmuş saydı, çünkü sahibin sanal makineleri ve sistemin
hizmetleri sürekli 1–2 işlemci kullanıyor: sınır ilk koşudan sonra, sayılara bakmadan önce değil, bu gerekçeyle değiştirildi.
**Kural, koşulardan önce sabitlendi (`docs/m5-plan.md` P63 b):** sınır 4 işlemci ve %5 olarak kalır, sayılara bakıldıktan
sonra değişmez. 2026-12-20'nin ilk koşuları "bizim" ve "başkalarının" süreçlerini **süreç adıyla** ayırıyordu (Edge,
WebView2, node, `sqlservr`, PowerShell, `conhost`, `WmiPrvSE` adlı her süreç düzeneğin sayıldı; sahibin aynı adlı süreçleri
başkalarının yükünden eksik düşmüş olabilir ve ham dosyalar süreç kimliği taşımadığından yeniden hesaplanamaz). Bu yüzden
üç çift de süreç kimliğiyle ayıran sürücüyle (`6661492e`) yeniden koşturuldu: hükmün dayandığı hiçbir koşu kuralından eski
değildir. Hüküm koşuları `web2` ve `shellcalls2` düzeneğin `2bdd22b3`'ünde, 2026-12-20 akşamı koştu; kabuk yanıtlarken
hüküm koşusu `shellans4`, 2026-12-21 gecesi, makine yeniden ayrılmışken `3e79eaf0`'da (sürücü düşen döngünün aygıt
olaylarını yazıyor ve donan görüntüyü kuralla sayıyor; aradaki ürün değişiklikleri, P65 a ve b ile P67, aramanın kurulum
yolunda değil: biri bitişten sonrasını, biri mesaj listesini, biri sayfanın açılışındaki sekme kilidini değiştirir).

| Çift (koşu) | Sayılan | **Ses ve görüntü, iki yan** p50 / **p95** / en kötü | Ses, iki yan p50 / p95 / en kötü | Görüntü, iki yan p50 / p95 / en kötü | Çalma p50 / p95 / en kötü | Hata | En büyük okuma boşluğu | Başkalarının işlemcisi, ortanca | Bozulmuş örnek | Yakınındaki sayılan arama | Geçerli |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Web → web (`web2`, 100 arama) | 95 | 356 / **507** / 544 | 279 / 394 / 407 | 294 / 507 / 544 | 6 / 7 / 2.854 | 0 | 82 ms | 0,91 | 2 / 97 | 2 / 95 | **evet** |
| Web → kabuk, kabuk yanıtlar (`shellans4`, 100 arama) | 95 | 482 / **585** / 628 | 287 / 379 / 397 | 482 / 585 / 628 | 7 / 8 / 13 | 0 | 83 ms | 0,89 | 0 / 95 | 0 / 95 | **evet** |
| Kabuk → web, kabuk arar (`shellcalls2`, 55) | 50 | 288 / **479** / 527 | 278 / 320 / 397 | 288 / 479 / 527 | 9 / 10 / 10 | 0 | 78 ms | 1,20 | 1 / 54 | 2 / 50 | **evet** |
| _Önceki:_ web → kabuk (`shellans3`, 100 istendi; 11. döngüde düştü) | 5 | 295 / 552 / 552 | 281 / 367 / 367 | 295 / 552 / 552 | 6 / 6 / 6 | 1 | 80 ms | 1,35 | 2 / 13 | 2 / 5 | hayır (ve düştü) |
| _Önceki:_ web → web (`web1`, 100) | 95 | 302 / 502 / 1.808 | 285 / 383 / 417 | 288 / 502 / 1.808 | 6 / 7 / 152 | 0 | 82 ms | ada göre | 3 / 99 | 4 / 95 | ada göre |
| _Önceki:_ web → kabuk (`shellans1`, 87.'de düştü) | 81 | 490 / 564 / 3.966 | 288 / 383 / 397 | 490 / 564 / 3.966 | 7 / 8 / 21 | 1 | 81 ms | ada göre | 1 / 87 | 2 / 81 | düştü |
| _Önceki:_ web → kabuk (`shellans2`, 100) | 95 | 496 / 565 / 614 | 285 / 380 / 421 | 496 / 565 / 614 | 7 / 8 / 9 | 0 | 83 ms | ada göre | 0 / 96 | 0 / 95 | ada göre |
| _Önceki:_ kabuk → web (`shellcalls1`, 55) | 50 | 295 / 467 / 490 | 277 / 313 / 390 | 294 / 467 / 490 | 9 / 11 / 12 | 0 | 79 ms | ada göre | 1 / 55 | 1 / 50 | ada göre |

Süreler milisaniyedir; işlemci mantıksal işlemcidir. Önceki satırlar hükmün koşusu değildir: `web1`, `shellans2` ve
`shellcalls1` süreçleri adla ayıran sürücüyle koştu (P63 b onları kimlikle ayıran koşularla değiştirdi); `shellans1`
87. döngüde düştü (bölüm 5) ve 81 sayılan araması yalnız bilgi içindir (en kötüsü 3.966 ms, 85. döngüde: kabuk kamerasını
kabulden 3,5 sn sonra istedi, o anın örneğinde başkalarının süreçleri 7,7 işlemci kullanıyordu); `shellans2` P63 a'ya göre
kayıtta önceki bir koşu olarak kalır; `shellans3` 11. döngüde düştü (bölüm 5) ve 5 sayılan aramasıyla kuralla da
geçersizdi.

**Kabuk yanıtlarken hüküm koşusu `shellans4`'tür.** P64 b'nin kuralıyla, makine ayrılmışken bir kez alındı: 100 döngünün
100'ü hatasız (bölüm 5), 95 sayılan arama, kurala göre geçerli (95 makine örneğinin hiçbiri bozulmamış; başkalarının
süreçlerinin en yoğun örneği 3,44 işlemci; hiçbir sayılan arama bozulmuş bir örneğin yakınında değil). Ses ve görüntü, iki
yan: p50 482, **p95 585**, en kötü 628 ms. Sayılar adla ayrılmış önceki `shellans2`'ninkilerle yayılım içindedir (p95 565).

Yan yan (p50 / p95). `web2`: arayanda ses 272 / 299, yanıtlayanda 270 / 394; arayanda görüntü 294 / 507, yanıtlayanda
168 / 221. `shellcalls2`: kabukta (arayan) ses 276 / 306, web yanıtlayanda 220 / 302; kabuğun gördüğü görüntü 288 / 479, web
yanıtlayanın gördüğü 170 / 221. `shellans4`: Edge'de (arayan) ses 272 / 316, kabukta (yanıtlayan) 274 / 379; Edge'in
gördüğü görüntü 482 / 585 (en kötü 628), kabuğun gördüğü 174 / 227. Kabulden yanıtlayanın kamera istemesine p50 77–86 ms.
Kayıt dışı ilk aramalar 1,6–2,1 sn'dir (ilk arama: medya bağlantısının ve kodlayıcının ilk açılışı).

**Öncekilerle fark.** Web–web'in p95'i (507'ye 502) ve bileşenleri önceki koşuyla 10 ms içindedir; **p50'si 54 ms
yüksektir (356'ya 302)**. Arayanın gördüğü görüntü iki kümelidir (~250 ms ya da ~500 ms) ve "iki yan"ın ortancası bu iki
kümenin payına duyarlıdır: arayanın görüntüsü 400 ms'yi geçen sayılan arama `web1`'de 31/95, `web2`'de 39/95. Payın neden
değiştiği ölçülmedi. Kabuk ararken sayılar önceki koşuyla yayılım içindedir (p95 479'a 467). `web1`'in en kötüsü (1.808 ms)
`web2`'de görülmedi (en kötü 544).

**Okuma.**

- **Ölçülen p95 (ses ve görüntü, iki yan), geçerli hüküm koşularında: web–web 507 ms, kabuk ararken 479 ms, kabuk
  yanıtlarken 585 ms** (`shellans4`). Hüküm liderindir. Yalnız ses: p95 320–394 ms.
- Kabuk yanıtlarken iki yön 100 ms'den fazla ayrılır (`shellans4`'te görüntü p50 482'ye 174; `shellans2`'de 496'ya 295):
  fark kabuğun kendi kamerasının açılıp yayınlanmasıdır (kabuk yanıtlayınca arayanın son beklediği şey kabuğun
  görüntüsüdür); ses iki yönde aynıdır.
- `web2`'de 1 sn'yi geçen kurulum yok (en kötü 544 ms). Çalmanın en kötüsü 2.854 ms'dir (57. döngü; öteki 94 aramada en çok
  8 ms): 7 sn sonraki makine örneğinde başkalarının süreçleri 12,8 işlemci kullanıyordu (koşunun en yoğun örneği).
- **İlk kareden sonra donan görüntü.** 2026-12-20 koşularında yanıtlayanın ilk çözülen karesinden sonraki ilk tam saniyede
  arayandan hiç yeni kare çözülmeyen arama sayılmıştı: `web2` 24/100, `shellcalls2` 9/55, `shellans3` 0/10 (öncekiler
  `web1` 41/100, `shellcalls1` 16/55, `shellans2` 0/100); ses hiçbir aramada durmadı. **Neden bulundu (`docs/m5-plan.md`
  P66):** medya kitaplığı varsayılan olarak tek eş bağlantısı kullanır; yanıtlayan kamerasını katıldığı anda yayınlayınca
  aynı bağlantının yeniden pazarlığı gelen ilk karelerden birini düşürür ve anahtar kare isteği ancak yaklaşık bir saniye
  sonra yinelenir: yanıtlayanın gördüğü görüntü bu arada durur. Bunu düzenek üretiyor: yanıtlayanın kamerasını kabulden
  yaklaşık 85 ms sonra açar (bu koşularda p50 77–86 ms). Kamera aramanın 5. saniyesinde açılınca duraksama tek bağlantıda
  da iki bağlantıda da görülmedi (her kipte 20 aramada 0); kişi yanıtladığı aramaya kamerası kapalı bağlanır (P40 c) ve bu
  kadar çabuk basamaz. Tanı sayıları (web yanıtlayanda 100 aramanın 66'sı, yaklaşık 1,3 sn; 20'de 0) paylaşılan makinede
  alındı, kayıt koşusu değildir. Kitaplığın varsayılanı kalır, ürün kodu değişmedi; 2. satırın hükmü değişmez. **Açık
  kalan** (denenmedi): toplantıya ya da süren bir aramaya ön denetimden kamerası açık katılan kişi ilk saniyede öbürlerinin
  görüntüsünü durmuş görebilir; sonraki UX listesindedir.
- **Kuralla sayım (`shellans4`).** Sürücü artık donmayı kuralla sayar: ilk çözülen kareden sonraki 3 sn içinde çözülen kare
  sayısının 500 ms ya da daha uzun artmadığı arama (`pictureFrozenAtCallee`, `pictureFrozenAtCaller`; ilk beş arama da
  sayılır). `shellans4`'te **kabukta (yanıtlayan) 100 aramanın 35'i**, aralık p50 538 / p95 708 / en kötü 715 ms, hiçbiri
  1 sn'ye varmadı (28 arama daha 400–500 ms arasında); **Edge'de (arayan) 0**. Eski ölçü bu çiftte bu yüzden 0 sayıyordu:
  kabuktaki duraksama bir tam saniyeden kısadır. Bu, P66'nın anlattığı yanıtlayan yanındaki duraksamadır, daha kısa
  biçimiyle; öteki iki çift bu kuralla koşmadı (P66'nın tanı sayıları dışında).
- Çalma: davetten zile p95 7–10 ms; davetin yanıtı arayana zil karşıda görünürken ya da ondan sonra ulaşır (sunucu ipucunu
  HTTP yanıtından önce yollar).

**Göstermedikleri.** İki makine ve gerçek ağ (laboratuvar, `m5-lab`); gerçek kamera ve mikrofon (sahte aygıtın ilk karesi
hemen hazırdır; gerçek kameranın açılışı yüzlerce milisaniye ekleyebilir ve P40 c ile kişinin basışından sonra gelir);
kabukta sayfanın kendi zili (pencere hiç önde değil); **Windows'un kendi bildirim teslimi**: kabuğun sınama derlemesi
zilin bildirimini yalnız kaydeder (`seam.ring`, `RecordedRinger`), Windows hiçbir bildirim çizmez ve "Yanıtla" basışı
benzetilmiş bir etkinleştirmedir; kabuğun çalma süresi (`shellans4`, p95 8 ms) Windows'un bildirimi göstermesini içermez; yazılım
çizimiyle kurulum (yalnız toplantıda ölçüldü, bölüm 7).

**Komut.** `clients/apps/desktop`'tan, README'deki ortamla: `node harness/main.ts measure-calls-web`,
`measure-calls-shell-answers`, `measure-calls-shell-calls` (`MEASURE_CYCLES=55`, varsayılanı da 55). Özet ham dosyalardan
yeniden: `node harness/measure-calls/summary.ts <koşunun klasörü>` (üç hüküm koşusunda da koşunun kendi özetiyle aynı).
Düzenek: `web2` ve `shellcalls2` `2bdd22b3`'te, `shellans4` `3e79eaf0`'da; önceki koşulardan `shellans3` `2bdd22b3`'te,
`web1` `655a6d9e`'de, ötekiler `1941c229`'da.

## 5. Art arda yüz arama (3. satır; 2026-12-20 ve 21, `m5-measure-calls`)

**Ne ölçüldü.** Tek koşu yüz tam döngüdür: arayan arar; karşıda çalar; yanıtlanır; iki yan kamerasını açar; **art arda beş
saniyenin her birinde iki yan da ötekinden görüntü karesi ve ses örneği çözer** (sayfaların kendi istatistiğinden; bu beş
saniyeden önceki boş saniyeler sayılır ve yazılır, 20 sn içinde beş iyi saniye gelmezse hata); bir yan kapatır (döngüden
döngüye sırayla arayan ve yanıtlayan); iki pencere kapanır. Her bitişten sonra okunur: sunucu aramayı `CALL_STATE_ENDED` /
`CALL_OUTCOME_COMPLETED` tutar, iki kişinin `GET /api/v1/calls`'u boştur, düğümün veritabanında açık arama (`calls.state <
2`) yoktur, LiveKit'in oda listesinde odası ve `ListParticipants`'ında katılımcısı yoktur, iki sayfada zil ve arama penceresi
kalmamıştır. Her adımın sınırı 30 sn; bir hata koşuyu durdurur. Koşullar bölüm 4'tekilerdir (koşular aynıdır).
Kabuk yanıtlarken zil sayfada değil kabuğun bildirimindedir: hüküm koşuları her kabuk-yanıtlar döngüsünden sonra bildirimin
geri çekildiğini de denetler (`2515f8cb`, `seam.ring-withdraw`); önceki koşular yalnız "Yanıtla" eylemini (`ring.action`)
bekliyordu, yani kabukta asılı kalan bir zil onları düşürmezdi.

| Koşu | Döngü | Hata | Kapatmadan "hiçbir şey kalmadı"ya p50 / p95 / en kötü | Sonuç |
| --- | --- | --- | --- | --- |
| Web–web (`web2`) | 100 / 100 | 0 | 105 / 119 / 130 ms | **geçti** |
| Kabuk–web, kabuk yanıtlar (`shellans4`) | 100 / 100 | 0 | 101 / 112 / 119 ms | **geçti** |
| Kabuk–web, kabuk arar (`shellcalls2`) | 55 / 55 | 0 | 100 / 112 / 115 ms | **geçti** |
| _Önceki:_ kabuk yanıtlar (`shellans3`) | 10 / 100 | 1 | 95 / 99 / 99 ms (5 sayılan döngü) | düştü (11. döngü; aşağıda) |
| _Önceki:_ web–web (`web1`) | 100 / 100 | 0 | 107 / 120 / 129 ms | geçti (adla ayrılmış; P63 b ile `web2` yerine geçti) |
| _Önceki:_ kabuk yanıtlar (`shellans1`) | 86 / 100 | 1 | 103 / 113 / 140 ms | düştü (87. döngü; dökümsüz) |
| _Önceki:_ kabuk yanıtlar (`shellans2`) | 100 / 100 | 0 | 104 / 115 / 116 ms | geçti (nedeni bulunmadan yapılmış yineleme; P63 a ile önceki koşu) |
| _Önceki:_ kabuk arar (`shellcalls1`) | 55 / 55 | 0 | 102 / 114 / 122 ms | geçti (adla ayrılmış; P63 b ile `shellcalls2` yerine geçti) |

**Kabuk yanıtlarken: dört cümlede hikâye.** `shellans1` 87. döngüde, arayanın (Edge) kamerası çalarken açılmadığı için düştü;
düzenek o sırada sayfanın durumunu yazmıyordu, neden bulunamadı. Sonra düzenek düşen döngüde iki sayfanın pencerelerini,
sorun cümlelerini, düğmelerini ve akışlarını yazmaya (`56d13291`) ve bir düğmeye ancak basış alırken basmaya (`40b481db`)
başladı; bundan sonra bu çiftte 110 döngü koştu (`shellans2`'nin 100'ü, `shellans3`'ün ilk 10'u) ve hatasızdı. **Ek koşu
(`docs/m5-plan.md` P63 a: §6'nın "nedeni bulunmadan yinelenmez" kuralına adı konmuş bir istisna, sonucu ne olursa olsun
tutulur) 11. döngüde aynı belirtiyle düştü ve döküm bu kez nedeni gösterdi:** arayanın arama penceresinde ürünün kendi sorun
cümlesi "Kamera başlatılamadı. Başka bir program kullanıyor olabilir…" vardı (`in-use`: tarayıcı kameranın açılışını
`NotReadableError`/`AbortError` ile reddetti ya da iz bitti), kamera düğmesi basış alır ve "kapalı" durumdaydı, sayfa yalnız
ses gönderiyordu; kabuk çalıyordu, yanıt kameradan sonra verildiği için verilmedi.

Yani bu iki yoldan (b)'dir: kameranın açılışı başarısız oldu, ürün sorunu söyledi ve düğmeyi kapalı bıraktı; (a) (basışın
"Açılıyor" sırasında kaybolması) `40b481db`'den beri düzenekte olamaz. Kamera Edge'in sahte aygıtıdır: aynı makinede başka
hiçbir şey ona dokunmaz; tarayıcının o anda onu neden "kullanımda" saydığı bulunmadı. Düşüşün çevresindeki iki makine örneği
sakindi (başkalarının süreçleri 0,1 ve 0,3 işlemci), yani makinenin yoğunluğu bu düşüşü açıklamaz. Gözlem, kanıt değil:
iki düşüş de (87. ve 11.) bir önceki döngüyü kabuğun kapattığı döngülerdedir, ama sıra döndüğü için döngülerin yarısı öyledir.
`shellans1`'in de aynı yoldan düştüğü kanıtlanamaz (dökümü yok), belirtisi aynıdır. Sahte aygıtla ilk denemelerde görülen
benzeri: bir Edge sürecinin 16. bağlamı mikrofonunu aynı cümleyle alamamıştı (bölüm 6).

**Kameranın açılmaması: aranan neden bulunmadı.** Bir araştırma işi bu çiftin 708 döngüsünü ve bizim kodumuz olmadan çıplak
bir tarayıcı sayfasında 2.900 kamera açılışını koşturdu; belirti bir kez bile yinelenmedi, nedeni bulunmadı. Sürücü artık
düşen döngünün dökümüne iki sayfanın aygıt olaylarını da yazar (tarayıcının `getUserMedia` hata adı ve iletisi, her
`MediaStreamTrack.stop` çağrısı ve geldiği kod, kendiliğinden biten izler). **Kural koşudan önce kondu
(`docs/m5-plan.md` P64 b):** koşu makine ayrılmışken bir kez daha alınır; kamera başlamazsa koşu düşer; sonrasını dökümün
adlandırdığı neden belirler (izi bizim kodumuz durdurduysa ürün hatasıdır ve onarılır; tarayıcı sahte aygıtı kendisi
reddettiyse test aracının sınırıdır ve 3. satır bu çiftte pilotta gerçek kamerayla gösterilir). **Sonuç: `shellans4`
(`3e79eaf0`, 2026-12-21) 100 döngünün 100'ünü hatasız geçti**; kamera her döngüde açıldı, döküm gerekmedi. Neden açık
kalır; bu çiftte bütün koşularda 298 kayıtlı döngüden 2'si düştü (deneme döngüleri dışında).

**Okuma.** Üç çiftte de hüküm koşusunun bütün döngüleri hatasız; asılı kalan zil (kabukta bildirimin geri çekilişi
denetlendi), kapanmayan oda, yetim katılımcı yok: her bitişte sunucu, veritabanı ve LiveKit ~0,1 sn içinde boştu. Kabuk
yanıtlarken 3. satır `shellans4` ile **karşılandı**; önceki iki düşüşün (`shellans1`, `shellans3`) nedeni bulunmadı.

**Göstermedikleri.** İki makine; uzun süren aramalar (her döngüde medya ~5–6 sn); kabuğun bildirimle değil sayfasıyla
yanıtlaması; ağ kesintisi (4. satırın tatbikatı `m5-measure-load`'da).

**Komut.** `node harness/main.ts measure-calls-web` ve `measure-calls-shell-answers` (bölüm 4'teki gibi; `cycles.jsonl`'in son
satırı düşen döngüyü ve tanı dökümünü taşır).

## 6. 25 kişilik toplantı (5. satır; 2026-12-20, `m5-measure-calls`)

**Ne ölçüldü.** Masaüstü kabuğu (sınama derlemesi) toplantıyı başlatır ve sahibidir; **24 kişi web düzeneğinin gerçek Edge
sayfalarıdır** (P57 b), sahte aygıtlarla, bağlantıyla katılır, her biri kamerasını (üç katman: 320×180, 640×360, 1280×720) ve
mikrofonunu açar, sonra kendi arama penceresini küçültür. Küçültülmüş pencere görüntüye abone olmaz: yayıncılar yalnız
yayınlar ve ses alır (bu tek makinede 24 sayfanın kod çözmesi kabuğun ve kodlayıcıların işlemcisini paylaşırdı). Bir
yayıncı paylaşım için kendi Edge'indedir (`--auto-accept-this-tab-capture`, yalnız kendi sekmesi); öteki 23'ü sekizer
bağlamlık üç Edge sürecindedir: **bir Edge süreci en çok 16 mikrofon akışı açıyor** (ilk denemede aynı tarayıcının 16.
bağlamı mikrofonunu "başka bir program kullanıyor" sorunuyla alamadı; Chromium'un ses yöneticisinin sınırı olarak okundu,
belgesine bakılmadı). Kabuğun penceresi 1920×1080, ekranların dışında (1200×800 ızgarada 12 karo tutuyordu, T9'un 16'sını
değil). Ölçüm, medya sunucusu 25 kişiyi, üç katmanlı 24 kamerayı ve 24 mikrofonu tutunca başlar. Koşullar bölüm 4'tekilerdir;
kabuğun çizimi bu bölümde donanımdır (yazılım çizimi bölüm 7'de).

Kabuğun her görünümünde, görünüm yerleştikten 3 sn sonra, beş saniye boyunca kabuğun kendi istatistiğinden: ekranda karosu
olan her kişiden (kamera ya da paylaşım; sayım kişi başınadır) kare gelir ve çözülür; **ekranda olmayan hiç kimseden görüntü baytı gelmez** (P43); herkesin sesi gelir.

| Görünüm (25 kişi) | Ekranda | Çözülen / ekranda | Ekranda olmayandan bayt gelen | Duyulan | Çözülen boyutlar |
| --- | --- | --- | --- | --- | --- |
| Izgara | 15 kamera + kendisi (16 karo) | 15 / 15 kişi | 0 / 9 | 24 / 24 | hepsi 320×180 |
| Konuşmacı | 7 kamera + kendisi | 7 / 7 kişi | 0 / 17 | 24 / 24 | büyük karo 1280×720 (yerleşince; ilk okumada 320×180), şerit 320×180 |
| Tarayıcıdan paylaşım | paylaşım büyük karoda + 6 kamera (biri paylaşanın kendi kamerası) | 6 / 6 kişi | 0 / 18 | 24 / 24 | paylaşım 840×525 (paylaşan sekmenin boyu), şerit 320×180 |

Paylaşım başlayınca kabuk kendiliğinden konuşmacı görünümüne geçer ve paylaşımı büyük gösterir. **Sahip denetimleri, 25 kişi
varken, kabuğun katılımcı listesinden:** biri susturuldu (LiveKit o kişinin mikrofonunu `muted` tuttu; sonraki okumalarda
duyulan 23/24), aynı kişi ortak sahip yapıldı ve geri alındı (sunucu rolü `cohost`, sonra `participant` tuttu; kişinin kendi
sayfası iki değişikliği de cümlesiyle söyledi), en sonda (bellek okumalarından sonra) biri çıkarıldı (sunucu koltuğu
`CALL_PARTICIPANT_STATE_REMOVED` tuttu, LiveKit kişiyi bıraktı, kalan 24). Hepsi iki koşuda da (donanım ve yazılım çizimi)
aynı sonuçla.

**Kabuktan ekran paylaşımı:** M5'te otomatik denetimi yoktur (P54); WebView2'nin seçicisinden geçer ve bu makinede seçici
hiç açılmaz. Satırın bu parçası **kişinin denetimidir** (laboratuvar günü `m5-lab`, pilot). **Webinar izleyicisinin reddedilen
yayını** ve **çıkarılanın geri dönüşü** gerçek medya sunucusuna karşı akışlardır (`clients/apps/web/e2e/flows.md`, E3 ve E4):
burada yinelenmedi.

**Yayıncıların sağlığı.** Kural (README, "Geçerli koşu"): her görünümün bekleyişi sonunda 10 sn boyunca her yayıncının kendi
gönderim istatistiğinden: üç kamera katmanı vardır; etkin her katman hedefinin en az %80'iyle gönderir (hedef katmanın ön
ayarı, kameranın kendi hızıyla sınırlı: sahte kamera 19–21 kare/sn verdi); hiçbir katmanın sınırlama nedeni işlemci değildir
ve işlemci sınırlaması süresi artmaz; ses gönderilir. Bir bekleyiş ancak 24'ü de sağlıklıyken sayılır. Sonuç (H: kabuğun donanım
çizimiyle koşu, Y: yazılım çizimiyle koşu; yayıncılar ikisinde de aynıdır):

| An | Sağlıklı H / Y | Etkin katmanı olan yayıncı H / Y | Etkin katmanların kare hızı | İşlemciyle sınırlanan | Saniyede ses paketi |
| --- | --- | --- | --- | --- | --- |
| Katılım (bilgi için; sayılmaz) | 24 / 23 | 15 / 17 | 19,8–20,1 (Y'de birinin yeni açılan üst katmanı 10,9) | 0 | — |
| Izgara bekleyişi sonu | 24 / 24 | 15 / 17 | 19,9–20,1 | 0 | 4,8–50,2 |
| Konuşmacı bekleyişi sonu | 24 / 24 | 8 / 9 (biri ya da üçü üç katmanıyla) | 19,9–20,1 | 0 | 4,6–50,1 |
| Paylaşım bekleyişi sonu | 24 / 24 | 7 / 8 | 19,9–20,0 | 0 | 4,7–50,2 |
| Küçültülmüş bekleyişi sonu | 24 / 24 | 1 / 2 | 19,9–20,0 | 0 | 4,8–50,2 |

Ses paketinin alt ucu (~5/sn) sessizlikte az paket yollayan Opus DTX'tir; sahte mikrofon aralıklı bip verir.

**Önemli sınır:** kimsenin almadığı katmanı LiveKit durdurur (dynacast, ürünün ayarı) ve bu düzenekte görüntüyü alan tek kişi
kabuktur. Yani 24 yayıncının hepsi her an kodlamıyordu: ızgarada 15'i yalnız düşük katmanını, ötekiler hiçbir katmanı
kodlamıyordu. Etkin olmayan katman sağlıksızlık sayılmadı (nedeni işlemci değil, alıcı yokluğu; hiçbir katmanda işlemci
sınırlaması görülmedi, görülen sınırlama yalnız `bandwidth`). Gerçek bir toplantıda öteki katılımcıların ızgaraları da abone
olacağından yayıncıların kodlaması daha çoktur; **kabuğun aldığı ve çözdüğü, yani bellek ve 5. satır için ölçülen yük bundan
etkilenmez**. Bu makine 24 sayfanın üçer katmanı birden kodladığı durumu bu koşuda taşımadı, taşıyamadığı da gösterilmedi.
Yani "24/24 sağlıklı" çoğu yayıncı için yalnız ses ve (varsa) tek düşük katman demektir; P57 b'nin ve görevin istediği
"24 yayıncı üçer katman kodlar" yükü üretilmedi. Sağlık ayrıca bekleyiş boyunca değil, her bekleyişin sonunda 10 sn
okundu. **Karar (`docs/m5-plan.md` P63 c):** yazıldığı gibi kabul edildi. 5. ve 6. satır kabuğu yargılar ve kabuk, 25
kişilik herhangi bir toplantıda alacağını aldı; gerçek bir toplantıda her yayıncının kodlaması kendi bilgisayarının yüküdür;
medya sunucusunun 25 tam izleyiciye dağıtımını Spike A'nın sayıları ve pilot gösterecektir. Toplantı koşuları yinelenmedi.
Düzeneğin kendi süreçleri bekleyişlerde 5,6–13,5 mantıksal işlemci kullandı (katılım sırasında en çok 29); başkalarının
süreçleri ortanca 1,2–1,3, en çok 6,6 (bozulmuş örnek bekleyişlerde H 1/212, Y 1/211). Bu geçerlilik sayıları süreçleri
**adla** ayıran sürücüdendir (bölüm 4) ve öyle işaretli kalır: bellek sayısı başkalarının işlemci kullanımına dayanmadığından
toplantı koşuları kimlikle ayıran sürücüyle yinelenmedi (P63 c).

**Okuma.** 25 kişi varken ızgara 16 karo gösterir ve yalnız gösterdiğini çözer, konuşmacı görünümü 7 kamera ve büyük karoyu
720p'de çözer, tarayıcıdan paylaşım kabukta büyük gösterilir ve çözülür, sahip denetimleri (susturma, ortak sahip yapma ve
geri alma, çıkarma) sunucuda ve medya sunucusunda görülür. Ekranda olmayan kişilerden bayt gelmedi (her görünümde 0).
Bu sayım gelen görüntüyü kişiye yoklayıcının iz–akış eşlemesiyle bağlar; kayıtlı koşularda eşlemenin adlandıramadığı bir
akışın baytı ayrıca denetlenmiyordu (öyle bir akış bu sayıdan habersiz geçerdi). Denetim kayıttan sonra eklendi
(`7546ecdb`: adı bilinmeyen gönderenden görüntü baytı görünümü düşürür).

**Göstermedikleri.** Kabuktan paylaşım (kişinin denetimi); her yayıncının üç katmanı birden kodladığı yük; yayıncıların
birbirini görmesi; iki ya da daha çok makine; gerçek kamera.

**Komut.** `clients/apps/desktop`'tan: `node harness/main.ts measure-meeting` (README'deki ortamla; `TEMP` koşunun klasörü
dışında bir klasör). Düzenek `1941c229`.

## 7. Masaüstü belleği ve ızgaranın sınırı (6. satır, T9; 2026-12-20, `m5-measure-calls`)

**Ne ölçüldü.** Bölüm 6'nın toplantısında kabuğun her görünümü (ızgara, konuşmacı, ekranda tarayıcıdan paylaşım, küçültülmüş
pencere: aramanın şeridi) **10 dakika** tutuldu; sonunda kabuğun bellek sayısı **M4'ün yöntemiyle** okundu: kabuğun süreç
ağacının (kabuk ve WebView2 süreçleri) özel çalışma kümelerinin toplamı (`budgets.ts` `processTree`). Okurken kabuğa hiçbir
DevTools istemcisi bağlı değildi (Playwright bekleyiş boyunca ayrılır; pencere ekranların dışında gösterili, sayfa `visible`
kalır: her bekleyişten sonra okundu). Profilin bütün WebView2 süreçleri ağaçtaydı (8 / 8). Çalışma kümesi toplamı ve özel
baytlar yanında yazılıdır. Donanım ve yazılım çizimi (WebView2'ye `--disable-gpu`) ayrı koşulardır. Sınır 600 MB.

| Görünüm (10 dk sonunda) | Özel çalışma kümesi, **H** | Özel çalışma kümesi, **Y** | Çalışma kümesi toplamı H / Y | Özel baytlar H / Y | Ekranda çözülen (sonra) | Ekranda olmayandan bayt |
| --- | --- | --- | --- | --- | --- | --- |
| Izgara (16 karo: 15 kamera + kendisi) | **234,8** | **192,4** | 621,7 / 641,4 | 427,0 / 245,9 | 15 / 15 | 0 |
| Konuşmacı (büyük karo 1280×720 + 6) | **229,8** | **193,2** | 619,6 / 636,6 | 415,7 / 246,7 | 7 / 7 | 0 |
| Tarayıcıdan paylaşım ekranda (840×525 + 6) | **224,2** | **182,0** | 619,3 / 618,1 | 407,3 / 235,3 | 6 / 6 kişi | 0 |
| Küçültülmüş pencere (şerit; görüntü yok) | **206,4** | **160,0** | 601,6 / 563,7 | 352,6 / 211,2 | 0 / 0 | 0 |

MB (1.048.576 bayt). Süreç ağacı her okumada kabuk ve sekiz WebView2 süreci (9 süreç). Çizim kipi kabuğun kendi DevTools
okumasından: H'de GPU birleştirme açık (WebGL Direct3D11, makinenin ekran kartı), Y'de `disabled_software` (WebGL "Microsoft
Basic Render Driver"). Her bekleyiş 10,03 dk; sayfa her okumada `visible`, toplantıda 25 kişi (çıkarma en sondadır).

**Okuma.**

- **Ölçülen en büyük değer (M4'ün yöntemi): donanım çizimiyle ızgarada 234,8 MB, yazılım çizimiyle konuşmacı görünümünde
  193,2 MB; sınır 600 MB.** Hüküm liderindir.
- **T9: ızgaranın sınırı 16'da kalır.** 16 karo (15 uzak görüntü) her görünümde ve iki çizim kipinde 600 MB'ın altındadır; en
  kötü görünümde (ızgara, donanım) kalan pay ~365 MB'tır. Sabit (`MAX_TILES`, `clients/apps/web/src/features/calls/meeting/Meeting.tsx`)
  değişmedi. Ekrana sığan karo sayısı pencereye bağlıdır: 1920×1080'de 16, 1200×800'de 12 (karonun en dar eni 10 rem).
- **Çalışma kümesi toplamı 600 MB'ı geçer** (donanımda 601,6–621,7, yazılımda 563,7–641,4): bu toplam süreçlerin paylaştığı
  sayfaları (kitaplıklar, paylaşılan bellek) her süreçte yeniden sayar. Satırın ve M4'ün sayısı özel çalışma kümesidir (Görev
  Yöneticisi'nin "Bellek" sütunu); çalışma kümesi toplamıyla okuyan biri farklı bir sonuç bulur. Sahibe söylenmesi
  liderindir.
- Yazılım çiziminde özel baytlar donanımdakinin ~%58'idir (GPU sürecinin kendi belleği yok); özel çalışma kümesi de 35–46 MB
  azdır.
- Görünümler arasında fark küçüktür (en çok 28 MB ve 33 MB): küçük karolar 320×180 çözülür ve kabuk ekranda olmayan kimseyi
  almaz (P43, her okumada 0). Küçültülmüş pencerede görüntü alınmaz; kalan bellek uygulamanın ve sesin (23 kişi) kendisidir.

**Göstermedikleri.** Daha uzun toplantı (bellekte yavaş büyüme: dört bekleyiş peş peşe 40 dk sürdü ve sıra ızgara → konuşmacı
→ paylaşım → küçültülmüş idi; okunan değerler bu sırayla azaldı, büyüme görülmedi, ama her görünüm tek kez okundu); kabuktan
paylaşım (kişinin denetimi, P54); dar bir uygulama penceresinde görünümler (daha az karo; daha az bellek beklenir, ölçülmedi);
gerçek kamera ve gerçek kişiler; laboratuvarın sunucu işletim sistemi.

**Komut.** `clients/apps/desktop`'tan: `node harness/main.ts measure-meeting` (donanım) ve `MEASURE_DRAWING=software` ile
aynı komut (README'deki ortamla). Düzenek `1941c229`. Ham dosyalar: `meeting.json` (her bekleyişin bellek okuması süreç
süreç, görünüm denetimi, 24 yayıncının sağlığı tek tek, makine özeti), `machine.json`.
