# Yankı pilot kılavuzu (M5: mesajlaşma, aramalar ve toplantılar)

Durum: M5 (2026-12-21; son güncelleme 2026-12-25). M3'te yazıldı, M4'te genişledi; bu sürüm aramaları, toplantıları ve medya sunucusunu ekler. 2026-12-21'de
laboratuvarda bu kılavuzla baştan sona bir pilot provası kuruldu ve kılavuz eksik ya da yanlış bulunan yerlerinde düzeltildi
(`docs/m5-pilot-rehearsal.md`); "provada" diye anılan sayılar oradandır. Kılavuz
henüz yer seçmemiş bir kurum için de yazılmıştır: yer, kişiler, tarih ve tarayıcılar sahibin kararıdır (`docs/m5-plan.md` K10:
"yerini ve kişilerini sahip söyler") ve bu belge onlara bağlı olmayan her şeyi yazar. Bu pilotta sahibin bugüne kadar
söylediği (P60): önce laboratuvar; katılımcılar dizin kullanıcılarıdır, misafirler de olacaktır. Bu sürümde misafir ancak
geçici bir dizin hesabıyla katılabilir (K9; hesap yolu liderin P60'taki okumasıdır, sahibin sözü değildir). Açık kalanlar:
tarih, kişilerin adları, tarayıcılar ve başka bilgisayarların laboratuvara nasıl ulaşacağı.

Pilot iki çıkış satırını taşır. M3'ün 8. satırı (`docs/m3-plan.md` §1.3): **20 kişi, bir hafta, tek düğüm, kayıp 0**; kanıtı
kayıp denetimidir (T12): o gün oturum açmış her istemci o gün en az bir denetim tamamlar, uyuşmazlık 0'dır, kullanıcının
çözmediği kalıcı işlem hatası 0'dır. M5'in 13. satırı (`docs/m5-plan.md` §1.3): **pilot aramalarla yapılır** (K10) ve M4'ün
iki adlı sapması orada gösterilir; M5'in 8. satırının gerçek zil bildirimi de ilk kez pilotta görülebilir. Pilotun bunlar için
neyi göstermesi gerektiği §6.7'deki listededir.

Bu belgeyi Yankı'yı hiç görmemiş bir Windows yöneticisi okur: cuma kurar, pazartesi "bir mesaj neden yok?" sorusuna yanıt
arar. Ayrıntısı başka belgede olan her adım oraya işaret eder; tekrar edilmez. Komutlardaki adlar örnektir
(`corp.example`, `yanki.corp.example`, `CORP\yanki$`, `D:\YankiData`): kendi ortamınızın adlarıyla değiştirin.

## 0. Önce okuyun: bugünkü sürümde pilotu durduran ve zorlaştıran açıklar

Kılavuz ürünü bugünkü hâliyle anlatır. Aşağıdakiler ürünün eksikleri ve henüz kimsenin görmediği şeylerdir; her biri lidere
bildirildi. A1–A4 M3 ve M4'ten kalır (kapandılar; A2 yalnız eski bir sürümle kurulmuş düğümde geçerlidir); A5–A13 M5'indir (A13 kapandı).

| # | Açık | Sonucu | Ne zamana kadar |
|---|---|---|---|
| A1 | Kapandı: web uygulaması kayıp denetimini kendisi başlatır (ne zaman: §6.1). | — | — |
| A2 | Kapandı (2026-12-08'den sonraki `main`): açılmakta olan düğüme istenen durdurma da istenen durdurmadır, 0 ile biter, 3851 yazılmaz ve servis yeniden başlatılmaz (2026-12-09, gerçek serviste görüldü: `docs/m4-measurements.md` §11.2; `docs/operations.md` §12.5). Kusuru taşıyan 2026-12-06 sürümüyle koşan betikli pilot 2026-12-10'da kapandı (§11). | Yalnız daha eski bir sürümle kurulmuş düğümde: yeni başlamış servisi durdurmak (`Stop-Service`, MSI yükseltmesi ya da kaldırma) onu 4 ile bitirir ve SCM yeniden başlatabilir; durdurmadan önce `/readyz`'in cevap vermesini bekleyin, birkaç saniye sonra `Get-Service Yanki` ile bakın. | Pilotu durdurmaz. Pilot düğümünde tatbikat **ayarlanmaz** (`docs/operations.md` §12.5, "Arıza tatbikatı"). |
| A3 | Kapandı: karar bekleyen beş bağımlılığı sahip 2026-12-08'de koşullarıyla kabul etti; `THIRD-PARTY-NOTICES.md` onları "Accepted by the owner's decision" bölümünde koşullarıyla listeler ve karar bekleyen paket yoktur. Lisansı ya da getirdiği malzeme değişen ya da yeni gelen bir paket yine karar bekler (kural: `docs/operations.md` §4.1, "Çıkış kodu 2" ve "Sahibin kararıyla kabul edilenler"). | – | – |
| A4 | Kapandı: `yanki config validate` düğümün bağladığı her bölümü (kayıp denetimi dahil) yazdırır; türüne çevrilemeyen bir değer (bool, sayı, süre, enum) anahtarı ve beklenen biçimi söyleyen tek satır ve çıkış kodu 3'tür. | – | – |
| A5 | **Push kurulumda kapalıdır** (`docs/m5-plan.md` K4) ve pilotta kapalı kalır. | Uygulama ve tarayıcı sekmesi kapalıyken kişiye hiçbir bildirim (mesaj, zil, cevapsız arama) gitmez (§5). | Pilotu durdurmaz. Açmak sahibin kararıdır (`docs/operations.md` §19, §21). |
| A6 | **Kısıtlı ağdan katılım** (yalnız TCP 443'e çıkabilen istemci) TURN/TLS ister: kurumun yetkilisinden, `.local` ile bitmeyen bir adla sertifika ve medya düğümünün TURN adresinde boş bir 443 (`docs/m5-plan.md` T7, K10). Böyle bir istemci Yankı'nın kendisine de 8443'ten ulaşamaz: tek sunucuda ya ikinci bir adres (Yankı 443'te) ya da ağ ekibinden Yankı'nın 8443'üne yol gerekir (§1, madde 9). | Bunlar yoksa pilot yalnız Yankı'ya 8443'ün ve medya düğümüne UDP'nin (ya da TCP 7881'in) açık olduğu ağlarda yapılır. | Pilottan önce sahibin kararı (§1, madde 9; adımlar §3.8). |
| A7 | **Bir sunucunun kaç arama ve toplantı taşıdığı bilinmiyor.** Spike A yalnız laboratuvarda koştu (`docs/livekit-windows-spike.md` §4: "Söyleyemediği: bir sunucunun kaç toplantı taşıdığı ve nerede doyduğu"); gerçek donanımdaki ölçüm M7'den önce yapılır (K1). M5'in ölçüm paketleri koştu (2026-12-20 ve 21; `docs/m5-measurements.md` §4–§7): **tek bir geliştirme makinesinde, sahte kamera ve mikrofonla** tarayıcıdan tarayıcıya bire bir kurulumun p95'i 507 ms ve art arda yüz arama hatasız; 25 kişilik toplantı; o toplantıda masaüstü uygulamasının belleği (özel çalışma kümesi) en çok 234,8 MB (sınır 600). Bunlar tek aramanın ve tek toplantının sayılarıdır; bir sunucunun kaç tanesini birlikte taşıdığını söylemezler. | Pilot küçük kalır (§1, madde 8). | Pilotu durdurmaz. |
| A8 | **Henüz kimsenin görmediği davranışlar**: masaüstünde gerçek zil bildirimi, düğmeleri ve "Rahatsız etmeyin" altındaki hâli (CI koşucusunda bildirim hiç gösterilemedi, `docs/m5-plan.md` T14 c); masaüstünden ekran paylaşımı, WebView2'nin seçicisiyle (P54: otomatik sınaması yok); kullanılmış bir tarayıcı profilinde, arka sekmede ve uyuyan sekmede zilin sesi (T13); yönetici olmayan kullanıcının istemci Windows'una kurulumu ve güncellemesi ve kişinin oturumuna bağlı masaüstü davranışları (M4'ün iki adlı sapması). | Pilot bunları ilk kez gösterir; gösterilemeyen her biri adıyla sahibe gider (M5 13. satır). | §6.7'deki liste. |
| A9 | **Sessizce kopan kişiyi karşısı 10–13 sn sonra karodaki yazıdan, yaklaşık 20 sn sonra cümleden öğrenir.** Sayfasını kapatan kişiyi karşısı hemen görür (27–34 ms). Ağı sessizce kopan kişide medya sunucusu bağlantının gittiğine 20–22 sn'de karar verir; ürün bunu kalan kişiye 0,1 sn içinde söyler ("bağlantısı koptu") ve kalan kişinin kendi medyası kesilmez (`m5-calls-peer-cut`, beş koşu; akış D10 en çok 2 sn'yi ve tek medya oturumunu sınar). Bu kılavuzun ilk yazımındaki "20–30 sn geç söylenir, kalan kişinin medyası da düşer" ölçümü ürünün değil, akış düzeneğinin kesme biçiminin sonucuydu (`docs/m5-plan.md` P61). | Bire bir aramada kalan kişi donmuş bir görüntüye bakar. Kesintiden **10–13 sn sonra** ötekinin karosunun sol üst köşesinde üstü çizili kırmızı Wi-Fi simgesi **ve yanında "bağlantı koptu" yazısı** belirir; kesintiden **21–22 sn sonra** cümle gelir ("… bağlantısı koptu, geri dönmesi bekleniyor…"). Kopan kişi 45 sn içinde dönmezse arama biter (kalan kişi sonu kesintiden 77–84 sn sonra gördü). Süreler geliştirme makinesindendir (tek makine, loopback, sahte aygıtlar, bire bir arama; `docs/m5-measurements.md` §25). | Kusur değil, bilinen davranış. Cümlenin belirgin biçimde daha geç gelmesi ya da kalan kişinin sesinin kesilmesi kusurdur: §6.6'daki gibi kaydedin. |
| A10 | **Masaüstünde çöken sayfa aramaya kendiliğinden dönmez** (P55): sayfa yaklaşık bir saniyede geri gelir, kişi 1:1 ve grup aramasına konuşmanın bandından, bağlantıyla girdiği toplantıya bağlantıyı yeniden açarak döner. "Yanıt vermeyen sayfa" yolu ölçülmedi (P56). | Kişi bir tıklama yapar (§5). | Pilot çöküş görürse sonraki iyileştirmenin girdisidir (P55); her çöküş kaydedilir (§6.7). |
| A11 | **Arama sayıları ve sonuçları admin panelinin "Metrikler" ekranında yoktur.** Ekran medya düğümünün sağlığını ve aramaların arızalarını sekiz dakikalık seriyle gösterir (`media.*`, `calls.*`; `docs/operations.md` §12.1); kaç arama yapıldığını, nasıl bittiğini ve hangi arama olduğunu göstermez. Gecikme, titreme ve kayıp (arama kalitesi) de yoktur. | Sabah okuması önce Metrikler ekranından; sonuçlar SQL'den, tek tek aramalar düğüm logundan (§6.5). | Pilotu durdurmaz. |
| A12 | **Medya düğümünün anahtarı görüşme sürerken değiştirilemez**; M5'in kuralı değişimi o düğümde arama yokken ve sakin bir saatte yapmaktır (`docs/operations.md` §18, "Anahtar değişimi"; sıra §4.2, "Anahtarlar ve değişimi"). | Değişimden sonra görüşmedeki istemcinin sinyali bir sonraki yeniden bağlanmada kurulamaz. | Pilot boyunca anahtar değiştirilmez. |
| A13 | Kapandı (2026-12-21'den sonraki `main`): kayıp denetiminin raporları web oturumunun platformunu ve sürümünü taşır; daha eski bir sürümde satır hâlâ Platform "unknown", Sürüm "—" gösterir (SQL'de 0 ve boş). Düzeltme istemcidedir: yükseltmeden önce açılmış ve yeniden yüklenmemiş bir sekme de eski satırı yazar, yükseltme günü açık oturumların satırı o gün "unknown" kalır (§7; laboratuvarda 2026-12-21'de görüldü). | — | — |

## 1. Sahibin kararları ve tedarik edilecekler (yöneticinin karşılaştığı sırayla)

1. **Pilotun yeri**: hangi sunucu (laboratuvar mı, ayrı bir sunucu mu), hangi etki alanı, hangi SQL Server.
   *Bu pilotta:* sahip önce laboratuvarı seçti (P60) ve bu kılavuzla yapılan kurulum orada ayaktadır (P73). Katılımcıların
   bilgisayarları oraya kendiliğinden ulaşmaz; yolu (yönlendirme ya da başka bir yer) sahip seçer, henüz seçilmedi.
2. **Katılımcılar**: 20 kişinin listesi (etki alanı hesapları) ve bir haftalık takvim. Hesabı olmayan dış misafir bu
   sürümde toplantıya giremez (`docs/m5-plan.md` K9); katılacaksa ona geçici bir dizin hesabı açmak gerekir. *Bu pilotta:*
   sahip, katılımcıların dizin kullanıcıları olduğunu ve misafirlerin de olacağını söyledi; misafire geçici dizin hesabı
   liderin okumasıdır (P60). Adlar, misafirlerin kim olduğu ve tarih açıktır. Misafir hesabına bitiş tarihi verilirse,
   tarih geçtikten sonraki ilk dizin sync'inde (varsayılan aralık 15 dakika) erişimi biter ve açık oturumları kapanır;
   global catalog'dan okunan kaynakta bitiş tarihi görülmez, orada hesap elle devre dışı bırakılır
   (`docs/identity-directory.md`, "Eşleme kuralları").
3. **Tarayıcılar**: sahibin kararıdır; **Edge ve Chrome önerilir** (ikisi de Kerberos ile sessiz girişi grup ilkesiyle
   destekler; uçtan uca testler bu iki motorla yazıldı).
4. **Giriş yolu**: Windows tümleşik girişi (Kerberos), LDAP formu, ADFS (OIDC) ya da birkaçı. Kerberos için tarayıcı grup
   ilkesi gerekir (§2).
5. **Adlar ve sertifika**: kullanıcıların açacağı ad (`yanki.corp.example`), DNS kaydı, o adı taşıyan sertifika.
6. **Hesaplar**: gMSA (`CORP\yanki$`), SQL Server'da girişi, yönetici grubu (`adminGroupDn`).
7. **Pilotun sorumlusu**: her sabah raporu okuyacak ve sorun olduğunda kayıtları toplayacak kişi (§6).
8. **Pilotun büyüklüğü ve medya sunucusunun yeri.** Küçük kalır: M3'ün satırındaki gibi **20 kişi, tek Yankı düğümü** ve
   **tek medya düğümü**. Gerekçe planın kendi sözleridir: laboratuvar ölçümü "çalışıyor mu, nerede zorlanıyor" sorusunu
   yanıtlar, "bir sunucu kaç toplantı taşır" sorusunu yanıtlamaz (`docs/m5-plan.md` K1; A7). Ölçülen tek profil, 8 işlemcili
   ve 16 GB'lık bir sanal makinede tek toplantıdır: 8 görüntü yayıncısı ve 100 abone, düğümün tepe işlemcisi %22,7
   (`docs/livekit-windows-spike.md` §4). Medya düğümüne en az bu kadarını verin; pilot bu kılavuzla 20 kişiden öteye
   büyütülmez. Medya düğümü (LiveKit) iki yerde olabilir:
   - **Yankı ile aynı sunucuda**: makine az, ama ses ve görüntü trafiği sohbetle aynı işlemciyi paylaşır ve hiç ölçülmedi.
     Kısıtlı ağ seçilirse (madde 9) bu biçim ya ikinci bir adres ya da ağ ekibinden Yankı'nın portu için ek bir yol ister.
   - **Ayrı bir sunucuda** (Windows Server 2022/2025, etki alanı üyesi): ölçülen biçim budur; TURN/TLS medya sunucusunun
     kendi 443'ünü alır, ikinci adres gerekmez. Kısıtlı ağın Yankı'ya ulaşması yine madde 9'daki gibi çözülür.
9. **Kısıtlı ağ (K10): TURN/TLS olacak mı?** UDP'si kapalı ve yalnız TCP 443'e çıkabilen istemci (ör. misafir ağı, sıkı bir
   şube ağı) medyaya yalnız TURN/TLS ile ulaşır (`docs/m5-plan.md` T7). **Ama böyle bir istemci önce Yankı'nın kendisine
   ulaşmalıdır**: web uygulaması da aramanın sinyali de Yankı'nın adresinden gelir (§2, "Ağ ekibinden istek"), Yankı'nın
   varsayılan portu da 8443'tür. İki seçenek:
   - **(a) Kısıtlı ağ pilotun dışında.** Ek tedarik yok. Bedeli: pilot yalnız istemcilerin Yankı'ya 8443'ten ve medya
     düğümüne UDP 7882–7897, 3478 ve 30000–40000 ya da TCP 7881 ile ulaşabildiği ağlarda yapılır; bunun dışındaki bir
     katılımcı aramaya bağlanamaz. Medya düğümünün sertifikaya ihtiyacı kalmaz, ama şablon olduğu gibi kullanılırsa yine
     bekler (`tls_port: 443`; sertifika dosyası yoksa hizmet başlamaz): `livekit.yaml`'da `turn.tls_port: 0` yazılır (§3.7,
     "Sertifikasız biçim"; neyin denendiği orada). UDP TURN (3478) açık kalır.
   - **(b) TURN/TLS açık.** Tedarik: (1) medya düğümünün TURN adresine çözülen, **`.local` ile bitmeyen** bir DNS adı
     (Chromium `.local` adı önce yalnız çok noktaya yayınla arar ve üç saniye bekler: her TURN/TLS katılımı o kadar uzar;
     `docs/m5-plan.md` T7, `docs/operations.md` §3); etki alanı `.local` ise ad başka bir bölgeden açılır ya da ad yerine
     adres kullanılır; (2) o adı (ya da adresi) taşıyan, kurumun sertifika yetkilisinden bir sertifika (Edge onu Windows'un
     makine deposuna karşı denetler: kurumun kökü istemcilerde, Yankı'nın kendi sertifikası için olduğu gibi, güvenilen
     kökler arasında olmalıdır; `docs/operations.md` §3, "TURN/TLS sertifikası"); (3) medya düğümünün TURN adresinde boş
     bir TCP 443; (4) ağ ekibinden istemci ağlarından medya düğümünün TURN adresindeki 443'e yol; (5) **kısıtlı ağdan
     Yankı'nın portuna yol**. (3) ile (5) birlikte, tek sunucuda iki yoldan biriyle sağlanır; **seçim sahibindir**:
     - **(b-i) Yankı 443'te, TURN ikinci bir adreste** (K10'un onaylanan cümlesi: tek makinede kısıtlı ağ ikinci bir adres
       ister). Kısıtlı ağın kuralı "yalnız 443" olarak kalır. Bedeli: sunucuya ikinci bir adres (ağ ekibinin işi) ve
       Yankı'nın 443'le kurulması (§3.2). Bu biçim laboratuvarda denenmedi (§3.8).
     - **(b-ii) Yankı 8443'te, TURN aynı adresin 443'ünde.** İkinci adres gerekmez. Bedeli: ağ ekibi kısıtlı ağdan Yankı
       sunucusunun **8443**'üne de yol açar; kısıtlı ağ artık "yalnız 443" değildir ve bu istisnayı ağ ekibi kabul etmelidir.
     Ayrı medya sunucusunda (madde 8) (3) kendiliğinden vardır; (5) için Yankı ya kendi sunucusunda 443'le kurulur ya da ağ
     ekibi 8443'e yol açar. Adımlar §3.8'dedir.
   Kısıtlı ağın 3 sn'lik hedefi (M5 7. satır) laboratuvarda ölçülür, pilotta değil.
   **Liderin önerisi (`docs/m5-plan.md` P58 a):** katılımcılar kurumun kendi ağındaysa (a); kısıtlı bir ağdan da
   katılınacaksa (b-ii): laboratuvarın 7. satırda ölçtüğü biçim budur (istemci Yankı'nın adresine ulaşır, medya düğümüne
   yalnız 443'ten). (b-i), sunucuya verilecek ikinci adresle laboratuvarda denenmeden önerilmez.
10. **Masaüstü uygulaması.** Pilot katılımcılarının bir kısmı (en az birkaç kişi) masaüstü uygulamasını **kendileri, yönetici
    hakkı olmadan, kendi istemci Windows'larına (10 ya da 11)** kurar: M4'ün adlı sapması ancak böyle gösterilir (§4.1, §6.7).
    Kaç kişi ve hangi bilgisayarlar: sahibin kararı. Sapma kurulumla **güncellemeyi birlikte** adlandırır (`docs/m4-measurements.md`,
    5. satır): pilot haftasında bu kişilere **bir masaüstü güncellemesi yayımlanır** (planlı bir adımdır, bakım penceresinde;
    madde 12, `docs/operations.md` §15.2). Ön koşulu: güncelleme anahtarı ve düğümde `Yanki:Updates:TrustedKeyIds`
    (`docs/operations.md` §15.1); katılımcılara dağıtılan sürümün içine derlenmiş açık anahtar, yeni sürümü imzalayan
    anahtarla eşleşmelidir. Pilotta yalnız pilot için üretilmiş bir anahtar kullanılır (`docs/m5-plan.md` P60);
    üretim anahtarı ayrıdır ve sonra kararlaştırılır. **Açık kalan, paketleri imzalayacak Authenticode sertifikasıdır**
    (aşağıda 2 ve 3). Güncelleme turunun eksiksiz listesi: (1) bir güncelleme anahtarı (ECDSA P-256, sunucuda değil, imzalayanın
    makinesinde; `docs/operations.md` §15.1) ve onun `keyId`'si düğümde `Yanki:Updates:TrustedKeyIds`'te; (2) katılımcılara
    kurulan sürüm **ve** yayımlanacak sürüm bu anahtarın açık anahtarıyla (`YANKI_UPDATE_KEYS`) ve paketi Authenticode ile
    imzalayan sertifikanın SubjectPublicKeyInfo'sunun SHA-256'sıyla (`YANKI_UPDATE_SIGNERS`; sertifikanın parmak izi ya da
bütün sertifikanın özeti değil) derlenir (`clients/apps/desktop/README.md`); (3) iki paket de o
    sertifikayla imzalanır ve sertifikanın zinciri istemcilerde geçerlidir; (4) daha yüksek sürümlü ikinci paket
    `docs/operations.md` §15.2'deki sırayla (`updates list`, `sign`, `publish`) yayımlanır. Provada (1) yapıldı (anahtar üretildi, düğüm ona güveniyor); (2)–(4) yapılmadı: ikisi derlenmiş ve imzalanmış iki paket ister, ilki katılımcılar kurmadan önce hazır olmalıdır.
11. **Push kapalı kalır** (A5, K4). Açmak ayrı bir karardır: tarayıcı push'u her zaman tarayıcı üreticisinin internetteki
    hizmetinden geçer ve DMZ'de bir aktarıcı ister (`docs/operations.md` §19 ve §21). Bu kılavuz push'u açmaz.
12. **Bakım penceresi**: sunucu ve medya düğümü güncellemeleri ve BT'nin masaüstü uygulaması dağıtımları için mesai dışı bir
    saat (§7): üçü de süren aramaları keser.

## 2. Ön koşullar

Ayrıntılar `docs/operations.md`'dedir; tek düğümlü pilotun seçimleri aşağıdadır.

| Ne | Nerede | Pilotun seçimi |
|---|---|---|
| Windows Server 2022/2025, etki alanı üyesi, x64 | `docs/operations.md` §1 | Tek Yankı sunucusu, bütün roller (`all`): `api`, `worker`, `search`, `push-relay` (aktarıcı yapılandırılmadığı için ek port açmaz; `docs/operations.md` §21). Tek medya düğümü (LiveKit), aynı ya da ayrı sunucuda (§1, madde 8; kurulumu §3.7). Dosya payı isteğe bağlıdır (§3.5); yük dengeleyici gerekmez. |
| Medya düğümü (LiveKit 1.14.0) | `docs/operations.md` §4.2 "Medya düğümü", §4.3, §20 | Windows PowerShell 5.1 (betikler PowerShell 7'yi reddeder); kurumun yetkilisinden TURN sertifikası (PEM, ad `.local` ile bitmez; §1, madde 9 b; seçenek a'da gerekmez); `api` düğümünden medya düğümüne TCP 7880, medya düğümünden Yankı'nın adresine (`-PublicUrl`) webhook için HTTPS; düğümlerin saati etki alanının saatine bağlı (çıkarılan katılımcının iptal anı buna dayanır, `docs/operations.md` §4.2 "Çıkarılan katılımcı"). |
| Ağ ekibinden istek (medya) | `docs/operations.md` §4.3 "Medya düğümünün trafiği yön yön" | İstemci ağlarından medya düğümüne: **UDP 7882–7897 (on altı port, tek port değil: `docs/m5-plan.md` P42)**, UDP 3478, UDP 30000–40000, TCP 7881; TURN/TLS seçildiyse medya düğümünün TURN adresine TCP 443. İstemciler sinyalleşme için medya düğümüne değil Yankı'nın kendi adresine gider (8443): kısıtlı ağdan da Yankı'nın portuna yol gerekir (§1, madde 9). Windows Güvenlik Duvarı'nı medya düğümünde betik açar. |
| SQL Server (2025 önerilir) ve veritabanı izinleri | §1, §4.1 "SQL izinleri" | Veritabanını kurulumdan önce DBA boş olarak kurar, gMSA'ya kullanıcı ve `db_datareader` + `db_datawriter`, kurulumu yapan hesaba `db_owner` verir (§3.2; komutlar `docs/operations.md` §4.1); şemayı `yanki migrate` kurar. SQL Server'ın sertifikası düğümün güvendiği bir CA'dan olmalıdır: değilse `Encrypt=true` bağlantısı "The certificate chain was issued by an authority that is not trusted" ile kurulamaz (`TrustServerCertificate=true` yalnız laboratuvar içindir). |
| gMSA ve "Log on as a service" | §2 | `CORP\yanki$`. LocalSystem yalnız laboratuvar içindir. |
| SPN | §2, §11.1 | `HTTP/yanki.corp.example` yalnız gMSA'da. Port SPN'e girmez. |
| Sertifika | §3 | Konu ya da SAN `yanki.corp.example`; `LocalMachine\My`'de, özel anahtarıyla. Anahtarı okuma iznini gMSA'ya kurulum betiği verir (§3.2). |
| Kimlik kaynağı (AD) ve yönetici grubu | §11.3, §11.4 | Bir AD kaynağı; yönetici grubunun üyeleri kurum yöneticisi (`org_admin`) olur. ADFS kullanılacaksa ayrıca OIDC kaynağı: `docs/identity-oidc.md` "Yapılandırma" (OIDC de AD kaynağını ister). |
| Anahtar halkası | §11.5 | Tek düğüm: `LOCAL=machine` yeterlidir. Bedeli: veritabanı başka bir makineye taşınırsa korunan sırlar (ör. OIDC istemci sırrı) yeniden girilir. Pilot başka bir sunucuya taşınabilecekse `SID=<gMSA'nın ya da düğüm grubunun SID'i>`. |
| Tarayıcıda Kerberos | `clients/apps/web/e2e/lab-signin.md` | Edge ve Chrome bileti yalnız Yerel İntranet bölgesindeki ya da izin listesindeki bir ada gönderir: grup ilkesiyle `AuthServerAllowlist` (iki tarayıcıda da aynı adlı ilke) içine ya da İntranet bölgesine `yanki.corp.example`. Yoksa sessiz giriş başarısız olur ve giriş sayfası öteki yolları (form, varsa ADFS düğmesi) gösterir. |
| Şifreli disk | §3.3 | `D:\YankiData` BitLocker'lı bir birimde (nedeni §3.3). |

Kurulumdan önce, düğümde yükseltilmiş PowerShell'de:

```powershell
.\deploy\windows\Test-YankiPrerequisites.ps1 -ServiceAccount 'CORP\yanki$' `
    -SqlConnectionString 'Server=sql01.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -CertificateThumbprint <parmak-izi> -DataDir D:\YankiData
```

`Fail` satırı varsa durun ve onu giderin. `Warn` satırları kurulumu durdurmaz, her birini okuyun. Gerçek bir pilotta hizmet
hesabı için Warn çıkmamalıdır (gMSA, LocalSystem değil) ve SQL Server 2025 önerilir. Betik medya düğümünü denetlemez: onun ön koşulları §3.7'nin 1. adımında ve
§3.8'in 2. adımındadır.

## 3. Kurulum (tek düğüm, bütün roller)

### 3.1 Yayın

Kurulum, `yanki.exe`'nin yayın klasörünü (web uygulaması `web` klasöründe, yanında) ve deponun `deploy\windows`
betiklerini ister. Depodan:

```powershell
pnpm -C clients install --frozen-lockfile
pnpm -C clients --filter @yanki/web build
dotnet publish server/src/Yanki.Server -c Release -r win-x64 --self-contained -p:PublishSingleFile=true `
    -p:YankiWeb=require -o artifacts/publish
Copy-Item LICENSE artifacts\publish\LICENSE.txt
Copy-Item THIRD-PARTY-NOTICES.md artifacts\publish\
```

Son iki satır projenin lisansını ve üçüncü taraf bildirimlerini yayın klasörüne koyar: sunucuya yalnız yayın klasörü ve
`deploy\windows` taşınırsa betik onları oradan alır (lisanslar dağıtılan programın yanında olmalarını ister). İkisi ne yayın
klasöründe ne de deponun kökünde varsa `Install-Yanki.ps1` hiçbir şeyi değiştirmeden durur.

Ya da MSI (`deploy\windows\msi\Build-Msi.ps1`; sıra `docs/operations.md` §4.1 "MSI yolu"). Pilot için betik yolu önerilir:
tek komut her şeyi yapar ve sonunda `yanki doctor`'ı çalıştırır.

### 3.2 Kurulum komutu

Önce kuru çalıştırma (`-WhatIf` hiçbir şeyi değiştirmez):

```powershell
.\deploy\windows\Install-Yanki.ps1 `
    -SourceDir .\artifacts\publish `
    -DataDir D:\YankiData `
    -ServiceAccount 'CORP\yanki$' `
    -Roles all `
    -Urls https://+:8443 `
    -PublicUrl https://yanki.corp.example:8443 `
    -CertificateThumbprint <parmak-izi> `
    -SqlConnectionString 'Server=sql01.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -WhatIf
```

Çıktı beklediğiniz gibiyse aynı komutu `-WhatIf` olmadan çalıştırın (kuru çalıştırmanın çıktısı birkaç `What if: Performing
the operation "Set Alias"` satırıyla başlayabilir: Windows PowerShell'in kendi modül yüklemesidir, yok sayın). Betiğin
yaptıkları `docs/operations.md` §4.1 "Betik yolu"ndadır. Pilot için önemli olanlar:

- **Betiğin sonundaki `doctor` bu noktada sağlıklı değildir ve bu beklenir.** Kurulum §3.4–3.7'den önce biter: `keyring`
  Error (anahtar halkasının tanımı §3.4'te yazılır), `oidc` ve `media-nodes` (§3.7) Warning, dosyasız pilotta `files-share`
  ve `files-scanner` Warning. Betik "WARNING: yanki doctor exited with 1. The node is installed but not healthy" yazar,
  sonra "Install complete: the node answers ready." der ve **0** ile biter: kurulum tamamdır, §3.3'le sürün. `keyring` ve
  `oidc` §3.4'ten, `media-nodes` §3.7'den sonra OK olur (provada 2026-12-21: kurulumdan sonra 1 Error ve 4 Warning,
  §3.7'nin sonunda 0 Error ve 2 Warning).

- **Komuttan önce DBA veritabanını boş olarak kurar ve gMSA'ya kullanıcı verir** (`docs/operations.md` §4.1 "Önce
  veritabanı ve servis hesabı": `CREATE DATABASE`, gMSA'nın girişi ve kullanıcısı, `db_datareader` + `db_datawriter`,
  kurulumu yapan size `db_owner`). Komut şemayı bu veritabanına `yanki migrate` ile kurar, servisi başlatır ve düğüm
  **hazır olana kadar** bekler (en çok 120 sn, `-ReadyTimeoutSeconds`); hazır olunca "Install complete: the node answers
  ready." der ve 0 ile biter. Servis ilk açılışında veritabanına giremezse komut "Installed, NOT READY" der, düşen
  denetimi düğümün yazdığı gibi basar (ör. `sql: … (SQL error 4060)`: gMSA'nın veritabanında kullanıcısı yok) ve **2** ile
  biter; `doctor`'ın `sql` satırı yine OK olabilir, çünkü `doctor` sizin kimliğinizle bağlanır (`checkedAs`). O zaman DBA
  kullanıcıyı ekler; düğüm yeniden başlatılmadan birkaç saniye içinde hazır olur (`/readyz` 200; laboratuvarda yetkiden 6,8 sn sonra, `docs/m4-measurements.md` §11.2).

- **Betik önce gMSA'ya sertifikanın özel anahtarında okuma izni verir** ve bunu bir satırla yazar (`key      CORP\yanki$ :
  granted Read on …`; elle bir adım gerekmez). "Cannot grant … read access to the private key of certificate …" ile durursa
  henüz hiçbir şey kurulmamıştır: iletideki nedeni giderip komutu yineleyin; anahtarın dosyası yoksa (ör. donanım
  modülü) `docs/operations.md` §3, 2. adım.

- `-PublicUrl` kullanıcıların tarayıcıda açacağı adrestir, **portuyla birlikte** (yük dengeleyici yoksa 8443). Oturum çerezi
  yalnız bu kökenden kabul edilir; yanlışsa sayfa açılır ama kimse giriş yapamaz (§4.4).
- Güvenlik duvarı adımı 8443'ü Domain profilinde açar. 443 kullanmak isterseniz `-Urls https://+:443 -SkipFirewall` verip
  `.\deploy\windows\Set-YankiFirewall.ps1 -HttpsPort 443` çalıştırın; `-PublicUrl` portsuz olur. Medya düğümü aynı
  sunucudaysa 443'ü Yankı'ya vermek TURN/TLS için ikinci bir adres ister (§1 madde 9, seçenek b-i; §3.8). Yankı'yı 8443'te
  bırakmak ikinci adresi gereksiz kılar, ama o zaman kısıtlı ağdan Yankı'ya ulaşmak için ağ ekibinin 8443'e yol açması gerekir
  (seçenek b-ii): hangisi olacağı sahibin kararıdır.
- Servis **Automatic (Delayed Start)** başlar; kurtarma eylemleri 5 sn / 10 sn / 30 sn'dir ve **hata bayrağı** açıktır
  (§3.6).
- `-DataDir D:\YankiData` yapılandırmayı `D:\YankiData\appsettings.json`'a, logları `D:\YankiData\logs`'a, arama indeksini
  `D:\YankiData\index`'e koyar.

### 3.3 Arama rolü ve indeks diski

Arama rolü düğümün içinde çalışır; indeksini SQL'den kendisi kurar (ilk açılışta, mesaj azken saniyeler). Yer:
`Yanki:Search:IndexDirectory`, kurulumun ürettiği yapılandırmada `D:\YankiData\index`. Klasör korumalı bir ACL alır
(yalnız gMSA, SYSTEM ve Administrators). Ayrıntı: `docs/operations.md` §4.5.

**İndeksin bulunduğu birimi şifreleyin (BitLocker).** Nedeni: indeks dosyaları mesaj metnini düz olarak taşır. Silinen ya da
düzenlenen bir mesajın eski metni aramadan hemen düşer ama dosyalardan ancak indeksin o kesimi yeniden yazılınca çıkar; bu
en çok `Yanki:Search:DeletedTextMaxAgeHours` sürer (varsayılan 168 saat, §4.5 "Silinen metin"). Şifreleme diskin ya da
yedeğinin makineden ayrı okunmasına karşı korur; makinede yönetici olan birine karşı korumaz (ona ACL ve denetim kaydı
yanıt verir). SQL Server'ın veri dosyaları da aynı metni taşır: onları DBA kendi politikasıyla (TDE ya da BitLocker)
korur.

Durum: `& 'C:\Program Files\Yanki\yanki.exe' search status --data-dir D:\YankiData` ya da admin paneli → "Arama dizini".

### 3.4 Pilotta açılan seçenekler

Pilotun ayarlarını `D:\YankiData\appsettings.Local.json`'a yazın. Bu dosya `appsettings.json`'ın üstüne okunur ve kurulum
betiği ona hiç dokunmaz (`appsettings.json` `-Force` ile yeniden üretilebilir; `docs/configuration.md` §1):

```json
{
  "Yanki": {
    "Operations": { "LossAuditEnabled": true },
    "Identity": { "KeyRing": { "ProtectionDescriptor": "LOCAL=machine" } }
  }
}
```

| Anahtar | Varsayılan | Pilotta | Neden |
|---|---|---|---|
| `Yanki:Operations:LossAuditEnabled` | `false` | `true` | Kayıp denetimi; kapalıyken hiçbir yola iş eklemez (`docs/operations.md` §12.3). Açılışta bir kez okunur. Düğüm değeri her bağlantının açılışında tarayıcılara duyurur; tarayıcı denetimi yalnız açık düğümde koşar. |
| `Yanki:Identity:KeyRing:ProtectionDescriptor` | yok | `LOCAL=machine` | Kimlik sırlarının korunması; yoksa `doctor` `keyring` Error verir, OIDC kapalı kalır (§2). |

Değiştirmeyin, varsayılanı pilota uygundur: `Yanki:Chat:LossAuditRequestsPerDay` (`2000`, 1–1.000.000; kullanıcı başına
günlük özet isteği; web istemcisi kendine günde 1.000 ayırır), `Yanki:Operations:LossAuditRetentionDays` (`30`, 1–3.650;
pilot bir haftadır), `Yanki:Operations:ClientErrorRetentionDays` ve `MetricsRetentionDays` (`30`). İsteğe bağlı:
`Yanki:Teams:CreateRestrictedToAdmins` (`false`; `true` ise takımı yalnız kurum yöneticisi kurar). Bütün anahtarlar ve
aralıkları: `docs/configuration.md` "M3 seçenekleri".

Dosyayı yazdıktan sonra:

```powershell
& 'C:\Program Files\Yanki\yanki.exe' config validate --data-dir D:\YankiData   # aralık dışı değer: çıkış kodu 3
Restart-Service Yanki
Select-String -Path D:\YankiData\logs\yanki*.log -Pattern '"Id":3805' | Select-Object -Last 1   # "The loss audit is on"
```

`Restart-Service`, kimse bağlı değilken de yaklaşık 30 sn sürer: düğüm durmadan önce boşaltır (`Yanki:Server:DrainSeconds`,
§7) ve Windows PowerShell bu sürede "Waiting for service 'Yanki (Yanki)' to stop..." satırları basar (provada 31 sn). Arama
`yanki*.log` ile yapılır, tek bir dosya adıyla değil: bir günün logu birden çok dosyadadır (§6.4).

3805 satırı yoksa kayıp denetimi kapalıdır. Admin panelinin "Kayıp denetimi" ekranı da yanıtlayan düğüm için "kayıp
denetimi yanıtlayan düğümde açık" ya da "kapalı" der. Tarayıcılar seçeneği bağlantı açılırken öğrenir: hizmetin yeniden
başlatılması bağlantıları düşürür, yeniden bağlanan açık sekmeler de denetlemeye başlar; sayfayı yenilemek gerekmez.

### 3.5 Kimlik kaynağı, ilk yönetici, doğrulama

1. AD kaynağını ekleyin (yükseltilmiş yerel yönetici olarak): `docs/operations.md` §11.3, "İlk kaynak". Servisi yeniden
   başlatmak gerekmez; ilk eşitleme bir dakika içinde koşar.
2. Yönetici grubunun bir üyesi giriş yapınca kurum yöneticisidir (§11.4). Acil durumda: `yanki admin grant <upn> --data-dir
   D:\YankiData`.
3. Denetim:

```powershell
& 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir D:\YankiData   # Error satırı olmamalı (dosyasız pilotta iki M4 satırı Warning, aşağıda)
Invoke-WebRequest https://yanki.corp.example:8443/readyz -UseBasicParsing   # 200
sc.exe qfailureflag Yanki   # FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE
```

`doctor`'ın satırları `docs/operations.md` §9 ve §11.6'dadır. Medya düğümü yazılana dek (§3.7) `media-nodes` satırı da
Warning'dir ("No media node is configured"). **M4 yapısıyla iki satır daha vardır** ve dosya payı
yazılmamışken (dosyalar kapalı) bile görünür: `files-share` Warning ("ShareUnc is not set: files are off") ve
`files-scanner` Warning ("Files are off on this node … once a share is configured this is an error: No valid scanner proof
on this node … Run 'yanki doctor --prove-scanner'"); ikisi de dosyasız bir pilotta beklenir. Pilot dosyalarla yapılacaksa
pay §13.1'deki gibi yazılır: 3.2'deki komuta `-FileShare \<sunucu>\<pay>` eklenir (ya da sonradan `appsettings.json`'da
`Yanki:Files:ShareUnc`, ardından `Restart-Service Yanki`), sonra `doctor`'ın `files-share` satırı `serviceIdentity` ile OK
olmalıdır. Pay yazılınca, düğümün geçerli kanıtı yoksa `files-scanner` Error olur. Kanıt (`docs/operations.md` §14.2)
standart sınama metninin kendisidir (68 bayt, tek başına bütün arabellek); dosya sınırıyla ilgisi yoktur, sınır
yükseltilince düşmez. `worker` düğümü onu kendisi yapar ve yeniler (`Yanki:Files:ScannerProofAutomatic`, varsayılan açık;
sağlayıcının kimliği ya da sürümü değişince ve kanıt ömrünün sonuna yaklaşınca, hizmet yalnız açıldı diye değil); kurum
bunu kapatırsa adım her `worker` düğümünde `doctor --prove-scanner`'dır. Her kanıt dosya sunucusunun Defender günlüğünde
bir algılama bırakır: güvenlik ekibine önceden haber verin. **Laboratuvarda eski kural kanıt alamadı** (2026-12-08):
düğümün Defender'ı (platform 4.18.26100.4, motor 1.1.26100.4) sınama metnini dosya sınırı büyüklüğündeki arabelleğin
sonunda algılamadı, yalnız tek başına algıladı (`docs/m4-measurements.md` §10.3); kural bu yüzden değişti
(`docs/m4-plan.md`, `m4-files-av`). Yeni kuralla 2026-12-09'da kanıt geçerli oldu ve dosyalar "temiz" bitti (`docs/m4-measurements.md` §11.4). Geçerli kanıt yokken de düğüm her dosyayı kayıtlı sağlayıcıya verir: algılama dosyayı
zararlı bitirir, sağlayıcının hatası denemeler bitince "taranamadı", "bir şey bulunmadı" ise "taranmadı" bitirir
(`docs/operations.md` §14.5). Taranmadı durumundaki dosya ancak yönetici panelde "taranmadan indirilebilir"i açarsa
indirilir (K5). **Bunu açmadan önce bilin:** ayar açıkken kanıtı olmayan sağlayıcının algılamadığı zararlı bir dosya da
herkese indirilir.

### 3.6 Servis arızadan sonra geri gelir mi

Düğüm, bir arka plan hizmeti ya da mesh döngüsü çöktüğünde kendini durdurur ve **4** koduyla biter (`docs/operations.md`
§12.5). Windows kurtarma eylemlerini varsayılan olarak yalnız süreç çöktüğünde çalıştırır; bu bir çökme değildir. Bu
yüzden kurulum (betik de MSI de) servisin hata bayrağını açar: böyle biten servis (SCM'ye 1067 bildirir) 5 sn sonra yeniden başlar (sonra 10 sn,
30 sn; sayaç günde bir sıfırlanır). `Stop-Service` ile istenen durdurma 0 ile biter ve yeniden başlatılmaz; bu sürümden
beri açılmakta olan düğümde de (A2; laboratuvarda gerçek serviste görüldü, 2026-12-09).

Neyin kanıtlandığı:

| İddia | Nasıl kanıtlandı |
|---|---|
| Betik bayrağı ayarlar | Görüldü (2026-12-08, laboratuvar): `sc.exe qfailureflag Yanki` TRUE (`docs/m4-measurements.md` §9.2). |
| MSI bayrağı ayarlar | Görüldü (2026-12-08, laboratuvar): `sc.exe qfailureflag Yanki` TRUE (`docs/m4-measurements.md` §9.2). |
| Kurulu serviste bayrak açık, temiz durdurma yeniden başlatılmaz | Görüldü (2026-12-08, laboratuvarın sınama düğümü, Windows Server 2025): `Test-YankiInstall.ps1` (betik ve MSI yolu, yükseltme alt adımı dahil) ve `Test-Msi.ps1 -RehearseService`'in bütün denetimleri geçti; kılavuzun yoluyla kurulmuş tam açılmış düğümde `Stop-Service` 0 ile bitti, 20 sn sonra hâlâ durmuştu. **Açılmakta olan** düğüme verilen durdurma o gün düğümü 4 ile bitirdi ve SCM onu yeniden başlattı; düzeltildi, bir bütünleştirme testi açılışın üç anında sınar ve 2026-12-09'da kurulu serviste görüldü: 0, 3851 yok, yeniden başlatma yok (`docs/m4-measurements.md` §11.2). |
| Düğüm bilerek 4 koduyla düşer | Bu geliştirme makinesinde, düğüm sıradan bir süreç olarak `--set Yanki:Operations:FaultDrillAfterSeconds=3` ile çalıştırıldı: 3 sn sonra olay 3853 ve 3851 (`FaultDrillService`), çıkış kodu 4. Bir entegrasyon testi aynı yolu sınar. Laboratuvarda kurulu serviste de görüldü. |
| Kendini durduran servis yeniden başlatılır | Görüldü (2026-12-08, laboratuvar): üç tatbikatta (betik yolu, MSI yolu, kılavuzun yoluyla kurulmuş düğüm) SCM 1067'yi kaydetti, servis 5 sn sonra yeni bir süreçte yeniden çalıştı, log tatbikatı adlandırdı (`docs/m4-measurements.md` §9.2, §9.3). |

**Pilot düğümünde nasıl denetlenir.** Kurulumdan sonra `sc.exe qfailureflag Yanki` `TRUE`, `sc.exe qfailure Yanki` 5000, 10000
ve 30000 ms'lik üç `RESTART` göstermelidir (provada ikisi de böyleydi). Kendini durdurma yolu (kod 4) yalnız tatbikat
ayarıyla sınanır ve pilot düğümünde o ayar yapılmaz (A2). Yeniden başlatmayı pilot düğümünde görmek isterseniz bunu bakım
penceresinde çökme yoluyla, servisin kendi sürecini öldürerek yapın (adla öldürmek açık bir `yanki` komutunu, örneğin bir göçü,
de bitirir): `Stop-Process -Id (Get-CimInstance Win32_Service -Filter "Name='Yanki'").ProcessId -Force`. Sistem günlüğünde Service Control Manager'ın 7031'i
("... The following corrective action will be taken in 5000 milliseconds: Restart the service."), 5 sn sonra 7036 ("entered
the running state") görülür ve `/readyz` yeniden 200 olur (provada süreç öldürüldükten 6,9 sn sonra). Bu yolda 3851 ve 7023
yazılmaz (düğüm kendini durdurmadı); açık sekmeler bağlantının kopup döndüğünü görür.

Bir yeniden başlatma olduğunda iz şuradadır (laboratuvarda görülen gerçek satırlar, 2026-12-08):

- Düğüm logunda olay **3851** (JSON logda düzey `Fatal`, logging düzeyi adıyla Critical; hangi hizmetin düştüğünü adlandırır): *"The host stops because "FaultDrillService"
  failed; the process ends with exit code 4 so that the service manager restarts it."*
- Uygulama günlüğünde (kaynak `Yanki`) aynı metin, düzeyi Error. Bu sürümden beri olay numarası da düğümünkidir (3851);
  laboratuvardaki eski sürümde 62525 görünmüştü (`docs/operations.md` §12.5, "Uygulama günlüğünün olay numaraları").
- Sistem günlüğünde Service Control Manager'ın iki olayı, aynı saniyede: **7023** *"The Yanki service terminated with the
  following error: The process terminated unexpectedly."* ve **7031** *"The Yanki service terminated unexpectedly. It has
  done this 1 time(s). The following corrective action will be taken in 5000 milliseconds: Restart the service."*

Düğüm SCM'ye 1067 (ERROR_PROCESS_ABORTED) bildirir, çünkü SCM kodu bir Win32 hatasının metniyle yazar ve sürecin kodu 4
orada yanlış bir "dosya açılamıyor" metni olurdu; satırlar sebebi söylemez, sebep 3851'dedir (`docs/operations.md` §12.5).
3851'deki ad `FaultDrillService` ise tatbikat ayarı unutulmuştur: kaldırın.

### 3.7 Aramalar: medya düğümü (LiveKit)

Yankı §3.1–3.6'daki gibi kurulup hazır olduktan sonra. Medya düğümü yazılmamış bir Yankı'da aramalar duyurulmaz ve arama
işleri dinlenir; `doctor`'ın `media-nodes` satırı o zaman Warning'dir ("No media node is configured"). Ayrıntıların hepsi
`docs/operations.md` §4.2 "Medya düğümü"ndedir; burada pilotun yaptığı seçimler ve sıra vardır. Komutlar **yükseltilmiş
Windows PowerShell 5.1**'de çalışır (`Install-LiveKitService.ps1` PowerShell 7'yi reddeder). Örneklerde medya düğümünün adı
`media-01`, TURN adı `media-01.yanki.corp.example`'dır.

1. **Sertifika ve ad hazır olsun** (§1, madde 9; seçenek a'da bu adım atlanır): TURN adı medya düğümünün adresine çözülür;
   sertifika ve özel anahtarı PEM dosyalarıdır (yetkiliden gelen PFX bir kez PEM'e çevrilir; sertifika dosyası ara sertifikaları da taşır;
   `docs/operations.md` §3, "TURN/TLS sertifikası"). Dosyaları ör. `C:\Program Files\LiveKit\` altına koyun; o klasörü
   2. adımdaki `Get-LiveKit.ps1` açar, dosyaları 2. adımdan sonra, 3. adımdan önce koyun.
2. **İkiliyi alın ve hizmeti durmuş olarak kurun** (medya düğümünde, deponun kökünden):

   ```powershell
   .\deploy\livekit\Get-LiveKit.ps1          # 1.14.0, özeti iki kez denetlenir
   .\deploy\livekit\Install-LiveKitService.ps1 -ServiceAccount 'NT AUTHORITY\NetworkService' `
       -SignalRemoteAddress <Yankı sunucusunun adresi> -NoStart
   ```

   `-SignalRemoteAddress` TCP 7880'e (oda hizmeti ve sinyal vekili) kimin ulaşacağıdır: yalnız Yankı sunucusu; medya düğümü
   Yankı ile aynı sunucudaysa o sunucunun kendi adresi. İnternetsiz sunucuda iki betiğe de `-SourceDir <klasör>` verilir
   (`docs/operations.md` §4.2). İlk çalıştırma şablonu `C:\Program Files\LiveKit\livekit.yaml` olarak kopyalar ve
   doldurmanızı söyler; hizmeti durmuş olarak kaydeder ve altı güvenlik duvarı kuralını da şimdiden açar (provada böyle). **Depodaki `deploy\livekit\livekit.yaml`'ı hiçbir zaman doldurmayın**: o şablondur.
3. **`C:\Program Files\LiveKit\livekit.yaml`'ı doldurun** (dosya kısıtlıdır: yükseltilmiş bir düzenleyiciyle açılır). Her
   `"<...>"` yer tutucusu değişir, tırnaklar kalır:

   | Alan | Pilotta |
   |---|---|
   | `rtc.node_ip` | İstemcilerin medya düğümüne ulaştığı adres (ikinci adres verildiyse o) |
   | `rtc.udp_port` | Değiştirmeyin: `"7882-7897"` (P42) |
   | `turn.domain` | §1 madde 9'daki ad (ya da adres; sertifika onu taşımalıdır) |
   | `turn.cert_file`, `turn.key_file` | 1. adımdaki PEM dosyalarının yolları |
   | `turn.bind_addresses` | Yalnız ikinci adres verildiyse açın ve yalnız o adresi yazın (§3.8) |
   | `turn.allow_restricted_peer_cidrs` | `["<node_ip>/32"]`: bu satır olmadan TURN'den gelen hiçbir istemci medya alamaz |
   | `keys` | Bu düğümün anahtar adı ve en az 32 karakterlik sırrı (aşağıda) |
   | `webhook.api_key` | Aynı anahtar adı |
   | `webhook.urls` | `https://yanki.corp.example:8443/internal/livekit/webhook/media-01`: Yankı'nın `-PublicUrl`'i (portuyla) ve sonunda düğümün Yankı'daki adı |

   **Sertifikasız biçim (§1 madde 9, seçenek a).** Tablodan tek fark `turn` bölümündedir: `tls_port: 443` satırı
   `tls_port: 0` olur; `turn.domain`, `turn.cert_file` ve `turn.key_file` yer tutucu olarak kalır (LiveKit onları bu
   biçimde okumaz, kurulum betiği de `"<"` ile başlayanları atlar); `turn.allow_restricted_peer_cidrs` yine doldurulur
   (yer tutucuyla LiveKit başlamaz). **`turn.enabled` `true` kalır:** `false` yapılırsa LiveKit başlar, ama istemcilere kendi
   adresi yerine internetteki genel STUN sunucularını verir (`docs/m5-plan.md` T8). Betik TCP 443 kuralını bu biçimde de açar;
   arkasında dinleyen yoktur. *Denenen (2026-12-25):* 1.14.0 bu biçimdeki şablonu kabul etti ve başladı; bir geliştirme
   makinesinde, düz süreç olarak, yalnız `127.0.0.1`'de. *Denenmeyen:* bu biçimle hizmet kurulumu, gerçek bir ağda arama ve
   kabul testi (6. adımdaki test sertifika ister ve 443'ün dinlendiğini denetler: bu biçimi sınamaz). UDP'yi ve TCP 7881'i
   kesen bir ağın bu biçimde hiçbir yolu yoktur. Ayrıntı: `docs/operations.md` §4.2.

   Sırrı medya düğümünde üretin ve ekrana basmadan kendi profil klasörünüzdeki bir dosyaya yazın (profil klasörünü yalnız siz,
   SYSTEM ve yöneticiler okur; `C:\` altında yeni açılan bir klasörü ise makinenin bütün kullanıcıları okur). Dosya 5. adımda
   silinir:

   ```powershell
   $f = Join-Path $env:USERPROFILE 'media-01.secret'
   $b = New-Object byte[] 36; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
   [IO.File]::WriteAllText($f, [Convert]::ToBase64String($b))   # 48 karakter, boşluksuz
   ```

   Dosyanın içeriğini `keys` satırına sır olarak yapıştırın. Sır yalnız iki yerde durur: bu `livekit.yaml` ve Yankı'nın
   anahtar halkası; hiçbir belgeye, bilete ya da e-postaya yazılmaz.
4. **Hizmeti başlatın**: 2. adımdaki komutu `-NoStart` olmadan yeniden çalıştırın. Betik servis hesabına TURN dosyalarını okuma
   izni verir, özel anahtarı genel gruplara kapatır, altı güvenlik duvarı kuralını (medya kuralı `LiveKit - media (UDP
   7882-7897)` adıyla) günceller ve hizmeti başlatır; `turn.domain` `.local` ile bitiyorsa uyarır. Başlatma tutmazsa betik
   nedeni ve log klasörünü söyler; LiveKit başlangıç hatasını `%ProgramData%\Yanki\logs\livekit\livekit-service.out.log`'a
   tek satır olarak yazar (`docs/operations.md` §4.2, §8).
5. **Yankı'ya medya düğümünü yazın** (Yankı sunucusunda). `D:\YankiData\appsettings.Local.json`'a (§3.4) bir bölüm eklenir;
   `Url` medya düğümünün `api` düğümünden ulaşılan HTTP adresidir, istemciler onu görmez (`docs/configuration.md`
   "`Yanki:Media`"):

   ```json
   {
     "Yanki": {
       "Operations": { "LossAuditEnabled": true },
       "Identity": { "KeyRing": { "ProtectionDescriptor": "LOCAL=machine" } },
       "Media": { "Nodes": [ { "Name": "media-01", "Url": "http://media-01.corp.example:7880" } ] }
     }
   }
   ```

   Sonra, yükseltilmiş PowerShell'de:

   ```powershell
   & 'C:\Program Files\Yanki\yanki.exe' config validate --data-dir D:\YankiData
   $f = Join-Path $env:USERPROFILE 'media-01.secret'
   & 'C:\Program Files\Yanki\yanki.exe' media-node set-key media-01 --key-name <anahtar adı> `
       --secret-file $f --data-dir D:\YankiData
   Remove-Item $f
   Restart-Service Yanki                           # medya düğümü listesi açılışta okunur
   ```

   `set-key` sırrı ve anahtarın adını hiçbir çıktıya yazmaz; düğüm adı `Yanki:Media:Nodes`'ta yoksa reddeder (önce 5. adımın
   dosyası). Medya düğümü ayrı bir sunucudaysa sırrı ekranda göstermeyin ve elle yazmayın: dosyayı yukarıdaki komutlardan önce,
   Yankı sunucusunda, aynı hesapla bir uzak oturumdan kendi profil klasörünüze çekin ve medya düğümündekini silin; sonra
   yukarıdaki komutlar aynen çalışır:

   ```powershell
   $f = Join-Path $env:USERPROFILE 'media-01.secret'
   $s = New-PSSession -ComputerName media-01.corp.example
   $remote = Invoke-Command -Session $s { Join-Path $env:USERPROFILE 'media-01.secret' }
   Copy-Item -FromSession $s -Path $remote -Destination $f
   Invoke-Command -Session $s { param($p) Remove-Item -LiteralPath $p } -ArgumentList $remote
   Remove-PSSession $s
   ```

   (`set-key` `--secret-file` verilmezse sırrı konsolda, yazılırken göstermeden de ister: `docs/operations.md` §4.2
   "Anahtarlar ve değişimi"; ama bunun için sırrın bir yerde okunması gerekir.) Pilot boyunca anahtar değiştirilmez (A12).
6. **Denetleyin**:

   ```powershell
   & 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir D:\YankiData   # media-nodes satırı OK olmalı
   Invoke-WebRequest https://yanki.corp.example:8443/readyz -UseBasicParsing   # 200
   ```

   `media-nodes` OK der ki düğüm anahtarıyla yanıt veriyor, sürümü 1.14.0 ve webhook'u bu kümeye geliyor
   (`docs/operations.md` §20, "`yanki doctor` (`media-nodes`)"). Öteki sonuçlar ve pilot için anlamları:

   | `media-nodes` | Neden | Pilot için anlamı |
   |---|---|---|
   | Warning: "No media node is configured" | 5. adımın bölümü okunmadı | Aramalar 503; sohbet etkilenmez |
   | Error: "no key is set" | `set-key` yapılmadı | Aramalar kurulamaz |
   | Error: "its key cannot be read on this machine" | Anahtar halkası ya da SQL (aynı çıktının `keyring` ve `sql` satırları) | Aramalar kurulamaz |
   | Error: "refuses the key set for it" | Anahtarın adı ya da sırrı `livekit.yaml`'ın `keys`'indekiyle aynı değil | Aramalar kurulamaz |
   | Error: "does not answer the room service at …" (`unreachable`, `server_error`, `not_livekit`) | Hizmet çalışmıyor, `Url` yanlış (port 7880 değil, başka bir sunucu) ya da güvenlik duvarı 7880'i kesiyor | Aramalar 503; sohbet etkilenmez, `/readyz` 200 ve `Degraded` kalır (`docs/operations.md` §20, "Hazır olma") |
   | Warning: "runs LiveKit …, not the pinned 1.14.0" | Başka bir sürüm kurulmuş | Pilot yalnız sabitlenen sürümle yapılır: `Get-LiveKit.ps1`'i varsayılanıyla yeniden çalıştırın |
   | Warning: "No running api node received … webhook" | `webhook.urls` bu adresi ve düğüm adını göstermiyor, `webhook.api_key` girilen anahtar değil, ya da medya düğümü Yankı'nın sertifikasına güvenmiyor | Aramalar çalışır ama katılım ve ayrılışlar 30 sn'de bir mutabakatla görülür: pilottan önce düzeltin |

   Medya düğümü, Yankı'nın HTTPS sertifikasının zincirine kendisi güvenmelidir (Yankı ile aynı sunucuda olsa da): sertifikayı
   veren yetkilinin kökü o makinenin güvenilen köklerinde değilse LiveKit webhook'u reddeder ve son satır görülür
   (`docs/operations.md` §4.2, "Webhook"). Provada kök medya hizmeti başlamadan oradaydı: ilk `doctor` `webhook: received`
   dedi.

   Medya düğümünün kabul testi (`deploy\livekit\Test-LiveKitInstall.ps1`) hizmeti kurup kaldırır ve **yalnız atılabilir bir
   sanal makinede** çalışır (makinede LiveKit hizmeti, "LiveKit" güvenlik duvarı grubu ya da `livekit.yaml` olmamalıdır);
   pilot sunucusunda çalıştırmayın. Kurumun kendi Windows Server yapısını ve TURN sertifikasını önceden sınamak isteyen,
   pilot sunucusuyla aynı yapıdaki atılabilir bir makinede çalıştırır:

   ```powershell
   .\deploy\livekit\Test-LiveKitInstall.ps1 -AcknowledgeServiceInstall `
       -NodeIp <o makinenin adresi> -TurnDomain <adı> -CertFile <sertifika.pem> -KeyFile <anahtar.pem>
   ```

   Her adımda PASS/FAIL basar, ilk başarısızlıkta 1 ile biter; ne sınadığı `docs/operations.md` §4.2 "Kabul testi"ndedir.
   Laboratuvarda 1.14.0 ile bütün denetimler geçti (`docs/livekit-windows-spike.md` §1.9). Test `rtc.udp_port`'un bütün
   aralığını port port okur: işlemci başına bir portun bağlı olduğunu, medya kuralının aralığın her portunu açtığını ve hiçbir
   gelen engelleme kuralının aralıktan bir portu kapatmadığını (kapatan kuralı adıyla söyler; `docs/m5-measurements.md` §16).
   Güvenlik duvarını etkin ilke deposundan okur: etki alanının grup ilkesindeki bir engelleme kuralını ve yerel kuralları
   kapatan bir ilkeyi (`AllowLocalFirewallRules`) de görür.
7. **İlk gerçek arama**: iki katılımcı bilgisayarından (biri masaüstü uygulaması, biri tarayıcı) bire bir arama, sonra üç
   kişilik bir toplantı ve bir ekran paylaşımı. Görüntü ve ses iki yönde gelmeli; gelmiyorsa önce `rtc.node_ip`'e ve ağ
   ekibinin açtığı portlara bakın ("bağlandı, medya yok"un en sık nedeni, şablonun kendi notu).

### 3.8 Kısıtlı ağ için TURN/TLS (§1 madde 9, seçenek b)

1. **Ad ve DNS**: TURN adı için medya düğümünün adresini gösteren bir A kaydı, `.local` ile bitmeyen bir bölgede. Ad yerine
   adres de olabilir; o zaman sertifikanın SAN'ında o adres bulunur (`docs/operations.md` §3).
2. **443 boş mu**: medya düğümünde `Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue` hiçbir
   şey göstermemeli (TURN/TLS düğümün adresinde 443'te dinler; LiveKit istemcilere her zaman `turns:<turn.domain>:443` verir,
   `docs/operations.md` §4.3). Yankı aynı sunucuda ve 8443'teyse (seçenek b-ii) 443 boştur.
3. **Seçenek b-i'de ikinci adres**: Yankı aynı sunucuda 443'te dinliyorsa sunucuya ikinci bir adres verilir (ağ ekibinin işi);
   `rtc.node_ip`, TURN adının A kaydı ve `turn.allow_restricted_peer_cidrs` o adresi gösterir, `turn.bind_addresses` yalnız
   onu listeler (`docs/operations.md` §4.2 "Medya düğümü Yankı ile aynı sunucudaysa"). Bu biçim laboratuvarda denenmedi:
   `-Urls https://+:443` sunucunun bütün adreslerini ister, ikinci adresin 443'ünü TURN'e bırakmak için Yankı'nın yalnız
   birinci adresle (`-Urls https://<birinci adres>:443`) kurulması gerekebilir; ilk gerçek aramadan önce 5. adımla sınayın.
4. **Ağ yolu**: kısıtlı ağdan medya düğümünün TURN adresindeki (b-i'de ikinci adresin) TCP 443'üne ve Yankı'nın portuna
   (b-i'de 443, b-ii'de 8443) izin. Medya düğümündeki Windows Güvenlik Duvarı'nda `LiveKit - TURN over TLS (TCP 443)`
   kuralını betik zaten açar; Yankı'nın portunun kuralı §3.2'dekidir.
5. **Sınama**: yalnız 443'e çıkabilen bir istemciden (kısıtlı ağdaki gerçek bir bilgisayar) bir aramaya katılın. Görüntü ve ses
   gelmeli. Yolu görmek için Edge'de aynı anda `edge://webrtc-internals` açılır: seçilen aday çifti `relay` türünde ve TLS
   üzerindendir. Görüntü gelmiyorsa sertifikanın zincirine ve istemcinin o köke güvenip güvenmediğine bakın (güvenilmeyen kökte
   TURN/TLS adayı hiç oluşmaz; `docs/operations.md` §3, "Yetkili").
6. **Yenileme**: süresi dolan sertifika yalnız TURN/TLS yolunu sessizce kapatır. Yeni dosyaları aynı adla koyup
   `Install-LiveKitService.ps1`'i aynı parametrelerle yeniden çalıştırın; bu, medya düğümündeki süren aramaları keser: mesai
   dışında (`docs/operations.md` §3, "Yenileme"). Bitiş tarihini yetkilinin kendi araçlarıyla izleyin; pilot haftasının
   içinde dolmamalıdır.

## 4. İlk oturum açma

1. Bir katılımcı bilgisayarından `https://yanki.corp.example:8443/` açılır. Etki alanı üyesi bilgisayarda ve §2'deki ilke
   varsa giriş sessizdir; değilse giriş sayfası Windows girişi düğmesini, formu ve (varsa) ADFS düğmesini gösterir.
2. Gerçek tarayıcıda giriş denemesinin kontrol listesi: `clients/apps/web/e2e/lab-signin.md`. Pilot gününden önce en az
   bir kez, katılımcıların bilgisayar tipinde ve seçilen tarayıcılarda baştan sona yürütün.

Başarısız olursa:

| Belirti | Bakılacak yer |
|---|---|
| Sayfa açılmıyor | DNS, güvenlik duvarı (8443), `readyz`; `D:\YankiData\logs\yanki-startup.log` ve Uygulama günlüğü (kaynak `Yanki`) |
| Sayfa açılıyor, giriş sonrası yine giriş sayfası | `Yanki:Server:PublicUrl` tarayıcının adres çubuğundakiyle (şema, ad, port) birebir aynı mı (`docs/operations.md` §4.4) |
| Kimlik istemi çıkıyor ya da sessiz giriş olmuyor | Tarayıcı ilkesi (§2), SPN (`setspn -Q HTTP/yanki.corp.example`), adla bağlanıldı mı (IP ile giriş NTLM'e düşer ve reddedilir: §11.1) |
| Form "kullanıcı adı ya da parola" diyor | Kullanıcı eşitlendi mi (admin paneli → "Kimlik kaynakları"), hesap AD'de etkin mi; `docs/identity-signin.md` "LDAP formu" |
| ADFS'ten `/signin?error=<kod>` ile dönüyor | Kodun anlamı: `docs/identity-oidc.md` "Tarayıcıda hata kodları"; nedeni düğüm logunda |
| Giriş oluyor, admin paneli "yetki" diyor | Kullanıcı yönetici grubunda mı; grup değişikliği bir sonraki eşitlemede yansır (§11.4) |
| Arama düğmesi hiç yok | Medya düğümü yazılmamış ya da Yankı yeniden başlatılmamış (§3.7, 5. adım); sekme yeni yüklenmeli (aramalar bağlantı açılışında duyurulur) |
| Arama başlamıyor ya da hata veriyor, sohbet çalışıyor | `doctor`'ın `media-nodes` satırı (§3.7, 6. adım); admin paneli → **Medya düğümleri** sağlıksızlığın nedenini bir cümleyle söyler |
| Arama kuruluyor, ses ve görüntü gelmiyor | Medya portları (§2, "Ağ ekibinden istek"), `rtc.node_ip`; kısıtlı ağdaysa §3.8 |

### 4.1 Masaüstü uygulaması (katılımcı bilgisayarları)

Paket (`Yanki.Desktop-<sürüm>.msi`) ve nasıl üretildiği: `docs/operations.md` §17.7. Ön koşul WebView2 Runtime'dır
(§17.3); kamera, mikrofon ve ekran paylaşımı kuralları onun **130.0.2903.40 ya da yenisini** ister (`docs/operations.md`
§16, "Kamera, mikrofon ve ekran paylaşımı"; Windows 11 ve güncel Windows 10'da vardır). Sunucunun sertifikasını veren kökün
istemcide güvenilen kökler arasında olması gerekir (§17.2).

M4'ün adlı sapmasını göstermek için (§1, madde 10) katılımcı paketi **kendi oturumunda, yönetici olmadan** kurar:

```powershell
msiexec /i Yanki.Desktop-<sürüm>.msi /qn SERVER_URL=https://yanki.corp.example:8443
```

Bu kullanıcı kapsamıdır: UAC sorusu çıkmamalı, uygulama `%LOCALAPPDATA%\Programs\Yanki\Desktop`'a kurulur ve Başlat
menüsünde "Yankı" olarak görünür (`docs/operations.md` §17.1). Windows Server'da standart kullanıcının bu kurulumu 1625 ile
reddedilir: gösterim istemci Windows'unda yapılır. Uygulamanın kendini güncellemesi için sunucuda güncelleme anahtarı ve
yayımlanmış bir sürüm gerekir (`docs/operations.md` §15). Pilot haftasında bir güncelleme yayımlanır (§1, madde 10;
adımlar `docs/operations.md` §15.2): aynı standart kullanıcı onu yükseltme istemi olmadan almalıdır, görülenler §6.7'ye
yazılır. Gerçek zil bildirimi yalnız Başlat menüsünden açılan kurulu uygulamada görünür (kısayol uygulamanın
kimliğini taşır; `clients/apps/desktop/README.md`, "Kişinin ekranında beş dakika").

## 5. Katılımcılara söylenecekler

Aşağıdaki metin pilot başlamadan katılımcılara gönderilebilir (yeri ve tarayıcıları doldurun):

> **Yankı pilotu.** Bir hafta boyunca ekip içi yazışmayı Yankı'da yapacağız: `https://yanki.corp.example:8443/`.
> Tarayıcı: <Edge ya da Chrome>. Şirket bilgisayarınızda giriş kendiliğinden olur; olmazsa şirket hesabınızla girin.
>
> - **Yöneticiler ne görür, ne görmez.** Yönetim paneli mesaj içeriğini, yanıtları, tepkileri, kimin neyi okuduğunu ve
>   özel kanalların üye listesini **göstermez**. Kurum yöneticisi özel kanalların adını, sahibini ve üye sayısını görür;
>   kanalı arşivleyebilir, birini kanaldan çıkarabilir ve kendisine bağlantısı verilen bir mesajı kaldırabilir. Her
>   yönetim işlemi silinmeyen bir denetim kaydına yazılır. Mesajlar sunucuda ve veritabanında saklanır; sunucuya ve
>   veritabanına erişimi olan sistem yöneticileri ürünün dışından onlara teknik olarak erişebilir.
> - **Pilot ölçümü.** Uygulama günde birkaç kez, kendi elindeki mesajların sunucudakilerle aynı olduğunu bir özetle
>   denetler. Sunucuya giden yalnız özettir ve sayılardır (kaç konuşma denetlendi, kaç uyuşmazlık); mesaj metni gitmez.
>   Hata olduğunda uygulama ayıklanmış bir hata raporu gönderir (mesaj metni, parola, belirteç içermez).
> - **Bir seferde bir sekme.** Yankı bir tarayıcıda aynı anda yalnız bir sekmede çalışır. İkinci sekme "Yankı başka bir
>   sekmede açık" der; "Burada kullan" derseniz öteki sekme beklemeye geçer.
> - **Bilgisayarınızdaki veriler.** Tarayıcı mesajları hızlı açılış için bilgisayarınızda saklar. "Oturumu kapat"
>   dediğinizde ya da oturumunuz yönetici tarafından kapatıldığında silinir. Oturum süresi dolarsa veriler siz yeniden
>   girene kadar durur: ortak bir bilgisayar kullanıyorsanız işiniz bitince oturumu kapatın.
> - **Yeni sürüm.** Pilot sırasında sunucu güncellenebilir. Bağlantı birkaç saniye kopar; yazdıklarınız bekler ve bağlantı
>   dönünce gider. Uygulama "sayfayı yeniden yükle" derse yükleyin.
> - **Sorun olursa.** Saati, ne yaptığınızı ve ekranda yazanı <sorumlu kişi>'ye yazın. Mesaj içeriğini paylaşmanız
>   gerekmez.

Aramalar ve toplantılar için aynı mailin ikinci yarısı:

> **Aramalar ve toplantılar.** Yankı'da sesli ve görüntülü arama, toplantı ve ekran paylaşımı da var. Tarayıcıda
> (<Edge ya da Chrome>) ya da masaüstü uygulamasında çalışır.
>
> - **Kulaklık kullanın.** Tarayıcı yankıyı bastırır, ama kulaklıkla ses ikiniz için de daha temiz olur.
> - **Kamera ve mikrofon izni.** Tarayıcı ilk aramada mikrofon, kamerayı ilk açtığınızda kamera için izin ister: "İzin
>   ver" deyin. "Kameraya henüz izin verilmedi" yazısı bir arıza değildir: kamerayı açınca izin sorulur. Yanlışlıkla
>   engellediyseniz adres çubuğundaki kilit simgesinden kamera ve mikrofona izin verin. Masaüstü uygulaması izin sormaz.
>   Uygulama "Windows kameraya (ya da mikrofona) erişimi engelliyor" derse: Windows Ayarları > Gizlilik ve güvenlik >
>   Kamera (ya da Mikrofon); oradaki erişimi ve "masaüstü uygulamalarının erişmesine izin ver"i açın.
> - **Mikrofon ya da kamera değiştirmek.** Aramadayken "Diğer işlemler" menüsünden seçersiniz. Seçtiğiniz aygıt açılamazsa
>   (çoğu kez başka bir program kullanıyordur) Yankı bunu yazar ve önceki aygıtla devam eder; o programı kapatıp "Yeniden
>   dene"ye basın. Aramada kullandığınız aygıtı çıkarırsanız mikrofon (ya da kamera) kapanır ve ekranda yazar: düğmesine
>   yeniden basınca sistemin varsayılan aygıtı açılır. Menüde işaretli olan, o an kullanılandır.
> - **Arama nasıl çalar.** Birebir konuşmada ve en çok sekiz kişilik grupta herkes aranır; zil 30 saniye çalar.
>   Daha büyük grupta ve kanalda kimse aranmaz: konuşmanın üstünde "toplantı sürüyor" bandı ve "Katıl" düğmesi görünür. Başka
>   bir aramadayken gelen arama zil çalmaz, sessizce görünür; cevapsız arama konuşmada bir kart olarak kalır. Bir aramaya aynı
>   anda tek cihazla katılırsınız: başka cihazınızdan katılırsanız arama oraya geçer.
> - **Bir aramadayken başka bir arama.** Başka bir konuşmada arama ya da toplantı başlatmak, katılmak ya da geri aramak
>   isterseniz Yankı önce sorar: "Ondan ayrılıp ..." Vazgeçerseniz aramanız sürer. Gelen aramanın kutusunda "Yanıtla"ya
>   basarsanız sormadan geçersiniz: önceki aramadan ayrılırsınız, birebir ise o arama karşınızdaki için de biter.
> - **Masaüstü uygulamasında.** Pencere önde ise arama pencerede çalar. Pencere küçültülmüş, tepside ya da arkadaysa
>   Windows'un köşesinde **Yanıtla** ve **Reddet** düğmeli bir arama bildirimi çıkar; pencere kendiliğinden öne gelmez.
>   Windows'ta "Rahatsız etmeyin" açıksa bildirim ekrana gelmeyip bildirim merkezine düşebilir: aramaların yine görünmesi
>   için Ayarlar > Sistem > Bildirimler'deki öncelik ayarlarında "Aramalar ve anımsatıcılar"ı seçin.
> - **Tarayıcıda.** Arama yalnız açık bir Yankı sekmesi varken çalar. Sekmeyi açtıktan sonra içine bir kez tıklayın: tarayıcı,
>   hiç tıklanmamış bir sekmede zilin sesini çalmaz (zil yine ekranda görünür). Edge'in kullanılmayan sekmeleri
>   "uyutması" o sekmenin çalmasını da durdurur; Yankı sekmesi uyumuşsa arama gelmez. Gelen aramaya klavyeyle
>   Ctrl+Shift+Boşluk ile ulaşırsınız.
> - **Toplantılar.** Bir grubun ya da kanalın başlığındaki "Toplantı başlat" düğmesiyle toplantı başlatabilirsiniz. Kimse
>   çaldırılmaz: bildirimleri açık, o konuşmanın bildirim düzeyi "bütün mesajlar" olan ve konuşmaya o an bakmayan üyelere
>   "... toplantı başlattı" bildirimi bir kez gelir; tıklayınca konuşma açılır, banttan katılırlar. Acele birini çağırıyorsanız
>   ayrıca yazın. Birebir konuşmada bu düğme yoktur, yalnız "Arama başlat (çaldır)" vardır. Konuşmaya bağlı olmayan bir toplantı için sohbet
>   listesinin üstündeki "Yeni sohbet"e, açılan sayfada "Toplantı başlat"a, sonra "Toplantıyı başlat"a basın; toplantıya
>   girince "Toplantı bağlantısını kopyala" ile bağlantıyı alıp istediğiniz kişilere yazın. Bağlantıyla yalnız şirket hesabıyla oturum açmış kişiler katılır; şirket dışından misafir katılamaz. Toplantıya
>   girmeden önce kameranızı ve mikrofonunuzu deneyebilirsiniz. Ekranda aynı anda en çok on altı kişinin görüntüsü
>   görünür, fazlası sonraki sayfadadır; herkesin sesi duyulur. Toplantıyı başlatan kişi birini susturabilir (sesinizi
>   yalnız siz açarsınız), toplantıdan çıkarabilir ya da toplantıyı herkes için bitirebilir.
> - **Webinar.** İzleyici olarak katıldıysanız toplantıyı görür ve duyarsınız; mikrofonunuz ve kameranız açılmaz, ekran
>   paylaşamazsınız. Toplantının sahibi sizi konuşmacı (ortak sahip) yapabilir.
> - **Ekran paylaşımı.** "Ekran paylaşımı" düğmesi toplantılardadır; birebir aramada ve dört kişiye kadar olan grup aramasında
>   yoktur (aramaya beşinci kişi katılınca çıkar). Tek bir kişiye ekranınızı göstermek için yukarıdaki gibi "Yeni sohbet"ten
>   bir toplantı başlatın ve bağlantısını ona yazın. Aynı anda tek kişi paylaşır. "Ekran paylaşımı"na basınca tarayıcının (masaüstü uygulamasında Windows'un web
>   görünümünün) kendi seçicisi açılır: bir sekme, bir pencere ya da bütün ekran seçersiniz. Bitirmek için Yankı'daki
>   düğmeye ya da tarayıcının "paylaşmayı durdur"una basın. Paylaştığınız pencerede başkasının görmemesi gereken bir şey
>   olmasın.
> - **Bağlantınız koparsa.** Yankı sizi 45 saniye bekler ve kendisi yeniden bağlanır; birebir aramada karşınızdaki
>   "bağlantısı koptu, geri dönmesi bekleniyor" görür. Arama sırasında sayfayı yenilerseniz (F5) arama kendiliğinden geri
>   gelir: mikrofonunuz yenilemeden önceki gibidir, kameranız kapalıdır (yeniden açın). Sekmeyi kapatmak aramadan
>   çıkmak değildir: karşınız bağlantınızın koptuğunu görür ve arama (toplantıda sizin yeriniz) ancak yaklaşık bir dakika
>   sonra biter. Aramadan çıkmak için kapat düğmesini kullanın. Bir toplantıda ya da grup aramasında bir iki dakika
>   kopuk kalırsanız (örneğin bilgisayar uyuduysa) yeriniz boşalır, ama arama ötekilerle sürer. Döndüğünüzde
>   "Bağlantınız koptuğu için aramadan çıktınız; arama sürüyor." yazar: "Yeniden katıl"a basın. Mikrofonunuz kapalı
>   gelir, konuşacaksanız açın.
> - **Masaüstü uygulaması çökerse.** Pencere bir iki saniyede kendiliğinden geri gelir, ama aramaya kendiliğinden dönmez:
>   konuşmanın üstündeki banttan ("Buraya taşı") yeniden katılın; bağlantıyla girdiğiniz bir toplantıya bağlantıyı yeniden
>   açarak dönersiniz. Bunu <sorumlu kişi>'ye de söyleyin.
> - **Uygulamayı kapatırken.** Arama sürerken tepsiden "Çık" bir kez "Aramadasınız; ayrılıp çıkılsın mı?" diye sorar.
> - **Bildirimler.** Mesaj, cevapsız arama ve başlayan toplantı bildirimleri siz açana kadar **kapalıdır**. İlk girişinizde açın: sol şeritte
>   **Ayarlar** → "Bildirimler" → "Masaüstü bildirimlerini göster". Tarayıcı bildirim için izin isteyince izin verin;
>   vermezseniz anahtar açılmaz (engellediyseniz önce tarayıcının site ayarlarından bildirimlere izin verin). Masaüstü
>   uygulaması izin sormaz, ama anahtarı orada da açın: kapalıyken uygulama yalnız gelen aramayı bildirir, mesajları,
>   cevapsız aramaları ve başlayan toplantıları bildirmez. Tarayıcıda, sekme arkadayken gelen aramanın bildirimi de bu anahtara bağlıdır. Seçim
>   kullandığınız her tarayıcıda ve masaüstü uygulamasında ayrı saklanır: her birinde bir kez açın.
>   Pilotta Yankı yalnız açıkken haber verir: masaüstü uygulaması ve tarayıcı sekmesi kapalıyken mesaj,
>   arama ya da cevapsız arama bildirimi gelmez. Aramaların size ulaşmasını istiyorsanız masaüstü uygulamasını açık tutun
>   (pencereyi kapatmak onu tepside bırakır).
> - **Bir arama kötü giderse.** <sorumlu kişi>'ye şunları yazın: saat (dakikasıyla), aramada kimler vardı, masaüstü
>   uygulaması mı tarayıcı mı, nereden bağlandınız (ofis, ev, VPN), ne gördünüz ve ne duydunuz (donan görüntü, kesilen
>   ses, yankı, "bağlantı koptu"). Konuşmanın içeriği gerekmez.

**Push kapalı (paragrafın sorumlu için okunuşu).** Push pilotta kapalıdır (A5; `docs/m5-plan.md` K4): sunucu tarayıcı
üreticilerinin push hizmetlerine hiçbir istek atmaz, web uygulaması push'a abone olmaz. Katılımcı için anlamı yukarıdaki
"Bildirimler" maddesidir: sekme açıkken tarayıcı ve masaüstü uygulaması, kişi Ayarlar'da "Masaüstü bildirimlerini göster"i
açtıysa haber verir (varsayılan kapalıdır ve yönetici başkası için açamaz; masaüstü uygulamasının gelen arama bildirimi bu
anahtara bağlı değildir), ikisi de kapalıyken hiçbir şey gelmez;
güvenilir çalan istemci masaüstü uygulamasıdır (K5). Push'u açmak sahibin kararıdır ve kendi bölümü vardır
(`docs/operations.md` §19, aktarıcı §21).

**BT'nin tarayıcı için yapabilecekleri** (isteğe bağlı; sahibin ve BT'nin kararı): Edge'de Yankı'nın adresini uyuyan
sekmelerden çıkarmak (`SleepingTabsBlockedForUrls`) ve o adreste zil sesine kendiliğinden izin vermek
(`AutoplayAllowlist`). İlkelerin yeri, değeri, Chrome karşılıkları ve ürünün uyuyan sekmede ve sesi reddedilen sekmede ne
yaptığı `docs/operations.md` §22.1 ve §22.2'dedir. Hiçbiri doğrulanmadı: açılırsa §6.7'deki ses maddesi bununla ve onsuz
ayrı yazılır. Ses için ağda DSCP işaretlemesi (`docs/operations.md` §22.4) pilotta gerekmez ve ölçülmedi.

## 6. Haftanın günlük işi

### 6.1 Rapor ne zaman ve nerede okunur

Kayıp denetiminin günleri **UTC günüdür**: Türkiye saatiyle 03:00'ten ertesi gün 03:00'e. Bir günün raporu 03:00'ten sonra,
o gün açık kalan sekmelerin son denetimlerine zaman tanımak için sabah iş başında okunur.

**Hangi satır hangi günün mesajlarını kanıtlar.** Bir oturum UTC gününde bir kez, günün ilk fırsatında denetler ve son
denetiminden beri değişen konuşmaları sınar (aşağıda). D gününün satırındaki **uyuşmazlık** sonucu bu yüzden en çok D−1'in
mesajları içindir; D'de denetimden sonra yazılanlar D+1'in satırında sınanır (oturum D+1'de hiç açılmazsa, açıldığı ilk günün
satırında). Örnek: 9 Aralık sabahı okunan 8 Aralık satırı 7 Aralık'ın mesajlarını kanıtlar, 8 Aralık'ınkileri 9 Aralık'ın
satırı. "Kalıcı hatalı işlem" ve "Tamamlanmadı" ise satırın kendi gününü anlatır. Kayda bir günün "mesaj kaybı yok"
sonucunu ertesi günün satırından yazın. Pilotun ilk gününün satırı başlangıç çizgisidir; son günün mesajlarını ancak ertesi
günün satırı kanıtlar: **o satır okunmadan pilot kapatılmaz** (§9, 1. adım). Oturumunu kapatan kişinin yerel verileri silindiği
için son denetiminden sonraki mesajları sınanmadan kalır.

Admin paneli: sol şeritte **Yönetim** → **Kayıp denetimi**. "Gün (UTC)" alanında dünü seçin. Ekran şunları gösterir:

- "<gün>: kayıp denetimi yanıtlayan düğümde açık." **"kapalı" yazıyorsa o günün kanıtı yoktur** (§3.4).
- "Yüklenen N satırın M tanesi günü başarısız yapıyor." M, Sonucu "Tamamlanmadı", "Uyuşmazlık" ya da "Kalıcı hatalı işlem"
  olan satırların toplamıdır (§6.2). Bu sayı **yalnız yüklenmiş satırları** sayar: "Listenin sonu" yazana kadar
  "Sonraki sayfa"ya basın (20 kişide genellikle tek sayfadır; sayfa 200 satırdır).
- Satır başına (oturum başına bir satır; aynı kişinin iki tarayıcısı ya da iki girişi iki satırdır): **Sonuç**, kullanıcı,
  oturum, platform, sürüm, ilk görülme, son denetim, denetimler / özet istekleri, denetlenen konuşma, **uyuşmazlık**, **kalıcı
  hatalı işlem**. Sonuç "Tamam" ise satır temizdir; öteki üç değer ("Tamamlanmadı", "Uyuşmazlık", "Kalıcı hatalı işlem")
  günü başarısız yapar (§6.2). Saatler tarayıcının saat dilimindedir (ekranın üstünde yazar); gün UTC günüdür. Provada
  web oturumlarının satırında Platform "unknown", Sürüm "—" göründü, sonradan düzeltildi (A13; yükseltmeden önce açılmış
  oturumların o günkü satırında düzeltme görünmez, §7).
- **Platform tarayıcıyı masaüstünden ayırır:** tarayıcı sekmesinin oturumu "web", masaüstü uygulamasınınki "windows"tur;
  İstemci hataları ekranı da aynı değeri gösterir. Bu ayrımı getiren sürümden önce yüklenmiş bir masaüstü sayfası yeniden
  yüklenene kadar "web" der. Sürüm ikisinde de web uygulamasınınkidir; masaüstü uygulamasının kendi sürümü sunucuya
  bildirilmez, katılımcının `shell.jsonl` dosyasındadır (§6.4). Kullanıcının oturum listesi (**Yönetim → Oturumlar**)
  platform göstermez, yalnız tarayıcı bilgisini gösterir; masaüstü uygulamasınınki Edge'inki gibidir
  (laboratuvarda 2026-12-25'te görüldü), bu ekrana bakarak ayırt etmeyin.
- **Platformu ve sürümü yalnız biten bir denetimin bildirimi getirir:** o gün hiç denetim bitirmemiş oturumun satırı (Sonuç
  "Tamamlanmadı") tarayıcıda da masaüstünde de Platform "unknown", Sürüm "—" gösterir; bu, eski sürüm ya da geri gelmiş bir
  kusur demek değildir. Hangisi olduğunu katılımcıya sorun; o kişinin o günkü İstemci hataları satırlarının platformu ipucu
  verir (satır oturumu değil kişiyi gösterir).

Satırı o oturumun o günkü ilk başarılı eşitlemesi (ya da ilk denetimi) doğurur. O gün hiç bağlanmayan kişinin satırı yoktur;
bu bir eksik değildir.

Web uygulaması denetimi kendisi başlatır; kullanıcı bir şey yapmaz. Oturum sunucunun sohbet listesini aldıktan 1–3 sn sonra
(açılış ekranını geciktirmez), oturum başına UTC gününde bir kez: aynı gün yeniden yüklenen sayfa ya da ikinci sekme yeniden
denetlemez. Açık kalan sekme ertesi UTC gününün ilk saatinde (00:05–01:05 UTC, Türkiye saatiyle 03:05–04:05) yeniden denetler;
bilgisayar uyuyorsa uyandığında. Bağlantı yokken beklemez, bağlantı dönünce denetler; bildirimi sunucuya ulaşmayan ya da bir konuşmayı karara bağlayamayan denetim
1, 2, 4 … dakikalık, en çok bir saatlik aralarla yeniden denenir; tamamlanan bir denetimden ya da yeniden yüklenen sayfadan sonra
aralar 1 dakikadan başlar. Sunucu özet isteğini bütçe yüzünden geri çevirdiyse (`429`) açık sayfa, sunucunun söylediği süre
(söylemediyse bir saat) dolmadan yeniden denetlemez. UTC gece yarısından hemen önce açılan oturum denetimi gece yarısından önce
bitirmeye çalışır. Denetim yalnız son denetimden beri değişen konuşmalara özet ister (elli konuşmalı biri için sıradan bir
günde birkaç on istek, sunucunun kişi başına günlük 2.000 bütçesinin çok altında). O gün denetim bittikten sonra kalıcı hatalı
gönderimlerin sayısı değişirse (bir gönderim sonradan kalıcı hataya düşer ya da kullanıcı birini yeniden dener veya siler)
sekme 30 sn sonra yeniden denetler; satır o günün son denetiminin sayısını gösterir.

### 6.2 Başarısız gün (§1.3 madde 8)

Bir gün şu durumların **herhangi birinde** başarısızdır:

1. Ekran o gün için "kapalı" diyor.
2. Bir satırın Sonucu **"Tamamlanmadı"**: o oturum o gün hiç denetim bitirmedi ya da bitirdiğini bildiremedi. Üçüncü bir neden daha vardır: istemci
   bir fark gördü ama karara bağlayamadı (farkı açıklayacak eşitleme ya da yeniden sorulan özet başarısız oldu), ya da çok işlek
   bir konuşmada her özet yanıtı yoldayken bir düzenleme, tepki ya da silme geldi ve hiçbir yanıt karşılaştırılamadı; karara
   bağlanana kadar denetim bitmiş sayılmaz. Bu bir kayıp olabilir: yalnız bildirim sorunu aramayın. Aynı oturum o gün İstemci
   hataları ekranına `audit_mismatch` de yazmışsa bulunmuş bir uyuşmazlık vardır, satır yalnız başka bir konuşma karara
   bağlanmadığı için "Tamamlanmadı"dır: 3. maddedeki gibi davranın. Uyuşmazlık raporu sunucuya ulaşmayan (geri çevrilen) oturum
   da, biri ulaşana kadar "Tamamlanmadı" görünür. Aynı fark ertesi gün yeniden yazılabilir. Birkaç saniye
   yaşamış bir oturum da sayılır (sohbet listesi geldikten sonraki 1–3 sn dolmadan kapanan sekme denetlemez): çıkış kriteri
   ancak eksiksiz kapsamayla kapanır. Böyle bir satırda "Son denetim" boştur; "İlk görülme" oturumun o günkü ilk eşitlemesidir ve oturumun ne
   kadar yaşadığını söylemez. Bütün gün açık kalmış ama bağlantısı hiç dönmemiş bir sekme de, birkaç saniyelik bir sekme de
   böyle görünür; satırı "kısa ömürlü" diye geçmeyin, araştırın.
   Ürün bir oturumun o günkü etkinliğini başka bir yerde göstermez (düğüm logu oturum başına satır yazmaz). Bakılacaklar:
   **Yönetim → Oturumlar**'da kullanıcıyı arayın (oturum hâlâ etkinse "Açılış" zamanı ve tarayıcısı görünür), aynı oturumun
   İstemci hataları ekranındaki raporları ve kullanıcının kendisi (o gün sekme açık mıydı, ne kadar).
3. Sonuç **"Uyuşmazlık"** (Uyuşmazlık sütunu > 0): istemcinin elindeki mesajlar sunucudakilerle tutmadı. Bu, kayıp şüphesidir; o gün
   §6.4'teki her şeyi toplayın. Tutmayan mesaj çoğunlukla satırın gününden değil bir önceki gündendir (§6.1): iki günün
   kayıtlarını da alın. İstemci hataları satırının iletisi `loss audit difference could not be judged: its range left the held
   history` ise istemci bir fark gördü ama yeniden sınayamadan o mesajları elinde tutmaz oldu (uzun bir kopukluktan sonra 500'den
   çok mesaj atladı); kayıp kesin değildir, yine de uyuşmazlık gibi ele alınır: satırdaki aralığın (`fromSeq`–`toSeq`) sunucudaki
   mesajlarını katılımcının gördükleriyle karşılaştırın. Satır konuşmayı adıyla söylemez: katılımcının uzun kopukluktan sonra çok
   mesaj biriken konuşmalarından başlayın.
4. Sonuç **"Kalıcı hatalı işlem"** (o sütun > 0): istemcinin o günkü son denetiminde, gönderilemeyip kalıcı hataya düşmüş
   ve kullanıcının henüz çözmediği (yeniden denemediği ya da silmediği) gönderimler vardı. Sayı değiştikçe istemci yeniden
   denetlediğinden (§6.1) bu, oturumun o günkü son durumudur; gün içinde düşüp aynı gün çözülen bir gönderim sayılmaz.
   Kullanıcının ayrıldığı ya da çıkarıldığı bir konuşmadaki gönderimler de sayılmaz: konuşmayla birlikte kuyruktan düşerler.
   (Sunucunun kendi "tamam" bayrağı bunu saymaz; ekranın Sonuç sütunu sayar.)

4. maddedeki sayaç yalnız gönderimleri sayar. Kalıcı hataya düşen bir düzenleme, silme ya da tepki kuyruktan çıkar, mesaj
sunucudaki hâline döner ve hata yalnız kullanıcının ekranında görünür: ürünün kaydında (İstemci hataları ekranı dahil) izi
yoktur. Böyle bir hatayı kullanıcı söylerse kaydedin (günü kendiliğinden başarısız yapmaz, sahibe sorulur).

### 6.3 Her sabahın öteki bakışları (beş dakika)

| Ekran (Yönetim → …) | Neye bakılır |
|---|---|
| İstemci hataları | Son 24 saat; özellikle `audit_mismatch`, `unhandled`, `chunk_load`, `csp_violation` ve `operation_failed` (aramada açılamayan ya da kendiliğinden biten mikrofon, kamera, ekran paylaşımı: §6.6); hepsi web uygulamasının gönderdikleridir (`docs/operations.md` §12.2). Raporlar ayıklanmıştır. |
| Düğümler | Düğüm görünüyor mu, sürüm beklenen mi, "Başlama" zamanı bir yeniden başlatmayı gösteriyor mu. |
| Metrikler | `ws.request_ms{type=sendMessage}` p99 (bütçe 30 ms), `delivery.resyncs` ve `delivery.queue_overflows` (0 olmalı), `http.5xx`, `ws.connections`. Serilerin anlamı: `docs/operations.md` §12.1. |
| Arama dizini | Hazır mı, besleme gecikmesi. |
| Medya düğümleri | `media-01` sağlıklı mı, son yoklamanın zamanı; sağlıksızsa ekran nedenini bir cümleyle söyler (`docs/operations.md` §20, "Yönetim panelinde"). |
| Süren aramalar | Sabah kimse aramada değilken liste boş olmalı: dünden kalmış "sürüyor" bir arama asılı kalmış demektir (§6.5). |

Sunucuda: `Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Yanki'; StartTime = (Get-Date).AddDays(-1) }`
(Yankı'nın Warning ve üzeri satırları ile Warning'leri kapatan iki Information satırı: 3855'i 3857, 4000'i 4001 kapatır, 3857 her açılışta da bir kez, 4001 pay ayarlıysa ve düğüm `api` ya da `worker` rolündeyse her açılışta da bir kez yazılır; `docs/operations.md` §12.5) ve Sistem günlüğünde Service Control Manager'ın `Yanki` servisiyle ilgili olayları
(beklenmeyen yeniden başlatmalar).

Provada bu günlükte görülen ve kendi başına sorun olmayan satırlar: kurulum günü `yanki migrate`'ten iki **61496** Warning (bir
göç adımı işlem içinde koşamaz: kurulumun kendi uyarısıdır), §3.4'ten önce bir **2302** Warning (OIDC kapalı: anahtar halkası
yok), dosyasız düğümün **her açılışında** bir **4303** Warning ("No valid scanner proof on this node": pay yokken de yazılır) ve
her açılışta olay numarası 0 olan "Service started successfully." Information satırı. Tek tük **5402** Warning da
böyledir, hatası `upgrade` ve yanıtı 101 ise: açılmış bir sinyal bağlantısının bitişidir, olağan bir kapatmada da görülür
(§6.5).

### 6.4 Bir sorun olduğunda toplanacaklar

Gönderilecekler (mesaj içeriği hiçbirinde yoktur; kullanıcı kimlikleri GUID'dir):

| Ne | Nerede | Nasıl |
|---|---|---|
| Düğüm logları | `D:\YankiData\logs\yanki<yyyyMMdd>*.log` (JSON; bir günün birden çok dosyası olur: `yanki20261207.log`, `yanki20261207_001.log`, …), `D:\YankiData\logs\yanki-startup.log` | Olayın günü ve bir önceki günün **bütün** dosyaları. Her `yanki` komutu (`migrate`, `doctor`, `config validate`, `set-key` …) de bu klasöre yazar; çalışan servisin tuttuğu dosyanın yanında yeni bir ek açılır ve servisin satırları bu dosyaların herhangi birinde olabilir (provada bir günde dört dosya, servisin satırları en büyüğündeydi) |
| Windows günlükleri | Uygulama (kaynak `Yanki`), Sistem (Service Control Manager) | `wevtutil epl Application yanki-app.evtx /q:"*[System[Provider[@Name='Yanki']]]"` ve `wevtutil epl System yanki-sys.evtx /q:"*[System[Provider[@Name='Service Control Manager']]]"` |
| Kayıp denetimi satırları | Admin paneli, ya da veritabanından (salt okunur) | Aşağıdaki sorgu |
| İstemci hata raporları | Admin paneli → İstemci hataları, ya da veritabanından | Aşağıdaki sorgu |
| Düğümün metrikleri | Admin paneli → Metrikler; ya da `metrics_1m` | Olayın ±1 saati |
| Kurulum ve yapılandırma | `D:\YankiData\appsettings.json`, `appsettings.Local.json` | Bağlantı dizesinde parola varsa silin |
| `doctor` çıktısı | `& 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir D:\YankiData` | Olaydan sonra bir kez |
| Katılımcının anlattığı | Saat, ne yaptığı, ekranda yazan | Mesaj metni istenmez |
| Medya sunucusunun logu (aramalarla ilgili bir sorunda) | Medya düğümünde `%ProgramData%\Yanki\logs\livekit\livekit-service.err.log` (JSON), başlangıç hatası `livekit-service.out.log` | Olayın ±1 saati; katılımcıların IP adreslerini taşır, yalnız ekip içinde paylaşın (§6.6) |
| Masaüstü uygulamasının logu (o katılımcıdan) | `%LOCALAPPDATA%\Yanki\Desktop\logs\shell.jsonl` | Kişi adı, mesaj ve belirteç yazılmaz (`docs/operations.md` §16, "Kullanıcı verisi") |

Veritabanı sorguları (`Yanki` veritabanında, okuma izniyle; `@day` UTC günüdür):

```sql
DECLARE @day date = '2026-12-07';
SELECT day, session_id, user_id, platform, app_version, first_seen_at, requests, audits_completed,
       last_completed_at, conversations_checked, mismatches, failed_operations
FROM dbo.loss_audits WHERE day = @day ORDER BY session_id;

SELECT received_at, occurred_at, user_id, platform, app_version, kind, message, stack, context
FROM dbo.client_errors
WHERE received_at >= CAST(@day AS datetime2) AND received_at < DATEADD(day, 1, CAST(@day AS datetime2))
ORDER BY received_at;
```

`platform` sayıdır (`docs/data-model.md`, `DevicePlatform`: 0 bilinmiyor, 1 web, 2 Windows); provada web oturumlarının
`loss_audits` satırında 0 vardı, sonradan düzeltildi (A13). Masaüstü uygulamasının oturumu 2'dir; `app_version` onda da web
uygulamasının sürümüdür. O gün hiç denetim bitirmemiş oturumun satırında (`audits_completed` 0) istemci hangisi olursa olsun
`platform` 0, `app_version` boştur (§6.1). Kabuğun sürümü `shell.jsonl`'nin başlangıç satırındadır (`version`).

### 6.5 Aramalar için her sabah (beş dakika daha)

Aramaların kendi "başarısız gün" tanımı yoktur; sorumlu şuna bakar: bir arama **kişiler kapatmadan, kuralla** mı bitti,
asılı kalan var mı, medya düğümü sağlıklı kaldı mı. Önce Metrikler ekranına bakılır; aramaların sayısı,
sonucu ve kimliği orada olmadığı için (A11) gerisi SQL'den ve loglardan okunur.

1. **Metrikler ekranı** (Yönetim → Metrikler, pencere "Son 24 saat"). Listede yalnız pencerede satırı olan seriler çıkar: bir
   "toplam" serisi (aşağıda son altısı) listede yoksa o serinin saydığı olay o pencerede yazılmamıştır; olağan gün budur.
   **Seriler her olayı saymaz** (tablonun altına bakın): ekran nereye önce bakılacağını söyler, günlük okumanın yerini tutmaz.

   | Seri | Olağan gün | Değilse |
   |---|---|---|
   | `media.nodes_healthy` | her dakika yapılandırılan medya düğümü sayısı (pilotta 1) | 0 olan dakikalar medya kesintisidir ve o sırada yeni aramalar reddedilir (kaçının reddedildiğini hiçbir seri ayrıca söylemez): saatlerini yazın, nedeni logda 5301. Yalnız Yankı'nın başladığı dakikadaki tek 0 kesinti değildir |
   | `media.signal_connections` | aramalar sürerken sıfırın üstünde | aramalar varken 0'a düşüş: `media.nodes_healthy` ile birlikte okuyun |
   | `media.placements{result=none}` | listede yok | iki nedeni vardır (5306): sağlıklı sayılan medya düğümü aramayı almadı ya da sağlıklı düğüm kalmadığı için süren bir arama taşınamadı (o zaman yanında 5301 vardır ve aynı kesintidir). Listede olmaması kesinti olmadığını göstermez: onu `media.nodes_healthy` gösterir |
   | `media.proxy_failures` | listede yok | Yankı medya düğümüne ulaşamadı (5402, `connect` ya da `timed_out`) |
   | `media.webhook_refused` | listede yok | medya düğümünün olayları alınmadı: neden Uygulama günlüğündeki 5303 ya da 5304 satırında (anahtar, saat, düğüm adı, SQL, dolu kuyruk) |
   | `calls.job_actions{action=media_gone}` | yok ya da tek tük | aynı dakikalarda kümelenirse medya ya da ağ (5119); hangi arama olduğu logda, kimin olduğu SQL'dedir (§6.6) |
   | `calls.job_actions{action=unplaced_ended}` | listede yok | bir toplantının başlatılması yarıda kesildi (5114): o anda Yankı düğümü durmuş ya da yeniden başlamış mı, bakın |
   | `calls.job_passes_failed` | yok ya da tek tük | dakikalarca sürüyorsa logu toplayın (5100, 5101; §6.4) |

   Serilerin göstermedikleri: bir geçişin içinde tek bir aramada kalan hatalar (5110, 5111, 5112, 5116, 5120), mutabakatın
   listesine yanıt vermeyen medya düğümü (5105), dolan düğüm payı (5121), iki dakika okuması arasına sığan kısa bir medya
   kesintisi (5301, ardından 5300) ve kesinti sırasında hemen reddedilen yeni aramaların sayısı. Bu yüzden bütün seriler
   sessizken de aşağıdaki SQL ve log okuması yapılır.
2. **Dünün aramaları (SQL, salt okunur).** `outcome`: 1 tamamlandı, 2 cevapsız, 3 reddedildi, 4 iptal, **5 başarısız**;
   `kind`: 0 bire bir, 1 grup, 2 toplantı (`docs/data-model.md`, "`calls`"):

   ```sql
   DECLARE @day date = '2026-12-07';
   SELECT kind, outcome, COUNT(*) AS calls
   FROM dbo.calls
   WHERE started_at >= CAST(@day AS datetime2) AND started_at < DATEADD(day, 1, CAST(@day AS datetime2))
   GROUP BY kind, outcome ORDER BY kind, outcome;

   SELECT id, kind, started_at, answered_at, ended_at, participant_count, media_node
   FROM dbo.calls
   WHERE outcome = 5 AND started_at >= CAST(@day AS datetime2) AND started_at < DATEADD(day, 1, CAST(@day AS datetime2));
   ```

   **Başarısız (5) her arama araştırılır**: medya düğümü onu alamadı ya da medya tarafı onu olağan dışı bitirdi. Sabah hâlâ
   `state` 0 ya da 1 olan dünkü bir arama (Süren aramalar ekranında da görünür) asılı kalmış olabilir: mutabakat 30 sn'de bir
   koştuğu için birkaç dakikadan eski canlı bir arama, kimse içinde değilse, bir kusurdur.
3. **Kuralla bitenler (düğüm logu).** Aramaların olayları düğümün JSON logundadır (`docs/operations.md` §20); Information
   olanlar Uygulama günlüğüne gitmez. Günün **bütün** dosyaları okunur (`*`; §6.4): provada yalnız `yanki<yyyyMMdd>.log`'u
   okuyan komut günün hiçbir arama olayını bulmadı, servisin satırları `_002` ekli dosyadaydı:

   ```powershell
   Select-String -Path D:\YankiData\logs\yanki<yyyyMMdd>*.log `
       -Pattern '"Id":(5119|5114|5306|5301|5300|5105|5121|5402|5100|5101|5110|5111|5112|5116|5120|5000)\b' |
       Select-Object -ExpandProperty Line
   ```

   | Olay | Ne söyler | Ne yapılır |
   |---|---|---|
   | 5119 | Medyası 45 sn dönmeyen bir koltuk "ayrıldı" bulundu (`docs/operations.md` §20): bire bir arama ve oturanı kalmayan grup araması burada biter; toplantıda yalnız o koltuk ayrılır, toplantı sürer | Sayısını günün notuna yazın. Tek tük olağandır (kapanan sekme, kopan ağ); aynı kişide yineleniyorsa ağına bakın (§6.6) |
   | 5114 | Başlatılması yerleşmeden yarıda kesilen bir toplantı bir dakika sonra "başarısız" bitirildi | Araştırın: o anda Yankı düğümü durmuş ya da yeniden başlamış mı |
   | 5306 | İki nedeni vardır: sağlıklı sayılan medya düğümü aramayı almadı (yeni arama 503 alır) ya da sağlıklı düğüm kalmadığı için süren bir arama taşınamadı (o zaman yanında 5301 vardır ve aynı kesintidir, ikinci bir arıza değildir). Dakikada en çok bir satır. Düğüm sağlıksız bulunduktan sonra reddedilen yeni aramalar bu olayı **yazmaz** | Saatini yazın; 5301 ile birlikte okuyun: kesintinin süresi 5301/5300 arasından okunur |
   | 5301 / 5300 | Medya düğümü sağlıksız oldu (neden: `unreachable`, `key_refused`, `key_missing`, `server_error`, `not_livekit`) / yeniden sağlıklı | Aradaki süre medya kesintisinin süresidir |
   | 5402 | Hatasına göre okunur. `connect` (düğüm kapalı ya da bağlantıyı reddediyor) ve `timed_out` (ağ ya da güvenlik duvarı): vekil medya düğümüne ulaşamadı, gerçek arızadır. **`upgrade`, yanıt 101**: kurulmuş bir sinyal bağlantısı medya düğümünün yanından bitti; yazılan süre bağlantının ömrüdür, gecikme değildir; olağan kapatmada da görülür | `connect`, `timed_out`: 5301 ile aynı anda mı bakın. `upgrade`: yalnız yanında 5301 varsa ya da aynı anda birçok arama koptuysa araştırın |
   | 5105, 5121 | Medya düğümü mutabakatın listesine yanıt vermedi / karşılaştırma payını doldurdu | Yineleniyorsa medya düğümünün yüküne ve ağına bakın |
   | 5100, 5101, 5110, 5111, 5112, 5116, 5120, 5000 | Arama işlerinin bir geçişi ya da bir adımı başarısız oldu; sonraki geçiş yeniden dener | Tek satır olağan olabilir; her geçişte yineleniyorsa toplayın (§6.4) |

   Bütün arama olayları ve anlamları: `docs/operations.md` §18 (5400–5405), §20 (5000–5020, 5100–5121, 5200–5206, 5300–5308).
4. **Medya sunucusu.** Medya düğümünde Sistem günlüğünde Service Control Manager'ın `LiveKit` hizmetiyle ilgili 7031 olayı
   (beklenmeyen yeniden başlama; `docs/operations.md` §8) ve `livekit-service.out.log` boş olmalı (yalnız başlangıç hatası
   yazılır).

Günün notuna bir satır: dünün arama sayıları (türe ve sonuca göre), başarısızların kimlikleri, 5119 sayısı, medya kesintisi
(varsa saatleri), katılımcıların bildirdiği kötü aramalar (§6.6).

### 6.6 Bir katılımcı kötü bir arama bildirdiğinde

1. **Katılımcıdan** (§5'in son maddesi): saat, aramada kimler vardı, masaüstü mü tarayıcı mı, nereden bağlandı, ne görüp ne
   duydu. Masaüstündeyse `shell.jsonl` dosyası (§6.4).
2. **Aramayı bulun**: admin paneli → **Süren aramalar** yalnız süreni gösterir; bitmiş arama SQL'den saat ve kişiyle bulunur
   (`@user` kişinin kimliğidir: `SELECT id FROM dbo.users WHERE user_name = N'<kullanici@corp.example>'`; `user_name` giriş adını UPN biçiminde tutar,
   kısa ad hiçbir satır bulmaz):

   ```sql
   SELECT c.id, c.kind, c.outcome, c.started_at, c.answered_at, c.ended_at, c.participant_count, c.media_node
   FROM dbo.calls c JOIN dbo.call_participants p ON p.call_id = c.id
   WHERE p.user_id = @user AND c.started_at BETWEEN @from AND @to;

   SELECT user_id, state, role, joined_at, left_at, duration_seconds, removed_by
   FROM dbo.call_participants WHERE call_id = @call;
   ```

   `call_participants.state`: 2 katıldı, 3 ayrıldı, 4 reddetti, 5 cevapsız, 6 çıkarıldı (`docs/data-model.md`,
   "`call_participants`").
3. **Logları toplayın** (§6.4): düğüm logu (aramanın kimliğini taşıyan satırlar ve o dakikalardaki 5119, 5301, 5402),
   medya sunucusunun logu (oda adı aramanın kimliğidir; LiveKit'in katılımcı kimliği kullanıcının kimliğidir) ve varsa
   `shell.jsonl`. **Mikrofon, kamera ya da paylaşım açılmadıysa** Yönetim → İstemci hataları'nda o dakikanın
   `operation_failed` satırına bakın: mesaj tarayıcının hata adını ve hangi aygıt olduğunu söyler ("NotReadableError: camera
   could not be opened"); aygıtın adı ve hatanın kendi metni gönderilmez. "TrackEnded: camera ended after opening" aygıtın
   açıldığını, sonra tarayıcının listesinde dururken kendiliğinden bittiğini söyler (olası neden: başka bir program, sürücü
   ya da Windows aldı). **`NotReadableError` nedeni ayırmaz:** aygıtı başka bir program tutuyor da olabilir, Windows'un gizlilik
   ayarı kapatıyor da; ikisine de bakın (ayar: `docs/operations.md` 16 ve 22.3).
   **Satır olmaması bir şey açılmadı demek değildir:** aynı sayfada aynı hata on dakikada bir kez raporlanır; kişinin
   tarayıcıda reddettiği izin, arama sırasında geri aldığı izin ve çıkardığı aygıt hiç raporlanmaz (masaüstü uygulaması
   izin sormaz: orada ilkenin mikrofon ya da kamera reddi `NotAllowedError` ile raporlanır; Windows'un gizlilik ayarının
   engeli `NotAllowedError` ya da `NotReadableError` olarak görünebilir, hangisi olduğu denenmedi).
   Paylaşımda kapatılan seçici raporlanmaz, ilkenin reddi de onunla aynı görünebilir: kişiye seçiciyi görüp görmediğini sorun.
4. **Bilinen durumlarla karşılaştırın**: sessizce kopan kişinin karosunda yazının 10–13 sn, cümlenin yaklaşık 20 sn
   sonra gelmesi (A9; belirgin biçimde daha geç gelen cümle ya da kalan kişinin kesilen sesi bilinen durum değildir), çöken
   masaüstü sayfası (A10), uyuyan ya da hiç tıklanmamış sekmede sessiz zil (§5), "Rahatsız etmeyin" altındaki bildirim (§5). Bunlardan biri
   değilse lidere götürün.

### 6.7 Pilotun göstermesi istenenler (sorumlunun işaretleme listesi)

Her madde bir kez, gerçek bir kişinin bilgisayarında görülür ve görüldüğü gün, bilgisayarın türü (istemci Windows'u, sürümü),
tarayıcı ya da masaüstü uygulamasının sürümü ve görülen yazılır. Görülemeyen madde de "görülemedi" ve nedeniyle yazılır: M5
13. satırı onu sahibe adıyla götürür.

| Görüldü | Ne | Nasıl görülür | Ne yazılır |
|---|---|---|---|
| [ ] | **Gerçek zil bildirimi ve iki düğmesi** (M5 8. satır) | `clients/apps/desktop/README.md`, "Kişinin ekranında beş dakika": dokuz adım (küçültülmüş pencerede bildirim, Yanıtla, tepsideyken Reddet, başka cihazda yanıtlanınca bildirimin kalkması, öndeki pencerede bildirimsiz zil ve sayfanın kendi zili, "Rahatsız etmeyin", aramada simge durumu, aramada simge durumundan tepsiye, aramada tepsiden Çık) | Her adımda görülen; pencerenin **öne gelmediği**; `shell.jsonl`'deki `ring.*` satırları |
| [ ] | **Aramada gizli sayfa ve zorlamasız çıkış** (T14 f, K7; laboratuvarda ekranında kimse olmayan oturumda gösterilemedi, kayıt bölüm 19) | Aynı README'nin 3., 7., 8. ve 9. adımları: pencere tepsideyken (zilden önce ve aramada) ve simge durumundayken sayfa gizli; simge durumundan sonra aramada pencere tepsiye gider; aramada tepsiden Çık'tan sonra süreç kendiliğinden biter | `shell.jsonl`'de `webview.visible` (`false` / `true`) ve `presence` satırları; çıkışta `process.quit`'ten sonra `process.exit` mi, `process.exit-forced` mı |
| [ ] | **Masaüstünden ekran paylaşımı** (P54) | Masaüstü uygulamasında toplantıda "Ekran paylaşımı" düğmesi: WebView2'nin seçicisi neleri listeliyor (ekranlar, pencereler), ses seçeneği var mı; bir pencere paylaşılır, öteki taraf görür; paylaşım sürerken Görev Yöneticisi'nde (Ayrıntılar, "Bellek (özel çalışma kümesi)") Yankı'nın ve altındaki `msedgewebview2.exe` süreçlerinin toplamı okunur (M5 6. satırının sınırı 600 MB; kabuğun kendisi paylaşırkenki görünüm ölçülmedi) | Seçicinin listesi, öteki tarafta görüntü, durdurma; paylaşım sürerken uygulamanın belleği (MB) |
| [ ] | **Tarayıcıda zilin sesi** (T13) | Katılımcının her gün kullandığı Edge profilinde: (1) sekme öndeyken, (2) sekme arkadayken, (3) sekme uyumuşken bir arama. Hiç tıklanmamış sekme ile bir kez tıklanmış sekme ayrı denenir | Üç durumda ses var mı, görsel zil var mı; BT'nin ilkesi (§5, "BT'nin tarayıcı için yapabilecekleri") açık mıydı |
| [ ] | **Yönetici olmayan kişinin kurulumu ve güncellemesi** (M4'ün 5. satırının adlı sapması: ikisi birlikte) | (1) §4.1'deki komut, istemci Windows'unda, yönetici olmayan bir hesapla; (2) pilot haftasında yayımlanan güncelleme (§1 madde 10, `docs/operations.md` §15.2) aynı kişinin aynı bilgisayarına gelir | Kurulumda: UAC sorusu çıktı mı, çıkış kodu, kurulum klasörü. Güncellemede: UAC sorusu çıktı mı, güncellemeden önceki ve sonraki sürüm; ikisinden biri görülemediyse hangisi ve nedeni |
| [ ] | **Kişinin oturumuna bağlı masaüstü davranışları** (M4'ün öteki adlı sapması: tepsi, ön plan, bildirimler, kişinin oturumunda yeniden başlatma) | Bir hafta boyunca olağan kullanım; tepsi sayacı, okunmamış iletinin bildirimi (kişi uygulamada Ayarlar → "Bildirimler" → "Masaüstü bildirimlerini göster"i açmış olmalıdır, varsayılan kapalıdır: §5), pencerenin kendiliğinden öne geçmemesi; haftada yayımlanan güncellemeden sonra kişinin oturumundaki yeniden başlatma | Gözlenen her sapma |
| [ ] | **Arama kalitesi, kulakla ve gözle** | En az bir bire bir arama ve en az bir toplantı (olabildiğince çok kişiyle, ekran paylaşımıyla), farklı ağlardan | Katılımcıların sözüyle: ses (kesilme, gecikme, yankı), görüntü (donma, bulanıklık), paylaşımın okunurluğu |
| [ ] | **Tarayıcı kısayolları masaüstünde** (P51 c) | Masaüstü uygulamasında F5, Ctrl+F, Ctrl+P açıktır; katılımcılara hafta sonunda sorulur | Kısayolları kullanan oldu mu, yanlışlıkla bastığı için zarar gören oldu mu (ör. aramada F5: arama geri gelir) |
| [ ] | **Windows oturum açarken parola sordu mu** (P51 f) | Masaüstü uygulamasının ve tarayıcının ilk açılışı | Windows'un kimlik penceresi çıktı mı, hangi uygulamada; çıktıysa §2'deki ilke ve masaüstü için `AuthServerAllowlist` (`docs/operations.md` §16) |
| [ ] | **Masaüstü sayfasının çökmesi** (P55, P56) | Kendiliğinden olursa; katılımcı söyler | Zaman, aramada mıydı, sayfa geri geldi mi, kişi banttan ya da bağlantıdan döndü mü; `shell.jsonl`'deki `webview.process-failed` ve `page.*` satırları |
| [ ] | **Açılmayan kamera ya da mikrofon** (M5 3. satırının adlı istisnası, P74) | Kendiliğinden olursa; katılımcı söyler ya da İstemci hataları'nda `operation_failed` görünür (`TrackEnded`: açılıp bitmiş; §6.6) | Zaman, tarayıcı mı masaüstü mü, rapordaki hata adı ve aygıt, ikinci basışta açıldı mı, o sırada aygıtı kullanan başka program, Windows'un gizlilik ayarı açık mıydı |

Kayıt `docs/m5-measurements.md` olmaz (orası ölçümlerin kaydıdır); pilotun kaydı sahibin ve liderin seçeceği yerdedir, M3'ün
pilot kaydı gibi (`docs/m3-pilot.md`).

## 7. Pilot sırasında yükseltme

v1'den önce sürümler arası karışık küme desteklenmez (`docs/m3-plan.md` P1); tek düğümde bu "bir bakım penceresinde
durdur, yükselt, başlat" demektir. Pencereyi mesai dışına koyun ve katılımcılara haber verin.

**Pencereden önce.** Veritabanının tam yedeği (§8; DBA'nın olağan yedek zinciri varsa `COPY_ONLY`): yeni sürümün göçü
şemayı değiştirebilir ve geri alma (`-SkipMigrate`, aşağıda) göçü geri almaz. Yeni sürümün yayın klasörünü (§3.1) **ve
aynı sürümün `deploy\windows` klasörünü** sunucuya koyun: komut aşağıda yeni sürümün betiğiyle çalışır. Eski yayın klasörünü
geri alma için silmeyin. (İlk yükseltme provasında yedek alınmadı: kılavuz o gün bunu söylemiyordu. İkincisinde alındı,
geri yüklenmedi. İkisinde de yapılar arasında göç yoktu.)

```powershell
Stop-Service Yanki   # düğüm boşaltır (30 sn): istemcilere yeniden bağlanmalarını söyler
.\deploy\windows\Install-Yanki.ps1 -SourceDir <yeni-yayın> -DataDir D:\YankiData
#   dosyaları değiştirir, yanki migrate çalıştırır, servisi başlatır, doctor çalıştırır;
#   appsettings.json, appsettings.Local.json ve servis hesabı korunur
```

İki yükseltme provasında (2026-12-21 ve 2026-12-25, laboratuvar, tek düğüm, bütün roller, göçsüz yükseltmeler;
`docs/m5-pilot-rehearsal.md`, "Yükseltme (§7)"): `Stop-Service` boşaltma yüzünden
30,1 ve 30,3 sn sürdü (bu sürede `readyz` 503); komut ikisinde de 11 sn'de 0 ile bitti; `readyz` `Stop-Service`'ten **36 sn**
sonra yeniden 200'dü (35,9 ve 36,2 sn), düğüm yalnız son 5–6 sn'de hiç yanıt vermedi. Bekleyen göç yoksa `migrate` "Database exists. Applied: N, pending: 0.
Nothing to do; the database is up to date." der; güvenlik duvarı adımı var olan kuralı "updated" diye günceller, yeni kural
açmaz. Komutun sonundaki `doctor` kurulumdakinin aksine sağlıklıdır (iki provada da 0 Error, dosyasız düğümün iki Warning'i). Komutun
yazdığı satırların sırası doğrudur ama Windows PowerShell'in çıktısı yığın yığın gelebilir: süre ölçecekseniz `readyz`'e
ayrıca bakın.

Düğüm 443'le, `-SkipFirewall` verilerek kurulduysa (§3.2) yükseltme komutuna da **`-SkipFirewall` ekleyin**: betiğin
güvenlik duvarı adımı her çalıştırmada `Set-YankiFirewall.ps1`'i varsayılan 8443 portuyla çağırır; bayrak yoksa Domain
profilinde fazladan bir 8443 giriş kuralı açılır. Yeni yayın klasörüne `LICENSE.txt` ve `THIRD-PARTY-NOTICES.md`'yi §3.1'deki
gibi koyun.

MSI ile kurulmuş düğümde: `docs/operations.md` §6, "MSI ile kurulmuş düğümde aynı adım". Geri alma aynı yerdedir.

Açık sekmeler ne yapar:

- Bağlantı pencere boyunca kopar ve kendiliğinden döner. Bu sırada yazılanlar tarayıcıda kuyrukta bekler ve bağlantı
  dönünce gider; kaybolmaz. Bu sırada yenilenen sayfa **açılabildiyse** kendiliğinden yeniden dener (15 sn içinde
  yanıtlanmayan oturum sorgusunu bırakıp yenisini gönderir); düğüm hiç yanıt vermezken yenilenirse Yankı'nın ekranı değil
  tarayıcının kendi hata sayfası çıkar, düğüm dönünce sayfayı yeniden yüklemek gerekir. İki provada sekmeler boşaltmanın
  başında "Bağlanıyor…" gösterdi; bağlantı `readyz` 200'den 2–23 sn sonra döndü ve yazı kalktı (boşaltmanın `Reconnect`'i
  ilk denemeyi 10 sn'ye kadar geciktirir, sonra sekme aralığı 30 sn'ye kadar uzayan denemelerle geri çekilir: dönüş
  son denemenin nereye düştüğüne bağlıdır).
- **Açık sekme eski sürümün kodunu, yeniden yüklenene kadar çalıştırmayı sürdürür.** Yeni sürümü ancak henüz yüklemediği ve
  yeni sürümde **değişmiş** bir ekran parçasını istediğinde fark eder: o zaman "Uygulamanın bir parçası yüklenemedi; yeni bir
  sürüm yayımlanmış olabilir" der ve "Sayfayı yeniden yükle" önerir. Değişmemiş parçalar yeni sunucudan da yüklenir ve sekme
  hiçbir şey söylemez (provada eski sekme Ayarlar'ı ve Arama'yı sorunsuz açtı). Yani istemci tarafındaki bir düzeltme açık
  kalan sekmeye **yalnız yeniden yüklemeyle** gelir: yükseltmeden sonra katılımcılardan sayfayı yeniden yüklemelerini (F5)
  isteyin; masaüstü uygulaması arayüzü sunucudan yüklediği için onu yeniden başlatmak da aynı işi görür.
- Yeni sürüm yerel depolamanın biçimini değiştirdiyse, yeni sürümle açılan ilk sekme eski sekmeyi kapatır; eski sekme
  bunu söyler, mesaj göndermez ve yeniden yüklemeyi önerir.
- Kayıp denetimi etkilenmez: satırlar aynı gün sürer. Yeniden başlatma düğümün bellekteki günlük özet bütçesini doldurur.
  Oturumun satırı o günün ilk denetiminde yazılır ve aynı gün yeniden yazılmaz: yeni sürümün denetime getirdiği bir değişiklik
  (ör. A13'ün platformu ve sürümü) yükseltmeden önce açılmış oturumların satırında ancak ertesi UTC günü görünür; yeni açılan
  oturumunkinde hemen (provada yükseltmeden sonra formla giren üç oturumun satırı "web" ve "0.1.0", öncekiler "unknown").

Yükseltmeden sonra: `readyz` 200, `doctor`'da Error yok (`media-nodes` OK), admin panelinin **Düğümler** ekranında düğümün
"Başlama" zamanı pencerenin zamanı. **Sürüm sütunu yalnız sürüm numarasını gösterir** (provada iki yapı
da "0.1.0" idi): aynı numaralı iki yapıyı ayırmaz. Hangi yapının **kurulu** olduğunu `doctor`'ın `runtime` denetiminin
altındaki `installedBuild` satırı söyler (`0.1.0+<işleme>`); yeni yayın klasöründeki `yanki.exe`'nin dosya özelliklerindeki
ürün sürümüyle (`(Get-Item <yeni-yayın>\yanki.exe).VersionInfo.ProductVersion`) aynı olmalıdır. Satır diskteki programı
anlatır, çalışan servisi değil: servisin yeni yapıyla koştuğunu "Başlama" zamanının yükseltmeden sonra olması gösterir. Bu
satırı taşımayan daha eski bir yapıda kurulu dosyanın `ProductVersion`'ına bakılır.

**Süren aramalar ne olur.** Pencereden önce katılımcılara aramalarını bitirmeleri söylenir; pencere mesai dışında olduğu için
bu olağan durumdur. Yine de bir arama sürüyorsa:

- *Yankı'nın yükseltilmesi*: düğüm boşaltmaya başlar başlamaz vekilden geçen sinyal bağlantıları kapanır
  (`docs/operations.md` §18, "Durdurma"); düğüm dururken yeni arama kurulamaz, zil çalmaz. Ses ve görüntü Yankı'dan değil
  doğrudan medya düğümünden geçer. **İki yükseltme provasında** (laboratuvar, tek düğüm, iki tarayıcı arasında bire bir bir arama,
  yukarıdaki 36 sn'lik pencere) ses ve görüntü iki yanda da **hiç durmadı**: saniyede bir okunan çözülmüş kare ve ses örneği
  sayısı yanıttan kapatmaya kadar her saniye arttı, medya bağlantısı hep bağlı kaldı. İki sayfa arama penceresinde
  "Yeniden bağlanıyor…" (yaklaşık 40 sn) ve üstte "Bağlanıyor…" (40–60 sn) gösterdi, başka ileti yok; medya sinyali her
  denemede 503 aldı ve `readyz` 200'den 0–2 sn sonra yeniden bağlandı, sonra yazılar kalktı. Sunucuda arama ve iki koltuk pencere
  boyunca ve sonra "sürüyor" ve "katıldı" kaldı, hiçbir koltuk "ayrıldı" sayılmadı (5119 yok); kapatınca arama olağan biçimde
  "tamamlandı" bitti. Bu iki provada tarayıcıdaki medya istemcisi sinyali yalnız kendi on denemesiyle yeniden kurmaya
  çalışıyordu (gecikmeleri rastgele, toplam 22–66 sn, ortalama 44): dört sayfanın üçünde sekizinci deneme tuttu, birinde
  **onuncusu, yani sonuncusu**; aynı hesapla 36 sn'lik bir pencerede yaklaşık yirmi sayfadan birinin denemeleri erken biterdi.

  **O provalardan sonra bu süre uzatıldı** (`m5-call-node-away`): sayfa, düğüm ona yanıt vermediği sürece sinyali kopuştan sonra
  **125 sn boyunca** dener (ilk on deneme eskisi gibi, sonra 3,5–10,5 sn'de bir). İki dakikaya kadar süren bir pencerede ses ve
  görüntü durmaz, sayfa aynı medya oturumunu sürdürür, kimse bir şeye basmaz. Geliştirme makinesinde denendi (tek makine,
  loopback, sahte aygıtlar, bire bir arama; düğüm yaklaşık 30, 60 ve 121 sn yok, LiveKit ayakta; yedi koşu): medya hiçbir
  saniyede durmadı, sinyal düğüm hazır olduktan en geç 9,8 sn sonra döndü, koltuklar korundu (`docs/m5-measurements.md` §25).
  Bu kodla bir yükseltme laboratuvarda henüz denenmedi; grup araması, toplantı ve masaüstü uygulaması uzun pencerede hiç
  denenmedi. Açık sekme eski kodu yeniden yüklenene kadar çalıştırdığı için bu süre yalnız bu sürümü yüklemiş sekmelerde geçerlidir.

  **Pencere iki dakikayı aşarsa** (büyük bir göç, açılmayan bir servis) sayfalar kopuştan yaklaşık 125–136 sn sonra vazgeçer: iki
  yanda da ses ve görüntü durur, pencere "Yeniden bağlanıyor…" demeyi sürdürür. Düğüm dönünce sayfalar kendiliğinden döner, sayfa
  yenilenmez: aynı düzenekte 301 sn'lik yoklukta düğüm hazır olduktan 10 ve 24 sn sonra (kodun sınırı yaklaşık 36 sn).
  Değişiklikten önce aynı düzenekte 1, 2 ve 5 dakikalık yedi koşuda denemeler 34–52 sn'de bitmiş, medya o anda durmuş, sayfalar düğüm
  hazır olduktan 2–23 sn sonra dönmüştü. Önce dönen kişi, öteki dönene kadar "… bağlantısı koptu, geri dönmesi bekleniyor.
  İsterseniz aramayı kapatabilirsiniz." cümlesini görebilir: **kullanıcılara söyleyin, bu cümle gelince beklesinler, kapatmasınlar**;
  bire bir aramada birinin kapatması aramayı ikisi için de bitirir. Düğüm dönerken medya sunucusu hâlâ kapalıysa ya da ikisi birlikte
  dönüyorsa, denemeleri onu geçmiş sayfa kendi bağlantısı açıldıktan sonra en çok iki deneme daha yapar (125 sn'den sonra yenisini
  planlamaz), ancak sonra aramanın yerini yeniden sorar. Dönmeyen koltuk düğüm döndükten 45 sn sonra "ayrıldı" sayılır (P48).
- *Medya düğümünün yeniden başlaması ya da LiveKit'in değiştirilmesi* o düğümdeki **süren aramaları keser**
  (`docs/operations.md` §4.2, "Dolu bir düğümü durdurmak": LiveKit katılımcıları bekler, 30 sn sonra hizmet öldürülür).
  Sürüm pilot boyunca 1.14.0'da kalır; sertifika yenilemesi ve her `Restart-Service LiveKit` bakım penceresindedir.
- *Masaüstü uygulamasının kendi güncellemesi* arama sürerken uygulamayı yeniden başlatmaz: arama bitene kadar, en çok dört
  saat bekler (`docs/operations.md` §16, "Çıkış ve güncelleme"). **BT'nin uzaktan ittiği bir kurulum** (dağıtım aracı,
  `msiexec`) ise uygulamayı sormadan kapatır ve aramayı keser: masaüstü dağıtımı da mesai dışında yapılır.

## 8. Yedek ve geri yükleme

| Ne | Yedeklenir mi | Not |
|---|---|---|
| SQL Server `Yanki` veritabanı | **Evet** | Mesajlar, kullanıcılar, oturumlar, anahtar halkası, kayıp denetimi. Sıklık ve komutlar: `docs/operations.md` §7. |
| `D:\YankiData\appsettings.json`, `appsettings.Local.json` | **Evet** (değiştikçe) | Sırrı yoktur (Windows kimlik doğrulaması); kurulum yeniden üretebilir ama pilotun ayarları buradadır. |
| Sertifika, gMSA, SPN, DNS | Kurumun kendi süreciyle | Yankı'nın dışında durur. |
| Arama indeksi (`D:\YankiData\index`) | **Hayır** | SQL'den yeniden kurulur (§3.3). |
| Loglar | Hayır | Bir olayın kayıtları gerekiyorsa §6.4'teki gibi toplanır. |
| `C:\Program Files\Yanki` | Hayır | Yayından ya da MSI'den yeniden kurulur. |
| Medya düğümü (`C:\Program Files\LiveKit`, `livekit.yaml` dahil) | Hayır | `livekit.yaml` API sırrını taşır, yedeğe girmemelidir. Kaybolursa §3.7 yeniden yapılır: yeni sır, `set-key` ile Yankı'ya (bakım penceresinde; A12). TURN sertifikası yetkiliden yeniden alınır. |

Geri yükleme: `docs/operations.md` §7, "Geri yükleme sırası" (servisi durdurun, veritabanını geri yükleyin, **indeks
klasörünün içini silin**, servisi başlatın: indeks geri yüklenen veritabanından yeniden kurulur, `doctor`). `doctor`'ın `sql`
satırı "After a restore run 'yanki lineage renew'" diyorsa bu komutu servisi başlatmadan önce çalıştırın; "noticed by the nodes
themselves" diyorsa gerekmez. Veritabanını `RESTORE` yerine sanal makine ya da disk anlık görüntüsüyle geri götürdüyseniz komut
her durumda gerekir. Anahtar halkası
`LOCAL=machine` ile korunuyorsa veritabanı yalnız aynı makinede açılır; başka bir makinede OIDC istemci sırrı gibi korunan
değerler yeniden girilir (§2).

Geri yüklemeden sonra katılımcıların listeleri ve mesajları kendiliğinden bir kez yeniden yüklenir; yedekten sonra yazılmış
mesajlar ekrandan kalkar, gönderilmemiş mesajlar korunur ve gönderilir. Bir istemci dönüşten sonraki ilk `/sync`'ine kadar
(yeniden bağlanınca en çok 8 sn) eski mesajları tutabilir; o gün görülen bir kayıp denetimi uyuşmazlığı raporda not edilir ve
sonraki günlerde yinelenmemelidir. **Yükseltme geri alınırken bunu bilmeyen eski bir yapıya dönüldüyse** (`doctor`'ın `sql`
satırında geri yükleme cümlesi yoksa) listeler kendiliğinden yenilenmez: bekleyen mesajları gittikten sonra bütün katılımcılar
oturumu kapatıp yeniden açar.

## 9. Pilotun sonunda kaldırma

1. **Son günün mesajlarını denetletin; bu bitmeden kimse oturumunu kapatmaz, düğüm kaldırılmaz.** Son pilot gününün
   mesajlarını ancak ertesi UTC gününün denetimi kanıtlar (§6.1). Ertesi gün, Türkiye saatiyle 03:00'ten sonra, her katılımcı
   Yankı'yı pilotta kullandığı her tarayıcıda ve masaüstü uygulamasında bir kez açar ve birkaç dakika açık bırakır (gece
   açık kalan sekme 03:05–04:05 arasında kendisi denetler). Sonra **Yönetim** → **Kayıp denetimi**'nde "Gün (UTC)" alanında
   **o günü** (dünü değil) seçin: hafta içinde satırı olan ve kapatılmamış her oturumun bir satırı olmalı, Sonucu "Tamam"
   olmalı. **Sonucu "Tamam" olmayan satır varsa** önce §6.2'yi izleyin ve §6.4'tekileri toplayın; kanıt toplanana kadar o kişi
   oturumunu kapatmaz (kapatmak istemcideki kopyayı siler). Bu satırlar son pilot gününün sonucudur. Satırı olmayan kişiden açmasını isteyin; başka bir gün açarsa o günün
   satırına bakın. Hiç gelmeyen oturumun son mesajları kanıtsızdır, kayda böyle yazılır.
2. Kanıtı saklayın: haftanın ve 1. adımda okunan günün `loss_audits` ve `client_errors` satırları (§6.4'teki sorgular, her gün için), metrikler
   gerekiyorsa `metrics_1m`. Saklama süresi 30 gündür; sonra kendiliğinden silinirler. Aramalar için §6.5'in günlük notları
   ve haftanın `calls` sayımı (§6.5'teki ilk sorgu, haftanın her günü), §6.7'nin doldurulmuş listesi.
3. Katılımcılardan **oturumu kapatmalarını** isteyin: tarayıcıdaki yerel veriler ancak böyle silinir (kapatmayan
   kullanıcının bilgisayarında veriler kalır; tarayıcının site verilerini silmek de yeter).
4. Düğümü kaldırın:

```powershell
.\deploy\windows\Uninstall-Yanki.ps1 -DataDir D:\YankiData -WhatIf
.\deploy\windows\Uninstall-Yanki.ps1 -DataDir D:\YankiData -RemoveData   # servis, güvenlik duvarı, olay kaynağı,
                                                                         # program, yapılandırma, log ve indeks
```

   MSI ile kurulmuşsa: `docs/operations.md` §10, "Kaldırma" (`Stop-Service`, `msiexec /x`, sonra veri klasörü,
   `HKLM\SOFTWARE\Yanki` ve güvenlik duvarı kuralları elle).
5. Medya düğümünü kaldırın (medya düğümünde, yükseltilmiş Windows PowerShell 5.1):

   ```powershell
   .\deploy\livekit\Install-LiveKitService.ps1 -Remove -WhatIf
   .\deploy\livekit\Install-LiveKitService.ps1 -Remove   # hizmet, LiveKit güvenlik duvarı grubu, kalan livekit-server.exe
   ```

   `-Remove` `InstallDir`'deki ve log klasöründeki dosyaları bırakır (`docs/operations.md` §4.2). Onları elle silin:
   `C:\Program Files\LiveKit` (API sırrını taşıyan `livekit.yaml` ve TURN sertifikasının özel anahtarı oradadır) ve
   `%ProgramData%\Yanki\logs\livekit`. Medya düğümü Yankı ile aynı sunucudaysa bunu 4. adımdan önce ya da sonra yapmak
   fark etmez. Medya düğümünün anahtarı Yankı'nın veritabanındaki anahtar halkasındadır ve veritabanıyla gider.
6. Veritabanını DBA kaldırır (betikler veritabanına hiç dokunmaz). İndeks klasörü silinmiş olsa da birimde şifresiz bir kopya
   kalmamalıdır: §3.3'teki şifreleme bunun içindir.
7. Kurumun tarafında: SPN, DNS kayıtları (Yankı ve TURN adı), sertifikalar (Yankı'nınki ve TURN'ünki; yetkiliden iptal),
   gMSA, tarayıcı ilkesi (§5'teki Edge ilkeleri dahil), yönetici grubu, medya düğümü için ağ ekibinin açtığı yollar ve
   verildiyse ikinci adres; masaüstü uygulamasını kuran katılımcılar onu "Yüklü uygulamalar"dan kaldırır (kullanıcı verisi
   `%LOCALAPPDATA%\Yanki\Desktop`'ta kalır; `docs/operations.md` §17.6).

## 10. Marka dosyaları (P16 (a))

Marka renkleri, uygulama içindeki logo ve uygulamanın gösterdiği ürün adı tek dosyadadır:
`clients/packages/tokens/src/brand.ts` (değiştirdikten sonra `YANKI_UPDATE_TOKENS=1 pnpm --filter @yanki/tokens test`;
renk karşıtlığı testi okunamayan bir rengi reddeder). Ondan türetilmeyen, ayrı değiştirilen dosyalar:

| Ne | Dosya | Not |
|---|---|---|
| Sekme simgesi | `clients/apps/web/src/shell/favicon.svg` | `brand.ts`'nin logosunun açık temadaki rengiyle çizilmiş ayrı bir kopya; derleme `assets/` altına özetli adla koyar. |
| Sayfa başlığı | `clients/apps/web/index.html` (`<title>`) | Açılıştaki başlık. Uygulama açıldıktan sonra başlığı `brand.ts`'deki adla kendisi yazar (okunmamış sayacıyla: "(3) Yankı"). |
| Kurulum simgesi | yok | MSI'nin Programlar listesindeki simgesi (`ARPPRODUCTICON`) ve `yanki.exe`'nin simgesi (`ApplicationIcon`) bugün tanımlı değildir; eklenirse `deploy/windows/msi/Yanki.Server.wxs` ve `server/src/Yanki.Server/Yanki.Server.csproj`'a girer. MSI'nin üretici adı ve Programlar listesindeki bağlantıları da (`Manufacturer`, `ARPHELPLINK`, `ARPURLINFOABOUT`, `ARPCONTACT`) aynı `.wxs` dosyasındadır. |
| Masaüstü simgesi | `clients/apps/desktop/src-tauri/icons/icon.ico` | Tek dosya: uygulama onu `clients/apps/desktop/src-tauri/tauri.conf.json`'dan (`icon`) alır; `deploy/desktop/Build-DesktopMsi.ps1` aynı dosyayı MSI'nin Programlar listesindeki simgesi yapar (`ARPPRODUCTICON`, `deploy/desktop/Yanki.Desktop.wxs`). Kabuğun kendi metinlerindeki ürün adı da `brand.ts`'den gelmez: `app_name`, `clients/apps/desktop/src-tauri/src/i18n.rs`. |

## 11. Tarihçe: geliştirme makinesindeki betikli pilot (2026-12-02 ile 2026-12-10 arası; K2 (b), P21)

Sahip pilotun yerini seçmeden önce, M3'ün 8. satırı için bir hafta bu kılavuzun kurulumuyla değil, geliştirme makinesinde bir
düzenekle koşuldu ve temiz kapandı (kayıt: `docs/m3-pilot.md`; düzenek `clients/tools/pilot`): tek düğüm, bütün roller,
`Production` ortamı, kayıp denetimi açık (§3.4); depodan §3.1'deki gibi yayınlanmış `yanki.exe`, hizmet olarak değil süreç
olarak; yalnız `127.0.0.1`'de; kendi LocalDB örneğinde kendi veritabanı. Kullanıcılar 20 betikli istemciydi (kurulu Edge ve
Chrome'da web uygulaması), bir de Sonnet ve Haiku ajanlarının sürdüğü koltuklar; oturumlar uçtan uca düzeneğin yolundan,
tohumlanmış oturumla açıldı (dizin yok).

Bu kılavuzdan değişmeden uygulananlar: günün raporu ve okunuşu (§6.1), başarısız günün tanımı (§6.2), yükseltmenin sırası
(§7: yayınla, durdur, `yanki migrate`, başlat; düzenekte tek komut). O biçimin **sınamadıkları**: §3'teki kurulum (betik,
MSI, hizmet hesabı, sertifika, güvenlik duvarı), §3.6'daki hizmetin yeniden başlatılması (düzenekte düğümü gözetmen yeniden
başlatıyordu), §4'teki dizinle oturum açma (Kerberos, LDAP, OIDC) ve §8'deki yedek. Bunlar M4'ün başına
adlandırılmış istisna olarak geçti (P21 (b)); kurulumun ve girişin laboratuvarda gösterilenleri `docs/m5-pilot-rehearsal.md`'dedir.

**O biçim aramalar için hiçbir şey göstermedi ve M5'in 13. satırının pilotu sayılmaz.** Düzenekte medya düğümü yoktur
(`clients/tools/pilot` LiveKit başlatmaz): medya düğümü yazılmamış bir düğüm aramaları duyurmaz, yani betikli istemciler ve
ajanlar arama düğmesini hiç görmez. Medya düğümü eklense de o biçimde kimsenin kulağı ve gözü yoktur: ses ve görüntünün
kalitesi, gerçek zil bildirimi ve düğmeleri, masaüstünden ekran paylaşımı, kullanılmış bir tarayıcı profilinde zilin sesi,
yönetici olmayan kişinin kurulumu ve kişinin oturumuna bağlı masaüstü davranışları (§6.7'nin bütün listesi) gerçek kişiler ve
gerçek istemci bilgisayarları ister. Aramaların otomatik kanıtı başka yerdedir: gerçek medya sunucusuyla web akışları ve
kabuğun senaryoları (`clients/apps/web/e2e`, `clients/apps/desktop/README.md` "Gerçek arama") ve M5'in ölçüm paketleri
(`docs/m5-measurements.md`).
