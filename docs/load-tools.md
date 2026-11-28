# Yük ve ölçüm araçları: ölçü tanımları (taslak)

Durum: taslak (`m2-contracts-protocol`). Bu bölüm `docs/m2-plan.md` §1.3'teki her sayının **neyle, hangi saatle, nereden
nereye** ölçüldüğünü tanımlar; araçların kendisi (`yanki-wsload` v1, `Yanki.Seed`, kaos sürücüsü, `chat-probe`) ve kullanım
kılavuzu `m2-loadtools` ve `m2-e2e` tarafından bu belgeye eklenir. Koşu koşulları ve kayıt kuralları `docs/m2-plan.md` §6'dadır;
sayılar `docs/m2-measurements.md`'ye yazılır. Tanımlar burada bir kez yazılır; araç ve rapor onları değiştirmez, ancak lider değiştirir.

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
  sonraki 2 dakikaya kadar. Kararlı durum bunu izleyen ve en az 20 dk süren penceredir; bütün sayılar bu pencereden.
- **Geçerlilik.** Bir koşu yalnız şunların hepsi sağlanırsa geçerlidir; değilse sayı kaydedilmez, "geçersiz" ve nedeni yazılır:
  üreteç doymamış (aşağıda), port tükenmesi hatası 0, ulaşılan hız hedefin ±%1'i içinde, kararlı durum ≥ 20 dk.
- **Üreteç doygunluğu.** Zamanlayıcı gecikmesi = gerçek gönderim anı − `t_intended`. p99'u 5 ms'yi aşarsa ya da üreteç süreci
  işlemcisinin ortalaması kendisine ayrılan çekirdeklerin %80'ini aşarsa üreteç doymuştur.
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
(≤ 15 sn, yukarıdaki tablo) tabidir; bu konuşmaların teslimi ayrı raporlanır.

**Pencere dışı canlılık**: öldürme pencereleri dışında hayatta kalan düğümler arasındaki teslimler canlı yoldandır. Bu aralıklarda
koşu şu durumlardan biri olursa başarısızdır: yakalama (`CATCH_UP`) sayısı sıfırdan büyük; HTTP doldurma sayısı sıfırdan büyük;
düğümün SQL'den boşluk doldurması (`GAP_FILL`, T2) bu aralıklardaki teslimlerin on binde birini (%0,01) aşıyor. Oran, aynı
aralıklardaki `GAP_FILL` teslimlerinin bütün teslimlere (her yol, ilk gelişler) bölümüdür.

**Kayıp ölçütü** (§1.3): SQL'deki `(conversation_id, seq, id)` kümesi, her alıcının üyesi olduğu konuşmalar için alıcının
durumuyla `id` üzerinden karşılaştırılır; eksik ve çift ayrı sayılır, ikisi de 0 olmalıdır.

## §1.3 madde 5: veri

| Sayı | Ölçen | Başlangıç | Bitiş | Not |
|---|---|---|---|---|
| Geçmiş p99 (< 50 ms) | HTTP üreteci (açık döngü 500 istek/sn) | `t_intended` | yanıt gövdesinin son baytı | imleçsiz son sayfa ve `beforeSeq` sayfaları; soğuk ve sıcak önbellek ayrı; soğukta istek başına fiziksel okuma |
| `/sync` p99 (< 100 ms) | HTTP üreteci | `t_intended` | yanıt gövdesinin son baytı | iki hız: periyodik uzlaşma (bağlantı sayısı / 10 dk) ve madde 4'ün yeniden bağlanma dalgası (etkilenen istemci / 8 sn jitter penceresi); üyelik sayısı en yüksek onda birlik kullanıcı dilimi ayrıca |

**Soğuk önbellek** = koşudan önce `CHECKPOINT` + temiz arabellek (`DBCC DROPCLEANBUFFERS`), her istek ayrı bir konuşmaya
(§6). Veri boyutu, dağılımı, sayfa doluluğu ve indeks derinliği her koşuyla kaydedilir.

## Kayıt

Her sayı `docs/m2-measurements.md`'de §6'nın koşullarıyla durur: makine sınıfı (ad yok), işlemci maskeleri, SQL sürümü ve
bellek sınırı, veri boyutu, `ws`/`wss`, güç planı, VM'lerin durumu, önbellek durumu, koşu süresi. En az üç koşu; en kötüsü
raporlanır. Yapılamayan ölçüm "yapılamadı" ve nedeniyle yazılır; tahmin sayı olarak yazılmaz. CI'da zamanlama iddiası yoktur.
