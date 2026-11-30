# M2 Gerçek zamanlı çekirdek — iş paketi planı

Durum: **M2 2026-11-30'da kapandı** (§4'ün son bloğu, "Dördüncü adımın sonucu ve M2'nin kapanışı"). Geçmişi: taslak, bağımsız
inceleme işlendi (2026-11-28: dört okuyucu, 66 bulgu; 49'u koda karşı doğrulandı ve bu metne işlendi; yeniden yazılan metin
ayrıca denetlendi ve 14 düzeltme daha işlendi). Sahibin
kararları bekleniyor (§2, K1–K10). Liderin tasarım kararları §3'tedir (T1–T14). Sahip 2026-11-29'da devam kararı verdi: K1 ve K4–K9
önerildiği gibi kabul edildi (liderin okuması). Aynı gün: K10 kabul (4.000 karakter); K3: kurulum yok, 500M ölçümü laboratuvarın
SQL Server 2022 Developer sunucusunda koşar (8 vCPU, 16 GB bellek, ~290 GB boş disk; ölçülen sürüm kayda yazılır); K2: VM'ler açık
kalır, ek bellek gerekmez. Sahibin isteğiyle süreç sadeleşti: paket başına tek inceleme ve tek düzeltme, raporlar kısa. Dalga 0 (protokol, kod içi dikişler, şema ölçümü) yazıldı ve incelendi. Dalga 1'in dokuz
paketi yazıldı, incelendi ve 2026-11-29'da `main`'e birleştirildi; paketlerin lidere bıraktığı noktaların kararları §4'ün sonundadır
("Dalga 1'den çıkan lider kararları") ve `m2-integration` ile uygulandı: o paket de yazıldı, incelendi ve aynı gün birleştirildi
(M2 akışları SQL'li host'ta, dikiş testleri gerçek mesh ile, iki gerçek süreçle duman). Kalan tek paket `m2-e2e`'dir (iki parça, §4):
ilk parçası (araçlar ve 500M tohumlama) aynı gün yazıldı, incelendi ve birleştirildi; ikinci parçası (kayda geçen koşular) 2026-11-30'da
birleştirildi. **Sonuç: çıkış kriterinin 3. ve 5. maddeleri sağlandı, 4. maddesi (kaos) sağlanmadı; M2 açıktır.** İki ürün bulgusu
(düğümün ~1,7 sn'lik duraklaması; yeniden bağlanma dalgasında oturum araması zaman aşımı) `m2-stab` paketinin ilk adımıyla
2026-11-30'da düzeltildi ve birleştirildi (§4, "`m2-stab` ilk adımının sonucu ve lider kararları"). İkinci adım (düzeltilmiş yapıyla
madde 3'ün ve madde 4'ün ikinci kümeleri) aynı gün kayda geçti: **yeniden bağlanma, `/sync`, 10 sn kuralı ve kayıp dokuz öldürmede
sağlandı; send→ack p99 (üç yük koşusunun birinde 35,87 ms) ve pencere dışı boşluk doldurma payı (üç kaos koşusunun birinde %0,0109)
sağlanmadı; M2 açıktır.** İkisinin nedeni aynı bulgudur (gönderim yolunda 0,3–0,7 sn'lik duraksama); ayrıca rampada `/sync` 503'leri
görüldü. Üçüncü adım aynı gün birleştirildi: duraksamanın nedeni gösterildi ve kaldırıldı (gönderim partisinin tablo değişkeni;
kışkırtmalı çiftte ack p99 ~30 → ~5 ms), 503'ün yükselticisi kaldırıldı, ilk hatası bulunamadı (§4, "Üçüncü adımın sonucu ve lider
kararları"). Dördüncü adım (üçüncü kümeler) aynı gün kayda geçti, incelendi ve birleştirildi: **§1.3'ün bütün satırları sağlandı ve M2 kapandı**
(§4, "Dördüncü adımın sonucu ve M2'nin kapanışı").
Kapsamın kaynağı `docs/plan-v1.md` §3.2–§3.5,
§4.1–§4.2, §6, §7 ve §9 (M2 satırı); bu belge onu bugünkü koda göre paketlere böler. Uygulama ayrıntısı tasarlanmaz: her paket hedefi,
kısıtı ve doğrulamayı alır; yöntemi yazan seçer.

## 0. Bugün elimizde ne var (koddan)

| Alan | Durum | Kaynak |
|---|---|---|
| `/ws` oturum katmanı | Çalışıyor ve testli: Hello/Welcome, Ping/Pong, drain, kullanıcı başına bağlantı bütçesi, oturum iptalinde kapatma. Çıkış kuyruğu 256 çerçevedir; taşınca kuyruğun tamamı atılır ve `ResyncRequired{full}` gider | `server/src/Yanki.Realtime/**`, `docs/protocol.md` |
| Çerçeve sözleşmesi | Yalnız oturum çerçeveleri. Gönderim, mesaj olayı, okundu, typing, presence yok. `Hello.since` ayrıştırılıyor ama okunmuyor; `Ack` tanımlı ama üretilmiyor | `api/proto/yanki/v1/frames.proto` |
| Yerel dağıtım | Yok. Kayıt yalnız kullanıcıya ve oturuma göre indeksli; konuşma indeksi, üyelik önbelleği yok; her bağlantı her çerçeveyi kendisi kodluyor | `ConnectionRegistry.cs`, `ClientConnection.cs` |
| Gelen çerçeve işleme | Sıralı ve satır içi: SQL bekleyen bir gönderim aynı bağlantının Ping'ini bekletir | `RealtimeConnectionHandler.cs` |
| Mesaj yazma | Çalışıyor: tek ADO.NET partisi, `UPDATE … OUTPUT` ile boşluksuz `seq`, `(sender_id, client_msg_id)` ile idempotent, 64 eşzamanlı yazarla testli. Üyelik denetimi ve gönderenin okuma imleci yok | `SqlMessageAppender` |
| Mesaj okuma | Yalnız geriye doğru keyset okuyucu (EF derlenmiş sorgu, scoped). İleri okuyucu, `/sync` sorgusu, okundu yazımı, üye listesi okuması yok | `EfMessageReader` |
| HTTP | Geçmiş, `/sync` ve konuşma uçları yok | — |
| Şema | M2 tabloları var: `conversations.last_seq`, `dm_pairs`, `conversation_members`, `messages` (kümelenmiş `(conversation_id, seq)`, sayfa sıkıştırma, RCSI açık). Değişiklik sayacı, üyelik sürümü, görünürlük sınırı yok. `messages.id` UUIDv7'dir ama SQL Server'ın sıralamasında zaman sıralı değildir. Kod SQL Server 2025'e özgü bir özellik kullanmıyor | `docs/data-model.md` |
| Yetki | `IAuthz` kaynak kimliği almıyor; yalnız `org_admin` eylemlerini biliyor | `Yanki.Core/Identity`, `Yanki.Identity/Authorization` |
| Küme | `mesh.proto` derleniyor, uygulayan yok. `cluster_nodes` ve kayıt deposu var, çağıran yok. Roller ayrıştırılıyor ama hiçbir şeyi kapılamıyor. Dinleyici, düğüm kimlik doğrulaması, peer bağlantısı yok | `api/proto/yanki/cluster/v1/mesh.proto`, `SqlClusterNodeRegistry` |
| Anahtar halkası | Tanımlayıcı verilmezse düğüm yerel halkayla açılır; belgelerdeki üç düğümlü örnek tanımlayıcı vermiyor | `docs/identity.md`, `docs/operations.md` §4.2 |
| Düğümler arası iptal | Çalışıyor (SQL yoklaması; M1'de ölçülen en çok 262 ms) | `docs/identity-sessions.md` |
| İstemci çekirdeği | WS istemcisi (tek URL, `since`'i kendisi kurar), auth modülü, üretilmiş tipler, sahte sunucu ve fixture oynatıcı çalışıyor. Sync motoru, outbox, yerel depo, REST istemcisi yok. Depolama dikişi taslak | `clients/packages/core`, `docs/client-core.md` |
| Sözleşme fixture'ları | Yalnız yaşam döngüsü (9 dosya). Biçim tek bağlantılı, durumsuz ve yalnız WS; sunucu koşucusu SQL'siz | `api/fixtures/ws`, `server/tests/Yanki.ContractTests` |
| Yük ve ölçüm | `yanki-wsload` v0: yalnız el sıkışma ve ping. Tohumlama, HTTP yükü, kaos sürücüsü, özellik testi yok. Sunucuda ölçü aletleri kısmi, toplayan yok | `server/tools/Yanki.WsLoad` |

## 1. Kapsam

### 1.1 M2'de yapılır
- Protokol: gönderim/ack/idempotency, mesaj olayı, resume, okundu, typing, presence, birden çok uç; fixture biçimi v2 ve M2 akışları.
- Sunucu: gönderim yolu (yetki, yazma, ack), yerel dağıtım, resume, hız ve boyut sınırları; gRPC mesh (2+ düğüm), düğümler arası presence.
- HTTP: `GET /api/v1/sync`, geçmiş sayfası, bir `rev`'den sonraki değişiklikler, DM ve grup oluşturma, gruba üye ekleme/çıkarma.
- İstemci çekirdeği: depolama sözleşmesi v1, sync motoru, outbox, API modülü, IndexedDB bağdaştırıcısı.
- Kanıt araçları: yük üreteci v1, tohumlama aracı, kaos sürücüsü, gerçek çekirdekle çalışan uçtan uca istemci, ölçüm kaydı.

### 1.2 M2'de yapılmaz
- Düzenleme, reaksiyon, thread, mention, takım ve kanal yönetimi, arama, admin paneli, web arayüzü (M3). Kanallar M2'de yalnız tohumlama ve
  testle oluşur (T10). Silme için K5'e bakın.
- Gönderen adı/avatarı gibi kullanıcı dizini uçları (M3); olaylar yalnız `sender_id` taşır.
- Retention işi (plan §9'da M2 kapsamında değil; `docs/data-model.md`'deki cümle düzeltilir).
- SQL AG failover, LiveKit düğüm öldürme, 24 saatlik soak (M5/M7).
- Çoklu sekme, Web Worker içinde depolama, masaüstü/mobil depolama bağdaştırıcıları (M3 ve sonrası).

### 1.3 Çıkış kriterinin açık yazımı (K1'e bağlı)
1. **Sözleşme**: M2 fixture'ları hem xUnit'te (SQL'li host) hem Vitest'te, dosyalar değişmeden geçer.
2. **Özellik testleri**: 100 eşzamanlı gönderende `seq` monoton ve boşluksuz; rastgele kopma, tekrar ve sıra bozulmasında istemci durumu
   sunucunun durumuna yakınsar.
3. **Yük** (tek düğüm; §6'daki işlemci ayrımıyla): 15k bağlantı, ısınma hariç en az 20 dk kararlı durum, tohumlanmış veritabanına karşı
   (boyutu kayıtlı); 1k üyeli kanala 200 msg/s ve arka planda sohbet trafiği; fan-out p99 < 150 ms; send→ack p99 < 30 ms. Koşu ancak
   şunlarla geçerlidir: 0 `ResyncRequired`, 0 kuyruk taşması, 0 `RATE_LIMITED`, ulaşılan hız hedefin %1'i içinde, üreteç doymamış,
   kararlı pencerede canlı yol dışından (boşluk doldurma, HTTP, yakalama, oynatma) ilk kez ulaşan teslimler on binde biri aşmamış
   (gecikme yalnız canlı yoldan ölçüldüğü için, kayıplı bir canlı yol başka türlü iyi bir p99 ile geçerdi).
4. **Kaos** (süreç öldürme): üç düğüm süreci, 15k bağlantı üçe dağılmış, madde 3'ün trafiği sürerken rastgele anlarda en az üç öldürme.
   İşletim sistemi soketleri kapatır; istemcide uç listesi vardır, yük dengeleyici yoktur. Her öldürmede: istemcilerin tümü ≤ 5 sn'de
   Welcome almış ve `since` oynatması bitmiştir; `/sync` uzlaşması ≤ 15 sn'dir (ayrı raporlanır); öldürmeden sonraki 10 sn içinde her
   `seq` her alıcıya canlı, yakalama, oynatma ya da HTTP doldurma yoluyla ulaşmıştır (periyodik uzlaşma kapalıyken). Bu 10 sn hayatta
   kalan düğümlerdeki alıcıları ve yeniden bağlananların resume kümesindeki konuşmaları kapsar; küme dışındaki konuşmalar `/sync`
   uzlaşmasının sınırına tabidir. Kanaryaların en az
   üçte biri ve sıcak kanalın gönderenlerinden bir kısmı öldürülen düğümdedir. Öldürülen süreç yeniden başlatılır; sonraki öldürme, küme
   üç düğüme dönüp ölçütler sağlandıktan sonradır. Öldürme pencereleri dışında hayatta kalan düğümler arasındaki teslimlerin tümü canlı
   yoldandır: o aralıklarda yakalama ya da HTTP doldurma sayısı sıfırdan büyükse, ya da düğümün SQL'den boşluk doldurması (T2)
   teslimlerin on binde birini aşarsa koşu başarısızdır. Teslim yolu, olay çerçevesindeki isteğe bağlı bir alandan okunur (canlı yolda yoktur).
5. **Veri**: 500M satırlık sentetik `messages`. Geçmiş: açık döngü 500 istek/sn, p99 < 50 ms; soğuk ve sıcak önbellek ayrı (§6).
   `/sync`: periyodik uzlaşma hızında ve madde 4'ün yeniden bağlanma dalgasının hızında p99 < 100 ms; üyelik sayısı en yüksek onda birlik
   kullanıcı dilimi ayrıca raporlanır (`/sync` `messages`'a dokunmaz; maliyetini üyelik dağılımı belirler).
6. **Kayıt**: her sayı `docs/m2-measurements.md`'de ölçüm koşullarıyla durur (§6).

Kayıp ölçütlerinin gerçeği SQL'dir: koşu durulduktan sonra okunan `(conversation_id, seq, id)` kümesi, her alıcının üyesi olduğu
konuşmalar için alıcının durumuyla `id` üzerinden karşılaştırılır. Rapor her teslimi yoluna göre sayar ve ölen düğümün son saniyesinde
commit ettiği mesajların hangi yoldan ulaştığını gösterir.

Şimdiden adlandırılan istisnalar (M7): sunucu donanımındaki sayılar; host kaybı ve yarı açık bağlantılar (süresi heartbeat ile
sınırlıdır); ölü host'un tuttuğu satır kilidi; yük dengeleyicinin sağlık denetimi gecikmesi.

## 2. Sahibin vermesi gereken kararlar

**K1. M2 hangi kriterle kapanır?** — Öneri: §1.3'teki açık yazım. `docs/plan-v1.md` §9 "§6/§7 hedeflerini karşılar" diyor; §7 ise SQL AG
failover, LiveKit düğüm öldürme ve 24 saatlik soak'u da sayıyor, bunlar M5/M7'nin işidir. Kapıların ayrımı: doğruluk (madde 1, 2 ve 4'ün
kayıp ölçütü) ve yeniden bağlanma süresi M2'yi her koşulda bağlar. Gecikme sayıları (madde 3 ve 5) §6'daki koşullar sağlandığında bağlar;
o koşullar altında bir hedefin tutmaması istisna değil kusurdur. — Hayır: M2, M5 ve M7'nin altyapısı gelene kadar kapanamaz.

**K2. Performans sayıları nerede ölçülür?** — Bugünkü imkân: bir geliştirme makinesi (16 çekirdek/32 iş parçacığı, 127 GB RAM, NVMe'de
yüzlerce GB boş). Laboratuvar VM'leri açıkken boş bellek ~18 GB'tır. Seçenekler: (a) geliştirme makinesi, VM'ler açık; (b) aynı makine,
kayda geçen son koşularda laboratuvar VM'leri kapalı (~90 GB bellek açılır; laboratuvar paylaşımlı olduğu için pencereyi sahip verir);
(c) ayrı sunucu donanımı. — Öneri: yineleme için (a), kayda geçen koşular için (b). Yük araçları sistem ayarı değiştirmeden çalışacak
biçimde yazılır (T12). Her iki durumda "sunucu donanımında 15k ve §6 p99'ları" M7'ye adlandırılmış istisnadır; M0'da Spike A için
yapılanın aynısıdır.

**K3. 500M satırlık ölçüm için bu makineye SQL Server 2025 Developer kurulsun mu?** — LocalDB 500M satırı tutamaz: ölçülen sınır
veritabanı başına 50 GB veri ve ~1,4 GB arabellek havuzudur (~130M satır); laboratuvarın SQL Server'ı 2022'dir ve başka projelerle paylaşılır. Developer sürümü ücretsizdir, tüm özellikleri taşır ve
ürünün hedef sürümüdür. Makineye sistem düzeyinde kurulumdur. Disk: veri ~150–200 GB (tahmin), ayrıca tempdb ve yeniden tohumlamayı
önleyen bir yedek. Bellek sınırını lider koyar (veri:bellek en az 10:1). Yineleme 20–50M satırla, 500M bir kez sonda. — Hayır: ölçüm
LocalDB'nin tutabildiği en büyük tabloda, bellek birkaç GB'a sınırlanarak yapılır; bu, bellek dışına taşan tabloda fiziksel G/Ç'yi ve
sorgu planını gösterir, ama rastgele anahtarlı indekslerin 500M'deki boyutunu, kurulum süresini ve tam ölçekteki dağılımı göstermez;
"500M" sayısı istisna olur.

**K4. Düğümler mesh'te birbirini nasıl doğrular?** — (a) **mTLS**: her düğüm, istemci kimlik doğrulamasına da uygun bir sertifika sunar
(ayrı bir şablon ya da düğüm hesaplarına otomatik dağıtılan "Computer" şablonu; kurumun "Web Server" şablonu genişletilmez); peer'ler
tam ad ya da parmak izi izin listesiyle tanınır; liste yerel yapılandırmadan gelir, SQL'den değil; ad eşleşmesi zincir ve kullanım amacı
doğrulamasıyla birliktedir; iki yön de doğrular. Düğüm başına kimlik ve iptal vardır. (b) **TLS + anahtar halkası kanıtı**: iki taraf
da M1'in ortak anahtar halkasıyla karşılıklı, tek kullanımlık bir kanıt üretir. Gereksinimleri: halka tanımlayıcısı her mesh düğümünde
zorunlu olur (bugün zorunlu değil), her düğümün sertifikası kendi FQDN'ini taşır, mesh TLS'siz hiç çalışmaz. Vazgeçtiği: halkayı
çözebilen her hesap mesh'e katılabilir, düğüm başına iptal yoktur ve kanıt protokolünü biz yazarız. — Öneri: **(a)**. İlk taslakta (b)'yi
önermiştim; inceleme iki dayanağımın yanlış olduğunu gösterdi (çok düğümlü kurulum bugün halkaya dayanmıyor; (b) de düğüm başına
sertifika adı istiyor), ve elle yazılmış bir kimlik doğrulama protokolü "hatasız" önceliğine ters. Laboratuvarda CA olmadığı için M2'nin
testi parmak izi izin listesiyle yapılır. Mesh portu 9443. Sahibe soru: halkayı çözebilen bir operatör hesabının mesh'e katılabilmesi
kabul edilebilir mi? Edilemezse (b) zaten elenir.

**K5. "Gönderen kendi mesajını siler" M2'ye alınsın mı?** — Plan §9 düzenleme ve silmeyi M3'e koyuyor. T1 var olan mesajdaki değişiklikler
için ayrı bir sayaç ve kurtarma yolu tanımlıyor; bu yol M2'de hiçbir gerçek işlemle sınanmazsa sözleşme M3'te, dondurulmasından hemen
önce ilk kez denenir. Öneri: yalnız bu tek işlem M2'ye alınır (düzenleme ve reaksiyon M3'te kalır); maliyet tahmini ~0,5–0,9M token. —
Hayır: sütun, sayaç, protokol alanı, HTTP ucu ve fixture yine M2'de tanımlanır; uygulaması ve kanıtı M3'e kalır.

**K6. Gecelik yük ve kaos koşusu CI'da olsun mu?** — Depo herkese açık; sahibin makinesinde self-hosted runner, fork'tan gelen bir PR'ın o
makinede kod çalıştırabilmesi demektir. Öneri: runner yok. CI yalnız doğruluğu koşar; yük ve kaos elle ya da yerel zamanlanmış görevle
koşar ve sonucu `docs/m2-measurements.md`'ye yazılır. Plan §7'deki "sürüm için gecelik yeşil şart" cümlesi M7'de yeniden yazılır.

**K7. Sonradan eklenen ve çıkarılan üye neyi okuyabilir?** — Gizlilik kararıdır ve şemayı belirler. Eklenen üye: (a) tüm geçmişi görür;
(b) yalnız eklendiği andan sonrasını görür; (c) ekleyen seçer. Çıkarılan üye: (d) sunucudan artık hiçbir şey okuyamaz; (e) çıkarıldığı
ana kadarki geçmişi okumaya devam eder. — Öneri: gruplarda (c), varsayılanı "eklendiği andan sonrası"; kanallarda tüm geçmiş (kanal
yönetimi M3); çıkarılan için (d). Hangi yanıt verilirse verilsin üye satırı bir görünürlük sınırı (`visible_from_seq`) taşır ve geçmiş,
resume, `/sync` ve boşluk doldurma ona göre kırpılır; sütun 500M tohumlamadan önce eklenir; (e) seçilirse bir üst sınır ve satırın çıkarmadan
sonra korunması da göçe girer.

**K8. Presence kime görünür?** — (a) Kurum içinde oturum açmış herkese; (b) yalnız ortak konuşması olanlara; (c) yalnız aynı kimlik
kaynağındaki kullanıcılara. Öneri: (a), bağlantı ve kullanıcı başına abonelik üst sınırıyla. Typing ve odak yalnız üyelere gider (T5);
bu karar yalnız çevrimiçi/çevrimdışı bilgisi içindir.

**K9. Kim kimi gruba ekleyebilir, grup ne kadar büyüyebilir?** — Öneri: her kullanıcı kurumdaki her kullanıcıyı ekleyebilir; grup üst
sınırı varsayılan 250 (yapılandırılabilir); kullanıcı başına grup oluşturma ve üye ekleme hız sınırı; üye kendisi ayrılabilir, başkasını
yalnız grubun sahibi çıkarır. Daha büyük topluluklar kanaldır ve M3'ün takım yönetimiyle gelir. — Sınır olmazsa herhangi bir kullanıcı 5k
üyeli bir grup kurup onu dağıtım yükselticisi olarak kullanabilir.

**K10. Bir mesaj en çok ne kadar uzun olabilir?** — Ölçüm (`docs/m2-measurements.md`): gövde 4.000 karakterle sınırlanırsa satır içinde ve
sıkıştırılmış saklanır (satır başına ~184 bayt); sınırsız tipte sıkıştırma yoktur (~285 bayt). UTF-8 saklama aynı kazancı sınır olmadan
verir (~187 bayt) ama .NET ile SQL arasına bir kodlama dönüşümü ekler. Seçenekler: (a) 4.000 karakter (daha uzun metin M4'te dosya
olarak); (b) daha uzun bir sınır, UTF-8 saklamayla ve dönüşümün ayrıca sınanmasıyla. — Öneri: (a). Sınır sonradan yükseltilebilir, ama
büyük tabloda bakım penceresi ister.

## 3. Liderin verdiği tasarım kararları

Bunlar kilitli mimarinin (`CLAUDE.md`) içinde kalan ayrıntılardır; `m2-contracts-protocol` bunları `docs/protocol.md`'ye normatif kural
olarak yazar. Plan metnini değiştirenler işaretlidir.

**T1. `seq` ve `rev`.** `seq` yalnız mesajlar içindir: konuşma başına boşluksuz. Var olan bir mesajdaki değişiklik (M2'de silme, M3'te
düzenleme ve reaksiyon) konuşma başına ikinci, yine boşluksuz bir sayaçtan `rev` alır; değişen satır `rev` ile damgalanır ve olay
"mesajın güncel hâli"ni taşır (durum tabanlı: tekrar ve sıra bozulması zararsızdır, en yüksek `rev` kazanır). İstemcinin iki imleci de
**bitişik su işaretidir**: o değere kadar her şeyin uygulandığı en yüksek `seq` ya da `rev`. `since` ve `since_rev` bunları taşır;
sıra dışı uygulanan bir olay imleci deliğin ötesine taşımaz, bekleyen delikler depoda saklanır (`docs/protocol.md` ve
`docs/client-core.md`'deki "son uygulanan" tanımı değişir). Yetkili okuma (oynatma sonu, HTTP değişiklik ya da
geçmiş sayfası) imleci okuduğu aralığın üst sınırına taşır; üyenin görünürlüğü dışında kalan `seq` ve `rev` delik sayılmaz (K7). Su işareti bir
geçmiş sınırının üstünü kapsar: istemcinin hiç yüklemediği eski mesajlar delik değil geçmiştir (ilk sayfa sınırı belirler). Her yetkili
okuma kapsadığı `seq`/`rev` aralığını bildirir; üzerine yazılmış ya da görünmeyen bir `rev` böylece delik sanılmaz.
`/sync` konuşma başına `last_seq` ve `last_rev` döndürür; bir `rev`'den sonraki
değişiklikler HTTP'den okunabilir. İndeks `(conversation_id, rev)` üzerinde filtrelidir (`rev IS NOT NULL`): olağan insert yoluna maliyet
eklemez. Okundu bilgisi ve üyelik `seq`/`rev` almaz: doğrusu `/sync`'ten gelir, canlı olay ipucudur. Okunmamış sayısı
`last_seq − last_read_seq` kalır; gönderim gönderenin okuma imlecini ilerletir. Kullanıcı başına olay günlüğü yine yoktur.

**T2. Bir düğümde dağıtım sırası.** Commit sırası `seq` sırasıdır ama commit'ten sonraki dağıtım iki iş parçacığında ya da iki düğümde yer
değiştirebilir. Her düğüm, yerel alıcısı olan konuşma başına bir sıralayıcı tutar: beklenen `seq` gelirse teslim eder; ilerisi küçük ve
sınırlı bir tamponda bekler, boşluk ~50 ms içinde bus'tan gelmezse SQL'den ileri okunarak doldurulur. Değişmez: sıralayıcı yalnız kendi
teslim ettiği `(cid, seq)`'i ikinci kez teslim etmez; teslim ettiğinden emin olmadığı hiçbir olayı atmaz (yeni kurulmuş sıralayıcı dahil),
emin değilse iletir ve istemci tekilleştirir. Sonsuza dek beklemez; SQL'den doldurma başarısız olursa o konuşma için
`ResyncRequired{conversationIds}` gönderir. Böylece boşluk düğüm başına bir kez doldurulur. İstemci yine `(cid, seq)` ile tekilleştirir
ve boşluk görürse HTTP ile doldurur.

**T3. Sessiz kayıp için kurtarma tetikleri** (plan §3.2 metnini değiştirir). Canlı yol en iyi çabadır. Planın "2 sn kopmada kendi
oturumlarına `resync_required`" kuralı kaldırılır: bir düğüm ölünce kalan düğümlerdeki tüm istemcilere aynı anda resync göndermek resync
fırtınasıdır. Yerine:
(i) **Sunucu tarafı yakalama.** Düğüm, son pencerede yazılmış mesajları SQL'den okuyup kendi sıralayıcılarından geçirir. Tetikler: peer
bağlantısının kontrolsüz kopması; bağlantı sayacında boşluk (T9); kopmuş bağlantının yeniden kurulması; `cluster_nodes`'ta canlı görünen
ama erişilemeyen bir peer varken periyodik olarak; yeni bir kimlikle (incarnation) gelen peer'le ilk bağlantı. Bağlantı tetiklerinde
pencerenin alt sınırı, o peer'den sırayla alınan son yayının olay kimliğindeki zaman ile sırayla alınan son Heartbeat'in taşıdığı
zamandan (ikisi de gönderenin saati) geç olanı − pay'dır; böylece sınır iki düğümün saat farkından ve kuyrukta bekleme süresinden
bağımsızdır, sessiz bir peer'de de büyümez. Heartbeat yayınlarla aynı sıralı kuyruktan geçer ve gönderenin o ana kadar verdiği son
bağlantı sayacını da taşır: sessiz bağlantıdaki boşluk bir Heartbeat aralığında görülür. Bağlantıda hiçbir şey alınmadıysa alt sınır
bağlantının kurulduğu an − (pay + izin verilen saat kayması)'dır. Üst sınır yoktur. Periyodik
yakalamanın alt sınırı bir önceki yakalamanın üst sınırı − pay'dır (maliyet bölünmenin süresiyle büyümez); bir yakalamanın kaydettiği
üst sınır, o yakalamanın **başladığı** andır (sayfalar okunurken commit olan bir satır ya bağlantıdan, ya yeniden kurulma
yakalamasından, ya da bir sonraki periyodik yakalamadan gelir; ek okuma gerekmez). Kaynağı zaman sıralı mesaj
kimliğidir (T13). Pay, bir kimliğin üretilmesiyle olayının yayınlanması arasındaki en uzun süreden (yazma işlemi,
kilit ve havuz beklemesi) büyük seçilir; mesh düğümler arası saat kaymasını ölçer; sınır
aşılırsa pay ölçülen kayma kadar büyütülür ve hata olarak kaydedilir.
(ii) **Tekrar gönderim yayınlar.** `clientMsgId` tekrarı yalnız ack dönmez; saklanan mesajı olağan olay olarak yeniden yayınlar (commit
edilip yayınlanamamış mesaj böyle yayınlanır). Gönderenin istemcisi kendi mesajını ack'ten uygular.
(iii) **İstemci uzlaşması.** Bağlıyken 10 dk ± jitter aralıkla, her bağlantıda ve her `ResyncRequired`'da `/sync`; yeniden bağlanmadan
sonraki `/sync` jitter'lıdır (T8).
Ölen düğümün yayınlayamadığı son değişiklikler (`rev`) (iii) ile gelir; bu bilinen ve belgelenen sınırdır.

**T4. Üyelik ve yetki tazeliği bus'a dayanmaz.** `conversations.members_rev` her üye ekleme/çıkarmada aynı transaction'da artar; üye
yazımı konuşma satırını günceller, yani gönderimle aynı satır kilidinden geçer. Gönderimin üyelik denetimi `UPDATE conversations … OUTPUT`
'tan sonra, aynı transaction'da, kilit tutulurken yapılır; başarısızsa transaction geri alınır ve `seq` harcanmaz. Denetim ile gönderenin okuma imleci
tek `UPDATE`'te birleştirilir (spike: kilitli bölüm 0,27 ms'den 0,29 ms'ye çıkar; tek sıcak konuşmanın tavanı ~3.400 gönderim/sn, hedef 200). Mesaj yazımı
`members_rev`'i aynı ifadeyle döndürür ve olayın küme başlığında taşır. Başka kullanıcılara teslim için yapılan her SQL okuması (boşluk
doldurma, yakalama, oynatma) `members_rev`'i aynı ifadede döndürür. Düğüm üye listesini ve `members_rev`'i tek ifadeden okur ve önbelleği
yalnız gelen değer önbellektekinden **büyükse** yeniden yükler; o olay yeniden yüklenen listeyle teslim edilir ve yükleme bitene kadar
bekletilir. Geçmiş, değişiklik okuması, ileri okuma ve oynatma sorguları üyeliği ve görünürlük sınırını
(K7) aynı ifadede uygular; denetim ile okuma ayrı adımlar değildir. Üye olmayana her yolda, var olmayan konuşmaya verilen yanıtın aynısı
verilir (HTTP'de `NOT_FOUND`; `since`'te sessizce atlanır). Tek bir Core arayüzü (`IConversationMembership`, `members_rev` ile doğrulanan
önbellekli) hem `Authz`'un hem dağıtımın kaynağıdır: HTTP, resume ve odak denetimleri `IAuthz`'dan, gönderim denetimi SQL partisinden geçer.

**T5. Abonelik modeli ve efemer olayların yetkisi.** Mesaj olayları kullanıcının tüm konuşmaları için tüm bağlantılarına gider. Çerçeve
alıcıya özel alan taşımaz, bir kez kodlanır ve paylaşılır; `ServerFrame.id` olayın kimliğidir. Odak (`Focus`) üyeliğe karşı, okuma
döngüsünün dışında yetkilendirilir; her üyelik ipucunda ve en geç 60 sn'de bir yeniden doğrulanır. Typing yalnız yetkilendirilmiş odak
için kabul edilir; alan düğüm, önbelleğinde üye görünmeyen gönderenin typing'ini atar. Üye değişikliği bir geçersizleştirme ipucu
yayınlar; efemer ve ipucu teslimi için üye önbelleğinin ömrü ~30 sn'dir ve bu süre `docs/protocol.md`'de sızıntı penceresi olarak yazılır.
Presence açık, bağlantı ve kullanıcı başına sınırlı bir abonelik listesine gider (K8).

**T6. Çerçeveleme** (plan §3.3 metnini değiştirir). Bir WS mesajı bir çerçeve olarak kalır; 10 ms'lik birleştirme M2'de yoktur. Yazıcı
soket yazmalarını fırsat buldukça toplayabilir. Fan-out ölçümü gerektirirse toplu çerçeve eklemeli bir değişiklik olarak gelir.

**T7. Gelen çerçeve işleme ve sınırlar.** Okuma döngüsü SQL beklemez. Gönderimler bağlantı başına sıralı, küçük ve sınırlı bir kuyruktan
geçer; Ping, Bye ve typing satır içidir. Kuyruk doluysa ya da sınır aşıldıysa yanıt `RATE_LIMITED` + `retryAfterMs` olur; aşım bağlantıyı
değil isteği reddeder. Sınırlar: kullanıcı başına gönderim hızı (düğüm başınadır; bu açıkça yazılır) ve büyük konuşmalar için konuşma
başına gönderim bütçesi (tek bir izinli gönderenin binlerce alıcının kuyruğunu doldurmasını önler). Kuyruk taşması mümkün olan yerde
konuşma kapsamlıdır (`ResyncRequired{conversationIds}`). Gövde ve metadata için üst sınır vardır; sunucu, her istemciye tek çerçevede
iletemeyeceği mesajı kabul etmez. Gövde sınırı 4.000 UTF-16 birimidir (K10). Başka konuşmada yeniden
kullanılan `clientMsgId` için ayrı hata kodu (`CONFLICT`) eklenir.

**T8. Resume ve yeniden bağlanma dalgası.** Welcome'dan sonra bağlantı önce canlı dağıtıma alınır, sonra `since` ve `since_rev`'deki
konuşmalar (ikisinin birleşimi en çok 50) SQL'den ileri okunur. Oynatma **akış denetimlidir**: sayfa sayfa okur, çıkış kuyruğunun
boşalmasını bekler ve "dolunca hepsini at" yolundan hiç geçmez. Bir Hello için toplam oynatma üst sınırı ~2.000 çerçevedir; konuşma
başına 500'ü ya da toplamı aşan konuşmalar `ResyncRequired{conversationIds}` alır ve istemci HTTP ile sayfalar (bitişik su işaretini
koruyarak). Oynatılan konuşmanın canlı olayları oynatma bitene kadar o bağlantı için sınırlı bir tamponda bekletilir; oynatmanın bittiği
`seq`'in üstündekiler teslim edilir, altındakiler atılır; tampon taşarsa o konuşma `ResyncRequired` alır. Oynatma çıkış
kuyruğunun en çok yarısını doldurur (canlı olaylara pay kalır); `ResyncRequired{C}` gönderildiği anda C'nin kapısı açılır ve canlı
olayları bekletilmeden teslim edilir. Düğüm başına Hello ve oynatma
SQL'i için eşzamanlılık sınırı vardır. Kontrolsüz kopmadan sonraki ilk deneme başka bir uca gider ve jitter'lıdır; yeniden bağlanmadan
sonraki `/sync` bir jitter penceresine yayılır. Hesap (§1.3 madde 4): 15k/3 = 5k istemci iki düğüme döner; hedef, bu dalganın ~2–3 sn'ye
yayılması ve yeniden bağlanma başına Welcome ile oynatma bitene kadar en çok üç SQL gidiş-dönüşüdür. Bu bütçe `m2-hub-inbound`'da süreç
içi testle ölçülür; `m2-hosting`'in bağlantı havuzu boyutu o ölçümden türetilir.

**T9. Mesh.** M2'de mesh'e yalnız `api` rolündeki düğümler katılır (sözleşme başka rollere açık kalır; arama sorgusunun mesh üzerinden
gitmesi M3'ün sorusudur). Her olay tüm peer'lere yayınlanır, alıcı süzer (N ≤ 6). Yük, istemciye gidecek kodlanmış çerçeve ile bir
yönlendirme başlığıdır (tür, konuşma, `seq`/`rev`, `members_rev`, efemer bayrağı). Her bağlantı yönünde artan bir `link_seq` vardır;
alıcı boşluğu görür. Peer başına gönderim kuyruğu sınırlıdır: yavaş peer göndereni bekletmez, kuyruk taşarsa bağlantı düşürülür ve T3 (i)
işler. Efemer olaylar dolulukta ilk düşer. Kontrollü kapanış `NodeBye` ile bildirilir ve yakalama tetiklemez. `cluster_nodes`'taki adres
kimlik değildir; kimlik K4'ten gelir ve mesh TLS'siz çalışmaz. M1'in SQL iptal yoklaması doğruluk yolu olarak kalır; mesh üzerinden iptal
ipucu M2'de yoktur.

**T10. Konuşmalar.** Kanal üyeleri açık `conversation_members` satırlarıdır. DM oluşturma idempotenttir: iki kullanıcı aynı anda
oluşturursa ikisi de aynı konuşmayı alır. Grup oluşturma, istemcinin verdiği bir istek kimliğiyle idempotenttir. M2'de DM ve grup HTTP'den oluşturulur (grup kuralları K9); kanal yalnız tohumlama ve testle oluşur.

**T11. İstemci çekirdeği** (plan §4.1 metnini değiştirir). Çekirdek sıfır çalışma zamanı bağımlılığıyla kalır: store abone olunabilir düz
bir API'dir, Zustand web uygulamasında yaşar. Depolama sözleşmesi v1 tek çağrıda atomik toplu yazmadır (olayları uygula, imleçleri ve
delikleri güncelle, outbox kaydını sil). IndexedDB bağdaştırıcısı M2'de ayrı pakette, Dexie ile yazılır. Outbox konuşma başına aynı anda
tek gönderim uçurur (ack bekler) ve aynı `clientMsgId` ile yeniden dener; böylece reddedilen bir çerçeve sırayı bozamaz. WS istemcisi uç
listesini yapılandırmadan alır. 50'den fazla konuşması olan istemci `since`'e, yerelde en son mesaj almış 50 konuşmayı koyar.

**T12. Ölçüm araçları.** Tek yük aracı C# `yanki-wsload`'dur (k6 eklenmez). Gönderim zamanlaması açık döngüdür. Yük gerçek oturumlarla
koşar: belirteç, ortam değişkeninden gelen ve varsayılanı olmayan bir koşu sırrı ile kullanıcı sırasından türetilir; iki araç da aynı
türetmeyi yapar, belirteç dosyaya, loga ya da rapora yazılmaz. Tohumlanan oturumlar kısa mutlak ömürlüdür ve tanınır bir kaynak etiketi
taşır. Tohumlama aracı yalnız, boşken kendi işaretini yazdığı veritabanına yazar ve gerçek bir kimlik kaynağı ya da dizinden gelmiş
kullanıcı görürse durur. 15k yerel bağlantı için araç birden çok geri döngü kaynak adresi kullanır; sistem ayarı değiştirmez. Kaos
koşusunda zamanlama kanaryaları `yanki-wsload`'dır; gerçek `@yanki/core` 20 istemciyle yolcu olarak koşar ve durumu sunucuyla
karşılaştırılır (§4, "Araçlar parçasından çıkan lider kararları").

**T13. Mesaj kimliği zaman sıralı saklanır** (`docs/data-model.md`'deki erteleme kapanır). `messages.id` SQL Server'ın sıralamasında zaman
sıralı olacak biçimde saklanır; tel üzerindeki kimlik UUIDv7 olarak kalır. Gerekçe çözümlemeye dayanır: rastgele anahtarlı tekil indeks
bellek dışına taşınca her insert'te rastgele sayfa okur (500M'de ~20 GB), zaman sıralı indeks sona ekler; T3 (i)'nin pencere okuması da
bunu ister. Spike ölçtü (50M satır, LocalDB): sıralı biçimde insert başına G/Ç beklemesi 0,90'dan 0'a, kimlik indeksi 3,2 GB'tan 2,2 GB'a
iner; son 10 sn'nin pencere okuması 9,1 sn'lik taramadan ~0,6 sn'ye düşer. Seçilen gösterim `binary(16)`'dır; mesaj kimliğine başvuran
bütün sütunlar aynı biçime geçer.

**T14. Kod yerleşimi ve olay yolu.** Plan §8 izlenir: iş kuralları `server/src/Yanki.Core/Chat/**`, dağıtım ve küme
`server/src/Yanki.Realtime/{Hub,Cluster}/**`, sıcak SQL `server/src/Yanki.Data/**`. Core protokol paketine bağlanmaz: iş kuralları alan
olaylarını (`MessageAppended`, `MessageChanged`, `MembershipChanged`, `ConversationCreated`) bir Core arayüzüne (`IChatEventSink`)
verir; hub bunu uygular, bir kez kodlar, yerelde teslim eder ve bus'a yayınlar. HTTP'den doğan olaylar da bu yoldan geçer. Dondurulan
arayüzler varlık sınıfı değil DTO kaydı döndürür.

## 4. İş paketleri

Ortak kurallar: her paket `../YANKI-wt/<id>` worktree'sinde, `wp/<id>` dalında çalışır; kendi derleme ve testini kendisi koşar
(`CLAUDE.md` komutları). Dalga 0'ın dondurduğu dosyalar sonraki paketlerde değişmez: proto, `docs/protocol.md`, fixture dosyaları, Core
arayüzleri ve DTO'ları, seçenek sınıfları ve ölçü adları, HTTP imzaları ve uç metadata'sı, OpenAPI belgesi, paket sürümleri, test
csproj'ları ve `Yanki.slnx`, `pnpm-lock.yaml`, ortak test altyapısı (`YankiDatabaseFixture`, SQL gereksinim öznitelikleri, Realtime test
düzeneği). İhtiyaç doğarsa paket durur ve lidere yazar; fixture dosyalarını yalnız lider değiştirir. Göç ve model anlık görüntüsü yalnız
`m2-data`'nındır. `Modules.cs` ve `YankiHostFactory.cs` dalga 0'dan sonra yalnız `m2-hosting`'indir; öbür paketler kendi kayıt dosyalarını
doldurur. Sıcak yola dokunan paket kendi ölçümünü raporuna koyar. Loglar: mesaj gövdesi hiçbir satıra girmez; Information ve üstünde
mesaj başına satır yoktur; `(kullanıcı, konuşma)` çifti loglanmaz; ölçü etiketleri yalnız kapalı kümelerden gelir; hata metinleri
çağıranın kendi isteği dışında kimlik taşımaz.

### m2-contracts-protocol (dalga 0, ilk)
- **Amaç**: tel üzerindeki sözleşmeyi tek elden dondurmak ve çalıştırılmış fixture'larla kanıtlamak.
- **Yapar**: T1–T13'ün çerçeveleri ve `docs/protocol.md` normatif bölümleri (gönderim/ack/tekrar/çakışma, olaylar ve sıra, bitişik su
  işareti, resume ve sınırları, okundu, typing, odak, presence, uç listesi ve ilk deneme kuralı, sınırlar, hata eşlemesi, üye olmayana
  yanıt, uzlaşma ve jitter, DM oluşturmanın idempotent olması); `mesh.proto` revizyonu (T9, bağlantı olayları); fixture biçimi v2
  (birden çok aktör, tohum durumu, HTTP girdileri, sunucu eylemleri) ve M2 akış dosyaları ("300 geride resume `full` üretmez", tampon
  taşması, üst sınır aşımı, üye olmayanın WS ve HTTP'de aynı yanıtı alması, görünürlük dışındaki değişikliğin su işaretini kilitlememesi
  dahil); iki koşucunun v2 ayrıştırıcısı; `test-utils` içinde
  yalnız `seq` ve üyelik tutan asgari bir başvuru sunucusu ve her M2 akışının ona karşı bir kez çalıştırılması; §1.3'teki her sayı için
  ölçen taraf, saat, başlangıç ve bitiş tanımı (`docs/load-tools.md` taslağı).
- **Dosyalar**: `api/proto/**`, `api/fixtures/**`, `docs/protocol.md`, `clients/packages/protocol/**`, `clients/packages/test-utils/**`
  (yalnız ayrıştırıcı ve başvuru sunucusu), `server/tests/Yanki.ContractTests/**` (yalnız ayrıştırıcı), `docs/load-tools.md`.
- **Bağımlılık**: K4, K5, K7, K8, K9. Gövde sınırı protokolde yer tutucu kalır; lider spike kararından sonra tek commit'le yazar.
- **Doğrulama**: `buf lint`; `pnpm gen` farksız; v1 fixture'ları v2 ayrıştırıcısıyla geçer; her M2 akışı başvuru sunucusunda geçer.

### m2-contracts-seams (dalga 0, protokol incelemesinden sonra)
- **Amaç**: kod içindeki dikişleri dondurmak; dalga 1 paketleri yalnız kendi klasörüne yazarak derlensin.
- **Yapar**: Core arayüzleri ve DTO kayıtları (ileri ve değişen okuyucu, `members_rev` ile; son yazılanlar okuyucusu; sync sorgusu;
  okundu; `IConversationMembership`; konuşma ve üye yazımı; silme; `IChatEventSink`; yerel teslim ve oynatma kapısı; küme bus'ı ve
  bağlantı olayları, tek düğüm için bellek içi uygulamasıyla; kodlanmış çerçeve tipi; presence); `RealtimeOptions` ve Core'daki
  `ClusterOptions` anahtarları, varsayılanları ve doğrulaması; ölçü aleti adları; rol kapılama düzeneği (barındırılan hizmetlerin
  kullanacağı yardımcı); HTTP işleyicilerinin son imzaları (tipli sonuç birleşimleri, hız sınırı metadata'sı, int64'ün dizge olarak
  şeması; gövdeler birleşimdeki 501 yanıtını döner), OpenAPI belgesi ve üretilen TS tiplerinin `core/src/api/gen`'e taşınması;
  modül iskeletleri, klasör başına kayıt kancaları ve `Modules.cs` bağlantıları; saplama mesh hizmet tipi; M2'nin tüm paket sürümleri,
  csproj başvuruları, test csproj'ları ve `Yanki.slnx` girdileri; istemci bağımlılıkları (fast-check, Dexie, fake-indexeddb) ve yeni
  paket iskeletleri (`storage-idb`, `tools/chat-probe`); araçlar için açık belirteç özeti yardımcısı (T12); CI'da asgari LocalDB sürümü
  denetimi ve drift yolu.
- **Dosyalar**: Core arayüz ve DTO dosyaları, `server/src/Yanki.Core/Configuration/**`, `server/src/Yanki.Realtime` seçenek ve kayıt
  dosyaları, `Modules.cs`, `server/Directory.Packages.props`, tüm csproj ve `Yanki.slnx`, `api/openapi/**`,
  `server/src/Yanki.Server/Endpoints/Chat/**` (yalnız imzalar), `clients/package.json` + çalışma alanı + kilit dosyası, `.github/workflows/ci.yml`.
- **Bağımlılık**: `m2-contracts-protocol`; veri arayüzlerinin dondurma commit'i spike kararından sonra gelir.
- **Bitti**: sözleşmede açık soru kalmamıştır; kalan her soru lidere yazılı gelmiştir.

### m2-schema-spike (dalga 0, paralel)
- **Amaç**: 500M tohumlamadan önce dondurulacak fiziksel kararları ölçmek.
- **Yapar**: gövde saklama seçeneklerini karşılaştırır: `nvarchar(max)`, UTF-8 harmanlamalı `varchar(max)`, Unicode sıkıştırmalı
  `nvarchar(n ≤ 4000)` (Türkçe karakter sıklığına uyan üreteçle; boyut, insert ve okuma maliyeti); T13 için iki gösterimi; yazma
  partisinde üyelik denetimi ve gönderen imleciyle send süresi ve kilit tutma süresini (K3 evetse Developer örneğinde). LocalDB'nin
  boyut sınırını başta ölçer ve belgedeki ifadeyi düzeltir.
- **Dosyalar**: `server/tests/Yanki.IntegrationTests/Benchmarks/**`, `docs/m2-measurements.md` (ilk bölüm).
- **Çıktı**: lidere öneri; bu ölçeğin neyi gösteremediği açıkça yazılır.

### m2-data (dalga 1)
- **Amaç**: sıcak SQL yollarının sahibi; send→ack ve okuma hedeflerinin veri tarafı.
- **Yapar**: M2 göçü (`members_rev`, `last_rev`, `messages.rev` + filtreli indeks, `visible_from_seq`, T13, spike'ın gövde kararı);
  scope'suz çağrılabilen ileri, değişen ve son-yazılanlar okuyucuları; `/sync` sorgusu (tek parti, okunmamış aritmetik, `last_rev`);
  okundu yazımı (monoton); üye listesi + sürüm tek ifadede; DM (idempotent) ve grup yazımı, üye yazımı; yazma partisinin tamamlanması
  (T4); silme yazımı (K5); büyük tabloda göçün servis başlangıcında koşmaması; yerini aldığı M0 arayüzlerinin (`IMessageAppender`,
  `IMessageReader`) kaldırılması.
- **Dosyalar**: `server/src/Yanki.Data/**` (`SqlClusterNodeRegistry` hariç), `server/src/Yanki.Core/Domain/{Conversations,Messages}.cs`
  (yalnız varlık özellikleri; OpenAPI'yi besleyen enum'lar değişmez), `server/tests/*/Data/**`,
  `docs/data-model.md`.
- **Bağımlılık**: K5, K7, K9; spike kararı.
- **Doğrulama**: her sıcak sorgu için LocalDB entegrasyon testi; göç up/down; "gönderim sırasında üye çıkarma" ve eşzamanlı DM oluşturma
  testleri; tek konuşmada eşzamanlı yazımda p99 ve kilit süresi ölçümü (önce/sonra).

### m2-chat (dalga 1)
- **Amaç**: iş kuralları ve HTTP uçları.
- **Bağımlılık**: K5, K7, K9.
- **Yapar**: kullanım durumları (gönder, okundu, sil [K5 evetse], DM/grup oluştur, üye ekle/çıkar, ayrıl); kaynağa bağlı yetki (`conv_member`,
  `conv_owner`) ve rol tablosu; `/sync`, geçmiş, değişiklikler, konuşma ve üye uçlarının gövdeleri (imzalar ve metadata dondurulmuştur);
  hata eşlemesi; grup üst sınırı ve oluşturma/ekleme hız sınırları (K9); görünürlük kuralı (K7).
- **Dosyalar**: `server/src/Yanki.Core/Chat/**`, `server/src/Yanki.Identity/Authorization/**`, `server/src/Yanki.Server/Endpoints/Chat/**`
  (gövdeler), ilgili testler, `docs/chat-api.md`.
- **Doğrulama**: sahte veri katmanıyla birim testleri; üye olmayanın her uçta ve her işlemde, var olmayan konuşmayla aynı yanıtı aldığı test.

### m2-hub-delivery (dalga 1)
- **Amaç**: commit'ten sokete kadar düğüm içi teslim; fan-out hedefinin sahibi.
- **Yapar**: bir kez kodlanan çıkış kuyruğu ve konuşma kapsamlı taşma; `IChatEventSink` uygulaması; sıralayıcı (T2); üye önbelleği
  (T4, T5'in ömür kuralı); yerel dağıtım; sunucu tarafı yakalama (T3 i); yerel presence; ölçü aletleri ve koşu sonunda dökümü.
- **Dosyalar**: `server/src/Yanki.Realtime/Hub/Delivery/**`, `Connections/**`, `Diagnostics/**`, `server/tests/*/Realtime/Delivery/**`.
- **Doğrulama**: süreç içi 1k üyeli fan-out ölçümü (kodlama sayısı, tahsis, p99); yeni kurulan sıralayıcıda uçuştaki olayın atılmadığı,
  bağlantı kopukken çıkarılan üyeye SQL'den okunan mesajın gitmediği testler.

### m2-hub-inbound (dalga 1)
- **Amaç**: soketten commit'e kadar yol ve resume; send→ack ve yeniden bağlanma bütçesinin sahibi.
- **Bağımlılık**: K5, K8.
- **Yapar**: gelen işlem hattı ve sınırlar (T7); gönder/okundu/sil (K5 evetse)/typing/odak/presence işleyicileri; resume ve oynatma (T8), Hello ve
  oynatma için eşzamanlılık sınırı; sunucu fixture koşucusu ve host kurucusu; FsCheck özellik testleri.
- **Dosyalar**: `server/src/Yanki.Realtime/Hub/Inbound/**`, `Protocol/**`, `Configuration/**` (seçenek sınıfı hariç), `server/tests/*/Realtime/Inbound/**`,
  `server/tests/Yanki.ContractTests/**` (koşucu), `docs/realtime.md`.
- **Doğrulama**: işleyiciler sahte komut ve teslim katmanıyla sınanır (çerçeve → komut → ack ve hata eşlemesi, sıra, sınırlar,
  oynatma kapısı; M2 akışlarının sunucuda geçmesi `m2-integration`'dadır); resume ile canlı akış arasında eksik ve çift olmadığını gösteren
  eşzamanlılık testi; "N bağlantılık yeniden bağlanma dalgası, tek LocalDB" bütçe testi ve sayısı.

### m2-hosting (dalga 1)
- **Amaç**: ikinci port ve roller kurulabilir olsun.
- **Yapar**: rol kapılama (`/ws`, mesh, zamanlanmış işler; Identity ve Realtime'ın kayıt satırları dahil); mesh için ayrı Kestrel ucu,
  K4'ün sertifika seçenekleri ve gRPC'nin yalnız o uçta sunulması; `Yanki:Cluster:*` doğrulaması; `doctor` ve önkoşul denetimleri (mesh
  portu, peer erişimi, saat kayması, sertifika); kurulum betikleri ve güvenlik duvarı; SQL bağlantı havuzu (T8'in ölçümünden).
- **Bağımlılık**: K4.
- **Dosyalar**: `server/src/Yanki.Server/**` (`Endpoints/Chat` hariç), Identity ve Realtime'ın hizmet kayıt dosyalarında yalnız
  kapılanan satırlar, `server/tests/*/Host/**`, `server/tests/Yanki.UnitTests/Hosting/**`,
  `deploy/windows/**`, `docs/configuration.md`, `docs/operations.md`.
- **Doğrulama**: rol başına hangi ucun açık olduğu testleri; gRPC'nin istemci portundan erişilemediği testi; betik çözümleyici.

### m2-mesh (dalga 1; `m2-hosting`'in dinleyicisine oturtulur)
- **Amaç**: ikinci düğüm; kaos kriterinin sahibi.
- **Yapar**: üyelik hizmeti (`cluster_nodes` heartbeat, SQL saatiyle canlılık); peer bağlantı yöneticisi (çift başına tek akış,
  deterministik arayan, sürüm denetimi, `link_seq`, sınırlı kuyruk, saat kayması ölçümü); düğüm kimlik doğrulaması (K4) ve kimliği
  doğrulanmamış peer'den hiçbir çerçevenin kabul edilmemesi; bus uygulaması ve bağlantı olayları; düğümler arası presence (katılışta
  anlık görüntü, ölen düğümün girdilerinin silinmesi); `NodeBye` ile drain; beklenen sınırların belgesi (süreç ölümü, host kaybı, bölünme).
- **Dosyalar**: `server/src/Yanki.Realtime/Cluster/**`, `SqlClusterNodeRegistry` ve testi, `server/tests/*/Cluster/**`, `docs/cluster.md`.
- **Bağımlılık**: K4; `m2-hosting`'in dinleyicisi.
- **Doğrulama**: tek test sürecinde 2–3 düğüm, ortak LocalDB: bağlantı kopması, öldürme ↔ `NodeBye`, süren bölünme, yeniden kurulma,
  yavaş peer, çerçeve kaybı; her birinde istemci tarafında eksik `seq` kalmadığı.

### m2-client-core (dalga 1)
- **Amaç**: istemci tarafının doğruluğu; "0 eksik, 0 çift" hedefinin sahibi.
- **Yapar**: depolama sözleşmesi v1, uygunluk test paketi ve bellek uygulaması (ilk commit; `m2-client-idb` buradan başlar); WS
  istemcisinde uç listesi, `since`/`since_rev` su işaretleri ve konuşma kapsamlı `ResyncRequired`; sync motoru (tek yazma yolu, delikler
  ve backfill, uzlaşma ve jitter); outbox (T11); API modülü; store; durum tutan sahte sohbet sunucusu; istemci fixture koşucusu v2 ve M2
  akışları; fast-check özellik testleri.
- **Dosyalar**: `clients/packages/core/src/{ws,sync,outbox,storage,api,store}/**`, `core/src/index.ts`, `core/package.json` (dışa
  aktarımlar), testleri, `clients/packages/test-utils/**` (sahte sunucu), `docs/client-core.md`.
- **Doğrulama**: M2 akışları; rastgele sıra/boşluk/tekrar altında değişmezler (su işareti deliği atlamaz); çökme sonrası outbox'ın aynı
  `clientMsgId` ile sürdüğü ve reddedilen gönderimin sırayı bozmadığı testler.

### m2-client-idb (dalga 1, depolama sözleşmesi commit'inden sonra)
- **Amaç**: sözleşmeyi en zor hedefinde kanıtlamak.
- **Yapar**: IndexedDB bağdaştırıcısı; `fake-indexeddb` ile uygunluk paketi. Sözleşmenin IndexedDB'de tutulamayan noktası lidere yazılır.
- **Dosyalar**: `clients/packages/storage-idb/**`.

### m2-loadtools (dalga 1)
- **Amaç**: sayıları üretecek araçlar.
- **Yapar**: `yanki-wsload` v1 (boşta tutma, sohbet, büyük kanala fan-out, yeniden bağlanma dalgası; açık döngü; uç listesi; yoluna göre
  teslim sayan seq denetimi; JSON rapor ve eşik bayrakları; HTTP modu; kullanılan port sayısı ve port tükenmesi hataları, biri varsa koşu
  geçersiz); `Yanki.Seed` (toplu kopyalama, kümelenmiş anahtar sırasında; kullanıcılar, oturumlar (T12), DM/grup/1k ve 5k üyeli kanal
  karışımı, üyelikler, N mesaj; dağılımlar belgeli; sayfa doluluğu ve indeks derinliği raporu; son günler araya girmeli insert'le yazılır;
  kaldığı yerden sürer; tohumlanan veritabanının yedeği; yedekten dönüşten sonra yalnız oturumları yeniden üreten kip).
- **Dosyalar**: `server/tools/**`, `docs/load-tools.md`.
- **Doğrulama**: araçların küçük ölçekli koşusu (LocalDB, 1M satır, 500 bağlantı); raporun eşik aşımında sıfırdan farklı çıkması;
  tohumlama aracının işaretsiz veritabanını reddettiği test.

### m2-integration (dalga 1'den sonra)
- **Amaç**: gerçek uygulamaların birlikte çalışması.
- **Yapar**: hub ↔ chat ↔ data ↔ mesh ↔ hosting dikiş testleri; M2 akışlarının SQL'li host'ta geçmesi; iki gerçek süreçle uçtan uca
  duman; paket raporlarındaki açık noktalar; belgeler arası tutarlılık.
- **Dosyalar**: `server/tests/*/Integration/**`, `docs/architecture.md`, `docs/identity.md`, `docs/identity-sessions.md`,
  `docs/plan-v1.md` (§3.2, §3.3, §4.1, §8 araç yolları).

### m2-e2e (dalga 2)
- **Amaç**: çıkış kriterini ölçmek.
- **Yapar**: `chat-probe` (gerçek `@yanki/core`, iki kullanıcı, N gönderim, düğüm öldürme, seq denetimi); kaos sürücüsü (üç gerçek
  `yanki.exe` süreci, yük altında öldürme, yeniden bağlanma dağılımı, kanaryalar); ölçüm koşuları (§1.3 madde 3–5);
  `docs/m2-measurements.md`; `docs/plan-v1.md` §9 M2 durumu; CI doğruluk dumanı.
- **Dosyalar**: `clients/tools/chat-probe/**`, `deploy/lab/**`, `docs/m2-measurements.md`, `docs/plan-v1.md` (§9), `.github/workflows/ci.yml`.
- **Bağımlılık**: K2, K3.
- **İki parça** (2026-11-29). Ölçen araç, ölçümden önce incelenir; kayda geçen koşular makine sakinken yapılır:
  1. *Araçlar*: yerel küme komutu ve madde 3–5'in sürücüleri (`m2-e2e-cluster`), ardından gerçek çekirdekle `chat-probe`, depolama
     uygunluk paketinin kurulu tarayıcı motorunda koşusu ve CI dumanı (`m2-e2e-probe`); paralelde yeniden bağlanma dalgasının
     incelenmesi (`m2-e2e-wave`: süreç içi ölçüm 5.000 bağlantıda 11–13 sn verdi, ölçüt 5 sn) ve 500M satırın tohumlanması
     (`m2-e2e-seed`). Küçük ölçekte kanıtlanır; bu parçadan kayda sayı geçmez. Tek inceleme, tek düzeltme.
  2. *Kayıt*: madde 3, 4 ve 5'in koşuları, `docs/m2-measurements.md`, `docs/plan-v1.md` §9. Tek inceleme, tek düzeltme; sonra
     laboratuvar temizliği.
- **500M'in yeri.** Laboratuvarın SQL Server'ı yalnız Windows kimlik doğrulaması kabul eder ve geliştirme makinesi etki alanında
  değildir; sunucu ayarı değiştirilmez. Bu yüzden madde 5'te düğüm ve tohumlama istemcisi laboratuvardaki test düğümünde (2 vCPU,
  4 GB) çalışır, HTTP üreteci geliştirme makinesindedir; düğümün işlemcisi kayda yazılır ve doyarsa sayı düğümle sınırlı sayılır.
  Madde 3 ve 4 geliştirme makinesinde LocalDB'ye karşı koşar (örnek başına 4 çekirdek ve ~1,4 GB arabellek sınırı kayda yazılır).

### Sıra ve paralellik
Dalga 0: `m2-contracts-protocol` ile `m2-schema-spike` birlikte başlar; protokol incelemeden geçince `m2-contracts-seams` gelir; spike'ın
kararını lider verir. Dalga 1: dokuz paket paralel; `m2-client-idb` depolama sözleşmesi commit'inden sonra katılır; `m2-data` göçü ilk
commit'inde verir, `m2-loadtools`'un tohumlama kısmı onu bekler. Birleştirme sırası: data, chat, hub-delivery, hub-inbound, hosting, mesh
(hosting'in dinleyicisine oturtulmuş olarak), client-core, client-idb, loadtools; sonra `m2-integration`; en son `m2-e2e`. Her paket:
yazım → bir bağımsız inceleme (§5) → taze bir ajanla düzeltme. İkinci tur yalnız yüksek önemde bulgu açık kalırsa yapılır; kalanını
`m2-integration` toplar. Test yalnız bir gerilemenin başka türlü fark edilmeyeceği yerde yazılır.

### Dalga 1'den çıkan lider kararları (2026-11-29)
Paketlerin yazarları ve incelemecileri dondurulmuş sözleşmeye ya da plana dokunan noktaları lidere bıraktı. Kararlar:

1. **Üyelik önbelleği, gönderim yolu.** `IConversationMembership`'e yükleme yapmayan bir okuma eklenir. Konuşma başına bütçe önbellekteki
   üye sayısını kullanır; önbellekte yoksa o gönderimde bütçe atlanır (üyeliği yazma ifadesi zaten denetler). Gönderim, ack'ten önce
   üye listesi için SQL'e gitmez.
2. **Değişiklik olaylarında `seq`.** Düğümler arası olay, `MessageChanged` için de değişen mesajın `seq`'ini taşır; alan düğüm görünürlük
   sınırını (K7) değişikliklere de uygular.
3. **Tek kimlik kaynağı.** Çerçeve, olay, bağlantı ve düğüm kimliklerinin hepsi Core'daki monoton kaynaktan gelir.
4. **Oynatma imleci ve taşma.** Atılan C çerçevelerinin yerine konan `ResyncRequired{C}`, atılan ilk çerçevenin yerinde durur. İstemci,
   bu bağlantıda `ReplayComplete`'ten önce C'yi (ya da `full`) adlandıran bir `ResyncRequired` aldıysa o `ReplayComplete`'teki C
   imleçlerini (ya da hepsini) uygulamaz.
5. **Rol kapılı arka plan servisleri.** Sarmalayıcı, içteki servisin görevini izler; görev hatayla biterse kritik düzeyde kaydeder ve
   host'u durdurur (M1'deki davranış).
6. **Pay ve veritabanı yeniden denemeleri.** Mesh düğümlerinde bağlantı dizgesi belirtmiyorsa `ConnectRetryCount=0`; belirtiyorsa
   doğrulama onu pencereye katar. Kimlik üreten yazmalar sunucuda aynı kimlikle yeniden denenmez.
7. **Mesh sertifika politikası tektir.** İki yön aynı sınıfı kullanır (`Yanki.Realtime/Cluster`); düğümün sertifikasını host verir.
   Parmak izi sabitlemesi yalnız güvenilmeyen kökü, eksik zinciri ve bilinmeyen iptal durumunu bağışlar; süre, kullanım amacı ve
   iptal edilmiş sertifika her zaman reddedilir. Ad eşleşmesi hatasız zincir ister.
8. **Mesh ayrıntıları.** Heartbeat gönderenin son bağlantı sayacını taşır (T3). `NodeBye`'dan sonra yalnız **temiz** biten bağlantı
   yakalama tetiklemez.
9. **Yük araçları.** `yanki-seed` kültür bağımsız modda derlenmez (SqlClient bağlanamıyordu). Kararlı koşuda canlı yol dışı teslim
   payı denetlenir (§1.3 madde 3).
10. **İstemci deposu.** `clear()` konuşmaları, mesajları ve giden kutusunu siler; anahtar-değer alanına dokunmaz (oturum ve cihaz
    kimliği oradadır). Motor başka kullanıcı görünce önce siler, sonra yeni sahibi yazar.
11. **IndexedDB dayanıklılığı.** Tarayıcının varsayılanı kalır (her yazmada diske boşaltma yok). Güvence sekme ve tarayıcı süreci
    çökmesini kapsar; işletim sistemi çökmesinde son yazmalar bütün olarak kaybolabilir (sunucudan yeniden gelir; yalnız son anda
    yazılıp gönderilmemiş mesaj kaybolabilir). Gerçek tarayıcı motorunda koşu `m2-e2e`'dedir.
12. **Küçükler.** M0'dan kalan `IMessageAppender` silinir; `rate_limited` akışındaki hız 0,01 olur; tutulmayan tarihçe mesajının
    `MessageAppended` durumu saklanmaz (protokole bir cümle); istemci boyut bütçesi sohbet girişi için 25 kB gzip; sohbet servisleri
    yeniden tür kaydıyla kaydedilir (başlangıçta doğrulama).

Bu kararları `m2-integration` iki ön adımla uygular (sunucu ve istemci, ayrı dallarda paralel), sonra dikiş testlerini ve SQL'li
host'taki akışları yazar; hepsi tek incelemeden ve tek düzeltmeden geçer.

### Bütünleştirmeden çıkan lider kararları (2026-11-29)
`m2-integration`'ın incelemesi dört noktayı lidere bıraktı:

1. **Depo dayanıklılığı önek kapalıdır.** Bir çökmenin kaybettiği, deponun tamamında (anahtar-değer alanı dahil) sonuçlanmış
   çağrıların bir sonekidir: sonuçlanmış bir çağrı çökmeden sağ çıktıysa ondan önce sonuçlananların hepsi de çıkmıştır. Bağdaştırıcı
   anahtar-değer alanını satırlarla aynı kalıcı depoda tutar. Sahiplik kuralı (önce sil, sonra yeni sahibi yaz) buna dayanır.
   "Aralarında sıra tanımlı değil" cümlesi yalnız aynı anda uçan (beklenmeden yapılan) çağrılar içindir.
2. **Sohbet istemcisi kullanıcısını her zaman bilir.** `createChatClient` ve motorun `open`'ı kullanıcı kimliğini zorunlu alır; başka
   kullanıcıdan kalan depo, ondan hiçbir şey belleğe yüklenmeden temizlenir. `Welcome` denetimi yedek olarak kalır.
3. **Saatin ileri adımı.** `docs/cluster.md`'deki cümle sınırını da söyler: adım ile yazma süresinin toplamı payın altında kaldıkça.
4. **Sağlık uçlarının testleri** kendilerinden önce koşan testlere dayanmaz (soğuk LocalDB'de tek başına koşunca kırılıyordu);
   üretimdeki sağlık denetimi ve zaman aşımı değişmez.

### Araçlar parçasından çıkan lider kararları (2026-11-29)
`m2-e2e`'nin ilk parçası yazıldı, incelendi, düzeltildi ve birleştirildi; 500M satır laboratuvarın SQL Server'ına tohumlandı (115 dk,
tek deneme; veritabanı yedeklendi). İnceleme ölçüm tanımlarına ve protokole dokunan şu noktaları lidere bıraktı:

1. **Her öldürme dengeli dağılımda yapılır.** §1.3 madde 4'teki "üç düğüme dönmek" dağılımı da kapsar. Üründe, yeniden başlayan
   düğüme istemcileri geri taşıyan bir düzen yoktur (istemci bağlandığı düğümde kalır); sürücü bunu yük dengeleyicinin ve doğal
   yeniden bağlanmaların yerine kendisi yapar: `t_recovered`'dan sonra ilk ucunda olmayan istemciler bağlantılarını düzgün kapatır ve
   bir süreye yayılarak ilk uçlarına döner ("yuvaya dönüş"). Bu aralık, öldürme penceresi gibi, pencere dışı canlılık denetiminin
   dışındadır; kayıp ölçütü aralıkta da geçerlidir ve yuvaya dönen istemci 10 sn kuralında yeniden bağlanan istemci gibi sayılır.
   Öldürme anında çalışan her düğüm istemcilerin 1/n'inin %80–%120'sini taşımıyorsa o öldürme sayılmaz. Ürünün kendisinin yeniden
   dengelememesi bilinen bir sınırdır: sırayla yeniden başlatmada istemciler son düğümde birikir; M7'nin işletme başlığına yazılır.
2. **Kaos kararı üretecin denetimlerini de kullanır.** Öldürme ve yuvaya dönüş aralıkları dışında gönderim hatası ya da zaman aşımı
   varsa, bilinmeyen yoldan teslim varsa ya da etkilenen kümelerin dışında `/sync` hatası varsa koşu kalır. Koşunun herhangi bir
   yerinde `RATE_LIMITED` ya da kırpılmış HTTP doldurma varsa koşu geçersizdir. Hız: ulaşılan gönderimler ile gönderenin bağlantısı
   kopuk olduğu için atlananların toplamı hedefin %1'i içinde değilse koşu geçersizdir. Aralıkların içindeki hatalar öldürme başına
   raporlanır.
3. **Çift.** Kayıp ölçütündeki "çift", alıcı durumunda aynı `seq`'te ikinci bir `id`'dir (durum `(konuşma, seq)` ile tekildir);
   eksik, kimlik uyuşmazlığı ve hayalet 0 olmalıdır. Sunucunun aynı çerçeveyi telde iki kez yollaması protokolde serbesttir (T2:
   emin değilsen gönder, istemci tekilleştirir) ve öldürmeden sonra beklenir: yeniden bağlanma dalgasında, oynatması bitmiş bir
   konuşmanın gecikmiş canlı ya da boşluk doldurma kopyası yeniden gelir (tanı ölçümü: 5.000 istemcilik dalgada 3–21 bin çerçeve;
   dalga yokken 0). Tel çiftleri öldürme ve yuvaya dönüş aralıklarında sayılır ve raporlanır, ölçüt değildir; bu aralıkların dışında
   madde 3'teki gibi 0 olmalıdır. Ürüne bağlantı başına taban eklenmez: her teslime bir arama ekler, kazancı dalga başına istemci
   başına birkaç çerçevedir.
4. **Resume kümesi dışındaki konuşmalar.** 15 sn sınırı `/sync` yanıtınındır. Küme dışındaki konuşmaların mesajlarını istemci
   `/sync`'ten öğrendikten sonra kendisi çeker (gerçek istemci, konuşma açılınca); protokol bunlar için süre vermez. Araçta bu
   doldurmalar `t_recovered`'dan önce biter (bitmezse öldürme `--recover-timeout` ile kalır); en geç ilk geliş öldürme başına
   raporlanır, ölçüt değildir.
5. **Gerçek çekirdek kaos koşusunda yolcudur (T12 buna göre değişti).** Zamanlama kanaryaları `yanki-wsload` kalır (ledger ve aynı
   saat gerekir). Gerçek `@yanki/core`, `chat-probe`'un yolcu kipiyle koşunun içindedir: 20 istemci (10 çift) kendi aralarında
   yazışır, kimseyi öldürmez, sürücünün öldürmelerini yaşar; koşu sonunda her birinin deposu sunucunun tarihçesiyle karşılaştırılır.
   Yakınsamayan yolcu koşuyu bırakır; hiçbir öldürmede öldürülen düğümde yolcu yoksa koşu geçersizdir.
6. **Güncel konuşmanın oynatması planla biter.** `since`'i konuşmanın son `seq`'ine eşit olan konuşmada plan okuması aynı zamanda üst
   sınır okumasıdır; ikinci ifade yapılmaz. Plan okuması canlı teslim başladıktan sonra yapıldığı için o sınırın üstündeki her `seq`
   kapıdan canlı gelir. `docs/protocol.md` "Resume (M2)" adım 3 ve `pause-replay` tanımı bunu söyler.
7. **Port çakışması yeniden denenir.** `AddressAlreadyInUse` ile biten bağlanma en çok üç kez denenir (port bağlanma anında seçilir;
   tek çakışma tükenme değil rastlantıdır); denemelerin hepsi başarısızsa port tükenmesi sayılır. Yeniden deneme sayısı raporlanır ve
   süresi istemcinin ölçülen yeniden bağlanma süresinin içindedir (sonucu ancak kötüleştirir). Kayda geçen koşular 16 kaynak
   adresiyle yapılır.
8. **Paylaşılan sunucuda soğuk önbellek veritabanı kapsamlıdır.** `DBCC DROPCLEANBUFFERS` örnekteki bütün veritabanlarının
   önbelleğini boşaltır; başka projelerle paylaşılan sunucuda kullanılmaz. Orada soğuk adım, yük veritabanını çevrimdışı ve yeniden
   çevrimiçi yapmaktır (yalnız o veritabanının sayfaları düşer); koşudan önce veritabanının bellekteki sayfa sayısı okunur ve kayda
   yazılır. Betiğin varsayılanı budur; örneğin tamamını boşaltmak ayrı bir anahtarla ve yalnız adanmış sunucu içindir.
9. **Küçükler.** Göç koşucusuna eklenen havuz temizliği geri alınır: kusur gerçek düğümde üç yapılandırmada da üretilemedi (2,2 sn'de
   hazır, 503 yok); kanıtı olmayan kod durmaz. `up --no-seed` boş veritabanında ya çalışır ya da nedenini söyleyip reddeder. 500M
   veritabanı uyumluluk düzeyi 160 ve Query Store açık olarak ölçülür (ikisi de kayda yazılır).

Bu kararları ikinci parçanın ilk adımı uygular; kayda geçen koşular ondan sonradır.

### Kural paketinin incelemesinden çıkan lider kararları (2026-11-29, akşam)

Dokuz karar araçlara uygulandı (`wp/m2-e2e-rules`) ve yazmayan bir okuyucu tarafından incelendi: yedi bulgu, hepsi ölçüm aracında,
üründe değil. Dördü doğrudan düzeltilir; üçü ve yazarın iki sorusu karar istiyordu. Kayda geçen koşulardan önce uygulanırlar.

1. **Bitmeyen yuvaya dönüş.** Kimin takıldığı belirler: üretecin hiç kapatmadığı istemciler aracın kusurudur, koşu **geçersizdir**;
   kapanmış ama süre dolduğunda hâlâ yeniden bağlanan ya da toparlanan istemciler ürünündür, koşu **başarısızdır**. Üretecin
   yuvaya dönüş görevindeki istisna yakalanır, sayılır, raporlanır ve koşuyu geçersiz kılar.
2. **Yuvaya dönüş aralığı yalnız kendi istemcilerini bağışlar.** O aralıkta taşınmayan bir istemcinin gönderim hatası ya da zaman
   aşımı aralık dışındaymış gibi değerlendirilir (koşu başarısız olur). Öldürme aralığı zaman kapsamlı kalır: öldürme her düğüme
   dokunur. Tel üstü çiftler istemciye bağlanamadığı için zaman kapsamlı kalır ve yuvaya dönüş başına raporlanır. (Karar 1 ve 2'deki
   "aralıkları dışında" sözünü bu daraltır.)
3. **Yuvaya dönen istemci yeniden bağlanan istemcidir.** Kriterin sınırları ona da uygulanır, kendi kapanışından ölçülür: Welcome +
   oynatma ≤ 5 sn, `/sync` yanıtı ≤ 15 sn; aşım koşuyu başarısız kılar. Yuvaya dönen istemcinin başarısız toparlanma `/sync`'i de
   koşuyu başarısız kılar: öldürülen bir şey yoktur.
4. **Yolcular olduğu gibi kalır.** Yuvaya dönmezler; rapor her öldürmede kurban düğümde kaç yolcu olduğunu söyler; koşu yalnız
   sayılan hiçbir öldürmede kurbanda yolcu yoksa geçersizdir.
5. **Hız kuralı yalnız üreteci bağlar.** Onaylanan + atlanan gönderimlerin hedefin %1'i içinde olması üreteç süreci içindir;
   kanaryaların ulaştığı hız raporlanır. `RATE_LIMITED` ve aralık dışı gönderim hatası her istemci sürecinde değerlendirilir.

### İkinci parçanın sonucu, lider kararları ve M2'nin durumu (2026-11-30)

Kayıt `docs/m2-measurements.md`'dedir (madde başına bölüm, sonda satır başına tablo; raporlar `docs/m2-runs/`). Yazıldı, yazmayan bir
okuyucu tarafından incelendi, bulguları düzeltildi ve `main`'e birleştirildi.

- **Madde 3 (yük, tek düğüm): sağlandı.** Üç geçerli koşu, geçersiz yok; en kötüsü fan-out p99 21,89 ms (sınır 150), send→ack p99
  18,14 ms (sınır 30), canlı yol dışı ilk geliş %0,0033 (sınır %0,01).
- **Madde 5 (500M satır): sağlandı**, laboratuvarın koşullarıyla (karar 3). Geçmiş p99 sıcak 11,04 ms, soğuk 3,81 ms (sınır 50);
  `/sync` p99 periyodik hızda 11,94 ms, dalga hızında 5,03 ms (sınır 100; üyeliği en yüksek onda birlik dilim 14,97 ve 6,36 ms).
- **Madde 4 (kaos): sağlanmadı.** Beş koşunun hiçbiri geçerli değil ve koşular iki ürün bulgusu gösterdi (karar 6). Kayıp denetimi
  beş koşunun hepsinde (15 öldürme, koşu başına ~265M beklenen teslim) 0 eksik, 0 uyuşmazlık, 0 hayalet verdi; 15 öldürmenin 14'ünde
  yeniden bağlanma ≤ 4,44 sn'dir.
- **M2 açıktır.** Kapanması için kalan: karar 6'daki iki bulgunun düzeltilmesi ve madde 4'ün yeni bir kümesi (paket `m2-stab`).

Kararlar:

1. **K1'in "her koşulda"sı makine sınıfını söyler, ölçüm aracının geçerlilik kurallarını kaldırmaz.** Geliştirme makinesi doğruluk ve
   yeniden bağlanma süresi için mazeret değildir; ama bir satır ancak en az üç geçerli koşunun en kötüsüyle "sağlandı" olur. Geçersiz
   koşuda görülen aşım sonuç sayılmaz, nedeni bulunmadan da kapatılmaz. Kayıp denetimi üretecin zamanlamasına dayanmadığı için geçersiz
   koşulardaki sıfırlar gözlem olarak yazılır; satır geçerli koşularla kapanır. K1'in "yeniden bağlanma süresi" `Welcome` + oynatmadır;
   `/sync` ≤ 15 sn kriterin ayrı satırıdır ve çıkış için o da sağlanmalıdır.
2. **Kaosta üreteç doygunluğu yargılanmaz, üretecin duruşu yargılanır.** §6'nın kuralı (zamanlayıcı gecikmesi p99 > 5 ms ⇒ geçersiz)
   madde 3'ündür: orada yargılanan sayılar milisaniyedir. Madde 4'ün yargılanan sayıları saniyedir (5, 15, 10 sn) ve yavaş bir üreteç
   onları yalnız kötüleştirir; sunulan yükü hız kuralı korur. Bu yüzden kaosta: (a) gecikmenin p99'u ve 5 ms üstündeki payı raporlanır;
   (b) öldürme ve yuvaya dönüş aralıklarının dışında üretecin kendisi durmuşsa (bir saniyenin en büyük zamanlayıcı gecikmesi ≥ 1 sn)
   koşu geçersizdir; (c) bir aralığın içinde aşılan sınır başarısızlıktır, o aralıkta üretecin en büyük gecikmesi aşımın kendisi kadar
   ya da daha büyükse geçersizliktir. Üretecin raporuna çalışma zamanı ölçüleri (GC duraklamaları, iş parçacığı havuzu) eklenir. Beş
   koşu, dosyalarından bu kuralla yeniden yargılanır ve kayıttaki tablo ona göre yazılır. Kural geçersizi geçere çevirmek için değil,
   "karar verilemedi"yi karara çevirmek içindir: beklenen sonuç en az iki koşunun (chaos-2, chaos-5) **başarısız** çıkmasıdır.
3. **Madde 5'te kararlı durum veri sürücüsünün kuralıdır.** 20 dk kuralı madde 3 ve 4'ün (WebSocket yükü) kuralıdır; madde 5'in
   ölçütünde süre yoktur. Madde 5'te geçmiş ve dalga hızı en az 5 dk (150.000 ve 187.500 istek), periyodik hız en az 10 dk (15.000
   istek) koşar: soğuk koşu uzadıkça soğuk kalmaz, dalga hızı gerçekte saniyeler süren bir olayın hızıdır. 23 koşunun 12'si geçerlidir
   (11 geçersizin 10'u üreteç makinesindeki port tükenmesi, biri çalışmayan soğuk adım). Kayıtlı sapmalar: SQL Server 2022, uyumluluk
   160 (hedef 2025); 10–12 bin boşta bağlantı (hızlar 15 binin hızlarıdır; ölçüt bağlantı sayısı vermez); düğüm ve SQL sanal makinede
   olduğu için maske verilemez. Sayılar sınırların 4–20 kat altındadır; sunucu donanımındaki sayılar M7'nin istisnasıdır.
4. **Sıcak ve soğuk geçmiş aynı konuşmaları seçmez** (rastgele seçim ve sırayla gezilen ayrı liste): ikisi ayrı ayrı sınırın altında
   kalmalıdır, birbirinin önbellek karşılaştırması değildir. Tanım bunu söyler; yeniden ölçülmez.
5. **Kayıtlı bir koşu kümesinin koşulu sabittir.** Maske düzeni koşulardan önce yazılır ve küme boyunca değişmez; değişirse yeni küme
   başlar. Madde 4'ün yeni kümesi aracın varsayılan düzeniyle koşar (üreteç 0–3, SQL 4–7, düğümler 3/3/2 fiziksel çekirdek).
6. **İki ürün bulgusu düzeltilmeden madde 4 yeniden koşulmaz.**
   (a) *Düğüm duraklaması.* Düğüm ~1,7 sn teslim yapmadan durabiliyor (load-1, load-3, prova, chaos-5); chaos-5'te bu sırada bir
   bağlantının kuyruğu taştı ve pencere dışında HTTP doldurma oldu. Önce neden bulunur (düğümün dökümüne çalışma zamanı ölçüleri:
   GC duraklamaları, iş parçacığı havuzu, duruş algılayıcı), sonra kaynağında düzeltilir; sıcak yol sayıları önce ve sonra yazılır.
   (b) *Dalgada oturum araması.* 5.000 istemcilik dalgada SQL doyunca oturum araması 2 sn'de bitmiyor, düğüm bağlantıyı geri çeviriyor,
   istemci uç değiştiriyor ve yük büyüyor (chaos-2 öldürme 1: 7,04 sn, 181 kurtarma `/sync`'i 503). Aşırı yükte dalga yavaşlamalı,
   kırılmamalıdır: geri çevrilen `Hello` ve 503 alan `/sync` olmamalı. Zaman aşımını ya da havuzu büyütmek düzeltme değildir.
7. **`MultiNodeSeamTests` yüz gönderen testi** yedi koşuda bir kez `ResyncRequired` ile düştü; (6a) ile aynı aileden olabilir, aynı
   pakette nedeni bulunur.
8. **Laboratuvar.** Madde 5 kabul edildiği için 500M veritabanının yedeği silinir. Veritabanı ve düğüm VM'inin oturum açma kaydı M2
   kapanana kadar durur: (6b)'nin düzeltmesi her HTTP isteğinin geçtiği oturum yolunu değiştirirse kısa doğrulama orada yapılır.

Sıradaki paket **`m2-stab`**, iki adımda: (1) ölçü aletleri ve karar 2'nin kuralı, duraklamanın ve dalganın tanısı ve düzeltmesi, tek
inceleme, tek düzeltme; (2) lider sonucu okuduktan sonra kayda geçen koşular (madde 4'ün yeni kümesi; sıcak yol değiştiyse madde 3'ün
de), kaydın incelemesi ve düzeltmesi.

### `m2-stab` ilk adımının sonucu ve lider kararları (2026-11-30, ikinci blok)

Paket yazıldı, yazmayan bir okuyucu tarafından incelendi, bulguları bir kez düzeltildi ve `main`'e birleştirildi. Ayrıntı
`docs/m2-measurements.md`, "Madde 4'ten önce: bulguların nedeni ve düzeltmesi".

- **Bulgu 1 (düğüm duraklaması): neden bulundu, düzeltildi.** Düğüm durmuyordu (çalışma zamanı izleyicisi: süreç duruşu yok, en uzun
  GC 115 ms). Duran SQL'di: SQL Server `messages` istatistiklerini eşzamanlı güncelliyor, eşik aşıldıktan sonra derlenen ilk deyim beş
  istatistiğin güncellenmesini bekliyordu (toplam 1,4–2,1 sn; 50M satırda 700 gönderim/sn ile yaklaşık 5 dakikada bir). Gönderimler
  sırasız bitince `seq` boşluğu açılıyor, boşluğu dolduran okuma güncellemeyi bekleyip konuşmanın teslim hattını tutuyordu. Düzeltme:
  `M2AsyncStatistics` göçü istatistikleri arka planda güncelletir; `yanki doctor` seçenek kapalıysa uyarır. Madde 3 koşullarında düğümün
  en uzun fan-out'u 1.960 ms'den 91–95 ms'ye indi; işlemci ve bellek değişmedi.
- **Bulgu 2 (dalgada oturum araması): mekanizma çıkarıldı, düzeltildi; chaos-2'deki kırılma yeniden üretilemedi.** Önbelleği kaçıran
  her arama düğümün ana havuzundan kendi bağlantısını alıyordu; dalgada havuz yüzlerce yeni SQL oturumu açıyordu ve aramanın süresi
  deyim değil bağlantı beklemesiydi (410 ms'nin 346'sı). Düzeltme: aynı anda bekleyen aramalar tek deyimde birleşir ve kendi küçük
  havuzundan koşar; oturum sonu yoklaması da oradadır. chaos-2'nin maskeleriyle altı öldürmede geri çevrilen `Hello` 0, 503 alan
  `/sync` 0, arama en çok 97 ms, yeniden bağlanma en çok 3,49 sn. Zaman aşımı, havuz boyu ve `Hello` sınırı değişmedi.
- `MultiNodeSeamTests` yüz gönderen testi 65 koşuda yeniden üretilemedi; doğrulama iletisi artık hangi çerçevenin ne zaman geldiğini
  söylüyor. "Yeniden üretilemedi" olarak kapatıldı; bir sonraki düşüş yolu gösterir.

Kararlar:

1. **İki veritabanı seçeneği ürünün varsayılanıdır** (`AUTO_UPDATE_STATISTICS_ASYNC` açık; SQL Server 2022 ve sonrasında
   `ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY` açık). Yankı veritabanının sahibidir; göç ayarlar, `yanki doctor` denetler. Bedeli: eşik
   aşıldıktan sonraki birkaç saniye planlar eski istatistikle derlenir; sıcak deyimler anahtar aramasıdır.
2. **Birleştirilmiş oturum araması olduğu gibi kabul edildi.** Bilinen bedeli: düğümde en çok iki deyim koşar, sıradaki arama
   öndekileri de bekler; SQL bir arama deyimini 1 sn'den uzun sürede yanıtlarsa sıradaki aramalar 2 sn sınırını aşabilir (eskiden
   sınır deyim başına 2 sn idi), ve hata veren bir deyim içindeki bütün aramaları "geçici olarak kullanılamıyor" yapar. Kabul nedeni:
   bu durum aynı anda hem dalga hem 1 sn'yi aşan arama deyimi ister; eski kod aynı koşulda bağlantı açmada daha erken kırılıyordu;
   zaman aşımları aşamasına göre sayılıyor (sıra, bağlantı, deyim). Sıra aşamasında bir zaman aşımı görülürse ya da M7'de sunucu
   donanımında yeniden bakılır.
3. **Kaosta aralık içindeki `RATE_LIMITED` raporlanır, yargılanmaz.** Öldürme ve yuvaya dönüş aralıkları hız kuralının zaten
   dışındadır; o aralıkta yargılananlar yeniden bağlanma, `/sync`, 10 sn kuralı ve kayıptır. Aralık dışındaki `RATE_LIMITED` koşuyu
   geçersiz kılmaya devam eder. Araç buna göre değişir ve chaos-2 yeniden yargılanır; beklenen sonuç **başarısız**dır (aşım 2.041 ms,
   üretecin o aralıktaki en büyük gecikmesi 237 ms).
4. **Aracın karar 2'yi uygularken yaptığı seçimler kuraldır:** her istemci süreci (üreteç, kanaryalar) kendi gecikmesiyle yargılanır;
   aşım ölçülen en büyük değer eksi sınırdır; büyüklüğü olmayan sayımlar (süresi içinde gelmeyen `Welcome`, oynatma sonu ya da `/sync`,
   başarısız kurtarma `/sync`'i, 10 sn kuralına göre geç teslim) gecikme ne olursa olsun başarısızlıktır; aralık başına en büyük
   gecikme raporda durur, böyle bir koşuyu lider okur. Duruş algılayıcının eşiği 100 ms'dir ve izleyici yalnız döküm açıkken çalışır.
5. **Bir satırı, o satırın ölçtüğü yola dokunan son değişiklikten sonra koşan küme kapatır.** İstatistik göçü SQL'in her yazma ve
   derleme yolunu, birleştirilmiş arama `Hello`'yu değiştirdi. Bu yüzden: madde 4'ün beş koşusu önceki yapının koşularıdır, hiçbir
   satırı kapatmaz (chaos-1, -3, -4'ün yeni kuralla "geçti" çıkması da); **madde 3 yeniden kayda geçirilir** (ilk kümenin koşullarıyla).
   Madde 5 yeniden ölçülmez: sürücüleri yalnız okur (istatistik eşiği aşılmaz), oturum yolu yalnız önbellek kaçırmada değişti ve tek
   düğümde önce/sonra çifti fark göstermedi (geçmiş p99 2,41 → 2,10 ms; `/sync` p99 4,51 → 4,52 ms).
6. **M2'yi tutmayan açık gözlemler** (kayıtta durur; yeni kümede bir sınırı aşarlarsa bulgu olarak geri gelirler, yoksa M7'nin sunucu
   donanımı ölçümüne taşınır): sıcak kanalda ~0,8 sn süren 0,25–0,39 sn'lik gönderim sıçraması (nedeni bulunamadı); 16 yığınlı sunucu
   GC'sinin yaklaşık 30 sn'de bir 74–115 ms'lik duraklaması; dalgada oynatma ve `/sync`'in ana havuzu hâlâ büyütmesi (+3 ile +138
   bağlantı); varsayılan maskelerde 4,00 sn süren tek bir dalga (fazlası oynatmada). Önce/sonra çiftinde görülen ack p99 düşüşü
   (25,6 → 13 ms) gözlemdir, nedeni gösterilmedi; madde 3'ün yeni kümesi sayıyı söyler.
7. **İkinci adım:** düzeltilmiş yapıyla madde 3'ün yeni kümesi (en az üç geçerli koşu), sonra madde 4'ün provası ve yeni kümesi
   (aracın varsayılan maskeleri; bir önceki bloğun 5. kararı). Madde başına en çok altı kayıtlı deneme; üç geçerli koşuya ulaşılamazsa ya da bir ürün
   bulgusu çıkarsa küme durur ve lidere döner, koşular arasında ürün ayarlanmaz. Kayıt bir kez incelenir, bir kez düzeltilir.
   ("Bir ürün bulgusu çıkarsa küme durur" sözü üçüncü blok kararı 4 ile kaldırıldı.)

### İkinci adımın sonucu ve lider kararları (2026-11-30, üçüncü blok)

İkinci kümeler koştu, kayıt yazıldı, yazmayan bir okuyucu tarafından incelendi (dokuz bulgu), bir kez düzeltildi ve `main`'e
birleştirildi. Kayıt: `docs/m2-measurements.md`, "Madde 3: yük, tek düğüm, ikinci küme" ve "Madde 4: kaos, üç düğüm, ikinci küme";
raporlar `docs/m2-runs/item3/set2-*` ve `docs/m2-runs/item4/set2-*`.

- **Madde 4 (kaos), üç koşu, dokuz öldürme.** Sağlandı: yeniden bağlanma ≤ 5 sn (en kötü 4,41 sn), `/sync` ≤ 15 sn (en kötü
  10,73 sn), 10 sn kuralı (geç teslim 0), kayıp (264–266M beklenen teslimde eksik, uyuşmazlık, hayalet 0). Geri çevrilen `Hello` 0,
  503 alan kurtarma `/sync`'i 0, oturum araması zaman aşımı 0, `RATE_LIMITED` 0. **Sağlanmadı: pencere dışı canlılık**, chaos-2'de
  boşluk doldurma payı %0,0109 (sınır %0,01); provada %0,0123.
- **Madde 3 (yük), üç koşu.** Fan-out p99 en kötü 35,07 ms (sınır 150): sağlandı. **Send→ack p99 sağlanmadı**: load-1'de 35,87 ms
  (sınır 30); load-2 10,49 ms, load-3 23,70 ms. load-1'de canlı yol dışı ilk geliş %0,0451 (sınır %0,01).
- **İki aşımın nedeni aynı bulgudur (Bulgu 3: gönderim duraksaması).** Gönderim yolu 0,3–0,7 sn bekliyor (düğümün gönderim isteği
  en çok 696 ms; sohbet gönderimleri de etkileniyor); sıcak kanalda gönderimler sırasız bitiyor, `seq` boşluğu açılıyor, düğüm
  boşluğu SQL'den dolduruyor. Düğüm durmuyor (duruş algılayıcı 0, en uzun GC 102 ms) ve kayıp yok. Neden gösterilmedi: zaman uyumsuz
  istatistik güncellemesiyle örtüşme görüldü, ama en büyük boşluk doldurma kümeleri görünen güncellemelerle örtüşmüyor.
- **Yeni bulgu (Bulgu 4: rampada `/sync` 503).** chaos-3'ün rampasında 97 ilk `/sync` 503 aldı; 503'ler aynı milisaniyede 32'ye
  varan patlamalar hâlinde geldi. Neden bilinmiyor; uç noktası nedeni loglamıyor. Bu 97 istemci kayıp denetiminin dışında kaldı.
- İlk kümenin chaos-2'si yeni `RATE_LIMITED` kuralıyla beklendiği gibi **başarısız** çıktı.

Kararlar:

1. **Geçerlilik listesi nasıl okunur.** Ölçümün kendisine ait koşullar (ulaşılan hız, üretecin doygunluğu ya da duruşu, port
   tükenmesi, aracın kusuru) tutmuyorsa koşu **geçersizdir**. Ürünün davranışına ait koşullar (canlı yol dışı pay, kuyruk taşması,
   `ResyncRequired`) aşılmışsa koşu geçerlidir ve **başarısızdır**. Önce ölçüm koşulları yargılanır. Gerekçe: ürünün neden olduğu bir
   aşımı geçersiz sayıp koşuyu tekrarlamak kusuru tekrar sayısıyla gizler. Bu okuma §1.3 madde 3'ün sözünden sıkıdır; araç ve
   `docs/load-tools.md` zaten böyle yargılar ve aracın ayrımı kuraldır. Sonuç: load-1 geçerli ve başarısızdır; madde 3'ün ikinci
   kümesi 3 geçerli / 0 geçersizdir; send→ack ve ürün koşulları satırı **sağlanmadı**, öteki üç satır sağlandı.
2. **İlk `/sync`'i geri çevrilen istemci.** Sunucunun hata yanıtıyla biten ilk `/sync` ürünün başarısızlığıdır: kaos aracı bunu
   büyüklüğü olmayan bir sayım olarak yargılar (ikinci blok kararı 4) ve koşu başarısız olur; istemcinin kendi nedeniyle hiç
   karşılanmaması geçersizliktir. Kayıp ve 10 sn satırlarını yalnız denetimin bütün istemcileri kapsadığı koşular kapatır. chaos-3
   dosyalarından bu kuralla yeniden yargılanır (beklenen: başarısız); o iki satır ikinci kümede iki koşuyla **açıktır**. Dördüncü
   deneme yapılmaz: küme zaten bir satırda kaldı ve düzeltmeden sonra yeniden koşacak.
3. **Bulgu 2 dalga için kapalıdır; Bulgu 4 ayrı bir bulgudur ve M2'yi tutar.** Dokuz öldürme ve provada dalga kırılmadı. Rampadaki
   503'ün nedeni bulunur ve kaynağında düzeltilir. İlk adım: 503 dönen uç noktaları nedeni loglar (hız sınırlı; belirteç, bağlantı
   dizesi ve kişisel veri olmadan). Neden birleştirilmiş oturum aramasına ya da havuza çıkarsa ikinci blok kararı 2 yeniden açılır.
4. **Bir küme üç geçerli koşuya ya da altı denemeye kadar sürer; ürün bulgusu kümeyi durdurmaz.** Bulgunun ne sıklıkla görüldüğü de
   kanıttır. İkinci blok kararı 7'deki "bir ürün bulgusu çıkarsa küme durur" sözü ortak görevle çelişiyordu ve benim hatamdı;
   mühendisler görevi izledi, doğrusu oydu. Küme yalnız araç kusurunda ya da koşullar kurulamadığında durur ve lidere döner.
5. **Karar 6'nın (ikinci blok) öteki gözlemleri M2'yi tutmaz**, M7'ye taşınır: GC duraklamaları (en uzun 81–102 ms, sınırların
   altında); dalgada ana havuzun büyümesi (+4 … +170; Bulgu 4'ün nedeni havuza çıkarsa kapsamın içine girer); 2 çekirdekli düğümün
   aldığı dalgaların 4,1–4,4 sn sürmesi (sınırın altında; desteklenen en küçük düğüm boyu M7'de yazılır); dalgalarda 1 sn'yi bulan
   üye listesi yüklemeleri. Ack p99 düşüşü (25,6 → 13 ms) kararlı değildir (10,5 / 23,7 / 35,9 ms) ve gözlem olarak kapanır.
6. **Üçüncü adım (`m2-stab`):** (a) gönderim duraksamasının nedeni zamana yerleştirilmiş kanıtla gösterilir ve kaynağında
   düzeltilir; örtüşmeye dayanarak düzeltme yapılmaz; sıcak yol sayıları önce ve sonra yazılır. (b) Rampadaki 503'ün nedeni bulunur
   ve düzeltilir. (c) Kaos aracı karar 2'yi uygular; kayıt karar 1 ve 2'ye göre tek kararla yazılır. Tek inceleme, tek düzeltme.
   Ürünün varsayılanını, şemayı ya da protokolü değiştiren bir düzeltme önerisiyle birlikte lidere gelir; kararı lider verir.
7. **Dördüncü adım:** lider birleştirdikten sonra madde 3'ün ve madde 4'ün üçüncü kümeleri, ikinci kümelerin koşullarıyla; madde 4'ün
   düğüm ölçüleri de madde 3'teki gibi rapor dosyası olarak commit'lenir. Kayıt bir kez incelenir, bir kez düzeltilir.
8. **Kapanış kuralı.** Üçüncü kümelerde bütün satırlar sağlanırsa M2 kapanır. Kayıp ya da yeniden bağlanma süresi tutmazsa M2 açık
   kalır (K1). Yalnız gecikme ya da canlılık satırlarından biri yine tutmazsa lider beşinci bir adımı kendi başına açmaz: K1'e göre
   bu "istisna değil kusurdur" ve K1 sahibindir; sayılarla birlikte sahibe gidilir (adlandırılmış kusur olarak M7'ye taşıyıp
   kapatmak ya da sürdürmek).
9. **M3 beklemez.** M3'ün planını lider bu adım sürerken yazar. M3'ün kod dalgası, zamanlı koşuların makineyi istemediği anda
   başlar; M2'nin açık gecikme satırları M3'ün kapsamını değiştirmez (M0 kapanmadan M1'e başlanan düzenin aynısı; sahibe bildirilir).
10. **Laboratuvar** değişmedi: 500M veritabanı ve düğüm VM'inin oturum açma kaydı M2 kapanana kadar durur.

### Üçüncü adımın sonucu ve lider kararları (2026-11-30, dördüncü blok)

Üçüncü adım yazıldı, yazmayan bir okuyucu tarafından incelendi (sekiz bulgu), bir kez düzeltildi ve `main`'e birleştirildi
(birleştirme commit'i yerel etiket `m2-step3`). Kayıt: `docs/m2-measurements.md`, "Bulgu 3: gönderim duraksaması" ve "Bulgu 4:
rampada `/sync` 503".

- **Bulgu 3 (gönderim duraksaması): neden gösterildi ve kaldırıldı.** Gönderim partisi her gönderimde bir tablo değişkeni
  kuruyordu (`DECLARE @alloc TABLE` ve `OUTPUT … INTO`), yani saniyede ~700 kez tempdb'de bir nesne yaratıp siliyordu. SQL kısa
  bir an yavaşladığında (denetim noktası, istatistik güncellemesi) gönderimler tempdb'nin ayırma üstverisi mandalında sıraya
  giriyor, sıcak konuşmanın satır kilidini tutan gönderim de bu sırada bekliyor, kanalın öteki gönderenleri onun arkasına
  diziliyordu. Üç ölçüt de karşılandı: zamana yerleştirildi (izlenen koşuda 1,2 sn'lik bir aralıkta 474 ack ≥ 100 ms, sıcak satırda
  46'ya varan kilit bekleyeni, başta bekleyen tempdb sayfa mandalında); kışkırtıldı (sekiz kışkırtmanın altısında yavaş ack kümesi);
  kaldırıldı (aynı sekiz kışkırtmayla 0 yavaş ack). Düzeltme tek ifadedir: `seq` ve `members_rev` aynı `UPDATE` içinde değişkene
  alınır; sıra, kilit, geri alma ve yineleme davranışı değişmedi. Kışkırtmalı önce/sonra çifti (20 dk, madde 3 koşulları): ack
  p99 29,61 / 27,52 → 4,04 / 5,73 ms (fan-out / sohbet), en uzun ack 328,8 → 84,0 ms, canlı yol dışı ilk geliş 18.981 → 0,
  SQL işlemcisi %63 → %28. Neden üründedir, ortamda değil: tetikleyici her SQL Server'da olur.
- **Bulgu 4 (rampada `/sync` 503): yükseltici gösterildi ve kaldırıldı, ilk hata bulunamadı.** SqlClient havuzu başarısız bir
  fiziksel açılışın hatasını 5 sn tutup yeni bağlantı isteyen her isteğe veriyordu (`Pool Blocking Period=Auto`). Kışkırtmada tek
  bir reddedilen giriş 133–243 `/sync`'i düşürdü; `NeverBlock` ile 1. chaos-3'teki ilk başarısız açılış 30 rampada yeniden
  üretilemedi (29 geçerli rampada 0 hata) ve adı bilinmiyor; iki düğümün ilk hatası 11 ms arayla geldiği için sunucu tarafında
  ortak bir olay olduğu düşünülüyor.
- **Kalıcı ölçü aletleri:** olay 1091 (503, `UNAVAILABLE` ve oynatma okuması hatasının nedeni: aşama, tür, SQL hata numarası ve
  sınıfı), olay 1092 (150 ms'yi aşan gönderim: aşamaları ve SQL oturumunun beklediği şeyler; yanıt yolunun dışında okunur), iki
  histogram, üreteç raporunda yavaş ack listesi, her kaos koşusunda SQL'in bağlantı kaydı (`sql-connectivity.txt`).
- **Kaos aracı** üçüncü blok kararı 2'yi uygular; chaos-3 dosyalarından yeniden yargılandı ve **başarısız** çıktı (97 ilk `/sync`
  503; denetim 15.030 istemcinin 14.933'ünü kapsadı). Kayıp ve 10 sn satırları ikinci kümede iki koşuyla açıktır.
- Sözleşme akışı `resume_live_gate_after_bound` tek başına koşulduğunda `main`'de de düşüyordu: testin eşzamanlaması eksikti
  (bariyer, ayrı yürüyen oynatmanın duraklama noktasına varmasını beklemiyordu), ürün iki sonuçta da protokole uygundu. Koşucu
  düzeltildi (akış dosyası ve ürün değişmedi); 50 koşuda 50 geçti.

Kararlar:

1. **Bulgu 3 kapalıdır** (neden gösterildi, kaldırıldı); sayıyı kayıtlı koşullarda üçüncü küme söyler. Ölçü aletinin gönderim
   başına maliyeti (bir zaman damgası, iki histogram kaydı) ayrı ölçülmedi; üçüncü küme son hâliyle koşar ve bu yeterlidir.
   **Kural (bundan sonra):** mesaj başına koşan hiçbir partide (gönderim, düzenleme, tepki, silme, okundu imleci) tablo değişkeni,
   geçici tablo ya da `OUTPUT … INTO` kullanılmaz. Silme partisindeki tablo değişkeni M3'te `m3-message-data` ile kalkar (silme
   bugün kapalıdır; düzenleme ve tepki aynı `rev` ayırmasını mesaj hızında kullanacak). Üye ekleme partisindeki kalır (seyrek yol).
2. **`Pool Blocking Period=NeverBlock` host varsayılanıdır** (bağlantı dizesinde yazılıysa dokunulmaz). Bir açılış hatası yalnız
   kendi isteğini düşürür. Bilinen ve ölçülmemiş bedel: SQL gerçekten erişilemezken yeni bağlantı isteyen her istek hatayı hemen
   değil `Connect Timeout` içinde alır (mesh düğümünde 4 sn, tek düğümde 15 sn). SQL'in durduğu durumda düğümün davranışı
   (bekleyen istekler, `Hello`) M7'nin kesinti tatbikatlarında ölçülür; tek düğümün `Connect Timeout`'u o ölçümle birlikte
   karara bağlanır. İkinci blok kararı 2 (birleştirilmiş oturum araması) değişmedi.
3. **Başlayamayan istemci nedene göre yargılanır** (düzeltme turunun uyguladığı kural onaylandı). Sunucunun hata yanıtı (ilk
   `/sync`'in hata durumu; `UNAUTHENTICATED` dışındaki `Hello` hata çerçevesi) ve istemcinin 30 sn'si içinde yanıtlanmayan `Hello`
   ya da ilk `/sync` **başarısızlıktır**. Bağlanamama, taşıma hatası, yanıttan önce kapanan soket ve kimlik doğrulama
   **geçersizliktir**. Üretecin doygunluğu ya da duruşu her zaman önce yargılanır.
4. **`RATE_LIMITED` ürün koşuludur.** Öldürme ve yeniden yerleşme aralıklarının dışındaki `RATE_LIMITED` ve HTTP 429, iki araçta
   da geçerli koşuyu **başarısız** yapar (üçüncü blok kararı 1'in listesine eklenir; ikinci blok kararı 3'ün "aralık dışı
   geçersizdir" sözü kalkar, aralık içi sayım kuralı durur). Nedeni üretecin kusuru olarak gösterilirse koşuyu lider sonradan
   geçersiz sayar (araç kusuru geçersizlik nedenidir). Kaos aracı dördüncü adımın başında buna uydurulur. Kayıttaki hiçbir karar
   değişmez (aralık dışı `RATE_LIMITED` iki kümede de 0).
5. **Bulgu 4 açıktır ama dördüncü adımı bekletmez.** Yükseltici kalktı, ilk hata 29 rampada görülmedi. Üçüncü kümeler üçüncü blok
   kararı 2 ile yargılanır (geri çevrilen tek bir ilk `/sync` koşuyu başarısız yapar). Hiç görülmezse Bulgu 4 "yükseltici kaldırıldı,
   ilk hata yeniden üretilemedi" diye kapanır ve M7'nin izleme listesine geçer. Görülürse olay 1091 ve SQL'in bağlantı kaydı onu
   adlandırır; lider beşinci adımı kendi başına açmaz, adlandırılmış nedenle ve sayılarla sahibe gider (kapanış kuralının ikinci yolu).
6. **Dördüncü adım şimdi başlar** (üçüncü blok kararı 7): madde 3'ün ve madde 4'ün üçüncü kümeleri, ikinci kümelerin koşullarıyla,
   `m2-step3`'ün ürün koduyla. Her koşu için olay 1091 ve 1092 sayıları, yavaş ack sayısı ve SQL'in bağlantı kaydı kayda yazılır.
   Tek inceleme, tek düzeltme. Kayda geçen koşular sırasında makinede başka işimiz koşmaz.
7. **Kapanış kuralı durur** (üçüncü blok kararı 8), karar 5'teki eklemeyle.
8. **Öteki açık noktalar M2'yi tutmaz:** açılışında geçici olmayan bir SQL hatası alan `/sync` 500 döner (yapılandırma hatasıdır,
   doğrusu budur); 500 işleyicisi sağlayıcının mesajını loglar (servis hesabının ve sunucunun adı geçebilir; M7'nin log gözden
   geçirmesine); ısınmadaki 0,5 sn'lik tek mandal kuyruğunun sahibi bulunamadı (düzeltmeden sonra ısınmada yavaş ack yok).

### Dördüncü adımın sonucu ve M2'nin kapanışı (2026-11-30, beşinci blok)

Üçüncü kümeler `m2-step3`'ün ürün koduyla koştu, kayıt yazıldı, yazmayan bir okuyucu tarafından incelendi (sekiz bulgu), bir kez
düzeltildi ve `main`'e birleştirildi. Kayıt: `docs/m2-measurements.md`, "Madde 3: yük, tek düğüm, üçüncü küme", "Madde 4: kaos, üç
düğüm, üçüncü küme" ve sondaki satır başına tablo; raporlar `docs/m2-runs/item3/set3-*` ve `docs/m2-runs/item4/set3-*`.

- **Madde 3 (yük): üç deneme, üç geçerli koşu.** Fan-out p99 en kötü 7,28 ms (sınır 150); send→ack p99 en kötü 4,92 ms (fan-out) ve
  6,67 ms (sohbet) (sınır 30); canlı yol dışı ilk geliş 0, boşluk doldurma 0, `ResyncRequired` 0, kuyruk taşması 0, `RATE_LIMITED` 0,
  olay 1091 0. Kararlı pencerede 100 ms'yi aşan dört ack (tek koşuda, 102–116 ms) düğümün 84–88 ms'lik GC duraklamalarına denk
  gelir. İkinci kümeye göre tempdb sayfa mandalı beklemesi koşu başına ~1,3M'den ~4,5k'ya, SQL işlemcisi 0,65'ten 0,26 mantıksal
  işlemciye indi.
- **Madde 4 (kaos): üç deneme, üç geçerli koşu, dokuz öldürme.** Yeniden bağlanma en geç 4,15 sn (sınır 5; 2 çekirdekli düğümde),
  `/sync` en geç 10,86 sn (sınır 15), geç teslim 0, kayıp 0 (koşu başına ~266M beklenen teslim; denetim her koşuda 15.030 / 15.030
  istemci), pencere dışı boşluk doldurma payı en çok %0,0016 (sınır %0,01), yakalama ve HTTP 0. Geri çevrilen ya da yanıtsız `Hello`
  ve ilk `/sync` 0, olay 1091 0, SQL'in bağlantı kaydında hata yok, `RATE_LIMITED` 0.
- **Araç:** kaos aracı dördüncü blok kararı 4'ü uygular (`RateLimitRule`: aralık dışı ya da yerleştirilemeyen `RATE_LIMITED` ve HTTP
  429 koşuyu başarısız yapar); `sql-connectivity.txt` LocalDB'nin hata günlüğünü dosyasından okur.

Kararlar:

1. **M2 kapanmıştır.** §1.3'ün bütün satırları sağlandı: madde 1 ve 2 `main`'deki testlerle, madde 3 ve 4 üçüncü kümelerle, madde 5
   500M ölçümüyle (kayıtlı sapmalarıyla); kapanış kuralının ilk yolu (üçüncü blok kararı 8). Sayılar geliştirme makinesinindir;
   sunucu donanımındaki sayılar M7'nin adlandırılmış istisnasıdır (§1.3).
2. **Bulgu 4 kapanır: "yükseltici kaldırıldı, ilk hata yeniden üretilemedi"** (dördüncü blok kararı 5). Üç kayıtlı koşuda, iki
   provada ve dokuz dalgada geri çevrilen ilk `/sync` görülmedi. M7'nin izleme listesine geçer; yeniden görülürse olay 1091 ve SQL'in
   bağlantı kaydı adlandırır.
3. **`ResyncRequired` kaosta: bu kümede raporlanır, bundan sonra yargılanır.** İnceleme, üretecin saydığı konuşma kapsamlı
   resync'lerin (365 / 344 / 0) zamana yerleştirilmediğini buldu. §1.3 madde 4 pencere dışını teslim yoluyla yargılar (o satır
   ölçüldü ve sağlandı) ve aralık içindeki kapsamlı resync tasarlanmış kurtarma yoludur; üç koşunun kararı bu yüzden değişmez.
   Dosyalar sonradan bu soruyla okundu: yeniden bağlanırken doğan nedenler aralık dışında doğamaz (aralık dışında bağlanma 0); loga
   yazılan nedenler aralık dışında 0'dır; loga yazılmayan tek neden (bin `seq`'i aşan boşluk) için üst sınır koşu başına 20 ve 24
   istektir, resync'in hiç olmadığı koşudaki 26 istek bunların yolcu trafiği olduğunu düşündürür. Doğrudan gösterilemeyen budur ve
   kayıtta böyle yazılıdır. **Kural (sonraki kayıtlı kaos kümeleri):** öldürme ve yuvaya dönüş aralıklarının dışındaki her
   `ResyncRequired` geçerli koşuyu başarısız yapar. Gereken alet M3'tedir (`docs/m3-plan.md`, P14).
4. **SQL bağlantı kaydı en iyi çabadır** (`3d14d27`'nin kuralı onaylandı): yazılamaması koşuyu geçersiz yapmaz. Karar bu dosyayı
   okumaz; başarısız bir koşuyu geçersiz sayıp tekrarlatmak kusuru gizlerdi. Yazılamayan koşu kayıtta adıyla belirtilir.
5. **Önbellek koşulu.** Kümenin LocalDB veritabanı koşular arasında kapanıyor (büyük olasılıkla Express'in `AUTO_CLOSE`
   varsayılanı): her koşu boş plan önbelleğiyle başladı. Ölçüt satırları kararlı pencereden okunduğu için etkilenmez; rampa ve ilk
   saniye sayıları soğuk başlangıç sayılarıdır. Sonraki kümelerde küme aracı veritabanını `AUTO_CLOSE OFF` ile kurar (P14).
6. **M7'nin izleme listesine geçenler** (hiçbiri M2'yi tutmadı): Bulgu 4'ün ilk hatası; 2 çekirdekli düğümün aldığı dalgaların
   4,1–4,4 sn sürmesi (desteklenen en küçük düğüm boyu) ve provada o düğümde dalga içinde görülen beş kuyruk taşması; GC
   duraklamaları (en uzun 115 ms, ısınmada) ve kararlı pencerede onlara denk gelen 100 ms üstü ack'ler; koşu başına bir kez görülen,
   ifadesi bilinmeyen ~1 sn'lik `LCK_M_S` beklemesi; bir koşuda geri basınçla atılan tek mesh çerçevesi; dalgada havuzun büyümesi
   (+2 … +162); `NeverBlock`'un SQL gerçekten dururkenki bedeli; 500 işleyicisinin logladığı sağlayıcı mesajı; üretecin kaostaki
   zamanlayıcı gecikmesi (p99 6–10 ms; kaosta yargılanmaz).
7. **Laboratuvar temizlenir** (üçüncü blok kararı 10): 500M veritabanı ve düğüm VM'inin oturum açma kaydı silinir, temizlik
   betiğiyle doğrulanır, sahibe bildirilir.
8. **Yerel etiket `m2-step3`** kayıtlı kümelerin ürün kodunu gösterir; yerelde kalır, itilmez.

## 5. İncelemecinin bakacağı noktalar

Doğruluk:
- Eşzamanlı gönderimde `seq` boşluksuz ve monoton; tekrar gönderim özgün `id` ve `seq` ile ack alır ve yeniden yayınlanır; başka
  konuşmada aynı `clientMsgId` `CONFLICT` verir, `NOT_FOUND` değil.
- Resume ile canlı akışın değiştiği anda eksik ya da çift yok; oynatma kuyruğu taşırmıyor; üst sınırlar uygulanıyor.
- Sıralayıcı emin olmadığını atmıyor, sonsuza dek beklemiyor; tamponu sınırlı; SQL'den doldurma başarısız olursa ne olduğu tanımlı.
- Kuyruk taşması, yavaş istemci ve yavaş peer hub'ı ve göndereni bloklamıyor.
- Mesh'te çerçeve kaybı, kopma, süren bölünme, yeniden kurulma ve düğüm ölümünden sonra istemci durumu SQL'e yakınsıyor; `NodeBye`
  yakalama tetiklemiyor.
- İstemcide tek yazma yolu; depolama yazımı atomik; su işareti deliği atlamıyor; outbox kaydı ack uygulanmadan silinmiyor.

Güvenlik:
- Üye olmayan kullanıcı hiçbir yoldan mesaj alamaz, gönderemez, oynatamaz, geçmiş, değişiklik ya da `/sync` satırı göremez (WS, HTTP,
  `since` ve `since_rev`, boşluk doldurma, yakalama dahil); görünürlük sınırı her okumada uygulanır; yanıt konuşmanın varlığını sızdırmaz.
- Odak, typing ve presence yetkili; efemer teslimin sızıntı penceresi belgelenen süreyi aşmıyor; abonelik listeleri sınırlı.
- Hız ve boyut sınırları her girişte; tek bir gönderen büyük konuşmada alıcıların kuyruğunu dolduramıyor; grup sınırları uygulanıyor.
- Mesh ucu istemci portundan erişilemez; kimliği doğrulanmamış peer hiçbir çerçeve yayınlayamaz; sertifika ya da kanıt loglanmaz.
- Loglar ortak kurallara uyuyor (gövde, belirteç, kişisel veri, kullanıcı–konuşma çifti yok).
- Yük ve tohumlama araçları üretim yapılandırmasını zayıflatan bir anahtar eklemiyor; belirteç hiçbir yere yazılmıyor; tohumlama aracı
  gerçek veritabanını reddediyor.
- Depo herkese açık: ölçüm kaydı ve raporlarda host, etki alanı, VM, kullanıcı ya da adres adı yok.

## 6. Ölçüm kuralları

- **Ne ölçülür.** Fan-out: gönderenin amaçlanan gönderim anından (yükte taşınır) alıcıda çözümlemeye kadar, aynı host'un yüksek
  çözünürlüklü saatiyle; teslimler üzerinden p99 ve mesaj başına en yavaş alıcının p99'u ayrı raporlanır. Send→ack: amaçlanan gönderim
  anından ack'in alınmasına. HTTP: istemci tarafında, gövdenin son baytına kadar. Örnekler histogramda toplanır. Sunucudaki ölçü aletleri
  yalnız tanı içindir; koşu sonunda süreç içi bir dinleyiciyle rapora dökülür.
- **Koşullar.** Her sayı şunlarla kaydedilir: makine sınıfı (çekirdek, bellek, disk sınıfı; ad yok), düğüm, üreteç ve SQL için ayrı ve
  fiziksel çekirdeklere hizalı işlemci maskeleri (başlatılırken verilir), SQL sürümü ve bellek sınırı, veri boyutu ve dağılımı,
  `ws` ya da `wss`, güç planı, VM'lerin açık olup olmadığı, önbellek durumu, koşu süresi. En az üç koşu; en kötüsü raporlanır.
- **Üreteç.** Açık döngüdür. Doygunluk = zamanlayıcı gecikmesinin p99'u ve üreteç süreci başına işlemci; doymuşsa ya da port tükenmesi
  hatası varsa koşu geçersizdir.
- **Veri.** Konuşma etkinliği çarpık dağılımlı; kullanıcı başına üyelik sayısı yüzlerle 2 bin arasında; gövde uzunluğu dağılımlı.
  Toplu yüklenen indeks üretimdekinden yoğundur: tohumlama sayfa doluluğunu raporlar ve son günleri araya girmeli yazar.
- **Soğuk önbellek** = `CHECKPOINT` + temiz arabellek, her istek ayrı bir konuşmaya; istek başına fiziksel okuma raporlanır.
- **Şema** 500M tohumlamadan önce dondurulur; tohumlanan veritabanı yedeklenir.
- **CI**'da zamanlama iddiası yoktur.
- Bir ölçüm yapılamadıysa "yapılamadı" yazılır, nedeniyle; tahmin sayı olarak yazılmaz.

## 7. Maliyet tahmini

M1'in tahmini 4,1–7,5M ajan token'ıydı, gerçekleşen yaklaşık 9M oldu (iki kapanış turuyla). Aşağıdaki aralık aynı oranla büyütülmüştür.

| Paket | Token (aralık) | İnceleme |
|---|---|---|
| m2-contracts-protocol | 1,0–1,6M | 2 okuyucu: protokol tutarlılığı; güvenlik |
| m2-contracts-seams | 0,8–1,3M | 2 okuyucu: dikişlerin paketlere yetmesi; sahiplik çakışması |
| m2-schema-spike | 0,3–0,5M | 1 okuyucu: ölçümün iddiayı taşıması |
| m2-data | 1,0–1,6M | 2 okuyucu: sorgu planları ve kilitler; yetki |
| m2-chat | 0,8–1,3M | 2 okuyucu: iş kuralları; yetki |
| m2-hub-delivery | 1,0–1,6M | 2 okuyucu: eşzamanlılık; güvenlik |
| m2-hub-inbound | 1,0–1,6M | 2 okuyucu: eşzamanlılık; sınırlar ve kötüye kullanım |
| m2-hosting | 0,6–1,0M | 1 okuyucu (kurulum betikleri dahil) |
| m2-mesh | 1,3–2,1M | 2 okuyucu: hata senaryoları; düğüm kimlik doğrulaması |
| m2-client-core | 1,3–2,1M | 2 okuyucu: değişmezler; depolama atomikliği |
| m2-client-idb | 0,4–0,7M | 1 okuyucu |
| m2-loadtools | 1,0–1,6M | 2 okuyucu: ölçüm dürüstlüğü; gizli bilgi |
| m2-integration | 0,6–1,0M | 1 okuyucu |
| m2-e2e | 1,4–2,4M | 2 okuyucu: sayıların kayıtla uyuşması; iddiaların sınırı |
| Kapanış turu (M1'de gerekti) | 0,8–1,5M | 2 okuyucu |
| **Toplam (ajan)** | **~13–22M** | |
| Lider (plan, brifler, birleştirme) | ~0,6–1,0M | — |

Maliyeti belirleyenler: inceleme turu sayısı (paket başına en çok iki tur), 500M tohumlamanın tekrarı (şema dondurulmadan başlanmaz) ve
K5. Takvim: ajan süresiyle yaklaşık 5–7 gün; bunun en az bir günü tohumlama ve ölçüm koşularıdır.

## 8. Riskler (önem sırasıyla)

1. **Resume, yeniden bağlanma dalgası ve 256 çerçevelik çıkış kuyruğu.** İncelemenin en zayıf bulduğu nokta: akış denetimi olmayan bir
   oynatma olağan bir resume'u `ResyncRequired{full}`'a, bir düğüm ölümünü `/sync` fırtınasına çevirir. Önlem: T8, bütçe testi, madde
   3'ün "0 `ResyncRequired`" koşulu. Erken işaret: `resume` akışının ya da dalga testinin ara sıra kırılması.
2. **Sıcak konuşmada kilit.** Konuşma satırı kilidi yazma partisinin tamamı boyunca tutulur; T4 denetimi kilidin içine alır. Önlem:
   spike ve `m2-data` ölçümü, önce/sonra. Erken işaret: tek konuşmada 200 msg/s'de send→ack p99'un bütçeyi aşması. Ölçülmeyen: AG'nin
   eşzamanlı commit'i kilidin içine ağ gidiş-dönüşü ekler ve tavanı saniyede yüzlere indirebilir (M7).
3. **Büyük kanala dağıtım maliyeti.** 5k üye × 200 msg/s. Önlem: bir kez kodlama, üye listesi önbelleği, konuşma bütçesi, erken süreç içi
   ölçüm; gerekirse T6.
4. **Mesh hata semantiği.** Düğüm ölümü, süren bölünme ve yavaş peer kağıt üzerinde çözülü; açığı kaos koşusu gösterir. Önlem: süreç içi
   çok düğümlü test düzeneği dalga 1'de; kayıp ölçütü teslim yolunu sayar, yani kurtarma yolları bozuk bir canlı yolu gizleyemez.
5. **Ölçümün dürüstlüğü ve donanım.** Tek makinede üreteç, SQL ve sunucu aynı kutuyu paylaşır. Önlem: §6, K1'in kapı ayrımı, K2 istisnası.
6. **Anlamsız yeşil sözleşme paketi.** Önlem: akışlar dalga 0'da bir başvuru sunucusunda çalıştırılır; sunucu koşucusu SQL'li host'ta
   `m2-integration`'da geçer; fixture dosyalarını yalnız lider değiştirir.
7. **Dalga 0'ın darboğaz olması.** On bir paket onu bekler. Önlem: ikiye bölündü; protokol kısmı önce dondurulur.
8. **IndexedDB transaction tuzakları.** Önlem: toplu yazma sözleşmesi, uygunluk paketi, Dexie.
9. **Kapsam.** M2 planın en büyük taşı; on dört paket. Önlem: tur sınırı, K5'in açık kararı.
10. **Yeniden tohumlama.** Önlem: spike önce, 500M en sonda ve bir kez, yedekle.
11. **SQL Server 2022 ↔ 2025.** Önlem: uyumluluk düzeyi açıkça belirlenir; fark görülürse kaydedilir.
