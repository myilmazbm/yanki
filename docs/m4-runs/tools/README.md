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
| `validity.py` | Bir masaüstü koşusunun klasörü (ham) | Kaydın 7'sindeki açılış hükümleri: 2026-12-09'da koşan betik; yalnız girdisi (klasör) değişti |

Depodan çalıştırmak: `python -I docs/m4-runs/tools/judge.py`. Özetleri yeniden yazmak ham örnekleri ister:
`python -I windows.py <ham kök> <docs/m4-runs> --classes <sınıf dosyası>`; ham kökte `line8/<koşu>/` ve
`desktop/<koşu>/` klasörleri. Her özetin `source.bytes` ve `source.sha256` alanı üzerinde çalıştığı `cpu.jsonl`'i
tanımlar.

## Kural (kaydın bölüm numarasıyla)

- M3 kaydının 4.2'si, evre başına (bu kaydın bölüm 2'si ve 3.4'ü): yabancı bir süreç tek bir 5 sn'lik örnekte ≥ 1 mantıksal
  işlemci kullanırsa pencere atılır. `vmmem` (sanal makinelerin süreci) ve `SearchIndexer` (Windows Search): ardışık iki
  örnekte ≥ 1 ya da tek örnekte ≥ 2 atar; 1–2 arasındaki tek örnek tutar ve yazılır. `System` listelenir, atmaz.
- Satır 8'de Defender'ın motoru (`MsMpEng`) ölçülen yolun parçasıdır (bölüm 2, liderin 2026-12-09 kararı): ortalaması, en
  büyüğü ve ≥ 1 örnekleriyle listelenir, atmaz; sıradan yabancı süreç sayılsaydı vereceği hüküm yanında yazılır. Masaüstü
  koşularında (7) motor için istisna yoktur.
- Pencereler: satır 8'de yükleme evresi `[nominalFromUtc, phaseToUtc)` ve kararlı pencerenin geri kalanı (iki parça);
  ısınma yargılanmaz. Masaüstünde beş ılık açılış birlikte (`startup-warm-0:before`'dan `startup-warm-4:after`'a) yargılanır;
  her açılış ayrıca ve bellek penceresi (`startup-warm-4:after`'dan "after the run"a) yalnız özetlenir, kayıt onları yargılamaz.
- `t` damgalı bir örnek (t − 5 sn, t] aralığını kapsar ve örtüştüğü her pencereye girer (3.4). Bir sürecin iki örneği en çok
  6 sn arayla ise ardışıktır; ardışıklık pencerenin kendi örneklerinde aranır.
- Bizim süreçler: satır 8'de süreç kimliğiyle (SQL, iki arama süreci, sürücü, `load` ve bütün alt süreçleri, örnekleyiciler).
  Masaüstünde adı koşunun adlarından biri (ya da düzeneğin yardımcısı) olan ve düzeneğin işlemcilerinde (`0xFFFFFF`) koşan
  süreç; her `sqlservr` bizimdir ve ayrı yazılır (düzeneğin LocalDB örneği maskesiz koştu, başka bir örnekten ayrılamaz).

## Yazılı yargıyla ayrıldığı yerler

Hükümlerin hiçbiri değişmez; sayıların bir kısmı değişir.
- `validity.py` açılışların aralığına damgası düşen örnekleri alır, `windows.py` aralıkla örtüşenleri (3.4'ün okuması).
  Sondaki örnek bu yüzden yalnız özetlerde vardır: özet ikisini de yazar (`samplesStampedInside`, `maxLpStampedInside`).
- `validity.py` bizim süreçleri yalnız adla ayırır (`node`, `msedgewebview2`, `powershell`, `WmiPrvSE` maskeden bağımsız
  bizimdir); `windows.py` ad ve maskeyle.
- Satır 8'in "trafikten önceki dakika"sı: özet sürücünün sessiz dakikasını yazar (`quietMinute`).

## Depodan yeniden kurulamayanlar

- Ham örneklerin kendisi ve sınıf dosyası (yabancı adları sınıflara bağlar; anahtarları adlar olduğu için depoya girmez).
  Özetlerde Windows'un kendi bileşenleri ve bizim programlarımız adıyla, öteki her şey sınıfla yazılır ("the owner's
  software (n)", "another developer tool (n)"); aynı adın birden çok süreci `#n` ile ayrılır, kimlik yazılmaz.
- Listelerin tamlığı: örnekleyici her 5 sn'de ≥ 0,2 kullanan en çok 8 süreci yazar. Özetin `busiestListLimit` alanı
  yargılanan pencerelerde listenin kaç kez dolduğunu ve sekizinci girdinin en büyüğünü verir; sekizinci girdi 1'in
  altındaysa ≥ 1 bir yabancı süreç dışarıda kalmamıştır.
- 5 sn'den kısa yaşayan bir süreç örnekleyicide görünmez (yükü iki satırı arasında ölçülür); masaüstü açılışlarında
  kabuğun kendi yükü bu yüzden çoğunlukla görünmez, `busy0to23Lp` onu görür.
- Satır 2'nin kesinti koşuları (6) örneklerden yargılanmadı: geçti/kaldı akışlarıdır, kayıt yabancı süreç kuralını onlara
  uygulamaz; tablonun "yanında en yüksek yabancı yük" sütunu bilgi içindir. Özetleri yoktur.
