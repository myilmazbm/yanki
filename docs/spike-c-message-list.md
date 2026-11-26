# Spike C — react-virtuoso ile 100k mesajlık liste

**Soru:** Planın web istemcisi için seçtiği sanal liste (react-virtuoso, `docs/plan-v1.md` §4.2), gerçek bir
konuşma görünümünün ihtiyaç duyduğu biçimde (farklı yükseklikte satırlar, alttan başlayan liste, geçmişin üste
yüklenmesi, alta yeni mesaj gelmesi, uzak bir mesaja atlama) **100.000 mesajı 60 fps'te** taşıyabilir mi?
Çıkış kriteri: "100k listede 60 fps" (§9, M0). İlgili bütçe satırı: "100k mesajlı kanal — 60 fps — ≤60 DOM
satırı" (§6).

**Durum:** ölçüt ölçümden önce yazıldı (§1); yöntem, sonuçlar ve karar aşağıdaki bölümlerde.

---

## 1. Geçme ölçütü (ölçümden önce sabitlendi)

Plan "60 fps" ve "≤60 DOM satırı" der; yüzdelik, en kötü kare veya hedef istemci donanımı vermez. Bu yüzden
"60 fps" aşağıdaki gibi işletimsel hale getirildi. Plan'da sayısı olan yerde planın sayısı kullanıldı.

**Kare süresi.** Tarayıcının kendi kare saatinden okunur: ardışık `requestAnimationFrame` zaman damgaları
arasındaki fark (React'ten değil). Ölçüm ekranı 120 Hz olduğu için normal kare aralığı 8,3 ms'dir; ölçüt 60 Hz
cinsinden tanımlanır ve ekran tazeleme hızından bağımsızdır:

- **Bütçe içi kare:** aralık ≤ 20 ms (16,7 ms + vsync titremesi payı). 60 Hz ekranda kaçırılan bir kare ≥ 33 ms,
  120 Hz ekranda ≥ 25 ms aralık üretir; ikisi de 20 ms'nin üstündedir.
- **Düşen kare (60 Hz eşdeğeri):** her aralık için `max(0, round(aralık / 16,67) − 1)`; toplamı, senaryo
  süresindeki 60 Hz kare yuvası sayısına (`süre / 16,67`) bölünür.
- Raporlanan ayrıca: kare sayısı, medyan / p95 / p99 aralık, > 16,7 ms (yani > 20 ms) ve > 33 ms (yani > 36,7 ms)
  kare payı, en uzun kare.

**Senaryo başına kapılar.**

| Senaryo | Kapı |
|---|---|
| S1 hızlı sürekli kaydırma yukarı, S2 aşağı, S4b geçmiş yüklenirken yukarı kaydırma | 60 Hz kare yuvalarının **≥ %95'i teslim** (düşen ≤ %5); **en uzun kare ≤ 50 ms** (RAIL "uzun görev" sınırı: kullanıcının takılma olarak gördüğü eşik) |
| S3 uzak mesaja atlama (10 atlama) | her atlama **≤ 100 ms'de yerine oturur** (RAIL yanıt bütçesi); en uzun kare ≤ 100 ms |
| S4a durağan görünümde üste 50 eski mesaj ekleme | görünümdeki ilk satır **≤ 1 px kayar** (ekleme sonrası 30 karenin hiçbirinde); en uzun kare ≤ 50 ms |
| S5a altta dururken yeni mesaj | yeni mesaj **≤ 100 ms'de görünür ve liste altta kalır**; en uzun kare ≤ 50 ms |
| S5b yukarı kaydırılmışken yeni mesaj | görünümdeki ilk satır **≤ 1 px kayar**, liste alta atlamaz; en uzun kare ≤ 50 ms |
| Tümü | aynı anda DOM'daki satır sayısı **≤ 60** (§6) |
| İlk görüntü | listenin bağlanmasından en yeni mesajın altta boyanmasına kadar **≤ 50 ms** (§6 "Kanal geçişi ≤50 ms bellekten"; veri üretimi hariç, çünkü üründe veri depodan gelir) |

JS heap'i için planda sayı yok; bilgi amaçlı raporlanır ve §6'daki "Masaüstü RSS ≤300 MB mesajlaşma" ile
kıyaslanır.

**Tekrar ve karar kuralı.** Her senaryo her modda en az üç kez çalıştırılır. Kapı, üç koşunun **medyanına**
uygulanır; yayılım (en iyi–en kötü) tabloda gösterilir ve tek bir koşuda kırmızı olan kapı ayrıca belirtilir.

- **Geçti:** tüm kapılar hem doğal hızda hem 4× CPU yavaşlatmasında yeşil.
- **Koşullu geçti:** doğal hızda tüm kapılar yeşil, 4× yavaşlatmada bazıları kırmızı; ya da kapılar yalnızca
  belirli ayarlarla yeşil (ayarlar M2–M3 için şart olarak yazılır).
- **Kaldı:** belgelenmiş iyileştirmeler denendikten sonra doğal hızda bir kapı kırmızı.
