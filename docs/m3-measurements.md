# M3 ölçüm kaydı

Bu belge M3'ün her sayısını ölçüm koşullarıyla birlikte tutar (`docs/m3-plan.md` §1.1 "Kanıt", §6). İlk bölüm
`m3-search-spike`'ın ilk adımıdır: Lucene.NET'in bugün .NET 10'dan kullanılıp kullanılamayacağı ve onlarca milyon belgede hangi
indeks düzeni ile sorgu biçiminin "yeniden eskiye ilk 50" sorgusunu erken durdurabildiği. İkinci bölüm ikinci adımdır (500M
belge: süzgeç biçimleri ve seçim kuralı, tek terimin ötesi, işletim); `m3-measure` sonraki bölümleri ekler.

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

## 2. Arama ön çalışması, ikinci adım (2026-12-01)

### 2.1 Soru ve kısa yanıt

Soru (plan §4, `m3-search-spike`, "İkinci adım"; P18 (e)–(g)): önerilen düzende (zaman sırasıyla beslenen, log birleştirme
politikalı) 500M belgede (1) ilk adımın erken durması tutuyor mu, duramayan sorgular (orta ve düşük df'li terim, kullanıcının
görmediği terim) ne tutuyor; (2) P18 (f)'nin üç süzgeç biçimi nerede kazanıyor, düğümün sorgudan önce bildikleriyle hangisi
seçilir, seyrek köşe 20.000 ve 100.000 kapsamda ve kapsam listesinin kendisi P10'un sınırında ne tutuyor; (3) tek terimin ötesi
(P10: 16 terim, öbek; K9: yeniden eskiye, aynı günde tam eşleşme önce, kök bulma, hatalı yazımda ikinci sorgu; imleçle ikinci
sayfa) hangi biçimle erken duruyor; (4) işletmenin ve beslemenin göreceği: indeks boyutu, kurma hızı, zaman sırasıyla yeniden kurma
süresi, soğuk önbellek, besleme altında sorgu, birleştirmenin en yavaş sorgulara etkisi; (5) `m3-search-index` için öneri. Bütçe:
indeks tarafında p99 ≤ 60 ms (plan §4). Bu sayılar tasarımlar arasında seçer; hiçbir ölçüt satırını kapatmaz.

Kısa yanıt:

- **500M ölçüldü**, tek yazarla, önerilen düzende: 3 sa 23 dk (41.500 belge/sn), 100,7 GB (belge başına 201 bayt), 26 segment.
  İkinci boy 100M (aynı nüfus). Bütün kesin biçimler bütün hücrelerde başvuruyla aynı sonucu verdi (§2.3): bu, erken durmanın ve
  süzgeç biçimlerinin duruşsuz yürüyüşe eşdeğer olduğunu gösterir; öbek, kök, tam eşleşme önce ve imleç anlamı başvuruyla ortak
  koddur ve bağımsız bir sorguyla denetlenmedi (§2.10).
- **Erken durma 500M'de tutuyor ve belge sayısından bağımsız.** Okunan posting ~k / pay'dır; 100M ile 500M arasında, nüfus ve pay
  aynıyken, erken duran her hücrede aynı kaldı (`member-1000`/`daha`: 25.611 → 19.588; §2.5). Duramayan sorgu (k'dan az eşleşme)
  terimin bütün postinglerini okur ve df'le, yani belge sayısıyla büyür: %0,01'lik terim (`kaar`, 52.320) 500M'de terimle sürülen
  biçimde en çok 57 ms; %0,1'lik terimi (500.000) görebildiği payı küçük bir kullanıcı ararsa 108–323 ms. Orada konuşmalarla sürülen
  biçim 27–80 ms'dir.
- **Süzgeç: ölçüme göre iki biçim yeter, üçüncüsü (`bitset`) hiçbir hücrede kararlı kazanmadı** (P18 (f) üç biçim der: bu bir
  değişiklik önerisidir, lider karar verir; §2.9 madde 2). 500M'nin 240 hücresinin (10 profil × 24 sorgu)
  en hızlısı: terimle sürülen 166 (`dv` 105, `dvn` 61), konuşmalarla sürülen 66, `bitset` 8; `bitset`'in kazandıkları
  birinde 1,6 kat, ötekilerde 1,5 katın içinde (kararsız) ve hepsi 15 ms'nin altındaki hücrelerde, ve çok kapsamlı profillerde 0,2–4 sn'ye çıkıyor. **Seçim kuralı** (§2.6) dört sabitle iki biçimin işini
  tahmin eder: df, kapsam sayısı, görünür toplam ve kapsam başına görünür sayı (istekteki son `seq`'ten), belge ve segment sayısı.
  Kuralın biçimi 500M'nin a geçişine bakılarak kuruldu, dört sabiti sonra 100M'nin a geçişinde yeniden uyduruldu; 500M'deki
  denetim aynı profil ve sorguların öteki boyudur, örneklem dışı bir denetim değildir (§2.6). 500M'de 240 hücrenin 205'inde hızlıyı,
  11'inde ona yakını seçti; 24 hücrede yavaşı seçti (22'si `thin-20000`'in 24 hücresinden) ve 13 hücrede seçilenin p99'u 60 ms'nin
  üstündeyken ötekininki altındaydı (hepsi `thin-20000` ve `quiet-20000`'de: §2.6). Kural "denetlenmiş" sayılmamalı.
- **Konuşma biçiminin sayarak durması silinmiş mesajı olmayan indeksi varsayar** (§2.6, "Silinmiş mesajlar"). Protokolde
  silinmiş mesajın `seq`'i kalır, indeks belgesini siler; bu adımın indekslerinde silme yoktu. Benzetimle (her mesajın %0,5'i
  silinmiş) uzun ömürlü kapsamlarda iş %4'ten az artıyor, ama seyrek köşede (`thin-*`) silinmiş mesajı olan kapsam bütün geçmişini
  okur: `thin-20000`'in seyrek terimleri 4,6 kat belge okur (p50 80 → 134 ms), her kapsamda bir silinmiş mesajla 4–20 sn. Çözüm
  (yer tutucu belge, `seq`'e dayalı duruş ya da istekte silinmiş sayısı) lider kararıdır; konuşma biçiminin bu bölümdeki
  sayıları ve seçim kuralı boşluksuz indekstendir.
- **Seyrek köşe 500M'de p99'da tutmuyor.** `thin-20000` ve `thin-100000` (her kapsamda 1–3 görünür mesaj) tek terimde en iyi
  biçimle p50 ≤ 85 ms, ama üç tek terimli hücre en iyi biçimle bile p99'da 60 ms'yi aşıyor: `thin-20000`/`s01` 84 / 97 ms (iki
  geçişte de), `thin-20000`/`t01` 80 / 91 ve `thin-100000`/`t001` 45 / 68 (bu ikisinin geçişleri 59 ile 91 ve 46 ile 68 ms:
  bütçeye göre kararsız, §2.3; silinmiş mesajlarla `thin-20000`/`t01` kesin aşar, §2.6). Kuralın
  gerçek seçimiyle 13 hücre daha aşıyor (öteki biçim aşmazken; §2.6). Çok terimli VE sorguları (`a4`, `a16w`, `a16s`) her kapsam
  sayısında, en iyi biçimle de aşıyor (sonraki madde). Kapsam listesinin kendisi 100.000 kapsamda: istek ~3,3 MB, harita 2,3–9,5 ms,
  yoğun numara eşlemesiyle 3,5–18,5 ms, konuşma biçiminin sıralı terim listesi 21–47 ms (üç geçişin aralığı; §2.6). P18 (f)'ye göre
  köşe tutmazsa P10'un 422 eşiği yeniden düşünülür: bu koşul **gerçekleşti**. P10'un sınırları (100.000 kapsam, 16 yaygın terim,
  VE için iş sınırı) liderin kararına bırakılır (§2.9 madde 7, §2.10); bu kayıt onları değiştirmez.
- **Tek terimin ötesi.** Kök (`s*`), aynı günde tam eşleşme önce (`x*`), hatalı yazımda ikinci sorgu (`f*`), ikinci ve beşinci sayfa
  (`g*`) ve öbek erken duruyor ve bütçede (çoğu birkaç ms, en çok ~41 ms; `quiet-20000`'in öbekleri dışında). **Erken duramayan:** ortak
  eşleşmesi az olan VE (`a4`: iki yaygın + iki %1'lik sözcük, payı büyük profillerde 140–170 ms; `a16w`: en sık 16 sözcük 0,1–1 sn) ve seyrek öbek
  `quiet-20000`'de (100–124 ms). Bunlar en seyrek maddenin bütün postinglerini okur; maliyet o maddenin df'iyle büyür (100M'de `a4`
  28–37 ms). Yapıştırılmış cümle (`a16s`) p50 20–28 ms, ama p99 75–162 ms (indeks belleğe sığmıyor: 100M'de aynı hücre p99 5–23 ms).
- **İşletim** (§2.4, §2.8): K9'un alanlarıyla boyut belge başına 201–207 bayt; bunun 71'i saklanan gövde, 37'si mesaj kimliği anahtarı, 23'ü gövdenin konumları, 14'ü kök alanı (normlar kapalı: açık olsa +2); zaman sırasıyla tam yeniden kurma tek yazarla 41.500 belge/sn
  (500M ≈ 3,4 sa; ürünün 700 mesaj/sn'lik beslemesinin ~60 katı). **Soğuk önbellek pahalıdır:** yeniden başlatılmış düğümde ilk
  sorgular aynı işin 10–500 katı sürer (`member-1000`/`kaar`: 9,6 sn'ye karşı ısınmış 20 ms), çünkü posting başına doc values okuması
  rastgele disk okumasıdır. Besleme altında (700 mesaj/sn, %2 düzenleme, %0,5 silme; saniyede 20 sorgu) p50 değişmiyor (14 → 16–17 ms), p99 43–46 ms'den 62–69 ms'ye çıkıyor; 10.000 mesaj/sn'lik yakalamada ve 320–360 MB'lık birleştirmeler sürerken p99 71–83 ms (iki koşu).
  Bu canlı sayılar yalnız beş kolay profilin (`member-100`, `member-1000`, `heavy-1000`, `quiet-1000`, `member-20000`) dokuz
  sorgusundandır; bütçeye en yakın hücreler (`thin-*`, `quiet-20000`, 100.000 kapsam, `a4`/`a16*`) besleme ve birleştirme altında
  ölçülmedi (§2.10).
- **Öneri** (§2.9): sorgu döngüsü ilk adımın yürüyüşüdür, çok maddeye genişletilmiş haliyle; iki biçim (P18 (f)'yi değiştiren
  öneri, lider) ve seçim kuralı (biçimi ve sabitleri ürünün ölçümüyle yeniden kurulur); konuşma
  numarası tek doc value olsun (posting başına maliyet yarıya iner); norm yok, `stem` alanı yalnız belge; düğüm açılışta doc
  values'u ısıtsın; VE sorgusu için bir iş sınırı gerekir (ürün kararı). Ölçüte kalanlar §2.10'dadır.

**§1 ile ilişki.** Bu bölümün hiçbir sayısı §1'deki bir sayıyla çelişmiyor; §1 değiştirilmedi. İki fark çelişki değildir: §1.8'in
"500M'de ~75 GB (154 B/belge)" tahmini ilk adımın şemasıyladır, bu adımın şeması (kök alanı, mesaj kimliği anahtarı, yoğun konuşma
numarası) 201 B/belge verir (§2.4); §1.7'nin ~0,2 µs/posting'i 30M'lik, belleğe sığan indekste ölçüldü, 500M'de (belleğe sığmayan)
posting başına süre 0,25–0,6 µs'dir. §1.8'in "500M'de `kaydetmis` (%0,1) ~500.000 posting, ~100 ms tahmini" ölçümle uyumlu
(%0,1'lik terim payı küçük kullanıcıda 500.000 posting, 108–320 ms).

### 2.2 Ortam ve koşullar

| Kalem | Değer |
|---|---|
| Makine | §1.3'teki makine: 16 çekirdek / 32 iş parçacığı masaüstü işlemci (iki çekirdek kümesi), 127 GB RAM, NVMe SSD. Ölçüm boyunca boş bellek çoğunlukla 20–30 GB, en düşük 7 GB (yük kaydı): 500M indeks (100,7 GB) belleğe sığmaz, 100M indeks (20,2 GB) kısmen sığar |
| İşlemci kümesi | Aracın her süreci 20–31 numaralı 12 mantıksal işlemciye bağlıdır (ikinci çekirdek kümesinin altı çekirdeği): sunucu GC'si başlamadan önce ortam değişkenleriyle aynı kümeye (12 yığın), süreç başladıktan hemen sonra süreç yakınlığıyla (`scripts/run-pinned.ps1`). Kalan 20 işlemci başka paketlerindir. Sorgu ölçümleri tek iş parçacıklıdır; kümenin geri kalanı GC'ye ve kurmada metin üretimine gider |
| Yük kaydı | `scripts/sample-load.ps1` 15 sn'de bir yazar: kümenin ve kümenin dışındaki işlemcilerin ortalama CPU'su, boş bellek, makinenin ne kadarının başka işlerin derleme/test süreçlerinde (dotnet, MSBuild, derleyici sunucusu, node, test sunucusu, SQL Server) ve geri kalan her şeyde olduğu. Süreç adı yazılmaz. Koşu başına özet `results/load.tsv`'dedir; her tablonun altında koşularının satırı anılır |
| Çalışma zamanı | .NET SDK 11.0.100, hedef net10.0, Release, sunucu GC (12 yığın), kademeli JIT açık; Lucene.NET 4.8.0-beta00018, `MMapDirectory`, varsayılan codec, bileşik dosya yok, RAM tamponu 512 MB |
| Yerler | İndeksler ve ham çıktılar kullanıcının geçici dizinindeki paket çalışma klasöründe (depo dışında, NVMe). Başlangıçta sürücüde 685 GB boş; en düşük boş alan ~460 GB (500M ve 100M indeksleri ve soğuk kopya birlikteyken; hesap) |

### 2.3 Yöntem

**Araç** (`server/tools/Yanki.SearchBench`, ürün değildir; ilk adımın aracının devamı). Komutlar: `build`, `query`, `live`
(bu adımda), `sample`, `clauses`. Her komut satırı §2.11'dedir. İlk adımın komutları bu sürümle aynı sayıyı vermez (şema, nüfus ve
sorgu döngüsü değişti); ilk adımın sayıları `8990a4b`'deki araçla yeniden üretilir.

**Derlem ve nüfus.** İlk adımın üreteci ve metni (§1.4) aynen; nüfus planın ölçeğinin üst ucuna çıkarıldı: 500.000 konuşma (375.000
DM, 112.500 grup, 12.500 kanal; 22 büyük kanal aynı), 50.000 gönderen. İki boy aynı nüfusla kuruldu: **500M** (hedef) ve **100M**
(büyüme yasası için ikinci boy; seçim kuralının uydurulduğu indeks). Mesaj zamanı akıştaki yerinden en çok ±1.000 sıra kayar
(§1.10'un karışık beslemesi; 500M'de ±126 sn); düzenleme ve silme kurmada değil canlı koşuda (§2.8) uygulandı, çünkü yeniden kurma
her mesajı güncel gövdesiyle bir kez ekler. Silinmiş mesaj ise yeniden kurmada hiç eklenmez, ama protokolde satırı ve `seq`'i
kalır: gerçek indekste görünür aralıkta `seq` boşlukları vardır. Kurulan indekslerde boşluk yoktur; konuşma biçiminin sayarak
durması buna dayanır ve etkisi ayrıca, benzetimle ölçüldü (§2.6, "Silinmiş mesajlar").

**Şema** (ilk adımdan farkı; K9'un alan seçenekleri §2.4'te ayrı ayrı ölçüldü):

| Alan | Nasıl | Neden |
|---|---|---|
| `body` | `StandardTokenizer` → Türkçe küçük harf → ASCII katlama; konumlarla, saklanan; norm yok | Tam (köksüz) eşleşme, öbek, parçacık. Sıralama zamandır, puan yoktur: norm gereksiz |
| `stem` | `StandardTokenizer` → kesme işareti eki silme → Türkçe küçük harf → Snowball Türkçe kök bulucu → ASCII katlama; yalnız belge (konum ve sıklık yok), saklanmaz, norm yok | K9'un "ekler çözülür"ü. Durak sözcük yok (yaygın sözcük aranabilir kalır: sorgu için en pahalı durum) |
| `conv` | Konuşma kimliği, terim | Konuşmayla ve süzgeçle sürülen biçimler |
| `key` | Mesaj kimliği (32 onaltılık), terim | Ürünün düzenleme ve silmede belgeyi bulduğu anahtar; boyuta dahil |
| doc values | `conv_hi`/`conv_lo` (kimliğin iki yarısı), `conv_n` (konuşmanın yoğun numarası), `seq`, `time` | Posting başına süzgeç, sıralama, eşitlik kırma (konuşma numarası, `seq`) |
| `id`, `sender` | Saklanan 16 bayt; gönderen terimi | İlk adımdaki gibi |

**Kurma.** İki çözümleyici zinciri işçi iş parçacıklarında çalışır ve belirteçleri kaydeder; tek yazar iş parçacığı belgeleri akış
sırasıyla ekler ve kayıtlı belirteçleri yeniden oynatır (`ReplayTokenStream`). Böylece segment içinde belge kimliği sırası ekleme
sırasıdır ve kök bulmanın maliyeti yazarı yavaşlatmaz. Düzen `feed-log`'dur (§1.4): akışın %99'u büyük flush'larla zaman sırasıyla,
son %1'i canlı besleme gibi her 2.000 belgede NRT yeniden açmayla; `LogByteSizeMergePolicy` (varsayılan ayarlar).

**Sorgu karışımı** (önceden yazılı; `QueryMix`, indeksten ve 300.000 gövdelik bir örneklemden belirlenimci seçilir; seçilen terimler
§2.11'deki dosyaların başında):

| Ad | Ne |
|---|---|
| `t10`, `t1`, `t01`, `t001`, `t0001` | Tek `body` terimi; df'i belge sayısının %10, %1, %0,1, %0,01, %0,001'ine en yakın olan (500M'de `daha` 48,8M; `https` 5,0M; `tablodan` 500k; `kaar` 52k; `paif` 5k) |
| `s10`, `s1`, `s01` | Çekimli bir sözcük, `stem` alanında (kökünün df'i katmana yakın ve kendi biçiminin en az 1,5 katı: `projeyi` → `proje` 27,6M; `listede` → `liste` 5,0M; `planladım` → `planladi` 500k) |
| `x10`, `x1` | `s10`/`s1`, K9 (a) sıralamasıyla: aynı UTC gününün sonuçları içinde tam (`body`) eşleşme önce |
| `a2`, `a2r`, `a4`, `a16w`, `a16s` | VE: iki yaygın; yaygın + %0,1'lik; iki yaygın + iki %1'lik; en sık 16 sözcük; üretilmiş bir gövdeden 16 farklı sözcük (yapıştırılmış cümle) |
| `p2`, `p2r`, `p3` | Tırnaklı öbek: en sık iki sözcüklük, daha seyrek iki sözcüklük, en sık üç sözcüklük (`"bir icin"`, `"ama icin"`, `"bir toplanti odasi"`) |
| `f1`, `f10` | Hatalı yazım (bir iç harf düşmüş: `htps`, `dha`); ilk sorgu 10'dan az sonuç bulunca ikinci sorgu terimin yazım toleranslı genişlemeleriyle (Lucene `FuzzyQuery` yeniden yazımı: en çok 2 düzenleme, ilk harf sabit, en çok 50 terim); süre ikisi birlikte |
| `g2`, `g5`, `g2r`, `gx2` | İmleçle sonraki sayfa: `t10`'un 2. ve 5. sayfası, `t1`'in 2. sayfası, `x10`'un 2. sayfası. İmleç önceki sayfanın son anahtarıdır (zaman, konuşma numarası, `seq`); yalnız son sayfa ölçülür |

**Erişim profilleri** (ilk adımın tanımları, büyük nüfusta; `sparse-*` P18 (f)'den sonra `quiet-1000`'in aynısıdır, çünkü `api`
düğümü görünür mesajı olmayan kapsamları isteğe koymaz: ölçülmedi). Yeni: **`thin-20000`, `thin-100000`**: üye sayısıyla ağırlıklı
20.000 / 100.000 konuşma, her birinde son 1–3 mesaj görünür (geçmişsiz katılım). P18 (f)'den sonraki seyrek köşe budur: her kapsam
istektedir, görünür toplam kapsam başına birkaç mesajdır.

| Profil | Kapsam | Görünür (500M) | Pay |
|---|---|---|---|
| `member-100` | 100 | 140.609 | %0,028 |
| `member-1000` | 1.000 | 1.327.838 | %0,27 |
| `heavy-1000` | 1.000 (22 büyük kanal dahil) | 1.755.993 | %0,35 |
| `quiet-1000` | 1.000 (en sessiz) | 3.215 | %0,0006 |
| `member-20000` | 19.999 | 23.379.859 | %4,7 |
| `member-100000` | 99.984 | 108.674.591 | %21,7 |
| `quiet-20000` | 20.000 | 274.011 | %0,055 |
| `quiet-100000` | 100.000 | 4.578.950 | %0,92 |
| `thin-20000` | 20.000 | 40.042 | %0,008 |
| `thin-100000` | 100.000 | 199.399 | %0,040 |

**Biçimler** (hepsi kesin; görünürlük bound ≤ `seq` ≤ last; sonuç K9 (a) sırasıyla ilk 50):

| Biçim | Ne yapar |
|---|---|
| `ref` | Başvuru: en seyrek maddenin postingleri bütün segmentlerde, duruş ve atlama yok. Her hücrede önce koşar (bir kez); öteki biçimlerin sonucu ona eşit olmalıdır |
| `dv` | Terimle sürülen (P18 (f) birinci biçim): ilk adımın `dv`'si, çok maddeye genişletilmiş. Öncü en seyrek maddedir (segment başına); öteki maddeler en seyrekten başlayarak sıçramalı denetlenir; öbekte konumlar, K9 (a)'da günün sınırı ve tam eşleşme bayrağı, imleçte imleçten yeni bloklar okunmadan atlanır (segment başına blokların "sondan en küçük zamanı") |
| `dvn` | `dv`, ama konuşma tek bir yoğun numarayla (bir doc value) ve tamsayı anahtarlı haritayla denetlenir; kimlik → numara eşlemesi sorgunun içinde |
| `bitset` | Süzgeçle sürülen (ikinci biçim): ilk adımdaki gibi |
| `conv` | Konuşmalarla sürülen (üçüncü biçim, yeni): segmentler yeniden eskiye; her segmentte her etkin kapsamın konuşma terimi aranır, görünür belgeleri toplanır (segmentte 256'dan çok belgesi olan konuşma sondan geriye pencerelerle okunur); bir kapsam last − bound + 1 görünür belge verdiğinde biter (her `seq`'in en çok bir canlı belgesi vardır; sayının tamamlanması aralıktaki her `seq`'in canlı belgesi olmasını, yani silinmiş mesaj olmamasını gerektirir: §2.6); toplanan belgeler sıralanıp maddelerle denetlenir. Duruş: k sonuç doluysa ve segmentin en büyük zamanı k'ıncıyı geçemiyorsa |

**Koşu.** Tek iş parçacığı, kapalı döngü; hücre başına bir ısınma koşusu, sonra en az 10, en çok 100 ölçüm ya da 1 sn; ilk koşusu
0,3 sn'yi aşan hücre 3 kez, 2 sn'yi aşan 1 kez ölçülür. Süre bütün sorgudur (haritaların, süzgecin, sıralı terim listesinin kurulması
dahil; ağ, SQL ve parçacık hariç). Her hücre kesin iş sayaçlarını yazar: ziyaret edilen segment, geriye pencere, terim arama
(`seeks`), okunan posting (konuşma biçiminde okunan görünür belge), kabul edilen belge. Her boy iki geçişte ölçüldü (a, b; ayrı
süreçler, farklı saatler; b başvuruyu yeniden koşmaz, analiz a'nınkiyle karşılaştırır). Tablolarda iki geçişin **kötüsü** vardır.
Hücre başına en çok 100 ölçüm alındığı için **p99, n < 100 olan her hücrede n ölçümün en yavaşıdır** (500M'de hücre başına ölçüm
ortancası 33; 152 hücrede 10'dan az, 101'inde 3, 34'ünde 1): p99 bir dağılım kuyruğu değil, birkaç koşunun en kötüsüdür.

**Doğruluk.** Bütün geçişlerde 4.640 satır (480'i başvuru; 2 boy × 10 profil × 24 sorgu × 4 biçim × 2 geçiş ve soğuk geçişler): her
kesin biçimin sonuç parmak izi aynı hücrenin başvurusununkine eşit, `MISMATCH` 0; soğuk kopyadaki 320 satır ve silinmiş mesaj
benzetimli geçişlerin satırları kopyalandıkları 500M indeksin başvurusuyla karşılaştırıldı ve aynı (`check` satır sayısını
indeks başına yazar); iki geçiş arasında iş sayacı farklı hücre 0 (`scripts/analyze.py check`). Bu denetim erken durmanın ve
süzgeç biçimlerinin duruşsuz yürüyüşle aynı sonucu verdiğini gösterir; öbek, kök, tam eşleşme önce ve imleç anlamı başvuruyla
ortaktır ve onunla denetlenmiş sayılmaz.

**Hangi farklar karar verir.** Aynı hücrenin iki geçişi arasında yavaşın hızlıya oranı (`scripts/analyze.py spread <indeks>`;
her biçim, 960 hücre): 100M'de p50 oranı ortanca 1,16, hücrelerin %80'inde ≤ 1,35, %90'ında ≤ 1,55; p99 oranı 1,16 / 1,45 / 1,78.
**500M'de daha geniş:** p50 oranı 1,19 / 1,46 / 1,68, p99 oranı 1,19 / 1,55 / 2,01 (indeks belleğe sığmaz; başka paketler
çalışırken boş bellek 7 GB'a indi ve işlemci kümesi sayfa önbelleğini ayırmaz). Bu yüzden iki biçim arasında 1,5 kattan küçük p50
farkı **karar değildir** (kayıtta "kararsız"); 500M'de 1,5–1,7 kat da sınırdadır. **Bütçe için:** iki geçişinin biri 60 ms'nin
altında, öteki üstünde olan hücre bütçeye göre **kararsızdır** (500M'de 46 hücre, 100M'de 33; `spread` listeler); tablolarda bu
hücreler `?` ile işaretlidir. İş sayaçları kesindir.

### 2.4 Kurma, boyut ve yeniden kurma

| İndeks | Komut | Süre | Hız | Boyut | Segment | Yük (`results/load.tsv`) |
|---|---|---|---|---|---|---|
| `f500m` | `build --layout feed-log --docs 500000000 --jitter 1000 --ram-mb 512` | 12.192 sn (3 sa 23 dk): derlem 13 sn, gövde 11.927 sn, kuyruk 251 sn | gövde 41.500 belge/sn (ilk 100M'de 46.000, sonda 41.600: birleştirmeler büyüdükçe); kuyruk (NRT, her 2.000 belgede) 19.900 belge/sn | 100,70 GB (201,4 B/belge) | 26: 16 × ~30,5M (her biri ~45 gün, hepsi zaman sırasında, ±126 sn kayıkla), 2 × 3,05M, 681k, 2 × 2M, 5 × 200k | `build-500m`: kümenin ortanca CPU'su %39 (yazar iş parçacığı ve birleştirmeler), dışındakilerin ortancası %10 (en çok %100), boş bellek en az 15 GB |
| `f100m` | aynı, `--docs 100000000` | 2.532 sn: gövde 2.482 sn, kuyruk 45 sn | gövde 39.900 belge/sn | 20,18 GB (201,8 B/belge) | 11 | `build-100m`: kümenin ortancası %44, dışındakilerin %11 |

Kurmalar birer kez yapıldı (500M'yi ikinci kez kurmak 3,4 saat daha ister): hızları tanıdır; üç boyun gövde hızı (500M 41.500,
100M 39.900, 10M 38.800 belge/sn) birbirini tutuyor. Boyutlar girdiye bağlıdır (aynı tohum, aynı sıra); birleştirme zamanlaması segment yapısını biraz oynatabilir.

Okunuşu: (a) **yazar tek iş parçacığıdır ve darboğaz odur**: kurma boyunca küme ortalama %39 doluydu (12 işlemciden ~5'i); metin
üretimi ve iki çözümleyici zinciri işçi iş parçacıklarında yazarın gerisinde kalmadı. Kök bulucu yazarın yükü değildir (§2.3).
(b) `LogByteSizeMergePolicy`'nin varsayılan 2 GB sınırı birleştirmeye **girecek** segmentin boyudur: on ~600 MB'lık segment ~6 GB'lık
bir segmente birleşir ve orada kalır; 500M 26 segment verdi (ilk adımın 30M'lik indeksinde 24 vardı). (c) **Zaman sırasıyla tam
yeniden kurma** bu yazarla 500M için 3,4 saattir, belge sayısıyla doğrusal (100M: 42 dk); SQL'i zaman sırasıyla okumanın maliyeti
buna eklenir ve ölçülmedi (§2.10). Yazar iş parçacığını çoğaltmanın sıra bozmayan bir yolu, zamanı P parçaya bölüp parçaları ayrı
yazarlarla ayrı dizinlere kurmak ve sonra `AddIndexes` ile sırayla eklemektir (her segment yine zaman sırasındadır); ölçülmedi.

**Dosya türüne göre boyut (500M, belge başına bayt):** saklanan alanlar (`fdt`: gövde + 16 B kimlik) 89,1; postingler (`doc`)
36,1; terim sözlüğü (`tim`) 35,7; doc values (`dvd`) 22,9; konumlar (`pos`) 17,3; terim indeksi (`tip`) 0,3; saklanan alan indeksi
(`fdx`) 0,03. 100M'de aynı oranlar (201,8 B/belge). Terim sözlüğünün büyüklüğü mesaj kimliği anahtarındandır: her belge bir benzersiz
32 karakterlik terim ekler (§2.4'ün alan seçenekleri tablosu).

**K9'un alan seçenekleri** (10M, aynı nüfus ve kayma, her biri ayrı kurma; belge başına bayt ve kurma hızı; `results/size-*.build.json`):

| Kurma (`--fields`) | Ne değişir | B/belge | Varsayılana göre | Değişen dosyalar (B/belge) | Gövde kurma hızı (tek koşu) |
|---|---|---|---|---|---|
| `default` | Bu adımın şeması (§2.3) | 206,7 | – | `fdt` 89,1, `doc` 36,0, `tim` 41,1, `dvd` 22,9, `pos` 17,3 | 38.800 belge/sn |
| `no-stem` | Kök alanı yok | 193,0 | −13,7 | `doc` 23,7, `tim` 39,7 | 48.900 belge/sn |
| `stem-positions` | Kök alanı konumlarla (kök üzerinde öbek) | 229,0 | +22,3 | `doc` 40,8, `pos` 34,5 | 42.200 belge/sn |
| `no-store` | Gövde saklanmaz (parçacık indeksten gelemez) | 135,7 | −71,0 | `fdt` 18,2 | 43.900 belge/sn |
| `no-positions` | Gövdede konum yok (öbek olamaz) | 183,9 | −22,8 | `doc` 31,4, `pos` 0, `tim` 40,1 | 44.200 belge/sn |
| `norms` | Normlar açık (Lucene'in varsayılanı) | 208,7 | +2,0 | `nvd` 2,0 | 42.300 belge/sn |
| `no-key` | Mesaj kimliği anahtarı yok | 169,8 | −36,9 | `tim` 4,3 | 55.900 belge/sn |

`default` ve `no-key` düzeltme turunda iki kez daha, art arda çiftler halinde kuruldu (05:43 ve 06:11 UTC;
`results/size-*-repeat-*.build.json`, yük `results/load-fix.tsv`): boyutlar bayt bayt aynı; gövde hızı `default` 42.400 ve
49.500, `no-key` 59.500 ve 65.000 belge/sn. Üç çiftte anahtarsız kurma 1,32 / 1,40 / 1,44 kat hızlı (anahtar kurma hızının
%24–31'i); aynı kurmanın tekrarları arasında fark 1,28 kata kadar, yani etki yayılımın biraz üstündedir ve her çiftte aynı yöndedir.
Öteki alan seçeneklerinin hızları tek koşudur ve bu yayılımın içinde kalır: karar değildir.

### 2.5 Tek terim: erken durma 500M'de ve duramayan sorgular

Terimle sürülen biçim (`dv`), iki geçişin kötüsü: 500M'de p50 / p99 ms, parantez içinde okunan posting **100M → 500M** (kesin;
nüfus ve pay iki boyda aynı). Terimler: `t10` `daha` (df 500M'de 48,8M), `t1` `https` (5,0M), `t01` `tablodan` (500k; 100M'de
`profilde`), `t001` `kaar` (52k), `t0001` `paif` (5k).

| Profil | `t10` | `t1` | `t01` | `t001` | `t0001` |
|---|---|---|---|---|---|
| `member-100` | 43,6 / 80,3 (199.306 → 199.831) | 96,0 / 101 (160.521 → 193.263) | 108 / 114 (100.008 → 179.204) | 37,7 / 44,5 (10.402 → 52.320) | 5,8 / 6,9 (1.000 → 5.001) |
| `member-1000` | 4,3 / 5,2 (25.611 → 19.588) | 14,2 / 18,3 (20.477 → 30.064) | 6,5 / 9,2 (23.537 → 19.403) | 9,8 / 14,8 (10.402 → 20.430) | 1,7 / 6,1 (1.000 → 5.001) |
| `heavy-1000` | 4,9 / 7,4 (19.500 → 19.588) | 8,6 / 10,2 (10.646 → 15.183) | 11,5 / 15,2 (12.136 → 19.403) | 10,4 / 13,6 (10.402 → 13.978) | 5,9 / 6,9 (1.000 → 5.001) |
| `quiet-1000` | 1764 / 1782 (4.169.628 → 7.846.261) | 2569 / 2569 (999.874 → 4.999.068) | 294 / 321 (100.008 → 499.605) | 39,9 / 44,3 (10.402 → 52.320) | 6,8 / 7,3 (1.000 → 5.001) |
| `member-20000` | 0,7 / 17,1 (1.209 → 1.189) | 1,1 / 1,6 (1.967 → 1.992) | 1,4 / 17,4 (1.002 → 2.995) | 0,9 / 1,3 (4.083 → 1.196) | 0,9 / 9,4 (1.000 → 1.021) |
| `member-100000` | 2,5 / 16,7 (417 → 412) | 3,7 / 16,6 (1.967 → 1.992) | 3,5 / 14,8 (203 → 402) | 2,5 / 13,0 (279 → 328) | 3,3 / 17,4 (376 → 438) |
| `quiet-20000` | 33,5 / 35,3 (79.503 → 123.267) | 47,7 / 52,4 (84.425 → 86.740) | 62,3 / 66,9 (69.369 → 76.528) | 52,7 / 64,2 (10.402 → 52.320) | 3,2 / 41,8 (1.000 → 5.001) |
| `quiet-100000` | 4,2 / 17,4 (6.008 → 5.980) | 5,4 / 23,9 (5.949 → 5.906) | 4,4 / 10,9 (5.324 → 4.989) | 5,3 / 9,9 (7.300 → 4.388) | 9,3 / 16,3 (1.000 → 5.001) |
| `thin-20000` | 0,8 / 1,0 (1.209 → 2.799) | 0,9 / 1,0 (1.967 → 1.992) | 323 / 325 (100.008 → 499.605) | 42,6 / 47,7 (10.402 → 52.320) | 1,8 / 11,9 (1.000 → 5.001) |
| `thin-100000` | 2,8 / 20,0 (417 → 412) | 3,4 / 16,5 (1.967 → 1.992) | 4,9 / 25,3 (411 → 794) | 56,8 / 69,9 (10.402 → 52.320) | 9,7 / 27,1 (1.000 → 5.001) |

Koşular: `q-500m-a`, `q-500m-b`, `q-100m-a`, `q-100m-b` (`results/load.tsv`: kümenin dışındaki işlemcilerin ortanca CPU'su %8–9,
en çok %67–94; boş bellek en az 7 GB).

Okunuşu:
- **Erken duran hücrelerde posting sayısı boyla değişmiyor** (`member-1000`, `heavy-1000`, `member-20000`, `member-100000`,
  `quiet-100000` ve yaygın terimde her profil): k / pay. Süre de çoğunlukla değişmiyor (`member-1000`/`daha` 100M'de 5,7, 500M'de
  4,3 ms). İlk adımın "belge sayısından bağımsız" çıkarımı 100M → 500M'de doğrulandı; nüfus 500.000 konuşmaya çıkınca pay küçüldü
  ve posting sayısı onunla büyüdü (`member-1000`: 30M'de %0,85 pay, 5.949 posting; burada %0,27 pay, ~20.000 posting).
- **Duramayan hücreler df'le büyür**: k'dan az eşleşen sorgu terimin bütün postinglerini okur (`t001`, `t0001` her profilde;
  `t01` payı küçük profillerde): 100M → 500M ×5. 500M'de terimle sürülen biçimin bu yüzden aştığı hücreler: `quiet-1000` (pay
  %0,0006: yaygın terimde bile 7,8M posting, 1,8 sn), `member-100` (`t1`/`t01` ~100 ms), `quiet-20000` (`t01`/`t001` 52–62 ms),
  `thin-20000`/`t01` (323 ms). Hepsinde konuşmalarla sürülen biçim ya da yoğun numara (`dvn`) bütçeye getiriyor (aşağıda ve §2.6),
  `thin-20000`/`t01` ve `thin-100000`/`t001` dışında.
- **Kullanıcının görmediği terim** (eşleşme 0): kullanıcının hiç sonucu olmayan sorgu terimin bütün postinglerini okur; maliyeti
  df'tir. Ölçülen hücrelerde `quiet-1000`'in `t001`'i ve `t0001`'i (0 sonuç) 40 ve 6,8 ms, `t1`'i (30 sonuç) 2,6 sn: görünmez
  terimin maliyeti onun df'iyle sınırlıdır, yaygın terimde terimle sürülen biçim kabul edilemez, konuşmalarla sürülen biçim görünür mesaj
  sayısıyla sınırlıdır (`quiet-1000`: 3.216 belge, 25–28 ms).
- **Posting başına süre** 500M'de 0,2–0,6 µs (`dv`; 30M'de ~0,2 µs, §1.7): indeks belleğe sığmadığı için doc values okumaları
  sayfa hatası yapabiliyor. Yoğun konuşma numarası (`dvn`, tek doc value) posting başına süreyi yaklaşık yarıya indiriyor (`quiet-1000`
  /`daha`: 1.764'e karşı 860 ms, aynı 7,8M posting); ama kapsam sayısı büyükken kimlik → numara eşlemesi sorgu başına 3–15 ms ekliyor
  (§2.6) ve kazanç kayboluyor. İki biçimin farkı 500M'de 240 hücrenin 94'ünde `dvn` lehine, 72'sinde `dv` lehine 1,5 katı aşıyor (100M: 92 ve 82).

### 2.6 Süzgeç biçimleri, seçim kuralı ve seyrek köşe

**Her hücrenin en hızlı biçimi** (500M, iki geçişin kötüsü; `d` = `dv`, `n` = `dvn`, `b` = `bitset`, `c` = `conv`; p50 / p99 ms;
kalın: en hızlı biçimin p99'u iki geçişte de 60 ms'nin üstünde; `?`: iki geçişinin biri 60 ms'nin altında, öteki üstünde, yani
bütçeye göre kararsız (§2.3); p99, n < 100 ölçümün en yavaşıdır):

| Sorgu | `member-100` | `member-1000` | `heavy-1000` | `quiet-1000` | `member-20000` | `member-100000` | `quiet-20000` | `quiet-100000` | `thin-20000` | `thin-100000` |
|---|---|---|---|---|---|---|---|---|---|---|
| `t10` | c 1,2 / 1,7 | c 1,2 / 1,4 | c 1,2 / 1,6 | c 13,3 / 16,4 | d 0,7 / 17,1 | d 2,5 / 16,7 | n 19,0 / 21,2 | d 4,2 / 17,4 | d 0,8 / 1,0 | d 2,8 / 20,0 |
| `t1` | b 5,3 / 10,5 | n 3,5 / 7,8 | n 3,8 / 5,6 | c 27,7 / 30,1 | d 1,1 / 1,6 | d 3,7 / 16,6 | n 26,1 / 37,5 | d 5,4 / 23,9 | d 0,9 / 1,0 | d 3,4 / 16,5 |
| `t01` | b 17,0 / 21,6 | n 2,6 / 4,9 | n 6,6 / 7,6 | c 27,1 / 30,3 | d 1,4 / 17,4 | d 3,5 / 14,8 | n 40,1 / 47,2 | d 4,4 / 10,9 | c 79,7 / 91,1 ? | d 4,9 / 25,3 |
| `t001` | n 19,5 / 24,0 | n 2,8 / 4,8 | n 2,2 / 5,2 | n 21,3 / 24,3 | d 0,9 / 1,3 | d 2,5 / 13,0 | n 31,5 / 46,1 | d 5,3 / 9,9 | n 25,9 / 31,1 | n 45,0 / 68,2 ? |
| `t0001` | n 2,5 / 4,0 | n 0,9 / 1,2 | n 1,5 / 4,5 | n 4,0 / 5,3 | d 0,9 / 9,4 | d 3,3 / 17,4 | d 3,2 / 41,8 | d 9,3 / 16,3 | n 1,6 / 4,1 | d 9,7 / 27,1 |
| `s10` | c 1,0 / 1,2 | n 1,5 / 1,6 | c 2,2 / 3,2 | c 15,5 / 29,1 | d 0,8 / 1,1 | d 2,5 / 19,2 | n 18,9 / 23,9 | d 4,1 / 19,8 | d 0,8 / 1,1 | d 2,6 / 16,4 |
| `x10` | c 1,6 / 1,9 | n 3,7 / 4,8 | n 4,8 / 5,3 | c 15,7 / 16,8 | d 3,8 / 11,9 | d 4,3 / 18,5 | n 19,6 / 21,6 | d 13,4 / 34,5 | n 2,6 / 10,9 | d 3,8 / 13,8 |
| `s1` | b 5,7 / 7,4 | n 5,0 / 8,0 | n 3,3 / 4,4 | c 28,8 / 30,7 | d 0,9 / 14,5 | d 3,7 / 22,8 | n 23,6 / 27,3 | d 5,0 / 15,9 | d 0,9 / 7,7 | d 2,9 / 19,6 |
| `x1` | b 5,3 / 56,6 | c 6,8 / 8,5 | n 3,1 / 5,6 | c 27,4 / 33,1 | d 3,4 / 4,7 | d 5,9 / 22,5 | n 24,8 / 29,1 | d 5,9 / 12,2 | n 1,7 / 7,9 | d 3,0 / 14,3 |
| `s01` | b 11,8 / 16,2 | n 2,8 / 6,4 | n 6,1 / 6,8 | c 26,3 / 39,0 | d 1,4 / 16,4 | d 2,2 / 15,0 | n 42,9 / 51,0 | d 7,4 / 18,5 | **c 84,3 / 97,4** | d 3,2 / 17,0 |
| `a2` | c 1,4 / 2,3 | c 0,9 / 1,3 | c 1,1 / 1,2 | c 13,8 / 21,0 | d 1,1 / 1,3 | d 2,5 / 19,5 | n 27,6 / 36,6 | d 4,7 / 14,5 | d 1,1 / 11,4 | d 2,4 / 17,3 |
| `a2r` | c 37,7 / 42,2 | n 17,2 / 44,8 | n 18,1 / 22,6 | c 26,2 / 34,3 | n 2,5 / 4,6 | d 2,5 / 20,5 | **n 102 / 105** | d 12,4 / 35,0 | **c 79,2 / 87,8** | d 4,0 / 15,4 |
| `a4` | c 58,3 / 139 ? | **d 140 / 160** | **d 154 / 230** | c 27,9 / 30,6 | **n 157 / 174** | **d 153 / 175** | **n 156 / 171** | **d 168 / 181** | **c 84,1 / 93,7** | **d 145 / 174** |
| `a16w` | **c 102 / 105** | **c 482 / 491** | **c 590 / 595** | c 30,4 / 35,5 | **d 786 / 815** | **d 897 / 910** | **c 464 / 482** | **n 951 / 966** | **c 85,4 / 103** | **c 471 / 495** |
| `a16s` | **n 20,3 / 91,8** | **d 24,2 / 147** | **d 23,7 / 162** | **n 22,6 / 104** | **d 23,4 / 121** | **d 26,8 / 87,3** | **d 23,0 / 85,0** | **d 26,8 / 75,6** | d 22,3 / 81,4 ? | d 28,5 / 80,9 ? |
| `p2` | c 2,5 / 3,3 | c 3,4 / 5,1 | c 3,0 / 3,6 | c 21,1 / 21,8 | n 1,6 / 13,0 | d 3,0 / 17,2 | c 38,2 / 86,1 ? | d 12,1 / 24,4 | d 3,3 / 11,3 | d 3,7 / 13,2 |
| `p2r` | c 23,9 / 32,1 | c 15,8 / 16,9 | c 16,6 / 18,9 | c 34,0 / 37,4 | n 6,4 / 10,1 | d 6,2 / 19,5 | **c 112 / 124** | d 40,6 / 46,4 | n 8,7 / 10,1 | d 5,8 / 15,1 |
| `p3` | c 19,6 / 21,4 | c 21,6 / 26,6 | c 23,8 / 26,1 | c 26,0 / 44,9 | d 5,5 / 7,3 | d 7,0 / 27,3 | **c 100 / 109** | d 34,6 / 50,2 | n 32,8 / 48,1 | d 7,8 / 15,3 |
| `f1` | b 4,4 / 6,0 | n 8,6 / 9,4 | n 3,4 / 6,5 | c 27,9 / 33,4 | d 1,6 / 16,3 | d 8,0 / 29,8 | n 31,9 / 57,4 | d 8,7 / 27,4 | d 1,7 / 10,1 | d 7,3 / 25,4 |
| `f10` | c 1,0 / 1,2 | c 2,2 / 2,7 | c 1,9 / 2,5 | c 13,0 / 21,5 | d 1,6 / 22,8 | d 6,5 / 24,9 | n 20,5 / 22,9 | d 7,7 / 26,4 | d 1,6 / 12,4 | d 5,8 / 25,3 |
| `g2` | b 1,0 / 1,5 | c 1,9 / 2,4 | c 2,4 / 3,3 | c 5,0 / 5,4 | d 0,9 / 1,7 | d 5,5 / 23,5 | c 14,7 / 28,1 | d 4,3 / 16,1 | d 1,2 / 1,7 | d 2,0 / 22,7 |
| `g5` | c 0,5 / 0,7 | c 2,3 / 2,7 | c 0,9 / 1,2 | c 5,8 / 6,6 | d 0,7 / 7,6 | d 3,1 / 18,3 | c 13,5 / 52,5 | d 7,0 / 12,7 | d 1,2 / 11,6 | d 2,3 / 16,2 |
| `g2r` | b 1,2 / 1,6 | n 2,0 / 3,9 | n 1,4 / 1,6 | c 1,2 / 1,3 | n 1,1 / 6,9 | d 2,7 / 23,4 | n 34,0 / 44,3 | d 5,2 / 14,3 | d 1,5 / 9,3 | d 2,7 / 14,2 |
| `gx2` | c 0,9 / 1,0 | n 4,0 / 4,7 | n 3,1 / 3,4 | c 8,3 / 9,4 | n 4,7 / 11,5 | d 4,5 / 18,8 | n 16,6 / 28,4 | d 12,9 / 29,6 | n 9,0 / 17,5 | d 4,0 / 16,1 |

100M'nin aynı tablosu `scripts/analyze.py matrix f100m` ile üretilir (en hızlı biçimin p99'u iki geçişte de 60 ms'nin üstünde olan
hücre 10: `a16w`'nin sekizi, `quiet-20000`'in `p2r` ve `p3`'ü; iki geçişi 60 ms'nin iki yanında, kararsız 3: `quiet-20000`'in `g2`
ve `p2`'si, `thin-20000`/`a2r`; `a4` 100M'de bütçede).

**Biçimler yan yana** (500M; p50 / p99 ms; parantez içinde okunan posting ya da görünür belge; terim arama sayısı):

| Profil | Sorgu | `dv` | `dvn` | `bitset` | `conv` |
|---|---|---|---|---|---|
| `member-100` | `t10` | 43,6 / 80,3 (199.831; 44) | 21,8 / 26,2 (199.831; 44) | 1,6 / 2,2 (696; 44) | 1,2 / 1,7 (887; 612) |
| `member-100` | `t01` | 108 / 114 (179.204; 102) | 62,2 / 65,3 (179.204; 102) | 17,0 / 21,6 (40.633; 102) | 17,4 / 19,7 (55.866; 1.623) |
| `member-100` | `t001` | 37,7 / 44,5 (52.320; 52) | 19,5 / 24,0 (52.320; 52) | 38,6 / 44,5 (38.613; 52) | 39,0 / 45,2 (140.856; 2.591) |
| `member-1000` | `t10` | 4,3 / 5,2 (19.588; 7) | 2,1 / 2,5 (19.588; 7) | 1,7 / 2,2 (595; 7) | 1,2 / 1,4 (538; 1.002) |
| `member-1000` | `t01` | 6,5 / 9,2 (19.403; 31) | 2,6 / 4,9 (19.403; 31) | 16,4 / 24,8 (14.302; 31) | 35,0 / 39,7 (114.784; 11.018) |
| `member-1000` | `t001` | 9,8 / 14,8 (20.430; 32) | 2,8 / 4,8 (20.430; 32) | 30,9 / 37,6 (19.698; 32) | 130 / 155 (527.580; 15.977) |
| `quiet-1000` | `t10` | 1764 / 1782 (7.846.261; 125) | 860 / 878 (7.846.261; 125) | 14,3 / 18,4 (654; 101) | 13,3 / 16,4 (696; 12.960) |
| `quiet-1000` | `t01` | 294 / 321 (499.605; 244) | 170 / 181 (499.605; 244) | 39,9 / 187 (3.433; 240) | 27,1 / 30,3 (3.216; 21.784) |
| `quiet-1000` | `t001` | 39,9 / 44,3 (52.320; 52) | 21,3 / 24,3 (52.320; 52) | 38,1 / 141 (3.075; 48) | 26,3 / 29,1 (3.216; 21.784) |
| `quiet-20000` | `t10` | 33,5 / 35,3 (123.267; 42) | 19,0 / 21,2 (123.267; 42) | 71,5 / 83,7 (748; 42) | 44,7 / 49,4 (1.660; 120.012) |
| `quiet-20000` | `t01` | 62,3 / 66,9 (76.528; 58) | 40,1 / 47,2 (76.528; 58) | 132 / 178 (27.345; 58) | 161 / 184 (57.066; 259.820) |
| `quiet-20000` | `t001` | 52,7 / 64,2 (52.320; 52) | 31,5 / 46,1 (52.320; 52) | 317 / 382 (44.103; 52) | 336 / 356 (274.176; 495.968) |
| `thin-20000` | `t10` | 0,8 / 1,0 (2.799; 4) | 0,9 / 4,8 (2.799; 4) | 33,8 / 48,4 (1.096; 4) | 13,2 / 16,1 (9.802; 20.002) |
| `thin-20000` | `t01` | 323 / 325 (499.605; 244) | 192 / 197 (499.605; 244) | 1057 / 1115 (490.869; 244) | 79,7 / 91,1 (63.788; 123.469) |
| `thin-20000` | `t001` | 42,6 / 47,7 (52.320; 52) | 25,9 / 31,1 (52.320; 52) | 942 / 1037 (52.226; 52) | 74,7 / 91,7 (63.788; 123.469) |
| `thin-100000` | `t10` | 2,8 / 20,0 (412; 2) | 13,2 / 22,1 (412; 2) | 224 / 262 (344; 2) | 86,9 / 164 (44.582; 100.002) |
| `thin-100000` | `t01` | 4,9 / 25,3 (794; 8) | 17,4 / 29,1 (794; 8) | 377 / 391 (794; 8) | 197 / 206 (92.904; 343.005) |
| `thin-100000` | `t001` | 56,8 / 69,9 (52.320; 52) | 45,0 / 68,2 (52.320; 52) | 4402 / 4402 (52.307; 52) | 339 / 365 (318.247; 627.197) |
| `member-100000` | `t10` | 2,5 / 16,7 (412; 2) | 7,9 / 18,8 (412; 2) | 245 / 288 (345; 2) | 85,9 / 95,8 (45.382; 99.986) |
| `member-100000` | `t01` | 3,5 / 14,8 (402; 4) | 15,2 / 30,1 (402; 4) | 282 / 297 (402; 4) | 123 / 126 (90.184; 199.968) |
| `member-100000` | `t001` | 2,5 / 13,0 (328; 12) | 10,0 / 34,8 (328; 12) | 433 / 443 (328; 12) | 424 / 434 (678.216; 599.875) |

Okunuşu:
- **Terimle sürülen biçim** (`dv`/`dvn`), payın büyük olduğu ya da sonuçların yakın zamanda olduğu her yerde en ucuzudur; maliyeti
  ~min(df, k / pay) posting × 0,25 µs + kapsam başına ~0,03 µs (harita).
- **Konuşmalarla sürülen biçim** (`conv`) payın küçük olduğu yerde (`member-100`, `quiet-1000`, yaygın terimde) ve görünür toplamın
  df'ten küçük olduğu yerde kazanır; maliyeti terim araması başına ~0,4 µs + okunan görünür belge başına ~0,2 µs'dir. Terim araması
  sayısı kapsam × ziyaret edilen segmenttir: görünür mesajı eskiye yayılmış sessiz konuşmalar her segmentte aranır (`quiet-20000`:
  20.000 kapsam, 120.000–500.000 arama), son mesajları yeni olanlar bir iki segmentte biter (`thin-20000`/`daha`: 20.002 arama).
- **Süzgeçle sürülen biçim** (`bitset`) 500M'de 240 hücrenin 8'inde en hızlı: yedisinde ikinci biçimden 1,5 kattan az farkla
  (kararsız), birinde 1,6 kat (`member-100`/`s01`, 10,0'a karşı 14,6 ms; iki geçişin kötüsü). 100M'de 9 hücrede, birinde 5 kat
  (`member-100`/`g5`, 1,4'e karşı 7,1 ms). Hepsi `member-100` ve `member-1000`'de ve hepsinde öteki biçimler de 15 ms'nin altında.
  Kapsam sayısı büyüyünce 0,2–4,4 sn. Her segmentte her kapsamı arar ve konuşmanın **bütün** belgeleri için bit kurar (görünür
  olmayanlar dahil). P18 (f)'nin üçüncü biçimi (konuşmalarla sürülen) onu ölçülen her durumda karşılıyor: bu kayıt onu
  **önermiyor**. P18 (f) üç biçim der; ikiye inmek P18 (f)'yi değiştiren bir öneridir ve liderin kararıdır (§2.9 madde 2).
- **Seyrek köşe.** `thin-20000`: 20.000 kapsam, 40.042 görünür mesaj (%0,008). Yaygın terimde terimle sürülen biçim 0,8 ms (görünür
  mesajlar her konuşmanın en yenileri, yani indeksin en yeni ucunda); `t01`'de (500k posting, 244 eşleşme) terim biçimi 192–323 ms,
  konuşma biçimi 80 / 91 ms (geçişleri 59 ve 91 ms: kararsız): 500M'de en iyi biçimle bütçeyi aşan tek terimli üç hücreden biri
  (öteki ikisi `thin-20000`/`s01` ve aşağıdaki `thin-100000`/`t001`). Konuşma biçiminin buradaki sayıları silinmiş mesajı olmayan
  indekstendir (aşağıda "Silinmiş mesajlar"). `thin-100000`: yaygın terimde 2,8 ms; `t001`'de
  (52k posting) `dvn` 45 / 68 ms, konuşma biçimi 339 ms (100.000 kapsam × birkaç segment arama). `quiet-20000`/`quiet-100000`
  bütün tek terimlerde p50 ≤ 45 ms.
- **Kapsam listesinin maliyeti** (100.000 kapsamlı üç profil; 500M'nin `h`, `a` ve `b` geçişlerinin başlıkları, her biri 5 koşunun
  ortancası; aralık üç geçişin hepsini kapsar, kötüsü üst uçtur): (kimlik → kapsam) karma tablosu 2,3–9,5 ms, kimlik → yoğun numara
  eşlemesiyle 3,5–18,5 ms, konuşma biçiminin sıralı terim listesi (onaltılık metin, sıralama, `BytesRef`) 21–47 ms; isteğin teldeki
  boyu ~3,3 MB (kapsam başına 16 B kimlik + iki 8 B `seq` + çerçeve). 20.000 kapsamda sırasıyla 0,3–1,7, 0,6–4,0 ve 3,2–7,6 ms. Sıralı terim listesi konuşma biçiminin 100.000 kapsamdaki sabit maliyetinin yarısıdır: istek
  kapsamları sıralı getirirse ya da düğüm konuşma numarasıyla tutarsa düşer.

**Seçim kuralı.** Düğüm sorgudan önce şunları bilir: maddelerin df'i (hatalı yazımda genişlemelerin toplamı), kapsam sayısı S,
istekteki her kapsamın `last − bound + 1`'i (görünür toplam V ve kapsam başına görünür sayı), belge sayısı N, segment sayısı G.
Kural iki biçimin süresini tahmin eder ve küçüğünü seçer (`Selection.cs`):

- terim biçimi: 0,025 µs × S + 0,254 µs × min(df, k·N / V)
- konuşma biçimi: 0,425 µs × A + 0,206 µs × R; R = min(V, k·N / df) (yeniden eskiye okunan görünür belge: k eşleşme bulunana kadar
  ya da hepsi), A = max(S, Σ min(G, kapsamın görünür sayısı) × R / V) (terim araması)

**Kuralın geçmişi.** Kuralın bugünkü biçimi (konuşma yayılımı Σ min(G, görünür) ve max(S, …) arama terimi) ve ilk sabitleri
(0,023 / 0,31 / 0,35 / 0,23) `41888cd`'de, o sırada elde olan tek sorgu sonucu olan 500M'nin a geçişine bakılarak kuruldu (100M
geçişleri sonra başladı). `8ececa8` yalnız dört sabiti 100M'nin a geçişinin 80 tek terimli hücresinden, iş sayaçlarına (okunan
posting, arama) en küçük kareler ile yeniden uydurdu (`scripts/analyze.py fit f100m dv a`); iki geçişle uydurmada
(`fit f100m dv a,b`) 0,035 / 0,262 / 0,482 / 0,228 çıkar ve seçimler değişmez. **500M'deki denetim bu yüzden örneklem dışı
değildir:** biçim 500M'ye bakılarak kuruldu ve 100M ile 500M aynı 10 profil × 24 sorgudur (yalnız belge sayısı farklı). Gerçek bir
denetim, biçim kurulurken kullanılmamış profiller ya da sorgular ister (ör. yeni `thin`/`quiet` türevleri); yapılmadı (§2.10).
**Aynı hücreler, öteki boy** (`scripts/analyze.py rule f100m f500m dv 0.025 0.254 0.425 0.206`): 240 hücrenin 205'inde hızlı
olanı, 11'inde ona 1,5 kat ya da 2 ms yakın olanı, 24'ünde yavaşı seçti (22'si `thin-20000`'in 24 hücresinden). 13 hücrede seçilen
biçimin p99'u 60 ms'yi aşarken öteki aşmıyordu (`rule` listeler): 9'u `thin-20000`'de (kural terim biçimini pahalı sanıyor: görünür mesajlar indeksin en yeni ucunda, pay
küçük görünse de terim biçimi birkaç bin postingte duruyor; seçilen konuşma biçimi p50 10–34 ms ama p99'u 64–177 ms), 4'ü
`quiet-20000`'de (konuşma biçiminin araması eksik tahmin ediliyor: 120.000–260.000 arama). Tek terimli 80 hücrede 70 doğru, 5 yakın,
5 yanlış. Kural silinmiş mesajı olmayan indeksin konuşma biçimini tahmin eder (aşağıda). **Kuralın eksik bilgisi** zamandır: görünür mesajların indeksin hangi ucunda olduğu. Düğüm her konuşmanın en yeni
indekslenmiş zamanını bellekte tutabilir (besleme zaten görüyor); kuralın bunu kullanan bir biçimi ölçülmedi.

**Silinmiş mesajlar** (düzeltme turu, 2026-12-01 05:19–06:11 UTC). Konuşma biçiminin sayarak durması, görünür aralıktaki her `seq`'in
indekste canlı bir belgesi olduğunu varsayar. Protokolde silinmiş mesajın satırı ve `seq`'i kalır, indeks belgesini siler; yeniden
kurma silinmiş satırı hiç eklemez. Aralığında silinmiş mesaj olan kapsam sayımı tamamlayamaz ve her segmentte, bound'un altındaki
belgeler dahil, baştan sona okunur. Yukarıdaki sayılar boşluksuz indekstendir. Etki aynı 500M indeksle benzetildi
(`query --gap-share x`, yalnız `conv`, a ve b geçişi; `results/q-f500m-gap*.tsv`): v görünür mesajlı bir kapsam 1 − (1 − x)^v
olasılıkla (konuşmaya sabit) "silinmiş mesajı var" sayılır ve beklenen sayısı ulaşabileceğinden bir fazladır; gerçek bir silmeyle
iş aynıdır (eksik tek belge hariç), sonuç değişmez (her satır 500M'nin başvurusuyla aynı). İki pay: x = %0,5 (canlı koşunun silme
oranı, her mesaj için) ve x = 1 (her kapsamda bir silinmiş mesaj; yalnız tek terimler, üst sınır). Süreler bu turun koşularındandır
(makine ilk ölçümlerden daha boştu: kümenin ortanca CPU'su %12–22, dışındakilerin %4–7, boş bellek en az 13 GB;
`results/load-fix.tsv`); karşılaştırmada okunan belge sayısı kesindir, süre değildir.

| Profil | Sorgu | `conv` (boşluksuz) | `conv`, x = %0,5 | `conv`, x = 1 | Terim biçimi (`dv`/`dvn`) |
|---|---|---|---|---|---|
| `thin-20000` | `t01` | 79,7 / 91,1 (63.788) | 134 / 709 (292.282) | 3.994 (25.033.953) | `dvn` 192 / 197 |
| `thin-20000` | `t001` | 74,7 / 91,7 (63.788) | 139 / 148 (292.282) | 4.157 (25.033.953) | `dvn` 25,9 / 31,1 |
| `thin-20000` | `s01` | 84,3 / 97,4 (63.788) | 134 / 147 (292.282) | – | `dvn` 185 / 193 |
| `thin-20000` | `a2r` | 79,2 / 87,8 (63.788) | 125 / 141 (292.282) | – | `dvn` 200 / 227 |
| `thin-100000` | `t001` | 339 / 365 (318.247) | 487 / 524 (1.324.444) | 20.497 (112.128.971) | `dvn` 45,0 / 68,2 |
| `quiet-20000` | `t01` | 161 / 184 (57.066) | 94,6 / 115 (57.066) | 91,0 / 106 (57.144) | `dvn` 40,1 / 47,2 |
| `member-1000` | `t001` | 130 / 155 (527.580) | 215 / 256 (528.659) | 114 / 121 (529.488) | `dvn` 2,8 / 4,8 |
| `quiet-1000` | `t01` | 27,1 / 30,3 (3.216) | 25,7 / 27,6 (3.216) | 21,5 / 31,2 (3.237) | `dvn` 170 / 181 |

(p50 / p99 ms, iki geçişin kötüsü; parantez içinde okunan belge; x = 1'de tek ölçülen hücreler tek sayıdır. Bütün hücreler
`analyze.py gaps f500m f500m-gap0.005` ve `gaps f500m f500m-gap1 t10,t1,t01,t001,t0001` ile.)

Okunuşu:
- **Kapsamların görünür mesajı eskiye yayılmışsa** (`member-*`, `heavy-*`, `quiet-*`) etki küçük: bu profillerde sorgu ya k
  sonuçla zaman duruşuna ulaşıyor ya da zaten bütün segmentleri okuyor; okunan belge en çok %4 artıyor (`member-100`/`t001`
  140.856 → 146.221). Bu profillerde x = %0,5 ile x = 1 hemen hemen aynıdır, çünkü uzun aralıkta silinmiş mesaj neredeyse kesindir.
- **Seyrek köşede etki büyük.** `thin-*`'te görünür aralık son 1–3 mesajdır, ama silinmiş mesajı olan kapsam konuşmanın **bütün
  geçmişini** okur. x = %0,5'te `thin-20000`'in seyrek terimleri 63.788 yerine 292.282 belge okur (p50 80 → 134 ms) ve
  `thin-100000`/`t001` 318.247 yerine 1,32M (339 → 487 ms); x = 1'de 25M ve 112M belge, 4 ve 20 sn. Büyük bir kanalda son
  mesajlardan biri silinmişse tek o kapsam yüzlerce ms ekler.
- **Seyrek köşe kararı ağırlaşır:** `thin-20000`'in `t01`, `s01`, `a2r`, `a4` hücreleri x = %0,5'te en iyi biçimle bile p50
  125–139 ms (öteki biçim 145–200 ms); yukarıdaki "kararsız" `thin-20000`/`t01` artık kesin aşar. 66 hücrede en hızlı olan konuşma
  biçimi x = %0,5'te 65'inde terim biçiminden hâlâ hızlı; 14'ünün p99'u 60 ms'yi aşıyor (`gaps` özeti).
- Seçim kuralı silinmiş mesajı bilmez: `thin-*`'te konuşma biçimini seçtiği her hücrede gerçek iş tahmininden büyüktür. Çözümün
  biçimi (yer tutucu belge, `seq`'e dayalı duruş, istekte silinmiş sayısı) lider kararıdır (§2.9 madde 2); hiçbiri ölçülmedi.

**Kural yanıldığında: yürüyüşün sınırı** (`m3-search-skew`, 2026-12-03; P20 (hg)). Ürünün bugünkü kuralı (`FormSelection`,
sabitleri §7.4 ve `m3-search-speed`) yukarıdakinin aynı ilkesidir: iki biçimin işini tahmin eder, eşleşmelerin görünür
belgelere ve maddelere **bağımsız** dağıldığını varsayar (`Joint`), küçüğünü seçer. Kural ve girdileri değişmedi. Değişen,
yürüyüşün tahmine güvenme biçimidir (`QueryWalk`):

- **Eşleşemeyen segment okunmaz.** Bir gereksinimin (bir maddenin kökü ya da yazım alternatifleri, tırnaklı sözcük,
  `from`) hiç belgesi olmayan segment, ya da bütün belgeleri sonuç olabilecek her şeyden yeni olan segment, okunmaz. Her
  segmentte yalnız öndeki gereksinim sözlükte aranır (terim taraması onu zaten açar; boş bir izleyici sıçramayı pencere
  başına bir posting'de bitirir); öteki gereksinimler, yalnız kapsam taraması öndeyken ve segmentte tek geçişten
  (`SinglePass`) çok kapsam belgesi varken, terim başına bir aramayla ve ilk boş olanda durarak aranır. Kapsam belgeleri
  sonuç için gerekmez, yalnız sayım (P20 (dz)) için: segment **ertelenmiş sayıma** gider. Ertelenmiş sayım segmentleri
  yeniden eskiye okur (kapsamların orada `SinglePass`'tan az postingi varsa tek geçişte, yoksa yürüyüşün
  pencereleriyle), ama yalnız bir pay içinde: önce `CountAhead` (4.096) birim, sonra yürüyüşün kendi yaptığı kadar.
  Sayım her `seq` için bir bittir; sırası ne olursa olsun yalnız yürüyüşün sunmayı bitirdiği pencerelerdeki (ya da sonuç
  olamayan segmentlerdeki) belgeleri sayar, bu yüzden tamamlanan kapsamın sunulmamış görünür belgesi kalmaz.
- **Öteki biçim yanında okur.** Yürüyüş S birim iş yapınca (S: seçilen biçimin tahmini E'nin iki katı, öteki biçimin
  tahmini daha büyükse o, ama en çok 4E; seçilen biçim kuralın ötekine biçtiği işi harcamadan geçiş kazandırmaz, ama
  öteki tahmin de aynı bağımsızlık varsayımına dayanır ve sınırsız yanılabilir; en az `RunnerAfter` = 4.096 birim;
  birim: posting ya da ilerleme 1, aday 2, sözlük araması 8, `QueryWork.Units`), her pencereyi iki tarama sırayla okur:
  öndeki 4 × 64 birim, öteki 64 birim, biri pencerenin tamamını bitirene dek. Terim taramasının sırası, eşleşme
  bulamadığı sıçramanın ortasında da dolar (`Conjunction.Next` durur ve aynı yerden sürer); yoksa hiçbir şeyle
  eşleşmeyen pencere tek turda okunur, öteki tarama hiç sıra almazdı. Bitirenin sunduğu belgeler pencereyi kapsar,
  ötekinin yarım sundukları onların alt kümesidir (sonuç toplayıcı bir belgeyi bir kez alır). Öteki önce bitirirse
  sonraki pencerelerde önde o olur: yürüyüş, metinle kapsamların tahminle çeliştiği yerde biçim değiştirir. Kapsam
  taraması bitirmediği pencere ertelenmiş sayıma gider.
- **Sınır** (r = 4, c = 64). Bir pencere, iki taramanın onu tek başına okuma işi A ve B ise, en çok (r + 1)(min(A, B) +
  c), öndeki ucuz olanken (1 + 1/r) min(A, B) + c tutar. Yürüyüş her biçimin okuyacağı pencereleri okur ve zaman
  duruşunda, sonda ya da sayımla durur; sayım ertelendiyse konuşma biçiminin durduğu yerden sonra en çok ertelenen kadar
  daha yürür. Sayfa böylece terim biçiminin işinin en çok yaklaşık 2(r + 1) = 10, konuşma biçiminin 4(r + 1) = 20 katı,
  artı S (en çok max(4E, `RunnerAfter`)), `CountAhead`, pencere ve tur başına bir parça ve segment başına en çok
  `SinglePass` kapsam belgesidir. S sabit bir taban değildir: ucuz biçimin gerçek işine değil, seçilen biçimin tahminine
  bağlıdır. Seçilen biçim tahmininden çok pahalı, öteki çok ucuzken (terim biçimi seçilmiş, eşleşmeler yalnız arayanın
  kendi en yeni konuşmalarında, öndeki maddenin en yeni postingleri göremediği konuşmalarda) yürüyüş geçmeden önce 4E'ye
  dek öder; ucuz biçimin gerçek işine göre sabit bir kat, ancak S'yi sabit bir tabana indirmekle olur; o da kural doğru
  seçtiğinde uzun yürüyüşlere öteki taramayı ve sayımı ekler (açık soru, ölçülmedi). Kural doğru seçtiyse öteki tarama
  hiç başlamaz, ertelenmiş sayım payını aşmaz. Yan yana segmentlerde (`ParallelAfter`) her iş parçacığı aynı turları
  atar, o segmentler sayılmaz.
- **Ölçüm** (tanı; süreç içi sonda, işlemci 16–23, `m3search`'ün 500M'lik indeksi salt okunur: 46 segment, 513,9M canlı
  belge; önce = 95f5df5'in yürüyüşü, üç koşu; sonra = bu bölümün anlattığı yürüyüş, iki koşu). Sürüklenen 93 istek
  (1.004 üyeli yayılım kanalının üyeleri): sayfa ortancası 141–151 ms'den 4,9–5,5 ms'ye; okunan posting ortalaması
  3,97M'den (tohum segmentleri 570K, canlı beslenen 3,40M) 74,4K'ya (27K ve 50K; 47K'sı ertelenmiş sayımın). Aynı
  sınıflardan öteki kullanıcıların 93 isteği 1,97–2,13 ms'den 2,03–2,07 ms'ye. Yük kipinde (aynı 6.683 istek, saniyede
  20) bütün sınıfların p99'u 141–143'ten 58–63 ms'ye, 100 ms'yi aşan 84–86'dan 7–10'a; p50'ler önce koşularının üst
  ucunu en çok yaklaşık %20 aştı (`t10` 3,29–3,36 ms, önce 2,72–2,82; iki sonra koşusunun kendi farkı `t10from`'da 11,3
  ile 13,8 ms), `t10from`'un p99'u ise 42,6–45,6'dan 50,4–53,5 ms'ye çıktı (395 isteğin en kötü dördü; terim biçimi
  seçilmiş ve öteki taramanın sırası boşa gidiyor olabilir; ölçülmedi). Ham dosyalar ve özet paketin karalama
  klasöründedir.
- **Uçtan uca** (tanı; sürücüyle iki koşu, 15.000 kullanıcılık canlı yük, saniyede 20 arama; bu bölümün ilk hâliyle,
  yukarıdaki son düzeltmelerden önce; başta 513,9M ve 514,8M belge). Sürüklenen küme ortancası 10 ms, 100 ms'yi aşanı 0
  (önce 78–87). Çizgi yine de **geçmedi**: 100 ms'yi aşan 218 ve 271 (sınır 133), p99 128,5 ve 122,3 ms, en kötü 714 ve
  309 ms; en büyük sınıflar `a4` 38 ve 120, `a2` 15 ve 28, `t001` 14 ve 22, `t10from` 18 ve 9. Ana makine sayfa okuyordu
  (sayfa girişi saniyede ortanca 2.845 ve 4.061). `m3-memory`'nin aynı ölçüde soğuk önce-koşularında (3.483 ve 4.250)
  sürüklenen küme dışında 100 ms'yi aşan 122 ve 72 idi, ılık koşularında (S-B2, S-A2) bütünü 127 ve 129; bu iki koşuda
  218 ve 271. Kayma dışı sınıfların soğukken kötüleşip kötüleşmediği ne gösterildi ne çürütüldü: ılık ya da eski ve yeni
  yapıyla eşli bir koşu gerekir. Gönderimden onaya çizgisi de iki koşuda geçmedi (`fanout.ack` p99 95,0 ve 78,0,
  `chat.ack` p99 77,5 ve 60,0 ms; sınır 30).

### 2.7 Tek terimin ötesi

Yukarıdaki tablonun `s*`, `x*`, `a*`, `p*`, `f*`, `g*` satırları. Biçimler yan yana, seçilmiş hücreler (500M):

| Profil | Sorgu | `dv` | `dvn` | `bitset` | `conv` |
|---|---|---|---|---|---|
| `member-1000` | `a4` | 140 / 160 (2.518.408; 1.140) | 149 / 221 (2.518.408; 1.140) | 224 / 254 (2.518.408; 1.140) | 385 / 397 (1.329.628; 25.622) |
| `member-1000` | `a16w` | 877 / 991 (11.984.703; 4.960) | 816 / 905 (11.984.703; 4.960) | 909 / 954 (11.984.703; 4.960) | 482 / 491 (1.329.628; 26.246) |
| `member-1000` | `a16s` | 24,2 / 147 (139.239; 3.904) | 28,6 / 105 (139.239; 3.904) | 145 / 494 (139.239; 3.904) | 370 / 385 (1.329.628; 26.246) |
| `member-1000` | `p2r` | 69,7 / 79,6 (402.351; 108) | 39,4 / 43,2 (402.351; 108) | 17,2 / 119 (23.354; 108) | 15,8 / 16,9 (13.869; 7.028) |
| `member-1000` | `x10` | 9,1 / 11,8 (36.353; 52) | 3,7 / 4,8 (36.353; 52) | 4,5 / 5,7 (1.950; 52) | 3,9 / 4,8 (2.247; 4.016) |
| `member-1000` | `gx2` | 8,5 / 15,3 (28.264; 48) | 4,0 / 4,7 (28.264; 48) | 5,7 / 7,4 (1.555; 48) | 5,2 / 7,2 (2.247; 4.016) |
| `quiet-1000` | `a4` | 156 / 167 (2.518.408; 1.140) | 153 / 162 (2.518.408; 1.140) | 185 / 209 (2.514.427; 1.124) | 27,9 / 30,6 (3.216; 21.928) |
| `quiet-1000` | `a16w` | 934 / 958 (11.984.703; 4.960) | 891 / 929 (11.984.703; 4.960) | 914 / 935 (11.965.676; 4.576) | 30,4 / 35,5 (3.216; 22.504) |
| `quiet-1000` | `a16s` | 23,0 / 87,9 (139.239; 3.904) | 22,6 / 104 (139.239; 3.904) | 51,2 / 80,0 (139.009; 3.840) | 26,6 / 28,6 (3.216; 22.504) |
| `quiet-1000` | `p2r` | 8876 / 8876 (49.828.309; 620) | 4597 / 4597 (49.828.309; 620) | 51,8 / 85,3 (7.477; 572) | 34,0 / 37,4 (3.216; 21.832) |
| `quiet-1000` | `x10` | 2075 / 2111 (7.392.215; 282) | 861 / 866 (7.392.215; 282) | 20,1 / 37,2 (1.036; 234) | 15,7 / 16,8 (880; 13.928) |
| `quiet-1000` | `gx2` | 1862 / 1873 (7.346.908; 154) | 802 / 838 (7.346.908; 154) | 12,6 / 37,3 (966; 154) | 8,3 / 9,4 (1.164; 5.814) |
| `member-100000` | `a4` | 153 / 175 (2.518.408; 1.140) | 161 / 175 (2.518.408; 1.140) | 3889 / 3889 (2.518.408; 1.140) | 27457 / 27457 (108.850.677; 2.536.431) |
| `member-100000` | `a16w` | 897 / 910 (11.984.703; 4.960) | 933 / 941 (11.984.703; 4.960) | 6497 / 6497 (11.984.703; 4.960) | 29554 / 29554 (108.850.677; 2.537.055) |
| `member-100000` | `a16s` | 26,8 / 87,3 (139.239; 3.904) | 37,0 / 174 (139.239; 3.904) | 4947 / 4947 (139.239; 3.904) | 26650 / 26650 (108.850.677; 2.537.055) |
| `member-100000` | `p2r` | 6,2 / 19,5 (12.598; 12) | 15,3 / 31,4 (12.598; 12) | 242 / 310 (11.204; 12) | 101 / 208 (45.382; 99.988) |
| `member-100000` | `x10` | 4,3 / 18,5 (3.415; 10) | 14,3 / 27,9 (3.415; 10) | 229 / 256 (3.004; 10) | 78,0 / 154 (45.382; 99.988) |
| `member-100000` | `gx2` | 4,5 / 18,8 (6.990; 12) | 14,7 / 28,0 (6.990; 12) | 230 / 261 (6.143; 12) | 82,3 / 188 (45.382; 99.988) |
| `thin-20000` | `a4` | 145 / 154 (2.518.408; 1.140) | 146 / 164 (2.518.408; 1.140) | 985 / 1019 (2.518.408; 1.140) | 84,1 / 93,7 (63.788; 123.625) |
| `thin-20000` | `a16w` | 846 / 857 (11.984.703; 4.960) | 789 / 797 (11.984.703; 4.960) | 1726 / 1915 (11.984.703; 4.960) | 85,4 / 103 (63.788; 124.249) |
| `thin-20000` | `a16s` | 22,3 / 81,4 (139.239; 3.904) | 24,6 / 465 (139.239; 3.904) | 1063 / 1199 (139.239; 3.904) | 89,2 / 99,6 (63.788; 124.249) |
| `thin-20000` | `p2r` | 9,6 / 12,7 (52.322; 40) | 8,7 / 10,1 (52.322; 40) | 48,2 / 67,0 (28.612; 40) | 28,8 / 33,2 (17.501; 53.479) |
| `thin-20000` | `x10` | 3,0 / 3,8 (10.947; 14) | 2,6 / 10,9 (10.947; 14) | 29,7 / 64,3 (5.698; 14) | 11,0 / 144 (9.802; 20.004) |
| `thin-20000` | `gx2` | 11,6 / 20,4 (34.631; 50) | 9,0 / 17,5 (34.631; 50) | 60,5 / 99,7 (17.901; 50) | 35,0 / 72,7 (19.864; 68.088) |

Okunuşu:
- **Kök bulma** (`s10`, `s1`, `s01`): kökün df'i yüzey biçiminin 1,5 katından çok (`liste`: 5,0M; `listede` tek başına çok daha az);
  erken duran sorguda ucuzlatıcı, duramayanda df oranında pahalılaştırıcı. Yaygın ve %1'lik kökte her profil bütçede; %0,1'lik
  kök (`s01`, 500k) `thin-20000`'de 84 / 97 ms.
- **Aynı günde tam eşleşme önce** (`x10`, `x1`, K9 (a)): duruş k'ıncı sonucun günü bitene kadar sürer ve her aday için tam biçimin
  postingi de denetlenir. `s*`'a göre 1–4 kat (`member-1000`: `x10` 3,7 / 4,8 ms, `s10` 1,5 / 1,6 ms; `quiet-100000`: 13,4'e karşı
  4,1 ms). Bütün profillerde p50 ≤ 28 ms.
- **Çok terimli VE** erken durur, ama yalnız k ortak eşleşme bulunduktan sonra. Ortak eşleşmesi çok olan (`a2`: `daha bir`) 1–28 ms;
  biri seyrek olan (`a2r`) seyrek terimin bütün postinglerini okur (500k: 2,5–102 ms). **Ortak eşleşmesi az, her biri yaygın**
  maddeler (`a4`: 5M'lik iki madde; `a16w`: en seyrek maddesi 18M) en seyrek maddenin bütün postinglerini okur: payı büyük profillerde `a4` 140–170 ms (p99 230'a kadar),
  `a16w` 0,8–0,95 sn; payı küçük profillerde konuşma biçimi daha ucuz (`member-100`/`a16w` 102 ms, `quiet-1000` 30 ms). 100M'de
  `a4` 28–37 ms, `a16w` 83–190 ms: df'le doğrusal. Hiçbir biçim bunu 500M'de bütçeye getirmiyor. Gerçek bir sorgu karışımında böyle
  sorgunun payı bilinmiyor; maddeleri yalnız yaygın sözcükler olan 16 terimlik sorgu en kötü durumdur. **Yapıştırılmış cümle**
  (`a16s`: 16 sözcük, biri seyrek) seyrek maddeyle sürer: p50 20–28 ms.
- **Öbek** (`p2`, `p2r`, `p3`): konumlar yalnız bütün maddeleri eşleşen adayda okunur. Yaygın öbek yaygın terim gibidir (1,6–21 ms);
  daha seyrek öbek (`p2r`, `p3`) 5,5–41 ms; `quiet-20000`'de 38–112 ms (aşan tek profil).
- **Hatalı yazım** (`f1`: `htps`, `f10`: `dha`; ilk sorgu 0 sonuç): ilk sorgu birkaç segmentte terimi bulamaz (ucuz); genişletme
  (`FuzzyQuery` yeniden yazımı, 26 segmentin sözlüğünde) ve ikinci sorgu birlikte `f1` 1,6–32 ms, `f10` 1–21 ms. Genişleme bu
  derlemde dar (`htps` → `https`; `dha` → `da`, `daha`): gerçek sözlükte genişleme daha çok terim verir ve ikinci sorgu bir
  birleşimdir (§2.10).
- **İmleçle sonraki sayfa** (`g2`, `g5`, `g2r`, `gx2`): imleçten yeni bloklar okunmadan atlanır (segment başına "sondan en küçük
  zaman"), yürüyüş imlecin altından başlar: ikinci ve beşinci sayfa birinci sayfa kadar sürer (`member-1000`: `g2` 1,9, `g5` 2,3 ms).

### 2.8 İşletim: soğuk önbellek, besleme altında sorgu, birleştirme

**Soğuk önbellek.** Sistem önbelleğini boşaltmak yönetici aracı ister (yapılmadı). Bunun yerine 500M indeks önbelleği atlayan
kopyayla (`robocopy /E /J`: tamponsuz okuma ve yazma; 100,7 GB 39–50 sn) yeni bir dizine kopyalandı ve sorgular o kopyaya, kopyadan
hemen sonra koştu; segment özetleri ve sorgu karışımı özgün indeksten alındı (`--mix-index`), yani ilk sorgudan önce kopyadan
okuma açılıştan ibaretti (okuyucuyu açmak 1,9–2,2 sn). Her hücre bir kez, hemen ardından bir kez daha koştu. İki soğuk geçiş
(`cold1` 03:53, `cold2` 04:42 UTC), sonuçların hepsi 500M'nin başvurusuyla aynı. p50 ms:

| Profil | Sorgu | Biçim | cold1: 1. / 2. koşu | cold2: 1. / 2. koşu | Sıcak p50 |
|---|---|---|---|---|---|
| `member-1000` | `t10` | `dv` | 40,3 / 7,0 | 67,6 / 6,2 | 4,3 |
| `member-1000` | `t10` | `conv` | 9,3 / 2,0 | 16,8 / 1,4 | 1,2 |
| `member-1000` | `t1` | `dv` | 174 / 19,2 | 640 / 15,4 | 14,2 |
| `member-1000` | `t1` | `conv` | 96,6 / 10,4 | 98,8 / 7,6 | 7,2 |
| `member-1000` | `t01` | `dv` | 2222 / 12,7 | 2008 / 12,7 | 6,5 |
| `member-1000` | `t01` | `conv` | 579 / 37,6 | 474 / 34,0 | 35,0 |
| `member-1000` | `t001` | `dv` | 9607 / 19,8 | 6317 / 14,0 | 9,8 |
| `member-1000` | `t001` | `conv` | 1590 / 184 | 1137 / 119 | 130 |
| `member-1000` | `x10` | `dv` | 17,0 / 14,8 | 10,6 / 8,5 | 9,1 |
| `member-1000` | `x10` | `conv` | 5,6 / 33,9 | 3,7 / 18,9 | 3,9 |
| `member-1000` | `s1` | `dv` | 20,8 / 20,2 | 15,0 / 12,2 | 14,5 |
| `member-1000` | `s1` | `conv` | 12,0 / 9,5 | 6,4 / 6,2 | 6,9 |
| `member-1000` | `a2` | `dv` | 8,2 / 6,3 | 5,7 / 3,9 | 4,9 |
| `member-1000` | `a2` | `conv` | 1,8 / 1,8 | 1,0 / 0,9 | 0,9 |
| `member-1000` | `p2` | `dv` | 38,2 / 30,2 | 28,3 / 20,6 | 20,1 |
| `member-1000` | `p2` | `conv` | 7,4 / 7,1 | 5,5 / 4,6 | 3,4 |
| `member-1000` | `f1` | `dv` | 74,6 / 23,4 | 50,0 / 16,3 | 16,8 |
| `member-1000` | `f1` | `conv` | 12,2 / 12,5 | 7,4 / 7,4 | 8,9 |
| `member-1000` | `g2` | `dv` | 5,4 / 4,4 | 3,8 / 3,8 | 4,9 |
| `member-1000` | `g2` | `conv` | 2,3 / 2,0 | 1,7 / 1,3 | 1,9 |
| `quiet-1000` | `t10` | `dv` | 1699 / 1653 | 1371 / 1350 | 1764 |
| `quiet-1000` | `t10` | `conv` | 104 / 11,1 | 81,4 / 10,3 | 13,3 |
| `quiet-1000` | `t1` | `dv` | 2473 / 2533 | 2207 / 2190 | 2569 |
| `quiet-1000` | `t1` | `conv` | 325 / 25,2 | 321 / 20,9 | 27,7 |
| `quiet-1000` | `t01` | `dv` | 305 / 275 | 263 / 248 | 294 |
| `quiet-1000` | `t01` | `conv` | 19,4 / 21,6 | 19,4 / 18,6 | 27,1 |
| `quiet-1000` | `t001` | `dv` | 36,2 / 34,3 | 48,7 / 30,0 | 39,9 |
| `quiet-1000` | `t001` | `conv` | 23,4 / 22,7 | 18,6 / 19,6 | 26,3 |
| `quiet-1000` | `x10` | `dv` | 1883 / 1766 | 1498 / 1469 | 2075 |
| `quiet-1000` | `x10` | `conv` | 15,4 / 14,9 | 11,6 / 11,7 | 15,7 |
| `quiet-1000` | `s1` | `dv` | 2629 / 2792 | 2206 / 2174 | 2915 |
| `quiet-1000` | `s1` | `conv` | 28,1 / 27,0 | 34,9 / 20,6 | 28,8 |
| `quiet-1000` | `a2` | `dv` | 2599 / 2380 | 1841 / 1724 | 3081 |
| `quiet-1000` | `a2` | `conv` | 37,8 / 16,8 | 12,9 / 10,5 | 13,8 |
| `quiet-1000` | `p2` | `dv` | 8421 / 7918 | 5709 / 5700 | 7251 |
| `quiet-1000` | `p2` | `conv` | 41,5 / 20,3 | 32,4 / 15,6 | 21,1 |
| `quiet-1000` | `f1` | `dv` | 2651 / 2603 | 2185 / 2241 | 2462 |
| `quiet-1000` | `f1` | `conv` | 27,9 / 25,3 | 21,9 / 51,3 | 27,9 |
| `quiet-1000` | `g2` | `dv` | 1997 / 1973 | 1569 / 1730 | 1938 |
| `quiet-1000` | `g2` | `conv` | 5,8 / 28,7 | 7,6 / 3,7 | 5,0 |
| `member-20000` | `t10` | `dv` | 1,0 / 0,8 | 1,1 / 0,8 | 0,7 |
| `member-20000` | `t10` | `conv` | 20,2 / 17,5 | 18,6 / 12,1 | 18,8 |
| `member-20000` | `t1` | `dv` | 1,5 / 0,9 | 1,5 / 1,4 | 1,1 |
| `member-20000` | `t1` | `conv` | 10,4 / 14,6 | 12,3 / 11,5 | 20,0 |
| `member-20000` | `t01` | `dv` | 3,1 / 1,8 | 5,2 / 2,3 | 1,4 |
| `member-20000` | `t01` | `conv` | 109 / 89,3 | 149 / 69,8 | 89,4 |
| `member-20000` | `t001` | `dv` | 2,3 / 1,2 | 1,5 / 1,1 | 0,9 |
| `member-20000` | `t001` | `conv` | 277 / 236 | 499 / 286 | 228 |
| `member-20000` | `x10` | `dv` | 3,5 / 3,8 | 3,9 / 3,8 | 3,8 |
| `member-20000` | `x10` | `conv` | 15,7 / 15,8 | 12,4 / 11,9 | 15,3 |
| `member-20000` | `s1` | `dv` | 1,6 / 1,1 | 1,3 / 1,3 | 0,9 |
| `member-20000` | `s1` | `conv` | 15,1 / 16,1 | 12,2 / 10,8 | 14,0 |
| `member-20000` | `a2` | `dv` | 1,3 / 1,2 | 1,0 / 1,2 | 1,1 |
| `member-20000` | `a2` | `conv` | 16,3 / 16,4 | 12,6 / 11,5 | 15,2 |
| `member-20000` | `p2` | `dv` | 2,3 / 2,2 | 1,6 / 2,1 | 1,9 |
| `member-20000` | `p2` | `conv` | 17,9 / 17,3 | 13,8 / 12,8 | 13,6 |
| `member-20000` | `f1` | `dv` | 2,9 / 22,6 | 3,0 / 19,5 | 1,6 |
| `member-20000` | `f1` | `conv` | 24,0 / 24,1 | 18,2 / 18,4 | 17,8 |
| `member-20000` | `g2` | `dv` | 1,0 / 0,8 | 0,8 / 0,8 | 0,9 |
| `member-20000` | `g2` | `conv` | 14,6 / 13,4 | 13,0 / 10,0 | 16,3 |
| `thin-20000` | `t10` | `dv` | 0,8 / 0,7 | 0,7 / 0,6 | 0,8 |
| `thin-20000` | `t10` | `conv` | 12,3 / 13,6 | 9,3 / 8,9 | 13,2 |
| `thin-20000` | `t1` | `dv` | 1,4 / 1,4 | 1,5 / 1,0 | 0,9 |
| `thin-20000` | `t1` | `conv` | 182 / 12,4 | 9,1 / 13,0 | 12,6 |
| `thin-20000` | `t01` | `dv` | 299 / 319 | 275 / 269 | 323 |
| `thin-20000` | `t01` | `conv` | 264 / 97,6 | 205 / 59,8 | 79,7 |
| `thin-20000` | `t001` | `dv` | 41,9 / 39,2 | 38,7 / 32,9 | 42,6 |
| `thin-20000` | `t001` | `conv` | 70,1 / 72,4 | 54,2 / 56,8 | 74,7 |
| `thin-20000` | `x10` | `dv` | 3,1 / 3,0 | 3,4 / 2,5 | 3,0 |
| `thin-20000` | `x10` | `conv` | 11,3 / 13,8 | 11,6 / 9,2 | 11,0 |
| `thin-20000` | `s1` | `dv` | 1,3 / 0,7 | 1,3 / 0,9 | 0,9 |
| `thin-20000` | `s1` | `conv` | 13,1 / 11,0 | 11,4 / 8,9 | 11,2 |
| `thin-20000` | `a2` | `dv` | 0,9 / 0,9 | 1,0 / 0,9 | 1,1 |
| `thin-20000` | `a2` | `conv` | 13,1 / 13,2 | 9,7 / 9,5 | 12,5 |
| `thin-20000` | `p2` | `dv` | 3,1 / 3,5 | 3,1 / 2,8 | 3,3 |
| `thin-20000` | `p2` | `conv` | 12,1 / 11,4 | 10,1 / 9,7 | 13,6 |
| `thin-20000` | `f1` | `dv` | 2,2 / 2,1 | 2,1 / 1,6 | 1,7 |
| `thin-20000` | `f1` | `conv` | 18,5 / 18,7 | 12,5 / 14,6 | 16,5 |
| `thin-20000` | `g2` | `dv` | 1,5 / 1,3 | 0,9 / 0,8 | 1,2 |
| `thin-20000` | `g2` | `conv` | 15,6 / 14,2 | 9,5 / 9,3 | 14,0 |

Okunuşu: soğuk açılıştan sonraki **ilk sorgular** aynı işin 2–600 katı sürüyor: ilk profilin (`member-1000`) `t01`'i 2,0–2,2 sn,
`t001`'i 6,3–9,6 sn (ısınmış 6,5 ve 9,8 ms). Sorgu başına okunan posting az (20.000), ama her posting üç doc value okur ve bunlar
diskten rastgele sayfalardır. Bir iki dakika ve birkaç düzine sorgudan sonra doc values'un sık kullanılan kısmı önbellektedir ve
sonraki profillerin ilk koşusu ısınmışa yakındır. Ürün için anlamı: düğüm açılışta doc values'u (500M'de 11,5 GB) ve terim
indeksini sıralı okuyarak ısıtmalı ve sorgu almaya ondan sonra başlamalıdır; indeksin bu kısımları belleğe sığmalıdır.

**Besleme altında sorgu** (`live`; 500M; yazar indeksin üstünde açılır, hiç commit etmez, sonunda geri alır: diskteki indeks
ölçülen indekstir). Sorgular açık döngü, saniyede 20, sabit anlarda; gecikme planlanan andan bitişe (kuyruk dahil). Hücreler 5
profil (`member-100`, `member-1000`, `heavy-1000`, `quiet-1000`, `member-20000`) × 9 sorgu (`t10`, `t1`, `t01`, `t001`, `s1`, `x10`,
`a2`, `p2`, `f1`) sırayla; biçimi seçim kuralı seçer. Fazlar: 4 dk sessiz, 5 dk besleme (700 mesaj/sn; gönderilen mesajların %2'si
daha önceki bir mesajı düzenler: özgün zaman ve `seq` ile yeniden ekleme, eskisi silinir; %0,5'i bir mesajı siler; uzaklık
log-düzgün), 4 dk yakalama (10.000 mesaj/sn: kesintiden sonra besleme; birleştirmeleri büyütür), 5 dk besleme. NRT yeniden açma
saniyede bir. Her istek kapsamların o anki son `seq`'ini taşır.

| Faz | Sorgu (A / B) | p50 ms (A / B) | p99 ms (A / B) | En kötü ms (A / B) | > 60 ms (A / B) |
|---|---|---|---|---|---|
| İlk 20 sn (açılış, ısınma) | 400 / 400 | 762 / 1.640 | 16.726 / 17.872 | 18.556 / 19.720 | 323 / 347 |
| Sessiz (besleme yok) | 4.400 / 4.400 | 14,1 / 14,5 | 43,1 / 45,5 | 151 / 166 | 2 / 10 |
| Besleme 700/sn + %2 düzenleme + %0,5 silme | 6.000 / 6.000 | 16,4 / 17,2 | 61,5 / 68,5 | 91,9 / 109 | 73 / 173 |
| Yakalama 10.000/sn | 4.800 / 4.800 | 16,6 / 16,9 | 71,4 / 75,1 | 103 / 114 | 186 / 221 |
| … bunlardan 50 MB+ birleştirme sürerken başlayan | 495 / 516 | 16,8 / 18,0 | 76,6 / 82,5 | 79,7 / 100 | 23 / 30 |
| Besleme yeniden | 6.000 / 6.000 | 16,5 / 16,2 | 66,7 / 62,5 | 94,3 / 86,2 | 162 / 84 |

Koşular: A 04:23–04:42 UTC, B 04:45–05:04 UTC (`results/load.tsv`: `live-500m-A`, `live-500m-B`). Her koşuda 2,82M mesaj eklendi,
56.500 düzenleme, 14.000 silme; en büyük birleştirmeler A'da 347 ve 323 MB, B'de 363 ve 322 MB. Yeniden açma p50 115 / 122 ms, en
çok 1,5 / 1,9 sn.

Okunuşu (yalnız bu beş profilin dokuz sorgusu için; `thin-*`, `quiet-20000`, 100.000 kapsamlı profiller ve `a4`/`a16*` gibi bütçeye
en yakın ya da onu aşan hücreler besleme ve birleştirme altında ölçülmedi, §2.10):
- Sessiz fazda p50 14 ms, p99 43–45 ms; beslemede p50 değişmiyor (16 ms), p99 60–67 ms; yakalama hızında 71–75 ms. 60 ms'yi aşan
  sorgular çoğunlukla zaten sınırda olan hücreler: `member-100`/`t001` (terim biçimi bütün 52k postingi okur; sessizde ~40 ms) ve
  `quiet-1000`'in konuşma biçimli sorguları.
- **Birleştirmenin etkisi:** yakalama fazında en büyük birleştirmeler 320–350 MB (1,5–1,6M belge, 11–12 sn). 50 MB'tan büyük bir
  birleştirme sürerken başlayan sorguların p99'u (77 ms) bütün yakalama fazınınkine (71 ms) yakın: birleştirme, aynı anda süren
  10.000 mesaj/sn'lik eklemeden ayrı bir etki göstermiyor. Varsayılan politikada on ~600 MB'lık segment ~6 GB'lık bir
  segmentte birleşir ve o bir daha birleşmez; 700 mesaj/sn'lik sürekli beslemede böyle bir birleştirme ~12 saatte bir olur (30,5M
  belge / 700; hesap). Bu boyda bir birleştirme sırasında sorgu ölçülmedi.
- **Yeniden açma** (NRT: flush, silmelerin uygulanması, yeni segmentlerin özeti) p50 115 ms, en çok 1,5 sn (A); 500M'de silme ve
  düzenleme mesaj kimliği terimini 26 segmentin her birinde arar. Görünürlük gecikmesine eklenir; ayrıştırılmadı (`m3-measure`).
- **İlk canlı koşu geçersiz sayıldı** (`live-f500m-1.tsv`): istek kapsamların son `seq`'ini sorgu başında değil koşu başında
  taşıyordu; beslemenin eklediği mesajlar görünmez kalınca terim biçimi en yeni segmentlerde görünmez postingleri okudu (besleme
  sonrası p99 173 ms). Araç düzeltildi, iki koşu (A, B) düzeltilmiş araçla. A'nın ilk ~45 saniyesi bu paketin başka bir adımıyla
  (500M'nin soğuk kopyası, bir önceki betiğin durdurulamayan kısmı) çakıştı: o sırada kuyruk birikti (ilk 20 sn p50 0,8 sn); tablolarda
  ilk 20 sn ayrı satırdır ve fazlara katılmadı.

### 2.9 Öneri: `m3-search-index`

1. **Sorgu döngüsü** ilk adımın yürüyüşüdür (§1.9 madde 2), bu adımda çok maddeye genişletilmiş ve 500M'de doğrulanmış haliyle:
   segmentler en büyük zamanlarına göre yeniden eskiye; segment başına 1.024 belgelik bloklar için "öncekilerin en büyük zamanı"
   (duruş) ve "sondan en küçük zaman" (imleç); sondan geriye büyüyen pencereler; öncü en seyrek madde, ötekiler en seyrekten
   başlayarak sıçramalı; öbek konumları yalnız bütün maddeleri tutan adayda; K9 (a) için anahtar (UTC günü — ürün kullanıcının saat
   dilimini kaydırır —, tam eşleşme, zaman, eşitlik kırıcı) ve duruş "kalanların en büyük olası anahtarı k'ıncıyı geçemiyor"; imleç
   önceki sayfanın son anahtarıdır (zaman, konuşma, `seq`), istemciden geldiği için ayrıştırması sınırlı (P10). Bu adımda erken
   durma ve süzgeç biçimleri duruşsuz yürüyüşle (başvuru) aynı sonucu verdi. Öbek, kök, tam eşleşme önce ve imleç anlamı başvuruyla
   ortak koddur: onların doğruluğu bu denetimle gösterilmedi (§2.10).
2. **Süzgeç: iki biçim (öneri; P18 (f)'yi değiştirir, lider karar verir).** Terimle sürülen (posting başına konuşma ve `seq`
   denetimi) ve konuşmalarla sürülen (kapsam başına konuşma terimi, görünür belgeler, last − bound + 1 sayısıyla duruş). Ölçüm
   süzgeçle sürülen biçimin (`TermsFilter`) hiçbir hücrede kararlı kazanmadığını gösteriyor; P18 (f) ise üç biçim der. Lider P18
   (f)'yi değiştirmeden `m3-search-index` biçimlerini sabitlememeli; değişirse `Lucene.Net.Queries` üründe gereksizdir. Konuşma
   biçiminin sayarak durması **istekteki son `seq`'e** dayanır (P18 (f)'nin eklediği alan) ve görünürlüğü bound ≤ `seq` ≤ last diye
   tanımlar: istekten sonra gelen mesaj o istekte görünmez (sonraki sorguda görünür). Bu, protokolün arama metnine bir cümle olarak
   girmeli (lider). **Ön koşul:** sayarak durma, görünür aralıktaki her `seq`'in indekste canlı bir belgesi olmasını ister.
   Protokolde silinmiş mesajın satırı ve `seq`'i kalır, indeks ise belgesini siler (yeniden kurma silinmiş satırı hiç eklemez): bir
   kapsamın aralığında tek bir silinmiş mesaj sayımı tamamlanmaz kılar ve o kapsam her segmentte baştan sona okunur. Bu adımın
   indekslerinde silinmiş mesaj yoktu; etkisi benzetimle §2.6'dadır ("Silinmiş mesajlar"). Çözüm bir tasarım kararıdır (lider):
   silinmiş mesaj için indekste yer tutucu belge (sayım tam kalır; boyut ve besleme işi biraz artar), ya da `seq`'e dayalı duruş
   (bir kapsamın geriye okuması `seq` < bound olunca biter; ancak düzenleme belgeyi özgün `seq`'iyle yeniden eklediği için eklenme
   sırası `seq` sırası değildir ve "ilk düşük `seq`'te dur" doğru değildir: segment başına konuşma başına en büyük `seq` özeti
   gerekir), ya da istekte kapsam başına silinmiş sayısı. Hiçbiri bu adımda ölçülmedi.
3. **Seçim kuralı** §2.6'daki gibi bir başlangıçtır, denetlenmiş bir kural değildir: biçimi 500M'nin a geçişine bakılarak kuruldu,
   sabitleri 100M'de yeniden uyduruldu ve 500M'deki karşılaştırma aynı hücrelerin öteki boyudur; `thin-20000`'in 24 hücresinin
   22'sinde yanılıyor ve silinmiş mesajı olmayan indeksi varsayıyor. İki tahmin ve dört sabit ürünün kendi ölçümüyle, biçimi
   kurarken kullanılmamış hücrelerle yeniden kurulmalı (sabitler bu aracın bu makinedeki değerleridir). Kuralın eksik girdisi
   görünür mesajların zamanıdır; düğüm konuşma başına en yeni indekslenmiş zamanı tutarsa kural `thin-*` türü kullanıcıda
   yanılmayabilir (ölçülmedi).
4. **Konuşma numarası tek doc value olsun.** İki 64 bitlik yarı yerine tek yoğun numara posting başına süreyi yaklaşık yarıya indirdi
   (§2.5) ve iki 64 bitlik doc value'nun yerini alır (bu adımın şemasında üçü birlikte vardı; boyut kazancı ölçülmedi). Numarayı kim
   verir (SQL'de konuşmanın bir tamsayı sütunu mu, düğümün kalıcı eşlemesi mi) ürün kararıdır; eşleme sorgu başına kapsam sayısıyla
   ölçeklenir (100.000 kapsamda 3–15 ms). Karar verilene kadar iki yarı çalışır.
5. **İndeks ayarları.** Zaman sırasıyla ekleme, `LogByteSizeMergePolicy` (varsayılan: 500M'de 26 segment); norm yok (+2 B/belge,
   kullanılmaz); `stem` alanı yalnız belge (konumlu kök +22 B/belge ve öbek kökte gerekmez); gövde saklanır (parçacık için; 71
   B/belge) ve konumlu (öbek için; 23 B/belge). **Mesaj kimliği anahtarı** belge başına 37 bayt ve kurma hızının %24–31'idir (onaltılık
   32 karakter; üç kurma çifti, tekrarlar arası yayılım 1,28 kata kadar, §2.4): 16 baytlık ikili terim ya da (konuşma numarası, `seq`) tek bir sayı olarak daha küçüktür (ölçülmedi).
6. **Çözümleyici zincirinde maliyeti belirleyen.** Kök bulucu yazarın iş parçacığında çalışırsa kurmayı yavaşlatır: belirteçleri
   işçilerde üretip yazara kaydedilmiş vermek (bu araçtaki gibi) yazarı tek iş yapar halde tutar. Kök bulma df'i yükseltir (`proje`
   kökü 27,6M; yüzey biçimi çok daha az): erken duran sorguda zararsız, duramayanda df oranında pahalı. Durak sözcük yok varsayımıyla
   ölçüldü. ASCII katlama kökten sonra yapıldı; "gorusme" yazanın kökü Türkçe harfli biçimin köküyle her zaman aynı değildir
   (kalite sorusu, `m3-search-index`'in derlemiyle denetlenir).
7. **VE sorgusu için iş sınırı.** Ortak eşleşmesi az, her maddesi yaygın sorgu 500M'de 0,15–1 sn'dir ve hiçbir biçim bunu bütçeye
   getirmez. Seçenekler (ürün kararı, lider/sahip): sorgu başına okunan posting sınırı ve "daha fazlası olabilir" işaretli kısmi sonuç;
   ya da maddelerin en yaygın olanlarını (df > N/20 gibi) sorgudan düşürmek. Bu kayıt seçmez. **P10 için lider kararı:** P18 (f)'nin
   "köşe tutmazsa 422 eşiği yeniden düşünülür" koşulu gerçekleşti (§2.1): seyrek köşede tek terimli üç hücre (biri kesin, ikisi
   kararsız) ve kuralın seçimiyle 13 hücre p99'da aşıyor, çok terimli VE her kapsam sayısında aşıyor. Karar gereken üç sınır:
   100.000 kapsam (ve 422 eşiği), 16 yaygın terim, VE için iş sınırı. Bu kayıt onları değiştirmez.
8. **Açılış ve bellek.** Doc values (500M'de 11,5 GB) ve terim indeksi belleğe sığmalı ve düğüm açılışta ısıtılmalıdır (sıralı
   okuma); soğuk açılışta ilk sorgular 10–500 kat yavaştır (§2.8). Segment başına zaman özetleri (blok başına en büyük ve en küçük
   zaman) açılışta zaman doc value'sunun bütün taramasıyla hesaplandı (500M: 21–27 sn); ürün bunları segmentle birlikte yazmalı.

### 2.10 Bilinmeyenler ve ölçüte kalanlar

- **SQL tarafı.** Yeniden kurmanın SQL'i zaman sırasıyla okuma maliyeti (P18 (e) bunu bu adıma vermişti) ölçülmedi: görev bu adıma
  ürünün indeks biçimini ve eşleşen SQL satırlarını vermedi (`m3-measure`'ındır). Yeniden kurma süresi yalnız indeks tarafıdır.
- **Ürünün yolu.** Sayılar sorgunun indeks tarafıdır (harita, süzgeç, yürüyüş); yetki okuması, düğümler arası çağrı, HTTP ve parçacık
  dahil değil (§6'nın p99'u istemci tarafındadır, `m3-measure`).
- **Sözlük ve dağılım.** Üretecin sözlüğü dardır (§1.4): gerçek sözlükte terim sayısı, hatalı yazım genişlemesi ve orta sıklıktaki
  terimlerin dağılımı farklıdır. Hatalı yazım genişlemesi burada 1–2 terimdi; 50 terimlik birleşimin maliyeti ölçülmedi.
- **Kuralın zaman girdisi**, iki biçimli kuralın `thin-*` türü kullanıcıdaki yanılgısını gidermesi beklenir; ölçülmedi.
- **Paralel yeniden kurma** (zaman dilimlerine bölünmüş yazarlar, `AddIndexes`) ve 16 baytlık anahtar ölçülmedi.
- **Bellek sınıfı.** Makinede 20–30 GB boş bellekle ölçüldü; ürün düğümünün belleği ve indeksin belleğe sığan payı `m3-measure`'da
  kaydedilir. p99'un p50'den 5–7 kat sapan hücreleri (`a16s`, çok kapsamlı profiller) 500M'de belleğe sığmamayla uyumlu (100M'de
  yok); tek başına ayrılmadı.
- **Tek düğüm, tek indeks.** Birden çok arama düğümü, düğüm öldürme ve silmenin yansıma gecikmesi bu adımda yoktur.
- **Silinmiş mesajlar.** Kurulan indekslerde `seq` boşluğu yoktu; konuşma biçiminin sayarak durmasına etkisi yalnız benzetimle
  ölçüldü (§2.6). Gerçek silmeli bir indeks, yer tutucu belge ya da `seq`'e dayalı duruş ölçülmedi; hangisinin seçileceği lider
  kararıdır (§2.9 madde 2).
- **Besleme altında zor hücreler.** Canlı koşu beş kolay profilin dokuz sorgusuyla yapıldı (§2.8). Besleme ve birleştirmenin
  `thin-*`, `quiet-20000`, 100.000 kapsamlı profillere ve VE sorgularına (`a4`, `a16*`) etkisi bilinmiyor; konuşma biçimi beslemede
  henüz yeniden açılmamış mesajlar yüzünden sayımını tamamlayamayabilir.
- **Kuralın gerçek denetimi.** Seçim kuralı, biçimi kurulurken kullanılmamış profil ya da sorgularda denetlenmedi (§2.6).
- **Sorgu anlamının bağımsız denetimi.** Başvuru (`ref`) öbek, kök, tam eşleşme önce ve imleç kodunu öteki biçimlerle paylaşır.
  Bunların doğruluğu bağımsız bir sorguyla (ör. 10M'de Lucene `IndexSearcher`, `BooleanQuery`/`PhraseQuery`, konuşma ve `seq`
  süzgeci, zamana göre `Sort`) denetlenmedi; `m3-search-index`'in testleri bunu yapmalı.

### 2.11 Ek: izlenebilirlik

Bu bölümün her sayısı aşağıdaki dosyalardan ya da onlardan `scripts/analyze.py` ile üretilen tablolardan gelir (hepsi
`server/tools/Yanki.SearchBench/results/` altında; yollar ve makine adı yok).

| Dosya | Ne | Üreten komut |
|---|---|---|
| `build-f500m.json`, `build-f100m.json` | Kurma raporu: süreler, boyut, dosya türüne göre bayt, segment dökümü | `build --layout feed-log --index <kök>/f500m --docs 500000000 --jitter 1000 --ram-mb 512` (100M: `--docs 100000000`) |
| `size-*.build.json` | Alan seçenekleri, 10M | `build --layout feed-log --index <kök>/s10m-<ad> --docs 10000000 --jitter 1000 --ram-mb 512 [--fields <ad>]` |
| `size-default-repeat-{a,b}.build.json`, `size-no-key-repeat-{a,b}.build.json` | `default` ve `no-key` tekrarları (düzeltme turu) | aynı |
| `q-f500m-gap0.005-{a,b}.tsv`, `q-f500m-gap1-{a,b}.tsv` | Silinmiş mesaj benzetimi, yalnız `conv` (§2.6) | `query --index <kök>/f500m --docs 500000000 --profiles <10 profil> --forms conv --no-ref true --gap-share 0.005 --budget-ms 1000 --max 100 --pass <a\|b>` (x = 1: `--gap-share 1 --queries t10,t1,t01,t001,t0001`) |
| `load-fix.tsv` | Düzeltme turunun koşu başına yükü | `scripts/sample-load.ps1`, `scripts/analyze.py load` |
| `q-f500m-a.tsv`, `q-f500m-b.tsv`, `q-f100m-a.tsv`, `q-f100m-b.tsv` | Sorgu geçişleri (başlıkta profiller, kapsam listesi maliyeti, seçilen terimler, hatalı yazım genişlemesi) | `query --index <kök>/f500m --docs 500000000 --profiles <10 profil> --budget-ms 1000 --max 100 --pass a` (b: `--pass b --no-ref true`) |
| `h-f500m.tsv` | 500M a geçişinin başlığında olmayan yayılım ve kapsam listesi maliyeti | `query ... --queries t0001 --forms dv --pass h` |
| `q-f500m-cold1.tsv`, `q-f500m-cold2.tsv` | Soğuk geçişler | `robocopy <kök>/f500m <kök>/f500m-cold /E /J`, sonra `query --index <kök>/f500m-cold --mix-index <kök>/f500m --profiles member-1000,quiet-1000,member-20000,thin-20000 --queries t10,t1,t01,t001,s1,x10,a2,p2,f1,g2 --forms dv,conv --pass cold<n>` |
| `live-f500m-A.tsv`, `live-f500m-B.tsv` | Besleme altında sorgu: sorgu başına kayıt, birleştirme ve yavaş yeniden açma günlüğü | `live --index <kök>/f500m --docs 500000000 --quiet-min 4 --feed-min 5 --burst-min 4` |
| `live-f500m-1.tsv` | Geçersiz sayılan ilk canlı koşu (§2.8) | aynı, düzeltmeden önceki araçla |
| `load.tsv` | Koşu başına makine yükü | `scripts/sample-load.ps1`, `scripts/analyze.py load` |

Tablolar: §2.5 `analyze.py growth t10,t1,t01,t001,t0001 dv` (konuşma biçimi için `... conv`); §2.6 `analyze.py matrix f500m`,
`analyze.py forms f500m <profiller> t10,t01,t001`, kuralın sabitleri `analyze.py fit f100m dv a`, kural `analyze.py rule f100m
f500m dv 0.025 0.254 0.425 0.206`, silinmiş mesajlar `analyze.py gaps f500m f500m-gap0.005` ve `analyze.py gaps f500m f500m-gap1`;
§2.3 geçişler arası yayılım ve bütçeye göre kararsız hücreler `analyze.py spread f500m` (ve `f100m`); §2.7 `analyze.py forms f500m
member-1000,quiet-1000,member-100000,thin-20000 a4,a16w,a16s,p2r,x10,gx2`; §2.8 `analyze.py cold`, `analyze.py live <dosya>`;
doğruluk `analyze.py check`. Her komut `results/` dizininde `python ../scripts/analyze.py . <komut>` olarak koşar. Araç sürümü: bu dalın son commit'i;
ölçümlerin ikili dosyaları bu dalın ara commit'lerinin kodudur: kurmalar `a7153b8`, 500M a geçişi `572f325`, 100M geçişleri
`41888cd`, 500M b geçişi, soğuk 1 ve alan seçenekleri `8ececa8`, canlı A/B ve soğuk 2 `09ef92d`, düzeltme turunun koşuları
`b45e1d7` (`--gap-share` eklendi; varsayılan 0'da sorgu döngüsü değişmedi). Sorgu döngüsü `572f325`'ten beri değişmedi.

**Makinede kalan** (paket çalışma klasöründe, depo dışında): 500M indeks (`f500m`, 100,7 GB, 26 segment; kurması
3,4 sa sürer) ve kurma raporları, günlükler, ham çıktılar ve son araç ikilisi (birlikte ~30 MB). İndeks bilerek bırakıldı: bir izleme
ölçümü (ör. kuralın zaman girdisi, 16 baytlık anahtar, VE için iş sınırı) onu yeniden kurmadan kullanabilir; kimse kullanmayacaksa
silinmelidir (lider kararı). 100M ve 10M indeksleri, soğuk kopyalar ve ara ikililer silindi. Düzeltme turunun 10M kurmaları
koşudan hemen sonra silindi; araç ikilisi ve günlükleri (~5 MB) çalışma klasöründe. Arka planda süreç yok.

## 3. Dalga 1'in önce/sonra çifti, M2 biçimli veri (2026-12-01, `m3-measure`)

`docs/m3-plan.md` P20 (ag), (aq), (bc) ve §6'nın "Önce/sonra çifti tanıdır, hiçbir satırı kapatmaz" kuralı. M2'nin kapanış yapısı
(`0e726ba`) ile dalga 1 sonrası `main` (`3ffa576`) aynı makinede, aynı veritabanında, sırayla. **Bu bölüm M2 biçimli veriyi
kapsar; uç biçimli veriyle çift (her mesajda eksik tepki özeti, üçte ikisi yanıt; yalnız geçmiş ve `/sync`, 2+2, lider kararı)
henüz koşmadı** ve sonraki bölümün işidir. Ham dosyalar `docs/m3-runs/pair1/` (koşu başına `-load`, `-history`, `-sync`,
`-cpu`; `gate.txt` koşulardan önce yazılan geçerlilik kuralı ve gün içindeki düzeltmeleri).

### 3.1 Koşullar

| Kalem | Değer |
|---|---|
| Yapılar | Önce: `0e726ba` (M2'nin kapandığı commit), ayrık çalışma ağacında Release. Sonra: `main` `3ffa576`, Release; koşular derlemenin bir kopyasından (araç kodu iki yanda aynıdır, `server/tools` bu iki commit arasında değişmedi). İki yanın `yanki-cluster`'ı aynı küme tanımını okur; düğümün içerik kökü logda her başlatmada kendi derlemesini gösterir |
| Makine | 16 çekirdek / 32 mantıksal işlemci, 127 GB bellek, NVMe; başka paketlerin derleme ve testleri koşular boyunca **24-31** mantıksal işlemcilerine sınırlıydı (liderin yardımcısıyla; 07:23 UTC'ye kadar sınırlanmamış bir derleyici sunucusu ve paylaşılan LocalDB örneği sızıyordu, aşağıda) |
| İşlemci düzeni (lider kararı: küçük düzen, iki yanda aynı) | Üreteç 0-7 (fiziksel 0-3), düğüm 12-23 (fiziksel 6-11), SQL 8-11 (fiziksel 4-5) **olarak verildi ama tutmadı**: SQL Server dışarıdan konan süreç maskesini yaklaşık bir dakika içinde geri alır, SQL her koşuda (iki yanda da) ilk dakikasından sonra bütün işlemcilerdeydi (örnekleyici). M2'nin kaydındaki düzenle karşılaştırılamaz: mutlak sayılar tanıdır |
| SQL | SQL Server 2025 Express LocalDB 17.0.4025.3, kümenin kendi örneği; uyumluluk 170, RCSI, `SIMPLE`; `AUTO_CLOSE OFF` (elle, tohumlamadan sonra) |
| Veri | Yeni tohum, M2'nin üçüncü kümesinin parametreleriyle (`yanki-seed`, tohum 1; 10,9 dk; M3 şemasıyla): 15.050 kullanıcı, 2.194.962 konuşma, 4.492.963 üyelik, 50.000.000 mesaj. M3'ün göçleri yalnız boş bırakılabilir sütun ekler; M2 yapısı aynı veritabanında okur ve yazar |
| Trafik | Koşu başına, aynı düğüm sürecinin başlatmalarında: (1) M2 madde 3'ün yükü (`yanki-cluster load`: 15.000 istemci, `load-1k-0`'a 200 msg/s, sohbet 500 msg/s, rampa 500/sn, ısınma 2 dk, **kararlı 5 dk**); (2) geçmiş 500 istek/sn (`data --phase history-warm`, 15.000 istemci, ısınma 1 dk, kararlı 5 dk); (3) `/sync` dalga hızı 625 istek/sn (`data --phase sync-wave`, aynı süreler). 16 kaynak adresi, port 20000-44999 |
| Sıra | m2, main, m2, main, … (her biri bir öncekinin hemen ardından); 9 koşu, 08:24'te bir koşunun düzeltmesiyle sonuna bir M2 koşusu eklendi |
| Makinenin başka yükü | Koşudan önceki dakikada 0-23'ün bizim olmayan yükü 1,6–2,7 mantıksal işlemci (masaüstü kabuğu her koşuda her işlemcide ~1,4; sürece yazılmayan kesme ve ağ zamanı); kararlı pencerelerde 1,6–3,4. Koşu başına sayılar `-cpu` dosyalarında |
| Önbellek | Koşular arasında soğutma yok; veritabanı açık kaldı |

### 3.2 Geçerlilik ve atılanlar

Kural (`gate.txt`, koşulardan önce): üretecin kendi geçerliliği (hız ±%1, zamanlayıcı gecikmesi p99 ≤ 5 ms, işlemci ≤ %80, port
tükenmesi 0, kararlı ≥ 5 dk) ve makinenin başka işinin koşunun kararlı penceresinde 0-23'e taşmaması. Önceden yazılan "başka iş
ortalaması ≤ 0,5 mantıksal işlemci" eşiği bu makinede tutulamaz (boş makinede de ~2); yerine kararlı pencerede bizim olmayan,
0-23'e erişen bir sürecin 5 sn'lik örnekte ≥ 1 mantıksal işlemci kullanması ya da liderin sınırlama gözcüsünün pencere içinde bir
düzeltme yazması koşuyu atar (gün içinde yazıldı, `gate.txt`). Her evre ayrı bir üreteç koşusudur ve ayrı yargılanır.

| Koşu | Atıldı mı | Neden |
|---|---|---|
| pair1-1-m2, pair1-1-main | atıldı (bütün evreler) | 07:24 UTC'den önce başladılar: başka paketlerin derleyici sunucusu, bir MSBuild düğümü ve paylaşılan LocalDB örneği 0-31'de koşuyordu (lider 07:23:28'de sınırladı); örnekleyicide pencere içinde 13 mantıksal işlemciye çıkan dış yük |
| pair1-3-m2, `/sync` evresi | geçersiz | Üreteç: 32 port tükenmesi hatası (yükün aynı port aralığını hemen önce kullanması); bu koşunun yük ve geçmiş evreleri geçerli |
| Öteki evreler | geçerli | Kararlı pencerelerde dış süreç yok. Örnekleyicinin "bütün işlemcilerde `sqlservr`" kayıtlarının büyük çoğunluğu kümenin kendi SQL sürecidir (maske tutmadı, yukarıda); paylaşılan örnek 08:04'ten sonra pencerelerde görülmedi |

Geçerli evreler: yük ve geçmiş M2 yanında 4 (pair1-2, -3, -4, -5), main yanında 3 (pair1-2, -3, -4); `/sync` iki yanda 3 (M2:
-2, -4, -5; main: -2, -3, -4). Üretecin gecikmesi p99 0,41–2,02 ms, işlemcisi 8 mantıksal işlemcinin %46,9–49,5'i (yük).

### 3.3 Sonuçlar

Süreler ms; "en kötü" geçerli evrelerin en kötüsüdür, parantez içinde koşu başına değerler sırayla.

| Sayı | M2 (`0e726ba`) en kötü | main (`3ffa576`) en kötü | Koşular, M2 | Koşular, main |
|---|---|---|---|---|
| Fan-out send→ack p99 | 12,06 | 12,66 | 12,06 / 9,48 / 3,38 / 9,05 | 12,66 / 6,46 / 7,67 |
| Sohbet send→ack p99 | 14,80 | 15,02 | 14,80 / 10,23 / 6,84 / 10,84 | 15,02 / 9,48 / 9,74 |
| Fan-out canlı teslim p99 | 15,62 | 16,56 | 15,62 / 11,92 / 6,62 / 11,70 | 16,56 / 9,61 / 10,20 |
| En yavaş alıcı p99 | 19,70 | 19,95 | 19,70 / 16,07 / 9,34 / 16,35 | 19,95 / 13,14 / 14,41 |
| Geçmiş p50 / p99 (500/sn) | 0,89 / 2,70 | 0,88 / 2,54 | p99 2,19 / 2,45 / 2,70 / 2,28 | p99 2,53 / 2,15 / 2,54 |
| `/sync` p50 / p99 (625/sn) | 1,76 / 6,03 | 2,51 / 7,54 | p50 1,64 / 1,48 / 1,76; p99 4,80 / 4,46 / 6,03 | p50 2,45 / 2,16 / 2,51; p99 7,10 / 6,60 / 7,54 |
| `/sync` üst onda bir p99 | 7,64 | 10,04 | 6,24 / 5,76 / 7,64 | 9,42 / 8,86 / 10,04 |

Ürün koşulları: her geçerli yük evresinde iki yanda da 0 `ResyncRequired`, 0 kuyruk taşması, 0 atılan çerçeve, 0 `RATE_LIMITED`,
canlı yol dışı ilk geliş ≤ %0,01. **İki başarısız denetim** (geçerli evrelerde, ürünün davranışı): pair1-5-m2'nin yükünde ve
pair1-4-main'in `/sync` evresinde rampadaki bir istemcinin ilk `/sync`'i **503** aldı (`connections.synced` 14.999/15.000; düğüm
logunda olay 1091, bağlantı aşamasında SQL hatası 233 sınıf 20: M2'nin Bulgu 4'ünün ilk hatasıyla aynı biçim, M7'nin izleme
listesindedir); pair1-5-m2'nin yükünde ayrıca 1 canlı tel çifti. İkisi de iki yapıda görüldüğü için dalga 1'e bağlanmaz;
sayıları ölçüm satırlarına girmez.

### 3.4 Karar (tanı)

- **Gönderim, fan-out ve geçmiş: fark yok.** İki yanın en kötüleri 0,2–0,9 ms içindedir, koşular arası yayılım iki yanda da
  bundan büyüktür (fan-out ack p99 M2'de 3,4–12,1, main'de 6,5–12,7). §6'nın "M2'de aynı yapının koşuları arasında görülen yayılım
  (send→ack p99 10–36 ms)" sınırının çok içindedir; P20 (ag)'nin geçmiş sayfası şüphesi (satır başına "benim tepkim" araması) M2
  biçimli veride görünmez (bu veride tepki özeti yoktur; uç biçim o soruyu sorar).
- **`/sync` main'de tutarlı olarak daha yavaş:** p50 +0,7 ms (1,48–1,76'ya karşı 2,16–2,51), p99 +1,5 ms (en kötü 6,03'e karşı 7,54),
  üst onda bir p99 +2,4 ms; her main koşusu her M2 koşusundan yavaştır. Mutlak değerler §1.3'ün `/sync` sınırının (100 ms) çok
  altındadır ve fark gönderim yolunda değildir. Neden bu çiftte ayrıştırılmadı; ilk aday M3'ün `/sync` satırına eklediği alanlar ve
  birleşimlerdir (`teamId`, `visibility`, sayaçlar; `docs/protocol.md` "`GET /api/v1/sync` satırının M3 alanları"), P20'nin
  listesindeki üç şüphe değil. Uç biçimli çift `/sync`'i de ölçer.
- Koşul: SQL her iki yanda da sınırlanmamıştı (bütün işlemcilerde); sonraki çift ve kayıtlı kümeler SQL'i SQL Server'ın içinden
  bağlar (lider kararı, araç `201cb52`), bu yüzden iki çiftin koşulu bu noktada farklıdır.

## 4. Dalga 1'in önce/sonra çifti, uç biçimli veri (2026-12-01, `m3-measure`)

`docs/m3-plan.md` P20 (ag): her mesajda eksik bir tepki özeti (iki tepki veren, biri listede; `reactions`'ta iki satır), mesajların
üçte ikisi thread yanıtı, yanıtı olan her kökün `thread_meta` satırı. Yalnız geçmiş ve `/sync` (lider kararı), iki yanda ikişer
geçerli evre. Yapılar ve araç bölüm 3'teki gibi (`0e726ba` ve `3ffa576`'nın kopyası). Ham dosyalar `docs/m3-runs/pair2/` (koşu başına `-history`, `-sync`, `-cpu`; atılanlar dahil; `gate.txt`).

### 4.1 Koşullar

| Kalem | Değer |
|---|---|
| Veri | Yeni tohum `yanki-seed --m3-shape` (tohum 1, M2'nin üçüncü kümesinin parametreleri, 20,1 dk): 15.050 kullanıcı, 50.000.000 mesaj, 17.303.717 kök, 50.000.000 tepki özeti, 100.000.000 `reactions` satırı, 16.632.158 `thread_meta` satırı; `AUTO_CLOSE OFF` |
| İşlemci düzeni | Üreteç 0-7, düğüm 12-23 (bölüm 3 ile aynı). **SQL 8-11'de bir iş nesnesiyle (job object) sınırlı** ve tuttu: koşunun başında ve sonunda süreç maskesi `0xF00`, SQL Server'ın kendi görüşü (`sys.dm_os_sys_info.process_physical_affinity`) `{{0,f00}}`. Bölüm 3'te SQL sınırsızdı: iki çiftin bu koşulu farklıdır |
| SQL'i bağlamanın yolu | Liderin istediği "SQL Server'ın içinden bağlama" LocalDB'de **etkisizdir**: `ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU = …` hatasız kabul edilir, `affinity_type` `AUTO` kalır, zamanlayıcılar süreç maskesinin bütününde kalır (`cpu_count` 8, Express sınırı). Dışarıdan konan süreç maskesini SQL Server bir dakika içinde geri alır (bölüm 3). İş nesnesinin yakınlık sınırını çekirdek uygular, süreç genişletemez; süreç yaşadıkça sürer. İlk deneme (SQL bağsız) durduruldu ve atıldı. Araç `de2bb23`'ten beri SQL'i böyle sınırlar ve geri okur |
| Oturum | Bu bölümün bütün koşuları yükseltilmiş (yönetici) oturumdan; oturum 2026-12-01T11:06:42Z'de yükseltilmiş doğrulandı. Önceki kurallar değişmedi (hizmet, kurulum, sistem ayarı yok) |
| Makinenin başka yükü | 500M indeks kurulumu (`yanki-seed index`, ürünün yeniden kurması) 24-31'de, çift boyunca (lider onayı). Sahibin yedi laboratuvar sanal makinesi aynı ana makinede çalışıyordu (2026-11-29'dan beri; M2'nin kümeleri ve sabahki çift sırasında da açıktılar: yeni bir koşul değil, yeni görünen bir koşul); Windows Search hizmeti. Başka bir paket 12:15 UTC'den sonra durduruldu |

### 4.2 Geçerlilik kuralı (koşulardan önce yazıldı, gün içindeki düzeltmesiyle)

Bölüm 3.2'nin kuralı, şu eklemeyle (lider onayı, 2026-12-01, bundan sonraki bütün kümelerde de geçerli): sahibin sanal
makinelerinin süreçleri (`vmmem`) ve Windows Search (`SearchIndexer`) için bir evre, böyle bir süreç ardışık iki 5 sn'lik örnekte
≥ 1 mantıksal işlemci ya da tek bir örnekte ≥ 2 kullanırsa atılır; 1–2 arasındaki tek bir örnek evreyi tutar ve burada değeriyle
yazılır. Tutulan evre tam sayılır (kaçırdığı sınır kaçırılmıştır). Öteki bütün yabancı süreçler için katı kural sürer (tek örnekte
≥ 1). Örnekleyici 12:05 UTC'den sonra ≥ 1 kullanan yabancı sürecin komut satırını (ilk 200 karakter) ve üst sürecini de yazar.
Kural çiftin iki yanına aynen uygulanır.

**Hangi denetimi kim uyguladı** (`m3-tools`, okuyucunun bulgusu üzerine eklendi; hiçbir yargıyı değiştirmez): üretecin kapısı (hız
±%1, zamanlayıcı gecikmesi, işlemci, port tükenmesi, kararlı süre) `yanki-wsload`'un kendisince uygulanır ve raporda
`invalidReasons` olarak durur; SQL maskesinin koşu sonunda tutması ve (bölüm 5'te) arama süreçlerinin sonda çalışıyor olması
`yanki-cluster load`'un denetimidir. Bölüm 3.2'nin ve bu bölümün yabancı süreç kuralı, `vmmem` ve `SearchIndexer` istisnaları,
aşağıdaki sürekli yük kuralı ve `System` kuralı hiçbir araçta yoktur: örnekleyicinin (`sample-cpu.ps1`'in izlenmeyen eski
kopyası; bizim süreçleri işlemci maskesiyle ayırıyordu) satırlarına depoya alınmamış bir yargı betiği ve elle okuma ile uygulandı.
Ham örnek satırları ve o betik depoda değildir; bölüm 3 ve 4'te pencere özetleri (`-cpu.json`) ve `gate.txt` vardır.

**Sürekli yük kuralı** (lider, 2026-12-01 akşamı): sahibin makinesindeki bir çevre birimi üreticisinin yazılımına ait arka plan
ajanı 16:54 UTC'den beri sürekli ~1,0 mantıksal işlemci kullanıyor (sabitlenmemiş, 32 mantıksal işlemciden biri; sahibin yazılımı,
sınırlanmaz). Bu tek süreç için koşu, yükü her örnekte 0,8–1,3 mantıksal işlemci arasında kaldığı sürece tutulur ve tutulan her koşu
onu ortalamasıyla listeler; 2'nin üstündeki bir örnek evreyi `vmmem`'deki gibi atar. Gerekçe: yalnız gecikmeleri artırabilir,
onun altında tutan sınır tutmuştur. Karşılaştırılan kümeler (temel ve `rev`) aynı koşulda koşar; süreç kümenin ortasında durur ya
da değişirse eksik olan aynı koşulda yeniden alınır.

Sahip bu ajanı 2026-12-01 yaklaşık 20:50 UTC'de kapattı. Kapandığı sırada süren koşular tutulur ve kapanış anıyla listelenir; ajan
geri gelirse onun için de katı kural geçer. Bu kurallardan biriyle atılan bir koşunun sayıları, mutlak bir sınırın tuttuğuna kanıt
olarak yazılabilir ("bozulma altında tuttu"); karşılaştırmada ve kaçırılan bir sınırı açıklamakta hiç kullanılmaz. Çekirdeğin
`System` sürecinin örnekleri (ölçülen süreçlerin kendi G/Ç'si, örneğin belleğe sığmayan bir indeksin okunması) listelenir ve bir
koşuyu hiç atmaz (lider, 2026-12-01); `vmmem` kendi kuralında kalır. Bir satır yalnız üç geçerli koşuyla "tuttu" olur; geçerli,
ürün kaynaklı bir kalışla ve geçerli ya da atılmış öteki her deneme aynı biçimde kaldığında "tutmadı" olur; atılmış koşular tek
başına iki yönde de karar vermez (lider, 2026-12-02).

**Sahibin sanal makinelerinin ritmi** (2026-12-01 akşamı, arama koşularında görülen): `vmmem` yaklaşık 20 dakikada bir, bir dakika
kadar 1–1,7 mantıksal işlemci kullanır (23:09:31–23:10:11 ve 23:30:53–23:31:53 UTC; öncesinde 22:00:06–22:00:36'da 2,0–2,5).
10 dakikalık bir ölçüm penceresi bu yüzden nadiren temiz çıkar. Bu makinede bir satırı yeniden alan, pencereyi bir patlamanın hemen
ardından başlatmalı ya da sanal makinelerin sahibinden o süre için kapatılmasını istemelidir.

### 4.3 Geçerlilik ve atılanlar

| Koşu | Sonuç | Neden |
|---|---|---|
| pair2-1-m2 (SQL bağsız ilk deneme, 11:28 UTC) | durduruldu, atıldı | `ALTER SERVER CONFIGURATION` etkisiz kaldı (4.1); ham dosyası kayda alınmadı |
| pair2-1-m2 | iki evre de atıldı | Geçmiş: `vmmem` 90 sn boyunca 1,3–3,7 mantıksal işlemci (11:37:28–11:39:00 UTC); `/sync`: `vmmem` ardışık iki örnekte 1,07 ve 1,13 (o saatte süreç kimliği yazılmıyordu, en temkinli okuma) |
| pair2-1-main | iki evre de atıldı | Geçmiş: `SearchIndexer` ardışık 1,88 ve 1,71; `/sync`: başka bir paketin `node.exe`'si 1,31 (katı kural). Lider o paketi 12:15 UTC'de durdurdu |
| pair2-2-m2, pair2-4-m2 (M2); pair2-2-main, pair2-3-main (main) | geçerli | 4.2'nin kuralıyla tutulan tek örnekler: `vmmem` 1,20 ve 1,08 (pair2-2-m2), 1,02 (pair2-2-main), 1,14 ve `SearchIndexer` 1,00 (pair2-3-main), 1,16 (pair2-4-m2) |

Sıra m2, main, m2, main, main, m2 oldu (bir yardımcı betik hatası art arda iki main koşusu başlattı; ikincisi geçerli main koşusu
olarak tutuldu, ardından bir M2 koşusu eklendi). Bu kurala göre atılan evre: 4 (iki koşu); sahibin sanal makineleri ve Windows
Search bütün koşularda çalışıyordu. SQL'in süreç maskesi her koşunun başında ve sonunda `0xF00`. Üretecin gecikmesi p99 0,42–0,72 ms;
her geçerli evrede 0 hata, bütün yanıtlar 200 (rampa dahil: bu çiftte rampada `/sync` 503'ü yok; yük evresi koşmadığı için tel
çifti sayılmaz).

### 4.4 Sonuçlar

Süreler ms; "en kötü" iki geçerli evrenin en kötüsü, parantezde koşu başına değerler.

| Sayı | M2 (`0e726ba`) en kötü | main (`3ffa576`) en kötü | Koşular, M2 | Koşular, main |
|---|---|---|---|---|
| Geçmiş p50 (500/sn) | 0,86 | 1,15 | 0,86 / 0,85 | 1,15 / 1,15 |
| Geçmiş p99 | 2,45 | 3,71 | 2,45 / 2,18 | 2,78 / 3,71 |
| `/sync` p50 (625/sn) | 1,59 | 2,22 | 1,51 / 1,59 | 2,22 / 2,20 |
| `/sync` p99 | 4,84 | 6,47 | 4,84 / 4,61 | 6,47 / 6,19 |
| `/sync` üst onda bir p99 | 6,30 | 8,32 | 6,30 / 5,92 | 8,32 / 7,62 |

### 4.5 Karar (tanı)

- **Geçmiş, uç biçimde main'de daha yavaş:** p50 +0,3 ms (%34), p99 +0,3–1,3 ms. M2 biçimli veride (bölüm 3) fark yoktu; uç
  biçimde her satırın eksik tepki özeti "benim tepkim" aramasını yapar, yani P20 (ag)'nin şüphesi bu veride görünür ve ölçülür.
  Mutlak değerler sınırın (geçmiş p99 50 ms) çok altındadır.
- **`/sync` main'de bölüm 3'teki kadar yavaş:** p50 +0,6 ms, p99 +1,6 ms, üst onda bir +2,0 ms; uç veri farkı büyütmez (bölüm 3:
  +0,7 / +1,5 / +2,4). İlk aday yine M3'ün `/sync` satırına eklediği alanlardır.
- Bu çift gönderim yolunu ölçmez (lider kararı: yalnız geçmiş ve `/sync`); §6'nın durdurma kuralının (send→ack yayılımı) konusu
  değildir. İki fark da tanıdır, bir satırı kapatmaz ve açmaz.

## 5. §1.3 madde 3: sıcak yol, arama rolü çalışırken (`m3-measure`)

Koşulardan önce yazıldı (2026-12-01). Sonuçlar ve geçerlilik aynı bölümün sonuna eklenir. Ham dosyalar `docs/m3-runs/item3/`
(koşu başına üretecin `-load` raporu: `base-1..3`, `rebuild-1`, `rev-1..3`, `wavediag-1`, `wavediag-m2`; atılanlar dahil).
İşlemci örnekleri ve SQL görüntüleri kayda alınmadı (süreç adları ve kimlikleri taşırlar).

### 5.1 Plan

| Kalem | Değer |
|---|---|
| Yapı | `main` `a5bc29d`, Release, `m3-measure` çalışma ağacında yeniden derlendi (araçlar dalın kendi commit'lerinden) |
| Veri | Bölüm 3'ün M2 biçimli veritabanı (15.050 kullanıcı, 50M mesaj), `AUTO_CLOSE OFF` |
| İşlemci düzeni (lider kararı) | Üreteç 0-7 (fiziksel 0-3); SQL 8-15 (fiziksel 4-7), iş nesnesiyle sınırlı, koşunun başında ve sonunda geri okunur (tutmayan koşu geçersiz); düğüm ve iki arama süreci 16-31 (fiziksel 8-15). İndeksleyicinin maliyeti bu sayılara dahildir (arama süreçleri düğümle aynı işlemcilerde). M2'nin kümeleri SQL sınırsızken koştu: mutlak sayılar M2'ninkilerle gevşek karşılaştırılır; madde 3'ün sınırı mutlaktır |
| Arama | İki `search` rolünde süreç (`yanki-cluster search up --count 2`), her biri kendi indeks dizininde, ilk açılışta indeksi SQL'den kurar; koşu boyunca canlı beslemeyi uygular, sorgu almaz. `load --search` koşunun başında ve sonunda durumlarını yazar; biri durmuşsa koşu geçersiz |
| Temel küme | M2 madde 3'ün yükü (`yanki-cluster load --search`): 15.000 istemci, `load-1k-0`'a 200 msg/s, sohbet 500 msg/s, ısınma 2 dk, kararlı 20 dk. Sınır: fan-out ve sohbet send→ack p99 < 30 ms, fan-out canlı teslim p99 < 150 ms. En az üç geçerli koşu, en kötüsü; altı denemede durur |
| `rev` kümesi | Aynı yük ve aynı süreler, üstüne `load-1k-0`'da: **sürekli** saniyede 20 tepki ve 5 düzenleme (`--reaction-rate 20 --edit-rate 5`) bütün kararlı durum boyunca; **patlama** kararlı durumun 5. dakikasında kanalın 1.000 üyesinin her biri 10 sn içinde en son mesaja bir tepki (`--react-burst-at 5m`, pencere 10 sn); **dalga** kararlı durumun 12. dakikasında istemcilerin üçte biri yeniden bağlanır (`--reconnect-at 12m`). Üç durum tek koşunun evreleridir ve ayrı raporlanır (patlama [5 dk, 5 dk 30 sn), dalga [12 dk, 13 dk), kalanı sürekli); her evrenin ack p99 < 30 ms ve fan-out canlı teslim p99 < 150 ms'si ayrı denetimdir, biri kalırsa koşu kalır. `ResyncRequired` payı ve `/changes` yükü (istek, süre, değişiklik sayısı) kaydedilir. En az üç geçerli koşu |
| Yeniden kurma sırasında | Temel kümenin koşullarında bir koşu; kararlı durumun başında arama süreçlerinden birinin dizininde `yanki search rebuild` başlar (tarama hızı sınırsız, ürünün varsayılanı). Send→ack p99 kaydedilir; sınırı aşarsa `Yanki:Search:RebuildRowsPerSecond` gerekir (P20 (ac)) |
| Her koşuda sayılan | Rampada `/sync`'i 503 alan istemci (SQL hatası 233) ve canlı tel çifti: ayrı satırda, ölçüm satırının dışında (lider karar verir) |
| Geçerlilik | Üretecin kendi kapısı (hız ±%1, zamanlayıcı gecikmesi p99 ≤ 5 ms, işlemci ≤ %80, port tükenmesi 0, kararlı ≥ 20 dk) ve 4.2'nin yabancı süreç kuralı. Üreteç kapısı 8 mantıksal işlemcide tutmazsa kayıttan önce lidere söylenir |

### 5.2 Geçerlilik (2026-12-01, 17:40–21:40 UTC)

| Koşu | Başlangıç (UTC) | Sonuç | Not |
|---|---|---|---|
| base-1, base-2, base-3 | 17:41, 18:06, 18:30 | geçerli | Ajan her örnekte 0,8–1,3 (ortalama 1,02); 4.2'nin kuralıyla tutulan tek örnekler: `vmmem` 1,12–1,62 (koşu başına 3–5), `SearchIndexer` 1,11 (base-3) |
| rebuild-1 | 18:54 | atıldı (`vmmem`) | `vmmem` 19:00:05–19:00:35 arasında ardışık altı örnekte 1,03–1,17. Sayıları "bozulma altında tuttu" olarak yazılır (4.2) |
| rev-1, rev-2 | 19:59, 20:23 | geçerli | Ajan bütün koşu boyunca 1,02; `vmmem` 1,01–1,07 tek örnekler |
| rev-3 | 20:47 | atıldı (katı kural) | Ajan kararlı durumun ikinci dakikasında kapandı (son örneği 20:51:49, 0,39–0,50'ye inerek); 20:54:04'te bu oturumun kendi masaüstü uygulaması 1,28 (katı kural). Sayıları gözlem olarak 5.5'te |
| wavediag-1 | 21:17 | tanı, kayıt değil | Ajan kapalı; `vmmem` 1,06–1,60 tek örnekler |

Her koşunun başında ve sonunda SQL'in maskesi `0xFF00` (iş nesnesi, geri okundu); iki arama süreci her koşunun sonunda çalışıyordu,
besleme gecikmesi sonda 160–307 ms. Üreteç: zamanlayıcı gecikmesi p99 1,25–2,39 ms, işlemci 8 mantıksal işlemcinin %38–44'ü, port
tükenmesi 0. Her koşuda 15.000 istemcinin hepsi rampada `/sync`'i tamamladı (rampada 503 yok). Canlı tel çifti: temel ve
yeniden kurma koşularında 0; `rev` koşularında 1, 8, 2 (hepsi dalga evresinde, M2'nin kaos kaydının izin verdiği aralıkta).
`rev` koşularından önce iki arama sürecinin de hazır olduğu, bekleyen kuşak ve yeniden kurma olmadığı denetlendi (lider kuralı:
`rev` temel kümenin durumundan başlar).

### 5.3 Temel küme

Süreler ms, send→ack ve canlı teslim p99.

| Sayı | Sınır | base-1 | base-2 | base-3 | En kötü |
|---|---|---|---|---|---|
| Fan-out ack | < 30 | 2,18 | 8,82 | 7,93 | **8,82** |
| Sohbet ack | < 30 | 5,22 | 11,21 | 10,49 | **11,21** |
| Fan-out canlı teslim | < 150 | 5,37 | 11,45 | 10,58 | **11,45** |
| Sohbet canlı teslim | – | 5,46 | 12,27 | 11,56 | 12,27 |
| En yavaş alıcı (fan-out) | – | 7,06 | 14,67 | 14,20 | 14,67 |

Kuyruk taşması, düşen çerçeve, `ResyncRequired`, `RATE_LIMITED`: üçünde de 0. **Madde 3 arama rolü çalışırken tutar.**

### 5.4 Yeniden kurma sırasında (rebuild-1, atıldı; bozulma altında tuttu)

`yanki search rebuild` kararlı durumun başında (18:57:32 UTC) arama süreci 0'da başladı, 19:57:35'te bitti: yaklaşık 56M satır
60 dakikada (tarama 3.511 sn, yetişme 92 sn). Koşunun 20 dakikası boyunca: fan-out ack p99 5,93, sohbet ack 8,62, fan-out canlı
teslim 8,74, en yavaş alıcı 11,89 ms; taşma, `ResyncRequired` ve `RATE_LIMITED` 0. Koşu 4.2'nin `vmmem` kuralıyla atıldı ve yeniden
alınmadı (lider): bozulma yalnız gecikmeyi artırabilir, sınır onun altında tuttu. **P20 (ac): `Yanki:Search:RebuildRowsPerSecond`
gerekmiyor**; sınırsız tarama bu düzende sıcak yolu sınırın çok altında bırakır.

### 5.5 `rev` kümesi: tutmadı, ürün kaynaklı

Evre başına p99 (ms). Sürekli = dalga ve patlama dışındaki kararlı durum (1.110 sn), patlama [5 dk, 5 dk 30 sn), dalga
[12 dk, 13 dk).

| Evre, sayı (sınır) | rev-1 | rev-2 | rev-3 (atıldı, gözlem) |
|---|---|---|---|
| Sürekli: fan-out / sohbet ack (< 30) | 6,71 / 9,02 | 5,90 / 7,54 | 5,07 / 6,84 |
| Sürekli: tepki / düzenleme ack | 7,60 / 8,30 | 7,17 / 8,78 | 6,64 / 8,10 |
| Sürekli: fan-out canlı teslim (< 150) / değişiklik canlı teslim | 9,23 / 10,04 | 7,99 / 9,18 | 7,40 / 8,52 |
| Patlama: fan-out / sohbet ack | 8,58 / 8,46 | 5,04 / 5,78 | 4,50 / 5,93 |
| Patlama: tepki ack / değişiklik canlı teslim | 24,58 / 24,02 | 6,46 / 8,17 | 7,49 / 8,54 |
| **Dalga: fan-out / sohbet ack** | **3.885 / 2.177** | **3.013 / 2.171** | 3.754 / 3.109 |
| Dalga: fan-out canlı teslim | 3.887 | 3.033 | 3.762 |
| Dalga: tepki / düzenleme ack | 3.412 / 3.764 | 2.429 / 2.654 | 3.568 / 4.088 |
| `ResyncRequired` (hepsi dalgada, hepsi kapsamlı) | 518 | 558 | 602 |
| Kuyruk taşması / düşen çerçeve | 1 / 257 | 2 / 514 | 1 / 257 |
| `RATE_LIMITED` (ws) | 945 | 797 | 842 |
| Yeniden bağlanma: `ReplayComplete` p99 / en çok | 14.295 / 14.600 | 15.000 / 16.451 | 12.591 / 14.399 |
| `/changes` okumaları: istek / mesaj / p99 | 444 / 35.606 / 4.407 | 424 / 30.804 / 2.519 | 402 / 29.201 / 4.284 |

Sürekli ve patlama evreleri üç koşuda da sınırın çok altında; dalga evresi üçünde de kalır. **Karar: madde 3'ün `rev` satırı
tutmadı, ürün kaynaklı.** Karar iki geçerli koşuya (rev-1, rev-2) dayanır: "tutmadı" için ürün kaynaklı iki geçerli kalış yeter,
üç geçerli koşu yalnız "tuttu" için gerekir; bu gece başka `rev` koşusu alınmadı (lider). Dalgada yeniden bağlanan istemcilerin
yetişme okumaları (önce kaldığı yerden sürdürme okuması, sonra `/sync`) SQL'in işlemcilerini yaklaşık 16–17 sn doyurur ve bütün
istemcilerin gönderimleri onların arkasında bekler (`LCK_M_U`, zamanlayıcı yol vermeleri); aynısı `rev` trafiği olmadan da olur
(5.6); M2'nin kapanış yapısında aynı dalga SQL'i doyurmaz ve koşu geçer (5.7).

### 5.6 Dalga tanısı (wavediag-1, 21:17–21:40 UTC; tanı, kayıt değil)

Temel yük ve yalnız dalga (`--wsload:reconnect-at 12m`, `rev` trafiği yok), aynı yapı ve aynı düzen. Koşu dalga yüzünden kalır:
whole-run fan-out ack p99 100,9 ms, `ReplayComplete` en çok 18.517 ms, `RATE_LIMITED` 86.

- **Gönderene göre ayrım** (üretecin `waveSplit`'i, dalganın dakikası): fan-out ack p99 dalganın kopardığı gönderenlerde 2.181,
  ötekilerde 2.019 ms; sohbet 2.086 ve 2.601 ms. Bekleme gönderenin kendi yeniden bağlanmasından değil, ortak bir kaynaktan gelir.
- **Üretecin dağıtımı:** kopan istemci 0–2 sn tekdüze rastgele bekleyip yeniden bağlanır; üretecin zamanlayıcı gecikmesi dalgada en
  çok 90 ms (koşunun p99'u 1,79 ms). Dalga, üretecin kendi yayılımıyla 2 sn'ye yayılmış 5.000 bağlantıdır.
- **SQL:** SQL'in 8 mantıksal işlemcisi 21:32:24–21:32:39 arasında 16 saniye boyunca ≥ %90 dolu (saniyelik örnek). Dalgadan 8 sn önce
  ve 150 sn sonra alınan iki `sys.dm_exec_query_stats` / `sys.dm_os_wait_stats` görüntüsünün farkı (kümenin kendi örneğinde):
  sürdürme okuması (`@reads` JSON'lu toplu okuma) 6.304 yürütme, yürütme başına 13,2 ms işlemci ve 2.088 mantıksal okuma (toplam
  83 sn işlemci, iki görüntü arasındaki SQL işlemci süresinin %66'sı); `/sync` okuması 5.479 yürütme, 4,27 ms ve 2.511 okuma (23 sn);
  gönderimin dört ifadesi birlikte 104.819 yürütme, yürütme başına 0,17 ms işlemci. Bekleme farkları: `LCK_M_U` 328 sn
  (2.695 bekleme), `SOS_SCHEDULER_YIELD` 241 sn, `PAGEIOLATCH_SH` 228 sn (281.194 bekleme).
- **Sunucunun sayaçları** (düğümün döküm dosyası): `ResyncRequired` nedene göre `replay_buffer` 305, `replay_plan` 172,
  `queue_overflow` 1, `replay_abandoned` 1 (toplam 479). Tek kuyruk taşması bir bağlantının tek bir konuşmaya ait giden kuyruğudur
  (`scope=conversation`, olay 1100 `ConversationOverflow`, 21:32:26 UTC, dalgadan 3 sn sonra): o konuşmanın 257 çerçevesi düştü ve
  bağlantıya konuşma çapında yeniden eşitleme istendi; konuşmanın kimliği günlüğe yazılmıyor (yakalanmadı). `RATE_LIMITED`'in
  kaynağı istek kuyruğu bütçesidir (`budget=request_queue`, 86).
- **Yakalanmayanlar:** sunucunun dakika serileri ve SQL'in istek yuvası beklemeleri.
- **Düzeneğin payı (olgu olarak, kararı yumuşatmaz):** SQL 8 mantıksal işlemciyle (fiziksel 4 çekirdek) sınırlıdır. Örnek LocalDB'dir
  (SQL Server 2025 Express): arabellek havuzu Express sınırında, 1.410 MB'ta (`bufferPages` 180.424 sayfa, koşunun başında ve
  sonunda; dalga tanılarından sonra `sys.dm_os_buffer_descriptors` 1.409 MB); veritabanının kullanılan sayfaları 18,3 GB'tır. `PAGEIOLATCH_SH`'nin 228 sn'si dalganın okumalarının bir kısmının
  fiziksel olduğunu gösterir; Standard/Enterprise sürümlü ve belleği bol bir üretim sunucusunda bu pay küçülür, işlemci payı
  (sürdürme okumasının yürütme başına 13 ms'si) kalır.

### 5.7 Aynı dalga M2'nin kapanış yapısında (wavediag-m2, 21:47–22:11 UTC; tanı, kayıt değil)

M2'nin kapanış yapısı (`0e726ba`), aynı veritabanı, aynı yük, dalga kararlı durumun 12. dakikasında, aynı gönderen ayrımı (üretece
yalnız `waveSplit` eklendi, ürün kodu M2'nin) ve aynı iki SQL görüntüsü (dalgadan 8 sn önce ve 150 sn sonra). SQL aynı iş nesnesiyle
`0xFF00`'da (sonda geri okundu). Farklar: M2'de arama rolü yok, arama süreçleri çalışmadı; `vmmem` 22:00:06–22:00:36'da 2,0–2,5
mantıksal işlemci kullandı (dalgadan 2 dk önce; 4.2'ye göre atılırdı, yalnız M2'nin sayılarını kötüleştirebilir), dalganın dakikasında
yok.

| Sayı | main (wavediag-1) | M2 (wavediag-m2) |
|---|---|---|
| Sürdürme okuması: yürütme / yürütme başına işlemci / mantıksal okuma | 6.304 / 13,2 ms / 2.088 | 62 / 0,89 ms / 389 |
| `/sync` okuması: yürütme / işlemci / okuma | 5.479 / 4,27 ms / 2.511 | 5.000 / 2,05 ms / 2.096 |
| Gönderim ekleme ifadesi: yürütme / işlemci / okuma | 104.819 / 0,072 ms / 13,4 | 104.869 / 0,068 ms / 13,4 |
| Gönderimin dört ifadesi birlikte, yürütme başına işlemci | 0,17 ms | 0,16 ms |
| İki görüntü arasında SQL işlemci süresi | 126 sn | 29 sn |
| SQL'in ≥ %90 dolu olduğu saniye | 16 | 0 |
| Bekleme farkı: `LCK_M_U` / `SOS_SCHEDULER_YIELD` / `PAGEIOLATCH_SH` | 328 / 241 / 228 sn | 0 / 1,3 / 34 sn |
| Dalganın dakikasında fan-out ack p99, kopan / öteki | 2.181 / 2.019 ms | 23,0 / 33,1 ms |
| Dalganın dakikasında sohbet ack p99, kopan / öteki | 2.086 / 2.601 ms | 20,6 / 34,6 ms |
| `ResyncRequired` (sunucu, nedene göre) | 479 (`replay_buffer` 305, `replay_plan` 172, `queue_overflow` 1, `replay_abandoned` 1) | 0 |
| Kuyruk taşması / düşen çerçeve / `RATE_LIMITED` | 1 / 257 / 86 | 0 / 0 / 0 |
| `ReplayComplete` p99 / en çok | 17.056 / 18.517 ms | 2.056 / 2.175 ms |
| Sunucuda yeniden oynatma süresi p99 / en çok | 16.384 / 17.652 ms | 108 / 189 ms |
| Koşunun bütünü: fan-out / sohbet ack p99 | 100,9 / 22,1 ms (kaldı) | 7,36 / 10,09 ms (geçti) |

M2'nin 62'si sayım değildir: iki yapının yeniden oynatma yolu aynıdır (boş olmayan her `Hello` önce bir sınır okuması yapar) ve M2'nin
düğümü 5.000 yeniden oynatmada 5.632 SQL gidiş-dönüşü sayar (main 4.992'de 6.555). Görüntülerde her yapıda `@reads`'li tek bir önbellek
girdisi var (tek imza, `nvarchar(max)`; ayrı uzunluk imzası yok); M2'ninki dalgadan önceki görüntüde hiç yok ve dalganın sonunda
62 yürütmeyle duruyor, yani girdi dalga sırasında önbellekten düşüp yeniden derlenmiş, önceki yürütmelerinin sayaçları onunla
gitmiş (girdinin `creation_time`'ı alınmadı). M2'nin sürdürme okuması için toplam işlemci yakalanmadı; 0,89 ms / 389 okuma son 62
yürütmenin ortalamasıdır, iki görüntü arası toplam işlemci (29 sn) düşen yürütmeleri içermez. Düğümün kendi sayaçları farkı yine
gösterir: yeniden oynatma süresi p50 main'de 4.871 ms, M2'de 11 ms; okuma eşzamanlılık sınırında bekleme p99 main'de 11.585 ms,
M2'de 49 ms. `/sync` okuması iki yapıda da çağrı başına tek ifade ve tek girdidir (main 5.479, M2 5.000 yürütme pencere içinde;
main'deki 479'luk fazla, 479 `ResyncRequired`'la aynı sayıdadır; sonrasındaki `/sync` olması olası, ayrı sayılmadı).

M2'de dalga SQL'i doyurmaz ve koşu geçer. Fark sürdürme okumasındadır: main'de yeniden bağlanan her istemci için yaklaşık bir kez
(6.304 yürütme, 5.000 yeniden bağlanma) ve yürütme başına 13 ms işlemciyle koşar; M2'de aynı sayıda koşar ama SQL'i doyurmaz. `/sync` okuması main'de
yürütme başına iki kat işlemci harcar (4.2'deki `/sync` farkıyla aynı yönde). Gönderim ifadeleri iki yapıda aynıdır; main'deki
gönderim gecikmesi onların kendi maliyetinden değil, doymuş SQL'de beklemekten gelir.

## 6. §1.3 madde 7: web bütçeleri (2026-12-01, `m3-measure`)

`clients/tools/web-perf` olduğu gibi (lider kararı; betikte değişiklik yok), `--feature-level 3 --variants fix`: betiğin kendi statik
sunucusu ve WebSocket yerine geçen sayfa içi taklit (Hello'ya düzey 3'lük Welcome, ardından ReplayComplete, sonra sessiz), yerel
depoda 500 konuşma × 200 mesaj, 100.000 mesajlık bir konuşma ve 4.000 mesaj geride ilk okunmamışı olan 5.000 mesajlık bir konuşma;
mesajların üçte biri thread yanıtı. **Okuma kuralları:** bu sınırlar istemci tarafı satırlarıdır; soğuk açılış sayfanın HTML'inin
gelişinden sayılır (yeni tarayıcı sürecinin bazı koşularda istekten önce ~950 ms beklemesi tarayıcınındır, betiğin README'si);
gerçek düğümlü yol akış takımında sınanır. Kapı doğal hızdadır, beş koşunun ortancası; 4× işlemci kısıtlaması ayrıca kaydedilir.
Ham çıktı `docs/m3-runs/web/`.

### 6.1 Koşullar

| Kalem | Değer |
|---|---|
| Yapı | `main` `a5bc29d`'nin web uygulaması, betiğin yaptığı üretim derlemesi (Vite, `apps/web/e2e/rig/web-build.ts`) |
| Tarayıcı | Kurulu Microsoft Edge 158.0.4370.45, `playwright-core` ile yeni headless, GPU bileşimi, `--disable-gpu-vsync --disable-frame-rate-limit`, 1920×1080, ölçek 1; Node 24.16.0 |
| Makine | 16 çekirdek / 32 mantıksal işlemci, ayrık GPU; ölçüm (Node, Edge ve alt süreçleri) 0-23'e sınırlı; 500M indeks kurulumu 24-31'de sürüyordu; başka paket durdurulmuştu (bayrak); sahibin sanal makineleri açıktı (4.2'nin kuralına göre tek örnekler: `vmmem` 1,04 ve 1,09) |
| Zaman | 12:59–13:02 UTC, 5 koşu doğal + 5 koşu 4× |

### 6.2 Kanal geçişi ölçüsü (lider kararı) ve ikinci küme

Lider §6'nın tanımını netleştirdi: "diskten ≤ 120 ms" satırının ölçüsü, o yerel depoyla soğuk açılıştan sonra mesajları henüz
bellekte olmayan bir konuşmanın ilk açılışıdır (yol değişiminden görünen son, yani en yeni satırın boyanmasına); "bellekten ≤ 50 ms"
satırınınki aynı konuşmaya ikinci geçiştir. Betiğin "konuşma geçişi" ölçüsü zaten ilkidir: her koşu yeni bir tarayıcı sürecidir ve
ilk açılan konuşmadan sonra koşu başına beş farklı konuşmaya geçer (beş koşuda 25 farklı konuşma; uygulama konuşmaların mesajlarını
önceden yüklemez). Betiğe (liderin istisnası) yalnız ikincisi eklendi: aynı beş konuşmaya yeniden geçiş, koşu başına ortanca
(`clients/tools/web-perf/measure.mjs`, 17 satır; aynı komutla tekrarlanır). Ölçüm aynı koşullarda 13:06–13:09 UTC'de yeniden alındı
(`--skip-build`, aynı derleme); kayıtlı küme budur (`docs/m3-runs/web/web-perf-2026-12-01-b.txt`), ilk küme (12:59) yanında durur ve
aynı sonucu verir. İkinci kümede sahibin sanal makineleri 13:07:19–13:07:45'te iki sanal makine aynı anda 1,0–1,26 mantıksal işlemci
kullandı (ilk doğal koşular); ortanca kuralı bu koşuları atmaz, burada yazılır.

### 6.3 Kayıtlı küme: yeniden alım (17:35–17:38 UTC, düzeltilmiş ölçü)

Liderin sözüyle: `main` `cd89230`'ün betiği (geçiş ve yeniden ziyaret yalnız gezinmeden önce DOM'da olmayan bir listenin satırını
sayar; ilk okunmamışta açılış da; 100k açılışı, atlama, soğuk açılış, gönderim ve kaydırma değişmedi), aynı derleme (`deaddec`'in
web uygulaması; `cd89230`'dan sonra web'de değişiklik yok), tarayıcı ve alt süreçleri **sınırsız**, makinede bizim başka hiçbir
şeyimiz yoktu (500M kurulumu bitmişti, arama süreçleri ve SQL örnekleri durdurulmuştu), başka paket yoktu, bayrak açıktı. Yabancı
yük: sahibin makinesindeki bir çevre birimi üreticisinin yazılımına ait arka plan ajanı koşu boyunca sürekli ~1,0 mantıksal işlemci (16:54 UTC'den beri; aşağıdaki sürekli yük kuralı); `vmmem` tek
örnekte 1,16. **Bu küme kayıttır; 6.2'nin iki kümesinin bütün sayıları onun yerine geçmiştir.** Ham çıktı
`docs/m3-runs/web/web-perf-2026-12-01-c.txt`.

| Bütçe (§1.3 madde 7, §6) | Sınır | Doğal hız (beş koşunun ortancası, en az–en çok) | Sonuç | 4× (kayıt) |
|---|---|---|---|---|
| İlk yükleme paketi, gzip (`apps/web` `size`) | ≤ 250 KB | 235,12 KB | **tutuyor** | – |
| HTML gelişi → konuşma listesinin yerel depodan ilk satırı | ≤ 500 ms | 352 (313–361) | **tutuyor** | 1.029 (1.012–1.060) |
| Soğuk açılış → yazmaya hazır | ≤ 1,5 sn | gezinmenin başından 1.383 (409–1.390); HTML gelişinden zaman çizelgesinin ilk satırı 404 | **tutuyor** | 1.364 gezinmeden |
| Kanal geçişi diskten: mesajları bellekte olmayan konuşmanın ilk açılışı → en yeni satır | ≤ 120 ms | 60,8 (koşu ortancaları 66,9 / 61,2 / 58,4 / 60,8 / 59,2) | **tutuyor** | 158 (155–165) |
| Kanal geçişi bellekten: aynı konuşmaya yeniden geçiş → en yeni satır | ≤ 50 ms | **56,9** (62,0 / 56,5 / 56,9 / 56,8 / 57,6) | **tutmuyor** | 152 (150–155) |
| 100k konuşmada 60 fps (yukarı kaydırma 6 sn, 5.000 px/sn) | 60 fps | teslim edilen 60 Hz kare %100 (100–100); p99 kare 17,9 ms; en uzun 19,6; zıplama 0 px | **tutuyor** | %96,4; zıplama 414 px |

Ek sayı (satırın ölçüsü değil): 100k mesajlık konuşmanın ilk açılışı → en yeni satır 116 ms (112–122); 4×'te 261. Öteki ölçüler
(doğal / 4×): gönderim → bekleyen satır 50 satırlık pencerede 10,1 / 53,5 ms, büyümüş pencerede 36,8 / 145 ms; `seq`'e atlama
62,1 / 124 ms; 4.000 geride ilk okunmamışta açılış 244 / 535 ms; basılabilir tepki çipleri her koşuda 6.

### 6.3a Geçiş ölçüsünün tanısı (21:10–21:15 UTC, kayıt değil)

Lider isteği: tanı koşularındaki 26–30 ms ile kayıttaki 56,9 ms'nin koşulları ayrılsın. Aynı betik (`cd89230`), aynı derleme, doğal
hız, beşer koşu; makinede bizim başka hiçbir şeyimiz ve hiçbir yabancı süreç (≥ 1 mantıksal işlemci) yoktu; sahibin arka plan
ajanı 20:50 UTC'den beri kapalıydı, bu yüzden (a) 6.3'ün kümesinin ajansız beşinci veri noktasıdır.

| Koşul | İlk açılış, ortanca (koşu ortancaları) | Yeniden ziyaret, ortanca (koşu ortancaları) |
|---|---|---|
| (a) sınırsız, 6.3 gibi | 61,3 (66,6 / 61,3 / 61,4 / 58,3 / 61,3) | 58,4 (59,7 / 56,7 / 59,7 / 58,0 / 58,4) |
| (b) tarayıcı ve alt süreçleri 0-15'te bir iş nesnesinde | 57,2 (56,6 / 59,3 / 57,2 / 56,6 / 58,7) | 56,3 (55,7 / 56,3 / 57,4 / 56,0 / 57,4) |
| (c) aynısı 16-31'de | 60,3 (61,2 / 60,3 / 60,8 / 58,1 / 58,8) | 57,9 (55,3 / 59,2 / 56,2 / 57,9 / 58,3) |
| (d) sınırsız, her ölçülen gezinmeden hemen önce sayfanın ana iş parçacığı ~40 ms meşgul (geçici kopya, izlenen araç değişmedi: `measure.mjs`'in iki `window.__perf.open` çağrısı, ilk açılış ve yeniden ziyaret, önce 40 ms'lik bir `performance.now()` bekleme döngüsü çalıştıran bir işleve sarıldı; kopya depoya alınmadı) | 59,0 (58,3 / 59,8 / 59,0 / 58,1 / 60,9) | 59,0 (58,5 / 59,1 / 59,0 / 59,1 / 57,7) |

Hiçbir koşul 26–30 ms vermedi: dört koşul ve iki ölçü 55–67 ms içindedir; işlemci yarısı, ana iş parçacığının boşta başlaması ve
ajanın yükü farkı açıklamaz.

### 6.4 Karar

- Doğal hızda paket, liste (352 ms), yazmaya hazır (1,38 sn), diskten geçiş (60,8 ms) ve 100k'da kare bütçesi **tutuyor**.
- **Bellekten geçiş (≤ 50 ms) tutmuyor: 56,9 ms** (beş koşunun beşi 56,5–62,0). Üründe yeniden ziyaret ilk açılışla aynı yolu
  izler (yeni zaman çizelgesi penceresi, yerel depodan okuma; lider); iki ölçü burada 4 ms içindedir. Liderin tanı koşuları (0-15'e
  sınırlı, başka işle) 26–30 ms verdi; bu sessiz makinede iki katıdır, fark ayrıştırılmadı. Sonrası liderin kararıdır.
- 4× kısıtlamada liste, geçişler ve yukarı kaydırmadaki zıplama sınırların dışındadır (kayıttır, kapı değildir).

## 7. §1.3 madde 4: arama (`m3-measure`)

Koşulardan önce yazıldı (2026-12-01). Sonuçlar aynı bölümün sonuna eklenir. Ham dosyalar `docs/m3-runs/search/` (koşu
başına `-search` ve yanındaki yükün `-load` raporu: `s3-1..3`, `d50-lag`, `d50-rebuild`; `d50-kill-search`). İstek başına
satırlar kayda alınmadı.

### 7.1 Veri ve indeks

- **Kimlikler SQL'de, mesajlar yalnız indekste.** Express LocalDB bir veritabanını 50 GB'ta sınırlar; 500M mesaj sığmaz.
  `yanki-seed run --index-only` (tohum 1): 50.021 kullanıcı (50.000 olağan; 20 "ağır" kullanıcı 10.000–20.000 üyelikle, eşit
  aralıklı; 1 kullanıcı 20.001 üyelikle, kapsam sınırının 422'si için), 511.835 konuşma (399.813 DM, 100.000 grup, 12.022 kanal,
  bunların 20'si 1.000, 2'si 5.000 üyeli), 2.573.461 üyelik; her konuşmanın `last_seq`'i planlanan mesaj sayısıdır (Zipf 0,9,
  konuşma başına en çok 2M, 500.000.000 toplam, 365 gün). Olağan kullanıcının üyelikleri: en az 18, ortanca 43, p90 56, p99 100.
  Sessions tohumun sırrından türetilir.
- **İndeksi ürünün kendisi kurar.** `yanki-seed index`, ürünün `SearchRebuilder`'ını (biçim 3, yerleşik imleç, `current`,
  besleme durumu ve yeniden kurma kaydı ürünündür) `messages` yerine üretilen mesajları okuyan bir okuyucuyla çalıştırır;
  yakalama adımı ve sonraki canlı besleme SQL'i okur. Mesaj `i` zaman sırasındaki i'nci mesajdır: konuşması kalan mesaj sayısıyla
  orantılı çekilir (her konuşma tam `last_seq`'inde biter), gövdesi arama ön çalışmasının `RealisticText`'i (tohum, konum),
  göndereni konuşmanın bir üyesi, kimliği zamanın milisaniyesi ve konumla UUIDv7 düzeninde. Zaman: tohumun çapasından 365 gün
  öncesinden bir saat öncesine eşit aralıklı.
- Canlı mesajlar (saniyede 700, madde 3'ün yükü) ürün üzerinden SQL'e yazılır ve beslemeyle indekse girer.

### 7.2 Sorgu karışımı (koşulardan önce, indeksin kendisinden)

`yanki-searchbench product-mix` indeksin katlanmış alanından (`x`) belge sıklığına göre sözcük seçer ve sorguları kullanıcının
yazdığı gibi yazar; ağırlıklar koşudan önce: tek terim %10 / %1 / %0,1 / %0,01 / %0,001 sıklıkta (1,5 / 1,5 / 1 / 1 / 1), çekimli
sözcük (kök eşleşmesi, 1), iki terim (1), dört terim (0,5), 16 terim (0,25), iki ve üç sözcüklü öbek (0,75 / 0,5), %1'lik ve %10'luk
sözcüğün yazım hatası (0,75 / 0,5; yazım toleranslı ikinci sorgu), `in` süzgeçli (1), `from` süzgeçli (1), son 30 gün (`after`,
0,75), sonraki sayfalar (2. sayfa 0,5; 5. sayfa 0,25: her sayfa ayrı istek). Seçilen metinler karışım dosyasıyla birlikte buraya
yazılır. Kullanıcılar: sorguların %10'u 20 ağır kullanıcıdan, kalanı olağan kullanıcılardan düzgün rastgele; aşırı kullanıcı
30 sn'de bir sorar ve 422 almalıdır.

Seçilen metinler (`docs/m3-runs/search/mix.json`, 2026-12-01 21:45 UTC, koşulardan önce; indeks 500.000.000 belge): %10 `daha`
(48.825.593 belge), %1 `https` (4.998.793; bağlantı adreslerinden gelen bir sözcük), %0,1 `zamani` (499.928), %0,01 `kaar` (52.150),
%0,001 `amlak` (5.000); çekimli `müşteride` (katlanmış biçimi 2.031.774 belgede); `daha https`; `daha https bir tamam`; 16 terim
`bir tamam için the ile çok ama var daha evet şimdi yok and olarak gibi sonra`; öbekler `"bir var"`, `"https intranet corp"`;
yazım hataları `htps`, `daa`; `https` + `in`; `daha` + `from`; `https` + son 30 gün; `daha` 2. ve 5. sayfa.

### 7.3 Ölçüm

- İstemci `yanki-wsload search`: açık döngü saniyede 20, gecikme sorgunun planlanan anından HTTP yanıtının son baytına (yetki
  okuması ve düğümler arası atlama dahil); üreteç 0-7'de. Raporun yüzdelikleri yalnız 200 dönen isteklerindir: 503, başarısız ve
  zaman aşımına uğrayan istekler yüzdeliğe girmez, yanında `failed` ve `statuses` olarak sayılır (`m3-tools`'ta okuyucunun
  bulgusu üzerine yazıldı; aşağıdaki sayılar ve yargılar bu kuralla alındı ve değişmedi). Yeniden alımdan itibaren yüzdelikler
  her isteği kendi süresiyle sayar (P20 (gs), karar 2; 200'lerin yüzdelikleri raporda `only200` altında); aşağıdaki sayılar eski
  kuralla alındı. Isınma 1 dk, kararlı 10 dk; en az üç geçerli koşu, en kötüsü.
  Rapor: bütün, sorgu başına, üyelik onda birlikleri (olağan kullanıcıların üyelik sayısına göre) ve ağır kullanıcılar ayrı satırda.
- Aynı anda `yanki-cluster load` madde 3'ün yükü (700 msg/s) aynı api düğümüne; indeks canlı beslenir. Düzen: üreteç 0-7, SQL 8-15
  (iş nesnesi), api düğümü ve tek arama süreci 16-31; arama süreci kendi indeks dizininde, mesh açık (`search up --mesh on`).
- `RefreshIntervalMs` ürünün varsayılanı (500). Başka bir değer yalnız gecikme ya da p99 kalırsa ve önceden söylenerek denenir.
- İndeks boyutu, belleğe sığan payı (indeks baytları / makinenin belleği ve arama sürecinin çalışma kümesi), disk sınıfı (NVMe) ve
  başlangıç maliyeti (açılış, ısınma; `WarmUpLimitSeconds`'a ulaşıp ulaşmadığı, olay 3621/3622) kaydedilir.

### 7.4 Seçim kuralının yeniden uydurulması (bir kez; kayıt değil, ürün sabitleri için)

1. Aynı api düğümü ve arama süreci, yük yok; arama süreci `Yanki:Logging:MinimumLevel=Debug` ile (olay 3503: biçim, tahminler,
   kesimler, aramalar, okunan posting'ler, adaylar, sonuçlar, süre).
2. İki geçiş, aynı istemci tohumuyla (aynı kullanıcı–sorgu dizisi): `Yanki:Search:ForceFilterForm=term`, sonra `=conversation`;
   saniyede 2 sorgu (istekler üst üste binmez; günlük satırı istemcinin isteğine zamanla eşlenir), her biri 10 dk.
3. Uydurma: terim biçimi süre_µs = a · kapsam + b · posting (kapsam = kullanıcının üyelikleri); konuşma biçimi süre_µs =
   c · arama + d · okunan görünür belge; negatif olmayan en küçük kareler. Hücreler: a, b, c, d (eski değerler 0,025 / 0,254 /
   0,425 / 0,206), her uydurmanın göreli artığı.
4. Denetim: aynı (kullanıcı, sorgu) çiftinde iki biçimin ölçülen süresi; yeni sabitlerle kuralın seçtiği biçimin daha hızlı olduğu
   çiftlerin payı ve yanlış seçimlerde kaybedilen sürenin p99'u; eski sabitlerle aynı iki sayı.
5. Sabitleri ürüne yazmak liderin işidir (`QueryPolicy.cs`, `FormSelection`); kayıtlı koşular yazılmış sabitlerle mi eskilerle mi
   koştu, burada söylenir.

**Sonuç (2026-12-01, 22:13–22:35 UTC, 500M indeks, tek arama süreci, yük yok).** İki geçiş: 1.338 ve 1.498 yürüyüş (olay 3503).
Geçiş başına 1.326 istek; terim biçimine zorlanınca 154'ü, konuşma biçimine zorlanınca 19'u api düğümünün 2 sn'lik sorgu süresinde
503 aldı. Yürüyüş yine de günlüğe yazılır, süresi 2 sn'de kesilir.

- **Planlanan uydurma kullanılamaz.** İstekleri zamanla eşlemek, üst üste binen isteklerde (yavaş terim yürüyüşleri 2 sn'ye kadar
  sürer) yürüyüşü tek isteğe bağlayamaz. Terim geçişinde tek yürüyüşle eşlenen 200'lü istek 422'dir; dışarıda kalanlar tam da yavaş
  durumlardır. Bu örnekle uydurma: terim a = 0,852, b = 0,277 (göreli artık 0,39); konuşma c = 0,130, d = 0,839 (0,55). Denetimde
  yeni sabitler 393 çiftin %95,4'ünde doğru biçimi seçer (kayıp p99 20,5 ms), eskiler %99,2'sinde (p99 0, en çok 38 ms).
- **Zamandan bağımsız eşleme.** Her yürüyüş iki tahmini de (eski sabitlerle) yazar. İndeks değişmediğinde aynı (kullanıcı, sorgu,
  sayfa) iki geçişte aynı iki sayıyı verir, yani yürüyüşler geçişler arasında bu çiftle eşlenir: 1.322 çift, yavaşlar dahil.
  Eski kural 1.322 çiftin %97,1'inde hızlı biçimi seçer; yanlış seçimlerin kaybı p99 11,5 ms, en çok 48 ms, toplam 0,38 sn.
  Gerçek / tahmin oranının ortancası terim biçiminde 1,6, konuşma biçiminde 14,5'tir: konuşma tahmini mutlak olarak çok düşüktür
  ama seçimi karşılaştırma verdiği için kural çoğunlukla doğru seçer.
- **Konuşma tahminini f katıyla ölçekleyince** (terim aynı) doğru pay ve kayıp p99: f = 0,5 → %93,8 / 19,7 ms; 1 → %97,1 /
  11,5 ms; 2 → %97,9 / 4,6 ms; 4 → %97,0 / 9,1 ms; 9 → %97,0 / 9,9 ms. En büyük kayıp 1 ve 2'de 48 ms, 4 ve 9'da 19 ms.
- **Öneri:** eski sabitler 500M'de yeterlidir. Konuşma sabitlerini (`SeekMicros`, `VisibleMicros`) iki katına çıkarmak kayıp
  p99'unu 11,5 ms'den 4,6 ms'ye indirir; bu küçük bir kazançtır. **Karar (lider):** mevcut sabitler kalır; iki konuşma sabitinin iki katı
  aday olarak kaydedilir, uygulanmaz. Kayıtlı koşular ürünün mevcut sabitleriyle koştu.

### 7.5 Gecikme, düzenleme ve silme, yeniden kurma, düğüm öldürme (SQL'in tuttuğu boyutta: bölüm 3'ün 50M'lik veritabanı)

- Düzen 5.1'deki gibi; iki arama süreci mesh açık (sorgu alır). Madde 3'ün yükü sürerken `yanki-wsload search` sondası: bir
  kullanıcı bir gruba rastgele, eki olmayan bir sözcük taşıyan mesaj gönderir; Ack'ten sonra sondanın kullanıcıları (her biri kendi
  arama bütçesinde) `q=sözcük&in=konuşma`'yı 125 ms'de bir sorar; mesaj sonuçta görünene kadar (yeni), düzenlenip eski sözcük onu
  bulmayana kadar (düzenleme-eski) ve yeni sözcük bulana kadar (düzenleme-yeni), silinip yeni sözcük bulmayana kadar (silme).
  Süre Ack'in gelişinden (commit ondan öncedir) değişikliği gösteren yanıta; çözünürlük 125 ms. Sınır p99 ≤ 2 sn. Ürünün kendi
  `search.feed_lag_ms`'i (dakikalık, `metrics_1m`) yanına yazılır. Tür ve geç satır ayrımı (`yanki.search.feed_lag` `kind`, `yanki.search.feed_late_rows`) arama süreçlerinin koşu dökümünden okunur
(lider, `main` `13688d0`: döküm artık Search ölçerini de dinler; arama adımının ve adım 2'nin yapısı bu commit'ten sonraki
`main`'dir). Satırın ölçüsü istemci tarafındaki sondadır; döküm ve `metrics_1m` üçüncü ve ikinci görüştür; üçü ayrışırsa burada
söylenir.
- Yeniden kurma tatbikatı: saniyede 20 sorgu ve madde 3'ün yükü sürerken bir arama sürecinin dizininde `yanki search rebuild`
  (ürünün komut satırı). Sorgu hatası 0, yer değiştirme doğrulanır (`current` ve olay 3609), belge sayısı, süre, hız; 500M için süre
  hesaptır (aşağıda 500M'lik kurmanın ölçülen hızıyla birlikte).
- Düğüm öldürme: saniyede 20 sorgu sürerken iki arama sürecinden biri `Stop-Process -Force`; satır "öldürmeden 5 sn sonrasından
  itibaren başarısız sorgu 0" ile yargılanır; ilk 5 sn'nin hata sayısı ve p99'u yanında. Ölü sürece yönelen isteklerin ~1 sn'lik
  beklemeleri (küçük ölçekte öldürmede ve 7–8 sn'de, süreç ~15 sn'de canlılar listesinden çıkana kadar) ürünün davranışıdır (liderin
  izleme listesinde), satırın başarısızlığı değildir: ilk 20 sn'nin bu yavaş isteklerinin sayısı ve süreleri kaydedilir.
- P20 (bo): silinen metin temizliğinin maliyeti; P20 (bq): başlangıç maliyeti ısınma dahil (500M'de).

### 7.6 Kayıtlı koşular: 500M'de arama, madde 3'ün yükü yanında (2026-12-01, 22:38–23:51 UTC)

Düzen 7.3'teki gibi: tek arama süreci (mesh açık, 16-31), api düğümü 16-31, SQL 8-15 (iş nesnesi), üreteçler 0-7; arama
istemcisi yükün kararlı durumunun 2. dakikasında başlar (ısınma 1 dk, kararlı 10 dk, saniyede 20 sorgu, sonda açık). Seçim kuralı
ürünün mevcut sabitleriyle. `RefreshIntervalMs` varsayılan (500).

| Koşu | Geçerlilik | p50 | p90 | **p99** | En çok | 503 | Ağır kullanıcılar p99 | Üst onda bir p99 |
|---|---|---|---|---|---|---|---|---|
| s3-1 | geçerli (`vmmem` 1,45 ve 1,19 tek örnek; `System` 1,04 ve 1,10, listelenir) | 62 | 158 | **369** | 1.591 | 95 | 124 | 462 |
| s3-2 | atıldı (`vmmem` 1,02–1,70, 23:09:31–23:10:11, dokuz ardışık örnek) | 62 | 158 | 383 | 2.002 | 93 | 123 | 490 |
| s3-3 | atıldı (`vmmem` 1,03–1,25, 23:30:53–23:31:53, 13 ardışık örnek) | 61 | 164 | 399 | 2.033 | 94 | 119 | 506 |

Süreler ms, uçtan uca. Her koşuda 13.335 kararlı istek. 503'ler api düğümünün 2 sn'lik sorgu süresinin dolmasıdır (ağır
kullanıcıların payı 86–87); 20.000'den çok üyelikli kullanıcının 22 isteğinin hepsi 422. s3-1'de sorgu başına p99: tek terim ve
sayfalar (`t10`…`t0001`, `s1`, `g`/`p` sayfaları, `f1`, `f10`) 112–175; `a2` 326; `a4` 448; `a16` 1.248 (21 × 503); `t10from`
480 (74 × 503); `t1in` 43. "Üst onda bir": üyelik sayısına göre en üst onda birlik dilimdeki olağan kullanıcılar.

**Karar: madde 4'ün arama satırı tutmadı (p99 < 100 ms), ürün kaynaklı.** Karar geçerli koşu s3-1'e dayanır (p99 369 ms, 95 zaman
aşımı). s3-2 ve s3-3 `vmmem` kuralıyla atıldı ve gözlem olarak yazıldı (383 ve 399 ms): geçerli koşuyla aynı biçimde kalırlar;
bir dakikalık 1–2 işlemcilik yabancı yük 3,7 katlık bir kalışı açıklayamaz (4.2'nin kuralı). Başka kayıtlı arama koşusu alınmadı
(lider). Nedenler 7.7'nin tanılarında ayrılır.

**Görünürlük (sonda, aynı koşular):** p99 ms, (yeni / düzenleme-eski / düzenleme-yeni / silme): s3-1 715 / 643 / 643 / 685;
s3-2 715 / 640 / 639 / 652; s3-3 664 / 654 / 654 / 657. Koşu başına 259–261 örnek, hiçbiri 30 sn'de zaman aşımına uğramadı, en çok
1.268 ms. Sınır (≤ 2 sn) hepsinde rahatça tutar. Geçerli koşu yalnız s3-1'dir; s3-2 ve s3-3 bozulma altında tuttu (4.2: atılmış
koşu bir mutlak sınırın tuttuğuna kanıt olabilir). 4.2'ye göre "tuttu" için üç geçerli koşu gerekir: satır s3-1 ve bozulma altındaki
iki koşuyla tutar görünür, karar liderindir.

**Yanındaki madde 3 yükü** her üç koşuda kaldı: fan-out ack p99 47,2 / 49,3 / 48,7 ms, sohbet 40,5 / 42,0 / 42,1 ms (sınır 30);
fan-out canlı teslim 47,7 / 49,8 / 49,3 ms (sınır 150, tuttu). Aynı yük arama sorgusu olmadan 500M'lik kümede ölçülmedi; bölüm 5'in
50M'lik kümesinde (arama süreçleri yalnız besleme uygularken) sınırın çok altındaydı. Bekleme türleri 7.7'deki yüklü tanıda.

**Başlangıç maliyeti (P20 (bq), 500M, 55 kesim, NVMe):** ilk açılıştan hazıra 45 sn (ısınma 42 sn: belge değerleri ve terim
sözlükleri 38,0 sn, zaman özetleri 4,1 sn); sonraki açılışlar 35–37 sn; üç yüklü koşudan sonraki açılış 77 sn (dosya önbelleği yerinden edilmişken). `WarmUpLimitSeconds`'a
ulaşılmadı (olay 3622 yok). Arama sürecinin çalışma kümesi ısınmadan sonra ~17,5 GB; indeks 104,0 GB; makinenin belleği 127 GB.

### 7.7 Tanılar: nedenlerin ayrılması (kayıt değil)

**(a) Yük olmadan, saniyede 20 sorgu** (23:54–00:05 UTC; aynı karışım ve tohum, arama süreci Debug günlüğüyle). Uçtan uca p50
58, p99 382 ms (rapor), 86 × 503. Yürüyüşün kendi süresi (olay 3503, 8.626 yürüyüş): p50 5,6, p99 216 ms.

- **Her sorgunun önünde bir SQL okuması:** arama kapsamı okuması (`SqlSearchScopeReader`, `SELECT TOP (@take) cm.conversation_id,
  cm.visible_from_seq, c.last_seq FROM dbo.conversation_members AS cm JOIN dbo.conversations AS c … WHERE cm.user_id = @user_id`)
  pencerede 12.544 kez koştu, yürütme başına **45,5 ms SQL işlemcisi ve 10.668 mantıksal okuma**. Olağan kullanıcının ortanca
  üyeliği 43'tür; okuma sayısı `user_id` üzerinde arama değil tarama gibi görünür. Pencerede SQL'in 600 sn'sinin 571 sn işlemcisi.
- **Yürüyüş dışındaki süre** (uçtan uca eksi yürüyüş, tek yürüyüşle eşlenen 200'lü istekler): sınıf başına p50 ~50 ms; `in`
  süzgeçli `t1in`'de 5,7 ms. En açık örnek `f1`: yürüyüş p50 0,5 ms, uçtan uca p50 50 ms. Ortancanın büyük kısmı bu okumadır.
- **Kuyruk yürüyüşün kendisidir:** çok terimli `a2`/`a4` yürüyüş p99 101–114 ms (uçtan uca p99 337–574); `a16` ve `t10from` 2 sn
  sınırına ulaşır (503'lerin hepsi). Üst üste binen isteklerde yürüyüş zamanla eşlenemez; bu sınıflarda eşleme kısmidir.
- Ortanca sınırın altında olduğu için 2 q/s'lik (b) alınmadı (lider kuralı).
- **Bellek (a sırasında):** kullanılabilir 16,5–17,9 GB, bunun 14,4–14,8 GB'ı bekleme listesi; arama sürecinin çalışma kümesi
  20,0–21,3 GB; arama sürecinin sayfa hatası 961/sn (çoğu yumuşak), sistemin diskten sayfa okuması 45/sn; `System` 0,03 mantıksal
  işlemci. Sahibin sanal makinelerinin belleği hiçbir sürecin çalışma kümesinde görünmez; kullanılan bellekten süreçlerin
  çalışma kümelerinin toplamı çıkınca ~70 GB kalır (sanal makineler ve çekirdek). **104 GB'lık indeksin koşu sırasında en çok ~35 GB'ı
  (çalışma kümesi ve bekleme listesi) bellekte durabilir.** s3-1…s3-3'ün örnekleyicileri yalnız işlemciyi yazdı: onların belleği
  yakalanmadı.

**Önbellekteki planlar** (yüklü tanıdan sonra, kümenin kendi örneğinde; plan dosyaları kullanıcı kimliği taşır, depoya girmez):
kapsam okumasının planı 22:13:29 UTC'de, ayarlama geçişinin ilk sorgusunda derlendi ve 71.549 yürütmeye hizmet etti
(`plan_generation_num` 1). Derlendiği `@user_id` 20.001 üyelikli kapsam-sınırı kullanıcısıdır; biçim: `Top` ← `Merge Join`
(`IX_conversation_members_user_id` araması, 20.001 satır tahmini) ⋈ `PK_conversations` kümelenmiş indeks taraması (511.835
konuşmanın hepsi). Yani her sorgu birkaç düzine satırı birleştirmek için bütün konuşma tablosunu tarar: 45 ms ve 10.668 okuma
buradan gelir. 14.210 üyelikli bir kullanıcı için derlenmiş ikinci bir girdi (1 yürütme) aynı biçimdedir. Aynı örnekte `/sync`
okuması 37 üyelikli olağan bir kullanıcı için derlendi; iç içe döngüler ve aramalarla sağlıklıdır. Sürdürme okumasının ve dalga
koşularındaki `/sync`'in planı önbellekte değildi (o örnek M2 koşusundan sonra durdurulmuştu).

**Yüklü tanı** (00:06–00:29 UTC; madde 3'ün yükü ve saniyede 20 sorgu, aynı düzen, kayıt değil): arama p99 402 ms, 88 × 503;
yanındaki yükün fan-out ack p99'u 32,8 ms, sohbetinki 27,3 ms (s3-1…s3-3'te 47–49 ve 40–42). Arama penceresinde SQL'in işlemci
süresi 668 sn (8 işlemcinin ~%14'ü; ≥ %90 dolu saniye yok), 619 sn'si kapsam okuması (yürütme başına 49,3 ms). Gönderimin dört
ifadesi 420.749'ar yürütme, ifade başına 0,02–0,13 ms. Yükün beklemeleri (iki görüntü arası): `WRITELOG` 79 sn / 421.848 (ortalama
0,19 ms, işlem başına günlük yazımı), `LCK_M_U` 45,8 sn / 5.660 (ortalama 8 ms), `PAGELATCH_EX` 22,4 sn / 20.808, `SOS_SCHEDULER_YIELD`
17,1 sn, `PAGEIOLATCH_EX` 1,5 sn. Yük olmadan (a) aynı beklemeler 1 sn'nin altındadır. Bellek: kullanılabilir 12,7–16,7 GB (bekleme
listesi 12,6–14,6 GB), arama sürecinin çalışma kümesi 21,0–21,6 GB.

### 7.8 50M: görünürlük gecikmesi madde 3'ün yükü altında (d50-lag, 2026-12-02 00:34–00:58 UTC)

Bölüm 3'ün veritabanı (15.050 kullanıcı, ~62M mesaj), iki arama süreci mesh açık (16-31, her biri kendi 18 GB'lık indeksinde),
düzen 5.1'deki gibi. Madde 3'ün yükü (`load --search`, 20 dk) ve kararlı durumunun 2. dakikasından saniyede 20 sorgu (bu verinin
metnine göre altı sorguluk karışım: `bir` terimi, `in`/`from`/`recent` süzgeçleri, üç sayfa, `"bir de"` öbeği; kapsam sınırının
üstünde kullanıcı yok) ve sonda (yedi üyeli bir grup). Geçerli: `vmmem` 1,00–1,14 tek örnekler.

- **Sonda** (p50 / p99 / en çok ms, 292–293 örnek, zaman aşımı yok): yeni 304 / 984 / 1.178; düzenleme-eski 285 / 653 / 659;
  düzenleme-yeni 515 / 660 / 893; silme 407 / 656 / 662. **Sınır (≤ 2 sn) tutar.**
- **Ürünün kendi görüşü:** `metrics_1m`'de `search.feed_lag_ms` dakikalık p99'un en kötüsü 1.088 ms, en çok 1.144 ms, p50 ortalaması
  8,5 ms (iki süreç aynı). Döküm, türe göre (iki süreç aynı): `new` 4.787 parti p50 8,7 / p99 14,7 ms, en çok 82–166 ms; `recheck`
  64–79 parti p50 1.117 / p99 1.180 ms (55–63 geç satır); `settle` 925 geç satır (sürecin açılışındaki yetişmeden; gecikmesi
  ~2,7 saattir, ölçüm değildir). Sondanın yeni mesajdaki ~1 sn'lik kuyruğu geç satırların yeniden denetimidir (`recheck`). Üç görüş
  uyuşur.
- Arama: 12.286 istek, hepsi 200; p50 9,4, p99 24,3, en çok 77 ms (bu verinin sorguları 500M'ninkilerden çok ucuzdur; kapsam
  okumasının planı burada olağan bir kullanıcı için derlenmişti). Yanındaki madde 3'ün yükü geçti: fan-out ack p99 3,05 ms,
  sohbet 5,81 ms.

### 7.9 50M: yeniden kurma ve düğüm öldürme tatbikatları (2026-12-02, 00:59–02:31 UTC)

**Yeniden kurma** (d50-rebuild): madde 3'ün yükü (72 dk) ve saniyede 20 sorgu (68 dk, sonda açık) sürerken, istemcinin ilk
dakikasında (01:04:11 UTC) arama süreci 0'ın dizininde ürünün `yanki search rebuild`'i (sınırsız tarama, 16-31). Sonuç: tarama
62.359.871 belge 4.524 sn'de (13.800 belge/sn), yetişmeyle birlikte 4.764 sn (79,4 dk); yeni kuşak 65.346.774 belgeyle `current`
oldu (02:23:35), çalışan süreç onu ısıttı (02:23:41, 30 kesim) ve 02:24:32'de değiştirdi (olay 3609, eski → yeni kuşak). Sorgular
boyunca: 83.613 istek, **hepsi 200 (sorgu hatası 0)**, p50 10,9, p99 31,0, en çok 147 ms. Sonda (1.881–1.882 örnek) p99: yeni 670,
düzenleme 663 / 667, silme 661 ms. Yanındaki madde 3'ün yükü geçti: fan-out ack p99 8,38, sohbet 10,86 ms. Yeniden kurma, sorgu
istemcisinin 68 dakikasından uzun sürdü: yer değiştirme anı sorgu trafiği altında değildi. Yeni kuşağın sorgu verdiği, hemen
ardından alınan öldürme tatbikatının (aşağıda) 4.943 başarılı isteğidir (süreç 0 yeni kuşakla). Geçerlilik: `vmmem` 1,01–1,36
(01:34:56–01:35:11 ardışık dört örnek; tatbikat bir kayıt kümesi değildir, liste olarak yazılır).
**500M için hesap:** bu hızla (yük ve sorgular altında 13.800 belge/sn) 500M'lik tarama ~36.200 sn ≈ 10,1 saat; bölüm 5.4'ün sorgusuz
hızıyla (55,9M / 3.511 sn = 15.900 belge/sn) ~8,7 saat; ürünün uygulama yolunun ölçülen en yüksek hızıyla (500M'lik kurma,
22.300 belge/sn) ~6,2 saat. Ölçüm değil, hesaptır.

**Düğüm öldürme** (d50-kill, 02:25–02:31 UTC; yük yok): saniyede 20 sorgu, iki arama süreci (0'ı yeni kuşakla); istemcinin
120. saniyesinde (02:27:04) arama süreci 1 `Stop-Process -Force`. Öldürmeden önce 1.219 istek, p99 22,6 ms. **İlk 5 sn:** 100 istek,
hata 0, p99 1.020 ms. **5. saniyeden sonra:** 3.625 istek, **başarısız 0** (satır tutar), p99 21,4 ms, en çok 1.021 ms. İlk 20 sn'nin
yavaş istekleri: 22 tane, her biri 1.008–1.021 ms, öldürmenin hemen ardından (0,1–0,5 sn) ve 7,7–8,2 sn'de; ölü sürece yönelen
isteğin ürünün 1 sn'lik geri çekilmesinden sonra öteki sürece gitmesidir (küçük ölçekteki davranışın aynısı; liderin izleme
listesinde).

**P20 (bo)** (silinen metin temizliğinin maliyeti): yapılamadı; bu gece ayrı ölçülmedi. Tatbikatlarda silme sondası (koşu başına
~260–1.900 silme) sorgu ve yükün sınırlarını etkilemedi; bu, maliyetin kendisi değildir.

## 8. Yeniden ölçüm: madde 3'ün `rev` satırı, madde 4'ün arama satırı, madde 7'nin web bütçeleri (2026-12-03/04, `m3-retake`)

İlk kaydın tutmayan iki satırı (bölüm 5.5 ve 7.6) ve web bütçeleri, aradaki paketlerden sonra (`docs/m3-plan.md` P20 (gp)–(hn))
aynı makinede yeniden alındı. Her kümenin planı liderin koşulardan önce yazdığı görev tanımını izler; kayıttaki plan
metinleri kümelerden sonra yazıldı, kümenin içinde verilen seçimler o anda durum dosyasına yazıldı (her kümenin planında belirtilir); kurallar bölüm 4.2'nin bütünü ve planın sonradan
eklediği kurallardır (aşağıda 8.1). Ham dosyalar `docs/m3-runs/retake/` (atılanlar ve kayıt dışılar dahil: arama koşusu başına
`-search.json` ve `-load.json`, rev koşusu başına `-load.json`, web kümesinin çıktısı). İşlemci, bellek ve disk örnekleri,
SQL görüntüleri, düğüm dökümleri ve istek başına satırlar kayda alınmadı (süreç adları, kimlikleri ve yerel yollar taşırlar);
çalışma klasöründe durur. Aşağıdaki yargıların hepsi o ham satırlardan bu paketin betikleriyle çıkarıldı.

### 8.1 Ortak koşullar ve ilk kayıttan farkları

| Kalem | Değer |
|---|---|
| Yapı | `main` `83a50d7`, Release (`server/Yanki.slnx`, ürün ve araçlar; 0 uyarı), ayrık çalışma ağacında; web için aynı commit'in uygulaması |
| İndeks biçimi | `main` 4 okur; `m3search`'ün indeksi 4 (işlemeden önce commit verisinden okundu, açılmadan); `m3pair`'in iki indeksi de 4 (2026-12-02'de bu biçimle kuruldu). Yeniden kurma olmadı |
| Veritabanı dosyaları | İki ölçüm veritabanının da veri ve günlük dosyası sahibin ikinci diskinde (E:) tek klasörümüzde; ilk kayıtta dördü de C:'deydi. Her koşudan önce sürücü betiği yerlerini `sys.master_files`'tan okudu, `AUTO_CLOSE` kapalı, `m3pair`'in sahibi bu oturumun girişi |
| Ön boyutlar | `yanki_m3pair` veri 44.000 MB (ilk rev koşusundan önce 30.250 MB dolu), günlük 3.136 MB; `yanki_m3search` veri 14.000 MB (8.260 MB dolu), günlük 3.072 MB; büyüme hiçbir koşuda olmadı (dosya boyutları koşudan önce ve sonra aynı) |
| `tempdb` | LocalDB her başlatmada 8 MB'tan başlıyor: sürücü her örnek başlatmasından hemen sonra `tempdev` 256 MB, `templog` 128 MB'a getirdi; her koşunun sonunda aynı boyuttaydı (koşuda büyümedi; `m3-stalls` ve `m3-wave3`'ün koşularında 22–23 kez büyüyordu) |
| Düzeneğin büyüklüğü | `m3pair`: ilk kayıtta 50M mesaj (bölüm 5.1); bu kümenin başında 96.058.543, sonunda 103.447.122 (her koşu ~0,92M ekler), veri dosyasında 30.250 → 32.934 MB dolu; `m3search`: 500.000.000 üretilmiş + canlı besleme, koşuların başında 518,5–521,3M |
| Pilot | Duraklatıldı (liderin `machine-reserved.flag`'i 2026-12-03 23:40Z'den kayıt kümelerinin sonuna dek); pilotun düğümü ve tarayıcıları 24-31'de boşta durdu, 4.2 için yabancı süreçtir. İlk kayıtta pilot yoktu, son tanı paketlerinde çalışıyordu |
| Oturumlar | Tohum oturumları: `m3pair` 2026-12-10 07:15Z'ye, `m3search` 2026-12-10 12:03Z'ye dek geçerli (her koşuda sorguyla okundu) |
| Günlük düzeyi | `Information` (Debug yok; küme tanımlarında düğüm ayarı yok, ortamda `Yanki__*` ve `DOTNET_GC*` yok: sürücü denetler) |
| Makine | Sahibin laboratuvar sanal makineleri açıktı (`vmmem` birden çok süreç); başka paket yoktu |
| Extended Events | `rev` kümesinin her koşusunda (V0–V7) kümenin kendi örneğinde bir oturum (`m3wave3`, `m3-wave3`'ün tanısından; koşunun `xe-start.sql`'i): `m3pair` ve `tempdb` dosyalarının boyut değişimi, `m3pair`'in denetim noktası başı ve sonu, ≥ 2 ms günlük boşaltması ve dosya yazması, ≥ 20 ms dosya okuması, `long_io_detected`, ve ≥ 2 ms süren günlük, kilit, sayfa mandalı, sayfa G/Ç mandalı, mandal ve zamanlayıcı beklemeleri (`wait_completed`); hedef olay dosyası. Arama süreçleri hazır olduktan sonra, yükten önce başladı; her koşunun sonunda durduruldu ve silindi (sürücü her koşudan sonra `m3*` oturumu 0 okudu). Arama kümesinde oturum yoktu |

**Sonradan eklenen kurallar** (planın girdisi kuraldır; burada uygulandıkları yer):

| Kural | Kaynak | Kim uyguladı |
|---|---|---|
| Küme en çok sekiz koşu; üç geçerli geçen koşuyla "tutar", ürün kaynaklı iki geçerli kalışla "tutmaz", sekizde üç geçerli yoksa "bu makinede belirlenemedi" | P20 (hi) 2 | Elle (bu bölüm) |
| Patlama evresindeki WS `RATE_LIMITED` türüne göre sayılır, yargılanmaz; evre dışı ret ve HTTP 429 koşuyu düşürür | (hi) 1, (hl) | `yanki-wsload` (`rateLimited.outsideBurst`) |
| Düğüm dökümünde `request_queue` reddi 0 | (hi) 1 | `proof.py` (dökümden), elle okundu |
| Diskin kuralı tek yönlü: geçen koşu geçerli; kalan evre yalnız iki işaretle atılır, işaret veritabanı dosyalarının diskinden (E:) | (hi) 2, (hn) 3 | `phasedisk.py`, `edisk.py` (raporlar); hiçbir evre kalmadığı için uygulanacak yer olmadı |
| Hatalar ve evre dışı retler uzun eklemenin aralığında atılır | (hl) 3 | Elle; hiç hata ve evre dışı ret olmadı; altı `rev` koşusundaki birer gönderim zaman aşımı dalganın kopardığı bağlantılardadır (8.3); bunlar hata sayılmaz (lider kararı, plan P20 (ho) 6) |
| Yargılanan onay hedeflenen andan | (hl) 4 | `yanki-wsload` |
| Arama koşusu ılık olmalı (kararlı pencerede sayfa girişi ortancası ≤ 500/sn), tek tutuşta ısınma + ölçülenler | (hj) 4, (hk) 3 | `runs2.py` (`mem.jsonl`'den) |
| Arama koşusunda diskin kuralı C:'nin ağır dakikası | (hk) 2 | `srch.py` (`disk.jsonl`'den) |
| Dalgada üretecin gecikmesi p99 > 5 ms olan kalmış dalga düzeneğindir | (hn) 2 | `proof.py` (rapordan); hiçbir dalga kalmadı |
| Durum değişikliğinden sonraki ilk koşu kayıt dışı | (hk) 1, (hm) | Sıralama: W0, V0 |
| 4.2'nin işlemci kuralı (`vmmem` / `SearchIndexer` istisnası, `System` listelenir, öteki her yabancı süreç tek örnekte ≥ 1) | 4.2 | `cpujudge.py` (`sample-cpu.ps1`'in 5 sn'lik listelerinden; bizim süreçler kimlikle ayrılır) |
| Üretecin kendi kapısı (hız, zamanlayıcı gecikmesi, işlemci, port, kararlı süre) ve SQL maskesinin sonda tutması | 3.2, 4.2 | `yanki-wsload`, `yanki-cluster load` |
| Arama süreçlerinin sonda çalışıyor olması | 4.2, 5.1 | `yanki-cluster load` (`search.runningAtEnd`) |
| Sahibin sürekli arka plan ajanı kuralı | 4.2 | Uygulanacak yer olmadı: ajan bu gece hiçbir örnekte görünmedi |

### 8.2 Arama satırı (madde 4): 500M, madde 3'ün yükü yanında

**Plan (görev tanımından; bu metin kümeden sonra yazıldı).** Küme `m3search`: 500.000.000 üretilmiş mesajın biçim 4 indeksi (`gen-20261202T103520739-c8c3`)
ve canlı beslemenin o günden beri eklediği; her koşunun başındaki belge sayısı aşağıda. Düzen 7.3 / 7.6'daki gibi: tek arama
süreci ve api düğümü 16-31 (mesh açık), SQL 8-15 (iş nesnesi; yük aracı sonda `0xFF00` geri okur), üreteçler 0-7; saniyede 20
sorgu açık döngüde, 7.2'nin karışımı değişmeden (aynı `mix.json`), 1 dk ısınma, 10 dk kararlı; yanında madde 3'ün yükü (15.000
istemci, 700 msg/s) aynı api düğümüne, indeks canlı beslenir; görünürlük sondası 7.6'daki gibi (aynı sonda kullanıcıları ve
grup). Bayrağın tek tutuşunda: kayıt dışı ısınma W0 (düzen bu düzenek için yeni: veri dosyası E:'ye taşındıktan sonra ilk
arama koşusu; indeksi de ısıtır), hemen ardından ölçülen koşular M1, M2, M3 (aralar 10–30 sn; arada bizim başka hiçbir şeyimiz
koşmadı). **Yargı:** her istek kendi süresiyle, bütün karışım için p99 < 100 ms (13.335 istekte 100 ms'yi aşan en çok 133);
yalnız 200'lerin yüzdelikleri yanında kendi adıyla. **Geçerlilik:** 4.2 (işlemci), ılık kuralı (P20 (hj) 4, (hk) 3), diskin tek
yönlü kuralı (P20 (hk) 2: C:'nin ağır dakikası), üretecin kendi kuralı.

**W0 (kayıt dışı, 23:47–00:13 UTC).** Hata yok, ret yok (13.335 isteğin hepsi 200; düğüm dökümünde `rate_limited` boş, sıra reddi
0; besleme yükü geçti). Soğuktu: kararlı pencerede sayfa girişi ortancası 6.037/sn (p90 14.920). 125 istek 100 ms'yi aştı (85'i
`a4`), p99 99,3 ms. Soğuk indeksin dışında bir hata ya da ret görülmedi; kayıt başladı.

**Geçerlilik.**

| Koşu | Başlangıç (UTC) | Sonuç | Not |
|---|---|---|---|
| W0 | 23:47 | kayıt dışı (ısınma) | Yukarıda |
| M1 | 00:13 | geçerli | Ilık (sayfa girişi ortancası 7/sn, p90 44); 4.2: kararlı pencerede yabancı süreç ≥ 1 yok; C:'nin ağır dakikası yok |
| M2 | 00:38 | geçerli | Ilık (7/sn, p90 90); 4.2: aynı; ağır dakika yok |
| M3 | 01:04 | geçerli | Ilık (7/sn, p90 17); 4.2: `vmmem` 1,13 ve 1,10 tek örnekler (tutar); ağır dakika yok |

Üç ölçülen koşu da geçti; diskin kuralı geçen koşuyu atmaz (tek yönlüdür), yine de üç koşuda C:'nin ağır dakikası yoktu (saniyelik
yazma gecikmesi en çok 0,6 ms). Üretecin kendi denetimi: `invalidReasons` boş, zamanlayıcı gecikmesi p99 0,40–0,63 ms, geç
ateşleme 1 / 5 / 4 (sorgu istemcisi); yük üreteci p99 0,52 ms, 8 işlemcinin %14'ü. M1'in klasör adı ve istemcinin koşu kimliği
"M1,M2,M3"tür (sıralayıcıya liste tek dize olarak geçti, koşu tek başına koştu; klasör sonra M1 adını aldı, içerik aynı).

**Sonuçlar** (süreler ms, uçtan uca; her koşuda 13.335 kararlı istek, hepsi 200, başarısız 0).

| Sayı | M1 | M2 | M3 |
|---|---|---|---|
| Başlangıçta indeksteki belge | 519.405.328 | 520.329.594 | 521.253.859 |
| p50 / p90 / **p99** / en kötü (her istek) | 8,79 / 36,6 / **76,3** / 201,6 | 8,85 / 37,1 / **75,2** / 240,2 | 8,95 / 36,9 / **74,6** / 189,3 |
| Yalnız 200'ler: p50 / p90 / p99 / en kötü | aynı (hepsi 200) | aynı | aynı |
| **100 ms'yi aşan** (sınır 133) | **41** | **35** | **28** |
| Kayma kümesi (93 istek) içinde aşan | 0 | 0 | 1 |
| Üyelikte üst onda bir: p99 / en kötü (n 1.072) | 81,0 / 145,7 | 80,0 / 121,6 | 87,4 / 187,8 |
| Ağır kullanıcılar (10–20 bin üyelik): p99 / en kötü (n 1.292) | 103,9 / 201,6 | 103,1 / 154,8 | 98,4 / 151,9 |
| Aşırı kullanıcı: sorulan / 422 olmayan | 22 / 0 | 22 / 0 | 22 / 0 |
| Görünürlük p99: yeni / düzenleme-eski / düzenleme-yeni / silme (sınır 2.000) | 659 / 658 / 658 / 653 | 663 / 654 / 655 / 654 | 657 / 655 / 659 / 654 |
| Görünürlük: örnek, zaman aşımı, en çok | 265–266, 0, 1.268 | 264, 0, 1.271 | 268, 0, 783 |
| Sayfa girişi/sn kararlı pencerede: ortanca / p90 | 7 / 44 | 7 / 90 | 7 / 17 |
| Kullanılabilir bellek ortanca / en az (GB) | 12,4 / 11,1 | 12,3 / 11,4 | 12,7 / 11,4 |
| C:'nin ağır dakikası; içindeki / dışındaki istek (aşan) | 0; 0 / 13.335 (41) | 0; 0 / 13.335 (35) | 0; 0 / 13.335 (28) |
| Besleme (madde 3 yükü): yargı; fan-out / sohbet ack p99; fan-out canlı p99 | geçti; 1,43 / 1,65; 1,89 | geçti; 1,37 / 1,69; 1,84 | geçti; 1,40 / 1,69; 1,89 |
| Beslemenin retleri (ws / http) ve düğümün `request_queue`'su | 0 / 0; 0 | 0 / 0; 0 | 0 / 0; 0 |
| Beslemenin 150 ms'yi aşan eklemesi: sayı, en uzun, başı çeken | 1, 177 ms, `PAGEIOLATCH_SH` | 2, 180 ms, beklemesiz | 3 (2 satır), 182 ms, beklemesiz |
| Api düğümü: kararlı pencerede 50 ms'yi aşan duraklama (GC askıya alma, en uzun) | 10 (175 ms, gen1) | 5 (103 ms, gen0) | 11 (175 ms, gen1) |

100 ms'yi aşanlar sınıfa göre (kayma kümesi dışında): M1 ağır-16 14, `a4` 11, olağan-16 8, `t10from` 4, `t10` 2, `t1in` 1, `t1` 1;
M2 ağır-16 12, `a4` 11, olağan-16 10, `g2` 1, `t001` 1; M3 `a4` 8, olağan-16 8, ağır-16 6, `t0001`, `t10from`, `t1recent`,
`p2`, `t1` birer. Kayma kümesi ((hj)'nin 93 isteği) ayrı: 0 / 0 / 1. Ağır kullanıcıların (10–20 bin üyelik, 1.292 istek)
p99'u üç koşunun ikisinde 100 ms'nin üstündedir (M1 103,9, M2 103,1; M3 98,4); satır karışımın bütününe bakar, bu alt küme
ayrıca yargılanmaz.

**Karar: madde 4'ün arama satırı tutar** (M1, M2, M3: p99 76,3 / 75,2 / 74,6 ms; 100 ms'yi aşan 41 / 35 / 28, sınır 133). Üç
koşu da geçerli ve ılık. Görünürlük satırı (p99 ≤ 2 sn) üçünde de tutar (en kötü p99 663 ms).

**Bir kez, küme için.** İndeks: 104,0 GiB (`gen-…-c8c3` klasörü; yük aracının bildirdiği `indexBytes` 111,8–113,0 GB), 518–522M
belge. Başlangıç maliyeti (W0'ın açılışı, dosya önbelleği soğukken): süreç 23:47:17,75'te başladı, indeks 23:47:22'de açıldı,
23:48:05'te ısındı (43 sn: zaman özetleri 4,0 sn, belge değerleri ve terim sözlükleri 39,0 sn; `WarmUpLimitSeconds`'a
ulaşılmadı), süreç başlangıçtan 98 sn sonra hazır (beslemenin yetişmesi dahil). Arama sürecinin çalışma kümesi kararlı
pencerede ortanca 22,1–22,4 GB, en çok 23,0 GB; makinenin belleği 127 GB.

### 8.3 `rev` kümesi (madde 3), `m3pair`

**Plan (görev tanımından; bu metin kümeden sonra yazıldı; iki seçim aşağıda yazılan anlarda durum dosyasına girdi).** Bölüm 5.1'in `rev` kümesi aynen: üreteç 0-7, SQL 8-15 (iş nesnesi; yük aracı başta bağlar,
sonda `0xFF00` geri okur), api düğümü ve iki arama süreci 16-31 (`searchMesh` kapalı, kaydın düzeni; P20 (hn) 1); 15.000
istemci, `load-1k-0`'a 200 msg/s, sohbet 500 msg/s, ısınma 2 dk, kararlı 20 dk; bütün kararlı durum boyunca saniyede 20 tepki
ve 5 düzenleme; patlama kararlı durumun 5. dakikasında, dalga 12. dakikasında. Her koşudan önce iki arama süreci hazır, bekleyen
kuşak ve yeniden kurma yok (`Check-Search-State.ps1`, sürücü yirmi denemeye kadar bekler). Kayıt dışı bir koşu önce (V0: pilot
şimdi duraklatılmış, son tanı koşularında değildi), sonra V1… en çok sekize dek (V0 sekize dahil: benim seçimim, V0'dan sonra yazıldı; hiçbir kural
istemiyordu). **Yargı:** her evre (sürekli, patlama [5 dk, 5 dk 30 sn), dalga [12 dk, 13 dk)) ayrı: hedeflenen andan send→ack
p99 < 30 ms ve fan-out canlı teslim p99 < 150 ms; bir evre aşarsa koşu kalır. Geçerliliğin de evre evre sayılacağı okuma
ilk kez V2'den sonra yazıldı (karar liderindir, aşağıda). **Geçerlilik:** 4.2 (evre başına), diskin tek yönlü kuralı, (hl) 3, (hn) 2,
üretecin kendi kapısı, `request_queue` 0.

**Sonuçlar.** Süreler ms. Sürücü `Run-V.ps1` (`m3-wave3`'ün `Run-W.ps1`'inin kopyası: bayrak beklemesi yerine
`machine-reserved.flag`'in varlığını denetler, örnek başlatmasından sonra `tempdb`'yi ön boyuta getirir, veri dosyasının
E:'de olduğunu da denetler); özetler `proof.py`, `phasedisk.py`, `edisk.py`, `analyze.py` (önceki paketlerin) ve bu paketin
`rev.py`, `revtable.py`, `cpujudge.py`'si.

| Evre, sayı (sınır) | V0 | V1 | V2 | V3 | V4 | V5 | V6 | V7 |
|---|---|---|---|---|---|---|---|---|
| Başlangıç (UTC) | 01:33 | 01:59 | 02:25 | 02:50 | 03:15 | 03:41 | 04:06 | 04:32 |
| Başlangıçta mesaj (indeks belgesi) / veri dosyasında kullanılan MB | 96.058.543 / 30.250 | 96.982.134 / 30.586 | 97.905.708 / 30.922 | 98.829.283 / 31.256 | 99.752.850 / 31.592 | 100.676.437 / 31.927 | 101.599.977 / 32.263 | 102.523.561 / 32.598 |
| Sürekli: fan-out / sohbet ack p99 (< 30) | 3,59 / 4,14 | 3,40 / 4,00 | 3,28 / 3,90 | 3,33 / 3,94 | 3,52 / 4,01 | 3,29 / 3,80 | 3,68 / 4,60 | 3,42 / 3,97 |
| Sürekli: tepki / düzenleme ack p99 | 5,05 / 6,62 | 4,32 / 6,14 | 4,88 / 5,74 | 4,59 / 5,83 | 4,69 / 6,56 | 4,30 / 5,46 | 4,45 / 5,82 | 4,57 / 5,66 |
| Sürekli: fan-out canlı teslim (< 150) / değişiklik canlı teslim p99 | 5,09 / 6,70 | 4,94 / 6,10 | 4,82 / 6,31 | 4,86 / 6,33 | 4,99 / 6,34 | 4,71 / 5,86 | 5,15 / 6,13 | 4,92 / 6,23 |
| Patlama: fan-out / sohbet ack p99 (< 30) | 3,82 / 4,31 | 3,61 / 4,04 | 3,46 / 3,94 | 3,33 / 3,93 | 4,12 / 4,61 | 14,43 / 15,13 | 3,64 / 4,06 | 3,79 / 4,29 |
| Patlama: tepki ack / fan-out canlı / değişiklik canlı p99 | 5,35 / 5,21 / 6,79 | 4,50 / 4,92 / 5,97 | 4,25 / 4,84 / 5,36 | 4,02 / 4,61 / 5,20 | 4,90 / 5,40 / 6,76 | 179,58 / 17,17 / 177,66 | 4,40 / 4,94 / 5,93 | 5,55 / 5,11 / 6,88 |
| **Dalga: fan-out / sohbet ack p99, hedeflenen andan (< 30)** | **9,34 / 12,57** | **10,53 / 12,80** | **9,09 / 11,93** | **12,80 / 14,75** | **11,51 / 13,81** | **12,29 / 16,66** | **10,70 / 13,43** | **9,70 / 12,13** |
| Dalga: aynı, yazmadan (raporlanır) | 6,70 / 8,15 | 7,08 / 8,22 | 7,07 / 9,43 | 8,92 / 10,88 | 8,92 / 10,94 | 8,95 / 12,36 | 7,55 / 9,78 | 6,91 / 8,87 |
| Dalga: üretecin gecikmesi p99 / en çok | 0,59 / 60,1 | 0,59 / 59,0 | 0,54 / 35,4 | 0,58 / 49,8 | 0,59 / 43,7 | 0,57 / 50,6 | 0,58 / 41,8 | 0,59 / 49,9 |
| Dalga: fan-out canlı teslim p99 (< 150) | 11,54 | 12,67 | 11,18 | 14,78 | 13,53 | 14,71 | 12,80 | 11,66 |
| Dalga: tepki / düzenleme ack p99 | 7,65 / 9,06 | 9,94 / 6,78 | 9,17 / 7,01 | 9,36 / 15,46 | 12,43 / 9,89 | 16,19 / 10,97 | 9,82 / 12,62 | 9,34 / 8,00 |
| Dalga, dört grup ack p99: fan-out öteki / kopan; sohbet öteki / kopan | 10,14 / 7,29; 13,57 / 9,53 | 12,57 / 7,51; 13,10 / 12,52 | 10,49 / 7,35; 13,06 / 9,82 | 13,71 / 10,41; 15,73 / 12,97 | 12,25 / 9,29; 13,13 / 14,85 | 12,29 / 12,71; 18,89 / 12,97 | 11,55 / 8,29; 13,74 / 13,10 | 9,70 / 9,74; 12,13 / 11,98 |
| Kabul beklemesi p99 (en çok), bütün koşunun toplamı (düğüm dökümü; `sync` rampanın 15.000 `/sync`'ini içerir): `resume` / `sync` / `changes` | 150 (150) / 181 (251) / 108 (121) | 25 (44) / 181 (246) / 4 (6) | 64 (67) / 181 (241) / 49 (63) | 83 (93) / 181 (238) / 64 (67) | 35 (48) / 197 (255) / 23 (27) | 128 (129) / 181 (247) / 91 (120) | 128 (128) / 181 (249) / 117 (122) | 45 (68) / 197 (269) / 41 (46) |
| Kabul, bütün koşunun toplamı (düğüm dökümü): kabul anında çalışan (ortalama) / beklerken bekleyen (ortalama) / reddedilen | 12,7 / 85,3 / 0 | 12,4 / 46,7 / 0 | 12,4 / 56,4 / 0 | 12,6 / 71,3 / 0 | 12,9 / 57,3 / 0 | 12,7 / 77,5 / 0 | 12,8 / 84,6 / 0 | 12,8 / 56,7 / 0 |
| `ReplayComplete` p99 / en çok (ms) | 2.125 / 2.177 | 2.002 / 2.069 | 2.053 / 2.216 | 2.496 / 2.608 | 2.014 / 2.056 | 2.092 / 2.167 | 2.094 / 2.148 | 2.014 / 2.105 |
| `/changes` okumaları (üretecin raporu, `rev.changesReads`; hata hepsinde 0): istek / dönen mesaj / p50 / p99 (en çok) (ms) | 111 / 9.126 / 2,2 / 101,2 (137,0) | 165 / 13.765 / 2,3 / 21,6 (69,8) | 271 / 22.066 / 2,2 / 64,2 (70,3) | 199 / 16.689 / 2,4 / 97,1 (98,3) | 211 / 16.631 / 2,5 / 33,5 (58,3) | 248 / 21.132 / 2,3 / 93,1 (124,0) | 221 / 18.181 / 2,3 / 121,2 (123,9) | 176 / 15.093 / 2,2 / 50,0 (67,5) |
| `ResyncRequired` tam / kapsamlı / konuşma | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 |
| `RATE_LIMITED` patlamada (fan-out / tepki / düzenleme / sohbet) / dışında / HTTP 429; dökümde `request_queue` | 501 (183 / 291 / 27 / 0) / 0 / 0; 0 | 501 (171 / 306 / 24 / 0) / 0 / 0; 0 | 500 (182 / 287 / 31 / 0) / 0 / 0; 0 | 500 (183 / 288 / 29 / 0) / 0 / 0; 0 | 505 (177 / 296 / 32 / 0) / 0 / 0; 0 | 556 (209 / 313 / 34 / 0) / 0 / 0; 0 | 501 (174 / 299 / 28 / 0) / 0 / 0; 0 | 501 (190 / 279 / 32 / 0) / 0 / 0; 0 |
| Bağlantı: senkron / hedef; bağlanma, kimlik, el sıkışma hatası; çıkarılan | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 | 15000 / 15000; 0, 0, 0; 0 |
| 150 ms'yi aşan ekleme: sayı, en uzun, başı çeken | 1, 246 ms, PAGEIOLATCH_SH | 0 | 1, 236 ms, PAGEIOLATCH_SH | 3, 244 ms, PAGEIOLATCH_SH, none | 0 | 0 | 0 | 0 |
| Yavaş saniye: veri dosyası yazması ≥ 20 ms (evrelerde) / C: ≥ 100 ms / E: ≥ 100 ms | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 |
| Düğümün duraklamaları: en uzun (an, gen); patlamada; dalga dakikasında (sayı, en uzun); toplam (sayı, ms) | 245 ms (01:40:41, gen1); yok; 4, 40 ms; 24, 1082 | 188 ms (02:01:31, gen0); yok; 4, 84 ms; 24, 1095 | 235 ms (02:31:41, gen1); yok; 4, 84 ms; 24, 1078 | 240 ms (02:57:05, gen1); yok; 4, 86 ms; 24, 1242 | 183 ms (03:17:40, gen0); yok; 4, 45 ms; 21, 1040 | 248 ms (03:48:04, gen1); 1, 248 ms; 4, 54 ms; 23, 1186 | 249 ms (04:12:57, gen1); yok; 4, 81 ms; 24, 1179 | 232 ms (04:38:44, gen1); yok; 4, 82 ms; 23, 1050 |
| Arama süreçleri: başta hazır / sonda çalışıyor; sonda besleme gecikmesi (ms) | True / True; 63, 172 | True / True; 190, 314 | True / True; 45, 136 | True / True; 279, 125 | True / True; 97, 155 | True / True; 100, 102 | True / True; 265, 266 | True / True; 172, 95 |
| SQL maskesi sonda; üreteç gecikmesi p99, işlemcisi % | 0xFF00; 0,53, 43 | 0xFF00; 0,54, 42 | 0xFF00; 0,52, 45 | 0xFF00; 0,52, 41 | 0xFF00; 0,53, 43 | 0xFF00; 0,52, 41 | 0xFF00; 0,53, 45 | 0xFF00; 0,54, 43 |
| 4.2: patlama / dalga / sürekli | atılır / atılır / atılır | tutar / atılır / atılır | tutar / tutar / atılır | tutar / tutar / tutar | tutar / atılır / atılır | tutar / tutar / tutar | tutar / atılır / atılır | tutar / atılır / tutar |

Her koşuda: ret yalnız patlama evresinde (500–556; `outsideBurst` 0), HTTP 429 0, düğümün sıra reddi 0, `ResyncRequired` 0,
hata 0 (gönderim zaman aşımları ayrı, aşağıda); bütün istemciler senkron; SQL maskesi sonda `0xFF00`; iki arama süreci başta hazır ve sonda çalışıyor; üreteç
geçerli (`invalidReasons` boş), zamanlayıcı gecikmesi p99 0,52–0,54 ms, 8 işlemcinin %41–45'i. Disklerde yavaş saniye yok (C: ve
E:'de saniyelik ortalama gecikme hiç 100 ms'ye varmadı; E:'nin yazma p99'u 0,18–0,20 ms). `tempdb` hiçbir koşuda büyümedi.
Kabulün `catch_up_rejected` satırı dökümlerde yok (0). Kabulün tepe değerleri (en çok çalışan ve bekleyen okuma) dökümde
yalnız toplam ve sayı olarak durur: tabloda kabul anındaki ortalamalar var; dakikalık metrikler okunmadı. Kabulün iki satırı
dalganın değil bütün koşunun toplamıdır: `sync` beklemesinin sayısı her koşuda 20.000'dir ve bunun 15.000'i rampanın ilk
`/sync`'leridir; p99'u rampadan ayrılmadı.

**`/changes` yükü (5.1'in planı).** Üreteç `/changes`'ı yalnız yeniden bağlandıktan ya da `ResyncRequired`'dan sonraki
`/sync`'in ardından okur (`lastRev`'i istemcinin bildiğinden yeni olan konuşmalar, sayfa başına 100); bu koşularda
`ResyncRequired` ve sunucunun kopardığı bağlantı 0, kopan bağlantılar dalganın 5.000'idir: tablodaki satır dalgada yeniden
bağlananların `/changes` yüküdür. Rapor istek başına süreyi verir, yükün toplam süresini vermez; "dönen mesaj" sayfaların
taşıdığı değişmiş mesajların toplamıdır. Koşunun kendi ürettiği değişiklik sayısı ayrı alandadır (`rev.changes`: koşu başına
33.640–33.681, hepsi canlı da geldi). İlk kaydın rev-1..2'sinde (5.5) 444 / 424 istek, p99 4.407 / 2.519 ms idi.

**Gönderim zaman aşımları.** Altı koşuda birer gönderim 15 sn içinde yanıt almadı ve aracın zaman aşımı sayacına girdi
(hata sayılmaz): V1, V2, V3, V6, V7'de sohbet, V5'te fan-out; V0 ve V4'te 0. Araç zaman aşımını dalgası olan koşuda bağışlar
(`LoadReport.cs`: `stream.Timeouts == 0 || wave`), nereye düştüğüne bakmaz. Her koşunun olay dosyasından (`events.json`:
istemci başına başarısız gönderimler ve bağlantı kayıtları; çalışma klasöründe) altısı da dalganın dakikasındadır: gönderim
dalganın hedeflenen anından (kararlı durumun 12. dakikası) sonra hedeflendi, aynı bağlantı birkaç milisaniye sonra dalgayla
koparıldı (kapanış türü `Uncontrolled`, dalganın 5.000 koparmasından biri), istemci gönderimi ~16 sn sonra zaman aşımı saydı
ve 0,16–1,27 sn sonra açılan yeni bağlantısıyla koşunun sonuna dek sürdü.

| Koşu | Akış | Dalganın anından sonra hedeflendi (ms) | Bağlantının kopmasından önce (ms) | Zaman aşımı, hedeflenenden (sn) |
|---|---|---|---|---|
| V1 | sohbet | 50 | 14,9 | 15,96 |
| V2 | sohbet | 130 | 0,8 | 15,88 |
| V3 | sohbet | 852 | 1,4 | 15,17 |
| V5 | fan-out | 420 | 0,7 | 15,58 |
| V6 | sohbet | 72 | 0,7 | 15,94 |
| V7 | sohbet | 190 | 2,8 | 15,84 |

Dalganın 5.000 koparması her koşuda dalganın anından 2,6–16,6 ms sonra başlayıp 1.003–1.056 ms sonra bitti. İlk kaydın
rev-1..3'ünde koşu başına 8–13 zaman aşımı vardı (akış başına 1–9), temel kümede 0.

**Geçerlilik (4.2, `cpujudge.py`).** Sahibin sanal makineleri bu gece kümenin her koşusunda en az bir `vmmem` sürecinde
ardışık ≥ 1 mantıksal işlemcilik dönemler gösterdi (en az beş ayrı `vmmem` süreci), ve dalganın ilk beş saniyesinde
Windows Defender'ın ağ denetimi süreci (`NisSrv`) beş dalgada 1,01–1,22 mantıksal işlemci kullandı (katı kural: tek
örnekte ≥ 1).

| Koşu | Patlama | Dalga | Sürekli | Neden (atılan evre) |
|---|---|---|---|---|
| V0 (kayıt dışı) | atılır | atılır | atılır | `vmmem` ardışık 1,05–1,10 (patlama), 1,21 / 1,62 / 2,59 ve `NisSrv` 1,11 (dalga), dört ayrı `vmmem` dönemi (sürekli) |
| V1 | tutar | atılır | atılır | `NisSrv` 1,22 (dalganın 5. sn'si); `vmmem` 1,22 / 1,03 / 1,00 / 1,09 ardışık |
| V2 | tutar | tutar | atılır | `vmmem` ardışık 1,00–1,32 (iki süreç, iki dönem) |
| V3 | tutar | tutar | tutar | `vmmem` tek örnekler 1,12–1,28 |
| V4 | tutar | atılır | atılır | `NisSrv` 1,01; `vmmem` 1,09 / 1,59 ardışık |
| V5 | tutar | tutar | tutar | `vmmem` tek örnekler 1,09–1,24 |
| V6 | tutar | atılır | atılır | `NisSrv` 1,06; `vmmem` 1,04 / 1,22 / 2,72 |
| V7 | tutar | atılır | tutar | `NisSrv` 1,09; `vmmem` tek örnekler 1,02–1,10 |

Atılan evrelerin hepsi sınırın çok altında geçti (bozulma altında tuttu, 4.2); karar vermezler. Diskin kuralı (hi) 2 ve (hl) 3
ile (hn) 2 hiçbir evrede uygulanmadı: kalan evre yok.

**Karar: madde 3'ün `rev` satırı tutar** (liderin kararı, `docs/m3-plan.md` P20 (ho) (1): geçerliliğin birimi evredir).
4.2 bir evreyi atar ("bir evre … atılır", "tutulan evre tam sayılır"); 4.3 ve 4.4 evreleri tek tek atıp geçerli evrelerin en
kötüsünü aldı; 5.1 her evreyi ayrı denetim sayar. Her evrenin üç geçerli ve geçen örneği var (fan-out / sohbet ack p99):
sürekli V3, V5, V7 (3,33 / 3,94; 3,29 / 3,80; 3,42 / 3,97); patlama V1, V2, V3 (3,61 / 4,04; 3,46 / 3,94; 3,33 / 3,93;
patlama V1–V7'nin hepsinde geçerli); dalga V2, V3, V5 (9,09 / 11,93; 12,80 / 14,75; 12,29 / 16,66; fan-out canlı teslim
11,18 / 14,78 / 14,71). Atılan her evre de geçti (bozulma altında tuttu, 4.2): sekiz koşunun sekizi de her evrede geçti
(dalga fan-out / sohbet ack p99 9,09–12,80 / 11,93–16,66; sürekli 3,28–3,68 / 3,80–4,60; patlama 3,33–14,43 / 3,93–15,13).

**Daha katı okuma (koşu bütün olarak geçerli olmalı).** Bu okumayla yedi kayıtlı koşunun yalnız ikisi (V3, V5) üç evresiyle
geçerlidir (ikisi de geçti) ve satır belirlenemezdi. Kayıt dışı V0 kümenin sekiz koşusuna sayıldı (benim seçimim); bu yüzden bu
okumanın izin verdiği sekizinci kayıtlı koşu alınmadı. İlk kaydın 5.2'sindeki rev-3 bütün olarak atılmıştı, ama iki nedenle
(sürekli yük ajanının koşunun ortasında kapanması ve 20:54:04'teki katı kural); tek bir evrenin atıldığı bir örnek değildir.

**`NisSrv`.** Süreç korumalıdır (işlemci maskesi okunamıyor, örnekleyici `0x0` yazar), yükü dalganın ilk saniyelerinde,
5.000 bağlantı yeniden kurulurken geliyor (sekiz dalgada beş kez ≥ 1, üçünde < 1); bizim trafiğimizin sistem tarafındaki payı
olabilir (`System` gibi), gösterilmedi. İlk kaydın izlenmeyen yargı betiği maskesi okunamayan süreçleri hiç yargılamıyordu
(`judge_pair.py`: maske 0-23'e değmiyorsa atla). Yukarıdaki sayım onu katı kuralla yargılar; yargılanmasaydı V7 de bütün
olarak geçerli olurdu. Lider bu süreç için kural eklemedi (P20 (ho) (2)).

**İzlenen sayılar.** Kabulün beklemesi koşudan koşuya artmadı: `resume` p99 sırayla 150 / 25 / 64 / 83 / 35 / 128 / 128 / 45 ms (V0–V7; `m3-wave3`'ün P1–P3'ünde 32 / 70 / 160), `sync` 181–197 (ikisi de koşu toplamı); `ReplayComplete` p99 2,00–2,50 sn (V3 en yüksek, 2.496 / en çok 2.608). Veritabanı küme boyunca 96,1M'den 103,4M
mesaja büyüdü. V5'in patlamasında yargılanan fan-out ve sohbet satırları geçti (14,43 / 15,13); düğümün patlamaya düşen
248 ms'lik gen1 duraklaması (03:48:04) sırasında patlamanın tepki onayı p99'u 179,58 ms'ye, değişikliğin canlı teslimi
p99'u 177,66 ms'ye çıktı (öteki koşuların patlamasında tepki onayı 4,02–5,55); bunlar yargılanmaz. Ret de o koşuda 556'ya
çıktı.

### 8.4 Web bütçeleri (madde 7)

**Plan (görev tanımından; bu metin kümeden sonra yazıldı).** 6.3 gibi: `main` `83a50d7`'nin web uygulamasının üretim derlemesi (betiğin kendi
derlemesi), `clients/tools/web-perf` (`main`'deki düzeltilmiş ölçü: satır kullanıcının görebildiği an sayılır, eski okuma
"old rule: in the DOM" diye aynı koşuda yanında yazılır; P20 (gz), (hb)), `--feature-level 3 --variants fix`, doğal hızda beş
koşu ve yanında 4× kümesi; tarayıcı ve alt süreçleri sınırsız; iki küme durmuş, bizim başka hiçbir şeyimiz koşmuyor (yalnız bir
işlemci örnekleyicisi). Paket boyutu `apps/web`'in `size` betiğiyle (aynı commit'in `vite build`'i). Kapı doğal hızdadır,
beş koşunun ortancası; 4× kayıttır.

**Koşul.** 2026-12-04 04:55:07–04:57:54 UTC; Edge 158.0.4370.45, yeni headless, 1920×1080; pilot duraklatılmış (tarayıcıları
24-31'de boşta); yabancı yük: `vmmem` tek örnekte 1,06 (04:57:16, 4× koşuları sırasında). Ham çıktı
`docs/m3-runs/retake/web-perf-2026-12-04.txt` ve `web-size-2026-12-04.txt`.

| Bütçe (§1.3 madde 7, §6) | Sınır | Doğal hız (beş koşunun ortancası, en az–en çok) | Aynı koşularda eski okuma | Sonuç | 4× (kayıt) |
|---|---|---|---|---|---|
| İlk yükleme paketi, gzip | ≤ 250 KB | 248,07 KB | – | **tutuyor** (pay 1,9 KB) | – |
| HTML gelişi → konuşma listesinin yerel depodan ilk satırı | ≤ 500 ms | 373,2 (364,5–442,7) | araç bu satırın eski okumasını yalnız gezinmenin başından yazar: 1.352,2, yeni okumayla aynı | **tutuyor** | 1.054,7 |
| Soğuk açılış → yazmaya hazır (gezinmenin başından) | ≤ 1,5 sn | 1.405,4 (437,6–1.503,0) | 1.405,4 | **tutuyor** (beş koşunun biri 1.503) | 1.969,3 |
| Kanal geçişi diskten (ilk açılış → en yeni satır) | ≤ 120 ms | 27,1 (26,2–31,0) | 27,0 | **tutuyor** | 121,5 |
| Kanal geçişi bellekten (yeniden geçiş → en yeni satır) | ≤ 50 ms | 22,5 (22,0–24,3) | 22,5 | **tutuyor** | 53,3 |
| 100k konuşmada 60 fps (yukarı kaydırma 6 sn, 5.000 px/sn) | 60 fps | teslim edilen 60 Hz kare %100 (100–100); p99 kare 18,0; en uzun 20,3; zıplama 0 px | – | **tutuyor** | %96,9; zıplama 374 px |

"Hiç görünmedi" satırı yok: atlama hedefi beş koşunun beşinde görünür oldu ("never shown … in 0 of 5 runs"), ilk okunmamış
satıra beşinde ulaşıldı. Soğuk açılışın sayfa HTML'i beş koşunun dördünde ~980 ms'lik tarayıcı bekleyişinden sonra geldi
(README'nin açık noktası); bekleyişsiz koşuda yazmaya hazır 437,6 ms.

Öteki sayılar (doğal / 4×): HTML gelişi → ilk zaman çizelgesi satırı 428,0 / 1.306,1; 100k konuşmanın ilk açılışı 30,2 /
153,4; gönderim → bekleyen satır 50 satırlık pencerede 12,5 / 56,2, büyümüş pencerede 32,5 / 134,1; `seq`'e atlama 29,6 /
127,0; 4.000 geride ilk okunmamışta açılış 148,7 / 391,2 (satırlar görünür, gösterge yok: 211,0 / 537,7); basılabilir tepki
çipleri her koşuda 6. Bu kümede bütün satırlarda yeni ve eski okuma birbirinin 0,3 ms içinde: bu yapıda gizli çizilen satır yok.

**Karar: madde 7'nin web bütçeleri doğal hızda tutar** (paket, liste, yazmaya hazır, iki geçiş, 100k'da kare). İlk kaydın tutmayan
satırı, bellekten geçiş, 56,9 ms'den 22,5 ms'ye indi. Paket bütçesinin payı küçüktür (248,07 / 250 KB).

**6.3'ün eski ölçüyle okunan satırları (not; 6.3'ün sayıları yerinde kalır).** 6.3 satırı bekleyen her ölçüyü satırın DOM'a
girdiği anda okudu: liste ilk satırı, yazmaya hazır, diskten ve bellekten geçiş (ve ek sayı olarak 100k açılışı, atlama, ilk
okunmamış, gönderim). Düzeltilmiş ölçünün o dönemin uygulamasında gösterdiği, `clients/tools/web-perf/README.md`'nin son
bölümündeki tablodadır ("önce" = `main` `154ec4d`'nin uygulaması, 6.3'ün ölçtüğü `deaddec`'ten sonraki ama `m3-web-open`'dan
önceki yapı; aynı yapı değildir, en yakın ölçülmüş olandır): diskten ilk açılış görünür 216–218 ms (eski okuma 67–70), bellekten
geri dönüş 25,1 (25,1), soğuk açılış → yazmaya hazır 1.585–1.587 (aynı), belge → ilk zaman çizelgesi satırı 579–587 (456),
100k açılışı 220–222 (69), atlama hedefi hiç görünmedi (65), ilk okunmamış 432–433 (200–202), büyümüş pencerede gönderim 178 (38–39).
6.3'ün "diskten geçiş 60,8 ms"i o yüzden görünen satırın anı değildi: o döneme en yakın ölçülmüş yapıda görünür satır
216 ms'dedir (sınır 120); deaddec'in kendisi düzeltilmiş ölçüyle ölçülmedi. Bugünkü yapı 27,1 ms ile tutar.

### 8.5 Özet, atılanlar, ölçülmeyenler

| Satır | Karar | Belirleyen koşular |
|---|---|---|
| Madde 4, arama p99 < 100 ms (500M, yük yanında) | **tutar** | M1, M2, M3: p99 76,3 / 75,2 / 74,6 ms; aşan 41 / 35 / 28 (sınır 133) |
| Madde 4, görünürlük p99 ≤ 2 sn | **tutar** | M1, M2, M3: en kötü p99 663 ms |
| Madde 3, `rev` (sürekli, patlama, dalga) | **tutar** (geçerliliğin birimi evre; liderin kararı, P20 (ho) (1)) | Geçerli ve geçen evreler: sürekli V3, V5, V7; patlama V1, V2, V3 (V1–V7'de geçerli); dalga V2, V3, V5. Sekiz koşunun hepsi her evrede geçti; atılan evreler bozulma altında tuttu. Koşu bütün olarak sayılsaydı (daha katı okuma) yedi kayıtlı koşunun ikisi (V3, V5) geçerli olur ve satır belirlenemezdi; V0 sekize sayıldığı için o okumanın izin verdiği bir kayıtlı koşu daha alınmadı (8.3) |
| Madde 7, web bütçeleri | **tutar** | Beş koşunun ortancası, doğal hız (8.4) |

**Madde 3'ün temel kümesi.** Temel küme bu yapıda yeniden alınmadı; liderin kararıyla (`docs/m3-plan.md` P22, madde 3) `rev`
kümesinin geçerli sürekli evreleri (V3, V5, V7: temel yükün kendisi, üstüne saniyede 20 tepki ve 5 düzenleme, 5.3'ün 50M'lik
verisinin yaklaşık iki katında) onun yerine geçer, çünkü sınır mutlaktır ve daha ağır yükte tutan sınır tutmuştur: fan-out /
sohbet ack p99 3,33 / 3,94, 3,29 / 3,80, 3,42 / 3,97 ms (sınır 30), fan-out canlı teslim p99 4,86 / 4,71 / 4,92 ms (sınır 150).

**Atılan ve kayıt dışı koşular.** W0 (kayıt dışı ısınma; soğuk, 125 aşan, p99 99,3); V0 (kayıt dışı; geçti; 4.2 üç evresini de
atardı); V1, V2, V4, V6, V7'nin evreleri 8.3'ün tablosundaki nedenlerle atıldı (hepsi geçmişti: bozulma altında tuttu). Arama kümesinde atılan koşu
yok. Durdurulan ya da sayılmayan başka koşu yok.

**Uygulamada bir sapma.** M1 sıralayıcıya "M1,M2,M3" tek dizesiyle geçti ve tek başına koştu; klasörü sonradan M1 adını aldı,
arama istemcisinin raporundaki koşu kimliği "M1,M2,M3"tür. M2 ve M3 ondan 9 sn ve 30 sn sonra başladı (aynı tutuş).
`Run-V.ps1`'in ilk satırı eski sürücüden kalma "flag taken" yazar: bayrak alınmadı (makine ayrılmış bayrakla tutuluyordu).

**Ölçülmeyenler.** 7.9'un iki tatbikatı (yeniden kurma ve düğüm öldürme) kendi paketlerinde (`m3-drills`) ardından gelir. Kabulün
tepe değerleri (en çok çalışan / bekleyen okuma) dökümde yok; dakikalık metrikler okunmadı. `NisSrv`'nin yükünün bizim
trafiğimizden gelip gelmediği gösterilmedi. Üretecin alma yanının gecikmesi (P20 (hn) 2, F1) ölçülmüyor. Web satırları gerçek
düğümsüzdür (6. bölümün okuma kuralı aynen). Arama yürüyüşünün kendi süresi (olay 3503, `Debug`) kaydın düzeninde yoktur. P20
(bo) (silinen metin temizliğinin maliyeti) ayrıca ölçülmedi.

**Düzenek, ölçümden sonra** (2026-12-04 ~05:10 UTC): iki kümenin düğümleri, arama süreçleri ve LocalDB örnekleri durmuş;
`cluster.json`'lar kaydın düzeninde (`m3search`'ünkü değişmedi); dört veritabanı dosyası E:'deki klasörde; Extended Events
oturumu yok. `machine-reserved.flag` son kayıtlı koşu (web, 04:57:54) biter bitmez, 04:58:07 UTC'de kaldırıldı.

### 8.6 Tatbikatlar: sorgular altında yeniden kurma ve silinen metin temizliği (2026-12-04, `m3-drills`)

Yeniden ölçümün dışarıda bıraktığı iki tatbikat. Kayıt kümesi değildirler: 4.2'nin geçerlilik kuralları uygulanmadı, hiçbir
gecikme satırına karar vermezler. Cevapladıkları, çıkış kriterinin iki cümlesidir. Ham dosyalar `docs/m3-runs/retake/drills/`:
koşu başına yükün ve arama istemcisinin raporu (`R1-*`, `P1-*`) ve `drills-summary.txt` (arama süreçlerinin olayları, pencere
sayımları, 500M'lik indeksin son commit'i önce ve sonra). İşlemci, disk ve bellek örnekleri, SQL görüntüleri, düğüm dökümleri
ve istek başına satırlar çalışma klasöründe durur (süreç adları, kimlikleri ve yerel yollar taşırlar).

**Ortak koşullar ve kaydın kümelerinden farkları.**

| Kalem | Değer |
|---|---|
| Yapı | `main` `36a9681`, Release, ayrık çalışma ağacında; sunucu kodu 8.1'in `83a50d7`'siyle aynı (aradaki commit'ler yalnız belge). İndeks biçimi 4 (ana dal 4 okur; iki kümenin indeksi de 4, açılmadan commit verisinden okundu) |
| **İşlemciler** | **Kaydın kümelerinden farklı:** üreteçler ve arama istemcisi 0-7, SQL 8-15 (iş nesnesi; yük aracı sonda `0xFF00` geri okudu), api düğümü, arama süreçleri ve yeniden kurma komutu **16-23** (kayıtta 16-31). 24-31'de pilotun istemcileri çalışıyordu; pilot duraklatılmadı ve hiçbir şeyine dokunulmadı |
| Arama mesh'i | Açık (`search up --mesh on`): sorgular arama süreçlerine gider (7.9 gibi). `m3pair`'in kayıt düzeninde kapalıdır; küme tanımı sonda bayt bayt kaydın düzenine geri kondu |
| Veritabanı dosyaları | 8.1'deki gibi ikinci diskte; `tempdb` her örnek başlatmasından sonra 256 / 128 MB; Extended Events oturumu yok, ayar değişmedi |
| Pilot | Çalışıyordu (24-31) |
| Bayrak | Her tatbikat `load-running.flag`'i tuttu; `machine-reserved.flag` yoktu |

**Durdurulan denemeler.** Tatbikat 1'in ilk denemesi (R0, 06:00–06:17 UTC) ilk 10 dakikasında saniyede 9.150–9.800 belge tarıyordu;
190 dakikalık sorgu istemcisi yer değiştirmeden önce bitecekti: durduruldu (yeniden kurma komutu sonlandırıldı; yarım kuşağı ürün bir
sonraki açılışta kendisi sildi) ve istemci 260 dakikayla yeniden başlatıldı. Tatbikat 2'nin iki erken denemesi beklerken durduruldu:
biri sürücünün saat ayrıştırma hatasıyla (hiçbir şey başlamadı), öteki (05:41–05:44) LocalDB örneği sürücünün beklemesi sırasında
kendiliğinden durduğu için (yeniden başlayan SQL süreci iş nesnesinin dışındaydı; yükten önce durduruldu, temizlik geçişi başlamadı).

#### Tatbikat 1: `m3pair`'de sorgular altında `yanki search rebuild` (R1, 06:18–10:54 UTC)

**Plan.** 7.9'un düzeni: madde 3'ün yükü (`load --search`, 15.000 istemci, 200 + 500 msg/s; 270 dk kararlı) ve kararlı durumun
2. dakikasından saniyede 20 sorgu (50M'lik verinin altı sorguluk karışımı, 7.8; sonda açık; 1 dk ısınma + 260 dk), sorgu
istemcisinin 60. saniyesinde arama süreci 0'ın dizininde ürünün komutu `yanki search rebuild` (sınırsız tarama). **Önceden yapılan
hesap:** başta ~104M mesaj ve tarama sırasında eklenenler; 7.9'un hızıyla (yük ve sorgu altında 13.800 belge/sn) ve bu düzenekte
iki kurmanın 8 işlemcide aldığı hızla (14.570) bugün 16-23'ü api düğümü ve iki arama süreciyle paylaşan kurma için 10.000–15.000
belge/sn, yani 1,9–3,0 saat; C:'ye ikinci bir kuşak, eskisi kadar (~31 GB) artı aradaki belgeler, 32–34 GB. Gerçekleşen hız
aralığın altına düştü; istemci süresi R0'dan sonra buna göre uzatıldı.

| Sayı | Değer |
|---|---|
| Başlangıç | yeniden kurma 06:25:03,8; sorgu istemcisi 06:24:03 – 10:45:04 |
| Tarama | 104.194.881 belge, 10.667 sn (**9.768 belge/sn**), 09:22:51'de bitti, yetişme başladı |
| Kurma bitti (olay 3605) | 09:38:46: `gen-20261204T062504353-15c5` `current` oldu, 112.341.024 belge, **11.622 sn (193,7 dk)**; komut 0 ile çıktı |
| Çalışan süreç (s0) | 09:38:47 yeni kuşağı açtı, 09:39:11 ısıttı (31 kesim; özetler 2,4 sn, okuma 21,8 sn), yetiştirdi ve **09:40:37,131'de değiştirdi** (olay 3609, `…b6f3` → `…15c5`); eski kuşağı 09:40:38'de kapattı, klasörü 09:40:49'daki listede yoktu |
| C: | Yeni kuşak yer değiştirmeden önce en çok 36,1 GB, eskisinin (33,5 GB) yanında; C:'nin boş alanı en az 370,7 GB |
| Veritabanı | 104.071.744 → 115.502.727 mesaj; veri dosyası 33.139 → 36.770 MB dolu (44.000) |

**Yer değiştirme sorgu trafiğinin içindeydi:** istemcinin başlangıcından 3 sa 16 dk sonra, bitişinden 64,5 dk önce.

**Sorgular** (her istek kendi süresiyle; süreler ms; pencereler istemcinin istek satırlarından, `drills-summary.txt`'teki
pencere sayımları; istemcinin kendi raporu `R1-search.json` yalnız ısınmadan sonrasını sayar):

| Pencere | İstek | 200 olmayan / başarısız | p50 | p99 | En çok |
|---|---|---|---|---|---|
| Bütün koşu, 1 dk ısınma dahil (06:24–10:45; istek satırlarından) | 320.749 | 0 / 0 | 15,4 | 49,3 | 374,6 |
| Bütün koşu, ısınmasız (`R1-search.json`'un `all`'u) | 319.513 | 0 / 0 | 15,4 | 49,4 | 304,7 |
| Kurma boyunca (06:25:03,8 – yer değiştirme) | 240.383 | 0 / 0 | 16,9 | 52,1 | 304,7 |
| Hazırlık (kurmanın bitişi – yer değiştirme, 111 sn) | 2.295 | 0 / 0 | 18,5 | 56,6 | 93,8 |
| **Yer değiştirmenin dakikası** (09:40:07 – 09:41:07) | 1.229 | 0 / 0 | 17,4 | **48,6** | 79,6 |
| Yer değiştirmeden önceki 60 sn | 1.240 | 0 / 0 | 18,2 | 54,0 | 79,6 |
| Yer değiştirmeden sonraki 60 sn | 1.227 | 0 / 0 | 15,5 | 39,4 | 67,0 |
| Yer değiştirmeden istemcinin sonuna | 79.126 | 0 / 0 | 12,5 | 33,6 | 102,1 |

Sonda (7.8'in grubu, 27.932 örnek): zaman aşımı 0; kurma boyunca p99 698–720 ms; yer değiştirmenin dakikasında en çok
1.016–1.135 ms, ardından gelen dakikada 1.223 ms (sınır 2 sn).

**Yer değiştirmeden sonraki sorguları yeni kuşak yanıtladı (gösterildi).** (1) Api düğümü her isteği hazır arama süreçleri
arasında sırayla dağıtır (`SearchMeshClient`, döndürme); s0 ve s1 durum satırlarının 2 sn'lik okumasının hepsinde (koşu boyunca
7.802'şer) hazırdı. (2) `metrics_1m`'de hiçbir dakikada `search.failovers` satırı yok: hiçbir istek ilk hedefinden ötekine
geçmedi. (3) Süreçlerin sayacı (`yanki.search.query_duration`, sonuç `ok`, sürecin bütün ömrü): s0 210.189, s1 210.190; s0
başarısız sorgu yazmadı, payını yer değiştirmeden sonra da aldı. (4) s0 09:40:38'den sonra yalnız yeni kuşağı açık tutuyordu (eski
kapandı, klasörü silindi). Yeni kuşak ayrıca ayırt edilir: 31 kesim (eski 39).

**Yanındaki yük** (yük aracının raporu bütün 4,5 saat için tek dağılım verir): geçti; fan-out / sohbet ack p99 16,23 / 19,21
ms, en çok 882 / 933 ms; canlı teslim p99 19,93 / 22,83 ms (8.3'ün sürekli evresi 16-31'de 3,3–3,7 / 3,8–4,6). Raporlanır,
yargılanmaz. **Yavaş onaylar kurmanın içinde:** raporun 100 ms'yi aşan onay listesi (`slowAcks`, fan-out 932, sohbet 2.420; hepsi
tutulmuş) zamanlarıyla pencerelere ayrıldı: kurmadan önce 37 + 96 (hepsi 06:22'de, yükün ısınma dakikalarında), **kurma boyunca
(06:25:03,8 – yer değiştirme) 895 + 2.324** (en çok 882 / 933 ms; taramada 759 + 1.970, yetişmede 136 + 354; son yavaş onay
09:30:06), yer değiştirmeden yükün sonuna kadarki ~73 dk'da **0 + 0**. Aynı 16-23 düzeninde Tatbikat 2'nin yükü (tek arama süreci,
kurma yok) 2,67 / 4,07 ms'de kaldı. Farkı işlemci düzeni değil, sınırsız yeniden kurma taramasının api düğümüyle 16-23'ü paylaşması
açıklar. Kurma penceresinin kendi p99'u ham dosyadan çıkmaz (dağılım bütün koşu için tek); bütün koşunun p99'u 30 ms'nin altında
kaldı, kurmanın onayları en çok ~0,9 sn'ye itti. `Yanki:Search:RebuildRowsPerSecond`'un (P20 (ac), (eh)) varsayılanı bu sayıyla
yeniden ele alınacak mı, liderin kararıdır; bu kayıt onu kapatmaz.

**500M için hesap (ölçüm değil):** bu hızla (9.768 belge/sn, 8 işlemci, yük ve sorgular altında) 500M'lik tarama ~51.200 sn ≈
14,2 saat; 7.9'un 16 işlemcili hesabı 6,2–10,1 saatti.

**Kriterin cümlesi: sorgular altında yeniden kurma sorgu kaybetmez.** Kurma boyunca ve yer değiştirmenin dakikasında başarısız
sorgu 0, 200 olmayan yanıt 0; yer değiştirmenin dakikasının p99'u 48,6 ms (kurma boyunca 52,1).

#### Tatbikat 2: `m3search`'ün 500M'lik indeksinde bir silinen metin temizliği geçişi (P1, 11:41–12:27 UTC)

**Geçiş ürünün içinde nasıl başlar** (kod: `SearchIndexHost.StartPurgeIfDue`, `DeletedTextRule`; belge: `docs/operations.md`
§4.5 "Silinen metin"; `docs/search.md` diye bir belge yok). Düğüm dakikada bir bakar; indekse ulaşan en eski silmenin yaşı
"sınır eksi öncelik süresi"ni geçince geçiş başlar (öncelik: son geçişin iki katı, en az 1 sa, en çok sınırın yarısı; sınır
`Yanki:Search:DeletedTextMaxAgeHours`, varsayılan 168, en az 1). Geçişi elle başlatan bir komut ya da uç yok; zamanlamanın dışında
başlatmanın ürün içindeki yolu bu belgelenmiş ayardır. İndeksin saati (son commit'ten, yazıcı açmadan okundu)
2026-12-02T18:50:50,6Z idi; sınır bu koşu için 42 sa verildi (küme tanımının düğüm ayarı, koşudan sonra tanım bayt bayt geri
kondu), geçiş 11:50:50,6'dan sonraki ilk bakışta, sorgu penceresinin 3. dakikasında başlayacaktı. Bundan sonraki ilk
varsayılan geçiş 2026-12-11 ~10:52Z'dir.

**Önceden yapılan sınır.** Son commit: 43 kesimin 3'ünde silme (1.526.407 silinmiş belge), bu üç kesim 4,69 GB. Açılıştaki son 15
dakikanın yeniden uygulanması en yeni kesimlerde de silme bırakır; beklenti en çok ~6,6 GB yeniden yazma, belgedeki hızla (28–35
MB/sn) 3–4 dk; her kesimde silme olsaydı üst sınır indeksin tamamı (112,6 GB) ve ~1 saat. Ek disk aynı anda yaklaşık bir kesim
(≤ 3,4 GB) ve uzun sorguların tuttukları; C:'de ~407 GB boş: 100 GB'ın altına inme olasılığı yok.

**Plan.** Madde 3'ün yükü (`load --search`, 40 dk) ve saniyede 20 sorgu (7.2'nin karışımı, sonda açık, 1 dk ısınma + 34 dk),
tek arama süreci, 8.2'nin düzeni ama 16-23'te. Süreç geçişten 10 dakika önce soğuk başladı (ısınma 70 sn okuma).

| Sayı | Değer |
|---|---|
| **Geçiş** | 11:51:47,9 başladı (olay 3617, en eski silme 41,0 sa), 11:57:11,2 bitti (olay 3618): **323 sn** |
| Yazılan (geçişin kendisi) | İndeksin commit verisinden (`drills-summary.txt`, önce / sonra): geçiş dört kesimi yeniden yazdı, `_17cz`, `_1ihc`, `_1sv9`, `_25ib` (6,53 GB, üçünde silme) → `_26fv`, `_26ka`, `_26og`, `_26sr` (5,90 GB, silme 0); **~5,9–6,5 GB, 323 sn'de ~18–20 MB/sn**, önceden verilen ~6,6 GB sınırının içinde. Ara birleştirmeler son commit'te görünmez; sayı geçişin yazdığının alt sınırıdır |
| Yazılan (C:'nin tamamı, üst sınır) | C: geçiş boyunca 12,7 GB yazdı (öncesi ve sonrası 3,5 MB/sn ≈ 1,1 GB çıkarılınca ~11,5 GB, ~36 MB/sn). C:'de geçişle aynı anda pilot, besleme, kendiliğinden birleştirmeler ve sayfalama da yazar: bu sayı geçişin değil, o 323 sn'de C:'ye yazılan her şeyin üst sınırıdır. İndeks klasörü en çok +1,46 GB (112,83 → 114,29 GB), geçişten sonra 112,28 GB |
| Besleme | Durum satırı (2 sn'de bir okundu) her okumada hazır; satırın gecikmesi geçişte en çok 15 ms (öncesi 32, sonrası 25). `metrics_1m`'de dakikalık en çok gecikme geçişin dakikalarında 1.108–1.143 ms, geçişsiz dakikalarda da 1.105–1.227 ms (geç satırların yeniden denetimi, 7.8). Arama sürecinin geçişteki en uzun duraklaması 119 ms'lik gen2 GC (11:55:35) |
| Sorgular, geçiş boyunca | 7.159 istek, hepsi 200, başarısız 0; p50 11,5, **p99 96,1**, en çok 611,3 ms; 100 ms'yi aşan 63 |
| Sorgular, geçişten önce (3,4 dk) / sonra (25,2 dk) | 4.624 / 33.202 istek, hepsi 200; p99 116,8 / 81,7 ms; en çok 364,8 / 336,3 |
| Sonda, geçiş boyunca | zaman aşımı 0; p99 654–773 ms, en çok 1.148 |
| Yük | geçti; fan-out / sohbet ack p99 2,67 / 4,07 ms (bütün koşu) |

Geçişten önceki dakikaların yüksek p99'u soğuk sürecin indeksi diskten sayfalamasıdır (8.2'nin ılık kuralının dışında; bu sayılar
kayıttaki arama satırıyla karşılaştırılmaz).

**İndeks geçişten sonra bütün.** Aynı kuşak (`gen-20261202T103520739-c8c3`, `current` değişmedi), biçim 4, 53 kesim, 523.942.977
canlı belge (önce 522.178.127; fark koşunun beslemesi), son commit'te silinmiş belge 0, saat geçişin başlangıcı, son geçişin süresi
323.236 ms commit verisinde. Geçişten sonraki 33.202 sorgunun hepsi 200. `index-format3` klasörü açılmadı; o klasöre yalnız
ürünün biçim 4'lü süreci yazdı.

**Kriterin cümlesi (P20 (bo)): 500M'de bir temizlik geçişi bu düzenekte 323 sn sürdü ve ~6 GB yeniden yazdı; besleme ve sorgular
sürdü, başarısız sorgu yok.** Silmeler son kesimlerde toplu olduğu için (üç kesim, 4,7 GB) bu, belgedeki "her kesimde silme"
durumunun (indeksin tamamı, ~1 saat) değil, bugünkü indeksin sayısıdır: **en iyi durumdur**. P20 (bo)'nun açık sayısı (silmeleri
geçmişe yayılmış 500M indeksin haftalık geçişi, tahmini 45–60 dk, ve o sırada beslemenin en yavaş uygulaması) bununla ölçülmüş
olmaz. Satırın bu en iyi durumla mı kapanacağı, yoksa ~1 saatlik sınırla M3'ün açık kaydı ya da M7'nin listesi olarak mı
kalacağı (parti uygulama süresinin ölçeri ve geçişi elle başlatan bir komutla birlikte) liderin kararıdır; bu kayıt onu kapatmaz.

**Ölçülmeyenler.** Beslemenin parti uygulama süresi için ürünün ölçeri yok: "en uzun duruş" yukarıdaki dolaylı görüşlerdir
(durum satırının gecikmesi, dakikalık en çok gecikme, sürecin duraklamaları), parti başına süre değildir. Tatbikat 1'in yükünün
p99'u yalnız bütün koşu için var (kurma penceresi yalnız 100 ms'yi aşan onayların sayısıyla ayrıldı). Her silmesi bütün geçmişe yayılmış bir 500M indeksin geçişi alınmadı. Kayıt düzeninin
(16-31) işlemcileriyle alınmadı.

**Düzenek, tatbikatlardan sonra** (12:28 UTC): iki kümenin düğümleri, arama süreçleri ve LocalDB örnekleri durmuş; iki
`cluster.json` tatbikatlardan önceki baytlarıyla; `m3pair`'in s0'ı `gen-20261204T062504353-15c5`'i (yeni kuşak), s1'i
`gen-20261202T111559111-d672`'yi tutar. `m3search`'ün 500M'lik indeksi artık başka biçimdedir: tatbikattan önce okunan son
commit'te 43 kesim ve 1.526.407 silinmiş belge, şimdi 53 kesim (on küçük yeni kesim, dört kesim yeniden yazılmış), silinmiş 0,
+1,76M belge. 43 kesim 8.2'nin kümelerinden sonra kalan düzendir (kümeler büyük kesimleri aynı olan bu düzende koştu); bu indekste alınacak bir arama satırı koşusu (örneğin
`m3-search-skew`'den sonra) 8.2 ile karşılaştırılırken kesim düzeninin farkı yanına yazılır.
