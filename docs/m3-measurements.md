# M3 ölçüm kaydı

Bu belge M3'ün her sayısını ölçüm koşullarıyla birlikte tutar (`docs/m3-plan.md` §1.1 "Kanıt", §6). İlk bölüm
`m3-search-spike`'ın ilk adımıdır: Lucene.NET'in bugün .NET 10'dan kullanılıp kullanılamayacağı ve onlarca milyon belgede hangi
indeks düzeni ile sorgu biçiminin "yeniden eskiye ilk 50" sorgusunu erken durdurabildiği. İkinci adım (500M belge, makine
penceresi) ve `m3-measure` sonraki bölümleri ekler.

## 1. Arama ön çalışması, ilk adım (2026-11-30)

### 1.1 Soru ve kısa yanıt

Soru (plan §4, `m3-search-spike`): (a) Lucene.NET hangi paket ve sürümle, hangi hedef çatıyla, uyarılar hata sayılırken ve
çözümleyiciler açıkken derlenir; lisansı ve çektiği her şeyin lisansı nedir? (b) Onlarca milyon belgede, yaygın bir sözcük için,
yaklaşık bin konuşmalık ve konuşma başına `seq` sınırlı bir yetki süzgeciyle yeniden eskiye ilk 50 sonuç hangi indeks düzeni ve sorgu
biçimiyle erken durur; ürünün üreteceği iki ekleme sırasında (canlı besleme zaman sırasıyla, yeniden kurma tarama sırasıyla) ne olur?

Kısa yanıt:

- **Paket kullanılabilir.** `Lucene.Net*` 4.8.0-beta00018 (2026-06-22), net10.0 projesinde `lib/net8.0` varlıklarıyla; deponun
  bütün çözümleyicileriyle ve paketin kendi Roslyn çözümleyicisiyle 0 uyarı. Lisans Apache-2.0; bağımlılıklar J2N 2.1.0 (Apache-2.0)
  ve Microsoft.Extensions.Configuration.Abstractions/Primitives 8.0.0 (MIT). İki tuzak bulundu (§1.2).
- **Düzen: belge kimliği sırası zaman sırasına yakın olmalı.** Canlı besleme işleme sırasıyla ekler; bu, mesajların zaman
  (`created_at`) sırasına yakındır ama eşit değildir (gönderen düğümün saati, kilit beklemesi, düzenlemenin özgün zamanla yeniden
  eklenmesi). `LogByteSizeMergePolicy` yalnız komşu segmentleri birleştirdiği için her segment bu yaklaşık sırayı korur. Sorgu
  segmentleri en yeniden başlayarak okur, yeniden eskiye olmayan bir segmenti sondan başa pencerelerle okur ve k'ıncı sonuç
  pencereden öncekilerin en büyük zamanından (segment başına 1.024 belgelik bloklarla tutulur) yeni olunca durur; bu test sıradan
  bağımsız olarak doğrudur. Bu düzende sıradan bir kullanıcının yaygın sözcük sorgusu 30M belgede ~6.000 posting okur ve 1–2 ms sürer
  (p99 ≤ 3 ms); karışık beslemede (zaman ±1.000 sıra kayık, %1 düzenleme) sayı aynı kalır (§1.10). Okunan posting sayısı ~k / pay'dır;
  belge sayısına değil, kullanıcının görebildiği paya bağlıdır: 10M ile 30M'de aynı nüfusla aynı çıktı (§1.10), ama 500M'de nüfus
  büyüyüp pay küçülürse posting sayısı da büyür (çıkarım, ölçülmedi).
- **Tarama sırası (konuşma, `seq`) bu özelliği bozar**: yanıt kuyruktaki yeni segmentlerde değilse sorgu terimin bütün postinglerini
  okur (30M'de yaygın sözcük 2,9M posting, 0,25–0,5 sn; 500M'de df'le orantılı olarak saniyeler: hesap, ölçülmedi). Yeniden kurma ya SQL'i zaman sırasıyla okumalı ya da
  sonunda bir sıralama geçişi yapmalıdır; sıralama geçişi ölçüldü ve pahalıdır (taramanın 2,7 katı, §1.5). Canlı beslemede sıralama
  birleştirme politikası posting sayısını biraz daha düşürür ama indekslemeyi ~5 kat yavaşlatır; önerilmez.
- **Süzgeç: posting başına doc values ile denetim + sorgu başına bir karma tablo.** Madde sınırı yoktur (100.000 konuşma ölçüldü,
  karma tablo ~2,5 ms) ve maliyet erişim listesinin boyuna değil, kullanıcının görebildiği belge payına bağlıdır: ~k / pay posting.
  Payı küçük kullanıcıda (100 konuşma; ya da sessiz bin konuşma) bu 150.000–1.000.000 posting, 30–220 ms eder; orada süzgeçle
  sürülen biçim (konuşma terimlerinden bit kümesi, terimle kesişim) 1–18 ms'dir ama konuşma sayısıyla büyür (20.000 konuşmada 30–230
  ms, 100.000'de 200–1.040 ms). İkisi birlikte, sorgudan önce bilinen iki sayıyla (terimin df'i, kullanıcının görebildiği belge sayısı)
  seçilir (eşik bu adımın verisine uydurulmuş geçici bir değerdir). Çok konuşmalı ve payı çok küçük kullanıcıda (20.000–100.000
  konuşma, görünür %0,005) ikisi de 60 ms bütçesini aşar: en iyi biçim yaygın sözcükte 140–270 ms (§1.10); karar liderindir.
  `BooleanQuery` ile konuşma süzgeci 1.025'inci maddede `TooManyClausesException` atar; Lucene'in hazır sıralı araması
  (`IndexSearcher.Search(query, filter, n, sort)`) erken durmaz ve `seq` sınırını ifade edemez (100.000 konuşmada 0,9–1,9 sn).

Sayılar §1.6'dadır; m3-contracts-seams için öneri §1.9'dadır.

### 1.2 Paket durumu: Lucene.NET .NET 10'da

| Kalem | Bulgu (2026-11-30, nuget.org) |
|---|---|
| Sürüm hattı | `Lucene.Net` ve yan paketleri: 4.8.0-beta00017 (2024-10-29), **4.8.0-beta00018 (2026-06-22)**; daha yenisi yok. "En son kararlı" sorgusu `Lucene.Net` için 3.0.3 döndürür (2012'nin hattı) ve bu paket için yanlıştır |
| `Lucene.Net.Analysis.Common` 4.9.0 | Ayrı bir yükleme: nuspec'i `4.9.0.0`, bağımlılık listesi boş, telif "2006 - 2017". 4.8 hattıyla ilgisi yok; alınmadı |
| Hedef çatılar | net462, netstandard2.0, netstandard2.1, net6.0, net8.0. net10.0 projesinde NuGet `lib/net8.0`'ı seçer (`project.assets.json`'da Lucene.Net, Analysis.Common, Misc, Queries, J2N için doğrulandı) |
| Bağımlılıklar (net8.0) | `J2N` [2.1.0, 3.0.0) → 2.1.0 (2.2.0 yalnız alfa); `Microsoft.Extensions.Configuration.Abstractions` 8.0.0 → `Microsoft.Extensions.Primitives` 8.0.0. Ürün projesinde (`Yanki.Search` → `Yanki.Data`) merkezi 10.0.15 sürümü daha yüksek olduğu için onun seçilmesi beklenir (NuGet en yükseği seçer; `Yanki.Search` paketi henüz almadığı için doğrulanmadı); araçta 8.0.0 kalır. NuGet denetimi (uyarı hata) araçta temiz |
| Lisans | Bütün `Lucene.Net*` paketleri Apache-2.0 (`LICENSE.txt` + `NOTICE.txt` pakette). `LICENSE.txt` ayrıca türetilmiş kodun lisanslarını sayar: Unicode, Python (ArrayUtil), BSD (Snowball, Morfologik, Egothor/Stempel, SGJP sözlüğü), MIT (.NET Foundation kodu, ConcurrentHashSet). J2N Apache-2.0; Microsoft.Extensions.* MIT. Hepsi Apache-2.0 bir ürünle uyumludur; `m3-pilot`'un THIRD-PARTY-NOTICES'ine `LICENSE.txt` ve `NOTICE.txt` metinleri girer |
| Derleme | `TreatWarningsAsErrors`, `AnalysisLevel 10.0-recommended`, `EnforceCodeStyleInBuild` açıkken 0 uyarı, 0 hata. `Lucene.Net` paketi bir Roslyn çözümleyicisi getirir (`analyzers/dotnet/cs/Lucene.Net.CodeAnalysis.CSharp.dll`; derleyici komut satırında görüldü); bu araçta hiçbir tanı üretmedi |
| Tuzak 1: değişmez kültür | `TurkishLowerCaseFilter`'ın statik kurucusu `tr` kültürünü oluşturur; `InvariantGlobalization=true` olan süreçte `CultureNotFoundException` (TypeInitializationException) atar. `yanki.exe` bugün değişmez kip kullanmıyor; kullanmamalı (ya da Türkçe küçük harf çevrimi elle yazılmalı) |
| Tuzak 2: J2N türleri | Sıralı aramanın sonucunda `FieldDoc.Fields[0]` `System.Int64` değil `J2N.Numerics.Int64`'tür; doğrudan dönüşüm `InvalidCastException` atar (`((J2N.Numerics.Number)x).ToInt64()`) |
| Kullanılan API'ler | `IndexWriter`, `MMapDirectory`, `DirectoryReader.Open(writer, true)` (NRT), `LogByteSizeMergePolicy`, `TieredMergePolicy`, `SortingMergePolicy` ve `SortingAtomicReader` (Misc), `TermsFilter` (Queries), `StandardTokenizer` + `TurkishLowerCaseFilter` + `ASCIIFoldingFilter` (Analysis.Common), doc values, NRT yeniden açma. Hepsi beklenen davranışla çalıştı; sonuç karşılaştırmasında (aşağıda) hiçbir fark çıkmadı |

**Depoya eklenenler** (`server/Directory.Packages.props`, yalnız ekleme): `Lucene.Net`, `Lucene.Net.Analysis.Common`,
`Lucene.Net.Misc`, `Lucene.Net.Queries`, hepsi `4.8.0-beta00018`. `Misc` sıralama birleştirme politikası ve sıralı okuyucu
için, `Queries` `TermsFilter` için. `server/Yanki.slnx`'e `tools/Yanki.SearchBench` eklendi.

### 1.3 Ortam

| Kalem | Değer |
|---|---|
| Makine | 16 çekirdek / 32 iş parçacığı masaüstü işlemci, 127 GB RAM (ölçüm başında boş ~37 GB; laboratuvar VM'leri açık), NVMe SSD; indeksler kullanıcının geçici dizininde |
| Paylaşım | Makine paylaşımlıydı: başka paketlerin derleme ve testleri koştu (biri ölçüm sırasında `dotnet build Yanki.slnx` yapıyordu); kurmalar ikişer üçer paralel koştu ve ilk sorgu geçişlerinin bir kısmı kurmalarla aynı anda koştu (aşağıda her satırda yazılı) |
| Çalışma zamanı | .NET SDK 11.0.100, hedef net10.0, Release, sunucu GC, kademeli JIT açık |
| Lucene | 4.8.0-beta00018, `MMapDirectory`, varsayılan codec (Lucene46), RAM tamponu 256 MB |
| İndeks önbelleği | Her indeks ~4,6 GB ve işletim sisteminin önbelleğine sığar: bütün sorgu sayıları **sıcak önbellektir**. Soğuk başlangıç ikinci adımdadır |

### 1.4 Yöntem

**Araç**: `server/tools/Yanki.SearchBench` (`yanki-searchbench`; ürün değildir). Komutlar: `sample` (üretecin çıktısı ve terim
istatistiği), `build` (bir düzende indeks kurar), `query` (sorgu ızgarasını koşar, TSV yazar), `clauses` (madde sınırı).
Yeniden koşmak için, aşağıdaki tablonun her satırı için: `yanki-searchbench build --layout <düzen> --index <kök>/<düzen> --docs
30000000`, sonra `yanki-searchbench query --index <kök>/<düzen> --docs 30000000 --out <dosya>`. Dizinin adı düzenin adı olmalıdır:
sorgu TSV'si düzen adını dizin adından alır. `-nrt` düzenleri bütün akışı canlı besleme gibi ekler (`--tail 1` varsayılanlarıdır); ilk
koşuda adları yoktu ve `--layout feed-log --tail 1` (Tiered ve Sorting için de aynı biçimde) ile kuruldular, bu aynı indekstir.
§1.10'un karışık besleme indeksleri ayrıca `--jitter 1000 --edits 0.01` alır.

**Derlem** (tohum 1, 30M mesaj): nüfus M2 şema spike'ının biçimidir (`docs/m2-measurements.md` §1.2): 200.000 konuşma (150.000 DM,
45.000 grup 3–50 üye, 5.000 kanal 20–400 üye; 20'si 1.000, 2'si 5.000 üyeli), etkinlik ağırlığı log-normal (σ = 1,5, kanallar ×3,
en sıcak kanal en büyük ağırlığın iki katı), 20.000 gönderen. Mesaj i, akışın i'nci mesajıdır: zamanı i ile artar (730 güne düzgün
yayılmış, mesajlar arası ~2,1 sn, her zaman benzersiz), konuşması ağırlıkla çekilir, `seq`'i konuşma içinde artar. Gövde yalnız
(tohum, i)'ye bağlıdır, yani her ekleme sırası aynı kümeyi indeksler.

**Metin üreteci** (`RealisticText`, `Yanki.Seed`'den ayrı; seed'in varsayılan çıktısına dokunulmadı): elle yazılmış 448 Türkçe
lemma (işlev sözcüğü, ad, fiil kökü; sıralaması sezgiyle, bir derlemden değil), 147 İngilizce sözcük, 68 ad; Zipf (s = 1,0) ile
çekilir. Türkçe adlar ünlü uyumu, ünsüz benzeşmesi ve sonda yumuşamayla çekimlenir (`toplantıda`, `talebi`, `raporu`), fiiller
zaman ve kişi ekleriyle (`gönderiyorum`, `baktık`, `bekleyeceğim`); adların %30'u kesme işaretli ekle (`Ahmet'e`). Karışım:
mesajların %8'i İngilizce, Türkçe mesajlarda belirteçlerin %4'ü İngilizce teknik sözcük, %2'si sayı ya da saat, %0,5'i kod
(`PRJ-1234`); mesajların %15'i Türkçe harfsiz yazılmış (`gorusme`), %1'inde bağlantı (`intranet.corp.example`), %4'ünde emoji;
belirteçlerin %1'inde yazım hatası (harf düşmesi ya da yer değiştirme: terim sözlüğünün uzun kuyruğu). Uzunluk M2'nin dağılımıdır
(log-normal, medyan 40, σ = 1,0, en çok 4.000; %1 uzun yapıştırma). Ölçülen çıktı (200.000 gövde): uzunluk p50 43, p90 154, p99 807,
ortalama 89,3; gövde başına 16,4 belirteç; 34.384 farklı terim (24.797'si bir kez); df ≥ %10 olan 13, ≥ %1 olan 144, ≥ %0,1 olan
1.471 terim. **Sınır:** sözlük gerçek bir sohbet derleminden çok dardır (653 lemma); orta sıklıktaki terimler gerçekte olduğundan
sıktır. Erken durma sorusu için belirleyici olan sorgulanan terimin df'idir ve dört df katmanı ayrı ayrı ölçüldü.

**Çözümleyici**: `StandardTokenizer` → `TurkishLowerCaseFilter` → `ASCIIFoldingFilter` (`Görüşme`, `görüşme`, `gorusme` tek terim).
Kök bulma yok (K9'un zinciri `m3-search-index`'indir).

**Alanlar**: `body` (çözümlenmiş, konumlarla, saklanan: parçacık indeksten gelir, T10), `conv` (konuşma kimliği, dizilmiş terim:
süzgeçle sürülen biçim için), `sender` (terim), doc values: `conv_hi`/`conv_lo` (konuşma kimliğinin iki 64 bitlik yarısı), `seq`,
`time` (ms); `id` (saklanan 16 bayt).

**Düzenler** (her biri ayrı indeks, aynı 30M belge):

| Düzen | Ekleme sırası | Birleştirme politikası | Not |
|---|---|---|---|
| `feed-log-nrt` | Canlı besleme: 30M belgenin hepsi zaman sırasıyla, her 2.000 belgede bir NRT yeniden açma | `LogByteSizeMergePolicy` | Ürünün beslemesine en yakın düzen |
| `feed-tiered-nrt` | Aynı | `TieredMergePolicy` (varsayılan) | |
| `feed-sorted-nrt` | Aynı | `SortingMergePolicy(Tiered, time azalan)` | |
| `feed-log` | Zaman sırası, büyük flush'lar (256 MB), son %1 NRT ile | `LogByteSizeMergePolicy` | "SQL'i zaman sırasıyla okuyan yeniden kurma" |
| `scan-tiered` | Tarama sırası (konuşma kimliği, `seq`: `messages`'ın kümelenmiş anahtarı); son %1 (en yeni mesajlar) canlı besleme gibi NRT ile | `TieredMergePolicy` | "Kümelenmiş anahtarla tarayan yeniden kurma" |
| `scan-sorted` | Tarama sırası, sonra sıralama geçişi: indeks 8 eşit gruba bölünüp her grup `SortingAtomicReader` ile yeniden eskiye yazıldı; son %1 NRT ile | `SortingMergePolicy(Tiered, time azalan)` | "Tarayıp sonra sıralayan yeniden kurma" |

İlk denemede `feed-tiered` ve `feed-sorted` da büyük flush'larla kuruldu; Tiered bu boyutta (9 segment × ~3,5M) hiç birleştirme
yapmadığı için segment yapısı `feed-log` ile aynı çıktı ve sorgulanmadan silindi. Canlı beslemenin birleştirme geçmişi ancak
küçük flush'larla ortaya çıkar; bu yüzden `-nrt` düzenleri eklendi. 1M belgelik ön denemede ayrıca şu görüldü: `SortingMergePolicy`
yalnız birleştirdiği segmentleri sıralar; hiç birleştirilmeyen bir flush segmenti (orada 990.000 belge) `ForceMerge(8)`'den sonra
da ekleme sırasında kaldı. Bu yüzden `scan-sorted` açık bir sıralama geçişiyle kuruldu.

**Sorgu biçimleri** (hepsi: terimi içeren, kullanıcının konuşmalarından birinde olan ve `seq >= visible_from_seq` olan en yeni
k = 50 mesaj):

| Biçim | Ne yapar |
|---|---|
| `dv` | Terimin postingleri sürer. Her posting doc values ile denetlenir: konuşma kimliği (iki yarı) sorgu başına kurulan bir karma tabloda aranır, `seq` sınırla karşılaştırılır. Segmentler en yeni zamanlısından başlayarak okunur; k sonuç dolduktan sonra en yeni zamanı k'ıncı sonuçtan eski olan segment atlanır. Yeniden eskiye sıralı segmentte k'ıncıdan eski ilk postingte durulur; öteki her segment sondan başa pencerelerle (ilk pencere 4.096 belge, her adımda iki katı, başı 1.024'ün katına yuvarlanır; her pencere postingleri yeniden arar ve atlama listesiyle başına gider) okunur ve k'ıncı sonuç pencereden öncekilerin en büyük zamanından yeni olunca durur. Segmentteki posting sayısı 4.096'dan azsa tek ileri okuma. İlk koşuda (§1.5–§1.7 tabloları) pencereli okuma yalnız sıkı eskiden yeniye segmentte vardı ve durma testi pencerenin ilk belgesinin zamanıydı; karışık segment duruşsuz ileri okunuyordu. Sıkı sıralı segmentte iki test aynı yerde durur (temiz `feed-log-nrt`'de düzeltilmiş kodla posting sayıları 24 hücrenin 23'ünde aynı, birinde +0,05 %; §1.10) |
| `bitset` | Erişim listesi sürer: `TermsFilter` her segmentte konuşma terimlerinden bütün segment için bir bit kümesi kurar, terimin postingleriyle sıçramalı kesişim; `seq` sınırı doc values ile. Düzeltilmiş kodda segment sırası, pencereler ve duruşlar `dv` ile aynıdır. **İlk koşuda değildi:** eskiden yeniye segmentlerde (önerilen düzenin her segmenti) kesişim duruşsuz ileri okunuyordu; §1.6'nın `bitset` tablosu ve §1.7'nin eşiği o kodla ölçüldü, düzeltilmiş sayılar §1.10'dadır |
| `dv-full` | `dv`, ama hiçbir duruş ya da atlama olmadan (düzenin kazandırdığı fark) |
| `builtin` | Lucene'in hazır yolu: `IndexSearcher.Search(FilteredQuery(TermQuery, TermsFilter), null, 50, Sort(time azalan))`. `seq` sınırını ifade edemez, yani maliyetin alt sınırıdır ve sonucu farklı olabilir |

**Erişim profilleri** (üyelikler konuşmanın üye sayısıyla orantılı çekildi; grup ve kanal üyeliklerinin %10'u konuşmanın ortasından
başlar; "pay", kullanıcının görebildiği mesajların bütün mesajlara oranı):

| Profil | Konuşma | Görebildiği mesaj | Pay |
|---|---|---|---|
| `member-100` | 100 | 10.599 | %0,035 |
| `member-1000` | 1.000 | 255.784 | %0,85 |
| `heavy-1000` | 1.000 (22 büyük kanalın hepsi dahil) | 307.338 | %1,02 |
| `quiet-1000` | 1.000 (en sessiz konuşmalar) | 1.599 | %0,005 |
| `member-20000` | 20.000 | 3.400.469 | %11,3 |
| `member-100000` | 100.000 (P10'un üst sınırı) | 15.418.660 | %51,4 |

**Terimler** (df'e göre otomatik seçildi, her düzende aynı): `daha` df 2.928.958 (%9,76), `thanks` 300.011 (%1,0), `kaydetmis`
29.996 (%0,1), `kaar` 3.043 (%0,01; `kâr`ın yazım hatalı biçimi).

**Koşu**: tek iş parçacığı, kapalı döngü; her hücre (düzen × profil × terim × biçim) önce 3 kez ısıtılır, sonra en az 20, en çok
300 kez ya da 3 sn koşar (tek sorgusu 0,5 sn'yi aşan hücre: 1 ısıtma, 3 ölçüm). Süre bütün sorgudur: karma tablonun ve süzgecin
kurulması dahil, SQL okuması ve ağ hariç. Her hücre ayrıca kesin iş sayaçlarını yazar (ziyaret edilen segment, okunan posting, kabul
edilen posting): bunlar makine yükünden bağımsızdır ve aşağıdaki karşılaştırmaların asıl dayanağıdır. Her hücrenin sonuç listesinin
parmak izi yazıldı: **tam biçimlerin (`dv`, `bitset`, `dv-full`) sonuçları her düzende ve her hücrede birebir aynı çıktı** (6 düzen × 6
profil × 4 terim × 3 biçim × 2 geçiş = 864 satır, uyuşmazlık 0); yani erken durma ve pencereli okuma sonucu değiştirmiyor.

Her düzen iki geçişte ölçüldü (a, b); b geçişi a'dan sonra, ayrı süreçte. Ham dosyalar: kayıt dışı (geçici dizin; §1.8).

### 1.5 Kurma: hız ve boyut (30M belge)

| Düzen | Süre | Hız | Boyut | Segmentler | Koşul |
|---|---|---|---|---|---|
| `feed-log-nrt` | 747 sn | 40.200 belge/sn | 4,61 GB | 24, hepsi eskiden yeniye, zaman aralıkları ayrık (20M'lik bir segment dahil) | 3 kurma paralel |
| `feed-tiered-nrt` | 733 sn | 40.900 belge/sn | 4,63 GB | 24; 23'ü karışık, zaman aralıkları örtüşüyor (ör. 165–479. gün ve 470–626. gün) | 3 kurma paralel |
| `feed-sorted-nrt` | 3.670 sn | 8.200 belge/sn | 4,61 GB | 33; 25'i yeniden eskiye (birleştirilmişler), 8'i eskiden yeniye (henüz birleştirilmemiş flush'lar); zaman aralıkları kısmen örtüşüyor | ilk 12 dk 3 kurma paralel, sonra tek |
| `feed-log` | 423 sn | 71.500 belge/sn (bulk) | 4,62 GB | 15, eskiden yeniye, ayrık | 2 kurma paralel |
| `scan-tiered` | 359 sn | 84.600 belge/sn (bulk) | 4,55 GB | 23, karışık | 2 kurma paralel |
| `scan-sorted` | 1.500 sn: tarama 398 + sıralama geçişi 1.090 + kuyruk 10 | sıralama geçişi 27.200 belge/sn | 4,57 GB | 8 büyük segment yeniden eskiye, her biri bütün zaman aralığını kapsar; kuyrukta 24 küçük | 2 kurma paralel |

Okunuşu: belge başına ~154 bayt (saklanan gövde ve konumlar dahil; alan alan döküm ikinci adımdadır). Canlı besleme (her 2.000
belgede NRT) 40.000 belge/sn tutuyor; ürünün 700 mesaj/sn'lik beslemesinin ~57 katı. Sıralama politikası canlı beslemede üretimi
~5 kat (40.200'den 8.200 belge/sn'ye) düşürüyor (her birleştirme sıralıyor). Sıralama geçişi taramanın 2,7 katı sürüyor: 500M'de, doğrusal giderse,
tarama ~1,8 sa + sıralama ~5 sa olur (hesap, ölçülmedi).

### 1.6 Sorgu sonuçları (30M belge, sıcak önbellek)

Hücreler: p50 / p99 ms; parantez içinde okunan posting (kesin). Önce `dv` biçimi, iki geçişin her hücrede **kötü olanı**.

| Düzen | Profil | `daha` (%9,8) | `thanks` (%1) | `kaydetmis` (%0,1) | `kaar` (%0,01) |
|---|---|---|---|---|---|
| `feed-log-nrt` | `member-100` | 28,6 / 49,8 (137.057) | 74,0 / 80,4 (150.183) | 16,4 / 18,8 (29.996) | 0,9 / 1,9 (3.043) |
| `feed-log-nrt` | `member-1000` | 1,3 / 1,6 (5.935) | 1,5 / 2,8 (5.988) | 2,0 / 3,1 (7.843) | 0,9 / 2,1 (3.043) |
| `feed-log-nrt` | `heavy-1000` | 1,3 / 1,9 (5.935) | 1,4 / 2,5 (5.988) | 1,5 / 3,1 (5.874) | 0,9 / 2,2 (3.043) |
| `feed-log-nrt` | `quiet-1000` | 202 / 216 (976.251) | 148 / 161 (300.011) | 13,9 / 19,3 (29.996) | 0,9 / 2,0 (3.043) |
| `feed-log-nrt` | `member-20000` | 0,9 / 15,1 (1.995) | 0,5 / 17,4 (387) | 0,5 / 14,6 (610) | 0,6 / 13,6 (440) |
| `feed-log-nrt` | `member-100000` | 3,1 / 18,2 (1.995) | 2,7 / 29,4 (197) | 2,7 / 29,5 (91) | 2,8 / 25,1 (112) |
| `feed-tiered-nrt` | `member-100` | 42,1 / 73,2 (199.909) | 92,9 / 101 (232.104) | 8,0 / 17,2 (29.996) | 0,9 / 1,8 (3.043) |
| `feed-tiered-nrt` | `member-1000` | 1,3 / 1,6 (5.965) | 2,6 / 3,3 (20.262) | 1,9 / 3,3 (7.236) | 0,9 / 1,6 (3.043) |
| `feed-tiered-nrt` | `heavy-1000` | 1,3 / 1,6 (5.965) | 3,0 / 4,7 (20.262) | 1,4 / 2,5 (5.651) | 0,9 / 2,1 (3.043) |
| `feed-tiered-nrt` | `quiet-1000` | 221 / 241 (1.019.604) | 148 / 157 (300.011) | 16,3 / 19,5 (29.996) | 0,9 / 1,7 (3.043) |
| `feed-tiered-nrt` | `member-20000` | 0,6 / 1,1 (2.015) | 0,5 / 15,9 (594) | 0,7 / 12,6 (2.092) | 0,5 / 14,5 (413) |
| `feed-tiered-nrt` | `member-100000` | 2,8 / 20,3 (2.015) | 2,7 / 18,8 (189) | 2,8 / 21,9 (126) | 2,8 / 17,1 (230) |
| `feed-sorted-nrt` | `member-100` | 20,2 / 39,5 (135.205) | 60,8 / 70,4 (143.011) | 6,2 / 13,2 (29.996) | 0,7 / 1,7 (3.043) |
| `feed-sorted-nrt` | `member-1000` | 0,9 / 1,3 (5.390) | 0,7 / 1,7 (4.194) | 1,3 / 2,4 (6.887) | 0,7 / 1,6 (3.043) |
| `feed-sorted-nrt` | `heavy-1000` | 1,2 / 1,9 (5.473) | 1,1 / 2,2 (4.546) | 1,2 / 2,3 (4.329) | 0,9 / 2,1 (3.043) |
| `feed-sorted-nrt` | `quiet-1000` | 181 / 212 (968.716) | 148 / 163 (300.011) | 15,3 / 18,5 (29.996) | 0,9 / 1,8 (3.043) |
| `feed-sorted-nrt` | `member-20000` | 0,3 / 9,5 (415) | 0,5 / 15,4 (379) | 0,6 / 15,2 (466) | 0,4 / 13,1 (362) |
| `feed-sorted-nrt` | `member-100000` | 2,2 / 16,6 (189) | 2,2 / 20,0 (113) | 2,7 / 20,6 (97) | 2,3 / 19,7 (104) |
| `feed-log` | `member-100` | 32,2 / 53,6 (152.935) | 71,3 / 80,8 (143.224) | 13,7 / 20,6 (29.996) | 0,9 / 1,3 (3.043) |
| `feed-log` | `member-1000` | 1,3 / 1,5 (5.935) | 1,0 / 1,6 (4.219) | 2,1 / 3,7 (8.474) | 0,8 / 1,7 (3.043) |
| `feed-log` | `heavy-1000` | 1,3 / 1,6 (5.935) | 1,3 / 2,1 (5.557) | 1,3 / 2,2 (4.998) | 0,9 / 1,7 (3.043) |
| `feed-log` | `quiet-1000` | 219 / 235 (1.048.943) | 148 / 158 (300.011) | 17,5 / 20,9 (29.996) | 0,9 / 1,4 (3.043) |
| `feed-log` | `member-20000` | 0,8 / 1,5 (1.995) | 0,4 / 1,1 (387) | 0,8 / 18,5 (1.610) | 0,5 / 12,6 (557) |
| `feed-log` | `member-100000` | 2,6 / 4,4 (1.995) | 2,7 / 14,2 (197) | 2,7 / 16,1 (91) | 3,9 / 21,1 (177) |
| `scan-tiered` | `member-100` | 253 / 290 (2.928.958) | 133 / 139 (300.011) | 9,3 / 19,3 (29.996) | 0,9 / 1,5 (3.043) |
| `scan-tiered` | `member-1000` | 1,3 / 1,7 (5.977) | 53,4 / 61,1 (300.011) | 5,6 / 11,6 (29.996) | 0,9 / 1,8 (3.043) |
| `scan-tiered` | `heavy-1000` | 1,3 / 1,6 (5.977) | 51,6 / 59,3 (300.011) | 4,8 / 9,8 (29.996) | 0,9 / 1,6 (3.043) |
| `scan-tiered` | `quiet-1000` | 478 / 503 (2.928.958) | 151 / 155 (300.011) | 11,7 / 18,4 (29.996) | 0,9 / 1,5 (3.043) |
| `scan-tiered` | `member-20000` | 0,7 / 1,2 (2.025) | 0,4 / 1,2 (590) | 3,8 / 6,3 (29.996) | 0,9 / 2,0 (3.043) |
| `scan-tiered` | `member-100000` | 2,3 / 4,3 (2.025) | 2,8 / 18,1 (188) | 2,8 / 19,1 (119) | 3,1 / 23,6 (3.043) |
| `scan-sorted` | `member-100` | 64,7 / 109 (303.650) | 120 / 127 (238.353) | 16,4 / 20,8 (29.996) | 0,9 / 1,3 (3.043) |
| `scan-sorted` | `member-1000` | 1,2 / 1,7 (5.570) | 1,8 / 3,0 (7.434) | 4,6 / 9,4 (12.755) | 0,9 / 1,9 (3.043) |
| `scan-sorted` | `heavy-1000` | 1,3 / 2,0 (5.625) | 2,2 / 4,2 (9.136) | 2,4 / 4,0 (9.177) | 0,9 / 1,8 (3.043) |
| `scan-sorted` | `quiet-1000` | 372 / 405 (1.846.605) | 149 / 158 (300.011) | 14,5 / 19,0 (29.996) | 0,9 / 1,8 (3.043) |
| `scan-sorted` | `member-20000` | 0,4 / 9,5 (415) | 0,5 / 15,7 (378) | 0,7 / 11,7 (697) | 0,7 / 16,5 (984) |
| `scan-sorted` | `member-100000` | 2,9 / 19,1 (189) | 2,9 / 17,1 (113) | 3,4 / 22,2 (104) | 3,1 / 23,0 (202) |

`bitset` biçimi (iki geçişin kötüsü; **ilk kod**: eskiden yeniye segmentte durmuyordu, düzeltilmiş kodla `feed-log-nrt` §1.10'da):

| Düzen | Profil | `daha` (%9,8) | `thanks` (%1) | `kaydetmis` (%0,1) | `kaar` (%0,01) |
|---|---|---|---|---|---|
| `feed-log-nrt` | `member-100` | 1,9 / 2,8 (562) | 4,5 / 13,4 (10.481) | 3,5 / 20,1 (7.883) | 3,3 / 17,0 (2.363) |
| `feed-log-nrt` | `member-1000` | 2,1 / 2,7 (535) | 6,8 / 8,0 (2.928) | 18,6 / 22,6 (7.079) | 25,2 / 41,2 (3.000) |
| `feed-log-nrt` | `heavy-1000` | 2,1 / 2,9 (632) | 6,7 / 9,1 (3.102) | 17,4 / 23,9 (5.380) | 25,9 / 30,7 (3.017) |
| `feed-log-nrt` | `quiet-1000` | 16,4 / 20,5 (627) | 18,0 / 38,6 (1.631) | 17,5 / 34,5 (1.534) | 17,3 / 33,6 (1.040) |
| `feed-log-nrt` | `member-20000` | 36,3 / 51,9 (1.257) | 39,6 / 68,0 (366) | 110 / 124 (603) | 171 / 187 (440) |
| `feed-log-nrt` | `member-100000` | 217 / 256 (1.909) | 212 / 250 (197) | 405 / 453 (91) | 772 / 805 (112) |
| `feed-tiered-nrt` | `member-100` | 2,0 / 2,5 (814) | 3,7 / 15,6 (8.141) | 3,2 / 18,3 (7.875) | 2,8 / 17,1 (2.365) |
| `feed-tiered-nrt` | `member-1000` | 2,1 / 3,1 (528) | 8,1 / 10,8 (9.779) | 15,0 / 19,4 (6.520) | 23,9 / 32,7 (3.000) |
| `feed-tiered-nrt` | `heavy-1000` | 2,1 / 3,1 (634) | 8,2 / 9,9 (10.588) | 13,0 / 16,2 (5.168) | 24,3 / 40,6 (3.016) |
| `feed-tiered-nrt` | `quiet-1000` | 14,1 / 21,5 (654) | 17,0 / 26,4 (1.627) | 15,8 / 33,4 (1.536) | 15,2 / 18,2 (1.064) |
| `feed-tiered-nrt` | `member-20000` | 29,8 / 45,4 (1.264) | 46,1 / 58,6 (555) | 122 / 136 (2.077) | 136 / 156 (413) |
| `feed-tiered-nrt` | `member-100000` | 217 / 242 (1.926) | 212 / 250 (189) | 448 / 511 (126) | 708 / 776 (230) |
| `feed-sorted-nrt` | `member-100` | 1,8 / 2,9 (577) | 2,5 / 4,7 (5.066) | 2,6 / 15,6 (7.876) | 2,3 / 22,6 (2.362) |
| `feed-sorted-nrt` | `member-1000` | 2,7 / 4,4 (502) | 4,9 / 6,8 (2.094) | 13,6 / 16,3 (6.262) | 17,9 / 28,2 (3.000) |
| `feed-sorted-nrt` | `heavy-1000` | 4,4 / 5,4 (605) | 5,4 / 9,5 (2.372) | 19,6 / 22,9 (3.957) | 23,9 / 28,2 (3.017) |
| `feed-sorted-nrt` | `quiet-1000` | 15,2 / 30,3 (621) | 19,3 / 39,4 (1.634) | 18,5 / 23,6 (1.542) | 14,5 / 18,1 (1.040) |
| `feed-sorted-nrt` | `member-20000` | 29,8 / 63,2 (266) | 78,1 / 119 (360) | 162 / 177 (465) | 136 / 183 (362) |
| `feed-sorted-nrt` | `member-100000` | 149 / 170 (182) | 476 / 587 (113) | 665 / 752 (99) | 742 / 790 (109) |
| `feed-log` | `member-100` | 1,2 / 1,9 (614) | 2,7 / 15,2 (5.528) | 2,8 / 19,5 (7.876) | 2,3 / 17,2 (2.363) |
| `feed-log` | `member-1000` | 2,1 / 2,9 (535) | 5,3 / 6,3 (7.448) | 9,0 / 11,3 (7.651) | 21,8 / 42,2 (3.000) |
| `feed-log` | `heavy-1000` | 2,1 / 3,3 (632) | 5,3 / 7,3 (8.076) | 7,3 / 9,5 (4.572) | 22,0 / 39,8 (3.017) |
| `feed-log` | `quiet-1000` | 7,6 / 8,7 (733) | 13,0 / 15,7 (1.622) | 13,1 / 16,8 (1.528) | 12,0 / 16,2 (1.034) |
| `feed-log` | `member-20000` | 31,1 / 43,8 (1.257) | 36,8 / 57,4 (366) | 78,0 / 112 (1.597) | 91,3 / 111 (557) |
| `feed-log` | `member-100000` | 214 / 253 (1.909) | 216 / 267 (197) | 407 / 442 (91) | 489 / 558 (177) |
| `scan-tiered` | `member-100` | 2,9 / 21,5 (1.278) | 2,1 / 18,3 (354) | 2,1 / 15,9 (214) | 2,1 / 19,2 (132) |
| `scan-tiered` | `member-1000` | 2,1 / 3,0 (531) | 11,7 / 15,1 (4.990) | 11,0 / 13,6 (1.469) | 9,9 / 18,1 (802) |
| `scan-tiered` | `heavy-1000` | 2,1 / 3,9 (628) | 12,3 / 14,5 (5.638) | 11,4 / 14,1 (1.544) | 10,1 / 24,0 (798) |
| `scan-tiered` | `quiet-1000` | 9,6 / 12,1 (1.189) | 8,4 / 11,2 (1.031) | 8,3 / 10,2 (983) | 7,3 / 9,9 (766) |
| `scan-tiered` | `member-20000` | 30,4 / 45,7 (1.270) | 45,5 / 69,5 (551) | 172 / 194 (13.497) | 155 / 176 (2.601) |
| `scan-tiered` | `member-100000` | 207 / 232 (1.935) | 219 / 252 (187) | 450 / 504 (119) | 936 / 1003 (2.945) |
| `scan-sorted` | `member-100` | 3,2 / 19,9 (1.268) | 3,8 / 14,9 (8.337) | 2,7 / 20,8 (7.649) | 2,2 / 16,9 (2.293) |
| `scan-sorted` | `member-1000` | 4,1 / 5,1 (505) | 14,8 / 18,4 (3.514) | 14,5 / 17,7 (12.610) | 11,9 / 15,4 (2.995) |
| `scan-sorted` | `heavy-1000` | 4,2 / 5,5 (611) | 14,3 / 21,1 (4.516) | 15,3 / 26,6 (8.733) | 13,2 / 17,1 (3.003) |
| `scan-sorted` | `quiet-1000` | 12,1 / 21,1 (1.191) | 12,0 / 18,7 (1.631) | 10,6 / 17,7 (1.541) | 8,4 / 11,9 (1.071) |
| `scan-sorted` | `member-20000` | 44,0 / 66,5 (266) | 116 / 131 (360) | 274 / 295 (794) | 207 / 227 (1.034) |
| `scan-sorted` | `member-100000` | 213 / 251 (182) | 481 / 567 (113) | 768 / 784 (106) | 1085 / 1210 (203) |

Öteki biçimler (iki geçiş, bütün düzenler; p50 aralığı):

- `dv-full` (hiç duruş yok): yaygın sözcükte her düzende 2,93M posting, 430–830 ms; `thanks`te 300.011 posting, 127–197 ms. Yani
  düzenin ve erken durmanın kazancı yaygın sözcükte ~500 katı (6.000'e karşı 2,93M posting).
- `builtin` (Lucene'in sıralı araması, `seq` sınırsız): `member-100` 2–13 ms, `member-1000`/`heavy-1000` 10–54 ms, `quiet-1000`
  8–19 ms, `member-20000` 146–369 ms, `member-100000` 0,9–1,9 sn. Erken durmaz (bütün eşleşenleri toplar); erişim listesi büyüdükçe
  `TermsFilter`'ın maliyeti baskın olur.
- `BooleanQuery` ile konuşma süzgeci: `MaxClauseCount` = 1.024; 1.025'inci madde `TooManyClausesException` atar (`clauses`
  komutu). Bu biçim en çok üyelikli kullanıcıda çalışmaz; ölçülmedi.

**Hangi farklar güvenilir.** İş sayaçları kesindir (iki geçişin 576 ortak hücresinin hiçbirinde posting sayısı değişmedi); makine
yükü yalnız süreyi oynatır. b/a p50 oranı: ortanca 1,01, hücrelerin %80'i 0,92–1,17 arasında; 15 hücrede (hepsi 1 ms'nin üstünde)
oran 1,5'i aştı, bunların çoğu ~30.000 postingli `kaydetmis` hücreleridir ve iki değer arasında gidip geliyor (~8 ms ya da ~16 ms; aynı
iş). p99'lar paylaşımlı makinede 1 ms'den ~20 ms'ye sıçrayabildi (özellikle `member-20000`/`member-100000` hücrelerinde
p50 0,5–3 ms iken p99 10–30 ms: bu sıçramalar posting sayısıyla açıklanmıyor, sunucu GC'si ve öteki süreçlerle uyumlu; tek başına
koşuyla ikinci adımda doğrulanmalı). Bu kayıtta karar veren farklar onlarca kat büyüklüğündedir (posting sayısında 6.000'e karşı
300.000 ya da 2,9M; süre 1–2 ms'ye karşı 50–600 ms); %50'nin altındaki süre farklarına dayanılmadı.

### 1.7 Ne çıkıyor

**Düzen.**
- Belge kimliği sırası = zaman sırası olan düzen (`feed-log-nrt`, `feed-log`), "yeniden eskiye ilk k"yı her terim katmanında ve
  her olağan profilde birkaç bin postingte bitiriyor: canlı besleme kendiliğinden bu düzene yakın bir sıra üretir, yeter ki birleştirme
  politikası komşu segmentleri birleştirsin (`LogByteSizeMergePolicy` ya da `LogDocMergePolicy`). Bu kayıttaki derlemde ekleme sırası
  zaman sırasına tam eşitti; ürünün beslemesinde değildir. §1.10 bunu karışık beslemeyle ölçtü: sıkı "eskiden yeniye" bayrağıyla
  çalışan ilk kod orada her segmenti karışık sayar ve segment içinde hiç durmazdı; blok başına en büyük zamanla duran düzeltilmiş kod
  aynı posting sayılarını verdi. Sıranın ve duruşun kullandığı zaman alanı `messages.created_at`'tır (K9 (a)'nın sıralaması).
  Varsayılan Tiered yaygın sözcükte yine iyi (yanıt en yeni küçük segmentlerdedir) ama orta sıklıktaki terimde 3–4 kat çok posting okuyor (`thanks`, `member-1000`: 20.262'ye
  karşı 5.988), çünkü segmentlerin zaman aralıkları örtüşüyor ve segment atlaması zayıflıyor.
- Tarama sırası (`scan-tiered`), yanıt kuyruktaki yeni segmentlerde değilse terimin bütün postinglerini okuyor (`thanks`,
  `member-1000`: 300.011 posting, ~53 ms; 500M'de df'le orantılı büyür). Bu düzen yeniden kurmanın çıktısı olarak kabul edilemez.
- Tarama sırasından sonra sıralama (`scan-sorted`) erken durmayı geri getiriyor ama her büyük segment bütün zaman aralığını
  kapsadığı için her segment kendi k sonucunu bulana kadar okunuyor (32 segment; `kaydetmis`, `member-1000`: 12.755'e karşı
  `feed-log`'da 8.474 posting) ve sıralama geçişi kurmayı 3,8 katına çıkarıyor.
- Canlı beslemede `SortingMergePolicy` (`feed-sorted-nrt`) posting sayısında en iyi sonucu veriyor ama farkı küçük (`thanks`,
  `member-1000`: 4.194'e karşı `feed-log-nrt`'de 5.988; süre farkı ölçüm gürültüsü içinde) ve indeksleme hızını ~5 kat düşürüyor
  (40.200'den 8.200 belge/sn'ye). 8.200 belge/sn ürünün 700 mesaj/sn'lik beslemesine yeter, ama aynı politikayla yapılan bir yeniden
  kurma 500M'de ~17 sa sürer (hesap). Kazanç bu bedele değmiyor: zaman sırası neredeyse aynı sonucu sıralamasız veriyor.
- Dolayısıyla **yeniden kurma da belge kimliği sırası = zaman sırası üretmelidir**: SQL'den zaman sırasıyla okumak (ör. zaman
  sıralı `messages.id` üzerinden aralık aralık; ya da konuşma sırasıyla okunan bir zaman penceresini bellekte sıralayıp yazmak) ve
  `LogByteSizeMergePolicy`. Bunun SQL tarafının maliyeti (500M satırda kümelenmemiş indeksle okuma) bu adımda ölçülmedi: ikinci adımın
  ve `m3-search-node`'un sorusudur.

**Sorgu biçimi.**
- Hazır sıralı arama (`builtin`) ve `BooleanQuery` süzgeci elenir: biri erken durmaz ve `seq` sınırını taşıyamaz, öteki madde
  sınırına takılır.
- Sorgu kendi segment döngüsünü yazar: segmentleri en büyük zamanlarına göre en yeniden eskiye gezer, atlanabileni atlar, yeniden
  eskiye olmayan segmenti sondan pencerelerle okur ve pencereden öncekilerin en büyük zamanıyla durur. Segment başına en küçük ve en
  büyük zaman, sıra bilgisi ve 1.024 belgelik bloklar için "öncekilerin en büyük zamanı" segment açılınca bir kez hesaplanır (bu araçta
  doc values taramasıyla; ürün segmentin tanı bilgisine ya da açılışta önbelleğe yazabilir).

**Süzgeç biçimi.**
- Varsayılan: posting başına doc values denetimi + sorgu başına karma tablo (`dv`). Madde sınırı yok; erişim listesinin boyu yalnız
  tablonun kurulmasına yansıyor (100.000 konuşma: ~2,5 ms). Maliyet ≈ min(df, k / pay) posting × ~0,2 µs. Tahmin ölçümle
  örtüşüyor: yaygın sözcükte k / pay `member-1000` için 5.900 (ölçülen 5.935), `member-100` için 143.000 (137.000–153.000),
  `quiet-1000` için ~940.000 (976.000–1.049.000).
- Payı küçük kullanıcıda (`member-100`: %0,035, `quiet-1000`: %0,005) `dv` 150.000–1.050.000 posting, 30–220 ms okuyor; `bitset`
  aynı sorguyu 1–18 ms'de bitiriyor. `bitset`'in maliyeti ise konuşma sayısı × segment sayısıyla büyüyor (her segmentte her konuşma
  terimi aranıyor): 20.000 konuşmada 30–230 ms, 100.000'de 0,2–1 sn.
- İkisinin seçimi sorgudan önce bilinen iki sayıyla yapılabilir: terimin df'i (indeksten) ve kullanıcının görebildiği mesaj sayısı
  (`api` düğümü üyelikleri zaten SQL'den okuyor; konuşmanın son `seq`'i eksi `visible_from_seq`). `dv`'nin tahmini posting sayısı
  min(df, k × N / görünür) ~20.000'in (≈ 4 ms) altındaysa `dv`, değilse süzgeçle sürülen biçim. Eşik ve ~0,2 µs/posting aynı
  verilere uydurulup aynı verilerle denetlendi (örneklem içi) ve `bitset`'in ilk koduyla ölçüldü; geçicidir. Düzeltilmiş kodla (§1.10)
  kural 104 hücrenin 96'sında hızlıyı ya da ona yakını seçti; yanılgıların altısı çok konuşmalı `sparse-*` profillerinde: kural
  konuşma sayısını hesaba katmıyor, `bitset` ise konuşma sayısıyla pahalanıyor. İlk koşuda kural, `scan-tiered` dışındaki
  beş düzenin 120 sorgusunda (düzen × profil × terim) iki biçimin hızlısını ya da ona yakın olanı seçerdi (yalnız iki hücrede seçilen %20'den fazla yavaş:
  `quiet-1000`/`kaydetmis`, 17,5'e karşı 13,9 ms ve 18,5'e karşı 15,3 ms). `scan-tiered`'da erken durma olmadığı için tahmin tutmaz.
- Çok konuşmalı, payı çok küçük kullanıcı (P10'un izin verdiği; §1.10'da `sparse-20000` ve `sparse-100000`: 1.000 sessiz konuşma
  görünür, ötekiler görünür mesajsız): ikisi de pahalıdır. Yaygın sözcükte `dv` ~980.000 posting, 170–270 ms; `bitset` 20.000
  konuşmada 210–250 ms, 100.000'de 0,9–1,5 sn. Bu 30M'de bütçenin (p99 ≤ 60 ms) 3–4 katıdır ve `dv`'nin okuduğu k / pay ile sınırlı olduğu
  için pay aynı kalırsa 500M'de de ~1M postingte kalır (çıkarım). **Lider kararı:** P10'un 100.000 sınırı ya da 422 eşiği değişir mi, böyle kullanıcının
  bütçesi ayrı mı tutulur, yoksa üçüncü bir süzgeç biçimi (segment başına yalnız görünür belgelerden seyrek küme, ya da konuşma
  başına postinglerin doğrudan birleştirilmesi) `m3-search-index` için zorunlu mu olur. Bu kayıt seçmez.

**Paket sürümleri.** Bütün `Lucene.Net*` aynı ön sürüme (4.8.0-beta00018) sabitlenir. Ürünün gereksindiği paketler: `Lucene.Net`
ve `Lucene.Net.Analysis.Common` (çözümleyici zinciri). `Lucene.Net.Queries` yalnız `TermsFilter` için gerekir; süzgeçle sürülen
biçim kendi seyrek kümesini kurarsa gerekmez. `Lucene.Net.Misc` (sıralama) önerilen düzende gerekmez. Vurgu için
`Lucene.Net.Highlighter` (`Memory` ve `Queries`'i çeker) bu adımda denenmedi; parçacık ve vurgu aralıkları saklanan gövdeden ve
çözümleyicinin konumlarından da üretilebilir (`m3-search-index`'in seçimi).

### 1.8 İkinci adımdan önce bilinmeyenler

- **500M'de süre.** Erken durmanın okuduğu posting sayısı aynı nüfusta belge sayısına bağlı görünmüyor (10M ve 30M, §1.10; iki boy,
  biri küçük); 500M'de nüfus ve pay değişirse değişir. Ayrıca erken duramayan sorgular (az eşleşen terim:
  sonuç k'dan azsa bütün postingler okunur) df ile büyür: `kaydetmis` (%0,1) 30M'de 30.000 posting, ~6–17 ms; 500M'de ~500.000
  posting, ~100 ms tahmini, bütçenin (p99 ≤ 60 ms) üstünde. İkinci adım bu katmanı ölçmeli; çare adayları: df'i k / pay'dan büyük
  olmayan terimde süzgeçle sürülen biçim (yukarıdaki kural zaten seçer) ve posting başına maliyetin düşürülmesi (iki 64 bitlik doc
  values yerine tek bir yoğun konuşma numarası; şu an ~0,2 µs/posting).
- **Soğuk önbellek.** Bütün sayılar sıcaktır. 500M'de indeks ~75 GB olur (154 B/belge; K9'un alanlarıyla değişir) ve belleğe
  sığmayabilir; pencereli okumanın rastgele erişimi soğuk diskte ölçülmeli.
- **Yeniden kurmanın SQL tarafı.** Zaman sırasıyla okumanın maliyeti (ve alternatifi: tarama sırasıyla okunan bir zaman diliminin
  bellekte sıralanması) ölçülmedi.
- **Silme ve düzenleme.** §1.10'da %1 düzenleme (özgün zaman ve `seq` ile yeniden ekleme, eskisi silinir) ve ±1.000 sıralık zaman
  kayması ölçüldü; erken durma bozulmadı. Düzenleme payı çok daha yüksekse ya da toplu silme (saklama politikası) büyük segmentlerde
  çok silinmiş belge bırakırsa ölçülmedi.
- **Eşzamanlı yük.** Sorgular tek iş parçacığında ve beslemesiz koştu; §6'nın saniyede 20 sorgu + 700 mesaj/sn beslemesi ikinci
  adımdadır. p99 sıçramalarının (yukarıda) nedeni de orada ayrılmalı.
- **Çözümleyici.** Kök bulma ve yazım toleransı yok; K9'un zinciri terimlerin df'ini artırır (ekler birleşir), yani yaygın sözcük
  katmanı daha kalabalık olur. Erken duran sorgu için bu ucuzlatıcıdır, erken duramayan için pahalılaştırıcı.
- **Sözlük.** Üretecin sözlüğü dardır (§1.4); ikinci adımın 500M derlemi için genişletilmesi düşünülebilir (gerçek bir derlem yok).

**Makinede kalan**: ilk koşunun altı indeksi (~26 GB) ve düzeltme turunun dört indeksi ölçümden sonra silindi; ikinci adım 500M'lik
derlemi zaten yeniden üretir (üreteç belirlenimci). Ham TSV dosyaları, kurma raporları ve günlükler geçici bir çalışma klasöründe
kaldı (depoda değil, birkaç MB); bu belgedeki sayıların izlenebilmesi için gerekenler §1.11'dedir.

### 1.9 Öneri: `m3-contracts-seams` neyi sabitlemeli

1. **Paketler** (`server/Directory.Packages.props`'ta bu dalın eklediği satırlar korunur): `Lucene.Net` ve
   `Lucene.Net.Analysis.Common`, `4.8.0-beta00018`; `Yanki.Search.csproj` bu ikisine başvurur. `Lucene.Net.Queries` ve
   `Lucene.Net.Misc` yalnız araçta kalır (ürün gereksinirse aynı sürümle eklenir; `Misc` önerilen düzende gerekmez).
   `Lucene.Net.Analysis.Common` 4.9.0 girdisi alınmaz. `yanki.exe` `InvariantGlobalization` açmaz.
2. **İndeks düzeni** (`m3-search-index` / `m3-search-node`'un arayüzüne girer): belge kimliği sırası zaman sırasıdır; birleştirme
   politikası `LogByteSizeMergePolicy`; canlı besleme işleme sırasıyla ekler; yeniden kurma da zaman sırasıyla ekler (sıralama
   birleştirme politikası ve sıralama geçişi kullanılmaz). Sıralamanın ve duruşun zaman alanı `messages.created_at`'tır; belge kimliği
   sırası ona yalnız yaklaşık eşittir, bu yüzden duruş sıkı bir sıra bayrağına değil, segment başına blok blok tutulan "bu belgeden
   öncekilerin en büyük zamanı"na dayanır (doğruluk sıradan bağımsız, erken durma sıranın yakınlığına bağlı; §1.10). Alanlar: gövde (konumlarla, saklanan), konuşma kimliği
   doc values olarak, `seq` ve zaman doc values olarak; süzgeçle sürülen biçim için konuşma kimliği terim olarak da.
3. **Sorgu arayüzü**: arama düğümüne giden istek erişim listesini (konuşma, `visible_from_seq`) taşır (T10). Sıralama K9 (a):
   yeniden eskiye; sonuç sayfası k = 50 ve imleç (en eski sonucun zamanı ve kimliği). Süzgeç biçimini seçmek için düğümün her
   konuşmanın görünür belge sayısını bilmesi gerekir. Bunun iki yolu var; seçim **liderindir** ve `m3-contracts-seams` isteği
   dondurmadan önce T10'a ya da P kararlarına yazılmalıdır, bu kayıt birini seçmez:
   - (a) İstek her konuşmanın görünür mesaj sayısını (ya da son `seq`'ini) da taşır; `api` düğümünün zaten okuduğu satırdan gelir.
     `seq` sınırını kesin hesaba katar; T10'un "konuşmalar ve görünürlük sınırları" listesine bir alan, tele ve `api` düğümünün
     sözleşmesine bir veri ekler.
   - (b) Tel değişmez: arama düğümü konuşma başına belge sayısını kendisi bilir (indekslenmiş `conv` teriminin df'i, ya da beslemenin
     bellekte tuttuğu sayaç). `visible_from_seq` > 1 olan konuşmada bu sayı yalnız bir üst sınırdır (sınır onu ancak düşürür; df
     silinmiş belgeleri birleştirmeye kadar sayar). Seçim kuralı yalnız büyüklük sırasına baktığı için yetmesi beklenir; ölçülmedi.
4. **Sabitlenmeyecekler**: posting başına denetimin doc values biçimi (iki yarı mı, yoğun numara mı), pencere ve blok boyları ve iki
   biçim arasındaki eşik `m3-search-index`'in iç ayrıntısıdır ve ikinci adımın sayılarıyla ayarlanır. Eşik (§1.7) bu adımın
   verisine uydurulmuş geçici bir değerdir.
5. **Kapsam: yalnız tek terimli sorgu.** Bu adım tek terimli sorguyu ölçtü. Şunlar ölçülmedi ve posting başına maliyeti ya da durma
   anını değiştirir: çok terimli VE (P10: en çok 16 terim), tırnaklı öbek denetimi (konumlar), K9 (a)'nın aynı tarihli sonuçlar
   arasında tam eşleşmeyi öne alması (k'ıncı sonucun günü bitene kadar okumak demektir), kök bulma ve yazım toleranslı ikinci sorgu
   (K9), imleçle ikinci ve sonraki sayfalar. İkinci adım bunları `m3-search-index` sorgu döngüsünü sabitlemeden önce ölçer; o zamana
   kadar madde 2–3'teki biçim tek terim için kanıtlanmış bir başlangıçtır, `m3-search-index`'in donmuş arayüzü değildir.

### 1.10 Düzeltme turu: karışık besleme, `bitset`'in duruşu, çok konuşmalı profiller, 10M (2026-11-30)

Bağımsız okumanın bulguları üzerine. **Ne değişti (araç):** (1) Duruş artık sıkı bir "eskiden yeniye" bayrağına dayanmıyor: yeniden
eskiye olmayan her segment sondan pencerelerle okunuyor ve k'ıncı sonuç pencereden öncekilerin en büyük zamanından (segment açılınca
1.024 belgelik bloklar için bir kez hesaplanır; 30M'de ~30.000 sayı) yeni olunca duruyor. Test her sırada doğrudur; ne kadar erken
durduğu sıranın zamana yakınlığına bağlıdır. (2) `bitset` aynı yürüyüşü kullanıyor (ilk kodda eskiden yeniye segmentte durmuyordu).
(3) `build --jitter n --edits x`: her mesajın zamanı akıştaki yerinden en çok n sıra ileri ya da geri kayar (sabit, düzgün dağılımlı)
ve mesajların x payı, kendisinden sonra, daha önceki bir mesajı düzenler: düzenlenen belge yeni gövdeyle ama **özgün zamanı ve `seq`'i
ile** `UpdateDocument` üzerinden yeniden eklenir (uzaklık 1 ile konum arasında log-düzgün: çoğu yakın, bir kısmı aylar önce). (4) Yeni
profiller: `quiet-20000`, `quiet-100000` (en sessiz 20.000 / 100.000 konuşma) ve `sparse-20000`, `sparse-100000` (`quiet-1000`'in
görünür kümesi + görünür mesajı olmayan, `visible_from_seq` son mesajın ötesinde olan 19.000 / 99.000 konuşma: P10'un izin verdiği
konuşma sayısıyla `quiet-1000`'in payı).

**Kayma neden sıra olarak:** ürünün beslemesi işleme sırasıyla ekler, `created_at` ise gönderen düğümün kilitten önceki saatidir
(`docs/data-model.md`); fark düğümler arası saat kayması ve kilit beklemesidir (yüzlerce ms). Derlem 30M mesajı iki yıla yayar (~2,1 sn
arayla), ürünün tepesi saniyede yüzlerce mesajdır; ms cinsinden bir kayma derlemde hiçbir sırayı bozmazdı. ±1.000 sıra, 700 mesaj/sn'de
~1,4 sn'lik kaymaya karşılık gelir (cömert seçildi); derlemde ±35 dk eder.

**Koşullar:** aynı makine (§1.3), paylaşımlı; 19:17–20:03 UTC. Üç 30M kurma paralel (sonra 10M tek başına); sorgular kurmalar bittikten
sonra, tek süreç, ard arda; iki geçiş (a: `dv`, `bitset`, `dv-full`; b: `dv`, `bitset`); `sparse-*` profilleri yalnız
`feed-log-nrt-dis`'te, iki geçiş. Terimler sabit (`daha`, `thanks`, `kaydetmis`, `kaar`). Bu turda bütün süreler ilk koşudan ~%20–30
düşük çıktı (ör. temiz `feed-log-nrt`, `member-1000`/`daha` 1,3'e karşı 0,9 ms, aynı posting sayısı): makine yükü farkıdır, kodun
değil; iki koşunun süreleri karşılaştırılmaz, posting sayıları karşılaştırılır.

**Kurma (30M, düzeltilmiş kod):**

| İndeks | Komut | Süre | Boyut | Segment | Silinmiş belge |
|---|---|---|---|---|---|
| `feed-log-nrt` | `--layout feed-log-nrt` | 771 sn | 4,61 GB | 24, hepsi eskiden yeniye | 0 |
| `feed-log-nrt-dis` | `--layout feed-log-nrt --jitter 1000 --edits 0.01` | 944 sn | 4,92 GB | 24, hepsi karışık | 21.612 |
| `feed-log-dis` | `--layout feed-log --jitter 1000 --edits 0.01` | 557 sn | 4,91 GB | 12, hepsi karışık | 96.242 |
| `feed-log-nrt-dis` (10M) | `--layout feed-log-nrt --docs 10000000 --jitter 1000 --edits 0.01` | 257 sn | 1,67 GB | 23, hepsi karışık | 12.513 |

Karışık indekslerde her segmentin en küçük zamanı derlemin başına yakın (düzenlemeler), en büyük zamanları ise ilk koşudaki gibi sıralı
ve neredeyse ayrık (segment dökümleri §1.11 D). Boyut farkının (+%6,6) kaynağı güncelleme anahtarı alanı ve silinmiş belgelerdir.

**Sonuç 1: karışık besleme erken durmayı bozmuyor.** `dv`, iki geçişin kötüsü, p50 / p99 ms (okunan posting):

| Düzen | Profil | `daha` | `thanks` | `kaydetmis` | `kaar` |
|---|---|---|---|---|---|
| `feed-log-nrt` | `member-100` | 21,2 / 42,1 (137.057) | 65,5 / 74,5 (150.252) | 8,8 / 16,4 (29.996) | 0,7 / 1,5 (3.043) |
| `feed-log-nrt` | `member-1000` | 0,9 / 1,2 (5.935) | 1,1 / 1,7 (5.988) | 1,6 / 2,7 (7.843) | 0,7 / 2,3 (3.043) |
| `feed-log-nrt` | `heavy-1000` | 0,9 / 1,3 (5.935) | 1,1 / 1,8 (5.988) | 1,2 / 1,9 (5.874) | 0,9 / 2,8 (3.043) |
| `feed-log-nrt` | `quiet-1000` | 195 / 212 (976.251) | 136 / 144 (300.011) | 11,8 / 17,2 (29.996) | 0,9 / 2,1 (3.043) |
| `feed-log-nrt` | `member-20000` | 0,6 / 13,8 (1.995) | 0,5 / 10,5 (387) | 0,5 / 9,5 (610) | 0,5 / 12,6 (440) |
| `feed-log-nrt` | `member-100000` | 2,7 / 16,3 (1.995) | 2,4 / 15,5 (197) | 2,4 / 17,7 (91) | 2,3 / 17,9 (112) |
| `feed-log-nrt` | `quiet-20000` | 4,0 / 9,6 (22.305) | 2,8 / 11,6 (13.892) | 10,6 / 21,0 (29.995) | 1,4 / 10,3 (3.043) |
| `feed-log-nrt` | `quiet-100000` | 2,5 / 29,9 (1.995) | 3,4 / 31,4 (1.000) | 4,8 / 26,9 (800) | 4,3 / 28,7 (851) |
| `feed-log-nrt-dis` | `member-100` | 22,7 / 39,2 (140.298) | 68,3 / 76,9 (150.296) | 10,0 / 17,1 (29.981) | 0,7 / 1,1 (3.042) |
| `feed-log-nrt-dis` | `member-1000` | 1,0 / 1,4 (5.949) | 1,1 / 1,5 (6.006) | 1,6 / 2,9 (7.840) | 0,7 / 1,0 (3.042) |
| `feed-log-nrt-dis` | `heavy-1000` | 1,0 / 1,8 (5.949) | 1,1 / 1,8 (6.006) | 1,2 / 1,6 (5.877) | 0,7 / 1,6 (3.042) |
| `feed-log-nrt-dis` | `quiet-1000` | 157 / 172 (977.604) | 136 / 144 (299.982) | 9,6 / 17,8 (29.981) | 0,7 / 1,3 (3.042) |
| `feed-log-nrt-dis` | `member-20000` | 0,7 / 7,1 (2.000) | 0,4 / 19,5 (392) | 0,6 / 13,5 (613) | 0,5 / 17,0 (440) |
| `feed-log-nrt-dis` | `member-100000` | 2,6 / 14,3 (2.000) | 2,3 / 15,7 (199) | 2,2 / 29,2 (90) | 2,3 / 17,3 (113) |
| `feed-log-nrt-dis` | `quiet-20000` | 4,2 / 12,1 (22.449) | 4,1 / 16,5 (13.932) | 18,2 / 24,8 (29.980) | 1,4 / 14,7 (3.042) |
| `feed-log-nrt-dis` | `quiet-100000` | 2,5 / 31,1 (2.000) | 2,5 / 14,1 (1.007) | 2,4 / 16,1 (803) | 2,4 / 28,2 (850) |
| `feed-log-nrt-dis` | `sparse-20000` | 211 / 235 (977.604) | 155 / 162 (299.982) | 15,8 / 22,6 (29.981) | 1,1 / 3,8 (3.042) |
| `feed-log-nrt-dis` | `sparse-100000` | 270 / 339 (977.604) | 213 / 241 (299.982) | 26,5 / 33,7 (29.981) | 5,7 / 9,1 (3.042) |
| `feed-log-dis` | `member-100` | 27,7 / 45,8 (167.662) | 66,9 / 74,5 (148.464) | 10,1 / 18,4 (29.981) | 0,7 / 1,8 (3.042) |
| `feed-log-dis` | `member-1000` | 1,0 / 1,5 (5.949) | 0,8 / 1,5 (4.232) | 1,6 / 2,9 (7.590) | 0,9 / 1,8 (3.042) |
| `feed-log-dis` | `heavy-1000` | 1,0 / 1,5 (5.949) | 1,0 / 1,7 (5.557) | 1,1 / 2,2 (5.607) | 0,7 / 1,9 (3.042) |
| `feed-log-dis` | `quiet-1000` | 161 / 171 (984.074) | 136 / 144 (299.982) | 14,6 / 18,2 (29.981) | 0,9 / 1,9 (3.042) |
| `feed-log-dis` | `member-20000` | 0,8 / 1,3 (2.000) | 0,4 / 7,6 (392) | 0,8 / 8,7 (1.750) | 0,5 / 16,9 (414) |
| `feed-log-dis` | `member-100000` | 3,2 / 15,0 (2.000) | 2,8 / 18,0 (199) | 2,9 / 22,6 (90) | 2,9 / 21,9 (201) |
| `feed-log-dis` | `quiet-20000` | 5,1 / 14,7 (22.232) | 3,5 / 16,7 (13.266) | 12,4 / 22,9 (29.980) | 1,0 / 8,1 (3.042) |
| `feed-log-dis` | `quiet-100000` | 2,5 / 21,2 (2.000) | 2,5 / 15,7 (1.007) | 2,6 / 16,8 (1.750) | 2,4 / 13,4 (826) |

Karışık besleme ile temiz besleme arasında posting sayıları olağan profillerde %0–1 farklı (`member-1000`/`daha`: 5.949'a karşı 5.935;
`quiet-1000`/`daha`: 977.604'e karşı 976.251); en büyük fark `feed-log-dis`'in `member-100`/`daha` hücresi (167.662'ye karşı ilk koşunun
temiz `feed-log`'unda 152.935, +%10). Karışık indekslerde her segment "karışık"tır: ilk kodun sıkı bayrağıyla hiçbir segment pencereli
okunmaz ve segment içinde hiç durulmazdı (kod okumasından çıkarım; eski kodla ölçülmedi). Temiz `feed-log-nrt`'de düzeltilmiş kod ilk
kodun posting sayılarını verdi (24 ortak hücrenin 23'ünde aynı, birinde 150.183'e karşı 150.252). İki geçiş arasında posting sayısı
192 hücrenin hiçbirinde değişmedi; b/a p50 oranı ortanca 0,99, hücrelerin %80'i 0,88–1,26.

**Sonuç 2: `bitset` artık eskiden yeniye segmentte de duruyor; maliyeti yine süzgecin kurulmasıdır.** `bitset`, aynı biçimde:

| Düzen | Profil | `daha` | `thanks` | `kaydetmis` | `kaar` |
|---|---|---|---|---|---|
| `feed-log-nrt` | `member-100` | 1,6 / 3,5 (591) | 3,3 / 17,7 (5.319) | 3,0 / 18,7 (7.888) | 2,9 / 19,5 (2.363) |
| `feed-log-nrt` | `member-1000` | 1,4 / 3,1 (535) | 4,3 / 6,7 (2.928) | 13,0 / 19,9 (7.079) | 18,8 / 52,7 (3.000) |
| `feed-log-nrt` | `heavy-1000` | 1,4 / 2,2 (632) | 4,5 / 7,7 (3.102) | 17,6 / 25,8 (5.380) | 29,0 / 36,2 (3.017) |
| `feed-log-nrt` | `quiet-1000` | 12,1 / 24,9 (704) | 14,5 / 36,0 (1.675) | 15,0 / 38,5 (1.545) | 12,8 / 34,3 (1.040) |
| `feed-log-nrt` | `member-20000` | 22,3 / 48,3 (1.257) | 36,4 / 66,2 (366) | 93,0 / 116 (603) | 124 / 157 (440) |
| `feed-log-nrt` | `member-100000` | 151 / 218 (1.909) | 148 / 229 (197) | 280 / 351 (91) | 528 / 656 (112) |
| `feed-log-nrt` | `quiet-20000` | 68,0 / 95,2 (749) | 87,7 / 125 (3.256) | 135 / 188 (22.475) | 132 / 196 (2.948) |
| `feed-log-nrt` | `quiet-100000` | 218 / 289 (898) | 438 / 504 (900) | 783 / 809 (791) | 1253 / 1339 (849) |
| `feed-log-nrt-dis` | `member-100` | 1,6 / 3,6 (606) | 3,5 / 19,0 (5.320) | 3,4 / 19,4 (7.885) | 3,0 / 20,6 (2.355) |
| `feed-log-nrt-dis` | `member-1000` | 1,3 / 2,1 (535) | 4,6 / 9,3 (2.934) | 13,7 / 21,1 (7.077) | 20,5 / 35,5 (2.998) |
| `feed-log-nrt-dis` | `heavy-1000` | 1,3 / 2,9 (633) | 4,2 / 6,9 (3.120) | 11,7 / 18,2 (5.387) | 20,8 / 35,3 (3.017) |
| `feed-log-nrt-dis` | `quiet-1000` | 11,3 / 17,3 (704) | 12,9 / 33,3 (1.674) | 12,5 / 23,1 (1.545) | 12,3 / 32,0 (1.039) |
| `feed-log-nrt-dis` | `member-20000` | 22,8 / 62,9 (1.264) | 25,9 / 54,4 (372) | 71,9 / 125 (606) | 144 / 191 (440) |
| `feed-log-nrt-dis` | `member-100000` | 149 / 187 (1.917) | 155 / 218 (199) | 281 / 386 (90) | 524 / 666 (113) |
| `feed-log-nrt-dis` | `quiet-20000` | 67,4 / 83,7 (752) | 88,3 / 116 (3.260) | 184 / 216 (22.502) | 138 / 188 (2.947) |
| `feed-log-nrt-dis` | `quiet-100000` | 152 / 192 (899) | 287 / 394 (908) | 523 / 559 (794) | 742 / 761 (848) |
| `feed-log-nrt-dis` | `sparse-20000` | 253 / 307 (612.430) | 242 / 331 (281.432) | 203 / 282 (29.803) | 202 / 265 (3.042) |
| `feed-log-nrt-dis` | `sparse-100000` | 1433 / 1542 (939.127) | 1439 / 1578 (298.672) | 1436 / 1460 (29.964) | 1539 / 1711 (3.042) |
| `feed-log-dis` | `member-100` | 0,9 / 2,1 (678) | 2,6 / 16,0 (5.266) | 2,0 / 19,2 (7.875) | 1,7 / 17,2 (2.354) |
| `feed-log-dis` | `member-1000` | 1,5 / 2,7 (535) | 3,3 / 5,6 (2.082) | 10,9 / 14,6 (6.852) | 18,9 / 36,2 (2.998) |
| `feed-log-dis` | `heavy-1000` | 1,4 / 2,3 (633) | 3,3 / 6,1 (2.890) | 6,1 / 10,3 (5.136) | 14,5 / 28,4 (3.017) |
| `feed-log-dis` | `quiet-1000` | 7,4 / 22,3 (670) | 7,7 / 21,0 (1.670) | 10,2 / 22,0 (1.537) | 9,9 / 25,4 (1.032) |
| `feed-log-dis` | `member-20000` | 24,4 / 49,8 (1.264) | 26,2 / 53,9 (372) | 78,8 / 97,7 (1.737) | 99,8 / 121 (414) |
| `feed-log-dis` | `member-100000` | 238 / 265 (1.917) | 240 / 285 (199) | 292 / 443 (90) | 420 / 561 (201) |
| `feed-log-dis` | `quiet-20000` | 45,0 / 86,6 (734) | 50,0 / 87,3 (3.114) | 80,2 / 113 (22.500) | 79,4 / 129 (2.947) |
| `feed-log-dis` | `quiet-100000` | 154 / 322 (899) | 276 / 353 (908) | 326 / 416 (1.729) | 381 / 484 (824) |

Okunan posting bazı hücrelerde düştü (`member-100`/`thanks`: 10.481'den 5.319'a), çoğunda aynı kaldı; süre ise konuşma sayısıyla
büyümeye devam ediyor (`member-100000`: 150–530 ms; `quiet-100000`: 150–1.250 ms), çünkü `TermsFilter` her segmentte bütün konuşma
terimlerini arayıp bütün segment için bit kümesi kuruyor. Bu, ilk kaydın `bitset` hakkındaki yargısını değiştirmiyor; §1.7'nin eşiği bu
yüzden kabaca geçerli ama geçicidir (kural düzeltilmiş verinin 104 hücresinin 96'sında hızlıyı ya da ona yakını seçti; 6 yanılgı
`sparse-*` profillerinde, 2'si ilk koşudaki `quiet-1000`/`kaydetmis` hücresinin aynısı). `quiet-100000` satırlarında temiz ve karışık
indeks arasındaki iki kata varan süre farkı aynı posting sayısıyla oluştu: makine yüküdür, güvenilmez.

**Sonuç 3: çok konuşmalı profiller.** `quiet-20000` (görünür %0,30) ve `quiet-100000` (%6,6) `dv` ile ucuzdur (en çok 30.000 posting,
p50 ≤ 19 ms): bu derlemde en sessiz 20.000 konuşmanın bile payı yeterince büyük. Gerçek uç `sparse-*`'tır (görünür %0,005): yaygın
sözcükte (`daha`) `dv` 977.604 posting, 170–270 ms; `bitset` 20.000 konuşmada 210–250 ms, 100.000 konuşmada 1,2–1,4 sn. Az eşleşen terimde
`dv` ucuzdur (`kaar` 1–6 ms), `bitset` değildir (0,2–1,5 sn). Bu kullanıcı için iki biçimin iyisi bile bütçenin 3–4 katıdır (§1.7,
lider kararı). `sparse-*`'ın sonuç parmak izleri `quiet-1000`'inkilerle aynıdır (aynı görünür küme): görünmez konuşmaların süzgeçten
doğru elendiğinin denetimi.

**Sonuç 4: 10M ile 30M.** Aynı nüfus (200.000 konuşma, 20.000 kullanıcı), `feed-log-nrt-dis`, `dv`, tek geçiş:

| Düzen | Profil | `daha` | `thanks` | `kaydetmis` | `kaar` |
|---|---|---|---|---|---|
| `feed-log-nrt-dis` | `member-100` | 32,5 / 57,8 (148.991) | 56,9 / 68,0 (99.907) | 2,0 / 5,1 (10.004) | 0,3 / 1,2 (930) |
| `feed-log-nrt-dis` | `member-1000` | 0,9 / 1,1 (5.923) | 1,4 / 2,5 (7.960) | 1,3 / 2,3 (6.014) | 0,3 / 1,2 (930) |
| `feed-log-nrt-dis` | `heavy-1000` | 0,7 / 1,0 (5.923) | 0,7 / 1,2 (4.015) | 0,9 / 1,8 (4.014) | 0,3 / 1,3 (930) |
| `feed-log-nrt-dis` | `quiet-1000` | 80,2 / 100,0 (493.073) | 51,8 / 61,8 (99.907) | 2,6 / 3,8 (10.004) | 0,3 / 0,9 (930) |
| `feed-log-nrt-dis` | `member-20000` | 0,8 / 1,7 (1.964) | 0,6 / 13,7 (621) | 0,7 / 20,3 (585) | 0,6 / 11,8 (556) |
| `feed-log-nrt-dis` | `member-100000` | 2,6 / 16,5 (1.964) | 2,1 / 19,2 (202) | 2,1 / 16,7 (113) | 2,2 / 16,1 (118) |
| `feed-log-nrt-dis` | `quiet-20000` | 2,6 / 5,6 (13.706) | 2,6 / 6,2 (11.977) | 2,4 / 12,0 (10.004) | 0,6 / 3,5 (930) |
| `feed-log-nrt-dis` | `quiet-100000` | 2,5 / 19,7 (1.964) | 2,3 / 17,8 (801) | 2,4 / 17,1 (786) | 2,4 / 16,2 (741) |

Erken duran hücrelerde posting sayısı boyla değişmiyor (`member-1000`/`daha`: 10M'de 5.923, 30M'de 5.949; `member-100000`: 1.964'e
karşı 2.000). Değişenler açıklanabilir: erken duramayan hücreler df'le büyür (`kaydetmis`, `kaar`: df kadar), `quiet-1000`'in payı 10M'de
farklıdır (en sessiz konuşmaların mesaj sayısı derlem boyuyla ölçeklenmez: %0,012'ye karşı %0,005) ve posting sayısı k / pay ile
değişir. İki boy ve aynı nüfus: "boydan bağımsız" ancak payın sabit kaldığı sürece geçerlidir; 500M'de nüfus ve pay için ikinci adım.

### 1.11 Ek: izlenebilirlik

Bu kayıttaki sayıların kaynağı olan ham TSV'ler ve kurma raporları depoda değil; doğruluk iddiaları (erken durma sonucu değiştirmez;
iki geçişte posting sayıları aynı) ve segment düzenleri buradan denetlenebilir. Parmak izi, sonuç listesindeki zamanların özetidir
(sonuç sayısı:özet); `MISMATCH`, aynı hücrede ilk kesin biçimden farklı sonuç demektir. `a/b` iki geçişte farklı değer demektir (hiç yok).

**A. İlk adımın koşusu** (ilk kod; 6 düzen × 6 profil × 4 terim, `dv`/`bitset`/`dv-full`, geçiş a ve b). Kesin biçim satırı 864, `MISMATCH` 0; iki geçiş arasında posting sayısı farklı hücre 0. Parmak izi her (profil, terim) için 6 düzende ve 3 biçimde tektir. Hücre: `dv` postingi / `bitset` postingi (bu `bitset` sayıları eskiden yeniye segmentte durmayan ilk koddandır).

| Profil | Terim | Parmak izi | `feed-log-nrt` | `feed-tiered-nrt` | `feed-sorted-nrt` | `feed-log` | `scan-tiered` | `scan-sorted` |
|---|---|---|---|---|---|---|---|---|
| `member-100` | `daha` | `50:f74111091a163174` | 137.057 / 562 | 199.909 / 814 | 135.205 / 577 | 152.935 / 614 | 2.928.958 / 1.278 | 303.650 / 1.268 |
| `member-100` | `thanks` | `50:c692413a31c9a067` | 150.183 / 10.481 | 232.104 / 8.141 | 143.011 / 5.066 | 143.224 / 5.528 | 300.011 / 354 | 238.353 / 8.337 |
| `member-100` | `kaydetmis` | `11:09626407e4e45a44` | 29.996 / 7.883 | 29.996 / 7.875 | 29.996 / 7.876 | 29.996 / 7.876 | 29.996 / 214 | 29.996 / 7.649 |
| `member-100` | `kaar` | `0:14650fb0739d0383` | 3.043 / 2.363 | 3.043 / 2.365 | 3.043 / 2.362 | 3.043 / 2.363 | 3.043 / 132 | 3.043 / 2.293 |
| `member-1000` | `daha` | `50:13f43968b1251b41` | 5.935 / 535 | 5.965 / 528 | 5.390 / 502 | 5.935 / 535 | 5.977 / 531 | 5.570 / 505 |
| `member-1000` | `thanks` | `50:7d2aedcfba62fc4a` | 5.988 / 2.928 | 20.262 / 9.779 | 4.194 / 2.094 | 4.219 / 7.448 | 300.011 / 4.990 | 7.434 / 3.514 |
| `member-1000` | `kaydetmis` | `50:1286b9532644ad56` | 7.843 / 7.079 | 7.236 / 6.520 | 6.887 / 6.262 | 8.474 / 7.651 | 29.996 / 1.469 | 12.755 / 12.610 |
| `member-1000` | `kaar` | `21:da511d64f3812aba` | 3.043 / 3.000 | 3.043 / 3.000 | 3.043 / 3.000 | 3.043 / 3.000 | 3.043 / 802 | 3.043 / 2.995 |
| `heavy-1000` | `daha` | `50:76db289bd0a49be5` | 5.935 / 632 | 5.965 / 634 | 5.473 / 605 | 5.935 / 632 | 5.977 / 628 | 5.625 / 611 |
| `heavy-1000` | `thanks` | `50:62356e65360fc3b8` | 5.988 / 3.102 | 20.262 / 10.588 | 4.546 / 2.372 | 5.557 / 8.076 | 300.011 / 5.638 | 9.136 / 4.516 |
| `heavy-1000` | `kaydetmis` | `50:bd2bce869ee072d8` | 5.874 / 5.380 | 5.651 / 5.168 | 4.329 / 3.957 | 4.998 / 4.572 | 29.996 / 1.544 | 9.177 / 8.733 |
| `heavy-1000` | `kaar` | `44:0925a37b67fc1c1e` | 3.043 / 3.017 | 3.043 / 3.016 | 3.043 / 3.017 | 3.043 / 3.017 | 3.043 / 798 | 3.043 / 3.003 |
| `quiet-1000` | `daha` | `50:148f92e12196e470` | 976.251 / 627 | 1.019.604 / 654 | 968.716 / 621 | 1.048.943 / 733 | 2.928.958 / 1.189 | 1.846.605 / 1.191 |
| `quiet-1000` | `thanks` | `11:f32fcf4f745a74ef` | 300.011 / 1.631 | 300.011 / 1.627 | 300.011 / 1.634 | 300.011 / 1.622 | 300.011 / 1.031 | 300.011 / 1.631 |
| `quiet-1000` | `kaydetmis` | `3:7034d835c0e5eef0` | 29.996 / 1.534 | 29.996 / 1.536 | 29.996 / 1.542 | 29.996 / 1.528 | 29.996 / 983 | 29.996 / 1.541 |
| `quiet-1000` | `kaar` | `0:14650fb0739d0383` | 3.043 / 1.040 | 3.043 / 1.064 | 3.043 / 1.040 | 3.043 / 1.034 | 3.043 / 766 | 3.043 / 1.071 |
| `member-20000` | `daha` | `50:08a3e8f8306dd867` | 1.995 / 1.257 | 2.015 / 1.264 | 415 / 266 | 1.995 / 1.257 | 2.025 / 1.270 | 415 / 266 |
| `member-20000` | `thanks` | `50:10919fb1b1a785ff` | 387 / 366 | 594 / 555 | 379 / 360 | 387 / 366 | 590 / 551 | 378 / 360 |
| `member-20000` | `kaydetmis` | `50:9aab653eabc90a81` | 610 / 603 | 2.092 / 2.077 | 466 / 465 | 1.610 / 1.597 | 29.996 / 13.497 | 697 / 794 |
| `member-20000` | `kaar` | `50:47e0a597ae1c9471` | 440 / 440 | 413 / 413 | 362 / 362 | 557 / 557 | 3.043 / 2.601 | 984 / 1.034 |
| `member-100000` | `daha` | `50:f234d0ac409911a5` | 1.995 / 1.909 | 2.015 / 1.926 | 189 / 182 | 1.995 / 1.909 | 2.025 / 1.935 | 189 / 182 |
| `member-100000` | `thanks` | `50:b83458ff1b41d58a` | 197 / 197 | 189 / 189 | 113 / 113 | 197 / 197 | 188 / 187 | 113 / 113 |
| `member-100000` | `kaydetmis` | `50:68cbd4a460e90dc2` | 91 / 91 | 126 / 126 | 97 / 99 | 91 / 91 | 119 / 119 | 104 / 106 |
| `member-100000` | `kaar` | `50:a39cecc71a5567cd` | 112 / 112 | 230 / 230 | 104 / 109 | 177 / 177 | 3.043 / 2.945 | 202 / 203 |

**B. Düzeltme turu, 30M** (düzeltilmiş kod; `-dis` = karışık besleme; 10 profil × 4 terim; a: `dv`/`bitset`/`dv-full`, b: `dv`/`bitset`; `sparse-*` yalnız `feed-log-nrt-dis` indeksinde ve yalnız `dv`/`bitset`). Kesin biçim satırı 512, `MISMATCH` 0; iki geçiş arasında posting sayısı farklı hücre 0; iki `-dis` indeksinin parmak izleri her hücrede aynı: evet. Hücre: `dv` / `bitset` / `dv-full` postingi.

| Profil | Terim | Parmak izi (temiz) | Parmak izi (`-dis`) | `feed-log-nrt` | `feed-log-nrt-dis` | `feed-log-dis` |
|---|---|---|---|---|---|---|
| `member-100` | `daha` | `50:f74111091a163174` | `50:7815cb7876bdb5d3` | 137.057 / 591 / 2.928.958 | 140.298 / 606 / 2.929.328 | 167.662 / 678 / 2.929.328 |
| `member-100` | `thanks` | `50:c692413a31c9a067` | `50:a40bda32c7a52256` | 150.252 / 5.319 / 300.011 | 150.296 / 5.320 / 299.982 | 148.464 / 5.266 / 299.982 |
| `member-100` | `kaydetmis` | `11:09626407e4e45a44` | `11:14560e71b621f977` | 29.996 / 7.888 / 29.996 | 29.981 / 7.885 / 29.981 | 29.981 / 7.875 / 29.981 |
| `member-100` | `kaar` | `0:14650fb0739d0383` | `0:14650fb0739d0383` | 3.043 / 2.363 / 3.043 | 3.042 / 2.355 / 3.042 | 3.042 / 2.354 / 3.042 |
| `member-1000` | `daha` | `50:13f43968b1251b41` | `50:9045324df7520b32` | 5.935 / 535 / 2.928.958 | 5.949 / 535 / 2.929.328 | 5.949 / 535 / 2.929.328 |
| `member-1000` | `thanks` | `50:7d2aedcfba62fc4a` | `50:bc58df941ff4cc0d` | 5.988 / 2.928 / 300.011 | 6.006 / 2.934 / 299.982 | 4.232 / 2.082 / 299.982 |
| `member-1000` | `kaydetmis` | `50:1286b9532644ad56` | `50:3f2bb017b75044a9` | 7.843 / 7.079 / 29.996 | 7.840 / 7.077 / 29.981 | 7.590 / 6.852 / 29.981 |
| `member-1000` | `kaar` | `21:da511d64f3812aba` | `21:b9146bf45d854668` | 3.043 / 3.000 / 3.043 | 3.042 / 2.998 / 3.042 | 3.042 / 2.998 / 3.042 |
| `heavy-1000` | `daha` | `50:76db289bd0a49be5` | `50:daa8ef8e802c190f` | 5.935 / 632 / 2.928.958 | 5.949 / 633 / 2.929.328 | 5.949 / 633 / 2.929.328 |
| `heavy-1000` | `thanks` | `50:62356e65360fc3b8` | `50:8f23dfe1680aa578` | 5.988 / 3.102 / 300.011 | 6.006 / 3.120 / 299.982 | 5.557 / 2.890 / 299.982 |
| `heavy-1000` | `kaydetmis` | `50:bd2bce869ee072d8` | `50:bba4083d0f2f0166` | 5.874 / 5.380 / 29.996 | 5.877 / 5.387 / 29.981 | 5.607 / 5.136 / 29.981 |
| `heavy-1000` | `kaar` | `44:0925a37b67fc1c1e` | `43:7f02050274f3ea33` | 3.043 / 3.017 / 3.043 | 3.042 / 3.017 / 3.042 | 3.042 / 3.017 / 3.042 |
| `quiet-1000` | `daha` | `50:148f92e12196e470` | `50:d30ed57bf53cae83` | 976.251 / 704 / 2.928.958 | 977.604 / 704 / 2.929.328 | 984.074 / 670 / 2.929.328 |
| `quiet-1000` | `thanks` | `11:f32fcf4f745a74ef` | `10:c0a3bc95da2f5b18` | 300.011 / 1.675 / 300.011 | 299.982 / 1.674 / 299.982 | 299.982 / 1.670 / 299.982 |
| `quiet-1000` | `kaydetmis` | `3:7034d835c0e5eef0` | `3:6dd96995ce93d94a` | 29.996 / 1.545 / 29.996 | 29.981 / 1.545 / 29.981 | 29.981 / 1.537 / 29.981 |
| `quiet-1000` | `kaar` | `0:14650fb0739d0383` | `0:14650fb0739d0383` | 3.043 / 1.040 / 3.043 | 3.042 / 1.039 / 3.042 | 3.042 / 1.032 / 3.042 |
| `member-20000` | `daha` | `50:08a3e8f8306dd867` | `50:f58e9271f6d13f1f` | 1.995 / 1.257 / 2.928.958 | 2.000 / 1.264 / 2.929.328 | 2.000 / 1.264 / 2.929.328 |
| `member-20000` | `thanks` | `50:10919fb1b1a785ff` | `50:5567e8b8d4d55cd6` | 387 / 366 / 300.011 | 392 / 372 / 299.982 | 392 / 372 / 299.982 |
| `member-20000` | `kaydetmis` | `50:9aab653eabc90a81` | `50:c21c0c5096f8d00e` | 610 / 603 / 29.996 | 613 / 606 / 29.981 | 1.750 / 1.737 / 29.981 |
| `member-20000` | `kaar` | `50:47e0a597ae1c9471` | `50:f7866937a1b40eec` | 440 / 440 / 3.043 | 440 / 440 / 3.042 | 414 / 414 / 3.042 |
| `member-100000` | `daha` | `50:f234d0ac409911a5` | `50:9d1a97d20959d7c3` | 1.995 / 1.909 / 2.928.958 | 2.000 / 1.917 / 2.929.328 | 2.000 / 1.917 / 2.929.328 |
| `member-100000` | `thanks` | `50:b83458ff1b41d58a` | `50:ad94d80758f37991` | 197 / 197 / 300.011 | 199 / 199 / 299.982 | 199 / 199 / 299.982 |
| `member-100000` | `kaydetmis` | `50:68cbd4a460e90dc2` | `50:d037320a49777a47` | 91 / 91 / 29.996 | 90 / 90 / 29.981 | 90 / 90 / 29.981 |
| `member-100000` | `kaar` | `50:a39cecc71a5567cd` | `50:e8aaa063c2d06c7c` | 112 / 112 / 3.043 | 113 / 113 / 3.042 | 201 / 201 / 3.042 |
| `quiet-20000` | `daha` | `50:c6a9959517c0b121` | `50:7bef846b50933496` | 22.305 / 749 / 2.928.958 | 22.449 / 752 / 2.929.328 | 22.232 / 734 / 2.929.328 |
| `quiet-20000` | `thanks` | `50:9de31f304bd17a33` | `50:556e17682ddf698b` | 13.892 / 3.256 / 300.011 | 13.932 / 3.260 / 299.982 | 13.266 / 3.114 / 299.982 |
| `quiet-20000` | `kaydetmis` | `50:0bd59d7f36190a22` | `50:9cee0dc58142a70c` | 29.995 / 22.475 / 29.996 | 29.980 / 22.502 / 29.981 | 29.980 / 22.500 / 29.981 |
| `quiet-20000` | `kaar` | `11:ee4b8e9444be86a3` | `12:2f3d1fa6c28d3265` | 3.043 / 2.948 / 3.043 | 3.042 / 2.947 / 3.042 | 3.042 / 2.947 / 3.042 |
| `quiet-100000` | `daha` | `50:4a9e1176dbb7a37b` | `50:eda3cdc39107a914` | 1.995 / 898 / 2.928.958 | 2.000 / 899 / 2.929.328 | 2.000 / 899 / 2.929.328 |
| `quiet-100000` | `thanks` | `50:630970331cbcdcde` | `50:a90b47893aaba19d` | 1.000 / 900 / 300.011 | 1.007 / 908 / 299.982 | 1.007 / 908 / 299.982 |
| `quiet-100000` | `kaydetmis` | `50:851b340a3eb8945f` | `50:d8ea0f0f6aaf78ce` | 800 / 791 / 29.996 | 803 / 794 / 29.981 | 1.750 / 1.729 / 29.981 |
| `quiet-100000` | `kaar` | `50:e1356f88807024c3` | `50:e2dc73932624665c` | 851 / 849 / 3.043 | 850 / 848 / 3.042 | 826 / 824 / 3.042 |
| `sparse-20000` | `daha` | - | `50:d30ed57bf53cae83` | - / - / - | 977.604 / 612.430 / - | - / - / - |
| `sparse-20000` | `thanks` | - | `10:c0a3bc95da2f5b18` | - / - / - | 299.982 / 281.432 / - | - / - / - |
| `sparse-20000` | `kaydetmis` | - | `3:6dd96995ce93d94a` | - / - / - | 29.981 / 29.803 / - | - / - / - |
| `sparse-20000` | `kaar` | - | `0:14650fb0739d0383` | - / - / - | 3.042 / 3.042 / - | - / - / - |
| `sparse-100000` | `daha` | - | `50:d30ed57bf53cae83` | - / - / - | 977.604 / 939.127 / - | - / - / - |
| `sparse-100000` | `thanks` | - | `10:c0a3bc95da2f5b18` | - / - / - | 299.982 / 298.672 / - | - / - / - |
| `sparse-100000` | `kaydetmis` | - | `3:6dd96995ce93d94a` | - / - / - | 29.981 / 29.964 / - | - / - / - |
| `sparse-100000` | `kaar` | - | `0:14650fb0739d0383` | - / - / - | 3.042 / 3.042 / - | - / - / - |

**C. Düzeltme turu, 10M** (`feed-log-nrt-dis`, geçiş a). `MISMATCH` 0. Hücre: `dv` / `bitset` / `dv-full` postingi; terimlerin df'i tablonun altında.

| Profil | `daha` | `thanks` | `kaydetmis` | `kaar` |
|---|---|---|---|---|
| `member-100` | 148.991 / 637 / 975.821 | 99.907 / 3.505 / 99.907 | 10.004 / 2.610 / 10.004 | 930 / 746 / 930 |
| `member-1000` | 5.923 / 520 / 975.821 | 7.960 / 3.723 / 99.907 | 6.014 / 5.436 / 10.004 | 930 / 915 / 930 |
| `heavy-1000` | 5.923 / 643 / 975.821 | 4.015 / 2.098 / 99.907 | 4.014 / 3.704 / 10.004 | 930 / 921 / 930 |
| `quiet-1000` | 493.073 / 766 / 975.821 | 99.907 / 1.281 / 99.907 | 10.004 / 1.107 / 10.004 | 930 / 542 / 930 |
| `member-20000` | 1.964 / 1.255 / 975.821 | 621 / 586 / 99.907 | 585 / 581 / 10.004 | 556 / 556 / 930 |
| `member-100000` | 1.964 / 1.908 / 975.821 | 202 / 199 / 99.907 | 113 / 113 / 10.004 | 118 / 118 / 930 |
| `quiet-20000` | 13.706 / 616 / 975.821 | 11.977 / 3.716 / 99.907 | 10.004 / 8.171 / 10.004 | 930 / 913 / 930 |
| `quiet-100000` | 1.964 / 1.013 / 975.821 | 801 / 718 / 99.907 | 786 / 781 / 10.004 | 741 / 741 / 930 |

df (10M): `daha` 977.027, `thanks` 100.029, `kaydetmis` 10.016, `kaar` 932

**D. Segment dökümleri** (kurma raporlarından; "e→y" eskiden yeniye, "y→e" yeniden eskiye, "karışık"; zaman gün olarak, derlemin başından).

- `feed-log-nrt` (24 segment): 20,00M e→y 0,0–486,7; 2,00M e→y 486,7–535,3; 2,00M e→y 535,3–584,0; 2,00M e→y 584,0–632,7; 2,00M e→y 632,7–681,3; 200k e→y 681,3–686,2; 200k e→y 686,2–691,1; 200k e→y 691,1–695,9; 200k e→y 695,9–700,8; 200k e→y 700,8–705,7; 200k e→y 705,7–710,5; 200k e→y 710,5–715,4; 200k e→y 715,4–720,3; 200k e→y 720,3–725,1; 20k e→y 725,1–725,6; 20k e→y 725,6–726,1; 20k e→y 726,1–726,6; 20k e→y 726,6–727,1; 20k e→y 727,1–727,6; 20k e→y 727,6–728,1; 20k e→y 728,1–728,5; 20k e→y 728,5–729,0; 20k e→y 729,0–729,5; 20k e→y 729,5–730,0
- `feed-tiered-nrt` (24 segment): 6,79M karışık 0,0–165,3; 12,76M karışık 165,0–479,4; 542k karışık 470,7–625,7; 1,46M karışık 475,1–525,8; 1,62M karışık 496,4–560,4; 1,51M karışık 525,4–594,9; 1,62M karışık 598,0–678,2; 1,46M karışık 601,4–643,6; 92k karışık 620,5–622,9; 92k karışık 677,9–680,3; 1,62M karışık 680,1–719,9; 20k karışık 719,4–720,3; 200k karışık 719,9–726,1; 20k karışık 721,2–721,9; 20k karışık 722,0–723,0; 20k karışık 726,1–726,9; 20k karışık 726,3–727,4; 20k karışık 726,4–728,6; 20k karışık 726,9–727,8; 20k karışık 727,0–728,2; 20k karışık 727,2–729,1; 20k karışık 727,4–730,0; 20k karışık 728,3–729,6; 2k e→y 728,6–728,7
- `feed-sorted-nrt` (33 segment): 4,34M y→e 0,0–147,5; 11,25M y→e 1,0–396,2; 632k y→e 52,4–71,2; 12,10M y→e 392,6–690,6; 38k y→e 686,1–687,5; 38k y→e 689,3–691,0; 182k y→e 691,0–696,1; 164k y→e 694,8–700,2; 146k y→e 697,6–703,8; 128k y→e 701,7–706,8; 110k y→e 704,6–709,4; 92k y→e 708,1–711,5; 74k y→e 710,4–713,3; 56k y→e 712,0–714,7; 38k y→e 713,7–715,6; 38k y→e 714,6–716,0; 164k y→e 716,0–720,9; 146k y→e 719,3–724,3; 128k y→e 723,0–727,4; 20k y→e 724,7–727,0; 20k y→e 727,0–727,9; 20k y→e 727,2–728,3; 20k y→e 727,4–729,2; 20k y→e 727,6–728,7; 20k y→e 728,6–729,6; 2k e→y 729,6–729,7; 2k e→y 729,7–729,7; 2k e→y 729,7–729,8; 2k e→y 729,8–729,8; 2k e→y 729,8–729,9; 2k e→y 729,9–729,9; 2k e→y 729,9–730,0; 2k e→y 730,0–730,0
- `feed-log` (15 segment): 3,57M e→y 0,0–87,0; 3,56M e→y 87,0–173,6; 3,55M e→y 173,6–260,0; 3,55M e→y 260,0–346,5; 3,55M e→y 346,5–432,9; 3,55M e→y 432,9–519,4; 3,55M e→y 519,4–605,6; 3,55M e→y 605,6–692,0; 1,26M e→y 692,0–722,7; 200k e→y 722,7–727,6; 20k e→y 727,6–728,1; 20k e→y 728,1–728,5; 20k e→y 728,5–729,0; 20k e→y 729,0–729,5; 20k e→y 729,5–730,0
- `scan-tiered` (23 segment): 3,89M karışık 0,0–722,7; 3,89M karışık 0,0–722,7; 3,91M karışık 0,0–722,7; 3,92M karışık 0,0–722,7; 3,89M karışık 0,0–722,7; 3,91M karışık 0,0–722,7; 3,88M karışık 0,0–722,7; 2,42M karışık 0,0–722,7; 20k karışık 722,7–724,3; 20k karışık 722,7–723,7; 20k karışık 723,0–729,1; 20k karışık 723,0–724,7; 20k karışık 723,2–725,2; 20k karışık 723,7–725,6; 20k karışık 723,9–726,1; 20k karışık 724,1–727,8; 20k karışık 724,3–728,2; 20k karışık 724,4–726,5; 20k karışık 724,7–730,0; 20k karışık 725,3–728,6; 20k karışık 725,8–726,9; 20k karışık 726,4–727,4; 20k karışık 728,6–729,6
- `scan-sorted` (32 segment): 3,92M y→e 0,0–722,7; 3,91M y→e 0,0–722,7; 3,91M y→e 0,0–722,7; 3,89M y→e 0,0–722,7; 3,89M y→e 0,0–722,7; 3,89M y→e 0,0–722,7; 3,88M y→e 0,0–722,7; 2,42M y→e 0,0–722,7; 20k y→e 722,7–724,4; 20k y→e 722,7–723,7; 2k e→y 723,0–723,0; 20k y→e 723,0–724,7; 20k y→e 723,2–725,2; 20k y→e 723,7–726,2; 20k y→e 723,8–725,7; 20k y→e 723,9–726,6; 20k y→e 724,1–728,3; 20k y→e 724,3–728,8; 20k y→e 724,4–727,0; 2k e→y 724,7–724,8; 20k y→e 725,3–729,2; 20k y→e 726,4–727,4; 20k y→e 727,2–727,9; 20k y→e 727,4–729,7; 2k e→y 728,6–728,7; 2k e→y 729,7–729,7; 2k e→y 729,7–729,8; 2k e→y 729,8–729,8; 2k e→y 729,8–729,9; 2k e→y 729,9–729,9; 2k e→y 729,9–730,0; 2k e→y 730,0–730,0
- `feed-log-nrt (düzeltme)` (24 segment): 20,00M e→y 0,0–486,7; 2,00M e→y 486,7–535,3; 2,00M e→y 535,3–584,0; 2,00M e→y 584,0–632,7; 2,00M e→y 632,7–681,3; 200k e→y 681,3–686,2; 200k e→y 686,2–691,1; 200k e→y 691,1–695,9; 200k e→y 695,9–700,8; 200k e→y 700,8–705,7; 200k e→y 705,7–710,5; 200k e→y 710,5–715,4; 200k e→y 715,4–720,3; 200k e→y 720,3–725,1; 20k e→y 725,1–725,6; 20k e→y 725,6–726,1; 20k e→y 726,1–726,6; 20k e→y 726,6–727,1; 20k e→y 727,1–727,6; 20k e→y 727,6–728,1; 20k e→y 728,1–728,5; 20k e→y 728,5–729,0; 20k e→y 729,0–729,5; 20k e→y 729,5–730,0
- `feed-log-nrt-dis (düzeltme)` (24 segment; silinmiş 21.612): 20,00M karışık (2.414.964 belge 1 saatten çok geride, en çok 479,41 g) -0,0–486,7; 2,00M karışık (243.190 belge 1 saatten çok geride, en çok 534,22 g) 0,1–535,4; 2,00M karışık (242.885 belge 1 saatten çok geride, en çok 573,70 g) 0,6–584,0; 2,00M karışık (242.329 belge 1 saatten çok geride, en çok 625,60 g) 0,2–632,7; 2,00M karışık (242.965 belge 1 saatten çok geride, en çok 676,82 g) 0,9–681,4; 201k karışık (24.208 belge 1 saatten çok geride, en çok 683,51 g) 0,6–686,2; 201k karışık (24.320 belge 1 saatten çok geride, en çok 686,30 g) 3,6–691,1; 201k karışık (24.263 belge 1 saatten çok geride, en çok 686,89 g) 7,2–696,0; 201k karışık (24.051 belge 1 saatten çok geride, en çok 693,26 g) 6,5–700,8; 201k karışık (24.487 belge 1 saatten çok geride, en çok 691,61 g) 9,9–705,7; 201k karışık (24.078 belge 1 saatten çok geride, en çok 704,39 g) 3,2–710,6; 201k karışık (24.494 belge 1 saatten çok geride, en çok 711,59 g) 0,5–715,4; 201k karışık (24.316 belge 1 saatten çok geride, en çok 710,69 g) 5,1–720,3; 201k karışık (24.253 belge 1 saatten çok geride, en çok 719,63 g) 3,9–725,2; 20k karışık (2.399 belge 1 saatten çok geride, en çok 628,35 g) 97,1–725,6; 20k karışık (2.412 belge 1 saatten çok geride, en çok 710,66 g) 15,1–726,1; 20k karışık (2.331 belge 1 saatten çok geride, en çok 570,04 g) 156,2–726,6; 20k karışık (2.426 belge 1 saatten çok geride, en çok 570,70 g) 156,0–727,1; 20k karışık (2.330 belge 1 saatten çok geride, en çok 718,42 g) 8,9–727,6; 20k karışık (2.401 belge 1 saatten çok geride, en çok 544,19 g) 183,6–728,1; 20k karışık (2.519 belge 1 saatten çok geride, en çok 706,09 g) 22,0–728,6; 20k karışık (2.475 belge 1 saatten çok geride, en çok 727,24 g) 1,5–729,0; 20k karışık (2.490 belge 1 saatten çok geride, en çok 493,91 g) 235,6–729,5; 20k karışık (2.477 belge 1 saatten çok geride, en çok 673,63 g) 56,0–730,0
- `feed-log-dis (düzeltme)` (12 segment; silinmiş 96.242): 20,25M karışık (2.445.189 belge 1 saatten çok geride, en çok 480,06 g) -0,0–492,7; 2,03M karışık (246.872 belge 1 saatten çok geride, en çok 535,26 g) 0,1–541,6; 2,03M karışık (246.064 belge 1 saatten çok geride, en çok 576,18 g) 0,6–590,6; 2,03M karışık (245.714 belge 1 saatten çok geride, en çok 637,90 g) 0,2–639,5; 2,03M karışık (246.129 belge 1 saatten çok geride, en çok 683,51 g) 0,6–688,4; 1,42M karışık (172.466 belge 1 saatten çok geride, en çok 717,41 g) 0,5–722,7; 201k karışık (23.894 belge 1 saatten çok geride, en çok 719,63 g) 4,3–727,6; 20k karışık (2.401 belge 1 saatten çok geride, en çok 544,19 g) 183,6–728,1; 20k karışık (2.519 belge 1 saatten çok geride, en çok 706,09 g) 22,0–728,6; 20k karışık (2.475 belge 1 saatten çok geride, en çok 727,24 g) 1,5–729,0; 20k karışık (2.490 belge 1 saatten çok geride, en çok 493,91 g) 235,6–729,5; 20k karışık (2.477 belge 1 saatten çok geride, en çok 673,63 g) 56,0–730,0
- `feed-log-nrt-dis 10M (düzeltme)` (23 segment; silinmiş 12.513): 2,00M karışık (1.376.695 belge 1 saatten çok geride, en çok 135,85 g) -0,1–146,1; 2,00M karışık (1.377.928 belge 1 saatten çok geride, en çok 285,77 g) 0,0–292,1; 2,00M karışık (1.378.141 belge 1 saatten çok geride, en çok 430,50 g) 0,1–438,1; 2,00M karışık (1.378.914 belge 1 saatten çok geride, en çok 573,48 g) 0,8–584,1; 201k karışık (138.212 belge 1 saatten çok geride, en çok 579,80 g) 12,7–598,7; 201k karışık (137.983 belge 1 saatten çok geride, en çok 603,78 g) 2,3–613,3; 201k karışık (137.709 belge 1 saatten çok geride, en çok 613,19 g) 3,7–627,9; 201k karışık (138.272 belge 1 saatten çok geride, en çok 629,37 g) 10,9–642,5; 201k karışık (138.106 belge 1 saatten çok geride, en çok 652,46 g) 3,0–657,1; 201k karışık (137.831 belge 1 saatten çok geride, en çok 658,15 g) 9,0–671,7; 201k karışık (138.183 belge 1 saatten çok geride, en çok 660,11 g) 14,8–686,3; 201k karışık (138.116 belge 1 saatten çok geride, en çok 679,21 g) 11,5–700,9; 201k karışık (137.999 belge 1 saatten çok geride, en çok 704,89 g) 1,2–715,5; 20k karışık (13.815 belge 1 saatten çok geride, en çok 659,40 g) 57,0–716,9; 20k karışık (13.840 belge 1 saatten çok geride, en çok 697,73 g) 19,6–718,4; 20k karışık (13.775 belge 1 saatten çok geride, en çok 633,58 g) 85,1–719,9; 20k karışık (13.782 belge 1 saatten çok geride, en çok 586,33 g) 133,9–721,3; 20k karışık (13.852 belge 1 saatten çok geride, en çok 701,76 g) 19,7–722,8; 20k karışık (13.849 belge 1 saatten çok geride, en çok 620,78 g) 102,4–724,2; 20k karışık (13.866 belge 1 saatten çok geride, en çok 662,56 g) 61,7–725,7; 20k karışık (13.838 belge 1 saatten çok geride, en çok 707,27 g) 19,1–727,1; 20k karışık (13.903 belge 1 saatten çok geride, en çok 669,89 g) 57,4–728,6; 20k karışık (13.838 belge 1 saatten çok geride, en çok 705,87 g) 24,0–730,1
