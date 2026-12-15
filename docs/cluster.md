# Yankı kümesi: düğümler arası mesh (M2)

Bu belge `server/src/Yanki.Realtime/Cluster/**` altındaki uygulamayı anlatır. Normatif kurallar `docs/protocol.md`
"Mesh (M2)" bölümünde ve `api/proto/yanki/cluster/v1/mesh.proto`'dadır; burada onların nasıl uygulandığı, uygulamanın
bıraktığı boşluklarda verilen kararlar ve beklenen sınırlar yazılıdır. Doğruluk mesh'e dayanmaz: yayınlanan her olay
önce SQL'e yazılmıştır, kaybolan çerçeveyi sunucu tarafı yakalama (T3 i) ve istemci uzlaşması (T3 iii) onarır.

## Parçalar

| Parça | Görev |
|---|---|
| `MeshNode` | `IClusterBus` uygulaması: peer tablosu, bağlantı kurma ve kabul, numaralama, bağlantı olayları ve pencereler, presence. |
| `MeshLink` | Bir peer enkarnasyonuyla tek akış: sınırlı ve sıralı gönderim kuyruğu, tek yazıcı, `link_seq` denetimi, filigran. |
| `MeshPeer` | Bir peer düğümü hakkında bilinenler: kayıt satırı, enkarnasyon, gönderim sayacı, yakalama defteri, saat kayması. |
| `MeshHostedService` | `api` rolünde ve `Yanki:Cluster:Enabled` iken çalışır: üyelik döngüsü (SQL) ve bakım döngüsü (bellek içi). |
| `NodeRecordService` | Mesh'in yazmadığı her düğümde (mesh'siz tek düğüm; mesh'le `api` rolü olmayan düğüm) düğümün `cluster_nodes` satırını tutar. |
| `MeshPeerCertificatePolicy` | K4 kimlik kuralı, iki yön için tek sınıf: dinleyicinin TLS geri çağrısı, kabul edilen her akış ve aranan peer. |
| `MeshStreamService` | `yanki.cluster.v1.MeshService`; her akışı `MeshNode.AcceptAsync`'e verir. |
| `IMeshCertificateProvider` | Düğümün peer ararken sunduğu sertifika; host kaydeder (aşağıda "Kimlik"). |

## Üyelik (`cluster_nodes`)

- Her düğüm, rolü ve mesh'i ne olursa olsun, `NodeHeartbeatIntervalMs`'de (varsayılan 5 sn) kendi satırını yazar: mesh'li
  `api` düğümünde mesh'in üyelik döngüsü (satırın canlılığı orada düğümün yayına katılmasına bağlıdır: ayrılan düğümün
  satırı durur), öteki her düğümde (`Yanki:Cluster:Enabled` kapalı tek düğüm; mesh'le `search`, `worker` düğümü ve
  başka rollerle birlikte `push-relay`) `NodeRecordService`. Tek rolü `push-relay` olan düğüm (M5, DMZ'deki aktarıcı)
  SQL'e bağlanmaz ve satır yazmaz. Böylece admin panelinin düğüm listesi (`docs/admin-api.md`) mesh'siz kurulumda da her
  düğümü gösterir. `grpc_port` düğüm mesh dinleyicisini çalıştırıyorsa mesh portudur, yoksa `0` (dinleyen de arayan da
  yok: mesh yalnız `api` düğümlerini, arama istekleri yalnız `search` düğümlerini arar). Zarif duruşta satır silinir,
  öldürülen düğümünki canlılık penceresinden düşer. `last_seen_at` ve ilk kayıtta `started_at` **veritabanının saatiyle** (`SYSUTCDATETIME()`) yazılır. Canlılık sınırı da aynı ifadede veritabanı
  saatinden hesaplanır (`NodeAliveWindowMs`, varsayılan 15 sn). Böylece uygulama düğümleri arasındaki saat kayması canlı
  bir düğümü ölü ya da ölü bir düğümü canlı göstermez.
- Liste yalnız keşif içindir; adres kimlik değildir. Mesh listede `api` rolü olmayan düğümleri ve `grpc_port`'u `0` olan
  satırları (mesh dinleyicisi olmayan düğüm) atlar: onları aramaz, peer saymaz, yakalama da beklemez. Arama dizini ve
  `yanki doctor`'ın `mesh-peers` satırı da port 0'lı satırı atlar.
- SQL okuması başarısız olursa önceki liste korunur: okunamayan bir anda hiçbir peer "gitti" sayılmaz.
- Üyelik döngüsü bakım döngüsünden ayrıdır; yavaş bir SQL gidiş-dönüşü bağlantı heartbeat'lerini geciktirmez.
- Listeden düşen ve bağlantısı olmayan peer aranmaz; enkarnasyonu için `OnPeerGone` çağrılır (presence girdileri silinir).
  Enkarnasyonu bilinen peer tabloda canlı değil olarak kalır: aynı süreç geri gelirse (canlılık penceresinden uzun bir
  host kesintisi) bağlantısı `Established` (süreç başlangıcından) değil `Restored` (kopmanın sınırından) olarak kurulur ve
  anlık görüntü presence'ı geri getirir. Hiç bağlanılmamış peer unutulur.
  Bağlantısı açık olan peer, satırı ne derse desin canlı sayılır; bağlantı bitince yeniden değerlendirilir.

## Kimlik (K4)

- Kimlik yalnız taşıma katmanındandır: karşılıklı TLS. İki yön tek politikayı kullanır
  (`Yanki.Realtime.Cluster.MeshPeerCertificatePolicy`; kurallar `docs/configuration.md` "Karşılıklı TLS (K4)"): sertifika
  geçerlilik süresi içindedir; genişletilmiş anahtar kullanımı sunulduğu tarafı adlandırır (arayan için istemci, aranan için
  sunucu kimlik doğrulaması; EKU'su olmayan sertifika reddedilir); ve ya SHA-1 parmak izi `AllowedPeerThumbprints`'tedir ya da
  tam öznesi `AllowedPeerSubjects`'tedir. Parmak izi sabitlemesi yalnız güvenilmeyen kökü, eksik zinciri ve bilinmeyen ya da
  çevrimdışı iptal durumunu bağışlar; süre, kullanım amacı ve iptal edilmiş sertifika her zaman reddedilir. Özne eşleşmesi
  hiç hatası olmayan bir zincir ister (iptal denetimi dahil). Listeler yalnız yerel yapılandırmadan gelir.
- Kabul eden taraf, istemci sertifikasını hem dinleyicinin TLS geri çağrısında hem de akışın **ilk çerçevesini okumadan
  önce** aynı politikayla denetler; reddedilen akış `UNAUTHENTICATED` ile biter ve gönderdiği hiçbir şey okunmaz. Arayan
  taraf, aradığı peer'in sertifikasını TLS el sıkışmasında aynı politikayla denetler; ad uyuşmazlığı tek başına ret değildir
  (kimlik izin listesidir, adres değil).
- **Push aktarıcısının kimliği (M5, T15 c) mesh'in eşi değildir.** Asıl çit sertifikanın kullanımıdır: aktarıcının
  sertifikası yalnız sunucu kullanımı taşır (`docs/operations.md` §21.1) ve mesh'in her dinleyicisi arayandan istemci
  kullanımı istediği için onu `WrongUsage` ile reddeder. İkinci çit yalnız aktarıcıyı kendi yapılandırmasında adlandıran
  düğümdedir (pratikte push gönderen `api` düğümleri): o kimlik (`Yanki:Push:Relay:AllowedThumbprints` / `AllowedSubjects`)
  politikaya ret listesi olarak verilir ve izin listelerine bakılmadan reddedilir (`RelayIdentity`); iki listenin
  kesişmesini açılış da reddeder. Aktarıcıyı adlandırmayan düğümde (ör. yalnız `search` rolü) bu ikinci çit yoktur.
  Aktarıcı bağlantısı aynı anlamda ama kendi listeleriyle denetlenir (`PushRelayPeerPolicies`: aktarıcı iç düğümleri
  `AllowedClient*` ile, iç düğüm aktarıcıyı `AllowedThumbprints`/`AllowedSubjects` ile tanır); aktarıcı kapısı yalnız
  aktarıcının çağrısını, mesh kapısı aktarıcının çağrısını hiç sunmaz. Bağlantıyı her zaman iç düğüm kurar.
- Hiçbir çerçeve, `NodeHello` dahil, kimlik kanıtı değildir. Sertifika ve özne loglanmaz; ret bir Warning satırına kapalı
  kümeden bir nedenle ve sertifikanın parmak iziyle yazılır.
- Düğümün sertifikası host'tan gelir: dinleyicinin sunduğu sertifikayı çözen aynı çözümleme onu mesh'e
  `IMeshCertificateProvider` olarak verir; iki yön aynı sertifikayı sunar. Dinleyici istemci sertifikası ister ve TLS
  katmanında varsayılan zincir politikasını değil bu politikayı uygular; yoksa parmak iziyle sabitlenmiş kendinden imzalı
  sertifikalar bu denetime hiç ulaşmaz.

## El sıkışma

- Çift başına tek akış: düğüm kimliği sıralamada (ordinal) önde olan arar, öbürü kabul eder. Yanlış yönden gelen akış
  reddedilir.
- Arayan `NodeHello`'yu gönderir, kabul eden kendi `NodeHello`'suyla yanıtlar. Denetimler: `mesh_version` = 1,
  `cluster_id` eşit, düğüm kimliği boş değil, 128 karakteri aşmıyor ve kendisi değil, arayan için yanıtlayan düğüm
  aranan düğüm, rol `api` ya da `all`, sürümde ana sürüm eşit ve ara sürüm farkı en çok 1, enkarnasyon bir UUIDv7.
- Enkarnasyon, `MeshNode` kurulurken süreç başına tek monoton kaynaktan (`UuidV7.Shared`) alınır; süreç ondan sonra
  ürettiği her kimlikten öncedir.
- Bağlantı ancak iki `NodeHello` değişildikten sonra açılır. Kabul eden taraf kendi `NodeHello`'sunu kuyruğun ilk
  çerçevesi olarak, bağlantısını açtığı adımda koyar. Her `NodeHello` değişiminin ardından presence anlık görüntüsü numaralı
  ilk çerçevedir.
- **Kurulma anında yayınlanan olay** (iki yön). Bir düğüm bağlantısı kapalıyken peer için hiçbir şey kuyruğa koymaz; o
  sırada yayınladığını peer'in bağlantı olayının (`Established`/`Restored`) yakalaması getirir, bunun için yakalama okuması
  yayından sonra olmalıdır. Arayan taraf olayını, kabul edenin `NodeHello`'sunu okuduktan sonra yükseltir: kabul eden
  bağlantısını o `NodeHello`'yu kuyruğa koyduğu adımda açmıştır, öncesinde yayınladığı her şey commit edilmiştir, sonrası
  bağlantıdadır. Kabul eden taraf ise olayını arayanın bu bağlantıdaki **ilk çerçevesi** gelene kadar bekletir (bağlantı o
  çerçeveden önce biterse sonun olayından önce yükseltir): arayan kendi bağlantısını kabul edenin `NodeHello`'sunu okuduktan
  sonra açar ve ilk çerçevesini (presence anlık görüntüsü) ancak ondan sonra gönderir; öncesinde yayınladığı her şey
  commit edilmiştir, sonrası bağlantıdadır. Böylece hangi anda yayınlanmış olursa olsun her olay, sonraki bir trafiğe
  dayanmadan peer'in sıralayıcısına ulaşır: bağlantıdan, ya da bağlantı olayının yakalamasından.
- Alıcı, yeni bağlantıda beklenen `link_seq`'i peer'in `NodeHello.last_link_seq + 1`'i olarak alır. Bu yalnız o
  bağlantıdaki boşluğu görmek içindir; kayıp kararı ona dayanmaz (kopmadan sonraki yeniden kurulma her zaman yakalama
  tetikler).
- Düğüm bir alıcı (`IClusterReceiver`) abone olmadan bağlantı kurmaz ve kabul etmez: abone olmadan gelen çerçeve
  sessizce kaybolurdu.

## Bağlantı

- **Kuyruk.** Peer başına sınırlı (`PeerQueueCapacity`) ve sıralı tek kuyruk; tek yazıcı boşaltır. Kalıcı `Publish`,
  `NodePresence`, efemer `Publish`, `Heartbeat`, `HeartbeatAck` ve `NodeBye` hep bu yoldan gider; `Heartbeat` hiçbir
  çerçevenin önüne geçmez. Yazıcı kuyrukta çerçeve varken tampon ipucuyla yazar, kuyruk boşalınca boşaltır.
- **Numara.** `link_seq` peer kilidi altında, kuyruğa konma anında verilir; bağlantı kapalıyken hiçbir şey kuyruğa
  konmaz ve numaralanmaz. Sayaç aynı enkarnasyonun yeniden kurulan bağlantılarında sürer.
- **Doluluk.** Efemer çerçeve, kuyruğun dörtte üçü doluyken düşer (kalıcılara yer kalır). Kalıcı çerçeve sığmazsa
  bağlantı düşürülür; yayıncı hiçbir zaman beklemez. Düşen bağlantı iki tarafta da kontrolsüz kopmadır ve yakalama
  tetikler. Heartbeat ve yanıtı kuyruk tamamen doluyken atlanır (filigran yalnız ilerlemez).
- **Heartbeat.** `HeartbeatIntervalMs`'de bir, gönderenin kuyruğa koyma anındaki saatiyle ve o bağlantıda o ana kadar
  verdiği son `link_seq` ile (numara ile kuyruğa koyma aynı kilit altında tek adımdır). Alan, aldığı son `link_seq`'ten
  büyük bir değer görürse bunu boşluk sayar (aşağıda); böylece ardından hiçbir şey gelmeyen kayıp bir çerçeve de bir
  Heartbeat aralığında görülür. Aksi halde filigranı ilerletir ve hemen `HeartbeatAck` ile yanıtlar. Ack'ten gidiş-dönüş ve kayma ölçülür
  (`kayma = peer_ts − (ts + şimdi)/2`); ölçülen mutlak kayma `MaxClockSkewMs`'yi aşarsa, bu düğümün saatine dayanan
  sınırlarda pay ölçülen kayma kadar büyür ve geçiş hata olarak loglanır.
- **Zaman aşımı.** `LinkTimeoutMs` boyunca hiçbir çerçeve gelmeyen bağlantı kontrolsüz kopmuş sayılır (yarı açık akış,
  host kaybı).
- **Boşluk.** Numaralı çerçeve beklenenden farklıysa bağlantı `Gap` olayıyla biter: pencere, boşluğu açığa çıkaran
  çerçeveden önce alınanların filigranından hesaplanır; o çerçeve teslim edilmez (yakalama onu da kapsar). Ardından
  yeniden kurulan bağlantı `Restored` ile aynı sınırdan bir kez daha yakalar ve yeni bir presence anlık görüntüsü getirir
  (kaybolan presence deltası böyle onarılır). `Gap` ile biten bağlantı için ayrıca `LostUncontrolled` yükselmez.
- **Kontrolsüz son.** `NodeBye` olmadan biten, ya da `NodeBye`'dan sonra temiz bitmeyen her bağlantı.

## Bağlantı olayları ve yakalama pencereleri

Pencerenin üst sınırı yoktur; okuma sona kadar gider. "Pay" `CatchUpMarginMs`, "kayma" `MaxClockSkewMs`, "geçerli pay"
ölçülen kayma izin verileni aşınca büyütülmüş paydır.

| Olay | Ne zaman | Pencerenin alt sınırı |
|---|---|---|
| `Established` | Bir peer enkarnasyonuyla ilk bağlantı (bu düğüm yeni başlamışsa her peer için) | büyüğü(peer enkarnasyonundaki zaman − pay, bu sürecin başlangıcı − (geçerli pay + kayma)) |
| `LostUncontrolled` | Kontrolsüz kopma; yeni enkarnasyon eski bağlantıyı yerinden ettiğinde de | bağlantının filigranı − pay; filigran yoksa kuruluş anı − (geçerli pay + kayma) |
| `Gap` | `link_seq` boşluğu | aynı (boşluktan önceki filigran) |
| `Restored` | Kopmadan sonra aynı enkarnasyonla yeniden kurulma | kopan bağlantının sınırı |
| `Unreachable` | Peer `cluster_nodes`'ta canlı, bağlantı kapalı; `UnreachableCatchUpIntervalMs`'de bir | önceki koşunun üst sınırı − geçerli pay; hiç ulaşılamamışsa ilk görülme anı − geçerli pay |
| `ClosedGracefully` | `NodeBye`'dan sonra temiz biten bağlantı | yok (yakalama yok) |

Filigran: o bağlantıda sırası bozulmadan alınan son `Publish`'in `event_id` zamanı ile son `Heartbeat`'in `ts`'inin
büyüğü. Olay önce teslim edilir, filigran sonra ilerler; eşzamanlı hesaplanan bir sınır teslim edilmemiş bir olayı
asla kapsamış sayılmaz. Hiç ulaşılamamış bir peer için ilk periyodik koşu, bir bağlanma denemesi süresi
(`ConnectTimeoutMs`) dolmadan yapılmaz; küme açılırken her peer için gereksiz bir okuma böyle önlenir. Bilinmeyen
enkarnasyon için olaydaki `PeerIncarnation` boş dizgedir.

Bir koşunun üst sınırı koşunun okumaya **başladığı** andır (yakalama koşucusu bunu mesh'e bildirir; koşu başlayana kadar
olayın yükseldiği an geçerlidir). Sayfalar okunurken commit olup bir sayfa sınırının arkasında kalan satır ek bir okuma
olmadan yine gelir: yayını commit'inden sonradır, ya bağlantıdan, ya `Restored` koşusundan (kopan bağlantının sınırından),
ya da sonraki periyodik koşudan (önceki başlangıç eksi pay; satırın kimlik zamanı bunun üstündedir).

Bir düğümün saatinin bir kimliği üretmesiyle onu yayınlaması arasında ileri adım atması payla karşılanır; bu, adımla
yazım süresinin (kilit ve havuz beklemeleri dahil yazım işlemi) toplamı payın (`CatchUpMarginMs`) altında kaldıkça
geçerlidir, daha büyük bir adım o olayı pencerenin dışında bırakabilir.

Pencerenin genişliği kesintinin süresiyle büyümez: periyodik koşuların her biri yalnız son aralık artı payı okur.
`Restored`, protokolün istediği gibi kopan bağlantının sınırından okur; uzun bir bölünmeden sonra bu tek okuma bölünme
süresini kapsar. Yerel sıralayıcı kendi teslim ettiğini ikinci kez teslim etmediği için istemciye giden yinelenen
çerçeve sayısı bununla büyümez; maliyet SQL okumasıdır.

## Presence

- Bağlantı kurulunca her iki taraf da yerel listelerini (`GetLocalPresence`: çevrimiçi kişiler ve M5'ten beri bağlı oturumlar,
  aynı kilit altında birlikte okunur) numaralı bir anlık görüntü olarak gönderir. Alıcı kendi kilidini tutarken yayın
  yapabildiği için liste mesh kilitlerinin dışında, bağlantı açıldıktan sonra okunur; bu arada bağlantıya bir delta
  kuyruklanmışsa liste yeniden okunur, böylece görüntü daha yeni bir geçişi geride bırakmaz (görüntüden önce kuyruklanan
  deltalar taşıdığı listeden eskidir). Okuma en çok 9 kez denenir. Hiçbiri deltasız geçmezse (bağlantı bir yeniden bağlanma
  dalgasının ortasında kuruluyorsa) bağlantının ilk görüntüsü okunduğu gibi gönderilir, çünkü görüntüsü olmayan bağlantının
  deltaları atılır. Bu görüntü, deltası kendisinden önce kuyruğa girmiş bir geçişi örtebilir: alıcı deltayı uygular, sonra
  daha eski liste onun yerini alır. Bunu yalnız o oturumun (ya da kişinin) o düğümdeki bir sonraki geçişi düzeltirdi, gitmiş
  bir cihazın böyle bir geçişi olmaz. Bu yüzden bağlantı işaretlenir ve bakım döngüsü (`Maintain`) bir saniye sonra görüntüyü
  yeniden okur; deltasız geçen bir okuma kuyruğa girene dek bu her saniye tekrarlanır. Görüntü listeleri bütünüyle
  değiştirdiği için sonraki görüntü her zaman güvenlidir; deltasız geçmeyen yeniden deneme hiçbir şey göndermez. Sonraki
  geçişler `PublishPresence` ile numaralı delta olarak gider.
- **Oturumlar (M5, `docs/m5-plan.md` P22).** Push kuralı tek bir `api` düğümünde koşar ve "bu oturum herhangi bir düğüme bağlı
  mı" diye sorar (`IPresenceDirectory.IsSessionConnected`). Bunun için `NodePresence` oturum kimliklerini de taşır (ham 16 bayt,
  ağ sırası). Yerelde bir oturum, bağlantılarından biri canlı hedef olduğu andan (`ActivateLive`, `Welcome`'dan hemen sonra)
  son bağlantısı kapanana dek bağlıdır; aynı oturumun aynı düğümdeki ikinci bağlantısı yeni bir şey yayınlamaz. Bir bağlantı
  hem kişinin hem oturumun o düğümdeki ilk (ya da son) bağlantısıysa ikisi tek deltadadır; kişisi zaten çevrimiçi olan
  ikinci bir cihaz yalnız oturumunu taşıyan bir delta gönderir (M5'ten önce hiçbir şey göndermezdi). Alıcı oturumları kişilerle
  aynı biçimde, gönderen enkarnasyon başına tutar: anlık görüntü yerini alır, delta ekler ya da çıkarır, `OnPeerGone` siler,
  boşluktan ya da kopmadan sonra yeni bağlantının anlık görüntüsü onarır. İki düğüme bağlı oturum, ikisinden de kopana dek
  bağlıdır. Oturum alanlarını yazmayan eski sürüm peer'in oturumları "bağlı değil" sayılır. Oturumlar istemciye gitmez.
- **Kilitler.** Kişiler ve abonelikler tek kilit altındadır (abonelere bildirim kuyruklama dahil); oturumların ayrı kilidi
  vardır: yerel bir geçişte birinci kilidin içinde alınır (kişinin ve oturumun geçişi tek deltaya böyle girer), peer'in
  oturumları ve kuralın sorusu için tek başına alınır, yani kural ve peer deltaları abone bildirimlerini beklemez. Peer'in anlık
  görüntüsündeki küme kilit dışında kurulur, kilit altında yalnız yerine konur.
- **Anlık görüntüsü olmayan enkarnasyonun deltası atılır** (kişiler ve oturumlar). Her bağlantının durum bilgisi anlık
  görüntüyle başlar ve ondan önce kuyruğa giren delta onun listesinden eskidir; böylece bitmiş bir bağlantının geç kalan deltası,
  `OnPeerGone`'dan sonra o enkarnasyonu geri getiremez. Anlık görüntü ise girdiyi yeniden kurar: bağlantı okuyucusunu
  beklemeden biter, bu yüzden biten bağlantının teslim edilmekte olan görüntüsü `OnPeerGone`'dan sonra gelebilir. Mesh her
  görüntüyü teslim ettikten sonra o enkarnasyonun yerini yenisinin alıp almadığına ya da gitmiş sayılıp sayılmadığına bakar;
  öyleyse `OnPeerGone`'u bir kez daha çağırır (bayrak ilk çağrıdan önce konduğu için ikisinden biri en sona kalır).
- **Bedeli.** Oturum başına bellek: yerelde bir sözlük girdisi, her peer enkarnasyonunda bir küme girdisi (kimlik 16 bayt,
  .NET yapısıyla girdi başına 30–40 bayt dolayı; 50.000 bağlı oturumda düğüm başına birkaç MB). Kuralın sorusu yerel sözlükte ve
  her peer'in kümesinde birer aramadır. Kablo: oturum kimliği çerçevede 18 bayttır (16 bayt artı alan başlığı); kişinin de
  geçişi olan bir delta 43 yerine 61 bayttır (gRPC çerçevesi hariç). Kişi başına tek cihazda çerçeve sayısı değişmez; kişinin
  aynı düğümdeki her ek cihazı bağlanırken ve koparken birer yalnız-oturum deltası ekler, yani kişi başına iki cihazla bir
  dalga, M5'ten öncekinin iki katına kadar çerçeve gönderir (50.000 oturumlu bir düğümde dalga başına 100.000 çerçeveye kadar,
  6 MB dolayı), peer kuyruğunun sınırı ise 16.384 çerçevedir (`PeerQueueCapacity`; dolan kuyruk bağlantıyı bitirir, yeni
  bağlantının görüntüsü onarır). 10.000 oturumlu bir düğümün anlık görüntüsü oturumlar için 180 kB büyür (kişiler 380 kB); en
  büyük mesh iletisi 16 MiB'dir. İki düğümlü yeniden bağlanma fırtınası ölçümü (6.000 bağlantı, kişi başına tek oturum, iki
  saniyeye yayılan yeniden bağlanma) `m5-push-presence`'ın raporundadır; kişi başına birden çok cihazla dalga ve peer
  kuyruğunun en yüksek doluluğu ölçülmedi.
- `OnPeerGone(enkarnasyon)`: peer `NodeBye` deyip temiz kapandığında, yeni enkarnasyonu eskisinin yerini aldığında, ya da
  bağlantısı yokken `cluster_nodes`'tan düştüğünde (ölen düğüm, `NodeAliveWindowMs` + bir yenileme aralığı içinde).
  Yalnız bölünme (peer canlı ama erişilemiyor) presence'ı silmez; yeniden kurulmadaki anlık görüntü düzeltir. Bu yüzden
  `NodeBye` demeden ölen düğümün oturumları o süre (varsayılanla 20 sn kadar) bağlı sayılır ve onlara push gitmez.

## Kontrollü ayrılma

- Drain başlayınca (`IDrainCoordinator.DrainToken`) her bağlantının kuyruğuna `NodeBye` konur. Bağlantılar bundan sonra
  da olay taşır: drain sırasında hâlâ bağlı istemcilerin gönderdikleri peer'lere canlı ulaşır. Bu andan sonra yeni
  bağlantı kabul edilmez.
- Drain bitince (`MeshLeaveHostedService`'in `StoppingAsync`'i; modüller host'un drain servisinden önce kaydedildiği
  için host bunu drain'in `StoppingAsync`'inden sonra ve web sunucusu durmadan önce çağırır, çünkü mesh akışları da
  birer istektir) her bağlantı yeni çerçeve almayı bırakır, yazıcı kuyruğu boşaltır ve kendi yönünü temiz kapatır;
  arayan taraf, çağrıyı bırakmadan önce peer'in de kendi yönünü kapatmasını bekler (aksi halde çağrının bırakılması
  akışı sıfırlar ve peer kontrolsüz kopma görür). En çok `min(ConnectTimeoutMs, 5 sn)` içinde boşalamayan bağlantı
  sıfırlanır; o peer yakalar. `ApplicationStopping` bunun yeri değildir: servis durdurma ve Ctrl+C'de drain'den önce
  tetiklenir. Yalnız `IDrainCoordinator` kayıtlı değilse `NodeBye` ve kapanış `ApplicationStopping`'de olur.
- Ayrılan düğüm `cluster_nodes` kalp atışını keser; satırı silinemediyse bile yerinde durur.
- Peer, `NodeBye`'dan sonra **temiz** biten akışı kontrollü sayar ve yakalama yapmaz; `NodeBye`'dan sonra sıfırlanan
  akış kontrolsüzdür (sonrasında gönderilen çerçeveler kaybolmuş olabilir). Bağlantının nasıl bittiğine **okuyan taraf**
  karar verir: ayrılan peer çağrıyı bitirdiği an yoldaki bir yazım başarısız olabilir; bu tek başına sıfırlama sayılmaz.
  Yazımı başarısız olan bağlantı yeni çerçeve almaz; okuyan taraf 1 sn içinde temiz sonu okursa son kontrollüdür,
  okumazsa bağlantı kontrolsüz (`Transport`) biter.
- Ayrılan düğüm, ayrılıştan sonra host'un durmasını **yarım saniye** (`MeshNode.LeaveGraceMs`) bekletir, böylece web
  sunucusu (mesh dinleyicisi) bu süre açık kalır: onu arayan peer'ler kendilerine gönderilen `NodeBye`'ı ve temiz sonu
  okur. Bekleme web sunucusunu, `StoppingAsync`'te olduğu için tutar: host her servisin `StoppingAsync`'ini, web
  sunucusununki dahil hiçbir `StopAsync`'i çağırmadan önce bitirir; `StopAsync`'lerin sırası bunu değiştirmez, bekleme
  `StopAsync`'e taşınırsa web sunucusunun duruşuyla yarışır. Web sunucusu bağlantıyı kapattığında henüz okunmamış son okunamaz; o bağlantı da kontrolsüz biter ve peer bir
  yakalama yapar (hiçbir şey kaybolmaz). Bekleme pencereyi daraltır, kapatmaz: okuyucusu ayrılıştan yarım saniyeden çok
  geride kalan peer yine yakalar (pencereyi tümden kapatacak yarım kapatma tel davranışını değiştirir; M7'nin izleme
  listesindedir). Bekleme yalnız ayrılış kabul ettiği (karşı tarafın aradığı) bir bağlantıyı temiz kapattıysa olur:
  bağlantısı olmayan ya da yalnız kendi aradığı bağlantıları olan düğüm beklemez (arayan taraf zaten peer'in kendi
  yönünü kapatmasını bekler). Süreç başına bir kezdir, drain'in süresine eklenir ama onu tekrarlamaz (drain kendi
  `StoppingAsync`'inde biter, bekleme ondan sonradır), host'un zorunlu durdurması (`ShutdownTimeout` dolması) onu hemen
  bitirir ve öldürülen düğümde yoktur. Bir düğümün kontrollü durması böylece drain + ayrılış + en çok 0,5 sn sürer;
  `ShutdownTimeout`'un (`DrainSeconds` + 15 sn) içinde kalır.
- Hizmet dururken satır `cluster_nodes`'tan silinir; silme başarısız olursa satır canlılık penceresinden düşer. Peer,
  `NodeBye` diyen düğümü yeni bir süreç gelene dek periyodik yakalamaya almaz: satırın `started_at`'i değişince ya da
  ayrılmadan sonraki ilk yenilemede görülen `last_seen_at` ilerleyince (aynı düğüm kimliğiyle yeniden başlayan süreç,
  eskisinin silemediği satırı yeniler) yeni süreç sayılır.
- Akışlar kapandıktan sonra yayınlanan olay peer'lere canlı ulaşmaz ve yakalama da tetiklemez; istemci uzlaşmasıyla
  (T3 iii) gelir. Drain'den sonra bu pencerede yayın olmaması beklenir.

## Beklenen sınırlar

- **Süreç ölümü.** İşletim sistemi soketleri kapatır; peer'ler hemen `LostUncontrolled` görür ve ölen düğümün son
  commit ettiği mesajları filigrandan geriye pay kadar okuyarak yakalar. Ölen düğüm `NodeAliveWindowMs` dolana kadar
  canlı göründüğünden bu sürede periyodik koşular da çalışır; sonra `OnPeerGone` gelir. Ölen düğümün yayınlayamadığı
  `rev` değişiklikleri ve mesaj dışı olaylar yalnız istemci uzlaşmasıyla gelir (`docs/protocol.md`).
- **Host kaybı.** Soketler kapanmaz; bağlantı `LinkTimeoutMs` (varsayılan 6 sn) sonra kontrolsüz kopmuş sayılır. Bu
  sürede kaybolanları yine filigrana dayanan pencere kapsar; gecikme bu zaman aşımıyla sınırlıdır (M7'nin istisnası).
- **Bölünme.** İki düğüm de SQL'e yazmaya devam eder ama birbirine ulaşamaz. Her iki taraf `Unreachable` koşularıyla
  diğerinin yazdıklarını en geç bir aralık artı SQL okuma süresi içinde alır; bölünme bitince `Restored` bir kez daha
  okur. SQL'e ulaşamayan düğüm zaten gönderim kabul edemez (yazma SQL'dedir).
- **Saat kayması.** `event_id`'ye, `Heartbeat.ts`'e ve enkarnasyona dayanan sınırlar iki düğüm arasındaki kaymadan
  etkilenmez; bu düğümün saatine dayananlar (kuruluş anı, süreç başlangıcı, periyodik koşu) ölçülen kayma izin verileni
  aşınca büyütülür. Ölçümün hatası gidiş-dönüşün yarısıyla sınırlıdır.
- **Yavaş peer.** Kuyruğu dolan peer'in bağlantısı düşürülür ve peer yakalar; yayıncı beklemez. Peer yavaş kaldıkça bu
  tekrarlayabilir; her seferinde bir SQL okumasıdır.

## Doğrulama

`server/tests/Yanki.IntegrationTests/Cluster/MeshFailureTests.cs`: tek test sürecinde iki ya da üç düğüm, gerçek Kestrel
dinleyicisi ve karşılıklı TLS (parmak iziyle sabitlenmiş, test anında üretilen sertifikalar), sınıfın LocalDB
veritabanındaki gerçek `cluster_nodes`. Düğümlerin "commit ettikleri" ortak bir doğruluk günlüğüne yazılır; her
düğümün alıcısı canlı gelenleri kaydeder ve pencereli her bağlantı olayında günlüğü `ReadRecentAsync` gibi, olabilecek en
erken anda okur (en katı durum). Senaryolar: bağlantı kopması ve yeniden kurulma, `link_seq` boşluğu (tek çerçeve kaybı),
süren bölünme (üç düğüm), yavaş peer, `NodeBye` ile ayrılma ↔ süreç ölümü (presence dahil), yeni enkarnasyon ve izin
listesinde olmayan peer. `MeshSessionPresenceTests` (M5) aynı düzenekte her düğümün gerçek presence dizinini kullanır: başka
düğümdeki oturumun son bağlantısına dek bağlı sayılması ve düğümler arası taşınması, kaybolan delta ve kopan bağlantıdan sonra
anlık görüntünün onarması, ölen düğüm ve oturum taşımayan peer, iki düğüme yayılan yeniden bağlanma dalgasından sonra
üçüncüde oturum kalmaması. Her birinde her düğüm öbürlerinin yazdığı her mesajı almıştır; pencerelerin alt sınırları
filigrana ya da önceki koşuya bağlıdır ve kesinti süresiyle büyümez.

Gerçek bileşenlerle (`server/tests/Yanki.IntegrationTests/Integration/`): `MultiNodeSeamTests` üç üretim kompozisyon
kökünü (her modül gerçek, ortak LocalDB) mesh ile bağlar: bir mesaj düğümler arasında canlı geçer, üçüncü bir düğümde
çıkarılan üye başka bir düğümde hiçbir şey almaz, üç düğüme dağılmış 100 eşzamanlı gönderen boşluksuz bir `seq` bırakır ve
her düğüm onu sırayla teslim eder; aranan peer'i sabitlemeyen arayan bağlantıyı reddeder (mesaj yalnız ulaşılamayan peer
yakalamasıyla gelir). `TwoProcessSmokeTests` iki gerçek `yanki.exe` sürecini PFX dosyalarıyla (sertifika deposu yok)
bağlar, birini öldürür; hayatta kalan hizmet vermeyi sürdürür ve ölenin istemcisi `since` ile ona bağlanıp kaçırdığını
oynatmayla alır.

Ölçüm (`MeshPublishMeasurement`, yalnız `YANKI_MESH_MEASURE=1` ile koşar): iki bağlı peer'e `Publish`'in çağıran
iş parçacığındaki maliyeti ve geri döngü üzerinden karşılıklı TLS ile peer alıcısına kadar geçen süre.
