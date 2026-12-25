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
Beş iyi saniyeden önce boş saniyesi olan aramalar (sürücünün `callsWithMediaStall`'ı, bütün döngüler; *ekleme, 2026-12-21,
kapanış denetimi:* ilk yazım sayıyı vermiyordu): `web2` 100'ün 24'ü, `shellans4` 100'ün 0'ı, `shellcalls2` 55'in 9'u; her
birinde boş saniye en çok 1'dir (`cycles.jsonl`'deki `secondsBeforeGoodRun`).
Kabuk yanıtlarken zil sayfada değil kabuğun bildirimindedir: hüküm koşuları her kabuk-yanıtlar döngüsünden sonra bildirimin
geri çekildiğini de denetler (`2515f8cb`, `seam.ring-withdraw`); önceki koşular yalnız "Yanıtla" eylemini (`ring.action`)
bekliyordu, yani kabukta asılı kalan bir zil onları düşürmezdi.

| Koşu | Döngü | Hata | Kapatmadan "hiçbir şey kalmadı"ya p50 / p95 / en kötü | Sonuç |
| --- | --- | --- | --- | --- |
| Web–web (`web2`) | 100 / 100 | 0 | 105 / 119 / 130 ms | **geçti** |
| Kabuk–web, kabuk yanıtlar (`shellans4`) | 100 / 100 | 0 | 101 / 112 / 119 ms | **geçti** |
| Kabuk–web, kabuk arar (`shellcalls2`) | 55 / 55 | 0 | 100 / 112 / 115 ms | hatasız; 55 döngülük 2. satır koşusudur, 3. satırın yüzlük koşularından değil (*düzeltme, 2026-12-21, kapanış denetimi:* ilk yazım "geçti" diyordu) |
| _Önceki:_ kabuk yanıtlar (`shellans3`) | 10 / 100 | 1 | 95 / 99 / 99 ms (5 sayılan döngü) | düştü (11. döngü; aşağıda) |
| _Önceki:_ web–web (`web1`) | 100 / 100 | 0 | 107 / 120 / 129 ms | geçti (adla ayrılmış; P63 b ile `web2` yerine geçti) |
| _Önceki:_ kabuk yanıtlar (`shellans1`) | 86 / 100 | 1 | 103 / 113 / 140 ms | düştü (87. döngü; dökümsüz) |
| _Önceki:_ kabuk yanıtlar (`shellans2`) | 100 / 100 | 0 | 104 / 115 / 116 ms | geçti (nedeni bulunmadan yapılmış yineleme; P63 a ile önceki koşu) |
| _Önceki:_ kabuk arar (`shellcalls1`) | 55 / 55 | 0 | 102 / 114 / 122 ms | geçti (adla ayrılmış; P63 b ile `shellcalls2` yerine geçti) |

**Kabuk yanıtlarken: dört cümlede hikâye.** `shellans1` 87. döngüde, arayanın (Edge) kamerası çalarken açılmadığı için düştü;
düzenek o sırada sayfanın durumunu yazmıyordu, neden bulunamadı. (*Sonradan, 2026-12-25:* neden bulundu, bölüm 26.) Sonra düzenek düşen döngüde iki sayfanın pencerelerini,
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
toplantı koşuları kimlikle ayıran sürücüyle yinelenmedi (P74; *düzeltme, 2026-12-21, kapanış denetimi:* ilk yazım P63 c'yi
gösteriyordu, o karar bu sapmayı söylemez).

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

## 8. Ayrılmış makinede yük ölçümlerinin ortak koşulları (2026-12-21, `m5-measure-load`)

Bölüm 9–13'ün bütün koşuları bu koşullardadır; bir bölüm farkını kendisi yazar. Araçların ayrıntısı `docs/load-tools.md`
"M5 eklemeleri (`m5-measure-load`)"tedir. Ham dosyalar paketin çalışma klasöründedir (koşu başına `load-report.json` /
`wave-report.json`, `wsload-report.json`, `cpu.jsonl`, `sql-delta.txt`); kayda alınmadılar (işlemci örnekleri süreç adları ve
kimlikleri, SQL görüntüleri sorgu metinleri taşır).

| Kalem | Değer |
|---|---|
| Yapı | `main` `7f12cc08`, ürün kodu değişmeden; araçlar bu paketin dalında (`server/tools`), `dotnet build server/Yanki.slnx -c Release -m:1 -p:NodeReuse=false`, 0 uyarı 0 hata. Dal üstünde araçlara yapılan sonraki eklemeler (bölüm 11'in `--server-build`'i, zaman aşımına uğrayan gönderimin kaydı) ürünü değiştirmez |
| Makine | 16 fiziksel çekirdek, 32 mantıksal işlemci, 127 GB bellek; Windows yapısı 10.0.26300.10253; .NET SDK 11.0.101, çalışma zamanı 10.0.16; güç planı "Yüksek performans" (okundu) |
| Yanında çalışan | `machine-reserved.flag` liderin, bu paket için (2026-12-21 02:09Z'den); başka paket yoktu; `load-running.flag` bu pakette. Bölüm 9'un B2–B4'ü ve bölüm 12'nin D3'ü için makine 2026-12-21 07:06Z'den yeniden liderin ayırmasıyla (`m5-measure-load-more`), aynı koşullarda. Sahibin kendi programları ve sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu (üç `vmmem` süreci); Windows Defender (`MsMpEng`, `NisSrv`) ve Windows Search açık. Hiçbiri durdurulmadı, sınırlanmadı |
| SQL | Kümenin kendi LocalDB örneği (SQL Server 2025 Express LocalDB 17.0.4025.3), uyumluluk 170, RCSI, `SIMPLE` |
| Tohum | `yanki-cluster up --name m5load --root <küme klasörü> --nodes 2 --users 15050 --gen-cores 0-3 --sql-cores 4-7 --node-cores 8-11/12-15 --seed:seed 1 --seed:dm-min 100 --seed:dm-max 2000 --seed:dm-alpha 1.1 --seed:groups 15000 --seed:channels 200 --seed:channel-max 2000 --seed:channels-1k 2 --seed:channels-5k 1 --seed:messages 50000000`: M3 madde 3'ün ölçeği (M3 kaydı 3.1 ve 5.1: 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, 50.000.000 mesaj; son iki günde 555.124), tohumlama 11,1 dk. Veritabanı `yanki_m5load`, kümenin LocalDB örneği `YankiE2E-m5load`, dosyaları küme klasöründe sistem diskinde: veri 15,7 GB, günlük 1,2 GB (150 GB sınırının çok altında). İlk ölçümlerin sonunda (B2–B4'ten önce) 52,7M mesaj ve 7.798 arama satırı; B2–B4 koşu başına 6.600 arama ekledi. Oturumlar: 02:38Z'den beri kullanıcı başına iki (`yanki-seed sessions --devices 2`; ikinci cihaz yalnız bölüm 12'de bağlanır) |
| İşlemci düzeni | M3 kaydının 5.1'i: üreteç 0-7 (`0xFF`), SQL 8-15 (`0xFF00`, iş nesnesiyle, koşunun sonunda geri okunur), tek düğüm 16-31 (`0xFFFF0000`); iki düğümde 16-23 ve 24-31. Düğümün çalışma zamanı: sunucu GC, 16 yığın, DATAS kapalı, 16 işlemci (raporun `server.runtime`'ı) |
| Medya sunucusu | LiveKit 1.14.0, liderin doğruladığı resmî Windows ikilisinin kopyası (SHA-256 `648892a2…c8b5`, her koşuda özet dosyasıyla yeniden denetlendi), `load --media` / `wave --media` ile koşu başına: düz alt süreç, bütün dinleyicileri 127.0.0.1'de (TCP sinyal ve UDP medya kapısı; TURN ve ICE/TCP kapalı), anahtarlar koşu için bellekte üretildi, webhook düğüm 0'a, kurulumun oda kuralları; koşu sonunda durduruldu. Medyalı koşularda düğüm 0 medya düğümüyle, kendi kökeni `PublicUrl` olarak ve anahtar halkası bu hesaba korunmuş başlar |
| Kaynak adresleri | 16 geri döngü adresi, araç portu kendisi seçer; ardışık koşular iki yarım aralığı sırayla kullanır (`20000-32499`, `32500-44999`): bir koşunun TIME_WAIT'te bıraktığı 4'lüler sonrakini `AddressAlreadyInUse` ile düşürüyordu (ilk deneme denemesinde 318 port tükenmesi; `m5-calls-finish`'in "dört dakika bekleme"sinin nedeni) |

**Geçerlilik.** M3 kaydının 8.1'i ve 4.2'si: üretecin kapısı (hız ±%1, zamanlayıcı gecikmesi p99 ≤ 5 ms, işlemci ≤ %80, port
tükenmesi 0, kararlı süre), SQL maskesinin sonda tutması, kararlı pencerede yabancı süreç kuralı (`sample-cpu.ps1`, 5 sn; bizim
süreçler süreç kimliğiyle: düğüm, LiveKit, üreteç, LocalDB `sqlservr`): `vmmem` ve `SearchIndexer` ardışık iki örnekte ≥ 1 ya
da tek örnekte ≥ 2 mantıksal işlemciyle evreyi atar, öteki her yabancı süreç tek örnekte ≥ 1 ile; atılan koşunun sayıları
"bozulma altında tuttu" diye yazılır, karşılaştırmada kullanılmaz.

**Dalgalı koşularda Defender (lider, 2026-12-21, `docs/m5-plan.md` P69).** Yeniden bağlanma dalgası olan bir koşuda Windows
Defender'ın ağ denetimi süreci (`NisSrv`) ve tarama motoru (`MsMpEng`) **dalganın kendi [−5, +15] sn'sinde** rakamlarıyla
listelenir ve evreyi atmaz: o yük koşunun kendi yeniden bağlanmalarının denetimidir, koşunun lehine değil aleyhine işler ve
her karşılaştırmanın iki kolunda da vardır. (Bu makinede iki süreç her dalgada görünür: `NisSrv` 1,1–1,5, iki cihazlı
dalgada 2,0–2,3 mantıksal işlemci, dalgadan 2–4 sn sonra; ayrıca rampada ve dalgadan ~27 sn sonra 1'in altında.) M3 kaydı
aynı süreci katı yargılamıştı (P20 (ho) 2), çünkü kuralsız üç geçerli dalga vardı; buradaki dalgalar üç ila altı kat büyüktür,
süreç her birinde görünür ve katı kuralı bu makinede hiçbir dalga karşılayamaz. Yabancı süreç kuralının geri kalanı
değişmez: iki süreçten biri **pencerenin dışında** tek örnekte ≥ 1 mantıksal işlemciyle görünen koşu eskisi gibi atılır,
sayıları "bozulma altında tuttu"dur ve hiçbir karşılaştırmaya girmez. Kural pencereyle sınırlıdır, genişletilmez.

## 9. Sıcak yol aramalar kurulurken ve sürerken (9. satır; 2026-12-21, `m5-measure-load`)

**Ne ölçüldü.** M3 madde 3'ün mesajlaşma yükü (tek düğüm, 15.000 istemci, `load-1k-0`'a saniyede 200 mesaj, sohbet saniyede
500, rampa 500/sn, ısınma 2 dk, kararlı 20 dk) aynı ağaçta ve aynı tohumda iki kez: **A** aramasız, **B** saniyede beş arama
kurulurken (`--wsload:call-rate 5`). İki koşuda da medya sunucusu kurulumdaki gibi yapılandırılmış ve çalışıyordu (bölüm 8),
yani A'da da arama işleri boşta değil dinlenmeden koşar (zil geçişi 3 sn'de, mutabakat 30 sn'de bir). Arama yükü
`docs/load-tools.md`'deki gibidir: her arama iki üyesi de koşuda bağlı olan bir DM'de, arayan başlatır, arananın bağlantısına
çalma ipucu gelir, planların payı yanıtlanan 0,80 (1–3 sn sonra kabul, 20 sn konuşma, iki taraftan biri ayrılır), reddedilen
0,07, iptal edilen 0,07, yanıtsız kalan 0,06 (sunucunun zil geçişi 30 sn'de bitirir); iki tarafa bitiş ipucu ve kart gelir.
Medya taşınmaz (P57 c): hiçbir koltuğun medya oturumu yoktur.

| Koşu | Başlangıç (UTC) | Rapor | Geçerlilik |
|---|---|---|---|
| **B1 (saniyede 5 arama)** | 06:02 | `load20261221060158`: **geçti** | **Geçerli.** Üretecin kapısı tuttu (zamanlayıcı gecikmesi p99 0,62 ms, işlemci %36,8, port tükenmesi 0); SQL maskesi sonda `0xFF00`; kararlı pencerenin 240 örneğinde yabancı süreç kuralı hiçbir şey atmadı (en büyük: `vmmem` tek örnekte 1,07) |
| **A1 (aramasız)** | 06:26 | `load20261221062620`: **geçti** | **Geçerli.** 0,49 ms, %37,0, 0; `0xFF00`; 241 örnekte atılan yok (`vmmem` tek örneklerde 1,06 ve 1,15) |
| A (aramasız) | 02:50 | `load20261221024951`: **geçti** | Üretecin kapısı tuttu (zamanlayıcı gecikmesi p99 0,49 ms, işlemci 8 çekirdeğin %38,9'u, port tükenmesi 0); SQL maskesi sonda `0xFF00`. **Yabancı süreç kuralıyla atıldı**: `vmmem` 02:58:37–02:58:47'de ardışık üç örnekte 1,23 / 2,09 / 1,92 mantıksal işlemci. Öteki `vmmem` örnekleri tek örnekte 1,18–1,35, `SearchIndexer` bir örnekte 1,00 |
| B (saniyede 5 arama) | 03:13 | `load20261221031344`: **geçti** | Üretecin kapısı tuttu (0,55 ms, %36,6, 0); SQL maskesi sonda `0xFF00`. **Yabancı süreç kuralıyla atıldı**: `vmmem` 03:20:02–03:20:37'de ardışık sekiz örnekte 1,02–2,35 |
| **B2 (saniyede 5 arama)** | 07:09 | `load20261221070837`: **geçti** | **Geçerli.** 0,56 ms, %37,4, 0; `0xFF00`; 240 örnekte atılan yok (`vmmem` beş tek örnekte 1,15–1,20) |
| B3 (saniyede 5 arama) | 07:33 | `load20261221073303`: **geçti** | Üretecin kapısı tuttu (0,59 ms, %37,5, 0); SQL maskesi sonda `0xFF00`. **Yabancı süreç kuralıyla atıldı**: `SearchIndexer` 07:46:11'de tek örnekte 3,70; `vmmem` 07:53:21–07:53:26'da ardışık iki örnekte 1,22 / 1,05. Tekrarlandı (B4) |
| **B4 (saniyede 5 arama)** | 08:03 | `load20261221080239`: **geçti** | **Geçerli.** 0,59 ms, %38,8, 0; `0xFF00`; 240 örnekte atılan yok (`vmmem` tek örneklerde 1,25 ve 1,07, `SearchIndexer` tek örnekte 1,09) |

Önce/sonranın çifti **B1 ve A1**'dir (aynı ağaç, aynı tohum, ardışık; önce aramalı); A1 aramasız tarafın geçerli tabanıdır.
İlk çift (A, B) sahibin sanal makinelerinin etkinliğiyle atıldı (bölüm 8'in kuralı: üç `vmmem` süreci kararlı pencere boyunca
düzensiz aralıklarla 0,5–2,4 mantıksal işlemci kullandı); sayıları **bozulma altında tuttu** sayılarıdır ve ikinci çifte çok
yakındır. B2, B3 ve B4 2026-12-21 07:08–08:26Z'de, makine liderin bu iş için yeniden ayırmasıyla (07:06Z'den), aynı ağaçta,
tohumda ve kümede, yeniden tohumlamadan alındı; `--source-ports`: B2 `32500-44999` (A1 ile aynı yarım; A1 06:50Z'de bitmişti,
B2 07:08Z'de başladı, TIME_WAIT çoktan bitmişti; port tükenmesi 0), B3 `20000-32499`, D3 (bölüm 12) `32500-44999`, B4
`20000-32499`. B3 atıldı ve tekrarlandı,
ortalamaya girmedi.

**Hangi kuralla ölçüldü (lider, 2026-12-21, `docs/m5-plan.md` P69).** Her koşunun geçerliliği M3 kaydının 8.1 ve 4.2
kurallarıyla okundu (bölüm 8). **9. satır M3'ün hüküm kuralıyla, değiştirilmeden yargılanır**: aramalı yükle üç geçerli geçen
koşu (M3 4.2, lider, 2026-12-02; 8.1'in P20 (hi) 2'si); bir çift yetmez ve kural sayılar görüldükten sonra gevşetilmez (P69
2). Aramalı tarafın üç geçerli geçen koşusu **B1, B2 ve B4**'tür. Aramasız taraf için ek koşu gerekmez: A1 önce/sonranın geçerli
tabanıdır, yükün kendisi M3'ün kayıtlı kalemidir (P69 2). **B1 sayılır** (P69 3): aynı kümede tek düğümlü dalga koşularından
(bölüm 11) sonraki ilk `load` koşusuydu, ama yeniden tohumlama ve örneğin yeniden başlatılması olmadan; bu M3'ün anlamında
durum değişikliği değildir. Hüküm liderindir; aşağıda ölçülen ve sınır yan yanadır.

**Hükmün sayıları** (ms, kararlı pencere; ölçülen ve sınır yan yana):

| Sayı | Sınır | **A1 (aramasız)** | **B1** | **B2** | **B4** | **B1, B2, B4'ün en kötüsü** | A (atıldı) | B (atıldı) | B3 (atıldı) |
|---|---|---|---|---|---|---|---|---|---|
| **Fan-out send→ack p99** | < 30 | **1,26** | **1,44** | **1,41** | **1,45** | **1,45** | 1,24 | 1,33 | 1,48 |
| **Sohbet send→ack p99** | < 30 | **3,16** | **3,23** | **3,23** | **3,27** | **3,27** | 3,12 | 3,15 | 3,50 |
| **Fan-out canlı teslim p99** | < 150 | **3,16** | **3,16** | **3,23** | **3,25** | **3,25** | 3,18 | 3,13 | 3,34 |
| Sohbet canlı teslim p99 | – | 3,36 | 3,46 | 3,47 | 3,43 | 3,47 | 3,34 | 3,38 | 3,67 |
| En yavaş alıcı p99 (fan-out) | – | 5,16 | 4,95 | 5,39 | 5,42 | 5,42 | 5,02 | 5,20 | 5,27 |

(B1, B2, B4 saniyede beş arama kurulurken, ~100 canlı arama; A1 aramasız.) Ulaşılan hızlar 200,00 ve 500,00/sn (yedi koşu);
15.000 istemcinin hepsi kararlı durum boyunca bağlı; kuyruk taşması, düşen çerçeve, `ResyncRequired`, `RATE_LIMITED`, hata,
zaman aşımı, atlanan gönderim, tel çifti ve canlı yol dışı ilk geliş: hepsinde 0.

**Arama yükü (B1; B'nin sayıları ayraç içinde).** 6.600 arama başlatıldı (kararlı pencerede 5,00/sn; 2.166.434 aday DM
çifti); plan ve sonuç birebir: 5.320 tamamlandı (5.262), 421 reddedildi (453), 468 iptal edildi (490), 391 cevapsız (395); paylar
0,806 / 0,064 / 0,071 / 0,059; başarısız başlatma, gelmeyen çalma, başarısız yazma, eksik
bitiş ipucu, eksik kart, sonucu planından başka arama, sunucunun yükten önce bitirdiği arama: 0. Kararlı durumda saniyede bir
sayılan canlı arama en az 87, ortalama 99,6, en çok 113 (B: 87 / 98,8 / 109). Her aramanın kartı iki tarafa da geldi (13.200 kart teslimi).

| Süre (ms; kararlı pencerede amaçlanmış aramalar) | sayı | p50 | p95 | p99 | en kötü |
|---|---|---|---|---|---|
| **Davetten karşı cihazda çalmaya** (amaçlanan an → arananın çalma ipucunun çözümlenmesi) | 6.000 | **3,63** | **4,44** | 7,04 | **102,8** |
| Başlatma (amaçlanan an → `201`'in son baytı) | 6.000 | 3,72 | 4,54 | 7,10 | 102,1 |
| Kabul (`accept`) | 4.836 | 1,85 | 2,83 | 3,57 | 50,6 |
| Kapatan yazma (`leave`, `decline`, `cancel`) | 5.648 | 2,56 | 3,54 | 4,85 | 206,9 |
| Kapatan yazmadan iki taraftaki bitiş ipucuna | 11.296 | 1,29 | 2,56 | 3,26 | 206,0 |
| Kapatan yazmadan (yanıtsızda ilk bitiş ipucundan) iki taraftaki karta | 12.000 | 2,47 | 3,56 | 4,46 | 206,0 |

B'de davetten çalmaya p50 3,65, p95 4,45, en kötü 134,2 ms; ötekiler de B1'e ±0,2 ms (p95) yakın. B1'in kapatma tarafındaki
~206 ms'lik en kötü değerler tek bir anın üç yüzüdür (aynı aramanın yazması, ipucu ve kartı); p99'lar etkilenmedi.

**B2 ve B4 (ve atılan B3), B1'in kaydettikleri.** Üçünde de 6.600 arama başlatıldı (kararlı pencerede 5,00/sn); plan ve sonuç
birebir; başarısız başlatma, gelmeyen çalma, başarısız yazma, eksik bitiş ipucu, eksik kart, sonucu planından başka arama,
sunucunun yükten önce bitirdiği ve koşu sonunda bitmemiş arama 0; 13.200 kart teslimi. Düğüm LiveKit'te 6.600 oda kurdu ve
6.600 oda sildi (hepsi `ok`), 6.600'er `room_started` ve `room_finished` webhook'u işledi; koşu sonunda LiveKit'te oda,
veritabanında çalan ya da süren arama kalmadı.

| | B1 | B2 | B4 | B3 (atıldı) |
|---|---|---|---|---|
| Sonuç: tamamlanan / reddedilen / iptal / cevapsız | 5.320 / 421 / 468 / 391 | 5.295 / 431 / 476 / 398 | 5.237 / 461 / 491 / 411 | 5.249 / 511 / 450 / 390 |
| Paylar | 0,806 / 0,064 / 0,071 / 0,059 | 0,802 / 0,065 / 0,072 / 0,060 | 0,793 / 0,070 / 0,074 / 0,062 | 0,795 / 0,077 / 0,068 / 0,059 |
| Canlı arama (kararlı; en az / ortalama / en çok) | 87 / 99,6 / 113 | 87 / 99,4 / 109 | 84 / 98,5 / 113 | 84 / 98,5 / 113 |
| **Davetten çalmaya p50 / p95 / en kötü (ms)** | **3,63 / 4,44 / 102,8** | **3,68 / 4,39 / 233,7** | **3,74 / 4,47 / 254,2** | 3,71 / 4,44 / 173,7 |
| Davetten çalmaya p99 (ms) | 7,04 | 7,47 | 7,22 | 6,76 |
| Oda kuruldu / silindi | 6.600 / 6.600 | 6.600 / 6.600 | 6.600 / 6.600 | 6.600 / 6.600 |
| `media_gone` eylemi (P48) | 0 | 0 | 0 | 0 |
| Mutabakatın "medyası yok" işareti | 26 | 16 | 20 | 14 |
| Zil geçişi / mutabakat geçişi (düğümün ömrü) | 460 / 47 | 459 / 47 | 458 / 47 | 459 / 47 |
| İşlemci, kararlı (çekirdek): düğüm / SQL / LiveKit / üreteç | 5,70 / 0,275 / 0,03 / 2,95 | 5,82 / 0,288 / 0,02 / 2,99 | 5,97 / 0,294 / 0,03 / 3,11 | 5,63 / 0,302 / 0,04 / 3,00 |

Davetten çalmaya en kötü değer üç geçerli koşunun en kötüsü 254,2 ms'dir (B4; p99 7,2 ms); başlatmanın kendi en kötüsü de
aynı büyüklüktedir (B2 233,8, B4 250,1 ms): gecikme çalmanın tesliminden çok başlatmanın kendisinde görünür (ayrılmadı). Düğümün işlemcisi aramalı üç koşuda 5,70–5,97, aramasız A1'de 5,69 çekirdek; aramaların payı bu yayılımın
içindedir.

**İşlemci** (çekirdek, kararlı pencere; süreç kimliğiyle, 250 ms'de bir): düğüm A1 5,69 / B1 5,70 (A 5,86 / B 5,53); SQL A1
0,265 / B1 0,275 (0,29 / 0,33); LiveKit B1 0,03 (B 0,02); üreteç A1 2,96 / B1 2,95. Aramaların düğüme getirdiği iş bu ölçekte
ayırt edilemedi (geçerli çiftte fark 0,01 çekirdek; ilk çiftte düğüm aramalıda daha azdı: koşudan koşuya yayılım, bölüm 1);
SQL'e getirdiği ~0,01 çekirdektir (aşağıda, dakikada ~0,4 işlemci saniyesi).

**Medya sunucusunun gördüğü (B1; B aynı).** Düğüm LiveKit'in oda hizmetinde 6.600 oda kurdu ve 6.600 oda sildi (hepsi `ok`),
6.600 `room_started` ve 6.600 `room_finished` webhook'u aldı ve işledi (LiveKit'in kendi logu da 6.600'er satır yazar; logda
tek bir hata satırı: başlangıçta "bu platformda işlemci izleme yok", Windows ikilisinde her koşuda); koşu sonunda LiveKit'te oda kalmadı, veritabanında çalan ya da süren arama
kalmadı (önce ve sonra 0). Arama işleri düğümün ömrü boyunca (~24 dk) 460 zil geçişi ve 47 mutabakat geçişi yaptı: zil geçişi
8.184 yeniden duyuru ve 365 süre dolumu (B: 8.240 ve 377), mutabakat geçiş başına bir `ListRooms` ve odası olan her arama için
bir `ListParticipants` (4.372; geçiş başına ~93). A1'de işler aynı sıklıkta koştu (453 ve 46 geçiş, 45 `ListRooms`), bir şey
bulmadı.

**P48: hiçbir koltuk 45 saniye kuralıyla bitmedi.** Kuralın uygulanma sayısı `yanki.calls.jobs.actions{action=media_gone}` B1'de
ve B'de 0; yükün yanıtlanmış aramalarından hiçbiri yükün kapatmasından önce bitmedi (`endedByServer` 0). Mutabakat B1'de 26
(B'de 18) koltuğu "medyası yok" diye işaretledi (hiç medya oturumu açmayan koltuk alındığı andan sayılır); hiçbiri 45 saniyeye varmadı (yanıtlanan arama
~22 sn yaşar).

**Kartın yazılması gönderimin yanında** (SQL, geçerli çiftin kararlı penceresinin 15 dakikası, `sql-window.ps1`, B1
06:06:33–06:21:33Z ve A1 06:30:56–06:45:56Z; yürütme başına mantıksal okuma ve işlemci, B1'den; A1'in sıradan gönderim
deyimleri ±0,07 okuma ve ±0,001 ms içinde aynıdır). Sıradan gönderim dört deyimdir: tekrarı arayan okuma (4 okuma, 0,037 ms),
mesajın yazılması (13,4; 0,063 ms), gönderenin okuma imleci (8,05; 0,026 ms), konuşmanın `last_seq`'i (3,04; 0,024 ms): ~28,5
okuma, ~0,15 ms. Kart kendi toplu işidir (`SqlCallCardWriter`, gönderim yolunda değil) ve altı deyimdir; aynı tablolara
yazar ama metinleri gönderiminkinden ayrıdır (SQL görüntüsünde ayrı girdiler): uygunluk (3 okuma, 0,015 ms), türetilmiş
anahtarın tekrar denetimi (`IF EXISTS`, 4; 0,044 ms), `last_seq` (3,04; 0,025 ms), aramanın satırına kartın kimliği (5,07;
0,022 ms), mesajın yazılması (16,9; 0,126 ms), kart durumu, üyelik sürümü ve kartın geri okunması (7; 0,053 ms): **~39 okuma,
~0,29 ms**, sıradan gönderimin ~1,4 katı okuma ve ~1,9 katı işlemci. Saniyede beş kartla bu dakikada ~0,09 işlemci saniyesidir.
Bütün SQL deyimleri A1'de dakikada 6,93, B1'de 7,32 işlemci saniyesi; aramaların kendi deyimleri (kurma, katılımcı satırları,
durum geçişleri, yerleşim, işler, kart) B1'de dakikada ~0,3 saniye (geri kalan fark koşudan koşuya yayılımdır). Yükün
yanında yazılan kart sohbet onayını ölçülebilir biçimde değiştirmedi (p99 3,16 → 3,23 ms) ve iki tarafa kapatmadan p99
4,5 ms'de ulaştı (sohbetin canlı teslimi p99 3,5 ms). (Atılmış ilk çiftin deyim değerleri bunlara ±0,1 ms ve ±2 okuma içinde
yakındır; karşılaştırmaya girmez.)

**Arama işlerinin dakikalık bedeli (~100 canlı arama).** Zil geçişi dakikada ~19,5, mutabakat ~2; bir mutabakat geçişi ~92
oda hizmeti çağrısı yapar. İşlerin SQL deyimleri dakikada 0,01 işlemci saniyesinin altındadır (SQL görüntüsünden; bazı
girdiler pencerede yeniden derlendi, sayımları eksik kalır, aşağıda); düğüm tarafındaki işlemcisi düğümün toplamından
ayrılamadı. Gözlem: mutabakatın eksik kart taraması (`IX_calls_uncarded`'ın deyimi) geçerli çiftte A1'de yürütme başına 539
okuma yaptı ve pencerede onlarca kez yeniden derlendi (B1'in görüntüsünde girdisi yok; atılmış ilk çiftte B 410, A 47); toplam
bedeli dakikada birkaç milisaniyedir; olduğu gibi not edildi, nedenine bakılmadı (lider, 2026-12-21, P69 5).

**Durum yolu** (9. satırın son cümlesi; *ekleme, 2026-12-21, kapanış denetimi*). M5 durum yolunun kodunu değiştirdi: P22 ile
düğümler arası durum bilgisi oturum kimliklerini de taşır (`PresenceDirectory`, `m5-push-presence`); satırın "değişirse bu
satıra girer" cümlesi bu değişikliği kapsar. Bu bölümün yükü durum yolunu ölçmez: M3'ün üreteci (`docs/load-tools.md`,
`server/tools/Yanki.WsLoad`) hiçbir bağlantıda durum aboneliği açmaz (`PresenceSubscribe` göndermez), koşu tek düğümlüdür ve
kararlı pencerede kopuş yoktur; durum dizininin geçişleri yalnız rampada koşar, abonelere `PresenceUpdate` dağıtımı ve küme
yayını hiç koşmaz. Değişikliğin önce/sonrası bölüm 1'dedir: T1 (P22'den hemen önceki `main`) ile TB (P22 içinde, M5 modülleri
kayıtsız) ve TH aynı üreteçle (TH'nin aracı), iki düğümlü kümede, 6.000 istemcinin yeniden bağlanma dalgasıyla; varlık
çerçeveleri düğüm başına üç ağaçta da 12.001, dalganın işlemci süresi ve gönderim yolu koşudan koşuya değişimin içinde. O
bölüm paylaşılan makinededir ve tanıdır, bir çıkış satırını kapatmaz. Bölüm 11'in tabanı P22'den ve M5'in öteki
modüllerinden önceki ağaçtır (yalnız P22'yi ayırmaz): fark geçerli koşularla anlamlı değil, yön başın aleyhine. Kişi başına
iki cihazlı dalganın (bölüm 12) geçerli koşusu yoktur, M7'ye kaldı. Gösterilmeyenler: durum aboneliği olan istemcilerle yük
(abonelere dağıtım) ve kişi başına birden çok oturumla geçerli bir dalga.

**Göstermedikleri.** Medya taşıyan aramalar (P57 c
gereği yok); birden çok düğüm (aramanın ipucu ve kart küme bağlantısından geçmedi); grup aramaları ve toplantılar; push açıkken
yük; düğüm tarafında arama işlerinin işlemcisinin ayrı ölçüsü.

**Komutlar.** `yanki-cluster load --name m5load --root <küme klasörü> --users 15000 --source-ports 20000-32499 --media
<livekit-server.exe> --wsload:call-rate 5` (B1) ve aynısı `--source-ports 32500-44999` ile, `call-rate`'siz (A1); ilk çiftte
A önce, B sonra; B2, B3 ve B4 B1'in komutuyla, yukarıdaki `--source-ports` yarımlarıyla; her birinin yanında
`pwsh server/tools/Yanki.Cluster/scripts/sql-window.ps1 -Root <küme klasörü>` ve `sample-cpu.ps1 -PidFile <bizim süreçler>`
(5 sn). `YANKILOAD_RUN_SECRET` tohumdaki sırdır.

## 10. Bağlantı açılışındaki kurtarma okuması: yeniden bağlanma dalgasında aramaların okuması (9. satır; 2026-12-21, `m5-measure-load`)

**Ne soruldu.** Aramaların değiştirdiği okuma: yeniden bağlanan istemci `Welcome`'dan hemen sonra, gecikmesiz `GET
/api/v1/calls` ister (`docs/protocol.md` "Arama ipucu" kural 6). Aynı ağaçta ve aynı tohumda dalga bu okumayla (`--calls http`)
ve onsuz (`--calls off`) karşılaştırıldı. Arama yükü yoktu (liste boş döner; okumanın bedeli boş listenin bedelidir: kişinin
konuşmalarındaki canlı aramaları arayan sorgu). "M5'in aramalarından önceki son ağaç"a karşı önce/sonra bölüm 11'dedir (o
ağaçta M5 modülleri kayıtlı değildir ve P22 yoktur), ama orada iki ağaç da okumasız koştu: bağlantı açılışının M5'teki tam
önce/sonrası bu iki karşılaştırmanın toplamıdır (bölüm 11: modüller ve P22; bu bölüm: okuma, başın kendi içinde) ve
hiçbiri tabana karşı okumalı başı tek başına ölçmez. Bölüm 1 modüllerin kayıtlı ve boşta olmasının dalgayı değiştirmediğini
zaten göstermişti.

**Koşullar.** Bölüm 8; `yanki-cluster wave --nodes 1 --users 5000 --chat-rate 300 --fanout-rate 20 --warmup 30s --duration
120s --media <livekit-server.exe> --wsload:reconnect-at 60s --wsload:reconnect-fraction 1` (tek düğüm, küme bağlantısı kapalı,
medya sunucusu yapılandırılmış; kararlı durumun 60. saniyesinde 5.000 bağlantının hepsi denetimsiz düşürülür, her istemci
kendi [0, 2 sn] gecikmesiyle ve 50 konuşmalık resume kümesiyle döner); sıra off, off, http, http, off, off, http (ilki durum
değişikliğinden sonraki koşu, kayıt dışı). Tek düğümde P22'nin bağlantı açılışındaki oturum kaydı dalganın içindedir; küme
bağlantısının varlık çerçeveleri (oturum kimlikleriyle) bölüm 12'dedir.

| Koşu | Karar | `Welcome` p50 / p99 / en kötü (ms, dalga) | Aramaların okuması p50 / p99 (ms, düşürmeden yanıtın son baytına) | Düğüm işlemcisi, dalganın ilk 15 sn'si (işlemci sn) | dalgadan önceki düzeyin üstü | SQL, ilk 15 sn | Sohbet ack p99 (kararlı) | Dalga dakikasında öteki göndericilerin sohbet ack p99 |
|---|---|---|---|---|---|---|---|---|
| R0-off (kayıt dışı) | geçti | 1.001 / 2.159 / 2.283 | – | 21,3 | 16,9 | 17,5 | 2,54 | 9,8 |
| R1-off | geçti | 994 / 2.130 / 2.258 | – | 23,0 | 19,1 | 16,9 | 3,08 | 9,3 |
| R1-http | geçersiz (fan-out hızı 19,78/sn) | 1.020 / 1.986 / 2.027 | 1.021 / 1.989 | 28,9 | 20,1 | 16,5 | 3,71 | 11,4 |
| R2-http | geçti | 1.021 / 1.989 / 2.034 | 1.025 / 1.989 | 20,0 | 16,0 | 18,0 | 3,22 | 23,3 |
| R2-off | geçti | 994 / 2.011 / 2.110 | – | 28,3 | 13,8 | 17,5 | 2,62 | 17,0 |
| R3-off | geçti | 1.035 / 1.997 / 2.043 | – | 21,1 | 17,5 | 18,2 | 2,60 | 10,6 |
| R3-http | geçersiz (fan-out hızı 19,78/sn) | 1.056 / 1.991 / 2.015 | 1.057 / 1.994 | 22,6 | 20,0 | 17,0 | 3,09 | 9,5 |

Her koşuda 5.000 yeniden bağlanmanın hepsi `Welcome` ve `ReplayComplete` aldı (p99 1,99–2,16 sn) ve eşitlendi (`/sync` p99
9,47–9,60 sn: üretecin [0, 8 sn] bekleme kuralı); aramaların okuması hiç başarısız olmadı. "Dalgadan önceki düzeyin üstü" =
ilk 15 saniyenin işlemci saniyesi − 15 × dalgadan önceki 10 saniyenin düzeyi (düğümün o düzeyi R1-http'de 0,59, R2-off'ta 0,97
çekirdek, ötekilerde 0,17–0,29: bölüm 1'in gözlemi, düzey koşudan koşuya iki kademede oynar). İki koşunun geçersizliği
üretecin kendisindendir: dalga fan-out göndericilerinin 50'sini de düşürür ve o saniyedeki gönderimleri atlanır
(`skippedDisconnected` 21–26); üretecin hız kuralı atlananı saymaz (kaos sürücüsünün kuralı sayar), hız %1'in hemen dışında
kalır. Sayıları tanı olarak yazıldı; aşağıdaki karşılaştırmaya girmez. Geriye kalan karşılaştırma **bir geçerli okumalı
koşuya (R2-http) karşı üç geçerli okumasız koşudur (R1-off, R2-off, R3-off)**; R0-off kayıt dışıdır. Kabul edilen kuralla
(bölüm 8, lider, 2026-12-21, P69) koşuların durumu: R1-off, R2-off, R3-off ve R2-http **geçerli** (Defender'ın iki süreci
yalnız dalganın [−5, +15] sn'sinde, `NisSrv` en çok 1,47; pencere dışında ≥ 1 yok; `vmmem` en çok 0,65); R1-http ve R3-http
yabancı süreç kuralıyla temiz ama üretecin hız kuralıyla **geçersiz** (tanı); R0-off yabancı süreç kuralıyla temiz,
**kayıt dışı**. Lider bu bölüm için yeni koşu istemedi (P69 4): sayılar böyle kalır.

**Okuma** (geçerli koşulardan; geçersiz iki okumalı koşu ayrıca, tanı olarak).

- **Aramaların okuması dalgaya pahalı değil.** Okuma `Welcome`'dan sonra gecikmesiz gider ve yanıtı `Welcome`'dan p50'de
  birkaç ms sonra gelir (R2-http'de okuma ile `Welcome` p50'lerinin farkı 4,1 ms; geçersiz R1-http ve R3-http'de 1,0 ms);
  `Welcome` ve oynatma süreleri iki kipte aynıdır (p50 ve p99'u üretecin 0–2 sn'lik gecikmesi belirler).
- **Düğümün işlemcisinde fark gösterilemedi.** İlk 15 saniyenin fazlası R2-http'de 16,0, okumasız üç koşuda 13,8–19,1 işlemci
  saniyesidir: tek koşu okumasızların aralığının içindedir; bir koşuya karşı üç koşuyla fark söylenemez. SQL'in işlemcisi
  aynıdır (R2-http 18,0; okumasız 16,9–18,2). Tanı: geçersiz R1-http ve R3-http'nin fazlası 20,1 ve 20,0, okumasızların
  üstünde; bir yön düşündürür ama kaydın kuralı onları dışlar. Farkı söylemek için en az iki geçerli okumalı koşu daha
  gerekir (alınmadı: lider ek koşu istemedi, P69 4; geçersizlik üretecin hız kuralının dalgada atlanan gönderimleri saymamasındandır, koşu tekrarı
  rastlantıya kalır).
- Kararlı pencerenin sohbet onayı R2-http'de 3,22, okumasız üç koşuda 2,60–3,08 ms (p99; tanı: geçersiz okumalılar 3,09 ve
  3,71); hepsi sınırın (30 ms) çok altındadır. Dalga dakikasındaki öteki göndericilerin onayı R2-http'de 23,3, okumasız üç
  koşuda 9,3–17,0 ms (tanı: geçersiz okumalılar 11,4 ve 9,5): tek koşunun yüksek değeri okumalı koşuların kendi yayılımından
  ayrılamaz, fark gösterilmiş sayılmaz.

**Göstermedikleri.** Canlı aramalar varken okuma (boş liste; dolu listenin bedeli `m5-calls-finish`'in ölçüsüdür: 1.000
kişide 39 okuma, 0,03 ms); okumanın işlemci bedelinin bir koşudan fazlasıyla ölçüsü; aramalardan önceki ağaca karşı okumalı
baş (yukarıda: bölüm 11 ile bu bölümün toplamı); birden çok düğüm; 15.000 istemcilik dalga.

**Komut.** Yukarıdaki `wave` komutu, `--source-ports` koşudan koşuya yarım aralık değiştirerek ve `--wsload:calls off|http`.

## 11. Kopuştan sonraki 15 saniyede düğümün işlemcisi: M5'in aramalarından önceki ağaca karşı (2026-12-21, `m5-measure-load`)

**Ne soruldu.** `m5-calls-finish`'in dalga çiftinde kopuştan sonraki 15 saniyede düğümün işlemci süresi tabanda 27,7 ve 25,9
sn, başta 27,3 ve 34,0 sn çıkmıştı (paylaşılan makine; sonuç kesin değildi). Makine ayrılmışken taban ve baş yeniden, altışar
koşuyla ölçüldü (geçerli koşular farkı söylemeye yetmedi: aşağıda). Aynı karşılaştırma bölüm 10'un sorduğu "aramalardan önceki son ağaca karşı bağlantı
açılışı"nın aramaların okuması dışındaki parçasıdır (iki ağaç da okumasız; okuma bölüm 10'dadır, aşağıdaki son madde).

**Ağaçlar.** Taban = `cc137202` (`m5-calls-finish`'in tabanı): M5 modülleri ürüne kayıtlı değil (`m5-integration` sonradır),
P22 yok, arama uçları yok. Baş = bu paketin `main`'i (`7f12cc08`): M5'in hepsi kayıtlı, P22'nin oturum kaydı, medya düğümü
yapılandırılmamış (arama işleri dinlenir). Taban kendi kaynağından `git archive` ile çıkarılıp Release derlendi; iki tarafı da
bu paketin aynı aracı, aynı kümede ve tohumda sürdü (`wave --server-build <tabanın yanki.exe klasörü>`). Tabanın ikilisi bugünün
şemasında açıldı ve koştu (aradaki iki göç yalnız arama tablolarına sütun ekler; taban o tablolara dokunmaz).

**Koşullar.** Bölüm 8; `yanki-cluster wave --nodes 1 --users 5000 --chat-rate 300 --fanout-rate 20 --warmup 30s --duration 120s
--wsload:reconnect-at 60s --wsload:reconnect-fraction 1` (tek düğüm, medya yok, aramaların okuması yok: `--calls off`); sıra
(ilk koşu kayıt dışı, baş) T B B T T B, sonra T B B T T B (T = taban, B = baş). İşlemci süresi düğüm sürecinin
`TotalProcessorTime`'ından, 250 ms'de bir; "fazla" = ilk 15 saniyenin işlemci saniyesi − 15 × dalgadan önceki 10 saniyenin
düzeyi (çekirdek, tabloda).

| Koşu | Ağaç | Karar | İlk 15 sn işlemci sn | Dalgadan önceki düzey (çekirdek) | Fazla | `Welcome` p50 / p99 (ms) | Sohbet ack p99 (ms) |
|---|---|---|---|---|---|---|---|
| T1 | taban | geçti | 19,7 | 0,25 | 15,9 | 987 / 2.234 | 2,87 |
| B1 | baş | geçti | 17,5 | 0,26 | 13,6 | 1.007 / 2.018 | 2,71 |
| B2 | baş | geçti | 24,6 | 0,34 | 19,5 | 1.019 / 2.031 | 2,48 |
| T2 | taban | geçersiz (fan-out hızı) | 19,6 | 0,23 | 16,1 | 988 / 2.404 | 2,71 |
| T3 | taban | geçti | 31,8 | 1,18 | 14,1 | 1.040 / 2.004 | 3,03 |
| B3 | baş | geçti | 22,4 | 0,21 | 19,3 | 999 / 2.247 | 2,58 |
| T4 | taban | geçti | 17,5 | 0,20 | 14,5 | 1.027 / 2.332 | 2,54 |
| B4 | baş | geçti | 21,3 | 0,28 | 17,2 | 1.020 / 2.044 | 2,60 |
| B5 | baş | geçti | 22,5 | 0,31 | 17,8 | 1.013 / 1.988 | 2,78 |
| T5 | taban | geçti | 18,9 | 0,33 | 13,9 | 1.009 / 2.224 | 2,70 |
| T6 | taban | geçersiz (fan-out hızı) | 28,6 | 1,13 | 11,6 | 1.034 / 2.269 | 2,55 |
| B6 | baş | geçti | 20,6 | 0,27 | 16,6 | 1.008 / 2.158 | 2,48 |

Yabancı süreç kuralı, kabul edilen kuralla (bölüm 8, lider, 2026-12-21, P69): on iki koşunun hepsi temiz; Defender'ın iki
süreci yalnız dalganın [−5, +15] sn'sinde (`NisSrv` en çok 1,6), pencere dışında ≥ 1 yok; `vmmem` tek örneklerde en çok
1,02. Böylece T1, T3, T4, T5 ve B1–B6 **geçerli**; T2 ve T6 bölüm 10'daki gibi üretecin kendi hız kuralıyla **geçersiz**
(işlemci sayıları tanı olarak gösterildi). Lider bu bölüm için yeni koşu istemedi (P69 4). 5.000 yeniden bağlanmanın hepsi
`Welcome` ve `ReplayComplete` aldı, `/sync` p99 9,47–9,58 sn.

**Okuma.**

- **Yön başın aleyhine, fark geçerli koşularla anlamlı değil.** Teste yalnız geçerli koşular girer: taban T1, T3, T4, T5
  (dört), baş B1–B6 (altı); T2 ve T6 üretecin hız kuralıyla geçersizdir ve dışarıda kalır. Fazla geçerli tabanda 13,9–15,9
  (ortanca 14,3), başta 13,6–19,5 (ortanca 17,5; fark ~3 işlemci saniyesi); Mann–Whitney U = 4, n = 4 ve 6, kesin iki yönlü
  p ≈ 0,11 (bu büyüklükte %5 için U ≤ 2 gerekir): **anlamlı değil**. Altı baş koşusunun beşi bütün geçerli taban koşularının
  üstündedir, yön düşündürücüdür; fazla kararlı pencerenin ortalamasından sayılınca da U = 4 (taban 12,5–13,9, baş 12,2–16,7).
  Geçersiz iki taban koşusu da sayılsaydı U = 5, n = 6 ve 6, p ≈ 0,04 çıkardı; bu, kaydın kendi kuralının dışladığı
  koşulara dayanır ve hüküm sayılmaz. Farkı söylemek için en az iki geçerli taban koşusu daha gerekir (alınmadı: lider ek koşu istemedi, P69 4).
  Fark gerçekse 5.000 yeniden bağlanmada bağlantı başına ~0,6 ms işlemcidir. Düzeyi yüksek iki taban koşusu (T3, T6: düğüm dalgadan önce 1,1–1,2 çekirdekte; bölüm
  1'in "iki kademe" gözlemi) ham sayıyı büyütür, fazlayı büyütmez: karşılaştırma fazlayla okunmalıdır. `m5-calls-finish`'in
  34,0'ı bu kademeyle açıklanabilir; bu paket onu tekrar etmedi.
- **Bağlantı açılışının süresi değişmedi.** `Welcome` p50 iki ağaçta ~1,0 sn (üretecin 0–2 sn'lik gecikmesi), p99 tabanda
  2,00–2,40, başta 1,99–2,25 sn; sohbet onayı p99 iki ağaçta 2,5–3,0 ms.
- Farkı hangi parçanın yaptığı (M5 modüllerinin bağlantı açılışındaki işi, P22'nin oturum kaydı, öteki değişiklikler)
  ayrılmadı; iz alınmadı. Fark, gerçekse, sınırların çok altındadır: 15.000 istemcilik bir dalgada (bölüm 9'un ölçeği) ~9
  işlemci saniyesi eder.
- **Bu bölüm bağlantı açılışının M5'teki tam önce/sonrası değildir.** İki ağaç da `--calls off` ile koştu: baş, M5 istemcisinin
  her `Welcome`'dan sonra yaptığı aramaların okuması olmadan ölçüldü. Tam önce/sonra iki karşılaştırmanın toplamıdır: bu bölüm
  (M5 modülleri ve P22) ile bölüm 10 (aramaların okuması, başın kendi içinde); aramalardan önceki ağaca karşı okumalı baş
  tek başına ölçülmedi.

**Göstermedikleri.** Fazlanın nedeni; farkın anlamlı olup olmadığı (geçerli koşularla p ≈ 0,11); aramaların okumasıyla baş
(bölüm 10); birden çok düğüm (küme bağlantısının varlık bedeli bölüm 12'dedir); medya düğümü yapılandırılmışken taban (tabanda
medya yok).

**Komut.** Yukarıdaki `wave` komutu; taban için ayrıca `--server-build <taban ağacının server/src/Yanki.Server/bin/Release/net10.0
klasörü>` (taban `git archive cc137202 server api deploy .editorconfig global.json .config` ile çıkarılıp `dotnet build
src/Yanki.Server/Yanki.Server.csproj -c Release` ile derlendi).

## 12. Kişi başına iki cihazla dalga ve küme bağlantısının yükü (P39 b; 2026-12-21, `m5-measure-load`)

**Ne soruldu.** İki cihazlı bir dalga düğüm başına varlık çerçevelerini ikiye katlar ve eş kuyruğunun 16.384'lük sınırına
karşı hiç ölçülmemişti; bölüm 1 düğüm başına baytı yalnız hesaplamıştı (~0,52'ye karşı ~0,73 MB). Bu bölüm baytı ve kuyruğun
derinliğini düğümün kendi yazıcısından sayar ve bir şey düşüp düşmediğine bakar.

**Koşullar.** Bölüm 8; iki `api` düğümü (16-23 ve 24-31), küme bağlantısı açık, düğümler sınama düğümü olarak
`--testnode-mesh-dump` ile (`docs/load-tools.md`, "Küme bağlantısının ölçüsü"); medya sunucusu yok. `yanki-cluster wave --nodes 2
--users 15000 --chat-rate 300 --fanout-rate 20 --warmup 30s --duration 120s --mesh-probe --wsload:reconnect-at 60s
--wsload:reconnect-fraction 1 --wsload:reconnect-delay-max 0s` ve `--wsload:devices 1|2`: 15.000 kişi, bir cihazla 15.000,
iki cihazla 30.000 bağlantı (kişinin iki cihazı iki düğüme düşer: ilk uç `o mod 2`); kararlı durumun 60. saniyesinde bütün
bağlantılar denetimsiz düşürülür ve **beklemeden** (sıfır bekleme) döner. Sıra iki (kayıt dışı), bir, iki, iki, bir; ayrıca
2026-12-21 07:57Z'de, bölüm 9'un B3'ünden hemen sonra, **ölçüsüz** bir iki cihazlı koşu (D3: aynı komut `--mesh-probe`'suz;
düğümler ürünün `yanki.exe`'si, kuyruk ve bayt sayılmaz). Varlık çerçeveleri P22'den beri oturum kimliklerini de taşır: bu
dalga onu içerir.

| Koşu | Cihaz | Karar | Eş kuyruğunun en derini (n0→n1 / n1→n0) | Varlık çerçevesi, yön başına (adet; MB) | Bütün küme baytı, yön başına (MB) | Düşen küme çerçevesi, kuyruk taşması | `Welcome` p50 / p99 / en kötü (ms) | Sohbet ack p99 (kararlı) | Dalga dakikasında öteki göndericilerin sohbet ack p99 | İlk 15 sn işlemci sn: düğüm 0 / düğüm 1 / SQL |
|---|---|---|---|---|---|---|---|---|---|---|
| D0 (kayıt dışı) | 2 | kaldı (sohbet ack) | **11.216** / 448 | 60.001; 2,56 | 17,4 / 17,7 | 0, 0 | 3 / 367 / 520 | 33,3 | 185,6 | 50,0 / 52,9 / 56,1 |
| D1 | 1 | geçti | 6.373 / 1.654 | 30.001; 1,85 | 16,9 / 16,8 | 0, 0 | 3 / 251 / 288 | 16,5 | 126,2 | 36,9 / 36,8 / 50,2 |
| D1 | 2 | geçti | 4.045 / 238 | 60.001; 2,56 | 17,5 / 17,6 | 0, 0 | 3 / 227 / 331 | 29,2 | 175,4 | 52,4 / 53,8 / 56,1 |
| D2 | 2 | kaldı (sohbet ack) | 4.063 / 143 | 60.001; 2,56 | 17,6 / 17,5 | 0, 0 | 3 / 319 / 394 | 33,0 | 146,3 | 51,8 / 49,0 / 55,2 |
| D2 | 1 | geçti | 6.540 / 4.524 | 30.001; 1,85 | 16,8 / 16,9 | 0, 0 | 3 / 122 / 165 | 15,4 | 129,5 | 35,1 / 36,1 / 47,7 |
| D3 (ölçüsüz) | 2 | kaldı (fan-out ve sohbet ack) | ölçülmedi | ölçülmedi | ölçülmedi | 0, 0 | 3 / 302 / 518 | 34,7 | 217,9 | 51,1 / 52,7 / 54,0 |

Bayt protobuf boyutudur (çerçevenin kendi kodlaması; HTTP/2 ve TLS çerçevelemesi yok), MB = 10⁶ bayt, bütün koşu (rampa,
ısınma, kararlı durum). Kuyruk derinliği yazıcının her alışında okunur (en derini). Üretecin zamanlayıcı gecikmesi p99 bir
cihazla 0,38, iki cihazla 1,29–3,11 ms (kapı 5 ms); üreteç 8 çekirdeğin %21'ine kadar.

**Geçerlilik** (kabul edilen kuralla: bölüm 8, lider, 2026-12-21, P69). İki cihazlı her koşuda Defender'ın ağ denetimi
(`NisSrv` 2,0–2,4) ve tarama motoru (`MsMpEng` 1,1–1,2) 30.000 yeniden bağlanmanın ardından dalgadan sonraki 20–25 sn
boyunca koşar, yani [−5, +15] sn'lik pencerenin dışında da ≥ 1'dir; kural pencereyle sınırlıdır, bu koşular atılır.
Koşu koşu:

- **D1-bir ve D2-bir: geçerli** (Defender yalnız pencerede; `vmmem` tek örneklerde en çok 0,97).
- **D1-iki: bozulma altında tuttu** (geçti; Defender pencerenin dışında ≥ 1).
- **D2-iki: bozulma altında kaldı** (sohbet onayıyla kaldı; Defender pencerenin dışında, ayrıca `vmmem` ardışık iki örnekte
  1,36 ve 1,19).
- **D0: kayıt dışı** (sıranın ilk koşusu; ayrıca kaldı ve Defender pencerenin dışında).
- **D3 (ölçüsüz): bozulma altında kaldı** (fan-out ve sohbet onayıyla kaldı; `vmmem` dalgadan 37–12 sn önce ardışık altı
  örnekte 1,10–1,48, Defender dalgadan 18 sn sonra `NisSrv` 2,42 ve `MsMpEng` 1,15). Tanıdır, hükme girmez.

Böylece bu bölümde geçerli koşular yalnız bir cihazlı D1-bir ve D2-birdir; iki cihazlı bütün sayılar bozulma altındadır ve
tanı olarak okunur. Sahibin sanal makineleri ve Defender'ın bu dalgadaki işi her iki cihazlı koşuda tekrarlandığından
geçerli bir iki cihazlı koşu bu makinede rastlantıya kalır.

**Ölçünün kendi bedeli.** D0–D2 `--mesh-probe` ile alındı: sınama düğümünün ölçüsü küme bağlantısının yazıcısında, her çerçeve
için yazmadan önce çalışır (`CalculateSize`, kuyruk sayacının yansımayla okunması, iki eşzamanlı sözlük güncellemesi). Yazıcıyı
biraz yavaşlatır ve düğüme işlemci ekler: kuyruk derinliği ve düğüm işlemcisi ürüne göre biraz kötümserdir. **Ölçüsüz D3**
onayın ne kadarının ölçüye ait olduğunu sormak içindi: kararlı pencerenin sohbet ack p99'u 34,7 ms (ölçülü iki cihazlı
koşularda 29,2–33,3), fan-out ack p99 31,9 (ölçülülerde 20,1–26,7), dalga dakikasında öteki göndericilerin sohbet ack p99'u
217,9 (ölçülülerde 146–186); dalganın ilk 15 sn'sinde düğümler 51,1 ve 52,7, SQL 54,0 işlemci saniyesi (ölçülülerde 49–54
ve 55–56). Ölçüyü kaldırmak onayı düşürmedi: dalga dakikasının onayı ölçüye ait görünmüyor. D3 bozulma altındadır (yukarıda;
`vmmem` dalgadan önce, Defender dalgadan sonra), tek koşudur ve ölçülülerin üstünde kalması bu bozulmadan ayrılamaz: ölçünün
bedeli için bir rakam söylemez, yalnız onayın büyük kısmının ölçüden gelmediğini düşündürür. Ölçüsüz koşuda kuyruk derinliği
ve bayt sayılmaz (ürünün kuyruk göstergesi yok; yalnız ölçü okur); düşen küme çerçevesi ve kuyruk taşması iki düğümde de 0.

**Okuma.**

- **Eş kuyruğu sınıra varmadı, hiçbir şey düşmedi.** Geçerli bir cihazlı koşularda en derin kuyruk 6.540 (D2-bir;
  16.384'ün %40'ı); iki cihazla, bozulma altında, 4.045 (D1-iki; %25) ve 4.063 (D2-iki). Kayıt dışı D0'da (iki cihaz, sohbet onayıyla da
  kaldı) 11.216 (%68, düğüm 0'dan düğüm 1'e) görüldü; bu tek bir kayıt dışı koşunun değeridir. Hiçbir koşuda düşen küme
  çerçevesi ve istemci kuyruğu taşması yok. Derinlik çerçeve sayısını izlemiyor (bir cihazlı koşuların tepesi D1-iki ve D2-iki'ninkinden
  büyük): onu çerçeve sayısından çok yazıcının o saniyelerdeki gecikmesi belirler (düğümler dalgada
  3,2–3,6 çekirdek kullanır; ölçünün kendisi de yazıcıdadır, yukarıda). Kayıt dışı koşunun %68'i, sıfır beklemeli bir dalgada
  16.384'ün yarıdan fazlasının kullanılabileceğini düşündürür; güvenli pay bu koşularla söylenemez.
- **İki cihaz varlık çerçevelerini ikiye katlar, baytı 1,38 katına çıkarır.** Yön başına 30.001'e karşı 60.001 çerçeve,
  1,85'e karşı 2,56 MB (ortalama çerçeve 61,7'ye karşı 42,7 bayt: ikinci cihazın geçişi kişinin kendi geçişinden kısa bir
  oturum farkıyla gider). Bölüm 1'in hesabı (6.000 kişide ~0,73 MB) ölçülene uyar: 15.000 kişide bir cihazla 1,85 MB = 6.000
  kişide ~0,74 MB. Küme bağlantısının bütün baytını mesajların yayını (`Publish`, ~15 MB) belirler; varlık ondan küçüktür.
- **İki cihazlı sıfır beklemeli dalga sohbet onayını sınıra getirir** (bozulma altında; tanı). Kararlı pencerenin sohbet ack
  p99'u iki cihazla 29,2 (D1-iki) ve 33,0 ms (D2-iki; kayıt dışı D0'da 33,3; ölçüsüz D3'te 34,7), bir cihazla 15,4–16,5 ms; fark dalga dakikasındadır (öteki göndericilerin p99'u
  146–186'ya karşı 126–130 ms). Dalganın ilk 15 saniyesinde düğümlerin her biri 49–54 (bir cihazla 35–37), SQL 55–56 (bir
  cihazla 48–50) işlemci saniyesi kullanır (SQL'in 8 mantıksal işlemcisinin ~3,7'si); üreteç de 64–66 (bir cihazla 41–43) ve
  kendi gecikmesi büyür (p99 1,3–3,1 ms; onayın damgası alma döngüsünde atılır, tıkanan havuz onayı geç damgalar,
  `docs/load-tools.md` "Doygunluk"). Hangisinin onayı uzattığı ayrılmadı; ölçüsüz D3 onayı düşürmedi (yukarıda), yani onay
  küme ölçüsünden gelmiyor görünür. Bu, 9. satırın yükü değildir (orada dalga yok;
  istemci gerçekte [0, 2 sn] bekler); kayda tanı olarak girer. İki cihaz kişi başına bir bağlantı, bir oynatma ve bir kurtarma
  `/sync`'i daha demektir: küme bağlantısının baytı bu işin küçük bir parçasıdır.

**Göstermedikleri.** İstemcinin gerçek [0, 2 sn] beklemesiyle iki cihazlı dalga; üç ve daha çok düğüm; tam SQL Server; kuyruğun
yazıcının alış anları dışındaki tepesi (alış olmayan anlarda kaçabilir, `docs/load-tools.md`).

**Komut.** Yukarıdaki `wave` komutu (D3'te `--mesh-probe`'suz, `--source-ports 32500-44999`); oturumlar önceden `yanki-seed
sessions --devices 2` ile.

## 13. Onay almayan gönderimler, kaos raporunun izinli tekrarı ve düzenleme senaryosunun muafiyeti (2026-12-21, `m5-measure-load`)

**Onay almayan iki gönderim** (bölüm 1'in açık kalanı: `m5-integration`'ın iki taban koşusunda birer sohbet gönderimi 15 sn'de
onay almadı). Üreteç artık zaman aşımına uğrayan her kararlı durum gönderimini metadata sıra numarasıyla (`n`, SQL'de
bulunabilir) ve yazıldığı bağlantının o ana kadar gidip gitmediğiyle yazar (`generator.timedOutSends`). Bu paketin 29 koşusunda
(bölüm 9–12 ve aşağıdaki iki `rev` ve bir kaos koşusu):

- **Dalgasız ve öldürmesiz koşularda hiç yok** (bölüm 9'un 20'şer dakikalık iki koşusunda 15.000 istemci, ~1,1M gönderim: 0).
- Dalga ya da öldürme olan her koşuda 0–14 tane (toplam 47; kaosun öldürmesinde 6). **Listelenen 47'sinin hepsi gittiği
  bağlantı gitmiş gönderimlerdir**: üretecin kendi dalgası (ya da öldürülen düğüm) o bağlantıyı düşürdü ve yanıt yolda
  kaldı. Dalgalı koşulardaki 39'unun amaçlanan anı dalgadan 0,06–1,6 sn sonradır (dalgadan sonra istemcinin bağlantısının
  gittiğini fark etmesi bir havuz devamını bekler; o arada gönderilen yazılmaz ya da yanıtsız kalır); sıfır beklemeli 30.000
  bağlantılık dalgalarda (bölüm 12) sekizi 4,9–17,6 sn sonradır, üretecin kendi devamları o saniyelerde gecikir (o koşularda
  200 ms'yi aşan onaylar dalgadan 13–14 sn sonra ikinci bir kümede).
- SQL'de aranan dördünden üçü yazılmıştı (sunucu işledi, onay kopan bağlantıyla gitti), biri yazılmamıştı (gönderim kopan
  sokete düştü).

Sonuç: zaman aşımları üretecin dalgasının kendi izidir; sunucunun bir ikinci teslimi ya da kaybı değildir. M2'den beri
dalga ve kaos denetimleri zaman aşımını dalgada saymaz (`AddStreamZeros`, kaos aralıkları); `m5-integration`'ın iki koşusu da
dalgalıydı. Üretece bir onarım gerekmez; zaman aşımını "bağlantısı giden gönderim" diye ayrı adlandırmak liderin seçimidir.

**Kaos raporunda izinli tekrar** (`m5-replay-duplicates`'ın kararı 2). Kaos değerlendirmesi olay dosyasının
`replayBoundRepeats` zaman çizelgesini okur ve öldürme ve yuvaya dönüş aralığı başına ve aralıklar dışında yazar
(`kills[k].inInterval.replayBoundRepeats`, `rehomes[r].inInterval.replayBoundRepeats`, `outsideIntervals.replayBoundRepeats`;
konsolda bir satır); yargılanmaz. Gösterim koşusu: iki düğüm, 3.000 istemci + 30 kanarya, kararlı 4 dk, bir öldürme
(`chaos20261221051728`, **geçti**; 10,6M beklenen teslimde eksik, uyuşmazlık, hayalet ve geç teslim 0): üç alan da 0 yazdı,
üretecin kendi `delivery.replayBoundRepeats`'i de 0'dır (bu küçük koşuda tekrar olmadı; alan doludur, `null` değil).

**Düzenleme senaryosunun dalga içi muafiyeti** (`rev` trafiği dalgayla birlikteyken dalga evresindeki tel çiftleri sayılır,
yargılanmaz: `rev.wireDuplicatesInWave`). P34'ten beri izinli tekrar tel çiftlerinden ayrı sayılır. Muafiyetin hâlâ bir şeyi
muaf tutup tutmadığı M3'ün `rev` yüküyle iki koşuda okundu: 15.000 istemci, fan-out 200 + sohbet 500/sn, tepki 20/sn,
düzenleme 5/sn, kararlı durumun 1. dakikasında patlama, 3. dakikasında istemcilerin üçte birinin dalgası, kararlı 5 dk (20 dk
değil: tanı).

| Koşu | Karar | Dalga evresinde tel çifti (muaf tutulan) | İzinli tekrar (sınırın altında) | Dalga evresinin ack p99 fan-out / sohbet (ms) |
|---|---|---|---|---|
| E1 (`load20261221050837`) | geçti | **0** | 787 (771 canlı, 16 boşluk doldurma) | 11,6 / 14,9 |
| E2 (`load20261221052318`) | geçti | **0** | 0 | 8,0 / 10,9 |

İki koşuda da muafiyetin muaf tutacağı tel çifti yoktu: dalganın bütün tekrarları izinli tekrar sınıfındadır. Muafiyet bu
koşularda hiçbir şeyi gizlemedi; kaldırılırsa bu iki koşu aynı kararı verirdi. **Muafiyet kalır** (lider, 2026-12-21,
`docs/m5-plan.md` P69 5: M3'ün kayıtlı kuralıdır); araç değişmedi. Patlama evresinde E1'de 500 WS `RATE_LIMITED` (sayılır,
yargılanmaz; M3'ün kuralı).

**Komutlar.** Kaos: `yanki-cluster chaos --users 3000 --warmup 20s --duration 4m --min-steady 4m --kills 1 --required-kills 1
--rehome-spread 10s`. `rev`: `yanki-cluster load --users 15000 --duration 5m --min-steady 5m --wsload:reaction-rate 20
--wsload:edit-rate 5 --wsload:react-burst-at 1m --wsload:reconnect-at 3m`. Zaman aşımına uğrayan bir gönderimin SQL'de aranması:
`SELECT … FROM dbo.messages WHERE metadata = '{"wsload":{"run":"<koşu>","t":"<…>","n":<sıra>}}'` (koşunun kimliği ve sıra raporun
`timedOutSends`'inden).

## 14. 4. satırın tatbikat koşusu (2026-12-21, `m5-measure-drill`)

**Ne ölçüldü.** Çıkış satırı 4'ün (a)–(d) ayakları ölçüm düzeneğinde bir kez: gerçek ikili iki `api` düğümünde (küme
bağlantısı açık), LiveKit kurulumdaki gibi ve iki düğüm de onunla yapılandırılmış, istemciler bir aygıtın telde yaptığını
yapan `yanki-wsload drill` (`docs/load-tools.md` "M5 eklemeleri (`m5-measure-drill`)"); her adımda yeni bir DM çifti, arayan
düğüm 0'da, aranan düğüm 1'de. Düzeneğin yapamadığı iki şey için: kaybolan webhook LiveKit'in hiç webhook göndermemesiyle
(`--media-webhook off`) ve yük aracının medyasız aramalarında bir medya oturumunun yerine sürücünün imzalı
`participant_joined`'ı ile; küme bağlantısının bilerek düşürülmesi sınama düğümünün yeni dikişiyle
(`--testnode-mesh-faults`, ürünün `MeshFaults` bölünmesi; bu adımda düğümler `yanki-testnode`'dur, öteki adımlarda
`yanki.exe`). (e) ayağı bu düzenekte ölçülmedi; web akışı D11 ile ölçüldü (aşağıda).

**Koşullar.** Bölüm 8'in makinesi ve işlemci düzeni (üreteç 0-7, SQL 8-15, düğümler 16-23 ve 24-31). Makine 2026-12-21
08:32Z'den liderin bu iş için ayırmasıyla; başka paket yoktu. Sahibin kendi programları ve sahibin laboratuvar sanal
makineleri aynı ana makinede çalışıyordu; hiçbiri durdurulmadı, sınırlanmadı. Bu iş için kendi küçük kümesi: 10.050
kullanıcı, 247.351 konuşma, 504.691 üyelik, 500.000 mesaj, kullanıcı başına iki oturum (tohumlama 0,3 dk), kümenin kendi
LocalDB örneğinde; yük paketinin tohumu kullanılmadı. Geçerlilik bölüm 8'in kurallarıyla (P69 dahil), koşunun bütün süresi
boyunca: **A2, C2, D2, D3, D4** yabancı süreç kuralıyla temiz (yalnız tek örnekler, en büyüğü `vmmem` 1,09). **Atılanlar:**
C1 (`vmmem` ardışık örneklerde 1,01–1,13; sayıları C2 ile aynı çıktı: 85,2 ve 90,4 sn), A1 (bu işin kendi derlemesi koşunun
yanında çalıştı), S1 (ilk deneme, aracın eski hâli, `vmmem` 2,5'e kadar). Atılan koşular tekrarlandı, ortalamaya girmedi.

**Düzeltme turu (2026-12-21 09:56–10:06Z).** İncelemeden sonra aracın işlenmiş hâliyle (`d2`'nin bağlantıyı tutup ilk
çalmayı 20 sn'ye kadar beklediği, sürücünün düğüm sayaçlarını ve loglarını sakladığı, `c1`'in koltukları SQL'den okuduğu,
bölünme işaretinin bağlantılar gidince yazıldığı hâl) aynı ölçekte yeni bir kümede iki koşu daha alındı: **C3** (`c1`, `c2`)
ve **D5** (üç `d2` denemesi ve `d4`). Makine bu kez ayrılmış değildi: liderin `main` doğrulaması ve bir başka iş aynı
makineyi kullandı; koşular `load-running.flag` tutularak, başka iş koşmuyorken alındı. İkisi de yabancı süreç kuralıyla
temiz (tek örnekler; en büyüğü `vmmem` 1,09). **D2, D3 ve D4 aracın daha önceki hâlleriyle alındı** (D2 ilk hâl, D3 ve D4 ara
hâller; ayrıntı anahtarları farklı, D2 ve D3 ilk çalmayı 15 sn bekledi); satırları kalır, kaynak koşu her satırda yazılıdır.

| Ayak | Ne zamanlandı | Ölçülen | Sınır | Koşu |
|---|---|---|---|---|
| (a) dönüşte çalan arama | Aranan çalarken 10 sn kesilir, aynı düğüme döner; `Welcome`'dan çalan aramanın görülmesine | **12,8 ms** (`Welcome`'dan hemen sonraki okumayla; çalmanın kalan süresi 19,9 sn; dönüşten `Welcome`'a 3,0 ms) | Satır süre vermez: dönüşte görür (6. kuralın okuması) | A2 |
| (a) dönüşte biten arama | Aynısı, arayan kesintinin 2. saniyesinde iptal eder; `Welcome`'dan aramayı artık listelemeyen okumaya | **1,2 ms** (istemci susar ve aramayı kapatır) | Aynı | A2 |
| (b) öteki cihazda çalmanın durması | Arananın iki cihazı (düğüm 1 ve 0) çalar, düğüm 1'deki kabul eder; kabulün gönderilmesinden öteki cihazın durduran ipucuna (`ownState` `JOINED`, koltuk o kabulün isteği) | **25 ms** (kabulün yanıtı 32,6 ms) | 1 sn | A2 |
| (b) sunucunun verdiği süre | İki cihaz çalar, kimse yanıtlamaz; cihazın kendi çalma bitişi (4. kural: ilk ipucunun gelişi + `ringRemainingMs`) − `ringDeadline`, kötü cihaz | **0,5 ms** (sonraki ipuçlarının en geç bitişi 1,5 ms; bitiş ipucu `MISSED` süreden 1,2 sn sonra geldi, cihaz o arada kendisi susmuştur) | 2 sn | A2 |
| (c) kaybolan ayrılış | Kabulden sonra iki koltuğa birer medya oturumu (`participant_joined`), o oturumlar LiveKit'te yok, ayrılış hiç duyurulmaz; gönderimden bitiş ipucuna | **85,2 sn** (C2; sonuç `COMPLETED`, LiveKit'te oda kalmadı); **85,0 sn** (C3: gönderimden sonra SQL'de iki oturan koltuğun ikisi de gönderilen oturumu tutuyordu) | Kodda 30 + 45 + 30 = 105 sn (aşağıda) | C2, C3 |
| (c) kaybolan oda bitişi | Kabulden sonra oda LiveKit'te silinir, `room_finished` gelmez; silmeden bitiş ipucuna | **90,4 sn** (oda silmeden en geç 31,2 sn sonra yeniden kurulmuştu: oda ~2 sn'de bir sorulur, değer ~2 sn çözünürlüklü bir üst sınırdır; sonuç `COMPLETED`); C3'te 90,5 sn (oda en geç 31,3 sn'de) | Kodda 30 + 45 + 30 = 105 sn | C2, C3 |
| (d) yayımlayan düğüm ölür | Aranan çalarken düğüm 0 (aramayı başlatan istek orada) TerminateProcess ile öldürülür; ölümden arananın düğüm 1'deki sonraki çalma ipucuna | **1,53 sn** (ölümün iki yanındaki çalma ipuçlarının aralığı 3,08 sn; kalan çalma 26,9 sn; ölüm iki zil geçişinin arasına düştü, sonraki geçişi düğüm 1 aldı: ölen düğümün bir geçişin talebini tutarken öldüğü yavaş yol, en çok 6 + 2 + 1 = 9 sn, sınanmadı) | 10 sn | A2 |
| (d) bağlantı düşük, aramanın başlangıcından sayılır | Küme bağlantısı düşürülür, arama düğüm 0'da başlar, bağlantı başlatmadan sonra 20 sn düşük kalır; başlatmadan arananın düğüm 1'deki ilk çalmasına | **D5'in üç denemesi: üçünde de 20 sn içinde çalma yok.** Önceki hâllerle: D2 ve D4 20 sn içinde yok, D3 15–20 sn arasında | 10 sn | D5; D2, D3, D4 (önceki hâller) |
| (d) bağlantının dönüşünden sayılır | Bağlantı düşükken arama düğüm 0'da başlar, bağlantı başlatmanın yanıtından hemen sonra geri bırakılır; başlatmadan arananın ilk çalmasına (dönüşteki onarımla; ürünün kendi bütünleştirme testinin okuması) | **1,58 sn** (çalma ipucuyla) | 10 sn | D3 (önceki hâl) |
| (d) bağlantı düşükken iptal | Aranan çalar, bağlantı düşer, arayan iptal eder; iptalden arananın cihazının susmasına | **29,8 sn** (bitiş ipucu ulaşmadı; cihaz kendi çalma bitişinde, 4. kural, susar; iptal anında 29,8 sn çalma kalmıştı) | Satır süre vermez | D5 |
| (e) `api` düğümü arama sürerken yeniden başlar | Gerçek medyalı 1:1 arama sürerken düzeneğin düğümü bir kez düzenli (kendi konsolunda Ctrl+C), bir kez öldürülerek durdurulur ve aynı veritabanı ve portlarla yeniden başlar; LiveKit ayakta kalır. Her test on koşu | Düğümün yokluğu (en az / ortanca / en çok) düzenli **4,64 / 4,73 / 4,91 sn**, öldürülünce **2,52 / 2,61 / 2,97 sn**; düğüm hazır olduktan sonra iki sayfanın da yeniden bağlanması en kötü **5,71 sn** (düzenli) ve **3,58 sn** (öldürülünce); çözülen iki kare arasındaki en uzun boşluk en kötü **540 ms** (düzenli) ve **500 ms** (öldürülünce); 20 koşunun 20'si geçti | Medya kesilmez; akışın sınırı: iki kare arası en çok 1.000 ms | D11 (web akışı) |

**(c)'nin koddaki sınırları.** Kaybolan ayrılış: mutabakat (her 30 sn'de bir, 2 sn'lik yoklama, geçiş en çok 25 sn)
LiveKit'in listesinde olmayan oturumu bir geçişte görür ve koltuğu "medyası şu andan beri yok" diye işaretler
(`CallReconcilePass`, adım 3); işaret `CallRules.MediaGoneGrace` (45 sn) dolunca sonraki geçiş koltuğu "ayrıldı" yapar
(adım 4), bire bir arama biter: en geç 30 + 45 + 30 sn ve yoklamalarla geçişlerin kendi süreleri (P57 d). Kaybolan oda
bitişi: mutabakat bir geçişte odayı eksik görür ve yeniden kurar (P29; aramayı bitirmez), korumalı yerleşim her koltuğu o
andan "medyası yok" işaretler (P46), gelen olmazsa aynı 45 sn ve bir geçiş: aynı sınır. Ölçülenler bu yolları gösterir: oda
silmeden 31,2 sn sonra yeniden kuruldu (bir geçiş), bitiş ondan 59 sn sonra (45 sn + sonraki geçiş). Medyasız koltuğun
kendi yolu (alındıktan 30 sn sonra işaret) da aynı süreye düşer; iki adımın ayrımı yolu, süreyi değil gösterir.

**(d) bağlantı düşükken: iki okuma, rakamlar yan yana.** Satır "çalarken düğümler arası bağlantı kopunca karşı taraf on
saniye içinde çalar" der. Aramanın başlangıcından sayınca (bağlantı düşük kalır): D5'in üç denemesinde aranan 20 sn içinde
çalmadı (sınır 10 sn); önceki hâllerle alınan D2 ve D4'te de çalmadı, D3'te 15–20 sn arasında çaldı. Bağlantının dönüşünden
sayınca (ürünün bütünleştirme testi `CallNodeTests` böyle sayar): 1,58 sn (sınır 10 sn). Hangi okumanın satırın okuması
olduğu liderindir. **Neden** (D5'in raporundaki düğüm sayaçlarından, `nodeCounters`, ve koşu klasörüne kopyalanan düğüm
loglarından): D5'te bütün zil geçişlerini düğüm 0 yaptı (63 geçiş, 19 yeniden duyuru), düğüm 1 hiç yapmadı; iki düğümde de
`link_lost` 4 ve `link_restored` 4 (dört bölünme: üç `d2`, bir `d4`), bağlantı yokken `peer_unreachable` yakalaması 19.
Önceki hâllerin sayıları silinen loglardan okunmuştu (D2 ve D4'te düğüm 0 16'şar geçiş ve 7'şer yeniden duyuru, düğüm 1
hiç; D3'te düğüm 1 de 7 geçiş ve aranan onlardan çaldı); kopyaları yoktur. Sunucunun kuralındaki üç yoldan (`docs/protocol.md` "Arama ipucu", sunucunun kuralı) yayın
bağlantının düşük olduğu yöne gitmez, bağlantının yeniden kurulduğundaki onarım bağlantı dönmeden çalışmaz, zil geçişi
ise iki düğümden hangisi zinciri alırsa onun bağlantılarına duyurur: geçişi aranan tarafı almadıkça aranan çalmaz. Kısa
kopuşta (bağlantı kendiliğinden döner) aranan onarımla 1,58 sn'de çaldı. **Bağlantı düşükken iptal** (D5'in `d4`'ü): bitiş
ipucu arananın cihazına hiç gelmedi (bağlantı dönünce onarım yalnız canlı aramaları okur) ve cihaz iptalden sonra 29,8 sn,
kendi çalma bitişine dek çaldı. Arama kartı ise düğüm 1'in bağlantı yokken 5 sn'de bir yaptığı yakalamayla iptalden ~4,9 sn
sonra geldi (düğüm logu: o yakalama 1 mesaj okudu); D5'in `d2` denemelerinde kart iptalden 0,3–2,3 sn sonra, D4'te bağlantının dönüşündeki
yakalamayla geldi. Kart çalmayı durdurmaz (protokolde çalmayı `ownState` ve `state` durdurur). Lider onarımı kararlaştırdı
(`docs/m5-plan.md` P70: her `api` düğümü kendi bağlantılarına SQL'den duyurur); ürün paketi bu bölüme kendi sonrası
satırlarını ekler.

**(e) web akışıyla (D11, `calls-node-restart.flow.ts`; 2026-12-21, `m5-e2e-api-restart`).** Tatbikat düzeneği arama
sürerken `api` düğümünü yeniden başlatamaz; bu ayak web akışıyla ölçüldü. Akışın iki testi aynı şeyi sınar: biri düğümü
düzenli durdurur (kendi konsolunda Ctrl+C: boşaltma, sonra çıkış), öteki öldürür; düğüm aynı veritabanı, klasörler ve
portlarla yeniden başlar, LiveKit ayakta kalır. **Medya kesilmez:** iki sayfa da öteki tarafın görüntüsünü duruştan önceden
iki sayfa düğüme yeniden bağlanana dek kendi 20 ms'lik zamanlayıcısıyla izler; çözülen iki kare arası en çok 1.000 ms,
hiçbir eş bağlantısı `connected` hâlinden çıkmaz, yenisi kurulmaz, görüntü öğesi değişmez; medya sunucusunun logunda
aramada kişi başına tek medya oturumu vardır (tam yeniden bağlanma ikincisini açardı). **Sinyalleşme kendiliğinden döner:**
iki sayfa da yeniden yüklenmeden uygulama soketini ve medya sinyal soketini düğüme yeniden açar, arama penceresi durur,
uygulama çevrimdışı demez. Düzenli duruşta düğüm boşaltır (loglarında uygulama bağlantılarına "yeniden bağlan" ve sinyal
bağlantılarının kapanışı), öldürülünce boşaltma yoktur. **Arama sunucunundur:** düğüm döndükten 80 sn sonra (bir mutabakat
geçişi, P48'in 45 sn'si ve pay) arama `ACTIVE`, iki koltuk `JOINED`, görüntü iki yanda da çözülür; sonra arayan kapatır,
öteki bitişi görür, kart iki zaman akışında da vardır, sonuç `COMPLETED`. Düzenli duruşta yeniden bağlanmanın uzunluğu
boşaltmadandır: boşaltma her sayfaya 10 sn'ye kadar rastgele bir gecikmeyle dönmesini söyler.

Koşullar: bu makinede her test on kez, Debug yapı, sahte cihazlarla başsız Edge, loopback'te LiveKit 1.14.0. Sahibin kendi
programları ve sanal makineleri aynı makinede çalışıyordu. Düğümün yokluğu duruştan düğümün hazır olmasına, yeniden bağlanma
düğümün hazır olduğu andan iki soketin de ilk çerçevesine sayılır; ortanca, on değerin ortadaki ikisinin ortalamasıdır.

**Göstermedikleri.** Gerçek medyalı aramalar (yük aracı medya taşımaz; (c)'nin oturumları sürücünün imzalı
`participant_joined`'ıdır, LiveKit'te katılımcı yoktur); ikiden çok düğüm; ayrı makineler; yük altında tatbikat (her adım
boş bir kümede tek arama); (b)'nin süresinin istemcinin kendi saatiyle uygulanması (ölçülen, telde verilen bitiştir).

**Sonrası: her düğüm kendi bağlantılarını SQL'den çaldırır (P70; 2026-12-21, `m5-ring-own-node`).** Aynı araçla, bu paketin
`Release` yapısından (zil zinciri yalnız süre dolumunu yapar, yeniden duyuruyu her `api` düğümü kendi bağlantılarına yapar ve
duyurduğu satır artık çalmıyorsa bir kez durdurur): kendi küçük kümesi (bölüm 14'ün ölçeği: 10.050 kullanıcı, tohum 0,3 dk,
kümenin kendi LocalDB örneği), iki `api` düğümü (`yanki-testnode`, `--mesh-faults`), LiveKit iki düğümde de yapılandırılmış.
İki koşu: D6 (`drill20261221112102`, 11:21–11:23Z) ve küme bağlantısı düşünce düğümün geçişini hemen koşturan eklemeden sonra D7
(`drill20261221114306`, 11:43–11:45Z; aşağıda neden). Makine ayrılmış değildi; koşular `load-running.flag` tutularak alındı.
Sahibin kendi programları ve sanal makineleri bu makinede çalışıyordu; hiçbiri durdurulmadı. İkisi de yabancı süreç kuralıyla
temiz (en büyük yabancı örnek 0,41 ve 0,48). Önceki satırlar yukarıdaki tablodadır ve değişmedi.

| Ayak | Sonra: D7 | D6 (ekleme öncesi) | Önce (D5) | Sınır |
|---|---|---|---|---|
| (d) bağlantı düşük, aramanın başlangıcından sayılır (`d2`, üç deneme) | **2,88 / 2,84 / 2,89 sn** (çalma ipucuyla; kalan çalma 27,2 / 27,2 / 27,1 sn; bağlantının 20 sn'lik düşüklüğünde 6'şar çalma ipucu, en büyük aralık 3,01 sn) | 2,74 / 2,67 / 2,94 sn (aynı ayrıntılar) | üçünde de 20 sn içinde çalma yok | 10 sn |
| (d) bağlantı düşükken iptal (`d4`): iptalden arananın cihazının susmasına | **2,89 sn** (bitiş ipucu cihaza ulaştı; iptal anında 28,6 sn çalma kalmıştı) | 29,6 sn (bitiş ipucu ulaşmadı; cihaz kendi çalma bitişinde susar, 4. kural) | 29,8 sn | Satır süre vermez |
| (d) bağlantı düşükken iptal, aranan düğümü çalmayı kendisi duyurduktan sonra (bütünleştirme testi `CallRingOwnNodeTests`, süreç içinde iki düğüm, paylaşılan LocalDB, üç koşu, D6'nın koduyla) | iptalin gönderilmesinden bitiş ipucuna **3,01 / 3,01 / 3,02 sn** (aranan düğümü 0,96–1,02 sn'de çalmıştı) | – | ölçülmedi | Satır süre vermez |
| (d) bağlantı düşükken başka cihazdaki kabul (aynı test, grup araması) | kabulün gönderilmesinden öteki düğümdeki cihazın `JOINED` ipucuna **3,02 / 3,01 / 3,02 sn**; öteki üyenin sonraki ipucu `ACTIVE` ve kendi satırı `RINGING` | – | ölçülmedi | 4 b'nin 1 sn'si bağlantı ayaktayken yazmanın kendi ipucuyla ölçüldü (yukarıda 25 ms); bu satır bağlantı düşükken |

D7'de aranan düğümünün sayaçları: 31 duyuru geçişi, 19 kişiye ait çalma ipucu, 4 durdurma (üç `d2` iptali ve `d4`); düğüm 0
31 zil geçişi yaptı, duyurmadı.

**D6'da `d4` neden değişmemişti.** Adım aranan çalınca bölünmeyi ister ve iptali hemen gönderir. D6'nın düğüm loglarında: arama
11:22:31,69'da başladı, bağlantı 11:22:31,79'da döndü (önceki `d2`'nin bölünmesinden) ve aranan dönüşteki onarımla çaldı,
bağlantı 11:22:31,90'da yeniden düştü, iptal 11:22:32,04'te yazıldı. Aranan düğümünün kendi geçişi (3 sn'de bir) bu 0,35 sn'de
koşmadı ve satırı hiç duyurmadı; P70 (b)'ye göre düğüm yalnız duyurduğu satırın durmasını söyler, iptal edilen arama sonraki
geçişte çalanlar arasında da yoktur: durdurma gitmedi. Ekleme: küme bağlantısı düştüğünde (`LostUncontrolled`) düğüm geçişini
beklemeden koşar (`CallLinkRepair` bağlantı kaybını düğümün duyurusuna iletir); bağlantıdan az önce gelen çalma o anda
çalarken okunur, yeniden duyurulur ve hatırlanır, durması sonraki geçişte söylenir (D7). Kapsamadığı: bağlantıdan gelen
çalma, düğümün sonraki geçişi ya da bu hemen koşan geçiş onu okumadan durur ve durmanın kendi ipucu da kaybolursa (sessizce
ölen, kalp atışı süresi dolunca fark edilen bağlantı; ya da durmayı atlayan bir boşluk), o satırı hiçbir şey hatırlamaz ve
cihaz kendi çalma bitişine kadar çalar. Pencere, çalmanın gelişinden sonra en çok bir aralık (3 sn) artı ağın kaybı fark
etme süresidir. Tatbikat bağlantıyı ani keser (bölünme ve düşürme); sessiz bölünme ölçülmedi. Bağlantı boşlukla bittiğinde de
(`Gap`) geçiş hemen koşar (okuyucunun bulgusundan sonra eklendi; tatbikatla ölçülmedi).

**Komutlar.** `yanki-cluster drill --name <küme> --root <küme klasörü> --media <livekit-server.exe> --steps a1,a2,b1,b2,d1`
(A2); aynısı `--steps c1,c2 --media-webhook off` (C2, C3); `--steps d2,d2,d2,d4 --mesh-faults` (D5, işlenmiş araç); önceki
hâllerle `--steps d2,d3 --mesh-faults` (D3) ve `--steps d2 --mesh-faults` (D2, D4). Küme `yanki-cluster up --nodes 2 --users 10050` ve `yanki-seed sessions --devices 2` ile.

## 15. Çok düğümlü yeniden duyuru aralığı (2026-12-21, `m5-measure-drill`)

**Ne soruldu.** Binlerce çalan arama ve gerçek küme yayınıyla, çalan bir aramanın yeniden duyurusu vaktinden ne kadar
sonra gider; sınır 5 sn (`CallContract.MaxReannounceSeconds`; tek düğümde ve yayınsız ~4 sn ölçülmüştü). Ölçülen,
arananın bağlantısında aynı aramanın iki ardışık çalma ipucu arasındaki süredir (ilk çalma dahil; teslim süresi içinde):
zil geçişinin 3 sn'lik aralığı, 1 sn'lik yoklama, geçişin kendi süresi ve yayının yolu birlikte. Mutabakat geçişi bugünün
`main`'indeki P36 ifadesiyle koştu (her koşuda 8 geçiş). Düğümlerin saatleri tek makinede tek saattir: sınırdaki saat
farkı terimi burada 0'dır (ayrı makinelerde eklenir).

**Koşullar.** Bölüm 14'ün kümesi ve makinesi; iki `api` düğümü, küme bağlantısı açık, LiveKit iki düğümde de yapılandırılmış;
10.000 istemci iki düğüme yarı yarıya (ilk uç sırayla), sohbet 300/sn, fan-out 20/sn, saniyede 60 arama, hepsi yanıtsız
(30 sn çalar): kararlı durumda 1.802–1.988 (ortalama ~1.890) çalan arama. Kararlı pencere 120 sn; pencerede amaçlanmış
7.200 aramanın ~69.600 aralığı. Zil geçişlerini çoğunlukla düğüm 0 yaptı (G1 71/0, G2 71/0, G3 64/7): düğüm 1'deki arananlar
yeniden duyuruyu küme bağlantısından aldı. Üç koşu da geçerli (üretecin kapısı: zamanlayıcı gecikmesi p99 1,38–1,43 ms,
işlemci %7,8–8,4; yabancı süreç kuralıyla temiz, en büyüğü `vmmem` tek örnekte 1,26).

| Koşu | Başlangıç (UTC) | Rapor | Çalan arama (en az–en çok) | Aralık p50 | p95 | p99 | en kötü | 5 sn'yi aşan |
|---|---|---|---|---|---|---|---|---|
| G1 | 08:41 | `wave20261221084032` | 1.803–1.986 | 3.086 ms | 3.133 ms | 3.279 ms | 3.354 ms | 0 |
| G2 | 08:46 | `wave20261221084543` | 1.802–1.985 | 3.088 ms | 3.115 ms | 3.295 ms | 3.380 ms | 0 |
| G3 | 08:51 | `wave20261221085031` | 1.802–1.988 | 3.086 ms | 3.107 ms | 3.295 ms | 3.372 ms | 0 |
| **Üçün en kötüsü** | | | | **3,09 sn** | **3,13 sn** | 3,30 sn | **3,38 sn** | 0 |

Sınır 5 sn. Davetten çalmaya p99 G1–G3'te 6,7–8,8 ms.

**GX: ~3.150 çalan aramada aralık (tanı; atılmış koşu, sonuç tablosunda değil).** `wave20261221085517`, 08:56; saniyede 100
arama, kararlı durumda 3.005–3.307 çalan arama; koşu yabancı süreç kuralıyla atıldı (`vmmem` ardışık 1,24 ve 1,02). Aralık p50
3.115, p95 15.409, p99 16.163, en kötü 16.592 ms (sınır 5 sn); aralığın biçimi bozulmadan gelmez: 5 sn'yi aşan aralıkların sayısı
kararlı penceredeki arama sayısına eşittir (11.994; arama başına bir uzun aralık), en uzunu 16,6 sn. Zil geçişi bir geçişte en çok `MaxCallsPerPass` = 2.000 aramayı, en erken
bitişten başlayarak okur (`CallRingPass`); 2.000'in üstündeki yeni arama, eskileri bitip okunanlar arasına girene dek
(~1.150 arama / 100 arama/sn ≈ 11,5 sn) yeniden duyurulmaz, sonra 3 sn'de bir duyurulur. İlk çalma yine yayınla gelir
(davetten çalmaya p99 7,3 ms); yalnız ilk ipucunu kaçıran cihaz etkilenir. Lidere raporlandı; bu paket ürünü değiştirmez ve
bu büyüklük yeniden koşulmadı (onarımdan sonra ürün paketi ölçer).

**Ölçünün sınırı.** Aralık yalnız iki çalma ipucu arasında sayılır: yeniden duyuruları büsbütün duran bir arama uzun aralık
bırakmaz. Bu turdan sonra araç kararlı penceredeki her arama için son çalma ipucundan bitiş ipucuna süreyi de yazar
(`lastRingToEndMs` ve sınırı aşanların sayısı; sınır P70'ten sonra 8 sn, aşağıda); G1–G3 o eklemeden önce alındı. G1–G3'te 7.200'er aramanın hepsinin bitiş ipucu
geldi ve hiçbirinde 5 sn'yi aşan aralık yok; GX'te geç duyurular geldiği için uzun aralıklar göründü.

**Göstermedikleri.** Ayrı makinelerde saat farkı; ikiden çok düğüm; 2.000 ile 3.000 arasındaki geçiş noktası; tam SQL Server;
medyalı aramalar.

**Sonrası: her düğüm kendi bağlantılarına duyurur (P70; 2026-12-21 11:05–11:20Z, `m5-ring-own-node`).** Aynı komut ve trafik,
bu paketin `Release` yapısı (D6'nın kodu: bağlantı düşünce geçişi hemen koşturan ekleme dalgalardan sonra geldi; dalgada küme
bağlantısı düşmez, ekleme bu yolu değiştirmez), bölüm 14'ün "Sonrası" paragrafındaki küme ve koşullar (makine ayrılmış değildi,
`load-running.flag` tutuldu; sahibin kendi programları ve sanal makineleri bu makinede çalışıyordu). Dört koşu da üretecin
kapısıyla geçerli (zamanlayıcı gecikmesi p99 1,35–1,39 ms, işlemci %5,1–8,0) ve yabancı süreç kuralıyla temiz (ardışık
örnekte ≥ 1 yok; tek örnekte en büyüğü R3'te 1,09, R4'te 1,20). Zil zinciri artık duyurmaz; her düğüm 3 sn'de bir kendi
bağlantılarına duyurur (davetten çalmaya p99 5,6–8,0 ms; `ringMissing`, `endHintMissing`, bitmemiş arama 0).

| Koşu | Başlangıç (UTC) | Rapor | Çalan arama (en az–en çok) | Aralık p50 | p95 | p99 | en kötü | 5 sn'yi aşan |
|---|---|---|---|---|---|---|---|---|
| R1 | 11:05 | `wave20261221110510` | 1.791–1.983 | 3.004 ms | 3.017 ms | 3.023 ms | 3.029 ms | 0 |
| R2 | 11:09 | `wave20261221110908` | 1.797–1.984 | 3.004 ms | 3.027 ms | 3.035 ms | 3.042 ms | 0 |
| R3 | 11:13 | `wave20261221111253` | 1.796–1.977 | 3.004 ms | 3.021 ms | 3.037 ms | 3.048 ms | 0 |
| R4 (saniyede 100 arama) | 11:17 | `wave20261221111637` | 2.934–3.271 | 2.998 ms | 3.033 ms | 3.072 ms | 3.093 ms | 0 |

Sınır 5 sn. Önceki satırlar: G1–G3 üçün en kötüsü p50 3,09, p95 3,13, en kötü 3,38 sn; GX (~3.150, atılmış koşu, tanı) p95
15,4, en kötü 16,6 sn, 11.994 aralık 5 sn'yi aşıyordu.

**Son çalma ipucundan bitiş ipucuna** (`lastRingToEndMs`; G1–G3'te yoktu): R1–R3 p50 2,88–2,99, p95 5,14–5,21, en kötü
6,03–6,07 sn, 5 sn'yi aşan 416–524 (7.200 aramanın); R4 p50 3,04, p95 5,15, en kötü 6,11 sn, 800 (11.978'in). Bu bir çalma
aralığı değildir: bu yükteki aramalar yanıtsız biter, cihaz kendi çalma bitişinde susar (4. kural); bitiş ipucunu (`MISSED`)
süre dolumunu yapan zil zinciri getirir. Düğümün son duyurusu bitişten en çok 3 sn önce gelir (bitişi geçmiş satır
duyurulmaz), zincirin süre dolumu bitişten en çok 3 sn + 1 sn'lik yoklama + geçiş sonra; ikisi artık ayrı takvimdedir, toplam
en çok ~7 sn. Duyuru zincirdeyken ikisi aynı takvimdeydi (son duyuru ile süre dolumu ardışık iki geçiş, ~3–4 sn); önceki
yapıyla bu alan ölçülmedi. **Bu yüzden göstergenin sınırı 8 sn'dir** (lider kararı: 3 sn duyuru + 3 sn zil aralığı + 1 sn
yoklama + bir geçiş; alan `lastRingToEndOver8s`, önceki adı `lastRingToEndOver5s`). R1–R4 5 sn'lik eski sınırla alındı; en
kötüleri 6,03–6,11 sn olduğundan 8 sn'yi aşan yoktur. Cihaz kendi çalma bitişinde susar (4. kural): kişinin gördüğü bir şey
değişmedi; gösterge yalnız yeniden duyurusu büsbütün duran aramayı ayırmak içindir.

**Komut.** `yanki-cluster wave --name <küme> --root <küme klasörü> --nodes 2 --users 10000 --chat-rate 300 --fanout-rate 20
--warmup 30s --duration 120s --media <livekit-server.exe> --source-ports <yarım aralık> --wsload:call-rate 60
--wsload:call-miss-share 1 --wsload:call-decline-share 0 --wsload:call-cancel-share 0 --wsload:call-ring-gaps -` (GX: `call-rate
100`); her birinin yanında `sample-cpu.ps1` (5 sn).

## 16. Kısıtlı ağ (7. satır), laboratuvardaki kurulum ve kabul testinin aralığı (2026-12-21, `m5-lab`, 1. oturum)

**Ne ölçüldü.** Planın 1.3'ünün 7. satırı ve §6'nın kısıtlı ağ kuralı: medya düğümüne yalnız TURN/TLS kapısından (TCP 443)
ulaşabilen, UDP'si kapalı bir istemcinin bir aramaya katılması; katılımdan istemcide ilk çözülen ses ve görüntü karesine kadar
geçen süre, her katılımda seçilen aday çiftiyle. Aynısı yük altında, yalnız UDP'si kapalı istemcide (medya düğümünün TCP
kapıları açık) ve kabukta bir kez `.local` ile biten bir TURN adıyla. Ayrıca kurulumun kendisi, `yanki doctor` ve
`Test-LiveKitInstall.ps1`'in yeni aralık denetimleri. 2. satırın iki makineli ayağı ve 8. satır bu oturumda yoktur (2. oturum).

**Koşullar ve adlı sapmalar.**
- Laboratuvar geliştirme makinesinin üstündeki üç Hyper-V sanal makinesidir, aralarında fiziksel ağ kartı yoktur (aynı sanal
  anahtar). Üçü de Windows Server 2025, etki alanı üyesi; **istemciler sunucu işletim sistemidir ve hiçbir makinenin ekranında
  kimse yoktu**. Düğüm VM'i sekiz işlemci, 16 GB (statik); SQL VM'i sekiz işlemci, 16 GB (SQL Server 2022, başka projelerin
  veritabanları da orada); istemci VM'i dört işlemci, 6 GB. Ölçüm sırasında geliştirme makinesinde kayıtlı bir ölçüm koşmadı.
- Ürün `docs/pilot.md` 3.2'nin betik yoluyla kuruldu (`Install-Yanki.ps1`, bütün roller, HTTPS 8443): servis LocalSystem
  (adlı sapma; gMSA ve SPN gösterilmedi); `PublicUrl` düğümün adresi, sertifika betikle üretilmiş bir sınama kökünden, SAN'ında
  düğümün adresi ve adı. Veritabanı SQL VM'inde boş olarak açıldı, şemayı `yanki migrate` kurdu. Medya düğümü aynı makinede,
  `docs/pilot.md` 3.7'deki gibi, internetsiz düğüm yoluyla (`-SourceDir`): LiveKit 1.14.0, NetworkService, şablonun UDP aralığı
  7882–7897 (sekiz işlemcide 7882–7889 bağlı), TURN/TLS düğümün kendi adresinde 443'te, `turn.domain` düğümün adresi (T7;
  laboratuvarın dizin alanı `.local` ile biter), TURN sertifikası aynı sınama kökünden ve adresi taşır. Sinyalleşme ikilinin
  vekilinden (`wss://<düğüm>:8443/media/<ad>`), medya doğrudan düğüme.
- **Webhook ulaşmadı (adlı sapma).** LiveKit webhook'u Yankı'nın HTTPS adresine gönderir ve sertifikayı düğümün Windows
  deposuna karşı denetler; sınama kökü yalnız istemci VM'inin güvenilen köklerine kondu (laboratuvarın kuralı düğüme kök
  koymayı listelemez), LiveKit'in günlüğü `x509: certificate signed by unknown authority` dedi ve `doctor`'ın `media-nodes`
  satırı Warning verdi ("No running api node received ... webhook"). Katılım ve ayrılışlar Yankı'ya 30 sn'lik mutabakatla
  ulaştı. Kurulum betiği ikinci, loopback bir HTTP adresini (`-Urls` karışık http ve https) bilerek reddettiği için o yol da
  kullanılmadı. **Bu bölümün serileri webhook'suz koştu ve bu sayılarına dokunamaz**: ölçülen süre yanıtlayanın basışından
  istemcinin kendi istatistiğindeki ilk kareye kadardır; arada Yankı'nın yaptığı kabul isteği ve belirteçtir, medya istemciyle
  medya düğümü arasındadır; webhook'un taşıdığı katılım olayı yalnız SQL'deki koltuğa medya oturumunu sonradan yazar ve her
  katılımın ardından kapatma "Ayrıl" ile, yani istekle yapıldı. **2. oturumda** liderin kararıyla sınama kökü düğümün de
  güvenilen köklerine kondu ve webhook geldi (bölüm 17): bu bir kurulum eksiğiydi, ürünün değil; kurumda Yankı'nın sertifikası
  kurumun yetkilisindendir ve medya düğümünün ona güvenmesi gerekir (`docs/operations.md` §4.2, "Webhook").
- **İstemci**: istemci VM'inde kurulu Edge 159.0.4402.72, başsız, laboratuvarın yönetici hesabıyla oturum 0'da; ve kabuğun
  sınama derlemesi (`--features test-run`, bu dalın kodu; ürün kodu `main` 227df629 ile aynı), WebView2 159.0.4402.72, bir
  sınama kullanıcısının yönetici olmayan PowerShell Direct oturumunda (oturum 0), pencere ekranların dışında etkinleştirmeden
  gösterili; ikisinde de çizim varsayılanı. Sınama kökü yalnız istemcinin makine deposundadır.
- **Karşı uç**: SQL VM'inde kurulu Edge (aynı sürüm), başsız; düğümün sınama sertifikasını kendi başlatma anahtarıyla kabul
  eder; sertifika deposuna bizden bir şey konmadı. **Ama SQL VM'inin depoları değişti**: bu oturum boyunca
  `LocalMachine\Root` 16'dan 17'ye, `AuthRoot` 3'ten 4'e çıktı (ikisinde de bizim sertifikamız yok) ve temizlikten sonra da
  17 ve 4'te kaldı. O aralıkta o makinedeki yeni iş yalnız bizim Edge'imizdi: büyük olasılıkla Windows'un kök sertifikaları
  kendiliğinden güncellemesi, Edge'in TLS bağlantılarıyla tetiklendi. Eklenen bırakıldı (plan P72: Windows'un kendi kök
  programından gelir, o zincirle karşılaşan her program aynısını getirir; kaldırmak o makinenin deposunu değiştirmek olurdu).
  Sonraki ikinci uçlarda Edge arka plan ağı kapalı başlatılır ve aynı sayım yinelenir. Aygıtlar her yerde sahte (`--use-fake-device-for-media-stream`; sahte kamera
  saniyede 20 kare), ses kapalı (`--mute-audio`).
- **Kısıtlama** istemci VM'inde iki giden kuralımızdır (`Yanki lab:`): (1) etki alanı denetleyicisi dışındaki her adrese bütün
  UDP kapalı; (2) medya düğümünün bütün TCP kapıları kapalı, 443 (TURN/TLS) ve 8443 dışında. **Açık kalan**: ikilinin adresi
  (aynı makinede 8443) ve dizin. Denetleyiciye giden UDP'nin tamamı açık kaldı (ad çözümü, Kerberos, CLDAP, saat): §6 "ad
  çözümlemesi dışında" der; makinenin oturum açması ve dizin araması bozulmasın diye kural adresle yazıldı, bu bir sapmadır
  (medya düğümüne giden UDP'yi etkilemez). "Yalnız UDP kapalı" serisinde yalnız (1) vardı.
- **Ölçüm.** Karşı uç arar, kamerası çalarken açılır (P40 c; düzenekte olduğu gibi), istemci yanıtlar; istemcinin kendi
  kamerası kapalı kalır, ölçülen istemcinin aldığıdır. **Bu yalnız bir yöndür (adlı seçim; karar plan P72)**: §6 katılım süresini
  "2. satırdaki gibi" ölçtürür ve 2. satırın sayısı iki yanda ilk çözülen ses ve görüntüdür; kısıtlı istemcinin TURN/TLS
  üzerinden gönderdiği medyanın karşı uçta ilk karesi (TCP'deki sıraya bağlı tıkanmanın önce vuracağı yukarı yön) ölçülmedi.
  Karar (P72): 7. satırın hükmü alınan yönle verildi; gönderilen yön bir sonraki laboratuvar oturumunda istemcinin kamerası
  açık kısa bir seriyle ölçülüp buraya eklenir, 3 sn'yi aşarsa hüküm yeniden açılır. **Başlangıç**: Edge'de sayfadaki Yanıtla basışı (basıştan kabul
  isteğinin `fetch`'ine 0–1 ms); kabukta zil kabuğun bildirimidir ve başlangıç kabuğun Windows'un Yanıtla basışını aldığı an
  (`ring.action`; bildirim kayıtlı dikişten etkinleştirildi, basıştan kabul isteğine 1–3 ms). **Bitiş**: bölüm 4'ün
  kaydedicisi (`clients/apps/desktop/harness/measure-calls/probe.ts`, 50 ms'lik okumalar): istemcide sesin gizleme dışı ilk
  örneği ve ilk çözülen görüntü karesi; sayı ikisinin geç gelenidir. Okumalar arası en büyük boşluk 77 ms. **Tek saat**: bütün
  anlar istemcinin kendi saatindendir, iki makinenin saat farkı bu sayıya girmez. **Yol**: her katılımda sayfanın bütün
  bağlantılarının seçili aday çifti (`getStats`); kısıtlı serilerde yerel aday `relay` ve `relayProtocol: tls` değilse katılım
  sayılmaz ve yazılır. Her seri 35 katılım, ilk beşi dışarıda (§6; seri başına ilki tarayıcının ilk bağlantısıdır, 0,5–0,66 sn).
- **Arama başlatma hızı.** İlk iki seride ürünün kendi sınırı (`Yanki:Media:CallStartsPerMinute` 10, ani 5) her sekizinci
  aramayı 429 ile reddetti (o aramalar hiç çalmadı; seri başına 26 sayılan, sayıları aşağıdakilerle aynı aralıkta); sürücü
  aramaları en az 7 sn arayla başlatacak biçimde değiştirildi ve iki seri yinelendi. Tablodakiler yinelenen serilerdir.
- **Yük**: aynı medya düğümünde başka bir odada **sekiz tarayıcı yayıncısı**: SQL VM'inde tek bir başsız Edge'in sekiz sekmesi,
  her biri sahte kamerayı `livekit-client` 2.26.3'ün varsayılan simulcast'ıyla (180p, 360p, 720p) ve mikrofonu yayımlar ve
  öteki yedisine abonedir (56 görüntü aboneliği); sinyalleşme ikilinin vekilinden, belirteçler düğümün anahtarıyla üretildi.
  **Sağlık**: 32 sn'de bir her yayıncının kendi gönderim istatistiği; etkin her katman en az 16 kare/sn (sahte kameranın
  20'sinin %80'i), işlemci sınırlaması yok, ses gidiyor. Ölçüm boyunca 8/8 her okumada sağlıklıydı. **Taşıyabildiği**: 10
  yayıncıda üçünün 720p katmanı 16 kare/sn'nin altına indi ve SQL VM'i %67'ye çıktı, 12'de her yayıncının bir katmanı ~8
  kare/sn'ye düştü: sınır üreteçti (SQL VM'indeki tek Edge), medya düğümü değil. Seriler sırasında düğümün işlemcisi
  (sekiz işlemcinin toplamı) ortalama %4,1–4,4, en çok %7,7; `livekit-server` ortalama 0,15–0,16, en çok 0,24 çekirdek; SQL
  VM'i ortalama %53–56, en çok %72. **Bu yük düğümü zorlamaz**: TURN/TLS katılımının 56 iletilen görüntüyle yan yana
  sürdüğünü gösterir, düğümün sınırına yakın davranışını göstermez (o Spike A'nındır, `docs/livekit-windows-spike.md` §4).

**Sonuç** (katılımdan istemcide ilk ses ve ilk görüntüye, ms; p50 / p95 / en kötü; her seride 30 sayılan katılım):

| Seri | Kısıtlama | Yük | İstemci | **Ses ve görüntü** | Ses | Görüntü | Seçilen yol (sayılan 30) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `s1b` | UDP ve 443 dışı TCP kapalı | yok | Edge | 233 / **272** / 282 | 226 / 270 / 282 | 219 / 270 / 272 | 30 × `relay`/`tls` |
| `s2b` | aynı | yok | kabuk (WebView2) | 226 / **284** / 292 | 226 / 284 / 292 | 225 / 240 / 254 | 30 × `relay`/`tls` |
| `s3` | aynı | 8 yayıncı | Edge | 248 / **300** / 302 | 230 / 288 / 297 | 246 / 300 / 302 | 30 × `relay`/`tls` |
| `s4` | aynı | 8 yayıncı | kabuk (WebView2) | 244 / **320** / 329 | 238 / 307 / 320 | 237 / 307 / 329 | 30 × `relay`/`tls` |
| `s5` | yalnız UDP kapalı | yok | Edge | 227 / 283 / 283 | 220 / 283 / 283 | 215 / 276 / 278 | 25 × ICE/TCP 7881, 5 × `relay`/`tls` |
| `s6` | yalnız UDP kapalı | yok | kabuk (WebView2) | 225 / 281 / 282 | 225 / 281 / 282 | 225 / 247 / 249 | 25 × ICE/TCP 7881, 5 × `relay`/`tls` |
| `s7` | UDP ve 443 dışı TCP kapalı, **TURN adı `.local` ile biter** | yok | kabuk (WebView2) | 3.216 / 3.257 / 3.288 | 3.216 / 3.257 / 3.288 | 3.215 / 3.245 / 3.257 | 30 × `relay`/`tls` |
| `s8` | aynı, `.local` adı | yok | Edge (15 katılım, 10 sayılan) | 3.208 / 3.247 / 3.247 | 3.196 / 3.247 / 3.247 | 3.195 / 3.215 / 3.215 | 10 × `relay`/`tls` |

- **7. satırın kuralı 3 sn'dir**: kısıtlı istemcinin dört serisinde (Edge ve kabuk, yüksüz ve yüklü) en kötü katılım 329 ms
  (istemcinin aldığı yön; yukarı yön ölçülmedi, bkz. "Ölçüm");
  her katılımda seçilen çift TLS üzerinden aktarmaydı, başka yoldan geçen katılım olmadı. Uzak uç her seferinde düğümün
  aralığındaki bir UDP portuydu (7882, 7884, 7886, 7888): TURN/TLS aralıklı yapılandırmada da çalışır (`docs/livekit-windows-spike.md`
  §1.11'in "sınanmadı" dediği yol).
- **Yalnız UDP'si kapalı istemci** kendiliğinden ICE/TCP'ye (7881) geçti, 30 katılımın beşinde TURN/TLS'i seçti (yarış,
  §1.11'deki gibi). Yollar ayrı ayrı: ICE/TCP p50 232–233, p95 281–283 ms (25'er); TURN/TLS p50 168–176, p95 182–191 ms
  (5'er).
- **WebView2 de `.local` adında üç saniye bekler**: kabuğun 30 katılımının hepsi 3,2–3,3 sn, Edge'inki aynı (§1.10'un nedeni:
  Chromium `.local` adlarını yalnız mDNS ile arar ve 3 sn'de vazgeçer). TURN adı `turn.domain` düğümün `.local` ile biten DNS
  adı yapılarak değiştirildi (sertifikanın SAN'ında o ad da vardı; LiveKit yeniden başlatıldı, seri bitince adrese geri
  alındı). Kural (T7) kabuk için de geçerlidir.

**Kabul testinin aralık denetimi** (`deploy/livekit/Test-LiveKitInstall.ps1`; düğüm VM'inde, gerçek kurulumdan önce, betiğin
istediği gibi LiveKit'siz makinede, Windows PowerShell 5.1, `-SourceDir`, TURN adı düğümün adresi). Test artık
`rtc.udp_port`'un bütün aralığını okur: aralığın başından işlemci sayısı kadar portun bağlı olduğunu, aralığın her portunun
"LiveKit" grubunun kuralınca açıldığını ve hiçbir etkin, gelen engelleme kuralının bir portu kapatmadığını.

| Koşu (UTC) | Sonuç |
| --- | --- |
| 1 (13:18) | PASS, çıkış 0, 289 sn (çıktının son 75 satırı saklandı; o yüzden 3. koşu) |
| 2 (13:24), aralığın bağlı olmayan bir portunu (UDP 7890) kapatan `Yanki lab:` gelen engelleme kuralıyla | ilk kurulumdan sonraki denetimde **FAIL**: `firewall: no enabled inbound block rule closes a port of UDP 7882-7897 (closed: 7890 by 'Yanki lab: block UDP 7890 (acceptance check)')`; aynı koşuda bağlı portlar (8 / 8) ve izin kuralı PASS; çıkış 1, 105 sn. Kural koşudan sonra kaldırıldı. Test ilk başarısız adımda durduğu için kurduğu servisi bıraktı; bir sonraki koşudan önce `Install-LiveKitService.ps1 -Remove` ile kaldırıldı |
| 3 (13:27) | **127 PASS, 0 FAIL**, çıkış 0, 286 sn (eski 117 denetime her düğüm denetiminde iki yeni satır: beş denetim noktasında +10) |

Her denetim noktasında: `UDP media range 7882-7897: livekit-server.exe bound 8 port(s) (7882-7889); expected 8 (one per
processor, 8 processors, range of 16)`. Betik Windows PowerShell 5.1 ve PowerShell 7'nin kendi ayrıştırıcısıyla hatasız
ayrışır, yalnız ASCII; yardımcı işlevleri (port belirtimi, port listesi) geliştirme makinesinde örneklerle sınandı.
Bu koşular güvenlik duvarını yalnız yerel depodan okuyordu, grup ilkesinin kurallarını görmüyordu. İncelemeden sonra
denetimler etkin ilke deposuna taşındı, yerel kuralları kapatan bir ilkeye (`AllowLocalFirewallRules`) bakan bir denetim
eklendi ve bağlı port denetimi yalnız `rtc.udp_port` yazılıyken koşar (`docs/operations.md` §4.2); bu biçim laboratuvarda
henüz koşmadı (geliştirme makinesinde etkin depo okumaları yalnız okunarak denendi).

**`yanki doctor`** (medya düğümü yazılmış, `set-key` yapılmış, ölçümlerden sonra): 23 denetim, 0 hata, 4 uyarı. Uyarılar:
`certificate` (sınama sertifikası 8 günde doluyor), `files-share` ve `files-scanner` (pay yok: dosyasız pilotta beklenen),
`media-nodes` (anahtar `set`, `reachable: yes`, `version: 1.14.0`, `webhook: not received`: yukarıdaki sapma). İlk koşuda
(kurulumdan hemen sonra) `search-retention` da Warning'di (dizin ilk kez kuruluyordu), sonrakinde OK. `/readyz` 200, "Media
nodes healthy: 1 of 1"; `sc.exe qfailureflag Yanki` TRUE.

**Kurulum belgesi için bulunanlar.** `-Urls`'in adresleri, parametrenin yardımının dediği gibi `;` ile ayrılır. Bir otomasyon
iki adresi virgülle birleştirince (`powershell.exe -File` üzerinden verilen dizi tek dize olur) kurulum betiği değeri kabul
edip yapılandırmaya tek bir adres olarak yazdı ve servis ilgisiz görünen bir hatayla açılamadı ("A path base can only be
configured using IApplicationBuilder.UsePathBase()"). `Install-Yanki.ps1` artık virgül içeren bir adresi açık bir iletiyle,
hiçbir şey yazmadan reddeder. Kurulum betiği http ile https'yi karıştıran `-Urls`'i de kendisi reddeder. Kılavuzun örneği tek
adreslidir; kılavuzda değişiklik gerekmedi.

**Bu bölümün göstermedikleri.** Gerçek ağ (bütün trafik tek ana bilgisayarın sanal anahtarında; gidiş-dönüş ~1 ms); ekranda
bir kişi ve kullanılmış bir tarayıcı profili; kurumun yetkilisinden, CRL/AIA adresi taşıyan bir TURN sertifikası (sınama
sertifikasında yoktur; denetimi ağdan getirme gerektirmedi); düğümün sınırına yakın yük (yük üreteci SQL VM'iyle sınırlıydı);
webhook'un geldiği bir kurulum (2. oturumda geldi, bölüm 17); istemci olarak bir masaüstü işletim sistemi; Edge'in yönetici
olmayan bir oturumda ölçülmesi (kabuk yönetici olmayan oturumdaydı); iki makinenin saati (bu satır tek saatle ölçüldü);
kısıtlı istemcinin gönderdiği medyanın karşı uçtaki ilk karesi (yukarı yön, TURN/TLS üzerinden; yukarıdaki adlı seçim). Ham
günlükler depo dışındadır. *Ekleme, 2026-12-21, kapanış denetimi:* laboratuvarı süren sürücü (makineleri yöneten betikler,
kaydedicinin sayfalara konması, özetler) ve ham günlükler laboratuvarı adlandırdıkları için depo dışındadır; depoda ölçünün
tanımı (`clients/apps/desktop/harness/measure-calls/probe.ts`) ve bu bölümün metni vardır. Gerçek donanım koşusundan (M7) önce
depoda tutulan bir sürücü istenir.

**Gönderen yön sonradan ölçüldü** (bölüm 21, `m5-pilot-rehearsal`): kısıtlı istemcinin kamerası açık, karşı uçta ilk çözülen
kare; p95 Edge'de 390 ms, kabukta 536 ms, en kötü 556 ms; sayılan her katılım TLS üzerinden aktarımda.

## 17. Laboratuvarda webhook (2026-12-21, `m5-lab`, 2. oturum)

**Ne gösterildi.** Bölüm 16'nın adlı sapması kapatıldı: medya düğümünün webhook'u Yankı'ya ulaşır ve katılım ile ayrılış
Yankı'ya mutabakatı beklemeden gelir.

**Nasıl.** Liderin kararıyla (laboratuvar kurallarına 2026-12-21'de eklenen madde) sınama kökünün yalnız açık sertifikası
düğüm VM'inin `LocalMachine\Root`'una kondu (depo 19'dan 20'ye; temizlikte 19'a döndü, bölüm 20). LiveKit yeniden
başlatılmadı. Sonra `yanki doctor` ve tek bir arama: SQL VM'indeki Edge arar, istemci VM'indeki Edge yanıtlar, medya akınca
istemcinin sayfası başka bir adrese geçirilir (medya kitaplığı LiveKit'e ayrılışını yollar; ürünün sayfası `pagehide`'da
kendi ayrılış isteğini yollamaz, yani koltuğun değişmesi yalnız webhook'tan ya da mutabakattan gelebilir). Koltuğun SQL'deki
satırı SQL VM'inin içinden 100 ms'de bir okundu. **Koşullar bölüm 18'inkidir**: laboratuvar geliştirme makinesinin üstündeki
üç Hyper-V sanal makinesidir; istemciler sunucu işletim sistemidir (Windows Server 2025) ve hiçbir makinenin ekranında kimse
yoktu; düğüm VM'i sekiz işlemci, 16 GB; SQL VM'i sekiz işlemci, 16 GB; istemci VM'i dört işlemci, 6 GB.

**Sonuç.**
- `doctor`: `media-nodes` **OK** ("send their webhooks to this cluster", `webhook: received`); 23 denetim, 0 hata, 3 uyarı
  (`certificate`, `files-share`, `files-scanner`; bölüm 16'daki gibi). Kök konmadan hemen önceki koşuda `webhook: not
  received` idi.
- Katılım: yanıtlanan koltuğun medya oturumu (`participant_joined`) SQL'de yanıttan 430 ms sonra yazılıydı.
- Ayrılış: sayfanın ayrıldığı an (istemcinin saati) ile koltuğun `media_gone_at`'i (düğümün saati) arasında 15 ms; değişiklik
  SQL'de ayrılıştan 357 ms sonra okundu. Webhook'suz yolda bu, mutabakatın 30 sn'lik turunu beklerdi (bölüm 16). **15 ms iki
  saat arasındadır** (istemci VM'i ve düğüm VM'i) ve bu iki saatin farkı ölçülmedi (bölüm 18 yalnız SQL VM'i ile istemci VM'ini
  karşılaştırdı): sayı yalnız ayrılışın 30 sn'lik mutabakattan çok önce geldiğini gösterir, kendisi bir süre değildir. 357 ve
  430 ms de iki saatlidir (istemcideki basış ya da ayrılış, SQL VM'indeki okuma); bu iki saatin farkı bölüm 18'in serilerinde
  1 ms'nin altındaydı, bu aramada ayrıca ölçülmedi.

**Göstermedikleri.** Kurumun yetkilisinden bir sertifika zinciri (ara sertifikalı); birden çok `api` düğümü; webhook'un
yeniden denenmesi ve kaybı (onlar `docs/livekit-windows-spike.md` §1.9 ve bölüm 3'tedir).

## 18. 1:1 kurulum süresi iki makinede (2. satırın laboratuvar ayağı; 2026-12-21, `m5-lab`, 2. oturum)

**Ne ölçüldü.** Bölüm 4'ün ölçüsü iki makine arasında: yanıtlayanın kabul isteğinin tarayıcıdan çıkışından **iki yanda da**
ilk çözülen ses ve ilk çözülen görüntü karesine kadar geçen süre; aynı aramalarda davetin çıkışından karşı makinede zile kadar
geçen süre. İki çift: Edge ile Edge, kabuk (sınama derlemesi) ile Edge. Her çiftte 55 arama, ilk beşi dışarıda, 50 sayılan.

**Koşullar ve adlı sapmalar.**
- Laboratuvar bölüm 16'daki gibidir: geliştirme makinesinin üstünde üç Hyper-V sanal makinesi, aynı sanal anahtar, gerçek ağ
  kartı yok; **istemciler sunucu işletim sistemidir (Windows Server 2025) ve hiçbir makinenin ekranında kimse yoktu**. Düğüm
  VM'i sekiz işlemci, 16 GB (statik); SQL VM'i sekiz işlemci, 16 GB; istemci VM'i dört işlemci, 6 GB. Geliştirme makinesinde
  kayıtlı bir ölçüm koşmadı. Kurulum bölüm 16'nınki, webhook bölüm 17'deki gibi gelir halde; medya UDP'de, kısıtlama kuralı
  yok; sinyalleşme ikilinin vekilinden.
- **Yanıtlayan** istemci VM'indedir: kurulu Edge 159.0.4402.72, başsız, **oturum 0'da laboratuvarın yönetici hesabıyla**;
  ya da kabuğun sınama derlemesi (`--features test-run`, bu dalın kodu; ürün kodu `main` 227df629 ile aynı), WebView2
  159.0.4402.72, **bir sınama kullanıcısının yönetici olmayan PowerShell Direct oturumunda** (oturum 0), pencere ekranların
  dışında etkinleştirmeden gösterili. **Arayan** (karşı uç) SQL VM'inde kurulu Edge'dir (aynı sürüm), başsız, düğümün sınama
  sertifikasını kendi başlatma anahtarıyla kabul eder. Çizim her yerde varsayılan; aygıtlar sahte (sahte kamera saniyede 20
  kare), ses kapalı.
- **Ölçüm** bölüm 4'ünkiyle aynıdır (`clients/apps/desktop/harness/measure-calls/probe.ts`'in kaydedicisi iki sayfada, 50
  ms'lik okumalar; okumalar arası en büyük boşluk 73 ms). Arayanın kamerası çalarken açılır ve gönderilir; yanıtlayanınki
  arama penceresi gelir gelmez bir kez basılarak açılır (kabulden basışa p50 22–26 ms). Edge yanıtlarken zil sayfadaki gelen
  arama kutusudur ve basış sayfada yapılır; kabukta zil kabuğun kaydettiği bildirimdir (`seam.ring`) ve Yanıtla basışı kayıtlı
  dikişten bir etkinleştirmedir (bölüm 16). Başlangıç her iki çiftte kabul isteğinin `fetch`'idir.
- **Arama başlatma hızı.** Başlangıçlar en az 8 sn arayla yapıldı (ürünün sınırı dakikada 10, ani 5; bölüm 16): reddedilen
  başlangıç olmadı.
- **İki saat.** Arayanın anları SQL VM'inin saatindedir. İki makinenin saat farkı her serinin önünde ve sonunda ana makine
  üzerinden okundu: her VM için PowerShell Direct'ten 15 okuma, en kısa gidiş-dönüşlü olanın ortası (gidiş-dönüş 2–3 ms);
  SQL VM'i eksi istemci farkı dokuz böyle okumanın ortancasıdır. **Kural, hiçbir sayı görülmeden önce yazıldı**: önceki ve
  sonraki ortanca 5 ms'den çok ayrılırsa seri yinelenir; bir okumanın çeyrekler arası açıklığı 5 ms'yi geçerse (konuk
  saatinin tek tük okuması 8–14 ms sapıyordu) o okuma, en çok üç kez, yeniden alınır. Bu ikinci cümle üç aramalık bir
  denemeden sonra, sayılan hiçbir seriden önce "seri yinelenir"in yerine kondu. Arayanın anları istemcinin saatine önceki ve
  sonraki ortancanın ortalamasıyla taşındı; her aramada iki sayfanın kendi `performance` saati ile sistem saati arasındaki
  kayma da (7 okumanın ortancası) hesaba katıldı.

**Sonuç** (kabulden, ms; p50 / p95 / en kötü; her çiftte 50 sayılan arama, hata 0):

| Çift | **Ses ve görüntü, iki yan** | Ses, iki yan | Görüntü, iki yan | Yanıtlayanda ses / görüntü (p50 / p95) | Arayanda ses / görüntü (p50 / p95) | Davetten zile | Saat farkı önce → sonra (çeyrekler arası) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Edge → Edge | 214 / **383** / 428 | 209 / 221 / 231 | 214 / 383 / 428 | 125 / 140; 88 / 131 | 209 / 221; 214 / 383 | 8 / 12 / 24 | −0,34 → 0,03 ms (1,32; 2,87); 0,37 ms oynadı |
| Edge → kabuk, kabuk yanıtlar | 223 / **391** / 398 | 219 / 239 / 242 | 223 / 391 / 398 | 128 / 139; 79 / 130 | 219 / 239; 223 / 391 | 8 / 9 / 9 | −0,37 → −0,18 ms (0,89; 2,56); 0,19 ms oynadı |

- **2. satırın kuralı p95 < 2 sn'dir**: iki makinede ölçülen p95 383 ve 391 ms; en kötüsü 428 ms. Her sayılan aramada seçili
  çift `host`/UDP idi (kabuk serisinin sayılmayan ilk araması `srflx`/UDP).
- Son gelen hep arayanın gördüğü görüntüdür, yani yanıtlayanın kabulden sonra açtığı kamera (bölüm 4'teki gibi). Kayıt dışı
  ilk aramalar 576 ve 729 ms (ilk bağlantı), sonraki dördü 203–364 ms.
- **Saat farkı sonucu açıklayamaz**: seriler boyunca fark 0,4 ms'den az oynadı ve düzeltme 0,3 ms'den küçüktür; okumanın
  belirsizliği birkaç ms'dir. Bu belirsizlik yalnız davetten zile süresinde (8–24 ms) önemlidir: o sayılar ±3 ms'lik
  belirsizlik taşır.
- Bölüm 4'ün tek makinedeki sayılarından (web–web p95 507, kabuk yanıtlarken 585 ms) düşüktür; makineler, sayfaların işlemcileri
  ve yanıtlayanın kameraya basışı (burada kabulden 22–26 ms, orada 77–86 ms) farklıdır: iki ölçü birbirinin yerine geçmez.
- **İlk kareden sonra donan görüntü** (bölüm 4'ün kuralı: ilk çözülen kareden sonraki 3 sn'de 500 ms ya da daha uzun yeni kare
  yok; ilk beş dahil): iki çiftte de **yanıtlayanda 55 aramanın 18'i**, aralık p50 1.340–1.344, en kötü 1.396–1.445 ms;
  **arayanda 0**. Bu P66'nın anlattığı, yanıtlayanın kamerasını kabulün hemen ardından açmasının ürettiği duraksamadır (orada
  ~1,3 sn); 2. satırın hükmüne girmez.

**Göstermedikleri.** Fiziksel bir ağ (gidiş-dönüş ~1 ms); masaüstü işletim sistemi ve ekranda bir kişi; Windows'un kendi
bildirim teslimi (kabukta zil kaydedilir, bölüm 4); gerçek kamera ve mikrofon; yönetici olmayan bir oturumda Edge; kabuğun
araması (yalnız kabuk yanıtladı). Ham günlükler depo dışındadır. *Ekleme, 2026-12-21, kapanış denetimi:* (1) iki makineyi
süren sürücü (kaydedicinin DevTools'la sayfalara konması, PowerShell Direct'ten saat okumaları, en kısa gidiş-dönüşlü
okumanın seçimi, 5 ms kuralı, saat düzeltmesi ve özetler) ve ham günlükler laboratuvarı adlandırdıkları için depo dışındadır;
depoda ölçünün tanımı (`clients/apps/desktop/harness/measure-calls/probe.ts`) ve bu bölümün metni vardır. Gerçek donanım
koşusundan (M7) önce depoda tutulan bir sürücü istenir. (2) Çizim kipi okunmadı; sanal makinelerde ekran kartı yoktur (adlı
boşluk: laboratuvarın günlüklerinde tarayıcıların çizim kipine dair bir okuma yok; bölüm 4 ve 7 kipi DevTools'tan okur).

## 19. Gerçek WebView2 istemcisi (8. satırın laboratuvar ayağı; 2026-12-21, `m5-lab`, 2. oturum)

**Ne gösterildi.** Kabuğun sınama derlemesi istemci VM'inde, laboratuvarın düğümüne ve medya sunucusuna karşı, ağ üzerinden:
masaüstü düzeneğinin gerçek arama senaryolarının (`clients/apps/desktop/harness/call.ts`: `call-real`, `call-tray`,
`call-quit`) kişisiz koşabilen adımları. Düzenek kendisi Playwright ile tek makinede koşar; burada aynı adımlar DevTools ve
sınama derlemesinin kendi dikişleriyle (`--test-toast-activate`, `--test-presence`, `--test-tray-item`, `--test-quit-answer`,
`--test-bounds`, `--test-show`) sürüldü. Koşullar bölüm 18'inkidir (kabuk bir sınama kullanıcısının yönetici olmayan
oturumunda, oturum 0; karşı uç SQL VM'indeki Edge).

**Sonuç** (iki koşu; ikincisinde 24 adımın 21'i geçti, düşen üçü aşağıda):

| Senaryo | Gösterilen |
| --- | --- |
| Edge arar, kabuk pencere tepside | Pencere kişinin kapattığı gibi kapatıldı (`WM_CLOSE`) ve tepsiye gitti (`window.hidden`), **ama sayfa görünür kaldı**: ilk adım ("window in the tray before the ring") düştü (aşağıdaki oturum 0 nedeni); zil kabuğundur (`ring.decided` `shell`), kayıtlı bildirim iki düğmeli, `calls` grubunda, `incomingCall` şablonuyla; arayanın adı yalnız bildirimin XML'inde; Yanıtla basışı kabuğa 17–18 ms'de ulaştı, kişinin gösterme isteği bastırıldı ve pencere ekran dışında gösterildi; iki yan da öbürünün görüntüsünü ve sesini çözdü (3 sn'de 60 kare); kabuk kapattı, iki yan temiz, sunucuda arama tamamlandı, kabuğa çalmanın bittiği söylendi |
| Kabuk arar, Edge sayfasında yanıtlar | İki yön medya; Edge kapattı; sunucuda tamamlandı; arayan kabukta bildirim yok |
| Arama sürerken simge durumu ve tepsi | İki adım düştü: "minimised for 10 s … the page stays hidden" ve "tray for 10 s … the page stays hidden" (ikisinde de sayfa `visible` kaldı). İkisinde de 10 sn boyunca Edge kabuğun görüntüsünü ve sesini, kabuk Edge'in sesini çözmeyi sürdürdü; "back from minimised" ve "back from tray" adımları geçti (görüntü 348 ve 397 ms içinde oradaydı; ayrı DevTools çağrılarıyla ölçülen üst sınır). **Tepsi adımında pencere tepsiye gitmedi**: `WM_CLOSE` beklenen dikdörtgende pencere bulamadı (`windows at the bounds: 0`, `windowHidden: false`; ilk koşuda `no window`), büyük olasılıkla pencere simge durumundan geri getirilmediği için (aşağıda). O adım yalnız aramanın o durumda 10 sn sürdüğünü gösterir |
| Arama sürerken tepsiden Çık | Soru bir kez soruldu (`quit-in-call`, kayıtlı yanıt "evet"); sayfaya ayrılması hemen söylendi; sunucu kabuğun koltuğunu `left`, aramayı tamamlanmış tuttu ve aramayı süreç bitmeden 5,29 sn önce kapattı; Edge sonu gördü |
| Bütün koşu | Kamera ve mikrofon izni yalnız düğümün sayfasına, kabuğun kendi işleyicisiyle (`webview` düzeyi) verildi; hiçbir pencere ekrana gösterilmedi (`window.shown` 0) |

- **Oturum 0'da gösterilemeyen (düşen üç adım, tek neden).** Düşen adımlar günlükteki adlarıyla: "window in the tray before
  the ring", "minimised for 10 s … the page stays hidden" ve "tray for 10 s … the page stays hidden". Üçünde de düşen yarı
  sayfanın gizlenmesidir: ekranında kimsenin olmadığı bu oturumda Windows kabuğun penceresini hiç görünür saymaz (kabuğun
  kendi kaydı: `visible: false`, `disconnected: true`); kabuk hiç görünmemiş bir pencerenin sayfasını görünür bırakır, bu
  yüzden **sayfa tepside (zilden önce ve arama sürerken) ve simge durumunda `hidden` olmadı** (T14 f'nin "sayfa gizli kalır"
  yarısı). Medyanın sürdüğü ve görüntünün geri geldiği gösterildi, gizli sayfadaki davranış gösterilmedi.
- **Not (düşen adım değil).** Simge durumundan dönüşte ekran dışı koruması pencereyi göstermeyi reddetti (`window.show-refused`,
  `on-screen`: Windows simge durumundaki pencerenin yerini ekranda verir); ekrana bir şey gelmedi ve "back from minimised"
  adımı geçti. Sonraki tepsi adımında `WM_CLOSE`'un pencereyi beklenen dikdörtgende bulamaması büyük olasılıkla bundandır.
  İlk koşuda `CloseMainWindow`'un kapatacak ana penceresi yoktu (oturum 0); ikinci koşu `WM_CLOSE`'u pencerenin dikdörtgeniyle
  bulunan kendi penceresine yolladı.
- **Çıkışta süreç zorla bitti.** Çıkıştan sonra olay döngüsünün çıkışı 5 sn içinde tamamlanmadı ve kabuğun kendi sert durdurması
  süreci bitirdi (`process.exit-forced`, iki koşuda da `process.quit`'ten 5,3 sn sonra; 2. satırın kabuk serisinin sonundaki
  `--quit` de 5 sn sonra bir süreç bırakmıştı). Ayrılış istenen sırada gitti ve sunucu aramayı ondan 11 ms sonra kapattı:
  kullanıcının görebileceği bir sonucu yok. Etkileşimli bir masaüstünde de olup olmadığı gösterilmedi (geliştirme
  makinesindeki düzenek koşularında süreç `process.exit` ile bitiyordu).

**Kişiye kalanlar** (pilotta ya da CI koşucusunun etkileşimli oturumunda; burada denenmedi): Windows'un çizdiği gerçek zil
bildirimi ve Yanıtla/Reddet düğmeleri; "Rahatsız etmeyin" altında zil; WebView2'nin ekran seçicisi ve kabuktan paylaşım (P54);
kullanılmış bir tarayıcı profilinde ses (T13); pencere öndeyken sayfanın kendi zili (`call-front`); simge durumunda ve tepside
sayfanın gizli olması; simge durumundan sonra arama sürerken pencerenin tepsiye gitmesi; çıkışın etkileşimli masaüstünde
zorlamasız bitmesi; gerçek kamera, mikrofon ve Windows'un gizlilik ayarları.

## 20. Laboratuvarın temizliği (2026-12-21, `m5-lab`, iki oturumun sonu)

İki oturumun kurduğu her şey laboratuvar kurallarının sırasıyla kaldırıldı ve her adım ayrıca doğrulandı: kısıtlama kuralları
(1. oturumda kaldırılmıştı; üç makinede 0), LiveKit servisi ve kuralları, klasörleri; ürünün servisi, klasörleri, olay
kaynağı ve kuralı; çalışma klasörleri; sınama kökü düğüm ve istemci VM'lerinin güvenilen köklerinden (sayılar 19 ve 28'e
döndü), düğümün HTTPS sertifikası anahtarıyla; istemci VM'inde araç klasörü ve sınama kullanıcısının profili; SQL VM'inde
araç klasörü, veritabanı (iki dosyası da gitti), yedek geçmişi ve oluşturduğumuz oturum açma adı; dizinde üç kullanıcı, grup
ve birim. Bitişteki durum denetimi ve laboratuvarın kendi temizlik denetimi geride bizden bir şey bulmadı; **üç makinenin
güvenlik duvarı kural listeleri 1. oturumun başındaki listelerle birebir aynıdır** (338, 334 ve 326 kural, fark 0). Bir
istisna: SQL VM'inin `LocalMachine\Root` ve `AuthRoot` depoları 1. oturumda birer sertifika kazandı ve öyle kaldı (16 → 17,
3 → 4; bizim sertifikamız değil, büyük olasılıkla Edge'imizin tetiklediği kök güncellemesi; bölüm 16). Hiçbir
makine yeniden başlatılmadı; düğüm VM'inin boyutu liderindir ve değişmedi. Ürünün kaldırma betiği `-File` ile çağrılınca
(`ConfirmImpact` yüksek, `-Confirm:$false` geçirilemez) servisi kaldırmadı; `-Command` ile `-Confirm:$false` verilerek
kaldırıldı (kılavuz betiği yükseltilmiş, etkileşimli bir oturumda çalıştırır; değişiklik gerekmedi).

## 21. Kısıtlı ağın gönderen yönü (7. satır), kabul testinin bugünkü biçimi ve SQL VM'inin kök deposu (2026-12-21, `m5-pilot-rehearsal`)

**Ne ölçüldü.** Plan P72 (a), (d) ve (e). (a) Bölüm 16'nın ölçmediği yön: medya düğümüne yalnız TURN/TLS kapısından (TCP 443)
ulaşabilen, UDP'si kapalı istemci **kamerası açık** katılır; sayılan, istemcinin medyasının **karşı uçta** ilk çözülen sesi ve
ilk çözülen görüntü karesidir (ikisinin geç geleni), istemcinin kabul isteğinden. (e) `Test-LiveKitInstall.ps1`'in inceleme
sonrası biçimi (etkin güvenlik duvarı deposu, yerel kuralları kapatan ilke, bağlı port denetimi yalnız `rtc.udp_port` ile).
(d) İkinci ucun makinesinde kök deposunun sayımı.

**Koşullar ve adlı sapmalar.**
- Laboratuvar bölüm 16'daki gibidir: geliştirme makinesinin üstünde üç Hyper-V sanal makinesi, aynı sanal anahtar, gerçek ağ
  kartı yok; **istemciler sunucu işletim sistemidir (Windows Server 2025) ve hiçbir makinenin ekranında kimse yoktu**. Düğüm
  VM'i sekiz işlemci ve 16 GB, SQL VM'i sekiz işlemci ve 16 GB, istemci VM'i dört işlemci ve 6 GB. Geliştirme makinesinde
  kayıtlı bir ölçüm koşmadı.
- Kurulum pilot provasınındır (`docs/m5-pilot-rehearsal.md`): `docs/pilot.md` ile, ürün ve medya düğümü aynı makinede, Yankı
  8443'te, TURN/TLS aynı adresin 443'ünde (`docs/pilot.md` §1 madde 9, seçenek b-ii), `turn.domain` düğümün adresi, webhook
  geliyor (sınama kökü düğümün güvenilen köklerinde: bölüm 17'deki gibi). Sinyalleşme ikilinin vekilinden.
- **Kısıtlama** bölüm 16'nınkiyle aynıdır (istemci VM'inde iki giden `Yanki lab:` kuralı: etki alanı denetleyicisi dışındaki her
  adrese UDP kapalı; medya düğümünün 443 ve 8443 dışındaki bütün TCP kapıları kapalı). Seriler boyunca açıktı, sonra kaldırıldı.
- **Yöntem** bölüm 18'inkidir (aynı sürücü ve kaydedici; `clients/apps/desktop/harness/measure-calls/probe.ts`'in 50 ms'lik
  okumaları): karşı uç (SQL VM'inde başsız Edge) arar, kendi kamerası çalarken açılır; istemci (istemci VM'inde başsız Edge, ya da
  kabuğun sınama derlemesi, bölüm 18'deki oturumlarla) yanıtlar ve **arama penceresi basış alır almaz kamerasını açar** (kabulden
  basışa p50 23–25 ms, en çok 30 ms). Başlangıç istemcinin kabul isteğinin `fetch`'i, bitiş karşı uçtaki sayfanın istemciden
  aldığı ilk çözülen ses ve ilk çözülen görüntü. Karşı ucun anları istemcinin saatine bölüm 18'deki kuralla taşınır.
- **Kural, hiçbir sayı görülmeden önce yazıldı**: saat farkı her serinin önünde ve sonunda bölüm 18'deki gibi okunur, önceki ve
  sonraki ortanca 5 ms'den çok ayrılırsa seri yinelenir; sayılan katılım, ilk beşten sonraki ve istemcinin **bütün** seçili
  çiftlerinde yerel adayı `relay` ve `relayProtocol` `tls` olan katılımdır; başka yoldan geçen katılım sayılmaz ve yazılır.
  Seri başına 35 katılım. Başlangıçlar en az 8 sn arayla (ürünün sınırı dakikada 10, ani 5).

**Sonuç** (kabulden, ms; p50 / p95 / en kötü; her seride 30 sayılan katılım, hata 0):

| Seri | İstemci | **Karşı uçta istemcinin sesi ve görüntüsü** | Karşı uçta ses | Karşı uçta görüntü | İstemcinin aldığı (ses; görüntü) | İstemcide seçilen yol (sayılan 30) | Saat farkı önce → sonra (çeyrekler arası) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `l7s-edge` | Edge | 326 / **390** / 522 | 318 / 373 / 384 | 326 / 390 / 522 | 236 / 292 / 298; 229 / 268 / 270 | 30 × `relay`/`tls` | −0,26 → −0,24 ms (1,01; 2,30); 0,02 ms oynadı |
| `l7s-shell` | kabuk (WebView2) | 320 / **536** / 556 | 307 / 348 / 379 | 320 / 536 / 556 | 232 / 260 / 282; 232 / 252 / 260 | 30 × `relay`/`tls` | 3,04 → −0,29 ms (4,77; 1,33); 3,33 ms oynadı |

- **7. satırın kuralı 3 sn'dir**: gönderen yönde en kötü katılım 556 ms, iki seride de sayılan her katılım TLS üzerinden
  aktarmadaydı; ilk beş dahil hiçbir katılım başka yoldan geçmedi. Uzak uç her seferinde düğümün aralığındaki bir UDP portuydu
  (7882, 7884, 7886, 7888). Sayılmayan ilk katılımlar 815 ve 896 ms (serinin ilk bağlantısı), sonraki dördü 258–489 ms.
- **Saat farkı sonucu açıklayamaz**: düzeltme en çok 1,4 ms, oynama en çok 3,3 ms (kuralın sınırı 5 ms); sayılar yüzlerce
  milisaniyedir. Kabuk serisinin önceki okumasının çeyrekler arası açıklığı 4,77 ms ile sınırın altındaydı ve yeniden alınmadı.
- Gönderen yön alan yönden (aynı katılımlarda istemcinin aldığı, p95 252–292 ms; bölüm 16'da 272–320 ms) bir miktar yavaştır:
  karşı uçta son gelen hep istemcinin kabulden sonra açtığı kameradır (bölüm 18'deki gibi). Kabukta 430 ms'yi geçen yedi katılımın
  (438–556 ms) hepsinde geç gelen görüntüdür; ses 379 ms'yi geçmedi.
- Kabuk serisinin sırasında düğümün logunda bir 5402 vardı (16:21:46Z, `upgrade`, `ConnectionReset`, 101, 3.988 ms): kurulmuş bir
  sinyal bağlantısı 3,99 sn yaşadıktan sonra medya sunucusunun yanından sıfırlandı. (*Düzeltme, 2026-12-25:* ilk yazım satırı Edge
  serisine koyuyor ve "istek 3,99 sn sonra 101 ile yanıtlandı" diyordu. Edge serisi 16:21:13Z'de bitmiş, kabuk serisinin ilk
  araması 16:21:26Z'de başlamıştı; vekil süreyi bağlantı bitince ölçer, yani yazılan süre yanıtın değil bağlantının ömrüdür,
  `docs/operations.md` §18.) Bağlantının başı (16:21:42–43Z), kabuk serisinin üçüncü aramasının kabulüne (16:21:42,5Z) denk gelir ve
  sonu dördüncünün davetinden (16:21:50,0Z) öncedir; üçüncü arama hatasız kaydedildi ve sayılmayan ilk beştendir. Kesilenin o
  aramanın bağlantısı olduğu ve bunun kapatmada olduğu bu saatlerden çıkarımdır (düğümün ve istemcinin saatleri ayrı
  makinelerindir), ayrıca gösterilmedi.

**Kabul testinin bugünkü biçimi** (`deploy/livekit/Test-LiveKitInstall.ps1`, düğüm VM'inde, gerçek kurulumdan önce, Windows
PowerShell 5.1, `-SourceDir`, TURN adı düğümün adresi; bölüm 16'daki koşuların yerine geçmez, yanına eklenir):

| Koşu (UTC) | Sonuç |
| --- | --- |
| 1 (16:00) | **132 PASS, 0 FAIL**, çıkış 0, 287 sn. Beş denetim noktasının her birinde dört aralık satırı: `livekit-server.exe bound 8 port(s) (7882-7889); expected 8 (one per processor, 8 processors, range of 16)`, `local rules (the LiveKit group's) apply on the active profile(s) Domain (switched off by policy on: none)`, `every port of UDP 7882-7897 allowed by an enabled LiveKit rule`, `no enabled inbound block rule closes a port` |
| 2 (16:05), aralığın bağlı olmayan bir portunu (UDP 7890) kapatan `Yanki lab:` gelen engelleme kuralıyla | ilk kurulumdan sonraki denetimde **FAIL**: `firewall: no enabled inbound block rule closes a port of UDP 7882-7897 (closed: 7890 by 'Yanki lab: block UDP 7890 (acceptance check)')`; çıkış 1, 135 sn. Kural koşudan sonra kaldırıldı; testin ilk başarısızlıkta bıraktığı hizmet ve altı kural `Install-LiveKitService.ps1 -Remove` ile kaldırıldı |

Kural yerel depodaydı ve etkin depodan okundu; makinede güvenlik duvarına dokunan bir grup ilkesi kuralı ya da yerel kuralları
kapatan bir ilke yoktu: o iki dal (grup ilkesinden gelen engelleme, `AllowLocalFirewallRules` kapalı) bu koşularda
gösterilmedi.

**SQL VM'inin kök deposu** (plan P72 d). İkinci uç Edge'leri bu kez `--disable-background-networking --disable-component-update
--no-pings --disable-sync --disable-domain-reliability --disable-client-side-phishing-detection --disable-default-apps
--disable-extensions --disable-breakpad` ile başladı (gönderen yönün iki serisi, provanın akışları ve sınama köküne güvenmeyen
bir Edge dahil). `LocalMachine\Root` 17, `AuthRoot` 4, `CA` 4, `Disallowed` 0: ilk tarayıcıdan önce (16:15) ve sonuncusu
kapandıktan sonra (16:47) aynı. Bölüm 16'daki artışın yinelenmediği bu koşullar içindir; nedeni (Windows'un kök güncellemesi)
böylece kanıtlanmış olmaz.

**Bu bölümün göstermedikleri.** Gerçek ağ (gidiş-dönüş ~1 ms); yük altında gönderen yön (yük yoktu); masaüstü işletim sistemi ve
ekranda bir kişi; gerçek kamera (sahte kamera saniyede 20 kare); kısıtlı istemcinin arayan olduğu yön (istemci hep yanıtladı).
Ham günlükler depo dışındadır. *Ekleme, 2026-12-21, kapanış denetimi:* bölüm 18'in sürücüsü (saat okumaları ve düzeltmesi,
özetler) ve ham günlükler laboratuvarı adlandırdıkları için depo dışındadır; depoda ölçünün tanımı
(`clients/apps/desktop/harness/measure-calls/probe.ts`) ve bu bölümün metni vardır. Gerçek donanım koşusundan (M7) önce depoda
tutulan bir sürücü istenir.

## 22. İnceleme paketlerinden plana alınan sayılar (2026-12-21, kapanış denetimi)

**Ne.** Plan P66, P67 ve P68'in sayıları üç inceleme paketinin koşularındandır (`m5-call-first-frames`, `m5-tab-lock-alone`,
`m5-missed-frame-confirm`); hiçbiri bir çıkış satırının hükmüne girmez, hepsi tanıdır. Bu bölüm, paketlerin depo dışında kalan
sonuç dosyalarında ve notlarında bulunanları koşullarıyla yazar. P71'in bedeli (dakikada 20 deyim, geçiş başına ~12.550 okuma ve
7,5 ms SQL işlemcisi) buraya değil, koşullarıyla `docs/data-model.md`'ye yazılmıştır (Aramalar (M5), "Her düğümün yeniden
duyurusu").

**Ortak koşullar.** Geliştirme makinesi, 32 mantıksal işlemci, **paylaşılır** (makine ayrılmamıştı); düğüm Release ve tek;
LiveKit 1.14.0 yalnız loopback'te; kurulu Edge 159.0.4402.72, sahte aygıtlar, ses kapalı; kabuk yok.

**P66: ilk karede duraksama** (`node harness/main.ts measure-calls-web`, web–web, 2026-12-20/21; donma bölüm 4'ün kuralıyla:
ilk çözülen kareden sonraki 3 sn'de 500 ms ya da daha uzun yeni kare yok; bütün aramalar, ilk beş dahil). "Önce" kitaplığın
varsayılanı (tek eş bağlantısı), "sonra" denenen iki bağlantılı kip; aynı sürücü, ardışık. Sürücünün yabancı süreç kuralı dört
koşunun hepsini "geçerli değil" saydı (bozulmuş örnek 97'de 59, 93'te 82, 27'de 15 ve 5): kurulum süreleri burada yalnız yön
gösterir; donma sayısının farkı (66'ya 0) bunun çok ötesindedir.

| Koşu | Arama | Yanıtlayanda donan görüntü | Aramadaki en uzun boşluk p50 / p95 / en kötü | Yanıtlayanın ilk sesi p50 / p95 | Ses ve görüntü, iki yan p50 / p95 | Kabulden yanıtlayanın kamerasına p50 |
| --- | --- | --- | --- | --- | --- | --- |
| Önce, tek bağlantı | 100 | **66** | 1.258 / 1.368 / 1.413 ms | 266 / 389 ms | 427 / 525 ms | 105 ms |
| Sonra, iki bağlantı | 100 | **0** | 109 / 123 / 124 ms | 381 / 409 ms | 399 / 482 ms | 89 ms |
| Kamera 5. saniyede, tek bağlantı | 20 | 0 | (geç kamerada en uzun boşluk 205 ms) | 276 / 390 ms | — | 5.030 ms |
| Kamera 5. saniyede, iki bağlantı | 20 | 0 | (geç kamerada en uzun boşluk 121 ms) | 378 / 407 ms | — | 5.027 ms |

- P66'nın "yaklaşık 1,3 sn" duraksaması ilk satırın boşluğudur; "yanıtlayanın ilk sesini yaklaşık 115 ms geciktirir" ilk iki
  satırın p50'lerinin farkıdır (266 → 381 ms). "Kamerayı kabulden yaklaşık 85 ms sonra açar": sonuç dosyalarında p50 105 ms
  (önce) ve 89 ms (sonra); paketin notu donan aramalarda 83, ötekilerde 105 ms yazar.
- İki bağlantılı kipin kitaplık hataları: `meetings-share.flow.ts`'in tam yeniden bağlanma adımı iki yakalanmayan kitaplık
  reddiyle üç denemede üç kez düştü; varsayılan kipte üçte üç geçti.
- **Göstermedikleri.** Kabuk; iki makine; gerçek kamera; ön denetimden kamerası açık katılan kişi (P66'nın açık kalanı).

**P67: yalnız sekmeye "başka sekmede açık" ekranı** (2026-12-21; koşuların adları ve paketin notları onarımdan önceki kodu
söyler, 2.000'lik koşunun ağacı notta ayrıca yazılmamıştır). Sekmenin belgesini yeniden yükleme ya da adres değişimiyle
değiştiren geçici bir akışla (depoya girmedi) gerçek uygulamada: paylaşılan bir tarayıcıda 2.000 açılış (üç paralel), ikinci bir
kipte 400, ve yeni belgenin kilit isteğini yarıştıran dört koşu (oturum yanıtından hemen sonra; uygulamanın kendi isteğinde,
iki biçimde; istek gezinmeye 0–19 ms geciktirilerek), her biri 200: **3.200 açılışta 0 ret**. Ürün kodu olmayan
çıplak bir sayfada (başsız Edge, Playwright): belge kilit isteği açıkken değiştirilince 300'de 7 ve 400'de 10, yani **700'de 17**
ret; 400'lük koşunun on retinde kilit retten 0,3–13 ms sonra boştu (300'lük koşuda bu süre
okunmadı). Eski belge `pagehide`'da ya da `unload`'da 300–600 ms meşgul tutulunca ret yok (380'de 0). **Göstermedikleri.** CI
koşucusundaki düşüşün bu olduğu (çıkarımdır, P67); onarımın etkisi (yalnız koşucu gösterir). P67'nin "0,04–0,6 sn" aralığı
CI'ın düğüm kaydındandır ve bu dosyalarda yoktur.

**P68: "canlı mesaj ulaşmadı" doğrulaması** (2026-12-20 22:56Z – 2026-12-21 01:25Z; eski kod, onarımdan önce, düğüm kaydını
açan geçici bir yamayla, yama depoya girmedi). Masaüstü senaryosunun Edge yanını yalnız tarayıcılarla yineleyen araç: arayan
(A) konuşmayı açık tutar, yanıtlayan (B) ana sayfadadır, biri ayrılır, iki sayfa kartı 60 sn bekler. Her koşu taze bir düğümle
üç döngü, her döngü yeni bir DM'de (her arama konuşmanın ilk araması); süreç iki mantıksal işlemciye sabitlendi. İki biçim sırayla:
S1 (A ayrılır) 73 düğümde 218 döngü, S2 (B ayrılır ve sayfası başka adrese gider) 72 düğümde 216 döngü (bir koşunun aracı 2.
döngüden sonra çöktü, onun iki döngüsü bu sayıya girmez): **434 döngüde A kartın çerçevesini 0 kez kaçırdı**, kartın toplu işi 0
kez kesildi. S2'de iki kez B'nin ayrılış isteği ~100 ms sonra, medya adımında kesildi: kart hiç yazılmadı, uzlaştırma ayrılıştan
**18,4 ve 38,1 sn** sonra yazıp duyurdu (iki sayfa da o zaman aldı). Planın "218'i CI'ın biçiminde" dediği S1'in sayısıdır;
dosyalar hangi biçimin CI'ınki olduğunu yazmaz. **Göstermedikleri.** Kabuk ve CI koşucusu; onarımdan sonraki kod.

## 23. Boyut bütçeleri (11. satır; 2026-12-21, kapanış denetimi)

Denetlenen commit `ae3aa7f7`, liderin birleşik ağaçtaki denetimi (`clients/`'ta `pnpm size`: önce derler, sonra gzip boyutunu
sınar). Planın daha önceki sayıları yazıldıkları gün doğruydu ve yerinde kalır.

| Parça | gzip, kB | Sınır, kB |
| --- | --- | --- |
| İlk yük | 244,24 | 250 |
| Medya kitaplığı | 149,46 | 150 |
| Aramaların boşta parçası | 24,30 | 25 |
| Arama penceresi | 17,63 | 20 |
| Toplantı görünümleri | 12,35 | 14 |
| Toplantı bağlantısı | 4,06 | 4,5 |
| Push hizmet çalışanı | 7,73 | 9 |
| Çekirdek (`@yanki/core`) | 35,75 | 36 |

## 24. Kapanış denetiminin istediği yeniden ölçümler (2026-12-21, `m5-measure-recheck`)

Kapanış denetiminin birinci bölümü üç yerde ölçülmüş bir iddianın sonraki bir değişiklikten önceki koşulara ya da yazılmamış
bir sayıya dayandığını buldu (C1, C4, F1). Bu bölüm üçünü bugünün ağacında yeniden alır. Ürün kodu ve test kodu
değişmedi.

**Ortak koşullar.** Ağaç `main` `f5d9855c` (P70'in çalma onarımı `5cf46700` dahil), `dotnet build server/Yanki.slnx -c
Release -m:1 -p:NodeReuse=false` (1. ve 2. madde), 0 uyarı 0 hata; 3. madde Debug yapıyla. Makine ve işlemci düzeni bölüm
8'deki gibi (16 fiziksel çekirdek, 32 mantıksal işlemci). Makine liderin bu iş için ayırmasıyla (2026-12-21 18:23Z'den);
başka paket yoktu; koşular `load-running.flag` tutularak alındı. Sahibin kendi programları ve sahibin laboratuvar sanal
makineleri aynı ana makinede çalışıyordu; hiçbiri durdurulmadı, sınırlanmadı. LiveKit 1.14.0, bölüm 8'deki doğrulanmış
ikilinin kopyası (SHA-256 özet dosyasıyla yeniden denetlendi). Ham dosyalar paketin çalışma klasöründedir; kayda alınmadılar.

### 24.1 9. satır çalma onarımından sonra (C1)

**Ne ve nasıl.** Bölüm 9'un B1/B2/B4 tarifi değiştirilmeden: aynı tohum, aynı küme ve LocalDB örneği (yeniden tohumlanmadı,
örnek yeniden başlatılmadı; bölüm 8 ve 9'dan beri 34.198 arama satırı), `yanki-cluster load --users 15000 --source-ports
<yarım aralık> --media <livekit-server.exe> --wsload:call-rate 5`, yanında `sql-window.ps1` (aynı pencere: kararlı durumun
2. dakikasından 15 dk) ve `sample-cpu.ps1` (5 sn). Kural koşudan önce görev dosyasında yazılıydı ve sonradan
değiştirilmedi: geçerlilik bölüm 8'in kuralıyla; atılan koşu tekrarlanır, en çok üç deneme; sınırların içinde bir geçerli
koşu satırı bugünün ağacında doğrular ("bir doğrulayan koşu"), sınır dışında bir geçerli koşu iki geçerli koşu daha ister.

**Ek ölçüm.** P70'in sayaçları geçiş başına okunan arama sayısını ve geçişin süresini vermez (`yanki.calls.jobs.passes{job=announce}`
geçişi sonucuyla, `yanki.calls.jobs.actions{action=reannounced|ring_stop_told}` ipuçlarını sayar; geçişin süresi ve
okuduğu arama yalnız Debug düzeyindeki log satırındadır ve düğümün log düzeyi tarif gereği Information'dır). Bu yüzden 2. ve 3.
denemede kümenin kendi LocalDB örneğinde salt okunur bir örnekleyici 10 sn'de bir duyurucunun SQL okumasının (çalan
satırların sayfası) plan önbelleği değerlerini okudu (yürütme, satır, mantıksal okuma, işlemci, geçen süre). Bu
örnekleyicinin kendi sorgusu SQL'de dakikada 0,243 işlemci saniyesi tuttu (SQL görüntüsünde ayrı girdi); aşağıdaki SQL
işlemcisi toplamlarında görünür ve yanında düşülmüş hâli yazılıdır. Okuma sayısına katkısı 0'dır.

| Deneme | Başlangıç (UTC) | Rapor | Kendi denetimleri | Geçerlilik (bölüm 8) |
|---|---|---|---|---|
| R1 (`32500-44999`) | 18:29 | `load20261221182828` | **düştü**: 984 kuyruk taşması, 252.485 düşen çerçeve, 984 `ResyncRequired`, 12 fan-out zaman aşımı, canlı yol dışı ilk geliş payı 0,00104 (sınır 0,0001) | **Atıldı**: `vmmem` 18:35:49–18:35:54'te ardışık iki örnekte 1,02 / 1,02. Ayrıca üretecin kendisi kararlı durumun 930–933. saniyesinde (~18:46:36) durdu: zamanlayıcı gecikmesi o saniyelerde 3.443, 2.535 ve 833 ms (p99 0,60 ms); düğümün duraklama dedektörü o anda bir şey yazmadı (en büyük gecikmesi 161 ms, 18:31'deki bir GC'de), üretecin en uzun GC'si 86 ms (rampada); taşmalar 18:46:39'da, üretecin okumadığı bağlantılarda. Nedeni bulunmadı |
| R2 (`20000-32499`) | 18:54 | `load20261221185357` | **düştü**: `calls.outcomeMismatch` 1, `calls.endedByServer` 1 (aşağıda) | **Atıldı**: `vmmem` 19:00:14–19:00:19'da ardışık 1,10 / 1,03 ve 19:00:43–19:00:53'te ardışık üç örnekte 1,01–1,04 |
| R3 (`32500-44999`) | 19:20 | `load20261221191926` | **geçti** | **Atıldı**: `vmmem` 19:28:03'te tek örnekte 3,02 |

Üç denemenin üçü de atıldı; kuralın en çok üç denemesi kullanıldı. **Geçerli koşu yoktur**: bu bölüm 9. satırı bugünün
ağacında ne doğrular ne düşürür. Üç denemenin üretecin kapısı tuttu (zamanlayıcı gecikmesi p99 0,60 / 0,58 / 0,56 ms,
işlemci %38,4 / %38,8 / %38,8, port tükenmesi 0), SQL maskesi sonda `0xFF00`, 15.000 istemcinin hepsi kararlı durum
boyunca bağlı. Sayıları **bozulma altında tuttu** sayılarıdır ve hiçbir karşılaştırmaya girmez; B1/B2/B4 yanlarında yalnız
okunmak içindir.

| Sayı (ms, kararlı pencere) | Sınır | R1 (atıldı) | R2 (atıldı) | R3 (atıldı) | B1 / B2 / B4 (bölüm 9) |
|---|---|---|---|---|---|
| Fan-out send→ack p99 | < 30 | 5,82 | 1,47 | 1,47 | 1,44 / 1,41 / 1,45 |
| Sohbet send→ack p99 | < 30 | 7,66 | 3,31 | 3,25 | 3,23 / 3,23 / 3,27 |
| Fan-out canlı teslim p99 | < 150 | 6,47 | 3,33 | 3,27 | 3,16 / 3,23 / 3,25 |
| Sohbet canlı teslim p99 | – | 8,54 | 3,48 | 3,45 | 3,46 / 3,47 / 3,43 |
| Davetten çalmaya p50 / p95 / p99 / en kötü | – | 3,75 / 4,58 / 14,4 / 4.953 | 3,87 / 4,70 / 8,15 / 41,9 | 3,85 / 4,61 / 6,87 / 77,0 | B1 3,63 / 4,44 / 7,04 / 102,8 |

R1'in p99'ları ve en kötüleri üretecin ~6 sn'lik durmasını taşır (davetten çalmaya en kötü 4.953 ms o anın aramasıdır).

**Arama yükü.** Üçünde de 6.600 arama (kararlı pencerede 5,00/sn), kararlı durumda canlı arama ortalama 98,8 / 99,1 / 99,9;
6.600 oda kuruldu ve silindi (hepsi `ok`), 6.600'er `room_started` ve `room_finished` işlendi, 13.200 kart teslimi; koşu
sonunda LiveKit'te oda, veritabanında çalan ya da süren arama yok; `media_gone` eylemi 0. **R2'nin düşen denetimi:** üretecin
gördüğüne göre yanıtlanması planlanmış bir arama, yükün kapatmasından önce sunucudan `MISSED` sonuçlu bir bitiş aldı
(üretecin sayımı: tamamlanan 5.279, cevapsız 384; plan 5.280 ve 383). Veritabanında o koşunun aramaları planla birebirdir:
5.280 `COMPLETED` (hepsinin `answered_at`'i dolu, yanıt 3,2 sn'den kısa, süre 21,0–23,2 sn), 383 `MISSED` (süre 30,0–33,9 sn);
tamamlanan aramaların 10.560 katılımcı satırının hepsi aynı durumda, hiçbiri cevapsız değil. *Düzeltme, 2026-12-21
(liderin incelemesi, `m5-wsload-call-id`):* yanlış olan ürün değil, üretecin eşlemesiydi: aynı DM'de önceki cevapsız bir
aramanın geç gelen, doğru ve o aramanın kimliğini taşıyan çalma durdurma ipucu sonraki aramaya uygulandı (gerçek istemci
onu arama kimliğinden ayırır); üreteç artık ipucunu yalnız arama kimliği tutunca alır ve ötekini `hintsForAnotherCall`
olarak sayar. Çerçevenin kendisi loglanmadı; hüküm zamanlamaya ve koda dayanır. R1 ve R3'te bu sayı 0'dır; B1–B4'te de 0'dı.

**Duyurucunun sayaçları** (düğümün ömrü, ~24 dk; P70'ten önceki tabloda zil zinciri yapıyordu):

| | R1 | R2 | R3 | B1 (önce) |
|---|---|---|---|---|
| Duyuru geçişi (`announce`, `ok` / `overrun` / `failed`) | 463 / 0 / 0 | 463 / 0 / 0 | 461 / 0 / 0 | – |
| Yeniden duyuru (`reannounced`) | 8.371 | 8.189 | 8.383 | 8.184 (zincirden) |
| Durdu ipucu (`ring_stop_told`) | 4.699 | 4.651 | 4.648 | – |
| Zil geçişi (`ring`) / süre dolumu | 460 / 378 | 460 / 365 | 458 / 378 | 460 / 365 |
| Mutabakat geçişi | 47 | 47 | 47 | 47 |

**Duyurucunun SQL okuması** (çalan satırların sayfası, `IX_calls_ringing`; plan önbelleğinden, kararlı pencerede):

| | R2 | R3 |
|---|---|---|
| Yürütme | dakikada ~20 (3 sn'de bir geçiş, sayfa başına tek okuma) | 20,0/dk |
| Okuma başına satır (çalan katılımcı satırı; en çok) | 19,2 (30) | 19,6 (28) |
| Mantıksal okuma / yürütme | 196 | 164 |
| İşlemci / yürütme | 0,43 ms | 0,92 ms |
| Geçen süre / yürütme (en çok) | 0,43 ms | 0,92 ms (1,53 ms) |
| Pencerede planın yenilenmesi | 10 kez | 8 kez |

Sayfanın planı düğümün ömrü boyunca sık yeniden derlendi (plan kuşağı R2'nin başında 13, R3'ün sonunda 34); yeniden
derlemenin kaybettirdiği aralıklar toplamın dışındadır, değerler kapsanan aralıklarındır (R3'te 18,5 dk). Duyurucunun
dakikalık bedeli bu ölçekte ~3.300–3.900 mantıksal okuma ve ~9–18 ms SQL işlemcisidir. Zil zincirinin süre dolumu okuması
(`ring_deadline <= @due`) R2'de 19,8/dk, okuma başına 2,1 mantıksal okuma ve 0,03 ms.

**SQL'in pencereli toplamı** (15 dk, `sql-window.ps1`; bütün deyimler):

| | Mantıksal okuma / dk | Yürütme / dk | İşlemci s / dk (örnekleyici düşülmüş) |
|---|---|---|---|
| B1 / B2 / B4 (bölüm 9) | 1.429.396 / 1.432.663 / 1.430.049 | 199.082 / 199.813 / 199.243 | 7,32 / 7,29 / 7,42 |
| A1 (aramasız) | 1.370.532 | 192.970 | 6,93 |
| R1 (atıldı; örnekleyici yok) | 1.593.186 | 199.330 | 7,29 |
| R2 (atıldı) | 1.428.107 | 199.045 | 7,81 (7,56) |
| R3 (atıldı) | 1.428.516 | 198.967 | 7,85 (7,61) |

R1'in fazla okuması durmanın ardındaki 984 yeniden eşitlemenin okumasıdır. İşlemci (çekirdek, kararlı): düğüm 5,83 / 6,04 /
5,93 (B1–B4 5,70–5,97), SQL 0,35 / 0,31 / 0,32 (B1–B4 0,275–0,294; R2 ve R3'te örnekleyicinin ~0,004'ü dahil), LiveKit
0,01–0,03, üreteç 3,07–3,11.

**Göstermedikleri (ilk set).** Geçerli bir koşu: 9. satırın bugünün ağacındaki hükmü için sayı vermez. R1'deki üretecin durmasının
nedeni (üretecin kendisi, işletim sistemi ya da ana makinedeki sanal makineler; ayrılmadı). Düğüm tarafında duyurucu
geçişinin süresi (yalnız SQL okumasının süresi ölçüldü). Bölüm 9'un öteki göstermedikleri aynen geçerlidir.

**İkinci deneme seti** (liderin kararı, 3. denemenin sonucu bilinmeden alınmış: ilk setin geçerli koşusu olmadığından başka
bir saatte en çok üç denemelik bir set daha, aynı tarif ve aynı kural; bu set de geçerli koşu vermezse madde "paylaşılan
makinede doğrulanmadı" diye biter). Ağaç `main` `3b28fe83`: ürün kodu `f5d9855c` ile aynı; üreteç tek noktada değişti
(`m5-wsload-call-id`, yukarıdaki R2 düzeltmesi): bir arama koşusu çağrı ipucunu yalnız arama kimliği tutunca alır, aynı
konuşmadaki başka bir aramanın ipucunu yeni özet sayısı `hintsForAnotherCall`'a sayar (ilk beşi iki kimlikle saklanır);
gönderdiği ve ölçtüğü şey değişmedi. Release yapı 0 uyarı 0 hata; makine liderin yeniden ayırmasıyla (20:30Z'den), başka
paket yoktu; sahibin kendi programları ve sahibin laboratuvar sanal makineleri aynı ana makinede çalışıyordu. Salt okunur
SQL örnekleyicisi R2 ve R3'teki gibi koştu. Kural gereği ilk geçerli ve sınırların içindeki koşudan sonra deneme alınmadı.

| Deneme | Başlangıç (UTC) | Rapor | Kendi denetimleri | Geçerlilik (bölüm 8) | Fan-out ack p99 | Sohbet ack p99 | Fan-out canlı p99 | `hintsForAnotherCall` |
|---|---|---|---|---|---|---|---|---|
| **S1** (`20000-32499`) | 20:33 | `load20261221203246` | **geçti** | **Geçerli.** Üretecin kapısı tuttu (zamanlayıcı gecikmesi p99 0,58 ms, en çok 28,8 ms; işlemci %38,9; port tükenmesi 0); SQL maskesi sonda `0xFF00`; kararlı pencerenin 241 örneğinde atılan yok (`vmmem` yalnız tek örneklerde 1,23–1,30) | **1,45 ms** | **3,22 ms** | **3,26 ms** | 0 |

Sınırlar: send→ack p99 < 30 ms, fan-out canlı teslim p99 < 150 ms. **S1, görev dosyasında koşudan önce yazılmış kurala göre bir
doğrulayan koşudur** (yeni bir hüküm seti değildir; hüküm liderindir). Ötekiler: sohbet canlı teslim p99 3,42,
en yavaş alıcı p99 (fan-out) 4,80 ms; kuyruk taşması, düşen çerçeve, `ResyncRequired`, hata, zaman aşımı 0; 15.000 istemci
kararlı durum boyunca bağlı. Arama yükü: 6.600 arama, plan ve sonuç birebir (tamamlanan 5.266, reddedilen 491, iptal 454,
cevapsız 389), kararlı durumda canlı arama 87 / 98,8 / 111; davetten çalmaya p50 3,89, p95 4,59, p99 7,70, en kötü 68,0 ms;
6.600 oda kuruldu ve silindi, 6.600'er webhook, 13.200 kart; `media_gone` 0; sonda oda ve açık arama yok.

**S1'de duyurucu ve SQL.** Sayaçlar (düğümün ömrü): duyuru geçişi 463 `ok`, 0 `overrun`, 0 `failed`; yeniden duyuru 8.295;
durdu ipucu 4.697; zil geçişi 459, süre dolumu 377; mutabakat 47. Duyurucunun sayfa okuması (kararlı pencere, kapsanan 18,5
dk): 20,0/dk, okuma başına 19,5 satır (en çok 32), 157 mantıksal okuma, 0,90 ms işlemci ve geçen süre (en çok 1,29 ms); planı
pencerede 8 kez yenilendi. Süre dolumu okuması 19,8/dk, 2,0 okuma, 0,03 ms. SQL'in pencereli toplamı (15 dk): mantıksal okuma
1.427.916/dk (B1/B2/B4 1.429.396–1.432.663), yürütme 198.955/dk, işlemci 7,95 s/dk, örnekleyici (bu koşuda 0,352 s/dk; plan
önbelleği büyüdükçe pahalanır) düşülünce 7,60 (B1/B2/B4 7,29–7,42). İşlemci (çekirdek, kararlı): düğüm 5,87 (B1–B4
5,70–5,97), SQL 0,333 (örnekleyicinin ~0,006'sı dahil; B1–B4 0,275–0,294), LiveKit 0,03, üreteç 3,11.

### 24.2 Yayımlayan düğüm çalarken ölür (4 d; C4)

**Ne ve nasıl.** Bölüm 14'ün `d1` adımı, aynı araçla ve aynı ölçekte kendi küçük kümesinde (10.050 kullanıcı, 247.351
konuşma, 504.691 üyelik, 500.000 mesaj, kullanıcı başına iki oturum; tohumlama 0,3 dk; kümenin kendi LocalDB örneği; iş
bitince küme, veritabanı ve örnek kaldırıldı): iki `api` düğümü (`yanki.exe`, küme bağlantısı açık), LiveKit ikisinde de
yapılandırılmış, webhook açık. Arayan düğüm 0'da, aranan düğüm 1'de; aranan çalınca 1,5 sn beklenir, düğüm 0
TerminateProcess ile öldürülür; ölümden arananın düğüm 1'deki sonraki çalma ipucuna. Adım düğüm 0'ı geri başlatmadığı için
her deneme ayrı bir `drill` koşusudur. Üç koşu da yabancı süreç kuralıyla temiz (koşu boyunca; en büyük yabancı örnek 0,51).

| Koşu | Rapor | Ölümden sonraki çalmaya | Ölümün iki yanındaki çalma ipuçlarının aralığı | Kalan çalma | Sınır |
|---|---|---|---|---|---|
| DR-1 | `drill20261221194452` | **17,3 ms** | 1,56 sn | 28,4 sn | 10 sn |
| DR-2 | `drill20261221194609` | **24,6 ms** | 1,60 sn | 28,4 sn | 10 sn |
| DR-3 | `drill20261221194726` | **17,4 ms** | 1,38 sn | 28,4 sn | 10 sn |
| **Üçün en kötüsü** | | **24,6 ms** | | | 10 sn |

Önce (bölüm 14, A2, P70'ten önce): 1,53 sn. **Neden bu kadar kısa:** düğüm 1'in sayaçlarında her koşuda bir `link_lost` ve 1–2
duyuru geçişi, 1–2 yeniden duyuru var; düğüm 1 öteki düğümün ölümünü bağlantının kaybı olarak görür ve P70'e eklenen "bağlantı
düşünce geçişi hemen koştur" yolu (bölüm 14 "Sonrası", D7) çalan aramayı kendi SQL okumasıyla hemen yeniden duyurur. Önceki
ölçümde aranan, sonraki zil geçişini bekliyordu.

**Göstermedikleri.** Ölümün bağlantıyı sessizce bıraktığı durum (bu makinede süreç ölünce bağlantı hemen kapanır; kalp
atışıyla fark edilen kayıp ölçülmedi: o durumda aranan düğümün kendi 3 sn'lik geçişini bekler); yük altında ölüm; ikiden çok
düğüm; ayrı makineler.

**Komut.** `yanki-cluster drill --name <küme> --root <küme klasörü> --media <livekit-server.exe> --steps d1` (üç kez); küme
bölüm 14'teki `yanki-cluster up --nodes 2 --users 10050 …` ve `yanki-seed sessions --devices 2` ile.

### 24.3 Push: yazmadan aktarıcıya giden isteğe (10. satır a; F1)

**Ne ve nasıl.** `server/tests/Yanki.IntegrationTests/Push/PushHostTests.cs`'in tek testi
(`The_rule_runs_on_the_api_node_and_follows_the_table_with_the_worker_on_its_own_node`) üç kez, filtreyle (`dotnet test
tests/Yanki.IntegrationTests --filter …PushHostTests.The_rule_runs_on_the_api_node`), Debug yapı. Testin sonundaki ölçü:
çevrimdışı bir kişinin iki tarayıcı aboneliği varken bir DM'ye 50 ms arayla 40 mesaj; her mesajın yazılma anı (kimliğinin
UUIDv7 zamanı) ile sahte push hizmetinin o mesaja ait isteği kaydettiği an arasındaki süre, bir tarayıcının aldıkları
üzerinden (40 değer). Test p95'in 5 sn'nin altında olduğunu doğrular.

**Koşullar.** `api` ve `worker` düğümleri test sürecinin içinde iki ayrı host (aynı veritabanı; kuralı yalnız `api` koşturur),
paylaşılan varsayılan LocalDB örneğinde testin kendi oluşturup sildiği veritabanı, aktarıcının ve tarayıcıların push
hizmetinin yerine süreç içindeki sahte hizmet (`FakePushService`; şifreleme, VAPID imzası ve istek gerçek, ağ yok). Makine
ayrılmıştı (yukarıda); başka yük yoktu. Üç koşu 19:50:51–19:52:14Z, her biri ~26 sn, üçü de geçti.

| Koşu | p50 | p95 | en çok | Sınır (p95) |
|---|---|---|---|---|
| P1 | 1.114 ms | 1.240 ms | 1.240 ms | < 5.000 ms |
| P2 | 1.087 ms | 1.212 ms | 1.214 ms | < 5.000 ms |
| P3 | 1.096 ms | 1.222 ms | 1.224 ms | < 5.000 ms |

**Ne gösterir.** Kuralın kendi gecikmesi: değerin çoğu kuralın yazmadan sonra beklediği yerleşme payıdır
(`PushRuleEngine.SettleMargin`, 1 sn) artı geçiş aralığı (`PushRuleWorker.PassInterval`, 250 ms) ve şifreleme ile isteğin
kurulması. **Ne göstermez.** Gerçek aktarıcı ve DMZ'deki yolu, gerçek push hizmetine giden ağ ve onun kabulü, tarayıcıya
teslim; yük altında kural (40 mesaj tek bir DM'de); ayrı makinelerde `api` ve `worker`; tam SQL Server.

## 25. Düğüm uzun süre yokken süren arama ve sessiz kopuşta işaretin anı (2026-12-25, `m5-call-experiments`, `m5-call-node-away`)

**Ne ve nasıl.** Yankı düğümü süren bir bire bir aramada durdurulur ve aynı veritabanıyla yeniden başlar; LiveKit hiç durmaz.
Medya sinyali düğümün vekilinden geçer, ses ve görüntü geçmez. Ölçen akış `clients/apps/web/e2e/flows/calls-node-away.long.ts`:
sayılar durdurma isteğinden sonraki saniyelerdir, medya saniyede bir okunur (daha kısa duraklama görünmez), "döndü" düğümün
`readyz` 200'ünden sonradır. **Önce**: medya kitaplığının (livekit-client 2.26.3) kendi kuralı, on deneme. **Sonra**: sayfa, düğüm
ona yanıt vermediği sürece sinyali kopuştan sonra 125 sn boyunca dener (`room/reconnect.ts`).

**Koşullar.** Tek geliştirme makinesi, başka işlerle paylaşılıyor (sayılar tanı içindir); loopback; LiveKit 1.14.0; kurulu Edge
başsız, sahte kamera ve mikrofon; bire bir arama, iki sayfa aynı tarayıcı sürecinde; düğüm konsolunda düzenli durduruldu. Kapı
"kapalı": hiçbir şey dinlemez; "503": her istek hemen 503 alır. Gerçek yükseltme, gerçek ağ, grup araması, toplantı, masaüstü
kabuğu ve ekran paylaşımı denenmedi. "Sonra" koşuları `main` alınmış dalda (`fbb81969`), tek bir çalıştırmada.

| Kural | Düğüm yok (sn) | Kapı | Tutan deneme ya da vazgeçme (A / B) | Sinyal döndü (A / B) | Ses ve görüntü durdu |
|---|---|---|---|---|---|
| önce | 31,1 | kapalı | 9. / 9. | +2,2 / +1,5 | hiç |
| önce | 31,2 | kapalı | 9. / 8. | +6,9 / 0,0 | hiç |
| önce | 31,1 | 503 | 8. / 9. | +1,2 / +0,4 | hiç |
| önce | 60,9 | kapalı | 37,2'de / 40,9'da vazgeçti | +14,6 / +21,1 (yeni oturum) | 37–83 |
| önce | 60,7 | 503 | 42,0'de / 52,0'de vazgeçti | +19,1 / +22,6 (yeni oturum) | 42–84 |
| önce | 60,8 | kapalı; A'nın mikrofonu, B'nin kamerası kapalı | 44,5'te / 44,1'de vazgeçti | +15,5 / +6,1 (yeni oturum) | 44–77 |
| önce | 121,1 | kapalı | 50,7'de / 34,4'te vazgeçti | +12,9 / +13,7 (yeni oturum) | 34–136 |
| önce | 121,1 | kapalı | 50,9'da / 50,0'de vazgeçti | +15,3 / +16,2 (yeni oturum) | 49–138 |
| önce | 120,8 | 503 | 41,4'te / 52,4'te vazgeçti | +21,7 / +7,3 (yeni oturum) | 41–143 |
| önce | 300,9 | kapalı | 39,6'da / 49,7'de vazgeçti | +4,1 / +2,3 (yeni oturum) | 39–306 |
| **sonra** | 30,7 | kapalı | 9. / 9. | +3,9 / +3,9 | hiç |
| **sonra** | 30,9 | 503 | 8. / 9. | +0,6 / +6,1 | hiç |
| **sonra** | 60,9 | kapalı | 13. / 12. | +4,5 / +3,8 | hiç |
| **sonra** | 60,8 | 503 | 14. / 12. | +0,7 / +0,5 | hiç |
| **sonra** | 60,7 | kapalı; A'nın mikrofonu, B'nin kamerası kapalı | 14. / 15. | +2,7 / +4,9 | hiç (kapalı aygıtlar kapalı kaldı) |
| **sonra** | 120,7 | kapalı | 20. / 23. | +7,3 / +9,8 | hiç |
| **sonra** | 121,0 | 503 | 22. / 21. | +1,0 / +3,2 | hiç |
| **sonra** | 300,8 | kapalı | 130,8'de / 125,9'da vazgeçti | +9,7 / +24,3 (yeni oturum) | 125–325 |

Vazgeçmeyen her sayfa aynı medya oturumunu bir kez sürdürdü. Sunucu yanıt verdiği her an aramayı sürüyor, iki koltuğu oturuyor
gösterdi; hiçbir sayfa yenilenmedi, kimse bir şeye basmadı. Vazgeçilen koşularda önce dönen sayfa, öteki dönene kadar "bağlantısı
koptu" cümlesini gösterdi: önce 1–14 sn, sonraki 300 sn'lik koşuda 15 sn (kodun sınırı yaklaşık 36 sn: sayfa sunucuya en çok
30 sn ± %20 arayla sorar). Değişikliğin ilk biçimi 120 sn'de bitiyordu; onunla alınan on koşu (29–121 sn dokuz, 299 sn bir)
aynı sonucu verdi (299 sn'de vazgeçme 125,5 ve 127,4 sn, dönüş +30,1 ve +14,2). Bitiş 125'e çekildi, çünkü benzetimde 120,65 sn'lik
yoklukta sayfaların yüzde dokuzu son denemesini yapmış oluyordu.

**Kural.** Kitaplık kurala hatayı değil yalnız deneme sayısını ve geçen süreyi verir; kural bu yüzden sayfanın düğüme kendi
bağlantısına bakar.

| Deneme | Önündeki bekleme | Kopuştan beri (ortalama; başarısız deneme süre almazsa) |
|---|---|---|
| 1 | 0–0,5 sn | 0,25 sn |
| 2–5 | 0,3 / 1,2 / 2,7 / 4,8 sn, ±%50 | 9,25 sn |
| 6–10 | 7 sn ±%50 | 44 sn |
| 11 ve sonrası, yalnız düğüm sayfaya yanıt vermiyorken | 7 sn ±%50 | 125 sn'ye kadar |

Ürünün kural dosyasıyla 300.000 kopuşun benzetimi: 125 sn'ye kadar süren yoklukta hiçbir sayfanın denemesi bitmez, 126 sn'de
%14,3'ününki biter; düğüm hiç dönmezse sayfa 125,0–135,5 sn'de vazgeçer (ortanca 128,5). Kitaplığın kendi on denemesi 22–66 sn sürer
(ortalama 44); 36 sn'lik olağan bir yükseltme penceresinde sayfaların %4,3'ünün, bire bir aramaların %8,5'inin denemesi biterdi.

**Medya sunucusu ölü, düğüm ayakta (değişmedi).** Düğüm sayfaya yanıt verdiği için on denemeden sonra biter ve sayfa aramanın yerini
yeniden sorar. LiveKit 130 sn kapalı, birer koşu: önce 86,7 / 92,6 sn'de, sonra (kuralın 120 sn'lik ilk biçimiyle; bu dal ikisinde
aynıdır) 78,1 / 84,8 sn'de vazgeçti. 44 sn'nin üstü, denemenin kendisidir: düğümün kapalı loopback kapısına bağlanması bu makinede
~2 sn sürer ve deneme başına iki istek gider (`docs/spike-media.md` §6 f'nin ~86 sn'si).

**Adıyla kabul edilen kalıntı.** Düğüm döndüğünde medya sunucusu hâlâ ölüyse ya da ikisi birlikte dönüyorsa, on denemesini geçmiş bir
sayfa kendi bağlantısı açıldıktan sonra en çok iki deneme daha yapar (kuralın bitişinden sonra yenisini planlamaz), ancak sonra
aramayı yeniden sorar. İkisi birlikte ~61–63 sn yok, üçer koşu, altışar sayfa: ikisi de hazır olduktan sonra görüntünün dönmesi önce
9,3–14,6 sn, sonra (120 sn'lik ilk biçimle) 10,3–17,2 sn. Düğümün dönüp medya sunucusunun ölü kaldığı durum koşulmadı.

**Sessiz kopuş (akış D10).** Bir kişinin ağı sessizce kesilir; süreler kesintiden sayılır. Kalan kişinin sayfasında işaretin "koptu"
olması yirmi altı kesintide **10,1–13,2 sn**, cümlenin gelmesi **20,7–22,0 sn**. İşaretin anını medya sunucusu belirler (kaliteyi 5 sn'de bir
gönderir); kesintiyi bu döngüye göre 0–4 sn kaydıran beş koşuda 10,2 / 10,2 / 13,0 / 13,2 / 12,3 sn. "Bağlantı zayıf" hiç gelmedi:
değer "iyi"den doğrudan "koptu"ya geçti. Kopan kişi dönmezse kalan kişi aramanın bittiğini 77,1–84,3 sn'de gördü. Değişiklik bu anları
oynatmaz; işaretin yanına yalnız sözlerini ("bağlantı koptu") yazar.

## 26. 3. satırın düşüşlerinin nedeni: oturum kilidi (2026-12-25, `m5-rig-device-evidence`)

Bölüm 5'in iki düşen koşusunda (`shellans1`, `shellans3`) arayanın kamerası başlamamış, neden bulunamamıştı (P63 a, P64 b,
P74). Neden bu makinenin Windows oturumunun kilitlenmesidir: **oturum kilitlenirken açık olan bir tarayıcı, kilitten sonra
yeni kamera başlatmaz** (Chromium'un kendi kuralı; hata `NotReadableError: Could not start video source`, birkaç milisaniyede;
mikrofon açılmaya devam eder; kilit sürerken başlatılan tarayıcı etkilenmez).

| Olay | Kilit (UTC) | Düşüş (UTC) | Arada |
|---|---|---|---|
| `shellans1`, 2026-12-20 | 16:32:51 | 16:33:36 (kamera için 30 sn bekledikten sonra) | 45 sn |
| `shellans3`, 2026-12-20 | 20:21:49 | 20:22:28 (aynı bekleyişten sonra) | 39 sn |
| Liderin tam denetimi, 2026-12-25 (C1 akışı) | 03:44:42 | 03:45:35 (sayfanın kendi hata bildirimi) | 53 sn |

`shellans2` ve `shellans4` boyunca kilit durumu hiç değişmedi (oturum baştan sona kilitliydi; tarayıcılar kilit sırasında
başlamıştı). Kilit ve açılma saatleri Windows'un oturum bildirimlerinden okundu (yalnız okuma). O iki koşuda tarayıcının
hata adı kaydedilmemişti: hüküm eşleşen saatlere dayanır.

**Deneme** (`e2e/flows/device-pairs.long.ts`; sahte kamera, başsız Edge 159, 4–6 şerit, paylaşılan makine; koşul başına
2.013 çift, başlangıç farkı 0–300 ms):

| Koşul | Tek tarayıcı süreci | İki ayrı süreç |
|---|---|---|
| İki sayfa kamerayı birlikte açar | 0 ret | 0 |
| Aynısı, 20 ms içinde (gerçekten örtüşen 745 / 812 çift) | 0 | 0 |
| Aynısı, çift başına yeni tarayıcı (örtüşen 1.976 / 2.013) | 0 | 0 |
| Öteki sayfanın arama penceresi yüklenirken kamera | 0 | 0 |
| Öteki kendi kamerasını durdururken kamera (20 ms içinde de) | 0 | 0 |
| 600 gerçek arama, öteki pencere yüklenirken | 0 | koşmadı |
| Kendi kamerasını durdurduktan 5 sn sonra yeniden açma | 1.116 ret | koşmadı |

Son satırın 1.116 reddi beş saniyeyle ilgili değildir: altı tarayıcının hepsi yalnız 06:17:33–06:25:37 ve 06:39:36–06:39:52
(UTC) arasında reddetti; oturum 06:17:32'de ve 06:39:35'te kilitlenmiş, 06:25:35'te ve 06:39:50'de açılmıştı. Karşı deney:
iki Edge'den kilit bildirimi gönderileni 20 kameranın 20'sini reddetti (mikrofonu açıldı) ve açılma bildirimiyle düzeldi;
öteki hiç reddetmedi; bir kez yinelendi, aynı sonuç. Sahibin oturumuna dokunulmadı.

**Kural (bölüm 8'in koşullarına ek):** bir medya ölçümü ya da akışı boyunca oturum ya açık kalır ya da tarayıcı başlamadan
önce kilitlenmiştir; koşu sırasındaki kilit saatleri kayda yazılır; kilit anına denk gelen bir akış yinelenir, tanılanmaz.
Düşen her akış artık sayfalarının aygıt çağrılarını ve tarayıcının hata adını yazar (`e2e/rig/device-record.ts`).

**Ayrı bir makine olayı.** Oturum kilitli kaldıkça (2026-12-25: 07:09–07:33, 09:19'dan sonra) Edge'in video yakalama süreci
kamera açıldıktan yaklaşık bir saniye sonra ekran sürücüsünde çöktü; boş bir sayfada da, bütün kameralar "kendiliğinden
bitti". Her açılmada geçti. Boş sayfada `--disable-gpu` ile kamera kilit boyunca yaşadı. Akışların tarayıcıları bu yüzden
ekran kartsız koşar (`m5-rig-locked-session`); ölçüm sürücüleri eskisi gibi koşar ve yukarıdaki kurala bağlıdır.
