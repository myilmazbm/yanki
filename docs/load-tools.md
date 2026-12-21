# Yük ve ölçüm araçları: ölçü tanımları (taslak)

Durum: taslak (`m2-contracts-protocol`). Bu bölüm `docs/m2-plan.md` §1.3'teki her sayının **neyle, hangi saatle, nereden
nereye** ölçüldüğünü tanımlar; araçların kendisi (`yanki-wsload` v1, `Yanki.Seed`, kaos sürücüsü, `chat-probe`) ve kullanım
kılavuzu `m2-loadtools` ve `m2-e2e` tarafından bu belgeye eklenir. Koşu koşulları ve kayıt kuralları `docs/m2-plan.md` §6'dadır;
sayılar `docs/m2-measurements.md`'ye yazılır. Tanımlar burada bir kez yazılır; araç ve rapor onları değiştirmez, ancak lider değiştirir.
`yanki-wsload` v1, `Yanki.Seed` ve kayıp denetimi bölümleri belgenin sonundadır (`m2-loadtools`).

## Ortak kurallar

- **Saat.** Süreler aynı host'un monoton yüksek çözünürlüklü saatiyle ölçülür (`Stopwatch.GetTimestamp`, Windows'ta QPC; aynı
  makinedeki süreçler arasında karşılaştırılabilir). Duvar saati (UTC) yalnız SQL'deki zamanlarla (`created_at`,
  `cluster_nodes.heartbeat_at`) eşleştirme gereken yerde kullanılır; her olay iki saatte de damgalanır.
- **Amaçlanan an.** Üreteç açık döngüdür: her gönderimin ve isteğin planlanmış bir anı (`t_intended`) vardır ve süreler oradan
  başlar, gerçek gönderim anından değil (koordineli ihmal yok). Gönderilen mesaj `t_intended`'ı ve koşu kimliğini taşır:
  `metadata = {"wsload":{"run":"<koşu>","t":"<QPC tick>","n":<sıra>}}` (gövdede değil; `maxMetadataBytes` içinde).
- **Histogram.** Her süre bir histogramda toplanır (en az 3 anlamlı basamak, 1 µs – 60 sn); p50, p99, p99,9 ve en büyük değer
  raporlanır. Isınma dışarıda kalır.
- **Isınma ve kararlı durum.** Isınma: ilk bağlantıdan, hedef bağlantı sayısına ulaşılıp hedef trafik hızının başladığı andan
  sonraki 2 dakikaya kadar. Kararlı durum bunu izleyen penceredir; bütün sayılar bu pencereden. Süresi maddeye göredir (lider
  kararı 3, 2026-11-30): madde 3 ve 4'te (WebSocket yükü) en az 20 dk; madde 5'te veri sürücüsünün kuralı geçerlidir ("§1.3
  madde 5": geçmiş ve dalga hızı en az 5 dk, periyodik hız en az 10 dk).
- **Geçerlilik.** Bir koşu yalnız şunların hepsi sağlanırsa geçerlidir; değilse sayı kaydedilmez, "geçersiz" ve nedeni yazılır:
  üreteç doymamış (aşağıda; kaosta yerine üretecin duruşu, "§1.3 madde 4"), port tükenmesi hatası 0, ulaşılan hız hedefin ±%1'i
  içinde, kararlı durum maddenin süresinden kısa değil (yukarıda).
- **Geçerlilik ile başarısızlık nasıl ayrılır** (lider kararı 1, `docs/m2-plan.md` §4, "İkinci adımın sonucu ve lider kararları
  (üçüncü blok)"). Önce ölçümün kendi koşulları yargılanır: ulaşılan hız, üretecin doygunluğu ya da duruşu, port tükenmesi, aracın
  kusuru. Biri tutmuyorsa koşu **geçersizdir**. Tutuyorsa koşu geçerlidir, ve ürünün davranışına ait bir koşulun aşılması (kararın
  saydıkları: canlı yol dışı pay, kuyruk taşması, `ResyncRequired`) koşuyu **başarısız** yapar, geçersiz değil. §1.3 madde 3'ün "koşu
  ancak şunlarla geçerlidir" listesi böyle okunur: ürünün neden olduğu bir aşımı geçersiz sayıp koşuyu tekrarlamak kusuru tekrar
  sayısıyla gizlerdi. Dördüncü bloğun iki kararı (`docs/m2-plan.md` §4, "Üçüncü adımın sonucu ve lider kararları") listeyi tamamlar:
  - **`RATE_LIMITED` ürün koşuludur** (karar 4). WS `RATE_LIMITED` ve HTTP 429 iki araçta da geçerli koşuyu **başarısız** yapar:
    `yanki-wsload`'da (madde 3 ve 5) başarısız denetimdir (`rateLimited`; `rev` patlamasının evresindekiler sayılır, yargılanmaz:
    `rateLimited.outsideBurst`, "Patlama evresindeki `RATE_LIMITED`"); kaosta öldürme ve yuvaya dönüş aralıklarının dışındaki WS
    `RATE_LIMITED`, her HTTP 429 ve zamanı yerleştirilemeyen her yanıt başarısızlıktır, aralıkların içindekiler aralık başına sayılır
    ve yargılanmaz ("Aralık içindeki `RATE_LIMITED`"). Nedeni üretecin kusuru olarak gösterilirse koşuyu lider sonradan geçersiz
    sayar (aracın kusuru geçersizlik nedenidir).
  - **Başlayamayan istemci nedene göre yargılanır** (karar 3). Sunucunun hata yanıtı (ilk `/sync`'in hata durumu; `UNAUTHENTICATED`
    dışındaki `Hello` hata çerçevesi) ve istemcinin 30 sn'si içinde yanıtlanmayan `Hello` ya da ilk `/sync` **başarısızlıktır**;
    bağlanamama, taşıma hatası, yanıttan önce kapanan soket ve kimlik doğrulama **geçersizliktir** (kaosta "İlk `/sync` ve denetimin
    kapsamı"). `yanki-wsload`'da sunucunun hata yanıtıyla biten bir istek başarısız denetimdir (`http.errors`, gönderim hataları).
  Üretecin doygunluğu ya da duruşu her zaman önce yargılanır.
- **Üreteç doygunluğu.** Zamanlayıcı gecikmesi = gerçek gönderim anı − `t_intended`. p99'u 5 ms'yi aşarsa ya da üreteç süreci
  işlemcisinin ortalaması kendisine ayrılan çekirdeklerin %80'ini aşarsa üreteç doymuştur. Bu kural madde 3 ve 5'indir (orada
  yargılanan sayılar milisaniyedir); madde 4'te doygunluk raporlanır, yargılanmaz, yargılanan üretecin duruşudur (lider kararı 2,
  2026-11-30; "§1.3 madde 4").
- **Belirteçler** (T12): ortam değişkenindeki koşu sırrı ile kullanıcı sırasından türetilir; hiçbir dosyaya, loga ya da rapora
  yazılmaz. Raporlar host, etki alanı, kullanıcı ya da adres adı taşımaz.

## Teslim yolu

Her teslim yoluna göre sayılır. Yol, istemcinin gördüğünden belirlenir: olay çerçevesindeki isteğe bağlı `path` alanı
(`DeliveryPath`) canlı yolda yoktur, diğer yollarda yolu adlandırır (`docs/protocol.md` "Abonelik ve teslim").

| Yol | Nasıl tanınır |
|---|---|
| canlı | `MessageAppended`/`MessageChanged`, `path` yok, oynatma penceresi dışında |
| sıralayıcı doldurma | `path = DELIVERY_PATH_GAP_FILL` |
| yakalama | `path = DELIVERY_PATH_CATCH_UP` |
| oynatma | `path = DELIVERY_PATH_REPLAY` |
| yeniden yayın | `path = DELIVERY_PATH_REBROADCAST` |
| HTTP doldurma | geçmiş (`afterSeq`) ya da değişiklik sayfasından gelen ve daha önce başka yoldan gelmemiş `(conversationId, seq)` |

Aynı `(conversationId, seq)` birden çok yoldan gelirse **ilk** geliş sayılır; sonrakiler "tekrar" olarak ayrıca sayılır.

## §1.3 madde 3: yük (tek düğüm)

| Sayı | Ölçen | Başlangıç | Bitiş | Not |
|---|---|---|---|---|
| Bağlantı sayısı (15k) | üreteç | — | — | `Welcome` almış ve kapanmamış bağlantılar, saniyede bir örneklenir; kararlı durumdaki **en küçük** değer raporlanır |
| Fan-out p99 (< 150 ms) | alıcı üreteç | gönderenin `t_intended`'ı (metadata'dan) | alıcıda çerçevenin JSON çözümlemesinin bittiği an | iki dağılım: bütün teslimler; mesaj başına en yavaş alıcının süresi. Yalnız canlı yol; başka yol ayrı raporlanır |
| send→ack p99 (< 30 ms) | gönderen üreteç | `t_intended` | eşleşen `Ack`'in çözümlemesinin bittiği an | `RATE_LIMITED` ve hata yanıtları ayrı sayılır, süreye girmez |
| 0 `ResyncRequired` | üreteç | — | — | her tür (`full` ve konuşma kapsamlı) sayılır |
| 0 kuyruk taşması | sunucu | — | — | `yanki.realtime.frames{direction="dropped"}` ve taşma sayacı; koşu sonunda süreç içi dinleyiciyle rapora dökülür (§6) |
| 0 `RATE_LIMITED` | üreteç | — | — | WS `Error{RATE_LIMITED}` ve HTTP 429 |
| Ulaşılan hız (±%1) | üreteç | kararlı durum başı | kararlı durum sonu | `Ack` almış gönderim sayısı / pencere süresi; hedef 1k üyeli kanala 200 msg/s + arka plan sohbet hızı ayrı ayrı |
| Canlı yol dışı ilk geliş (≤ %0,01) | üreteç | kararlı durum başı | kararlı durum sonu | amaçlanan gönderim anı kararlı pencerede olan mesajların alıcı başına ilk gelişleri; canlı yol (oynatma penceresinde canlı gelen dahil) dışından gelenlerin payı on binde biri aşarsa koşu başarısızdır (`delivery.steadyOffLiveShare`). Yalnız dalgasız ve `--allow-resync`'siz (kaossuz) koşuda denetlenir: gecikme yalnız canlı yoldan ölçüldüğü için kayıplı bir canlı yol başka türlü iyi bir p99 ile geçerdi |

## §1.3 madde 4: kaos (süreç öldürme)

- **`t_kill`**: kaos sürücüsünün `TerminateProcess` çağrısından hemen önce aldığı zaman damgası (QPC ve UTC). Sürücü, sürecin
  gerçekten çıktığı anı da kaydeder.
- **Etkilenen istemci**: `t_kill` anında öldürülen düğüme bağlı olan her istemci (üreteç bağlantıları ve kanaryalar).
- **Öldürme penceresi**: `[t_kill, t_recovered]`. `t_recovered` = öldürülen süreç yeniden başlamış, `cluster_nodes`'ta canlı,
  mesh bağlantıları kurulmuş **ve** aşağıdaki üç ölçüt sağlanmış. Sonraki öldürme `t_recovered`'dan sonradır.

| Sayı | Ölçen | Başlangıç | Bitiş |
|---|---|---|---|
| Yeniden bağlanma (≤ 5 sn, her etkilenen istemci) | istemci (üreteç, kanarya) | `t_kill` | `Welcome` alındı; Hello `since`/`sinceRev` taşıdıysa `ReplayComplete` de alındı |
| `/sync` uzlaşması (≤ 15 sn, ayrı raporlanır) | istemci | `t_kill` | yeniden bağlanmadan sonraki ilk `/sync` yanıtının son baytı |
| 10 sn teslim | koşu sonu denetimi | — | — |

**10 sn teslim** tanımı: SQL'den koşu durulduktan sonra okunan her mesaj için, `created_at ≤ t_kill` (UTC) olanlar —
ölen düğümün son saniyesinde commit ettikleri dahil — her alıcıya `t_kill + 10 sn`'den önce **bir yoldan** ulaşmış olmalıdır;
`created_at > t_kill` olanlar her alıcıya kendi `created_at`'inden 10 sn içinde. Alıcı = mesajın `seq`'i için görünürlüğü olan
üyeler (K7), konuşmaya o anda üye olanlar. Rapor, ölen düğümün son saniyede commit ettiği mesajların hangi yoldan ulaştığını
ayrıca gösterir.

**10 sn sınırının kapsamı**: sınır (a) hayatta kalan düğümlere bağlı alıcıları, bütün konuşmalarında, ve (b) yeniden bağlanan
istemcileri yalnız yeniden bağlandıkları Hello'nun resume kümesindeki (`since ∪ sinceRev`) konuşmalarda kapsar. Yeniden bağlanan
istemcinin resume kümesi dışındaki konuşmaları 10 sn sınırına değil, yeniden bağlanmadan sonraki `/sync` uzlaşmasının sınırına
(≤ 15 sn, yukarıdaki tablo) tabidir; bu konuşmaların teslimi ayrı raporlanır. 15 sn sınırı `/sync` **yanıtınındır**: küme dışındaki
konuşmaların mesajlarını istemci `/sync`'ten öğrendikten sonra kendisi çeker (gerçek istemci, konuşma açılınca) ve protokol bu
doldurmalar için süre vermez. Araçta bu doldurmalar `t_recovered`'dan önce biter (`t_recovered` kurtaran istemci kalmamasını bekler;
bitmezse öldürme `--recover-timeout` ile kalır); muaf ilk gelişlerin en geçi öldürme başına raporlanır, ölçüt değildir.

**Yuvaya dönüş** (lider kararı, `docs/m2-plan.md` §4 "Araçlar parçasından çıkan lider kararları" 1): üründe yeniden başlayan düğüme
istemcileri geri taşıyan bir düzen yoktur; kaos sürücüsü bunu yük dengeleyicinin yerine kendisi yapar. `t_recovered`'dan sonra ilk
ucunda olmayan her istemci bağlantısını düzgün kapatır ve resume ile ilk ucuna yeniden bağlanır; kapanışlar bir süreye yayılır.
Yuvaya dönüş aralığı = istek anından, hiçbir istemcinin yuvaya dönmekte, yeniden bağlanmakta ya da kurtarmakta olmadığı ana kadar;
sonraki öldürme ondan sonradır. Yuvaya dönen istemci 10 sn kuralında yeniden bağlanan istemci gibi sayılır (resume kümesi; küme
dışı konuşmalar `/sync` ve doldurmalar bitene kadar muaf). Öldürme anında çalışan her düğüm üretecin istemcilerinin `istemci / n`'inin
%80–%120'sini taşımıyorsa o öldürme **sayılmaz** (kanaryaların yerleşim şartı ayrıca geçerlidir).

**Pencere dışı canlılık**: öldürme pencereleri ve yuvaya dönüş aralıkları dışında hayatta kalan düğümler arasındaki teslimler canlı
yoldandır. Bu aralıklarda koşu şu durumlardan biri olursa başarısızdır: yakalama (`CATCH_UP`) sayısı sıfırdan büyük; HTTP doldurma sayısı sıfırdan büyük;
düğümün SQL'den boşluk doldurması (`GAP_FILL`, T2) bu aralıklardaki teslimlerin on binde birini (%0,01) aşıyor. Oran, aynı
aralıklardaki `GAP_FILL` teslimlerinin bütün teslimlere (her yol, ilk gelişler) bölümüdür.

**Kayıp ölçütü** (§1.3): SQL'deki `(conversation_id, seq, id)` kümesi, her alıcının üyesi olduğu konuşmalar için alıcının
durumuyla `id` üzerinden karşılaştırılır. Kayıp ölçütündeki "çift", alıcı durumunda aynı `seq`'te ikinci bir `id`'dir (durum
`(konuşma, seq)` ile tekildir); eksik, kimlik uyuşmazlığı ve hayalet 0 olmalıdır. Ölçüt öldürme ve yuvaya dönüş aralıklarında da
geçerlidir.

**Tel çiftleri** (`serverDuplicates`, her yol): sunucunun aynı `seq`'i telde iki kez yollaması protokolde serbesttir (T2) ve
öldürmeden sonra beklenir (yeniden bağlanma dalgasında sınırı üretecin bilmediği bir tekrar: `ResyncRequired`'la açılmış bir
konuşmanın ya da `ReplayComplete`'i uygulanmadan biten bir bağlantının gecikmiş canlı ya da boşluk doldurma kopyası; sınırın altındaki
izinli tekrar artık burada değildir). Kaosta tel çiftleri her öldürme ve her yuvaya dönüş aralığında sayılır ve raporlanır, ölçüt
değildir; bu aralıkların dışında madde 3'teki gibi 0 olmalıdır, değilse koşu kalır. M5'ten (P34) beri tel çiftleri protokolün izin
verdiği "sınırın altında bir kez daha" tekrarını içermez (aşağıda "Teslim sayımı"); onun zaman çizelgesi olaylar dosyasında ayrıdır
(`replayBoundRepeats`). Kaos değerlendirmesi bugün yalnız `wireDuplicates` zaman çizelgesini okur: izinli tekrar kaos raporunda
görünmez, yalnız `wsload`'un kendi raporunda ve olaylar dosyasındadır. Bu yüzden M2'nin aralık içi sayıları bugünküyle doğrudan
karşılaştırılmaz.

**Üretecin duruşu** (lider kararı 2, 2026-11-30; metni `docs/m2-plan.md` §4). Madde 4'ün yargılanan sayıları saniyedir (5, 15, 10
sn); yavaş bir üreteç onları yalnız kötüleştirir ve sunulan yükü hız kuralı korur. Bu yüzden kaosta üretecin doygunluğu
(zamanlayıcı gecikmesi p99 > 5 ms, işlemci > %80) yargılanmaz, üretecin duruşu yargılanır. Kararın kuralı:

- (a) Gecikmenin p99'u ve 5 ms üstündeki payı raporlanır; karar değildir.
- (b) Öldürme ve yuvaya dönüş aralıklarının dışında üretecin kendisi durmuşsa (bir saniyenin en büyük zamanlayıcı gecikmesi
  ≥ 1 sn) koşu **geçersizdir**.
- (c) Bir aralığın içinde aşılan sınır **başarısızlıktır**; o aralıkta üretecin en büyük gecikmesi aşımın kendisi kadar ya da daha
  büyükse **geçersizliktir**.

Kural geçersizi geçere çevirmek için değil, "karar verilemedi"yi karara çevirmek içindir.

**Kuralın uygulaması** (lider kararı 4, `docs/m2-plan.md` §4, "`m2-stab` ilk adımının sonucu ve lider kararları"; araç bunları
uygularken seçmişti, karar onları kural yaptı):

- Her istemci süreci (üreteç ve kanaryalar) kendi gecikmesiyle yargılanır; (b)'deki "saniye" kararlı durum başından sayılan tam
  saniyedir (100 ms'lik dilimleriyle) ve hiçbir aralığa dokunmayan saniyeler bakılır. (a)'nın raporu aralıklara dokunan ve dokunmayan
  dilimlere bölünür, işlemci ve en büyük gecikmeyle birlikte.
- (c)'nin sınırları yeniden bağlanma 5 sn ve `/sync` 15 sn'dir (öldürme ve yuvaya dönüş aralıkları); "aşımın kendisi" ölçülen en
  büyük değer − sınırdır ve aşımı ölçen sürecin o aralıktaki en büyük gecikmesiyle karşılaştırılır.
- Büyüklüğü olmayan sayımlar gecikme ne olursa olsun başarısızlıktır: süresi içinde gelmeyen `Welcome`, oynatma sonu
  (`ReplayComplete`) ya da `/sync`, başarısız kurtarma `/sync`'i ve 10 sn kuralına göre geç teslim. Aralık başına en büyük gecikme
  raporda durur; böyle bir koşuyu lider okur.
- Dilim başına en büyük gecikme olay dosyasındadır (`schedulerLag.maxUs`). Bu alanı taşımayan eski bir olay dosyasında süreç
  raporunun kararlı durum en büyüğü (`generator.schedulerLagMs.max`, bütün saniyelerin üst sınırı) kullanılır: o değer karşılaştırılan
  sayının (1 sn ya da aşım) altındaysa kural sağlanmıştır, değilse karar verilemez ve koşu geçersizdir.
- Duruş algılayıcının eşiği 100 ms'dir ve izleyici yalnız ölçü aleti dökümü açıkken çalışır (`docs/realtime.md` "Ölçü aleti
  dökümü").

**Aralık içindeki `RATE_LIMITED`** (lider kararı 3, aynı blok; aralık dışı için dördüncü blok kararı 4; kural `RateLimitRule`).
Öldürme ve yuvaya dönüş aralıkları hız kuralının zaten dışındadır; orada yargılananlar yeniden bağlanma, `/sync`, 10 sn kuralı ve
kayıptır. Bu yüzden kaosta:

- Bir öldürme aralığındaki WS `RATE_LIMITED` (her istemcinin; öldürme her düğüme dokunur) ve bir yuvaya dönüş aralığındaki WS
  `RATE_LIMITED` (yalnız o aralığın taşıdığı istemcilerin, öteki yuvaya dönüş kurallarındaki kapsamla) aralık başına sayılır ve
  raporlanır (`inInterval.rateLimitedSends`), yargılanmaz. Bir gönderim, başarısız gönderimlerle aynı kuralla bir aralığa düşer
  (aşağıda, "Üretecin denetimleri").
- Aralıkların dışındaki WS `RATE_LIMITED` geçerli koşuyu **başarısız** yapar (`outsideIntervals.rateLimitedSends`; dördüncü blok
  kararı 4: `RATE_LIMITED` ürün koşuludur, ikinci blok kararı 3'ün "aralık dışı geçersizdir" sözü kalktı).
- Zamanı yerleştirilemeyen `RATE_LIMITED` aralık içinde gösterilemez ve aralık dışındaki gibi **başarısızlıktır**: olay dosyasının
  bir gönderime eşleyemediği WS yanıtları (`generatorChecks.<süreç>.wsRateLimited` − `wsRateLimitedPlaced`), her HTTP 429 (olay
  dosyası doldurmaların zamanını taşımaz; `httpRateLimited`; karar 4 HTTP 429'u ayrıca adlandırır) ve yolcuların `RATE_LIMITED`'i
  (yolcu raporu zaman taşımaz). Kural koşuyu hiçbir zaman geçersiz yapmaz.

## §1.3 madde 5: veri

| Sayı | Ölçen | Başlangıç | Bitiş | Not |
|---|---|---|---|---|
| Geçmiş p99 (< 50 ms) | HTTP üreteci (açık döngü 500 istek/sn) | `t_intended` | yanıt gövdesinin son baytı | imleçsiz son sayfa ve `beforeSeq` sayfaları; soğuk ve sıcak önbellek ayrı; soğukta istek başına fiziksel okuma |
| `/sync` p99 (< 100 ms) | HTTP üreteci | `t_intended` | yanıt gövdesinin son baytı | iki hız: periyodik uzlaşma (bağlantı sayısı / 10 dk) ve madde 4'ün yeniden bağlanma dalgası (etkilenen istemci / 8 sn jitter penceresi); üyelik sayısı en yüksek onda birlik kullanıcı dilimi ayrıca |

**Kararlı durum** (lider kararı 3, 2026-11-30): 20 dk kuralı madde 3 ve 4'ündür; madde 5'in ölçütünde süre yoktur. Madde 5'te
geçmiş (sıcak ve soğuk) ve dalga hızı en az 5 dk (500/sn'de 150.000, 625/sn'de 187.500 istek), periyodik hız en az 10 dk
(25/sn'de 15.000 istek) koşar: soğuk koşu uzadıkça soğuk kalmaz, dalga hızı gerçekte saniyeler süren bir olayın hızıdır. Sürücü
bunu `--min-steady` = süre ile uygular (`data`, aşağıda).

**Sıcak ve soğuk geçmiş iki ayrı sınırdır** (lider kararı 4, 2026-11-30). İki evre konuşmayı farklı seçer (sıcakta rastgele
istemcinin `/sync` listesinden rastgele bir konuşma, soğukta `--http-distinct` ile sırayla gezilen ayrı liste); ikisi de ayrı
ayrı p99 < 50 ms olmalıdır ve birbirinin önbellek karşılaştırması değildir.

**Soğuk önbellek** = koşudan önce `CHECKPOINT` + temiz arabellek, her istek ayrı bir konuşmaya (§6). Paylaşılan sunucuda adım
veritabanı kapsamlıdır: yük veritabanı çevrimdışı ve yeniden çevrimiçi yapılır, yalnız onun sayfaları arabellekten düşer
(`DBCC DROPCLEANBUFFERS` örnekteki bütün veritabanlarını boşalttığı için yalnız adanmış sunucuda kullanılır; lider kararı 8).
Koşudan önce veritabanının arabellekteki sayfa sayısı okunur ve kayda yazılır. Veri boyutu, dağılımı, sayfa doluluğu ve indeks derinliği her koşuyla kaydedilir.

## Kayıt

Her sayı `docs/m2-measurements.md`'de §6'nın koşullarıyla durur: makine sınıfı (ad yok), işlemci maskeleri, SQL sürümü ve
bellek sınırı, veri boyutu, `ws`/`wss`, güç planı, VM'lerin durumu, önbellek durumu, koşu süresi. En az üç koşu; en kötüsü
raporlanır. Yapılamayan ölçüm "yapılamadı" ve nedeniyle yazılır; tahmin sayı olarak yazılmaz. CI'da zamanlama iddiası yoktur.

- **K1 neyi bağlar** (lider kararı 1, 2026-11-30). K1'in "her koşulda"sı makine sınıfını söyler (geliştirme makinesi doğruluk ve
  yeniden bağlanma süresi için mazeret değildir), araçların geçerlilik kurallarını kaldırmaz. Bir ölçüt satırı ancak en az üç
  **geçerli** koşunun en kötüsüyle "sağlandı" olur. Geçersiz koşuda görülen aşım sonuç sayılmaz, nedeni bulunmadan da kapatılmaz.
  Kayıp denetimi üretecin zamanlamasına dayanmadığı için geçersiz koşulardaki sıfırları gözlem olarak yazılır; satır geçerli
  koşularla kapanır. K1'in "yeniden bağlanma süresi" `Welcome` + oynatmadır; `/sync` ≤ 15 sn kriterin ayrı satırıdır ve çıkış için
  o da sağlanmalıdır.
- **Kayıtlı bir koşu kümesinin koşulu sabittir** (lider kararı 5, 2026-11-30). Maske düzeni koşulardan önce yazılır ve küme
  boyunca değişmez; değişirse yeni küme başlar ve "en az üç geçerli koşu" o kümenin içinde sayılır. Madde 4'ün yeni kümesi aracın
  varsayılan düzeniyle koşar (üreteç 0–3, SQL 4–7, düğümler 3/3/2 fiziksel çekirdek).

## Araçlar (`m2-loadtools`)

İki araç `server/tools/` altındadır ve ürün değildir: `yanki-wsload` (yük üreteci) ve `yanki-seed` (tohumlama, oturumlar, yedek,
kayıp denetimi). İkisi de koşu sırrını `YANKILOAD_RUN_SECRET` ortam değişkeninden okur (en az 32 karakter, varsayılanı yoktur;
ad bilerek `YANKI_` ile başlamaz, sunucu o öneki kendi yapılandırmasına eşler). Kullanıcı sırası `o`'nun oturum belirteci
`base64url(HMAC-SHA256(sır, "yanki-load-session/v1/" + o))`'dur (`server/tools/Shared/LoadSessionTokens.cs`): sunucunun verdiği
belirteçle aynı biçim, yani sunucuda özel bir yol yoktur. Belirteç yalnız bellekte üretilir; tohumlama yalnız özetini
(`sessions.token_hash`) yazar, üreteç onu `Hello` ve `Authorization: Bearer` içinde gönderir; hiçbir dosyaya, loga, rapora ya
da ledger'a girmez. Çıktılarda kullanıcı yalnız sırasıyla ve kimliğiyle görünür; host, etki alanı, adres ve bağlantı dizesi
yazılmaz (kaynak adresleri raporda yalnız sıra numarasıyla).

Hiçbir araç LocalDB varsaymaz: SQL örneği bağlantı dizesinden gelir (500M koşusu laboratuvarın SQL Server 2022'sinde, K3).
Hiçbiri sistem ayarı değiştirmez (zamanlayıcı çözünürlüğü, geçici port aralığı, güç planı yok; T12).

### `yanki-wsload` v1

```bash
cd server
export YANKILOAD_RUN_SECRET=…              # tohumlamadaki sır
dotnet tools/Yanki.WsLoad/bin/Release/net10.0/yanki-wsload.dll \
  --endpoints ws://127.0.0.1:8080/ws --users 15000 --ramp 500 --source-addresses 127.0.0.1-127.0.0.4 \
  --fanout-channel load-1k-0 --fanout-rate 200 --chat-rate 500 \
  --warmup 2m --duration 20m --report wsload.json --ledger wsload-ledger.json
```

Seçeneklerin tamamı `--help`'tedir. İstemci HTTP isteklerini (geçmiş, `/sync`, doldurma) o an bağlı olduğu ucun kökenine
gönderir (yük dengeleyici yoktur); `--http` verilirse hepsi tek bir tabana gider. `--first-endpoint spread` ilk bağlantıyı `o mod n`
ucuna koyar (varsayılan rastgele); kaos sürücüsü bunu kullanır. Kipler birleştirilebilir: trafik verilmezse **boşta tutma**; `--chat-rate` istemcilerin
DM ve gruplarında **sohbet**; `--fanout-channel/--fanout-rate` büyük kanala **fan-out**; `--reconnect-at` **yeniden bağlanma
dalgası**; `--http-rate` **HTTP kipi** (geçmiş ve `/sync`, madde 5). Her sanal istemci tohumlanmış bir kullanıcıdır
(`--user-offset` … `+--users − 1`) ve aynı anda tek bağlantı tutar.

**Zaman çizelgesi.** Rampa: istemciler `--ramp`/sn hızla bağlanır; her biri `Welcome`'dan sonra soğuk başlangıç `/sync`'ini
okur (konuşma listesi, su işaretleri `W0 = lastSeq`, sohbet hedefleri olarak en son etkin `--chat-targets` DM ve grup, fan-out
kanalı başlığıyla). Rampa bitince (en çok 2 dk) trafik 1 sn sonra başlar; ısınma `--warmup`, kararlı durum `--duration`; sonra
akışlar durur, `--settle` kadar teslimler beklenir; yanıtı gelmemiş gönderim kalırsa pencerenin son gönderiminin 15 sn'si
dolana kadar daha beklenir ve kalanlar `timeouts`'a sayılır; sonra istemciler `Bye` ile kapanır. Bir mesajın hangi pencereye ait olduğuna
amaçlanan anı karar verir: kararlı durumda amaçlanmış bir mesajın geç teslimi de sayılır.

**Açık döngü.** Her akışın amaçlanan anları `başlangıç + k / hız`'dır; ayrı bir iş parçacığı en yakın anı yüksek çözünürlüklü
bekleme zamanlayıcısıyla (Windows 10 1803+, sistem ayarı değiştirmez; yoksa 1 ms uyku + kısa dönme) bekler ve gönderimi
istemcinin kuyruğuna bırakır; ack ya da yanıt beklemez, yeniden denemez. Fan-out gönderenleri kanalın üyesi olan ilk
`--fanout-senders` istemcidir, sırayla; sohbet göndereni ve hedefi rastgeledir. Gönderilen her mesaj yukarıdaki metadata'yı taşır
(`run`, QPC `t`, sıra `n`); gövde log-normal uzunluktadır (medyan 40). Amaçlanan anında bağlı olmayan istemcinin gönderimi
yapılmaz ve `skippedDisconnected` sayılır. Gerçek bir istemcinin outbox kuralı (konuşma başına tek uçan gönderim, aynı
`clientMsgId` ile yineleme) üretece uygulanmaz: yanıtı 15 sn'de gelmeyen gönderim `timeouts`'a, reddedilen `errors` ya da
`rateLimited`'a sayılır.

**Doygunluk.** Zamanlayıcı gecikmesi çerçevenin yazılmak üzere alındığı ana (HTTP'de isteğin başladığı ana; iş parçacığı
havuzunda geçen süre dahil) kadar ölçülür. WS'de bu an, boşta bir bağlantıda zamanlayıcı iş parçacığının kendisidir ("Gönderimi
zamanlayıcı yazar"): gecikme yalnız zamanlayıcının geç kalmasını içerir; meşgul bir bağlantıda sıraya giren gönderimde sırada
ve yazma döngüsünün havuzdaki devamını beklerken geçen süreyi de içerir. Alma yönünü görmez: onayın damgası alma döngüsünün
havuzdaki devamında atılır, tıkanan bir havuz onayı geç damgalar ve yargılanan onayı büyütür, gecikme ise temiz kalır. Eşik bu
yüzden yalnız gönderim yönünün doygunluğunu söyler; alma yönü için raporda yalnız havuzun 10 sn'lik kuyruk çizelgesi ve duruş
algılayıcısının havuz zamanlayıcısı (100 ms ve üstü) vardır ("Çalışma zamanı"). Alma yönünün ölçüsü ve dalganın kendi doygunluk
denetimi karara bağlanmadı. Süreç işlemcisi kararlı durumun başı ve sonu arasında
`TotalProcessorTime` farkıdır; payda kararlı durum süresi × ayrılan çekirdek (`--cores`, yoksa süreç işlemci maskesindeki
çekirdek sayısı). Eşikler `--max-sched-lag-ms` (5) ve `--max-cpu-percent` (80). Üreteç sunucu GC ile derlenir: iş istasyonu GC'sinin
duraklamaları 15k istemcide gecikme sayılıyordu (p99 7,5 ms, `docs/m2-measurements.md` madde 3). Olay dosyası (`--events`) gecikme
örneklerini, eşiği aşanları ve dilimin en büyük gecikmesini (mikrosaniye) amaçlanan ana göre 100 ms'lik dilimlerde de taşır
(`schedulerLag`: `samples`, `over`, `maxUs`); kaos raporu bunları öldürme ve yuvaya dönüş aralıklarına dokunan dilimlerle diğerleri
arasında böler (`schedulerLagByInterval`; raporlanır) ve üretecin duruşunu onlardan yargılar ("§1.3 madde 4", "Üretecin duruşu").
Rapor kararlı durumun her saniyesinin en büyük gecikmesini de özetler (`generator.schedulerLagPerSecond`: saniye sayısı, 1 sn ve
100 ms'yi aşan saniyeler, en büyük on saniye).

**Çalışma zamanı** (`runtime`, lider kararı 2, 2026-11-30). Üretecin ve kanaryaların raporu, düğümün dökümündekiyle aynı ölçüleri
taşır (`Yanki.Core.Diagnostics.RuntimeMonitor`): çöp toplama (kip ve yığın sayısı, kuşak başına sayı, toplam duraklama, en uzun 20
duraklama zamanı, kuşağı, nedeni ve bloklayıp bloklamadığıyla, eşiği aşan her duraklama, duraklama histogramı, yığın ve ayrılmış
belleğin tepe değerleri), iş parçacığı havuzu (iş parçacığı ve kuyruk; tepe ve 10 sn'lik zaman çizelgesi) ve duruş algılayıcı
(ayrı bir iş parçacığı ile bir havuz zamanlayıcısı 50 ms uyur ve ne kadar geç uyandığını ölçer; 100 ms ve üstü her gecikme zamanıyla
tutulur, en çok 5.000 tane; üreteç duraklamaları loglamaz). Ayrı iş parçacığının gecikmesi sürecin (ya da makinenin) bütünüyle durduğunu söyler, bloklayan bir çöp toplamanın
askıya alması dahil; yalnız havuz zamanlayıcısının gecikmesi havuzun kuyruğuna yetişemediğini söyler. Alanların tamamı
`docs/realtime.md` "Ölçü aleti dökümü"ndedir.

**Portlar.** Her TCP bağlantısı (WS ve HTTP) aynı yerden açılır; rapor açılan bağlantıyı, aynı anda açık en çok soketi, farklı
yerel uç sayısını ve kaynak adres başına tepe değeri verir; başarısız her bağlanmanın hata türü (`connectFailuresByError`) ve anı (`connectFailureSeconds`, üretecin başlangıcından saniye) da rapordadır. `--source-addresses` verilirse her soket sıradaki geri döngü
adresine `SO_REUSE_UNICASTPORT` ile bağlanır (port bağlanma anında 4'lü başına seçilir); 15k bağlantı tek adresin varsayılan
geçici port aralığını aşar. Port bağlanma anında seçildiği için tek bir `AddressAlreadyInUse` tükenme değil rastlantıdır (bir
düğüm öldürüldükten hemen sonra görüldü): böyle biten bağlanma yeni bir soketle en çok üç kez denenir ve her yeniden deneme
`ports.addressInUseRetries`'a sayılır; yeniden denemenin süresi istemcinin ölçülen yeniden bağlanma süresinin içindedir (sonucu
ancak kötüleştirir). Üç denemenin üçü de `AddressAlreadyInUse` ile biten, ya da `AddressNotAvailable`, `NoBufferSpaceAvailable`
veya `TooManyOpenSockets` ile biten her bağlanma `portExhaustionErrors`'a sayılır; biri bile koşuyu geçersiz kılar. Sürücülerin
(`load`, `chaos`) varsayılanı 16 kaynak adresidir (`127.0.0.1-127.0.0.16`); kayda geçen koşular 16 adresle yapılır.
`SO_REUSE_UNICASTPORT`'un portu yine sistemin geçici aralığından gelir: bu makinede aralığın 16.384 portunun ~2.260'ı Hyper-V'nin
dışlama bloklarındadır ve madde 3'ün 15k provası 16 adresle ~14.070 açık sokette `NoBufferSpaceAvailable` (WSAENOBUFS) ile durdu
(laboratuvardaki madde 5 aynı tavanı gördü). Bu yüzden `--source-ports a-b` ile araç portu kendisi seçer: her soket kendi kaynak
adresinde aralığın sıradaki portuna bağlanır (adres başına dönerek; alınmış ya da dışlanmış port atlanır, `ports.explicitPortSkips`),
sistem ayarı değişmez. Sürücülerin varsayılanı üreteç için `20000-44999`, kanaryalar için ayrı `45000-46999`'dur (bir sürecin
TIME_WAIT'te bıraktığı 4'lü diğerinin bağlanmasını `AddressAlreadyInUse` ile düşürmesin diye); `--source-ports system` eski
davranıştır. Rapor seçimi `ports.portSelection`'da yazar.

**Teslim sayımı.** İstemci her konuşma için aldığı `seq`'leri tutar (`W0` üstü bitişik bölge + fazlası). Bir `(conversationId,
seq)` istemciye **ilk** geldiği yolda sayılır, sonrakiler o yolun `duplicates`'ına. Yollar yukarıdaki tablodadır; ek olarak
`liveDuringReplay`: oynatması süren bir konuşmada `path` taşımayan olay (tablo canlı yolu "oynatma penceresi dışında" diye
tanımlar; bu olaylar ayrı sayılır). Gecikme yalnız bu koşunun mesajlarında ve ilk gelişte ölçülür: amaçlanan an → çerçevenin
çözümlemesinin bittiği an. Fan-out p99 canlı yoldaki bütün teslimlerden; ayrıca mesaj başına en yavaş canlı alıcının
dağılımı (`slowestRecipientMs`, yalnız bu süreçteki alıcılar). Diğer yollar `latencyByPathMs` altında ayrı. Aynı
`(conversationId, seq)` için farklı `id` görülürse `idMismatches`. Çiftlerden ilk gelişi istemcinin kendi HTTP doldurması
olmayan WS kopyaları ayrıca `serverDuplicates`'ta sayılır (sunucu aynı `seq`'i iki kez yolladı, ör. oynatma ile canlının
örtüşmesi); `http` yolunun ve HTTP ile alınmış bir `seq`'in WS kopyası istemcinin kendi örtüşmesidir. Üretecin tanımadığı bir
`path` değeri canlı sayılmaz: `unknown` yoluna ve `path:<değer>` hata koduna yazılır.

**Sınırın altında bir kez daha** (`docs/protocol.md` "Kapı ve tampon"): kapı açıldıktan sonra, konuşmanın oynatma sınırının
(`throughSeq`, `throughRev`) altındaki ya da ona eşit bir canlı olay bir kez daha gelebilir. Bu tekrar `serverDuplicates`'a değil,
yol başına `replayBoundRepeats`'e sayılır ve hiçbir denetimi düşürmez. Sınıf yalnız şudur: canlı yoldan (`live`,
`liveDuringReplay`, `gapFill`, `catchUp`) gelen bir WS kopyası; geldiği bağlantının kendi `ReplayComplete`'inin o konuşma için
bildirdiği `throughSeq`'in altında ya da ona eşit; o `seq`'in o bağlantıdaki ilk tekrarı (her bağlantı kendi kapılarını açar; aynı
`seq` art arda iki yeniden bağlanmada her bağlantıda bir kez tekrar edebilir, aynı bağlantıdaki sonraki kopya başarısızdır).
Konuşmanın kapısı bağlantının `ReplayComplete`'inden önce açılır, bu yüzden tekrar ondan önce de gelebilir. Konuşma hâlâ
oynatılırken (hiçbir `ResyncRequired` onu adlandırmadı) gelen tekrar, `seq`'i bu bağlantının o konuşma için `replay` yolundan
aldığı en yüksek `seq`'in altında ya da ona eşitse geldiği anda beklenen sayılır: oynatma yalnız `from < seq ≤ throughSeq`
gönderir ve kapıyı `ResyncRequired`'sız açan tek şey sınırla yapılan bitiştir; bağlantı sonra biterse ya da `ResyncRequired`
gelirse karar değişmez. Erken gelen öteki tekrar `ReplayComplete`'i bekler; o konuşmanın imleci uygulanmazsa (bağlantı
`ReplayComplete`'siz biter, araya `ResyncRequired` girer) tekrar başarısızdır.
Geri kalan her tekrar eskisi gibi `serverDuplicates`'tadır ve koşuyu düşürür: sınırın üstünde; o bağlantı o konuşmayı oynatmadıysa
(resume kümesinde değildi ya da `ReplayComplete`'ten önce bir `ResyncRequired` onu adlandırdı; istemci o imleci uygulamaz); `replay`
ya da `rebroadcast` yolunda; aynı `seq`'in aynı bağlantıdaki üçüncü teslimi. Rapor ikisini de yazar: `delivery.serverDuplicates`,
`delivery.replayBoundRepeats` ve metin satırı `server duplicates: <n> failing, <m> at or below the connection's replay bound`.
`MessageChanged` tekrarlarını üreteç saymaz. Bu sınıf T8'in tampon sözünün bozulmasını da gizler: kapı tamponundaki sınırın
altında ya da ona eşit bir olayı atmak yerine bırakan bir gerileme (`ReplayGate`'in `Passes`'ında `>` yerine `>=` gibi) telde izinli
tekrardan ayırt edilemez ve yük koşusunu artık düşürmez. Üreteç ikisini ayıramaz; o sözü sunucu testleri korur:
`Yanki.UnitTests`'te `DeliveryTests.ReplayGate_ReleasesBufferedEventsAboveTheBound_AndAnOverflowResyncsOnlyThatConversation`
(sınırdaki tamponlu olay atılır) ve `ResumeReplayTests.TheSwitchFromReplayToLiveHasNoGapAndNoDuplicate`, sözleşme akışı
`api/fixtures/chat/resume_live_gate_after_bound.json`.

**İstemci davranışı** (protokolün ölçümü etkileyen kuralları): bitişik su işareti ayrı tutulur (yetkili okumalar onu alınmamış
`seq`'lerin üstünden de ilerletir; alınan küme ise yalnız gerçekten gelendir, denetim onu karşılaştırır); 1 sn'den eski delik
`afterSeq` sayfalarıyla doldurulur (`http` yolu; en çok 50 sayfa, aşılırsa `httpFillTruncated`); `ResyncRequired` `[0, 1 sn]`
sonra `/sync` ve gerideki konuşmaların doldurulması; kontrolsüz kopma sonrası sıradaki uca `[0, 2 sn]` gecikmeyle, `since` ve
`sinceRev`'de en son etkin 50 konuşmayla yeniden bağlanma, `Welcome`'dan `[0, 8 sn]` sonra `/sync`. `Reconnect{draining}`
`[0, delayMs]`, `too_many_connections` ve `UNAUTHENTICATED` kalıcıdır. `sinceRev` `/sync`'teki `lastRev`'i tekrarlar (üreteç
değişiklik uygulamaz; tohumlanan konuşmalarda değişiklik yoktur).

**Yeniden bağlanma dalgası.** `--reconnect-at t` kararlı durumun `t`'nci anında bağlı istemcilerin `--reconnect-fraction`'ını
kapatma el sıkışması olmadan düşürür (`t_kill` = düşürme anı; kaos sürücüsünde süreç öldürme anı kendi kaydıdır). Her yeniden
bağlanma için `t_kill` → `Welcome`, → `ReplayComplete` ve → ilk `/sync` yanıtının son baytı ölçülür; kendiliğinden kopan
bağlantılarda `t_kill` kopmanın fark edildiği andır. Hello'su `since` taşıyan her yeniden bağlanma bir `ReplayComplete`, her
yeniden bağlanma bir başarılı `/sync` borçludur; gelmeyenler `missing` olarak sayılır. 200 dönmeyen kurtarma `/sync`'i
(yeniden bağlanma ya da `ResyncRequired` sonrası) `recoverySyncFailures`'a ve `reconnectSync:`/`resyncSync:<durum>` hata koduna
yazılır. Kurtarma `/sync`'i ya da bir `/changes` sayfası `429` alırsa (düğümün yakalama kabulü, `docs/protocol.md` "Akış
denetimi") üreteç yanıtın `Retry-After`'ı kadar bekleyip aynı isteği yineler; yineleme `--reconnect-sync-max-ms` penceresinin
(`t_kill`'den, `ResyncRequired`'da kurtarmanın başından) içinde başlıyorsa sayılır ve hata değildir (raporda
`recoverySyncFailures`'ın yanında `catchUpRetried`); pencereyi aşacaksa eskisi gibi başarısızlıktır (`/sync` için
`recoverySyncFailures`; ikisi için `httpRateLimited`). `/sync` süresi yine `t_kill`'den ölçülür, bekleme içindedir.

**HTTP kipi.** `--http-rate` açık döngü, istek başına rastgele istemci; `--http-history-share` geçmiş, kalanı `/sync`. Geçmiş
isteği imleçsiz son sayfa ya da (`--http-before-share`) rastgele `beforeSeq`'li sayfadır (limit 50). `--http-distinct` her
geçmiş isteğini daha önce dokunulmamış bir konuşmaya yollar (soğuk önbellek, §6; SQL tarafındaki adım koşudan önce elle,
`deploy/lab/Clear-YankiSqlCache.ps1`). `/sync` ayrıca üyelik sayısı en yüksek onda birlik istemci dilimi için raporlanır.

**Yavaş ack'ler** (m2-stab3, Bulgu 3). Dağılım kaç gönderimin yavaş olduğunu söyler, ne zaman olduğunu söylemez. Rapor her akış
için 100 ms ve üstü süren her ack'i amaçlanan anıyla (UTC, ms) ve süresiyle yazar: `streams.<akış>.slowAcks` = `limitMs`, `count`,
`kept` (en çok 20.000) ve `entries` (`[amaçlanan an, ms]`, zamana göre sıralı). Isınma dahildir (pencere raporun zaman alanlarından
okunur); karar bunu okumaz. Düğümün karşılığı olay 1092'dir (`docs/realtime.md`; eşiği 150 ms, m2-stab3'ün tanı koşularında
100 ms idi): ikisi ve SQL'in izi tek zaman çizgisine konabilir.

**Rapor ve karar.** `--report` JSON'u: yapılandırma (adres ve belirteç yok), üreteç (zamanlayıcı gecikmesi, işlemci), bağlantılar
(saniyede bir örneklenen kararlı durum en küçüğü, hatalar), portlar, akışlar (hedef ve ulaşılan hız, ack ve teslim dağılımları),
yollara göre teslim, `ResyncRequired`, hata kodları, HTTP ve yeniden bağlanma bölümleri, `checks` ve `invalidReasons`. Geçersizlik:
port tükenmesi, doygunluk, kararlı durum `--min-steady`'den (20 dk) kısa, akışlardan birinin ulaşılan hızı hedefin
`--rate-tolerance` (%1) dışında. Denetimler: kararlı durumda bağlı en az bağlantı = hedef, her istemci `/sync`'ini okumuş,
fan-out canlı teslim p99 < 150 ms, ack p99 < 30 ms (her akış), geçmiş p99 < 50 ms, `/sync` p99 < 100 ms, dalgada en geç
`Welcome` ≤ 5 sn, `since` taşıyan bağlanmalarda en geç `ReplayComplete` ≤ 5 sn, en geç `/sync` ≤ 15 sn, eksik `ReplayComplete`
ve eksik `/sync` yok ve dönmeyen istemci yok, 0 `recoverySyncFailures`, yol başına 0 `serverDuplicates` (`replayBoundRepeats` raporlanır, denetim değildir), 0 `unknown` yol, dalga ya da `--allow-resync` yoksa 0 `ResyncRequired` ve kararlı pencerede canlı yol dışı ilk gelişler ≤ %0,01 (`delivery.steadyOffLiveShare`; raporda `delivery.steadyFirstArrivals`),
0 `RATE_LIMITED` (WS ve HTTP; `rev` patlaması yapılandırılmışsa patlama evresinin WS retleri sayılır, yargılanmaz: aşağıda
"Patlama evresindeki `RATE_LIMITED`"), 0 `idMismatches`, akış başına 0 hata, 0 zaman aşımı, 0 atlanmış gönderim. Çıkış kodu: 0 geçerli
ve hepsi geçti, 1 bir denetim kaldı, 3 geçersiz, 2 kullanım hatası. Sunucudaki kuyruk taşması sayacı üretecin ölçtüğü bir şey
değildir; sunucunun koşu sonu dökümünden gelir (§6): koşuda düğüm `Yanki:Realtime:InstrumentDumpPath` ile başlatılır (varsayılan
kapalı), düğüm dururken toplamları o dosyaya yazar. Döküm aynı çalışma zamanı ölçülerini (yukarıda) son öğesinde taşır ve düğüm
her duraklamayı olduğu anda loga yazar (olay 1582; `docs/realtime.md`).

### `yanki-seed`

```bash
cd server
export YANKILOAD_RUN_SECRET=…
CS='Server=<sql>;Database=yanki_load;Integrated Security=True;TrustServerCertificate=True'
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll plan  --users 20000 … # veritabanısız: dağılımları gösterir
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll run   --connection "$CS" --users 20000 … --report seed.json
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll backup --connection "$CS" --to <SQL host path>\yanki_load.bak --compression
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll restore --connection "$CS" --from <SQL host path>\yanki_load.bak
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll sessions --connection "$CS"     # geri yüklemeden sonra
dotnet tools/Yanki.Seed/bin/Release/net10.0/yanki-seed.dll audit --connection "$CS" --ledger wsload-ledger.json
```

**İşaret ve koruma.** Araç yalnız kendi işaretlediği veritabanına yazar: `run` veritabanı yoksa oluşturur; varsa ve hiçbir
kullanıcı nesnesi yoksa (`sys.objects`, `is_ms_shipped = 0`) aynı transaction'da `yanki_seed.state` tablosunu ve işaret
satırını yazar; işaretsiz ve dolu bir veritabanını (ürünün göç ettiği bir veritabanı dahil) reddeder (çıkış 3). Diğer her komut
önce işareti arar. Her yazımdan önce kimlik denetimi çalışır: tohumlamanın kendi kaynağı (`yanki-seed`, yerel) dışında bir kimlik
kaynağı ya da `external_id`, `sid`, `upn`, `email` taşıyan ya da başka kaynaktan gelmiş bir kullanıcı varsa araç durur. Sistem
veritabanları hiçbir zaman hedef olamaz. Şema ürünün kendi göç koşucusuyla (`IMigrationRunner`) kurulur; kurtarma modeli
`SIMPLE`'a alınır (yük veritabanı).

**Plan ve dağılımlar** (hepsi `--seed`'den belirlenimci; ilk koşuda saklanır, kaldığı yerden sürme aynı değerleri ister):
- Kullanıcılar: `load-000000` …, tek yerel kaynak, `load.corp.example` alanı.
- DM: her kullanıcı `[--dm-min, --dm-max]` aralığında, `--dm-alpha` biçimli sınırlı Pareto bir derece ister ve yarısı kadar
  rastgele eş seçer; çift bir kez vardır. Kullanıcı başına üyeliği esas olarak DM'ler belirler.
- Grup: `--groups` adet, boyut `[3, --group-max]` sınırlı Pareto (biçim 1,5); ilk üye sahip.
- Kanal: `--channels-5k` adet 5.000, `--channels-1k` adet 1.000 üyeli (`load-5k-<n>`, `load-1k-<n>`; başlık = kısa ad) ve
  `--channels` adet `[20, --channel-max]` boyutlu (`load-ch-<n>`); kanallar tek `load` takımındadır, üyeler açık satırlardır
  (T10), `visible_from_seq = 1`.
- Mesajlar: `--messages` toplamı konuşmalara rastgele sıralanmış Zipf ağırlıklarıyla (`--zipf`) dağılır, konuşma başına
  `--max-per-conversation` tavanı (fazlası diğerlerine). Zaman `--days` günlük geçmişte düzgün; gönderen konuşmanın düzgün
  rastgele bir üyesi; gövde log-normal (`--body-median`, `--body-sigma`, en çok 4.000), Türkçe harf sıklığıyla; `--metadata-fraction`
  kadarında küçük bir metadata nesnesi. Değişiklik (`rev`) ve silme yoktur.
- Okuma imleci: üyeliklerin `--unread-fraction`'ında birkaç okunmamış (geometrik), diğerleri hepsini okumuş.
- `plan` komutu ve rapor şunları yazar: türe göre konuşma sayısı, kullanıcı başına üyelik (min, p50, p90, p99, en çok;
  en yüksek onda birin alt sınırı) ve konuşma başına mesaj dağılımı.

**Yazım sırası.** Kümelenmiş anahtar kimlikleri belirlenimcidir: SQL Server `uniqueidentifier`'ı son altı bayttan karşılaştırdığı
için sıra numarası oraya yazılır (ilk on bayt işaretten türeyen tür öneki), kimlik sırası = yazım sırası. Kullanıcılar, oturumlar,
konuşmalar, `dm_pairs` ve üyelikler sırayla; mesajlar konuşma sırası ve `seq` ile `SqlBulkCopy` (`TableLock`, sıra ipucu,
kısıtlar güvenilir kalır: `CheckConstraints`), en çok `--batch-rows` satırlık transaction'larla. Gönderici indeksi
(`IX_messages_sender_id_client_msg_id`, anahtarı rastgele konumlu) toplu yükleme boyunca devre dışıdır ve sonra
`DATA_COMPRESSION = PAGE` ile yeniden kurulur (`--keep-indexes` kapatır). Mesaj kimlikleri sürecin tek monoton UUIDv7
kaynağındandır (`UuidV7.Shared`); kimlik zamanı tohumlama anıdır, `created_at` değil (yakalama pencereleri koşu sırasında yazılan
mesajlara bakar). **Son günler** (`--tail-days`, varsayılan 2): bu günlerin mesajları toplu yüklemeden sonra bütün konuşmalar
arasında zaman sırasıyla, `--tail-batch` satırlık transaction'larla eklenir; her satır kendi konuşmasının aralığının sonuna
düşer, yani üretimdeki gibi sayfa bölünmeleri olur. Toplu yüklenen indeks üretimdekinden yoğundur; rapor bunu gösterir.

**Kaldığı yerden sürme.** Durum satırı aşamayı (kimlik, oturumlar, konuşmalar, toplu mesajlar, indeks, son günler, bitti) ve
ilerlemeyi (son yazılan konuşma ya da son gün satırı) tutar; her parti ilerlemesini kendi transaction'ında yazar. Kesilen `run`
aynı komutla yeniden başlatılır; yarım parti yoktur.

**Oturumlar.** Kullanıcı başına bir oturum, `user_agent = yanki-load/1` (tanınır kaynak etiketi), `auth_method = 0`.
Kısa mutlak ömür (`--session-hours`, 48): sunucu kullanılan bir oturumu en çok `issued_at + AbsoluteLifetimeDays`'e uzattığı
için `issued_at = şimdi + ömür − mutlak` yazılır (`--server-absolute-days` sunucunun değeri, 90); sunucunun kendi tavanı oturumu
`şimdi + ömür`'de bitirir. `sessions` komutu yalnız etiketli oturumları silip yeniden üretir; başka hiçbir satıra dokunmaz.

**Rapor** (`--report` ya da `report` komutu): SQL sürümü, baskı, uyumluluk düzeyi, `max server memory`, RCSI ve kurtarma modeli;
tablo başına satır ve MB; büyük tabloların her indeksi için `sys.dm_db_index_physical_stats` (SAMPLED) ile derinlik, yaprak
sayfa, ortalama sayfa doluluğu, parçalanma, sıkıştırma; planın dağılımları.

**Yedek.** `backup` (`INIT, FORMAT, CHECKSUM, COPY_ONLY`, isteğe bağlı `--compression`; yol SQL host'undadır) ve `restore`
(yalnız işaretli ya da olmayan bir veritabanının yerine; `--data-dir` dosyaları taşır; geri yüklenenin işareti denetlenir).
Geri yüklemeden sonra oturumların süresi dolmuştur: `sessions`.

500M için örnek plan (`plan` çıktısı, seed 1): `--users 20000 --dm-min 100 --dm-max 2000 --dm-alpha 1.1 --groups 20000
--channels 200 --channel-max 2000 --channels-1k 2 --channels-5k 1 --messages 500000000 --max-per-conversation 2000000` →
2.948.461 konuşma (2.928.258 DM), 6.028.909 üyelik, kullanıcı başına üyelik 167 / p50 247 / p90 467 / p99 952 / en çok 1.146,
konuşma başına mesaj p50 42 / p99 1.446 / en çok 2.000.000, son günlerde 5.557.159 mesaj. Üyelik üst ucu §6'daki "2 bin"e
`--dm-max` ile yaklaştırılır.

**Kaos sürücüsü için üç dosya.** `--events <dosya>` koşu sonunda `yanki-wsload-events/2` yazar: her istemcinin her `Welcome`
almış bağlantısı `[uç, Welcome, kapanış, kapanış türü, resume boyu, ReplayComplete, kurtarma /sync'i (son bayt), durum kodu,
doldurmaların bittiği an]` (Stopwatch tick'i; aynı host'taki süreçler arasında karşılaştırılabilir, frekans ve bir (tick, UTC) çifti
dosyadadır), istemci başına başarısız gönderimleri (`s`: `[amaçlanan an, sonuçlandığı an, gönderildiği uç, tür]`, tür 0 hata, 1 zaman
aşımı, 2 `RATE_LIMITED`) ve 200 dönmeyen kurtarma `/sync`'lerini (`f`: `[an, durum, tür]`, tür 0 yeniden bağlanma, 1
`ResyncRequired`), sıcak kanalın gönderenleri (sıra no), bütün mesajların ilk gelişlerinin yollara göre 100 ms'lik zaman çizelgesi
ve aynı dilimlerde tel çiftleri (`wireDuplicates`, geliş anına göre) ve izin verilen tekrarlar (`replayBoundRepeats`), aynı dilimlerde yalnız o an yuvaya dönüşle taşınmayan
istemcilerin ilk gelişleri (`unmovedTimeline`: istemci yuvaya dönüş planlandığı andan taşındıktan sonraki kurtarması bitene kadar
"taşınan"dır) ve süreç boyunca istisnayla biten yuvaya dönüş görevlerinin sayısı (`rehomeFaults`). `--status <dosya>` her 500 ms'de
`yanki-wsload-status/1`'i yeniden yazar: evre, kararlı pencere, uç başına bağlı istemci ve sıcak kanal göndereni, yeniden
bağlanmakta ve kurtarmakta (kontrolsüz kopmadan ya da yuvaya dönüşten sonra kurtarma `/sync`'i ve doldurmaları bitene kadar) olan
istemci sayısı, yuvaya dönmekte olan istemci sayısı, bunlardan bağlantısını üretecin henüz kapatmadığı (`rehomeUnclosed`),
`rehomeFaults` ve uygulanan son yuvaya dönüş isteğinin numarası. Numara istemciler sayılmadan önce okunur: süreç numarayı ancak o
isteğin bütün istemcilerini işaretledikten sonra yazar, yani numarası `k` olan bir durumun sayımı `k`'nın istemcilerini eksiksiz içerir. `--control <dosya>`'yı (`yanki-wsload-control/1`:
`{"rehome": k, "spreadMs": s}`) süreç 250 ms'de bir okur; yeni bir `k` geldiğinde ilk ucunda olmayan her bağlı istemci `[0, s]`
içinde rastgele bir anda yuvaya döner: yeni gönderim almaz (amaçlanan anı gelen gönderim `skippedDisconnected`'a sayılır), bu
bağlantıda gönderdiklerinin yanıtını (en çok 15 sn'lik istek süresi) bekler, `Bye` ve kapanış el sıkışmasıyla kapanır (kapanış türü
`Rehome`; bağlantı bu bekleme sırasında `Bye` gitmeden sunucu tarafından düşerse kapanış kendi türüyle sayılır, ör. kontrolsüz) ve
hemen ilk ucuna resume ile bağlanır; sonra yeniden bağlanan istemci gibi `[0, 8 sn]` sonra `/sync` ve doldurma. Uçuşta
bir gönderim kaybolmaz ya da gizlenmez. Dosyaların hepsi yalnız sıra numarası ve uç indeksi taşır.

**10 sn kapsamı.** Kontrolsüz kopan bir istemci, yeniden bağlandığı Hello'nun resume kümesi dışındaki konuşmalarda, kurtarma
`/sync`'i ve onun gösterdiği doldurmalar bitene kadar aldığı ilk gelişleri "muaf" sayar (§1.3 madde 4: bu konuşmalar 10 sn'ye değil
`/sync` sınırına tabidir). Ledger'da böyle bir mesaj `exempt` (muaf ilk geliş sayısı), `lastScopedUtc` (kapsamdaki son ilk geliş;
yoksa `0001-01-01`) ve `lastExemptUtc` taşır; muafı olmayan mesajda bu alanlar yoktur ve biçim `yanki-wsload-ledger/1` kalır.

### Kayıp denetimi (`yanki-seed audit`)

`yanki-wsload --ledger` koşu sonunda, istemciler kapanmadan hemen önce şunu yazar (`yanki-wsload-ledger/1`): koşu kimliği, trafik
başlangıcı (UTC), her istemci için sıra, kullanıcı kimliği, `/sync`'ini okuyup okumadığı ve olay aldığı her konuşmada `w0`,
`contig`, `above` (alınan küme `(w0, contig] ∪ above`); görülen her mesaj için `(c, s)`, `id`, yollara göre ilk geliş sayıları
(sıra: live, liveDuringReplay, gapFill, catchUp, replay, rebroadcast, http) ve ilk ve son ilk gelişin UTC zamanı (QPC'den).

Denetim SQL'den, trafik başlangıcı − `--margin-seconds` (2) sonrasının mesajlarını `IX_messages_id` üzerinde aralık okumasıyla
alır (UUIDv7 zamanı), o konuşmaların üyeliklerini okur ve her mesaj için: alıcılar = ledger'daki `/sync`'ini okumuş istemcilerden
`visible_from_seq ≤ seq` olan üyeler; istemcinin o konuşmadaki `w0`'ı ve altındaki `seq`'ler tarihçedir. Sayılanlar: beklenen
teslim, **eksik** (alıcının alınan kümesinde yok), **kimlik uyuşmazlığı** (ledger'daki `id` SQL'dekinden farklı), **hayalet**
(ledger'da olup SQL'de olmayan, pencere içindeki mesaj); çift teslim üretecin raporundadır. `--deadline-seconds` verilirse son
ilk geliş `created_at + süre`'yi aşan mesajlar sayılır; `--kill <utc>` (tekrarlanabilir) o pencereye düşen öldürmede saati
`t_kill + süre`'ye taşır. `--window-from/--window-to` o aralıkta oluşturulan mesajların yollara göre ilk gelişlerini ayrıca yazar
(ör. ölen düğümün son saniyesi). `--rehome <utc>` (tekrarlanabilir) bir yuvaya dönüş aralığının başıdır: muaf ilk gelişlerin en
geçi, gelişinden önceki son öldürmeye ya da yuvaya dönüşe yazılır (`kills[].lastExemptFirstArrivalSeconds`,
`rehomes[].lastExemptFirstArrivalSeconds`; öldürmeden ya da aralık başından saniye; ölçüt değildir). Çıkış 0 yalnız eksik,
uyuşmazlık, hayalet ve (verildiyse) geç teslim 0 ise. Sınır: süre
denetimi her alıcıya ve her konuşmaya uygulanır, yani §1.3 madde 4'ün kapsamından (yeniden bağlananın resume kümesi dışındaki
konuşmalar `/sync` sınırına tabidir) daha katıdır; o ayrımı kaos sürücüsü (`m2-e2e`) kendi olay kaydıyla yapar.

`m2-e2e-cluster` eklemeleri: `--ledger` tekrarlanabilir (üretecin ve kanaryaların ledger'ları birleştirilir; istemciler ayrıktır,
aynı mesajın yolları toplanır). Süre denetimi mesajın **kapsamdaki** son ilk gelişine bakar (`lastScopedUtc`, yukarıda); muaf ilk
gelişler `exemptFromDeadline` altında ayrıca sayılır (mesaj, ilk geliş, oluşturmadan ya da saatini taşıyan öldürmeden en uzun süre).
Her `--kill` için `kills[]` o öldürmenin saatini taşıdığı geç mesajları, muaf ilk gelişleri ve öldürmeden önceki son saniyede
(`(t_kill − 1 sn, t_kill]`) oluşturulan mesajların yollara göre ilk gelişlerini verir (ölen düğümün son saniyesi). `--connection`
verilmezse bağlantı dizesi `YANKILOAD_CONNECTION`'dan okunur (komut satırında durmaması için).

## Yerel küme ve koşu sürücüleri (`yanki-cluster`, `m2-e2e-cluster`)

`server/tools/Yanki.Cluster` (`yanki-cluster`) ürün değildir. Bir komutla bir ila üç gerçek `yanki.exe` sürecini tek küme olarak
kaldırır ve madde 3–5'in koşularını sürer. `yanki.exe`, `yanki-wsload` ve `yanki-seed`'i aynı derlemenin kendi çıktı klasörlerinden
çalıştırır (`server/Yanki.slnx` derlenmiş olmalı; ölçüm koşuları `-c Release`). Yalnız Windows.

```powershell
cd server
dotnet build Yanki.slnx -c Release -m:1 -p:NodeReuse=false
$env:YANKILOAD_RUN_SECRET = …          # en az 32 karakter; kümenin ömrü boyunca aynı kalır
$c = 'tools\Yanki.Cluster\bin\Release\net10.0\yanki-cluster.exe'
& $c up --nodes 3 --users 20000 --seed:messages 5000000   # LocalDB örneği YankiE2E-e2e, veritabanı yanki_e2e
& $c status
& $c kill 1        # TerminateProcess
& $c start 1       # aynı kimlik ve portlar; hazır ve mesh bağlantıları kurulana kadar bekler
& $c stop 2        # düzgün kapanış: boşaltma, ölçü aleti dökümü, NodeBye
& $c load  --users 15000 --duration 20m          # madde 3
& $c chaos --users 15000 --duration 20m --kills 3 # madde 4
& $c down          # her şeyi kaldırır
```

**`up`.** SQL örneği varsayılan olarak kümenin adından türeyen, kullanıcıya ait LocalDB örneği `YankiE2E-<ad>`'dır (yoksa
oluşturulur), varsayılan veritabanı `yanki_<ad>` (`-` yerine `_`); iki küme aynı örneği ve veritabanını paylaşmaz. `YANKILOAD_CONNECTION`
başka bir örneği ve veritabanını adlandırır. `up` boş olmayan ve kendi işaret dosyasını (`.yanki-cluster`) taşımayan bir klasörü
reddeder; işaret dosyasını ve tanımı her şeyden önce yazar, oluşturduğu her şeyi oluşturur oluşturmaz tanıma ekler (yarıda kalan bir
`up`'tan sonra `down` neyi kaldıracağını bilir). Veritabanı yoksa oluşturulur (LocalDB'de dosyaları küme klasöründe) ve kümenin sahip
etiketiyle (veritabanı düzeyinde `yanki_cluster` genişletilmiş özelliği) işaretlenir; böyle bir etiket taşıyan var olan bir veritabanı
başka bir kümenindir ve `up` onu reddeder. Sonra
`yanki-seed run` tohumlar (`--users`, `--seed:<seçenek> <değer>` geçirilir). `--no-seed` tohumlamayı atlar ve yalnız `yanki-seed`'in
işaretini (`yanki_seed.state`) ve en az `--users` kullanıcıyı taşıyan var olan bir veritabanıyla çalışır; veritabanı yoksa, işaretsizse
ya da daha az kullanıcı taşıyorsa `up` nedenini söyleyip reddeder (çıkış 2; `down` o ana kadar oluşturulanı kaldırır). Her düğüme atılacak bir
kendinden imzalı sertifika (iki amaç: istemci ve sunucu kimlik doğrulaması) üretilir, PFX dosyası düğüm klasörüne yazılır; parolası
koşu sırrından türetilir ve düğüme yalnız ortam değişkeniyle (`YANKICLUSTER_PFX_PASSWORD`) verilir; her düğüm bütün düğümlerin parmak
izlerini sabitler, sertifika deposuna hiçbir şey girmez. Bağlantı dizesi de düğüme yalnız ortamla gider
(`YANKI_Database__ConnectionString`). Düğümler `Production` ortamında, `api` rolünde, `127.0.0.1` üzerinde boş portlarda, düz `ws`
ile, `DrainSeconds=0`, ölçü aleti dökümü açık (`Yanki:Realtime:InstrumentDumpPath`, her başlatmanın kendi dosyası) ve dosya logu
Information düzeyinde başlar (mesh bağlantı olayı 1600 oradan okunur). `--set <anahtar=değer>` her düğüme ek ayar verir. `up`,
her düğüm `/readyz` 200 dönene ve her mesh bağlantısı kurulana kadar bekler.

**İşlemci maskeleri** (§6): fiziksel çekirdek sırasıyla ilk dört çekirdek üretece, sonraki dört SQL'e (LocalDB Express en çok
dört çekirdek kullanır), kalanlar düğümlere bölünür; `--gen-cores`, `--sql-cores`, `--node-cores a-b/c-d/e-f` (fiziksel çekirdek
numaraları) ya da `--affinity none`. SQL maskesi yalnız kümenin kendi oluşturduğu LocalDB sürecine (`SERVERPROPERTY('ProcessID')`)
her koşunun başında uygulanır; paylaşılan bir örneğe dokunulmaz. Maskeler çekirdek ayırmaz: makinedeki başka iş yine orada koşar;
rapor bunu yazar. Tek düğümlü `load` koşusu düğümlere ayrılan bütün çekirdekleri alır.

**Maske süreç başladıktan sonra konur** (koşu kuranın bilmesi gereken). Araç düğümün, arama sürecinin ve üretecin maskesini
`Process.Start`'tan hemen sonra `ProcessorAffinity` ile verir, süreç oluşturulurken değil. İçerideki .NET çalışma zamanı işlemci
sayısını (`Environment.ProcessorCount`; iş parçacığı havuzu, sunucu çöp toplayıcısının yığın sayısı, arama yürüyüşünün yan yana
sayısı ondan türer) açılışında bir kez okur; o okuma maskeden önce olursa makinenin bütün mantıksal işlemcilerini sayar ve koşu
boyunca öyle kalır. Bu bir yarıştır, araç onu kapatmaz; M3'ün kayıtlı kümeleri bu düzenle alındı. Bir koşunun ne gördüğü raporda
okunur: üreteç `generator.runtime.processorCount` ve `gc.configuration.HeapCount`, düğüm `server.runtime.gcHeaps`, her düğümün ve
arama sürecinin dökümü `processorCount`; maskeninkinden büyükse o süreç bütün makineyi saymıştır.

**Küme tanımı** (`<klasör>\cluster.json`, `yanki-cluster/1`; klasör `%LOCALAPPDATA%\yanki-e2e\<ad>`, `--name`, `--root`). Sır
taşımaz; yerel yol taşıdığı için rapor değil çalışma dosyasıdır. İçinde: veritabanı adı, LocalDB örneği ve `up`'ın neyi oluşturduğu
(yalnız onlar silinir), bağlantı dizesinin ortam değişkeni adı; `secrets` türetme kuralları: kullanıcı `k`'nın oturum belirteci
`base64url(HMAC-SHA256(sır, "yanki-load-session/v1/" + k))`, düğümün PFX parolası `base64url(HMAC-SHA256(sır, "yanki-cluster-pfx/v1/" +
düğümKimliği))`; `users`: tohumlanan kullanıcı sayısı (sıra `0 … n−1`), ad kalıbı `load-{k:D6}`, büyük kanalların başlıkları
(`load-1k-0` …), tohumlama seçenekleri (kullanıcı kimliği `Welcome.userId`'den gelir); `affinity`: maskeler ve çekirdek düzeni;
`nodes[]`: indeks, düğüm kimliği, durum (`running`, `killed`, `stopped`, `exited`), süreç kimliği, başlama zamanı ve sayısı, `httpUrl`,
`wsUrl` (istemcinin uç listesi bunların sırasıdır), mesh portu, sertifika parmak izi, PFX, veri ve log klasörü, son dökümün yolu,
maske, mesh açık mı.

**`down`** her düğümü düzgün durdurur (60 sn'de durmayanı öldürür), `up`'ın oluşturduğu veritabanını düşürür, oluşturduğu LocalDB
örneğini (içinde başka veritabanı kalmadıysa) siler ve klasörü (PFX'ler, loglar, dökümler, koşu dosyaları) kaldırır; var olan bir
veritabanı ya da örnek hiçbir zaman silinmez. Bağlantı dizesi `down` anında kurulduğundan (`YANKILOAD_CONNECTION` o arada değişmiş
olabilir) düşürmeden önce veritabanı adı, veri kaynağı (`up`'ta yazılır) ve sahip etiketi tanımdakilerle karşılaştırılır; biri
tutmazsa hiçbir şey silinmez ve `down` 4 ile çıkar. Tanımı olmayan bir klasörü yalnız işaret dosyası varsa siler. `--keep-database`
veritabanının sahip etiketini kaldırıp (sonraki bir `up` onu var olan veritabanı olarak kullanır, düşürmez) yalnız tanımı siler;
`--keep-runs <klasör>` koşu klasörlerini önce oraya taşır.

### `load` (§1.3 madde 3)

Çalışan düğümleri düzgün durdurur, düğüm 0'ı tek başına ve mesh kapalı (tek düğüm) yeni bir dökümle başlatır, madde 3'ün
trafiğini sürer (varsayılanlar: `--users` = tohumlanan, en çok 15k; `--fanout-channel` ilk büyük kanal, `--fanout-rate 200`,
`--fanout-senders 50`, `--chat-rate 500`, `--warmup 2m`, `--duration 20m`, `--min-steady 20m`, `--ramp 500`,
`--source-addresses 127.0.0.1-127.0.0.16`; `--wsload:<seçenek> <değer>` doğrudan geçer), düğümü düzgün durdurup dökümünü okur.
Karar: `yanki-wsload`'ın geçerliliği ve denetimleri (yukarıda), artı dökümde 0 kuyruk taşması
(`yanki.realtime.delivery.queue_overflows`) ve 0 atılan çerçeve (`yanki.realtime.frames{direction="dropped"}`); döküm yoksa koşu
geçersizdir. Rapor (`yanki-e2e-load/1`): karar ve nedenler, koşullar (makine sınıfı, maskeler, SQL sürümü ve baskısı ile tohumlama
raporunun tablo boyutları), trafik, sunucu toplamları ve üretecin raporunun tamamı. Host, kullanıcı ya da adres adı yoktur. Çıkış: 0
geçti, 1 bir ölçüt kaldı, 3 geçersiz.

### `chaos` (§1.3 madde 4)

Bütün düğümleri yeni dökümlerle başlatır; üreteç (`--users`) ve kanaryalar (`--canaries 30`, `--canary-chat-rate 2`, kanaryalar
üretecin kullanıcılarından sonraki sıralardır) ilk bağlantılarını `o mod n` ile düğümlere eşit dağıtır. Kanarya süreci üretecin
rampası bitince başlar: bir kanaryanın, bir üreteç istemcisinin ilk `/sync`'inden önce oluşturduğu mesaj o istemci için tarihçedir,
ledger ise yalnız istemcinin bir şey aldığı konuşmaları listeler (birleştirilen ledger'larda denetim penceresi bu yüzden en geç
trafik başlangıcından açılır). Zamanlama kanaryaları ikinci bir `yanki-wsload` sürecidir (ledger ve aynı saat gerekir); gerçek
`@yanki/core` aşağıdaki yolcularla koşunun içindedir. Kararlı durumda `--kills` (3) **sayılan** öldürme yapılır:

- **An.** Her öldürme, önceki yuvaya dönüşün sonundan (ilkinde kararlı durum başından) `--min-gap` (10 sn) sonra, kalan kararlı
  süreyi kalan öldürmelere bölen bir aralıkta tohumlu rastgele bir andadır (`--seed`, raporda; verilmezse rastgele seçilir ve yazılır).
  Öldürme başına `40 sn + --rehome-spread + 20 sn`'lik pay kalmadıysa öldürme yapılmaz ve koşu eksik öldürmeyle geçersiz olur.
  Sayılmayan bir öldürmeden sonra döngü süre kaldıkça bir öldürme daha dener (en çok `3 × --kills` deneme).
- **Düğüm.** Durum dosyalarına göre, bağlı kanaryaların en az üçte birini ve en az bir sıcak kanal göndericisini taşıyan çalışan
  düğümler arasından tohumlu rastgele seçilir; böyle düğüm yoksa en çok kanaryalı olan öldürülür ve koşu geçersizdir. Seçim iki
  sürecin de en çok 1 sn eski durumuyla yapılır (5 sn'ye kadar yeniden okunur); kanarya süreci varken kanarya durumu yoksa ya da hiç
  kanarya bağlı değilse yerleşim şartı sağlanmamıştır.
- **Denge.** Aynı durumdan: çalışan her düğüm üretecin `--users / n` istemcisinin %80–%120'sini taşıyorsa öldürme sayılır;
  taşımıyorsa öldürme yine yapılır ve değerlendirilir, raporda "sayılmadı" diye durur ve `--required-kills`'e katılmaz. Rapor her
  öldürmede düğüm başına dağılımı verir (`kills[k].spread`).
- **Öldürme.** `t_kill` = `TerminateProcess`'ten hemen önceki damga (QPC ve UTC); sürecin çıktığı an da yazılır. Düğüm
  `--restart-delay` (0) sonra aynı kimlik ve portlarla yeniden başlatılır; hazır (`/readyz`), `cluster_nodes`'ta yeniden başlatmadan
  sonraki heartbeat'i, bütün mesh bağlantıları kurulmuş (log olayı 1600) anları damgalanır.
- **`t_recovered`.** Bunlara ek olarak iki istemci sürecinde de yeniden bağlanan ve kurtaran istemci kalmamış ve `t_kill + 11 sn`
  geçmiş olduğu ilk an (10 sn teslim sınırı o an karara bağlanmıştır). Yeniden başlatılan düğüm hazır olmazsa, başlarken çıkarsa,
  `cluster_nodes`'ta `t_kill + --recover-timeout` (120 sn) içinde görünmezse, mesh bağlantıları kurulmazsa ya da `t_recovered` o
  süre içinde gelmezse öldürme kalır: öldürme döngüsü durur, koşu değerlendirmeye geçer ve kalır (eksik kalan öldürmeler koşuyu
  geçersiz yapmaz).
- **Yuvaya dönüş.** `t_recovered`'dan hemen sonra sürücü iki istemci sürecine `--control` dosyasıyla `k` numaralı yuvaya dönüşü
  ister (yukarıda, "Kaos sürücüsü için üç dosya"): ilk ucunda olmayan istemciler `--rehome-spread` (60 sn) içine düzgün dağılarak
  ilk uçlarına döner; aralık, iki süreç isteği uyguladığını bildirip hiçbir istemci yuvaya dönmekte, yeniden bağlanmakta ya da
  kurtarmakta kalmayınca biter. Bu `--rehome-spread + --recover-timeout` içinde olmazsa kimin takıldığı karar verir (lider kararı
  R2): üretecin hiç kapatmadığı istemciler (`rehomeUnclosed`) aracın kusurudur ve koşuyu sayısıyla **geçersiz** yapar; kapanmış ve
  hâlâ yeniden bağlanan ya da kurtaran istemciler ürünündür ve koşu **kalır** (ikisi de `rehomes[].unclosedAtTimeout` ve
  `movingAtTimeout`'ta). Yuvaya dönüş görevinde yakalanan her istisna sayılır (`rehomeFaults`), raporlanır ve koşuyu geçersiz yapar;
  istemciyi yuvaya dönüyor olarak bırakmaz. 60 sn, 15k istemcinin üçte
  birini saniyede ~80 bağlantıyla taşır; bir dalganın (5.000 istemci birkaç saniyede) çok altındadır. Rapor her aralığın başını,
  süresini, öncesi ve sonrası dağılımı, taşınan istemcileri ve kapanıştan yeniden bağlanmaya ve `/sync`'e süreleri verir (`rehomes[]`).

**Yolcular** (lider kararı 5; T12 buna göre değişti). `--probe <chat-probe.mjs>` verilirse (`pnpm --filter @yanki/chat-probe
build` çıktısı; `node` makinededir) sürücü kanaryalarla birlikte `chat-probe`'u yolcu kipinde başlatır: `--passengers` (20) gerçek
`@yanki/core` istemcisi, kanaryalardan sonraki kullanıcılar, ilk uçları `k mod n`, çiftler (10) kendi DM'lerinde üyeleri sırayla
`--passenger-rate` (çift başına 1 msg/s; kullanıcı başına gönderim bütçesinin çok altında) yazışır. Yolcular kimseyi öldürmez ve
yuvaya dönmez; sürücünün öldürmelerini yaşar. Sürücü kararlı durum + `--settle` bitince (üretecin `closing` evresi) durdurma
dosyasını öldürmelerle (düğüm, UTC) yazar; yolcular gönderimi bırakır, yakınsar (outbox boş, motor boşta, DM'nin su işareti sunucunun
son `seq`'inde; `--settle-timeout-ms` 60 sn) ve her istemcinin deposu sunucunun tarihçesiyle karşılaştırılır (probe'un iki kullanıcılı
denetimi: eksik, fazla, kimlik uyuşmazlığı, depoda çift, imleç, kaybolan/çift/sırasız/tam bir kez çözülmeyen gönderim, çiftin
göndermediği mesaj). Yolcu raporu bunlara istemci başına yeniden bağlanma sayısını ve hangi öldürmelerde öldürülen düğümde olduğunu,
öldürme başına öldürülen düğümdeki yolcu sayısını ekler. `--probe:<seçenek> <değer>` doğrudan geçer (ör. `--probe:fault
drop-peer-message`: ilk yolcunun deposu DM'sinden bir mesajı sessizce kaybeder; denetimin kalması gerekir). `--probe` yoksa rapor
yolcuların koşmadığını yazar.

Koşu bitince düğümler düzgün durdurulur (dökümler), `yanki-seed audit` iki ledger'la, `--deadline-seconds 10`, her `--kill` ve her
yuvaya dönüşün başıyla (`--rehome`) koşar. Sürücünün kayıtları `driver.json`'dadır (`yanki-e2e-chaos-driver/1`); `yanki-cluster
chaos-verdict --run <klasör>` koşuyu klasördeki dosyalardan yeniden değerlendirir. Değerlendirme:

- **Etkilenen istemci**: olay dosyasında `t_kill` anında öldürülen düğümde açık bağlantısı olan her istemci. Yeniden bağlanma =
  `t_kill` → sonraki bağlantının `Welcome`'ı, Hello resume kümesi taşıdıysa `ReplayComplete`'i; ≤ 5 sn, her etkilenen istemci;
  eksik `Welcome` ya da `ReplayComplete` kalır. `/sync` = `t_kill` → yeniden bağlanmadan sonraki ilk `/sync`'in son baytı, 200 ile;
  ≤ 15 sn, ayrı raporlanır. Üreteç ve kanaryalar ayrı dağılımlarla (adet, p50, p99, en büyük). Yuvaya dönüş aralığının istemcileri
  o aralıkta `Rehome` türüyle kapananlardır; kapanıp geri gelmeyen istemci koşuyu bırakır. Yuvaya dönen istemci yeniden bağlanan
  istemcidir (lider kararı R6): kendi kapanışından `Welcome` ve oynatma ≤ 5 sn, `/sync` yanıtı ≤ 15 sn; aşım, eksik
  `ReplayComplete`, eksik ya da 200 dönmeyen `/sync` koşuyu bırakır ve yuvaya dönüş başına raporlanır.
- **10 sn teslim**: denetimin `kills[k].deadlineViolations`'ı 0 (kapsam: hayatta kalan düğümlerdeki alıcılar bütün konuşmalarında,
  yeniden bağlananlar ve yuvaya dönenler yalnız resume kümelerinde; küme dışı teslimler `exemptFromDeadline` ve öldürme başına
  `exemptFirstArrivals` ile ayrı, muaf ilk gelişlerin en geçi `kills[k].delivery.lastExemptFirstArrivalSeconds` ve
  `rehomes[r].lastExemptFirstArrivalSeconds`'ta, ölçüt değil); hiçbir öldürmenin saatini taşımadığı mesajlarda da geç teslim 0. Ölen
  düğümün son saniyesinde oluşturulan mesajların yolları `kills[k].delivery.lastSecondFirstArrivalsByPath`'tedir.
- **Pencere dışı canlılık**: iki sürecin zaman çizelgesi toplanır; kararlı durum başından kararlı durum sonu + `--settle`'a kadar,
  hiçbir `[t_kill, t_recovered]` penceresine dokunmayan 100 ms'lik dilimlerde yakalama 0, HTTP doldurma 0, boşluk doldurma payı
  ≤ %0,01. Bir yuvaya dönüş aralığına dokunan dilimde yalnız taşınan istemciler muaftır (lider kararı R3): orada taşınmayan
  istemcilerin zaman çizelgesi (`unmovedTimeline`) sayılır (`livenessOutsideIntervals.ofWhichInRehomeIntervals`). Öldürülmemiş bir
  düğümde kendiliğinden kopan bağlantı (`strayDrops`) da kalır.
- **Üretecin denetimleri** (lider kararı 2; iki süreç): aralıkların dışında gönderim hatası ya da zaman aşımı varsa koşu kalır.
  Başarısız bir gönderim bir öldürme aralığındadır, amaçlanan anı o aralıktaysa (zaman kapsamı: öldürme her düğüme dokunur) ya da
  öldürme geldiğinde yanıtsızsa ve öldürülen düğüme gönderildiyse. Bir yuvaya dönüş aralığı yalnız kendi istemcilerini, o aralıkta
  taşınanları, muaf tutar (lider kararı R3): gönderim o istemcilerden birinindir ve amaçlanan anı aralıktadır ya da aralık
  başladığında yanıtsızdır; başka bir istemcinin aynı andaki hatası aralık dışındaymış gibi koşuyu bırakır. Aralıkların içindekiler
  öldürme ve yuvaya dönüş başına raporlanır (`inInterval`). Bilinmeyen yoldan teslim ve etkilenen kümelerin dışındaki bir istemcinin
  kurtarma `/sync` hatası (o istemcinin bir öldürme aralığı içinde değilse) koşuyu bırakır; yuvaya dönen istemcinin kurtarma `/sync`
  hatası da bırakır (hiçbir şey öldürülmedi; `outsideIntervals.recoverySyncFailuresOfRehomedClients`). `RATE_LIMITED` alan WS
  gönderimi aynı kuralla bir aralığa düşer: aralık içindekiler aralık başına sayılır (`inInterval.rateLimitedSends`), yargılanmaz;
  aralık dışındakiler, yerleştirilemeyen WS yanıtları, her HTTP 429 ve yolcuların `RATE_LIMITED`'i koşuyu başarısız yapar (dördüncü
  blok kararı 4, yukarıda "Aralık içindeki `RATE_LIMITED`"). Kırpılmış HTTP doldurma varsa koşu geçersizdir. Hız (yalnız üreteç süreci;
  kanaryaların hızı raporlanır, `judged: false`): akış başına `Ack` almış gönderimler ile gönderenin bağlantısı kopuk olduğu için
  atlananların toplamı, kararlı süreye bölününce hedefin %1'i içinde değilse koşu geçersizdir. `--min-steady` kaosta geçerlilik
  değildir.
- **Üretecin duruşu** (lider kararı 2, 2026-11-30, ve aracın uygulaması; yukarıda "§1.3 madde 4"): doygunluk raporlanır
  (`generatorStops.saturationReported`), yargılanmaz. (b) Aralıkların dışında en büyük gecikmesi ≥ 1 sn olan kararlı saniye koşuyu
  geçersiz yapar (`generatorStops.processes.<süreç>.stopsOutsideIntervals`). (c) Öldürme ve yuvaya dönüş başına 5 sn ve 15 sn
  sınırının aşımı (`exceedancesInIntervals`: aralık, süreç, sınır, aşım, sürecin o aralıktaki en büyük gecikmesi) gecikme aşımdan
  küçükse başarısızlık, değilse geçersizliktir; aynı istemcilerin eksik `Welcome`, `ReplayComplete` ya da `/sync`'i varsa
  başarısızlıktır. Aralık başına en büyük gecikme `generatorStops.processes.<süreç>.intervals`'tadır; `source` dilim başına olay
  dosyasından mı, raporun kararlı durum en büyüğünden mi okunduğunu söyler.
- **İlk `/sync` ve denetimin kapsamı** (lider kararı 2, üçüncü blok, ve dördüncü blok kararı 3; kural `ClientStartRule`, nedene göre). Üreteç hiç
  karşılanmayan istemcinin son denemesinin nedenini (`connections.neverWelcomedBy`) ve ilk `/sync` hatasını (`errors.initialSync:<durum>`)
  yazar. **Başarısızlık** (sunucunun yanıtı ya da yanıtsızlığı; büyüklüğü olmayan sayım gibi gecikme ne olursa olsun koşuyu bırakır):
  HTTP durum koduyla biten ilk `/sync`; istemcinin 30 sn'si içinde yanıt almayan ilk `/sync` (`initialSync:timeout`); hata çerçevesiyle
  geri çevrilen `Hello` (`errors.hello:<kod>`, `UNAUTHENTICATED` dışında; karşılanmayan istemcide de sonradan karşılanan istemcide de:
  "geri çevrilen `Hello` olmamalı", ilk blok kararı 6(b)) ve açık soket üzerinde 30 sn'de `Welcome` almayan istemci
  (`helloUnanswered`). **Geçersizlik** (istemcinin kendi nedeni ya da aracın ayıramadığı): bağlanamayan istemci (`connect`: kendi
  portu, taşıması ya da dinleyen yok), yanıttan önce kapanan soket (`helloClosed`), `UNAUTHENTICATED` (`auth`: aracın belirteci mi
  sunucunun oturum denetimi mi, ayrılamaz), taşıması biten ilk `/sync` (`initialSync:0`; m2-stab3'ün bir rampasında üretecin port
  çakışması, `AddressAlreadyInUse`) ve nedeni yazılmamış eski rapor. Bu sınıflama kuraldır (dördüncü blok kararı 3): istemcinin
  30 sn'si içinde yanıtlanmayan `Hello` ve ilk `/sync` başarısızlıktır. Geçersizlik başarısızlığın önüne geçer ama ikisinin nedenleri de raporda durur. Kayıt defteri bir istemciyi ancak
  karşılanmış ve ilk `/sync`'ini okumuşsa denetime alır; rapor denetimin kaç
  istemciyi kapsadığını yazar (`lossAuditCoverage`: `clientsCovered` / `clientsInLedgers`, `complete`) ve kayıp ile 10 sn satırları
  yalnız denetimi bütün istemcileri kapsayan koşuda "sağlandı" olabilir (`lossLineMet`, `deadlineLineMet`). Denetimin dışında kalıp
  istemci raporlarının açıklamadığı istemci varsa koşu geçersizdir.
- **Kayıp**: denetimin eksik, kimlik uyuşmazlığı ve hayalet sayıları 0 (öldürme ve yuvaya dönüş aralıklarında da). Tel çiftleri
  (`serverDuplicates`, her yol) öldürme ve yuvaya dönüş başına sayılır ve raporlanır (`inInterval.wireDuplicates`), ölçüt değildir;
  aralıkların dışında 0 olmalıdır (`outsideIntervals.wireDuplicates`).
- **Yolcular**: yakınsamayan ya da deposu sunucuyla tutmayan yolcu koşuyu bırakır; hiçbir sayılan öldürmede öldürülen düğümde yolcu
  yoksa, yolcu raporu yoksa ya da yolcu süreci geçersiz bittiyse koşu geçersizdir.
- **Geçerlilik**: en az `--required-kills` (3) sayılan öldürme; her sayılan öldürmede yerleşim şartı; port tükenmesi 0 (iki
  süreç); üretecin duruşu (yukarıda; doygunluk değil); yuvaya dönüş görevinde istisna 0 (`rehomeFaults`, iki süreç); yukarıdaki
  kırpılma ve hız şartları; yolcular. `RATE_LIMITED` geçerlilik şartı değildir (dördüncü blok kararı 4; yukarıda).

Rapor (`yanki-e2e-chaos/2`): karar, nedenler, tohum, koşullar, trafik, öldürme başına zamanlar (`t_kill`'den saniye), sayılıp
sayılmadığı, dağılım, yerleşim (yolcular dahil), istemci dağılımları, aralık içi hatalar ve tel çiftleri ve teslim; yuvaya dönüşler;
aralıklar dışı sayılar; üretecin denetimleri; pencere dışı canlılık; gecikmenin aralıklara göre bölünmesi ve üretecin duruşu;
kayıp denetiminin tamamı; yolcu raporu; düğüm başına son başlatmanın döküm toplamları (çalışma zamanı özeti, `runtime`: çöp
toplama kipi, sayıları, toplam duraklama ve en uzun beş duraklama, bellek, iş parçacığı havuzu, duruş algılayıcının en büyük
gecikmeleri; oturum araması ve oturum sonu yoklaması ölçüleri, `sessionLookups`: adı `yanki.identity.session_` ile başlayan her seri); iki üretecin raporları. Koşu biterken her düğümün son dökümü (`node-<i>-dump.json`) ve tohumlama
raporu (`seed-report.json`) koşu klasörüne kopyalanır, maskeler `driver.json`'a yazılır: `chaos-verdict` koşullar ve sunucu
toplamları için bunları okur, kümenin o anki hâlini değil (dosya yoksa rapor bunu yazar). Kümenin kendi LocalDB örneğinde koşu
klasörüne SQL'in kendi kaydı da yazılır (`sql-connectivity.txt`: koşu başından beri bağlantı halka tamponu `RING_BUFFER_CONNECTIVITY`
ve hata günlüğü; Bulgu 4): bir açılış hatasını düğümün olay 1091'i istemci tarafından, bu dosya sunucu tarafından adlandırır. LocalDB
`xp_readerrorlog`'u reddettiği için ("Failed to open loopback connection") hata günlüğü, örneğin adlandırdığı dosyadan
(`SERVERPROPERTY('ErrorLogFileName')`, aynı makine) koşu başından itibaren okunur. Ham dosyadır, yerel hesabın adını taşıyabilir,
commit'lenmez; karar onu okumaz: yazılamazsa rapor nedenini `remarks`'ta söyler, koşu bundan geçersiz olmaz (dördüncü adımda
`3d14d27` ile; önceden geçersizdi. Lider onayladı: `docs/m2-measurements.md`, madde 4'ün üçüncü kümesi, "İnceleme turundan çıkan
noktalar: liderin kararları" 2). Kayıtlı bir kümede dosyası yazılamayan koşu kayıtta adıyla belirtilir.

### `data` (§1.3 madde 5)

Yalnız bir düğüm adresi ve koşu sırrı ister; düğüm ve veritabanı başka makinede olabilir (500M koşusu: yalnız düğüm SQL'e ulaşır,
üreteç burada). Komut başına bir evre: `history-warm` (500 istek/sn, yalnız geçmiş), `history-cold` (aynısı `--http-distinct` ile),
`sync-periodic` (bağlantı sayısı / 600 sn) ve `sync-wave` (bağlantıların üçte biri / 8 sn); `--rate` ezer.

```powershell
& $c data --node http://node.corp.example:8080 --users 20000 --phase history-warm --duration 5m
& $c cold-cache --database yanki_load      # SQL tarafındaki adımı yazar, çalıştırmaz
& $c data --node http://node.corp.example:8080 --users 20000 --phase history-cold --duration 5m
& $c data --node http://node.corp.example:8080 --users 20000 --phase sync-periodic --duration 10m
& $c data --node http://node.corp.example:8080 --users 20000 --phase sync-wave --duration 5m
```

**Soğuk önbellek adımı** yük aracının parçası değildir: SQL'e ulaşan makinede, düğüm durdurulmuşken, soğuk koşudan hemen önce
`deploy/lab/Clear-YankiSqlCache.ps1 -Server <örnek> -Database <ad>` çalıştırılır (yalnız Windows kimlik doğrulaması). Betik ne
çalıştıracağını yazar, onay ister (`-WhatIf` hiçbirini çalıştırmaz; hiçbir şeyi değiştirmeyen `-ReadsOnly` sormaz) ve çalıştırır. Varsayılan adım **veritabanı kapsamlıdır**: önce
`yanki-seed` işaret tablosu `yanki_seed.state` denetlenir (yoksa başka hiçbir şey çalışmadan durur), sonra veritabanının arabellekteki
sayfa sayısı yazılır, `CHECKPOINT`, veritabanı `SET OFFLINE WITH ROLLBACK IMMEDIATE` (o veritabanındaki oturumlar biter) ve `SET
ONLINE`, sayfa sayısı yeniden yazılır (yalnız o veritabanının sayfaları düşer; örnekteki başka veritabanlarının önbelleği yerinde
kalır) ve okuma sayacı yazılır (veritabanı çevrimiçi olunca sayaç sıfırdan başlar). Veritabanında
`ALTER` ve `VIEW SERVER STATE` yetkisi ister. Örneğin bütün arabelleğini boşaltmak (`CHECKPOINT` + `DBCC DROPCLEANBUFFERS`, sysadmin)
yalnız `-WholeInstance` ile ve yalnız adanmış bir SQL Server içindir, başka projelerle paylaşılan sunucuda kullanılmaz. Düğüm
başlatıldıktan sonra, koşudan hemen önce `-ReadsOnly` veritabanının bellekteki sayfa sayısını ve okuma sayacını yazar (ikisi de
kayda geçer); koşudan sonra `-ReadsOnly` sayacı yeniden yazar: farkın geçmiş isteği sayısına bölümü istek başına fiziksel okumadır. Veri boyutu, sayfa doluluğu ve indeks derinliği
`yanki-seed report` ile her koşuyla kaydedilir. 16 binden çok WS bağlantısı tek bir yerel adresten tek bir uzak uca açılamaz:
uzak düğümde `--source-addresses` makinenin kendi adresleriyle verilir ya da `--users` düşürülür (HTTP isteği rastgele bir istemcinin
belirteciyle gider; `/sync` dilimi üyelik dağılımından gelir).

### M3 eklemeleri (`m3-measure`, 2026-12-01)

**P14.** (b) Üretecin olay dosyası (`yanki-wsload-events/2`, alan eklendi) istemci başına aldığı her `ResyncRequired`'ı
`r`: `[an, uç, kapsadığı konuşma sayısı]` olarak taşır (0 = tam). (c) Kaos kararı bunları aralıklara yerleştirir
(`ResyncRule`): öldürme aralığı içindeki her istemcinin resync'i zamanla, yuvaya dönüş aralığındaki yalnız taşınan istemcininki
aralık içi sayılır ve aralık başına raporlanır (`outsideIntervals.resyncRequiredInside`); aralık dışındaki her biri geçerli
koşuyu **başarısız** yapar, raporun sayısının olay dosyasının yerleştirdiğinden fazla olması da (P14'ten önce yazılmış dosya)
başarısızdır. (d) `up` kümenin kendi LocalDB veritabanını `AUTO_CLOSE OFF` ile bırakır (`YANKILOAD_CONNECTION`'ın adlandırdığı
bir sunucuya dokunmaz); `load` raporu üretecin başında ve sonunda veritabanının önbellek durumunu yazar (`sqlCache`:
`AUTO_CLOSE`, arabellekteki sayfası, plan önbelleğindeki planı). Kayıt önbellek koşulunu buradan okur.

**`yanki-seed --m3-shape`** (dalga 1'in önce/sonra çiftinin uç verisi, P20 (ag)): her mesaj eksik bir tepki özeti taşır
(`[["👍",2,"<ilk tepki verenin kimliği>"]]`: iki tepki veren, biri listede) ve `reactions`'ta iki satırı vardır, yani geçmiş
sayfasının her satırı "benim tepkim" aramasını yapar ve `myReactions` zarfına girer; konuşma içinde `seq % 3 = 1` olan mesaj
köktür, öteki ikisi o konuşmanın en son köküne yanıttır (mesajların üçte ikisi); yanıtı olan her kökün `thread_meta` satırı
tohumlamanın sonunda tek bir küme ifadesiyle yazılır. Mesaj evresinin içinden sürdürülemez (yanıtın kökünün kimliği yalnız onu
yazan süreçtedir).

**`rev` trafiği** (`yanki-wsload`, §6 "Sıcak yol"; hepsi fan-out kanalında, `--fanout-channel` ister):
`--reaction-rate n` saniyede n tepki (kanalın rastgele bir üyesi, en son onaylanmış 256 fan-out mesajından biri, sekiz emojiden
biri; aynı üye–mesaj–emoji üçlüsünde ekleme ve kaldırma sırayla), `--edit-rate n` saniyede n düzenleme (aynı mesajlardan birini
göndereni düzenler), `--react-burst-at t` kararlı durumun t'nci anında kanalın her üyesi en son mesaja (`--react-burst-window`,
10 sn) içinde düzgün rastgele bir anda bir kez tepki verir (🔥, sürekli akışta yok: her biri eklemedir), `--reconnect-at`
dalgası (madde 4'ünkü gibi) `rev` trafiği sürerken. Ölçülen: tepki ve düzenleme akışlarının ack süresi; bir değişikliğin
amaçlanan anından her alıcıda `MessageChanged`'in çözümlenmesine (canlı yol; `(mesaj, rev)` ack'ten eşlenir, ack'ten önce
gelen teslim bekletilir); istemci `rev` su işaretini canlı ve oynatılan `MessageChanged`'den tutar ve sonraki `Hello`'nun
`sinceRev`'inde gönderir; yeniden bağlanma ya da `ResyncRequired` sonrası `/sync`'te `lastRev`'i ilerlemiş her konuşmayı
`/changes` sayfalarıyla okur (istek sayısı, süre ve değişiklik sayısı: "`/changes` yükü"). Evreler amaçlanan ana göre ayrılır:
patlama `[t, t + pencere + 20 sn)`, dalga `[t, t + 60 sn)`, kalanı sürekli evre; her evrenin fan-out ve sohbet ack p99'u
(< 30 ms) ve fan-out canlı teslim p99'u (< 150 ms) ayrı denetimdir (`rev.<evre>.…`), biri kalırsa koşu kalır. Dalga evresinin
içindeki tel çiftleri sayılır (`rev.wireDuplicatesInWave`), dışındakiler yine başarısızdır. Rapor: `generator.rev` (evre başına
hızlar, ack ve teslim dağılımları, `ResyncRequired`, üretecin kendi zamanlama gecikmesi `generatorLagMs`, gönderimin yazıldığı
andan sayılan ack `fanoutAckFromWriteMs` ve `chatAckFromWriteMs`), `streams.reaction` ve `streams.edit`. Bu üç sayı raporlanır,
yargılanmaz: ack süresi amaçlanan andan sayıldığı için üretecin geç kaldığı bir evrede (dalga: binlerce yeniden bağlanma üretecin
kendi işlemcilerinde) gecikmesi ack'e girer; yazmadan sayılan ack düğümün ve telin payıdır. Yargılanan ack, geçerlilik kuralı,
karışım ve zamanlama değişmedi. Konsol her evre için ack p99'unu, gecikmenin p99'unu ve en büyüğünü, yazmadan sayılan ack p99'unu
yazar.

**Patlama evresindeki `RATE_LIMITED`** (`docs/m3-plan.md` P20 (hi) kararı 1). Patlama kanalın teslim bütçesini yapısı gereği aşar
(1.004 üyeli kanalda 10 sn'de 1.004 tepki, kanalın sürekli trafiğinin üstüne; `LargeConversationDeliveriesPerSecond` / üye sayısı);
sınırlayıcının reddi orada ürünün tasarlanmış yanıtıdır. `--react-burst-at` verilmişse, isteğinin amaçlanan anı patlama evresine
düşen ve üretecin kendi isteğine (`rid`) eşleyebildiği WS `RATE_LIMITED` türüne göre sayılır ve raporlanır, yargılanmaz
(`errors.wsRateLimitedInBurst`: `total`, `fanout`, `chat`, `reaction`, `edit`; `wsRateLimited`'in parçasıdır). Evrenin dışındaki
her WS `RATE_LIMITED`, bir isteğe eşlenemeyen her WS yanıtı ve her HTTP 429 koşuyu eskisi gibi başarısız yapar; denetimin adı
saydığını söyler: `rateLimited.outsideBurst` (patlama yoksa `rateLimited`). Bütçe reddi ile sıra reddini üreteç ayıramaz (ikisi de
aynı koddur): düğümün koşu sonu dökümündeki `request_queue` retleri (bağlantının sırası dolunca gelişte reddedilen istek, düğümün
kendi gecikmesidir) koşu boyunca **0 olmalıdır**; bu, koşunun mühendisinin dökümde baktığı denetimdir, araç onu yargılamaz.

**Arama süreçleri** (`yanki-cluster search up [--count 2] [--search-cores a-b] [--ready-timeout 4h]`, `search down`,
`search status`): kümenin klasöründe her biri kendi indeks dizini olan `search` rolünde süreçler (mesh kapalı; SQL'den beslenir,
yükte sorgu almaz); ilk açılış indeksi SQL'den kurar, `up` hazır olana kadar bekler. `load --search` çalışmayanı başlatır,
koşunun başında ve sonunda `search_nodes` satırlarını (hazır, belge, besleme gecikmesi, indeks boyutu) rapora yazar
(`search`) ve koşu sonunda biri durmuşsa koşuyu geçersiz sayar.

`search up --mesh on` arama süreçlerini sorgu alır yapar (arama adımı): api düğümü ve arama süreçleri mesh açık başlar ve
birbirlerinin sertifikalarına izin verir (`SearchMesh`, küme tanımında kalır; `--mesh off` geri alır). Api düğümü arama
süreçlerine yalnız mesh açık ve onların sertifikaları izin listesindeyken başlamışsa ulaşır: `search up --mesh on` arama süreçleri
hazır olduktan sonra duran api düğümlerini başlatır; çalışan bir api düğümü başlangıcının ayarlarıyla kalır, araç onu adıyla yazar
ve `stop` ile `start` gerekir. Araç çalışan bir api düğümünü mesh kapalı başlamışsa ya da bu `search up` arama süreci eklediyse veya
`SearchMesh`'i değiştirdiyse adıyla yazar (eklenen sürecin sertifikası çalışan düğümün izin listesinde yoktur) (`m3-tools`'tan önce duran düğüm de başlatılmıyordu, arama adımında `search up --mesh on`'dan sonra
`start 0` koşuldu).

**SQL'in işlemci sınırı** (`--sql-cores`, `de2bb23`'ten beri): LocalDB `ALTER SERVER CONFIGURATION SET PROCESS AFFINITY`'yi hatasız
kabul eder ama uygulamaz (`affinity_type` `AUTO` kalır) ve dışarıdan konan süreç maskesini bir dakika içinde geri alır. Araç SQL
sürecini yakınlık sınırı olan kendi iş nesnesine (job object) koyar: sınırı çekirdek uygular, süreç yaşadıkça sürer. `load`
koşunun sonunda süreç maskesini ve SQL Server'ın kendi görüşünü (`process_physical_affinity`) okur, tutmayan koşu geçersizdir
(`sqlAffinityAtEnd`). İş nesnesi süreci ilk sınırlamadan sonra bırakmaz ve iç içe bir iş üstündekinden geniş olamaz: var olan bir
kümenin SQL maskesi değişecekse (`cluster.json`'da `affinity.sql`) önce kümenin kendi örneği `sqllocaldb stop <örnek>` ve
`sqllocaldb start <örnek>` ile yeniden başlatılır; yoksa yeni maske eskisiyle kesişen işlemcilerde kalır ya da hiç tutmaz.

**Arama ölçümünün nüfusu ve indeksi** (`yanki-seed`): `--index-only` her şeyi yazar ama mesajları yazmaz (konuşmaların `last_seq`'i
planlanan sayıdır); `--heavy-users n` son sıralara 10.000–20.000 (eşit aralıklı, ikisi dahil) üyelikli kullanıcılar, `--over-limit-users n`
20.001 üyelikli kullanıcılar ekler (yalnız grup ve kanallarda; olağan çekilişe katılmazlar, sıfır verilince plan değişmez).
`yanki-seed index --index-dir <dizin> [--rows-per-second n] [--feed-batch n] [--report f]` böyle bir tohumun indeksini ürünün
`SearchRebuilder`'ıyla kurar: tarama `messages` yerine üretilen mesajları okur (zaman sırasında; konuşma, kalan mesaj sayısıyla
orantılı bir Fenwick ağacından çekilir ve tam `last_seq`'inde biter; gövde arama ön çalışmasının `RealisticText`'i; kimlik
milisaniye + konum, UUIDv7 düzeninde), yakalama ve sonraki besleme SQL'i okur. Hız ürünün uygulama yolunun hızıdır (tek iş
parçacığı; geliştirme makinesinde boşta ~32.000, yükte ~21.000 belge/sn).

**Dosya mesajlı indeks ve tanı ölçümleri** (`m4-search-files`, T15). `yanki-seed index … --file-fraction x` üretilen mesajların
x kadarını dosya mesajı yapar: mesaj üretilen gövdesini açıklama olarak korur (indeksin metni dosyasız kurulumla aynıdır; var
olan sorgular aynı şeyle karşılaştırılır) ve bir (%70), iki (%20) ya da üç (%10) ek taşır; ad küçük bir dosya sözcükleri
listesinden bir–üç sözcük, bir ayırıcı (`_`, `-`, boşluk, `.`), bazen bir yıl ya da sayı ve bir uzantıdır
(`Toplantı_tutanak_2026.docx`); hepsi tohumdan ve konumdan belirlenimcidir. Rapor `fileMessages`'ı yazar.
`yanki-seed search-bench --index-dir <dizin> --mix <dosya> [--users 200] [--rounds 3] [--limit 20] [--report f]` bir sorgu
karışımını ürünün indeksine süreç içinde, ürünün `SearchAsync`'iyle ve kullanıcının ürünün `SqlSearchScopeReader`'ının okuduğu
kapsamlarıyla (kullanıcı başına bir kez, zamanlamadan önce) sorar; istekler tek tek koşar, ilk tur ısınmadır. Karışım
`yanki-searchbench product-mix`'inkidir, isteğe bağlı `"has": "file"` alanıyla; `in` kullanıcının en çok mesajlı görünür
konuşması, `from` onun başka bir üyesi, `recent` derlemin son 30 günüdür. Yazdığı, satır başına p50/p99/en çok ve sayfa
başına ortalama sonuçtur; api düğümünün işi (yetki okuması, HTTP) içinde değildir. `yanki-seed feed-bench [--prepare-files n]
[--pages 40] [--limit FeedBatchSize] [--rounds 5]` mesajlarını yazmış bir tohumda arama beslemesinin yeniden kurma okumasını
(ürünün ifadesi) sayfa sayfa ölçer; `--prepare-files n` bir kez en eski n metin mesajını birer bağlı ekli dosya mesajı yapar,
böylece baştaki sayfalar dosyalı, sonrakiler dosyasızdır. İkisi de tanı içindir, kayıt değildir.

**Arama trafiği** (`yanki-wsload search --url <api http> --ws <api ws> --users <tsv> --mix <json> --out <rapor>`): açık döngü
`GET /api/v1/search` (`--rate 20`, `--warmup`, `--duration`, `--heavy-share 0.1`); gecikme planlanan andan son bayta. Raporun
p50/p90/p99/en çok değerleri **her isteğin** dağılımıdır, ne yanıtladıysa (P20 (gs), karar 2; `m3-index4`'ten beri): api
düğümünün 2 sn'lik 503'ü kendi süresiyle, hiç yanıtlanmayan istek (durum 0) bırakıldığı anın süresiyle girer; 200 olmayanlar
yanında `failed` ve `statuses` olarak da sayılır. Yalnız 200 dönenlerin yüzdelikleri (eski kural, bölüm 7'nin kaydı bununla
alındı) aynı satırda `only200` altında kalır; bütün, sorgu başına, onda birlik ve ağır kullanıcı satırlarında aynıdır. `--raw`
satırları hepsini süresiyle taşır. Kullanıcı
dosyası SQL'den (sıra, kimlik, üyelik sayısı, kullanıcının bir konuşması, o konuşmanın başka bir üyesi); karışım dosyası ad, tür,
`q`, süzgeç (`none`, `in`, `from`, `recent`), sayfa, ağırlık. 20.000'den çok üyelikli kullanıcı 30 sn'de bir sorar, 422 beklenir.
Sonda (`--probe-users a,b,… --probe-conversation <id> [--probe-poll-ms 125] [--probe-timeout 30s]`): yeni, düzenlenmiş ve silinmiş
mesajın aramada görünme gecikmesi (Ack'ten). Rapor: bütün, sorgu başına, üyelik onda birlikleri, ağır kullanıcılar, sonda;
`--raw` istek başına satır. `yanki-searchbench product-mix --index <kuşak dizini>` ürünün indeksinden karışım dosyasını yazar.

**Gönderimi zamanlayıcı yazar** (`yanki-wsload`, `m3-wave3`): açık döngünün bir gönderimi
(fan-out, sohbet, tepki, düzenleme) bağlantıda sırada ya da yazılmakta olan bir çerçeve yoksa zamanlayıcı iş parçacığının
kendisi tarafından yazılır (normalin üstü öncelikli iş parçacığı; boşta bir bağlantıda küçük bir çerçevenin yazması beklemeden
biter); bağlantı meşgulse gönderim sıradakilerin arkasına girer. Bağlantı başına tek yazma ve sıranın düzeni bir kapıyla korunur;
`Hello`, ping ve `Bye` sıradan gider. Önceden her gönderim bağlantının yazma döngüsünün iş parçacığı havuzundaki devamıyla
yazılıyordu: yeniden bağlanma dalgasında havuz bağlantıların kendi işiyle dolunca (kuyruk 475'e çıkıyordu) dalganın ilk
saniyelerinin gönderimleri amaçlanan andan 30–80 ms sonra çıkıyor ve bu süre yargılanan ack'e giriyordu. Gönderimin ne olduğu,
amaçlanan anı ve gecikmenin ölçüldüğü yer (çerçevenin yazılmak üzere alındığı an) değişmedi. Bağlantının alma arabelleği 64 KB
yerine 8 KB ile başlar (yükün en büyük çerçevesi, 50 imleçli `ReplayComplete`, ~4 KB; daha büyüğü arabelleği büyütür): havuz
çekirdek başına birkaç dizi tutar; her bağlantı kendi 64 KB'ını taşıyor, dalganın her yeniden bağlanması yenisini ayırıyordu
(üretecin yığını 1,9–2,0 → 1,1 GB, dalgadaki büyümesi 600–650 → 340–420 MB). Üretecin sunucu GC'sinde DATAS kapalıdır
(`runtimeconfig.template.json`, `System.GC.DynamicAdaptationMode: 0`; düğümdeki gibi): açıkken dalganın ilk saniyelerinde
yeniden bağlananların yeni nesnelerini taşıyan toplamalar 19–70 ms sürüyor ve gönderimin gecikmesi her birinde tam o kadar
artıyordu (dalganın ilk 3 sn'si gecikme p99 45–68 ms); kapalıyken aynı yerde 0,6 ms, koşu boyunca toplama sayısı 385–457 → 149.

**Dalganın gönderene göre ayrımı** (`yanki-wsload`, `b5debf8`): `--reconnect-at` verilen her koşuda rapor `generator.waveSplit`'i
taşır: amaçlanan anı dalganın dakikasında (`[dalga, dalga + 60 sn)`) olan fan-out ve sohbet gönderimlerinin send→ack dağılımı,
gönderen dalgada koptuysa `abortedAckMs`'te, kopmadıysa `othersAckMs`'te. Tanıdır, denetim değildir.

**Dalga tanısı** (`m3-measurements.md` 5.6–5.7; yeniden koşmak için). Küme bölüm 3'ün verisidir; düzen üreteç 0-7, SQL 8-15,
düğüm 16-31 (mantıksal):

```powershell
$env:YANKILOAD_RUN_SECRET = '<koşunun sırrı>'
$c = 'server\tools\Yanki.Cluster\bin\Release\net10.0\yanki-cluster.exe'
& $c up --name m3pair --root <küme klasörü> --nodes 1 --users 15050 --gen-cores 0-3 --sql-cores 4-7 --node-cores 8-15 `
  --seed:seed 1 --seed:dm-min 100 --seed:dm-max 2000 --seed:dm-alpha 1.1 --seed:groups 15000 --seed:channels 200 `
  --seed:channel-max 2000 --seed:channels-1k 2 --seed:channels-5k 1 --seed:messages 50000000
# main, arama rolü çalışırken (5.6'daki gibi): önce search up, sonra -Search
& $c search up --name m3pair --root <küme klasörü> --count 2 --search-cores 8-15
pwsh -File server\tools\Yanki.Cluster\scripts\wave-diagnostic.ps1 -ClusterExe $c -Root <küme klasörü> -Out <yeni klasör> -Search
# başka bir yapı (ör. M2'nin kapanışı): o yapının çalışma ağacına b5debf8 alınır, araçlar Release derlenir, aynı küme klasörü
pwsh -File server\tools\Yanki.Cluster\scripts\wave-diagnostic.ps1 -ClusterExe <o ağacın yanki-cluster.exe'si> -Root <küme klasörü> -Out <yeni klasör>
```

Betik SQL sürecini iş nesnesiyle kümenin kendi SQL maskesine (`affinity.sql`; `load` da ona sınırlar) sınırlar; farklı bir
`-SqlMask` reddedilir. Maskeyi başta ve sonda geri okur (süreç maskesi ve SQL Server'ın görüşü): başta tutmazsa koşu başlamaz,
sonda tutmazsa `driver.log`'a `INVALID` yazılır ve betik hatayla biter. Betik `load`'u dalgayla (`--wsload:reconnect-at 12m`) başlatır,
üretecin `ramp:` satırından 833 sn sonra (dalgadan 8 sn önce) ve 150 sn daha sonra `sys.dm_exec_query_stats` (sorgu karmasına
göre: girdi sayısı, yürütme, süre, işlemci, mantıksal okuma, `creation_time`, `plan_generation_num`) ve `sys.dm_os_wait_stats`
görüntülerini alır, farkını `delta.txt`'ye yazar. `InBefore = False` ya da sonraki görüntüde yeni bir `creation_time` girdinin
iki görüntü arasında önbellekten düştüğünü ya da yeniden derlendiğini gösterir: o satırın yürütme sayısı bir sayım değildir
(5.7'deki M2'nin 62'si). Eski bir yapının aracı küme tanımındaki sonraki alanları (`role`, `searchNodes`, …) düşürerek yazar;
`cluster.json` koşudan önce kopyalanır ve sonra geri konur.

Betik ayrıca (`m3-sql-plans`'ın tanısından, `m3-tools`'ta izlenen betiğe alındı): koşu boyunca yanındaki `sample-cpu.ps1` ile
saniyelik mantıksal işlemci doluluğunu ve beş saniyede bir koşunun süreçlerinin işlemcisini `cpu.jsonl`'e yazar (SQL'in doluluğu
oradan, maskesinin işlemcilerinden okunur); ikinci görüntüden sonra plan önbelleğinin girdi başına (karma başına değil) bir
yürütmenin maliyet yayılımını (`entries.txt`: ortalama, en az, en çok, son işlemci ve okuma) ve en çok işlemci kullanan sekiz
girdinin önbellekteki planını (`plans\`) yazar; Query Store'un yükün başından ikinci görüntüye kadarki aralıklarla örtüşen
çalışma istatistiklerini plan başına `query-store.txt`'ye yazar (önce Query Store'un durumu ve aralık uzunluğu; ayar okunur,
değiştirilmez; satırlar bütün aralıkları kapsadığı için rampayı ve ısınmayı da içerir). **İki görüntünün farkı yeniden derlenen ya
da önbellekten düşen bir girdinin yürütmelerini kaybeder; Query Store ikisinde de saymayı sürdürür, ikisi ayrıştığında okunacak
olan Query Store'dur.** Örnekleyici "bizim" süreçleri varsayılan olarak adla sayar (`yanki`, `yanki-wsload`, `sqlservr`); başka
bir paketin `yanki`'si ya da paylaşılan LocalDB örneğinin `sqlservr`'ı da böylece bizim sayılır. `-Pids` ve `-PidFile` (beş
saniyede bir yeniden okunur) verilince yalnız o süreç kimlikleri bizimdir; dalga tanısı SQL'in, `load`'un ve altındaki süreçlerin,
kümenin çalışan düğümlerinin kimliklerini `ours.pids`'e yazar ve örnekleyiciye verir (satırın `oursBy` alanı hangisinin
kullanıldığını söyler). `m3-measurements.md` bölüm 3–5 ve 7'nin koşularını izlenmeyen eski bir kopya örnekledi; o kopya bizim süreçleri işlemci
maskesiyle ayırıyordu. `sample-cpu.ps1 -NameForeign -Watch <maske>` ayrıca bizim olmayan, bir mantıksal işlemciyi aşan ve
maskeye uzanan bir sürecin komut satırının ilk 200 karakterini ve üst sürecini yazar; komut satırı kullanıcı klasörü ya da
paylaşılmaması gereken bir argüman taşıyabilir, çıktı koşu klasöründe kalır ve depoya girmez. Betiğin ilk sürümündeki maske
karşılaştırması (`[uint64]` ile `ProcessorAffinity`, bir `IntPtr`) PowerShell'de hata veriyordu; `[uint64][int64]` ile
düzeltildi.

### M4 eklemeleri (`m4-measure-tools`, 2026-12-06)

Çıkış kriterinin sayı olan satırlarının araçlarıdır (`docs/m4-plan.md` §1.3 satır 2, 7 ve 8; kayıt
`docs/m4-measurements.md`). Satır 8'in yükünü liderin kararı tanımlar (`docs/m4-measurements.md` 3.1). Araçlar bunu uygular.

**Dosya mesajları** (`yanki-wsload --file-rate n [--file-bytes 262144] [--thumbnail-bytes 4096]`). Açık döngü bir akıştır.
Mesajlar fan-out kanalına ve sohbetlere taban akışların oranında gider. Dağıtım rastgele değildir: ilk n mesajın tam
`⌊n · pay⌋`'i kanala gider. Gönderen taban akışlarınkidir: kanalda sıradaki fan-out göndereni, sohbette rastgele bir
istemci ve onun rastgele bir DM'i ya da grubu. Her mesajda istemcinin yaptığı yapılır (`docs/protocol.md` "Yükleme (T8)"):
`POST /api/v1/uploads` ile dosya açılır (`image/jpeg`, boyutlar ve yer tutucu, sıkıştırılamayan üretilmiş baytlar). Yanıtın
söylediği parça boyutunda her parça `Content-Digest: sha-256=:…:` ile gönderilir, sonra tamamlanır. Aynısı küçük resim için
(`previewOf`) yapılır. En son eki bağlayan `SendMessage` (`attachmentIds`) gider. Parçalar hız sınırı olmadan gider (LAN
hızı). Gönderim ve teslim, yüklemelerin bittiği andan (istemcinin göndereceği an) ölçülür. Amaçlanan andan o ana kadarki süre
ayrıca yazılır (`files.fileMessages.uploadTimeMs`). Mesajın metadata'sı `k` alanıyla akışını söyler: `"f"` dosya mesajı,
`"u"` yükleme evresinin mesajı. Alıcı onların teslimini taban akışlardan ayrı sayar (`streams.fileFanout`, `fileChat`,
`upload`). Fan-out'un en yavaş alıcısı ve `rev` evreleri yalnız taban mesajlardandır. Akışların kendi sınırı yoktur. Hızları
taban akışlarınki gibi ±%1 içinde olmalıdır (geçerlilik). Hata, zaman aşımı ve atlanan gönderim başarısızlıktır.

**Yükleme evresi** (`--upload-at t [--upload-duration 5m] [--upload-concurrency 10] [--upload-bytes 104857600]
[--upload-rate 12500000]`). Kararlı pencerenin `t`'nci anından nominal sürenin sonuna kadar her **yuva** bir yüklemeyi
uçuşta tutar. Yüklemenin uçuşu açma isteğinden bağlayan mesajın onayına kadardır. Biten yüklemenin yerine yenisi aynı adımda
açılır: önceki onayın geldiği an, sonrakinin başladığı andır. Açma isteğinin çıkmasına kadarki fark ayrıca yazılır
(`maxReplaceGapMs`; başarısız yüklemeden sonraki bekleme bu farka girmez). Yükleme, hoş gelmiş ve serbest bir sohbet
göndereninindir (aynı kişi aynı anda iki yuvada olmaz). Rampadan sonra hoş gelmiş sohbet gönderenleri `--upload-concurrency`'nin
iki katından azsa üreteç trafiği başlatmaz: bunu söyleyen cümleyle 4 koduyla çıkar (yükü uygulayamayan yapılandırma koşu
değildir; sürücü bunu "koşu değil" diyen bir geçersizlik nedeni olarak yazar). Koşu sırasında serbest gönderen bulamayan yuva
10 ms'de bir yeniden bakar; her boşta kalış (bulana kadar) sayılır: kaç kez, toplam ve en uzun süre
(`uploadPhase.noFreeSender`); konsol, kural ve sürücünün özet satırı onu adıyla söyler. Konuşması kişinin
rastgele bir DM'i ya da grubudur. Akış dosya mesajınınkiyle aynıdır, yalnız ad ve tür başkadır (`application/octet-stream`)
ve küçük resim yoktur. Açmadan sonraki herhangi bir adım (parça, tamamlama, durum okuma, bağlama) başarısız olursa yükleme sayılır ve açılmış
oturumu iptal edilir (`DELETE`, en iyi çabayla: oturum payda kalmaz, kişinin bağlanmamış yükleme sınırına da sayılmaz).
Gönderilemeyen dosya mesajı da açtığı dosya ve küçük resim yüklemelerini iptal eder. Başarısız yüklemeden sonra yuva 1 sn
bekler, sonra yenisini açar: hemen başarısız olan bir açma (örneğin pay kullanılamazken 503) düğüme döngüyle istek
yağdırmaz. Bekleme yuvanın aralığında sayılır (uçuştaki sayı değişmez); başarısız yükleme koşuyu zaten başarısız yapar.

**Hız telde ölçülür.** Her yuva, evrenin başından işleyen `--upload-rate` bayt/sn'lik bir bayt saatidir. Parçanın gövdesi 64
KiB'lık bloklarla yazılır ve her blok ancak kendi zamanında yazılır. Zamanı, yuvanın o ana kadarki baytları bölü hızıdır.
Blokları ayrı bir iş parçacığı yüksek çözünürlüklü saatle salar (`Pacer`; en az milisaniyede bir bakar). Her salışın
gecikmesi tutulur (`pacerLatenessMs`; zamanı geçmiş olarak istenen, yani yuvası isteğiyle geride kalmış bloklar dahil).
**Saatin kendi gecikmesi** ayrıca tutulur (`releaseClockLatenessMs`): yalnız saat iş parçacığının kendi tıkında saldığı
blokların, tıkın blokların zamanına göre gecikmesi, yalnız evre penceresinde. Üretecin geç kalıp kalmadığına bu karar verir
(aşağıda "Karar"). Saat yüklemeler arasında sürer: iki parça ya da iki yükleme arasındaki istek
gidiş-dönüşünde biriken bloklar hemen ardından yazılır, yuvanın hızı düşmez. Saat duvar saatinin en çok 100 ms gerisinde
kalabilir: daha uzun bir duraklamadan sonra (yeniden gönderim, yavaş tamamlama ya da bağlama, başarısız yüklemenin
beklemesi) o sınıra ilerletilir, atlanan baytlar yazılmaz ve açık olarak sayılır (`clockSkips`, `clockShortfallBytes`, en büyük
tek atlama `maxClockSkipBytes`). Açık bir denetim değildir, raporlanır: üretecin 150 ms'lik tek bir duraklaması 50 ms'lik bayt
bıraktırır, hız yine tutar.
Bir yuva tek seferde hızının 100 ms'lik payından (12,5 MB/sn'de 1,25 MB) fazlasını yazmaz; açık, ulaşılan hızı düşürür. Düğüm yavaş okursa yazma bekler ve ulaşılan hız
düşer. Ulaşılan hız, nominal pencerede telde yazılan baytlar bölü pencerenin uzunluğudur (`achievedBytesPerSecond`; yükleme
başına hız da `uploadPaceMBps`'tedir). Parça göndermeden önce baytlar üretilir: her yüklemede ve her 4 KiB'lık blokta farklı
ve sıkıştırılamaz (sabit rastgele bir havuz, her blok yüklemenin sıra numarası ve konumuyla damgalı; aynı parça yeniden
gönderilirse aynı baytlar). Aktarımda biten bir parça yalnız yüklemenin durumu onu listelemiyorsa yeniden gönderilir
(`partsResent`). `409 parts_missing` durumu okutur, eksik parçaları gönderir.

**Pencereler.** Nominal pencere `[t, t + süre)`'dir. Taban akışların gecikmelerini bölen **evre penceresi**
`[t, t + süre + bir yüklemenin kendi hızındaki süresi + 5 sn)`'dir (varsayılanlarla 13,4 sn; sondaki yüklemeler biter).
Bölme, gönderimin amaçlanan anına göredir: amaçlanan anı evre penceresinde olan gönderimin ack'i ve canlı teslimi "evrede",
kararlı pencerenin geri kalanındakiler "dışında" sayılır (`files.uploadPhase.inUploadPhase`, `outsideUploadPhase`). Evre
`--duration`'ın içinde bitmelidir, yoksa seçenekler reddedilir.

**Karar** (`docs/m4-measurements.md` bölüm 2; liderin 2026-12-06 kararları). İlke: koşu yalnız yük üretecin ya da makinenin
bir nedeniyle uygulanmadığında **geçersizdir**; düğüm yükü almadığında ya da taşımadığında koşu **başarısızdır**.
- Yükleme evresinin yükü (`DecideUploadLoad`): nominal pencerenin bir anında uçuştaki yükleme `--upload-concurrency`'den az
  (yükleme aralıklarından tam süpürme, saniye başına en az `inFlightMinPerSecond`), ulaşılan hız hedefin
  `--rate-tolerance`'ı dışında ya da evre penceresinden sonra bağlanan yükleme. Üreteç geç kaldıysa koşu **geçersizdir**:
  M3'ün doygunluk kuralı düştü (zamanlayıcı gecikmesi p99 ya da işlemci, `--max-sched-lag-ms`, `--max-cpu-percent`), saatin
  kendi gecikmesinin (`releaseClockLatenessMs`) evredeki p99'u 50 ms'yi aştı (`--max-clock-lateness-ms`), ya da üretecin
  kendi duraklamaları kaçan bir hızı açıklayabilecek kadar uzundu (liderin ikinci kararları, 2026-12-06). Duraklama, bir
  gecikmenin 100 ms'yi aşan kısmıdır (yuvanın bayt bıraktığı kısım; 150 ms'lik tek duraklama 50 ms verir). Üç toplam
  tutulur, üçü de evre penceresinde `[nominal başlangıç, evre sonu)` kesilir ve her an bir kez sayılır: saatin her
  tıkının, saldığı en erken bloğun zamanı artı 100 ms'den tıka kadarki aralığı (`releaseClockStallMs`), M3'ün
  zamanlayıcı gecikmesi yoklamasının amaçlanan zamanın 100 ms'lik dilimleri başına aynı aralığı (`schedulerLagStallMs`;
  yoklama yalnız kararlı penceredeki gönderimlerden örnek alır, örneği pencereye düşmezse `null` yazılır ve yalnız M3'ün
  kuralı geçerlidir), ve iş parçacığı havuzu yoklamasının aynı aralığı (`threadPoolStallMs`). Havuzun kendi toplamı
  vardır, çünkü yükleme yuvaları üretecin iş parçacığı havuzunda koşar (saat her yuvayı orada koşan bir devamla salar):
  havuzun kuyruğu tıkandığında yuvalar bloklarını geç ister ve bayt bırakır, oysa saatin kendi iş parçacığı ve M3'ün
  yoklaması (çoğunu hızlandırıcı iş parçacığı besler) zamanında kalır. Yoklama trafik boyunca koşar: kendi arka plan iş
  parçacığı 20 ms'de bir uyanır, bekleyen yoklama işi yoksa havuza bir iş koyar ve koyduğu anı aynı Stopwatch saatiyle
  tutar; iş koştuğunda gecikmesi koyulmasından bu yana geçen süredir, 100 ms'yi aşarsa (koyulma + 100 ms)'den koşmaya
  kadarki aralık bir duraklamadır. Aynı anda tek iş bekler, uzun bir tıkanma tek aralıktır ve yoklama yük eklemez;
  gecikmelerin p99'u ve en büyüğü de rapordadır (`threadPoolLatenessP99Ms`, `threadPoolLatenessMaxMs`, evrede koyulan
  işler). Yoklama evrede hiç örnek almadıysa (evrede koyulmuş ve koşmuş iş yok, bekleyen aralık da yok) toplamı `null` yazılır ve koşu geçersizdir (`invalid: generator not measured`): üretecin duraklayıp duraklamadığını bilemeyen koşu ölçüm değildir. Toplamlardan biri nominal pencerenin %0,5'ini aşarsa (`stallBoundMs`; beş dakikada 1,5 sn) üreteç geç
  kalmıştır. Geç kalmış üreteç koşuyu belirti olmasa da geçersiz yapar ve ne geçen ne kalan bir karar verir (belirtiler
  denetim olarak yazılmaz). Üreteç zamanındaysa her belirti adını taşıyan **başarısız** bir denetimdir:
  `files.upload.inFlight`, `files.upload.pace`, `files.upload.boundInWindow`. Yani üretecin kısa bir duraklaması hiçbir şeye
  zarar vermez (hız tutar), uzun duraklamaları koşuyu geçersiz yapar, okumayan bir düğüm üreteç zamanındayken hızı kaçırır
  ve koşu başarısız olur. Başarısız yüklemelerin beklemesi hızı düşürdüyse koşu yüklemelerle (`files.uploads.failed`)
  ve hızla başarısızdır, geçersiz olmaz. Hangi kuralın karar verdiği rapordadır (`uploadPhase.loadDecision.rule`: `held`,
  `failed: … upload(s) failed …`, `failed: the node did not take the load …` (serbest gönderen bulamayan yuva varsa onu da
  söyler), `invalid: generator late`; `generator` üretecin gecikmesini ve hangi toplamın karar verdiğini, yanında saatin p99'u, üç toplam, havuz yoklamasının
  p99'u ve en büyüğü ve sınırları; konsoldaki `upload phase load` satırı da kuralı `generator` ile birlikte yazar).
- Dosya mesajları: başarısız ya da kaybolan dosya mesajı **başarısız** bir denetimdir (`files.fileMessages.failed`,
  `unfinished` 0), koşuyu geçersiz yapmaz; başarısız mesaj akışının sunulan hızına sayılır, hızın ±%1 kuralı onunla düşmez.
  Dosya akışlarının hızı yine ±%1 içinde olmalıdır (üretecin hızı, geçerlilik). Dosya akışlarında hata, zaman aşımı ve
  atlanan gönderim 0.
- Denetimler ayrıca: `files.uploads.failed` ve `files.uploads.unfinished` 0. Fan-out ve sohbet ack p99 < 30 ms ile canlı
  fan-out p99 < 150 ms evrede ve dışında ayrı ayrı denetlenir (`files.inUploadPhase.*`, `files.outsideUploadPhase.*`;
  örneği olmayan evre kalır). Bütün pencerenin taban denetimleri de durur.
- Üreteç aldığı her 503'ü (bağlamada WebSocket'in `ERROR_CODE_UNAVAILABLE`'ını) adıma göre sayar: `open`, `part`, `state`,
  `complete`, `bind`, `cancel` (`files.unavailableAnswers`). Yüklemede hangi adımda gelirse gelsin 503 başarısız yüklemedir
  (parça da 503'te yeniden gönderilmez; aktarımda kopan parça, durum onu listelemiyorsa, en çok üç kez yeniden gönderilir).

**Sürücü: `yanki-cluster load --files`** (`[--file-rate 5] [--upload-at <t>] [--upload-duration 5m] [--upload-concurrency
10] [--upload-bytes 104857600] [--upload-rate 12500000] [--scanner amsi|stand-in] [--blob-root <dizin>] [--min-free-gb 80]
[--scan-drain-timeout 10m]`). `--upload-at` verilmezse evre kararlı pencerenin ortasına konur. Düğüm 0, ürünün komut satırı ve
bileşim kökünü taşıyan **sınama düğümü** olarak başlar (`yanki-testnode`, `server/tools/Yanki.TestNode`). Rolleri
`api,worker`'dır, dosyalar açıktır (`Yanki:Files:ShareUnc`, `ScanWithAmsi=true`), düzey yapınınkidir. Pay aracın sistem
diskindeki yeni klasörüdür (varsayılan kümenin kendi klasöründe `files\<koşu>`; küme klasörü sistem diskinde değilse
`--blob-root` verilir). Başka bir disk ve dolu bir klasör reddedilir. Sürücü koşunun paya en çok yazacağını başta hesaplar ve
yazar (yuva sayısı × hız × evre süresi + yuva başına bir yükleme + dosya mesajları; varsayılanlarla ~40 GB). Boş yer
`--min-free-gb`'den ve bu planın iki katından azsa koşu başlamaz: `--min-free-gb` planın iki katının altına indirilemez.
`down` kümenin varsayılan pay klasörlerini de siler (öldürülmüş bir sürücünün bıraktığı; `--keep-database` ile de). Payın yolu rapora girmez. Koşu sürerken sürücü saniyede bir dosya
denetimlerinin kuyruğunu (`jobs`, `file-check`, bekleyen ve çalışan; `READUNCOMMITTED`) ve düğüm sürecinin çalışma kümesini
ve özel belleğini okur. Üreteç bitince kuyruk boşalana ve koşunun hiçbir eki "taranıyor" kalmayana kadar bekler
(`--scan-drain-timeout`). Sonra düğümü düzgün durdurur (döküm ve sınama düğümünün dosya ölçüleri). Ardından koşunun bütün
eklerini SQL'den okur: tür, durum, ayrıntı, bağlı mı, silinmiş mi. Taramaları (`yanki.files.scan_duration`, her biri bitiş
anıyla), sonuçları ve durgun parçaları sınama düğümünün dökümünden alır. Bunları, düğüm dökümünün çöp toplama günlüğünü ve
örnekleri iki evreye böler. Payı siler (silinemezse yolunu yazar). Rapor ve karar `docs/m4-measurements.md` 3.3 ve 2'dedir.
Sınama düğümü düğümün kendi pay durumunu (`IFileShareStatus`, dosya uç noktalarının 503 vermeden önce sorduğu nesne) 10 ms'de
bir okur ve her değişikliği dosya ölçüleriyle yazar (ürünün bunun için ölçüsü yoktur; 4000/4001 günlük olayları yalnız
yoklamanın kendi değişikliklerini yazar). Sürücü kullanılamaz aralıkları koşuya (üretecin trafiğinin başından sonuna),
kararlı pencereye ve yükleme evresine böler ve üretecin adım adım 503'leriyle `files.share`'e yazar. Pay kullanılamaz
sayıldıysa ya da 503 alındıysa özet satırı (konsol ve raporun `summary`'si) bunu her kararda söyler; bir yuva serbest sohbet
göndereni bulamadıysa onu da söyler. Durumu okunmamış bir
koşu geçersizdir. Kayıtlı koşu `--min-free-gb` vermeden (varsayılan tabanla) ve satır 8 için `--search` ile başlar
(`docs/m4-measurements.md` 3.2).
Koşu yarıda kalırsa da düğüm durdurulur ve pay silinir. Sürücü kesilirse (`Ctrl+C`) aynı yol işler.

**Tarayıcı.** Ürün "temiz" sonucunu yalnız kanıtlanmış sağlayıcıdan verir. Kanıtı olmayan düğüm de dosyayı kayıtlı
sağlayıcıya verir, ama "bir şey bulunmadı" yanıtı orada "taranmadı" biter (`m4-files-av`). Kanıt standart sınama metninin
kendisidir (tek başına bütün arabellek; dosya sınırıyla ilgisi yoktur) ve bu metin bu makinede oluşturulmaz (K8). Bu yüzden
sınama düğümünün **ölçüm tarayıcısı** (`--testnode-scanner amsi-measure`, `MeasureScanning`) kullanılır. Her arabellek ürünün
`AmsiScanner`'ına gider, yani kayıtlı sağlayıcıya, gerçek çağrıyla ve bütün arabellekle; yanıt değiştirilmez. Değiştirilen
tek şey kanıttır: kanıtın örneği web akışlarının zararsız işaretidir ve kanıtın arabelleği yalnız o işarettir. Arabelleği bu
işaretle **biten** tarama (kanıtın kendisi ya da işaretle biten bir dosya), gerçek tarama koştuktan sonra zararlı sayılır.
Kanıt düğüm başlarken bir kez yapılır (operatörün `doctor --prove-scanner`'ı gibi). Sağlayıcının kimliği ve
sürümü `scanner_proofs`'tan rapora yazılır. Sağlayıcı yoksa kanıt yapılamaz ve düğüm başlamaz. O durumda koşu
`--scanner stand-in` ile yapılır: arabelleğin her baytını okuyan, hiçbir sağlayıcıyı çağırmayan yedektir ve sapma olarak
yazılır. Makinenin kendi gerçek zamanlı koruması paya yazılan dosyaları da tarar. Bu makinenin durumudur, rapor onu ayırmaz.

**Sınama düğümü ürün gibi koşar** (`m4-testnode-runtime`, 2026-12-09). Sınama düğümünün çalışma zamanı yapılandırması
ürününkidir. Proje ürünün SDK'sıyla (`Microsoft.NET.Sdk.Web`; sunucu çöp toplayıcısı oradan gelir) derlenir ve ürünün
projesinin kendi yazdığı tek çalışma zamanı özelliğini (`GarbageCollectionAdaptationMode` 0, DATAS kapalı) o da yazar. Derlenmiş
`yanki-testnode.runtimeconfig.json` `yanki.runtimeconfig.json` ile bayt bayt aynıdır (Debug ve Release). Bunu
`TestNodeRuntimeConfigurationTests` (`Yanki.LoadTools.Tests`) denetler: iki derlenmiş dosyayı (`configProperties` ve
çerçeveler dahil bütün `runtimeOptions`) özellik özellik karşılaştırır ve farklı olanı adıyla söyler. Bundan önce sınama
düğümü iş istasyonu çöp toplayıcısıyla, tek yığınla koşuyordu. Satır 8'in kayda geçmemiş ilk koşusu ürünü değil bunu ölçtü
(801 gen0 toplama, 33.344 ms duraklama; M3'ün düğümü aynı taban yükte 16 yığınla 34 gen0, 1.965 ms).
Ürünle karşılaştırılan başka her şey ve sonucu:
- Çalışma zamanına ya da konağa ulaşan proje özellikleri aynıdır: katmanlı derleme ve PGO, eşzamanlı toplama, bellek tutma
  (`RetainVM`), küreselleştirme, iş parçacığı havuzu, uygulama bildirimi, platform, `UseAppHost`, `SelfContained`,
  `Optimize`. İkisinde de hiçbiri yazılmamıştır, SDK'nın varsayılanıdır (Release'te `dotnet msbuild -getProperty` ile
  karşılaştırıldı).
- Sürücü iki tür düğümü aynı yoldan başlatır (`NodeHost.Prepare`). Ortam aynıdır: sürücününkinden `YANKI_*`, `Yanki__*`,
  `YANKILOAD_*`, `YANKICLUSTER_*`, `ASPNETCORE_ENVIRONMENT` ve `DOTNET_ENVIRONMENT` silinir, bağlantı dizesi ve PFX parolası
  eklenir. Çalışma zamanı yapılandırmasını ezen `DOTNET_*`/`COMPlus_*` değişkenleri (ör. `DOTNET_gcServer`,
  `DOTNET_GCHeapCount`, `DOTNET_TieredPGO`, `DOTNET_GCHeapAffinitizeMask`) silinmez, ikisine de aynı geçer. Hiçbir şey onların
  yokluğunu denetlemez. Rapor yalnız toplayıcıya etkilerini (`server.runtime` alanları) ve sürücünün ortamındaki bu
  değişkenlerin adlarını (değerlerini değil; `conditions.runtimeOverrideVariables`) yazar. Kayıtlı koşunun koşullar satırı
  hiçbirinin konmadığını (`runtimeOverrideVariables` boş ya da yalnız bu sınıftan olmayanlar, ör. `DOTNET_ROOT`) söylemelidir.
  Komut satırı (`serve`, `Production`, veri klasörü, `--urls` geri döngüde), günlük düzeyi ve hedefleri
  (dosya, Information; konsol ve olay günlüğü kapalı) aynıdır. Maske aynıdır: `load`'da düğümlere ayrılan bütün çekirdekler,
  süreç başladıktan sonra verilir (yukarıdaki yarış ikisi için de geçerlidir). Öncelik ikisine de verilmez. Sunucu
  toplayıcısıyla bu yarış artık sınama düğümünün de yığın sayısını ve toplayıcı iş parçacıklarının yerleşimini belirler
  (iş istasyonu toplayıcısında yığın yarış ne olursa olsun tekti). Sınama düğümü için `server.runtime.gcHeaps` ve
  `processorCount` maskenin işlemci sayısına eşit olmalıdır; değilse koşu o çekirdeklerde ürünün yapılandırmasını ölçmemiştir.
  Bunu kayıtlı koşunun koşullar satırının denetleyip denetlemeyeceği ölçüm dalının ve liderin kararıdır.
- Sınama düğümünü yük aracından başka kullananlar da aynı çalışma zamanıyla koşar: web uçtan uca akışları
  (`person(n, { node: 'test' })`) ve masaüstü kabuğunun senaryoları (`clients/apps/desktop/harness/rig.ts`, ürün akışları ve
  kesinti akışı). Bu değişiklikle (sunucu toplayıcısı, Web SDK) web akışları koşuldu; masaüstü senaryoları koşulmadı,
  birleştirmenin doğrulaması onları da kapsamalıdır.
- Sınama düğümünün amacı olan farklar kalır: tarayıcının kanıtı (`--testnode-scanner amsi-measure`: gerçek AMSI çağrısı,
  kanıtın örneği zararsız işaret, işaretle biten arabellek zararlı sayılır; web akışlarında `fake` ve `--scan-hold-file`),
  dosya ölçüleri (`--testnode-files-dump`: `Yanki.Files` ölçerini dinleyen bir `MeterListener`) ve sürücü için pay
  durumunun okunması (`IFileShareStatus` 10 ms'de bir).
- Açılışta sınama düğümü kendi seçeneklerini ayırır. Barındırmanın `HostBuilding` tanı olayına abone olur (yalnız
  `Microsoft.Extensions.Hosting` dinleyicisine, istek başına olaylara değil) ve konağa geri döngü korumasını
  (`LoopbackGuardService`) ekler. Sonra ürünün `Program.Main`'ini kalan bağımsız değişkenlerle çağırır. Bileşim kökü, modüller,
  Kestrel ve yapılandırma ürününkidir.
- Süreç ve giriş derlemesinin adı `yanki-testnode`'dur. Sürücü süreci bu adla bulur. Konağın uygulama adı da budur. Veri
  korumanın adı sabittir, düğümün sürüm dizesi ortak sürüm önekinden gelir.
- Sınama düğümünün değil, dosya yükünün kendisinin olanlar da vardır: roller `api,worker` (tarama işçi rolündedir),
  `Yanki:Files:ShareUnc` ve `ScanWithAmsi=true`. Aynı yükü `yanki.exe` taşısaydı bunları o da alırdı.

Rapor her koşu için düğümün nasıl koştuğunu yazar: `serverProgram` (düğüm 0'ın programı) ve `server.runtime` altında
`gcMode`, `gcHeaps`, `gcDynamicAdaptationMode` (çalışma zamanının kendi bildirdiği `GCDynamicAdaptationMode`, 0 = DATAS kapalı;
bildirmediyse `null`) ve `processorCount`. Kaos raporundaki her düğümün özeti de aynı alanları taşır. Kayıtlı koşunun koşullar satırı bunları
alıntılar. Bunlar yeni bir geçerlilik kuralı değildir. Değişiklikten sonraki küçük ölçekli tanıda (aşağıdaki ölçek, 10 yuva,
düğüm 12 mantıksal işlemcide; kayda geçmez) dosya yükündeki sınama düğümü de, aynı çekirdeklerdeki dosyasız yükte `yanki.exe`
de `server`, 12 yığın, `gcDynamicAdaptationMode` 0 ve `processorCount` 12 raporladı.

**Göç süresi: `yanki-cluster migration [--expect <göç>]... [--poll-ms 250] [--report <dosya>]`.** Kümenin düğümlerini
durdurur. Bu yapının bekleyen göçlerinin tam olarak `--expect`'in adladıkları olduğunu denetler (varsayılan M4'ünkü; değilse
hiçbir şey uygulamaz). Ürünün `yanki migrate`'ini çalıştırır (bağlantı dizesi ortamdan). Okumaları `master`'a açılan tek
bağlantıdan yapar, veritabanının kendisine bağlantı açmaz. `--poll-ms`'de bir `sys.dm_exec_requests` okunur. Göç eden
oturumun her deyimi bir adımdır: görüldüğü ilk ve son an, en büyük işlemci, okuma ve yazma, işleminin veritabanında kullandığı
günlük. Yoklamadan kısa deyim kaçabilir, toplam süre kesindir. Önce ve sonra okunanlar: dosyalara yazılan bayt
(`sys.dm_io_virtual_file_stats`), günlüğün boyutu ve kullanımı, kurtarma modeli, dosya boyutları, `conversation_members`,
`messages`, `conversations` ve `attachments`'ın satırları. Rapor `yanki-e2e-migration/1`'dir. Göçün uygulanacağı veritabanı
`yanki-seed run --schema-to <göç>` ile o göçün öncesindeki şemada tohumlanabilir. Düğümleri o şemada başlamayacağı için
`up --no-start` ile kaldırılır.

**Değişen okumalar: `yanki-seed reads [--warmup 300] [--measured 3000] [--rounds 2] [--report <dosya>]`.** `m4-files-message`'ın
`HotPathBenchmark`'ının yöntemiyle çalışır. Yalnız bu aracın işaretlediği bir veritabanında koşar ve hiç göç etmez. Adımlar
`docs/m4-measurements.md` 4.1'dedir. Yakalama okumalarının mantıksal okumaları `sys.dm_exec_query_stats`'tan alınır, plan
önbelleğinin girdisi başına (dosya adımının eklediği satırlar deyimi yeniden derletir). Adımın arasında önbellekten düşen
girdinin okumaları sayılmaz, rapor kaç okumanın sayıldığını yazar (`readsCounted`). Dosya adımı ayrı bir dosyadadır
(`ReadsBenchFiles.cs`). "Önce" ölçümü için M3'ün yapısına `ReadsBench.cs` ve dağıtım satırı alınır, o dosya alınmaz
(`docs/m4-measurements.md` 4.2).

**Küçük ölçekli tanı** (2026-12-06, geliştirme makinesi, işlemci 0-23, kendi LocalDB'si; tanı içindir, kayda geçmez). Tek
düğüm, 400 tohumlanmış kullanıcı, fan-out 20/s, sohbet 50/s, ısınma 30 sn, kararlı pencere 2 dk, saniyede 5 dosya mesajı,
kararlı pencerenin 30'uncu saniyesinden 1 dk'lık yükleme evresi, 3 yuva. Gerçek sağlayıcı (Windows Defender'ın AMSI
sağlayıcısı) kanıtlandı. Beş koşu yapıldı:
- Birincide düğümün pay yoklaması 5 sn'yi aştı, pay 10 sn kullanılamaz sayıldı, o arada açılan yüklemeler ve dosya
  mesajları 503 aldı. Bu, ürünün yoklamasının yerel diskte ve Defender altında gördüğüdür, araç bunu başarısızlık olarak
  saydı. Ardından başarısız dosya mesajlarının hızı düşürüp koşuyu geçersiz yapmaması düzeltildi (sunulan sayılır).
- İkincide her akış tamamlandı: 24/24 yükleme bağlandı, 0 başarısız, telde 37,50 MB/sn, en az 3 uçuşta, 600 dosya mesajı,
  hepsi bağlı, 1.524 tarama (774 dosya, 750 küçük resim), hepsi temiz, durgun parça 0, kuyruk boşaldı, pay silindi. Makine
  o sırada meşguldü: ack p99 her iki evrede ~35-40 ms, karar "başarısız" (sınır 30 ms), denetimler evre evre adlandırıldı.
- Üçüncüde ack sınırı bu makine için 100 ms'ye gevşetildi ve koşu geçti. Fan-out ack p99 evrede 33,3 / dışında 1,8 ms,
  canlı p99 33,7 / 2,7 ms. Tarama p50 4,5 / p99 144 ms, evrede kuyruk en çok 93 bekleyen. Çalışma kümesi ort. 242 / 228 MB.
- Dördüncüde canlı teslim sınırı atılacak bir değerle 10 ms yapıldı. Makine sakindi (canlı p99 evrede 2,8 / dışında 4,5
  ms), koşu geçti. Beşincide sınır 1 ms yapıldı ve karar "başarısız" oldu. Bütün pencerenin, evrenin ve evre dışının canlı
  teslim denetimleri ayrı ayrı adlandırıldı. Evre içi ile dışı arasındaki fark yerleşik bir sonuç değildir: üçüncü koşuda
  bütün taban dağılımları evrede sıçradı (fan-out ack p99 33,2 / dışında 1,8 ms, sohbet ack 29,9 / 1,9, canlı fan-out 33,7 /
  2,7, canlı sohbet 32,5 / 2,4 ms; 3 yuva, 37,5 MB/sn), ikincide iki pencere de 30 ms'nin üstündeydi, dördüncüde fark tersti.
- İnceleme turundan sonra (aynı ölçek, 10 yuva, telde 125,01 MB/sn, 80/80 yükleme bağlandı, saat açığı 0) iki koşu daha
  yapıldı. Birincide fark yine tersti (fan-out ack p99 evrede 3,2 / dışında 23,1 ms, canlı 5,6 / 24,6 ms), ikincide evre
  biraz yüksekti (ack 2,9 / 1,8 ms, canlı 5,0 / 2,7 ms). Sıçrama yuva sayısıyla büyümedi; bu ölçekte iki yönde de görülen
  onlarca milisaniyelik kuyruklar makinenin paylaşılan yükünden ayrılamıyor. Tam ölçekte (15.000 istemci, 10 yuva) evrenin
  kuyruğu büyütüp büyütmediği ancak kayıtlı koşuların ayrı evre denetimleriyle görülür. İki koşuda tarama p99'u 157-240
  ms, en uzun tarama ~10 sn'ydi; saat gecikmesi p99 ~14 ms, en çok 93 ms.
- Liderin kararlarından sonra (aynı ölçek, 3 yuva, 1 dk evre) dört tanı koşusu kuralların ayırdığını gösterdi. Değiştirilmemiş
  koşu geçti (24/24 bağlandı, telde 37,50 MB/sn, kural `held`, saatin kendi gecikmesi p99 0,52 ms, pay hiç kullanılamaz
  sayılmadı, 503 yok). Üç koşu atılacak birer değişiklikle yapıldı, değişiklikler sonra silindi: sınama düğümü 1 MiB'tan
  büyük parçaları okumadan önce 2 sn bekletildi (düğüm yavaş): hız 9,94 / 37,50 MB/sn, saat açığı 1,73 GB, karar
  **başarısız** (`files.upload.pace`, `clockShortfallBytes`; kural "the node did not take the load", saat gecikmesi p99 0,45
  ms; o turun kuralında açık da bir denetimdi, bugün yalnız raporlanır ve karar hızla verilir). Üretecin saati her tıkta 80 ms uyutuldu (üreteç geç): hız 37,48 MB/sn, saat gecikmesi p99 79,5 ms, karar
  **geçersiz** ("generator late"), hiçbir `files.upload.*` denetimi yazılmadı. Sınama düğümü payı evrenin içinde bir kez
  kullanılamaz saydırdı (ürünün `ReportUnavailable`'ı; sonraki yoklama geri açtı): pay 4,8 sn kullanılamazdı, üreteç 31 kez
  503 aldı (açma 25, parça 3, iptal 3), 4 yükleme ve 24 dosya mesajı başarısız oldu, hız 34,18 MB/sn; karar **başarısız**
  (kural "4 upload(s) failed", geçersiz değil) ve özet satırı payı adıyla söyledi.

### M5 eklemesi (`m5-calls`, 2026-12-14)

**`yanki-wsload --calls <off|http>`** (bağlantı açılışından sonra istemcinin çalan ve süren aramalarını öğrenmesi). `http`:
yeniden bağlanan her istemci `Welcome`'dan hemen sonra, gecikmesiz `GET /api/v1/calls` ister (`docs/protocol.md` "Arama ipucu
(T1)" kural 6: istemcinin yaptığı budur); süre öldürme anından yanıtın son baytına kadardır. T1'in ölçümündeki sunucunun
kendiliğinden gönderdiği çerçeve biçimi karara bağlandı (`docs/m5-plan.md` P18: ürün o çerçeveyi göndermez) ve kipi araçtan
çıkarıldı. Rapor `reconnect.callsMs` ve `reconnect.callsReadFailures`'ı taşır; yargılanmaz.
200 dönmeyen okuma `reconnectCalls:<durum>` hata kodu olarak sayılır. Varsayılan `off`'tur ve öteki her kipin davranışı değişmez.

**`yanki-cluster load --push off|measure`** (`m5-push-finish`: push'un gönderim yolunda görünüp görünmediği). İki kipte de
düğüm 0 test düğümü (`yanki-testnode`) olarak koşar; iki kip aynı programı karşılaştırır. `measure`: push açık, web push anahtarı
düğümün belleğinde koşu için üretilir (saklanmaz), aktarım her isteği `201` ile kabul edip süreç içinde bırakır (süreç dışına hiçbir
istek çıkmaz, hiçbir adres aranmaz); koşudan önce yaşayan her oturuma bir abonelik yazılır (koşu için üretilen tek anahtar ve sır,
adres `push.invalid` altında), böylece kuralın verdiği her push şifrelenir, imzalanır ve aktarıma verilir. Abonelikler her koşudan
önce ve `measure` koşusundan sonra silinir (başarısız koşuda da). Push kuralının işi (`push-rule`, imleci taşır) de her
koşudan önce silinir: her koşu "şimdi"den başlar, önceki bir koşunun son dakikasının mesajlarını yeniden oynatmaz. Test düğümü durunca `node-push.json`'u yazar: aktarımın aldığı
istekler, gövde uzunlukları, biçimi doğru istekler, her ayrı imzanın doğrulanması, her yüz gövdeden birinin abonelerin anahtarıyla
açılması; `Yanki.Push` ölçerinin toplamları; saniyede bir sürecin işlemci zamanı. Rapor `push.steady` altında üretecin kararlı
penceresindeki düğüm işlemcisini (çekirdek) ve saniyedeki gönderilen push'u verir. `--files` ile birlikte verilemez.

### M5 eklemeleri (`m5-measure-load`, 2026-12-21)

9. satırın ve devredilen ölçümlerin araçları (`docs/m5-plan.md` 1.3 satır 9, P39 b, P57 c; kayıt `docs/m5-measurements.md`
bölüm 8–13).

**Arama yükü** (`yanki-wsload --call-rate n`). Saniyede `n` arama açık döngüyle kurulur; her biri iki üyesi de koşunun bağlı
istemcisi olan bir DM'dedir ve bir cihazın telde yaptığını medyasız yapar:

1. Arayan aramayı başlatır (`POST /api/v1/conversations/{id}/calls`, `{"requestId", "mode": "ring"}`; `requestId` tek UUIDv7
   kaynağından). `201` dışı yanıt başarısız başlatmadır.
2. Arananın bağlantısına çalma ipucu gelir (`callHint`, kendi durumu `RINGING`): **davetten çalmaya** süre amaçlanan andan
   çerçevenin çözümlenmesine kadardır (başlatmanın yanıtı daha gelmemiş olabilir; eşleme konuşmayladır, konuşma başına tek
   canlı arama vardır). 10 sn'de gelmeyen çalma `ringMissing`'dir.
3. Çekilen plana göre: **yanıtlanır** (aranan 1–3 sn sonra `accept`, `--call-talk` (20 sn) sonra iki taraftan rastgele biri
   `leave`), **reddedilir** (`--call-decline-share`, 0,07: 1–3 sn sonra `decline`), **iptal edilir** (`--call-cancel-share`,
   0,07: başlatmadan 2–5 sn sonra arayan `cancel`), **yanıtsız kalır** (`--call-miss-share`, 0,06: kimse bir şey yapmaz, sunucunun
   zil geçişi aramayı `ringSeconds`'ta, 30 sn, bitirir). Yazmaların `200` dışı yanıtı `writeFailures`'tır.
4. İki tarafa bitiş ipucu (`state` `ENDED`, sonucuyla) ve DM'lerine arama kartı (`MESSAGE_KIND_CALL`) gelir; ikisinden biri bir
   tarafta 15 sn'de (yanıtsızda bitişe kadar) gelmezse `endHintMissing` ya da `cardMissing`; sonuç planınkinden başkaysa
   (`COMPLETED`, `DECLINED`, `CANCELLED`, `MISSED`) `outcomeMismatch`.

Yanıtlardaki medya çifti (adres, belirteç) hiç okunmaz ve saklanmaz: hiçbir koltuğun medya oturumu yoktur, P48'e göre medyası
olmayan koltuk alındıktan 45 sn sonra yargılanır. Yanıtlanan bir aramayı sunucu yükün kapatmasından önce bitirirse
`endedByServer` sayılır. Bir istemci aynı anda yükün en çok bir aramasında taraftır (çiftler ikinci aramaya seçilmez, böylece
konuşmanın tek canlı arama kuralı hiçbir başlatmayı reddetmez); çiftler rampadan sonra istemcilerin ilk `/sync`'indeki DM'lerden
kurulur (iki üyesi de koşuda olan DM'ler). Ortalama ömür planlarla 0,80 × 22 + 0,07 × 2 + 0,07 × 3,5 + 0,06 × 30 ≈ 19,8 sn'dir:
saniyede beş aramada yaklaşık yüz canlı arama. Rapor (`generator.calls`): hedef ve ulaşılan hız, çift sayısı, plan ve sonuç
sayıları, kararlı durumda saniyede bir örneklenen canlı arama sayısı (başlatmanın `201`'inden ilk bitiş ipucuna; en az,
ortalama, en çok), dağılımlar (p50, p95, p99, en büyük; kararlı pencerede amaçlanmış aramaların): `startMs` (amaçlanan an →
`201`'in son baytı), `inviteToRingMs`, `acceptMs`, `hangUpMs` (kapatan yazmanın kendi süresi), `hangUpToEndHintMs` (kapatan
yazmanın gönderilmesinden iki taraftaki bitiş ipucuna), `endToCardMs` (kapatan yazmadan, yanıtsızda ilk bitiş ipucundan iki
taraftaki karta), hata kodları (`<adım>:<durum>`), `hintsForAnotherCall` (koşunun DM'ine gelen ama başka bir aramanın
ipucu: koşuya uygulanmaz; ilk beşi iki kimlikle `hintsForAnotherCallFirst`'te ve konsol satırında). Koşu ipuçlarını
konuşmayla bulur, aramanın kimliğiyle süzer (`201`'den ya da ondan önce gelen ilk bitiş olmayan ipucundan): aynı DM'in önceki
aramasının çalma durdurması (P70 b) sonraki arama başladıktan sonra gelebilir; `docs/m5-measurements.md` bölüm 24'ün ikinci
denemesinde süzgeç yokken bu, yanıtlanan bir aramayı `MISSED` sonuçla `outcomeMismatch` ve `endedByServer` saydırdı. **Geçersiz**: kararlı durumda boşta çift bulan başlatmaların hızı hedefin
`--rate-tolerance`'ı dışında (üreteç yükü uygulayamadı). **Başarısız denetimler**: `calls.startFailures`, `ringMissing`,
`writeFailures`, `endHintMissing`, `cardMissing`, `outcomeMismatch`, `endedByServer`, koşu sonunda bitmemiş arama
(`calls.unfinished`). Trafik durunca süren aramalar en çok 75 sn bitirilmeyi bekler, sonra `--settle`.

**Kişi başına iki cihaz** (P39 b). `yanki-wsload --devices n`: istemci `n·k … n·k+n−1`, kullanıcı `--user-offset + k`'nın
cihazlarıdır, her biri kendi oturumuyla (`Hello`'nun cihaz kimliği `wsload-<sıra>-d<cihaz>`). Cihaz 0'ın belirteci eskisidir;
cihaz `d > 0`'ınki `HMAC-SHA256(sır, "yanki-load-session/v1/" + sıra + "/d" + d)`'dir. Oturumlar `yanki-seed sessions --devices n`
ile yazılır (kullanıcı başına `n` oturum; cihaz 0'ın kimliği ve belirteci değişmez). `--reconnect-delay-max <t>` (2 sn)
kontrolsüz kopuştan sonraki rastgele beklemenin üst sınırıdır; `0` sıfır beklemedir.

**Medya sunucusu yükün yanında** (`yanki-cluster load --media <livekit-server.exe>`, K3). Resmî ikili, yanındaki
`<exe>.sha256` ile özeti denetlenerek; koşu için bellekte üretilen anahtar çifti; düğümün anahtarı ürünün `media-node set-key`
işleyicisiyle (sınama düğümünün fiili: yalnız yetki denetimi değişir; sır standart girdiden); LiveKit sürücünün kapanınca
öldüren iş nesnesinde düz bir alt süreç olarak, bütün dinleyicileri 127.0.0.1'de (TURN ve ICE/TCP kapalı), anahtarları yalnız
ortamında, webhook'u düğüm 0'a, kurulumun oda kuralları (`deploy/livekit/livekit.yaml`'ın `room` ve `token_revocation`
blokları) ile; geri döngü dışında bir soket tutarsa durdurulur. Düğüm 0 medya düğümüyle (`Yanki:Media:Nodes`), kendi kökeni
`Yanki:Server:PublicUrl` olarak (medya yanıtının sinyal adresi onun üstüne kurulur; Bearer istemcileri etkilenmez) ve anahtar
halkası bu hesaba DPAPI-NG ile korunarak (`LOCAL=user`) başlar. LiveKit koşu sonunda süreç kimliğiyle durdurulur. Rapor:
`media` (ikili, özet, sürüm, dinlediği soketler, koşu sonunda LiveKit'in tuttuğu oda sayısı (oda hizmeti), kendi logunda oda
başlangıcı ve bitişi satırları), `liveCallsAtStart` / `liveCallsAtEnd` (veritabanında çalan ya da süren arama; ikisi de 0
olmalı) ve `m5Meters` (düğüm dökümünün `yanki.media.*`, `yanki.calls.*`, `yanki.push.*` serileri: oda hizmeti çağrıları,
yerleşimler, webhook olayları, iş geçişleri ve eylemleri; P48'in uygulanması `yanki.calls.jobs.actions{action=media_gone}`).
Anahtar, sır ve medya belirteci hiçbir dosyaya, loga ya da rapora yazılmaz.

**Sürecin işlemcisi** (`load` ve `wave`): koşunun kendi süreçlerinin (düğüm, kümenin LocalDB `sqlservr`'ı, LiveKit, üreteç;
süreç kimliğiyle) `TotalProcessorTime`'ı 250 ms'de bir okunur; rapor (`cpu`) pencere başına çekirdek (işlemci saniyesi / duvar
saniyesi) ve saniyelik zaman çizelgesi verir. Pencereler üretecin raporundandır: kararlı pencere ve dalgalı koşuda dalgadan
önceki 10 sn, dalganın ilk 10 ve ilk 15 sn'si.

**Dalga sürücüsü** (`yanki-cluster wave`). Düğümleri (`--nodes`, varsayılan hepsi; ikiden çoksa küme bağlantısı açık) yeni
dökümlerle yeniden başlatır, bütün uçlara (`--first-endpoint spread`) `yanki-wsload` sürer (`load`'un trafik seçenekleri;
varsayılanlar `--users 6000`, `--min-steady 60s`; dalga ve öteki her şey `--wsload:` ile), düğümleri durdurup dökümlerini okur.
Karar `load`'unki gibidir (üretecin kararı; her düğümde 0 kuyruk taşması, düşen çerçeve ve düşen küme çerçevesi; dökümü olmayan
düğüm geçersiz). `--media` `load`'daki gibidir. `--server-build <klasör>` başka bir yapının `yanki.exe`'sini düğüm olarak
koşturur (eski bir ağacın sunucusu bu yapının araçları ve kümesiyle; `--mesh-probe` ve `--media` ile birleşmez). Rapor
`yanki-e2e-wave/1`.

**Küme bağlantısının ölçüsü** (`wave --mesh-probe`, P39 b). Düğümler sınama düğümü olarak `--testnode-mesh-dump` ile koşar:
küme bağlantısının hata enjeksiyonu için olan sınama dikişi (`MeshFaults.DropOutgoing`; üretimde boş) yazıcının eş kuyruğundan
aldığı her çerçeve için, yazmadan önce çağrılır. Ölçü onu kurar, hiçbir çerçeveyi düşürmez ve eş başına ve çerçeve gövdesi
başına (`Presence`, `Publish`, …) çerçeve sayısını ve protobuf baytını (`CalculateSize`: çerçevenin kendi kodlaması; HTTP/2 ve
TLS çerçevelemesi yok) sayar; eş kuyruğunun derinliğini (`MeshLink.Queued`, 16.384'lük sınırın karşılaştırıldığı sayı)
yazıcının her alışında okur: en büyüğü ve 100 ms'lik dilimlerin en büyüğü (bayt da aynı dilimlerde). Kuyruk derinliği yalnız
yazıcının aldığı anlarda görülür: yazıcı tıkanınca alış olmadığından o aradaki tepe kaçabilir, ama kuyruk boşalırken yazıcı onu
bir bir aldığı için tepeye yakın değeri görür. Dikiş ve sayaç `Yanki.Realtime`'ın iç üyeleridir, sınama düğümü onları
yansımayla, salt okuyarak, çerçeve başına bir kez okur. Düşen küme çerçeveleri düğümün dökümündendir
(`yanki.cluster.frames_dropped`).

**SQL penceresi** (`server/tools/Yanki.Cluster/scripts/sql-window.ps1 -Root <küme klasörü> [-WarmupSeconds 120]
[-OffsetSeconds 120] [-WindowSeconds 900]`): bir `load` koşusunun yanında başlatılır, yeni koşu klasörünü ve üretecin `ramp:`
satırını bekler, kümenin kendi LocalDB örneğinde trafik başı + ısınma + öteleme anında ve pencere kadar sonra
`sys.dm_exec_query_stats`'ın iki görüntüsünü alır (sorgu karması başına yürütme, işlemci, mantıksal okuma ve yazma, süre;
oluşturma anı ve plan kuşağı) ve farkını koşu klasörüne yazar (`sql-delta.txt`: deyim başına dakikada yürütme, dakikada
işlemci saniyesi, yürütme başına işlemci ve okuma). Yalnız okur.

**Kaos raporunda izinli tekrar** (P34; `m5-replay-duplicates`'ın kararı 2): olay dosyasının `replayBoundRepeats` zaman
çizelgesi tel çiftleri gibi geliş dilimine göre aralıklara yerleştirilir ve aralık başına (`inInterval.replayBoundRepeats`) ve
aralıklar dışında (`outsideIntervals.replayBoundRepeats`) yazılır; yargılanmaz. Bu alanı taşımayan eski bir olay dosyasında
değer `null`'dur.

**Zaman aşımına uğrayan gönderim** (`generator.timedOutSends`, en çok 100; sayaç `streams.<akış>.timeouts` değişmedi): 15 sn'de
onay almayan her kararlı durum gönderimi akışıyla, amaçlanan anıyla, metadata sıra numarasıyla (`n`; SQL'de
`dbo.messages.metadata` ile bulunur) ve yazıldığı bağlantının o ana kadar gidip gitmediğiyle (`connectionGone`) yazılır.
Dalgada bağlantısı giden bir gönderim üreteçte yeniden denenmez (giden kutusu kuralı yok); M2'den beri dalga ve kaos
denetimleri onu saymaz.

**Ağır koşuların koşulları.** Arka arkaya koşular `--source-ports`'u iki yarım aralık arasında değiştirmelidir (`20000-32499`,
`32500-44999`): öncekinin TIME_WAIT'teki dörtlüleri aynı aralıkta yeni bağlantıyı `AddressAlreadyInUse` ile düşürür. Dalgalı
koşularda Windows Defender'ın ağ denetimi (`NisSrv`) ve tarama motoru dalgadan sonraki birkaç saniyede 1–2,3 mantıksal işlemci
kullanır (koşunun kendi yeniden bağlanmaları); yabancı süreç kuralı onu dalganın [−5, +15] sn'sinde listeler, evreyi atmaz
(`docs/m5-measurements.md` bölüm 8; lider, 2026-12-21, `docs/m5-plan.md` P69). Bütün bağlantıları düşüren bir dalga fan-out
göndericilerini de düşürür: o saniyedeki gönderimleri atlanır (`skippedDisconnected`) ve üretecin hızını ±%1'in sınırında
bırakır (5.000 kişilik dalgada 20/sn'lik fan-out bazı koşularda 19,78/sn'yle sınırın hemen dışında kaldı, koşu geçersiz). Kaos sürücüsünün hız kuralı atlananı sayar,
dalga sürücüsününki henüz saymaz.

### M5 eklemeleri (`m5-measure-drill`, 2026-12-21)

4. satırın tatbikat koşusu ve çok düğümlü yeniden duyuru aralığı (`docs/m5-plan.md` 1.3 satır 4, P36, P48, P57 d; kayıt
`docs/m5-measurements.md` bölüm 14 ve 15).

**Yeniden duyuru aralığı** (`yanki-wsload --call-ring-gaps`; `yanki-cluster wave` ile `--wsload:call-ring-gaps -`). Arama
yükünde arananın bağlantısına gelen ve kendi durumu `RINGING` olan iki ardışık ipucu arasındaki süre (ilk çalma dahil;
kararlı pencerede amaçlanmış aramalar): `generator.calls.reannounceGapMs` (p50, p95, p99, en büyük) ve 5 sn'yi
(`CallContract.MaxReannounceSeconds`) aşanların sayısı `reannounceGapsOver5s`; ayrıca her aramanın son çalma ipucundan bitiş
ipucuna süre `lastRingToEndMs` ve 8 sn'yi aşanlar `lastRingToEndOver8s` (yeniden duyurusu büsbütün duran arama aralık
bırakmaz, burada görünür). Sınır 8 sn'dir, 5 değil: P70'ten beri duyuru (her düğüm, 3 sn'de bir) ve süre dolumu (zil zinciri:
3 sn aralık, 1 sn içinde talep, artı geçiş) ayrı takvimdedir, olağan işleyişte son çalma ipucu bitiş ipucundan ~7 sn'ye kadar
önce gelebilir (ölçülen p95 ~5,2, en kötü 6,1 sn; `docs/m5-measurements.md` bölüm 15). Ürünün sabitleri araç tarafından
okunamaz (`Yanki.Realtime`, `Yanki.Server`), sınır araçta sayıyla yazılıdır. Cihaz kendi çalma bitişinde susar: kişinin
gördüğü değişmedi. Yargılanmaz. Binlerce çalan arama için
yalnız yanıtsız plan seçilir (`--call-miss-share 1 --call-decline-share 0 --call-cancel-share 0`): saniyede `n` aramada
yaklaşık `30·n` arama çalar.

**Tatbikat** (`yanki-cluster drill`). Kümenin 0. ve 1. düğümü (`api`, küme bağlantısı açık), `--media <livekit-server.exe>`
`load`'daki gibi ve iki düğüm de medya düğümüyle yapılandırılmış, trafik `yanki-wsload drill`: birkaç istemci, her adım bir
kez, her adımda yeni kişiler (tohumdaki bir DM'nin iki üyesi; arayan düğüm 0'da, aranan düğüm 1'de). Seçenekler: `--steps`
(`a1,a2,b1,b2,c1,c2,d1,d2,d3,d4`), `--users 400` (çiftlerin arandığı ilk kullanıcılar), `--media-webhook on|off` (`off`: LiveKit'in
yapılandırmasında webhook yok, hiçbir oda bitişi ve ayrılış düğüme ulaşmaz), `--mesh-faults` (iki düğüm de
`yanki-testnode --testnode-mesh-faults`, aşağıda). İstemci bir aygıtın telde yaptığını yapar: oturumuyla `Hello`, `Welcome`,
duyurulan aralıkta ping, gelen her arama ipucunu iki saatle damgalar, `GET /api/v1/calls`'u protokolün 6. kuralındaki gibi
okur (her `Welcome`'dan hemen sonra, `ResyncRequired`'dan sonra [0, 1 sn] beklemeyle; kişinin kendi satırı `seat`'ten).
Kopuş, kapanış el sıkışması olmadan bırakılan sokettir. Adımlar:

| Adım | Ne yapılır | Ölçülen |
|---|---|---|
| `a1` | Aranan çalarken bağlantısı 10 sn kesilir, aynı düğüme döner | `Welcome`'dan çalan aramanın görülmesine (okuma ya da ipucu); kalan çalma süresi |
| `a2` | Aynısı, arayan kesintinin 2. saniyesinde iptal eder | `Welcome`'dan aramayı artık listelemeyen okumaya (istemci susar ve kapatır) |
| `b1` | Arananın iki cihazı (düğüm 1 ve 0) çalar, düğüm 1'deki kabul eder | Kabulün gönderilmesinden öteki cihazın çalmayı durduran ipucuna (sınır 1 sn) |
| `b2` | İki cihaz çalar, kimse yanıtlamaz | Cihazın kendi çalma bitişi (ipucunun geliş anı + `ringRemainingMs`, 4. kural) − aramanın `ringDeadline`'ı, kötü cihaz (sınır 2 sn); bitiş ipucunun gecikmesi ayrıca |
| `c1` | Kabulden sonra iki koltuğa sürücü birer `participant_joined` gönderir; o oturumlar LiveKit'te yoktur | Gönderimden aramanın bitiş ipucuna (kaybolan `participant_left`) |
| `c2` | Kabulden sonra sürücü odayı LiveKit'te siler | Silmeden bitiş ipucuna (kaybolan `room_finished`); odanın yeniden kurulduğu an |
| `d1` | Aranan çalarken sürücü düğüm 0'ı (aramayı yayımlayan) öldürür | Öldürmeden arananın düğüm 1'deki sonraki çalma ipucuna (sınır 10 sn) |
| `d2` | Küme bağlantısı düşürülür, sonra arama düğüm 0'da başlar; bağlantı 20 sn düşük kalır | Başlatmadan arananın düğüm 1'deki ilk çalmasına (sınır 10 sn; 20 sn'ye kadar beklenir) |
| `d3` | Aynısı, bağlantı başlatmanın yanıtından hemen sonra geri bırakılır (çevirici kendi beklemesiyle döner) | Aynı |
| `d4` | Aranan çalar, sonra bağlantı düşer ve arayan iptal eder | İptalden arananın cihazının susmasına (kendi çalma bitişi ya da ona ulaşan bitiş) |

`c1` ve `c2` `--media-webhook off` ile, `d2`, `d3` ve `d4` `--mesh-faults` ile koşar; `c1` gönderimden sonra iki koltuğun
da gönderilen oturumu tuttuğunu SQL'den okur (rota olayı kuyruğa alınca 200 döner); `d1` düğüm 0'ı öldürdüğü için grubunun sonuncusudur.
İstemcinin yapamadığını sürücüden koşunun `control` klasöründeki dosyalarla ister (`<n>.req` tek satır, yanıtı `<n>.done`):
`kill <düğüm>` (`kill` gibi TerminateProcess, damgası çağrıdan hemen önce), `room <arama>` (aramanın odasının LiveKit kimliği),
`joined <arama> <kişi>` (LiveKit'in imzaladığı gibi, koşunun sırrıyla HS256 ve gövdenin SHA-256'sı, düğüm 0'ın webhook ucuna;
odanın gerçek LiveKit kimliğiyle), `delete-room <arama>` (oda hizmetinin `DeleteRoom`'u), `seats <arama>` (SQL'den oturan
koltuk sayısı ve sürücünün gönderdiği oturumu tutanlar; kimlik yok). Yük aracının aramaları medya taşımaz
(P57 c): `joined` bir cihazın medya oturumunun doğuracağı tek anı yerine koyar; adı geçen oturum LiveKit'te olmadığından
katılımcı o andan beri gitmiştir ve ayrılışı hiç duyurulmaz. Rapor `yanki-e2e-drill/1`: adım başına ölçülen, sınır (satırın
sınır vermediği yerde yok), içinde mi ve ayrıntılar; sürücünün eylemleri zamanlarıyla; koşulları; LiveKit'in gördüğü; her
düğümün dökümünden arama işlerinin ve küme bağlantısının sayaçları (`nodeCounters`: `yanki.calls.jobs.*`, `yanki.cluster.*`;
öldürülen düğümün dökümü yoktur). Düğümlerin logları koşu klasörüne kopyalanır (`node-logs-<i>`). Çıkış 0
her adım sınırında, 1 değil, 3 kurulamadı. Anahtar, sır ve belirteç hiçbir dosyaya yazılmaz.

**Küme bağlantısını bilerek düşürmek** (`yanki-testnode --testnode-mesh-faults <klasör>`). Ürünün küme bağlantısındaki hata
enjeksiyonu dikişi (`MeshFaults`; üretimde boş) yansımayla kurulur; klasörde `partition` adlı dosya varken bütün eşler
bölünür (düğümün temizlik turu bağlantıyı bir sonraki tıkta düşürür, çevirici yeniden aramaz; bütünleştirme testlerinin
yolu), dosya silinince iyileşir. Düğüm bölünmeyi tutup bütün eşlerinin bağlantısı gidince klasöre `partitioned-<pid>` yazar.
Yansımayla ulaşılan üyeleri `MeshFaultSwitchTests` sabitler. `--testnode-mesh-dump` ile
birleşmez (tek dikiş, tek sahip).

### Küçük ölçekli doğrulama (2026-11-29, LocalDB, geliştirme makinesi)

- `yanki-seed run` 1M mesaj, 1.000 kullanıcı, varsayılan plan: 8.680 konuşma, 21.340 üyelik, toplu yükleme ~134.000 satır/sn,
  toplam 12 sn. `PK_messages` derinlik 3, sayfa doluluğu %85,3, parçalanma %26,8 (son günlerin eklemeleri);
  `IX_messages_id` %99,8 dolu; yeniden kurulan gönderici indeksi son günlerin rastgele eklemelerinden sonra %52,6 dolu.
- `yanki-wsload` 500 boşta bağlantı, gerçek `yanki.exe` (`Development`, http) ve bu veritabanı, 8 kaynak adresi: 500/500
  `Welcome`, kararlı durumda en az 500, port tükenmesi 0, 644 bağlantı (HTTP dahil). `/sync` bu dalda henüz 501 döndüğü için
  (`m2-chat` birleşmedi) `connections.synced` denetimi kaldı ve çıkış 1 oldu: araç bunu doğru raporladı. Sohbet ve fan-out
  gerçek sunucuda `m2-hub-inbound` ve `m2-chat` birleşince koşar; o zamana kadar süreç içi sahte sunucuyla sınanır
  (`server/tools/Yanki.LoadTools.Tests`).
- `yanki-cluster` (`m2-e2e-cluster`, aynı gün, aynı makine; tanı içindir, kayda geçmez): üç düğüm, 3.000 tohumlanmış kullanıcı (1M
  mesaj), 2.000 üreteç istemcisi + 30 kanarya, `load-1k-0`'a 200 msg/s + 100 msg/s sohbet, ısınma 20 sn, kararlı 3 dk, iki öldürme
  (tohum 7; 666 ve 1.333 istemci, 10/30 ve 20/30 kanarya düğümdeydi): **geçti**. Yeniden bağlanma en geç 2,1 sn (istemcinin [0, 2 sn]
  gecikmesi), `/sync` en geç 10,0 sn ([0, 8 sn] jitter), `t_recovered` 11,4 sn, pencere dışında yakalama/HTTP/boşluk doldurma 0,
  27,3M beklenen teslimde eksik, uyuşmazlık, hayalet ve geç teslim 0; düğümlerde kuyruk taşması 0. Bilerek bozulmuş koşu (aynı küme,
  bir öldürme, `--wsload:reconnect-at 15s --wsload:reconnect-fraction 0.05`: öldürme olmadan 100 bağlantı düşürüldü) **kaldı**:
  "100 connections dropped without a kill of their node". `load` (tek düğüm, 2.000 istemci, 1 dk) geçti.
- Küçük ölçekte bulunanlar: tohumlamadan hemen sonra başlayan düğüm, ilk mesh bağlantısının yakalamasında tohumun son saniyelerini
  (kimlik zamanı tohumlama anıdır) yeni sanıp rampa sırasında istemcilere itiyordu (bir düğümde 8 kuyruk taşması); sürücü artık
  tohum raporundan 15 sn geçmeden düğüm başlatmaz. Kanaryalar üreteçten önce trafiğe başlayınca denetim, üreteç istemcisinin ilk
  `/sync`'inden önceki bir mesajı eksik sayıyordu; kanaryalar artık rampadan sonra başlar.
- Lider kararlarının uygulanması (`m2-e2e-rules`, aynı gün, aynı makine; tanı içindir, kayda geçmez): üç düğüm, 3.000 tohumlanmış
  kullanıcı (1M mesaj), 2.000 üreteç istemcisi + 30 kanarya + 20 yolcu, `load-1k-0`'a 200 msg/s + 100 msg/s sohbet, ısınma 20 sn,
  kararlı 5 dk, `--rehome-spread 10s`, tohum 7: üç öldürmenin üçü de sayıldı (her öldürmede dağılım 667/667/666), her yuvaya dönüş
  18 sn sürdü ve dağılımı 667/667/666'ya getirdi (kapanıştan yeniden bağlanmaya en geç 153 ms); **geçti**. Yeniden bağlanma en geç
  2,0 sn, `/sync` en geç 9,9 sn, `t_recovered` 11,3–11,4 sn; 43,7M beklenen teslimde eksik, uyuşmazlık, hayalet ve geç teslim 0;
  aralıklar dışında gönderim hatası, zaman aşımı, kurtarma `/sync` hatası ve tel çifti 0 (aralık içinde öldürme başına 1–3 zaman
  aşımı ve 1–20 tel çifti, yuvaya dönüş başına 6–17 tel çifti); `Ack` + atlanan gönderim hızı 199,99/200 ve 99,99/100 msg/s;
  yolcular yakınsadı, öldürülen düğümde 6, 13 ve 0 yolcu vardı (yolcular yuvaya dönmediği için son düğümde birikir). Kuralların
  ısırdığı: yolcu deposunun DM'sinden bir mesajı kaybettiği koşu (`--probe:fault drop-peer-message`, bir öldürme) **kaldı** ("p0/dm:
  1 message(s) missing"); geçen koşunun dosyalarının bozulmuş kopyaları `chaos-verdict` ile: öldürme 2'de dağılım 1000/667/333
  yapılınca **geçersiz** ("2 counted kills"), kararlı durumun 2. saniyesine bir gönderim hatası eklenince ve aynı ana üç tel çifti
  eklenince **kaldı**. İlk denemede iki araç kusuru görüldü ve düzeltildi: yolcu kipi `--passengers`'ı gizli bir sır seçeneği sanıp
  reddediyordu; yuvaya dönüş tek okuyuculu kanalın desteklemediği `Count`'u okuyup sessizce duruyordu (aralık 130 sn'de kaldı).
- Soğuk önbellek adımı kümenin LocalDB veritabanında (`yanki_rules`, düğümler durmuşken, önce tam bir tarama): veritabanının
  arabellekteki sayfaları önce 27.480, sonra 53; işaretsiz bir veritabanında (`master`) betik hiçbir şey çalıştırmadan durdu.
  `up --no-seed` var olmayan bir veritabanında nedenini yazıp 2 ile çıktı.
- Kural paketinin incelemesinden çıkan kararların uygulanması (`m2-e2e-record`, aynı gün, aynı makine; tanı içindir, kayda geçmez):
  üç düğüm, 15.050 tohumlanmış kullanıcı (50M mesaj), 2.000 üreteç istemcisi + 30 kanarya + 20 yolcu, `load-1k-0`'a 200 msg/s +
  100 msg/s sohbet, ısınma 20 sn, kararlı 5 dk, `--rehome-spread 10s`, tohum 7: üç öldürme sayıldı, her yuvaya dönüş 17,5–18,0 sn
  sürdü, yuvaya dönenlerin kapanıştan yeniden bağlanması en geç 143 ms, `/sync`'i en geç 8,0 sn; yuvaya dönüş aralıklarındaki 53 sn'de
  taşınmayan istemcilerin 1,16M ilk gelişinde yakalama, HTTP ve boşluk doldurma 0; **geçti**. Bu koşunun dosyalarının bozulmuş
  kopyaları `chaos-verdict` ile: yuvaya dönüş 1'in ortasına taşınmayan bir istemcinin gönderim hatası eklenince **kaldı** (R3);
  aynı aralığın bir dilimine taşınmayan istemcilerin zaman çizelgesinde üç HTTP doldurma eklenince **kaldı** (R3); yuvaya dönen bir
  istemcinin yeniden bağlanması 6 sn yapılınca **kaldı** ("rehome 1 generator: 1 reconnects over 5 s"; R6); yuvaya dönen bir
  istemcinin kurtarma `/sync`'i 500 yapılınca **kaldı** (R6); üretecin olay dosyasına bir yuvaya dönüş görevi istisnası yazılınca
  **geçersiz** (R2); kanaryaların sohbet hızı %10 düşürülünce **geçti** ve rapor hızı `judged: false` ile yazdı (hız kuralı yalnız
  üretecin); koşu klasöründen dökümler ve tohumlama raporu silinince rapor sunucu toplamlarını `present: false` ve koşulların
  tohumlama kısmını yok diye yazdı (R4). R2'nin zaman aşımı ayrımı (kapatılmamış istemci geçersiz, kapanıp dönmeyen kaldı) sürücünün
  döngüsündedir, dosyadan yeniden değerlendirilemez; bu koşuda zaman aşımı olmadı, ayrım yalnız kodla gösterilmiştir.
- Ölçü aletleri ve lider kararı 2 (`m2-stab`, 2026-11-30, aynı makine; tanı içindir, kayda geçmez): üç düğüm, 3.000 tohumlanmış
  kullanıcı (1M mesaj), 2.000 üreteç istemcisi + 30 kanarya, yolcu yok, `load-1k-0`'a 200 msg/s + 100 msg/s sohbet, ısınma 20 sn,
  kararlı 3 dk, iki öldürme, `--rehome-spread 10s`, tohum 7: **geçti**. Üç düğümün dökümü çalışma zamanı öğesini taşıdı (sunucu
  GC'si, 4–6 yığın; düğüm başına toplam GC duraklaması 229–757 ms, en uzun 30–41 ms; duruş algılayıcıda 100 ms'yi aşan gecikme 0)
  ve oturum araması ölçülerini: öldürülmeyen bir düğümde, yeniden bağlanma dalgasında uçuşta en çok 167 arama, arama süresinin en
  büyüğü 47,6 ms ve bunun 47,3 ms'si bağlantı beklemesi. Üretecin raporu `runtime` ve saniye başına en büyük gecikmeyi (en çok
  12,1 ms), olay dosyası dilim başına en büyüğü (`maxUs`) taşıdı; karar `generatorStops`'u dilim başına dosyadan okudu. Kuralın
  ısırması ve geçirmesi kayıtlı chaos-3'ün kopyalarında gösterildi (`docs/m2-measurements.md` "Madde 4", Sonuçlar). İlk denemede bir
  araç kusuru görüldü ve düzeltildi: Ctrl+C'yi yok sayan bir kabuktan (durum alt süreçlere geçer) başlatılan düğümler düzgün
  durdurmayı da yok sayıyor, 60 sn sonra dökümsüz öldürülüyordu (`down` ve koşu sonu dahil; ürünün değil sürücünün kusuru); sürücü
  artık düğüm başlatmadan önce kendi Ctrl+C durumunu açar (`Native.AllowCtrlC`).
