# web-perf — web uygulamasının ölçüm betiği

`docs/m3-plan.md` §6'nın "Web" maddesini ölçer: soğuk açılışta zaman çizelgesinin yerel depodan ilk boyanması ve yazmaya
hazır olma, konuşma geçişi ve Spike C'nin kare ölçümü (100.000 mesajlık konuşmada yukarı kaydırma), doğal hızda ve 4× işlemci
kısıtlamasında, en az beş koşunun ortancasıyla. CI'da koşmaz (K1 (b)): barındırılan koşucuda GPU yoktur ve zamanlama
güvenilmez. Sayıları kayda geçiren `m3-measure`'dır; bu betik nerede durulduğunu gösterir.

```bash
pnpm --filter @yanki/web-perf measure                          # aynısı, clients/ içinden
node clients/tools/web-perf/measure.mjs                       # 5 koşu × (doğal, 4×) × (fix, spike-c)
node clients/tools/web-perf/measure.mjs --runs 1 --modes native --variants fix
node clients/tools/web-perf/measure.mjs --skip-build --profile  # kaydırırken ana iş parçacığının profili
node clients/tools/web-perf/measure.mjs --split --runs 3 --modes native --variants fix  # geçişin dökümü (tanı)
```

## Ne yapar

1. Web uygulamasını iki kez derler (`vite build`, çıktı geçici klasöre): ürün derlemesi (`fix`) ve zaman çizelgesi listesinin
   yalnız Spike C ayarlarıyla derlemesi (`spike-c`, `VITE_YANKI_TIMELINE_VARIANT`; yukarı kaydırmadaki zıplamanın "önce"si).
2. Derlemeyi `localhost`'ta sunar ve konuşmaları Sohbet bölümünün yolundan açar (`/chat/<id>`, atlama `?seq=` ile; P20 (bm)).
   Yol Sohbet bölümünün tek yoludur (liste solda, konuşma yanında; `shell/conversationRoute.ts`). Oturum
   sorusuna (`GET /api/v1/auth/session`) sabit bir oturumla yanıt verir; öteki `/api` çağrıları 503, WebSocket reddedilir.
   **Gerçek düğüm yoktur**: uygulama yerel deposundan, bağlantısı kurulamamış hâlde açılır (soğuk açılışın ilk boyadığı da
   budur).
3. Bir tarayıcı profilinde uygulamanın IndexedDB deposunu bir kez tohumlar (`seed.ts`, `@yanki/storage-idb` ile, motorun
   yazdığı biçimde): 500 konuşma × 200 mesaj ve 100.000 mesajlık bir konuşma; mesajların üçte biri thread yanıtı; gövde
   karışımı Spike C'ninki (kısa, orta, uzun, biçimli); ayrıca okuma imleci 4.000 mesaj geride kalmış 5.000 mesajlık bir
   konuşma. Belirlenimcidir.
4. Kurulu Microsoft Edge'i `playwright-core` ile sürer (`msedge` kanalı; hiçbir şey indirilmez), Spike C'nin koşullarıyla:
   yeni headless, GPU bileşimi, `--disable-gpu-vsync --disable-frame-rate-limit`, sanal 60 Hz saat, 1920×1080, ölçek 1.
   Her koşu yeni bir tarayıcı sürecidir (aynı profil): `probe.js` sayfaya uygulamadan önce enjekte edilir.

## Ölçülenler (koşu başına)

| Ölçü                         | Tanım                                                                                                                                                                                                                                |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Soğuk açılış → ilk satır     | Gezinmenin başından (`performance.now()` = 0) bir konuşmanın ilk zaman çizelgesi satırının boyanmasına                                                                                                                               |
| Soğuk açılış → yazmaya hazır | Yazma alanı etkin ve satırlar boyanmış                                                                                                                                                                                               |
| Belge → ilk satır            | Sayfanın HTML'inin gelişinden (gezinme zamanlamasının `responseEnd`'i) ilk satırın boyanmasına: uygulamanın kendi payı (aşağıdaki açık noktalara bakın)                                                                              |
| Konuşma geçişi               | Yol değişiminden yeni konuşmanın en yeni satırının boyanmasına (koşu başına 5 geçişin ortancası); yalnız gezinmenin çizdiği listenin satırı sayılır (aşağıya bakın)                                                                  |
| Geri geçiş                   | Aynı beş konuşmaya ikinci kez, aynı tanımla (mesajları bir kez yerel depodan okunmuştur; ürün ikinci açılışta da yeni bir pencere kurup depoyu okur)                                                                                 |
| 100k açılış                  | Aynı şekilde, 100.000 mesajlık konuşmaya geçiş                                                                                                                                                                                       |
| Yukarı kaydırma (S4b)        | En alttan 6 sn, 5.000 px/sn; geçmiş cihazdan sayfa sayfa üste eklenir. Teslim edilen 60 Hz kare, 20 ms'yi aşan kare, p99 ve en uzun kare, izlenen satırın kaydırma adımından sapması (zıplama), eklenen satır, DOM'daki en çok satır |
| Gönderim                     | 50 satırlık pencerede ve kaydırmadan sonra büyümüş pencerede: Enter'dan bekleyen satırın boyanmasına ve o sırada en uzun kare (pencerenin tümden yeniden okunmasının bedeli)                                                         |
| Atlama                       | `/chat/<id>?seq=` ile hedef satırın boyanmasına                                                                                                                                                                                      |
| Liste → ilk satır            | Soğuk açılışta konuşma listesinin ilk satırının boyanması (§6: yerel depodan ≤ 500 ms); uygulamanın payı belge gelişinden ölçülür                                                                                                    |
| İlk okunmamışta açılış       | 4.000 mesaj gerideki ilk okunmamış mesajın satırının boyanmasına; DOM'daki satır sayısı. Oraya ulaşamayan derlemede süre boştur (eski kod en çok 2.000 satır geriye sayfalıyordu)                                                    |

Bir gezinmeden sonra satır bekleyen her ölçü (geçiş, geri geçiş, 100k açılış, atlama, ilk okunmamışta açılış) yalnız
gezinmenin çizdiği listedeki satırı sayar: gezinmeden önce DOM'da olmayan bir `role="feed"` içindeki satır (`probe.js`,
`freshRow`). Zaman çizelgesi listesini başka konuşma için (konuşma kimliğiyle anahtarlı) ve her yeni yerleştirmede (atlama
dahil, yerleştirmenin dönemiyle anahtarlı) yeniden kurar; önceki konuşmanın ya da önceki yerleştirmenin satırı bu yüzden
yapısı gereği eşleşemez. Tohumdaki her konuşmanın en yeni satırı aynı `seq`'i (200) taşır: yalnız `seq`'e bakan eski
denetim, yol değiştiğinde ekranda duran önceki konuşmanın satırını buluyordu.

**2026-12-01:** bu değişiklikten önce alınan konuşma geçişi ve geri geçiş sayıları, önceki konuşmanın satırıyla eşleşmiş
geçişlerle (yaklaşık 5–8 ms) gerçek geçişlerin karışımıdır ve geçerli değildir.

### Satır ne zaman sayılır (`m3-web-open`, P20 (gz) 1)

Bir ölçüyü bitiren satır kullanıcının görebildiği satırdır (`shown.ts`, `rowShown`; `measure.mjs` onu `probe.js`'in önüne
koyar). Satır DOM'dadır ve: kendi hesaplanmış `visibility`'si `visible`'dır (görünürlük kalıtılır: gizli bir atanın altındaki
satır, kendisi yeniden görünür yapılmadıkça gizlidir); ne kendisi ne bir atası `display: none` ya da tümüyle saydam
(`opacity: 0`) değildir; kutusunun bir parçası görüntü alanının ve içeriğini kırpan her atanın (listenin kaydırıcısı dahil)
kutusunun içindedir; ve üstünü bir şey örtmez: görünen parçasının ortasından geçen yatay çizgide üç noktadan en az birinde
isabet denetimi (`elementFromPoint`) satırın kendisine ya da bir çocuğuna varır. Denetim DOM değişikliklerinde ve kaydırma
olaylarında yapılır, karede bir değil (her karede bakmak sayfaya kendi çizmeyeceği kareleri çizdirirdi). Bu kural bir satırı
bekleyen her yerde aynıdır: soğuk açılışta listenin ve zaman çizelgesinin ilk satırı, yazmaya hazır, geçiş, geri dönüş, 100k
açılışı, atlama, ilk okunmamışta açılış, gönderim. `pointer-events: none` olan bir örtü isabet denetiminde görünmez ve
yakalanmaz.

Her bekleyiş aynı anın eski okumasını da kaydeder: satırın görünür olup olmadığına bakmadan DOM'a girdiği an (`m3-web-open`
öncesinin kuralı). Özette bu satırlar "(old rule: in the DOM)" diye ayrıca yazılır; düzeltmenin büyüklüğü aynı koşuda görünür.
15 sn içinde hiç görünmeyen satırın süresi boştur ve özet satır bekleyen her ölçünün yanında kaç koşuda görünmediğini söyler
("never shown in k of n runs"; hiçbir koşuda görünmeyen ölçü de satırını alır, örneğin `main`'de atlama hedefi gizli çizilip
yeniden atılıyor ve hiç görünmüyordu). Koşu başına beş açılışın ortancası olan ölçülerde (geçiş, geri geçiş) açılışlardan biri
görünmediyse koşunun değeri de boştur: kalan açılışların ortancası yazılmaz.

Gönderilen mesajlar koşu sonunda kuyruktan silinir (`seed.ts`, `__yankiClearOutbox`), sonraki koşu aynı yerden başlar.

## Bu betik neyi ölçmez

- Canlı mesajları (Spike C'nin S5a/S5b'si): düğüm yoktur. Altta dururken ve yukarıdayken yeni mesaj davranışı bileşen
  testlerindedir (`apps/web/test/timeline`); kare ölçümü `m3-measure`'ın gerçek düğümlü koşusunda yapılır.
- Gerçek bir ekranı, başka tarayıcıları ve zayıf bir GPU'yu (Spike C §7 aynen geçerlidir).

## Bağımlılıklar

Betik `@yanki/web-perf` çalışma alanı paketidir (P20 (ca), `m3-quality`): `playwright-core`, `esbuild` ve
`@yanki/storage-idb` kendi bağımlılıklarıdır; `seed.ts` ve `shown.ts` tip denetiminden, dosyaların hepsi lint'ten geçer,
`shown.test.ts` görünürlük kuralını tarayıcısız sınar (`pnpm --filter @yanki/web-perf typecheck`, `lint`, `test`;
`pnpm --filter @yanki/web-perf measure` betiği çalıştırır). Web uygulamasının üretim
derlemesini uçtan uca akışlarla aynı yardımcı yapar (`apps/web/e2e/rig/web-build.ts`): ölçülen ve sınanan derleme aynıdır.
Gerçek düğümle bir ölçüm gerekirse (canlı mesajlar) aynı klasörün düzeneği düğümü kurar, tohumlar ve kaldırır
(`apps/web/e2e/README.md`).

## İlk sonuçlar (2026-12-01, `m3-web-chat`)

Koşullar: geliştirme makinesi (16 çekirdek, ayrık GPU), Edge 158, yeni headless, 1920×1080; makine başka ajanların derleme ve
testleriyle paylaşılıyordu (tanıdır, kayıt değildir). Beşer koşunun ortancası (en az–en çok).

|                                                           | fix, doğal      | spike-c, doğal | fix, 4×          | spike-c, 4×      |
| --------------------------------------------------------- | --------------- | -------------- | ---------------- | ---------------- |
| yukarı kaydırma: izlenen satırın en büyük zıplaması, px   | 0 (0–0)         | 218 (212–238)  | 352 (240–460)    | 296 (270–370)    |
| zıplamalı kare (> 1 px)                                   | 0               | 6 (1–35)       | 78 (32–178)      | 130 (103–160)    |
| teslim edilen 60 Hz kare, %                               | 100             | 100            | 92,5 (74,7–96,9) | 71,4 (64,2–78,1) |
| en uzun kare, ms                                          | 20,3            | 21,0           | 48,3             | 60,9             |
| soğuk açılış → ilk satır, ms                              | 1238 (269–1258) | 1204           | 1948             | 1888             |
| soğuk açılış → yazmaya hazır, ms                          | 1252 (282–1272) | 1215           | 2004             | 1980             |
| konuşma geçişi, ms                                        | 20,6            | 7,5            | 39,2             | 50,2             |
| 100k konuşmaya geçiş, ms                                  | 22,0            | 14,3           | 123,8            | 78,2             |
| gönderim → bekleyen satır, 50 / ~600 satırlık pencere, ms | 9,1 / 11,8      | 8,1 / 14,2     | 42,0 / 64,3      | 54,8 / 72,7      |
| `seq`'e atlama, ms                                        | 9,0             | 9,4            | 43,3             | 45,0             |

`fix` ölçümü 2026-12-01'de, bu paketin düzeltme turundan sonra yeniden alındı (aynı koşullar, beşer koşu): doğalda belge →
ilk satır 255 ms (247–333), 4×'te 965 ms (903–1786); 4×'te en büyük zıplama 376 px (326–380), zıplamalı kare 166 (103–170).

## Açık noktalar (kapanmadı)

- **4× kısıtlamada yukarı kaydırmadaki zıplama.** Düzeltme doğal hızda zıplamayı kaldırır, 4×'te kaldırmaz: zıplamalı kare
  azalır (78'e karşı 130), ama en büyük zıplama Spike C ayarlarından büyüktür (352 ve yeniden ölçümde 376 px'e karşı 296).
  Spike C'nin "zayıf makine" noktası açıktır.
- **Soğuk açılışın iki kipi tarayıcınındır, uygulamanın değil.** Yavaş koşularda gezinme zamanlamasında `fetchStart` ile
  `domainLookupStart` arasında yaklaşık 950 ms vardır: yeni tarayıcı süreci sayfa isteğine başlamadan bekler; hızlı koşularda bu
  aralık 0'dır. Uygulamanın kendi payı (belge → ilk satır) iki kipte de aynıdır (doğalda yaklaşık 250 ms). "Soğuk açılış → ilk
  satır" satırı bu bekleyişi içerir; `m3-measure` belge → ilk satır satırını ya da gerçek bir tarayıcı başlangıcını kullanmalıdır.
  4×'te uygulamanın payı yaklaşık 1 sn'dir; §6'nın 500 ms satırının zayıf makinede tutup tutmadığı `m3-measure`'ındır.
- **Tohumda okunmamış mesaj yoktur.** Açılış ve geçiş hep en yeni mesajdan ölçülür; ilk okunmamışa uzak bir konuşmanın açılışı
  (sayfa sayfa yükleme, `Timeline.tsx`'teki `REACH_LIMIT`) ölçülmez.
- **Thread yanıtları sıradan satır olarak çizilir.** Tohumdaki mesajların üçte biri yanıttır; zaman çizelgesi penceresi
  (`@yanki/hooks`) bugün onları ana akışa koyar (T1 okumaz). Kare ve satır sayıları ürünün sahip olmayacağı bir karışımla
  alınmıştır; pencere yanıtları dışarıda bırakınca yeniden ölçülmelidir.

## `m3-web-stitch` önce/sonra (2026-12-01)

Aynı koşullar (paylaşılan makine, Edge 158, yeni headless, 1920×1080; tanıdır), beşer koşunun ortancası. "Önce" iki
derlemedir: zaman çizelgesi için `m3-web-chat`'in birleşmeden önceki ucu (geçici rotasıyla; listesi yer tutucu), liste için
birleşmiş `main` (zaman çizelgesi rotada yoktu). "Sonra" birleştirilmiş ekrandır: liste ve konuşma yan yana, pencere yalnız
kökleri tutar ve sınırlıdır (yaklaşık 200 satır).

|                                              | önce, doğal | sonra, doğal | önce, 4×    | sonra, 4× |
| -------------------------------------------- | ----------- | ------------ | ----------- | --------- |
| belge → liste ilk satır, ms (`main`)         | 346         | 316          | 1095        | 1262      |
| belge → zaman çizelgesi ilk satır, ms        | 281         | 364          | 1158        | 1552      |
| belge → yazmaya hazır, ms                    | 294         | 370          | 1192        | 1602      |
| soğuk açılış → yazmaya hazır, ms             | 1271        | 1350         | 2175        | 2504      |
| konuşma geçişi, ms                           | 6,8 (*)     | 26,4         | 42,3        | 46,2      |
| 100k konuşmaya geçiş, ms                     | 23,1        | 28,0         | 162         | 167       |
| yukarı kaydırma: en büyük zıplama, px        | 0           | 0            | 336         | 396       |
| yukarı kaydırma: teslim edilen 60 Hz kare, % | 100         | 100          | 87,8        | 75,0      |
| gönderim, büyümüş pencere, ms                | 10,0        | 30,6 (**)    | 71,7        | 172       |
| `seq`'e atlama, ms                           | 9,9         | 23,5 (***)   | 46,9        | 158       |
| ilk okunmamışta açılış (4.000 geride), ms    | ulaşılamadı | 27,3         | ulaşılamadı | 183       |
| o açılışta DOM'daki satır                    | 21          | 15           | 21          | 15        |

(\*) Tohumdaki her konuşmanın en yeni satırı aynı `seq`'i (200) taşır; eski ekranda denetim yol değişimi işlenmeden önceki
konuşmanın satırını bulabiliyor (en çok 21,8; `m3-web-chat`'in kendi ölçümü 20,6). (\*\*) Pencere yukarı kaydırırken alttan
satır bırakır; gönderim pencereyi en yeni mesajlara yeniden yerleştirir (okuma ve liste yeniden kurulumu). (\*\*\*) Atlama
artık her zaman bir yerleştirmedir (yerel okuma ya da `loadAround`), eskisi tutulan satırlar arasında kaydırıyordu. 4×'teki
kaydırma ve soğuk açılış farkları kayda geçer (kapı doğal hızdadır).

"Yazmaya hazır" iki satırı aynı koşulardandır: "belge →" sayfanın HTML'inin gelişinden, "soğuk açılış →" gezinmenin başından
ölçer ve tarayıcı sürecinin yaklaşık 950 ms'lik bekleyişini içerir (yukarıdaki açık noktalar; "sonra"nın doğal koşularından
biri bu bekleyişsiz 406 ms'dir). §6'nın 1,5 sn'lik satırı doğal hızda iki ölçümle de tutar.

## `m3-web-features` önce/sonra (2026-12-01)

Tohum değişti: mesajların üçte biri yine thread yanıtıdır, ayrıca beş mesajdan ikisi bir ile üç emojilik bir tepki özeti
taşır ve her kökün thread tabanı vardır (satır türetilmiş özeti gösterir). "Önce" bu tohumla birleşmeden önceki `main`'dir
(tepki ve özet saklıdır ama çizilmez), "sonra" tepki çipleri, thread özeti ve satırın M3 parçalarıyla aynı derlemedir. Ölçüm
düğümsüzdür, etkin özellik düzeyi 0'dır: çipler basılamaz biçimde çizilir, işlem düğmeleri yalnız satır üzerine gelince
yüklenir. Aynı koşullar (paylaşılan makine, Edge 158, yeni headless, 1920×1080; tanıdır), beşer koşunun ortancası.

|                                              | önce, doğal | sonra, doğal | önce, 4× | sonra, 4× |
| -------------------------------------------- | ----------- | ------------ | -------- | --------- |
| belge → liste ilk satır, ms                  | 298         | 352          | 1027     | 1211      |
| belge → zaman çizelgesi ilk satır, ms        | 352         | 434          | 1305     | 1620      |
| konuşma geçişi, ms                           | 7,4         | 8,4          | 35,1     | 48,6      |
| 100k konuşmaya geçiş, ms                     | 78,6        | 93,7         | 291      | 288       |
| yukarı kaydırma: teslim edilen 60 Hz kare, % | 99,7        | 100          | 83,9     | 68,0      |
| yukarı kaydırma: p99 kare, ms                | 20,5        | 20,7         | 54,5     | 64,1      |
| yukarı kaydırma: en büyük zıplama, px        | 0           | 0            | 460      | 584       |
| yukarı kaydırma: eklenen satır (6 sn)        | 544         | 384          | 545      | 384       |
| gönderim, 50 / büyümüş pencere, ms           | 11,3 / 42,1 | 14,6 / 44,8  | 72 / 175 | 81 / 233  |
| `seq`'e atlama, ms                           | 27,5        | 31,5         | 128      | 177       |
| ilk okunmamışta açılış (4.000 geride), ms    | 207         | 240          | 586      | 660       |

Doğal hızda kare bütçesi tutar (zıplama 0, kareler tam). 4×'te satırlar ağırlaştıkça kaydırma kötüleşir (teslim edilen kare
%84'ten %68'e, en büyük zıplama 460'tan 584 px'e); bu Spike C'nin açık "zayıf makine" noktasının üstüne gelir ve kayda geçer.
Satırlar uzadığı için 6 saniyede eklenen satır 544'ten 384'e düşer (aynı kaydırma hızında daha az satır geçer).

**Düzey 3'te, düzeltmeden sonra** (`m3-web-join` okudu). İnceleme satır başına iki depo aboneliği buldu; düzeltme onları
listeye taşıdı. Aynı tohum ve aynı koşullar, düğümsüz ölçümde etkin düzey 3'e zorlanmış (`--feature-level 3`: işlem
düğmeleri ve basılabilir çipler çizilir); beşer koşunun ortancası, paylaşılan makine (tanıdır). "Önce" birleşmeden önceki
`main`, "düzeltmeden önce" paketin ilk hâli, "sonra" düzeltilmiş hâlidir.

|                                           | önce, doğal | düzeltmeden önce, doğal | sonra, doğal | önce, 4× | sonra, 4× |
| ----------------------------------------- | ----------- | ----------------------- | ------------ | -------- | --------- |
| belge → liste ilk satır, ms               | 350         | 338                     | 306          | 1182     | 1094      |
| belge → zaman çizelgesi ilk satır, ms     | 425         | 437                     | 393          | 1477     | 1452      |
| konuşma geçişi, ms                        | 8,5         | 7,7                     | 7,4          | 134      | 39,0      |
| 100k konuşmaya geçiş, ms                  | 119         | 127                     | 126          | 296      | 289       |
| yukarı kaydırma: p99 kare, ms             | 20,8        | 19,2                    | 19,3         | 57,0     | 47,0      |
| yukarı kaydırma: en büyük zıplama, px     | 0           | 0                       | 0            | 484      | 444       |
| yukarı kaydırma: eklenen satır (6 sn)     | 544         | 385                     | 384          | 547      | 387       |
| gönderim, 50 / büyümüş pencere, ms        | 12,6 / 41,8 | 11,1 / 39,2             | 12,4 / 42,9  | 64 / 191 | 77 / 197  |
| `seq`'e atlama, ms                        | 62,8        | 66,1                    | 67,1         | 159      | 162       |
| ilk okunmamışta açılış (4.000 geride), ms | 251         | 250                     | 252          | 554      | 625       |

Yargı: doğal hızda satırlar ağırlaşmış olarak bir insanın fark edeceği bir gerileme göstermez (ilk satır, `seq`'e atlama ve
yukarı kaydırma önceyle aynı aralıkta; atlamadaki 4 ms koşular arası oynamanın içindedir: düzey 0'da da önce 25, sonra 30 ms),
bu yüzden profil çıkarılmadı. Düzey 3'te atlamanın düzey 0'a göre uzun olması (25'e karşı 63 ms) pakette değil, "önce"de de
vardır. 4× değerleri kayıttır (kapı doğal hızdadır). Ham sonuçlar ve günlükler paketin geçici klasöründe kaldı.

## Geçişin dökümü (`--split`, `m3-web-switch2`)

`--split` soğuk açılıştan sonra yalnız beş ilk açılışı ve aynı beşe geri dönüşü koşar. Her açılış için yol değişiminden
boyamaya kadar olan aynı aralıkta (`probe.js`, `openSplit`): her DOM değişikliği partisi (bir React işlemesinin değişiklikleri
tek gözlemci çağrısında gelir), bir yükleme göstergesinin görünüşü, yeni listenin ve ilk satırının DOM'a girişi, her
IndexedDB okumasının başlangıcı ve yanıtı; aynı anda alınan tarayıcı izinden ana iş parçacığının betik, stil, yerleşim,
boyama, çöp toplama ve boş süresi. Sonda 20 konuşma daha açılır ve çöp toplamadan sonra her birinin bıraktığı JS yığını
yazılır (bellekte tutulan pencerenin ağırlığı). Ek gözlemci biraz maliyet katar: dökümün toplamı kayıt satırı değildir.
`m3-web-open`'dan beri satırın görünür olup olmadığına bakan denetim (`shown.ts`: atalarının hesaplanmış stili ve
`elementFromPoint`) aralığın içindeki her DOM değişikliğinde koşar ve uygulamanın işinin ortasında stil ve yerleşim hesabını
zorlar; izdeki betik, stil ve yerleşim süreleri ile yerleşim geçişi sayısı bu zorlanmış hesapları da içerir. Önce/sonra
karşılaştırması iki yanda aynı denetimle alındığından adildir; mutlak döküm ise uygulamanın payından biraz büyüktür.

İlk ölçüm (2026-12-02, paylaşılan makine, yük dosyası yokken; doğal hız, Edge 158, 1920×1080; üç koşu × beş açılış,
ortanca; tanıdır). "Önce" `e54c662`, "sonra" son açılan pencerelerin bellekte tutulması:

|                                           | ilk açılış, önce | geri dönüş, önce | ilk açılış, sonra | geri dönüş, sonra |
| ----------------------------------------- | ---------------- | ---------------- | ----------------- | ----------------- |
| ilk DOM işlemesi, ms                      | 4,2              | 3,8              | 4,0               | 3,9               |
| yükleme göstergesi, ms                    | 4,3              | 3,8              | 4,1               | yok               |
| yeni liste DOM'da, ms                     | 13,4             | 11,8             | 13,2              | 4,6               |
| ilk satır DOM'da, ms                      | 27,8             | 23,4             | 24,9              | 16,6              |
| boyandı, ms                               | 36,0             | 31,6             | 32,8              | 23,6              |
| IndexedDB okuması (sayı)                  | 103              | 103              | 103               | 51                |
| ana iş parçacığı: betik / stil / yerleşim | 18,0 / 2,7 / 4,8 | 16,9 / 2,6 / 3,7 | 17,0 / 2,5 / 4,5  | 13,7 / 2,1 / 3,4  |
| ana iş parçacığı: boyama / boş            | 3,2 / 1,5        | 3,2 / 1,4        | 3,0 / 1,4         | 2,3 / 0,5         |
| konuşma başına kalan JS yığını, kB        | 81               |                  | 133               |                   |

Önce geri dönüş ilk açılışın işini yineler: yükleme göstergesi, depodan yerleştirme (51 okuma), satırlı işleme. Sonra
satırlar ilk işlemededir; yeni listeyle ilk satır arasındaki ~12 ms sanal listenin görünür alanı ölçüp satırları ikinci
işlemede çizmesidir. Geri dönüşteki 51 okuma pencerenin değil, listenin önceden istediği eski sayfanındır (ekranın
gösterdiği satırlar pencerenin üst 25 satırına değer; ilk açılışta da olur, satırlar çizildikten sonra başlar). Tutulan
pencere başına yaklaşık 52 kB (50 satır): 50 pencere ~2,6 MB; en çok 200 satırlık bir pencereyle üst sınır ~10 MB.

## `m3-web-open`: görünür satır ve gizli evresiz ilk açılış (2026-12-02)

Koşullar: geliştirme makinesi (16 çekirdek, ayrık GPU), Edge 158, yeni headless, 1920×1080, özellik düzeyi 3, doğal hız;
pilot aynı makinede koşuyordu, kümeler yük dosyası yokken alındı ve sonda yeniden bakıldı (tanıdır, kayıt değildir). Sırayla
önce, sonra, önce, sonra; her küme beş koşu, ortanca. "Önce" `main` (`154ec4d`) uygulamasıdır, düzeltilmiş araçla ölçülür;
parantez içi aynı koşuların eski kuralla (satır DOM'da, görünür olsun olmasın) okumasıdır.

|                                                  | önce 1        | sonra 1     | önce 2        | sonra 2     |
| ------------------------------------------------ | ------------- | ----------- | ------------- | ----------- |
| konuşma geçişi (diskten ilk açılış), ms          | 216,1 (66,9)  | 31,8        | 218,3 (69,5)  | 34,5        |
| geri dönüş (bellekten), ms                       | 25,1 (25,1)   | 24,9        | 25,1 (25,1)   | 24,7        |
| soğuk açılış → yazmaya hazır, ms                 | 1587 (1587)   | 1410        | 1585 (1585)   | 1401        |
| soğuk açılış: belge → ilk zaman çizelgesi satırı | 579 (456)     | 432         | 587 (456)     | 431         |
| 100k konuşmaya geçiş, ms                         | 220,3 (69,3)  | 38,0        | 221,6 (68,8)  | 37,8        |
| `seq`'e atlama → hedef satır, ms                 | hiç (65,0)    | 39,8        | hiç (65,6)    | 36,2        |
| ilk okunmamışta açılış (4.000 geride), ms        | 431,8 (202,1) | 192,8       | 433,0 (200,3) | 180,9       |
| gönderim, büyümüş pencere, ms                    | 178,0 (39,3)  | 34,0        | 178,3 (38,4)  | 40,6        |
| yukarı kaydırma: p99 / en uzun kare, ms          | 20,3 / 23,7   | 22,0 / 24,9 | 21,2 / 23,8   | 20,4 / 23,4 |
| yukarı kaydırma: en büyük zıplama, px            | 0             | 0           | 0             | 0           |

"Hiç": `main`'de atlama hedefi (100k konuşmada `seq` 99.850) beş koşunun beşinde gizli çizilip yeniden atılıyor, liste
hedefin birkaç satır üstünde duruyordu; eski kural onu gizliyken DOM'da gördüğü için 65 ms okuyordu. "Soğuk açılış → yazmaya
hazır" satırı koşuların çoğunda tarayıcının ~970 ms'lik başlangıç bekleyişini içerir (yukarıdaki açık noktalar).

Bir ilk açılışın dökümü (`--split`, üç koşu × beş açılış, ortanca; yol değişiminden): önce yeni liste 11 ms'de DOM'da,
en yeni satır 58 ms'de DOM'da ama gizli, 206 ms'de görünür; arada ana iş parçacığı 162 ms boştur (kütüphanenin dört karesi,
kaydırması ve 150 ms'lik yerleşme süresi). Sonra liste 21 ms'de, en yeni satır 27 ms'de görünür olarak gelir, boyama 34
ms'dir; ana iş parçacığı betik 27,3 → 16,4 ms, yerleşim 6,3 → 4,2 ms, yerleşim geçişi 10 → 6 (iki yanda da aracın görünürlük
denetiminin zorladığı hesaplar dahil; yukarıdaki "Geçişin dökümü"ne bakın).
