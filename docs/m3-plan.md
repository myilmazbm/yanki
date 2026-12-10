# M3 Mesajlaşma tamamlama + Web — iş paketi planı

Durum: **M3 2026-12-10'da kapandı (P22).** Bu belge o güne kadarki plan ve kararların kaydıdır. Plan taslakken bağımsız inceleme işlendi (2026-11-30: beş okuyucu, 59 bulgu; her bulgu ikinci bir okuyucu tarafından koda karşı
denetlendi, 58'i tümüyle ya da kısmen doğrulandı ve bu metne işlendi). Lider yazdı; sekiz okuyucunun bugünkü kod üzerine çıkardığı
haritaya dayanır (veri modeli, tel sözleşmesi, hub, sohbet alanı ve yetki, istemci çekirdeği, web, arama, işletim). **Sahip
2026-11-30'da K1–K12'yi önerildiği gibi kabul etti** (§2); liderin tasarım kararları §3'tedir (T1–T16). M2
2026-11-30'da kapandı (`docs/m2-plan.md` §4'ün son bloğu); kapanışından M3'e geçen işler P14'tedir. Dalga 0'dan `main`'de olan:
tel sözleşmesi (`m3-contracts-protocol`; kararları P1–P13 ve P15), göç, web iskeleti, web'in sunulması ve bileşen paketi (P16, P17);
dalga 1'den `m3-client-fakes`. Arama ön çalışmasının ilk adımı, `m3-web-shell` ve `m3-wave0-server` de birleşti (P18). Süren: `m3-contracts-seams`; ardından dalga 1. Kapsamın kaynağı `docs/plan-v1.md` §3.3–§3.5.2, §3.10, §4.1–§4.2, §4.5, §5–§7 ve §9 (M3 satırı); bu
belge onu bugünkü koda göre paketlere böler. Uygulama ayrıntısı tasarlanmaz: her paket hedefi, kısıtı ve doğrulamayı alır; yöntemi
yazan seçer.

## 0. Bugün elimizde ne var (koddan)

| Alan | Durum | Kaynak |
|---|---|---|
| Şema | Plan §3.5'in bütün tabloları ilk göçten beri var: `teams`, `team_members`, `thread_meta`, `reactions`, `attachments`, `jobs`, `metrics_1m`, `client_errors`, `audit_logs`; `messages.parent_id/kind/edited_at/rev`; `conversation_members.mention_count/muted/notify_level`. Kod yalnız DM, grup, gönderim, silme ve okuma yollarını kullanıyor; takım, thread, reaksiyon, metrik ve hata tablolarını okuyan ya da yazan yok | `server/src/Yanki.Data/Configurations/**`, `docs/data-model.md` |
| Mesaj yazma | Gönderim partisi `kind=0` ve `parent_id=NULL` sabit yazıyor. Düzenleme yok. Silme `rev` yolunun tek kullanıcısıdır ve düzenlemenin kalıbıdır (konuşma satırı kilidi, `last_rev + 1`); yalnız gönderen siler, süre sınırı ve denetim kaydı yok | `server/src/Yanki.Data/Chat/SqlChatMessageWriter.cs` |
| Mesaj okuma | Ortak sütun listesi ve `ChatMessageRecord` `kind`, `parent_id`, `edited_at` taşımıyor. `/sync` `mention_count`, `muted`, `notify_level`, `team_id`, `topic`, `archived` döndürmüyor. Değişiklik akışı konuşma başınadır; konuşmalar arası bir değişiklik akışı yok | `ChatSql.cs`, `SqlConversationReader.cs` |
| Tel sözleşmesi | M2 çerçeveleri ve sekiz sohbet HTTP ucu. Düzenleme, reaksiyon, thread, mention, takım ve kanal, arama, kullanıcı dizini için çerçeve, uç ya da fixture yok. `rev` düzeneği yalnız silmeyle kanıtlı | `api/proto/yanki/v1/frames.proto`, `docs/protocol.md`, `api/openapi/yanki.v1.json` |
| Fixture'lar | 9 `ws` + 22 `chat` akışı, iki koşucuda (xUnit SQL'li host, Vitest). Dondurma düzeneği yok (yalnız 9 `ws` adı silinmeye karşı korunuyor). 5 akışın istemci aktörü yok; `UNAVAILABLE`, HTTP 429, boşluk doldurma ve kanal akışları eksik | `api/fixtures/**`, `server/tests/Yanki.ContractTests`, `clients/packages/test-utils` |
| Hub ve dağıtım | Olay bir kez kodlanır; konuşma başına seri hat; sıralayıcı yalnız `MessageAppended` içindir. `MessageChanged` durum tabanlıdır ve M3 için hazırdır; kullanıcıya özel ipucu yolu vardır (`ReadUpdated` kalıbı). Kanal ya da takım olayı, takım kitlesine yönlendirme yok; bilinmeyen küme olay türü sessizce atılır | `server/src/Yanki.Realtime/Hub/**` |
| Mesh | Yalnız `api` rolü katılır; tek itme akışı vardır, istek/yanıt yoktur. `search` rolündeki düğüm keşfedilemez. `buf breaking` küme sözleşmesini hâlâ yok sayıyor; el sıkışma `mesh_version`'ı 1 olmayan eşi geri çeviriyor (ilk taslak "okunmuyor" diyordu; düzeltildi) | `api/proto/yanki/cluster/v1/mesh.proto`, `MeshHandshake.cs`, `api/proto/buf.yaml` |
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
  (takım oluşturma, üyeler ve roller; açık ve özel kanal; katılma, ayrılma, davet; ad, konu, arşiv; üyenin sessize alma ve bildirim
  düzeyi ayarı); kullanıcı dizini uçları; mesaj biçimi (K12).
- **Arama**: `search` rolü (gömülü Lucene.NET indeksi, SQL'den beslenen indeksleyici, Türkçe çözümleyici, yetki süzgeci, sorgu yolu,
  `yanki search rebuild`, indeks durumu) ve arama HTTP ucu.
- **İşletim ve admin**: dakikalık metriklerin SQL'e yazılması, istemci hata raporları, saklama süpürücüsü; admin paneli v1'in sunucu
  uçları (düğümler, metrikler, hata raporları, indeks durumu, denetim kaydı, takım ve kanal moderasyonu, sahipsiz takıma sahip atama).
- **İstemci çekirdeği**: yeni mesaj durumu, depolama sözleşmesi v2, sıralı işlem kuyruğu (gönderim, düzenleme, silme, reaksiyon),
  sayaçlar, takım ve kanal görünümü, arama ve dizin modülleri; sahte sunucuların M3 davranışı.
- **Web**: `clients/apps/web` ve onu sunan `yanki.exe`; oturum açma, konuşma listesi, zaman çizelgesi, yazma alanı (taslaklar kalıcı),
  thread paneli, reaksiyonlar, düzenleme ve silme, mention, arama, takım ve kanal ekranları, ayarlar, admin paneli; sekme odakta
  değilken tarayıcı bildirimi ve başlıkta sayaç; Türkçe ve İngilizce; açık ve koyu tema; `hooks`, `tokens`, `i18n` paketleri.
- **Sözleşmenin dondurulması**: M3 akışları, M2'deki boşluklar, v1 dondurma düzeneği.
- **Kanıt**: arama ölçümü, sıcak yolun M3 sonrası ölçümü, web bütçeleri, pilot ve kayıp denetimi; kayıt `docs/m3-measurements.md`.

### 1.2 M3'te yapılmaz
- Dosya ekleri ve önizleme, masaüstü kabuğu (M4); aramalar, toplantılar, push bildirimi (M5); mobil (M6).
- Tam çoklu sekme (lider sekme, tek WS, sekmeler arası durum): plan §9 bunu M7'ye koyuyor. M3'te tek etkin sekme vardır (T13).
  Yerel önbelleğin sınırlanması (konuşma başına 200 mesaj, 500 konuşma) da M7'dedir.
- Misafir kullanıcı, federasyon, SAML (v1.1); özel emoji; düzenleme geçmişinin saklanması (K5); zaman çizelgesinde sistem mesajları
  ("X katıldı"); dizin grubundan takıma eşleme (K7); mesaj saklama (retention) politikası ve admin panelinin politika ekranı (M7).
- Thread'i takip etme ve thread başına okundu durumu. Sonucu kullanıcıya görünür: okuma imleci konuşma başına tektir; okunmamış
  sayısı konuşma açılana kadar thread yanıtlarını da sayabilir; bir thread'in içindeki mention, konuşma sonuna kadar okununca silinir.
- Sunucu tarafında kullanıcı başına etkinlik akışı (plan §3.3: kullanıcı başına olay günlüğü yok). Etkinlik görünümü istemcide,
  istemcinin elindeki mesajlardan türetilir: hiç açılmamış bir konuşmadaki eski yanıtı göstermeyebilir. Mention sayıları sunucudan
  gelir ve kesindir.
- Takımı arşivleme ve silme, kanal sahipliğini elle devretme (P13); kanallar arşivlenir, sahiplik kendiliğinden geçer.
- Mesh kopmasından sonra `rev` değişikliklerinin sunucu tarafı yakalaması (M2'nin belgelenen sınırı sürer; T8).
- 1 milyar mesajda arama sayısı ve sunucu donanımındaki sayılar (M7); OTLP ya da `/metrics` dışa aktarımı (M7).

### 1.3 Çıkış kriterinin açık yazımı (K1'e bağlı)
1. **Sözleşme**: M2 ve M3 akışları hem xUnit'te (SQL'li host) hem Vitest'te, dosyalar değişmeden geçer. v1 kümesi bir bildirim
   dosyasıyla (ad ve içerik özeti) dondurulmuştur; CI değişen ya da eksilen akışı reddeder (T15).
2. **Özellik testleri**: 100 eşzamanlı aktörün gönderim, düzenleme, silme ve reaksiyon karışımında `seq` ve `rev` konuşma başına
   boşluksuz ve monotondur; rastgele kopma, tekrar ve sıra bozulmasında istemci durumu (mesaj durumu, reaksiyon özeti, thread özeti,
   sayaçlar) §3'te yazılı birleştirme kurallarıyla sunucunun durumuna yakınsar.
3. **Sıcak yol**: M3'ün şeması ve koduyla M2'nin yük ölçümü (M2 §1.3 madde 3'ün koşulları) bir küme olarak kayda geçer; arama rolü
   ve indeksleyicisi koşu boyunca çalışır. Send→ack p99 < 30 ms, fan-out p99 < 150 ms. Aynı koşulda `rev` trafiği senaryosu (§6)
   eklenir ve sınırlar yine tutar. Bu satırı yalnız `m3-measure`'ın kümesi kapatır. M2 send→ack sınırıyla kapanmadıysa (M2'nin
   kapanış kuralı) karşılaştırma şudur: aynı koşullar, iki yanda en az üç geçerli koşu, M3'ün en kötüsü M2'nin son kaydının en
   kötüsünü %10'dan fazla aşmaz; mutlak sınırı yine aşan satır M2'deki gibi sahibe gider.
4. **Arama** (ölçüm biçimi §6'da): 500M belgelik indekste genel arama p99 < 100 ms, uçtan uca (HTTP isteğinden yanıtın son baytına,
   yetki okuması ve düğümler arası atlama dahil), saniyede 20 sorguda, indeks canlı beslenirken; üyeliği en yüksek onda birlik
   dilimdeki kullanıcılar ayrıca raporlanır. İndeks gecikmesi (commit'ten aranabilir olmaya) ve silme ya da düzenlemenin aramaya
   yansıması p99 ≤ 2 sn, M2 madde 3'ün gönderim yükü altında. Yeniden kurma tatbikatı: SQL'in yerelde tutabildiği boyutta (en az 50M
   mesaj) çalışan düğümde `yanki search rebuild`; eski indeks hizmet verir, sorgu hatası 0, yer değiştirme doğrulanır; süre ve hız
   kayıtlı (500M için süre hesaptır ve öyle yazılır). İki arama düğümünden biri öldürülünce: öldürmeden 5 sn sonra başarısız sorgu
   0; o 5 sn'deki hata sayısı ve p99 ayrıca kayıtlı.
5. **Yetki**: üye olmayan ve görünürlük sınırının (M2 K7) altındaki mesaj hiçbir yeni yoldan görünmez: thread sayfası, reaksiyon
   ayrıntısı, arama sonucu ve parçacığı, mention, kanal listesi, kayıp denetimi özeti.
6. **Web**: §1.1'deki kapsam gerçek bir düğüme karşı uçtan uca çalışır. Akış listesini `m3-quality` yazar, lider dalga 2 başlamadan
   onaylar; listede yalnız klavyeyle yürütülen en az bir akış vardır. Türkçe ve İngilizce eksiksizdir (eksik anahtar CI'da kırar);
   açık ve koyu tema.
7. **Bütçeler**: ilk yükleme paketi ≤ 250 KB gz, CI'da kapı olarak. Soğuk açılış (sıcak önbellek) ≤ 1,5 sn, kanal geçişi ≤ 50 ms
   bellekten ve ≤ 120 ms diskten, 100k mesajlı kanalda 60 fps: depodaki betikle ölçülür (başlangıç ve bitiş olayları, veri ve
   istatistik §6'da); sınırı aşan ölçüm satırı sağlanmamış sayılır.
8. **Pilot**: 20 kişi, bir hafta, kayıp 0. Kanıtı kayıp denetimidir (T12): o gün oturum açmış her istemci o gün en az bir denetim
   tamamlar; tamamlamayan ya da raporu ulaşmayan istemci-günü rapora yazılır ve satır ancak eksiksiz kapsamayla kapanır. Uyuşmazlık
   0, kullanıcının çözmediği kalıcı işlem hatası 0. Pilotun biçimi K2'dedir; betikli istemciler aynı kurala tabidir.
9. **Admin paneli v1**: K10'daki ekranlar gerçek veriyle çalışır.
10. **Kayıt**: her sayı `docs/m3-measurements.md`'de ölçüm koşullarıyla durur.

## 2. Sahibin kararları (2026-11-30'da kabul edildi)

**Sahip 2026-11-30'da "öneriler kabul" dedi: K1–K12'nin hepsi aşağıda yazılı öneriyle kapandı.** Seçenekli olanların okunuşu: K2'de
(a) hedeflenir, takvim tutmazsa (b) ile kapanır (pilotun yeri, katılımcıları ve tarayıcıları dalga 2 başlarken sahibe sorulur); K9'da
sıralama (a)'dır (yeniden eskiye), kesin biçim arama ön çalışmasından sonra yazılır; K11 (d)'de süresi dolan oturumun yerel verisi
aynı kullanıcı yeniden girene kadar durur. K3'ün görünüşü ilk ekranlar gösterildiğinde yeniden konuşulur. Aşağıdaki metin kararların
gerekçesi olarak durur.

**Sahibin 2026-12-01 yanıtları** (ekran görüntüleri ve dalga 2'nin soruları üzerine): K3'ün görünüşü yapıldığı gibi kabul edildi
(Teams tarzı). Tarayıcılar Edge ve Chrome'dur. Pilota birkaç gerçek kişi katılacak; yeri ve zamanı ayrıca konuşulacak. O zamana
kadar kullanıcı olarak Sonnet ve Haiku ajanları kullanılabilir. Üç bağımlılığın lisansı ayrıca konuşulacak; GitHub'a gönderim bu
kararlar verildikten sonra yapılır. Bunların pilota nasıl uygulandığı P21'dedir.

**K1. M3 hangi kriterle kapanır?** — Öneri: §1.3'teki açık yazım. Plan §9'dan üç farkı var: (a) arama 500M belgede ölçülür; indeks
geliştirme makinesinde üreteçten kurulur (laboratuvarın 500M veritabanı rastgele harf taşıyor ve M2 kapanınca silinecek), yeniden
kurma tatbikatı yerelde tutulabilen boyutta yapılır; 1 milyar ve sunucu donanımı M7'nin istisnasıdır. (b) "Performans bütçeleri
CI'da" şöyle okunur: paket boyutu CI'da kapıdır; süre ve kare hızı depodaki betikle ölçülüp kayda geçer (M2 K6: herkese açık depoda
kendi makinemizde CI koşucusu yok, barındırılan koşucuda zamanlama iddiası güvenilmez); plan §7'deki "%10 gerileme CI'ı kırar" kapısı
bu yüzden yoktur. (c) M2 send→ack sınırıyla kapanmamışsa M3'ün sıcak yol satırı "M2'nin son kaydından kötü değil" diye yargılanır
(§1.3 madde 3); mutlak sınırın kendisi yine sahibin önüne gelir.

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
"istanbul" "İstanbul"u); ekler çözülür ("toplantıda" yazan "toplantı"yı bulur); yazım toleransı yalnız sonuç azken devreye girer
(ikinci bir sorgu demektir; süresi ölçülen p99'un içindedir). Sıralama için iki seçenek: (a) yeniden eskiye; tam eşleşme yalnız aynı
tarihliler arasında öne geçer; (b) eşleşme kalitesine göre, eşitlikte yeni olan önce. — Öneri: (a); sohbette aranan çoğunlukla yakın
zamandır ve en hızlı yol da budur. Kesin biçim arama ön çalışmasının (§4, `m3-search-spike`) sayılarından sonra yazılır; hedefi
tutmayan seçenek sahibe gelir.

**K10. Admin paneli v1'in ekranları.** — Plan §4.5 daha geniş bir liste sayıyor (politikalar, LiveKit, TURN, arama kalitesi). Öneri:
v1 = düğümler ve sürümleri, metrikler, istemci hata raporları, arama indeksi durumu, kayıp denetimi sonucu, denetim kaydı, kimlik
kaynakları ve eşitleme, oturumlar, takım ve kanal moderasyonu (arşivleme, üye çıkarma, mesaj kaldırma, sahipsiz kalan takıma sahip
atama). Gerisi ait olduğu taşla gelir (dosya politikaları M4, medya M5, saklama politikası M7).

**K11. Gizlilik varsayılanları.** — Dört nokta, her biri öneriyle: (a) Kurum yöneticisi üyesi olmadığı özel kanalları listede görür
(ad, sahip, üye sayısı) ve yönetebilir, ama içeriğini okuyamaz. (b) Oturum açmış her kullanıcı, bütün kimlik kaynaklarındaki
kullanıcıları adıyla arayabilir (tek kurum dizini). (c) İstemci hata raporları ve metrikler 30 gün saklanır (ayarlanabilir); denetim
kaydı silinmez. (d) Tarayıcı mesajları bilgisayarda saklar: oturumu kapatınca ve oturum yönetici tarafından iptal edilince yerel
veri silinir; oturumun süresi dolarsa aynı kullanıcı yeniden girene kadar durur (ortak kullanılan bilgisayarda bu, tarayıcı
profiline erişebilen birinin veriye ulaşabilmesi demektir; istenirse süre dolunca da silinir).

**K12. Mesaj biçimi.** — Kullanıcının gördüğü biçimlendirme v1 ile donar. Öneri: küçük bir Markdown alt kümesi: kalın, eğik, üstü
çizili, satır içi kod, kod bloğu, bağlantı, liste, alıntı. Başlık, tablo, resim ve HTML yok. Bağlantılar yalnız `http`, `https` ve
`mailto` olabilir.

## 3. Liderin verdiği tasarım kararları

Kilitli mimarinin (`CLAUDE.md`) içinde kalan ayrıntılardır; `m3-contracts-protocol` bunları `docs/protocol.md`'ye normatif kural olarak
yazar. Plan metnini ya da M2'nin bir kuralını değiştirenler işaretlidir. Hepsinin ortak ilkesi: M2'nin kanıtlanmış çekirdeğine (tek
`seq` akışı, `rev` kuralı, iki bitişik su işareti, resume) üçüncü bir akış ya da imleç eklenmez.

**T1. Thread** (plan §3.10'un sayım cümlesini ve M2'nin gönderim kuralının 6. adımını değiştirir). Tek düzeydir: yanıtın yanıtı
yoktur. Yanıt bir mesajdır, konuşmanın `seq`'ini alır ve `parentId` taşır; `MessageAppended`, resume, geçmiş ve boşluk doldurma
değişmeden çalışır. Gönderim kökü doğrular (aynı konuşma, kendisi yanıt değil, gönderene görünür).
- *Özet.* Kökün özeti (`thread_meta`: yanıt sayısı, son yanıtın `seq`'i ve zamanı) yanıtın transaction'ında güncellenir ve kökü
  taşıyan okumalarda mesajla birlikte döner. Yanıt kökün `rev`'ini artırmaz ve özet `rev` kuralının parçası değildir: istemci iki
  özetten son yanıt `seq`'i büyük olanı tutar; özet taşımayan bir çerçeve eldeki özeti silmez; istemci özeti, `seq`'i özetin son yanıt
  `seq`'inden büyük olan ve uyguladığı yanıtlarla ilerletir. Silinen yanıt sayılmaya devam eder (silme özeti değiştirmez). İstemci
  bir aralığı atladıysa ya da kök geçmiş sınırının altındaysa özeti ilerletmez, kökü ya da thread sayfasını yeniden okur. Katılımcı
  sayısı v1'de tutulmaz.
- *Okuma.* Thread sayfası var olan `(parent_id, seq)` indeksinden okunur; `messages`'a yeni indeks eklenmez. Thread sayfası su
  işaretlerini (W, H, Wr) hiç ilerletmez. Ana zaman çizelgesi yanıtların üzerinden okur: yanıtı bol bir kanalda bir ekran kök için
  birden çok sayfa gerekebilir; bu kabul edilen bedeldir ve ölçülür (§6).
- *Görünürlük* her mesajın kendi `seq`'ine göredir: kökü göremeyen üye yanıtı görebilir; thread sayfası böyle bir üyeye yalnız
  görebildiği yanıtları döndürür, istemci kökün yerine yer tutucu gösterir.
- *Okundu.* Okuma imleci konuşma başına tek kalır. Ana görünüm sondayken ve odaktayken `MarkRead` istemcinin bitişik su işaretini
  (W) taşır, yani yanıtları da okunmuş sayar; thread paneli `MarkRead` göndermez. Yanıt göndermek gönderenin okuma imlecini
  ilerletmez (kök mesaj göndermek M2'deki gibi ilerletir): thread'de yazan biri kanalın görmediği mesajlarını okunmuş yapmaz.
- *Sayım.* Sunucunun `last_seq − last_read_seq` değeri yanıtları ve kullanıcının kendi yanıtlarını da sayan bir üst sınırdır;
  istemci elindeki mesajlardan kendi mesajlarını ve thread yanıtlarını düşer (plan §3.10'un kuralı istemcide uygulanır). Etkinlik
  görünümü istemcide, elindeki mesajlardan türetilir (§1.2).

**T2. Düzenleme.** `EditMessage{conversationId, messageId, body, mentions}` silmenin yolundan geçer: konuşma satırı kilidi, yeni `rev`,
`MessageChanged` güncel hâli taşır, `Ack{id, rev}`. Yalnız gönderen düzenler. Gövde ve mention'lar saklananla aynıysa değişiklik
yapılmaz ve güncel `rev` ile ack döner (tekrar gönderim zararsızdır). Silinmiş mesajın düzenlenmesi `NOT_FOUND`'dur. Süre sınırı
ayardır ve `Welcome.limits`'te duyurulur (K5). Düzenleme mention listesini değiştirebilir ama sayaçları değiştirmez (T4).
Düzenlemenin ve reaksiyonun ack'i `rev` kuralının kaynağı **değildir** (silmenin ack'inden farklı olarak mesajın sunucudaki hâli
ack'ten kurulamaz): istemci kendi değişikliğini bekleyen bir katman olarak gösterir, mesajın durumunu ve `rev` su işaretini ancak o
`rev`'i taşıyan `MessageChanged` ya da değişiklik sayfası gelince ilerletir.

**T3. Reaksiyon.** Mesajın durumudur ve `rev` ile taşınır: `AddReaction` / `RemoveReaction{conversationId, messageId, emoji}` idempotenttir,
yeni `rev` alır, `MessageChanged` mesajın güncel hâlini reaksiyon özetiyle taşır.
- *Özet* alıcıya özel alan taşımaz: mesaj başına en çok 20 ayrı emoji; emoji başına sayı ve en çok 5 kullanıcı kimliği, özetin
  tamamında en çok 20 kimlik (P7); kodlanmış boyutu en çok 2 KB (olağan mesajda satırın içinde kalır). Liste sayıya eşitse eksiksizdir. Özet mesaj satırında saklanır (yeni, boş
  bırakılabilir sütun); mesaj okuyan yollar özeti satırdan alır. Özetin güncellenmesi kilit altında sınırlı iştir: özetten ve
  değişiklikten hesaplanır, mesajın bütün reaksiyonları sayılmaz. Emoji sunucuda doğrulanır (K8). Silinen mesajın özeti boşalır.
- *"Benim tepkim".* Liste eksiksizse istemci listeden bilir. Eksikse üç kaynaktan öğrenir: kendi isteğinin ack'i; HTTP sayfaları
  (geçmiş, değişiklik ve thread sayfası, özeti eksik mesajlar için çağıranın kendi emojilerini sayfanın zarfında ayrıca döndürür:
  mesaj başına tek anahtar araması, `ChatMessage`'ın içinde değil); ve kullanıcının öteki bağlantılarına giden kullanıcıya özel bir
  ipucu. Hiçbiri gelmediyse durum "bilinmiyor"dur ve arayüz tepki verilmemiş gibi gösterir; düğmeye basmak idempotenttir. Yakınsama
  testi "benim tepkim"i bu kurala göre denetler. Tam liste HTTP ayrıntı ucundan okunur (kendi hız bütçesiyle).
- *Bütçe.* Reaksiyonun kullanıcı başına kendi hız bütçesi vardır (gönderim bütçesini tüketmez) ve `Welcome.limits`'te duyurulur;
  büyük konuşmalardaki konuşma başına bütçe reaksiyonlara da uygulanır. Bilinen bedel: `MessageChanged` gövdeyi de taşır, uzun bir
  duyuruya gelen her tepki gövdeyi bütün üyelere yeniden gönderir; `rev` trafiği senaryosu bunu ölçer (§6), sayı gerektirirse
  küçültme ya da birleştirme eklemeli bir değişiklik olarak gelir.

**T4. Mention, sayaçlar ve mesaj biçimi.** Gövde K12'deki Markdown alt kümesidir (düz metin olarak saklanır ve taşınır). Mention
gövdede bir belirteçle (`<@kullanıcıKimliği>`) yer alır ve ayrıca tipli bir alanda listelenir (`mentions{userIds, everyone}`; serbest
`metadata`'nın içinde değildir; mesaj başına en çok 20 kullanıcı). Sayaçları liste belirler, belirteç yalnız yeri gösterir. Sunucu
listeyi süzmez (gönderenin yazdığı saklanır ve herkese aynı döner; böylece ack'ten kurulan durum sunucununkiyle aynıdır); sayaç
yalnız o an üye olanlarda artar. Liste mesaj satırında, sınırlı bir sütunda saklanır.
- *Sayaç.* Gönderimin transaction'ında, yalnız mention varsa, anılan üyelerin `mention_count`'u artar (sütun ve `/sync`'in kapsayan
  indeksi bugün vardır; üye tablosuna sütun ya da indeks eklenmez). Okundu işareti imleç konuşmanın son `seq`'ine ulaştığında sayacı
  sıfırlar; kısmi okumada sayaç kalır; sıfırlama imlecin üstündeki bir mention'ı asla silmez (yarışın kuralı P2'dedir). Düzenleme
  sayacı değiştirmez.
- *Herkese seslenme* (K6) üye satırlarına dokunmaz: konuşma satırındaki tek bir sütuna son seslenmenin `seq`'i yazılır (gönderimin
  zaten yaptığı `UPDATE`'in içinde) ve istemci okuma imleciyle karşılaştırır. Kimin seslenebileceği kilit altında, gönderenin
  rolünden ve konuşma satırında tutulan üye sayısından denetlenir (T5); üye sayısı, `members_rev`'i artıran ifadelerde güncellenir.
- *İstemcinin kuralı.* `/sync` `mentionCount`, son herkese seslenmenin `seq`'i, `muted` ve `notify_level` değerlerini döndürür ve
  doğrusu odur; ayrı bir mention olayı yoktur. İki `/sync` arasında istemcinin sayacı = `/sync`'in verdiği sayı + o `/sync`
  satırının `lastSeq`'inden sonra gelen, kullanıcıyı anan, başkasının gönderdiği mesajlar; okuma imleci son `seq`'e ulaşınca 0.

**T5. Yetki kurallarının tek yeri** (plan §3.6'nın "tek `Authz`" sözünü bugünkü koda göre kesinleştirir). Kural tablosu bir kez,
C#'ta, `Authz`'da yazılır (eylem × konuşma türü → gereken rol; takım sahibi takımın kanallarında kanal sahibidir). Yazma yollarında
kararı yine SQL partisi verir, çünkü üyeliği ve rolü commit edilmiş hâliyle yalnız kilit altındaki ifade görür; ama parti kuralı
kendisi bilmez, gereken rolü parametre olarak alır. Böylece kural iki yerde yazılmaz. `ConversationRole.Admin` kanal yöneticisidir
(moderatör). Moderatör silmesi ve kurum yöneticisinin işlemleri denetim kaydına aynı transaction'da yazılır. Kilit sırası genişler:
takım üyeliğini ya da rolünü denetleyen ya da değiştiren her HTTP işlemi önce `teams` satırını kilitler; sonra `conversations`
(birden çoksa kimlik sırasıyla), sonra `conversation_members`. Mesaj partileri `teams`'i kilitlemez (P3). Takımdan ayrılma kanal
üyeliklerini bu sırayla kaldırır.

**T6. Takım ve kanal.** Kanal üyeleri açık `conversation_members` satırlarıdır (M2 T10). Açık kanala katılmak üyenin kendini
eklemesidir ve takım üyeliği ister; özel kanala kanal sahibi ya da yöneticisi ekler. Konuşmaya görünürlük alanı eklenir (açık, özel).
Arşivlenmiş konuşma yazma kabul etmez: denetim gönderimin var olan `UPDATE`'inin koşuluna girer, başarılı gönderime ifade eklemez.
Takımın kanal listesi ve kullanıcının takımları HTTP'den okunur; `/sync` satırı takım kimliğini, görünürlüğü ve arşiv durumunu taşır.
Olaylar ipucudur (`ConversationUpdated`, takım üyeliği ipucu; etkilenen konuşmanın üyelerine ve etkilenen kullanıcıya gider), doğrusu
HTTP okumalarıdır; düğümlerde takım üyesi önbelleği tutulmaz. `ChatMessage`'a `kind` alanı şimdi eklenir (v1 dondurulmadan), ama M3
yalnız metin mesajı üretir.

**T7. Kullanıcı dizini.** Kimlikten ada toplu çözümleme ve ad ya da UPN önekiyle arama; kapsamı K11 (b)'dedir. İstemci çözdüğünü
yerelde saklar. Avatar M4'te dosyalarla gelir; M3 baş harfleri gösterir.

**T8. Dağıtım ve sürüm uyumu.** Thread, düzenleme ve reaksiyon var olan iki olayla (`MessageAppended`, `MessageChanged`) taşınır; yeni
sunucu çerçeveleri yalnız ipuçlarıdır ve oynatma kapısından, sıralayıcıdan geçmez. Küme sözleşmesine yeni olay türleri eklenir;
`yanki/cluster` `buf breaking` denetimine alınır; düğüm özellik düzeyini eşlerine de duyurur ve karışık sürümlü küme v1'den önce
desteklenmez (P1; ilk taslaktaki "bir alt sürümlük fark" kuralı kalktı). İstemci tanımadığı sunucu çerçevesini sessizce yok sayar (bugün hata olayı üretiyor). İstemci M3 isteklerini
(düzenleme, reaksiyon, yanıt, mention) yalnız `Welcome` M3'ü duyurduysa gönderir (yeni sınır alanlarıyla); duyurmayan, yani eski
sürümdeki bir düğüme bağlıyken bu işlemler kuyrukta geçici olarak bekler: kademeli yükseltmede kalıcı hataya düşmezler. Mesh
kopmasından sonra yayınlanamamış `rev` değişiklikleri istemci uzlaşmasıyla gelir (M2 T3 (iii)); değişiklik tablosu (T9) ileride
sunucu tarafı yakalamaya da kaynak olabilecek biçimde tasarlanır ama M3 bunu yapmaz.

**T9. Arama indeksinin beslenmesi** (plan §3.5.2'nin "`jobs` → indeks" cümlesini değiştirir). Her arama düğümü indeksini SQL'den
kendisi kurar ve kendi imlecini tutar; iş kuyruğu kullanılmaz (her işi tek işçiye verir).
- *Yeni mesajlar*, M2'nin yakalama okumasının kalıbıyla, zaman sıralı mesaj kimliği üzerinden bir payla okunur: **gönderim yoluna
  hiçbir şey eklenmez**. Pay M2'nin yakalama payının kuralına uyar ve pencerenin sınırı SQL Server'ın saatinden gelir (arama düğümü
  mesh'in saat ölçümüne katılmaz). Pencerenin kaçırdığı bir satırın tanımlı bir onarım yolu vardır (boşluksuz `seq` kaçağı
  saptanabilir kılar) ve bu yol testle gösterilir; kaçak yeniden kurmaya kalmaz.
- *Düzenleme ve silme*, kendi transaction'larında küçük bir eklemeli değişiklik tablosuna yazılır; arama düğümü bu tabloyu commit
  sırasını kaçırmayacak biçimde izler. Satırlar süreyle silinir (silmek `m3-search-node`'undur); süre, ölçülen en uzun yeniden kurma
  süresi ile izin verilen kesinti süresinin toplamından uzundur ve `yanki doctor` bunu denetler.
- *Geride kalan düğüm.* İmleci saklama süresinden eski kalan düğüm hazır değildir: `api` düğümleri ona sorgu göndermez ve düğüm
  yeniden kurar. İndeksi güncel olan bir düğümde operatörün başlattığı yeniden kurma sırasında eski indeks hizmet vermeyi sürdürür
  (beslemesi de sürer).
- *İndeks bir önbellektir*: yeniden kurma SQL taramasıdır. Taramanın sırası ile canlı beslemenin sırası indeksin iç düzenini
  belirler; `m3-search-spike` hangi düzenin hedefi tuttuğunu ölçer ve yeniden kurma o düzeni üretir. Arama düğümü durumunu (belge
  sayısı, imleç, gecikme, son yeniden kurma) SQL'e yazar; admin paneli oradan okur.
- *Diskteki içerik.* İndeks dosyaları mesaj metni taşır: dizin yalnız hizmet kimliğine ve yöneticilere açıktır (`doctor` denetler);
  yer değiştirmeden sonra eski dizin silinir; silinen mesajın metninin dosyalardan fiziksel olarak ne zaman çıktığı belgelenir.

**T10. Arama sorgusu ve yetki.** Uç yalnız `api` düğümlerindedir (`GET /api/v1/search`). `api` düğümü kullanıcının konuşmalarını ve
görünürlük sınırlarını her sorguda SQL'den okur (`/sync`'in okuduğu indeks) ve sorguyla birlikte arama düğümüne verir; süzme indeksin
içinde, konuşma ve `seq` sınırı üzerinden yapılır. Önbelleğe alınmış üyelikle içerik döndürülmez. Düğümler arası yol, mesh'in
dinleyicisinde ve aynı karşılıklı TLS izin listesiyle çalışan ayrı bir istek/yanıt hizmetidir; arama düğümleri `cluster_nodes`'a
rolleriyle yazılır ama yayın akışına katılmaz (yalnız istek hedefidir); `--role all` süreç içinden çağırır. Bir arama düğümü yanıt
vermezse sorgu ötekine gider. Sonuç kimlik, konuşma, `seq`, parçacık ve vurgu aralıklarıdır; parçacık indeksten gelir. Sorgu
sözdizimi plan §3.5.2'deki süzgeçlerdir (`from:`, `in:`, `before:`, `after:`; `has:file` M4). `docs/protocol.md` dalga 0'da yalnız
aramanın tel biçimini yazar; eşleşme ve sıralama davranışı (K9) `m3-search-spike`'ın sayılarından sonra, lider eliyle eklenir.
Lucene.NET hedefi tutturamazsa karar sahibindir (gömülü Lucene.NET kilitli mimaridir).

**T11. İşletim.** `metrics_1m`'e seçilmiş bir dizi seri yazılır (her ölçü aleti × her etiket değil): ad, kapalı kümelerden gelen
etiketleri 64 karakterin içinde taşır. Dinleyici her düğümde hep açıktır; sıcak yoldaki bedeli ölçülür (§6). İstemci hata raporu
oturum ister (oturum açmadan önceki hatalar v1'de toplanmaz), hız ve boyut sınırlıdır, sunucuda ayıklanır (belirteç, gövde ve
kişisel veri saklanmaz). Saklama süreleri K11 (c)'dedir; tamamlanan işler 7 gün durur. Arka plan hizmeti düşerse süreç sıfır olmayan
kodla çıkar ve hizmet yöneticisi yeniden başlatır (kurulum betiği ve MSI'daki ayarıyla birlikte).

**T12. Pilotun kayıp kanıtı.** Sunucu bir konuşmanın sınırlı bir `seq` aralığı (istek başına en çok 1.000) için özet döndürür:
aralıktaki mesaj kimliklerinin ve `rev`'lerinin özeti; üyelik ve görünürlük aynı ifadede. İstemci aynı özeti yerel deposundan
hesaplar; fark varsa ya da kalıcı hataya düşmüş bir işlem varsa istemci hata raporu olarak bildirir, denetimi bitirdiğini de
bildirir (kapsama, §1.3 madde 8). İstemci yalnız son denetimden beri değişen konuşmaları denetler; kullanıcı başına günlük istek
bütçesi vardır. Uç, `messages` üzerinde toplama yapmama kuralının ölçülmüş ve `docs/data-model.md`'de adlandırılmış tek
istisnasıdır. Admin paneli günlük sonucu gösterir.

**T13. Web mimarisi** (plan §4.1–§4.2 metnini bugünkü koda göre düzeltir).
- *Yapı.* Çekirdek düz store ile kalır (M2 T11); Zustand dilimleri uygulamadadır; `@yanki/hooks` yalnız React'e bağlıdır (mobil de
  kullanacak). `@yanki/i18n` dış kitaplık kullanmaz: tipli ileti katalogları (Türkçe kaynak, İngilizce izler) ve tarayıcının `Intl`
  API'leri; eksik anahtar derlemede ya da testte kırar. React Compiler baştan açıktır. IndexedDB ana iş parçacığında kalır; işçiye
  taşıma ancak bütçe ölçümü gerektirirse yapılır.
- *Tek etkin sekme.* İkinci sekme depoyu açmaz, "Yankı başka sekmede açık" ekranını ve "burada kullan" düğmesini gösterir (Web
  Locks); devralma, önceki sekme deposunu kapatmadan tamamlanmaz. Tam çoklu sekme M7'dedir.
- *Sunum.* Uygulamayı `yanki.exe` kendi kökeninden sunar (çerez ve `Origin` kuralları bunu ister): özetli adlarla uzun önbellek,
  `index.html` önbelleksiz, SPA geri dönüşü, önceden sıkıştırılmış dosyalar. Uygulamaya `PublicUrl`'den başka bir adla gelen istek
  `PublicUrl`'e yönlendirilir; üretimde tek köken kalır. Geliştirmede Vite vekili `/api` ve `/ws`'i yerel düğüme iletir ve `Origin`'i
  yalnız geliştirme yapılandırmasında yeniden yazar; ürüne geliştirme için bir köken istisnası eklenmez.
- *Geliştirme ve uçtan uca testte oturum.* Var olan tohumlama türetmesiyle üretilen bir oturumun çerezi tarayıcı bağlamına konur;
  ürüne geliştirme için oturum açma ucu eklenmez.
- *Güvenlik.* CSP betikler için `unsafe-inline` ve `unsafe-eval` içermez; stiller için satır içi serbesttir (seçilen bileşen ve
  düzenleyici kitaplıkları çalışma anında stil ekler); `frame-ancestors 'none'`. Uçtan uca testler üretim CSP'siyle koşar ve CSP
  ihlali testi düşürür. Mesaj içeriği yalnız ayrıştırılıp güvenli düğümlere çevrilerek çizilir, HTML olarak basılmaz; bağlantılar
  yalnız `http`, `https` ve `mailto` şemalarıyla ve `rel="noopener noreferrer"` ile çizilir.
- *Yerel veri.* Oturumu kapatırken işlem kuyruğu boş değilse kullanıcı uyarılır; sonra motor durur ve yerel veritabanı silinir.
  Oturum iptal edilirse motor durur ve yerel veri silinir; süresi dolan oturumda K11 (d) uygulanır.

**T14. İstemci çekirdeği.** Depolama sözleşmesi v2: yeni alanlar isteğe bağlıdır, IndexedDB şeması yeni sürüm satırıyla yükseltilir.
Mesaj durumuna alan ekleyen bir depolama sürümü, saklanan mesaj durumunu yükseltmede temizler (işlem kuyruğu ve anahtar-değer
kayıtları kalır) ve konuşmalar olağan doldurma yoluyla yeniden yüklenir; yoksa eski sürümün alanları atarak sakladığı mesajlar aynı
`rev`'le bir daha güncellenmez. Outbox sıralı bir işlem kuyruğuna genişler (gönderim, düzenleme, silme, reaksiyon). Kuralları:
gönderimler M2'deki gibi konuşma başına sıralıdır; aynı mesaja bağlı işlemler sıralıdır, ayrı mesajların işlemleri birbirini
bekletmez; iletilmiş bir gönderimde yapılan değişiklik outbox kaydını yeniden yazmaz, ayrı bir düzenleme işlemi olarak sıraya
girer; gönderimi kalıcı hataya düşen mesaja bağlı işlemler onunla birlikte düşer; çevrimdışı yapılan işlem kaybolmaz. Motorun tek
yazma yolu ve `rev` kuralı değişmez; motora dokunan her değişiklik yakınsama özellik testini yeni olay türleriyle birlikte koşar.
Arama sonuçları, dizin ve admin verisi sync durumunun parçası değildir; çekirdekte yalın API modülleridir.

**T15. v1'in dondurulması.** Dondurulan akışların adı ve içerik özeti depoda bir bildirim dosyasında durur; iki koşucu da her girdinin
var olduğunu, özetinin tuttuğunu ve çalıştığını denetler. Listeyi lider seçer: sunucunun iç ayrıntısını sınayan akışlar (oynatmayı
duraklatan sunucu eylemleri gibi) sözleşme değil sınamadır ve listeye girmez. Dondurulmuş akışı değiştirmek ayrı, açık bir commit'tir.

**T16. Göç kuralları.** M3'ün göçü eklemelidir. M3'ün var olan bir tabloya eklediği her sütun boş bırakılabilirdir ve varsayılansızdır
(hedef sürümler arasında Standard da vardır: boş bırakılamayan varsayılanlı sütun orada bütün satırları yeniden yazar). M3
`messages`'a indeks eklemez ve var olanı yeniden kurmaz; `conversation_members` üzerindeki bir indeksin yeniden kurulması büyük tablo
göçü sayılır ve M3 buna gerek bırakmayacak biçimde tasarlanmıştır (T4). Göç testi yeni sütunların boş bırakılabilir olduğunu
denetler. Laboratuvarın 500M veritabanına M3 göçü uygulanmaz (M2 kapanana kadar M2'nindir, sonra silinir).

**Mesaj başına koşan partiler (M2'nin Bulgu 3'ünden, 2026-11-30).** Gönderim, düzenleme, tepki, silme ve okundu imleci partilerinde
tablo değişkeni, geçici tablo ve `OUTPUT … INTO` kullanılmaz: her biri tempdb'de istek başına bir nesne yaratır ve SQL'in kısa bir
yavaşlamasında gönderimleri konuşmanın satır kilidi altında sıraya dizer (`docs/m2-measurements.md`, "Bulgu 3"). `seq` ve `rev`
ayırması gönderim partisinin bugünkü biçimiyle, aynı `UPDATE` içinde değişkene alınarak yapılır. `m3-message-data` silme
partisindeki tablo değişkenini de kaldırır; partinin tempdb nesnesi yaratmadığını M2'deki gibi bir birim testi sabitler.

### Protokol metninin okunmasından çıkan lider kararları (2026-11-30)

`m3-contracts-protocol`'ün ilk adımı (sözleşmenin metni: `docs/protocol.md`'nin M3 bölümleri, proto dosyaları, 30 akış taslağı)
yazıldı ve üç bağımsız okuyucu tarafından okundu (çekirdeğin değişmezleri; istemcinin yakınsaması; uyumluluk ve güvenlik: 26 bulgu).
Düzeltme niteliğindeki bulgular metne işlenir; karar isteyenler aşağıdadır. Yukarıdaki T metinleriyle çelişen yerde bu kararlar geçerlidir.

- **P1. Karışık sürüm (T8'i değiştirir).** v1 yayımlanana kadar taş yapıları yükseltme kaynağı değildir: bir kümenin bütün düğümleri
  aynı yapıyı koşar ve M3 göçü düğümler durmuşken uygulanır (sahada M2 kurulumu yoktur). Tek bir sayı vardır, **özellik düzeyi**
  (M3 = 3): düğüm onu istemciye `Welcome`'da, eşlerine mesh el sıkışmasında duyurur (`mesh_version` 1 kalır; yazarın `mesh_minor`
  alanı bu anlamı taşır). M3 düğümü düzeyi 3'ün altındaki eşi geri çevirir; böylece M2 ile M3 düğümleri sessizce birlikte çalışamaz.
  Okuyucuların bulduğu sorun (eski düğümün yeni alanları atarak okuması ve yeni kuralları uygulamadan yazması, istemcide kalıcı
  sapma) v1'den sonraki her düzey için geçerlidir ve ilkesi şimdiden yazılır: bir küme N düzeyini ancak yaşayan bütün düğümleri N'yi
  destekliyorsa açar (duyurur ve N'nin yazmalarını kabul eder); düzeneği ve tatbikatı M7'nin kademeli yükseltme işidir. İstemcinin
  kuralı kalır: sunucunun duyurduğundan yüksek düzey isteyen işlemler kuyrukta bekler. Sunucu, N düzeyinde tanımlı bir isteğe N'den
  sonra tanımlanmış bir hata koduyla yanıt vermez; istemci yine de tanımadığı kodu o istek için kalıcı hata sayar (kuyruğu
  kilitlememek için; geçici saymak bir konuşmanın bütün sırasını durdurabiliyordu).
- **P2. Okundu ile mention sayacının yarışı (T4).** Sıfırlama kararı üye satırının kilidi alındıktan sonra verilir: okundu partisi
  önce imleci yazar; satırın sayacı sıfır değilse aynı transaction'ın sonraki ifadesinde `conversations.last_seq`'i okur ve imleç
  ona ulaşmışsa sayacı sıfırlar. Böylece araya giren gönderim ya üye satırını bekler (sıfırlamadan sonra artırır) ya da commit etmiş
  olur (yeni `last_seq` görülür, sıfırlanmaz). Okundu, konuşma satırını kilitlemez (sıcak kanalda gönderimle çekişirdi) ve sayacı
  sıfır olan olağan durumda tek ifade kalır. Değer tablo değişkenine değil değişkene alınır (mesaj başına partilerin kuralı).
  Gönderenin kök gönderimi sayacı kendi `UPDATE`'inde sıfırlar (konuşma kilidi altındadır, yarış yoktur).
- **P3. `teams` kilidini kim alır (T5).** Takım üyeliğini ya da rolünü denetleyen ya da değiştiren her HTTP işlemi (kanala katılma,
  kanala üye ekleme ve çıkarma, kanal oluşturma, takım sahibinin kanal değişikliği, takım üyesi ekleme, çıkarma, rol verme) önce
  `teams` satırını kilitler; kilidin kipini `m3-teams` seçer. WebSocket'in mesaj partileri (gönderim, düzenleme, silme, reaksiyon)
  `teams`'i hiç kilitlemez: takım rolü gereken iki durumda (takım sahibinin moderatör silmesi, eşiğin üstünde herkese seslenme) rolü
  konuşma kilidinin altında kilitsiz okur; o sırada alınan bir rol geri alımı zararsızdır. Sıra tersine dönmez.
- **P4. Takım sahibi ve özel kanal (K4 (c)'nin okunuşu; K11 (a) ile aynı ilke).** Özel kanalın içeriğini yalnız üyeleri okur ve
  üyeyi yalnız kanalın üye olan sahibi ya da yöneticisi ekler. Üyesi olmayan takım sahibi özel kanalı listede görür (ad, konu,
  sahip, üye sayısı, arşiv durumu), adını ve konusunu değiştirebilir, arşivleyebilir. Üyelerle ilgili hiçbir yazmayı yapamaz
  (kendini ya da başkasını ekleme, çıkarma, rol verme: 403); üye listesini M2'nin kuralıyla okuyamaz (üye olmayana 404). Birini
  özel kanaldan çıkarmanın yolu onu takımdan çıkarmaktır (takımın bütün kanallarından çıkar). Sahipsiz kalan kanalda sahiplik en
  eski üyeye geçer. Açık kanallarda takım sahibi kanal sahibinin
  yetkisini taşır; mesaj kaldırmak için kanalın üyesi olması gerekir. Daha geniş bir yetki istenirse (denetim kaydına yazılan
  kendini ekleme) eklemeli bir değişikliktir. `PATCH /channels/{id}` sync satırı değil kanal nesnesi döndürür; `/sync` satırındaki
  `role` saklanan roldür, istemci etkin rolü takım rolünden türetir.
- **P5. Takım ve kanal ipuçlarının yayılımı (T6).** `TeamUpdated` yalnız takımın kendisi (ad, açıklama) ve alıcının kendi takım
  üyeliği ya da rolü değiştiğinde gider; sunucu takım başına birleştirir (2 sn'de en çok bir) ve istemci yeniden okumayı [0, 10 sn]
  içinde rastgele geciktirir. Kanal listesindeki değişiklikler (yeni açık kanal, ad, konu, arşiv) takıma yayılmaz: kanalın üyeleri
  `ConversationUpdated` alır, öteki herkes listeyi kanal tarayıcısını açtığında okur (açıkken dakikada bir yeniler). Kanal listesi
  sayfalıdır (sayfa 1–200, varsayılan 100, ada göre sıralı); takım başına kanal sayısı sınırlıdır (varsayılan 1.000, ayarlanabilir).
  `/sync` satırında bilinmeyen bir takım kimliği gören istemci takımlarını yeniden okur. İpuçlarının çıkış kuyruğundaki sınıfı:
  `ConversationUpdated` ve `OwnReactionsUpdated` kalıcıdır ve taşma konuşmasına göre kapsamlanır; `TeamUpdated` geçici çerçeve gibi
  düşürülebilir (yeniden bağlanma ve dönemsel okuma kapatır).
- **P6. Yönetim yazmalarının bütçesi.** Takım ve kanal yönetim yazmalarının hepsi (ad, konu, arşiv, rol, üye ekleme ve çıkarma,
  katılma, ayrılma, kişisel ayarlar) kullanıcı başına tek bir adlandırılmış hız politikasını paylaşır: varsayılan dakikada 30,
  patlama 10 (ayarlanabilir); aşım M2'nin oluşturma uçlarındaki gibi 429 ve `Retry-After` ile yanıtlanır. Takım ve kanal oluşturma
  M2'nin oluşturma politikasını kullanır.
- **P7. Reaksiyon özetinin sınırı (T3'ü değiştirir).** "20 emoji, emoji başına 5 kimlik, 2 KB" birlikte sığmıyordu (100 kimlik tek
  başına 1,6 KB). Özetin tamamında en çok 20 kullanıcı kimliği listelenir (eklenme sırasıyla, çıkarılanın yeri doldurulmaz);
  kalanlar yalnız sayıdır. Saklanan biçim 2 KB'ın altında kalır; biçimi `m3-schema` seçer.
- **P8. Kökün özeti her zaman taşınır (T1).** SQL'den okunan her kök mesaj özetini taşır; yanıtı yoksa boş özet (`{}`). Böylece
  "yanıt yok" ile "bu çerçeve özet taşımıyor" ayrılır. `m3-message-data`'nın kuralıdır.
- **P9. Üye sayısı sütunu (T4, T16).** `conversations`'taki üye sayısı boş bırakılabilir ve var olan satırlarda boştur: boş, "henüz
  sayılmadı" demektir. Ona gerek duyan ilk yazma (herkese seslenme denetimi, üye ekleme ve çıkarma) konuşma kilidinin altında bir
  kez sayar ve yazar; sonra `members_rev`'i artıran ifadeler günceller. Büyük tabloda toplu doldurma yapılmaz.
- **P10. Arama isteğinin sınırları (T10).** `q` bir sorgu dili değildir: düz terimler ve çift tırnaklı öbekler; işleçler, joker,
  bulanık ve düzenli ifade sözdizimi yorumlanmaz; en çok 16 terim. Yazım toleransını sunucu seçer ve genişlemesi sınırlıdır. İmleç
  istemciden geldiği için güvenilmez girdidir: arama düğümü ayrıştırmayı sınırlar, bozuk imleç 400'dür. Bir istekte en çok 100.000
  konuşma kapsamı taşınır (arama hizmetinin ileti boyutu buna göre açıkça ayarlanır); daha çok üyeliği olan kullanıcının `in`
  süzgeçsiz araması 422 alır. *(Sınır P20 (ec) ile 20.000'e indi.)*
- **P11. Emoji kümesi tek bir veri dosyasıdır (K8).** Standart küme (Unicode Emoji 15.1, tam nitelikli diziler) depoda tek bir
  dosyada durur (`api/emoji/`); C# ve TypeScript aynı dosyadan okur ve bayt bayt karşılaştırır. Dosya, sürümü sabitlenmiş bir npm
  veri paketinden depodaki bir betikle üretilir (elle indirme yok); kaynağı ve lisansı yanında yazılır ve üçüncü taraf bildirimlerine
  girer. Daha yeni bir Unicode sürümü yeni bir özellik düzeyidir.
- **P12. M2 akışlarına istemci aktörü (T15).** `dm_create_idempotent`, `group_lifecycle`, `history_and_changes_http` ve
  `nonmember_same_as_missing` akışlarına istemci aktörü eklenmesi onaylandı: ayrı ve adı açık bir commit'te, sunucu beklentileri
  değişmeden. `resume_over_conversation_limit` yalnız sunucu akışı kalır (uyumlu bir istemci o çerçeveyi üretmez). Bu, v1 dondurma
  listesi yazılmadan önce yapılır.
- **P13. Metin düzeltilirken çıkan dört nokta (aynı gün).** (a) Kanalda üyelerle ilgili her yazma (ekleme, çıkarma, rol) çağıranın
  o kanalın üyesi olmasını ister; etkin rolü saklanan rolüdür, takım sahibiyse sahip sayılır. Kanal nesnesine yazma (ad, konu,
  arşiv) takım sahibine üyelik olmadan da açıktır. Kural açık ve özel kanalda aynıdır. (b) Kanal yöneticisi rolünü veren uç
  eklenir: etkin rolü sahip olan bir kanal üyesi, başka bir üyeyi yönetici yapar ya da üyeliğe indirir; yönetim bütçesindedir ve
  üyelik ipucu üretir. Sahiplik elle devredilmez (en eski üyeye geçme kuralı ve admin paneli). (c) M3'te takımı arşivleme ya da
  silme işlemi yoktur (kanallar arşivlenir); sonradan eklemeli bir değişikliktir (§1.2). (d) Üye listesi ucu M2'deki gibi kalır:
  üye olmayan herkese 404, konuşmanın türüne bakmadan.
- **Düzeltme olarak kabul edilenler** (karar gerektirmez, metne işlenir): düzenleme ve reaksiyonda kodlanmış olayın çerçeve sınırına
  sığma denetimi; ack'ten kurulan durumun yalnız saklanan `rev` kesin küçükse uygulanması; kayıp denetimi yanıtında `lastRev` ve
  istemcinin yalnız yetiştiğinde karşılaştırması; görünürlük sınırının altındaki kökün thread sayfasında yokmuş gibi yanıtlanması;
  gövde biçiminin açık kalan durumları (e-posta bağlantıları, bağlantı başlığı, kaçışlı ve büyük harfli belirteç; `<@everyone>`
  yalnız tipli listede varsa mention olarak çizilir); kendi kök gönderiminin ack'inde istemcinin mention tabanını sıfırlaması;
  depolama v2 yükseltmesinin normatif metni (mesaj durumu, `rev` kayıtları, thread tabanları ve "benim tepkim" bilgileri silinir, su
  işaretleri ilk yükleme gibi sıfırlanır, işlem kuyruğu ve anahtar-değer kayıtları kalır); eksik akışlar ve yalnız yakınsama
  özellik testinin kanıtlayabildiği kuralların listesi.
- **P14. M2'nin kapanışından M3'e geçen işler (2026-11-30; `docs/m2-plan.md` §4, beşinci blok).** (a) *`ResyncRequired` her
  gönderimde sayılır ve yerleştirilebilir* (`m3-hub`): düğüm her `ResyncRequired` gönderimini nedeniyle sayar (oynatma planının
  sınırı, kapı tamponu, terk, oynatma bütçesi, gelen çerçeve yolu, kuyruk taşması, boşluk doldurma hatası, bin `seq`'i aşan boşluk);
  adı geçip hiç üretilmeyen neden etiketleri ya üretilir ya kaldırılır; bin `seq`'i aşan boşluk Information düzeyinde ve hız sınırlı
  loga yazılır (bugün yalnız Debug'dadır: öldürülen bir sürecin dökümü olmadığı için iz bırakmaz). Sayaçlar mesaj başına değil
  resync başına artar; sıcak yola iş eklemez. (b) *Üreteç her `ResyncRequired`'ın anını ve kapsamını olay dosyasına yazar*
  (`m3-measure`). (c) *Kural:* kayıtlı her kaos kümesinde öldürme ve yuvaya dönüş aralıklarının dışındaki `ResyncRequired` geçerli
  koşuyu başarısız yapar; araç bunu (b)'den yargılar. (d) *Küme aracı* kendi LocalDB veritabanını `AUTO_CLOSE OFF` ile kurar ve
  kayıt önbellek durumunu dosyadan yazar (`m3-measure`): M2'nin üçüncü kümelerinde veritabanı koşular arasında kapanıyordu.
- **P15. Protokolün çalıştırılan kısmının okunmasından çıkan kararlar (2026-11-30).** Paket iki adımda yazıldı (metin, sonra
  çalıştırılan kısım), toplam beş okuyucudan geçti ve `main`'e birleşti. (a) Kanalın kayıtlı sahibi üye çıkarma ucuyla hiç kimse
  tarafından çıkarılamaz (403; rol ucundaki kuralın aynısı, takım sahibi için de). Sahip kendisi ayrılır, takımdan çıkarılır ya da
  admin panelinden değiştirilir; her birinde en eski üyeye geçme kuralı işler. (b) Özel kanalda katılma isteğinin sırası: çağıran
  zaten üyeyse 200 (olay yok, yönetim bütçesi harcanmaz); değilse ve takım sahibiyse 403 (P4); değilse 404. (c) Hız seçenekleri
  gerçek sayıdır; `Welcome.limits` hızı yukarı yuvarlanmış tam sayı olarak (en az 1) duyurur. Duyurulan değer istemcinin temposu
  için üst sınırdır; bağlayıcı olan `RATE_LIMITED` ve bekleme süresidir. (d) Kayıp denetimi özetinin formülü ortak bir vektör
  dosyasıyla (`api/fixtures/audit/`) iki dilde sınanır; akış koşucuları özeti kendi tohumlarından hesaplar. (e) Kanala katılan ya
  da eklenen üyenin okundu imleci o andaki son `seq`'te başlar (M2'nin gruba ekleme kuralıyla aynı; kanalı kuran 0'da başlar);
  kendi kanal üyeliğini silmek ayrılmaktır; boş konu ya da açıklama alanı temizler; takımın son sahibi ayrılınca mirasçı
  `TeamUpdated` alır; aramada bütün terimler eşleşmelidir ve sonuçlar yeniden eskiyedir, kesit uzunluğu arama ön çalışmasına kadar
  geçicidir (T10). (f) Üçüncü taraf bildirimleri `THIRD-PARTY-NOTICES.md`'de başladı (ilk girdi emoji verisi, Unicode License v3);
  `m3-pilot` tamamlar. (g) `clients/packages/core/src`'deki yer tutucular (yeni olayların yok sayılması) `m3-client-engine` ile
  değişir; bilinmeyen çerçeve o pakette sessizce yok sayılır (T8). (h) Emoji dosyasının üreteçten sapması CI'da denetlenir
  (`gen-emoji.mjs --check`; `m3-contracts-seams` ekler). **Akış listesi onaylandı:** `api/fixtures/chat` altındaki M3 akışları
  (sunucuda yeniden oynatılabilenler ve yalnız istemci akışları) M3'ün sözleşmesidir; .NET host'ta `m3-integration`'ı, istemci
  koşucusunda `m3-client-engine`'i bekler. v1 dondurma listesini lider `m3-integration`'da seçer (T15).
- **P16. Arayüz bileşenleri paketinden çıkan kararlar (2026-11-30).** (a) K3'ün "tek dosya" sözünün kapsamı marka renkleri,
  uygulama içi logo ve uygulamanın gösterdiği ürün adıdır (`clients/packages/tokens/src/brand.ts`). Sekme simgesi, sayfa başlığı,
  kurulum ve masaüstü simgeleri ayrı dosyalardır; listesi pilot kılavuzuna yazılır (`m3-pilot`). (b) Mobilde (React Native) çoğul,
  göreli zaman ve liste biçimlerinin istediği `Intl` parçaları mobil kilometre taşında karara bağlanır (hazır parça ya da iki dil
  için gömülü kural); web etkilenmez, düz çeviri bu parçalara dokunmaz. (c) Web uygulamasında çıplak `toUpperCase`,
  `toLowerCase`, `localeCompare` ve karşılaştırıcısız `sort` ortak ESLint ön ayarında yasaklanır: Türkçe büyük-küçük harf ve
  sıralama `@yanki/i18n`'den geçer. (d) Klavyeyle gezinilen listeler (`useListNavigation`) liste öğesine `getListProps()`'u yayar;
  bir denetimin üstündeki ipucu `IconButton` üzerinden verilir (ad ile açıklama iki kez okunmasın). (e) İskeletin oturum açma
  ekranları ve kabuğu bileşen paketine, `main.tsx` de `initUi()` ve `UiProvider`'a ayrı küçük bir pakette taşınır
  (`m3-web-adopt-kit`; dalga 1'in web paketlerinden önce).
- **P17. Dalga 0'ın öteki paketlerinden çıkan kararlar (2026-11-30).** `m3-schema`, `m3-web-hosting`, `m3-web-foundation` ve
  `m3-ui-kit` yazıldı, birer kez incelendi, birer kez düzeltildi ve `main`'e birleşti. (a) *T16'nın okunuşu:* kural var olan
  tablolara eklenen sütunlar içindir (T16'nın metni böyle düzeltildi); yeni tabloların sütunları boş bırakılamaz olabilir,
  varsayılanları yoktur. (b) `messages.deleted_by` kabul edildi (moderatör silmesinin işareti, K5). `reactions.emoji` ikili
  harmanlamaya geçer (varsayılan harmanlama farklı emojileri eşit sayıyordu). (c) *Kayıp denetiminin paydası (çıkış kriteri 8):*
  satırın birimi (UTC günü, oturum)'dur. Satırı o oturumun o günkü ilk başarılı `/sync` yanıtı doğurur: yanıt gönderildikten sonra,
  yanıt yolunun dışında, yoksa-ekle biçiminde ve düğüm başına oturum-gün başına en çok bir kez; yeniden bağlanma dalgası tek
  satırlık yazma dalgasına dönüşmesin diye yazımlar toplanarak yapılır. `Hello` yolunda yazma yoktur. Özet isteği ve istemcinin
  "denetimi bitirdim" bildirimi aynı satırı günceller; hiç denetim yapmayan istemcinin satırı tamamlanmamış olarak raporda görünür.
  Rapor oturumun o günkü ilk ve son görülme anını da gösterir (birkaç saniye yaşamış bir oturum öyle okunur). Kayıp denetimi bir
  seçenektir, varsayılanı kapalıdır ve pilotta açılır: kapalıyken hiçbir yola iş eklemez. Dikişi `m3-contracts-seams` tanımlar;
  yazıcı `m3-ops`'tadır, `/sync` ucu çağırır. (d) *Kaynak haritaları* yayımlanan `web` klasörüne ve MSI'ya girmez, sunulmaz; web
  derlemesi onları `dist`'in dışına yazar (istemci hata raporlarını çözmek için saklanır). CSP'de `data:` yoktur; gereken paket
  lidere yazar. (e) *Önceden sıkıştırma* web derlemesinin işidir: derleme her dosyanın yanına `.br` ve `.gz` yazar; MSI betiğindeki
  ayrı sıkıştırma adımı kalkar (her paketleme yolu aynı dosyaları taşır). (f) *Yükseltmede eski parçalar* tutulmaz. Sürümler arası
  karışık küme v1'den önce desteklenmez (P1): bütün `api` düğümleri aynı pencerede yükseltilir; açık sekmeler tembel parça
  yüklenemeyince yeniden yükleme önerir (iskelette vardır; `m3-quality` sınar). (g) *Veri katmanının bağlanma noktası:* iskelet bir
  uygulama yaşam döngüsü kaydı verir (oturum açılınca ve kapanınca çağrılan adımlar, kabuğun yerine gösterilecek kapı ekranı,
  bağlantı durumunun kaynağı); `m3-web-data` yalnız kendi klasörlerinden kaydolur. (h) *Kilit dosyası* dalga 1 boyunca donuktur;
  `m3-quality` `@playwright/test`'i (tarayıcı indirmeden) kendi paketinde ekler, lider birleştirirken çözer. (i) *OIDC dönüşünde
  hata* tarayıcıyı sunucunun JSON yanıtında bırakmaz: geri çağrı ucu uygulamanın oturum açma sayfasına kapalı bir kümeden sabit bir
  hata koduyla yönlendirir (sağlayıcının mesajı taşınmaz). (j) Güvenlik başlıklarının `/sync` ve geçmiş üzerindeki maliyeti (yanıt
  başına dört başlık) önce/sonra çiftiyle kayda geçer. (d)–(g), (i), (j) ve P16 (c), (e) iki küçük pakettedir: `m3-web-shell` (web;
  P16 (e)'deki `m3-web-adopt-kit`'in adı ve kapsamı budur) ve `m3-wave0-server` (sunucu). İkisi `m3-contracts-seams`'ten önce
  birleşir. Birleştirmeden sonra `main`'de iki web testi kırmızıdır (iskeletin ekranları henüz bileşen paketinin katalog ve değer
  kurallarına uymuyor); `m3-web-shell` ekranları taşıyarak kapatır, testler gevşetilmez.
- **P18. Dalga 0'ın kapanışında verilen kararlar (2026-12-01).** `m3-web-shell`, `m3-wave0-server` ve arama ön çalışmasının ilk
  adımı yazıldı, birer kez incelendi, birer kez düzeltildi ve birleşti; `main`'de bütün testler yeşildir (iki web testi dahil).
  Dalga 0'dan geriye `m3-contracts-seams` kaldı. (a) *Kayıp denetiminde "son görülme"* ayrı sütun değildir: rapor satırın ilk
  görülme anını ve satıra yapılan son yazımın anını (özet isteği ya da bitirme bildirimi) gösterir; bu, son görülmenin alt sınırıdır
  (P17 (c)'nin sözü böyle okunur). Göç değişmez. (b) *Oturumsuz açılışta yerel veri (K11 (d)):* oturum sorusunun 401 yanıtı, sunulan
  oturumun bilerek sonlandırıldığını bilebildiğinde (yönetici ya da kullanıcı iptal etmişse) kapalı kümeden bir neden taşır
  (`revoked`); web istemcisi bu nedeni görünce yerel veriyi hemen siler. Neden yoksa (süre dolmuş, çerez yok) veri bir sonraki
  oturum açmaya kadar durur: aynı kullanıcı sürdürür, başka kullanıcı girerse motor başlamadan silinir. Sunucu yanı
  `m3-contracts-seams`'in tek davranış istisnasıdır; istemci yanı `m3-web-data`'dadır. (c) P16 (c)'nin yasağı ortak React kodunu da
  kapsar (`@yanki/hooks`); `@yanki/i18n` muaftır (uygulandı). (d) *`yanki.exe` `InvariantGlobalization`'ı açmaz:* Lucene.NET'in
  Türkçe küçük harf süzgeci `tr` kültürünü ister. (e) *Arama, ön çalışmanın ilk adımından (`docs/m3-measurements.md` §1):*
  Lucene.NET 4.8.0-beta00018 net10.0'da uyarısız derlenir; `Yanki.Search` yalnız `Lucene.Net` ve `Lucene.Net.Analysis.Common`'a
  başvurur (`Queries` ve `Misc` araçta kalır). İndeks zaman sırasıyla beslenir ve log birleştirme politikasıyla tutulur; yeniden
  kurma da zaman sırasıyla ekler (tarama sırasıyla kurulan indeks erken duramaz; SQL'i zaman sırasıyla okumanın maliyeti ikinci
  adımda ölçülür). Sorgu yeniden eskiye yürür ve k'ıncı sonuç kalan belgelerin hepsinden yeni olduğunda durur; bu sınama sırası
  bozuk beslemede de kesindir. (f) *Yetki süzgecinin biçimi sorgu başına seçilir* ve üç biçim vardır (P20 (eb) ile ikiye indi): terimin kayıtlarından yürüyen
  (görünür pay büyükken), süzgeçten yürüyen (konuşma sayısı azken) ve konuşmaların kayıtlarından yürüyen (görünür belge toplamı
  küçükken). Üçüncüsü ön çalışmanın "çok konuşma, çok az görünür mesaj" köşesi için zorunludur: öteki iki biçim orada 30M belgede
  170–270 ms ve üstüdür, indeks bütçesi 60 ms'dir. Seçim için arama düğümüne giden istek her konuşma kapsamında görünürlük sınırıyla
  birlikte konuşmanın son `seq`'ini de taşır (mesh arama isteğine bir alan eklenir; dondurulmuş proto'da onaylı tek değişikliktir ve
  `m3-contracts-seams` yapar); `api` düğümü hiç görünür mesajı olmayan kapsamları isteğe koymaz. P10'un sınırları değişmez; köşe
  ikinci adımda 500M'de ölçülür, tutmazsa P10'un 422 eşiği yeniden ele alınır. (g) *Tek terimin ötesi ölçülmedi:* çok terimli sorgu,
  öbek, aynı gündeki tam eşleşmenin öne alınması (K9), kök bulma, hatalı yazım için ikinci sorgu ve imleçle sonraki sayfa ikinci
  adımın işidir; `m3-search-index` sorgu döngüsünü bunlar ölçülmeden dondurmaz, arayüzünü dar tutar. (h) *Protokolde açık iki
  cümle* (sahte sunucu paketinden): oynatma sırasında çıkış kuyruğunun tümü taşarsa `ReplayComplete` gelir mi ve hangi imleçlerle;
  boşaltılan kuyruk sıradaki yanıtları (`Ack`, `Error`) da atar mı. `m3-hub` düğümün bugün ne yaptığını raporlar; lider cümleyi
  protokole ve sahte sunucuya yazar.
- **P19. Dikişler paketinin incelemesinden çıkan kararlar (2026-12-01).** `m3-contracts-seams` iki mühendisle yazıldı (sunucu,
  sonra istemci), iki okuyucudan geçti (22 bulgu) ve bir kez düzeltildi. (a) *M3 alanları ve M2 verisi:* kökteki `thread: {}` ve
  sayfadaki `myReactions: {}`, onları dolduran kod birleştiği andan itibaren her zaman yazılır; düğümün duyurduğu düzeye bağlı
  değildir (P8). M2 verisinin yanıt baytları bu yüzden bir kez değişir: bayt testi o commit'te yeniden sabitlenir
  (`m3-message-data`), `m3-integration` tohumlanmış SQL üzerinde bayt denetimi ekler. M2 akışları etkilenmez. (b) *Özellik düzeyi
  yalnız duyuruyu kapılar:* düğüm uyguladığı her isteği kabul eder; "düzeyin altındayım" diye istek reddeden kod üründe yoktur.
  Karışık sürümlü küme v1'den önce yoktur (P1); sabit, dalga 1 birleşince liderin tek commit'iyle 3 olur. Eski düğüm davranışı
  yalnız başvuru sunucusunda taklit edilir. (c) *Üç okuma ucunun (thread sayfası, tepki ayrıntısı, kayıp denetimi özeti) yanıt
  sırası:* biçim ve aralık → 400; bütçe → 429; sonra üyelik, görünürlük ve okuma tek ifadede → 404 ya da 200 (M2'nin geçmiş
  ucundaki gibi; üye olmayanın isteği de bütçeye girer, hiçbir şey sızmaz). Protokol metni, başvuru sunucusu ve dikişlerin belgeleri
  buna göre düzeltilir. (d) *Kayıp denetimi bütçesi* düğüm başına bellekte tutulan, kullanıcı başına günlük bir kovadır
  (yaklaşıktır: birden çok düğümde etkin sınır düğüm sayısıyla çarpılır, yeniden başlatma sıfırlar); `loss_audits`'teki istek
  sayısı rapor içindir, sınırı o uygulamaz. (e) `server/src/Yanki.Data/SearchScopes/**` `m3-search-query`'nin,
  `server/src/Yanki.Realtime/Diagnostics/DeliveryMetrics.cs` `m3-hub`'ın dosyasıdır (§4). Protokolün mesh bölümüne eklenen iki satır
  P18 (f)'nin belge yarısıdır. (f) *Bir `seq`'e atlama* (arama sonucu, eski bir köke yanıt, Etkinlik): çekirdek
  `loadAround(conversationId, seq)` verir; `seq`'in çevresindeki sayfayı tek yazma yolundan, canlı pencereden kopuk bir aralık
  olarak saklar. Kopuk aralık bitişik su işaretinin parçası değildir (okundu imlecini ve okunmamış sayısını etkilemez); görünüm
  aralıkların arasını delik işaretiyle verir, deliğe doğru kaydırma iki yönde doldurur, birbirine değen aralıklar birleşir;
  konuşma başına tutulan kopuk aralık sayısı sınırlıdır (en eski kullanılan atılır). Depolama `m3-client-model`, motor
  `m3-client-engine`, kullanım `m3-web-chat`. (g) *Etkin özellik düzeyi* `min(Welcome'ın duyurduğu, istemcinin desteklediği)`'dir
  ve `ChatState.featureLevel` bunu taşır (ilk `Welcome`'a kadar geçerli olan düzey P20 (ct) ile değişti). Kapı tektir ve
  çekirdektedir: M3 uçlarının modülleri etkin düzey 3'ün altındayken yerelde
  tipli bir hatayla reddeder; web paketleri ayrıca denetlemez. Kullanıcı dizini de M3 ucudur ve yükseltmeyi bekler (testler düzeyi
  kendi sunucularında yükseltir). (h) *Etkinlik görünümü* istemcide tutulan sınırlı bir günlüktür (en çok 500 öğe, yeniden
  eskiye): motorun tek yazma yolu, cihaza ilk kez saklanan ve o an okundu imlecinin üstünde olan bir mesaj (1) beni adımla
  anıyorsa, (2) bildirim düzeyimin izin verdiği bir konuşmada herkesi anıyorsa (K6) ya da (3) kökü benim olan ya da içinde yanıtım
  bulunan bir thread'e yanıtsa bir öğe ekler. Sunucu ucu yoktur; yerel veriyle birlikte silinir. Depolama v2'ye öğe kaydı, yazma
  partisine ekleme ve sayfalı okuma eklenir (`m3-client-model`); motor `m3-client-engine`, ekran `m3-web-features`. (i) *Kabul
  edilenler:* konuşma oluşturma hızının gerçek sayı olması ve isteğe bağlı patlama (verilmezse hız yukarı yuvarlanır; M2'nin
  kuralı); istemci hata alımının ve admin uçlarının biçimini OpenAPI dondurur (`docs/admin-api.md`'yi `m3-admin-api`, hata alımının
  bölümünü `m3-ops` yazar); istemcinin emoji kümesi üretilen modülden gelir; akış koşucusunun hız düğmelerini tam sayıya çevirmesi
  `m3-integration`'da düzelir.
- **P20. Dalga 1'den çıkan lider kararları (2026-12-01; paketler birleştikçe eklenir).** *`m3-admin-api`* (birleşti): (a) Kayıp
  denetimi raporu sayfalanır (ek alanlar: sınır, imleç, sonraki imleç; okuyucuda anahtar kümesiyle sayfalama). (b) Yönetici bir
  takımın ve açık bir kanalın üyelerini listeleyebilir (ek admin ucu, sayfalı; K11 (a) buna izin verir); özel kanalın üye listesi
  yöneticiye de kapalıdır, oradan çıkarma kullanıcı dizininden bulunan kişiyle yapılır. Yöneticinin mesaj kaldırması mesajın
  bağlantısıyla çalışır: katılımcı mesaj menüsünden bağlantıyı kopyalar (konuşma ve mesaj kimliği; `m3-web-features`), panel
  bağlantıyı alır. (c) Takıma sahip atama yalnız sahipsiz takımda yapılır (K10): takımın sahibi varsa uç 403 döner (`m3-teams`).
  Kanalın kayıtlı sahibi için ayrı bir "sahip değiştir" ucu yoktur: P15 (a)'daki "admin panelinden" sözü, sahibin takımdan
  çıkarılması demektir (ardından en eski üye kuralı işler). (d) Arşivden çıkarmanın denetim eylemi `conversation.unarchive`'dır
  (`docs/data-model.md`'ye `m3-teams` ekler). Moderasyon denetim satırları M1'deki gibi istemci adresini taşır: moderasyon
  dikişlerine adresli bir aktör kaydı eklenir. (e) Kurum yöneticisi özel kanalın konusunu görmez (K11 (a)'nın sözü: ad, sahip, üye
  sayısı); takım sahibi için P4 değişmez. (a), (b)'nin ucu ve (d)'nin aktör kaydı dondurulmuş dosyalara ek getirir (OpenAPI, Core
  arayüzleri, istemcinin admin modülü): `m3-ops`, `m3-chat` ve `m3-teams` birleştikten sonra tek küçük pakette yapılır
  (`m3-admin-followups`; `docs/admin-api.md`'deki açık noktalar o pakette kapanır).
  *`m3-client-model`* (birleşti): (f) Üretilen istemci tipleri varsayılanı olan alanları isteğe bağlı bırakır ("yoksa
  varsayılan" kuralı tipte de görünür; üretim betiğine bir seçenek eklendi, on iki alan). (g) İstemci hata alımı ve admin
  uçları özellik düzeyi kapısının dışındadır (P19 (g)'ye ek): hata bildirimi ilk `Welcome`'dan önce de gerekebilir, admin paneli
  olmayan bir uca 404 ya da 501 alır ve bunu gösterir. (h) Başka bir sekme veritabanını tuttuğu için bekleyen açma ya da silme
  çağrıyı yapana bildirilir; web veri katmanı kullanıcıya öteki sekmeleri kapatmasını söyler.
  *`m3-search-query`* (birleşti): (i) 100.000 kapsam sınırı (P10) ret sınırı olarak kalır. Ölçüm (tanı amaçlı, paylaşılan
  makine): sınırdaki bir istek indeks çalışmadan önce yaklaşık 300 ms tutar (SQL'den yetki okuması 160 ms, mesh üzerinden istek
  141 ms; kapsam başına yaklaşık 3 µs), 1.000 üyelikte yaklaşık 3 ms. Çıkış ölçütünün p99'u üretecin üyelik dağılımıyla ölçülür;
  yaklaşık 10 bin üyeliğin üstündeki kullanıcı ölçütün "en üst üyelik dilimi ayrı raporlanır" sözüyle ayrı satırda raporlanır
  (`m3-measure`). Kapsam kimliklerinin mesh iletisinde ikili gönderilmesi o rapora göre sonra karar verilir; M3'te yapılmaz.
  (j) Onaylanan gözlenebilir seçimler: boş `cursor=` imleç yok sayılır; yinelenen `from` değerleri atılır ama 422 gönderilen
  sayıyı sayar; `after` ve `before` milisaniyeye yukarı yuvarlanır; sınır üyelikleri sayar; hazır arama düğümü yoksa 503 yetki
  okumasından sonra `QueryTimeoutMs` içinde gelir. (k) Mesh dinleyicisi api ya da search rolünde açılır; yayın ağına katılmak
  (`JoinsBroadcast`) ayrı kavramdır ve yalnız api düğümünündür. Özellik düzeyi kuralı "kendi düzeyinin altındaki eşi reddet"tir;
  sabit 3 olunca protokolün sözüyle aynıdır.
  *`m3-chat`* (bitti; `m3-message-data`'dan sonra aynı pencerede birleşir, çünkü silme o paketin partisini çağırır): (l) Kurum
  yöneticisinin mesaj kaldırması arşivlenmiş kanalda da çalışır (arşiv, uyum amaçlı kaldırmayı engellemez); protokolün cümlesi
  ve partinin koşulu `m3-admin-followups`'ta. (m) Tepki ayrıntısı ve denetim özeti uçlarında bozuk yol kimliği bütçeyi harcar ve
  bilinmeyen kimlik gibi 404 alır (P19 (c)'ye ek). (n) Tepki ayrıntısının imleci mesaja ve emojiye bağlıdır; başkasıyla 400.
  (o) Herkesi anmak her konuşma türünde admin rolü ister. (p) `IChatCommands.DeleteAsync`'in dondurulmuş açıklaması M3 sırasına
  göre düzeltilir (birleştirmede lider): K5 seçeneği yalnız moderatör olmayana ve mesaj denetiminden sonra uygulanır; hub
  seçeneğe bakıp kısa devre yapmaz. (q) Rol karşılaştırmasının üç kuralı `Authz`'un açıklamasındadır ve SQL partileri onu yeniden
  yazar (hakem `ConversationRuleTableTests`); C#'ta ikinci bir kopya gerekirse karşılaştırma Core'a, gereksinim kaydının yanına
  taşınır.
  *`m3-users`* (birleşti): (r) Kişi araması her düğümde bellekteki dizinden yanıtlanır (50 bin kullanıcıda tuş başına p99
  yaklaşık 0,1 ms; SQL'e en çok 5 sn'de bir denetim sorgusu, değişiklik varsa yeniden yükleme). Arama SQL'in en çok birkaç saniye
  gerisinde olabilir, `resolve` hiç gecikmez; protokole yazılır. Denetim başarısız olursa arama 503 döner (1 sn geri çekilme);
  doğrulanmamış dizinden yanıt verilmez. (s) Ad katlamadan önce NFC uygulanır (sunucunun `NameFolding`'i, istemcinin `foldName`'i,
  protokolün cümlesi, iki yanın eşlik testi). (t) Botlar kişi aramasında çıkmaz; `resolve` onları döndürür. (u) `upn`'i olmayan
  yerel hesap oturum adıyla aranmaz, yalnız görünen adıyla. (v) `m3-integration`'ın tohumlayıcısı kullanıcı yazdıktan sonra
  `SqlUserDirectory.Invalidate()` çağırır. (s) ve (t) küçük bir işle yapıldı (birleşti). O iş denetim sorgusunda bir açık buldu:
  eski parmak izi doğrusaldı, aynı denetim aralığında yapılan iki değişiklik (örneğin birlikte devre dışı bırakılan iki kullanıcı)
  birbirini götürüyordu. Yeni parmak izi satır başına gerçek bir özetin toplamıdır (şema değişmedi); bedeli 50 bin kullanıcıda
  denetim başına yaklaşık 90–100 ms'dir (önce 12 ms; düğüm başına en çok 5 sn'de bir, yalnız arama gelirken). Kişi seçicide
  takılma görülürse denetim arka plana alınır (arama o sırada eldeki dizinden yanıtlanır).
  *`m3-search-index`* (bitti): (w) Silinen ya da düzenlenen mesajın eski metni indeks dosyalarından en geç 7 günde çıkar (T9'un
  istediği sınır; varsayılan, seçenekle değişir): arama düğümü silme içeren kesimleri belirli aralıkla yeniden yazar (zaman
  sırasını bozmayan birleştirme), `docs/operations.md`'ye yazılır, maliyeti ölçülür. (x) K9'un kutusu: "gün" UTC günüdür; "tam
  eşleşme" katlanmış biçimin eşitliğidir; yazım hatası toleransı yalnız kısa kalan ilk sayfada denenir (1 düzeltme, 8 ve daha çok
  harfli köklerde 2, ilk harf aynı, en çok 8 seçenek); tırnak içindeki tek sözcük yalnız tam biçimiyle eşleşir (kök ve yazım
  hatası yok); alıntı 200 birimdir ve ilk vurgudan 40 birim önce başlar. (y) Yazım hatası seçenekleri bütün indeksin sözcük
  sıklığına göre seçilir (başkalarının yazım hataları yerine gerçek sözcükler gelsin diye); sonuçlar her zaman erişim süzgecinden
  geçtiği için kabul edilir; seçenekler her sayfada yeniden hesaplanır. (z) Arama imleci `q`, `from`, `after` ve `before`'a
  bağlıdır, `in`'e bağlı değildir; protokolün cümlesi buna göre daraltılır. (aa) Sorgu süresi ölçüsüne `failed` sonucu eklenir
  (Core'a ek); biçimi uyuşmayan indeks yeniden kurulur. (w)–(aa) ve süzgeç biçimini seçen sabitler, arama ölçümünün ikinci adımı
  aşağıdaki pakette yapılır.
  *`m3-search-node`* (bitti; `main`'e `m3-search-join` ile girer): (ab) Arama rolü olan bir düğüm artık kayıtlı bir indeks motoru
  bulur ve varsayılan indeks klasörü ProgramData altındadır: hiçbir test sunucusu ve hiçbir araç kendi geçici klasörü dışında
  indeks kurmaz; aramayla ilgisi olmayan test arama beslemesi çalıştırmaz. Bu sağlanmadan düğüm paketi `main`'e girmez.
  `/readyz`'nin üretimdeki anlamı değişmez: istemciye hizmet veren düğümde indeks hazır değilken Degraded (200) doğrudur.
  (ac) Yeniden kurma taraması bu dalgada hız sınırsız kalır; `m3-measure`'ın yeniden kurma sırasındaki yük koşusu, saniyede
  satır sınırı seçeneği gerekip gerekmediğine karar verir. (ad) Arama düğümlerinde düğüm kimliği sabitlenmez (hayalet durum
  satırı başka yoldan giderildi). (ae) Değişiklik okumasında imleç ilk eksik kimliği geçmez, ötesindeki satırlar uygulanabilir
  (`docs/data-model.md`'nin sözü; Core'daki açıklama buna göre düzeltilir). (af) Başlangıçta, kuşak değişiminde ve yeniden
  kurmanın yakalama adımında son 15 dakikanın mesajları yeniden uygulanır (geç onaylanan satırı yakalamak için; düğüm o sırada
  hazır değildir). Bilinen sınır: 10 sn'den geç onaylanan ve sonrasında mesaj almayan sessiz bir konuşmadaki mesaj bir sonraki
  mesajla ya da yeniden kurmayla bulunur.
  *`m3-search-join`* (dalga 1'e eklenen paket): indeks, düğüm ve sorgu paketlerini ilk kez birlikte çalıştırır: uçtan uca testler
  (erişim, düzenleme ve silme gecikmesi, sorgular sürerken kuşak değişimi, biçim uyuşmazlığında yeniden kurma, hazır olmayan
  düğümde 503), (ab), (w)–(aa) ve (ae). Süzgeç biçimini seçen sabitler arama ölçümünün ikinci adımı bitince yeniden ele alınır.
  *`m3-message-data`* (birleşti; `m3-chat` aynı pencerede ardından birleşti): (ag) Paketin önce/sonra çifti geçersiz kaldı (altı
  koşunun beşinde üreteç gecikti: makine on paketle paylaşılıyordu) ve en kötü p99 yeni kodda daha yüksek göründü (gönderim 58'e
  karşı 45 ms). §6'nın "paket durur" kuralı burada birleştirmeyi durdurmaz, çünkü ölçüm bir şey söylemiyor; yerine dalga 1'in
  bütün sıcak yol değişiklikleri (mesaj verisi, sohbet kuralları, hub) birleşince makine boşken **tek** bir önce/sonra çifti
  koşulur: M2'nin kapanış yapısı ile dalga 1 sonrası `main`, üçer geçerli koşu, hem M2 biçimli veriyle hem her mesajında
  eksik tepki özeti olan uç veriyle. Geçmiş sayfasının ortancası kayarsa ilk bakılacak yer satır başına "benim tepkim"
  aramasıdır. (ah) Düzenleme ve tepki sonucu satırı COMMIT'ten önce, tutulan kilidin altında okunur (eşzamanlı yazar araya
  giremez); okuyucu partinin sonuna kadar tüketilmeden sonuç geçerli sayılmaz. (ai) Düzenlemenin "değişiklik yok" denetimi
  protokoldeki gibi `userIds`'i küme olarak karşılaştırır (`docs/data-model.md` düzeltildi). (aj) Silme, mesajın tepki
  satırlarını da siler; silinmiş mesajın tepki ayrıntısı boş sayfadır. (ak) Üye sayısının (P9) güncel tutulması üye kümesini
  değiştiren her ifadenin işidir (`m3-teams` yapıyor); "üyelik değişikliğinden sonra herkesi anma" testi `m3-integration`'dadır.
  *`m3-web-data`* (birleşti): (al) Web'de çevrimdışı açılış M3'te yoktur (sayfayı sunan sunucuya ulaşılamıyorsa sayfa da
  yüklenmez; servis işçisi yok); aynı kullanıcının yerel verisi K11 (d) gereği durur, çevrimdışı açılış masaüstü uygulamasının
  kilometre taşında ele alınır. (am) Kabuğa üç küçük ek (istemci motoru birleşince tek küçük pakette, `m3-web-followups`):
  oturum denetiminin sonucu veri katmanına verilir (ikinci istek kalkar); silinemeyen yerel veri oturum açma sayfasında
  söylenir; kendi hata bileşeni olan rotalardaki çizim hataları da raporlanır. Aynı paket, motorun gelmesiyle gereksizleşen iki
  geçici çözümü kaldırır. (an) İlk yükleme 162,5 kB (sınır 250); motor, IndexedDB ve hata bildirimi açılışta koşut yüklenen
  ayrı bir parçadır (81 kB). Tek etkin sekme: kilit hiç çalınmaz; "burada kullan" sıraya girer, etkin sekme motoru durdurup
  depoyu kapatınca devralır; oturum kapatılırken kilit sunucudaki oturum kapanana kadar bırakılmaz.
  *`m3-hub`* (birleşti): (ao) P18 (h) kapandı; hub'ın bugünkü davranışı sözleşme olur: çıkış kuyruğunun tamamı boşaltıldığında
  sırada bekleyen yanıtlar da (`Ack`, `Error`, `Pong`, henüz gitmediyse `Welcome` ve `ReplayComplete`) düşer; yanıtı düşen istek
  istemcinin yanıt zaman aşımıyla sonuçlanır ve olağan yeniden deneme işler. Oynatma sürerken tam taşma olursa
  `ResyncRequired{full}`'dan sonra `ReplayComplete` gelebilir (imleçleri kural 2 gereği geçersizdir) ya da hiç gelmeyebilir;
  istemci `ResyncRequired{full}` aldığında o bağlantıdaki oynatmayı bitmiş sayar. Protokolün cümleleri ve sahte sunucunun
  uyumu küçük bir işte (`m3-hub-followups`). (ap) Üye listesi okunamadığı için yapılan yeniden eşitleme kendi nedeniyle
  sayılır (`member_load_failed`; kapalı küme dokuz neden olur); kalıcı bir ipucunun üye listesi okunamazsa konuşmanın yeniden
  eşitlenmesi kalır. (aq) Hub'ın yayılım çifti de geçersizdi (makine paylaşımı): (ag)'deki tek çift yayılımı da kapsar.
  (ar) `TeamUpdated` çıkış düğümünde, mesh'e yayından önce takım başına birleştirilir (ilk değişiklik hemen, sonra pencere
  başına en çok bir birleşik yayın); ipuçları görünürlük sınırına bakmadan bütün üyelere gider (mesaj adı taşımazlar).
  Sözleşme sunucusu akışlar için `TeamUpdatedWindowMs=0` kullanır (`m3-integration`).
  *`m3-teams`* (birleşti): (as) Kanalın ya da grubun sahipliği devredildiğinde (sahip ayrılır, takımdan çıkarılır ya da
  yönetici çıkarır) devralan üye kendi bağlantılarında `ConversationUpdated` alır (ayar değişikliğinin kullandığı yol); öteki
  üyeler yeni sahibi üye listesini yeniden okuyunca öğrenir. M2'nin grup devri de aynı kurala girer. (at) Açıklama ve konu
  protokolün dediği gibi 1.000 kod noktası tutar: sütunlar yeni bir geçişle genişletilir (yalnız uzunluk artışı), sunucudaki
  1.024 birimlik ret kalkar. (au) Takım oluşturmanın yineleme anahtarı `teams.slug`'da durmaz: Genel kanalın konuşma satırında
  durur (grup ve kanalda olduğu gibi); `slug` federasyon anlam verene kadar takımın kimliğini taşır. Aynı oluşturucunun başka
  bir şey için kullandığı `requestId` takımda da kanalda da 404 alır. (av) (c)'yi düzeltir: kurum yöneticisi bir kanalın
  kayıtlı sahibini kanaldan çıkarabilir (Genel dışında), sahiplik en eski üyeye geçer; "sahip değiştir" ucu yine yoktur.
  (aw) Takım üye listesi kanonik kimlik sırasında kalır (50 bin üyede sayfa başına 20–30 ms; sık kullanılan bir yol değil;
  SQL'in kimlik sırasını protokole taşımaktan iyidir). (ax) Ayar yazımı ne takım ne konuşma satırını kilitler (yalnız
  çağıranın üye satırı). Üye yoksa ve son sahip ayrıldıysa takım sahipsiz ve üyesiz kalır; yönetici sahip atar.
  (as), (at), (au) ile (a), (b), (d), (l), (ak) tek pakette yapılır: `m3-admin-followups` (başladı).
  *`m3-ops`* (birleşti): (ay) `yanki.chat.command_duration` ve `yanki.data.call_duration` ölçü aletleri üretilmez (gönderim
  yoluna sarmalayıcı koymak aynı sayıyı ikinci kez ölçerdi); yerine `/sync`, geçmiş sayfası, değişiklik sayfası ve arama için,
  web sunucusunun zaten istek başına kaydettiği süreden rotaya göre ayrı dakikalık seriler tutulur. (az) P18 (a)'yı düzeltir:
  kayıp denetimi raporundaki "son görülme" ilk görülme ile son bitirme bildiriminin geç olanıdır (özet isteğinin zamanı için
  sütun yok). Günün satırını ilk başarılı `/sync`'in yanında özet isteği ve bitirme bildirimi de doğurur (gece yarısını
  WebSocket'te geçen oturum için; P17 (c)'ye ek); o gün ne eşitleyen ne denetleyen oturumun satırı olmaz. (ba) Mesh döngüsünün
  hatası da süreci başarısızlık koduyla (4) bitirir: Core'da küçük bir hata bayrağı. Servis kurulumundaki `failureflag` ve
  gerçek serviste kodun doğrulanması `m3-pilot`'tadır. (bb) Ölü ve iptal edilmiş işler 30 gün sonra silinir (bugün hiç
  silinmiyor); başarıyla bitenler 7 gün. (bc) Ölçü toplamanın bedeli: ölçüm başına yaklaşık 52 ns (mikro ölçüm); paketin
  önce/sonra çifti geçersizdi. (ag)'deki tek çift dinleyici açıkken koşar; kayma görülürse ilk ayrıştırma dinleyiciyi kapatıp
  yinelemektir. (ay), (ba), (bb) ve belgelerdeki (az) `m3-admin-followups`'tadır.
  *`m3-client-engine`* (birleşti): (bd) Mention sayacında taban seçimi: ikinci bileşen eşitse **sıfırlama noktası** kazanır
  (protokol "eşitse `/sync`'inki" diyordu; iki sırada da yanlıştı: taze bir `/sync` o noktada zaten 0 taşır, sıfırlamadan önce
  hesaplanmış bir `/sync` eski sayıyı geri getirmemelidir; bugün sessiz bir konuşmayı sonuna kadar okuyan kullanıcının rozeti
  sonraki `/sync`'e kadar kalıyordu). (be) Kalıcı hatayla sonuçlanan düzenleme, silme ve tepki işlemi kuyruktan çıkar
  (protokolün T14 kural 5'i geçerlidir); uygulama `operationFailed`'la öğrenir, mesaj sunucudaki hâline döner. Başarısız
  gönderim M2'deki gibi kalır. Ayrı bir "hatayı kapat" çağrısı gerekmez. (bf) P19 (f) geçerlidir: okunmamış sayısının
  dışlamaları yalnız kesintisiz pencerede tutulan mesajları sayar; kopuk aralık ve thread sayfası sayıyı değiştirmez.
  (bg) `createChatClient` bütçesi 34 kB gzip'tir (M2 motoru için 25'ti; M3 motoru 31,6 kB; web'de bağlayıcı kapı ilk
  yüklemenin 250 kB'sidir ve motor tembel parçadır). (bh) Sahte sunucular gerçek sunucu gibi konuşur: bilinmeyen hata kodu ve
  mesaj türü adla gönderilir (sunucu enum adını yazar; motorun incelemesi tam bu yüzden bir hata buldu), edilgen sahte sunucu
  M3 istemci çerçevelerini tanır. (bi) Kabul edilen sınır: onaylanmış bir gönderime `clientMsgId` ile verilen başvuru en yeni
  500 mesaj içinde aranır; bulunamazsa işlem kuyruğa girmez ve `operationFailed` `NOT_FOUND` verir.
  (bd)–(bf), (bh) ve taşma sözleşmesinin (ao) motorla sınanması `m3-engine-followups`'ta; kabuktaki ekler (am)
  `m3-web-followups`'ta.
  *`m3-web-nav`* (birleşti): (bj) Sekme başlığındaki sayaç bildirim düzeyine uyar: konuşma, sessize alınmamışsa ve düzeyi
  "hepsi" ise ya da düzeyi "anmalar" olup anma sayacı sıfırdan büyükse (ya da herkese seslenme göstergesi yanıyorsa) sayılır;
  "hiçbiri" düzeyinde sayılmaz. Kural ortak kancadadır (`useUnreadConversationCount`). (bk) Bildirim tercihi (açık/kapalı ve
  içerik) tarayıcıda **kullanıcı başına** tutulur ve varsayılanı kapalıdır; oturum kapanınca ya da iptal edilince gösterilmiş
  bildirimler kapatılır (ortak bilgisayarda bir sonraki kullanıcı öncekinin tercihini ve bildirimlerini devralmaz, K11 (d)'nin
  ruhu). Dil ve tema tarayıcı başına kalır. (bl) Mention belirtecinin çizimi için uygulamada tek kural olur: zaman
  çizelgesinin ayrıştırıcısı özelliklerin dışına taşınır, liste satırı ve bildirim metni ondan türetilir. (bm) Sohbet rotası
  (`/chat/$conversationId`) gezinme paketinde yer tutucuyla tanımlıdır; zaman çizelgesi birleşince yönlendiricide ona bağlanır
  (özellikler birbirini içe aktaramaz). Dizin kaydında unvan ve birim yoktur (protokol ad, UPN ve etkinlik döndürür); kişi
  seçici bunlarla yetinir. (bj)–(bm) iki ekran paketi birleşince tek küçük işte yapılır (`m3-web-stitch`).
  *`m3-search-join`* (birleşti; `m3-search-node` onunla girdi): (bn) Ortak test sunucuları ve akış sunucusu arama rolü olmadan
  çalışır (api, worker, push-relay) ve indeks klasörleri geçici klasördedir; arama testi kendi düğümünü kurar. `search_wire`
  akışı için akış sunucusuna arama rolünü `m3-integration` verir. (bo) Silinen metnin temizliği: silme içeren her kesim tek
  başına yeniden yazılır (zaman sırası korunur, kesim büyümez), kesim başına bir birleştirme ve her kesimden sonra commit;
  besleme geçiş boyunca çalışır (inceleme, bütün kesimlerin birden sıraya konmasının beslemeyi 13 sn durdurduğunu ölçtü;
  düzeltildi: en yavaş uygulama 110 ms). Ölçüm (tanı): 1 milyon belge 5–6 sn, 3 milyon 20 sn; 500 milyonda geçiş başına tahmini
  45–60 dk, haftada bir; kesin sayı `m3-measure`'da. Başarısız ya da yarım kalan geçiş bir "öncü süre" (en az 1 saat) beklemeden
  yeniden denenmez. Birleştirme zamanlayıcısının sırası 2'den 3'e çıktı (kabul; uygulama gecikmesini `m3-measure` doğrular).
  (bp) Kuşak değişimi sırasında indeksi kapanan sorgu yeni indekste yeniden koşar (en çok 3 deneme; 3.629 sorguda 0 hata).
  Açılamayan ya da biçimi uyuşmayan indeks yeniden kurulur. (bq) Başlangıç bedeli: 15 dakikalık yeniden uygulama 700 mesaj/sn
  hızında 48 sn hazır olmama demektir (200 mesaj/sn'de yaklaşık 15 sn); kabul. (br) Düzenleme ve silme gecikmesi mesh üzerinden
  0,2–0,3 sn ölçüldü (hedef 2 sn), ama test değişiklik satırlarını elle yazıyordu; ürünün partileriyle sınamak
  `m3-integration`'dadır. Süzgeç biçimi sabitleri yeniden ölçüldü (iki seçim iyileşti); 500 milyonluk ölçüm bitince bir daha
  bakılır.
  *`m3-web-followups`* (birleşti): (am) yapıldı. Sayfa yüklenirken oturum ucuna tek istek gider; silinemeyen yerel veri oturum
  açma sayfasında söylenir (borç bir sonraki oturum açmada ödenir); çizim hataları yönlendiricinin ortak yakalayıcısından
  raporlanır, bu yüzden özellik rotaları kendi `onCatch`'ini koymaz.
  *`m3-admin-followups`* (birleşti): (a), (b), (d), (l), (ak), (as)–(av), (ay)–(bb) yapıldı. Yeni admin ucu
  `GET /api/v1/admin/teams/{teamId}/members` (kanal için `channelId`; özel kanalda 403, üye satırı okunmaz); kayıp denetimi
  raporu oturum kimliğiyle sayfalanır; yeni geçiş `M3TextLengths` (açıklama ve konu 2.000 birim, yalnız uzunluk artışı);
  dört sıcak rota serisi dinleyicinin istek başına bedelini 24–30 ns'den 62–78 ns'ye çıkardı (mikro ölçüm). Paketin durduğu üç
  nokta karara bağlandı ve `m3-integration`'a verildi: (bs) M2 grubunun devralanı da `ConversationUpdated` alır
  (`group_lifecycle` akışının adımı, grup çıkarma yolu, referans sunucu ve protokolün "kanalın ya da grubun" sözü birlikte
  değişir). (bt) WebSocket'ten gelen moderatör silmesi de denetim satırına istemci adresini yazar: bağlantı sözleşmesine adres
  eklenir, silme komutu taşır. (bu) Oluşturucunun başka bir tür için kullandığı oluşturma anahtarı grupta da 404 alır (M2
  o konuşmayı döndürüyordu); protokolün üç yerine birer cümle.
  **Dalga 1'in sunucu yanı tamamdır; düğüm özellik düzeyi 3'ü duyurur (2026-12-01).**
  *`m3-web-chat`* (birleşti): (bv) Zaman çizelgesi ve yazma alanı `main`'dedir; rota ağacı gezinme paketinindir ve iki
  paketi tek ekranda `m3-web-stitch` birleştirir ((bj)–(bm) ile birlikte). (bw) Uzak bir ilk okunmamış mesaja ya da bir `seq`'e
  sayfa sayfa gidilmez: pencerenin dışındaki hedef `loadAround` ile çevresiyle yüklenir; binlerce okunmamışı olan konuşma
  geçiş bütçesinde açılır ve binlerce satırlık pencere bırakmaz. (bx) Ana zaman çizelgesi yalnız kökleri gösterir (T1);
  süzme ortak zaman çizelgesi penceresindedir. (by) Taslaklar kullanıcının yerel verisidir: kullanıcının kendi yerel deposuna
  taşınır ve yerel veriyi silen her yol onları da siler. (bz) Ölçüm (tanı; Edge, paylaşılan makine): yukarı kaydırırken zıplama
  yerel hızda 0 piksel (ön çalışmanın ayarlarıyla 218'di); HTML'in gelişinden ilk satıra 255 ms; konuşma geçişi 21 ms;
  100 binlik kanalın açılışı 22 ms. 4× işlemci kısıtlamasında zıplama kapanmadı (yaklaşık 350 piksel) ve uygulamanın kendi
  soğuk açılışı yaklaşık 1 sn'dir: kapı yerel hızdadır (§6), 4× değerleri kayıtlıdır ve satırlar ağırlaşınca (`m3-web-features`)
  yeniden bakılır. Soğuk açılıştaki ikili dağılım tarayıcının süreç başlatmasıdır (sayfa isteğinden önce yaklaşık 950 ms);
  `m3-measure` soğuk açılışı HTML'in gelişinden sayar. (ca) Ölçüm aracı (`clients/tools/web-perf`) kilit dosyası açılınca
  (`m3-quality`) çalışma alanı paketi olur.
  *Motorun ek paketinde bir kaza (2026-12-01):* liderin bir akış içinde çalışan mühendise gönderdiği mesaj aynı mühendisin
  ikinci bir kopyasını aynı çalışma klasöründe başlattı; ilk kopya yabancı değişiklikleri görünce commit etmeden durdu. İş
  kaybı yok: kopya durduruldu, klasör bir mühendise devredildi (devralma, inceleme, düzeltme). Kural: akış içindeki ajana
  mesaj gönderilmez. Aynı sırada `main`'de yakınsama testinin iki tohumu kırıldı (okuma imleci; dolgu sonrası kayıp denetimi
  uyuşmazlığı); ikisi de o paketin işidir ve sabit sınama olarak kalır.
  *`m3-engine-followups`* (birleşti): (bd)–(bf), (bh) ve (ao)'nun motorla sınanması yapıldı; iki tohum düzeltildi ve sabit
  sınama oldu (özellik düzeyi 2'ye dönmüş düğümün `parentId`'siz yeniden gönderdiği kendi yanıtı kök sayılıp okuma imlecini
  oynatıyordu; geçmişsiz çıkarılıp eklenen üyede kayıp denetimi yanlış uyuşmazlık bildiriyordu). İncelemeden çıkan kararlar:
  (cb) Sunucuya ulaşmamış okumayı **motor** onarır (uygulama değil): `/sync` satırındaki okuma imleci yerel imlecin
  altındaysa motor okumayı yeniden gönderir; yakınsama testindeki "uygulama yeniden okur" döngüsü kalkar ve test onarımı
  yargılar. (cc) Kayıp denetimi, yetişmişken fark bulursa bildirmeden önce koşu başına en çok bir kez motor üzerinden `/sync`
  bekler (görünürlük sınırını istemci yalnız `/sync`'ten öğrenir); bu olağan bir `/sync`'tir, özet bütçesinin dışındadır;
  protokolün T12 bölümüne cümlesi yazılır. (cd) `failedOperations` başarısız gönderimleri sayar; sunucunun sözleşme
  açıklamaları ve OpenAPI buna göre düzeltilir. Eski motorun `failed` durumunda sakladığı işlemler açılışta silinir.
  (cb)–(cd) küçük bir işte yapıldı (`m3-engine-heal`, birleşti): onarım `/sync` satırı başına bir karşılaştırmadır; test,
  onarım kapatılınca üç koşuda kırılıyor.
  *`m3-integration`* (dalga 2; birleşti): sözleşmenin sunucuda koşabilen 48 akışının tamamı (27 M2, 21 M3) gerçek bileşim
  kökünde, SQL üzerinde geçer; atlanan yalnız istemciye özgü 10 akıştır (onları istemci çekirdeğinin düzeneği koşar).
  (bs), (bt), (bu) yapıldı. (ce) T15'in dondurma düzeneği vardır: `api/fixtures/v1.lock.json` akışları, protoyu, OpenAPI
  belgesini, emoji kümesini ve denetim vektörlerini özetleriyle tutar; dondurulmuş bir dosya bilerek değişince kilit ayrı bir
  commit'te güncellenir (komut `CLAUDE.md`'de). Kilidin dışında bırakılan dört akış uygulamaya özgüdür
  (`internal_sequencer_gap_fill` ve oynatmayı durduran üç akış); liste onaylandı. v1'e kadar kilit bir tuzak telidir, donma
  değil. (cf) Düzeneğin TypeScript yarısı (dondurulmuş istemci akışlarının gerçekten koşulduğunun denetimi) küçük bir işte
  eklenir. (cg) Hız seçeneklerinin alt sınırları 0,001'e iner (yönetim yazmaları ve konuşma oluşturma; akış koşucusundaki
  yükseltme kalkar): sözleşmenin akışı sunucuda kendi değeriyle koşar. (ch) Grubun devralanına giden ipucu, sahibi çıkaran
  `MembershipChanged`'dan önce de gelebilir (ipuçları sırasızdır); akış adımı sırasız yazıldı.
  (cf) ve (cg) küçük bir işte yapıldı (`m3-small`, birleşti): dondurulmuş, yalnız istemcide koşan on akışın o koşuda sonuna
  kadar koştuğunu istemci çekirdeğinin testi denetler; `serve` kapanırken gürültü üretmez (çıkış kodu host durmadan önce
  alınan izleyiciden okunur); M2'nin gerçek zamanlı seçenekleri yapılandırma belgesindedir. (ci) Gönderim hızının alt sınırı
  0,01'de kalır: akışın değeri sınırın kendisidir, daha küçüğünü isteyen bir akış açılışta açıkça durur.
  *`m3-web-stitch`* (birleşti): liste ve konuşma tek ekranda ve tek rotadadır (`/chat/$conversationId?seq=`; sağ bölme K3'ün
  thread'i için boştur); ileti biçiminin tek çözümleyicisi ve tek çizicisi vardır; zaman çizelgesi penceresi yalnız kökleri
  tutar, yaklaşık 200 satırla sınırlıdır ve hedefinin çevresi okunarak yerleştirilir (ilk okunmamış, `seq`'e atlama, kökü
  cihazda olmayan yanıt); taslaklar kullanıcının yerel deposundadır. İlk yük 220 kB'tır (kapı 250): dalga 2'nin her yeni
  ekranı ilk kullanımda yüklenir. Kararlar: (cj) 4× işlemci kısıtındaki gerilemeler kayda geçer, kapı doğal hızdadır (yukarı
  kaydırmada zıplama 396 px, belge → ilk satır 1552 ms; doğal hızda 0 px ve 364 ms); satırlar tepki ve thread özetiyle
  ağırlaşınca `m3-web-features` yeniden ölçer, kapanış kaydı `m3-measure`'ındır. (ck) "Liste eşitlendi" işareti başarısız bir
  `/sync`'i de sayıyordu (bilinmeyen konuşmaya giden bağlantı "bulunamadı" diyebiliyordu): çekirdek, bu istemcinin ömründe bir
  `/sync`'in uygulandığını söyler (tek eklemeli alan); çözümlenmemiş ad bir ad gibi okunan sözcükle beklemez; liste dün için
  "Dün" der. Üçü küçük bir iştedir (`m3-first-screens`). (cl) Ekranda olmayan bir tarayıcı bölmesinde süre ölçülmez (saniyede
  yaklaşık bir kare çizer, sanal liste kare bekler; lider bir konuşmanın açılışını böyle 3–4 sn sandı, istek 8–20 ms'de gidip
  geliyordu): hız yalnız `clients/tools/web-perf` ile, gerçek tarayıcıda yargılanır.
  *`m3-first-screens`* (birleşti): (ck) yapıldı. (cm) İstemci çekirdeğinin dondurulmuş tiplerine iki ekleme kabul edildi:
  `ChatState.listSynced` ve motorun `synced` olayı (bir `/sync` yanıtlandı ve uygulandı; kalıcı değildir, başka kullanıcı
  oturum açınca sıfırlanır). `/sync` başarısız oldukça bilinmeyen konuşmaya giden bağlantı "bulunamadı" demez, "Konuşma
  yükleniyor" der ve kabuğun bağlantı göstergesi durumu söyler; ayrı bir "hâlâ deniyor" durumu M3'te eklenmez. (cn) Adlar:
  cihazda saklanan adlar kabuk gösterilmeden önce okunur, ilk yükte görünen satırların adları tek istekte sorulur, yoldaki ad
  sessiz bir yer tutucudur (ekran okuyucuya "Ad yükleniyor"), çözümlenemeyen kullanıcı "Bilinmeyen kullanıcı"dır; satırın son
  mesajındaki bahsetmenin adı hiç sorulmuyordu, düzeltildi.
  *`m3-web-teams-search-admin`* (dalga 2; birleşti): takımlar ve kanallar (ağaç, kanal tarayıcısı, üyeler, roller, oluşturma,
  arşiv; denetimlerin kuralı tek modülde), arama (yazılan süzgeçler ve denetimleri, imleçle sayfalama, mesaja atlama,
  her yerden kısayol) ve admin panelinin on ekranı (tembel parça) vardır; ilk yük 222 kB'tır. Kararlar: (co) Özellik düzeyi
  3'ün altında takım ve arama bölümleri nedenini söyleyen bir şeritle kapalıdır; admin paneli kapının dışındadır (P20 (g)) ve
  düğümün vermediği veri için ekran bunu söyler: kabul. (cp) Kanal bugün `/chat/<id>`'de açılır ve takım ağacının yerine
  sohbet listesi gelir; K3'ün üç bölmesi ağacın yerinde kalmasını ister: takım bölümünün altında konuşma ekranını gösteren bir
  yol, `m3-web-features` birleşince küçük bir işte eklenir (`m3-web-join`). Aynı iş admin panelinin mesaj bağlantısını tek
  çözümleyiciyle okumasını sağlar (geçici okuyucu kalkar). (cq) Paneldeki kişi seçici yalnız etkin kullanıcıları bulur (dizin
  aramasının kuralı): devre dışı bir kullanıcı seçilemez; oturumlarını dizin eşitlemesi zaten sonlandırır, sınır kayda geçer.
  (cr) Sahip atandıktan sonra panel takımı yeniden okuyamaz (tek takım okuması yoktur); üye sayısı listeye dönülene kadar bir
  eksik görünebilir: admin API'si bunun için genişletilmez. (cs) Yenilenen sayfalı liste gösterdiği sayfa kadar okuma yapar
  (kanal tarayıcısında dakikada en çok on): kabul.
  *`m3-web-features`* (dalga 2; birleşti): satırın eylemleri (tepki, thread'de yanıt, düzenleme, silme ya da moderatör
  kaldırması, kim tepki verdi, bağlantıyı kopyala), tepki rozetleri, kökte thread özeti, yan bölmede thread paneli
  (`?thread=`; yeniden yüklemede kalır, okundu göndermez), yazarken `@` seçicisi (düz yazma alanında; TipTap kullanılmadı,
  bağımlılık eklenmedi), Etkinlik görünümü vardır; ilk yük 231 kB'tır. Mesaj bağlantısının biçimi
  `<köken>/chat/<konuşma>?seq=<seq>&message=<mesaj>`'dır. Kararlar: (ct) *P19 (g) değişir:* etkin özellik düzeyi ilk
  `Welcome`'a kadar 0 sayılıyordu; her yeniden yüklemede ve çevrimdışıyken M3 denetimleri gizleniyor, neden olarak da yanlış
  bir cümle ("sunucu güncellenince") gösteriliyordu. İstemci son `Welcome`'ın düzeyini kullanıcı için cihazda saklar ve bir
  sonraki `Welcome`'a kadar onu kullanır; saklanan yoksa düzey "bilinmiyor"dur, "düşük" değil; neden cümlesi yalnız düğüm
  gerçekten düşük bir düzey duyurduğunda gösterilir. Kapı yine tektir ve çekirdektedir (`m3-web-join`). (cu) Satırların
  ağırlaşması: inceleme satır başına iki depo aboneliği buldu, düzeltme bunları listeye taşıdı; önce/sonra çifti düzey 3'te
  okunur, doğal hızda fark edilir bir gerileme kalırsa nedeni profille bulunur (`m3-web-join`); 4× değerleri kayıttır.
  (cv) Arşivli konuşmada silme ve moderatör kaldırması menüde sunulmaz (sunucu zaten reddeder; yalnız admin API'sinin
  kaldırması arşivi aşar, P20 (l)). (cw) Taslak, yazma alanının kendi metnidir (seçilmiş bahsetmeler etiketleriyle);
  kullanıcının elle yazdığı belirteç biçimli metin bahsetmeye dönüşmez.
  *`m3-quality` adım A ve `m3-web-fixes1`* (birleşti: yalnız düzeltmeler; akışlar adım B'den sonra birleşir): ilk on beş
  uçtan uca akış dört kusur buldu ve dördü düzeltildi: (cx) taslak, sayfa gizlenince ya da terk edilince hemen yazılır
  (`pagehide`'da başlayan yazmanın bitmesi her tarayıcıda güvence değildir; taslak yine yalnız kullanıcının yerel deposunda
  durur); (cy) metin alanı olan pencere odağı o alana verir (kit); (cz) bildirim, konuşmanın satırı cihaza gelmeden türünü
  tahmin etmez: satırı en çok 5 sn bekler, gelmezse iki tür için de doğru olan biçimi kullanır; (da) yerel deposu yeni bir
  sürümce kapatılan eski sekme bunu söyler ve yeniden yüklemeyi önerir, motor durur, hiçbir şey sıraya alınmış gibi
  gösterilmez (depolamanın eklemeli işareti `onVersionChange`).
  *`m3-web-join`* (dalga 2; birleşti): (cp), (ct), (cu) yapıldı. Düzey kullanıcı başına tek kayıtla saklanır (duyurulan düzey);
  `ChatState.featureLevelKnown` eklendi (eklemeli), M3 denetimleri `useM3Gate` ile çizilir (açık, bilinmiyor, kapalı);
  kuyruktaki M3 işlemleri yalnız kendi `Welcome`'ı 3 duyurmuş bağlantıda gider (kural 6 aynen); protokolün T8 cümlesi buna göre
  açıklandı. Takım bölümünden açılan kanal `/teams/channel/<id>`'dedir ve aynı konuşma ekranını gösterir. İlk yük 233,5 kB'tır.
  Kararlar: (db) *Atlama her tür konuşma için `/chat/<id>?seq=`'te kalır* (arama sonucu, Etkinlik, kopyalanan bağlantı): sohbet
  listesi kanalları da taşır; yalnız takım bölümünden açılan kanal takım yolunu kullanır. (dc) Satır maliyeti: düzey 3'te
  doğal hızda paketten önce ve sonra arasında fark edilir gerileme yoktur (ilk satır 425 → 393 ms, `seq`'e atlama 63 → 67 ms,
  yukarı kaydırmada zıplama 0 px; paylaşılan makine, tanıdır); 4× değerleri ölçüm aracının tablosundadır, kapanış kaydı
  `m3-measure`'ındır. (dd) Hatırlanan düzeyle takım ağacı bağlantı yokken "takımınız yok" demez (çevrimdışı der, bağlanınca
  okur); dizin, sayfa yüklemesinin ilk bağlantısı açılınca açılır. (de) Bilinen sınır: düzeyi geri alınmış bir düğüm, kendi
  `Welcome`'ından önce gelen bir M3 okumasına 404 verebilir; v1'den önce karışık sürüm desteklenmediği için (P1) kalır. (df)
  Açık küçük iş: kesintiden sonra ad önbelleği yeniden sormadan önce 30 sn'ye kadar bekleyebilir; bağlantı dönünce bekleme
  sıfırlanmalıdır.
  *`m3-quality`* (dalga 2; birleşti): web uygulamasının 28 uçtan uca akışı gerçek bir düğüme karşı, kurulu Edge'de koşar
  (yaklaşık 3 dk; kendi LocalDB örneği, üretim derlemesi ve üretimin içerik güvenliği politikası; ihlal akışı kırar; kayıp ve çift
  sunucunun geçmişiyle karşılaştırılır; hiçbir şey indirilmez). Liste `clients/apps/web/e2e/flows.md`'dedir, lider onayladı;
  gerçek tarayıcıda Negotiate, OIDC ve LDAP girişinin laboratuvar denetim listesi `lab-signin.md`'dir (koşulmadı; laboratuvar
  penceresi sahibindir). CI'da windows e2e işinde koşar. Bağımsız inceleme sekiz bulgu çıkardı (en önemlisi: okunmamışın
  sıfırlanmasını denetleyen adım hiçbir şeyi kanıtlamıyordu) ve düzeltildi. Kararlar: (dg) İçerik güvenliği politikasının
  tamamını sunucunun testi direktif direktif sabitler; akışların bekçisi betik kısmına ve ihlal olaylarına bakar. (dh) Son
  sahip ayrılırken kuralı görür (sahiplik en önce katılan üyeye geçer), devralanın adı gösterilmez: kararı sunucu verir. (di)
  Açık kusur: admin paneli dizini olmayan yerel kimlik kaynağında da "Şimdi eşitle"yi sunar (sunucu 404 verir); akışı
  işaretlidir, küçük bir işte düzeltilir. (dj) Eski sekme akışı depolamanın ikinci şema sürümü doğunca iki derlemeyle yeniden
  yazılır.
  *`m3-web-fixes2`* (birleşti): (dk) *Yeni bir kanalda aynı anda yazılan ilk mesajlardan biri yeniden yüklemeye kadar
  görünmüyordu.* Sunucu ve motor doğruydu (mesaj cihaza gelmiş ve saklanmıştı, boşluk yoktu); hata zaman çizelgesi
  penceresindeydi: değişiklikte yalnız en alt satırının üstünü yeniden okuyordu ve ilk yerleşme sırasında gelen değişikliği
  yutuyordu. İkisi de paylaşılan kancaların testiyle sabittir. Var olan bir sohbette ilki yalnız geciken mesajın altında satır
  yokken, ikincisi bir sonraki değişikliğe kadar süren bir gecikme olarak görülebilirdi. (dl) Taslak: giden sayfa taslakları
  sekmenin oturum deposuna da yazar; kopya kullanıcının yerel deposundaki bir jetona bağlıdır ve jeton yerel veriyle silinir.
  Başka sekmede oturum kapanırsa kopyanın metni o sekme uygulamaya dönene ya da kapanana kadar durur ama hiçbir yere geri
  yüklenemez: kabul (yerel verinin silinmesi de ancak uygulamanın kodu çalışınca olur). (dm) Bildirimin başlığı gönderenin adını
  konuşma satırının beklendiği aynı sınırda bekler; ad gelmezse başlık ürünün adıdır.
  *`m3-nodes-single`* (birleşti): (dn) Her düğüm, her rolde, kendi düğüm kaydını yazar (mesh açık bir `api` düğümünde mesh'in
  döngüsü, ötekilerde `NodeRecordService`); mesh dinleyicisi olmayan düğümün `grpc_port`'u 0'dır ve mesh, arama dizini ve
  `yanki doctor`'ın `mesh-peers` satırı böyle bir satırı atlar. Tek düğümlü kurulum (pilotun yapısı) admin panelinde listelenir.
  *`m3-pilot` adım A* (dalga 2; birleşti): pilot kılavuzu `docs/pilot.md`'dir (boş bir Windows Server'dan yirmi kişinin
  yazışmasına ve haftanın günlük işine); kurulum betiği ve MSI hizmetin hata bayrağını kurar (sıfırdan farklı çıkış kodu da
  yeniden başlatır) ve indeks klasörünü korumalı izinlerle açar; üçüncü taraf bildirimleri kilit dosyalarından üretilir
  (`scripts/gen-third-party-notices.mjs`; 53 NuGet, 143 npm paketi), ürünle birlikte kurulur ve CI'da denetlenir. Bu makineye
  hiçbir şey kurulmadı; gerçek hizmet kurulumunda görülmesi gerekenler MSI provasına yazıldı ve prova koşunca kanıtlanır.
  Kararlar: (do) *Web istemcisi kayıp denetimini hiç başlatmıyordu* (çekirdekte, sunucuda ve panelde vardı, çağıran yoktu;
  pilotun kanıtı üretilemezdi): veri katmanı denetimi zamanlar, raporun sonuç sütunu başarısız işlemi temiz saymaz ve yol bir
  uçtan uca akışla kanıtlanır (`m3-web-lossaudit`). (dp) Hata sonrası yeniden başlamayı kanıtlamak için varsayılanı kapalı bir
  tatbikat seçeneği eklenir (düğümü gerçek hata yolundan, 4 koduyla düşürür); MSI provası onu kullanır; `yanki config validate`
  M3 seçeneklerini de yazdırır ve çözülemeyen değerde yığın izi basmaz (`m3-fault-drill`). (dq) Lisansı karar bekleyen üç
  bağımlılık sahibe gider (Microsoft'un kendi koşullarıyla dağıtılan iki yerel bileşen, bir "Unlicense" paketi): sürüm etiketi
  ve kurum dışına MSI dağıtımı o karardan önce yapılmaz; kurum içi pilot için engel değildir. (dr) Hiçbir kaynağın içe
  aktarmadığı editör paketleri web manifestinden kaldırılır (bildirimi yaklaşık kırk paket şişiriyordu). (ds) Adım B (kurulum,
  hafta ve kaydı) sahibin yanıtlarını bekler: yer, katılımcılar, tarayıcılar; betikli seçenek (K2 (b)) seçilirse tahmin iki üç
  gün yazım ve bir gün denemedir.
  *`m3-web-fixes3`* (birleşti): (di) ve (df) yapıldı: "Şimdi eşitle" yalnız etkin bir dizin kaynağında sunulur; ad önbelleği
  bağlantı dönünce beklemeyi keser (yanıt verip reddeden sunucuda bekleme sürer).
  *`m3-web-fixes4`* (birleşti): bahsetme seçildikten hemen sonra yazılan tuş, imlecin gecikmeli yerleşmesi yüzünden yanlış
  yere düşüyordu (uçtan uca akış yakaladı); imleç artık metinle aynı çizimde yerleşir.
  *`m3-web-lossaudit`* (birleşti): (do) yapıldı. Web istemcisi denetimi oturum ve UTC günü başına bir kez koşar (liste
  eşitlendikten 1–3 sn sonra; açık kalan sekme gece yarısından sonra 00:05–01:05 UTC arasında; başarısız koşu büyüyen
  aralarla yeniden denenir; etkin olmayan, eskimiş ya da oturumsuz sekme susar), admin raporunun sonuç sütunu "Tamam,
  Tamamlanmadı, Uyuşmazlık, Kalıcı hatalı işlem" der ve bir uçtan uca akış yolu kanıtlar. Kararlar: (dv) *Satır, oturumun o
  günkü son durumunu gösterir:* başarısız gönderim sayısı değişince denetim 30 sn içinde yeniden koşar; aynı gün çözülen hata
  günü başarısız yapmaz, geç düşüp çözülmeyen yapar (§1.3 madde 8'in "kullanıcının çözmediği" sözüyle uyumlu); gece yarısından
  önceki son 30 sn'deki hata ertesi günün satırına düşer: kabul. (dw) *Denetim sunucuda kapalıyken de koşuyordu* (istemci
  kapalı olduğunu bilemiyordu; P17 (c)'nin "kapalıyken hiçbir yola iş eklemez" kuralı istemci yanından bozuluyordu):
  `ServerLimits`'e `loss_audit_enabled` alanı eklenir, düğüm seçeneğinden duyurur, çekirdek duyurulmamışsa denetlemez ve
  iptal edilen koşu tamamlanma bildirimi göndermez (`m3-lossaudit-flag`; sözleşme değişikliği, kilit ayrı commit'te).
  *`m3-lossaudit-flag`* (birleşti): (dw) yapıldı. Alan yalnız özellik düzeyi 3'ü duyuran `Welcome`'da doldurulur; istemci
  değeri sayfanın ömrü boyunca tutar (özellik düzeyinin tersine sayfa yüklemeleri arasında saklanmaz); koşu sırasında gelen
  bir `Welcome` duyuruyu geri çekerse koşu iptal gibi biter; iptal edilen koşudan sonra aynı aralık için ikinci bir uyuşmazlık
  bildirimi gidebilir (eksik saymaktansa fazla bildirmek seçildi). Kapalı denetimde `Welcome`'ın baytları değişmez.
  *`m3-fault-drill`* (birleşti): (dp) yapıldı (`Yanki:Operations:FaultDrillAfterSeconds`); MSI provası CI'ın msi işindedir.
  (dx) Hata ile duran düğüm hizmet yöneticisine 1067 (ERROR_PROCESS_ABORTED) bildirir, sürecin çıkış kodu 4 kalır: Sistem
  günlüğü "dosya açılamıyor" yerine "işlem beklenmedik biçimde sonlandı" der. (dy) Çözülemeyen yapılandırma değeri hiçbir
  komutta ve logda değeriyle birlikte yazılmaz (yanlış anahtara yazılmış bir sır olabilir).
  *Liderin bugünkü `main`'de gördükleri (2026-12-01), arama takip işine:* (dt) "vardiya" araması yalnız "var" geçen mesajı da
  getiriyor (kök bulucunun aşırı kırpması): kök alanının kuralı arama ön çalışmasının ikinci adımındaki "kök yok" ölçümleriyle
  birlikte karara bağlanır. (du) Arama kesiti biçim işaretlerini ham gösterir (`**`, `-`, `>`): kesit düz metne çevrilerek
  çizilir.
  *Arama ölçümünün ikinci adımı* (birleşti; `docs/m3-measurements.md` §2, 500M belge) *ve ürünün arama kodunun o kayıtla
  karşılaştırması (2026-12-01).* Bulunan: ürünün konuşmalardan yürüyen biçimi sayarak durmuyor ve her kapsamın geçmişini
  görünürlük sınırının altı dahil okuyor (seçim kuralı bu biçimi tam da seyrek köşede seçiyor: orada saniyeler); indeksi kimse
  ısıtmıyor ve zaman özetleri sorgu yolunda hesaplanıyor; okuyucu her besleme partisinde yeniden açılıyor. Kararlar:
  (dz) *Silinmiş mesaj indekste yer tutucu belge olarak kalır* (kimlik, konuşma, `seq`, zaman; metin, gövde ve gönderen yok;
  hiçbir sorgunun sonucu olamaz). Değişmez: her konuşmada her `seq`'in tam bir canlı belgesi vardır (besleme ve yeniden kurma
  metinsiz ve silinmiş satırları da yazar). Konuşmalardan yürüyen biçim bu değişmezle sayarak durur (ölçüm aracındaki biçim:
  kapsam başına kalan = son − sınır + 1, segmentin sonundan geriye büyüyen pencereler). Değişmez bozulursa (eksik belge) sayım
  tamamlanmaz: sorgu yavaşlar, sonucu doğru kalır. Kaydın öteki iki seçeneği (segment başına konuşma özeti, istekte silinmiş
  sayısı) düzenlemede yanlış ya da SQL'de pahalıdır. (ea) *Görünürlüğün üst sınırı:* mesaj bir isteğe, `seq`'i isteğin yetki
  okumasındaki son `seq`'i aşmıyorsa görünür; arama düğümü ayrıca konuşmada kesintisiz aranabilir kıldığı son `seq`'in üstünü
  o istekte dışarıda bırakır (gecikmenin parçası; canlı beslenen konuşmada sayımın tamamlanması buna bağlıdır). Kural bütün
  biçimlerde aynıdır; protokole yazıldı. (eb) *İki süzgeç biçimi* (P18 (f) değişti): terimden yürüyen ve konuşmalardan yürüyen;
  süzgeçten yürüyen biçim kalkar (500M'de hiçbir hücrede kararlı kazanmadı). Seçim kuralı kaydın iki biçimli kuralıdır ve
  sabitleri başlangıç değeridir: `m3-measure` ürünün 500M'lik indeksinde her biçimi zorlayarak (tanı seçeneği) sabitleri bir
  kez yeniden uydurur, kayıtlı koşuyu ondan sonra yapar. (ec) *P10 değişti: kapsam sınırı 100.000'den 20.000'e iner.* P18
  (f)'nin koşulu gerçekleşti: 100.000 kapsamda indeksten önce yaklaşık 300 ms (P20 (i)), indekste en iyi durumda 340 ms;
  20.000'de en kötü durum birkaç yüz ms'de kalır. 20.000'den çok üyeliği olan hesabın `in`'siz araması 422 alır. (ed) *VE
  sorgusuna iş sınırı M3'te konmaz:* bütün terimleri yaygın olan VE sorgusu 500M'de 0,15–1 sn'dir ve kayıtlı bir maliyettir
  (kısmi sonuç sözleşme ve arayüz değişikliğidir; M3 sonrasına). Sorgu döngüsü iptali aday okurken de denetler: `api`'nin
  bıraktığı sorgu arama düğümünde çalışmayı sürdürmez. Eşzamanlı sorgu sınırı da M3'te konmaz. (ee) *Isıtma ve zaman
  özetleri:* arama düğümü hazır olmadan önce (açılışta ve yeniden kurmanın yer değiştirmesinde) zaman özetlerini hesaplar,
  doc values ile terim dizinini bir kez okur (süresi seçenekle sınırlı: sınır dolunca düğüm yine hazır olur ve bunu loglar);
  yeni ve birleşmiş segmentin özeti hiçbir sorgu onu görmeden hesaplanır. Özetlerin segmentle birlikte saklanması, başlangıç
  süresi ölçülünce (P20 (bq)) karara bağlanır. (ef) *Okuyucu besleme partisinden bağımsız yenilenir*
  (`Yanki:Search:RefreshIntervalMs`, varsayılan 500; kayıt saniyede bir yenilemeyle ölçtü, gecikme satırı 2 sn'dir);
  `m3-measure` değeri gecikme ve sorgu p99'uyla birlikte kaydeder. (eg) *İndeks biçimi 2:* yer tutucu belge, normsuz metin
  alanları ve (ej)'nin kök kuralı; eski biçimli indeks bugünkü gibi reddedilir ve yeniden kurulur. Yoğun konuşma numarası ve
  ikili mesaj anahtarı M3'te yapılmaz (kazancı karışık ya da ölçülmedi, ölçüt onlara bağlı değil; v1'den önce tek bir biçim
  değişikliğinde birlikte ele alınır). Kök alanı konumlu kalır (K9'un öbek kuralı kökle eşleşmeyi ister). (eh) Yeniden kurma
  taramasına hız sınırı seçeneği eklenir (`Yanki:Search:RebuildRowsPerSecond`, varsayılan sınırsız); gerekip gerekmediğini
  P20 (ac)'nin koşusu gösterir. (ei) K9 kutusuna bir cümle: iki sayfa arasında düzenlenen mesaj eşleşme sınıfını değiştirirse
  imlecin öte yanına geçebilir. (ej) *Kök bulma* (dt): K9'un kabul edilmiş davranışı değişmez ("toplantıda" yazan
  "toplantı"yı bulur: iki yan da köke iner); aşırı kırpma `m3-search-stem`'de daraltılır. (ek) *Arama kesiti* (du): sunucunun
  kesiti ham metin kalır (K9 kutusu değişmez); istemci biçim işaretlerini göstermez, vurgular doğru sözcükte kalır
  (`m3-web-fixes5`; protokole yazıldı). (el) *Makine paylaşımı:* ölçüm sürerken öteki paketler derleme ve testlerini mantıksal
  işlemci 24–31'de koşturur; kayıtlı koşu makineyi bir bayrak dosyasıyla ayırır, o sırada öteki paketler derleme başlatmaz.
  (em) *Ölçüm sırası:* sıcak yolun kayıtlı kümesi (§1.3 madde 3) arama takip paketleri birleştikten sonraki `main`'de koşar
  (satır milestone'un kapandığı kodla ölçülür). Web bütçeleri betiğin kendi durağan sunucusu ve WebSocket vekiliyle kaydedilir
  (bütçeler istemci yanının satırlarıdır; gerçek düğüm yolunu akışlar kapsar) ve kayıtta öyle yazılır.
  *`m3-web-fixes5`* (birleşti): (ek) yapıldı; atlama penceresi sessiz ad yer tutucusunu kullanır. (en) İstemci, kesitin
  başının kesilip kesilmediğini K9'un pencere kuralından çıkarır (pencere ilk vurgudan 40 birim önce başlar): kural değişirse
  `snippet.ts`'teki sabit de değişir. 198–200 birimlik bütün bir gövdenin sonu pencere sonundan ayırt edilemez; sondaki tek
  `<` ya da `*` gösterilmez (kabul: tel biçimine "sonu kesildi" işareti eklenmez). (eo) Gönderimi başarısız olan metin yeni
  yazılanın üstüne konur, kullanıcı alandan ayrılmışsa taslağa geri yazılır; kullanıcı yerel yazma hata vermeden aynı
  konuşmaya dönmüşse yeni alan o taslağın üstüne yazabilir (kabul).
  *`m3-search-stem`* (birleşti): (ep) Kök bulucu ürüne gömülü bir korunan kök listesinde durur (yaklaşık 3.000 Türkçe yalın
  biçim, depoda yazıldı; dışarıdan dosya ya da paket yok); fiil ekleri yalnız listedeki bir fiil köküne kadar atılır; listenin
  tanımadığı sözcükte eski ad eki kırpıcısı çalışır. Kural adım saymaz, sözcük ve ekli biçimleri yine buluşur. Örnek listede
  (386 sözcük, 2.366 biçim): çakışan sözcük 53'ten 0'a, köküne ulaşan biçim 1.917'den 2.365'e. Çözümleme zinciri yavaşlamadı.
  K9 kutusunun "Çözümleme" cümlesi buna göre yazıldı. (eq) *Kabul edilen sınır:* listenin tanımadığı sözcüklerde geri çağırma
  eskisinden düşüktür (ayrı tutulan 116 sözcükte, kendi kökleri listeden çıkarılınca 446/595; eski kırpıcı 512/595): tanınmayan
  türemiş fiiller ("deployladım") öteki biçimleriyle buluşmaz. Kesinlik önce gelir (sonuçlar güne göre sıralı, yanlış kök
  eşleşmesi her günün içine girer); liste büyüdükçe kapanır. (er) *Açık kalan, küçük:* listede olmayan ve b/d/g ile biten
  yabancı sözcükler sertleşir ("id" → "it", "cloud" → "clout"): sık geçen teknik sözcükler listeye eklenir. Kök kuralındaki ya
  da listedeki her değişiklik indekslenen terimleri değiştirir: indeks biçimi artmadan kök çıktısının değişmesini bir test
  yakalar. İkisi `m3-search-followups` birleşince tek küçük pakette yapılır, 500M'lik indeks kurulmadan önce.
  *`m3-search-followups`* (birleşti): (dz)–(eh) yapıldı; indeks biçimi 2'dir. 3M mesajlık seyrek profilde (tanı amaçlı) konuşma
  biçimi seyrek terimde 123–150 ms ve 3.000.000 posting'den 7–8 ms ve 20.300 posting'e indi; silinmiş mesaj sayımı bozmuyor.
  (es) *(ea) değişti: "kesintisiz aranabilir son `seq`" kuralı kalkar.* İnceleme gösterdi: hevesli okuma marjsız olduğu için,
  kimliği küçük ama sonra commit'lenen satır atlanır ve yerleşme okumasıyla `FeedMarginMs` (10 sn) sonra gelir; kural o süre
  boyunca konuşmanın bütün yeni mesajlarını aramadan gizliyordu. Yeni kural: düğüm konuşma başına aranabilir kıldığı en yüksek
  `seq`'i ve onun altında henüz almadığı `seq`'leri (açık boşluklar) yayınlar; istek, sınır ≤ `seq` ≤ min(son, en yüksek) olan
  ve açık boşlukta olmayan mesajı görür; sayım hedefi açık boşlukları dışarıda bırakır. Aranabilir olan hiçbir mesaj bir
  yenilemeden uzun gizlenmez. Onarımın bulamadığı `seq` için (konuşma, `seq`) çiftinden türetilen anahtarla yer tutucu yazılır.
  (et) *Sırası bozuk commit'lenen satırın kendi gecikmesi* (10 sn) gecikme satırını (p99 ≤ 2 sn) tehdit eder: payı ölçülür;
  binde üçün üstündeyse böyle bir satır yaklaşık bir saniyede aranabilir kılınır (yerleşme okuması yedek kalır). (eu) (er)'in
  iki işi: kök listesine sık geçen teknik sözcükler, ve kök çıktısının parmak iziyle indeks biçimini birlikte sabitleyen test;
  bu değişiklikle biçim 3 olur. (es)–(eu) `m3-search-followups2`'dedir; `m3-measure` 500M'lik indeksi ondan sonra kurar.
  (ev) *Kabul edilenler:* yeniden kurulan kuşak hizmet verenin yanında açılır, ısıtılır ve kendi beslemesiyle yetişir, sonra
  yer değiştirir (o sırada iki besleme SQL'i okur); imleç ya da `before` yüzünden atlanan yeni segment sayıma katılır; `api`
  düğümü yanıtı süzerken yalnız kapsamı ve alt sınırı denetler (üst sınır görünürlüktür, yetki değil); arama hizmetinin ileti
  boyutu 4 MiB'dir (20.000 kapsamlı en büyük istek üç kez sığar); metinsiz sorguda görülen 0,5 ms'lik fark soğuk ölçümdü,
  gerileme değil. (ew) *Makine paylaşımı düzeltildi:* SQL Server, sürece dışarıdan verilen işlemci ayarını bir dakika içinde
  geri alır; öteki paketlerin .NET testleri, zamanlayıcıları SQL'in içinden 24–31'e bağlanmış ayrı bir LocalDB örneğinde koşar,
  SDK'nın ortak derleyici sunucusu da orada tutulur; web akışları ölçümün verdiği arada koşar.
  *`m3-search-followups2`* (birleşti): (es)–(eu) yapıldı; **indeks biçimi 3'tür** ((eg)'deki "2" bununla değişti). (ex) *Sırası
  bozuk commit'lenen satırın payı yüke değil, `api` düğümlerinin saat farkına bağlıdır* (tanı ölçümü, 32 gönderici, 40 sn'lik
  koşular): tek kimlik kaynağında binde 0,6–1,0 (300–1.000 mesaj/sn), aralarında 5 ms olan iki kaynakta binde 6,5, 20 ms'de
  binde 32; her biri yaklaşık 10 sn bekliyordu. Bu yüzden görevdeki "binde üçün altındaysa beslemeye dokunma" eşiğine rağmen
  yeniden denetleme okuması kabul edildi (birden çok `api` düğümü hedeftir): besleme her yetişmiş turda
  `FeedRecheckMarginMs` (varsayılan 1.000 ms) gerideki anahtarları bir kez daha okur ve hevesli okumanın atladığını uygular;
  yerleşme okuması yedek kalır. Maliyeti: turda bir anahtar aralığı okuması (saniyede yaklaşık 4) ve geç satırlar için nokta
  okuması. Marj, izin verilen saat farkından (`MaxClockSkewMs`, 500) büyük olmalıdır: değilse düğüm açılışta uyarır ve
  `doctor` bildirir. Geç satır yaklaşık 1,75 sn artı yeniden açmada aranabilir olur: 2 sn'lik satıra payı dardır, `m3-measure`
  gecikmeyi türüne göre (`feed_lag{kind}`) ve geç satır sayısını (`feed_late_rows`) kaydeder. (ey) Yeniden başlatmada kalıcı
  boşluklardan kurulan konuşmalar başlangıç oynatması bitene kadar yayınlanmaz (istek kendi son `seq`'iyle sınırlanır).
  (ez) Onarımın bulamadığı `seq`'in yer tutucusu ile gerçek satırın birlikte bulunamayacağı kabul edildi: `seq`, ekleyen
  işlemde konuşma satırının kilidi altında alınır; kodda ayrıca savunulmaz. CLI'ın yeniden kurması da besleme ayarlarını
  seçeneklerden alır (liderin tek satırı).
  *`m3-measure`, dalga 1'in önce/sonra çifti (M2 biçimli veri; 2026-12-01, kayıt dalında, henüz birleşmedi):* (fa) M2'nin
  kapanış derlemesi ile `main` (`3ffa576`), M2 madde 3'ün trafiği, 50M mesaj, küçültülmüş işlemci düzeni, iki yanda en az üç
  geçerli koşu. Gönderim, fan-out ve geçmişte fark yok (en kötü koşular: fan-out send→ack p99 12,06'ya karşı 12,66 ms; sohbet
  send→ack 14,80'e karşı 15,02 ms; teslim 15,62'ye karşı 16,56 ms; geçmiş 2,70'e karşı 2,54 ms). `/sync` `main`'de tutarlı
  biçimde daha yavaş (p50 +0,7 ms; en kötü p99 6,03'e karşı 7,54 ms; en üst onda birlik dilim 7,64'e karşı 10,04 ms): sınırın
  çok altında ve gönderim yolunda değil; nedeni ayrıştırılmadı (ilk şüpheli M3'ün `/sync` satırına eklediği alanlar), kabul
  edildi. Aşırı biçimli çift henüz koşmadı. (fb) *İki yanda da görülen iki denetim hatası* (dalga 1'in getirdiği değil):
  yükselme sırasında bir istemcinin ilk `/sync`'i 503 aldı (bağlantı açılırken SQL hatası 233; M2'nin dördüncü bulgusunun
  deseni) ve bir canlı mesaj bir istemciye iki kez ulaştı. İkisi de ölçüm sürerken sayılır; kayıtlı kümede yinelenirse ele
  alınır. (fc) *M2'nin kaydına düzeltme notu:* ölçüm aracı SQL Server'ın işlemci ayarını sürece dışarıdan veriyordu ve SQL
  Server bunu bir dakika içinde geri alıyordu; M2'nin kayıtlı kümelerinde SQL kendisine ayrılan işlemcilerde kalmadı (sayılar
  ölçüldüğü gibidir, yanlış olan düzenin tarifidir). Araç artık ayarı SQL'in içinden verir ve koşunun başında ve sonunda
  doğrular. Sıcak yolun kayıtlı kümesinin düzeni: üreteç mantıksal 0–7, SQL 8–15 (SQL'in içinden bağlı), düğüm ve iki arama
  süreci 16–31; M2'nin sayılarıyla karşılaştırma bu yüzden yalnız yaklaşıktır, madde 3 mutlak bir satırdır.
  (fd) *Aşırı biçimli çift* (her mesajda "benim tepkim" sorgusu isteyen özet, üçte ikisi yanıt; SQL iş nesnesiyle kendi
  işlemcilerinde, iki yanda ikişer geçerli bölüm): geçmiş `main`'de biraz yavaş (p50 0,86'ya karşı 1,15 ms; en kötü p99 2,45'e
  karşı 3,71 ms): P20 (ag)'nin şüphelisi, satır başına "benim tepkim" sorgusu, yalnız bu veride görünüyor. `/sync` farkı M2
  biçimli verideki kadar (en kötü p99 4,84'e karşı 6,47 ms), aşırı veri onu büyütmüyor. Hepsi sınırların çok altında, hata 0;
  kayıtlı bir maliyet olarak kabul edildi, düzeltme paketi açılmaz. (fe) *Ölçümü rahatsız eden ve sahibin olan iki kaynak*
  (aynı makinedeki laboratuvar sanal makineleri, Windows Search) için geçerlilik kuralı: 5 saniyelik iki ardışık örnekte 1
  mantıksal işlemci ve üstü ya da tek örnekte 2 ve üstü bölümü düşürür; 1 ile 2 arasındaki tek örnek bölümü düşürmez, kayda
  değeriyle yazılır; bu kuralla geçerli kalan bölüm tam sayılır. Başka her yabancı süreç için sıkı kural sürer. Ölçüm sürerken
  makinede başka paket çalıştırılmaz (pilot düzeneği bu yüzden durduruldu ve ölçümden sonra sürdürülür).
  (ff) *Web bütçelerinin kaydı* (§1.3 madde 7; yerel hız, beş koşunun ortancası; betiğin kendi sunucusuyla): ilk yükleme
  235,12 KB gz (sınır 250); listenin ilk satırı HTML'in gelişinden 402 ms (sınır 500); yazmaya hazır 1,43 sn (sınır 1,5);
  bellekten kanal geçişi 8,8 ms (sınır 50); 100k'lık kanalda kaydırma 60 Hz karelerin %99,4'ünü veriyor, sıçrama 0 px. 4×
  kısıtlamadaki değerler yalnız kayıttır. *"Diskten geçiş ≤ 120 ms" satırının ölçüsü* (betikte adı yoktu): §6'nın verisiyle
  (500 konuşma, 200'er mesaj) soğuk açılıştan sonra, mesajları henüz bellekte olmayan bir konuşmanın ilk açılışı, tıklamadan
  görünen son satırın boyanmasına; betiğe bu ölçü eklenir ve satırı o sayı kapatır ya da kapatmaz. 100k'lık konuşmanın yerel
  depodan ilk açılışı (141 ms) ek bir kayıttır, satırın ölçüsü değildir (§6, 100k'lık kanalı yalnız kare ölçümü için adlandırır).
  (fg) *Düzeltme (aynı gün): yukarıdaki geçiş sayıları geçersizdir.* Betik, gezinmeden sonra `seq`'i 200 olan satırı bekliyordu
  ve tohumdaki her konuşmanın en yeni satırı o `seq`'i taşır: önceki konuşmanın satırı hâlâ ekrandayken denetim onu yakalıyor,
  hiç boyanmamış bir geçişi 5–8 ms diye yazıyordu (sahte ve gerçek sonuçlar sırayla geldiği için geri dönüş ilk açılıştan
  yavaş görünüyordu). Üründe gecikme yoktur (`m3-web-switch`: ürün değişmedi). Betik düzeltildi: geçiş yalnız gezinmeden önce
  sayfada olmayan bir listenin satırı boyanınca biter; ilk açılışın yanına geri dönüş ölçüsü eklendi. Üründe geri dönüş
  bellekten gelmez: her geçiş yeni bir zaman çizelgesi penceresi kurar ve yerel depoyu okur; bu yüzden "bellekten ≤ 50 ms"
  geri dönüşle, "diskten ≤ 120 ms" ilk açılışla yargılanır. Tanı koşularında ikisi de 26–30 ms'dir. Web bütçelerinin kayıtlı
  kümesi düzeltilmiş betikle, sessiz makinede bütünüyle yeniden alınır (ilk küme tarayıcı indeks kurulumunun yanında ve
  kısıtlıyken alınmıştı). Geri dönüş sınırı aşarsa son açılan pencereleri bellekte tutmak seçenektir (`@yanki/hooks`; riski:
  yeniden yerleştirme, dururken gelen değişikliklerin uzlaştırılması, bellek); karar o ölçümden sonra verilir. (fh) Ölçüm
  koşusunun tanı dökümü arama sayaçlarını da dinler (liderin tek satırı): gecikmenin türe göre dökümü ve geç satır sayısı
  koşunun dosyalarına düşer. (fi) *İzleme listesine:* öldürülen arama düğümüne yönlenen istek öteki düğüme geçmeden önce
  yaklaşık 1 sn bekler ve bu, düğüm canlı listesinden düşene kadar (yaklaşık 15 sn) birkaç kez yinelenir (başarısız sorgu
  yok); düğümsüz açılan web uygulamasında tam çizilmiş zaman çizelgesi "meşgul" işaretli kalıyor.
  *Pilot düzeneğinin duman koşusunda görülenlerin ayıklanması (2026-12-01; altı okuyucu, bir karşı okuyucu; yalnız okuma):*
  (fj) **Kusur: presence aboneliği reddedilince yeniden denenmiyor.** `PresenceSubscribe` hız sınırına takılınca
  (`RATE_LIMITED`; kova 1/sn, patlama 5; liste her yeniden dizildiğinde abonelik kümesi değişir) ne çekirdek ne `@yanki/hooks`
  yeniden dener; sunucuda eski küme kalır ve çevrimiçi olan kişi listede "Çevrimdışı" görünmeyi sürdürür. Protokolün hata
  tablosu "`retryAfterMs` sonra yeniden" der. Karar: çekirdek en güncel kümeyi `retryAfterMs` sonra bir kez daha gönderir
  (okundu imlecindeki gibi), hooks abonelik değişikliklerini kısa bir pencerede birleştirir; kova değişmez. Dolu kuyrukta düşen
  geçici presence güncellemesi (protokolün yazılı kuralı) izleme listesindedir. (fk) *Karar: istemcinin kendi bağlantısı açık
  değilken presence bilinmez sayılır* (bugün son bilinen değer, "Çevrimiçi" dahil, gösterilmeye devam ediyor): depo bağlantı
  açık olmaktan çıkınca presence'ı boşaltır, yeniden bağlanınca abonelik görüntüsü doldurur; `docs/client-core.md`'ye yazılır.
  (fl) *Karar: seçilen bahsetmeden sonra eklenen boşluk, hemen ardından noktalama ya da kesme işareti yazılırsa kalkar*
  ("@Ad Soyad." ve Türkçe ek için "@Ad Soyad'a"; bugün "@Ad Soyad ." oluyor). (fm) *Belge hatası, ürün değil:* istemcinin
  `operation_failed` türünde hata bildirimi göndermesi hiç kararlaştırılmadı (kalıcı gönderim hatası denetim satırındaki
  sayıdadır, P20 (cd), (dv); başarısız düzenleme, silme ve tepki yalnız kullanıcının ekranındadır); `docs/pilot.md` §6.2–6.3
  ve `docs/operations.md` §12.2 böyle bir bildirimi okutur: belgeler düzeltilir (`ws_close` için de aynı), M3'te yeni bildirim
  eklenmez. (fn) *Kusur değil:* silinmiş köke thread yanıtı protokolün kuralıdır ("Silinmiş köke yanıt verilebilir"), eylemin
  sunulması doğrudur; "meşgul" işaretinin takılı kalması kodda doğrulanamadı (yükleme başarısız olunca işaret kalkıyor).
  İzleme listesine: HTTP katmanında istemci yanı zaman aşımı yok (bağlantıyı kabul edip yanıt vermeyen düğümde geçmiş
  yüklemesi tarayıcının ağ zaman aşımına kadar bekler). (fj)–(fm) `m3-web-fixes6` paketidir (ölçümden sonra); pilot haftası
  onu beklemeden başlar ve birleşince yükseltilir.
  Paketler: `m3-search-followups` (iki mühendis sırayla: indeks ve düğüm, sonra sorgu), `m3-search-stem`, `m3-web-fixes5`.
  `m3-measure`'ın arama adımı ilk ikisinin birleşmesini bekler.
  *Çıkış ölçümünün gecesi (2026-12-01/02; sayılar ve koşullar `docs/m3-measurements.md` bölüm 5–7'dedir):*
  (fo) *Geri dönüş satırı (§1.3 madde 7, "bellekten ≤ 50 ms").* Kayıtlı küme 56,9 ms verdi. Tanı (kayıt 6.3a) sürenin
  makineden değil sayfanın kendi işinden geldiğini gösterdi: kısıtsız, işlemcilerin iki ayrı yarısına kısıtlı ve ana iş
  parçacığı meşgulken her koşu 55–67 ms'dir. (fg)'deki 26–30 ms aynı şeyi ölçmüyordu. Karar: tek paket (`m3-web-switch2`);
  sessiz yeniden ölçümde hâlâ 50 ms'nin üstündeyse satır adlandırılmış istisna olarak kapanır, ikinci paket açılmaz.
  (fp) *Sahibin arka plandaki yazılımı.* Ölçüm sırasında makinede sahibin bir çevre birimi yazılımı çalışıyordu. Ona
  dokunulmaz (kısıtlanmaz, yeniden başlatılmaz; yalnız sahip kapatır). Kural: bir kümenin bütün koşularında aynı düzeyde süren
  yük koşuyu düşürmez, kayıt yükü yazar. Sahip yazılımı 2026-12-01 gecesi kendisi kapattı: sürecin koşu sırasında bittiği
  koşu tutulur ve listelenir; önceki koşular yeniden alınmaz.
  (fq) *Geçerlilik kuralına ekler (kayıt 4.2).* Atılan bir koşunun sayıları mutlak bir sınırın tutulduğuna kanıt olabilir
  (karşılaştırmada kullanılmaz, bir kaçırmayı mazur göstermez). Çekirdeğin `System` sürecinin örnekleri listelenir, koşuyu
  düşürmez. Bir satır üç geçerli koşuyla "sağlandı" sayılır; "sağlanmadı" demek için ürün kaynaklı kaçıran bir geçerli koşu
  ve geçerli ya da atılmış öteki bütün denemelerin aynı biçimde kaçırması yeter; yalnız atılmış koşular hiçbir yönde karar
  vermez. Liderin oturumu kayıtlı koşu pencerelerinde araç çalıştırmaz (bir koşuyu o düşürdü); pencereler ayırma dosyasına
  yazılır.
  (fr) *Sıcak yol, temel küme (madde 3): sağlandı* (üç geçerli koşu; en kötü p99: yayılımlı gönderimin onayı 8,82 ms, sohbet
  onayı 11,21 ms, canlı teslim 11,45 ms). Yeniden kurma sürerken alınan koşu sanal makine kuralıyla atıldı, sınırı bozulma
  altında tuttu (5,93 ve 8,62 ms); yaklaşık 56M satırın yeniden kurulması 60 dk sürdü, hız sınırı (`RebuildRowsPerSecond`)
  gerekmedi (P20 (ac)).
  (fs) **Sıcak yol, `rev` kümesi: sağlanmadı; ürün kaynaklı, yalnız yeniden bağlanma dalgasında** (kayıt 5.5–5.7). Sürekli ve
  patlama evreleri 5–9 ms'de tutar. 15.000 istemcinin 5.000'inin birden yeniden bağlandığı dakikada gönderim onayının p99'u
  herkes için 2–4 sn'ye çıkar (iki geçerli koşu: 3.885 ve 3.013 ms; üçüncüsü atıldı, aynı biçimde). Neden: yakalama okumaları
  (resume okuması ve `/sync`) SQL'in işlemcilerini yaklaşık 17 sn doyurur; gönderimin kendi deyimleri değişmedi, sıra bekler.
  Aynı dalga M2'nin kapanış yapısında geçer (SQL doymaz, `ResyncRequired` 0). Resume okuması M3'te çağrı başına 13,2 ms ve
  2.088 okuma, M2'de 0,89 ms ve 389 okumadır: fark deyimin planında aranır ((fu)). Yakalama okumalarının düğüm genelinde bir
  sınırı da yoktur (`/sync`, `/changes`, geçmiş sayfaları; yalnız resume okuması 32 ile sınırlı). Karar: önce deyimler
  (`m3-sql-plans`), sonra yakalama okumalarına düğüm genelinde sabit, yapılandırılabilir bir giriş sınırı (`m3-wave`: bekleyen
  iş havuz bağlantısı ve iş parçacığı tutmaz, sıra adildir, iptal edilebilir, ölçülür; deyimler tek başına yetse de kurulur;
  kendini ayarlayan sınır yapılmaz; gönderim yolu değişmez). M2'nin yapısı da dalga dakikasında sınırın kıyısındadır (aynı
  tanıda 23–35 ms): payı giriş sınırı vermelidir. Sonra küme sessiz makinede yeniden alınır.
  (ft) **Arama satırı (madde 4): sağlanmadı; ürün kaynaklı** (kayıt 7.6–7.7). 500M'de 20 sorgu/sn: p99 369 ms, ortanca 62 ms,
  13.335 isteğin 95'i 2 sn'lik zaman aşımında (bir geçerli koşu; atılan iki koşu 383 ve 399 ms). İki ayrı neden vardır.
  (1) Her sorgunun önündeki sabit 50 ms indeks değil, yetki (kapsam) okumasıdır: önbellekteki planı 20.001 üyeliği olan sınır
  üstü kullanıcı için derlenmiş, herkese `conversations` tablosunun tamamını taratır (çağrı başına 45,5 ms işlemci, 10.668
  okuma) ve yanındaki gönderimleri de 40–49 ms'ye çıkarır. Planın sıradan bir kullanıcı için derlendiği 50M koşusunda arama
  p99'u 24 ms, yanındaki yük 3,1 ve 5,8 ms'dir (kayıt 7.8). (2) Yürüyüşün kuyruğu gerçektir: yüksüz tanıda yürüyüşün p50'si
  5,6 ms, p99'u 216 ms'dir; on altı terimli sorgu ve `from` süzgeçli sık terim zaman aşımına varır. Karar: (1) `m3-sql-plans`;
  (2) `m3-search-speed`: çok koşullu sorgunun değerlendirilmesi, biçim seçimi, `from` ve tarih süzgeçlerinin yürüyüşe
  katılması ve sabitler mühendisindir. Bir süzgecin kendi kayıt listesine ihtiyacı çıkarsa indeks biçimi bir alan büyüyebilir
  (yeni biçim numarası, var olan yeniden kurma yolu); bir alandan ötesi tasarım değişikliğidir ve lidere gelir. Bütçeyle
  kesilmiş eksik yanıt protokol değişikliğidir, yapılmaz; sonuçlar, sıra ve imleç değişmez. Görünürlük satırları sağlandı
  (yeni, düzenlenen ve silinen mesaj p99 0,64–0,98 sn; sınır 2 sn). Biçim seçiminin sabitleri yeniden uyduruldu ve korundu
  (1.322 çift yürüyüşte %97,1 doğru seçim, kayıp p99 11,5 ms; iki konuşma sabitini ikiye katlamak %97,9 ve 4,6 ms verir:
  adaydır, `m3-search-speed`'indir). 500M'de arama süreci 35–45 sn'de hazırdır.
  (fu) *Plan kusuru bir sınıftır.* Kullanıcıya ya da konuşmaya göre parametreli bir okumanın önbellekteki planı, onu ilk
  derleten çağıranın büyüklüğüne göre seçilir ve herkese uygulanır: kapsam okumasında kanıtlandı, resume okuması ve `/sync`
  için açıktır. Karar: bu okumaların her biri, kim derletirse derletsin maliyeti çağıranın kendi üyeliğini izleyen bir plan
  alır (ipucu, deyimin biçimi ya da iki deyim; veritabanı ya da örnek ayarı, plan kılavuzu ve her çağrıda yeniden derleme
  değil); `Yanki.Data`'daki aynı türden bütün deyimler gözden geçirilir; çarpık nüfuslu bir test (önce ağır, sonra sıradan
  kullanıcı ve tersi) mantıksal okumaya sınır koyar. Paket `m3-sql-plans`'tır; bir indeks gerekirse göçü lider yazar.
  (fv) *Sıra ve makine.* Ölçüm bitince pilot haftası başlar (işlemci 24–31'e bağlı; makineyi ayıran dosya pilotun durdurma
  dosyasıdır, kayıtlı bir ölçüm sürerken pilot kendiliğinden durur). `m3-sql-plans`, `m3-search-speed`, `m3-web-fixes6` ve
  `m3-web-switch2` birlikte çalışır (dosyaları ayrıktır); `m3-sql-plans` birleşince `m3-wave` başlar. Yük koşan paketler ölçüm
  düzeneğini sırayla kullanır (işlemci 0–23, bir "yük koşuyor" dosyası). Sonra sessiz makinede yeniden alınır: `rev` kümesi,
  arama satırı (indeks biçimi değiştiyse 500M yeniden kurulur, yaklaşık 6 saat), web geçiş satırları. Ölçüm kaydı ve
  araçları (`wp/m3-measure`) bir bağımsız inceleme ve bir düzeltme turundan sonra birleşir.
  (fw) *Madde 4'ün öteki satırları (kayıt 7.6, 7.8, 7.9).* **Görünürlük: sağlandı.** Yük altında geçerli iki koşu (500M ve
  50M) ve bozulma altında iki koşu, hepsi 1 sn'nin altında (sınır 2 sn); arama satırının yeniden alımı sondayı yine taşır.
  **Yeniden kurma tatbikatı: sağlandı.** 62,4M belge, yük ve saniyede 20 sorgu altında 79,4 dk (13.800 belge/sn); eski indeks
  hizmet verdi (83.613 sorgu, hata 0, p99 31 ms), yer değiştirme doğrulandı (olay 3609; yeni kuşak ardından gelen tatbikatın
  sorgularını yanıtladı). Yer değiştirme anı sorgu trafiğinin dışında kaldı (sorgu penceresi 68 dk idi): o anın trafik altındaki
  kanıtı (bp)'deki küçük ölçekli testtir; yeniden alım gecesinde pencere kurmadan uzun tutulur. 500M için hesap 6,2–10,1 saat
  (ölçüm değil). **Düğüm öldürme: sağlandı.** Öldürmeden 5 sn sonra 3.625 istekte başarısız 0; ilk 5 sn'de hata 0, p99 1.020 ms
  (ölü sürece yönelen isteğin 1 sn'lik geri çekilmesi, (fi); 7,7–8,2 sn'de de görülür, izleme listesinde). *Ölçülmedi:* silinen
  metin temizliğinin 500M'deki süresi ((bo)); yeniden alım gecesine eklenir, ölçülemezse M3'ün açık kaydı olarak yazılır.
  Ölçümün veritabanları ve 500M'lik indeks paketlerin düzeneği olarak durur; `m3-measure` birleşince kaldırılır.
  *Ajan kullanıcıların ilk oturumu (2026-12-02; on koltuk, 63 bulgu, başarısız gönderim yok; sekiz okuyucu ve bir karşı
  okuyucu koda karşı ayıkladı):*
  (fx) *Kayıp mesaj yok.* "Kanala yazdım, görünmüyor" bildirimleri aynı adlı dört kanaldan çıktı: ajanlar aynı anda başladı,
  dördü kendi takımını ya da kanalını aynı adla kurdu ve her biri tek üyeli kendi kanalına yazdı (koltukların ekranından
  doğrulandı). Sonraki oturumlarda takımı tek kişi önceden kurar; ötekilere var olanı aramaları söylenir.
  (fy) **Kusur (ciddi): ağ kesikken, parçası henüz yüklenmemiş bir işlem bütün uygulamayı hata sayfasına çevirir.** Açık
  sohbetteki işlemler (tepki, düzenleme, silme, bahsetme listesi, thread paneli) ilk kullanımda yüklenen parçalardır; yükleme
  başarısız olunca hata hiçbir özellik sınırında tutulmaz, "yeni bir sürüm yayımlanmış olabilir" metniyle kök sayfa gelir ve ağ
  dönünce de kalkmaz. Karar: (1) açık sohbetin işlemlerinin parçaları sohbet çizildikten sonra boşta yüklenir (ilk yükleme
  bütçesi değişmez), böylece çevrimdışı işlem planın dediği gibi sıraya girer; (2) bir parçanın yüklenememesi yalnız o özelliği
  durdurur: yerinde tek satırlık not ve yeniden deneme, bağlantı dönünce kendiliğinden; uygulamanın geri kalanı durur;
  (3) "yeni sürüm" metni yalnız sürümün değiştiği doğrulanınca gösterilir, kesik ağda bağlantıyı söyleyen yansız bir metin;
  (4) bölüm düzeyindeki parça da ağ dönünce kendiliğinden yeniden denenir. Web'in çevrimdışı açılmaması (al)'deki karardır.
  (fz) **Kusur: takım ağacının dışında kanal yalnız kendi adıyla görünür** (her takımın "Genel"i sohbet listesinde, hızlı
  geçişte, başlıkta, thread panelinde, etkinlikte, arama sonucunda ve bildirimde "Genel"dir). Karar: ağacın dışındaki her yerde
  tek kural, "kanal · takım" (kanal adı önde, takım soluk ikinci metin; erişilebilir ad aynı sırada); takım adı henüz
  bilinmiyorsa yalın ad; `in:` süzgeci iki biçimi de tanır. Ek olarak, yalnız istemcide: bir takımda görülebilen bir kanalın
  adıyla (harf katlamasıyla) ikinci kanal açılmaz, pencere var olanı gösterir; aynı adlı bir takımı zaten gören kullanıcıya
  takım kurarken bunu söyleyen bir not çıkar (engel değil; aynı adlı takım (au)'da serbesttir). Sunucu kuralı (takım içinde
  kanal adının tekliği) sözleşme değişikliğidir, M4 listesine yazılır.
  (ga) **Kusur: ağ dönünce istemci süren geri çekilmenin bitmesini bekler** (30 sn'ye kadar; çekirdek ağ işaretini hiç
  kullanmıyor). Karar, çekirdekte: ağ işareti `WsClient`'a verilir; işaret ağ yok derken yalnız azami aralıkla denenir (işaret
  yanılabilir) ve sayaç tırmanmaz; ağ dönünce bekleyen deneme [0, 2 sn) içinde düzgün rastgele bir ana alınır (denetimsiz
  kopuşun penceresi), başarısız olursa geri çekilme kaldığı yerden sürer. İşaret değişince açık bağlantı beklemeden yoklanır
  (bir `Ping` daha; `Pong` 3 sn içinde gelmezse bağlantı ölü sayılır): `m3-web-fixes6`'nın incelemesi, tarayıcının fark
  ettiği bir kesintide soketin 35 sn'ye kadar "açık" kaldığını ve o sürede başkalarının presence işaretinin ekranda durduğunu
  gösterdi ((fk)'nin kapatmadığı kısım). Aynı incelemeden: reddedilen ya da yanıtsız kalan `Focus` ve `PresenceSubscribe`,
  okundu imlecindeki gibi her geçici hatada yeniden gönderilir (yalnız `RATE_LIMITED`'de değil). `docs/protocol.md` "Yeniden bağlanma ve resume" bölümüne bir cümle girer.
  (gb) *Arama arayüzü.* Thread yanıtına düşen sonuç o thread'i açar ve yanıtı gösterir (etkinlik görünümü gibi). Atlanan
  mesaj yalnız renkle işaretlenmez: `aria-current`, etikette kısa bir metin, renk dışı bir işaret; atlama kullanıcının kendi
  gezinmesinden geliyorsa odak o satıra geçer. Kesilen parçacık sözcük sınırından başlar ve biter, "…" taşır (yalnız
  istemcide; K9 değişmez). *İzleme listesine (arama kalitesi):* yazım yakınlığı gerçek bir kökü başka bir gerçek köke
  genişletiyor ("gecikti" → "geçirelim") ve "gecikme" "gecikti"yle eşleşmiyor; seçilen yön, bilinen bir kökün başka bilinen
  köke genişletilmemesidir ((y)'nin gerekçesi), `Yanki.Search` bir sonraki açılışında.
  (gc) *Küçükler.* Sırada bekleyen mesajın liste önizlemesi balonla aynı durumu söyler ("Sırada: …"; bugün "Gönderiliyor").
  Kibar duyuru bölgesi metnini birkaç saniye sonra boşaltır; yeni sohbet için kişi seçilince "eklendi" değil "seçildi" denir.
  Mesajdaki bahsetme ekran okuyucuya bahsetme olarak okunur. (gd) *Türkçe metin:* kullanıcıya görünen her yerde "anmak" yerine
  "bahsetmek" ("3 bahsetme", "Sizden bahsedildi", "… sizden bahsetti"; `@kanal` için "herkese seslenmek"); belgelerin kendi
  dili değişmez. (ge) *Kapsam: grup sohbetinin ayrıntıları M3'e alınır* (üye listesi, kişi ekleme, gruptan ayrılma; sunucu ve
  çekirdek M2'den beri taşıyor, yalnız ekranı yoktu). Grup adını değiştirme uç istediği için M4 listesindedir. (gf) *Değişmeyenler:*
  Escape thread panelini yalnız odak paneldeyken kapatır (ikinci oturumda yeniden denenir); silinen mesajın yer tutucusu,
  liste satırındaki noktasız kısa metin, gelen mesaj duyurusunun içerik ayarını izlememesi, takıma eklenince bildirim
  olmaması kararlardır. Etkinlik görünümünün boş kalması okunarak çözülemedi, ikinci oturumda denenir. (gg) *Düzenek:* `open`
  yalnız başlıkla eşleşir ve neyi açtığını söyler; mesaj komutları hangi mesaja dokunduğunu söyler; sayısı değişen adlar,
  eşleşmeyen bahsetme, çok satırlı mesaj, kopyalanan bağlantı, uzun metin, sekme kapatıp açma ve aynı adlı takımlar düzeltilir;
  `look` gizli duyuru bölgesini ayrı gösterir. Paketler: `m3-web-fixes7` ((fy)–(ge); iki mühendis sırayla, `m3-web-fixes6` ve
  `m3-web-switch2` birleşince), `m3-pilot-rig2` ((gg), hemen).
  *Ajan kullanıcıların ikinci oturumu (2026-12-02; düzeltilmiş düzenek ve `m3-web-fixes6` ile; 44 bulgu, başarısız gönderim
  yok; dört okuyucu ve bir karşı okuyucu):*
  (gh) *Doğrulananlar.* Kayıp yok. Üye olunmayan özel kanalın sözcüğü aramada çıkmaz, kanal görünmez; silinen mesaj aramadan
  düşer; (fl) çalışır; etkinlik görünümü canlı dolar ((gf)'deki soru kapandı, kusur değil); 4.000 sınırı doğru davranır;
  İngilizce arayüzde çevrilmemiş metin yok; parçaları yüklenmiş çevrimdışı düzenleme ve tepki sıraya girer ((fy)'nin yönü).
  (gi) **Kusur: uygulamanın kendi mesaj bağlantısı yeni sekmede açılır** ve yeni sekme tek etkin sekme ekranına düşer:
  kullanıcı mesaja ulaşamaz, "burada kullan" derse geldiği sekme durur. Karar: aynı kökenli uygulama adresleri (mesaj
  bağlantısı, sohbet ve kanal adresi) aynı sekmede açılır ve mesaja atlar; düz adres olarak çizilir (önizleme kartı M3'te yok).
  (gj) *Kusur (erişilebilirlik): "Konuşmanın başı" işareti, çizilen ilk satırın hemen önünde okunur* (liste sanaldır, işaret
  hep kuruludur): ekran okuyucu sonraki bir mesajı konuşmanın ilk mesajı sanar; bir ajan bunu kayıp mesaj diye bildirdi.
  Pencere satır düşürmüyor (kodla ve canlı ekranla doğrulandı). Karar: işaret yalnız konuşmanın ilk satırı çizilmişken
  okunur; satırlar `aria-setsize="-1"` taşır.
  (gk) *Kusur: Escape, sayfa yüklendikten sonra ilk açılan thread panelini kapatmaz* (panelin listesi ayrı parça olarak
  yüklenirken odak kaybolur). Karar: panel odağını listesinin yüklenmesi boyunca korur; thread'i açan her işlem (zaten açık
  olan için de) odağı panelin başlığına taşır. Yanıt alanındayken Escape'in paneli kapatmaması ((gf)) değişmez.
  (gl) *Karar (protokol, K12): tembel devam yoktur.* Liste işareti taşımayan ve öğenin içerik girintisine ulaşmayan satır
  listeyi bitirir; `>` taşımayan satır alıntıyı bitirir (sohbet alışkanlığı; katı satır sonuyla aynı gerekçe). Bugün
  maddelerden hemen sonra yazılan satır son maddeye yapışıyor.
  (gm) *Küçükler.* Sırada bekleyen silme bunu söyler ("Bağlantı gelince silinecek", "Siliniyor"). Hızlı geçiş (Control+K)
  uygulamanın her bölümünde çalışır. Etkinlik görünümü mesajı silinmiş öğeyi göstermez. Arama sayfasının ipucu gerçek sırayı
  söyler (gün gün yeniden eskiye; gün içinde önce sözcüğün aynısı, sonra ekli biçimleri; K9 değişmez). Pencere en yeni mesaja
  ulaşmıyorken gelen mesajlar "Yeni mesajlar var" diye haber verilir. *Sınanacak (karşı okuyucunun okuması):* açık bir
  sohbette motor 500'den büyük bir boşluğu atlayınca pencere donuyor ve yeni mesajlar sohbet yeniden açılana kadar
  görünmüyor olabilir; bir testle doğrulanır, doğruysa düzeltilir.
  (gn) *Değişmeyenler ve izleme listesi.* 4.000 karaktere kadar mesaj tam çizilir; daraltma kuralı M3'te konmaz, pilotun
  gerçek mesaj boylarıyla M4'te bakılır. Yanıt sayısı silinen yanıtı saymayı sürdürür (protokol). Tepki verenlerin yalnız
  "Diğer işlemler" menüsünden görülmesi izleme listesindedir. (go) *Düzenek:* koltuk sayfanın dilini izler (İngilizcede
  oturumu kapatma koruması da çalışmıyordu); zaman çizelgesinin kendi düğmelerine tıklanır; kopyalanan bağlantı tam adresiyle
  yazılır; bulunamayan mesajın yanıtı doğru yönü söyler; `wait` komutu eklenir. Paketler: (gk) ve (gm)'nin ilk cümlesi
  `m3-web-fixes7`'nin ilk mühendisine eklendi; geri kalanı `m3-web-fixes8` (fixes7 birleşince); `m3-pilot-rig3` hemen.
  (gp) **`m3-sql-plans` birleşti (2026-12-02): (fu)'daki kusur sınıfı kapandı.** Erişim yolu artık deyimin metnindedir (döngü
  birleştirmesi ve arama ipucu; yalnız göçlerin kurduğu indeksler; veritabanı ayarı, plan kılavuzu ya da yeniden derleme yok):
  kapsam okuması, `/sync` ve takım listesi, resume okuması ve `/changes`, tepki verenler listesi, kanal listesi. Çarpık nüfuslu
  test her birini iki derleme sırasında sınar; ipucu kaldırılınca test kalır (`/changes` dışında: orada plan zaten doğruyu
  seçiyor, test gerilemeyi yakalar). Resume okumasının asıl kusuru M2'de de vardı: `rev` akışı konuşmanın tamamını okuyup
  sıralıyordu (bekleyen `rev`'i olan bir sayfa 121–131 bin okuma, 0,4–1,5 sn); şimdi süzgeçli `rev` indeksinde arar.
  *Tanı çifti* (paketin düzeni: üreteç 0–7, SQL 8–15, düğüm 16–23; 15.000 istemci, 5.000'i 12. dakikada yeniden bağlanır):
  SQL'in ≥ %90 dolu saniyeleri 16 → 0; resume okuması çağrı başına 14,2 ms ve 2.062 okuma → 1,08 ms ve 407; `/sync` 4,18 →
  1,98 ms; dalga dakikasında onay p99'u 4.833 ve 3.775 ms → 34–38 ms; `ResyncRequired` 538 → 0. *Arama tanısı* (500M, yüksüz):
  kapsam okuması 35,0 → 1,83 ms, uçtan uca ortanca 46,6 → 9,9 ms; kalan p99 (317 ms) yürüyüşündür (`m3-search-speed`).
  *Ağır uç, karar:* 20.001 üyelikte sabitlenen kapsam okuması 23–28 ms ve 64 bin okuma, `/sync` 50–55 ms'dir; birleştirme
  planı bu veride daha ucuzdu (16,6 ve 41,6 ms), ama yalnız bu kullanıcıların üyelikleri anahtar aralığının ilk %22'sinde
  bittiği için: yayılmış üyelikte tablonun tamamını tarar (yaklaşık 50 ms). Kabul edilir: maliyet çağıranın kendi üyeliğini
  izler, tablonun boyunu değil; görevdeki "bugünkünden düşük kalmalı" cümlesi şanslı planla kıyaslıyordu. Sınır üstü çağırana
  önce sayım (iki deyim) yapılmaz. DM eşinin üye satırına taşınması (şema değişikliği; `/sync` okumalarının yaklaşık yarısı)
  M7'nin izleme listesine girer. *Saptanamayan:* M2'nin dalgasının `rev` akışına neden seyrek düştüğü (sayaçları yeniden
  derlemeyle silinmişti). *İzleme:* konu tablosu boşken birleştirmesi satır başına tarar (istatistiğe bağlıdır, çağırana
  değil); yeniden alımda bakılır. Elle çalıştırana not: süzgeçli indeks ipucu `QUOTED_IDENTIFIER ON` ister (`sqlcmd -I`).
  *`m3-wave`:* deyimler dalgayı M2'nin düzeyine indirdi, o düzey sınırın (30 ms) kıyısındadır; (fs)'deki karar değişmez,
  giriş sınırı kurulur. Görev yalnız giriş sınırı olarak yeniden yazıldı: önce dalga dakikasında kalan gecikmenin nereden
  geldiği ayrılır (düğümün işlemcisi, SQL, kilit), sınır ona göre konur. Geçmiş sayfaları girişten geçmez (kullanıcının
  kendi kaydırmasıdır; sunucu boşluk doldurmayı ondan ayıramaz). Bekleyen bir HTTP okuması sırasını bekler; sıra dolarsa
  yanıt protokolün var olan `429` + `Retry-After`'ıdır, tel değişmez.
  (gq) **`m3-search-speed` birleşti (2026-12-02): yürüyüş yeniden yazıldı, sonuçlar aynı.** Her koşul (kök ve yazım seçenekleri,
  tam biçim, öbek) ve `from` bir kayıt listesi gereğidir; terim biçimi en seyrek gereğin önderliğinde atlamalı kesişimdir,
  konuşma biçimi görünür adayları geriye doğru pencerelerle toplar; yazım hoşgörülü ilk sayfa katı sonuçlardan başlar; uzun
  terim yürüyüşleri parçaları yan yana okur (işlemcilerin yarısı, en çok 8). **İndeks biçimi 4:** gönderen bir terimdir
  (50M'de boyut +%1,4, kurma %6 yavaş). Eski yürüyüş testlerde hakem olarak durur; eşitlik 500M'de 1.594 sayfada, 50M'de eski
  biçim ve eski yürüyüşe karşı 2.760 sayfada sınandı, fark 0. *Tanı sayıları* (500M, süreç içi sonda: besleme, HTTP ve yetki
  okuması yok; 8 işlemci). Tek tek yürüyüş p99'u: sıradan kullanıcı 269 → 46 ms; ağır kullanıcı 5.921 → 166 ms (4 iş
  parçacığı; 8'de 100). `from` süzgeçli sık terim ağır kullanıcıda 50M'de 716 → 1,9 ms (500M'de 10 sn idi; beklenen 20 ms).
  Saniyede 20 sorguda karışımın tamamı: sayfa p99'u 76 ms (8 iş parçacığı) ve 82 ms (4), zaman aşımı 0. Biçim seçiminin
  sabitleri yeniden uyduruldu ve ayrı bir örnekle sınandı (%97,4 doğru seçim; kayıp p99 5,8 ms).
  *Kararlar.* (1) On altı terimli sorgu ağır kullanıcıda 60 ms'lik indeks bütçesine inmez: boş kesişimi kanıtlamak 18M kaydı
  okumaktır, sayfa katı ve yazım yürüyüşüyle 190–300 ms sürer. Kayıtlı maliyet olarak kabul edilir ((ed)'deki gibi); birlikte
  geçme yapısı indeks tasarımıdır, kurulmaz. Satır karışımın tamamıyla yargılanır, ağır kullanıcılar ayrıca raporlanır (§1.3
  madde 4). (2) Karışımın p99'unu bugün on altı terimli sorgu belirler (payı %1,5; sıradan kullanıcıda ortancası 67–77 ms,
  çünkü iki yürüyüştür): 100 ms'lik sınıra pay incedir, uçtan uca yol ve canlı besleme henüz üstünde değildir. Karışım
  önceden yazılmıştır, değişmez. Yeniden alımdan önce yeni indeksle bir tanı koşusu alınır; satır kalacak görünürse ilk aday
  çok terimli sorguda yazım yürüyüşünün bedeli, ikincisi yan yana okumaya süreç genelinde bir bütçedir (bugün sınırı iş
  parçacığı havuzudur; en kötü sorgulardan saniyede bir tane eklenince sıradan p99 70 → 81 ms). (3) Yeniden alım, arama
  sürecinin işlemci maskesini ve koştuğu yan yana sayısını kayda yazar: kaydın düzeninde (api düğümü ve arama süreci 16–31)
  süreç 16 işlemci sayar ve 8'le koşar; 8 işlemcili bir sunucuda varsayılan 4'tür ((gs) madde 4). (4) 500M indeks biçim 4 ile yeni bir
  klasöre kurulur (8 işlemcide yaklaşık 6,5 saat); eski indeks yeniden alım bitene kadar durur. `m3-wave`'in yük koşuları
  bitince başlar. *İzleme:* yoğun 1.000 üyeli kanalın üyelerinde tek terimli sorgunun p99'u 50–100 ms'dir (konuşma biçimi
  kanalın yakın belgelerini okur). *Düzenek dersi:* paket bir kez öteki paketin "yük koşuyor" dosyasının üzerine yazdı (4,5 dk
  çakışma); dosya bundan sonra yalnız yokken yaratılır, var olanın üzerine yazılmaz.
  (gr) **`m3-web-switch2` birleşti (2026-12-02): (fo)'daki paket.** Son açılan 50 konuşmanın zaman çizelgesi penceresi
  istemci başına saklanır; yalnız depodakiyle aynıysa (o sürümde tam okunmuş, gönderim kuyruğu değişmemiş, en yeni mesaja
  ulaşıyor) ve yalnız en yeni mesajdan açılışta kullanılır: satırlar ilk görüntüdedir, depo okunmaz. Saklanan pencere abone
  değildir; değişen, silinen, kullanıcısı ya da istemcisi değişen pencere düşer. *Tanı* (paylaşılan makine, 5 dönüşümlü çift):
  geri dönüş 26,9 → 21,2 ms, ilk açılış 32,0 → 30,0 ms, öteki satırlarda kötüleşme yok; geri dönüşte bekleme işareti artık
  hiç görünmüyor, depo okuması 103 → 51. İlk yük 235,7 kB (sınır 250). Pencere başına yaklaşık 52 kB bellek (50 pencere 2,6
  MB). *Kararlar:* (1) Pencere çizim sırasında alınır, aboneliği etkide kurulur; arada gelen bir değişiklik bir sonraki
  görüntüde çizilir. Kabul edilir: açık her pencerenin yaşadığı gecikmedir, "eski durumu gösterme" kuralı pencerenin alındığı
  ana bakar. (2) Başı bilinen kısa konuşmaya geri dönüşte "Konuşmanın başı" hemen görünür (ilk açılışta önce yükleniyor
  başlığı, sonra aynı şey): kabul edilir, son durum aynıdır. Konu paneli penceresi saklanmaz. Satırın yargısı sessiz
  makinedeki yeniden alımdır ((fo): tutmazsa adlandırılmış istisna).
  (gs) **`m3-tools` birleşti (2026-12-02): ölçüm araçları ve kaydı `main`'de.** `wp/m3-measure` bağımsız bir okuyucudan geçti:
  ürün koduna dokunmaz; küme aracı yalnız kendi kurduğu LocalDB örneklerine dokunur; herkese açık depo taraması temizdir (tek
  düzeltme: bir kanıt dosyasındaki yazılım adı); 3., 4. ve 6. bölümlerin sayıları kanıt dosyalarıyla uyuşur. Düzeltilenler:
  dalga tanısı betiği (maske dönüşümü; SQL maskesi kümeninkinden alınır ve geri okunarak doğrulanır; bizim süreçlerimiz
  kimlikle sayılır; Query Store okunur) ve `search up --mesh on` (duran api düğümünü başlatır). *Kararlar:* (1) 5. ve 7.
  bölümlerin ham raporları depoya alındı (`docs/m3-runs/item3/` ve `search/`, 20 dosya, hiçbir alan değişmeden): M3'ün
  çıkışını belirleyen yargılar kanıtsız kalmaz. (2) **Arama yüzdeliklerinin kuralı yeniden alımdan itibaren değişir.** Bugüne
  kadar yüzdelikler yalnız 200 dönen isteklerdendi; 2 sn'de 503 alan istekler yanında sayılıyordu (çıkış koşusunda 13.335
  istekte 95; bütün isteklerle p99 369 değil 541 ms olurdu, yargı aynı). Yeniden alımda her istek kendi süresiyle yüzdeliğe
  girer, 200 olmayanlar ayrıca sayılır; eski kuralın sayısı karşılaştırma için yanında verilir. Araç değişikliği `m3-index4`
  görevindedir. (3) 4.2'nin yabancı süreç kuralı araçla değil, kayda alınmamış bir betikle ve elle uygulanmıştı; kayıt artık
  bunu söyler, yeniden alımda örnekleyici süreç kimlikleriyle çalışır. (4) *Düzeltme:* düzenek maskeyi süreç başlar başlamaz
  koyar ve çalışma zamanı maskenin işlemcilerini sayar (39 raporun hepsi böyle); (gq)'daki "süreç 32 işlemci görür" varsayımı
  yanlıştı ve düzeltildi. Geri dönüş satırının bir tanı satırında kullanılan geçici ölçüm kopyası depoya alınmadı (farkı
  kayıtta yazılı).
  (gt) **`m3-wave` birleşti (2026-12-02): yakalama kabulü.** Düğüm başına tek kabul: oynatmanın SQL okumaları, `/sync` ve
  `/changes` aynı sınırdan geçer (`Yanki:Realtime:CatchUpMaxConcurrentReads`, varsayılan 16); fazlası bağlantı ve iş parçacığı
  tutmadan sırasını bekler, bekleme `ResyncRequired`'a çevrilmez. `ReplayMaxConcurrentReads` kalktı (ayarlıysa açılışta bir
  uyarı). Yazma yolu, geçmiş sayfaları, boşluk doldurma ve Hello kabulden geçmez. Bekleyen HTTP okuması 10.000'i aşarsa `429`
  alır; düğüm dururken bekleyenler sessizce biter (`503`). Dört ölçü aleti (bekleme süresi, çalışan, bekleyen, reddedilen).
  *Tanı sayıları* (paketin düzeni, düğüm 8 işlemcide; onay p99'u dalga dakikasında, dört grup). Ölçütteki dalga (5.000
  yeniden bağlanma): önce 35–53 ms (iki koşu), sonra 24–35 ms; fark koşudan koşuya yayılımın içindedir, sınır bu dalgada
  bağlamıyor (SQL'de aynı anda en çok 14 yakalama deyimi). İki katı dalga (10.000): 87–113 ms → 48–81 ms, SQL'de aynı anda 40
  → 16 deyim, kilit beklemesi kalmadı; bedeli `ReplayComplete` p99'u 3,7 → 4,3 sn ve `ResyncRequired` 38 → 99. Sınır 8'de 3,8
  sn ve 178, 4'te 5,5 sn ve 451: varsayılan 16'dır. *Kalan gecikme* dalganın ilk iki saniyesindedir ve herkese eşit vurur:
  düğümün 8 işlemcisi %87–96 doludur (kabul, Hello, oturum araması, Welcome); bu düzenin payıdır, satırı kaydın düzenindeki
  (düğüm 16 işlemcide) yeniden alım yargılar. *Kararlar.* (1) **`/sync` ve `/changes` `429` verebilir; sözleşmeye girer**
  (protokolün "Akış denetimi" cümlesi, iki ucun metni, hata tablosu, OpenAPI; kilit ayrı commit). (2) **Başlamış oynatma öne
  geçer:** bir oynatmanın ilk okumasından sonraki okumaları (sayfa, devam) ilk okumasını bekleyenlerin ve HTTP okumalarının
  önüne alınır; her iki sırada geliş sırası korunur, yer yine yalnız okuma süresince tutulur. Gerekçe: o oynatmanın kapıları
  kapalıdır, canlı olayları birikir, taşarsa `ResyncRequired` olur ve dalgaya iş ekler (yukarıdaki 38 → 99). (3)
  **Boyutlandırma bir düğüm eksikken doğru olacak biçimde yapılır:** düğüm başına sınır ≈ 2 × SQL zamanlayıcısı / (api düğümü
  sayısı − 1), tek düğümde 2 × zamanlayıcı. Bedeli: bütün düğümlere aynı anda vuran bir dalgada SQL'e sınırın N/(N−1) katı
  gider (çiftte iki katı), dalganın saniyeleri boyunca. Sınırı canlı düğüm sayısına göre bölmek (mesh üyeliği bilir) M7'nin
  izleme listesindedir. Varsayılan 16 kalır; kurulum belgesi değeri SQL sunucusunun zamanlayıcı sayısından hesaplatır. (4)
  **Kullanıcı başına üst sınır:** bir kullanıcının düğümde aynı anda bekleyen ya da çalışan en çok 16 HTTP yakalama okuması
  olur (üç cihaz × (dört doldurma + bir `/sync`)); fazlası aynı `429`'u alır. Sabittir, ayar değildir: bozuk bir istemci
  herkesin resume'unu kendi kuyruğunun arkasına koyamaz. (5) Üreteç `429`'u `retryAfterMs` sonra yeniden dener ve ayrı sayar
  (bugün hata sayıp bırakıyor; varsayılan boyutta `429` hiç oluşmadı). (6) İstemci çekirdeği `/sync` ve doldurmada `429`
  aldığında `retryAfterMs`'ten önce yeniden denemez (bugün kendi geri çekilmesi 1 sn'den başlar, sunucunun değeri de 1 sn'dir:
  görünür fark yok, kural protokolündür). (7) Sınırı aşan Hello'nun yetki denetiminde bayat işaretli önbellek girdisinin
  yeniden yüklenmesi kabulden geçmeyebilir: kabul edilir (seyrek, tek okuma). (1)–(6) `m3-catchup` paketidir; yük koşusu
  yoktur, davranışı testler sabitler. Dalga satırına, 500M indeks işi işlemcileri bırakınca kaydın düzeninde bir tanı çifti
  alınır; sessiz yeniden alım ondan sonradır.
  (gu) **`m3-catchup` birleşti (2026-12-02): (gt)'nin (1)–(6) maddeleri kuruldu.** Kabulün iki bekleme sırası var (başlamış
  oynatmaların sonraki okumaları önce; ilk okumalar, `/sync` ve `/changes` geliş sırasıyla), sınır tektir ve hiçbir yol yeri
  SQL okumasından uzun tutmaz. Kullanıcı sayacı yalnız HTTP okumalarını sayar, reddedilen okuma sayılmaz, iptalde ve düğüm
  durunca düşer. Sözleşme: protokolün cümleleri, iki uçta `429`, OpenAPI ve istemci tipleri; kilit ayrı commit'tedir. Üreteç
  `429`'u uzlaşma penceresi içinde `Retry-After` sonra yeniden dener ve ayrı sayar (`catchUpRetried`). İstemci çekirdeği `429`
  sonrası `retryAfterMs` dolmadan yeni `/sync` ya da yeni doldurma başlatmaz. İki dakika dizisi eklendi (`catch_up.wait_ms`,
  `catch_up.queued`; düğüm ve dakika başına 38 → 40 satır). Akışlar ve başvuru sunucusu değişmedi. *Kararlar:* (1) Protokol
  cümlesinde kullanıcı sınırı "16 HTTP yakalama okuması" olarak düzeltildi (benim cümlemde "HTTP" eksikti; kod ve (gt) (4)
  böyleydi). (2) `catch_up_rejected` nedeni ayırmaz (sıra dolu ya da kullanıcı sınırı tek sayıdır): kabul edilir, ikisi de
  aynı yanıttır; ayrım gerekirse kapalı kümeden bir etiket eklenir. (3) Çalışmakta olan bir doldurmanın sonraki sayfaları
  istemcinin beklemesine uymaz (yalnız yeni başlayanlar bekler): kabul edilir, başlamış iş biter. (4) Üreteç gövdedeki
  `retryAfterMs` yerine `Retry-After` başlığını okur (tam saniye, yukarı yuvarlı): kabul edilir. (5) Bütçeyi aşan Hello
  yolunun iki çağrı yeri testle sabitlenmedi (seyrek yol): kabul edilir.
  (gv) **`m3-web-fixes7` birleşti (2026-12-02): pilotun ilk ajan oturumlarının web bulguları.** *Yükleme ve bağlantı:*
  sonradan yüklenen bir parça yüklenemezse kalıcı bozulmaz; yerinde "Bu bölüm yüklenemedi…" notu ve "Yeniden dene" çıkar,
  bağlantı dönünce kendiliğinden denenir; "yeni sürüm" metni yalnız kanıt varsa gösterilir (giriş betiği değişmiş ya da parça
  404/410). Çekirdek platformun ağ sinyalini kullanır (`WsClientOptions.network`, çekirdeğin tek yeni genel yüzeyi): ağ yokken
  geri çekilme tırmanmaz, ağ dönünce deneme 2 sn içine çekilir, açık bağlantıda sinyal değişince bir Ping daha gider. Sırada
  bekleyen gönderim ve silme öyle adlandırılır ("Sırada: …", "Bağlantı gelince silinecek"). *Adlar:* kanal, takım ağacının
  dışındaki her yerde "kanal · takım" diye adlandırılır (tek kural, veri katmanında); aynı adlı kanal oluşturulmaz (uyarı ve
  "Kanala git" ya da "Katıl"), aynı adlı takımda not çıkar, engellenmez. *Arama ve atlama:* yanıt isabeti konusunu açar; atlama
  hedefi işaretlenir, sekme durağı olur ve odağı alır (alan, iletişim kutusu ya da menüden almaz); parçacığın kesik ucunda
  yarım sözcük atılır. *Yeni:* grup ayrıntıları iletişim kutusu (üyeler, kişi ekleme, sahibin çıkarması, ayrılma). Metinlerde
  "anmak" yerine "bahsetmek" ve "herkese seslenmek". *Sayılar (paylaşılan makine, tanı):* ilk yük 236,3 → 241,8 kB (kapı 250);
  HTML'den ilk liste ve zaman çizelgesi satırına +15–25 ms; geçiş, kaydırma, gönderim ve atlama satırlarında tutarlı bir
  kötüleşme yok. *Kararlar:* (1) İlk yükün ve soğuk açılışın bedeli kabul edilir (bütçelerin içinde; karşılığı, bağlantısız
  açılan parçanın uygulamayı bozmamasıdır). Dört küçük parçanın giriş parçasına toplanması `m3-web-fixes8`'de denenir, yalnız
  soğuk satırlar iyileşirse kalır. (2) Web veri katmanının yeni dışa aktarımları ve `useConversationName` ile
  `useConversationNamer`'ın yeni anlamı kabul edilir: bir konuşma yalnız veri katmanının adlandırıcısıyla adlandırılır, takım
  ağacı `{inTeam:true}` verir. (3) " · " ayırıcısı sabittir, katalog metni değildir. (4) Grup iletişim kutusundan eklenen kişi
  geçmişi görmez (`includeHistory` yanlış, M2 K7'nin temkinli yanı); seçeneğin kullanıcıya sunulması M3'te yoktur, pilotun
  geri bildirimine bakılır. (5) Ağ sinyali gidip geliyorsa her dönüşte deneme öne çekilir (geri çekilme büyümez): kabul edilir,
  cihaz başınadır. (6) 198–200 birimlik gövdenin ilk sözcüğü parçacıkta kesik baş sayılabilir: kabul edilir (istemci ayıramaz;
  ayrım sözleşme değişikliği olurdu). (7) Sayfa boştayken ayarlar, etkinlik ve takımlar önceden yüklenir; arama, yeni sohbet ve
  yönetim yüklenmez. (8) *İzleme:* yeniden bağlanma akışı (A3) iki paketin tam koşusunda birer kez kaldı, tek başına geçer; bir
  birim testi (`mentions.test.tsx`, sonradan yüklenen parçanın listesi) yoğun makinede bir kez zaman aşımına uğradı.
  İkisi de `m3-web-fixes8`'in görevine yazıldı. (9) **Geri dönüş satırının iki okuması:** `m3-web-switch2`'nin yazarı 26,9 →
  21,2 ms ölçtü; bu paketin iki yazarı, `switch2`'yi içeren tabanda 54 → 55 ms. Kaydın 6.3a'sındaki ayrışmayan fark (sessiz
  makinede 57, tanıda 26–30) aynı şeydir. Farkı yaratan koşulu `m3-web-fixes8` bulur; web satırının sessiz yeniden alımı ondan
  sonradır ((fo): tutmazsa adlandırılmış istisna). (10) Pilot düzeneği değişen adları izlemelidir: `m3-pilot-rig4`; pilot
  ondan sonra yükseltilir.
  (gw) **`m3-pilot-rig4` birleşti (2026-12-02): düzenek web'in yeni adlarını izler.** Düzenek hemen her şeyi katalog
  anahtarıyla bulduğu için değişen metinlerin çoğu kendiliğinden geldi; bozulanlar onarıldı (mesajın gizli "bahsetme:" sözü,
  atlama hedefinin etiketi, aynı adlı kanalın reddi, oturum kapatma korumasının ikinci düğmesi). *Kararlar:* (1) Betikli
  istemcinin bir yazması (gönderim, yanıt, bahsetme, düzenleme, silme) ancak satırı beklemeyi bıraktığında "yapıldı" sayılır;
  sırada bekleyen yazma ne yapılmış ne başarısızdır, sonra yeniden bakılır; bağlantı açıkken 45 sn yolda kalan başarısızdır.
  (2) Duran istemci hiçbir şeyi yargılamaz: durdurma, yükseltme ya da makine ayırma sırasında yazılan satır `stopping` işareti
  taşır ve başarısız sayılmaz; o an bekleyen yazma `unjudged` kalır ve ürünün kayıp denetimine bırakılır. Ekranda olmayan bir
  silme `unseen`'dir, "yapıldı" olmaz. (3) `open` çıplak kanal adını yalnız tek bir sohbet taşıyorsa açar; iki kanal aynı adı
  taşıyorsa hiçbirini açmaz, ikisini takımlarıyla listeler. (4) `status`'un "sırada" sütunu süreç belleğidir, yükseltmeden
  sonra 0'dan başlar ve bir şey kanıtlamaz; bakılacak olan günün kayıp denetimi satırıdır. (5) `start --tour` yalnız
  kanıtlar içindir, hafta onsuz koşar. *İzleme:* `remove --yes` bir kez "masaüstü kabuğu süreci 30 sn'de başlatmadı" yazdı,
  yine de her şeyi kaldırdı.
  (gx) **`m3-web-fixes8` birleşti (2026-12-02): pilotun ikinci ajan oturumunun web bulguları.** Uygulamanın kendi adresine
  giden bağlantı aynı sekmede açılır (köken sayfanınkiyle aynı, kullanıcı bilgisi yok, yol tam olarak bir sohbet, kanal ya da
  takım adresi; ötekiler eskisi gibi yeni sekmede). "Konuşmanın başı" yalnız ilk satır çizilmişken okunur. Pencere en yeni
  mesaja ulaşmıyorken gelen mesajlar "Yeni mesajlar var" düğmesiyle ve bir duyuruyla bildirilir. **Donan pencere gerçekti**
  ((gm)'deki "sınanacak"): motor açık konuşmada bir boşluğu atladığında pencere yeni mesajları göstermeyi bırakıyordu; şimdi
  sonda duran okuyucu en yeni mesajlara taşınır, yukarıda okuyan yerinde kalır ve düğmeyi görür. Mesaj biçiminde tembel devam
  yoktur (protokole tek cümle). Control+K her bölümde çalışır. Silinen mesajın etkinlik satırı listelenmez. Arama ipucu gerçek
  sırayı söyler. Paketin bulduğu ek kusur: `m3-web-fixes7`'den beri atlama hedefi gerçek tarayıcıda odağı almıyordu (liste
  satırları önce gizli çiziyor); düzeltildi. Yoğun makinede zaman aşımına uğrayan testler parçanın yüklenmesini bekler oldu.
  *Sayılar (tanı):* ilk yük 243,3 kB (kapı 250); kaydırma, ilk açılış ve atlama satırlarında kötüleşme yok; akışlar 36/36.
  *Kararlar:* (1) Dört küçük parçanın toplanması ilk yükü 238 kB'ye indiriyor ama soğuk satırları iyileştirmiyor (10 koşu,
  380,5'e karşı 380,8 ms): (gv)'deki kurala göre alınmadı. (2) Boşluk atlandığında okuyucunun baktığı eski satırlar kalır,
  sınırın üstündekiler atılır (eski ve yeni satırlar arada gizli bir boşlukla yan yana gösterilmez). (3) Açık konunun
  bağlantısına ikinci kez tıklamak konu panelini yeniden odaklamaz: kabul edilir. (4) **Geri dönüş satırının iki okuması
  çözüldü ((gv) (9)).** Saklanan pencere iki okumada da kullanılıyor; fark sayfada bir şeyin canlanıp canlanmamasıdır.
  Aracın özellik düzeyi 0'ında istemci "bağlanıyor"dur, işareti döner ve kare sınırı kapalıyken tarayıcı kareleri art arda
  üretir (21–27 ms); düzey 2 ve 3'te istemci çevrimiçidir, hiçbir şey canlanmaz ve her adım ekranın 16,7 ms'lik bir sonraki
  vuruşunu bekler (58 ms). **Dürüst okuma düzey 3'tür** (gerçek ekran böyle çalışır): `main`'de 58,3 ms (57,0–60,5), sınır 50;
  `m3-web-switch2`'nin 21 ms'si düzey 0'ın yan etkisiydi; kaydın 6.3a'sında ayrışmayan 26–30 ms'lik tanı okumaları da büyük
  olasılıkla aynı etkidir (o koşuların düzeyi yeniden sınanmadı). Kalan süre sanal listenin satırları
  iki üç ölçüm karesinden sonra çizmesidir. `m3-web-switch3` bunu dener: saklanan pencere listenin kendi durum görüntüsünü
  taşır ve liste ondan kurulur; hedef iki kare (≤ 40 ms). Dürüst bir denemeden sonra satır 50 ms'nin üstünde kalırsa
  adlandırılmış istisna olarak kayda geçer ((fo)). Web satırının sessiz yeniden alımı düzey 3'te ve bu paketten sonradır.
  (gy) **Pilotun üçüncü ajan oturumu (2026-12-02, 12:53–13:06 UTC; `m3-web-fixes7` ve `m3-pilot-rig4` içeren yapıyla).** On
  koltuk, 57 bulgu, "Gönderilemedi" 0. Dört okuyucu ve bir eleştirmen koda karşı ayıkladı: **kayıp ya da yanlış yerde
  gösterilen mesaj yok.** "Benim adıma yazılmış" görünen mesajların hepsi aynı kullanıcının sabahki oturumlarındandır;
  etkinlikte görünüp sohbette bulunamayan bahsetme yerindedir (koltuk, (gj)'de düzeltilen "Konuşmanın başı" yanılgısını
  okudu). Üç koltuğun "boş" gördüğü etkinlik bölümü boş değildi: düzeneğin `look` komutu uzun ekranı keserken liste bölmesini
  atıyordu. Control+K'nın takım sayfasında açılmaması `m3-web-fixes8`'de düzelmişti (o yapıda yoktu). *Kararlar:* (1) **Bir
  takımda aynı adlı iki kanal:** iki koltuk aynı saniyede "duyurular" açtı, ikisi de var. Denetim yalnız istemcidedir ve bir
  dakikaya kadar eski bir listeye bakar; yeniden adlandırma hiç denetlemez. Sunucu kuralı M4 listesinde kalır ((fz)); nedeni
  artık yazılıdır: kural, çağıranın göremediği özel bir kanalın varlığını sızdırmamalıdır (yalnız çağıranın gördüğü kanallara
  karşı denetlenir) ve var olan çiftlere ne olacağı kararlaştırılmalıdır. M3'te istemci daraltılır: oluşturma gönderilirken
  liste yeniden okunur, yeniden adlandırma aynı denetimi yapar, çift oluştuysa oluşturana yerinde söylenir. (2) **Aynı adlı
  takımlar** takım sayfası dışında ayırt edilemez; oturumun senaryosu bunu bilerek kurdurdu. M3'te değişmez (çare yeniden
  adlandırmaktır, not yalnız oluşturanın kendi takımlarına bakar); gerçek kullanıcılarda görülürse ilk aday, adlar çakıştığında
  istemcinin eklediği bir niteleyicidir. İzleme listesinde. (3) **Sırada bekleyen gönderimden vazgeçilebilir:** motor ve
  protokol bunu zaten yapıyor (işlem kuyruğunun 3. kuralı), yalnız düğmesi yoktu; "Vazgeç" eklenir. Sıradaki gönderimi
  düzenleme sunulmaz. (4) **Mesajı olmayan konuşma listenin dibine düşüyor** (yeni kurulan takımın Genel'i, yeni kanal ve
  grup): bu istemcinin ilk eşitlemesinden sonra öğrendiği mesajsız konuşma, öğrenildiği ana göre sıralanır (yerelde tutulur,
  tele gitmez). Sözleşmeye katılma zamanı eklemek (`/sync` sıcak yoldur) M4 listesindedir. (5) Küçük düzeltmeler: bağlantısız
  açılan grup ayrıntıları bağlantı dönünce kendiliğinden yüklenir; bağlantısız tepki "Bağlantı gelince kaydedilecek" der;
  bahsetme listesinin boş metni kapsamını söyler ("Bu sohbette eşleşen kişi yok."); birebir sohbetteki arama sonucu kişinin
  adını iki kez yazmaz ("birebir sohbette", kendi mesajında "{ad} ile birebir sohbette"); bildirim anahtarının erişilebilir
  adı kısa etiketidir. Yanıt isabetinde yalnız yanıt işaretlenir, kök işaretlenmez ((gb)'nin tekili); bu,
  `m3-web-switch3` birleşince yapılır (aynı dosya). (1)–(5) `m3-web-fixes9`. (6) **Düzenek (`m3-pilot-rig5`):** kesilen ekran
  iletişim kutusunu, ana bölmeyi, liste bölmesini ve yan paneli tutar, gezinmeyi ve sohbet listesini önce keser ve neyi
  kestiğini söyler; `#n` her yerde tırnaklı öğretilir (tırnaksızı kabuk yorum sayıp atıyordu); tek sözcüklü kişi adı
  reddedilir. Gönderimi başarısız kılan bir komut eklenmez; senaryodan o işler çıkar. (7) *Karar verilenler, değişmez:*
  katılınmamış açık kanal yalnız takım sayfasında sunulur (K4 (b)); kanala eklenen üyeye ayrıca haber verilmez (sistem
  mesajları kapsam dışı); gruptan ayrılanın aramasında grubun mesajları çıkmaz; "paletleri" sorgusunun "paketi"yi işaretlemesi
  (gb)'nin yazım hoşgörüsüdür; bağlantısız tam sayfa yüklemesi tarayıcının kendi hata sayfasını gösterir (M3'te çevrimdışı
  kabuk yok). (8) *Sonraki oturumun senaryosu:* ortak yapı (takımlar, kanallar, gruplar) oturumdan önce kurulur, her adın tek
  sahibi olur; koltukların tepki vereceği girdiler baştan yazılmış olur; koltuklar arası en çok bir gidiş-dönüş, yedeğiyle;
  her sekiz komutta okunmamış birebirlere ve bahsetmelere yanıt. 29 "yapamadım" satırının 2'si ürün (ikisi de karar
  verilmiş davranış), 6'sı düzenek, 10'u senaryo, 11'i koltuğun kendi süresi. *İzleme:* okundu imleci yalnız sayfa okunur
  durumdayken ilerler; başsız koltuk sayfasında etkinlik öğesinin okunmamış kalması sonraki oturumda bakılır.
  `m3-pilot-rig5` aynı gün birleşti ((6)'nın tamamı; canlı kanıtta 50 bahsetmeli etkinlik listesi kesilerek ama okunarak
  geldi). *Karar:* sığmayan bölme sonundan kesilir; bir konuşmanın ana bölmesinde bu, en yeni mesajların ve yazma alanının
  kesilmesi demektir. Sanal liste ana bölmeyi kısa tuttuğu için hiçbir oturumda görülmedi, talimat ne kaybolduğunu söyler;
  bir oturumda görülürse ana bölmenin ve konu panelinin başı ve sonu tutulur. Kısa üst şerit (bağlantı durumu) her zaman kalır.
  `m3-web-fixes9` aynı gün birleşti ((1)–(5)). Oluşturma ve yeniden adlandırma, takımın kanal listesini gönderirken yeniden
  okur (okunamazsa hiçbir şey oluşturulmaz); oluşturmadan sonra okunan listede aynı adlı başka bir kanal varsa her oluşturana
  yerinde söylenir ("Kanala git" ya da "Katıl", "Yeni kanalı aç"). Sıradaki gönderimin "Vazgeç"i bağlantı yokken ya da
  kurulurken görünür; çerçeve çıkmadıysa satır gider, çıkmış olabilirse bir silme sıraya girer ve satır bunu söyler. Mesajsız
  konuşmanın yerel "öğrenilme zamanı" yerel depoda tutulur (`ConversationView.learnedAt`, çekirdeğin genel yüzeyine eklenen tek
  isteğe bağlı alan). *Kararlar:* (a) Kanal kimlikleri zaman sıralı değildir (inceleme buldu): "hangisi eski" sorusu
  istemcide yanıtlanamaz, bildirim iki oluşturana da gider ve taraf tutmaz. (b) Öğrenilme zamanı yerel saattir, son mesaj
  zamanı sunucununkidir; karışım kabul edilir (yalnız mesajsız konuşmanın yeri). (c) Başka bir sekmede vazgeçilen gönderimi bu
  sekme satır yeniden çizilince öğrenir: kabul edilir, zaman çizelgesinin sıcak yoluna abonelik eklenmez. (d) **Çekirdeğin boyut
  bütçesi doldu:** `createChatClient` 33,96 kB (sınır 34,00). Bütçe M3'te yükseltilmez; çekirdeğe sonraki ekleme önce yer açar
  ya da bütçeyi gerekçesiyle önüme getirir. *Kalan:* tek gidiş-dönüş içindeki yarış yalnız sunucu kuralıyla kapanır (M4 listesi;
  `docs/protocol.md` "Kanal adı tekilliği (T16)"); çağıranın göremediği özel kanalın adıyla çakışma bilerek açık bırakılır (o kanalın
  varlığı sızmasın; `docs/m4-plan.md` T16).
  (gz) **`m3-web-switch3` birleşti (2026-12-02): geri dönüş ilk boyanan karede.** Konuşmadan çıkılırken liste, ölçtüğü satır
  boylarını saklanan pencereye bırakır (`Timeline.listState`, kancaların genel yüzeyine eklenen tek isteğe bağlı, içi kapalı
  alan); geri dönüşte liste bu boylarla kurulur, ilk gözleminde sona yerleştirilir ve gerçek satırlar boyamadan önce çizilir.
  Boylar yalnız satırlar, satır boyunu değiştiren girdiler, tema, dil, yakınlaştırma, genişlik ve yazı boyu aynıysa
  kullanılır; değilse bugünkü yol. *Tanı (düzey 3, doğal hız, dönüşümlü iki çift, paylaşılan makine):* geri dönüş 57,3 → 22,4
  ve 56,8 → 21,2 ms (sınır 50); ilk açılış, soğuk satırlar, 100k, atlama, ilk okunmamış, kaydırma ve gönderim eşit ya da
  daha iyi. Kare kare hesap: kütüphane, başlangıç konumu sıfır olmayan listeyi kaydırmadan önce dört kare bekliyordu. Geri
  dönüş akışı (B13) artık yerleşmiş listeyi okur; yük altında on koşunun onu geçti. Saklanan pencere başına yaklaşık 10–35 kB
  fazla bellek (elli pencerede en çok 1,8 MB): kabul edilir, nedeni ayrıştırılmadı. **Paketin durduğu nokta, ölçümün
  kendisi:** `main`'de zaman çizelgesi her ilk açılışta yaklaşık 210 ms boyunca gizli çiziliyor (kütüphane, başlangıç konumuna
  yerleşene kadar listeyi `visibility: hidden` tutuyor ve 150 ms'lik bir yerleşme süresi bekliyor); ölçüm aracı satırı
  görünür olup olmadığına bakmadan sayıyor. Kaydın 6.3'ündeki "diskten geçiş 60,8 ms", "yazmaya hazır 1.383 ms", atlama ve
  ilk okunmamış satırları bu yüzden gizli satırın DOM'a geldiği andır; kullanıcı satırı yaklaşık 205–222 ms'de görür.
  *Kararlar:* (1) **Ölçü, kullanıcının gördüğüdür.** §6'nın bitiş olayı "en yeni satırın boyanması"dır; gizli satır
  boyanmış sayılmaz. Araç düzeltilir (satır ancak görünürse sayılır) ve zaman çizelgesiyle biten bütün satırlar yeniden
  ölçülür. Kaydın 6.3'ündeki o satırlar eski araçla alınmıştır ve kullanıcının gördüğünden erken okur: "diskten geçiş ≤ 120
  ms" ve "soğuk açılış ≤ 1,5 sn" satırlarının "tutuyor" yargısı yeniden alıma kadar askıdadır; bunu kayıt yeniden alımda
  yazar. Geri dönüş satırı bu paketle gerçekten görünür süreyi okur. (2) **İlk açılış gizli evresiz çizilir**
  (`m3-web-open`): hedef, görünür ilk açılışın 120 ms'nin, soğuk açılışın 1,5 sn'nin altında olması; dürüst bir denemeden
  sonra kalırsa satır adlandırılmış istisna olarak sahibin önüne gelir. Aynı paket, yanıt isabetinde yalnız yanıtı işaretler
  ((gy) (5)). (3) Web satırlarının sessiz yeniden alımı düzey 3'te, düzeltilmiş araçla ve bu paketten sonradır.
  (ha) **Pilotun dördüncü ajan oturumu (2026-12-02, 14:42–14:57 UTC; `m3-web-fixes9` ve `m3-pilot-rig5` içeren yapıyla).** Bu
  kez bir koltuk ortak yapıyı önceden kurdu ((gy) (8)): 28 bulgu (üçüncüde 57), "Gönderilemedi" 0, senaryo sırasından doğan
  "yapamadım" satırı 10'dan 5'e indi. Ayıklama: **kayıp ya da yanlış yerde gösterilen mesaj yok.** Günün düzeltmelerinden
  koltukların bilerek denedikleri çalıştı: sıradaki gönderimden vazgeçme (ağ dönünce gitmedi), mesajsız yeni kanalın ve grubun
  listedeki yeri, kendi adresine giden bağlantının aynı sekmede açılıp mesajına gitmesi, aynı adlı kanalın oluşturmada ve
  yeniden adlandırmada reddi, listeden sonraki satırın ayrı paragraf olması, her bölümde Control+K, kesilen ekranda okunabilen
  etkinlik listesi, bahsetme listesinin yeni metni, birebir sohbetteki arama sonucu. Denenmeyenler: bağlantısız tepkinin metni,
  yanıt isabetindeki işaret, grup ayrıntılarının kendiliğinden yüklenmesi. Sekme yeniden açılınca "eksik" görünen satırlar
  düzeneğin listeyi kaydırılmış bırakmasıydı; yeni sıralamada kaybolan ya da yanlış yere düşen konuşma bulunmadı.
  **Okundu durumunda iki ürün kusuru bulundu:** (1) *İlk okunmamışı geride kalan konuşma en yeni mesajlarda açılıp her şeyi
  okundu sayabiliyor.* (bw) ilk okunmamışta açmayı söyler; okunmamışın çevresinde okunan aralıkta başkasından bir kök mesaj
  yoksa (yalnız yanıtlar, kendi mesajları, silinenler) yerleştirme sessizce en yeniye düşer ve görülmemiş bahsetmeler dahil
  hepsi okundu olur. Canlıda görüldü (133 okunmamış, sekiz bahsetme). (2) *Sona kadar okumak, en yeni sıra numarası bir yanıtsa
  okunduyu sona taşımıyor:* protokol ana görünüm sondayken `MarkRead{seq: W}` der, web görülen kökün numarasını gönderiyor;
  etkinlik öğesi "okunmadı" kalır, satırın bahsetme sayısı hiç sıfırlanmaz (sunucudaki sayı da). İkisi de yanlış
  bilgilendirmedir, mesaj kaybı değildir; `m3-web-read` düzeltir. Çekirdeğin bütçesi bu düzeltme için gerekiyorsa 34,5 kB'ye
  çıkar ((gy) (d)'nin "önüme gelir" şartı burada karşılanmıştır: protokole uyum). *Kararlar:* (3) **Sohbete git kısayolu mesaj
  alanında da çalışmalı;** Control+K alanlarda bırakılır (ileride bağlantı ekleme tuşu olabilir), ikinci tuş Control+G eklenir
  ve her yerde, mesaj alanı dahil, çalışır (Teams'in "git" tuşu); ikisi de duyurulur. (4) Arama parçacığındaki `<@everyone>`
  düz "@kanal" sözcüğüyle çizilir (kişi belirteci zaten adla çiziliyor; protokole yarım cümle); etkinlikteki "@@kanal"
  düzeltilir ve herkese seslenme sözcüğü tek bir yerde tutulur. (5) Takımın üyeler sekmesi ve kanalın üye listesi de bağlantı
  dönünce kendiliğinden yeniden okur (grup iletişim kutusuyla aynı kural, aynı metin). (6) "düzenlendi" ile "Gönderildi" ekran
  okuyucuda ayrı okunur. (3)–(6) `m3-web-fixes10`. (7) Düzenek (`m3-pilot-rig6`): zaman aşımı yanıtı neyin beklendiğini ve ne
  yapılacağını söyler (üstünü bir düğme örtüyorsa, satır kayıyorsa), `thread` iki adımını ayrı adlandırır, çizilmeyen yanıt
  için konuya yönlendirir, gönderim hangi sohbete gittiğini yazar. (8) *Değişmeyenler:* okunmamış sayısı üst sınırdır ve
  elde olmayan yanıtları sayabilir ((bw), protokol); konu panelinde okumak imleci ilerletmez; birebirde silme gönderenindir.
  *Sonraki oturum:* kurulum notu yalnız başarısız adımlardan; koltuklara "bugün dört oturum çalıştınız" ve bir kesme saati;
  günün olguları (saatler, tutarlar) kurulumda bir kez yazılır; koltuklar arası her denetim iki koltuğun da işidir.
  `m3-web-read` aynı gün birleşti ((1) ve (2)). İlk okunmamış arayışı artık imleçten yukarı, önce cihazdaki satırlarda sonra
  sunucunun geçmişinde (100'lük sayfalarla) sürer ve başkasından, silinmemiş ilk kök mesajda açar; böyle bir kök gerçekten yoksa
  en yenide açar, yalnız o zaman. Arayış bitirilemezse (ağ yok) cihazdaki en yeni satırlar gösterilir ve **imleç tutulur**:
  orada görülen hiçbir şey okundu sayılmaz; bağlantı dönünce arayış yeniden yapılır. Canlı penceredeki boşluk önce doldurulur.
  Sonda, en yeni satır görüldüyse ve pencere güncelse okundu bildirimi W'dir (yanıt geldiğinde de). Beş test `main`'de
  kaldığını, düzeltmeyle geçtiğini gösterdi; inceleme turu üç ek durumu (yanıt sondayken gelirse, tutma hiç kalkmıyorsa,
  canlı boşluk) buldu ve düzeltti. Çekirdeğin yüzeyi tek isteğe bağlı alanla büyüdü (`ConversationView.seqWatermark`, +7
  bayt); bütçe yükseltilmedi. *Kararlar:* (a) Tutma sırasında ekranda ayrı bir not yoktur ve bağlantı dönünce pencere
  kendiliğinden ilk okunmamışa taşınır: kabul edilir (açılışın yapması gereken yerleştirmedir); pilotta rahatsız ederse not ve
  düğme eklenir. (b) Kullanıcının kendi kök gönderimi tutma sırasında da imleci sunucuda ilerletir: protokolün kuralıdır,
  değişmez. (c) Uzak geride kalan okunmamış için arayışın bedeli yaklaşık (uzaklık / 100 + 2) istektir, toplam sınırı yoktur:
  kabul edilir, her adım yukarı ilerler ve döngüye giremez.
  `m3-pilot-rig6` aynı gün birleşti ((7)). Zaman aşımı yanıtı kütüphanenin kendi kaydını yalnız sınıflar (üstü örtülü,
  kayıyor, ekran dışında, bekledi), ondan metin kopyalamaz. *Kararlar:* örtülü tıklamanın canlı kanıtı alınamadı (25 denemenin
  hepsi tuttu); yanıtlar testlerle sabittir, beşinci oturumda izlenir. Düzeneğin Control+G cümlesi web paketiyle birlikte
  yayına girer: pilot, `m3-web-fixes10` birleşmeden bu düzeneğe yükseltilmez.
  `m3-web-fixes10` aynı gün birleşti ((3)–(6)); pilot 16:05 UTC'de bu yapıya yükseltildi. Herkese seslenme sözcüğü tek
  katalogdadır (`src/text`), altı yerin hepsi oradan okur; arama parçacığı tam `<@everyone>`'ı düz sözcükle çizer, kaçışlı ya
  da kod içindeki belirteç kaynak metni kalır. İlk yük 245,9 kB (kapı 250; bu paket +0,33). *Kararlar:* (a) Üye listeleri
  yalnız sunucudan yanıt gelmeyen hatada kendiliğinden yeniden okur; sunucunun reddettiği liste (403, 500) "Yeniden dene"yi
  tutar. Grup iletişim kutusu her hatada yeniden deniyor; sonraki web paketinde aynı kurala çekilir. (b) Control+G, istemci
  hazır olmadan (açılış anında) etkin değildir: kabul edilir. (c) Control+G katmanların (iletişim kutusu, menü, liste)
  içinde bir şey açmaz ama tarayıcıya da bırakılmaz.
  (hb) **`m3-web-open` birleşti (2026-12-02): ölçü görüneni sayar, ilk açılış gizli evresiz.** *Araç:* satır ancak kullanıcı
  görebiliyorsa sayılır (kendi görünürlüğü, atalarının `display` ve saydamlığı, kutusunun görünüm alanında ve kaydırıcıda
  olması, ortasına yapılan isabet sınaması); her bekleme aynı koşuda eski kuralın okumasını da yazar; hiç görünmeyen satır
  "n koşunun k'sında hiç görünmedi" diye raporlanır, ortancaya sessizce girmez. *Ürün:* saklanan boyu olmayan her yerleştirme
  (ilk açılış, atlama, ilk okunmamış, en yeniye dönüş) satırları bir kez ekran dışında ölçer, listeyi o boylarla kurar ve ilk
  gözleminde, boyamadan önce yerine koyar; zamanlayıcı ve gizli evre yoktur. Kütüphane yamalanmadı. Yanıt isabetinde yalnız
  yanıt işaretlenir ((gy) (5)). *Tanı (düzey 3, doğal hız, dönüşümlü iki çift, beşer koşu, paylaşılan makine; "önce" `main`in
  düzeltilmiş araçla okuması, parantezde aynı koşuların eski kuralla okuması):* diskten geçiş 216–218 (67–70) → 32–35 ms
  (sınır 120); soğuk açılış, yazmaya hazır 1.585–1.587 → 1.401–1.410 ms (sınır 1.500; yaklaşık 970 ms'si tarayıcının kendi
  başlangıç bekleyişi, uygulamanın payı 579–587 → 431–432); geri dönüş 25 → 25 (sınır 50); 100k'lı konuşmaya geçiş 220–222
  (69) → 38; ilk okunmamışta açılış 432–433 (200–202) → 181–193; büyümüş pencerede gönderim 178 (38–39) → 34–41; kaydırma
  p99'u ve en uzun kare iki yanda aynı aralıkta, zıplama 0 px. Bir ilk açılışta ana iş parçacığı 162 ms boş bekliyordu
  (kütüphanenin dört karesi ve 150 ms'lik yerleşme süresi); şimdi 3 ms. **Paketin bulduğu ek kusur:** `main`'de 100k'lı
  konuşmada mesaja atlama hedefine varmıyordu (on koşunun onunda hedef gizli çizilip atılıyor, liste birkaç satır üstünde
  duruyordu; eski araç gizli satırı saydığı için 65 ms okuyordu); şimdi hedef 36–40 ms'de ortada. *Kararlar:* (1) Kaydın
  6.3'ündeki "diskten geçiş tutuyor" ve "soğuk açılış tutuyor" yargıları geçersizdir: o yapı gerçekte 216 ve 1.586 ms okurdu.
  Kayıt bunu yeniden alımda, eski sayıları silmeden, yanlarına yazar. (2) Web satırlarının kayıtlı yeniden alımı bu gecenin
  sessiz penceresine eklenir (düzeltilmiş araç, düzey 3, doğal hız). (3) Soğuk açılışın payı dardır (yaklaşık 90 ms):
  yeniden alımda kalırsa satır, tarayıcının başlangıç bekleyişi ayrılmış hâliyle sahibin önüne gelir. (4) Araca test betiği
  eklenmesi (bağımlılık yok) kabul edilir. İlk yük 247,1 kB (kapı 250): kalan pay 2,9 kB'dir, sonraki web paketi ilk yüke
  ekleme yapacaksa önce yer açar.
  (hc) **Beşinci ajan oturumunun ayıklaması (2026-12-02 akşamı; on koltuk, 24 bulgu, 39 yanıt, bir "yapamadım").** Oturumun
  biçimi değişti: günün olguları kurulumda bir kez yazıldı, bir kesme saati eski oturumların kalıntısını ayırdı, ekranı soran
  her iş yanıtını ekran satırlarıyla verdi (kusur olmasa da kanıt). Kayıp ya da yanlış yere düşen mesaj yok; hiçbir ekran
  silinen metni, yanlış göndereni ya da yanlış konuşmayı göstermedi. *Koltukların bilerek denediği ve tutanlar:* ilk
  okunmamışta açılış ve sayının okudukça düşmesi (beş koltuk; açılıştaki ilk düşüş ilk ekranın satırlarıdır), mesaj ve yanıt
  alanından Control+G (taslak yerinde kalır), kendi adresine giden bağlantı, bağlantısız tepkinin metni ve ağ dönünce
  kaydı, grup ayrıntılarının, takımın üyeler sekmesinin ve kanal ayrıntılarının kendiliğinden yeniden okuması, yanıt
  isabetinde yalnız yanıtın işaretlenmesi, yanıt sayısının iki yerde uyuşması, herkese seslenme sözcüğü (parçacıkta,
  etkinlikte, önizlemede, İngilizcede; "@@" yok). *Denenmeden kalanlar:* uzun konuşmada eski mesaja atlama, bağlantısızken
  açılan okunmamış konuşmada imlecin tutulması, üstü düğmeyle örtülü yanıt sayısına tıklama, aynı adlı kanal bildirimi,
  mesajsız konuşmanın sekme yeniden açılınca yeri. *Kararlar:* (1) **Hiç çizilmemiş bir yanıttaki bahsetme sessizce okundu
  olmamalı.** Kanal sonuna kadar okununca imleç W'ye gider ((ha) (2), protokol) ve açılmamış bir konudaki "@ad" sorusunun
  bütün işaretleri (satırın sayısı, etkinlikteki "okunmadı") 150 ms içinde söner; ana akışta yalnız "1 yanıt" kalır. Bu, (ha)
  (1)'de kusur saydığımız şeyin (görülmemiş bahsetmenin okundu sayılması) yanıtlar üzerinden gelen hâlidir. İmleç kuralı
  değişmez (tek imleç; imleci yanıtın altında tutmak okunmuş kökleri okunmamış sayardı). Değişen etkinlik görünümüdür: bu
  cihazın okundu bildirimi, konu panelinde hiç çizilmemiş ve etkinlikte öğesi olan bir yanıtın (bahsetme, herkese seslenme,
  kullanıcının mesajına yanıt) üzerinden geçerse o öğe "görülmeden geçildi" diye işaretlenir ve yanıt konu panelinde
  çizilene ya da öğe açılana kadar "okunmadı" kalır; kökün yanıt düğmesi de yanıtlarda kullanıcıdan bahsedildiğini söyler.
  İşaret cihaza özeldir ve tele girmez; satırdaki sayı sunucunun sayısıdır ve söner (satır ile etkinlik bu durumda bilerek
  ayrışır). Kök düğmesindeki işaret zaman çizelgesinin satır kurma yoluna iş eklemeden yapılamıyorsa yapılmaz. Çekirdeğin
  bütçesi bu iş için 34,5 kB'ye çıkabilir ((ha)'daki gerekçeyle aynı sınıf); ilk yük kapısı 250 kB'dir. `m3-web-seen`.
  (2) **Aramada rakam içeren terim yazım hoşgörüsü almaz.** "4712" araması "471"i buldu ve işaretledi; kutu K9 "harf" der,
  rakamı hiç kararlaştırmamıştı ve kod uzunluğa bakıyordu. Numara kurumda kimliktir (fatura, sevkiyat, kayıt): yanlış numara
  döndürmek, bugünün yakın eşleşmesini dünün tam eşleşmesinin üstüne koymak yanlış mesaja götürür; yanlış yazılan numara
  sonuç vermez, kullanıcı yeniden yazar. Ayrıca hoşgörü alternatifleri yalnız hoşgörüyle bulunan sonuçta işaretlenir (tam
  eşleşen sonuçta "471" işaretlenmez). Yalnız sorgu ve parçacık değişir, dizin biçimi değişmez; sorgu yolu iş kaybeder, iş
  kazanmaz, kayıtlı ölçüsü bu gecenin yeniden alımıdır. `m3-search-numbers`. (3) *Küçük web düzeltmeleri (`m3-web-fixes11`):*
  "Sohbete git" her açılışta boş açılır; yalnız herkese seslenen mesajın satır etiketi "herkese sesleniyor"dur, "sizden
  bahsediyor" kişiye özel kalır; düzenlenmiş kendi mesajının durumu yardımcı teknolojiye tek ifadeyle gider ("düzenlendi,
  Gönderildi"); açık kanalın başlığına ayrıntı düğmesi gelir (takım sayfasındaki iletişim kutusunu açar, kapatınca sohbete
  döner); sohbet listesinin satırları toplam içindeki yerini söyler; grup ayrıntıları yalnız sunucudan yanıt gelmeyen hatada
  kendiliğinden yeniden okur ((ha) notundaki borç). Düzenlemeyle bahsetmesi kaldırılan mesajın etkinlik satırı da
  listelenmez (silmedeki kuralın aynısı; `m3-web-seen`). (4) *Düzenek (`m3-pilot-rig7`):* `look` sohbet listesinin yalnız
  görünen satırları çizdiğini ve altta kaç satır kaldığını söyler (iki oturum üst üste "satır kayboldu" bildirildi; satır
  eksik değildi); aynı adlı iki denetimi bulunduğu bölgeyle ayırır; yeniden yüklemede başlığın oturmasını bekler; AGENT.md'ye
  üç cümle (çok satırlı mesaj ağaçta tek paragraf okunur; takımın kanalları sayfa açıkken iki yerde listelenir; liste
  görünen satırları çizer). (5) *Değişmeyenler:* okundu sayılan satır ekranda bütünüyle görünendir (ağaçta olup kenarda
  kesilen satır sayılmaz); düzenlenen mesajın eski metni gösterilmez; iletişim kutusu açıkken Control+G bir şey açmaz;
  birebir sohbetteki arama satırının sözü. (6) *Sonraki oturum* denenmeden kalanlara harcanır, her işin ön koşulu işin içine
  yazılır; koltuklar arası denetim iki tarafta da "yaptım / gördüm" yazışmasıyla kapanır; haiku koltuklarına işleri bitince
  yapacakları ikinci bir liste verilir.
  `m3-search-numbers` aynı akşam birleşti ((2)). Kökünde herhangi bir ondalık rakam bulunan terim genişlemez ("4712",
  "f5101", "şube4712"; ekli "4712'yi" de); sorgunun hiçbir terimi genişleyemiyorsa terim sözlüğü hiç açılmaz. Parçacık,
  sonucun sınıfı hoşgörü ise alternatifleri işaretler; bir terimi tam, öbürü alternatifle eşleşen sonuç hoşgörü
  sınıfındadır ve işaretlerini korur. Kesin yürüyüşe iş eklenmedi; dizin biçimi, çözümleme ve sıralama aynıdır; kutu K9 iki
  cümle aldı. Yedi yeni sınama eski kodda kalır. *Kararlar:* (a) Kural sorgunun terimine bakar: rakamsız bir sözcük,
  hoşgörüyle rakam yapışık bir köke ("beta" → "beta2") genişleyebilir; kullanıcı numara yazmamıştır, bırakılır. (b)
  İşaretleme sonuç düzeyindedir, terim düzeyinde değil (hoşgörü sınıfındaki sonuçta tam eşleşen terimin alternatifi de
  işaretlenebilir): pilotta görülürse ele alınır. (c) Eski yapının verdiği bir hoşgörü imleci, yalnız rakamlı sorguda,
  yükseltmenin üzerinden sonraki sayfada birkaç sonucu atlayabilir: kabul edilir.
  `m3-pilot-rig7` aynı akşam birleşti ((4)). `look` sohbet listesinden sonra, çizilmeyen satır varsa, altta ve üstte kaç
  satır kaldığını ve onlara nasıl gidileceğini yazar: satırlar yerini söylüyorsa (`m3-web-fixes11`) sayı kesindir, yoksa
  kaydırma kutusundan "yaklaşık" bir aralıktır. Adı birkaç şeye uyan tıklamada her aday bulunduğu bölgeyle yazılır ve
  yalnız yeri farklı olan iki aday için "aynı denetim iki yerde" denir. Yükleme komutları (reload, open-tab, open-link)
  başlığı bir saniye değişmeden kalınca, en çok dört saniyede okur; hâlâ değişiyorsa bunu söyler; takımsız oturmuş bir
  başlıkta "kanalsa takım adı az sonra eklenir" notu düşer. Canlı kanıt paketin kendi küçük pilotunda alındı (26 sohbetlik
  listede her okuma 26'ya toplanıyor) ve pilot kaldırıldı.
  `m3-web-fixes11` aynı akşam birleşti ((3)). Kanal ayrıntıları başlıktan açılınca takım sayfasına gidilir
  (`?channel=…&back=…`), kapatınca tarayıcı geçmişinde bir adım geri dönülür ve odak başlıktaki düğmeye gelir (inceleme
  turunun bulduğu eksikti); kullanıcı kanaldan ayrıldıysa ya da kanal bulunamadıysa takım sayfasında kalınır. İlk yük
  247,68 kB (bu paket +0,59; kapı 250). *Kararlar:* (a) Ayrılma ve "kanalı aç" bağlantısından sonra geçmişte eski bir
  giriş kalabiliyor (Geri, artık üyesi olunmayan sohbete ya da ayrıntı → sohbet sırasına düşer): sonraki web paketine
  yazılır. (b) Düğme, grubun simgesini kullanır ve adında kanal adı yoktur ("Kanal ayrıntıları").
  **Sahibin ekranında görülen kimlik penceresi (2026-12-02 akşamı).** Akış testlerinin başsız Edge'i, giriş sayfasının
  sessiz Windows denemesine düğümün verdiği `401 WWW-Authenticate: Negotiate` yanıtında işletim sisteminin kimlik
  penceresini açtı (makine etki alanında değil, adres IP). *Test tarafı:* akışların tarayıcıları bu ucun reddini meydan
  okuma başlığı olmadan alır (akışlar Negotiate ile giriş yapmaz), pencere açılamaz. *Ürün tarafı:* M1'in niyeti
  "tarayıcı parola sormasın"dı ve laboratuvar listesi bunu IP ile açılışta bekliyordu; ön gözlem tersini gösteriyor.
  Etki alanı dışındaki ya da adresi intranet bölgesinde saymayan istemcide gerçek kullanıcı da bu pencereyi görebilir.
  `lab-signin.md` §1'e madde eklendi; sessiz denemenin ne zaman yapılacağı (her açılışta, yönetici ayarıyla, yalnız
  düğmeyle) pilotun yeri konuşulurken sahibin önüne gelir. M3'ün kapsamı değişmez.
  (hd) **`m3-web-seen` ve `m3-index4` birleşti (2026-12-02 gecesi); arama satırı için bir kural.**
  *`m3-web-seen`* ((hc) (1) ve (3)'ün son maddesi). Bu cihazın okundu bildirimi, konu panelinin hiç çizmediği ve etkinlik
  satırı olan bir yanıtın üzerinden geçerse satır "görülmeden geçildi" işareti alır: işaret cihazda satırla birlikte
  saklanır (yeniden yüklemede kalır), kabloya çıkmaz, başka cihazdan öğrenilen imleç işaret koymaz. Panel yanıtı çizince,
  satır Etkinlik'ten açılınca ya da yanıt silinince / artık bahsetmiyorsa kalkar. Kökün yanıt düğmesi üç biçimde söyler
  ("yanıtlarda sizden bahsediliyor", "yanıtlarda herkese seslenildi", "görmediğiniz yanıt var"). Düzenlemeyle bahsetmesi
  kalkan mesajın satırı listeden düşer. İmleç kuralı, `MarkRead`, sunucu ve protokol aynıdır. İnceleme altı bulgu verdi,
  dördü düzeltildi (okuma bildirimindeki ek iş tek okumaya indi ve 500 satırlık dolu bir günlükle ölçüldü: gerileme yok;
  işaret ile "görüldü" arasındaki yarış; panelin geç çizilen satırları; kullanıcı değişince eski okuma). Çekirdek 34,49 kB
  (bütçe 34,5), ilk yüke payı +0,24 kB. *Kararlar:* (a) Kullanıcının kendi kök mesajı da imleci ilerletir (bu cihazın
  `Ack`'i) ve bugün işaret koymaz: aynı kusurdur, işaret konur; sonraki web paketine yazılır ve çekirdek bütçesi o pakette
  35,0 kB olur (asıl kapı ilk yükün 250 kB'ıdır). (b) Kullanıcının kendi konusuna gelen her yanıt da işaret alır: yazıldığı
  gibi kalır; gürültü yaparsa pilot gösterir ve o zaman bahsetme ile herkese seslenmeyle sınırlanır (altıncı oturumda
  görev). (c) Düzenlemeyle geri gelen bahsetme işareti geri getirmez; "görüldü" belleği oturumluktur: kabul edilir.
  *`m3-index4`.* 500M belgelik indeks biçim 4 ile yeni klasöre kuruldu (8 işlemcide 7 sa 15 dk, 19.154 belge/sn; 105,4 GB,
  49 parça); yeni yürüyüş eskisine karşı 2.760 sayfada sınandı, fark 0; eski indeks `index-format3` adıyla yanında durur.
  Yük aracının arama raporu artık her isteği kendi süresiyle yüzdeliğe sayar ((gs) (2)); yalnız 200'lerin sayısı
  `only200` altında yanındadır. *Tanı* (hiçbir satırı kapatmaz; api düğümü ve arama süreci aynı 8 işlemcide, 20 sorgu/sn,
  1 + 10 dk, 13.335 istek, 200 olmayan 0): yüksüz p99 77,7 ve 74,4 ms; canlı yükle 100,6 ve 105,8 ms (sınır 100). Bağımsız
  denetçi bütün satırları ham dosyalardan yeniden hesapladı (fark yok) ve üç şeyi düzeltti: (i) p99 sayımla belirlenir:
  134. en yavaş istektir, yani 100 ms'yi en çok 133 istek aşabilir; on altı terimli sınıf ile sıradan kullanıcının dört
  terimli sınıfı tek başına 95–98 yer tutar (ağır kullanıcının 16'sı, sıradan kullanıcının 62–65'i, dört terimlide 17);
  yük altında öteki sınıflardan 40–65 istek eklenir. (ii) Bu eklenenlerin nedeni yalnız işlemci paylaşımı değildir: api
  düğümünde yük altında 105–123 ms'lik engelleyici 1. kuşak GC duraklamaları ölçüldü (o anda yoldaki ucuz istekler 90–134
  ms sürdü), yetki okumasının en kötüsü de 44'ten 128 ms'ye çıkıyor. (iii) Kaydın düzenindeki 8 yan yana okuma beklenen
  payı vermez: yan yana okuma 6.683 sayfanın 8'inde devreye girdi. Denetçinin öngörüsü: üç koşunun en kötüsü 100 ms'nin
  iki yanından birine düşer. *Kararlar:* (1) (gq) (2)'nin ilk adayı uygulanır: **toleransa genişleyecek terimi sekizden
  çok olan sorguda yazım toleransı hiç denenmez** (K9 kutusu bir cümle alır). Uzun sorgu bir cümledir, kullanıcı o
  sözcükleri arar; her terimi dokuz seçeneğe açan ikinci yürüyüşün bedeli büyük, faydası azdır. Sekiz ürüne göre seçildi,
  ölçümün karışımına göre değil (karışımda 4 ve 16 terimli sınıflar var; 5 ile 15 arasındaki her sınır aynı ölçümü
  verir: **yanlış çıktı, sayım (he) (1)'de düzeltildi**); dört terimli sorgu toleransını korur. Paket `m3-search-terms`; kayıtlı yeniden alım ondan sonra, tek yapıyla
  alınır (bir gecede bir kayıt; yazı tura bir kayıtlı küme harcanmaz). (2) GC duraklamaları bu gece ayrı paket olmaz:
  yeniden alım her koşuda api düğümünün en uzun duraklamalarını ve dalga dakikasına düşenleri yazar; bir satırı onlar
  belirlerse aday bir GC ayarıdır ve ölçümle seçilir. (3) Yeni indeks, SQL'de duran ve önceki yük koşularının yazdığı
  3,7M mesajı içermez (tohum aracı yalnız üretilmiş akışı tarar; ürünün yeniden kurması SQL'den okur, etkilenmez) ve
  tanının canlı beslemesiyle 501,8M belgeye çıktı: ikisi de ölçümün koşuludur, kayda yazılır. (4) Ağır kullanıcıda on
  altı terimli sorgu 330–430 ms'dir: (gq) (1)'deki kabul sürer.
  (he) **`m3-search-terms` birleşti (2026-12-03); sekiz sınırı karışıma dokunmuyordu, GC duraklamaları iki satırı birden
  belirliyor.** *Ne var:* `QueryPolicy.TypoMaxTerms` (8). Sınırı aşan sorguda hiçbir terim genişlemez, terim sözlüğü
  açılmaz, ilk sayfa katı sayfadır; sınırın altında davranış bayt bayt aynıdır. Eski yapının verdiği toleranslı imleç hata
  vermez ve sonuç yinelemez: liste imleçten sonraki katı sonuçlarla sürer. K9 bir cümle aldı; sözleşme dosyalarına
  dokunulmadı; indeks biçimi, çözümleme ve biçim seçimi aynı. *(hd) (1)'in yanlışı:* karışımın on altı sözcüklü sorgusunda
  toleransa genişleyen terim **tam sekizdir** (öteki sekiz sözcük üç harfli); "genişleyecek terimi sekizden çok" diye
  yazdığım kural bu yüzden ölçümde tek yer boşaltmadı. *Sayılar* (tanı; hiçbir satırı kapatmaz). Süreç içi sonda (16–23,
  dört yan yana, 20 sorgu/sn, 501,8M belge): bütün karışımda sayfa p99 72,0 ms (sekizde; dünkü 91,4'ten inişi koddan değil
  indeksin durumundan), on altı sözcüklü sınıf tolerans almayınca 54,3 ms; 100 ms'yi aşan sayfa 27'den 8'e, sınıfın
  sıradan kullanıcıdaki p99'u 252'den 95 ms'ye iner (ağır kullanıcıda 337'den 140'a). Uçtan uca, canlı yükle, sınıf
  toleranssız (etiketli tanı yapısı): p50 9,95, p99 **105,34 ms**; 100 ms'yi aşan istek sınıf sınıf (ağır 16 sözcük /
  sıradan 16 sözcük / 4 sözcük / ötekiler) 16 / 19 / 41 / 84 = 160, dünkü iki koşuda 16 / 62 / 17 / 43 = 138 ve
  16 / 65 / 17 / 65 = 163 (geçmek için en çok 133). Yani kural sıradan kullanıcıda 43–46 yer boşaltıyor, ama boşalan yeri
  öteki sınıflar dolduruyor. Toleranslı sayfanın bedeli genişleyen terim sayısına (4, 6, 8) bağlı değil: bedel ikinci
  yürüyüşün kendisidir. *GC okuması (yük raporlarından, liderin).* Tanının düzeninde (api düğümü 8 işlemcide, arama süreci
  yanında, `Debug` günlükle) 20 dakikada 341 toplama, toplam duraklama 21,2 sn (sürenin %1,8'i), 100 ms ve üstü 22
  duraklama, biri 771 ms'lik engelleyici 2. kuşak. Kayıtlardaki düzende (16 işlemci; M2'nin üçüncü kümesi ve M3'ün madde 3
  koşuları) 130–250 toplama, toplam 4–11,5 sn (%0,4–1,0), en uzunlar 70–115 ms. İki düzende de **her toplama düğümü
  ortalama 35–60 ms durdurur.** Gönderim→onay p99'u (sınır 30 ms) ancak duraklamalar sürenin %1'inin altında kaldıkça
  tutar; arama satırındaki "öteki sınıflar" da aynı duraklamalara denk gelen ucuz isteklerdir. İki satır aynı şeye
  yaslanıyor; tanının düzeni (8 işlemci, `Debug` günlük) bunu kaydın düzeninden ağır gösteriyor, ne kadar ağır
  gösterdiği bilinmiyor. *Kararlar:* (1) **Sayılan, sorgunun sözcükleridir** (metin sorgusunun her terimi; tırnaklı öbek
  tek terim), genişleyebilenler değil; sayı sekiz kalır. "Uzun sorgu bir cümledir" gerekçesi sorgunun boyuyla ilgilidir,
  kullanıcıya da böyle anlatılır ("sekizden çok sözcüklü sorguda yazım toleransı yok"; sahibe 2026-12-02'de böyle
  söylendi). Karışımda 4 ve 16 sözcük var: 5 ile 15 arasındaki her sınır artık gerçekten aynı ölçümü verir; dört sözcüklü
  sorgu toleransını korur. (2) **GC paketi yeniden alımdan önce gelir** (`m3-gc`, (hd) (2)'deki aday): her toplamanın
  neye harcandığı ve engelleyici 2. kuşağın nedeni bulunur; belgeli çalışma zamanı ayarları ölçümle denenir (ilk aday
  DATAS'ın kapatılması); koşular `Debug` günlüksüz alınır, taban ile seçilen ayar kaydın düzeninde de (düğüm ve arama
  16–31'de, pilot yanında koşarken) koşulur; her koşuda iki satır birlikte okunur (aramada 100 ms'yi aşanlar sınıf sınıf,
  gönderim→onay ve yayılım p99'u, duraklamaların listesi ve süredeki payı). Açıkça işe yarayan ayar ikili dosyaya girer;
  yaramazsa yapısal neden kanıtıyla yazılır ve ayrı pakete kalır. (3) **Acele yok:** pilot haftası 2026-12-10'da biter,
  M3 ondan önce kapanamaz; kayıtlı yeniden alım belli bir gecede değil, iki satır tanıda payla geçtiğinde alınır.
  (4) `ResumeReplayTests`'in bir testi (başlamış bir yeniden oynatmanın sayfa okuması, sırada bekleyen HTTP okumasının
  önüne geçer) bütün proje koşusunda iki kez düştü, tek başına geçiyor. Dalga dakikası bu sıraya yaslanır: `m3-admission-order`
  paketi yarışın testte mi kabul sırasında mı olduğunu bulur ve düzeltir. *Sonuç (aynı gece birleşti):* kabul sırası
  doğrudur ve değişmedi; yarış testteydi (iki beklemenin hangisinin önce bittiğini `Task.WhenAny`'den okuyordu, iş
  parçacığı havuzu bu sırayı sabitlemez). Test artık sayfa okuması yuvayı tutarken kuyruğu okur; yük altında eski gövde
  3.000 turda 2.940 kez yanlış sırayı gördü, yenisi 5.000 turda 0; kabulü bozan değişiklik testi düşürüyor. (5) İndeks canlı beslemeyle 502.772.766 belgeye
  çıktı; kayıt her koşunun başındaki sayıyı yazar. (6) Ağır kullanıcının on altı sözcüklü sorgusu tolerans almayınca da
  100 ms'yi aşar (katı yürüyüş yaklaşık 140 ms): (gq) (1)'deki kabul sürer. (7) **`m3-web-fixes12` birleşti (2026-12-03).**
  Bu cihazın kendi kök mesajı (`Ack`'i ya da girdisi hâlâ giden kutusundayken gelen kendi olayı) imleci ilerletince geçtiği
  yanıtlara okuma raporuyla aynı "görülmeden geçildi" işaretini koyar; aynı yazımda saklanan yanıt da işaretlenir ve onay
  yolu günlük okumasını beklemez (inceleme bulguları, düzeltildi). İşaretlenecek bir şey yokken onay, bellekteki en çok
  500 öğe üzerinde bir döngü öder (1–2 µs; tanı). Başlığın açtığı kanal ayrıntılarında kanaldan ayrılınca ya da "kanalı
  aç" denince geçmişte bayat giriş kalmaz; ayrıntı girişi durumunu tarayıcının geçmiş girdisinde taşır (yeniden yüklemede
  kalır). Boyut: ilk yükleme 247,86 kB (sınır 250), `createChatClient` 34,82 kB (bütçe 35,0'a çıktı). *Lider kararları:*
  (a) `Ack`'i yeniden bağlanmada kaybolan gönderimde imleci `/sync` satırı ilerletir, işaret konmaz: seyrek, kabul
  (`docs/client-core.md`'de bir cümle). (b) Ayrılmadan ya da "kanalı aç"tan sonra İleri eski ayrıntı girişini yeniden
  açabilir; kapatınca takım sayfasına düşer, yer kaybolmaz: kabul (madde yalnız Geri'yi söylüyordu). (c) Okuma raporu
  günlük okumasını hâlâ bekler (gönderim yolunda değil): dokunulmadı. `e2e/flows.md` B1'e iki Geri denetimi oturum 6'nın
  görev listesiyle birlikte yazılır.
  (hf) **`m3-gc` birleşti (2026-12-03): DATAS kapalı, gönderim satırı açıldı; arama satırını artık duraklamalar
  belirlemiyor; ölçüm makinesinde bellek dar.** *Ne var:* `yanki.exe` her rolde sunucu GC ile ve DATAS kapalı çalışır
  (`GarbageCollectionAdaptationMode=0`; çalışma zamanı yapılandırmasını bir test korur); sekiz sınırı sorgunun her terimini
  sayar ((he) (1)); düğümün dökümü her toplamayı bir satır olarak tutar (`gc.collectionLog`, yalnız dökümde). *Sayılar*
  (tanı; kaydın düzeni, `Debug` günlüksüz, 15.000 kullanıcı + 20 sorgu/sn; sekiz koşu, indeks 502,8M→508,7M belge).
  DATAS açıkken api düğümü bütün yük boyunca **tek yığınla** kaldı: 20 dakikada yaklaşık 430 toplama, duraklamanın payı
  %2,4, kuşak 0 toplaması yaklaşık 57 ms (33 ms tek iş parçacığıyla yaşlı kuşağın kart taraması). Kapalıyken 16 yığın,
  yaklaşık 22 toplama, pay %0,13–0,17. Gönderim→onay p99'u 44–64 ms'den **6–20 ms**'ye indi (sayılan dört koşunun
  üçünde yük hükmü geçti). Bedeli: api düğümünün ayırdığı bellek 1,6→2,6–2,8 GB, arama sürecininki 0,8–0,9→1,5–1,6 GB;
  en uzun tek duraklama uzadı (117–122→176–203 ms; kararlı pencerede 173 ve 203 ms'lik engelleyici 2. kuşak, neden
  `AllocSmall`), bir koşuda böyle bir duraklamanın ardından gelen yığılma konuşma başı sınırı tetikledi (149 reddedilen
  gönderim, hüküm kaldı). Arama: 100 ms'yi aşan istek önce 173 / 89 / 146, sonra 57 / 143 / 149 / 161; api duraklamasına
  denk gelen yavaş istek 86 / 64 / 79'dan 8 / 9 / 8 / 14'e indi, ama hiçbir duraklamaya denk gelmeyen yavaş istek
  25–83'ten 130–141'e çıktı. Sıradan kullanıcının 93 ucuz isteği (t1, t10, s1, g5) ayardan bağımsız her koşuda
  yavaşladı: ortanca 51, 65, 84, 92, 109, 119, 135, 150 ms. *İncelemenin itirazı (doğru):* koşu sırası ayarla
  karışık (önce üç taban, sonra hep DATAS kapalı), arama satırının iyileştiği gösterilmedi; dalga dakikası ve
  `SustainedLowLatency` ölçülmedi. *Liderin bulgusu (ham dosyalardan):* koşular boyunca makinede kullanılabilir bellek
  ortanca 4,5–6,0 GB (en az 2,2), bekleme listesi 3,7–5,4 GB, arama sürecinin çalışma kümesi 17–23 GB; indeks 101,5 GB
  (44 kesim). 127 GB'ın 70'i sahibin laboratuvar sanal makinelerine sabit ayrılmış, 15–20 GB'ı pilotun tarayıcılarında.
  Pilotun kendi SQL örneği aynı saatlerde sistemden "fiziksel bellek az" bildirimi aldı ve yoklama sorgularını yaklaşık
  160.000 kez yeniden derledi (raporun "yabancı sqlservr"i odur). %96,5 bellek yükü .NET toplayıcısının yüksek bellek
  eşiğinin çevresindedir: engelleyici 2. kuşakların ve dalgadaki uzun duraklamaların makineden gelmesi olasıdır; indeks
  sayfalarının diskten geri gelmesi de duraklamasız yavaş isteklerin adayıdır. İkisi de varsayımdır. *Kararlar:*
  (1) **DATAS kapalı kalır.** "İki satır da iki koşuda doğru yöne" koşulum arama için sağlanmadı; yine de tutuyorum:
  gönderim satırı taban yayılımının çok ötesinde iyileşti ve DATAS'ın tek yığını gecikme sınırı olan bir sunucu için
  yanlış hedeftir. Arama satırına etkisi bilinmiyor diye kaydedilir. (2) **Sıradaki paket `m3-memory`:** aynı yapı,
  pilot çalışırken ve durdurulmuşken (15–20 GB fark) arama koşusu ve dalgalı rev koşusu; toplama günlüğüne bellek yükü
  ve eşik; kayan isteklerin *işi* (3503 sayaçları) süreç içi sondayla dünkü dosyalara karşı, tohum kesimleri ile canlı
  beslemenin kesimleri ayrı; kaydın isteyeceği bellek tabanı. Paket pilotu bir kez durdurup bir kez sürdürür (liderin
  devri, komutları görev dosyasında); `m3pair` üzerindeki ayırmam bu paketin iki üç tanı koşusu için kalkar.
  (3) **Sahibe soru:** kayıtlı yeniden alım süresince laboratuvar sanal makinelerinin kapatılması (70 GB); karar
  sahibindir, `m3-memory`'nin sayılarıyla sorulur. (4) Kayıtta pilotun duraklatılması yerine durdurulması `m3-memory`'nin
  sonucuna göre kararlaştırılır. (5) Kuşak 0 bütçesi düğmeleri (`GCgen0size`, `GCgen0MaxBudget`) belgesiz ve yalnız
  ortam değişkeniyle: denenmedi, şimdilik istenmiyor; belgeli adaylar (`System.GC.HeapCount`,
  `System.GC.HighMemoryPercent`, `SustainedLowLatency`) `m3-memory`'den sonra. (6) Yapısal aday not edildi, dokunulmadı:
  15.000 bağlantının `OutboundItem[]` kuyruk dizileri (2. kuşakta 216 MB; her yayılım yazısı genç başvuru koyar, genç
  toplamanın kart taraması bunları yürür); DATAS kapalıyken toplama yirmi kat seyrek olduğu için öncelik değil.
  (7) Paketin liste dışı dokunduğu dosyalar kabul: `LuceneSearchIndexHandle.cs` (iki yorum), `InstrumentDumpService.cs`
  (bir satır), `docs/realtime.md` (bir tablo satırı).
  (hg) **`m3-memory` birleşti (2026-12-03): bellek varsayımım api düğümü için tutmadı; arama satırını ölçüm düzeneğinin
  kendi metni ile biçim seçiminin bir kör noktası, gerçek zaman satırını SQL günlük yazma takılmaları belirliyor.**
  *Ne var:* düğümün toplama günlüğü (yalnız dökümde) her toplamada toplayıcının gördüğü bellek yükünü, eşiği, kuşağı
  belirleyen koşulları ve sıkıştırıp sıkıştırmadığını yazar. *Koşular* (aynı yapı, DATAS kapalı, kaydın düzeni; pilot
  açık = A, durdurulmuş = B; pilot 03:18–04:47 UTC arasında durdu, günün satırında görünür): arama koşuları S-A1, S-B1,
  S-B2, S-A2 (indeks 510,2M→512,9M), dalgalı rev koşuları W-A1, W-B1, W-A2. *Sayılar.* (a) **Api düğümü:** yedi koşunun
  hiçbirinde engelleyici 2. kuşak yok, %96–97 bellek yükünde de; duraklamanın payı %0,09–0,14; dalga dakikasının en uzun
  duraklaması 75–91 ms (kayıtta 449–728 ms'ydi). Her koşuda iki uzun 1. kuşak toplaması kalır (166–247 ms: biri trafiğin
  15. saniyesinde, biri 2–8. dakikada `low_card` koşuluyla), bellek yükünden bağımsız (%80'de de). Varsayım A api
  düğümü için **tutmadı**. Arama sürecinde yalnız S-A1'de tuttu (18 engelleyici 2. kuşak, hepsi 100 ms'nin altında).
  (b) **Bellek ve sayfa okuma:** A'da kullanılabilir bellek ortanca 4,0–4,5 GB, B'de 12,1–12,2 GB. Diskten sayfa girişi
  duruma değil koşu sırasına uydu (3483 / 4250 / 52 / 9 sayfa/sn): durum değişince ilk koşu soğuktur, ısınınca fark
  kalmaz (100 ms'yi aşan istek S-B2'de 127, S-A2'de 129; a4 sınıfı 51 / 24 / 10 / 14). Varsayım B ısınmanın ötesinde
  **gösterilmedi**. (c) **Sürüklenme (varsayım C tuttu, nedeni düzenek):** kayan 93 isteğin hepsi tek bir konuşmanın
  (1.004 üyeli yayılım kanalı) üyelerinden gelir. Canlı yük gövdeleri rastgele harflerdir (`BodyText`), sorgu terimleri
  tohumun sözlüğündendir: kanalın yeni iletileri hiçbir sorguyla eşleşmez. Biçim seçimi eşleşmelerin görünür belgelere
  eşit dağıldığını varsayar (`FormSelection.Choose`, `Joint`), konuşma biçimini seçer (tahmin 80 µs) ve yürüyüş canlı
  beslemenin 2,61M görünür belgesinin hepsini okur (sayfa başına 3,17M posting, 117 ms; terim biçimine zorlanınca
  78 ms). İş 2026-12-02'ye göre altı kat; her koşu 10–15 ms ekler. Bu 93 isteğin 78–87'si 100 ms'yi aşar; geri kalan
  bütün istekler 49–51'dir (sınır 133). (d) **Gönderim satırı:** S-B1 ve S-B2 geçti (onay p99 4–9 ms). Kalan koşuları
  düşüren SQL'dir: 150 ms'yi aşan ekleme (olay 1092) S-A1 239, W-A1 108, S-B1 2, W-B1 6.300, S-B2 2, S-A2 2.268,
  W-A2 5.070; kötü koşularda bekleme `WRITELOG` (en uzun 1,2–6,2 sn), 15–24 GB boş bellekle de, pilot durmuşken de
  (W-B1). W-A1'de dalga dakikası onay p99 22,3 ms (sınırın altında), koşuyu yalnız 500 reddedilen gönderim düşürdü.
  *Kararlar:* (1) **Bellek tabanı geçerlilik kuralı olmaz; pilot kayıtta durdurulmaz, duraklatılır** (önceki düzen).
  Kullanılabilir bellek her koşuda gözlem olarak yazılır. (2) **Sahibe sorduğum soru geri alındı:** laboratuvar sanal
  makinelerinin kapatılması istenmiyor; bu koşular 70 GB'a iki satırda da bir bedel biçemedi. (3) **GC ayarı adayları
  kapandı** (`HighMemoryPercent`, `HeapCount`, `SustainedLowLatency` denenmez): duraklama payı %0,1, api düğümünde
  bellek kaynaklı toplama yok. Uzun iki 1. kuşak toplaması ve `OutboundItem[]` dizileri M7'nin izleme listesine.
  (4) **Canlı yükün metni değişmez; ürün düzeltilir** (`m3-search-skew`). Kör nokta gerçektir: görünür belgelerinin
  çoğu sorguyla eşleşmeyen bir kullanıcı (milyonlarca iletili bir bot ya da alarm kanalının üyesi yaygın bir sözcük
  ararsa) aynı yürüyüşü öder; maliyet eşleşmeyen görünür belge sayısıyla büyümemelidir. Sonuçlar bayt bayt aynı kalır,
  indeks biçimi (4) değişmez. Ürün düzeltmesi yetmezse düzeneğin metni o zaman konuşulur. (5) **SQL takılmaları ve
  reddedilen gönderimler için `m3-stalls`:** neden bulunur (günlük ve veri dosyası büyümesi, denetim noktası, aynı
  diske yazan indeks birleştirmeleri, Defender, diskin kendisi); bizim düzeneğimizdeyse düzeltilir, makinedeyse
  kanıtıyla bana gelir. `m3pair` ayırmam bu paketin tanı koşuları için de kalkar. (6) **Kaydın yordamına eklenenler:**
  durum değişikliğinden sonra kayıtsız bir ısınma koşusu; her koşuda olay 1092 eklemeleri (sayı, en uzun, başı çeken
  bekleme; `WRITELOG` dahil) ve belge sayısı rapora yazılır. (7) `docs/operations.md`'ye incelemenin düzelttiği cümle
  girdi (eşik makineye bağlı, yalnız arama sürecinde görüldü); "arama düğümünü SQL Server'la aynı makineye koymayın"
  cümlesi **girmedi** (tek sunuculu `--role all` kurulumuyla çelişir; `m3-stalls` disk yerleşimi için kanıt getirirse
  o zaman yazılır). (8) Yazarın testi tek başına geçip bütün koşuda 5'te 2 kalıyordu; düzeltme turu onardı (kabul).
  (hh) **Pilotun altıncı ajan oturumu (2026-12-03, 09:25–09:38 yerel; on koltuk, 20 bulgu, gönderilemeyen mesaj yok)
  ve ayıklaması (dört okuyucu; kod, belgeler, günlük).** Ayrıntı `docs/m3-pilot.md` §5'te. *Doğrulananlar:* `m3-web-fixes12`'nin
  kendi gönderim işareti ve önceki turların düzeltmeleri canlı pilotta beklendiği gibi. *Kusur, düzeltilir
  (`m3-web-fixes13`):* menüden bir öğe seçilince ya da menüden açılan pencere kapanınca odak düğmeye programla döner ve
  ipucu açık kalır. Aynı pakette denetlenir: arşivlenmiş sohbette "Yanıt dizisinde yanıtla"nın sunulması. *Kusur değil
  (tasarım ya da ajan):* silinen bahsetmenin satır işareti (protokol: silme sayacı değiştirmez), yeniden yüklemeden sonra
  üst sınır olan okunmamış sayısı ((ha)), açıkken gelen birebir mesaj, sekmesini kapatan iş arkadaşının çevrimdışı
  görünmesi, başında duran grupta yukarı kaydırma, silinmiş mesajdaki eylemler ((fn)). *M4 listesine:* (1) sohbet listesi
  satırının saati thread yanıtlarını sayar, önizlemesi saymaz (saat hiç kararlaştırılmamıştı): satır son etkinliği
  adlandırmalı ("yanıt: …") ya da sıra ve saat son kök mesaja göre olmalı; ilki çekirdek sorgusu, ikincisi sözleşme
  ister. Yalnız saati kökünkine çekmek sırayla saati ayırır, yapılmadı. (2) Görülmemiş thread bahsetmesi varken satırın
  "Sizden bahsedildi" işaretini koruması: (hc) (1) kararı duruyor (satır ile etkinlik bilerek ayrışır), ama iki ajan
  satırda da işaret bekledi; çekirdekte 6–10 satır, boyut bütçesinin kalanını yer. *İzlenir:* betikli istemci 15'in tek
  okuma zaman aşımı (düzenek olası). Oturum yük bayrağı alınmadan koştu (ölçüm paketleri kod aşamasındaydı).
  *`m3-web-fixes13` birleşti (aynı gün; inceleme bulgusuz):* ipucu odakla yalnız odağı bir tuş (Tab, oklar, Home, End,
  sayfa tuşları) oraya taşıdığında açılır; programla dönen odak (menü, açılır pencere ya da iletişim kutusu kapanınca,
  pencere geri gelince) açmaz; fareyle üstüne gelmek değişmedi. Arşivlenmiş sohbette "Yanıt dizisinde yanıtla" sunulmaz
  (sunucu orada her gönderimi reddeder); yanıtı olan kök, özet düğmesiyle salt okunur açılır. İlk yük 247,86 → 248,07 kB
  (sınır 250). Kit ipucunu sınayan testler düğmeye `user.tab()` ile gider.
  (hi) **`m3-stalls` birleşti (2026-12-03): takılmaların bizim payımız dosya büyümesiydi ve giderildi; kalanı ölçüm
  makinesinin diski, dalga dakikasının kendi kenarı ve senaryonun kendi ürettiği reddedilen gönderimler.** *Ne var:*
  `docs/operations.md`'de "SQL dosyaları ve disk" paragrafı (dosyaları önceden büyütün, günlüğü yazma gecikmesi tutarlı
  bir diske koyun, denetim noktası hedefi 60 sn kalsın). Düzenekte (depoda değil): `m3pair` veritabanı 30.000 / 3.072 MB'a,
  `m3search` 10.000 / 3.072 MB'a, iki örneğin `tempdb`'si 256 / 128 MB'a önceden büyütüldü; `SqlSide.cs` değişmedi (çıplak
  `CREATE DATABASE` takılmayı büyütüyordu, üretmiyordu). *Bulgular.* (a) **Büyüme:** önceki yedi koşunun 1 sn'yi aşan 12
  takılmasından 4'ü bir veri ya da günlük dosyasının büyüdüğü anda başlıyor. (b) **Disk:** C: diskinde 10 sn ile 9 dk
  süren yavaş dönemler var (disk o sırada yalnız 10–25 MB/sn yazıyor). O dönemlerde yavaşlayan, veritabanının dört
  saniyede bir yaptığı 18–20 MB'lık denetim noktası yazma patlamasıdır (yazma başına 25–120 ms); günlük yazmaları
  patlamanın arkasında bekler, eklemeler `WRITELOG`'da 150 ms–1,3 sn kalır. Aynı diske 8 KB yazan ayrı sınayıcının
  ortancası o dönemlerde de 0,2–0,4 ms'dir: disk herkesi durdurmuyor (yazarın ilk cümlesi buydu, inceleme düzeltti);
  bütün diskin durduğu an sekiz koşuda bir kez görüldü (yazma başına 0,5–3,3 sn, bir ekleme 10 sn). Denetim noktası
  hedefi çözmedi: 0'da dakikada bir ~300 MB ve 1–2 sn'lik takılmalar, 300 sn'de dört saniyelik patlamalar yerinde.
  Yavaş dönemlerin büyük yazmaların (indeks birleştirmeleri) ardından gelip gelmediğine **bakılmadı**. (c) **Kanıt
  koşuları** (ardışık üç dalgalı rev koşusu, dosyalar büyütülmüş): 150 ms'yi aşan ekleme 736 / 51 / 47 (en uzun 1,26 sn /
  227 ms / 420 ms); sürekli evre onay p99 16,3 / 17,5 / 8,5 ms; patlama 47,2 (yavaş dönemin içinde) / 18,5 / 5,4; dalga
  22,7 / 34,3 / 20,5. Paketin "üç temiz koşu" hedefi **tutmadı**; nedenleri aşağıdaki üç açık noktadır, kabul ettim.
  (d) **Dalga dakikası diskten bağımsız kenarda:** altı koşuda 21–23 ms (dört kez) ya da 34 ms (iki kez; birinde yavaş
  saniye hiç yok). Api düğümünün o dakikadaki en uzun duraklaması 77–97 ms. Nedeni tanılanmadı. (e) **Reddedilen
  gönderimler senaryonun kendisinden:** 1.004 üyeli kanalda 10 sn'de 1.004 tepki (100/sn), kanalın zaten taşıdığı
  ~225 değişiklik/sn'nin üstüne biner ve konuşma bütçesini aşar (`LargeConversationDeliveriesPerSecond` 250.000 / 1.004
  = 249/sn). Her rev koşusunda ~500 ret, hepsi patlama penceresinde, hepsi 25 ms içinde yanıtlanmış; ~210–220'si kanalın
  sıradan gönderimi. Takılmalı eski koşulardaki fazlası düğümün kendi gecikmesinden: bütçe istek işlenirken alınır,
  bağlantının 8'lik sırası dolunca istek gelişte reddedilir (S-A1 138 konuşma + 364 sıra, W-B1 927 + 1.090).
  *Kararlar:* (1) **Patlama evresindeki `RATE_LIMITED` sayılır, yargılanmaz.** Senaryo (§6: kanalın bütün üyeleri 10 sn'de
  tek mesaja tepki verir) bütçeyi yapısı gereği aşıyor; sınırlayıcının reddi orada ürünün tasarlanmış yanıtıdır. Kural:
  patlama yapılandırılmışsa, hedeflenen anı patlama evresine ([patlama, +30 sn)) düşen WS `RATE_LIMITED` türüne göre
  sayılıp raporlanır; evrenin dışındaki her ret ve her HTTP 429 koşuyu eskisi gibi düşürür; düğümün dökümündeki
  `request_queue` retleri koşu boyunca 0 olmalıdır (sıra reddi düğümün gecikmesidir). Kural araca girer (`m3-reconnect`).
  Bütçe ve karışım değişmez; kayıttaki 945 / 797 / 842 olduğu gibi durur. M2'nin "aralık içindeki `RATE_LIMITED`"
  kuralıyla aynı yapıdadır. *M7 izleme listesine:* tepkiler ve gönderimler aynı teslim bütçesini paylaşır, tepki
  fırtınasında sıradan gönderim reddedilip `retryAfterMs` sonra yeniden denenir; aday, tek mesajın tepkilerini
  yayılımda birleştirmek. (2) **Diskin geçerlilik kuralı tek yönlüdür.** Gecikme satırlarını geçen koşu, içinde yavaş
  saniye olsa da geçerlidir (rahatsızlık yalnız kötüleştirir). Bir evresi kalan koşu, o evrede (i) veri dosyası
  yazmalarının ortalaması 20 ms'yi aşan en az bir saniye varsa ve (ii) evrenin 150 ms'yi aşan eklemelerinin başını
  `WRITELOG` ya da sayfa G/Ç mandalı çekiyorsa **atılır** (geçti de kaldı da sayılmaz; `vmmem` kuralı gibi), yoksa
  kalmış sayılır. Atılan koşular sayılarıyla kayda yazılır. Bir küme en çok sekiz koşudur; sekizde üç geçerli koşu
  çıkmazsa satır "bu makinede belirlenemedi" diye yazılır ve M7'nin donanımına kalır. Yazarın "yavaş saniyesi olan her
  koşu geçersiz" kuralı girmedi (geçen P3'ü atardı). (3) **Dalga dakikası için `m3-reconnect`:** p99'u neyin belirlediği
  bulunur (adaylarım: SQL zamanlayıcılarında yakalama okumalarının arkasında bekleyen gönderim deyimleri, kabul sınırı
  16 = 2 × zamanlayıcı; düğümün işlemcileri; o dakikanın dört beş toplaması; üretecin kendi gecikmesi), düzeltilir,
  ölçülür. (4) **Sahibe soru (tek, küçük):** ölçüm veritabanlarının günlük dosyalarının (iki dosya, 6 GB) sahibin
  öteki disklerinden birine konması. Yanıt gelene dek her şey C:'de kalır ve (2) uygulanır; kayıt bu yanıtı beklemez.
  (5) **Ürüne dokunulmadı.** Adaylar ölçülmedi ve M7'nin izleme listesine gitti: arama commit'inin büyük dosya önbelleği
  yazmaları (bir kez, yavaş dönemin içinde, makineyi 0,6–1,6 sn dondurdu), yavaş günlük yazmasının ardında eklemelerin
  sıraya girişi, yavaş dönemlerin birleştirmelerle ilişkisi. (6) **Tohum oturumları 168 saatte doluyor:** `m3pair`'inkiler
  2026-12-10 07:15Z'ye, `m3search`'ünkiler (2026-12-03 11:20Z'de dolmuştu) 2026-12-10 12:03Z'ye yenilendi; kaydın
  yordamı her kümeden önce bitiş anına bakar.
  (hj) **`m3-search-skew` birleşti (2026-12-03): kaymanın kendisi giderildi; arama satırının geçtiği gösterilmedi.**
  *Ne var:* yürüyüş her dilimde önce sözlüğe bakar (posting okumadan): öncü gereksinimin orada belgesi yoksa dilim
  okunmaz, kapsam belgeleri ertelenmiş sayıma gider (peşin 4.096 birim, sonra yürüyüşün kendi harcadığından fazla
  değil). Yürüyüş seçtiği biçimin tahminini aşınca iki tarama her pencereyi sırayla okur (öndeki 4×64 birim, öteki 64);
  pencereyi ilk bitiren sonrakilerde öne geçer. Seçim kuralı ve indeks biçimi (4) değişmedi; sonuçlar ve imleç eski
  yürüyüşle aynıdır (eşdeğerlik testleri, `SkewTests`). *Mekanizma:* (A) konuşma biçimi her pencerede önce kapsam
  postinglerini okuyordu, terimin hiç geçmediği canlı beslenen dilimlerde de: 3,97 M posting, 141–151 ms. (B) Terim
  biçimi ~80 ms'dir, çünkü kullanıcının görebildiği pay terimin postinglerinde küçüktür; kural 991 µs tahmin etmişti
  (V/N kanalın terimsiz milyonlarca belgesini sayıyor). *Sayılar (ılık sınayıcı, 500M, salt okunur):* kayma kümesi
  ortancası 141–151 → 4,9–5,5 ms; denetim kümesi 2,0–2,1 ms (değişmedi); yük kipinde bütün sınıflar p99 141–143 → 58–63
  ms, 100 ms'yi aşan 84–86 → 7–10. `t10from` p99 42,6–45,6 → 50,4–53,5 ms (n=395; ortancası aynı). *Uçtan uca iki koşu
  (paketin ilk sürümü):* kayma kümesinden 100 ms'yi aşan yok; toplamda 218 ve 271 aşan (sınır 133), p99 128 / 122 ms.
  İki koşu da soğuktu (indeks diskten sayfalandı: ortanca 2.845 ve 4.061 sayfa/sn; ılık koşularda 9–52). *İnceleme:*
  sekiz bulgu, yedisi düzeltildi. Önemlileri: (F2) yeni sözlük bakışları her dilimde her gereksinime yapılıyordu, eski
  tembel sıraya döndü; (F3/F4) terim biçimi seçilip eşleşmeler kullanıcının kendi yeni konuşmalarında toplandığında
  öteki tarama hiç sıra almıyordu (eşleşmeyen pencere tek turda okunuyordu): `Conjunction.Next` artık turun ortasında
  durur, ayna testinde 48.232 → 4.842 birim; (F7) zorlanan biçim yine tek başına koşar. *Kararlar:* (1) **Sınır
  tahmine bağlı kalır.** Öteki tarama en geç seçilen biçimin tahmininin dört katında başlar; ondan sonra pencere başına
  en çok 5 × ucuz tarama. "Tahminden bağımsız küçük sabit" hedefi tutmaz (sabit eşik, kuralın doğru seçtiği her uzun
  yürüyüşe ikinci taramayı ekler; ölçülmedi); kabul ettim, M7 izleme listesine. (2) `t10from`'un ılık p99'undaki
  5–8 ms'lik artış kabul (satırın yarısında). (3) **(F1) açık ve yeniden ölçümden önce kapanır.** Soğuk önceki
  koşularda kayma kümesi dışında 100 ms'yi aşan 122 ve 72 istek vardı, bu paketin soğuk koşularında 218 ve 271 (`a4`
  38 / 120, `a2` 15 / 28): paket sayfalama altında öteki sınıfları yavaşlatmış olabilir, F2 düzeltmesi soğuk
  ölçülmedi. Birleşen yapı ılık ölçülür (hemen öncesinde kayıt dışı bir ısınma koşusu, arada başka koşu yok), sınıf
  sınıf S-B2 / S-A2 ile (toplam 127 / 129, kayma kümesi 78–87) karşılaştırılır; beklenti 40–50 aşan. (4) **Arama
  koşusunun geçerlilik kuralı: ılık olmalı.** Kayıttaki her arama koşusundan hemen önce aynı düzenekte kayıt dışı bir
  koşu yapılır, arada başka düzenek koşmaz; her koşunun ortanca sayfa girişi yazılır; ortancası 500 sayfa/sn'yi aşan koşu
  soğuktur ve atılır (geçti de kaldı da sayılmaz). Gerekçe: üretimde arama düğümünün indeksi kararlı durumda dosya
  önbelleğindedir; bu makinede önbellek öteki düzeneğin indeksleri ve sahibin sanal makineleriyle paylaşılıyor. Eşik
  (3)'ün koşularıyla doğrulanır. (5) **(hi) (4)'ün yanıtı geldi (2026-12-03): sahip izin verdi.** Kapsam: sahibin
  D: ya da E: diskinde bizim tek bir klasörümüz, içinde iki ölçüm veritabanının günlük dosyaları (2 × 3.072 MB); ölçüm
  bitince silinir; başka hiçbir şeyimiz oraya yazılmaz. Seçimim E: (bir dakikalık sayaç okumasında hiç yazma yoktu;
  D:'de başkalarının küçük yazmaları var; C: o sırada yazma başına 5–17 ms'deydi). İş `m3-logdisk`: (a) arama düzeneği
  şimdi (disk sınaması, `m3search` günlüğünün taşınması, (3)'ün ılık koşuları); (b) `m3pair`, `m3-reconnect`
  birleşince (taşıma, yavaş dönemde eklemelerin hâlâ bekleyip beklemediği).
  (hk) **`m3-logdisk-a` bitti (2026-12-03; bağımsız denetçi sayıları ham dosyalardan yeniden saydı, fark yok): arama
  satırı ılık koşuda geçiyor; günlük E:'de.** *Disk:* günlük biçimli sınayıcı (4 KB, write-through, 714 yazma/sn, on
  dakika, üç diskte aynı anda): E: ortanca 0,042 ms, en kötü 1,6 ms; D: en kötü 7,3 ms; C: en kötü 19,2 ms ve 1 ms'yi
  aşan 2.435 yazma. `yanki_m3search`'ün günlüğü E:'de bizim tek klasörümüze taşındı (3.072 MB, büyüme ayarı aynı);
  sahibin diskinde tek klasör, tek dosya. *Koşular* (`main` 73e5f53, kaydın düzeni, pilot çalışırken, bayrağın tek
  tutuşunda: kayıt dışı ısınma W0, ardından M1 ve M2): W0 baştan sona soğuk kaldı (ortanca 3.967 sayfa/sn; 796 istek
  100 ms'yi aştı). M1: 100 ms'yi aşan 40 (p99 74 ms), sayfa girişi ortancası 11/sn; beslemenin onay p99'u 21,8 / 24,8 ms,
  ret yok. M2: 74 (p99 81 ms), 8/sn; 17,8 / 20,1 ms, ret yok. Sınır 133. Kayma kümesi dışında 39 ve 74 (S-B2 49, S-A2
  51). M2'nin 74'ünden 60'ı C:'nin tek ağır döneminin üç dakikasında (yazma 153 ms'ye, okuma 23 ms'ye çıkıyor); o
  dakikalar dışında M1 ve M2'de 28 ve 14 kalıyor. *Günlük:* E:'de yazma başına 0,045 ms; `WRITELOG` başı çeken satır 56'da
  1. 150 ms'yi aşan eklemeler bitmedi (2.155 ve 380, en uzun 732 ms): artık C:'deki veri sayfasını bekliyorlar
  (`PAGEIOLATCH`). `docs/operations.md`'nin paragrafına bir cümle eklendi. *Kararlar:* (1) Günlük E:'de kalır;
  `m3pair`'in günlüğü de taşınır. Ayrı bir (b) paketi yok: taşıma, yeniden ölçümün hazırlık adımıdır, ardından kayıt dışı
  bir rev koşusu gelir; o koşu disk imzası olmadan bir evrede kalırsa kayıt başlamaz. (2) **Arama satırı için diskin
  kuralı, (hi) (2)'nin eşi, tek yönlü:** geçen koşu geçerlidir. Kalan koşuda *ağır dakika* aranır (C:'nin saniyelik
  ortalama yazma gecikmesinin 100 ms'yi ya da okuma gecikmesinin 15 ms'yi aştığı en az bir saniyesi olan dakika; denetçinin
  bulgusu: 20 ms işareti aramada ayırmıyor, M1'de içeride %0,30, dışarıda %0,28). Ağır dakikaların dışındaki isteklerin
  p99'u 100 ms'nin altındaysa ve en az bir ağır dakika varsa koşu **atılır**; yoksa kalmış sayılır. Sekiz koşu sınırı
  aynen. (3) (hj) (4)'ün eşiği doğrulandı: ılık 8–52, soğuk 2.845–6.153 sayfa/sn; **500 kalır**. Isınma bir tam
  koşudur ve ölçülen koşularla bayrağın aynı tutuşundadır. (4) (hj) (3) kapandı: sınıflar tabandan kötü değil; yürüyüşün
  payı ayrıca gösterilemedi (yürüyüşün günlük satırı `Debug` düzeyinde, kaydın düzeninde yok), iki koşuya dayanır.
  (5) Küme araçlarında bu iki kümede kullanılmayacaklar: `down` (her biçimi; veritabanını ve klasörü siler), veritabanı
  yokken `up`, `yanki-seed restore` (günlüğü geri koyar). (6) **Sahibe yeni soru:** kalan bekleme veri dosyalarının
  diskinden; iki veri dosyasının (10 + 30 GB) da aynı klasöre konması izni soruldu. Yanıt gelene dek veri dosyaları
  C:'de kalır ve (hi) (2) uygulanır. (7) İzlenir: LocalDB yeniden başlayınca `tempdb` ön boyutu tutmuyor (çalışırken
  8 MB); `m3search` veri dosyasında 1,7 GB boş yer var (koşu başına 0,3 GB), kayıttan önce büyütülür.
  (hl) **`m3-reconnect` birleşti (2026-12-03): aracın patlama kuralı girdi; dalga dakikası açıklanmadı, satır hâlâ
  açık.** *Ne var:* `rateLimited.outsideBurst` (patlama evresindeki WS reddi türüne göre sayılır; evre dışındaki,
  isteğiyle eşlenemeyen ret ve her HTTP 429 koşuyu düşürür; yerleştirme test edilmiş bir yüklem), raporda
  `errors.wsRateLimitedInBurst`. Rev raporunda evre başına üretecin kendi gecikmesi ve yazmadan ölçülen onay
  (raporlanır, yargılanmaz). Düğüm kodu ve varsayılanlar değişmedi. *Tanı* (gönderimleri üreteç ile düğüm arasında tek
  tek eşleyen tanı yapısıyla beş koşu; yapı birleşmedi): dalga dakikasının en yavaş %1'inin ortalamasında üretecin
  kendi gecikmesi üç koşuda %55–66, SQL %10–19; bir koşuda SQL %51 ile başı çekiyor, birinde üreteç %44 / SQL %34.
  Üreteç dalganın ilk iki üç saniyesinde 8 işlemcisinin tamamını kullanıyor (iş parçacığı havuzu kuyruğu 475'e
  çıkıyor); gecikme dalgaya girmeyen bağlantıları da aynı vuruyor. SQL'de çalıştırılabilir kuyruk 8 zamanlayıcıda
  17'ye çıkıyor, bir gönderimin SQL aşaması 1 → 4–6 ms. p99 bir dirseğin üstünde (bir koşuda p98,5 20,9, p99 30,3,
  p99,5 47,1). Düğümün toplamaları 41–45 ms: neden değil. Yakalama sınırı 8 ve 4'te üreteç gecikmesi değişmedi,
  `ReplayComplete` p99 2,08 → 2,40 / 2,49 sn: **16 kalır** ((gt) (3) yerinde). *Kanıt koşuları* (ardışık altı; günlük
  o sırada C:'deydi; dalga yayılım / sohbet onay p99): P1 geçti (22,9 / 23,4; yazmadan 10,1 / 11,9); P2 kaldı (44,4 /
  39,7; yazmadan 37 / 33); P3 atıldı (6,9 sn'ye varan `WRITELOG` eklemeleri, 1.408 sıra reddi, 241 `UNAVAILABLE`); P4
  kaldı (41,8 / 38,5; 4,4 sn'lik eklemelerin ardından evre dışı 1.501 ret); P5 kaldı (34,4 / 32,1; yazar "atıldı"
  demişti, inceleme düzeltti: (hi) (2)'nin (ii) koşulu tutmuyor); P6 geçti (27,1 / 27,5). Geçerli beş koşunun ikisi
  geçti. Kalan üçünde yazmadan ölçülen onay da sınırın üstünde, üretecin gecikmesi ise p99 8–13 ms: "neden üreteç"
  yalnız temiz diskteki 21–30 bandı için gösterildi, **34 ms'nin üstündeki grup açıklanmadı** (inceleme F2). Yazarın
  gözlemi: denetim noktası patlamaları dört saniyede bir 7–17 gönderimi 40–60 ms'ye çıkarıyor; 150 ms eşiğinin altında
  kaldığı için yavaş ekleme satırı yok, gönderim başına kanıt da yok. *Kararlar:* (1) Rapor alanları kalır. (2) (hi)
  (2)'nin (ii) koşulu **genişletilmez** (yazarın önerisi düğümün payının sınırı aştığı koşuları atardı). (3)
  **Hatalar ve evre dışı retler:** hedeflenen anı, başını `WRITELOG` ya da sayfa mandalı çeken en az 1 sn'lik bir
  eklemenin başlangıcı ile bitişinden 10 sn sonrası arasına düşen `UNAVAILABLE`, zaman aşımı ve evre dışı ret aynı
  rahatsızlığın parçasıdır: koşu atılır (geçmiş sayılmaz) ve sayılarıyla yazılır. O aralıkların dışında bir tane bile
  varsa koşu kalır. (4) **Yargılanan sayı hedeflenen andan ölçülen onaydır; değişmez** (yazmadan ölçülen onayla
  okuma önerisi girmedi). Üretecin doyması ölçümün kusurudur, düzeneğin düzeniyle ya da aracın kendisiyle giderilir.
  (5) **Sıradaki iş `m3-wave3`:** `m3pair`'in günlüğü E:'ye taşınır ((hk) (1); ayrı hazırlık adımı beklemeden bu
  pakette); 34 ms üstü grubun gönderimlerinin nerede beklediği gönderim başına gösterilir (beklentim, sınanacak:
  günlük yazması denetim noktası patlamasının arkasında 150 ms'nin altında bekliyor ve günlük taşınınca kayboluyor);
  üreteç dalgada kendi yolundan çekilir (rev koşusunun işlemci düzeni ya da aracın kendi işi) ve kaydın rev koşuları
  için düzen önerilir; ardışık üç kanıt koşusu, hedef 24 ms. (6) *M7 izleme listesine:* birkaç saniyelik bir takılmanın
  ardından kanalın teslim bütçesi sıradan gönderimleri de reddediyor (P4'te 277, P3'te 142; birikmiş gönderimlerin
  birlikte işlenmesi olası, gösterilmedi).
  (hm) **(hk) (6)'nın yanıtı geldi (2026-12-03): sahip veri dosyalarına da izin verdi.** Kapsam: iki ölçüm
  veritabanının veri dosyaları, günlüklerin durduğu aynı klasörde; ölçüm bitince hepsi silinir; başka hiçbir şeyimiz
  o disklere yazılmaz. `yanki_m3search`'ün veri dosyası taşındı ve 10.000 → 14.000 MB'a büyütüldü (bayrak altında, küme
  durmuşken; veritabanı çevrimiçi, oturum sayısı aynı). `yanki_m3pair`'inkini `m3-wave3` kanıt koşularından önce taşır.
  Sahibe söylenen 40 GB, ön boyutlarla yaklaşık 55 GB veri + 6 GB günlük oldu; sahibe bildirildi. Yeni düzende henüz
  arama koşusu yok: `m3search`'teki ilk koşu kayıt dışıdır ve kapıdır (ısınma koşusu zaten gerekli). Beklenti,
  sınanacak: denetim noktası patlamaları C:'den çıkınca eklemelerin sayfa beklemesi de kalkar.
  (hn) **`m3-wave3` birleşti (2026-12-04): dalga dakikası geçiyor; yeniden ölçüm başlar.** *Ne var:* yük üreteci
  dalgada kendi gönderimlerini geciktirmiyor: zamanlanmış gönderimi, bağlantı boştaysa, zamanlayıcı iş parçacığı kendi
  yazar (sıra korunur); her bağlantının alma arabelleği 64 yerine 8 KB'tan başlar; üretecin toplayıcısı da DATAS'sız
  (bir testle sabitlendi). Düğüm kodu ve varsayılanlar değişmedi. Düzenekte `yanki_m3pair`'in günlüğü ve veri dosyası
  E:'de (veri 44.000 MB'a büyütüldü; ana dosyada `MODIFY FILE` yolu `RECOVERY_PENDING` ile bitti, ayır-bağla ile
  taşındı, `AUTO_CLOSE` geri kapatıldı). *Yavaş dalgalar nerede bekliyordu* (gönderim başına, üreteç–düğüm eşlemesi ve
  SQL bekleme örnekleriyle): veri dosyası C:'deyken yavaş gönderimler SQL'de veri sayfasını bekliyordu
  (`PAGEIOLATCH`, gönderim başına 50–330 ms; denetim noktasının C:'deki yazmaları o sırada 25–120 ms, bir koşuda 10
  sn); günlük E:'ye geçince `WRITELOG` kalmamıştı. Yazmadan ölçülen onayı sınırı aşan dalga: veri C:'deyken 5 dalgada
  2, veri E:'deyken 7 dalgada 0. Beklentim ((hl) 5: günlük yazması) yanlıştı; bekleyen veri sayfasıydı. *Üreteç:* dalga
  dakikasında gecikme p99'u 17,5 ms (eski yol) → 0,55–0,57 ms (sürekli evre 0,52–0,53); ilk üç saniyedeki sıçramaların
  her biri üretecin kendi toplama duraklamasıydı. *Kanıt* (ardışık üç tam koşu, kaydın düzeni, pilot çalışırken;
  yayılım / sohbet onay p99, hedeflenen andan): sürekli 3,5 / 4,3 – 3,7 / 4,5; patlama 4,0 / 5,0 – 4,7 / 5,8; **dalga
  10,7 / 14,4, 12,0 / 15,0, 10,5 / 13,4** (yazmadan 6,9–8,1 / 8,9–10,6). Ret 500–501, hepsi patlama evresinde; sıra
  reddi 0; hata 0; 150 ms'yi aşan ekleme 1 / 0 / 1; iki diskte de yavaş saniye yok. `ReplayComplete` p99 2,02–2,11 sn,
  `ResyncRequired` 0. Dalgada yazmadan 30 ms'yi aşan 93–121 gönderimin (%0,2–0,3) çoğu düğümün dalganın yedinci
  saniyesindeki 70–90 ms'lik gen1 duraklamasında. *Kararlar:* (1) **Kaydın rev düzeni değişmez** (üreteç 0–7, SQL
  8–15, düğüm ve arama süreçleri 16–31; pilot kayıtta duraklatılır). (2) **Dalga için ayrı yargılanan doygunluk
  denetimi kurulmaz.** Geçen dalga geçerlidir (üretecin gecikmesi sayıyı yalnız büyütür); kalan bir dalgada üretecin
  o evredeki gecikme p99'u 5 ms'yi aşıyorsa koşu düzeneğindir ve atılır. İnceleme bulgusu (F1): gecikme artık yalnız
  gönderme yanını görür, onayın damgalandığı alma yanı ölçülmüyor; alma yanı için 100 ms'lik dilimlerde havuz
  gecikmesi M7'nin araç listesine. (3) **Diskin kuralı dosyayı izler:** (hi) (2)'nin (i) işareti veritabanı
  dosyalarının durduğu diskten okunur (şimdi E:); özet iki diski de yazar. (ii) genişletilmez (D3'te 150 ms'lik ekleme
  olmadan veri diski takılması vardı; veri E:'deyken konu kalmıyor). Arama satırında (hk) (2) C: içindir, çünkü indeks
  orada. (4) *İzlenir:* yakalama kabulünün beklemesi üç koşuda arttı (`resume` p99 32 → 70 → 160 ms; veritabanı koşu
  başına ~0,9 M mesaj büyüyor); `tempdb` LocalDB yeniden başlayınca 8 MB'tan başlıyor ve koşuda 22 kez büyüyor: kayıtta
  her başlatmadan sonra ön boyuta getirilir. (5) **`m3-retake` başlar:** üç küme (arama, rev, web bütçeleri) ve kayıt;
  7.9'un iki tatbikatı kendi paketinde (`m3-drills`) ardından gelir.
  (ho) **Kayıtlı yeniden ölçüm alındı (2026-12-03 23:47 – 2026-12-04 04:58 UTC, `m3-retake`; bağımsız denetçi bütün
  sayıları ham dosyalardan yeniden hesapladı, fark çıkmadı): ilk ölçümün kaçırdığı iki satır tuttu.** Koşullar: `main`
  83a50d7, kaydın düzeni, pilot duraklatılmış, dört veritabanı dosyası ikinci diskte. *Arama (madde 4): tuttu.* Kayıt
  dışı ısınma koşusu soğuktu (6.037 sayfa/sn; p99 99,3 ms, 125 istek 100 ms'yi aştı). Ardından aynı tutuşta üç ılık koşu
  (7 sayfa/sn): p99 76,3 / 75,2 / 74,6 ms; 100 ms'yi aşan 41 / 35 / 28 (sınır 133); bütün yanıtlar 200; C:'de ağır
  dakika yok. Görünürlük p99 en kötü 663 ms (sınır 2 sn). Beslemenin onay p99'u 1,4–1,7 ms (veri dosyası C:'deyken
  21,8–24,8). *Rev (madde 3): tuttu; birim için kararım aşağıda.* Bir kayıt dışı, yedi kayıtlı koşu; sekizinin hepsi her
  evreyi geçti (yayılım / sohbet onay p99): sürekli 3,3–3,7 / 3,8–4,6; patlama 3,3–14,4 / 3,9–15,1; dalga 9,1–12,8 /
  11,9–16,7 ms (sınır 30); canlı teslim 11,2–14,8 (sınır 150). Ret 500–556, hepsi patlama evresinde; sıra reddi 0; hata
  0; altı koşuda birer gönderim zaman aşımı (araç dalgalı koşuda bağışlar). İki diskte yavaş saniye yok, `tempdb`
  büyümedi, kabul beklemesi artmayı sürdürmedi (`resume` p99 25–150 ms, düzensiz). 4.2'nin yabancı süreç kuralı evre
  attı: sahibin sanal makineleri sürekli evreyi dört koşuda, Defender'ın ağ denetim süreci (katı kural; dalganın ilk
  beş saniyesinde 1,0–1,2 mantıksal işlemci) dalgayı dört koşuda. Geçerli evreler: sürekli V3, V5, V7; patlama V1–V7;
  dalga V2, V3, V5. *Web (madde 7): tuttu.* İlk yük 248,07 kB; ilk liste satırı 373 ms; yazmaya hazır 1.405 ms (beş
  koşunun biri 1.503; sınır 1.500); diskten geçiş 27,1 ms, bellekten 22,5 ms; 100k'da kare kaybı yok. *Kararlar:* (1)
  **Rev satırında geçerliliğin birimi evredir.** 4.2 "bir evre atılır, tutulan evre tam sayılır" der; 4.3–4.4 evreleri
  tek tek atıp geçerli evrelerin en kötüsünü almıştı; 5.1 her evreyi ayrı denetim sayar. Her evrenin üç geçerli ve
  geçen örneği var; atılan her evre de geçti ("bozulma altında tuttu", 4.2). Mühendisin kayda yazdığı "koşu bütün
  olarak geçerli olmalı" okuması daha katıdır ve kuralın metni değildir: o okumayla yedi kayıtlı koşunun ikisi (V3, V5)
  geçerlidir ve satır belirlenemez; kayıt dışı koşu sekize sayılmasaydı bir kayıtlı koşu daha alınabilirdi, alınmadı.
  Kayıt iki okumayı da yazar; karar evre okumasıdır, denetçinin okuması da budur. (2) Ağ denetim süreci için kural
  eklenmez (yükünün kendi bağlantılarımızdan gelip gelmediği ölçülmedi). *M7 izleme listesine:* yeniden bağlanma
  dalgasında sunucudaki ağ denetiminin işlemci payı (işletim notu). (3) Kayıt bir düzeltme turu alır (denetçinin
  bulguları: karar paragrafı; V5'in patlamasında tepki onayı p99'unun 248 ms'lik bir gen1 duraklamasıyla 180 ms'ye
  çıkması, yargılanmaz ama yazılır; zaman aşımları; kabul satırlarının koşu geneli olduğu; koşulardaki Extended Events
  oturumu; planın ne zaman yazıldığı). (4) *İzlenir:* yazmaya hazır süre sınırın %6 altında, ilk yük 1,93 kB altında;
  yoğun kullanıcıların arama p99'u iki koşuda 100 ms'nin biraz üstünde (103,9 / 103,1; satır karışımın bütününe
  bakar); V5'teki 248 ms'lik gen1 duraklaması (M7 listesindeki uzun gen1 duraklamalarıyla aynı konu). (5) *Sırada:*
  kaydın düzeltme turu ve birleştirme; `m3-drills` (7.9'un iki tatbikatı); M3 kapanış denetimi (§1.3'ün bütün
  maddeleri); pilot haftası 2026-12-10'a kadar sürer. Ölçüm bitince sahibin diskindeki klasör silinir. (6) **(hl) (3)'ün
  açıklaması:** dalganın kendisinin kopardığı bağlantıda uçuşta kalan gönderimin zaman aşımı senaryonun kendi
  ürünüdür, hata sayılmaz (aracın dalgalı koşudaki bağışı; M2'nin kaos kaydıyla aynı yapı). Altı koşudaki birer zaman
  aşımının hepsi böyledir: gönderim dalga anından 50–852 ms sonra hedeflenmiş, bağlantısı 0,7–14,9 ms sonra dalgaca
  koparılmış (olay dosyalarından gösterildi; düzeltme turu). Koparılmamış bir bağlantıdaki zaman aşımı (hl) (3)'e göre
  yargılanır. Kayıt düzeltme turunu aldı ve birleşti.
- **P21. Pilotun adım B'si (2026-12-01, sahibin yanıtlarından sonra).** (a) *Biçim K2 (b)'dir, iki katmanlı.* Taban: 20
  betikli istemci, her biri web uygulamasının yayın derlemesini gerçek bir tarayıcıda (kurulu Edge ve Chrome, başsız) koşturur:
  gerçek `@yanki/core`, gerçek yerel depo, web veri katmanının kendi kayıp denetimi zamanlaması. İnsan hızında ve kesintisiz
  trafik üretirler (mesaj, yanıt, tepki, düzenleme, silme, okundu; arada bağlantı kopması ve sekmenin yeniden açılması). Üst
  katman arayüzü kullananlardır: şimdilik Sonnet ve Haiku ajanları (aynı tarayıcıları küçük bir komut yüzeyinden sürerler,
  kişilikleri ve işleri vardır, tuhaf buldukları her şeyi bildirirler), sahip yeri belirleyince birkaç gerçek kişi. Kayıp
  denetimi hepsi için aynıdır (§1.3 madde 8). (b) *Yer, sahibin kararına kadar geliştirme makinesidir:* tek düğüm, bütün
  roller, yayın derlemesinden süreç olarak (hizmet yok, MSI yok, ProgramData'ya yazma yok), kendi veritabanıyla; kullanıcılar
  uçtan uca düzeneğin oturum açma yoluyla girer. Bu biçim `docs/pilot.md`'deki kurulumu ve dizinle oturum açmayı sınamaz:
  ikisi, K2'nin dediği gibi gerçek pilotla birlikte M4'ün başına adlandırılmış istisna olarak geçer. (c) *Hafta* yedi UTC
  günüdür ve ölçümler bitip düzenek bir denemeden (bir UTC gün dönümünü içeren birkaç saat) geçince başlar. Koşu Claude
  uygulamasından bağımsız süreçlerdir ve kaldığı yerden sürer; makinenin yeniden başlaması koşuyu keser, o günün kapsaması
  eksik kalır ve kayda yazılır. Hafta içinde düğüm yeni bir derlemeye geçebilir (gerçek hayattaki yükseltme): kayıt hangi gün
  hangi derlemenin koştuğunu yazar, kayıp 0 yükseltmenin üzerinden de tutmalıdır. (d) *Satırı düşüren:* bir uyuşmazlık, kapsanmamış
  bir istemci-günü ya da kullanıcının çözmediği kalıcı bir işlem hatası; neden bulunup düzeltilince hafta yeniden başlar.
  (e) *Ajan kullanıcıların bulguları* ürün geri bildirimidir: lider ayıklar, kusur olanlar düzeltme paketine gider; satırı
  yalnız kayıp denetimi kapatır. (f) Kayıt `docs/m3-pilot.md`'dir: gün gün tablo (oturum açan istemci, tamamlanan denetim,
  uyuşmazlık, çözülmemiş işlem hatası, kesinti, derleme) ve bulgular. Düzenek `m3-pilot-b` paketidir.
  (g) *Hangi satır hangi günü kanıtlar (düzeneğin incelemesinden, 2026-12-01):* ürün her oturumu UTC günü başına bir kez ve
  yalnız son denetimden beri değişeni denetler; D gününün satırı bu yüzden çoğunlukla D−1'in trafiğini sınar, D'nin trafiği
  D+1'in gece yarısından sonraki denetimiyle sınanır. Hafta yedi UTC gününün trafiğidir (1.–7. gün) ve **2.–8. günlerin
  satırlarıyla** yargılanır; 1. günün satırı başlangıç çizgisidir; istemciler 8. günün satırı yazılana kadar açık kalır,
  ondan önce durdurulan koşuda 7. gün kanıtsız kalır. (h) Ayrı bir deneme koşusu yoktur: pilot başlatılır, ilk gece yarısı
  (günlük satırın kendiliğinden yazılması, ikinci günün denetimi) geçerse hafta sürer; düzeneğin bir kusuru çıkarsa
  düzeltilir ve hafta yeniden başlar. (i) Pilot yükseltilmiş yetkiyle koşmaz: düzenek, çağıran yükseltilmiş olsa da süreçleri
  kullanıcının olağan yetkisiyle başlatır ve her başlangıçta yetki durumunu kayda yazar. (j) Tabloya "karşılaşılan kalıcı
  hata (çözülenler dahil)" sütunu eklenir: yeniden denemeyle çözülen gönderim hatası günü düşürmez ama görünür kalır; ajan
  kullanıcılar gördükleri her başarısız gönderimi bildirir ve bir insanın yapacağı gibi çözer.

- **P22. M3 kapanış listesi (2026-12-04).** §1.3'ün on maddesi, yeniden ölçümün ardından dokuz bağımsız okuyucuya depodaki
  kanıta karşı denetletildi (yalnız okuma; kanıtı bulunamayan iddia "gösterilmedi" sayıldı). Madde madde durum ve
  kararlarım:
  1. *Sözleşme:* düzenek yerinde (kilit 63 akış ve 4 dosya; özetler yeniden hesaplandı, fark yok; iki koşucu; CI işi
     tanımlı). Açık: bugünkü `main`'de geçtiğinin kaydı (aşağıda D). Karar: `audit_digest_shape` ve `management_bucket`
     de, P12'deki `resume_over_conversation_limit` gibi, yalnız sunucu koşucusunda koşan dondurulmuş akışlardır.
  2. *Özellik testleri:* istemci yakınsaması yerinde. **Eksik:** 100 eşzamanlı aktörün gönderim, düzenleme, silme ve
     tepkiyi birlikte yaptığı, `seq` ve `rev`'in boşluksuz ve monoton kaldığını sınayan test yok (yalnız gönderimde 100
     aktör, yalnız tepkide 24 aktör var). `m3-close-tests`.
  3. *Sıcak yol:* `rev` kümesi tuttu ((ho)). Temel küme bugünkü yapıda yeniden alınmadı. Karar: `rev` kümesinin geçerli
     sürekli evreleri (V3, V5, V7: temel yükün kendisi, üstüne saniyede 20 tepki ve 5 düzenleme, iki katı veride; onay
     p99 en çok 3,97 ms, canlı teslim en çok 4,92 ms) temel küme için de geçerlidir: sınır mutlaktır ve daha ağır yükte
     tutan sınır tutmuştur. Ayrı temel küme alınmaz; kayda bir cümle girer.
  4. *Arama:* 500M satırı, onda birlik dilim ve görünürlük tuttu. Açık: yeniden kurma tatbikatı (yer değiştirme sorgu
     trafiğinin içinde; biçim 4'te süre ve hız), `m3-drills` koşuyor. Düğüm öldürme tatbikatında 7.9'un kaydı geçerli
     kalır: o yapıdan beri arama düğümleri arasındaki yönlendirme ve devretme koduna dokunulmadı (değişenler sorgu
     yürüyüşü, indeks alanları, yakalama kabulü, SQL erişim yolları).
  5. *Yetki:* dokuz yolun sekizi testli. **Eksik:** bahsetme yolu (üye olmayan birinden bahsedilince sayaç, satır ve
     teslim olmadığı; sonradan eklenen üyenin görünürlük sınırının altındaki bahsetmeleri saymadığı). `m3-close-tests`.
  6. *Web:* akışlar, iki dil ve iki tema yerinde. (a) Bugünkü koda karşı 37 akış geçti (liderin `main` doğrulaması,
     2026-12-03 23:36 UTC; o zamandan beri istemci ve sunucu kodu değişmedi). (b) Gerçek dizinle oturum açma
     (Negotiate, OIDC, LDAP) uçtan uca koşulmadı: laboratuvar penceresi sahibindir. P21 (b)'nin adlı istisnası madde 6
     ve madde 9'un "panelden gerçek dizine eşitleme" satırı için de geçerlidir: M4'ün başında. (c) Akış listesini
     `m3-quality` birleşirken onayladım, dalga 2'den önce değil; sıra böyle kabul.
  7. *Bütçeler:* tuttu. "Sınırı aşan ölçüm satırı" §6'nın istatistiğidir (beş koşunun ortancası); yazmaya hazır sürede
     1.503 ms'lik tek koşu izlenir.
  8. *Pilot:* sürüyor. 2026-12-03 satırı temiz; 2026-12-04 satırı, yeniden ölçümün duraklatması denetim penceresini
     kapsadığı halde, sürdürüldükten sonra 30 / 30 kapsandı (geçici okuma). Kalan satırlar 2026-12-10'a kadar. Gerçek
     kişilerle pilot, kurulum ve dizinle oturum M4'ün adlı istisnasıdır (P21).
  9. *Admin:* on beş iddianın on üçü yerinde; kalan ikisi 6 (a) ve 6 (b).
  10. *Kayıt:* eksikler: 8.3'e `/changes` yükü satırı; tatbikatlar; pilot satırları. (hn) ve (ho)'da geçen tanı sayıları
     (kanıt koşuları, veri dosyası C:'deyken beslemenin onayı) kayıt sayısı değildir; paketlerin tanı koşularındandır
     ve öyle okunur.
  *Açık işler:* (A) `m3-drills`. (B) `m3-close-tests`: madde 2 ve 5'in iki testi; test bir kusur bulursa önce o
  söylenir. (C) Kayda üç küçük ek (8.3'ün `/changes` satırı, 8.5'e madde 3'ün temel küme cümlesi, `docs/m3-pilot.md`'nin
  eskimiş durum satırı), tatbikatlar birleşince. (D) Kapanış doğrulaması: kapanışın ucunda bütün sunucu testleri,
  istemci zinciri ve akışlar bir kez koşulur; baş, sayılar ve tarih buraya yazılır. (E) Pilotun kalan satırları.
  (F) **CI:** `origin/main` 2026-11-26'dan beri gönderilmedi. "CI reddeder" ve "CI'da kapı" diyen satırların (madde 1,
  6, 7) işleri tanımlı, ama bugünkü `main` üzerinde koşmadılar; kanıt yerel koşulardır. Gönderim sahibin kararlarını
  bekliyor (üç bağımlılığın lisansı, pilot yeri). **Sahibin kararı (2026-12-04):** M3 yerel doğrulamayla kapanır; kod o
  kararlardan sonra gönderilir, CI'ın o zaman bulduğu şey o zaman düzeltilir. Gönderimden sonraki ilk CI koşusunun
  sonucu buraya yazılır.
  **Sahibin kararı (2026-12-05):** kaynak kod şimdi gönderilir (`docs/m4-plan.md` K1): CI bugünkü kod üzerinde koşsun
  ve M4'ün masaüstü işleri doğrulanmış bir tabana eklensin. Sürüm etiketi ve paket dağıtımı lisans kararını beklemeye
  devam eder; gönderimden önce gönderilecek aralık (commit iletileri dahil) açık depo kurallarına karşı taranır.
  *`m3-close-tests` birleşti (2026-12-04): madde 2 ve 5'in eksik testleri yazıldı, ikisi de geçiyor, ürün kusuru
  çıkmadı.* (a) Karışım: üç düğümde 100 aktör tek kapının ardında gönderim, kendi mesajını düzenleme, silme, tepki
  ekleme ve kaldırmayı ve reddedilmesi gereken üç isteği birlikte yapar; onaylanan `seq`'ler tam 300 ardışık sayı,
  `rev`'ler tam 600 ardışık sayıdır, konuşma o uçlarda biter, reddedilen istek sayı almaz, dört tür aynı anda
  uçuştadır (ölçülür), her mesajın son durumu (rev, gövde, tepkiler) beklenendir; her düğümün izleyicisi eklenenleri
  `seq` sırasıyla, değişiklikleri küme olarak görür (değişiklik sıralayıcıdan geçmez). (b) Bahsetme: üye olmayan
  kişiye sayaç, `/sync` satırı ve teslim yok; çıkarılan üye çıkarıldıktan sonra hiçbir şey almaz; geçmişsiz eklenen
  üyenin sayacı 0, işareti kapalı; tam sınırdaki mesaj sayılır. **Kararım (inceleme F1):** `/sync`, üyenin
  `visibleFromSeq`'inin altındaki `lastEveryoneSeq`'i vermez (okuyucunun izdüşümünde `NULL`; yeni okuma yok, erişim yolu
  aynı; protokolün T4 bölümüne bir cümle). Dondurulmuş akışlar ve OpenAPI değişmedi; istemci eksik değeri "yok" sayar.
  Borç: istemcinin referans sunucusu aynı kuralı izlemeli (kayıt ekleriyle birlikte, (C)). *M7 izleme listesine:* yük
  altında, 300 gönderim ve 100 silmenin bir anda geldiği kurulumda bir düğümün izleyicisi bazı canlı `MessageChanged`
  olaylarını almadı (bir sınama biçiminin ~70 koşusunun 3'ünde; ağ bağlantısının kopup kopmadığı gösterilmedi).
  Tasarımda `rev` için sunucu yanında yakalama yoktur, istemci `/changes` ister; karışım testinin izleyicileri de artık
  öyle tamamlar ve kaç `rev`'in hangi yoldan geldiğini yazar (gerçek koşularda hepsi canlı geldi).
  *Kapanış doğrulaması (D), `main` 32afef4, 2026-12-04 10:54–11:04 UTC, yerel (liderin betiği, yük bayrağı altında):*
  istemci zinciri (biçim, üretim, tip, lint, testler) geçti; boyutlar çekirdek 34,82 / 35 kB, ilk yük 248,07 / 250 kB;
  gerçek düğüme karşı 37 akışın 37'si geçti; sunucu derlemesi 0 uyarı; bütün çözümün testleri: sözleşme 133 geçti (10
  atlandı: istemci koşucusunun akışları), bütünleştirme 660 (9 atlandı), arama 88, birim 667, yük araçları 60, başarısız
  0. Madde 1'in "bugünkü `main`'de geçer", madde 6 ve 9'un "akışlar bugün geçer" satırlarının yerel kanıtı budur; CI
  koşusu (F) ayrıca durur. Pilot aynı başın yapısına yükseltildi.
  *`m3-drills` birleşti (2026-12-04; kayıt 8.6): madde 4'ün yeniden kurma satırı kapandı.* (a) **Sorgular altında
  yeniden kurma, yer değiştirme sorgu penceresinin içinde:** `m3pair`'de madde 3'ün yükü ve saniyede 20 sorgu sürerken
  `yanki search rebuild`; 320.749 isteğin hepsi 200, başarısız 0; yer değiştirme dakikasında p99 48,6 ms (en çok 79,6);
  yeni kuşak 112,3 M belgeyle 193,7 dakikada hazır (tarama 9.768 belge/sn, biçim 4, yük altında, 8 işlemcide), 111 sn
  sonra devraldı (olay 3609); sonrasında iki arama süreci de sorgu aldı, devretme olmadı. 500M için hesap bu hızla
  ~14,2 saattir (ölçüm değil). (b) **Silinen metin temizliği, 500M:** ürünün kendi geçişi (belgelenmiş ayarla öne
  çekildi; komutu yok) 323 sn sürdü, ~6 GB dilim yeniden yazıldı; geçiş sırasında 7.159 sorgunun hepsi 200, p99 96,1 ms
  (süreç on dakika önce soğuk açılmıştı); besleme gecikmesi durum satırlarında en çok 15 ms. Bu en iyi durumdur:
  silmeler en yeni üç dilimde toplanmıştı. *Kararlar:* (1) **(ac) yerinde kalır, varsayılan hız sınırı konmaz**, ama
  işletim notu girer: tatbikatta sınırsız tarama api düğümüyle aynı sekiz işlemciyi paylaştı ve 100 ms'yi aşan bütün
  gönderim onayları (895 yayılım + 2.324 sohbet, en uzun 0,9 sn) kurma penceresine düştü; koşunun p99'u 16,2 / 19,2 ms
  ile sınırın altında kaldı. Not: yeniden kurma api rolüyle işlemci paylaşıyorsa `RebuildRowsPerSecond` verilir ya da
  kurma api rolünün paylaşmadığı bir arama düğümünde yapılır. (2) **(bo) açık kalır ve M7 listesine gider:** silmelerin
  geçmişe yayıldığı haftalık geçişin 500M'deki süresi (tahmin 45–60 dk, üst sınır bütün indeks) ve o sırada beslemenin
  en yavaş uygulaması ölçülmedi; yanında iki eksik: uygulanan parti süresinin ölçüsü ve geçişi başlatan bir işletmen
  komutu. Madde 4'ün metninde bu yoktur; M3'ü tutmaz. (3) Düzenek notu: LocalDB boşta kalan örneği birkaç dakikada
  durdurur ve yeniden başlayan süreç iş nesnesinin dışında kalır; SQL'i sınırladıktan sonra bekleyen sürücü sınırı
  yitirir (M7'nin ölçüm araçları listesine). (4) **§1.3'te açık kalan tek madde 8'dir (pilot haftası, 2026-12-10).**
  Ölçüm düzenekleri ve sahibin diskindeki dosyalar M3 kapanırken silinir.
  *Kapanış ekleri birleşti ve son baş doğrulandı (`main` 6dae480, 2026-12-04 12:44–12:50 UTC, yerel):* kayda `rev`
  koşularının `/changes` yükü (8.3) ve madde 3'ün temel küme cümlesi (8.5) girdi; `docs/operations.md`'ye yeniden
  kurmanın api rolüyle işlemci paylaşması notu; `docs/m3-pilot.md`'nin durum satırı; istemcinin referans sunucusu
  `lastEveryoneSeq` kuralını izliyor (bir testle). Doğrulama: istemci zinciri geçti, 37 akışın 37'si geçti, sunucu
  derlemesi 0 uyarı, arama 88 / birim 667 / yük araçları 60 (bütün çözümün testleri 32afef4'te koşmuştu; o baştan beri
  sunucu kodu değişmedi). (C) ve (D) kapandı. **Kalan: (E) pilotun günlük satırları (son satır 2026-12-10) ve (F)
  gönderimden sonraki ilk CI koşusu.**
  *(F) kapandı (2026-12-08).* `main` sahibin sözüyle ("gönder") 2026-12-08'de gönderildi; o günden beri doğrulanan her
  baş gönderiliyor. İlk koşular kırmızıydı ve buldukları aynı gün düzeltildi (ayrıntı `docs/m4-plan.md`, "Gönderimden
  sonraki ilk CI koşuları" ve sonraki kayıtlar): masaüstü kapsam adımı büyük gönderimde yanlış "dokunmuyor" dedi;
  üçüncü taraf bildirim dosyası bir parmak izi gerideydi (yerel doğrulama betiği o denetimi koşmuyordu, artık koşuyor);
  bir akışın konum belirleyicisi koşucuda iki öğeye uyuyordu; koşucunun iki yavaş işlemcisinde zamana duyarlı sunucu
  ve web testleri düştü. Bunların çoğu testin kusuruydu; biri gerçek ürün kusuruydu (çalışan sekme, eski şemalı bir
  sekmenin gecikmiş isteğine uygulamayı bırakıyordu; düzeltildi). Sonuç: `81dd42b` ve `4604a82f` başlarında CI'ın
  dört işi de yeşil (sunucu: derleme ve bütün .NET testleri; kurulum betikleri; gerçek düğüme karşı akışlar; istemci
  zinciri). Madde 1, 6 ve 7'nin "CI reddeder" ve "CI'da kapı" satırları artık bugünkü `main` üzerinde koşmuş işlere
  dayanır. Masaüstü işleri M4'ündür ve orada izlenir. **Kalan yalnız (E): pilotun günlük satırları.**
  *(E) kapandı (2026-12-10).* Pilot haftası temiz kapandı (`docs/m3-pilot.md` §4): gün 2–8'in yedi satırı temiz (her gün
  30 / 30 oturum, 30 tamamlanan denetim, uyuşmazlık 0, çözülmemiş işlem hatası 0), yedi UTC gününün trafiği (2026-12-02 –
  2026-12-08), on iki derleme yükseltmesinin üzerinden (sonuncusu M4'ün derlemesine). Pilot planlanan andan bir gün önce, 2026-12-09 01:59Z'de makinenin
  yeniden başlamasıyla durdu ve geri gelmedi (kapısı Windows'un o açılışta ayırdığı aralıktaydı); gün 8'in denetimleri ondan
  önce tamamlanmıştı (ham yanıta göre 2026-12-09 00:00:13–00:58:19Z), satır koşu bittikten sonra `report` ile okundu. Pilot
  kaydının kuralı harfiyle okunursa "satır yazılmadan duran pilot" gün 7'yi kanıtsız bırakır; lider kuralı amacıyla okudu
  (denetimler tamamlanmıştı) ve kural bugünkü tarihle düzeltildi. Hükmü bağımsız bir okuyucu kanıta karşı okudu: tablo
  kanıtla aynıdır; trafiği her gün yazan 20 betikli istemcidir, on koltuğu ajanlar yalnız ilk iki gün sürdü (sonraki beş gün
  koltuklar açıktı ve denetlendi ama yazmadı); hafta sekiz mantıksal işlemciyle sınırlı koştu. **§1.3'ün bütün maddeleri kapandı: M3 2026-12-10'da
  kapanmıştır.** Kapanışın adlı istisnaları: sahibin 2026-12-04 kararıyla kapanış yerel doğrulamaya dayanır (CI 2026-12-08'den
  beri de koşuyor, (F)); gerçek dizinle oturum açma ve eşitleme laboratuvarda M4'ün K2a penceresinde gösterildi
  (`docs/m4-measurements.md` bölüm 9); gerçek kişilerle pilot sahibin yer kararını bekler. Ölçüm düzeneğinin temizliği (K9):
  arama kümesinin veritabanı dosyaları, iki 500 milyonluk dizin, uç biçimli çiftin kümesi, onların LocalDB örnekleri, ölçüm
  çalışma ağaçları ve pilotun klasörü silinir; tutulan çift (`m3pair`) ve yedeği M4 kapanana kadar kalır.

## 4. İş paketleri

Ortak kurallar M2'ninkilerdir (`docs/m2-plan.md` §4): her paket `../YANKI-wt/<id>` worktree'sinde, `wp/<id>` dalında çalışır, kendi
derleme ve testini koşar; dalga 0'ın dondurduğu dosyalar (proto, `docs/protocol.md`, fixture dosyaları, Core arayüzleri ve DTO'ları,
istemci çekirdeğinin tip ve imzaları, HTTP imzaları, OpenAPI, paket sürümleri, csproj'lar ve `Yanki.slnx`, `pnpm-lock.yaml`) sonraki
paketlerde değişmez; ihtiyaç doğarsa paket durur ve lidere yazar. Fixture dosyalarını yalnız lider değiştirir. Göç ve model anlık
görüntüsü yalnız `m3-schema`'nındır. `Modules.cs`, `YankiHostFactory.cs` ve `.github/workflows/ci.yml`'e dalga 0'dan sonra yalnız
lider dokunur. Web'de ortak dosyalar toplayıcıdır: her özellik kendi yollarını, gezinme şeridi girdisini, ileti anahtarlarını ve
kancalarını kendi klasöründe yazar (`features/<x>/routes.ts`, `features/<x>/i18n.{tr,en}.ts`, `hooks/src/<x>`); yönlendirici, kabuk
ve kataloglar bunları yalnız toplar. Sıcak yola dokunan paket önce/sonra ölçümünü raporuna koyar (§6: tanıdır, satır kapatmaz). Her
paket: yazım → bir bağımsız inceleme (§5) → bir düzeltme. Test yalnız bir gerilemenin başka türlü fark edilmeyeceği yerde yazılır.
Loglar M2'nin kurallarına uyar (gövde, belirteç, kişisel veri, kullanıcı–konuşma çifti yok). Kullanıcıya görünen her metin
`i18n`'den geçer.

### Dalga 0: sözleşmeler, şema, iskelet

**`m3-contracts-protocol`** (ilk)
- **Amaç**: M3'ün tel sözleşmesini tek elden yazmak ve çalıştırılmış akışlarla kanıtlamak.
- **Yapar**: T1–T8'in çerçeveleri ve `docs/protocol.md` bölümleri (her istek için denetim sırası, hatalar, sınırlar ve
  `Welcome.limits`; thread ve özetin birleştirme kuralı, okundu kuralları, düzenleme ve reaksiyon ack'inin anlamı, "benim tepkim",
  mention belirteci ve sayaç kuralı, gövde biçimi, kanal ve takım ipuçları, bilinmeyen çerçeve ve M3'ün duyurulması, işlem kuyruğu
  kuralları); aramanın tel biçimi (T10); `mesh.proto` (yeni olay türleri, arama hizmeti, `mesh_version`), `buf.yaml`; M3 akışları ve
  M2'nin eksik akışları (taslak; lider onaylar); iki koşucunun tohum ve adım sözlüğü; başvuru sunucusunun bu akışları çalıştıracak
  kadarı.
- **Dosyalar**: `api/proto/**`, `docs/protocol.md`, `api/fixtures/chat/**` (yalnız yeni dosya), `clients/packages/protocol/**`,
  `clients/packages/test-utils/src/{flow,flow-runner,flow-match,reference-server}.ts`, `server/tests/Yanki.ContractTests/Flows/**`.
- **Bağımlılık**: K4, K5, K6, K8, K12 (kabul edildi). **Doğrulama**: `buf lint` ve `buf breaking`; `pnpm gen` farksız; her akış başvuru sunucusunda geçer.

**`m3-schema`** (paralel)
- **Amaç**: M3'ün tek göçü. **Yapar**: T3, T4, T6, T9, T11, T12'nin sütun ve tabloları: reaksiyon özeti ve mention listesi
  (`messages`'ta, sınırlı boyutlu), herkese seslenmenin `seq`'i ve üye sayısı (`conversations`'ta), kanal görünürlüğü, değişiklik
  tablosu, arama düğümü durumu, gereken denetim eylemleri; hepsi T16'ya uygun. EF yapılandırması; `docs/data-model.md` (yazılı göç
  kuralları dahil); göç testleri (M2 verisi üzerinde ileri, geri, ileri; yeni sütunların boş bırakılabilirliği).
- **Dosyalar**: `server/src/Yanki.Data/Migrations/**`, `server/src/Yanki.Data/Configurations/**`, `server/src/Yanki.Core/Domain/**`,
  `server/src/Yanki.Data/MigrateOnStartupHostedService.cs`, `docs/data-model.md`, `server/tests/Yanki.IntegrationTests/Data/*Migration*`.

**`m3-contracts-seams`** (protokol incelemesinden sonra)
- **Amaç**: kod içindeki dikişleri dondurmak; dalga 1 paketleri yalnız kendi klasörüne yazarak derlensin.
- **Yapar**: Core arayüzleri, DTO kayıtları ve olaylar (mesaj durumu, takım, dizin, arama, işletim); `Authz` eylemleri; seçenek
  anahtarları ve ölçü adları; HTTP imzaları (gövdeler 501 döner), yeni uçların adlandırılmış hız sınırı politikaları, OpenAPI ve
  üretilen TS; istemci çekirdeğinin M3 tipleri ve imzaları, saplama olarak (`ChatClient` yöntemleri, saklanan mesaj ve konuşmanın v2
  alanları, depolama arayüzü v2, yeni API modüllerinin imzaları); modül iskeletleri ve kayıt kancaları; paket sürümleri (Lucene.NET,
  `m3-search-spike`'ın ilk adımının sonucuyla), csproj ve `Yanki.slnx` girdileri; `ChatMessageDto` ile proto arasında eşlik testi;
  CI adımları (paket boyutu kapısı, dondurma denetimi).
- **Dosyalar**: Core arayüz ve DTO dosyaları, `server/src/Yanki.Server/Endpoints/**` (yalnız imzalar), `api/openapi/**`,
  `clients/packages/core/src/**` (yalnız tip ve imza saplamaları), `clients/packages/core/src/api/gen/**`,
  `server/Directory.Packages.props`, csproj'lar, `.github/workflows/ci.yml`.

**`m3-search-spike`** (paralel; iki adım)
- **Amaç**: aramanın en büyük bilinmeyenini önce ölçmek: Lucene.NET .NET 10'da kullanılabilir mi ve hedefi tutar mı?
- **İlk adım (kimse beklemez; birkaç saat)**: paketin durumu (4.8.0 ön sürüm hattı ve bağımlılıkları; `CLAUDE.md`'deki "en son
  kararlı sürüm" komutu bu paket için 3.0.3 döndürür ve kullanılmaz; hedef çatılar, uyarısız derleme, lisans). 2026-11-30'da NuGet
  dizininde görülen: `Lucene.Net` ve yan paketleri 4.8.0-beta00018 (hedefler net8.0 ve netstandard2.x; net10.0 hedefi yok),
  `Lucene.Net.Analysis.Common`'ın 4.9.0 diye görünen sürümü ise bağımlılıksız, ayrı bir girdidir: bütün paketler aynı ön sürüme
  sabitlenir, o girdi alınmaz. Ayrıca gerçekçi sözcük
  dağılımlı metin üreteci (isteğe bağlı kip ya da ayrı üreteç: `Yanki.Seed`'in varsayılan çıktısı M2 açıkken bayt bayt aynı kalır);
  onlarca milyon belgede şu sorunun yanıtı: yeniden eskiye ilk 50 sonuç, yaklaşık bin konuşmalık ve konuşma başına `seq` sınırlı
  bir yetki süzgeciyle, yaygın bir sözcük için hangi indeks düzeni ve sorgu biçimiyle erken durabiliyor? Ürünün üreteceği iki
  ekleme sırası da ölçülür (canlı besleme zaman sırasıyla, yeniden kurma tarama sırasıyla). Yetki süzgecinin biçimi en çok üyelikli
  kullanıcıda bir madde sayısı sınırına takılmamalıdır. `m3-contracts-seams` yalnız bu adımı bekler.
- **İkinci adım (makine penceresi ister; hiçbir paket beklemez)**: 500M belge. İndeks tarafı için bütçe p99 ≤ 60 ms'dir (yetki
  okumasına, düğümler arası atlamaya ve HTTP'ye pay kalır). Ölçülenler: indeks boyutu (K9'un alan seçenekleri başına), kurma hızı,
  sorgu p99'u (yaygın, seyrek ve hatalı yazılmış terim; hatalı yazımda ikinci sorgu dahil), bir kez de soğuk başlangıçtan sonra.
  Üreteç indekse koyduğu kullanıcıları, konuşmaları ve üyelikleri (görünürlük sınırlarıyla) aynı kimliklerle SQL'e de yazar ve
  ürünün indeks biçimini geçerli bir imleçle üretir: `m3-measure` aynı indeksi ürünün yoluyla ölçebilsin. Sorgu biçimi, sıralama ve
  süzgeç için öneri verir; tutmayan seçeneği sayısıyla yazar.
- **Dosyalar**: `server/tools/Yanki.SearchBench/**` (yeni), `server/tools/Yanki.Seed/**` (yalnız yeni kip ve sözcük listesi),
  `docs/m3-measurements.md` (arama ön çalışması).

**`m3-web-foundation`**, **`m3-web-hosting`**, **`m3-ui-kit`** (sözleşmeleri beklemez)
- `m3-web-foundation`: `clients/apps/web` iskeleti (Vite, React 19 ve Compiler, TanStack Router, tembel `/admin`), web `Platform`'u,
  oturum açma ekranları (sessiz Negotiate, OIDC düğmeleri, LDAP formu), kabuk, bağlantı durumu, tembel parça yüklenemezse yeniden
  yükleme önerisi; paket boyutu ölçümü; geliştirme döngüsü (T13). Dalga 0'daki bütün web bağımlılık değişikliklerinin tek sahibidir:
  `apps/web/package.json`, `vite.config.ts` (Tailwind eklentisi dahil), `pnpm-lock.yaml`, ortak ESLint ön ayarı (React, a11y,
  Compiler, paket sınırları) ve boş `tokens`, `i18n`, `hooks` paket iskeletleri.
  Dosyalar: `clients/apps/web/{package.json,vite.config.ts,index.html,tsconfig*.json,src/main.tsx,src/router/**,src/platform/**,src/features/auth/**,src/shell/**}`,
  `clients/packages/config/**`, `clients/package.json` ve çalışma alanı, yeni paketlerin iskelet dosyaları.
- `m3-web-hosting`: `yanki.exe` web derlemesini sunar (T13): statik dosyalar, önbellek kuralları, SPA geri dönüşü (`/api`, `/ws`,
  sağlık yolları hariç), `PublicUrl`'e yönlendirme, güvenlik başlıkları, derleme çıktısının yolu (`m3-web-foundation` ile ortak),
  yayın ve MSI düzeni; başlık ve geri dönüş testleri.
  Dosyalar: `server/src/Yanki.Server/Hosting/{WebAppHosting,SecurityHeaders}.cs` (yeni), `YankiHostFactory.cs` (tek kayıt satırı),
  `Yanki.Server.csproj`, `deploy/windows/**`.
- `m3-ui-kit` (`m3-web-foundation`'ın ilk commit'inden sonra): `tokens` (açık ve koyu tema, CSS değişkenleri), `i18n` (T13), temel
  bileşenler, odak ve canlı bölge yardımcıları. Dosyalar: `clients/packages/{tokens,i18n}/**`, `clients/apps/web/src/{ui,styles}/**`.

### Dalga 1: sunucu, çekirdek, ilk kullanılabilir web

Dalga 1'in web paketleri önce M2'nin sözleşmesiyle çalışan sohbeti verir (oturum aç, listele, yaz, oku, sil, okundu, yazıyor,
çevrimiçi; adlar kullanıcı dizininden): sahibe gösterilecek ilk sürüm budur (K3). M3 özelliklerinin ekranları dalga 2'dedir.

| Paket | Amaç | Dosyalar | Bağımlılık |
|---|---|---|---|
| `m3-message-data` | Gönderimde `parentId`, mention ve arşiv; düzenleme; reaksiyon ve özeti; moderatör silmesi; yeni mesaj durumunu taşıyan okumalar; thread sayfası; `/sync`'in bütün yeni alanları (takım alanları dahil); okundu sıfırlaması; değişiklik tablosuna yazım; kayıp denetimi özeti. Gönderim, geçmiş ve `/sync` için önce/sonra ölçümü (özeti dolu mesajlar ve yanıtı bol bir kanal dahil) | `server/src/Yanki.Data/Chat/**` (`SqlConversationWriter.cs` hariç) | `m3-schema`, dikişler; `m2-stab`'ın üçüncü adımı `main`'de |
| `m3-chat` | İş kuralları: düzenleme, reaksiyon, thread ve mention doğrulaması, bütçeler; `Authz` kural tablosu (T5); denetim kaydı; sohbet uçlarının gövdeleri (thread sayfası, reaksiyon ayrıntısı, kayıp denetimi) | `server/src/Yanki.Core/Chat/**`, `server/src/Yanki.Identity/Authorization/**`, `server/src/Yanki.Server/Endpoints/Chat/**` | dikişler |
| `m3-teams` | Takım ve kanal kullanım durumları, SQL'i (kilit sırası T5), uç gövdeleri, ipuçları, üyenin sessize alma ve bildirim düzeyi (T6) | `server/src/Yanki.Core/Teams/**`, `server/src/Yanki.Data/Teams/**`, `server/src/Yanki.Data/Chat/SqlConversationWriter.cs`, `server/src/Yanki.Server/Endpoints/Teams/**` | `m3-schema`, dikişler, `m3-chat`'in kural tablosu |
| `m3-users` | Kullanıcı dizini uçları ve SQL'i (T7) | `server/src/Yanki.{Core,Data}/Users/**`, `server/src/Yanki.Server/Endpoints/Users/**` | dikişler |
| `m3-hub` | Yeni isteklerin işlenmesi (denetim sırası, boyut, bütçe, ack), yeni olay türlerinin teslimi, ipuçları, etiket eşlemeleri, çerçeve eşlemesi; fan-out için önce/sonra ölçümü | `server/src/Yanki.Realtime/Hub/**`, `server/src/Yanki.Realtime/Contracts/ChatFrames.cs`, `server/src/Yanki.Realtime/Cluster/{MeshLink,MeshMetrics}.cs`, `server/src/Yanki.Realtime/Diagnostics/DeliveryMetrics.cs` (P19) | dikişler; `m2-stab`'ın üçüncü adımı `main`'de |
| `m3-search-index` | İndeks, çözümleyici zinciri, sorgu ayrıştırıcı, yetki süzgeci (T10); Türkçe ilgi derlemiyle birim testleri | `server/src/Yanki.Search/**` (Feed, Hosting, Rebuild hariç), `server/tests/Yanki.Search.Tests/**` | `m3-search-spike`'ın ilk adımı |
| `m3-search-node` | SQL besleme okuyucuları ve onarım yolu, indeksleyici hizmeti, durum satırı, değişiklik tablosunun süpürülmesi, yeniden kurma ve yer değiştirme (eski dizin silinir), `yanki search rebuild` ve `status`, hazır olma ve `doctor` denetimleri (saklama süresi, dizin erişimi) (T9) | `server/src/Yanki.Data/Search/**`, `server/src/Yanki.Search/{Feed,Hosting,Rebuild}/**`, `server/src/Yanki.Server/Cli/SearchCommand.cs` | `m3-search-index`'in arayüzü, `m3-schema` |
| `m3-search-query` | Düğümler arası arama hizmeti, arama düğümünün dinleyicisi ve `cluster_nodes` kaydı (yayın akışına katılmadan), keşif, hazır olmayan düğümü atlama, yedeğe geçiş, yetki okuması, HTTP uç gövdesi (T10) | `server/src/Yanki.Realtime/Cluster/{MeshHandshake,ClusterRegistration,MeshListener,MeshHostedService}.cs` ve yeni arama hizmeti dosyaları, `server/src/Yanki.Server/Hosting/{HostingPlan,ValidateClusterHosting}.cs`, `server/src/Yanki.Server/Endpoints/Search/**`, `server/src/Yanki.Data/SearchScopes/**` (P19) | `m3-search-index`'in tipleri |
| `m3-ops` | `metrics_1m` yazıcısı ve seçilmiş seriler (sıcak HTTP yolları için ayrı seriler, P20 (ay)), istemci hata alımı, saklama süpürücüsü, çıkış kodu (T11); dinleyici için önce/sonra ölçümü | `server/src/Yanki.Server/Diagnostics/Metrics/**`, `server/src/Yanki.Data/Operations/**`, `server/src/Yanki.Server/Endpoints/Ops/**` | dikişler |
| `m3-admin-api` | Admin okuma uçları (düğümler, metrikler, hatalar, denetim, işler, indeks durumu, kayıp denetimi sonucu) ve moderasyon uçları (K10, K11 (a)); yetki testi listesi | `server/src/Yanki.Server/Endpoints/Admin/**`, `docs/admin-api.md` | `m3-ops`, `m3-teams`, arama durumunun sözleşmesi |
| `m3-client-model` | Depolama sözleşmesi v2 ve yükseltme kuralı (T14), saklanan mesaj ve konuşma alanları, IndexedDB şeması v2 (eski sürümdeki açık sekme yükseltmeyi kilitlemez), uygunluk testleri; yeni HTTP modülleri | `clients/packages/core/src/{storage,api}/**`, `clients/packages/storage-idb/**` | dikişler |
| `m3-client-fakes` | Başvuru ve sahte sunucunun M3 davranışının tamamı; yeni olaylar üzerinde kaos; akışlar | `clients/packages/test-utils/**` | `m3-contracts-protocol` |
| `m3-client-engine` | Motor, işlem kuyruğu, store görünümleri (sayaçlar, thread sorguları, takım ve kanal ağacı), `ChatClient` yöntemleri, kayıp denetiminin istemci yanı; yakınsama özellik testi yeni olaylarla | `clients/packages/core/src/{sync,outbox,store}/**`, `clients/packages/core/src/{index,events}.ts`, `clients/packages/core/test/**` | `m3-client-model`, `m3-client-fakes` |
| `m3-web-data` | `hooks` paketi, Zustand dilimleri, zaman çizelgesi penceresi, tek etkin sekme koruması, dizin önbelleği, hata bildirici, oturum sonunda yerel veri kuralı (T13) | `clients/packages/hooks/**`, `clients/apps/web/src/data/**` | `m3-web-foundation`, `m3-users` ve çekirdeğin dizin modülü |
| `m3-web-chat` | Zaman çizelgesi (Spike C ayarlarıyla) ve yazma alanı, önce M2 özellikleri; taslaklar; mesaj biçiminin çizimi (T13); bir `seq`'e atlama; web ölçüm betiği (§6) ve yukarı kaydırmadaki zıplamanın ölçülüp giderilmesi | `clients/apps/web/src/features/{timeline,composer}/**`, `clients/tools/web-perf/**` | `m3-web-data`, `m3-ui-kit`, `m3-users` |
| `m3-web-nav` | Konuşma listesi ve gezinme, kişi seçici, yeni DM ve grup, sessize alma ve bildirim düzeyi, sekme bildirimi ve başlık sayacı, ayarlar (dil, tema, bildirim) | `clients/apps/web/src/features/{sidebar,people,settings}/**` | `m3-web-data`, `m3-ui-kit`, `m3-users` |

### Dalga 2: özellik ekranları, bütünleştirme, ölçüm

| Paket | Amaç | Dosyalar | Bağımlılık |
|---|---|---|---|
| `m3-web-features` | Thread paneli, reaksiyonlar, düzenleme ve silme, mention, Etkinlik görünümü | `clients/apps/web/src/features/{timeline,composer,threads,reactions,activity}/**` | `m3-client-engine`, `m3-web-chat` |
| `m3-web-teams-search-admin` | Takım ve kanal ekranları (kenar çubuğunun takım bölümü dahil), arama arayüzü (mesaja atlamayı `m3-web-chat`'in sağladığı yoldan yapar), admin paneli | `clients/apps/web/src/features/{teams,search}/**`, `clients/apps/web/src/admin/**` | `m3-teams`, `m3-search-query`, `m3-admin-api` |
| `m3-integration` | M3 akışları SQL'li host'ta; dikiş testleri; akışların son hâli ve v1 dondurma düzeneği (T15); belge düzeltmeleri (`realtime.md`, `client-core.md`, `operations.md`, plan-v1'in değişen cümleleri, `CLAUDE.md`'deki sürüm komutunun ön sürüm notu) | `server/tests/**`, `api/fixtures/v1.lock.json`, belgeler | dalga 1'in tamamı |
| `m3-quality` | Playwright uçtan uca akışlar (iki tarayıcı bağlamı, gerçek düğüm, üretim CSP'si): oturum, DM ve kanal, kes ve yeniden bağlan (kayıp ve çift yok), ikinci sekme ve bekleyen gönderim sırasında devralma, eski sekme açıkken depolama yükseltmesi, oturumu kapatma ve iptal, thread, reaksiyon, arama, yalnız klavyeyle bir akış. Gerçek tarayıcıda Negotiate, OIDC ve LDAP denemesi (laboratuvar penceresinde, `m3-web-hosting` birleştikten sonra) | `clients/apps/web/e2e/**` | dalga 2'nin web paketleri |
| `m3-measure` | Arama çıkış ölçümü (500M, gecikme, yeniden kurma, düğüm öldürme); `rev` trafiği senaryosu ve sıcak yolun kayıtlı kümesi; web bütçelerinin kaydı | `server/tools/**`, `docs/m3-measurements.md`, `docs/load-tools.md` | `m3-integration` |
| `m3-pilot` | Pilot kılavuzu (kurulum, yükseltme, yedek, log toplama, indeks diskinin şifrelenmesi önerisi), hizmetin hata sonrası yeniden başlatma ayarı (betik ve MSI), THIRD-PARTY-NOTICES, pilot kurulumu ve bir haftalık kayıp denetimi kaydı | `docs/pilot.md`, `deploy/windows/**` | `m3-quality`, `m3-measure`; K2 |

### Sıra, paralellik ve makine takvimi
- **Dalga 0**: `m3-contracts-protocol`, `m3-schema`, `m3-web-foundation`, `m3-web-hosting` ve `m3-search-spike`'ın ilk adımı birlikte
  başlar; `m3-ui-kit` foundation'ın ilk commit'inden sonra; protokol incelemeden geçince `m3-contracts-seams`. Spike'ın ikinci adımı
  makineyi saatlerce ister ve M2'nin kayıtlı koşularıyla aynı anda koşmaz; onu bekleyen paket yoktur.
- **Dalga 1**: on altı paket; sunucu, çekirdek ve web kolları birbirini beklemez. `m3-message-data` ve `m3-hub`, `m2-stab`'ın üçüncü
  adımı `main`'e birleşmeden başlamaz (aynı dosyalar; 2026-11-30'da birleşti, yerel etiket `m2-step3`). Birleştirme sırası: message-data, chat, teams, users, hub, search-index,
  search-node, search-query, ops, admin-api; client-model, client-fakes, client-engine; web-data, web-chat, web-nav.
- **Dalga 2**: web özellik paketleri ve `m3-integration` birlikte; `m3-quality` ve `m3-measure` onlardan sonra; en son `m3-pilot`.
- **M2'nin kalan kümeleri** `main`'in ucundan değil, `m2-stab`'ın üçüncü adımının birleştiği commit'ten (yerel etiket `m2-step3`)
  derlenir; M3'ün birleştirmeleri o commit'i değiştirmez. M2 için sonradan bir düzeltme gerekirse o hatta yapılır ve `main`'e de girer.
- **Makine**: tek geliştirme makinesi var. Sayısı kayda geçen koşular (M2'nin kümeleri, spike'ın ikinci adımı, `m3-measure`)
  sırasında başka derleme ve test koşmaz; lider bu pencereleri önceden yazar. Geri kalan zamanda paketler paralel çalışır; kimse
  başkasının koşusunu beklemez.
- **Sahibe gösterim**: dalga 1'in web paketleri ve `m3-web-hosting` birleşince (K3).

## 5. İncelemecinin bakacağı noktalar

Doğruluk:
- Gönderim, düzenleme, silme ve reaksiyon eşzamanlıyken `seq` ve `rev` boşluksuz ve monoton; reddedilen istek sayaç harcamıyor;
  hiçbir yol havuzdaki bağlantıda kilit bırakmıyor; kilit sırası (T5) her yazarda aynı.
- Reaksiyon özeti `reactions` tablosuyla tutarlı kalıyor (ekleme, çıkarma, tekrar, silinen mesaj); liste sayıya eşitken eksiksiz;
  özet boyut sınırını aşmıyor.
- Thread özeti T1'in birleştirme kuralıyla yakınsıyor (kökün eski ya da yeni hâli yeniden okunduğunda geri gitmiyor); görünürlük
  sınırı kökte ve yanıtta ayrı ayrı uygulanıyor; thread sayfası su işaretlerini oynatmıyor.
- Mention sayacı: artış gönderimle aynı transaction'da; okundu sıfırlaması yarış durumunda sayaç kaçırmıyor; istemcinin formülü
  `/sync`'le aynı sayıya varıyor.
- Düzenleme ve reaksiyon ack'i istemcide mesaj durumunu ya da `rev` su işaretini ilerletmiyor; işlem kuyruğu T14'ün kurallarına
  uyuyor; eski sürümdeki düğüme bağlıyken M3 işlemleri kalıcı hataya düşmüyor.
- Arama indeksi SQL'e yakınsıyor: geç commit olan mesaj, düzenleme ve silme kaçmıyor; kaçağın onarım yolu çalışıyor; imleci eskiyen
  düğüm sorgu almıyor.
- Tek etkin sekme koruması iki motorun aynı depoya yazmasını her durumda engelliyor (sekme çökmesi, devralma, sürüm yükseltmesi).

Güvenlik:
- Üye olmayan ve görünürlük sınırının altı hiçbir yeni yoldan sızmıyor (thread sayfası, reaksiyon ayrıntısı, arama sonucu ve
  parçacığı, kanal listesi, kayıp denetimi özeti); yanıt konuşmanın ya da özel kanalın varlığını sızdırmıyor.
- Arama: yetki listesi her sorguda SQL'den; silinen ya da kaldırılan mesaj aramadan ölçülen sürede düşüyor; indeks dizini korunuyor
  ve eski dizin siliniyor.
- Moderasyon ve kurum yöneticisi işlemleri yetkili ve denetim kaydında; kural tek tabloda, SQL kuralı parametreden alıyor; kurum
  yöneticisi özel kanalın içeriğini okuyamıyor (K11).
- Web: mesaj içeriği HTML olarak basılmıyor; bağlantı şemaları sınırlı; CSP betikler için satır içi ve `eval` içermiyor; çerezle
  yapılan her yazma isteğinde `Origin` denetimi; çerçeve içine alınamıyor; oturum belirteci JavaScript'e ulaşmıyor; oturum kapanınca
  yerel veri T13'e göre siliniyor; ürüne geliştirme için oturum ya da köken istisnası girmemiş.
- İstemci hata raporu: oturumsuz kabul yok; boyut ve hız sınırı; belirteç, mesaj gövdesi ve kişisel veri saklanmıyor.
- Hız ve boyut sınırları her yeni girişte (reaksiyon, düzenleme, arama, dizin araması, takım işlemleri, kayıp denetimi); herkese
  seslenme büyük kanalda yetkiyle sınırlı.
- Depo herkese açık: kayıtlarda ve raporlarda host, etki alanı, kullanıcı ya da adres adı yok.

## 6. Ölçüm kuralları (M2 §6'ya ek)

- **Arama.** Belge kümesi üreteçten gelir: Türkçe ve İngilizce gerçek sözcük listesi, Zipf dağılımı, çekimli biçimler, adlar; gövde
  uzunluğu M2'nin dağılımı. Sorgu karışımı önceden yazılır (yaygın, seyrek ve hatalı yazılmış terim; süzgeçli ve süzgeçsiz; birkaç
  üyelikli ve binin üstünde üyelikli kullanıcı). Sorgular açık döngüdür, saniyede 20; indeks o sırada saniyede 700 mesajlık canlı
  beslemeyi uygular. p99 istemci tarafında, HTTP yanıtının son baytına kadar ölçülür; yetki listesi SQL'den okunur (üreteç aynı
  kimlikleri SQL'e de yazmıştır). İndeks boyutu, belleğe sığan payı ve disk sınıfı kaydedilir. Hangi sayının hangi boyutta ölçüldüğü
  yazılır: sorgu p99'u 500M belgede; gecikme, silmenin yansıması, yeniden kurma ve düğüm öldürme SQL'in yerelde tutabildiği boyutta
  (en az 50M mesaj). Gecikme: mesajın commit anından aynı mesajın bir sorguda görünmesine; silme ve düzenleme için commit'ten eski
  metnin sorguda görünmez olmasına. Yeniden kurma: belge sayısı, süre, hız; 500M için süre hesaptır.
- **Sıcak yol.** M2 §1.3 madde 3'ün koşulları ve aracı; arama rolü ve indeksleyicisi (iki arama süreci) çalışırken. `rev` trafiği
  senaryosu üç durumdur ve hızları önceden yazılır: sıcak kanalda sürekli reaksiyon ve düzenleme; kanalın bütün üyelerinin (1.000) 10
  sn içinde tek bir mesaja tepki vermesi; `rev` trafiği sürerken bir yeniden bağlanma dalgası (`ResyncRequired` payı ve `/changes`
  yükü kaydedilir). Ayrıca bir koşu yeniden kurma sürerken yapılır ve send→ack p99'u kaydedilir.
- **Önce/sonra çifti tanıdır, hiçbir satırı kapatmaz.** Sıcak yola dokunan paketin çifti aynı makinede, aynı veriyle, iki yanda
  sırayla en az üçer kısa koşudur (kararlı durum en az 5 dk); iki yanın en kötüsü raporlanır. En kötü p99, M2'de aynı yapının
  koşuları arasında görülen yayılımdan (send→ack p99 10–36 ms) fazla kayarsa paket durur ve lidere döner. Satırı yalnız
  `m3-measure`'ın kayıtlı kümesi kapatır.
- **Web.** Paket boyutu: derlemenin ilk yükleme parçaları, gzip. Soğuk açılış: gezinmenin başından konuşma listesinin yerel depodan
  ilk boyanmasına (≤ 500 ms) ve uygulamanın yazmaya hazır olmasına (≤ 1,5 sn); yerel depoda 500 konuşma ve konuşma başına 200 mesaj.
  Kanal geçişi: tıklamadan görünen son satırın boyanmasına. 100k'lık kanal: Spike C'nin kare ölçümü. Veride mesajların üçte biri
  thread yanıtıdır. Kapı yerel hızdadır, en az beş koşunun ortancasıyla (Spike C'nin kuralı; sürekli yük ölçümlerinin "en kötüsü"
  kuralı kare ölçümüne uymaz); 4× işlemci kısıtlamasındaki değer ayrıca kaydedilir. Makine sınıfı, tarayıcı sürümü ve görüntü
  koşulları kayıtlıdır.
- M2'nin kuralları sürer: en az üç geçerli koşu, en kötüsü; ürünün neden olduğu aşım koşuyu başarısız yapar, geçersiz yapmaz; bir
  küme üç geçerli koşuya ya da altı denemeye kadar sürer; ölçülemeyen "yapılamadı" yazılır.

## 7. Maliyet tahmini

M2 on dört paket, ölçümler ve üç düzeltme adımı tuttu. M3 daha geniştir: yirmi dokuz paket, bunların dokuzu web; iş hacmi
M2'nin iki ile üç katıdır. En belirsiz kalemler web ekranları (görünüş
düzeltmeleri) ve aramadır (ön çalışmanın sonucu tasarımı değiştirebilir). Paket başına tek inceleme ve tek düzeltme kuralı sürer;
planlama, kararlar, birleştirme ve doğrulama liderindir.

## 8. Riskler (önem sırasıyla)

1. **Lucene.NET.** 4.8 sürümü yıllardır ön sürümdür; .NET 10'da derlenmesi ve 500M belgede p99 < 100 ms doğrulanmadı. Yaygın bir
   sözcüğün büyük kanallara üye bir kullanıcı için aranması en pahalı sorgudur. Karşı önlem: `m3-search-spike` dalga 0'dadır ve ilk
   adımı en pahalı soruyu küçük boyutta yanıtlar; tutmazsa karar sahibindir.
2. **Gönderim yolu.** M2 send→ack sınırını bir koşuda aştı ve neden henüz gösterilmedi. M3 gönderim partisine dal ekler (yanıt,
   mention, arşiv). Karşı önlem: gönderim yoluna dokunan paketler M2'nin düzeltmesinden sonra başlar; mention'sız ve yanıt olmayan
   gönderim ek ifade çalıştırmaz; üye tablosuna ve `messages`'a indeks eklenmez; satırı tek bir kayıtlı küme kapatır.
3. **Kapsam ve takvim.** Yirmi dokuz paket, plan-v1'in M3 için öngördüğü dört haftadan geniştir; web arayüzü, arama ve admin paneli
   birlikte büyüktür. Karşı önlem: dalga 1 önce kullanılabilir sohbeti verir; §1.2 dışarıda bırakılanları adlandırır; görünüş
   düzeltmeleri tek gösterimden sonra toplanır. Daralma gerekirse ilk adaylar: iki düğümlü arama tatbikatı (pilot tek düğümdür),
   admin panelinin moderasyon ekranları, Etkinlik görünümü.
4. **Web bütçeleri.** Çekirdek ve protobuf çalışma zamanı bugün ~48 KB gz; React, yönlendirici, bileşenler ve kataloglarla 250 KB
   sınırı dardır. Spike C'nin açık noktaları (yukarı kaydırırken zıplama, zayıf makinede ilk boyama) gerçek satırlarla ağırlaşır.
   Karşı önlem: boyut kapısı ilk commit'ten itibaren; ağır parçalar tembel yüklenir; ölçüm betiği dalga 1'dedir.
5. **`rev` trafiği.** Reaksiyon konuşma satırı kilidini gönderimle paylaşır ve mesajın gövdesini yeniden yayınlar. Karşı önlem: ayrı
   hız bütçesi, konuşma başına bütçe, sınırlı özet, üç durumlu `rev` trafiği senaryosu.
6. **Pilot.** İnsanlara ve bir sunucuya bağlıdır (K2). Gerçek tarayıcıda Negotiate ve OIDC henüz denenmedi; ilk deneme pilot günü
   olmamalıdır. Karşı önlem: `m3-quality` gerçek tarayıcı denemesini laboratuvarda, adlandırılmış bir adım olarak yapar; K2'nin (b)
   yolu hazırdır.
7. **Paralel paketlerin çakışması.** `frames.proto`, başvuru sunucusu (1.479 satır, tek dosya), sync motoru (1.374 satır, tek sınıf)
   ve OpenAPI belgesi darboğazdır. Karşı önlem: her biri tek paketin dosyasıdır; sözleşme ve istemci tipleri dalga 0'da donar; web'in
   ortak dosyaları toplayıcıdır.
8. **Makine.** Tek geliştirme makinesi M2'nin kayıtlı koşuları, arama ön çalışması ve M3'ün derlemeleri arasında paylaşılır. Karşı
   önlem: kayıtlı koşu pencereleri önceden yazılır; geri kalan iş paraleldir.
9. **Belge ve kod ayrılığı.** Plan-v1'in birkaç cümlesi bugünkü kodla uyuşmuyor (Zustand çekirdekte, `applyEvents`, işçide Dexie,
   "jobs → indeks", `TermInSetQuery`, `audit_log`). Karşı önlem: bu belge ve `m3-integration` düzeltir; paketlerin görevi koda dayanır.
