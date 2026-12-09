# Yankı pilot kılavuzu (M3)

Durum: adım A (2026-12-01). Pilotun yeri, katılımcıları ve tarayıcıları henüz sahibin kararıdır (`docs/m3-plan.md` K2); bu
belge o kararlara bağlı olmayan her şeyi yazar. Kurulumun kendisi, haftanın akışı ve kaydı adım B'dir.

Pilot, M3'ün çıkış kriterinin 8. satırıdır (`docs/m3-plan.md` §1.3): **20 kişi, bir hafta, tek düğüm, kayıp 0**. Kanıtı
kayıp denetimidir (T12): o gün oturum açmış her istemci o gün en az bir denetim tamamlar, uyuşmazlık 0'dır, kullanıcının
çözmediği kalıcı işlem hatası 0'dır.

Bu belgeyi Yankı'yı hiç görmemiş bir Windows yöneticisi okur: cuma kurar, pazartesi "bir mesaj neden yok?" sorusuna yanıt
arar. Ayrıntısı başka belgede olan her adım oraya işaret eder; tekrar edilmez. Komutlardaki adlar örnektir
(`corp.example`, `yanki.corp.example`, `CORP\yanki$`, `D:\YankiData`): kendi ortamınızın adlarıyla değiştirin.

## 0. Önce okuyun: bugünkü sürümde pilotu durduran ve zorlaştıran açıklar

Kılavuz ürünü bugünkü hâliyle anlatır. Aşağıdakiler ürünün eksikleridir; her birinin düzeltmesi lidere bildirildi.

| # | Açık | Sonucu | Ne zamana kadar |
|---|---|---|---|
| A1 | Kapandı: web uygulaması kayıp denetimini kendisi başlatır (ne zaman: §6.1). | — | — |
| A2 | Düzeltmeyi taşıyan sürümlerde (2026-12-08'den sonraki `main`) kapandı; **daha eski sürümlerde, hâlâ çalışan pilotun 2026-12-06 sürümü dahil, kusur durur: yandaki sütundaki yolu izleyin** (2026-12-09, gerçek serviste görüldü: `Start-Service`'ten 771 ms sonra verilen durdurma 0 ile bitti, 3851 yazılmadı, servis yeniden başlatılmadı; `docs/m4-measurements.md` §11.2). Görüldü (2026-12-08, laboratuvarın sınama düğümü): kendini durduran (süreç kodu 4, SCM'ye 1067) düğüm iki kurulum yolunda da yeniden başlatıldı, tam açılmış düğümün istenen durdurması 0 ile bitti ve yeniden başlatılmadı (§3.6, `docs/m4-measurements.md` §9.3). Aynı gün görülen kusur (**açılmakta olan** düğüme istenen durdurma düğümü 4 ile bitirdi, olay 3851 yazıldı, SCM onu yeniden başlattı) bu sürümde düzeltildi: açılış sırasında gelen durdurma istenen durdurmadır, 0 ile biter, 3851 yazılmaz (`docs/operations.md` §12.5). | Düzeltmeden önceki bir sürümde: servis yeni başladıysa ya da kurtarma eylemiyle yeniden başlatıldıysa, durdurma (`Stop-Service`, MSI yükseltmesi ya da kaldırma) hizmeti durdurmayabilir ve 3851 yanlış bir "host failed" satırı olur: durdurmadan önce düğümün açılmasını bekleyin (`/readyz` cevap veriyor), durdurduktan birkaç saniye sonra `Get-Service Yanki` ile bakın. | Pilotu durdurmaz. Pilot düğümünde tatbikat **ayarlanmaz**. |
| A3 | Kapandı: karar bekleyen beş bağımlılığı sahip 2026-12-08'de koşullarıyla kabul etti; `THIRD-PARTY-NOTICES.md` onları "Accepted by the owner's decision" bölümünde koşullarıyla listeler ve karar bekleyen paket yoktur. Lisansı ya da getirdiği malzeme değişen ya da yeni gelen bir paket yine karar bekler (kural: `docs/operations.md` §4.1, "Çıkış kodu 2" ve "Sahibin kararıyla kabul edilenler"). | – | – |
| A4 | Kapandı: `yanki config validate` düğümün bağladığı her bölümü (kayıp denetimi dahil) yazdırır; türüne çevrilemeyen bir değer (bool, sayı, süre, enum) anahtarı ve beklenen biçimi söyleyen tek satır ve çıkış kodu 3'tür. | – | – |

## 1. Sahibin kararları ve tedarik edilecekler (yöneticinin karşılaştığı sırayla)

1. **Pilotun yeri**: hangi sunucu (laboratuvar mı, ayrı bir sunucu mu), hangi etki alanı, hangi SQL Server.
2. **Katılımcılar**: 20 kişinin listesi (etki alanı hesapları) ve bir haftalık takvim.
3. **Tarayıcılar**: sahibin kararıdır; **Edge ve Chrome önerilir** (ikisi de Kerberos ile sessiz girişi grup ilkesiyle
   destekler; uçtan uca testler bu iki motorla yazıldı).
4. **Giriş yolu**: Windows tümleşik girişi (Kerberos), LDAP formu, ADFS (OIDC) ya da birkaçı. Kerberos için tarayıcı grup
   ilkesi gerekir (§2).
5. **Adlar ve sertifika**: kullanıcıların açacağı ad (`yanki.corp.example`), DNS kaydı, o adı taşıyan sertifika.
6. **Hesaplar**: gMSA (`CORP\yanki$`), SQL Server'da girişi, yönetici grubu (`adminGroupDn`).
7. **Pilotun sorumlusu**: her sabah raporu okuyacak ve sorun olduğunda kayıtları toplayacak kişi (§6).

## 2. Ön koşullar

Ayrıntılar `docs/operations.md`'dedir; tek düğümlü pilotun seçimleri aşağıdadır.

| Ne | Nerede | Pilotun seçimi |
|---|---|---|
| Windows Server 2022/2025, etki alanı üyesi, x64 | `docs/operations.md` §1 | Tek sunucu, bütün roller (`all`): `api`, `worker`, `search`, `push-relay`. LiveKit kurulmaz (aramalar M5'tedir); dosya payı gerekmez (ekler M4'tedir); yük dengeleyici gerekmez. |
| SQL Server (2025 önerilir) ve veritabanı izinleri | §1, §4.1 "SQL izinleri" | Veritabanını kurulumdan önce DBA boş olarak kurar, gMSA'ya kullanıcı ve `db_datareader` + `db_datawriter`, kurulumu yapan hesaba `db_owner` verir (§3.2; komutlar `docs/operations.md` §4.1); şemayı `yanki migrate` kurar. SQL Server'ın sertifikası düğümün güvendiği bir CA'dan olmalıdır: değilse `Encrypt=true` bağlantısı "The certificate chain was issued by an authority that is not trusted" ile kurulamaz (`TrustServerCertificate=true` yalnız laboratuvar içindir). |
| gMSA ve "Log on as a service" | §2 | `CORP\yanki$`. LocalSystem yalnız laboratuvar içindir. |
| SPN | §2, §11.1 | `HTTP/yanki.corp.example` yalnız gMSA'da. Port SPN'e girmez. |
| Sertifika | §3 | Konu ya da SAN `yanki.corp.example`; `LocalMachine\My`'de, özel anahtarını gMSA okuyabilir. |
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

`Fail` satırı varsa durun ve onu giderin.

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

Çıktı beklediğiniz gibiyse aynı komutu `-WhatIf` olmadan çalıştırın. Betiğin yaptıkları `docs/operations.md` §4.1
"Betik yolu"ndadır. Pilot için önemli olanlar:

- **Komuttan önce DBA veritabanını boş olarak kurar ve gMSA'ya kullanıcı verir** (`docs/operations.md` §4.1 "Önce
  veritabanı ve servis hesabı": `CREATE DATABASE`, gMSA'nın girişi ve kullanıcısı, `db_datareader` + `db_datawriter`,
  kurulumu yapan size `db_owner`). Komut şemayı bu veritabanına `yanki migrate` ile kurar, servisi başlatır ve düğüm
  **hazır olana kadar** bekler (en çok 120 sn, `-ReadyTimeoutSeconds`); hazır olunca "Install complete: the node answers
  ready." der ve 0 ile biter. Servis ilk açılışında veritabanına giremezse komut "Installed, NOT READY" der, düşen
  denetimi düğümün yazdığı gibi basar (ör. `sql: … (SQL error 4060)`: gMSA'nın veritabanında kullanıcısı yok) ve **2** ile
  biter; `doctor`'ın `sql` satırı yine OK olabilir, çünkü `doctor` sizin kimliğinizle bağlanır (`checkedAs`). O zaman DBA
  kullanıcıyı ekler; düğüm yeniden başlatılmadan birkaç saniye içinde hazır olur (`/readyz` 200; laboratuvarda yetkiden 6,8 sn sonra, `docs/m4-measurements.md` §11.2).

- `-PublicUrl` kullanıcıların tarayıcıda açacağı adrestir, **portuyla birlikte** (yük dengeleyici yoksa 8443). Oturum çerezi
  yalnız bu kökenden kabul edilir; yanlışsa sayfa açılır ama kimse giriş yapamaz (§4.4).
- Güvenlik duvarı adımı 8443'ü Domain profilinde açar. 443 kullanmak isterseniz `-Urls https://+:443 -SkipFirewall` verip
  `.\deploy\windows\Set-YankiFirewall.ps1 -HttpsPort 443` çalıştırın; `-PublicUrl` portsuz olur.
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

`doctor`'ın satırları `docs/operations.md` §9 ve §11.6'dadır. **M4 yapısıyla iki satır daha vardır** ve dosya payı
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

## 6. Haftanın günlük işi

### 6.1 Rapor ne zaman ve nerede okunur

Kayıp denetiminin günleri **UTC günüdür**: Türkiye saatiyle 03:00'ten ertesi gün 03:00'e. Bir günün raporu 03:00'ten sonra,
o gün açık kalan sekmelerin son denetimlerine zaman tanımak için sabah iş başında okunur.

Admin paneli: sol şeritte **Yönetim** → **Kayıp denetimi**. "Gün (UTC)" alanında dünü seçin. Ekran şunları gösterir:

- "<gün>: kayıp denetimi yanıtlayan düğümde açık." **"kapalı" yazıyorsa o günün kanıtı yoktur** (§3.4).
- "Yüklenen N satırın M tanesi günü başarısız yapıyor." M, Sonucu "Tamamlanmadı", "Uyuşmazlık" ya da "Kalıcı hatalı işlem"
  olan satırların toplamıdır (§6.2). Bu sayı **yalnız yüklenmiş satırları** sayar: "Listenin sonu" yazana kadar
  "Sonraki sayfa"ya basın (20 kişide genellikle tek sayfadır; sayfa 200 satırdır).
- Satır başına (oturum başına bir satır; aynı kişinin iki tarayıcısı ya da iki girişi iki satırdır): **Sonuç**, kullanıcı,
  oturum, platform, sürüm, ilk görülme, son denetim, denetimler / özet istekleri, denetlenen konuşma, **uyuşmazlık**, **kalıcı
  hatalı işlem**. Sonuç "Tamam" ise satır temizdir; öteki üç değer ("Tamamlanmadı", "Uyuşmazlık", "Kalıcı hatalı işlem")
  günü başarısız yapar (§6.2). Saatler tarayıcının saat dilimindedir (ekranın üstünde yazar); gün UTC günüdür.

Satırı o oturumun o günkü ilk başarılı eşitlemesi (ya da ilk denetimi) doğurur. O gün hiç bağlanmayan kişinin satırı yoktur;
bu bir eksik değildir.

Web uygulaması denetimi kendisi başlatır; kullanıcı bir şey yapmaz. Oturum sunucunun sohbet listesini aldıktan 1–3 sn sonra
(açılış ekranını geciktirmez), oturum başına UTC gününde bir kez: aynı gün yeniden yüklenen sayfa ya da ikinci sekme yeniden
denetlemez. Açık kalan sekme ertesi UTC gününün ilk saatinde (00:05–01:05 UTC, Türkiye saatiyle 03:05–04:05) yeniden denetler;
bilgisayar uyuyorsa uyandığında. Bağlantı yokken beklemez, bağlantı dönünce denetler; bildirimi sunucuya ulaşmayan denetim
1, 2, 4 … 30 dakikalık aralarla yeniden denenir. UTC gece yarısından hemen önce açılan oturum denetimi gece yarısından önce
bitirmeye çalışır. Denetim yalnız son denetimden beri değişen konuşmalara özet ister (elli konuşmalı biri için sıradan bir
günde birkaç on istek, sunucunun kişi başına günlük 2.000 bütçesinin çok altında). O gün denetim bittikten sonra kalıcı hatalı
gönderimlerin sayısı değişirse (bir gönderim sonradan kalıcı hataya düşer ya da kullanıcı birini yeniden dener veya siler)
sekme 30 sn sonra yeniden denetler; satır o günün son denetiminin sayısını gösterir.

### 6.2 Başarısız gün (§1.3 madde 8)

Bir gün şu durumların **herhangi birinde** başarısızdır:

1. Ekran o gün için "kapalı" diyor.
2. Bir satırın Sonucu **"Tamamlanmadı"**: o oturum o gün hiç denetim bitirmedi ya da bitirdiğini bildiremedi. Birkaç saniye
   yaşamış bir oturum da sayılır (sohbet listesi geldikten sonraki 1–3 sn dolmadan kapanan sekme denetlemez): çıkış kriteri
   ancak eksiksiz kapsamayla kapanır. Böyle bir satırda "Son denetim" boştur; "İlk görülme" oturumun o günkü ilk eşitlemesidir ve oturumun ne
   kadar yaşadığını söylemez. Bütün gün açık kalmış ama bağlantısı hiç dönmemiş bir sekme de, birkaç saniyelik bir sekme de
   böyle görünür; satırı "kısa ömürlü" diye geçmeyin, araştırın.
   Ürün bir oturumun o günkü etkinliğini başka bir yerde göstermez (düğüm logu oturum başına satır yazmaz). Bakılacaklar:
   **Yönetim → Oturumlar**'da kullanıcıyı arayın (oturum hâlâ etkinse "Açılış" zamanı ve tarayıcısı görünür), aynı oturumun
   İstemci hataları ekranındaki raporları ve kullanıcının kendisi (o gün sekme açık mıydı, ne kadar).
3. Sonuç **"Uyuşmazlık"** (Uyuşmazlık sütunu > 0): istemcinin elindeki mesajlar sunucudakilerle tutmadı. Bu, kayıp şüphesidir; o gün
   §6.4'teki her şeyi toplayın.
4. Sonuç **"Kalıcı hatalı işlem"** (o sütun > 0): istemcinin o günkü son denetiminde, gönderilemeyip kalıcı hataya düşmüş
   ve kullanıcının henüz çözmediği (yeniden denemediği ya da silmediği) gönderimler vardı. Sayı değiştikçe istemci yeniden
   denetlediğinden (§6.1) bu, oturumun o günkü son durumudur; gün içinde düşüp aynı gün çözülen bir gönderim sayılmaz.
   (Sunucunun kendi "tamam" bayrağı bunu saymaz; ekranın Sonuç sütunu sayar.)

4. maddedeki sayaç yalnız gönderimleri sayar. Kalıcı hataya düşen bir düzenleme, silme ya da tepki kuyruktan çıkar, mesaj
sunucudaki hâline döner ve hata yalnız kullanıcının ekranında görünür: ürünün kaydında (İstemci hataları ekranı dahil) izi
yoktur. Böyle bir hatayı kullanıcı söylerse kaydedin (günü kendiliğinden başarısız yapmaz, sahibe sorulur).

### 6.3 Her sabahın öteki bakışları (beş dakika)

| Ekran (Yönetim → …) | Neye bakılır |
|---|---|
| İstemci hataları | Son 24 saat; özellikle `audit_mismatch`, `unhandled`, `chunk_load`, `csp_violation` (web uygulamasının gönderdikleri, `docs/operations.md` §12.2). Raporlar ayıklanmıştır. |
| Düğümler | Düğüm görünüyor mu, sürüm beklenen mi, "Başlama" zamanı bir yeniden başlatmayı gösteriyor mu. |
| Metrikler | `ws.request_ms{type=sendMessage}` p99 (bütçe 30 ms), `delivery.resyncs` ve `delivery.queue_overflows` (0 olmalı), `http.5xx`, `ws.connections`. Serilerin anlamı: `docs/operations.md` §12.1. |
| Arama dizini | Hazır mı, besleme gecikmesi. |

Sunucuda: `Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Yanki'; StartTime = (Get-Date).AddDays(-1) }`
(Yankı'nın Warning ve üzeri satırları ile Warning'leri kapatan iki Information satırı: 3855'i 3857, 4000'i 4001 kapatır, 3857 her açılışta da bir kez, 4001 pay ayarlıysa ve düğüm `api` ya da `worker` rolündeyse her açılışta da bir kez yazılır; `docs/operations.md` §12.5) ve Sistem günlüğünde Service Control Manager'ın `Yanki` servisiyle ilgili olayları
(beklenmeyen yeniden başlatmalar).

### 6.4 Bir sorun olduğunda toplanacaklar

Gönderilecekler (mesaj içeriği hiçbirinde yoktur; kullanıcı kimlikleri GUID'dir):

| Ne | Nerede | Nasıl |
|---|---|---|
| Düğüm logları | `D:\YankiData\logs\yanki<yyyyMMdd>.log` (JSON, gün başına bir dosya), `D:\YankiData\logs\yanki-startup.log` | Olayın günü ve bir önceki günün dosyaları |
| Windows günlükleri | Uygulama (kaynak `Yanki`), Sistem (Service Control Manager) | `wevtutil epl Application yanki-app.evtx /q:"*[System[Provider[@Name='Yanki']]]"` ve `wevtutil epl System yanki-sys.evtx /q:"*[System[Provider[@Name='Service Control Manager']]]"` |
| Kayıp denetimi satırları | Admin paneli, ya da veritabanından (salt okunur) | Aşağıdaki sorgu |
| İstemci hata raporları | Admin paneli → İstemci hataları, ya da veritabanından | Aşağıdaki sorgu |
| Düğümün metrikleri | Admin paneli → Metrikler; ya da `metrics_1m` | Olayın ±1 saati |
| Kurulum ve yapılandırma | `D:\YankiData\appsettings.json`, `appsettings.Local.json` | Bağlantı dizesinde parola varsa silin |
| `doctor` çıktısı | `& 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir D:\YankiData` | Olaydan sonra bir kez |
| Katılımcının anlattığı | Saat, ne yaptığı, ekranda yazan | Mesaj metni istenmez |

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

`platform` sayıdır: 1 web (`docs/data-model.md`, `DevicePlatform`).

## 7. Pilot sırasında yükseltme

v1'den önce sürümler arası karışık küme desteklenmez (`docs/m3-plan.md` P1); tek düğümde bu "bir bakım penceresinde
durdur, yükselt, başlat" demektir. Pencereyi mesai dışına koyun ve katılımcılara haber verin.

```powershell
Stop-Service Yanki   # düğüm boşaltır (30 sn): istemcilere yeniden bağlanmalarını söyler
.\deploy\windows\Install-Yanki.ps1 -SourceDir <yeni-yayın> -DataDir D:\YankiData
#   dosyaları değiştirir, yanki migrate çalıştırır, servisi başlatır, doctor çalıştırır;
#   appsettings.json, appsettings.Local.json ve servis hesabı korunur
```

Düğüm 443'le, `-SkipFirewall` verilerek kurulduysa (§3.2) yükseltme komutuna da **`-SkipFirewall` ekleyin**: betiğin
güvenlik duvarı adımı her çalıştırmada `Set-YankiFirewall.ps1`'i varsayılan 8443 portuyla çağırır; bayrak yoksa Domain
profilinde fazladan bir 8443 giriş kuralı açılır. Yeni yayın klasörüne `LICENSE.txt` ve `THIRD-PARTY-NOTICES.md`'yi §3.1'deki
gibi koyun.

MSI ile kurulmuş düğümde: `docs/operations.md` §6, "MSI ile kurulmuş düğümde aynı adım". Geri alma aynı yerdedir.

Açık sekmeler ne yapar:

- Bağlantı pencere boyunca kopar ve kendiliğinden döner. Bu sırada yazılanlar tarayıcıda kuyrukta bekler ve bağlantı
  dönünce gider; kaybolmaz.
- Yeni sürüm, henüz yüklenmemiş bir ekran parçası istendiğinde fark edilir: uygulama "Uygulamanın bir parçası yüklenemedi;
  yeni bir sürüm yayımlanmış olabilir" der ve "Sayfayı yeniden yükle" önerir.
- Yeni sürüm yerel depolamanın biçimini değiştirdiyse, yeni sürümle açılan ilk sekme eski sekmeyi kapatır; eski sekme
  bunu söyler, mesaj göndermez ve yeniden yüklemeyi önerir.
- Kayıp denetimi etkilenmez: satırlar aynı gün sürer. Yeniden başlatma düğümün bellekteki günlük özet bütçesini doldurur.

Yükseltmeden sonra: `readyz` 200, `doctor`'da Error yok, admin panelinde düğümün sürümü yeni sürüm.

## 8. Yedek ve geri yükleme

| Ne | Yedeklenir mi | Not |
|---|---|---|
| SQL Server `Yanki` veritabanı | **Evet** | Mesajlar, kullanıcılar, oturumlar, anahtar halkası, kayıp denetimi. Sıklık ve komutlar: `docs/operations.md` §7. |
| `D:\YankiData\appsettings.json`, `appsettings.Local.json` | **Evet** (değiştikçe) | Sırrı yoktur (Windows kimlik doğrulaması); kurulum yeniden üretebilir ama pilotun ayarları buradadır. |
| Sertifika, gMSA, SPN, DNS | Kurumun kendi süreciyle | Yankı'nın dışında durur. |
| Arama indeksi (`D:\YankiData\index`) | **Hayır** | SQL'den yeniden kurulur (§3.3). |
| Loglar | Hayır | Bir olayın kayıtları gerekiyorsa §6.4'teki gibi toplanır. |
| `C:\Program Files\Yanki` | Hayır | Yayından ya da MSI'den yeniden kurulur. |

Geri yükleme: `docs/operations.md` §7, "Geri yükleme sırası" (servisi durdurun, veritabanını geri yükleyin, **indeks
klasörünün içini silin**, servisi başlatın: indeks geri yüklenen veritabanından yeniden kurulur, `doctor`). Anahtar halkası
`LOCAL=machine` ile korunuyorsa veritabanı yalnız aynı makinede açılır; başka bir makinede OIDC istemci sırrı gibi korunan
değerler yeniden girilir (§2).

Geri yüklemeden sonra tarayıcılar sunucuda olmayan mesajları tutuyor olabilir: o günün kayıp denetimi uyuşmazlık gösterir.
Bu beklenen bir sonuçtur; geri yükleme günü raporda not edilir.

## 9. Pilotun sonunda kaldırma

1. Kanıtı saklayın: haftanın `loss_audits` ve `client_errors` satırları (§6.4'teki sorgular, her gün için), metrikler
   gerekiyorsa `metrics_1m`. Saklama süresi 30 gündür; sonra kendiliğinden silinirler.
2. Katılımcılardan **oturumu kapatmalarını** isteyin: tarayıcıdaki yerel veriler ancak böyle silinir (kapatmayan
   kullanıcının bilgisayarında veriler kalır; tarayıcının site verilerini silmek de yeter).
3. Düğümü kaldırın:

```powershell
.\deploy\windows\Uninstall-Yanki.ps1 -DataDir D:\YankiData -WhatIf
.\deploy\windows\Uninstall-Yanki.ps1 -DataDir D:\YankiData -RemoveData   # servis, güvenlik duvarı, olay kaynağı,
                                                                         # program, yapılandırma, log ve indeks
```

   MSI ile kurulmuşsa: `docs/operations.md` §10, "Kaldırma" (`Stop-Service`, `msiexec /x`, sonra veri klasörü,
   `HKLM\SOFTWARE\Yanki` ve güvenlik duvarı kuralları elle).
4. Veritabanını DBA kaldırır (betikler veritabanına hiç dokunmaz). İndeks klasörü silinmiş olsa da birimde şifresiz bir kopya
   kalmamalıdır: §3.3'teki şifreleme bunun içindir.
5. Kurumun tarafında: SPN, DNS kaydı, sertifika, gMSA, tarayıcı ilkesi, yönetici grubu.

## 10. Marka dosyaları (P16 (a))

Marka renkleri, uygulama içindeki logo ve uygulamanın gösterdiği ürün adı tek dosyadadır:
`clients/packages/tokens/src/brand.ts` (değiştirdikten sonra `YANKI_UPDATE_TOKENS=1 pnpm --filter @yanki/tokens test`;
renk karşıtlığı testi okunamayan bir rengi reddeder). Ondan türetilmeyen, ayrı değiştirilen dosyalar:

| Ne | Dosya | Not |
|---|---|---|
| Sekme simgesi | `clients/apps/web/src/shell/favicon.svg` | `brand.ts`'nin logosunun açık temadaki rengiyle çizilmiş ayrı bir kopya; derleme `assets/` altına özetli adla koyar. |
| Sayfa başlığı | `clients/apps/web/index.html` (`<title>`) | Açılıştaki başlık. Uygulama açıldıktan sonra başlığı `brand.ts`'deki adla kendisi yazar (okunmamış sayacıyla: "(3) Yankı"). |
| Kurulum simgesi | yok | MSI'nin Programlar listesindeki simgesi (`ARPPRODUCTICON`) ve `yanki.exe`'nin simgesi (`ApplicationIcon`) bugün tanımlı değildir; eklenirse `deploy/windows/msi/Yanki.Server.wxs` ve `server/src/Yanki.Server/Yanki.Server.csproj`'a girer. MSI'nin üretici adı ve Programlar listesindeki bağlantıları da (`Manufacturer`, `ARPHELPLINK`, `ARPURLINFOABOUT`, `ARPCONTACT`) aynı `.wxs` dosyasındadır. |
| Masaüstü simgeleri | yok | Masaüstü istemcisi M4'tedir. |

## 11. Sahibin kararına kadarki biçim: geliştirme makinesinde betikli istemciler ve ajanlar (K2 (b), P21)

Sahip pilotun yerini seçene kadar pilot bu kılavuzun kurulumuyla değil, geliştirme makinesinde bir düzenekle koşar
(`docs/m3-pilot.md`; düzenek `clients/tools/pilot`): tek düğüm, bütün roller, `Production` ortamı, kayıp denetimi açık
(§3.4); depodan §3.1'deki gibi yayınlanmış `yanki.exe`, hizmet olarak değil süreç olarak; yalnız `127.0.0.1`'de; kendi LocalDB
örneğinde kendi veritabanı. Kullanıcılar 20 betikli istemci (kurulu Edge ve Chrome'da web uygulaması) ve Sonnet ve Haiku
ajanlarının sürdüğü koltuklardır; oturumlar uçtan uca düzeneğin yolundan, tohumlanmış oturumla açılır (dizin yok).

Bu kılavuzdan değişmeden geçenler: günün raporu ve okunuşu (§6.1), başarısız günün tanımı (§6.2), yükseltmenin sırası
(§7: yayınla, durdur, `yanki migrate`, başlat; düzenekte tek komut). Bu biçimin **sınamadıkları**: §3'teki kurulum (betik,
MSI, hizmet hesabı, sertifika, güvenlik duvarı), §3.6'daki hizmetin yeniden başlatılması (düzenekte düğümü gözetmen yeniden
başlatır), §4'teki dizinle oturum açma (Kerberos, LDAP, OIDC) ve §8'deki yedek. Bunlar gerçek pilotla birlikte M4'ün başına
adlandırılmış istisna olarak geçer (P21 (b)).
