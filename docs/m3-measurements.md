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
- **Düzen: belge kimliği sırası zaman sırası olmalı.** Canlı besleme zaman sırasıyla gelir; `LogByteSizeMergePolicy` yalnız komşu
  segmentleri birleştirdiği için her segment eskiden yeniye sıralı ve segmentlerin zaman aralıkları ayrık kalır. Sorgu segmentleri
  en yeniden başlayarak okur, eskiden yeniye sıralı bir segmenti sondan başa pencerelerle okur ve k'ıncı sonuçtan yeni bir şey
  kalmayınca durur. Bu düzende sıradan bir kullanıcının yaygın sözcük sorgusu 30M belgede ~6.000 posting okur ve 1–2 ms sürer
  (p99 ≤ 3 ms); okunan posting sayısı belge sayısına bağlı değildir.
- **Tarama sırası (konuşma, `seq`) bu özelliği bozar**: yanıt kuyruktaki yeni segmentlerde değilse sorgu terimin bütün postinglerini
  okur (30M'de yaygın sözcük 2,9M posting, 0,25–0,5 sn; 500M'de saniyeler). Yeniden kurma ya SQL'i zaman sırasıyla okumalı ya da
  sonunda bir sıralama geçişi yapmalıdır; sıralama geçişi ölçüldü ve pahalıdır (taramanın 2,7 katı, §1.5). Canlı beslemede sıralama
  birleştirme politikası posting sayısını biraz daha düşürür ama indekslemeyi ~5 kat yavaşlatır; önerilmez.
- **Süzgeç: posting başına doc values ile denetim + sorgu başına bir karma tablo.** Madde sınırı yoktur (100.000 konuşma ölçüldü,
  karma tablo ~2,5 ms) ve maliyet erişim listesinin boyuna değil, kullanıcının görebildiği belge payına bağlıdır: ~k / pay posting.
  Payı küçük kullanıcıda (100 konuşma; ya da sessiz bin konuşma) bu 150.000–1.000.000 posting, 30–220 ms eder; orada süzgeçle
  sürülen biçim (konuşma terimlerinden bit kümesi, terimle kesişim) 1–18 ms'dir ama konuşma sayısıyla büyür (20.000 konuşmada 30–230
  ms, 100.000'de 200–1.040 ms). İkisi birlikte, sorgudan önce bilinen iki sayıyla (terimin df'i, kullanıcının görebildiği belge sayısı)
  seçilir. `BooleanQuery` ile konuşma süzgeci 1.025'inci maddede `TooManyClausesException` atar; Lucene'in hazır sıralı araması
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
| `dv` | Terimin postingleri sürer. Her posting doc values ile denetlenir: konuşma kimliği (iki yarı) sorgu başına kurulan bir karma tabloda aranır, `seq` sınırla karşılaştırılır. Segmentler en yeni zamanlısından başlayarak okunur; k sonuç dolduktan sonra en yeni zamanı k'ıncı sonuçtan eski olan segment atlanır. Yeniden eskiye sıralı segmentte k'ıncıdan eski ilk postingte durulur; eskiden yeniye sıralı segment sondan başa pencerelerle (ilk pencere 4.096 belge, her adımda iki katı; her pencere postingleri yeniden arar ve atlama listesiyle başına gider) okunur. Segmentteki posting sayısı 4.096'dan azsa tek ileri okuma |
| `bitset` | Erişim listesi sürer: `TermsFilter` her segmentte konuşma terimlerinden bir bit kümesi kurar, terimin postingleriyle sıçramalı kesişim; `seq` sınırı doc values ile; segment sırası ve duruşlar `dv` ile aynı |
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

`bitset` biçimi (iki geçişin kötüsü):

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
  her olağan profilde birkaç bin postingte bitiriyor: canlı besleme kendiliğinden bu düzeni üretir, yeter ki birleştirme politikası
  komşu segmentleri birleştirsin (`LogByteSizeMergePolicy` ya da `LogDocMergePolicy`). Varsayılan Tiered yaygın sözcükte yine iyi
  (yanıt en yeni küçük segmentlerdedir) ama orta sıklıktaki terimde 3–4 kat çok posting okuyor (`thanks`, `member-1000`: 20.262'ye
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
- Sorgu kendi segment döngüsünü yazar: segmentleri zaman aralığına göre en yeniden eskiye gezer, atlanabileni atlar, eskiden yeniye
  segmenti sondan pencerelerle okur. Segment başına en küçük ve en büyük zaman ile sıra bilgisi segment açılınca bir kez hesaplanır
  (bu araçta doc values taramasıyla; ürün segmentin tanı bilgisine ya da açılışta önbelleğe yazabilir).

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
  min(df, k × N / görünür) ~20.000'in (≈ 4 ms) altındaysa `dv`, değilse süzgeçle sürülen biçim. Bu ölçümde kural, `scan-tiered` dışındaki
  beş düzenin 120 sorgusunda (düzen × profil × terim) iki biçimin hızlısını ya da ona yakın olanı seçerdi (yalnız iki hücrede seçilen %20'den fazla yavaş:
  `quiet-1000`/`kaydetmis`, 17,5'e karşı 13,9 ms ve 18,5'e karşı 15,3 ms). `scan-tiered`'da erken durma olmadığı için tahmin tutmaz.
- Açık kalan uç: hem çok konuşmalı hem payı çok küçük bir kullanıcı (ör. 100.000 sessiz DM). Orada iki biçim de pahalıdır; süzgeçle
  sürülen biçimin `TermsFilter` yerine segment başına seyrek küme kurması (görünür belge sayısı kadar iş) ya da konuşma başına
  postinglerin doğrudan birleştirilmesi `m3-search-index`'in işidir.

**Paket sürümleri.** Bütün `Lucene.Net*` aynı ön sürüme (4.8.0-beta00018) sabitlenir. Ürünün gereksindiği paketler: `Lucene.Net`
ve `Lucene.Net.Analysis.Common` (çözümleyici zinciri). `Lucene.Net.Queries` yalnız `TermsFilter` için gerekir; süzgeçle sürülen
biçim kendi seyrek kümesini kurarsa gerekmez. `Lucene.Net.Misc` (sıralama) önerilen düzende gerekmez. Vurgu için
`Lucene.Net.Highlighter` (`Memory` ve `Queries`'i çeker) bu adımda denenmedi; parçacık ve vurgu aralıkları saklanan gövdeden ve
çözümleyicinin konumlarından da üretilebilir (`m3-search-index`'in seçimi).

### 1.8 İkinci adımdan önce bilinmeyenler

- **500M'de süre.** Erken durmanın okuduğu posting sayısı belge sayısına bağlı değil; ama erken duramayan sorgular (az eşleşen terim:
  sonuç k'dan azsa bütün postingler okunur) df ile büyür: `kaydetmis` (%0,1) 30M'de 30.000 posting, ~6–17 ms; 500M'de ~500.000
  posting, ~100 ms tahmini, bütçenin (p99 ≤ 60 ms) üstünde. İkinci adım bu katmanı ölçmeli; çare adayları: df'i k / pay'dan büyük
  olmayan terimde süzgeçle sürülen biçim (yukarıdaki kural zaten seçer) ve posting başına maliyetin düşürülmesi (iki 64 bitlik doc
  values yerine tek bir yoğun konuşma numarası; şu an ~0,2 µs/posting).
- **Soğuk önbellek.** Bütün sayılar sıcaktır. 500M'de indeks ~75 GB olur (154 B/belge; K9'un alanlarıyla değişir) ve belleğe
  sığmayabilir; pencereli okumanın rastgele erişimi soğuk diskte ölçülmeli.
- **Yeniden kurmanın SQL tarafı.** Zaman sırasıyla okumanın maliyeti (ve alternatifi: tarama sırasıyla okunan bir zaman diliminin
  bellekte sıralanması) ölçülmedi.
- **Silme ve düzenleme.** Bu adımda silinmiş belge yok; silmeler canlı belge bit kümesiyle elenir, düzeni bozmaz, ama düzenleme
  (sil + yeniden ekle) belgeyi en yeni segmente taşır: zaman sırası küçük ölçüde bozulur. Segmentin zaman aralığı bu yüzden "en büyük
  zaman" olarak tutulmalı; segment atlaması doğru kalır, yalnız etkinliği azalır. Ölçülmedi.
- **Eşzamanlı yük.** Sorgular tek iş parçacığında ve beslemesiz koştu; §6'nın saniyede 20 sorgu + 700 mesaj/sn beslemesi ikinci
  adımdadır. p99 sıçramalarının (yukarıda) nedeni de orada ayrılmalı.
- **Çözümleyici.** Kök bulma ve yazım toleransı yok; K9'un zinciri terimlerin df'ini artırır (ekler birleşir), yani yaygın sözcük
  katmanı daha kalabalık olur. Erken duran sorgu için bu ucuzlatıcıdır, erken duramayan için pahalılaştırıcı.
- **Sözlük.** Üretecin sözlüğü dardır (§1.4); ikinci adımın 500M derlemi için genişletilmesi düşünülebilir (gerçek bir derlem yok).

**Makinede kalan**: altı indeks (~26 GB) ölçümden sonra silindi; ikinci adım 500M'lik derlemi zaten yeniden üretir (üreteç
belirlenimci; 30M'lik bir indeks canlı besleme kipinde ~12 dk). Ham TSV dosyaları ve kurma raporları geçici bir çalışma klasöründe
kaldı (depoda değil); bu belgedeki tablolar onlardan üretildi.

### 1.9 Öneri: `m3-contracts-seams` neyi sabitlemeli

1. **Paketler** (`server/Directory.Packages.props`'ta bu dalın eklediği satırlar korunur): `Lucene.Net` ve
   `Lucene.Net.Analysis.Common`, `4.8.0-beta00018`; `Yanki.Search.csproj` bu ikisine başvurur. `Lucene.Net.Queries` ve
   `Lucene.Net.Misc` yalnız araçta kalır (ürün gereksinirse aynı sürümle eklenir; `Misc` önerilen düzende gerekmez).
   `Lucene.Net.Analysis.Common` 4.9.0 girdisi alınmaz. `yanki.exe` `InvariantGlobalization` açmaz.
2. **İndeks düzeni** (`m3-search-index` / `m3-search-node`'un arayüzüne girer): belge kimliği sırası zaman sırasıdır; birleştirme
   politikası `LogByteSizeMergePolicy`; canlı besleme zaman sıralı mesaj kimliği sırasıyla ekler; yeniden kurma da zaman sırasıyla
   ekler (sıralama birleştirme politikası ve sıralama geçişi kullanılmaz). Alanlar: gövde (konumlarla, saklanan), konuşma kimliği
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
