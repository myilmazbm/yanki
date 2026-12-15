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
