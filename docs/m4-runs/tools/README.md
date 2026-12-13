# M4 ölçüm kaydının geçerlilik yargısı

`docs/m4-measurements.md`'nin hangi koşuyu ve hangi evreyi saydığı (3.4: satır 8; 7: satır 7) işlemci örnekleyicisinin
5 sn'lik süreç listelerinden yargılandı. Ham örnekler depoya girmez: süreç kimliklerini, makinedeki başka yazılımların
adlarını ve (satır 8'de) ≥ 1 mantıksal işlemci kullanan yabancı süreçlerin komut satırlarını taşırlar. Depoda bunların
pencere özetleri, özetleri yapan betik ve yargıyı yalnız özetlerden yeniden kuran betik vardır (2026-12-13,
`m4-audit2-validity`).

## Dosyalar

| Dosya | Okur | Yazar / verir |
|---|---|---|
| `runs.json` | — | Kaydın saydığı her deneme, yapıldığı sırayla: küme, kayıtlı olup olmadığı, kaydın durumu |
| `windows.py` | Ham örnekler (`cpu.jsonl`), satır 8'de `pids.txt`, `samplers.txt`, `load-report.json`, `driver.log`; masaüstünde aracın raporu (`measure/*.json`); bir sınıf dosyası (aşağıda) | `line8/<koşu>-cpu.json`, `desktop/<koşu>-cpu.json`: pencere başına başlangıç ve bitiş, örnek sayısı, bizim süreçlerin yükü, eşiğe varan her yabancı süreç örnekleriyle, hüküm |
| `judge.py` | Yalnız depodakiler: özetler, `runs.json`, `line8/<koşu>-load.json`, `desktop/<koşu>-budgets.json` | Kuralı özetlerin listelediği ≥ 1 örneklere yeniden uygular, özetin hükmüyle ve raporların zamanlarıyla karşılaştırır, her evrenin ilk üç geçerli örneğini yazar; fark varsa çıkış kodu 1 |
| `line8judge.py` | Bir satır 8 koşusunun klasörü (ham) | Kaydın 3.4'ündeki evre hükümleri: 2026-12-09'da koşan betik, mantığı değiştirilmeden |
| `validity.py` | Bir masaüstü koşusunun klasörü (ham) | İkinci kümenin (t03–t05, h01–h04, s01, n01, f01) açılış hükümleri (7): 2026-12-09'da koşan betik; yalnız girdisi (klasör) değişti |
| `cpusum.py` | Bir masaüstü koşusunun `cpu.jsonl`'i (ham), açılış penceresinin saatleri (`SS:DD:ss`, uçlar dahil), isteğe bağlı eşik | Birinci kümenin (m01–m03) geçerliliği (7): pencereye damgası düşen her 5 sn'lik satırda 0-23. işlemcilerin toplam yükü ve eşiğe (varsayılan 0,5; bizim süreçler ayrılmaz) varan süreçler. Busiest listesi boş satırı (toplam yüküyle birlikte) atlar. Kaydın andığı en yüksek yabancı yükler eşik 0,2 ile verdiği değerlerdir. 2026-12-09'da koşan betik, değiştirilmeden |
| `foreign.py` | `runs/<koşu>/cpu.jsonl` (ham; çalıştığı klasöre göre) | Bölüm 6'nın kesinti koşuları tablosundaki "yanında en yüksek yabancı yük" sütunu: koşunun tamamında yalnız dört adın (`vmmem`, `svchost`, `MsMpEng`, `SearchIndexer`) bütün işlemcilerdeki (`0xFFFFFFFF`) en yükseği, ≥ 0,2 olanlar. Hüküm vermez. 2026-12-09'da koşan betik, değiştirilmeden |
| `line2rule.py` | `<klasör>/<koşu>/cpu.jsonl` (ham; klasör ve koşu adları komut satırından) | Bölüm 6'daki "kural koşunun bütününe uygulansaydı" okuması: düzeneğin maskesi (`0xFFFFFF`) dışındaki her sürecin (`sqlservr`, `System`, `Idle` hariç) ≥ 1 örnekleri; `vmmem` ve `SearchIndexer` için ardışık iki örnek ya da ≥ 2. Kaydın hükmü değildir. 2026-12-13'te koşan betik, değiştirilmeden |

Depodan çalıştırmak: `python -I docs/m4-runs/tools/judge.py`. Özetleri yeniden yazmak ham örnekleri ister:
`python -I windows.py <ham kök> <docs/m4-runs> --classes <sınıf dosyası>`; ham kökte `line8/<koşu>/` ve
`desktop/<koşu>/` klasörleri. Her özetin `source.bytes` ve `source.sha256` alanı üzerinde çalıştığı `cpu.jsonl`'i
tanımlar.

`cpusum.py` ve `foreign.py`'nin girdileri (birinci kümenin ve kesinti koşularının `cpu.jsonl`'leri; m01–m03'ünkiler özetlerin
`source` alanındakilerle aynıdır):

| Koşu | Bayt | SHA-256 |
|---|---|---|
| m01 | 30767 | `e4a3bb9ecf015fadb3b52bbf1b08bfd0699a787377929c79b9ea0f89ab7ef931` |
| m02 | 30094 | `9008e7f5733bbf001d221694845e1f3638cbdfe11d44c2378440ee0c624b24f9` |
| m03 | 30423 | `fda757dd9adbbcdb88e2dde754310f23d858874f85d8450808a1e9889688e763` |
| d01 | 84837 | `6293bc4ae23f9fe23657ed6dea3cc724d17fa9c026079da84a0332293efae836` |
| d02 | 69937 | `fcb718828608ce190f0b872c4fc440dac8efebd9c4e936f60226b075610af997` |
| d03 | 79413 | `bd5324cd5655b22d0e0e90daa2e91557b9b171ca09394f33eb7aa2c9d9992d46` |
| d04 | 55053 | `bb3f40bdb05c86565de2fc5e7f83036d9a281924667994b972a355d7abc03b46` |
| d05 | 63859 | `e7d2804bc7b294fb3bf0b775326748b16668181c882d11bad01bb3303968ca63` |
| w01 | 64194 | `6274fbcb6115952dfd06678336e566e6d2bbf972ec803dfc1bd6bc25cf08cdeb` |
| w02 | 70919 | `0a6fb714739b94c09a5dc5c02198a0b41e83e8f0c0c94463440d3038da738ea7` |
| w03 | 69296 | `a8650e4261ac1877f07a1e909378362bdd1878d846060bba53142481b49c621c` |
| w04 | 60268 | `35694625aba339c179e06a6bed8c3f0cd4bb0a3e878b5b154eefc621679c510b` |
| w05 | 66861 | `419a5cf1b3a8ad2a025fc25d79be839a468275a5889f45682c96c437d63815bc` |
| s02 | 171284 | `1742cac877f73d79607138b6dd9f275d8ba69987fc681634a5d9b63c8c9358af` |

## Kural (kaydın bölüm numarasıyla)

- M3 kaydının 4.2'si, evre başına (bu kaydın bölüm 2'si ve 3.4'ü): yabancı bir süreç tek bir 5 sn'lik örnekte ≥ 1 mantıksal
  işlemci kullanırsa pencere atılır. `vmmem` (sanal makinelerin süreci) ve `SearchIndexer` (Windows Search): ardışık iki
  örnekte ≥ 1 ya da tek örnekte ≥ 2 atar; 1–2 arasındaki tek örnek tutar ve yazılır. `System` listelenir, atmaz.
- Satır 8'de Defender'ın motoru (`MsMpEng`) ölçülen yolun parçasıdır (bölüm 2, liderin 2026-12-09 kararı): ortalaması, en
  büyüğü ve ≥ 1 örnekleriyle listelenir, atmaz; sıradan yabancı süreç sayılsaydı vereceği hüküm yanında yazılır. Masaüstü
  koşularında (7) motor için istisna yoktur.
- Pencereler: satır 8'de yükleme evresi `[nominalFromUtc, phaseToUtc)` ve kararlı pencerenin geri kalanı (iki parça);
  ısınma yargılanmaz. Masaüstünde beş ılık açılış birlikte (`startup-warm-0:before`'dan `startup-warm-4:after`'a) yargılanır;
  her açılış ayrıca ve bellek penceresi (`startup-warm-4:after`'dan "after the run"a) yalnız özetlenir, kayıt onları yargılamaz
  (kural bellek penceresine uygulanmaz: kaydın 7'si, planın "Kapanış denetiminin düzeltmeleri" girdisi, karar 3; özetin
  `ruleWouldSay`'i yalnız bilgidir).
- `t` damgalı bir örnek (t − 5 sn, t] aralığını kapsar ve örtüştüğü her pencereye girer (3.4). Bir sürecin iki örneği en çok
  6 sn arayla ise ardışıktır; ardışıklık pencerenin kendi örneklerinde aranır.
- Bizim süreçler: satır 8'de süreç kimliğiyle (SQL, iki arama süreci, sürücü, `load` ve bütün alt süreçleri, örnekleyiciler).
  Masaüstünde adı koşunun adlarından biri (ya da düzeneğin yardımcısı) olan ve düzeneğin işlemcilerinde (`0xFFFFFF`) koşan
  süreç; her `sqlservr` bizimdir ve ayrı yazılır (düzeneğin LocalDB örneği maskesiz koştu, başka bir örnekten ayrılamaz).

## Yazılı yargıyla ayrıldığı yerler

Hükümlerin hiçbiri değişmez; sayıların bir kısmı değişir. Nedenleri:
- `validity.py` ve `cpusum.py` açılışların aralığına damgası düşen örnekleri alır, `windows.py` aralıkla örtüşenleri (3.4'ün
  okuması). Sondaki örnek bu yüzden yalnız özetlerde vardır: özet ikisini de yazar (`samplesStampedInside`, `maxLpStampedInside`).
- `cpusum.py` busiest listesi boş satırı toplam yüküyle birlikte atlar; özetin `busy0to23Lp`'si onu sayar.
- `validity.py` bizim süreçleri yalnız adla ayırır (`node`, `msedgewebview2`, `powershell`, `WmiPrvSE` maskeden bağımsız
  bizimdir); `windows.py` ad ve maskeyle.

Kaydın ilk yazımındaki sayılardan özetlerle ayrılanlar. Hükümleri değiştirmezler; kayıt 2026-12-13'te hepsini düzeltti ya da
hangi okumayla yazıldığını söyledi (planın "Kapanış denetiminin düzeltmeleri" girdisi, kararlar 1 ve 5; son sütun):

| Kayıtta | Kaydın ilk sayısı | Özetin örtüşme okuması | Damgası içeride | Nedeni | Kayıtta şimdi (2026-12-13) |
|---|---|---|---|---|---|
| 7, h03'ün açılışlarında `vmmem` | ardışık beş örnek 1,01–1,14 | yedi örnek 1,01–1,16 | altı örnek 1,01–1,14 | `validity.py`'nin attığı örnekler beştir (1,01–1,10): ilk ≥ 1 örnek (1,14) öncesi 1'in altında olduğu için o listeye girmez, ama ardışık dizinin parçasıdır; örtüşmede sondaki örnek (1,16) eklenir | düzeltildi: altı örnek 1,01–1,14, örtüşmeyle yedi, en çok 1,16 |
| 7, `MsMpEng` en yükseği m01 / m02 / m03 | 0,29 / 0,30 / 0,32 | 0,32 / 0,39 / 0,35 | 0,29 / 0,30 / 0,32 | sondaki örnek | açıklandı: sayılar kalır, kayıt damgası içeride okunduklarını ve örtüşme tepelerini yazar |
| 7, `MsMpEng` en yükseği h01 / h04 | 0,26 / 0,27 | 0,28 / 0,28 | 0,26 / 0,27 | sondaki örnek (h02'de ikisi de 0,27) | açıklandı (bir üstteki gibi) |
| 7, 0-23'ün toplam yükü m01 / m02 / m03 | 0,5–2,8 / 1,0–2,2 / 0,4–1,7 | 0,47–2,83 / 0,97–2,88 / 0,38–2,69 | 0,47–2,83 / 0,97–2,88 / 0,38–2,69 | m01: yuvarlama. m02'nin 2,88'i (21:16:39Z) ve m03'ün 2,69'u (21:17:57Z) busiest listesi boş satırlardır, `cpusum.py` onları atladı; o satırlarda hiçbir süreç listelenmedi | m02 ve m03 düzeltildi (0,97–2,88, 0,38–2,69); m01 kalır |
| 3.4, motorun "trafikten önceki dakikada" ortalaması (M0–M6) | 0,06–0,10 | listelenmeyen örnek 0 sayılarak 0,11–0,18; listelenen örneklerin ortalaması 0,40–0,69 | 0,09–0,15; 0,42–0,81 | özetlerde `minuteBeforeTraffic` (`[trafficStartUtc − 60 sn, trafficStartUtc)`). Sürücünün sessiz dakikasında (`quietMinute`, yükten önceki ayrı aralık) motor hiç listelenmedi (0,0). İlk yazımın aralığı hiçbir özetten çıkmıyor ve onu veren betik yok | düzeltildi: 0,11–0,18 (damgası içeride 0,09–0,15), tanımıyla |

L0'a kayıt kuralı uygulamadı (3.4): özeti kuralın bu betikteki sonucunu yazar, kaydın hükmü olarak değil
(`verdict`: "not judged by the record ...", evrelerde `verdictNote`); `judge.py` de L0'ı öyle basar.

## Depodan yeniden kurulamayanlar

- Ham örneklerin kendisi ve sınıf dosyası (yabancı adları sınıflara bağlar; anahtarları adlar olduğu için depoya girmez).
  Özetlerde Windows'un kendi bileşenleri ve bizim programlarımız adıyla, öteki her şey sınıfla yazılır ("the owner's
  software (n)", "another developer tool (n)"); aynı adın birden çok süreci `#n` ile ayrılır, kimlik yazılmaz.
- Listelerin tamlığı: örnekleyici her 5 sn'de ≥ 0,2 kullanan en çok 8 süreci yazar. Özetin `busiestListLimit` alanı
  yargılanan pencerelerde listenin kaç kez dolduğunu ve sekizinci girdinin en büyüğünü verir; sekizinci girdi 1'in
  altındaysa ≥ 1 bir yabancı süreç dışarıda kalmamıştır.
- 5 sn'den kısa yaşayan bir süreç örnekleyicide görünmez (yükü iki satırı arasında ölçülür); masaüstü açılışlarında
  kabuğun kendi yükü bu yüzden çoğunlukla görünmez, `busy0to23Lp` onu görür.
- Satır 2'nin kesinti koşuları (6) örneklerden yargılanmadı ve özetleri yoktur: liderin kararıyla yabancı süreç kuralı
  kesinti akışlarına uygulanmaz (kaydın bölüm 6'sı, nedeniyle; planın "Kapanış denetiminin düzeltmeleri" girdisi, karar 2,
  2026-12-13). Tablonun "yanında en yüksek yabancı yük" sütunu `foreign.py`'den gelir ve yalnız dört ada bakar. Kural
  koşunun tamamına, düzeneğin maskesi (`0xFFFFFF`) dışındaki her sürece (`sqlservr`, `System` hariç) uygulansaydı: w02
  (`svchost` 1,08; `vmmem`'in 1,02 ve 1,78'i ardışık değil), w03 (`svchost` 1,07) ve s02 (`svchost` 1,02; `vmmem` 18
  örnekte 1,68–2,38) atılırdı; öteki sekiz koşunun (d01–d05, w01, w04, w05) örneklerinde ≥ 1 yabancı örnek yoktur. s02'nin iki yüzeyi tek bir örnek dosyasındadır ve
  ≥ 1 örneklerin damgaları web yüzeyinin süresindedir. Kesinti akışlarının yargılanacak bir penceresi tanımlı değildir; bu
  okuma koşunun tamamınındır ve kaydın hükmü değildir.
