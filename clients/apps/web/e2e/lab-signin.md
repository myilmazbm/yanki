# Laboratuvar: gerçek tarayıcıda Negotiate, OIDC ve LDAP girişi

`docs/m3-plan.md` risk 6 ve `m3-quality`: web uygulamasının üç giriş yolu gerçek bir tarayıcıda, gerçek bir dizinle, pilot
gününden önce denenir. Bu liste laboratuvar penceresinde bir kişi tarafından elle izlenir; otomatik değildir. Her adımda ne
görüldüğü ve not edilecekler yazılıdır. Adresler örnektir (`yanki.corp.example`); gerçek ad, adres ve hesap bu depoya
yazılmaz, notlar laboratuvarda kalır.

## Hazırlık

- [ ] Düğüm, web uygulamasıyla (MSI ya da `Install-Yanki.ps1`; `docs/operations.md` "Web uygulaması") https üzerinde
      çalışıyor; `Yanki:Server:PublicUrl` kullanıcıların açtığı adres (`https://yanki.corp.example`).
- [ ] Sertifika tarayıcının güvendiği bir CA'dan; adres çubuğunda uyarı yok.
- [ ] Servis hesabı (gMSA) üzerinde `HTTP/yanki.corp.example` SPN'i tek kayıt (`setspn -Q`).
- [ ] Denemede kullanılacak tarayıcılar: Edge (Chromium) ve pilotta seçilen öteki (K2). Sürümleri not edilir.
- [ ] Etki alanına üye bir istemci makine ve iki deneme hesabı: biri Yankı'da etkin, biri devre dışı.
- [ ] Sunucu logu ve `audit_logs` okunabilir (olay 2411/2412, `sign_in.*` satırları).

## 1. Negotiate (Windows hesabıyla sessiz giriş)

- [ ] Edge'de adres intranet bölgesinde ya da `AuthServerAllowlist` ilkesinde (grup ilkesi; kullanılan yol not edilir).
- [ ] Etki alanı hesabıyla oturum açılmış istemcide yeni bir InPrivate olmayan pencerede `https://yanki.corp.example/`
      açılır. Görülmesi gereken: kısa süre "Windows hesabınızla giriş yapılıyor…", ardından parola sorulmadan sohbet listesi.
- [ ] Geliştirici araçlarında `POST /api/v1/auth/negotiate` isteğinin protokolü `http/1.1` (HTTP/2 açık dinleyicide de).
- [ ] `klist`'te `HTTP/yanki.corp.example` bileti; sunucu logunda olay 2411 `Kerberos`; audit `data.method = "kerberos"`.
- [ ] Aynı adres IP ile açılır: NTLM'e düşer, sessiz giriş olmaz, giriş sayfası Windows yöntemi reddedildi der (olay 2412),
      tarayıcı parola penceresi **açmaz**.
- [ ] Devre dışı hesapla: giriş sayfası "Windows hesabınızla giriş yapılamadı" der; parola penceresi yok.
- [ ] Oturumu kapat: giriş sayfası "Oturum kapatıldı" der ve **kendiliğinden yeniden giriş yapmaz**; sayfa yenilenince
      sessiz giriş yeniden olur (beklenen; not edilir).
- [ ] **Etki alanında olmayan (ya da adresi intranet bölgesinde saymayan) bir istemcide** giriş sayfası açılır. Beklenen:
      sessiz deneme reddedilir, öteki yöntemler görünür, tarayıcı parola penceresi **açmaz**. Ön gözlem (2026-12-02,
      geliştirme makinesi, akış testlerinin başsız Edge'i, adres IP): sessiz denemenin `401 WWW-Authenticate: Negotiate`
      yanıtında Edge işletim sisteminin kimlik penceresini ("Bu siteye erişmek için oturum açın") açtı. Laboratuvarda
      aynısı görülürse sessiz denemenin ne zaman yapılacağı (her açılışta, yönetici ayarıyla, yalnız düğmeyle) karara gider.
- Not edilecekler: tarayıcı ve sürümü, intranet ayarının yolu, ilk girişin süresi (göz kararı), görülen her uyarı.

## 2. OIDC (kurumsal hesapla giriş; ADFS ya da başka sağlayıcı bulunduğunda)

- [ ] Kaynak admin API ile tanımlı (`docs/identity-oidc.md` "ADFS kurulumu"), yönlendirme URI'si
      `https://yanki.corp.example/api/v1/auth/oidc/callback`.
- [ ] Giriş sayfasında "<kaynak adı> ile giriş yap" düğmesi görünür; basınca sağlayıcının sayfasına gidilir, kimlik
      bilgileri girilir, uygulamaya dönülür ve sohbet listesi açılır.
- [ ] Geliştirici araçlarında dönüşte `__Host-yanki_oidc_*` çerezi gönderilir (`SameSite=Lax`, üst düzey GET) ve
      `__Host-yanki_session` yazılır; adres çubuğunda kod ya da belirteç kalmaz.
- [ ] Sağlayıcıda "iptal": uygulamanın giriş sayfası "Giriş kimlik sağlayıcısında tamamlanmadı" der (`?error=oidc_provider`);
      JSON yanıtında kalınmaz.
- [ ] Yankı'da olmayan ya da devre dışı hesap: "Hesabınız Yankı'yı kullanamıyor" (`oidc_account`).
- [ ] Dönüş adresi elle ikinci kez açılır (eski `state`): "Bu giriş denemesi artık geçerli değil" (`oidc_expired`).
- [ ] Audit `sign_in.oidc|success`; `objectGUID` talebinin iki biçimi (metin ve base64) birer girişle.
- Not edilecekler: sağlayıcı ve sürümü, talep kuralı, görülen her hata kodu ve iletisi.

## 3. LDAP formu (kullanıcı adı ve parola)

- [ ] Giriş sayfasında "Kullanıcı adı ve parola" bölümü; ad `kullanici@corp.example` biçiminde ister.
- [ ] Doğru parola: sohbet listesi açılır.
- [ ] Yanlış parola, devre dışı hesap ve bilinmeyen kullanıcı: üçünde de aynı ileti ("Kullanıcı adı ya da parola yanlış").
- [ ] Art arda yanlış denemelerden sonra "Çok fazla deneme" ve kalan süre; AD'de `badPwdCount` kilitleme eşiğinin altında.
- [ ] `DOMAIN\kullanici` ya da boşluklu ad: form biçim uyarısı verir, istek gitmez.
- [ ] Parola alanı tarayıcının parola yöneticisine önerilir (`autocomplete`), sayfa kaynağında ya da adreste parola yok.
- Not edilecekler: LDAPS ya da imzalı bind, ilk girişin süresi, görülen her ileti.
- Laboratuvarda koşuldu (2026-12-08, `docs/m4-measurements.md` §9.5): kurulu Edge, başsız, düğümün sertifikası yalnız
  deneme bağlamınca kabul edildi. Bu bölümün maddeleri geçti (boşluklu ad ve sayfa kaynağı denenmedi, adres denendi).
  "Çok fazla deneme" iletisi kalan süreyi saniye olarak verir ("… 899 saniye sonra yeniden deneyin."). "Her yöntemden
  sonra"nın ilki ve üçüncüsü geçti (konsolda yalnız beklenen 401/429 ve kesilen Windows denemesi); ikincisinin iletisi
  panelden iptalle değil, dizinde devre dışı bırakılıp eşitlenen kullanıcıda görüldü.

## Her yöntemden sonra

- [ ] Sohbet listesi, bir sohbet açma ve bir mesaj gönderme çalışır (WebSocket çerezle bağlanır).
- [ ] Yönetici panelinden oturum iptal edilir: açık sekme giriş sayfasına döner, "Oturumunuz kapatıldı. Devam etmek için
      yeniden giriş yapın." der (laboratuvarda, dizinde devre dışı bırakılıp eşitlenen kullanıcının açık sayfasında görüldü).
- [ ] Geliştirici araçları konsolunda içerik güvenliği politikası ihlali yok.
- Sonuç (yöntem başına geçti/kaldı ve notlar) pilot kaydına yazılır; kalan her madde lidere gider.
