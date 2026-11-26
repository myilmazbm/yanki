# Spike C — react-virtuoso ile 100k mesajlık liste

**Soru:** Planın web istemcisi için seçtiği sanal liste (react-virtuoso, `docs/plan-v1.md` §4.2), gerçek bir
konuşma görünümünün ihtiyaç duyduğu biçimde (farklı yükseklikte satırlar, alttan başlayan liste, geçmişin üste
yüklenmesi, alta yeni mesaj gelmesi, uzak bir mesaja atlama) **100.000 mesajı 60 fps'te** taşıyabilir mi?
Çıkış kriteri: "100k listede 60 fps" (§9, M0). İlgili bütçe satırı: "100k mesajlı kanal — 60 fps — ≤60 DOM
satırı" (§6).

**Durum:** **koşullu geçti** (§5). Ölçüt ölçümden önce yazıldı ve sonra değiştirilmedi (§1).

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

---

## 2. Yöntem

**Düzenek.** `clients/apps/spike-message-list` — ürün değil, ölçüm düzeneği. Tek bir React 19 sayfası (Vite üretim
derlemesi, React'in üretim yapısı): solda 280 px kenar çubuğu, üstte başlık, altta yazma alanı, arada
react-virtuoso `Virtuoso` listesi. Liste gerçek bir konuşma görünümü gibi kurulur: `data` + `firstItemIndex`
(zıplamasız prepend), `initialTopMostItemIndex: { index: 'LAST', align: 'end' }` (en yeni mesajla alttan başlar),
`followOutput` (altta iken yeni mesajı izler, yukarıdayken izlemez), `computeItemKey` (mesaj kimliği), satırlar
`React.memo` ile sarılı (üründe bunu React Compiler yapacak, §4.2). Hiç sunucu veya ağ çağrısı yok.

**Veri.** Tarayıcıda bir tohumdan (`20261126`, mulberry32) belirlenimci üretilir; aynı tohum her makinede aynı
satırları verir (`test/messages.test.ts` bunu korur). 100.000 yüklü mesaj + üste eklenecek 5.000 eski mesaj
(100 sayfa × 50); mesajlar arasına gün değişiminde gün ayırıcı satırı girer (~210 ayırıcı). Mesaj karışımı:
%55 tek satır (2–11 kelime), %30 orta (15–44 kelime, 1–3 satır), %10 uzun (1–3 paragraf, 40–120 kelime/paragraf,
çok satıra sarılır), %5 bilinen boyutlu görsel yer tutucusu (320×180, 320×240 veya 240×320) + kısa altyazı.
Aynı göndericinin 5 dakika içindeki ardışık mesajı başlıksız "devam" satırıdır (avatar/ad yok, solda saat).
Metin Türkçe ve İngilizce kelime karışımıdır (ğ, ş, ı, ö, ü, ç ile metin biçimleme yolu da çalışır).

**Senaryolar** (her sayfa yüklemesinde bu sırayla):

| | Ne yapılır |
|---|---|
| İlk görüntü | `mount()` çağrısından, en yeni mesaj DOM'da ve liste altta olacak şekilde boyanana kadar geçen süre |
| S1 | En alttan 6 sn boyunca 5.000 px/sn yukarı kaydırma (hiç ölçülmemiş satırlara doğru) |
| S2 | 2.000. mesaja atlayıp 6 sn boyunca 5.000 px/sn aşağı kaydırma (yine ölçülmemiş satırlar) |
| S3 | Yüklü aralığın %5, 93, 31, 77, 12, 58, 99, 2, 45, 86'sındaki mesaja `scrollToIndex({ align: 'center' })` ile 10 atlama; her biri 600 ms izlenir |
| S4a | Listenin en üstüne gidip, kıpırdamadan 5 kez 50 eski mesaj ekleme (`firstItemIndex` −50); görünümdeki ilk satırın konumu 600 ms boyunca her karede ölçülür |
| S4b | En üstten 6 sn boyunca 5.000 px/sn yukarı kaydırma; `startReached` her tetiklendiğinde 20 ms sonra 50 eski mesaj eklenir (yerel önbellekten gelen sayfa) |
| S5a | En alta gidip 15 yeni mesaj; her biri 600 ms izlenir: yeni mesaj görünür ve liste altta mı |
| S5b | En yeni mesajın 300 mesaj yukarısına atlayıp 15 yeni mesaj; görünümdeki ilk satırın konumu izlenir, liste alta atlamamalı |

**Kare ölçümü.** Kare zamanı tarayıcının kendi kare saatinden (`requestAnimationFrame` zaman damgası) okunur;
React'in hiçbir ölçümü kullanılmaz. Uzun kareler için ayrıca Long Animation Frames API'si kaydedilir (hangi
betiğin, ne kadar stil/yerleşim). DOM düğüm ve satır sayısı her 10 karede bir örneklenir.

**Tarayıcı ve ekran: neden headless ve sanal 60 Hz saat.** İlk plan, 120 Hz ekranda açık (headed) Edge
penceresiydi (§1'deki 120 Hz cümlesi o planı anlatır; §1 ölçümden sonra değiştirilmedi). Ölçüm makinesine uzak
masaüstüyle bağlanılıyordu ve o oturumda masaüstü bileşimi ~32 Hz'de çalışır: açık pencere de, normal headless
de boş bir sayfada bile 31,25 ms aralıkla kare üretti. Bu, listeden bağımsız bir tavan olduğu için ölçümü
anlamsız kılar. Bu yüzden:

- Microsoft Edge 158 (makinede kurulu, `playwright-core` `msedge` kanalı; hiçbir tarayıcı indirilmedi), **yeni
  headless** kipte, **GPU ile bileşim ve rasterleştirme** (`edge://gpu` her koşuda okunur: "Compositing: Hardware
  accelerated", "Rasterization: Hardware accelerated", ANGLE/D3D11 ayrık GPU üzerinde).
- `--disable-gpu-vsync --disable-frame-rate-limit`: tarayıcı ekran saatini beklemeden kareyi biter bitmez üretir.
  Sayfadaki 1 px'lik, yalnız bileşiciyi ilgilendiren bir öğe her karede değişir ki boşta da kare akışı sürsün
  (çözünürlük ~0,1–0,4 ms).
- Bunun üstüne **sanal bir 60 Hz vsync** kurulur (`src/frames.ts`): her 16,67 ms sınırından sonraki ilk rAF bir
  "kare başlangıcı"dır; kaydırma adımı, konum ölçümü ve kare damgası yalnız bu karelerde olur. Bir karenin işi
  (kaydırma olayı, Virtuoso hesabı, React render, stil/yerleşim/boyama, commit) 16,7 ms'ye sığmazsa bir sonraki
  sanal kare gecikir ve aralık 16,7 ms'yi aşar — gerçek 60 Hz ekranda kaçırılan karenin karşılığı. Gerçek bir
  60/120 Hz ekranda aynı kod doğrudan vsync'i izler.
- Kaydırma, sanal her karede `scrollBy` ile zamana orantılı (5.000 px/sn) yapılır; tekerlek olayı değil. Böylece
  her koşu aynı konumlardan geçer ve koşular karşılaştırılabilir olur. Virtuoso için kaydırmanın kaynağı fark
  etmez (yalnız `scroll` olayını dinler); tekerlekle gelen bileşici-iş-parçacığı kaydırması ölçülmedi.
- Kaydırırken, görünümün üçte birinin altındaki bir satır her karede izlenir: konumu, uygulanan kaydırma adımının
  beklediği yerden 1 px'ten fazla saparsa bu bir **görsel sıçramadır** (ör. geç uygulanan boyut düzeltmesi).
  Bu ölçüt §1'de yoktu; kaydırma kalitesini göstermek için eklendi ve kapı değildir.
- Görünüm 1920×1080 CSS px, `deviceScaleFactor` 1 (tam HD ofis monitörü, %100 ölçek); listenin yüksekliği 936 px.
- CPU yavaşlatması: DevTools protokolü `Emulation.setCPUThrottlingRate` (1 = doğal, 4 = zayıf ofis PC'si yerine).
  Yalnız oluşturucu (renderer) ana iş parçacığını yavaşlatır; GPU ve rasterleştirme iş parçacıkları doğal hızda
  kalır.
- Heap: `HeapProfiler.collectGarbage` sonrası `Runtime.getHeapUsage` — veri üretildikten sonra ve liste
  bağlanıp 1 sn beklendikten sonra.
- Her mod 3 kez, sırayla (doğal, 4×, doğal, 4×, …), her koşu yeni bir tarayıcı süreciyle.

**Donanım.** 16 çekirdekli (32 iş parçacıklı) güncel üst sınıf masaüstü x86-64 CPU, 128 GB RAM, ayrık üst sınıf
GPU (D3D11 üzerinden ANGLE), Windows 11; fiziksel ekran 2560×1440 / 120 Hz, ama ölçüm uzak masaüstü oturumundan
yapıldı (yukarıya bakın). Bu makine tipik bir ofis PC'sinden tek çekirdekte kabaca 2–3 kat hızlıdır; 4× yavaşlatma
bu yüzden "eski/düşük sınıf ofis PC'si"ne yakın, kaba bir vekildir, ölçüm değildir.

**Çalıştırma.**

```bash
cd clients && pnpm --filter @yanki/spike-message-list run measure                 # 3 koşu × (doğal, 4×)
pnpm --filter @yanki/spike-message-list run measure -- --query "skipRaf=1" --label skipRaf
pnpm --filter @yanki/spike-message-list run dev                                    # elle bakmak için, ?auto=1
```

`measure` CI'da çalışmaz ve `typecheck`/`lint`/`test`/`format` görevleri onu başlatmaz. Ayar varyantları URL
parametresiyle verilir (`src/settings.ts`): `defaultItemHeight`, `estimates=1` (`heightEstimates`),
`increaseViewportBy`, `overscan`, `skipRaf=1` (`skipAnimationFrameInResizeObserver`), `memo=0`, `loaded`.

---

## 3. Sonuçlar

**Hangi koşular sessiz makinede.** §3.1 (temel, 3 × 2 koşu) ve §4'teki varyant taraması (her varyant 1 × 2 koşu)
makinede başka iş yokken alındı (2026-11-26). §4'ün sonundaki S4b hata ayıklama koşusu, makinede başka bir
ajanın derleme/test yükü varken alındı ve **"yük altında"** işaretlidir; ondan kare süresi okunmaz, yalnız sıçramaların
zamanı okunur.

### 3.1 Temel ayarlar (kütüphane varsayılanları + `React.memo`), 3 koşu, medyan (en iyi–en kötü)

Aralıklar sanal 60 Hz karelerin başlangıçları arasındadır (§2). "> 16,7" = > 20 ms, "> 33" = > 36,7 ms (§1).

**Doğal hız.** İlk görüntü 32,3 ms (32,3–32,4); veri üretimi 156 ms; JS heap veri üretildikten sonra 54,8 MB,
liste bağlandıktan sonra 56,1 MB.

| Senaryo | Kare | Medyan | p95 | p99 | > 16,7 % | > 33 % | En uzun | 60 Hz teslim % | DOM düğümü | Satır | İşlem |
|---|---|---|---|---|---|---|---|---|---|---|---|
| S1 yukarı | 359 | 16,7 | 16,8 | 16,9 | 0,00 | 0,00 | 16,9 (16,9–17,0) | 100 | 187 | 24 | sıçrama ≤ 418 px, 30–32 karede |
| S2 aşağı | 359 | 16,7 | 16,8 | 16,9 | 0,00 (0–0,28) | 0,00 | 19,0 (17,1–20,7) | 100 | 185 | 26 | sıçrama ≤ 2,1 px |
| S3 atlama | 369 | 16,7 | 16,8 | 16,9 | 0,00 | 0,00 | 17,9 (16,9–18,4) | 100 | 324 | 43 | 30/30 yerinde, oturma ≤ 30,8 ms |
| S4a prepend, durağan | 184 | 16,7 | 16,8 | 16,9 | 0,00 | 0,00 | 17,0 | 100 | 177 | 22 | 15/15, kayma 0,0 px |
| S4b prepend + yukarı | 359 | 16,7 | 16,8 | 16,9 | 0,00 | 0,00 | 17,0 (17,0–19,4) | 100 | 177 | 22 | 7–8 sayfa; sıçrama ≤ 512 px, 34–35 karede |
| S5a altta yeni mesaj | 554 | 16,7 | 16,8 | 16,9 | 0,00 | 0,00 | 17,1 | 100 | 193 | 24 | 45/45 görünür, ≤ 30,9 ms |
| S5b yukarıda yeni mesaj | 554 | 16,7 | 16,8 | 16,8 | 0,00 (0–0,36) | 0,00 | 17,0 (16,9–21,5) | 100 | 114 | 14 | 45/45, kayma 0,0 px, alta atlamadı |

**4× CPU yavaşlatma.** İlk görüntü **168,3 ms (165,4–186,7)**; veri üretimi 707 ms; heap 54,8 / 56,1 MB.

| Senaryo | Kare | Medyan | p95 | p99 | > 16,7 % | > 33 % | En uzun | 60 Hz teslim % | DOM düğümü | Satır | İşlem |
|---|---|---|---|---|---|---|---|---|---|---|---|
| S1 yukarı | 359 | 16,7 | 17,3 | 18,9 (18,2–20,3) | 0,56 (0,28–1,11) | 0,00 | 22,4 (21,9–22,8) | 100 | 187 | 24 | sıçrama ≤ 424 px, 30–39 karede |
| S2 aşağı | 359 | 16,7 | 17,1 | 17,3 | 0,00 | 0,00 | 17,3 | 100 | 185 | 26 | sıçrama ≤ 2,1 px |
| S3 atlama | 369 | 16,7 | 17,1 | 19,8 | 0,54 (0,27–0,54) | 0,00 | 20,6 | 100 | 324 | 43 | 30/30, oturma ≤ 33,8 ms |
| S4a prepend, durağan | 184 | 16,7 | 17,3 | 25,4 | 2,17 (2,17–3,26) | 0,00 | 25,7 | 98,91 (98,36–99,45) | 177 | 22 | 15/15, kayma 0,0 px |
| S4b prepend + yukarı | 359 | 16,7 | 17,2 | 27,2 (25,8–28,5) | 2,51 (2,23–3,06) | 0,00 | 32,1 (30,7–32,7) | 98,05 (98,05–98,60) | 186 | 25 | 7–8 sayfa; sıçrama ≤ 512 px, 26–29 karede |
| S5a altta yeni mesaj | 554 | 16,7 | 17,2 | 17,3 | 0,00 | 0,00 | 18,2 | 100 | 193 | 24 | 45/45, ≤ 30,5 ms |
| S5b yukarıda yeni mesaj | 554 | 16,7 | 17,1 | 17,3 | 0,00 | 0,00 | 19,0 | 100 | 114 | 14 | 45/45, kayma 0,0 px |

Hiçbir koşuda 50 ms'yi aşan kare (Long Animation Frame kaydı) yok. "DOM düğümü" tüm belgedir; "Satır" Virtuoso'nun
o an DOM'da tuttuğu öğe sayısıdır.

### 3.2 Kapılara göre

| Kapı | Doğal | 4× |
|---|---|---|
| Kaydırma: teslim ≥ %95, en uzun ≤ 50 ms | yeşil (100 %, ≤ 20,7 ms) | yeşil (≥ %98,05, ≤ 32,7 ms) |
| Atlama ≤ 100 ms, en uzun ≤ 100 ms | yeşil (≤ 30,8 ms) | yeşil (≤ 33,8 ms) |
| Durağan prepend kayma ≤ 1 px | yeşil (0 px) | yeşil (0 px) |
| Altta yeni mesaj ≤ 100 ms | yeşil (≤ 30,9 ms) | yeşil (≤ 30,5 ms) |
| Yukarıdayken yeni mesaj kayma ≤ 1 px, alta atlamaz | yeşil | yeşil |
| DOM'da ≤ 60 satır | yeşil (en çok 43) | yeşil (en çok 43) |
| İlk görüntü ≤ 50 ms | yeşil (32,3 ms) | **kırmızı (168,3 ms)** |

Ölçüt dışı, ama ürün için önemli bulgu: **varsayılan ayarla yukarı kaydırırken içerik görünür biçimde sıçrıyor**
(S1, S4b: 6 sn'de ~30 karede, 500 px'e kadar). Aşağı kaydırmada yok (≤ 2 px, alt-piksel yuvarlama).

---

## 4. Ne denendi, ne değişti

Her varyant 1 koşu × (doğal, 4×), sessiz makinede. Yalnız sayıyı oynatanlar yazıldı.

| Varyant | Yukarı kaydırma sıçraması (S1) | S4b sıçraması | İlk görüntü doğal / 4× | Kareler / diğer |
|---|---|---|---|---|
| temel | ≤ 418 px, ~31 kare | ≤ 512 px, ~34 kare | 32 / 168 ms | §3.1 |
| `skipAnimationFrameInResizeObserver` | **≤ 1,6 px, 6–7 kare** (giderildi) | ≤ 324–405 px, 14 kare (yarıya indi) | 32 / 161 ms | değişmedi; atlama oturma doğalda 30,8 → 16,4 ms |
| `defaultItemHeight=80` | ≤ 266 / 89 px, 32–35 kare | ≤ 172–262 px, 36–49 kare | 32 / 159 ms | değişmedi |
| `increaseViewportBy=600` | değişmedi | **kötüleşti** (4×'te 1.700 px) | 32 / 174 ms | 4×'te durağan prepend **1.592 px kaydı**, satır 59–99 (§6 sınırını aşar) |
| `heightEstimates` (içerikten tahmin) | ≤ 40 px ama 55–57 kare | — | **170 / 635 ms** | **bozuk:** prepend'de 4,7–16 sn donma; dizi yalnız ilk veriyi kapsar, prepend'le hizası kayıyor |
| `memo=0` (satırlar memo'suz) | değişmedi | değişmedi | 32 / 169 ms | fark yok (satırlar zaten ucuz) |

**İlk görüntü (4×) neden 168 ms.** V8 profilinde (bağlanma sırasında, 100 µs örnekleme) JavaScript'in toplam payı
~70 ms; kalan süre "(program)", yani stil/yerleşim/boyama ve kare beklemesi. Hiçbir varyant bunu belirgin
değiştirmedi (159–174 ms). Bunun 100.000 öğeye mi yoksa ilk görünümün (24 satır, ilk metin biçimleme) maliyetine
mi bağlı olduğu ayrıştırılamadı: `loaded=2000` denemesi düzenekte bir uç durumda takıldı ve tamamlanmadı.

**S4b sıçraması (`skipAnimationFrameInResizeObserver` ile).** Yük altında alınmış bir hata ayıklama koşusunda
sıçramaların zamanı prepend zamanlarıyla eşleşmiyor (en yakın prepend 100–600 ms uzakta); yani sıçrama prepend'in
kendisinden değil, prepend edilmiş, henüz ölçülmemiş satırların görünüme girerken düzeltilmesinden geliyor gibi.
Kök neden bu spike'ta bulunmadı.

---

## 5. Karar: **koşullu geçti**

react-virtuoso 100.000 mesajı 60 fps'te taşıyor: kaydırma, atlama, üste ekleme ve yeni mesaj senaryolarının
hepsinde, doğal hızda ve 4× CPU yavaşlatmada 60 Hz karelerin ≥ %98'i teslim edildi, hiçbir kare 33 ms'yi
aşmadı ve DOM'da en çok 43 satır vardı. Üste ekleme (`firstItemIndex`) ve yeni mesaj (`followOutput`) görünümü
kaydırmadı. Koşullar:

1. **4× yavaşlatmada ilk görüntü 168 ms**, kapı 50 ms. Doğal hızda 32 ms. Zayıf bir ofis PC'sinde kanal açılışı
   §6'daki "≤ 50 ms bellekten" bütçesini tutmayabilir.
2. **Yukarı kaydırmada görsel sıçrama.** `skipAnimationFrameInResizeObserver` düz yukarı kaydırmadaki sıçramayı
   gideriyor; geçmiş yüklenirken yukarı kaydırmada yarıya indiriyor ama gidermiyor. Bu bir kare hızı sorunu
   değil, kalite sorunu; ama "sohbet geçmişinde yukarı kaydırmak" ürünün en sık hareketidir.

Önerilen ayarın (`skipRaf=1`) üç koşuluk doğrulaması 2026-11-26'da sessiz makinede yapıldı (3 × 2 koşu, medyan):

| | doğal | 4× |
|---|---|---|
| Teslim edilen 60 Hz kare, tüm senaryolar | %100 | en düşük %98,33 (S4b), %98,36 (S4a); diğerleri %100 |
| 33 ms'yi aşan kare | yok | yok |
| En uzun kare | 21,5 ms (S5b) | 31,4 ms (S4b) |
| İlk çizim | 32,3 ms | 157,5 ms (154,5–171,8); 50 ms kapısı tutmuyor |
| S1 yukarı kaydırma, en büyük sıçrama | 1,6 px | 1,6 px |
| S4b kaydırırken prepend, en büyük sıçrama | 323,8 px | 559,9 px |
| Atlama / ekleme yerleşme süresi (en çok) | 30,9 ms | 30,1 ms |

Sonuç taramadaki tek koşuyla aynı yönde: kare bütçesi tutuyor, düz yukarı kaydırmadaki sıçrama gidiyor, kaydırırken
prepend sıçraması kalıyor (4×'te taramada görülen 324–405 px'ten büyük: 560 px). Hüküm değişmez. Tekrar komutu:

```bash
cd clients && pnpm --filter @yanki/spike-message-list run measure --query skipRaf=1 --label skipRaf
```

## 6. M2–M3 gerçek liste için

- `skipAnimationFrameInResizeObserver` açık olmalı (konsolda zararsız ResizeObserver uyarıları beklenir).
- `firstItemIndex` ile prepend ve `followOutput={(atBottom) => atBottom ? 'auto' : false}` olduğu gibi çalışıyor;
  bunlar korunmalı. Satır kökünde margin değil padding (Virtuoso margin'i ölçmez).
- `increaseViewportBy` büyütülmemeli (prepend'i kaydırıyor, §6'nın ≤ 60 satır sınırını aşıyor); `heightEstimates`
  prepend'li listede kullanılmamalı.
- Plan zaten zaman çizelgesi başına ≤ 2k mesaj tutuyor (§6); 100k bu spike'ın kötü durumudur, tasarım değil.
  Heap: 100k mesaj verisi ~55 MB, Virtuoso + React ~1,3 MB.
- Yukarı kaydırma sıçraması ve zayıf makinede ilk görüntü, M3'ün "bundle/perf bütçeleri CI'da" işine
  (§7, "100k sentetik kanal perf testi") girmeli: bu düzeneğin sıçrama ölçümü oraya taşınabilir.
- Görsel yer tutucuları bilinen boyutla (sunucu önizleme metadatası) çizilmeli; boyutu sonradan değişen satır
  sıçramayı artırır.

## 7. Bu spike neyi kanıtlamaz

- Başka tarayıcıları (Firefox, Safari) ve **Tauri içindeki WebView2'yi** — WebView2 Chromium tabanlıdır ama aynı
  sonuç ölçülmedi.
- **Gerçek bir ekranı:** ölçüm headless ve sanal 60 Hz saatle yapıldı; gerçek vsync, DWM ve tekerlek/dokunmatik
  bileşici kaydırması ölçülmedi. Gerçek bir ofis PC'sinde açık pencereyle tekrar edilmeli.
- **Gerçek bir ofis PC'sini:** 4× yavaşlatma yalnız ana iş parçacığını yavaşlatır; zayıf GPU, entegre grafik ve az
  bellek ölçülmedi. Uzak masaüstü / VDI kullanıcıları ~30 fps görür, liste ne olursa olsun.
- **Gerçek görselleri** (kod çözme, yüklenince boyut), emoji, markdown, mention, reaksiyon, thread özeti gibi
  daha pahalı satırları; **gerçek ağı** ve IndexedDB'den gelen sayfaları (prepend 20 ms gecikmeyle yerelden).
- React Compiler, Tailwind, TipTap ve uygulamanın geri kalanının aynı sayfada çalışmasını.
