# Sohbet iş kuralları ve HTTP API (M2)

Bu belge Yankı'nın sohbet modülünün **uygulamasını** anlatır: kurallar nerede yaşar, hangi denetim hangi sırayla yapılır, bütçeler
nasıl tutulur. Davranışın normatif kaynağı `docs/protocol.md`'dir ("Gönderim", "Silme", "Okundu", "HTTP API (M2)", "Hata
eşlemesi", "Üye olmayana yanıt", "Görünürlük (K7)"); bu belge onunla çelişirse protokol kazanır.

## Kod yerleşimi

| Parça | Yer | Not |
|---|---|---|
| WebSocket kullanım durumları (gönder, sil, okundu) | `server/src/Yanki.Core/Chat/ChatCommands.cs` | `IChatCommands`'ı uygular; hub-inbound çağırır |
| Konuşma kullanım durumları (DM, grup, üye ekle/çıkar) | `server/src/Yanki.Core/Chat/ConversationCommands.cs` | HTTP katmanı yalnız ayrıştırır ve sonucu eşler |
| Bütçeler | `server/src/Yanki.Core/Chat/ChatBudgets.cs`, `TokenBucketSet.cs` | Hepsi düğüm başına, bellekte |
| Konuşma kapsamlı yetki | `server/src/Yanki.Identity/Authorization/Authz.cs` | `IAuthz`'ın `ConversationAction` aşırı yüklemesi |
| HTTP gövdeleri | `server/src/Yanki.Server/Endpoints/Chat/ChatEndpoints.cs`, `ChatHttp.cs`, `ChatProblems.cs` | İmzalar ve metadata dondurulmuştur |

Kayıtlar fabrika ile yapılır (`AddYankiChat`, `AddYankiChatEndpoints`): veri katmanı ve hub dikişleri başka modüllerdendir, onlar
olmadan da host açılır (Development'taki `ValidateOnBuild` fabrikanın içini görmez) ve yalnız sohbet isteği geldiğinde çözümleme
hatası verir.

## Olaylar

Her kullanım durumu commit'ten sonra alan olayını `IChatEventSink`'e verir (`MessageAppended`, `MessageChanged`,
`ReadAdvanced`, `MembershipChanged`, `ConversationCreated`). Yayın `CancellationToken.None` ile yapılır: commit'ten sonra iptal edilen
bir istek de yazdığını duyurur. Üye kümesini değiştiren her işlem ayrıca düğümün üye önbelleğine yeni sürümü bildirir
(`IConversationMembership.Invalidate`); böylece bu düğümdeki odak ve resume yetkisi, teslim tarafının ipucunu işlemesini beklemeden
değişikliği görür. Hiçbir satır mesaj gövdesi, başlık ya da (kullanıcı, konuşma) çifti loglamaz; modül bugün hiç log yazmaz.

## Konuşma başına gönderim bütçesi (T7)

Üye sayısı `LargeConversationMembers`'tan (100) az olan konuşmanın bütçesi yoktur. Büyük konuşmada bütçe
`LargeConversationDeliveriesPerSecond / üye sayısı` mesaj/sn'dir, anlık hak bir saniyelik miktar (en az 1). Üye sayısı düğümün üye
önbelleğinden **yükleme yapmadan** okunur (`IConversationMembership.TryGetCached`): önbellekte canlı bir girdi yoksa o istekte bütçe
atlanır, gönderim ve silme yazmadan önce üye listesi için SQL'e hiç gitmez (girdiyi ilk olayın dağıtımı yükler). Üyelik kararı her
zaman yazma partisinindir. Sıra (`IChatMessageWriter` kuralı):

1. Bütçe varsa önce bir jeton alınır, sonra yazılır. Yazma `NotMember`, `Conflict` ya da göndereni artık üye olmayan bir `Duplicate`
   dönerse jeton geri verilir.
2. Jeton yoksa hiçbir şey yazılmaz; istek sınıflandırılır (`ClassifyAppendAsync`, silmede `IsMemberAsync`): üye olmayan `NOT_FOUND`,
   başka konuşmadaki `clientMsgId` `CONFLICT`, eski üyenin tekrarı `Ack` alır; üyenin yeni gönderimi, tekrarın yeniden yayını ve
   silmesi `RATE_LIMITED` alır.

Böylece üye olmayan hiçbir zaman `RATE_LIMITED` görmez ve `seq` harcamaz.

## Kullanıcı başına HTTP kovaları (K9)

Oluşturma kovası (`ConversationCreatesPerMinute`) yalnız yeni bir DM ya da grubu (`201`) kapsar: var olan DM ve aynı `requestId`'nin
grubu kovaya hiç dokunmaz; oluşturma yarışında yazma "zaten var" derse alınan jeton geri verilir. Ekleme kovası
(`MemberAddsPerMinute`) üyelik, tür ve gövde denetimini geçen her ekleme isteğinden düşer (sonucu ne olursa olsun); yazma
çağıranın bu arada çıkarıldığını ("üye değil" ya da "grup değil") bildirirse jeton geri verilir. 429 yanıtı
`retryAfterMs` (ms, yukarı yuvarlanmış) ve `Retry-After` (sn, yukarı yuvarlanmış, en az 1) taşır.

## Uçların denetim sırası

Protokoldeki sıra aynen uygulanır; burada yalnız uygulamanın seçimleri yazılıdır.

- **Okuma uçları** (`/sync`, geçmiş, değişiklikler, üye listesi) veri katmanının tek ifadesine gider; üyelik ve görünürlük o ifadede
  uygulanır, önünde önbellekli bir yetki denetimi yoktur (yalnız yanlış yanıt vermenin bir yolunu eklerdi). Sorgu parametreleri
  konuşmaya bakılmadan önce denetlenir, böylece biçimce bozuk bir sorgu var olan, var olmayan ve üyesi olunmayan konuşmada aynı
  `400`'ü alır. Yoldaki bozuk kimlik veri katmanına gitmeden `404` alır.
- **Üye ekleme**: önce üye listesi ve tür, önbelleksiz okunur (`ReadMembersAsync`); başka düğümde az önce eklenmiş bir üye eski bir
  önbellek yüzünden reddedilmez. Bozuk gövde ancak üyelik ve tür geçtikten sonra `400` olur; üye olmayan gövdesi ne olursa olsun
  `404` alır, türü ya da üye sayısını öğrenemez.
- **Üye çıkarma**: bütün denetimler yazmanın tek transaction'ındadır; yoldaki bozuk `{userId}` kimsenin taşımadığı
  `Guid.Empty` olarak geçer ve "hedef üye değil" (`200`, değişiklik yok) yoluna düşer.
- **Grup oluşturma**: `title` yoksa ya da `null`'sa başlıksızdır; boş dizge ve dizge olmayan değer `400`'dür. Uzunluk Unicode kod noktası
  sayılır (eşleşmemiş vekil bir sayılır). Grup üst sınırı yinelenenler ve oluşturan çıkarıldıktan sonra `1 + liste uzunluğu`'na
  uygulanır, hiçbir kullanıcı aranmadan.

Gövde ayrıştırma: gövde en çok 1 MiB okunur; daha büyük gövde `413 limit_exceeded`'dır (üye eklemede üyelik ve tür denetiminden
sonra), boş, JSON olmayan ya da nesne olmayan gövde bozuktur (`400`). Alan adları büyük/küçük
harf duyarlıdır (lowerCamelCase); bilinmeyen alanlar yok sayılır. Kimlikler yalnız kanonik `8-4-4-4-12` biçiminde, büyük/küçük harf
duyarsız okunur; sıfır UUID geçersizdir (WS ile aynı). Sayaçlar ve `limit` işaretsiz, boşluksuz onluk tamsayıdır.

## Hata gövdeleri

Her kod için tek bir başlık vardır, böylece aynı kodun gövdesi bayt bayt aynıdır: `Bad Request`, `Unauthorized`, `Forbidden`,
`Not Found`, `Limit Exceeded`, `Too Many Requests`, `Service Unavailable`. `DataUnavailableException` `503 unavailable`'dır; başka
her istisna host'un istisna işleyicisine gider (`500 internal`).

## Konuşma rolleri (`IAuthz`, K9)

Kaynak düğümün üye önbelleğidir (`IConversationMembership`, teslimle aynı kaynak). Konuşma yoksa ya da çağıran üye değilse her eylem
reddedilir (çağıran ikisine de aynı `NOT_FOUND`'u verir).

| Eylem | Üye (`member`, `admin`) | Sahip (`owner`) |
|---|---|---|
| `Read` | her tür | her tür |
| `AddMembers`, `Leave` | yalnız grup | yalnız grup |
| `RemoveOthers` | — | yalnız grup |

DM ve kanallarda M2'de üyelik değişikliği yoktur (kanal yönetimi M3). Sonradan eklenen bir eylem, burada bir role verilene kadar
reddedilir. Üye önbelleği kayıtlı olmayan bir host'ta (gerçek zamanlı teslim yok) her konuşma eylemi reddedilir.

## Ölçüm

Gönderim kullanım durumunun kendi maliyeti (sahte yazıcı, önbellek ve olay hedefiyle; Release, tek iş parçacığı, üç koşu, en kötüsü):
bütçesiz konuşmada ~110 ns ve 200 bayt/gönderim, 1.000 üyeli (bütçeli) konuşmada ~160 ns ve 200 bayt. Send→ack bütçesinin (30 ms)
yanında ihmal edilir; sıcak yolun maliyeti yazma partisindedir (`m2-data`).
