# M3 Mesajlaşma tamamlama + Web — iş paketi planı

Durum: taslak (2026-11-30). Lider yazdı; sekiz okuyucunun bugünkü kod üzerine çıkardığı haritaya dayanır (veri modeli, tel sözleşmesi,
hub, sohbet alanı ve yetki, istemci çekirdeği, web, arama, işletim). Bağımsız inceleme bekliyor. Sahibin kararları bekleniyor (§2,
K1–K10); liderin tasarım kararları §3'tedir (T1–T16). M2 açıktır (`docs/m2-plan.md`): M3'ün kodu M2'nin zamanlı koşularıyla aynı
makineyi paylaşır ve gönderim yoluna dokunan paketler M2'nin son düzeltmesi `main`'e girmeden başlamaz (§4, "Sıra, paralellik ve makine
takvimi"). Kapsamın kaynağı `docs/plan-v1.md` §3.3–§3.5.2, §3.10, §4.1–§4.2, §4.5, §5–§7 ve §9 (M3 satırı); bu belge onu bugünkü koda
göre paketlere böler. Uygulama ayrıntısı tasarlanmaz: her paket hedefi, kısıtı ve doğrulamayı alır; yöntemi yazan seçer.

## 0. Bugün elimizde ne var (koddan)

| Alan | Durum | Kaynak |
|---|---|---|
| Şema | Plan §3.5'in bütün tabloları ilk göçten beri var: `teams`, `team_members`, `thread_meta`, `reactions`, `attachments`, `jobs`, `metrics_1m`, `client_errors`, `audit_logs`; `messages.parent_id/kind/edited_at/rev`; `conversation_members.mention_count/muted/notify_level`. Kod yalnız DM, grup, gönderim, silme ve okuma yollarını kullanıyor; takım, thread, reaksiyon, metrik ve hata tablolarını okuyan ya da yazan yok | `server/src/Yanki.Data/Configurations/**`, `docs/data-model.md` |
| Mesaj yazma | Gönderim partisi `kind=0` ve `parent_id=NULL` sabit yazıyor. Düzenleme yok. Silme `rev` yolunun tek kullanıcısıdır ve düzenlemenin kalıbıdır (konuşma satırı kilidi, `last_rev + 1`); yalnız gönderen siler, süre sınırı ve denetim kaydı yok | `server/src/Yanki.Data/Chat/SqlChatMessageWriter.cs` |
| Mesaj okuma | Ortak sütun listesi ve `ChatMessageRecord` `kind`, `parent_id`, `edited_at` taşımıyor. `/sync` `mention_count`, `muted`, `notify_level`, `team_id`, `topic`, `archived` döndürmüyor. Değişiklik akışı konuşma başınadır; konuşmalar arası bir değişiklik akışı yok | `ChatSql.cs`, `SqlConversationReader.cs` |
| Tel sözleşmesi | M2 çerçeveleri ve sekiz sohbet HTTP ucu. Düzenleme, reaksiyon, thread, mention, takım ve kanal, arama, kullanıcı dizini için çerçeve, uç ya da fixture yok. `rev` düzeneği yalnız silmeyle kanıtlı | `api/proto/yanki/v1/frames.proto`, `docs/protocol.md`, `api/openapi/yanki.v1.json` |
| Fixture'lar | 9 `ws` + 22 `chat` akışı, iki koşucuda (xUnit SQL'li host, Vitest). Dondurma düzeneği yok (yalnız 9 `ws` adı silinmeye karşı korunuyor). 5 akışın istemci aktörü yok; `UNAVAILABLE`, HTTP 429, boşluk doldurma ve kanal akışları eksik | `api/fixtures/**`, `server/tests/Yanki.ContractTests`, `clients/packages/test-utils` |
| Hub ve dağıtım | Olay bir kez kodlanır; konuşma başına seri hat; sıralayıcı yalnız `MessageAppended` içindir. `MessageChanged` durum tabanlıdır ve M3 için hazırdır; kullanıcıya özel ipucu yolu vardır (`ReadUpdated` kalıbı). Kanal ya da takım olayı, takım kitlesine yönlendirme yok; bilinmeyen küme olay türü sessizce atılır | `server/src/Yanki.Realtime/Hub/**` |
| Mesh | Yalnız `api` rolü katılır; tek itme akışı vardır, istek/yanıt yoktur. `search` rolündeki düğüm keşfedilemez. `buf breaking` küme sözleşmesini hâlâ yok sayıyor; `mesh_version` okunmuyor | `api/proto/yanki/cluster/v1/mesh.proto`, `MeshHandshake.cs`, `api/proto/buf.yaml` |
| Sohbet alanı ve yetki | DM, grup, üye ekleme/çıkarma, gönderim, kendi mesajını silme, okundu. `Authz` yalnız `org_admin`'in beş eylemini ve bir konuşma eylem tablosunu biliyor; yazma kuralları T-SQL partilerinde ikinci kez yazılı. Takım rolü, kanal işlemi, moderasyon yok | `server/src/Yanki.Core/Chat/**`, `server/src/Yanki.Identity/Authorization/Authz.cs` |
| Kullanıcı dizini | Uç yok; olaylar yalnız `sender_id` taşır, arayüz ad gösteremez | — |
| Arama | `Yanki.Search` boş proje; `search` rolü yalnız bayrak. Lucene.NET paketi depoda ve yerel önbellekte yok (çevrimdışı doğrulanamadı). İş kuyruğu her işi tek işçiye verir; plandaki "jobs → indeks" ile "her düğüm kendi indeksini kurar" birbiriyle çelişir. 500M tohumunun gövdeleri rastgele harftir, arama ölçümüne uygun değildir | `server/src/Yanki.Search`, `SqlJobQueue.cs`, `server/tools/Yanki.Seed/TextGenerator.cs` |
| İşletim | Ölçü aletleri yalnız Realtime, Cluster ve Identity için üretiliyor; Chat ve Data ölçü adları donmuş ama üreten yok. Tek dinleyici isteğe bağlı dökümdür. `metrics_1m` ve `client_errors`'a yazan yok; saklama süpürücüsü yok; arka plan hizmeti düşünce süreç 0 ile çıkıyor | `YankiInstruments.cs`, `docs/operations.md` |
| Admin API | Yalnız kimlik kaynakları ve oturumlar (9 uç) | `server/src/Yanki.Identity/Admin/**`, `docs/admin-api.md` |
| Web sunumu | `yanki.exe` statik dosya sunmuyor; SPA geri dönüşü, CSP ve öteki güvenlik başlıkları yok. Tarayıcı oturumu sunucuda uçtan uca var (HttpOnly çerez, `Origin` denetimi, çerezle WS `Hello`) ama gerçek tarayıcıda denenmedi | `YankiHostFactory.cs`, `docs/identity-sessions.md` |
| İstemci çekirdeği | WS, sync motoru (tek yazma yolu), outbox (yalnız gönderim), düz store, IndexedDB bağdaştırıcısı (ana iş parçacığı), sahte ve başvuru sunucuları. Düzenleme, reaksiyon, thread, mention, takım, arama, dizin yok; silme kalıcı kuyruktan geçmiyor; ikinci sekmeye karşı koruma yok; `hooks`, `tokens`, `i18n` paketleri yok | `clients/packages/**`, `docs/client-core.md` |
| Web uygulaması | Yok. Yalnız Spike C düzeneği var (react-virtuoso koşullu geçti; yukarı kaydırırken zıplama ve zayıf makinede ilk boyama açık). TanStack Router, Zustand, TipTap, Tailwind ve Radix depoda hiç denenmedi | `clients/apps/spike-message-list`, `docs/spike-c-message-list.md` |
| CI | Sunucu, istemci, uçtan uca `chat-probe`, MSI, betikler. Paket boyutu ya da performans adımı yok (`pnpm size` var, CI çağırmıyor) | `.github/workflows/ci.yml` |

## 1. Kapsam

### 1.1 M3'te yapılır
- **Mesajlaşma**: düzenleme, reaksiyon, thread (tek düzey), mention ve mention sayaçları, moderatör silmesi; takım ve kanal yönetimi
  (takım oluşturma, üyeler ve roller; açık ve özel kanal; katılma, ayrılma, davet; ad, konu, arşiv); kullanıcı dizini uçları.
- **Arama**: `search` rolü (gömülü Lucene.NET indeksi, SQL'den beslenen indeksleyici, Türkçe çözümleyici, yetki süzgeci, sorgu yolu,
  `yanki search rebuild`, indeks durumu) ve arama HTTP ucu.
- **İşletim ve admin**: dakikalık metriklerin SQL'e yazılması, istemci hata raporları, saklama süpürücüsü; admin paneli v1'in sunucu
  uçları (düğümler, metrikler, hata raporları, indeks durumu, denetim kaydı, takım ve kanal moderasyonu).
- **İstemci çekirdeği**: yeni mesaj durumu, depolama sözleşmesi v2, sıralı işlem kuyruğu (gönderim, düzenleme, silme, reaksiyon),
  sayaçlar, takım ve kanal görünümü, arama ve dizin modülleri; sahte sunucuların M3 davranışı.
- **Web**: `clients/apps/web` ve onu sunan `yanki.exe`; oturum açma, konuşma listesi, zaman çizelgesi, yazma alanı, thread paneli,
  reaksiyonlar, düzenleme ve silme, mention, arama, takım ve kanal ekranları, ayarlar, admin paneli; Türkçe ve İngilizce; açık ve koyu
  tema; `hooks`, `tokens`, `i18n` paketleri.
- **Sözleşmenin dondurulması**: M3 akışları, M2'deki boşluklar, v1 dondurma düzeneği.
- **Kanıt**: arama ölçümü, sıcak yolun M3 sonrası ölçümü, web bütçeleri, pilot ve kayıp denetimi; kayıt `docs/m3-measurements.md`.

### 1.2 M3'te yapılmaz
- Dosya ekleri ve önizleme, masaüstü kabuğu (M4); aramalar, toplantılar, push (M5); mobil (M6).
- Tam çoklu sekme (lider sekme, tek WS, sekmeler arası durum): plan §9 bunu M7'ye koyuyor. M3'te tek etkin sekme vardır (T13).
- Misafir kullanıcı, federasyon, SAML (v1.1); özel emoji; düzenleme geçmişinin saklanması (K5); thread'i takip etme ve thread başına
  okundu durumu; zaman çizelgesinde sistem mesajları ("X katıldı"); dizin grubundan takıma eşleme (K7).
- Sunucu tarafında kullanıcı başına etkinlik akışı (plan §3.3: kullanıcı başına olay günlüğü yok); Etkinlik görünümü istemcide
  türetilir (T1, T4).
- Mesh kopmasından sonra `rev` değişikliklerinin sunucu tarafı yakalaması (M2'nin belgelenen sınırı sürer; T8).
- 1 milyar mesajda arama sayısı ve sunucu donanımındaki sayılar (M7); OTLP ya da `/metrics` dışa aktarımı (M7).

### 1.3 Çıkış kriterinin açık yazımı (K1'e bağlı)
1. **Sözleşme**: M2 ve M3 akışları hem xUnit'te (SQL'li host) hem Vitest'te, dosyalar değişmeden geçer. v1 kümesi bir bildirim
   dosyasıyla (ad ve içerik özeti) dondurulmuştur; CI değişen ya da eksilen akışı reddeder (T15).
2. **Özellik testleri**: 100 eşzamanlı aktörün gönderim, düzenleme, silme ve reaksiyon karışımında `seq` ve `rev` konuşma başına
   boşluksuz ve monotondur; rastgele kopma, tekrar ve sıra bozulmasında istemci durumu (mesaj durumu, reaksiyon özeti, thread özeti,
   sayaçlar) sunucunun durumuna yakınsar.
3. **Sıcak yol**: M3'ün şeması ve koduyla M2'nin yük ölçümü (§1.3 madde 3'ün koşulları) bir kez daha kayda geçer: send→ack p99
   < 30 ms, fan-out p99 < 150 ms. Aynı koşulda bir `rev` trafiği senaryosu (sıcak kanalda düzenleme ve reaksiyon) eklenir ve sınırlar
   yine tutar. M2 bu sınırlarla kapanmadıysa M3 aynı sayıyı M2'nin son kaydıyla karşılaştırır: M3 kötüleştirmemiş olmalıdır.
4. **Arama**: 500M belgelik indeks (gerçekçi sözcük dağılımlı üreteçten; §6). Genel arama p99 < 100 ms: tanımlı sorgu karışımıyla,
   üyeliği en yüksek onda birlik dilimdeki kullanıcılar ayrıca raporlanarak. İndeks gecikmesi (gönderimden aranabilir olmaya) p99
   ≤ 2 sn, gönderim yükü altında. Yeniden kurma tatbikatı: çalışan düğümde `yanki search rebuild`, eski indeks hizmet verirken;
   süre ve hız kayıtlı. İki arama düğümünden biri öldürülünce sorgular sürer.
5. **Yetki**: üye olmayan ve görünürlük sınırının (M2 K7) altındaki mesaj hiçbir yeni yoldan görünmez: thread sayfası, reaksiyon
   ayrıntısı, arama sonucu ve parçacığı, mention, kanal listesi.
6. **Web**: §1.1'deki kapsam gerçek bir düğüme karşı uçtan uca çalışır (akış listesi `m3-quality`'de); Türkçe ve İngilizce eksiksizdir
   (eksik anahtar CI'da kırar); açık ve koyu tema; klavyeyle gezinme ve odak yönetimi.
7. **Bütçeler**: ilk yükleme paketi ≤ 250 KB gz, CI'da kapı olarak. Soğuk açılış (sıcak önbellek) ≤ 1,5 sn, kanal geçişi ≤ 50 ms
   bellekten ve ≤ 120 ms diskten, 100k mesajlı kanalda 60 fps: depodaki betikle ölçülür ve koşullarıyla kayda geçer (M2 K6: barındırılan
   CI'da zamanlama iddiası yoktur).
8. **Pilot**: 20 kişi, bir hafta, kayıp 0. Kanıtı kayıp denetimidir (T12): her istemci her gün yerel durumunu sunucunun özetiyle
   karşılaştırır; uyuşmazlık 0, kullanıcının çözmediği kalıcı gönderim hatası 0. Pilotun biçimi K2'dedir.
9. **Admin paneli v1**: düğümler, metrikler, istemci hataları, indeks durumu, denetim kaydı, kimlik kaynakları ve oturumlar ekranları
   gerçek veriyle çalışır.
10. **Kayıt**: her sayı `docs/m3-measurements.md`'de ölçüm koşullarıyla durur.

## 2. Sahibin vermesi gereken kararlar

Her birinde öneri yazılıdır; "öneriler kabul" demek hepsini önerildiği gibi kapatır. Görünüşü, pilotu ve takım modelini belirleyen
üçü (K2, K3, K4) ürünün nasıl kullanılacağını söyler; onlara ayrıca bakılması iyi olur.

**K1. M3 hangi kriterle kapanır?** — Öneri: §1.3'teki açık yazım. Plan §9'dan iki farkı var: (a) arama 500M belgede ölçülür, indeks
geliştirme makinesinde üreteçten kurulur (laboratuvarın 500M veritabanı rastgele harf taşıyor ve M2 kapanınca silinecek); 1 milyar
ve sunucu donanımı M7'nin istisnasıdır. (b) "Performans bütçeleri CI'da" şöyle okunur: paket boyutu CI'da kapıdır; süre ve kare hızı
depodaki betikle ölçülüp kayda geçer (M2 K6: herkese açık depoda kendi makinemizde CI koşucusu yok, barındırılan koşucuda zamanlama
iddiası güvenilmez).

**K2. Pilot nasıl yapılır?** — Kriter 20 gerçek kullanıcı ve bir hafta istiyor; bu insanları, bir sunucuyu ve bir takvimi ancak sahip
ayarlayabilir. Seçenekler: (a) gerçek pilot: 20 kişi, tek düğümlü kurulum (bütün roller), oturum açma yöntemi kurumun dizinine göre;
(b) 20 kişi bulunamazsa: gerçek `@yanki/core` ile 20 betikli istemci bir hafta kesintisiz trafik üretir, yanında eldeki birkaç gerçek
kullanıcı arayüzü kullanır; kayıp denetimi iki durumda da aynıdır. — Öneri: (a) hedeflenir, takvim tutmazsa (b) ile kapanır ve (a) M4'ün
başına adlandırılmış istisna olarak geçer. Sahibe sorular: pilot nerede koşar (laboratuvar mı, ayrı bir sunucu mu), kim katılır, hangi
tarayıcılar (öneri: Edge ve Chrome).

**K3. Web arayüzü nasıl görünür?** — Öneri: Teams'e benzeyen üç bölmeli düzen: solda dar gezinme şeridi (Sohbet, Takımlar, Etkinlik,
Arama, Ayarlar), yanında liste, ortada zaman çizelgesi, sağda thread paneli. Açık ve koyu tema, varsayılan sistemin teması. Renkler
ve ölçüler tek bir yerden (`tokens`) gelir; marka rengi ve logo sonradan bir dosya değişikliğiyle değişir. İlk ekranlar çalışır hâle
gelince (dalga 1'in sonu: oturum açma, liste, sohbet) sahibe gösterilir; görünüşle ilgili düzeltmeler o gösterimden sonra toplanır.

**K4. Takım ve kanal modeli.** — Öneri: (a) Takımı her kullanıcı oluşturabilir; tek bir ayarla yalnız yöneticilere kısıtlanabilir.
(b) Her takımın bir "Genel" kanalı vardır ve takıma giren herkes ona üye olur; öteki açık kanallar takım üyelerine listede görünür ve
isteyen katılır; özel kanallara davetle girilir. (c) Takım sahibi takımın bütün kanallarında kanal sahibinin yetkisini taşır. —
Teams'teki "her üye her açık kanalın üyesidir" modeli seçilirse 5 bin kişilik bir takımda her yeni kanal 5 bin üyelik satırı yazar ve
her üyelik değişikliği bütün kanallara yayılır; önerilen model aynı görünümü (kanal listesi) bu bedel olmadan verir.

**K5. Düzenleme ve silme kuralları.** — Öneri: gönderen kendi mesajını süre sınırı olmadan düzenler (süre sınırı ayarla konabilir);
düzenlenen mesajda "düzenlendi" yazar; önceki metin saklanmaz. Kanal sahibi, kanal yöneticisi ve kurum yöneticisi başkasının mesajını
silebilir; bu silme denetim kaydına yazılır ve mesajın yerinde "yönetici tarafından kaldırıldı" görünür. — Kurum, düzenlenen
mesajların eski metnini saklamak zorundaysa (uyum, e-keşif) bu ayrı bir tablo ve yönetici ekranı demektir; şimdi söylenirse M3'e,
sonra söylenirse eklemeli bir değişiklik olarak ileri bir taşa girer.

**K6. Herkese seslenme (`@kanal`).** — Öneri: v1'de vardır. 100 üyeye kadar olan konuşmalarda her üye kullanabilir; daha büyük
kanallarda yalnız kanal sahibi ve yöneticileri (eşik ayarlanabilir). `@takım` v1'de yoktur.

**K7. Dizin grubundan takıma eşleme M3'te mi?** — Plan §3.6 kimlik kaynağında "grup → takım eşlemeleri" sayıyor; M3 satırında yok.
Büyük kurulumda takımların dizinden dolması gerekir, 20 kişilik pilotta gerekmez. İş büyüktür ve M1'in laboratuvarda doğrulanmış
eşitleme koduna dokunur. — Öneri: M3'te yok; takımlar elle yönetilir. Şema hazırdır; eşleme M4'te ya da M7'de ayrı paket olur.

**K8. Emoji kümesi.** — Öneri: yalnız standart Unicode emoji; özel emoji v1'de yok.

**K9. Aramanın kullanıcıya görünen davranışı.** — Öneri: Türkçe harfler yazılmadan da bulunur ("gorusme" yazan "görüşme"yi bulur,
"istanbul" "İstanbul"u); ekler çözülür ("toplantıda" yazan "toplantı"yı bulur), tam eşleşme üstte gelir; yazım toleransı yalnız
sonuç azken devreye girer; sonuçlar yeniden eskiye sıralanır, eşleşme kalitesi ikinci ölçüttür. Kesin biçim arama ön çalışmasının
(§4, `m3-search-spike`) sayılarından sonra yazılır; hedefi tutmayan seçenek sahibe gelir.

**K10. Admin paneli v1'in ekranları.** — Plan §4.5 daha geniş bir liste sayıyor (politikalar, LiveKit, TURN, arama kalitesi). Öneri:
v1 = düğümler ve sürümleri, metrikler, istemci hata raporları, arama indeksi durumu, denetim kaydı, kimlik kaynakları ve eşitleme,
oturumlar, takım ve kanal moderasyonu. Gerisi ait olduğu taşla gelir (dosya politikaları M4, medya M5).

## 3. Liderin verdiği tasarım kararları

Kilitli mimarinin (`CLAUDE.md`) içinde kalan ayrıntılardır; `m3-contracts-protocol` bunları `docs/protocol.md`'ye normatif kural olarak
yazar. Plan metnini değiştirenler işaretlidir. Hepsinin ortak ilkesi: M2'nin kanıtlanmış çekirdeğine (tek `seq` akışı, `rev` kuralı,
iki bitişik su işareti, resume) üçüncü bir akış ya da imleç eklenmez.

**T1. Thread** (plan §3.10'un sayım cümlesini değiştirir). Tek düzeydir: yanıtın yanıtı yoktur. Yanıt bir mesajdır, konuşmanın `seq`'ini
alır ve `parentId` taşır; `MessageAppended`, resume, geçmiş ve boşluk doldurma değişmeden çalışır. Gönderim kökü doğrular (aynı konuşma,
kendisi yanıt değil, gönderene görünür). Kökün özeti (`thread_meta`: yanıt sayısı, son yanıtın `seq`'i ve zamanı) yanıtın
transaction'ında güncellenir ve kökün yetkili okumalarında (geçmiş, değişiklik ve thread sayfası) mesajla birlikte döner. Yanıt kökün
`rev`'ini artırmaz: özet "şu `seq`'e kadar" bilgisidir, istemci onu uyguladığı sonraki yanıtlarla kendisi ilerletir (boşluksuz `seq`
bunu kesin kılar). Katılımcı sayısı v1'de tutulmaz. Thread sayfası var olan `(parent_id, seq)` indeksinden okunur; `messages`'a yeni
indeks eklenmez. Görünürlük her mesajın kendi `seq`'ine göredir: kökü göremeyen üye yanıtı görebilir, istemci kökün yerine yer tutucu
gösterir. Sayım: sunucunun `last_seq − last_read_seq` değeri yanıtları da sayan bir üst sınırdır; istemci elindeki mesajlardan kendi
mesajlarını ve thread yanıtlarını düşer (plan §3.10'un kuralı istemcide uygulanır). Okuma imleci konuşma başına tek kalır. Etkinlik
görünümü (bana yapılan mention'lar ve katıldığım thread'lerdeki yeni yanıtlar) istemcide, yerel depodan türetilir.

**T2. Düzenleme.** `EditMessage{conversationId, messageId, body, mentions}` silmenin yolundan geçer: konuşma satırı kilidi, yeni `rev`,
`MessageChanged` güncel hâli taşır, `Ack{id, rev}`. Yalnız gönderen düzenler. Gövde ve mention'lar saklananla aynıysa değişiklik
yapılmaz ve güncel `rev` ile ack döner (tekrar gönderim zararsızdır). Silinmiş mesajın düzenlenmesi `NOT_FOUND`'dur. Süre sınırı
ayardır ve `Welcome.limits`'te duyurulur (K5). Düzenleme mention listesini değiştirebilir ama sayaçları değiştirmez (T4).

**T3. Reaksiyon.** Mesajın durumudur ve `rev` ile taşınır: `AddReaction` / `RemoveReaction{conversationId, messageId, emoji}` idempotenttir,
yeni `rev` alır, `MessageChanged` mesajın güncel hâlini reaksiyon özetiyle taşır. Özet alıcıya özel alan taşımaz: emoji başına sayı ve
en çok 20 kullanıcı kimliği; liste sayıya eşitse eksiksizdir, değilse "benim tepkim" bilgisi ve tam liste HTTP ayrıntı ucundan gelir.
Mesaj başına en çok 20 ayrı emoji; emoji sunucuda doğrulanır (K8). Özet mesaj satırında saklanır (yeni, boş bırakılabilir sütun: 500M
satırda yalnız meta veri değişikliğidir); mesaj okuyan hiçbir yol `reactions` tablosuna katılım yapmaz. Özetin güncellenmesi kilit
altında sınırlı iştir: özetten ve değişiklikten hesaplanır, mesajın bütün reaksiyonları sayılmaz. Reaksiyonun kullanıcı başına kendi
hız bütçesi vardır (gönderim bütçesini tüketmez) ve `Welcome.limits`'te duyurulur. Silinen mesajın özeti boşalır. Bilinen bedel:
`MessageChanged` gövdeyi de taşır, uzun bir duyuruya gelen her tepki gövdeyi bütün üyelere yeniden gönderir; `rev` trafiği senaryosu
bunu ölçer (§1.3 madde 3), sayı gerektirirse küçültme eklemeli bir değişiklik olarak gelir.

**T4. Mention ve sayaçlar.** Mention tipli bir alandır (`mentions{userIds, everyone}`), serbest `metadata`'nın içinde değildir; mesaj
başına en çok 20 kullanıcı. Sunucu üyeliği doğrular; üye olmayan kimlikler saklanan listeden sessizce düşer (üyelik sızdırılmaz).
Sayaç gönderimin transaction'ında, yalnız mention varsa güncellenir: anılan üyelerin `mention_count`'u artar ve son mention'ın `seq`'i
yazılır; okundu işareti imleç o `seq`'e ulaştığında sayacı aynı `UPDATE`'te sıfırlar. Herkese seslenme (K6) üye satırlarına dokunmaz:
konuşma satırındaki tek bir sütuna son seslenmenin `seq`'i yazılır (gönderimin zaten yaptığı `UPDATE`'in içinde) ve istemci okuma
imleciyle karşılaştırır. `/sync` bu alanları ve `muted`, `notify_level` değerlerini döndürür; doğrusu `/sync`'tir, ayrı bir mention
olayı yoktur (istemci canlı mesajın durumundan görür). Kimin seslenebileceği kilit altında, gönderenin rolünden denetlenir (T5).

**T5. Yetki kurallarının tek yeri** (plan §3.6'nın "tek `Authz`" sözünü bugünkü koda göre kesinleştirir). Kural tablosu bir kez,
C#'ta, `Authz`'da yazılır (eylem × konuşma türü → gereken rol; takım sahibi takımın kanallarında kanal sahibidir). Yazma yollarında
kararı yine SQL partisi verir, çünkü üyeliği ve rolü commit edilmiş hâliyle yalnız kilit altındaki ifade görür; ama parti kuralı
kendisi bilmez, gereken rolü parametre olarak alır. Böylece kural iki yerde yazılmaz. `ConversationRole.Admin` kanal yöneticisidir
(moderatör). Moderatör silmesi ve kurum yöneticisinin işlemleri denetim kaydına aynı transaction'da yazılır.

**T6. Takım ve kanal.** Kanal üyeleri açık `conversation_members` satırlarıdır (M2 T10). Açık kanala katılmak üyenin kendini
eklemesidir ve takım üyeliği ister; özel kanala kanal sahibi ya da yöneticisi ekler. Konuşmaya görünürlük alanı eklenir (açık, özel).
Arşivlenmiş konuşma yazma kabul etmez: denetim gönderimin var olan `UPDATE`'inin koşuluna girer, başarılı gönderime ifade eklemez.
Takımın kanal listesi ve kullanıcının takımları HTTP'den okunur; `/sync` satırı takım kimliğini taşır. Olaylar ipucudur
(`ConversationUpdated`, takım üyeliği ipucu; etkilenen konuşmanın üyelerine ve etkilenen kullanıcıya gider), doğrusu HTTP
okumalarıdır; düğümlerde takım üyesi önbelleği tutulmaz. `ChatMessage`'a `kind` alanı şimdi eklenir (v1 dondurulmadan), ama M3 yalnız
metin mesajı üretir.

**T7. Kullanıcı dizini.** Kimlikten ada toplu çözümleme ve ad ya da UPN önekiyle arama; oturum açmış her kullanıcı kurumun dizinini
görebilir (M2 K8 ile aynı çizgi). İstemci çözdüğünü yerelde saklar. Avatar M4'te dosyalarla gelir; M3 baş harfleri gösterir.

**T8. Dağıtım.** Thread, düzenleme ve reaksiyon var olan iki olayla (`MessageAppended`, `MessageChanged`) taşınır; yeni sunucu
çerçeveleri yalnız ipuçlarıdır ve oynatma kapısından, sıralayıcıdan geçmez. Küme sözleşmesine yeni olay türleri eklenir;
`yanki/cluster` `buf breaking` denetimine alınır ve `mesh_version` okunur (bir alt sürümlük fark kuralı karışık sürümlü kümede
böyle denetlenir). İstemci tanımadığı sunucu çerçevesini sessizce yok sayar (bugün hata olayı üretiyor). Mesh kopmasından sonra
yayınlanamamış `rev` değişiklikleri istemci uzlaşmasıyla gelir (M2 T3 (iii)); değişiklik akışı tablosu (T9) ileride sunucu tarafı
yakalamaya da kaynak olabilecek biçimde tasarlanır ama M3 bunu yapmaz.

**T9. Arama indeksinin beslenmesi** (plan §3.5.2'nin "`jobs` → indeks" cümlesini değiştirir). Her arama düğümü indeksini SQL'den
kendisi kurar ve kendi imlecini tutar; iş kuyruğu kullanılmaz (her işi tek işçiye verir). Yeni mesajlar, M2'nin yakalama okumasının
kalıbıyla, zaman sıralı mesaj kimliği üzerinden bir payla okunur: **gönderim yoluna hiçbir şey eklenmez**. Düzenleme ve silme, kendi
transaction'larında küçük bir eklemeli değişiklik tablosuna yazılır; arama düğümü bu tabloyu commit sırasını kaçırmayacak biçimde
izler. Tablodaki satırlar süreyle silinir; imleci o süreden eski kalan düğüm yeniden kurar ve bunu hazır olma denetiminde söyler.
İndeks bir önbellektir: yeniden kurma kümelenmiş anahtar boyunca taramadır. Arama düğümü durumunu (belge sayısı, imleç, gecikme, son
yeniden kurma) SQL'e yazar; admin paneli oradan okur.

**T10. Arama sorgusu ve yetki.** Uç yalnız `api` düğümlerindedir (`GET /api/v1/search`). `api` düğümü kullanıcının konuşmalarını ve
görünürlük sınırlarını her sorguda SQL'den okur (`/sync`'in okuduğu indeks) ve sorguyla birlikte arama düğümüne verir; süzme indeksin
içinde, konuşma ve `seq` sınırı üzerinden yapılır. Önbelleğe alınmış üyelikle içerik döndürülmez. Düğümler arası yol, mesh'in
dinleyicisinde ve aynı karşılıklı TLS izin listesiyle çalışan ayrı bir istek/yanıt hizmetidir; arama düğümleri `cluster_nodes`'a
rolleriyle yazılır; `--role all` süreç içinden çağırır. Bir arama düğümü yanıt vermezse sorgu ötekine gider. Sonuç kimlik, konuşma,
`seq`, parçacık ve vurgu aralıklarıdır; parçacık indeksten gelir. Sorgu sözdizimi plan §3.5.2'deki süzgeçlerdir (`from:`, `in:`,
`before:`, `after:`; `has:file` M4). Sorgunun biçimi ve sıralama `m3-search-spike`'ın sayılarından sonra dondurulur; Lucene.NET hedefi
tutturamazsa karar sahibindir (gömülü Lucene.NET kilitli mimaridir).

**T11. İşletim.** `metrics_1m`'e seçilmiş bir dizi seri yazılır (her ölçü aleti × her etiket değil): ad, kapalı kümelerden gelen
etiketleri 64 karakterin içinde taşır. Dinleyici her düğümde hep açıktır; sıcak yoldaki bedeli önce/sonra ölçülür. İstemci hata
raporu oturum ister (oturum açmadan önceki hatalar v1'de toplanmaz), hız ve boyut sınırlıdır, sunucuda ayıklanır (belirteç, gövde ve
kişisel veri saklanmaz). Saklama: metrikler ve istemci hataları 30 gün, tamamlanan işler 7 gün; denetim kaydı silinmez. Arka plan
hizmeti düşerse süreç sıfır olmayan kodla çıkar ve hizmet yöneticisi yeniden başlatır.

**T12. Pilotun kayıp kanıtı.** Sunucu bir konuşmanın bir `seq` aralığı için özet döndürür (mesaj sayısı ve kimliklerle `rev`'lerin
özeti; üyelik ve görünürlük aynı ifadede). İstemci aynı özeti yerel deposundan hesaplar; fark varsa ya da kalıcı hataya düşmüş bir
gönderim varsa istemci hata raporu olarak bildirir. Admin paneli günlük sonucu gösterir. Yük araçlarının defteri gerçek kullanıcıda
çalışmaz; bu, onun gerçek istemcideki karşılığıdır.

**T13. Web mimarisi** (plan §4.1–§4.2 metnini bugünkü koda göre düzeltir). Çekirdek düz store ile kalır (M2 T11); Zustand dilimleri
uygulamadadır; `@yanki/hooks` yalnız React'e bağlıdır (mobil de kullanacak). `@yanki/i18n` dış kitaplık kullanmaz: tipli ileti
katalogları (Türkçe kaynak, İngilizce izler) ve tarayıcının `Intl` API'leri; eksik anahtar derlemede ya da testte kırar. Tek etkin
sekme: ikinci sekme depoyu açmaz, "Yankı başka sekmede açık" ekranını ve "burada kullan" düğmesini gösterir (Web Locks); tam çoklu
sekme M7'dedir. IndexedDB ana iş parçacığında kalır; işçiye taşıma ancak bütçe ölçümü gerektirirse yapılır. Uygulamayı `yanki.exe`
kendi kökeninden sunar (çerez ve `Origin` kuralları bunu ister): özetli adlarla uzun önbellek, SPA geri dönüşü, önceden sıkıştırılmış
dosyalar; betikler için `unsafe-inline` ve `unsafe-eval` içermeyen CSP, `frame-ancestors 'none'`. Mesaj içeriği yalnız ayrıştırılıp
güvenli düğümlere çevrilerek çizilir; HTML olarak basılmaz. React Compiler baştan açıktır.

**T14. İstemci çekirdeği.** Depolama sözleşmesi v2: yeni alanlar isteğe bağlıdır, IndexedDB şeması yeni sürüm satırıyla yükseltilir.
Outbox, konuşma başına sıralı tek bir işlem kuyruğuna genişler (gönderim, düzenleme, silme, reaksiyon): henüz ack almamış bir mesajın
düzenlemesi sırada bekler; çevrimdışı yapılan işlem kaybolmaz. Motorun tek yazma yolu ve `rev` kuralı değişmez; motora dokunan her
değişiklik yakınsama özellik testini yeni olay türleriyle birlikte koşar. Arama sonuçları, dizin ve admin verisi sync durumunun
parçası değildir; çekirdekte yalın API modülleridir.

**T15. v1'in dondurulması.** Dondurulan akışların adı ve içerik özeti depoda bir bildirim dosyasında durur; iki koşucu da her girdinin
var olduğunu, özetinin tuttuğunu ve çalıştığını denetler. Listeyi lider seçer: sunucunun iç ayrıntısını sınayan akışlar (oynatmayı
duraklatan sunucu eylemleri gibi) sözleşme değil sınamadır ve listeye girmez. Dondurulmuş akışı değiştirmek ayrı, açık bir commit'tir.

**T16. Göç kuralları.** M3'ün göçü eklemelidir. `messages`'a yalnız boş bırakılabilir sütun eklenir (meta veri değişikliği); M3
`messages`'a indeks eklemez ve var olanı yeniden kurmaz. Küçük tablolarda (`conversation_members`, `conversations`) indeks değişikliği
olabilir. Laboratuvarın 500M veritabanına M3 göçü uygulanmaz (M2 kapanana kadar M2'nindir, sonra silinir).

## 4. İş paketleri

Ortak kurallar M2'ninkilerdir (`docs/m2-plan.md` §4): her paket `../YANKI-wt/<id>` worktree'sinde, `wp/<id>` dalında çalışır, kendi
derleme ve testini koşar; dalga 0'ın dondurduğu dosyalar (proto, `docs/protocol.md`, fixture dosyaları, Core arayüzleri ve DTO'ları,
HTTP imzaları, OpenAPI, paket sürümleri, csproj'lar ve `Yanki.slnx`, `pnpm-lock.yaml`) sonraki paketlerde değişmez; ihtiyaç doğarsa
paket durur ve lidere yazar. Fixture dosyalarını yalnız lider değiştirir. Göç ve model anlık görüntüsü yalnız `m3-schema`'nındır.
`Modules.cs`, `YankiHostFactory.cs` ve `.github/workflows/ci.yml`'e dalga 0'dan sonra yalnız lider dokunur. Sıcak yola dokunan paket
kendi önce/sonra ölçümünü raporuna koyar. Her paket: yazım → bir bağımsız inceleme (§5) → bir düzeltme. Test yalnız bir gerilemenin
başka türlü fark edilmeyeceği yerde yazılır. Loglar M2'nin kurallarına uyar (gövde, belirteç, kişisel veri, kullanıcı–konuşma çifti
yok). Kullanıcıya görünen her metin `i18n`'den geçer.

### Dalga 0: sözleşmeler, şema, iskelet

**`m3-contracts-protocol`** (ilk)
- **Amaç**: M3'ün tel sözleşmesini tek elden yazmak ve çalıştırılmış akışlarla kanıtlamak.
- **Yapar**: T1–T8 ve T10'un çerçeveleri ve `docs/protocol.md` bölümleri (her istek için denetim sırası, hatalar, sınırlar ve
  `Welcome.limits`; thread, düzenleme, reaksiyon, mention, sayaçlar, kanal ve takım ipuçları, arama isteği ve yanıtı, bilinmeyen
  çerçeve kuralı); `mesh.proto` (yeni olay türleri, arama hizmeti, `mesh_version`), `buf.yaml`; M3 akışları ve M2'nin eksik akışları
  (taslak; lider onaylar); iki koşucunun tohum ve adım sözlüğü; başvuru sunucusunun bu akışları çalıştıracak kadarı.
- **Dosyalar**: `api/proto/**`, `docs/protocol.md`, `api/fixtures/chat/**` (yalnız yeni dosya), `clients/packages/protocol/**`,
  `clients/packages/test-utils/src/{flow,flow-runner,flow-match,reference-server}.ts`, `server/tests/Yanki.ContractTests/Flows/**`.
- **Bağımlılık**: K4, K5, K6, K8. **Doğrulama**: `buf lint` ve `buf breaking`; `pnpm gen` farksız; her akış başvuru sunucusunda geçer.

**`m3-schema`** (paralel)
- **Amaç**: M3'ün tek göçü. **Yapar**: T3, T4, T6, T9, T11, T12'nin sütun ve tabloları (reaksiyon özeti, son mention `seq`'i, herkese
  seslenmenin `seq`'i, kanal görünürlüğü, değişiklik akışı tablosu, arama düğümü durumu, gereken denetim eylemleri); EF yapılandırması;
  `docs/data-model.md` (yazılı göç kuralları dahil, T16); göç testleri (M2 verisi üzerinde ileri, geri, ileri).
- **Dosyalar**: `server/src/Yanki.Data/Migrations/**`, `server/src/Yanki.Data/Configurations/**`, `server/src/Yanki.Core/Domain/**`,
  `docs/data-model.md`, `server/tests/Yanki.IntegrationTests/Data/*Migration*`.

**`m3-contracts-seams`** (protokol incelemesinden sonra)
- **Amaç**: kod içindeki dikişleri dondurmak; dalga 1 paketleri yalnız kendi klasörüne yazarak derlensin.
- **Yapar**: Core arayüzleri, DTO kayıtları ve olaylar (mesaj durumu, takım, dizin, arama, işletim); `Authz` eylemleri; seçenek
  anahtarları ve ölçü adları; HTTP imzaları (gövdeler 501 döner) ve OpenAPI + üretilen TS; modül iskeletleri ve kayıt kancaları; paket
  sürümleri (Lucene.NET, `m3-search-spike`'ın sonucuyla), csproj ve `Yanki.slnx` girdileri; istemci bağımlılıkları ve yeni paket
  iskeletleri (`hooks`, `tokens`, `i18n`); ESLint ön ayarları (React, a11y, paket sınırları); `ChatMessageDto` ile proto arasında
  eşlik testi; CI adımları (paket boyutu kapısı, dondurma denetimi).
- **Dosyalar**: Core arayüz ve DTO dosyaları, `server/src/Yanki.Server/Endpoints/**` (yalnız imzalar), `api/openapi/**`,
  `clients/packages/core/src/api/gen/**`, `server/Directory.Packages.props`, csproj'lar, `clients/package.json` ve çalışma alanı,
  `clients/packages/config/**`, `.github/workflows/ci.yml`.

**`m3-search-spike`** (paralel; makine ister)
- **Amaç**: aramanın en büyük bilinmeyenini önce ölçmek: Lucene.NET .NET 10'da kullanılabilir mi ve hedefi tutar mı?
- **Yapar**: paketin durumunu doğrular (sürüm, hedef çatılar, uyarısız derleme, lisans); gerçekçi sözcük dağılımlı metin üretecini
  yazar; üreteçten doğrudan indeks kurar (önce onlarca milyon, sonra 500M belge) ve ölçer: indeks boyutu, kurma hızı, sorgu p99'u
  (K9'un seçenekleriyle; çok üyelikli kullanıcının yetki süzgeci ve `seq` sınırıyla; yaygın, seyrek ve hatalı yazılmış terimlerle).
  Sorgu biçimi, sıralama ve süzgeç için öneri verir; tutmayan seçeneği sayısıyla yazar.
- **Dosyalar**: `server/tools/Yanki.SearchBench/**` (yeni), `server/tools/Yanki.Seed/TextGenerator.cs` ve sözcük listesi,
  `docs/m3-measurements.md` (arama ön çalışması).

**`m3-web-foundation`**, **`m3-web-hosting`**, **`m3-ui-kit`** (paralel; sözleşmeleri beklemez)
- `m3-web-foundation`: `clients/apps/web` iskeleti (Vite, React 19 ve Compiler, TanStack Router, tembel `/admin`), web `Platform`'u,
  oturum açma ekranları (sessiz Negotiate, OIDC düğmeleri, LDAP formu), kabuk, bağlantı durumu; paket boyutu ölçümü.
  Dosyalar: `clients/apps/web/{package.json,vite.config.ts,index.html,tsconfig*.json,src/main.tsx,src/router/**,src/platform/**,src/features/auth/**,src/shell/**}`.
- `m3-web-hosting`: `yanki.exe` web derlemesini sunar (T13): statik dosyalar, SPA geri dönüşü (`/api`, `/ws`, sağlık yolları hariç),
  güvenlik başlıkları, yayın ve MSI düzeni; başlık ve geri dönüş testleri.
  Dosyalar: `server/src/Yanki.Server/Hosting/{WebAppHosting,SecurityHeaders}.cs` (yeni), `Yanki.Server.csproj`, `deploy/windows/**`.
- `m3-ui-kit`: `tokens` (açık ve koyu tema, CSS değişkenleri), `i18n` (T13), Tailwind kurulumu, temel bileşenler, odak ve canlı bölge
  yardımcıları. Dosyalar: `clients/packages/{tokens,i18n}/**`, `clients/apps/web/src/{ui,styles}/**`.

### Dalga 1: sunucu, çekirdek, ilk kullanılabilir web

Dalga 1'in web paketleri önce M2'nin sözleşmesiyle çalışan sohbeti verir (oturum aç, listele, yaz, oku, sil, okundu, yazıyor,
çevrimiçi): sahibe gösterilecek ilk sürüm budur (K3). M3 özelliklerinin ekranları dalga 2'dedir.

| Paket | Amaç | Dosyalar | Bağımlılık |
|---|---|---|---|
| `m3-message-data` | Gönderimde `parentId`, mention ve arşiv; düzenleme; reaksiyon; moderatör silmesi; yeni mesaj durumunu taşıyan okumalar; thread sayfası; `/sync` alanları; okundu sıfırlaması; değişiklik akışına yazım; kayıp denetimi özeti. Gönderim, geçmiş ve `/sync` için önce/sonra ölçümü | `server/src/Yanki.Data/Chat/**` | `m3-schema`, dikişler; M2'nin son düzeltmesi `main`'de |
| `m3-chat` | İş kuralları: düzenleme, reaksiyon, thread ve mention doğrulaması, bütçeler; `Authz` kural tablosu (T5); denetim kaydı | `server/src/Yanki.Core/Chat/**`, `server/src/Yanki.Identity/Authorization/**` | dikişler |
| `m3-teams` | Takım ve kanal kullanım durumları, SQL'i, uç gövdeleri, ipuçları (T6) | `server/src/Yanki.Core/Teams/**`, `server/src/Yanki.Data/Teams/**`, `server/src/Yanki.Data/Chat/SqlConversationWriter.cs`, `server/src/Yanki.Server/Endpoints/Teams/**` | `m3-schema`, dikişler, `m3-chat`'in kural tablosu |
| `m3-users` | Kullanıcı dizini uçları ve SQL'i (T7) | `server/src/Yanki.{Core,Data}/Users/**`, `server/src/Yanki.Server/Endpoints/Users/**` | dikişler |
| `m3-hub` | Yeni isteklerin işlenmesi (denetim sırası, boyut, bütçe, ack), yeni olay türlerinin teslimi, ipuçları, etiket eşlemeleri, çerçeve eşlemesi; fan-out için önce/sonra ölçümü | `server/src/Yanki.Realtime/Hub/**`, `server/src/Yanki.Realtime/Contracts/ChatFrames.cs`, `server/src/Yanki.Realtime/Cluster/{MeshLink,MeshMetrics}.cs` | dikişler; M2'nin son düzeltmesi `main`'de |
| `m3-search-index` | İndeks, çözümleyici zinciri, sorgu ayrıştırıcı, yetki süzgeci (T10); Türkçe ilgi derlemiyle birim testleri | `server/src/Yanki.Search/**` (Feed, Hosting, Rebuild hariç), `server/tests/Yanki.Search.Tests/**` | `m3-search-spike`'ın kararı |
| `m3-search-node` | SQL besleme okuyucuları, indeksleyici hizmeti, durum satırı, yeniden kurma ve yer değiştirme, `yanki search rebuild` ve `status`, hazır olma ve `doctor` denetimleri (T9) | `server/src/Yanki.Data/Search/**`, `server/src/Yanki.Search/{Feed,Hosting,Rebuild}/**`, `server/src/Yanki.Server/Cli/SearchCommand.cs` | `m3-search-index`'in arayüzü, `m3-schema` |
| `m3-search-query` | Düğümler arası arama hizmeti, arama düğümlerinin keşfi, yedeğe geçiş, yetki okuması, HTTP uç gövdesi (T10) | `server/src/Yanki.Realtime/Cluster/{MeshHandshake,ClusterRegistration}.cs` ve yeni arama hizmeti dosyaları, `server/src/Yanki.Server/Endpoints/Search/**` | `m3-search-index`'in tipleri |
| `m3-ops` | `metrics_1m` yazıcısı ve seçilmiş seriler, Chat ve Data ölçü aletleri, istemci hata alımı, saklama süpürücüsü, çıkış kodu (T11); dinleyici için önce/sonra ölçümü | `server/src/Yanki.Server/Diagnostics/Metrics/**`, `server/src/Yanki.Data/Operations/**`, `server/src/Yanki.Server/Endpoints/Ops/**` | dikişler |
| `m3-admin-api` | Admin okuma uçları (düğümler, metrikler, hatalar, denetim, işler, indeks durumu, kayıp denetimi sonucu) ve moderasyon uçları; yetki testi listesi | `server/src/Yanki.Server/Endpoints/Admin/**`, `docs/admin-api.md` | `m3-ops`, `m3-teams`, arama durumunun sözleşmesi |
| `m3-client-model` | Depolama sözleşmesi v2, saklanan mesaj ve konuşma alanları, IndexedDB şeması v2, uygunluk testleri; yeni HTTP modülleri (T14) | `clients/packages/core/src/{storage,api}/**`, `clients/packages/storage-idb/**` | dikişler |
| `m3-client-fakes` | Başvuru ve sahte sunucunun M3 davranışının tamamı; yeni olaylar üzerinde kaos; akışlar | `clients/packages/test-utils/**` | `m3-contracts-protocol` |
| `m3-client-engine` | Motor, işlem kuyruğu, store görünümleri (sayaçlar, thread sorguları, takım ve kanal ağacı), `ChatClient` yöntemleri, kayıp denetiminin istemci yanı; yakınsama özellik testi yeni olaylarla | `clients/packages/core/src/{sync,outbox,store}/**`, `clients/packages/core/test/**` | `m3-client-model`, `m3-client-fakes` |
| `m3-web-data` | `hooks` paketi, Zustand dilimleri, zaman çizelgesi penceresi, tek etkin sekme koruması, dizin önbelleği, hata bildirici | `clients/packages/hooks/**`, `clients/apps/web/src/data/**` | `m3-web-foundation` |
| `m3-web-chat` | Zaman çizelgesi (Spike C ayarlarıyla) ve yazma alanı; önce M2 özellikleri | `clients/apps/web/src/features/{timeline,composer}/**` | `m3-web-data`, `m3-ui-kit` |
| `m3-web-nav` | Konuşma listesi ve gezinme, kişi seçici, yeni DM ve grup, ayarlar (dil, tema, oturumlar) | `clients/apps/web/src/features/{sidebar,people,settings}/**` | `m3-web-data`, `m3-ui-kit`, `m3-users` |

### Dalga 2: özellik ekranları, bütünleştirme, ölçüm

| Paket | Amaç | Dosyalar | Bağımlılık |
|---|---|---|---|
| `m3-web-features` | Thread paneli, reaksiyonlar, düzenleme ve silme, mention, Etkinlik görünümü | `clients/apps/web/src/features/{timeline,composer,threads,reactions,activity}/**` | `m3-client-engine`, `m3-web-chat` |
| `m3-web-teams-search-admin` | Takım ve kanal ekranları, arama arayüzü ve mesaja atlama, admin paneli | `clients/apps/web/src/features/{teams,search}/**`, `clients/apps/web/src/admin/**` | `m3-teams`, `m3-search-query`, `m3-admin-api` |
| `m3-integration` | M3 akışları SQL'li host'ta; dikiş testleri; akışların son hâli ve v1 dondurma düzeneği (T15); belge düzeltmeleri (`realtime.md`, `client-core.md`, `operations.md`, plan-v1'in değişen cümleleri) | `server/tests/**`, `api/fixtures/v1.lock.json`, belgeler | dalga 1'in tamamı |
| `m3-quality` | Playwright uçtan uca akışlar (iki tarayıcı bağlamı, gerçek düğüm): oturum aç, DM ve kanal, kes ve yeniden bağlan (kayıp ve çift yok), ikinci sekme, thread, reaksiyon, arama; 100k'lık kanal ve açılış süresi ölçüm betiği | `clients/apps/web/e2e/**`, `clients/tools/web-perf/**` | dalga 2'nin web paketleri |
| `m3-measure` | Arama çıkış ölçümü (500M, gecikme, yeniden kurma, düğüm öldürme); `rev` trafiği senaryosu ve sıcak yolun kaydı; kayıt | `server/tools/**`, `docs/m3-measurements.md`, `docs/load-tools.md` | `m3-integration` |
| `m3-pilot` | Pilot kılavuzu (kurulum, yükseltme, yedek, log toplama), THIRD-PARTY-NOTICES, pilot kurulumu ve bir haftalık kayıp denetimi kaydı | `docs/pilot.md`, `deploy/windows/**` | `m3-quality`, `m3-measure`; K2 |

### Sıra, paralellik ve makine takvimi
- **Dalga 0**: `m3-contracts-protocol`, `m3-schema`, `m3-web-foundation`, `m3-web-hosting`, `m3-ui-kit` birlikte başlar; protokol
  incelemeden geçince `m3-contracts-seams` gelir. `m3-search-spike` makineyi saatlerce ister (500M belge): M2'nin kayıtlı koşularıyla
  aynı anda koşmaz.
- **Dalga 1**: on altı paket; sunucu, çekirdek ve web kolları birbirini beklemez. `m3-message-data` ve `m3-hub`, M2'nin son
  düzeltmesi `main`'e girmeden başlamaz (aynı dosyalar). Birleştirme sırası: message-data, chat, teams, users, hub, search-index,
  search-node, search-query, ops, admin-api; client-model, client-fakes, client-engine; web-data, web-chat, web-nav.
- **Dalga 2**: web özellik paketleri ve `m3-integration` birlikte; `m3-quality` ve `m3-measure` onlardan sonra; en son `m3-pilot`.
- **Makine**: tek geliştirme makinesi var. Sayısı kayda geçen koşular (M2'nin kümeleri, `m3-search-spike`, `m3-measure`) sırasında
  başka derleme ve test koşmaz; lider bu pencereleri önceden yazar. Geri kalan zamanda paketler paralel çalışır; kimse başkasının
  koşusunu beklemez.
- **Sahibe gösterim**: dalga 1'in web paketleri birleşince (K3).

## 5. İncelemecinin bakacağı noktalar

Doğruluk:
- Gönderim, düzenleme, silme ve reaksiyon eşzamanlıyken `seq` ve `rev` boşluksuz ve monoton; reddedilen istek sayaç harcamıyor;
  hiçbir yol havuzdaki bağlantıda kilit bırakmıyor.
- Reaksiyon özeti `reactions` tablosuyla tutarlı kalıyor (ekleme, çıkarma, tekrar, silinen mesaj); liste sayıya eşitken eksiksiz.
- Thread özeti yanıtlarla tutarlı; istemcinin türettiği özet sunucununkine yakınsıyor; görünürlük sınırı kökte ve yanıtta ayrı ayrı
  uygulanıyor.
- Mention sayacı: artış gönderimle aynı transaction'da; okundu sıfırlaması yarış durumunda sayaç kaçırmıyor.
- İşlem kuyruğu sırayı koruyor (ack almamış mesajın düzenlemesi); çevrimdışı işlem kaybolmuyor; yeniden denemede çift etki yok.
- Arama indeksi SQL'e yakınsıyor: geç commit olan mesaj, düzenleme ve silme kaçmıyor; imleci eskiyen düğüm bunu söylüyor; yeniden
  kurma sırasında eski indeks hizmet veriyor.
- Tek etkin sekme koruması iki motorun aynı depoya yazmasını her durumda engelliyor (sekme çökmesi, devralma).

Güvenlik:
- Üye olmayan ve görünürlük sınırının altı hiçbir yeni yoldan sızmıyor (thread sayfası, reaksiyon ayrıntısı, arama sonucu ve
  parçacığı, mention doğrulaması, kanal listesi, kayıp denetimi özeti); yanıt konuşmanın ya da özel kanalın varlığını sızdırmıyor.
- Arama: yetki listesi her sorguda SQL'den; indeks dosyaları mesaj içeriği taşır, yerleri ve erişimi belgeli; silinen mesajın
  içeriğinin indeksten ne zaman fiziksel olarak çıktığı belgeli.
- Moderasyon ve kurum yöneticisi işlemleri yetkili ve denetim kaydında; kural tek tabloda, SQL kuralı parametreden alıyor.
- Web: mesaj içeriği HTML olarak basılmıyor; CSP betikler için satır içi ve `eval` içermiyor; çerezle yapılan her yazma isteğinde
  `Origin` denetimi; çerçeve içine alınamıyor; oturum belirteci JavaScript'e ulaşmıyor.
- İstemci hata raporu: oturumsuz kabul yok; boyut ve hız sınırı; belirteç, mesaj gövdesi ve kişisel veri saklanmıyor.
- Hız ve boyut sınırları her yeni girişte (reaksiyon, düzenleme, arama, dizin araması, takım işlemleri); herkese seslenme büyük
  kanalda yetkiyle sınırlı.
- Depo herkese açık: kayıtlarda ve raporlarda host, etki alanı, kullanıcı ya da adres adı yok.

## 6. Ölçüm kuralları (M2 §6'ya ek)

- **Arama.** Belge kümesi üreteçten gelir: Türkçe ve İngilizce gerçek sözcük listesi, Zipf dağılımı, çekimli biçimler, adlar; gövde
  uzunluğu M2'nin dağılımı. Sorgu karışımı önceden yazılır (yaygın, seyrek ve hatalı yazılmış terim; süzgeçli ve süzgeçsiz; birkaç
  üyelikli ve binin üstünde üyelikli kullanıcı). Sorgular açık döngüdür; p99 istemci tarafında, yanıtın son baytına kadar ölçülür.
  İndeks boyutu, belleğe sığan payı ve disk sınıfı kaydedilir. İndeks gecikmesi: mesajın commit anından aynı mesajın bir sorguda
  görünmesine. Yeniden kurma: belge sayısı, süre, hız; hangi boyutta yapıldığı ve 500M için hesabın ölçüm mü tahmin mi olduğu açıkça.
- **Sıcak yol.** M2 §1.3 madde 3'ün koşulları ve aracı. `rev` trafiği senaryosunun hızı önceden yazılır (sıcak kanalda saniyede
  reaksiyon ve düzenleme sayısı).
- **Web.** Paket boyutu: derlemenin ilk yükleme parçaları, gzip. Süre ve kare hızı: Spike C'nin düzeneğinden türeyen betik; makine
  sınıfı, tarayıcı sürümü, işlemci kısıtlaması ve görüntü koşulları kayıtlı; en az üç koşu, en kötüsü.
- **Önce/sonra.** Sıcak yola dokunan paketin çifti aynı makinede, aynı veriyle, art arda koşar.
- M2'nin kuralları sürer: en az üç geçerli koşu, en kötüsü; ürünün neden olduğu aşım koşuyu başarısız yapar, geçersiz yapmaz;
  ölçülemeyen "yapılamadı" yazılır.

## 7. Maliyet tahmini

M2 bugüne kadar yaklaşık 15M alt ajan belirteci tuttu (on dört paket, ölçümler ve iki düzeltme adımı; üçüncüsü sürüyor). M3 daha
geniştir: yirmi dokuz paket, bunların dokuzu web. Kaba tahmin 30–45M alt ajan belirteci; en belirsiz kalemler web ekranları (görünüş düzeltmeleri) ve
aramadır (ön çalışmanın sonucu tasarımı değiştirebilir). Paket başına tek inceleme ve tek düzeltme kuralı sürer; planlama, kararlar,
birleştirme ve doğrulama liderindir.

## 8. Riskler (önem sırasıyla)

1. **Lucene.NET.** 4.8 sürümü yıllardır ön sürümdür; .NET 10'da derlenmesi ve 500M belgede p99 < 100 ms doğrulanmadı. Yaygın bir
   sözcüğün büyük kanallara üye bir kullanıcı için aranması en pahalı sorgudur. Karşı önlem: `m3-search-spike` dalga 0'dadır; tutmazsa
   karar sahibindir.
2. **Gönderim yolu.** M2 send→ack sınırını bir koşuda aştı ve neden henüz gösterilmedi. M3 gönderim partisine dal ekler (yanıt,
   mention, arşiv). Karşı önlem: gönderim yoluna dokunan paketler M2'nin düzeltmesinden sonra başlar; mention'sız ve yanıt olmayan
   gönderim ek ifade çalıştırmaz; önce/sonra ölçümü zorunludur.
3. **Kapsam.** Web arayüzü, arama ve admin paneli birlikte büyüktür. Karşı önlem: dalga 1 önce kullanılabilir sohbeti verir; §1.2
   listesi dışarıda bırakılanları adlandırır; görünüş düzeltmeleri tek gösterimden sonra toplanır.
4. **Web bütçeleri.** Çekirdek ve protobuf çalışma zamanı bugün ~48 KB gz; React, yönlendirici, bileşenler ve kataloglarla 250 KB
   sınırı dardır. Spike C'nin açık noktaları (yukarı kaydırırken zıplama, zayıf makinede ilk boyama) gerçek satırlarla ağırlaşır.
   Karşı önlem: boyut kapısı ilk commit'ten itibaren; ağır parçalar tembel yüklenir; ölçüm betiği dalga 2'yi beklemez.
5. **`rev` trafiği.** Reaksiyon konuşma satırı kilidini gönderimle paylaşır ve mesajın gövdesini yeniden yayınlar. Karşı önlem: ayrı
   hız bütçesi, sınırlı özet, `rev` trafiği senaryosu.
6. **Pilot.** İnsanlara ve bir sunucuya bağlıdır (K2). Gerçek tarayıcıda Negotiate ve OIDC henüz denenmedi; ilk deneme pilot günü
   olmamalıdır. Karşı önlem: `m3-web-foundation` oturum açmayı laboratuvarda dener; K2'nin (b) yolu hazırdır.
7. **Paralel paketlerin çakışması.** `frames.proto`, başvuru sunucusu (1.479 satır, tek dosya), sync motoru (1.374 satır, tek sınıf)
   ve OpenAPI belgesi darboğazdır. Karşı önlem: her biri tek paketin dosyasıdır; sözleşme dalga 0'da donar.
8. **Makine.** Tek geliştirme makinesi M2'nin kayıtlı koşuları, arama ön çalışması ve M3'ün derlemeleri arasında paylaşılır. Karşı
   önlem: kayıtlı koşu pencereleri önceden yazılır; geri kalan iş paraleldir.
9. **Belge ve kod ayrılığı.** Plan-v1'in birkaç cümlesi bugünkü kodla uyuşmuyor (Zustand çekirdekte, `applyEvents`, işçide Dexie,
   "jobs → indeks", `TermInSetQuery`, `audit_log`). Karşı önlem: bu belge ve `m3-integration` düzeltir; paketlerin görevi koda dayanır.
