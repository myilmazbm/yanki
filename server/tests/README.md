# Sunucu testleri

Derleme ve testlerin komutları kökteki `CLAUDE.md`'dedir. Bu not yalnız birden çok düğüm başlatan testlerin tekrarını anlatır.

## Çok düğümlü testlerin tekrarı (`Repeat-MultiNodeTests.ps1`)

İki ya da daha çok düğüm başlatan bir test (mesh, `SeamCluster`, `SearchNodes`, iki süreç, iç düğümüyle aktarıcı, iki
yükleme düğümü) geliştirme makinesinde her seferinde geçip CI koşucusunda bir yarışı kaybedebilir: koşucunun dört işlemcisini
bütün test koleksiyonları aynı anda paylaşır. Betik bu testleri koşucunun onları aç bıraktığı gibi tekrarlar: birkaç işçi
paralel, her tur ayrı bir `dotnet test` süreç ağacı, en düşük öncelikte (Idle) ve işçisine ait tek bir mantıksal işlemciye
bağlı (alt süreçler ikisini de devralır). Turu yeniden denemez; herhangi bir turda bir test düşerse çıkış kodu 1'dir ve tablo
her testi koşu ve düşüş sayısıyla, düşenler önde, verir. Her turun günlüğü ve TRX dosyası çıktı klasöründe kalır.

```powershell
pwsh -NoProfile -File server/tests/Repeat-MultiNodeTests.ps1 -Rounds 30 -Workers 4
```

Önce entegrasyon testlerini bir kez derler (`-NoBuild` ile var olan derlemeyi kullanır). Varsayılan süzgeç betikteki
`$MultiNodeClasses` listesidir; birden çok düğüm başlatan yeni bir sınıf oraya eklenir. `-Filter` başka bir `dotnet test`
süzgeci alır, `-RoundTimeoutMinutes` (varsayılan 15) asılan bir turu süreç ağacıyla öldürür ve sonuçsuz tur sayar.

Her turun yanında aynı öncelikte ve aynı işlemcide bir duraklama yoklayıcısı çalışır: 50 ms'de bir uyanır ve 0,5 sn ya da
daha geç kalan her uyanışı yazar. Tablodaki her düşen tur, o test koşarken görülen en uzun duraklamayı taşır
(`round-012 (2,8)`). Saniyelerce süren bir duraklamada düşen bir zaman sınırı, işlemciyi daha meşgul bir sürecin tuttuğunu
söyler (Idle öncelikte her normal süreç tutar; Windows aç kalan iş parçacığını en çok birkaç saniye sonra öne alır); CI
koşucusu bunu yapmaz. Duraklamasız bir düşüş testin ya da ürünündür.

Süre (2026-12-15, 32 mantıksal işlemcili geliştirme makinesi, yanında başka paketlerin medya akışları koşarken, 57 test):
30 tur 4 işçiyle yaklaşık 51 dakika, bir tur yaklaşık 6,3 dakika; 10 tur yaklaşık 19 dakika. Bir test yeniden deneme, bir
yarışı örten daha uzun bir bekleme ya da atlama ile onarılmaz; bir bekleme yalnız beklenen koşulun kendisini beklemekle
değiştirilir.
