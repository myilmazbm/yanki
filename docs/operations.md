# Yankı işletim kılavuzu

Windows Server 2022/2025 üzerinde Yankı kurmak, yükseltmek, yedeklemek ve arızasını bulmak.
Mimari için `docs/architecture.md`, medya spike'ı için `docs/livekit-windows-spike.md`.

Bütün betikler `deploy/windows/` ve `deploy/livekit/` altındadır ve PowerShell 5.1 uyumludur.
Durum değiştiren betikler yükseltilmiş oturum ister ve **`-WhatIf` destekler**; bir sunucuda ilk
kez çalıştırmadan önce her zaman `-WhatIf` ile çalıştırın. İstisnalar: salt okunur
`Test-YankiPrerequisites.ps1` (değiştirecek bir şey yok) ve yalnızca atılabilir VM için olan
`Test-YankiInstall.ps1` (`-AcknowledgeServiceInstall` ister).

> **Durum (M0).** Bu kılavuz v1'in hedeflenen işletimini anlatır. M0'da yalnızca host
> (`yanki.exe`), CLI (`serve`, `migrate`, `doctor`, `config`), SQL şeması, `/ws` el sıkışması
> ve kurulum betikleri/MSI vardır. M2 rol ayrımını ve mesh portunu ekler (bölüm 4.2). Admin
> paneli, dosya payı ve arama aşağıda **planlı** olarak, kilometre taşıyla işaretlidir; takvim
> `docs/plan-v1.md` bölüm 9.

Aramalar ve toplantılar (M5): hangi konunun hangi bölümde anlatıldığı bölüm 22'nin başındaki tablodadır.

---

## 1. Ön koşullar

```powershell
.\deploy\windows\Test-YankiPrerequisites.ps1 `
    -ServiceAccount 'CORP\yanki$' `
    -SqlConnectionString 'Server=sql-ag.corp;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -CertificateThumbprint <parmak-izi> `
    -FileShare \\corp\dfs\yanki\files
```

Denetlenenler: işletim sistemi sürümü ve mimarisi, yükseltilmiş oturum, gMSA'nın
`Test-ADServiceAccount` ile çözülmesi, hesabın `SeServiceLogonRight` hakkı, SQL erişimi ve
sürümü, 8443 portunun (ve `-EnableHttp` ile 8080'in) boş olması, sertifikanın varlığı ve özel anahtarı, dosya
payına erişim, saat kaynağı, disk alanı. Herhangi bir `Fail` varsa çıkış kodu 1'dir.

.NET çalışma zamanı **gerekmez**: `yanki.exe` self-contained yayımlanır.

**.NET güvenlik bültenleri.** `yanki.exe` .NET 10 çalışma zamanını (Microsoft.NETCore.App, Microsoft.AspNetCore.App) ve
kullandığı .NET paketlerini kendi içinde taşır; makinede kurulu bir .NET'i kullanmaz, Windows Update'in .NET yamaları onu
değiştirmez. Taşıdığı yama düzeyini yayını yapan makinenin .NET SDK'sı belirler: CI'da derlenen MSI'da bu, CI'ın her
çalışmada kurduğu en son 10.0 SDK'sıdır; `Install-Yanki.ps1` ile kurulan bir düğümde ise `-SourceDir`'deki yayını
(`dotnet publish ... --self-contained`) yapan makinenin SDK'sıdır. Depo daha eski bir 10.0 SDK'sıyla da derlenir, o
yüzden betikle kurulumda yayından önce o makinenin .NET 10 SDK'sı güncellenir. Düğümde taşınan sürümü `yanki version`'ın
`runtime` satırı ve `yanki doctor`'ın `runtime` satırı gösterir. Microsoft .NET 10 çalışma zamanı ya da ayrıca dağıtılan
bir .NET paketi (ör. System.Text.Json) için bülten yayımladığında yönetici düğümde tek başına bir şey yamayamaz:
bültenin düzelttiği sürümü taşıyan Yankı yayınını bekler (betikle kurulumda: güncel SDK ile kendi yaptığı yayını), onu
olağan yükseltmeyle (§6) bütün düğümlere kurar ve her düğümde `yanki version`'ın `runtime` satırındaki .NET sürümünün
bültenin düzelttiği sürümle aynı ya da daha yeni olduğuna bakar. Yankı'nın derlemesi ayrıca dağıtılan bir pakette bilinen
bir açık bulunca durur; kendi çalışma zamanını taşıyan bir yayın (`--self-contained`) ise taşıyacağı çalışma zamanı deponun
adlandırdığı en düşük yama düzeyinin (`server/Directory.Build.props`'taki `YankiMinimumRuntimeVersion`, bugün 10.0.16)
altındaysa ya da başka bir sürüm hattındaysa hatayla durur. Bu düzey bir bültenle elle yükseltilir; derleme yeni bir
bülteni kendiliğinden bilmez, düğümde taşınan sürümü bu `runtime` satırı gösterir. Eski bir yayına geri dönmek eski çalışma zamanını da geri getirir.

**Çöp toplayıcı.** `yanki.exe` her rolde sunucu GC ile ve DATAS (.NET 9'dan beri varsayılan, yığın sayısını belleğe göre
küçülten uyarlama) **kapalı** çalışır: ayar ikili dosyanın çalışma zamanı yapılandırmasındadır, düğüm ayarıyla değişmez.
DATAS açıkken api düğümü yük altında tek yığınla kaldı ve birkaç saniyede bir 55–90 ms durdu; kapalıyken işlemci başına bir
yığın vardır ve toplama yaklaşık yirmi kat seyrekleşir (15.000 kullanıcılık yükte duraklamanın süredeki payı %2,4'ten
%0,13–0,17'ye indi). Bedeli bellektir: aynı yükte api düğümünün en çok ayırdığı bellek 1,6 GB'tan 2,6–2,8 GB'a, arama
sürecininki (indeksin eşlenmiş dosyaları hariç) 0,8–0,9 GB'tan 1,5–1,6 GB'a çıkar; işlemci kullanımı değişmez. Bu sayılar
16 işlemcili bir düğümde ölçüldü: yığın sayısı ve kuşak 0 bütçesi işlemci sayısıyla büyür, roller ayrı süreçlerde
çalışıyorsa her süreçte ayrı ayrı. Düğümü boyutlarken bu pay hesaba katılır.

Arama düğümü indeksi bellek eşlemeli okur; eşlenen sayfalar makinenin bellek yükünü artırır. Makinenin bellek yükü,
belleğin boyuna bağlı bir eşiği (`System.GC.HighMemoryPercent`; varsayılan yaklaşık %90–97) geçince .NET toplayıcısı
makineyi bellekte dar sayar ve engelleyici tam toplamalara geçebilir (ölçümde yalnız arama sürecinde görüldü, her biri
100 ms'nin altındaydı). İndeksin sık okunan kısmına (500M belgede yaklaşık 22 GB çalışma kümesi) bu payın dışında yer
bırakın.

---

## 2. gMSA ve SPN

Yankı düğümleri bir **group Managed Service Account** altında çalışır. gMSA parolasızdır:
parola AD tarafından üretilir ve otomatik döndürülür, hiçbir yerde saklanmaz. Bu yüzden
`Install-Yanki.ps1` bilinçli olarak parola parametresi kabul etmez.

Bir kere, bir domain denetleyicisinde (KDS kök anahtarı yoksa):

```powershell
Add-KdsRootKey -EffectiveTime ((Get-Date).AddHours(-10))
```

Hesabı oluşturun ve hangi sunucuların parolasını alabileceğini belirtin:

```powershell
New-ADServiceAccount -Name yanki `
    -DNSHostName yanki.corp `
    -PrincipalsAllowedToRetrieveManagedPassword 'YankiNodes' `
    -ServicePrincipalNames 'HTTP/yanki.corp','HTTP/yanki.corp.local'
```

`YankiNodes`, düğüm bilgisayar hesaplarını içeren bir güvenlik grubudur. Grup üyeliği
makinenin Kerberos biletine ancak yeniden başlatmadan sonra yansır.

Her düğümde:

```powershell
Install-ADServiceAccount -Identity yanki
Test-ADServiceAccount -Identity yanki     # True dönmeli
```

**"Log on as a service"** hakkı grup ilkesiyle verilir (tercih edilen yol):
`Computer Configuration → Windows Settings → Security Settings → Local Policies →
User Rights Assignment → Log on as a service` altına `CORP\yanki$` eklenir.
`Test-YankiPrerequisites.ps1` bu hakkı denetler ve eksikse uyarır.

**SPN**: istemcilerin Kerberos ile bağlanabilmesi için `HTTP/yanki.corp` SPN'i gMSA'ya ait
olmalıdır. Yük dengeleyici arkasında tek bir isim kullanıldığı için SPN de tektir.
Doğrulama:

```powershell
setspn -L CORP\yanki$
setspn -Q HTTP/yanki.corp        # tek bir hesapta çıkmalı; çift kayıt Kerberos'u bozar
```

---

## 3. Sertifikalar

Kestrel TLS'i sonlandırır ve sertifikayı **Windows sertifika deposundan** okur; PFX dosyası
diske konmaz.

1. Sertifikayı `LocalMachine\My` deposuna, özel anahtarıyla birlikte içe aktarın
   (konu adı `yanki.corp`, SAN'larda kullanılan tüm adlar).
2. gMSA'nın özel anahtarı okuma izni olmalıdır. **Kurulumda bu izni `Install-Yanki.ps1` verir**: servis LocalSystem
   değilse, `-CertificateThumbprint` ve `-MeshCertificateThumbprint` ile verilen sertifikaların (push aktarıcısında
   `-RelayCertificateThumbprint`'inkinin) anahtar dosyasında servis hesabına yalnız okuma verir ve her birini dosyanın yoluyla
   yazar: `key      CORP\yanki$ : granted Read on …\Crypto\Keys\… (certificate …, -CertificateThumbprint)`; izin zaten varsa
   `already has Read` yazar ve hiçbir şeyi değiştirmez. Dosyaya yalnız bu tek girdi eklenir; CNG anahtarının dosyasındaki
   `CREATOR OWNER` girdisi (kimseye erişim vermeyen bir yer tutucu) olduğu gibi kalır ve başka hiçbir hesabın erişimi
   değişmez. Veremezse klasörlere, programa ve servise dokunmadan durur;
   iletisi sertifikayı ve nedeni söyler. `-ConfigOnly` izin vermez (MSI yolunda izni `-AclOnly` verir, bölüm 4.1).
   **Daha önce verilmiş izinler.** Bu sürümden önce (betikle ya da aşağıdaki blokla) izin verilmiş bir CNG anahtarının dosyasında,
   dosyanın sahibi olan hesap için açık bir `FullControl` girdisi kalmış olabilir; betiği yeniden çalıştırmak onu göstermez ve
   kaldırmaz. Dosyanın erişim listesine bakın: girdi bir yöneticinin kişisel hesabınaysa ve bilerek verilmediyse kaldırın;
   SYSTEM ve Administrators girdilerine dokunmayın.

   **Elle** yalnız iki durumda verilir. (a) Sertifika sonradan yeni bir anahtarla değiştirildiyse: aşağıdaki blokla ya da
   `Install-Yanki.ps1 -AclOnly -ServiceAccount 'CORP\yanki$' -CertificateThumbprint <yeni-parmak-izi>` ile (klasör izinlerini de
   yeniden uygular, bunun için hesabı ister; program varsayılan klasörde değilse `-InstallDir`'i de verin). Push aktarıcısında komut
   rolü de ister, yoksa aktarıcının sertifikasına bakmaz: `Install-Yanki.ps1 -AclOnly -Roles push-relay
   -ServiceAccount 'NT AUTHORITY\LocalService' -RelayCertificateThumbprint <yeni-parmak-izi>`.
   (b) Betik anahtarın dosyasını bulamadıysa: iletinin adlandırdığı sertifikada izni bloğun altında anlatılan yoldan verin,
   sonra kurulumu `-SkipKeyGrant` ekleyerek yeniden çalıştırın: betik yalnız izin veremediği anahtarı atlar (sertifikayı
   adlandıran bir uyarıyla), öteki sertifikalara izni yine verir. Blok, yükseltilmiş PowerShell'de, tamamı bir kerede
   yapıştırılarak:

```powershell
& {
    $ErrorActionPreference = 'Stop'                                     # ilk hatada durur
    $account = 'CORP\yanki$'
    $thumbprint = '<parmak-izi>' -replace '[^0-9A-Fa-f]', ''
    $cert = Get-Item -LiteralPath "Cert:\LocalMachine\My\$thumbprint"
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    if (-not $key) { $key = [Security.Cryptography.X509Certificates.ECDsaCertificateExtensions]::GetECDsaPrivateKey($cert) }
    if ($key -is [Security.Cryptography.RSACryptoServiceProvider]) { $name = $key.CspKeyContainerInfo.UniqueKeyContainerName }
    else { $name = $key.Key.UniqueName }
    # Klasör anahtar nesnesinin türünden anlaşılmaz (Windows CSP anahtarını da CNG ile açar): ikisine de bakılır.
    $keyPath = $null
    if ($name) {
        $keyPath = 'Keys', 'RSA\MachineKeys' |                            # CNG, CSP
            ForEach-Object { Join-Path $env:ProgramData "Microsoft\Crypto\$_\$name" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (-not $keyPath) { throw 'Anahtar dosyası bulunamadı, izin verilmedi.' }
    $acl = Get-Acl -LiteralPath $keyPath
    # CREATOR OWNER yer tutucusu (CNG): silinmezse Set-Acl onu dosyanın sahibine tam denetime çevirir.
    $acl.PurgeAccessRules([Security.Principal.SecurityIdentifier]'S-1-3-0')
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account, 'Read', 'Allow')))
    Set-Acl -LiteralPath $keyPath -AclObject $acl
    $keyPath
    (Get-Acl -LiteralPath $keyPath).Access | Format-Table IdentityReference, FileSystemRights, AccessControlType -AutoSize
}
```

   **İznin anahtara gittiği nasıl görülür:** ilk satır bir klasörün değil bir **dosyanın** yoludur (`…\Crypto\Keys\` ya da
   `…\Crypto\RSA\MachineKeys\` altında uzun bir ad) ve altındaki tabloda `CORP\yanki$`, `Read, Synchronize`, `Allow` satırı
   vardır. CNG anahtarında blok, betikten farklı olarak, `CREATOR OWNER` girdisini siler: `Set-Acl` (`icacls` de) onu
   saklayamaz, dosyanın sahibine kalıcı tam denetime çevirir. Girdi kimseye erişim vermediği için silinmesi hiçbir hesabın
   erişimini değiştirmez. Aynı izin `certlm.msc`'de de görünür: Personal → Certificates, sertifikaya sağ tık → All Tasks → **Manage
   Private Keys…**. Blok "Anahtar dosyası bulunamadı" derse anahtarın dosyası bu iki klasörde yoktur (ör. anahtar
   bir donanım modülünde olabilir) ve hiçbir şey değişmemiştir: izni bu pencereden verin (Add → Object Types → **Service Accounts** işaretli →
   `yanki$` → yalnız Read) ya da anahtarı tutan ürünün kendi aracıyla.

   **İzin yoksa** servis başlamaz: `yanki serve` açılışta anahtarla bir deneme imzası atar, atamazsa 3 koduyla çıkar.
   (`-SkipKeyGrant` ile atlanan anahtarda ya da sertifika değişince görülür; betik o zaman her şeyi kurduktan sonra "Service
   Yanki did not start" ile biter.) Asıl neden Uygulama günlüğünde
   (kaynak `Yanki`) ve `<veri klasörü>\logs\yanki-startup.log`'dadır: "The private key of … is not accessible to
   CORP\yanki$. Grant the service account read access to the key (Manage Private Keys) …". İzni verin, sonra
   `Start-Service Yanki`. `Test-YankiPrerequisites.ps1` ve `doctor` bu eksiği göstermez: yalnız sertifikanın bir özel anahtarı
   olduğuna, sizin hesabınızla bakarlar. Yeni bir anahtarla yenilenen mesh sertifikası için adım onun parmak
   iziyle yinelenir (`-AclOnly` ile: `-MeshCertificateThumbprint`).

3. Parmak izini `Install-Yanki.ps1 -CertificateThumbprint` ile verin; betik onu
   `Yanki:Server:Certificate:Thumbprint` alanına yazar (kaynak `Store`). `-Urls` içinde
   https varken parmak izi verilmezse betik hiçbir şey yazmadan durur. Sertifikasız
   laboratuvar düğümü için yalnızca http URL'leri verin (`-Urls http://+:8080`); betik o
   zaman `AllowInsecureHttp=true` yazar. Güvenlik duvarı adımı `-Urls`'i okumaz: yalnızca
   8443'ü (ve `-EnableHttp` ile 8080'i) açar. http portu açılmadıysa betik bunu uyarı olarak
   söyler ve açacak komutu verir: `Set-YankiFirewall.ps1 -EnableHttp -HttpPort <port>`.

LiveKit'in gömülü TURN'ü ayrı bir **PEM** çifti ister (`turn.cert_file` / `turn.key_file`)
ve bunlar dosya olarak durur; LiveKit servis hesabı ikisini de okuyabilmelidir
(`Install-LiveKitService.ps1` okuma iznini kendisi ekler ve özel anahtarı Users'a kapatır,
bölüm 4.2 "Medya düğümü"). TLS'i yük dengeleyici
sonlandırıyorsa `external_tls: true` kullanın ve dosyaları hiç oluşturmayın.

**TURN/TLS sertifikası (M5).** TURN/TLS, UDP'si ve 7881'i kapalı (yalnız TCP 443'e çıkabilen) istemcinin tek
yoludur; o yüzden sertifikası istemcilerin güvendiği bir yetkiliden olmalıdır:

- **Ad**: `livekit.yaml`'daki `turn.domain` (ör. `media-01.yanki.corp`); bu ad medya düğümünün adresine (`rtc.node_ip`)
  çözülmeli ve sertifikanın SAN'ında bulunmalıdır. Medya düğümü başına bir ad ve bir sertifika.
- **Ad `.local` ile bitmemeli**: Chromium tabanlı istemciler (Edge'de ölçüldü; Chrome ve masaüstü uygulamasının
  WebView2'si denenmedi, davranışı getiren Chromium kodunu paylaşırlar) TURN sunucusunun `.local` ile biten adını önce yalnız çok noktaya yayın DNS'iyle (mDNS) çözmeye çalışır,
  üç saniye bekler, ancak ondan sonra olağan DNS'le bağlanır: TURN/TLS'e düşen her katılım ~3 sn uzar (laboratuvarda
  3,1–3,2 sn; ad değişince 0,16–0,26 sn; `docs/livekit-windows-spike.md` §1.10). Etki alanı `.local` olan bir kurumda
  `turn.domain` için `.local` ile bitmeyen bir DNS bölgesinde, `rtc.node_ip`'e çözülen bir ad açın ve sertifikayı o
  adla alın. Başka yol yoksa `turn.domain` düğümün IP adresi olabilir; o zaman sertifikanın SAN'ında o IP adresi de
  bulunmalıdır (laboratuvarda denendi). UDP TURN etkilenmez: LiveKit onu istemcilere IP adresiyle verir.
- **Yetkili**: şirketin sertifika yetkilisi (kurum içi istemciler için); kurum dışından katılım bir gün gerekirse
  istemcilerin güvendiği genel bir yetkili. Edge sertifikayı Windows'un makine deposuna karşı denetler: laboratuvarda
  istemcinin güvenmediği bir kökten gelen sertifikayla TURN/TLS adayı hiç oluşmadı (`701 Failed to establish
  connection`) ve yalnız o yola izin verilen katılım başarısız oldu; kök güvenilenler arasına girince aynı katılım
  TURN/TLS üzerinden kuruldu (`docs/livekit-windows-spike.md` §1.9).
- **Dosya**: PEM; sertifika dosyası ara sertifikaları da taşır (önce sunucu sertifikası, sonra ara sertifikalar),
  anahtar dosyası PKCS#8 ya da RSA PEM. Windows deposundan alınmaz: yetkiliden gelen PFX bir kez PEM'e çevrilir.
- **Yenileme**: süresi dolan sertifika sessizce TURN/TLS yolunu kapatır (UDP'si açık istemciler etkilenmez). LiveKit
  dosyaları yalnız başlarken okur: aynı adla yeni dosyaları koyun, `Install-LiveKitService.ps1`'i aynı
  parametrelerle yeniden çalıştırın (servis hesabının okuma iznini yeni dosyalara verir ve servisi yeniden başlatır)
  ya da izinler değişmediyse `Restart-Service LiveKit`. Yeniden başlatma o düğümdeki süren aramaları keser: mesai
  dışında yapın. Bitiş tarihini sertifika yetkilisinin kendi araçlarıyla izleyin.

---

## 4. Kurulum

### 4.1 Tek sunucu (küçük kurulum ve laboratuvar)

**Önce veritabanı ve servis hesabı (DBA).** Servis ilk açılışında veritabanına kendi hesabıyla girer; o hesabın girişi ve
veritabanında kullanıcısı yoksa düğüm çalışır ama hazır olmaz (`/readyz` 503, `sql` girdisi "SQL error 4060" ya da
"18456"). Kurulum betiği SQL'de kimseye yetki vermez. Bu yüzden sıra şudur: DBA veritabanını **boş olarak** kurar, servis
hesabına giriş, kullanıcı ve iki rol verir, kurulumu yapacak yöneticiye veritabanında `db_owner` verir; sonra kurulum
betiği çalışır, `yanki migrate` şemayı bu boş veritabanına kurar ve servis ilk açılışında hazır olur (laboratuvarın kurulum
denetimi bu sırayla geçti, `docs/m4-measurements.md` §9.2). SQL Server'da, DBA olarak (`sysadmin` ya da `securityadmin` ile
`dbcreator`), adları kendi ortamınızınkilerle değiştirerek:

```sql
CREATE DATABASE [Yanki];
CREATE LOGIN [CORP\yanki$] FROM WINDOWS;          -- servis hesabı (gMSA)
CREATE LOGIN [CORP\yanki-admin] FROM WINDOWS;     -- kurulumu yapan yönetici; girişi zaten varsa bu satırı atlayın
GO
USE [Yanki];
CREATE USER [CORP\yanki$] FOR LOGIN [CORP\yanki$];
ALTER ROLE db_datareader ADD MEMBER [CORP\yanki$];
ALTER ROLE db_datawriter ADD MEMBER [CORP\yanki$];
CREATE USER [CORP\yanki-admin] FOR LOGIN [CORP\yanki-admin];
ALTER ROLE db_owner ADD MEMBER [CORP\yanki-admin];
GO
```

Servis LocalSystem olarak çalışıyorsa (yalnız laboratuvar) SQL Server'a bilgisayar hesabıyla gelir: giriş ve kullanıcı
`[CORP\<makine-adı>$]` içindir. Veritabanını DBA değil kurulumu yapan yönetici kuracaksa (`dbcreator` ile `yanki migrate`
onu kendisi oluşturur), betiği `-NoStart` ile çalıştırın, DBA yukarıdaki `USE [Yanki]` bölümünün servis hesabı satırlarını
çalıştırsın, sonra `Start-Service Yanki` ve hazır olduğunu görün:

```powershell
Invoke-WebRequest https://yanki.corp.example:8443/readyz -UseBasicParsing   # 200; 503 ise gövde düşen denetimi söyler
```

Her iki yolda servis bir kez başlar; yeniden başlatma gerekmez.

```powershell
.\deploy\windows\Install-Yanki.ps1 `
    -ServiceAccount 'CORP\yanki$' `
    -Roles all `
    -SqlConnectionString 'Server=sql01.corp;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -CertificateThumbprint <parmak-izi> `
    -FileShare \\corp\dfs\yanki\files `
    -WhatIf
```

`-WhatIf` çıktısı beklediğinizle örtüşüyorsa aynı komutu `-WhatIf` olmadan çalıştırın.

**Betik yolu** — `Install-Yanki.ps1` sırayla: servis hesabına verilen sertifikaların özel anahtarında okuma izni verir
(LocalSystem'de gerekmez; veremezse hiçbir şey kurmadan durur, bölüm 3, 2. adım), klasörleri açar, ACL'leri uygular
(`InstallDir` üzerinde okuma+çalıştırma, `DataDir`/`logs` üzerinde değiştirme; arama indeksinin `DataDir\index`
klasörü korumalı bir ACL alır: yalnız servis hesabı, SYSTEM ve Administrators, kalıtım yok, §4.5),
Windows Olay Günlüğü kaynağı `Yanki`'yi (Application) oluşturur, yayın çıktısını kopyalar (`msalruntime.dll` hariç,
aşağıda "MSI yükü"; projenin lisansı `LICENSE.txt` olarak ve `THIRD-PARTY-NOTICES.md` da yanki.exe'nin yanına gider:
önce `-SourceDir`'de aranır, yoksa deponun kökünde (`LICENSE`); ikisinde de yoksa betik hiçbir şeyi değiştirmeden
durur), `appsettings.json`'ı şablondan üretir, `yanki migrate` ile şemayı uygular, servisi
**Automatic (Delayed Start)** olarak `"<InstallDir>\yanki.exe" --data-dir "<DataDir>"`
komut satırıyla kaydeder, kurtarma eylemlerini 5 sn / 10 sn / 30 sn olarak ve hata bayrağını ayarlar (aşağıda
"Kurtarma ayarları"), güvenlik duvarı kurallarını ekler (`Set-YankiFirewall.ps1`), servisi başlatır, düğümün **hazır**
olmasını bekler ve `yanki doctor` çalıştırır. Servis başlamazsa (ya da Running bildirip 5 sn içinde düşerse) `doctor` yine
çalışır, betik hata verir ve `<DataDir>\logs`'u gösterir.

*Hazır olmayı beklemek (M4).* Çalışan servis hazır demek değildir. Betik servisi başlattıktan sonra düğümün `/readyz`'ini en
çok `-ReadyTimeoutSeconds` (varsayılan 120) boyunca sorar. Soru bu makineden sorulur: düğümün `Urls`'ündeki ilk `http`
adresi, yoksa ilk `https` adresi; joker (`+`, `*`, `0.0.0.0`, `[::]`) ya da bir ad yerine `127.0.0.1` (hiçbir adın
çözülmesi gerekmez), bir IP adresi yazılmışsa o adres. `https`'te sertifika yalnız bu soru için denetlenmez (düğümün
sertifikası genel adı taşır, `127.0.0.1`'i değil; soruyla hiçbir şey gönderilmez). Hazır, HTTP 200 ve gövdede `Healthy` ya
da `Degraded` demektir (yük dengeleyicinin kuralı); başka her yanıt hazır değildir. Her soru yanıtı en çok 15 sn bekler ve
kalan süreye göre kısaltılmaz (hazır olmayan bir yanıt birkaç saniye sürebilir: SQL Server'a ulaşılamazken düğümün `sql`
denetimi tek başına 4 sn'ye varabilir); bu yüzden bekleme `-ReadyTimeoutSeconds`'tan en çok bir soru kadar uzun sürebilir.
Düğüm süresinde hazır olmazsa betik düğümün **verdiği son yanıtı** kullanır (son soru yanıtsız kaldıysa bunu ayrıca bir
satırla söyler) ve düşen denetimleri düğümün kendi yazdığı gibi basar (ör. `sql: Unhealthy: SQL Server accepted this node's login but would
not open the database for it (SQL error 4060) …`; SQL'e ulaşamayan yeni bir `api` düğümünde bunun yanında `sessions: Unhealthy:
The session end poll has not succeeded yet since the node started …` satırı da çıkar, denetimler §5'te), `doctor`'ı yine çalıştırır ve **2** koduyla biter ("Installed, NOT
READY"). Çıkış kodları: 0 kuruldu (ve `-NoStart` yoksa hazır), 2 kuruldu ve çalışıyor ama hazır değil, 1 (fırlatılan
hata) başka her şey. Bir dağıtım aracı 2'yi başarı saymamalıdır. `-WhatIf` bekleme adımını hedef adresiyle yazar.
`Urls` yalnız `<DataDir>\appsettings.json` ve `appsettings.Local.json`'dan okunur; başka yerden gelen bir `Urls` (ortam
değişkeni) için betik varsayılan `https://+:8443`'ü sorar.

Var olan bir düğümde betik `<DataDir>\appsettings.json`'ı **korur** (bunu tek satırla
söyler); dosya yalnızca `-ConfigOnly` veya `-Force` ile, zaman damgalı bir yedek alınarak
yeniden üretilir. Dosya korunurken `-Urls`, `-PublicUrl`, `-SqlConnectionString`, `-CertificateThumbprint`,
`-Roles`, `-NodeId` veya `-FileShare` verilmişse betik bunların **uygulanmadığını** uyarı
olarak söyler. Var olan servisin oturum hesabı yalnızca `-ServiceAccount` verildiğinde
değişir. Servis zaten varsa ve `-DataDir` verilmemişse veri klasörü servisin komut
satırındaki `--data-dir`'den alınır; verilen `-DataDir` ondan farklıysa ya da komut satırı
okunamazsa betik iki yolu da söyleyerek durur. İstisna `-ConfigOnly`'dir: servise dokunmadığı
için farklı bir `-DataDir` (örneğin bir önizleme klasörü) iki yolu da söyleyen bir uyarıyla
kabul edilir ve yapılandırma oraya yazılır. Şemayı bir DBA uyguluyorsa `-SkipMigrate`
verin.

**MSI yolu** (kurumsal dağıtım araçları için). MSI dosyaları kurar, servisi **durmuş**
olarak kaydeder ve Olay Günlüğü kaynağını oluşturur; `appsettings.json` yazmaz, güvenlik
duvarına dokunmaz ve servisi başlatmaz. Veritabanı ve servis hesabı yukarıdaki gibi önceden hazırlanır. Sıra:

```powershell
# msiexec bir GUI programıdır: PowerShell onu beklemeden sonraki satıra geçer. -Wait ile
# kurulumun bitmesini bekleyin ve çıkış kodunu denetleyin (0 dışı her kod durdurur;
# 3010 = yeniden başlatma gerekli).
$p = Start-Process msiexec.exe -Wait -PassThru -ArgumentList '/i','Yanki.Server-<sürüm>.msi','SERVICE_ACCOUNT=CORP\yanki$','DATADIR=D:\YankiData','/qn','/norestart','/l*v','install.log'
if ($p.ExitCode -ne 0) { throw "msiexec exited with $($p.ExitCode); see install.log" }
# -AclOnly sertifikanın özel anahtarında okuma iznini de verir; mesh düğümünde -MeshCertificateThumbprint '…' de eklenir
.\deploy\windows\Install-Yanki.ps1 -AclOnly -ServiceAccount 'CORP\yanki$' -DataDir 'D:\YankiData' -CertificateThumbprint '…'
.\deploy\windows\Install-Yanki.ps1 -ConfigOnly -DataDir 'D:\YankiData' -SqlConnectionString '…' -CertificateThumbprint '…'
& 'C:\Program Files\Yanki\yanki.exe' migrate --data-dir 'D:\YankiData'
.\deploy\windows\Set-YankiFirewall.ps1
Start-Service Yanki
Invoke-WebRequest https://yanki.corp.example:8443/readyz -UseBasicParsing   # 200 olmalı; 503 ise gövde düşen denetimi söyler
& 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir 'D:\YankiData'
```

Boşluk içeren bir değeri tırnakla verin: `'DATADIR="D:\Yanki Data"'`.

MSI, LocalSystem'e varsayılan verir ve gMSA'yı `SERVICE_ACCOUNT` ile alır; `SERVICE_PASSWORD`
her zaman boş kalır. Roller komut satırında değil yalnızca `appsettings.json`'da
(`Yanki:Node:Roles`) durur. MSI yükseltmesi de servisi başlatmaz; yükseltmeden sonra
`Start-Service Yanki` gerekir.

**MSI `SERVICE_ACCOUNT` ve `DATADIR` değerlerini hatırlar.** Kurulum iki değeri
`HKLM\SOFTWARE\Yanki` altına (`ServiceAccount`, `DataDir`) yazar; sonraki yükseltme, onarım
ve yeniden kurulum bu değerleri oradan okur, bu yüzden yükseltme ve geri alma komutlarında
tekrarlanmaları gerekmez. Öncelik: komut satırında verilen değer > hatırlanan değer >
varsayılan (LocalSystem, `C:\ProgramData\Yanki`). `SERVICE_PASSWORD` hiçbir yere yazılmaz.
Hesabı ya da veri klasörünü **bilerek** değiştirmek için yeni değeri servisin yeniden
kaydedildiği bir kurulumda verin (`SERVICE_ACCOUNT=…` / `DATADIR=…`): bir sonraki sürüm
yükseltmesinde ya da `Stop-Service Yanki` → `msiexec /x` → `msiexec /i … SERVICE_ACCOUNT=…`
sırasıyla. O değer servise uygulanır ve yeni hatırlanan değer olur (veri klasörünü
değiştirirseniz `appsettings.json`'u ve ACL'leri yeni klasöre siz taşırsınız). **Kurulu
sürümün kendi MSI'siyle `msiexec /i` çalıştırmak hiçbir şeyi değiştirmez:** komut 0 ile
çıkar ama servis ve hatırlanan değerler aynı kalır (lab'da ölçüldü).

Hatırlamanın kapsamadığı üç durum:

- **Parola hatırlanmaz.** Parolalı bir hesapla kurulmuş düğümde `SERVICE_PASSWORD=` her
  `msiexec /i` komutunda (yükseltme ve geri alma dahil) yeniden verilir; verilmezse servis
  hatırlanan hesap ve boş parolayla kaydedilir ve başlamaz. gMSA'da parola yoktur, bu durum
  onu etkilemez.
- **Yükseltme canlı servise değil hatırlanan değere bakar.** Hesabı MSI dışında
  (`services.msc`, `sc.exe config`, `Install-Yanki.ps1 -ServiceAccount`) değiştirdiyseniz
  bir sonraki yükseltme komutunda `SERVICE_ACCOUNT=` verin; yoksa servis eski hatırlanan
  hesaba döner.
- **Hatırlanan veri klasörünün sürücüsü artık yoksa** (disk sökülmüş, harfi değişmiş)
  özellik verilmeden yapılan yükseltme hiçbir şeyi değiştirmeden 1603 ile durur (logda
  `Error 1327. Invalid Drive`). Komuta `DATADIR=<yeni klasör>` ekleyin; kaldırma
  (`msiexec /x`) bu durumda da çalışır (ikisi de lab'da ölçüldü).
Anahtar, `DATADIR` gibi kalıcıdır: `msiexec /x` onu silmez, böylece kaldırıp eski sürümü
kurmak (geri alma) ve yeniden kurulum aynı hesabı ve klasörü bulur. Düğümü tamamen
temizlerken anahtarı elle silin: `Remove-Item HKLM:\SOFTWARE\Yanki`. Bu davranış bu
özelliği taşıyan sürümlerden itibaren geçerlidir; anahtarı okumayan daha eski bir MSI'ye
geri dönülürse iki değer o komutta verilmelidir.

**Kurtarma ayarları.** MSI, servisi kaydettikten hemen sonra `sc.exe failure Yanki
reset= 86400 actions= restart/5000/restart/10000/restart/30000` çalıştırır (betik yolundaki
ayarın aynısı); komut başarısız olursa kurulum geri alınır. Windows Installer'ın kendi
`MsiServiceConfigFailureActions` tablosu Windows Server 2025'te yeniden başlatma eylemlerini
ayarlayamıyor (hata 1939, erişim reddedildi) ve kurulumu geri alıyordu; bu yüzden
kullanılmıyor.

**Hata bayrağı.** Kurtarma eylemleri Windows'ta varsayılan olarak yalnız süreç çöktüğünde çalışır. Host, arızalanan bir arka
plan servisi ya da mesh döngüsü yüzünden kendini durdurduğunda süreç M3'ten itibaren 4 koduyla çıkar ve SCM'ye
`SERVICE_STOPPED` durumunda 1067 bildirilir (bölüm 12.5); bu bir çökme değildir. SCM'nin onu da kurtarma eylemleriyle karşılaması
için servisin "hata dışı durmalarda da kurtarma" bayrağı açık olmalıdır: `Install-Yanki.ps1` `sc.exe failureflag Yanki 1`
çalıştırır, MSI aynı komutu `ConfigureServiceRecovery`'den hemen sonra, aynı türde bir özel eylemle
(`ConfigureServiceFailureFlag`) çalıştırır. Operatörün ya da SCM'nin istediği durdurma 0 ile biter ve yeniden
başlatılmaz. Kurulumdan sonra doğrulayın:

```powershell
sc.exe qfailure Yanki      # RESET_PERIOD 86400, RESTART 5000/10000/30000 görmelisiniz
sc.exe qfailureflag Yanki  # FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE
sc.exe qc Yanki            # START_TYPE AUTO_START (DELAYED)
```

Bilinen açıklar:

- Hata bayrağı iki kurulum yolunda da gerçek bir servis kurulumunda görüldü (2026-12-08, laboratuvarın sınama düğümü):
  `Test-YankiInstall.ps1` ve `Test-Msi.ps1 -RehearseService` bayrağı, tam açılmış düğümün temiz durdurmasının yeniden
  başlatılmadığını ve kendini durduran (SCM'ye 1067 bildiren) düğümün yeniden başlatıldığını gösterdi; sonuncusu çalışan
  düğümü arıza tatbikatıyla bilerek düşürür (bölüm 12.5, "Arıza tatbikatı"; pilot düğümünde ayarlanmaz,
  `docs/pilot.md` A2). Açılmakta olan düğüme verilen durdurma ise düğümü 4 ile bitirdi ve SCM onu yeniden başlattı (laboratuvarda iki kez; `docs/m4-measurements.md`
  §9.3). Bu sürümde düzeltildi (açılış sırasında gelen durdurma istenen durdurmadır, 0 ile biter, §12.5; bir bütünleştirme
  testi açılışın üç anında sınar) ve 2026-12-09'da gerçek serviste görüldü (`docs/m4-measurements.md` §11.2).
- MSI'nin kendi servis durdurması boşaltmayı (`DrainSeconds`, varsayılan 30 sn) beklemek
  için tasarlanmamıştır. **Bir kez ölçüldü** (2026-11-25, laboratuvar VM'i, Windows Server
  2025): çalışan bir düğümde `msiexec /x … /qn /norestart` 31,3 sn sonra 0 koduyla çıktı;
  `StopServices` 30 sn'lik boşaltmanın bitmesini bekledi, servis ve dosyalar kaldırıldı, veri
  klasörü ve `appsettings.json` kaldı, yeniden başlatma gerekmedi. Tek bir ölçüm olduğu ve
  daha uzun bir `DrainSeconds` ile sonucun değişebileceği için prosedür değişmedi: MSI
  yükseltmesi, kaldırması ve geri alması her zaman önce `Stop-Service Yanki` ile başlar
  (bölüm 6 ve 10). Çalışan düğüme karşı yükseltme amaçlı `msiexec /i` ölçülmedi.

**MSI yükü ve yayın ön koşulları.** MSI, `dotnet publish` çıktısının tamamını taşır; tek
bilinçli istisna `msalruntime.dll`'dir (Microsoft.Data.SqlClient'ın Entra ID aracı bileşeni).
Lisans metni yeniden dağıtım izni vermez ve dosya yalnızca etkileşimli Entra ID aracılı oturum
açmada yüklenir; SQL Server'a Integrated Security ile bağlanan bir düğüm onu hiç kullanmaz.
`Test-Msi.ps1` dosyanın pakette olmadığını denetler; `Test-YankiInstall.ps1` dosya olmadan
`yanki migrate` ve `/api/v1/ping`'in çalıştığını laboratuvar VM'inde doğruladı. `Install-Yanki.ps1` de dosyayı
kopyalamaz (yayın klasöründe olsa bile kurulum klasöründen siler); iki yol aynı dosyaları taşır.

**Üçüncü taraf bildirimleri.** `THIRD-PARTY-NOTICES.md` yanki.exe'nin içindeki ve yanındaki her NuGet paketini, yayımlanan
web uygulamasının her npm paketini ve masaüstü uygulaması (`yanki-desktop.exe`, `x86_64-pc-windows-msvc`) için derlenen
her Rust paketini (crate) sürümü, lisansı ve lisansın çoğaltılmasını istediği metinlerle listeler; bağımlılık kısmı
`node scripts/gen-third-party-notices.mjs` ile kilit dosyalarından üretilir (`--check` dosya kilit dosyalarının
gerisindeyse başarısız olur). MSI ve `Install-Yanki.ps1` dosyayı projenin lisansıyla (`LICENSE.txt`) birlikte
yanki.exe'nin yanına koyar; `Test-Msi.ps1` ikisini de arar.

*Ne zaman çalıştırılır.* Üç kilit dosyasından biri değiştiğinde (bir NuGet paketi, `clients/pnpm-lock.yaml`,
`clients/apps/desktop/src-tauri/Cargo.lock`), değişikliği getiren commit'le birlikte. Üretim için sunucu geri yüklenmiş
(`dotnet restore server/Yanki.slnx`), `clients` içinde `pnpm install` yapılmış ve kabuk bir kez derlenmiş ya da
`src-tauri` içinde `cargo fetch` çalışmış olmalıdır; betik paket kaynaklarını yerelden okur, ağa çıkmaz (Rust paketlerinin
listesini cargo'nun kendi `metadata` ve `tree` komutlarından `--offline --locked` ile alır). CI'daki `--check` yalnız kilit
dosyalarına bakar: Rust tarafında `Cargo.lock`'taki her paket ya masaüstü tablosunda ya da "crates of other targets"
tablosunda olmalı ve dosyada yazan parmak izi (`Cargo.lock`'taki paketler, kaynaklar, sağlama toplamları ve bağımlılık
listeleri ile kabuğun `Cargo.toml` metni) güncel dosyalarınkiyle aynı olmalıdır; bir bağımlılık ilişkisinin ya da
yalnızca bir özelliğin (feature) değişmesi de bu yüzden yakalanır. Bu yüzden `Cargo.toml`'a dokunan her commit üreteci de
çalıştırır.

*Çıkış kodu 2.* Dosya üretildi ama bir paket karar bekliyor; "karar bekliyor", sahibin karar vermesi gerekiyor demektir,
başka bir şey değil. Üç ekosistem (NuGet, npm, Rust) için kural birdir: bir paket yalnızca **dağıtılıyorsa**
(yanki.exe'nin içinde ya da yanında, yayımlanan web uygulamasında ya da masaüstü yürütülebilir dosyasına derlenmiş) **ve**
lisansı açıkça serbest (permissive) değilse ya da dağıtılan programa başka veya belirtilmemiş koşullarla gelen kod veya
ikili dosya getiriyorsa karar bekler. Lisansı açıkça serbest olup lisans metni taşımayan paket yalnız raporlanır ve
lisansın standart metni, telif hakkı sahibinin adının pakette geçip geçmediğini söyleyen bir notla konur. Yalnız derleme sırasında
kullanılan (derleme betiği, yordamsal makro ve bağımlılıkları) ya da hiç derlenmeyen Rust paketi tablosunda metniyle
listelenir ve lisansı serbest değilse raporlanır, ama dağıtılmadığı için karar beklemez. Bir Rust paketinin içinde başka
koşullarla gelen malzeme (üçüncü taraf lisans dosyası, gömülü kaynak, ikili dosya) okunarak değerlendirilir: yürütülebilir
dosyaya derleniyor ya da bağlanıyorsa karar bekler (statik bağlanan WebView2 yükleyicisi gibi); yalnız testler, örnekler
ya da ölçümlerdeyse raporlanır ve metni çoğaltılır. Okunmamış malzeme okunana kadar karar bekler; okuma, üreteçteki iki
listeden birine (`REVIEWED_OTHER_TERMS`, `REVIEWED_BUNDLED`) dosya adlarıyla yazılır. Karar bekleyen paketler dosyada
"Decision pending" başlığı altında, nerede kullanıldıklarıyla listelenir (başlık yalnız bekleyen paket varken çıkar). Kod 2
bir yayının durması demektir: o başlık altında paket varken sürüm etiketi konmaz ve kurulum paketi dışarı verilmez; her
paket için karar (değiştirmek, çıkarmak ya da koşullarıyla kabul etmek) sahibindir.

*Sahibin kararıyla kabul edilenler.* Sahibin kabul ettiği paketler üreteçte tek bir listede (`ACCEPTED_BY_OWNER`) adıyla
ve kabul edilen lisansın kimliğiyle durur: ekosistem, paketin tam adı, karar tarihi, nerede dağıtıldığı, gözetilen koşul ve
kimlik. Kimlik, paketin bildirdiği lisans ifadesidir (SPDX); paket yalnız bir lisans dosyasını gösteriyorsa o dosyanın adı
ve baytlarının SHA-256 özetidir (NuGet paketinde ayrıca yanında kurulan yerel dosyaların listesi); bir Rust paketinde
ayrıca onu karar bekletmiş malzemedir (dosya yollarıyla) ve varsa üretecin dışarıdan çoğalttığı lisans metninin özeti.
Sürüm kimliğe girmez: aynı kimlikle gelen yeni bir sürüm kabul edilmiş kalır, bir bağımlılık güncellemesi yayını
durdurmaz. Lisans ifadesi ya da metni değişen, başka koşullarla yeni malzeme getiren ya da listede olmayan paket eskisi gibi
karar bekler ve çıkış kodu yine 2'dir; ad öneki, büyük/küçük harf farkı ya da sürüm aralığı kabul sayılmaz. Kabul edilen
paketler dosyada "Accepted by the owner's decision" başlığı altında tarih, kullanıldığı yer, lisans ve koşulla birer
satırda listelenir; metinleri aşağıda çoğaltılır. `option-ext` (MPL-2.0) satırı, dağıtılan sürümün kaynak kodunun nereden
alınacağını paketin kendi bilgilerinden yazar (crates.io'daki sürüm sayfası, `Cargo.lock`'taki özetiyle paket arşivi,
bildirdiği depo ve yayımlandığı commit). `webview2-com-sys`'in statik bağladığı WebView2 yükleyicisi için WebView2 SDK'sının
lisans metni, paketin derlendiği SDK sürümünün nuget.org'daki `Microsoft.Web.WebView2` paketinden alınıp
`scripts/licenses/Microsoft.Web.WebView2-LICENSE.txt` olarak depodadır (ilk satırı paketi, sürümü ve dosyayı adlandırır);
paket başka bir SDK sürümüne geçerse üreteç kod 1 ile durur ve metin o sürümün paketinden yenilenir.
Microsoft.Identity.Client.NativeInterop'un yalnız yönetilen kısmı dağıtılır: yerel aracı kütüphanesi `msalruntime.dll`
kurulmaz (MSI dışarıda bırakır, `Test-Msi.ps1` denetler).

2026-12-08 itibarıyla karar bekleyen paket yoktur: o gün "Decision pending" altındaki beş paketi (yanki.exe'de
Microsoft.Data.SqlClient SNI kütüphanesi ve Microsoft.Identity.Client.NativeInterop; web uygulamasında `isbot`; masaüstü
uygulamasında `option-ext` ve `webview2-com-sys`) sahip koşullarıyla kabul etti ve üreteç 0 ile biter. Kural aynen
geçerlidir: dosyada "Decision pending" başlığı altında paket varken `v*` sürüm etiketi konmaz. Kuralı bir denetim uygular:
`node scripts/gen-third-party-notices.mjs --check --release` önce `--check`'in yaptığını yapar, sonra kayıtlı dosyanın
üretilen kısmında "Decision pending" başlığı ya da "Taken under" sütununda "decision pending" yazan bir Rust paketi varsa
paketleri yazar ve 2 ile biter (`--release` tek başına reddedilir). CI onu yalnız sürüm etiketinde, kurulum paketi
yüklenmeden hemen önce çalıştırır (`ci.yml`'de `msi` işi, `desktop.yml`'de `desktop` işi): bekleyen paket varken etiketin
iki MSI'ı yüklenmez. Etiketin konmasını engellemez; düz `--check` bekleyen paket yüzünden `main`'i kırmızıya çevirmez.

Rust standart kütüphanesinin bildirimleri bir kişinin hatırlamasına bırakılmaz: masaüstü kurulum paketinin derlemesi,
yürütülebilir dosyayı derleyen araç zincirinin kendi dosyasını (`rustc --print sysroot` altında
`share/doc/rust/COPYRIGHT-library.html`) derleme sırasında kopyalar, `THIRD-PARTY-NOTICES.md`'nin yanına
`THIRD-PARTY-NOTICES-rust-std.html` adıyla kurar ve dosya yoksa durur. Böylece dağıtılan dosya her zaman yayını derleyen
araç zincirine aittir; elle güncel tutulacak bir sürüm yoktur (bunu M4'ün masaüstü kurulum paketi getirir).

Karar bekleyen paketler karara bağlanana kadar **hiçbir `v*` etiketi push edilmez**: bir `v*` etiketi CI'da MSI'yi
derler ve iş akışı yapıtı olarak yayımlar. El ile tetiklenen çalıştırma (`workflow_dispatch`, MSI provası için) da MSI'yi yapıt olarak
yükler; karar gelmeden prova yapılırsa yapıt çalıştırmadan sonra silinir.

**Kabul testi.** `deploy\windows\Test-YankiInstall.ps1` her iki yolu gerçekten kurar ve
`/api/v1/ping`'in düğüm kimliğini döndüğünü denetler (M0 çıkış kriteri); M4'ten beri betik yolunda `Install-Yanki.ps1`'in 0
ile bittiğini (2: kuruldu, hazır değil) ve iki yolda da `/readyz`'in 200 döndüğünü denetler (veritabanını ve servis
hesabının kullanıcısını yukarıdaki sırayla önceden hazırlayın; bu denetimler henüz gerçek bir kurulumda koşmadı); iki yolda da gecikmeli otomatik başlatmayı,
5/10/30 sn kurtarma ayarını, hata bayrağını ve `Stop-Service`'in 0 ile bitip yeniden başlatılmadığını, betik yolunda
ayrıca indeks klasörünün korumalı ACL'ini, `msalruntime.dll`'in kurulmadığını ve `LICENSE.txt` ile
`THIRD-PARTY-NOTICES.md`'nin kurulduğunu denetler (M3'te eklenen bu denetimler 2026-12-08'de laboratuvarın sınama düğümünde,
Windows Server 2025 ve SQL Server 2022 ile, yükseltme alt adımıyla birlikte koştu ve hepsi geçti; `docs/m4-measurements.md` §9.2). `-UpgradeMsiPath` ile
verilen daha yüksek sürümlü ikinci bir MSI (`Build-Msi.ps1 -Version 0.1.1 -SkipPublish`),
özel `SERVICE_ACCOUNT` ve `DATADIR` ile kurulmuş bir düğümün bu iki değeri vermeden
yükseltildiğinde hesabını, `--data-dir`'ini ve kurtarma ayarını koruduğunu denetler. Servis
kurup kaldırdığı için yalnızca atılabilir bir VM'de, yükseltilmiş oturumda ve
`-AcknowledgeServiceInstall` ile çalıştırılır. 2026-11-25'te laboratuvar VM'inde (Windows
Server 2025, SQL Server 2022) yükseltme alt adımıyla birlikte tüm denetimleri geçti
(`docs/plan-v1.md`, "M0 durumu").

**SQL izinleri.** `yanki migrate` kurulumu yapan yönetici hesabıyla (Integrated Security
ise o Windows kimliğiyle) çalışır: veritabanı yoksa oluşturur (`dbcreator`), varsa üzerinde
`db_owner` gerekir (`ALTER DATABASE … READ_COMMITTED_SNAPSHOT` ve şema değişiklikleri); kilit
için `master`'da `sp_getapplock` kullanır. Servis hesabı (gMSA) şema değiştirmez: veritabanında
bir login/kullanıcı ile `db_datareader` ve `db_datawriter` yeterlidir; bunları kurulumdan **önce** DBA verir (komutlar bu
bölümün başında). `Test-YankiPrerequisites.ps1` ve `yanki doctor` SQL'i onları çalıştıran hesapla dener, gMSA ile değil
(`doctor`'ın `sql` satırı `checkedAs` ile kimi denediğini yazar); servis hesabının girip giremediğini düğümün kendi
`/readyz`'i söyler: girişi reddedilirse `sql` girdisi "refused this node's login (SQL error 18456)", veritabanını
açamazsa "would not open the database for it (SQL error 4060)", okuma hakkı yoksa "SQL error 229" der (hesap, sunucu ve
veritabanı adı yazılmaz; düğüm logunda olay 1093). Bu sebebi düğüm ayrı, havuzsuz bir bağlantıyla öğrenir ve en çok 30 sn'de
bir yeniden sorar (arada her prob öğrenileni söyler; SQL'e ulaşılamazken prob 2 sn'de, 30 sn'de bir 4 sn'de yanıtlanır); DBA hakkı verince
ilk başarılı bağlantı öğrenileni hemen siler. Şemayı DBA uyguluyorsa ona `yanki migrate`'i (veya
`-SkipMigrate` ile kurulum sonrası) çalıştırtın.

**SQL dosyaları ve disk.** `yanki migrate` veritabanını sunucunun `model` ayarlarıyla oluşturur (64 MB'lık otomatik
büyüme). Veri ve günlük dosyasını beklenen boyuta önceden büyütün: 15.000 kullanıcılık yük testinde veri dosyası dört
dakikada bir büyüdü ve her büyüme sürerken yeni sayfa isteyen gönderimler bekledi (büyüme 8–272 ms; disk yavaşken başlayan
büyümeler saniyelerce süren takılmaların başına denk geldi). Gönderimin onayı günlük yazmasını bekler (`WRITELOG`):
günlüğü yazma gecikmesi tutarlı düşük bir diske koyun. Ölçüm makinesinin NVMe diskinde, disk saniyede yalnız 10–25 MB yazarken
bile dakikalarca süren yavaş dönemler oldu. Bu dönemlerde yavaşlayan, veritabanının dört saniyede bir yaptığı 18–20 MB'lık
denetim noktası yazma patlamalarıydı (yazma başına 25–120 ms); aynı diske 8 KB'lık write-through yazan ayrı bir sınayıcının
ortanca yazması 0,2–0,4 ms'de kaldı. Günlük yazmaları ise patlamaların arkasında kuyruğa girdi ve gönderim partileri
150 ms ile 1,3 sn arasında bekledi (dosyalar önceden büyütülmeden yapılan koşularda 6 sn'ye kadar). Denetim noktası
ayarı bunu çözmedi: `TARGET_RECOVERY_TIME = 0` (otomatik denetim noktası) dakikada bir ~300 MB yazdı ve her dakika
1–2 sn'lik takılmalar yarattı; 300 sn dört saniyelik patlamaları kaldırmadı. Varsayılan 60 sn'yi koruyun. Günlük aynı
makinede ayrı bir NVMe diske taşındığında günlük yazması 0,05 ms'de kaldı ve `WRITELOG` beklemesi kayboldu; veri
dosyasının diski yavaşladığında geriye veri sayfası bekleyen (`PAGEIOLATCH`) gönderim partileri kaldı (150–730 ms).
Aynı ölçüt veri dosyasının diski için de geçerlidir.

**Aramalar (M5).** Tek sunuculu kurulumda da aramalar bir medya düğümü (LiveKit) ister; kurulumu bölüm 4.2'nin "Medya
düğümü" kısmındadır. Medya düğümü Yankı ile aynı sunucuda kurulursa ve Yankı (ya da IIS) 443'ü tutuyorsa medya düğümü ikinci
bir adres ister (aynı yerde, "Medya düğümü Yankı ile aynı sunucudaysa"). Aramaların bütün işletim konularının listesi bölüm
22'nin başındadır.

### 4.2 Üç düğümlü küme (M2)

Rol, düğümün hangi uçları açtığını ve hangi arka plan işlerini başlattığını belirler
(`docs/configuration.md` §3 "Roller"): `api` istemci uçlarını (`/ws`, oturum açma, admin, sohbet)
ve mesh'i, `worker` AD eşitlemesini ve temizlik işlerini çalıştırır; `/healthz`, `/readyz` ve
`/api/v1/ping` her rolde açıktır. Kurulumda en az bir `api` ve bir `worker` olmalıdır.

`api` düğümleri birbirine 9443 üzerinden karşılıklı TLS ile bağlanır (`docs/configuration.md`
"`Yanki:Cluster`"). Her düğümün mesh sertifikası istemci ve sunucu kimlik doğrulamasına uygundur
(kurumsal CA'nın "Computer" şablonu; HTTPS'in "Web Server" sertifikası değil). Peer'ler özne ya da
parmak izi listesiyle tanınır; CA yoksa (laboratuvar) parmak izleri sabitlenir. Düğüm keşfi SQL'deki
`cluster_nodes` kaydıyladır; kimlik ise sertifikadan gelir.

Mesh portu varsayılan olarak makinenin her adresinde dinler; düğüm kayda makine adını yazar, eşleri onu
arar. Birden çok ağ kartı olan bir düğümde mesh'i tek karta bağlamak için `Yanki:Cluster:MeshListenAddress`
o kartın IP adresini alır: port yalnız orada dinler ve kayda bu adres yazılır. Güvenlik duvarı kuralı
(`Set-YankiFirewall.ps1 -EnableMesh -MeshRemoteAddress`, bölüm 4.3) yine gereklidir: ayar, kuralın kimin
erişeceğini sınırlamasının yerini tutmaz. Bütün düğümleri tek makinede olan bir küme (geliştirme, ölçüm
araçları, testler) `127.0.0.1` verir: loopback dışında dinleyen bir program Windows Güvenlik Duvarı'nın
o program yolu için bir kez izin sormasına yol açar, loopback'te dinleyen açmaz. `yanki doctor`'ın `mesh` satırı
adresi `meshListenAddress` ayrıntısında yazar (verilmemişse `every address`), bu makinenin hiçbir kartında olmayan
bir adresi düğümün açılışta verdiği iletiyle Error sayar ve portun boş olup olmadığına dinleyicinin bağlanacağı yerde
bakar (o adreste ya da ailesinin joker adresinde; adres verilmemişse portu tutan herhangi bir dinleyici).

Kurulumdan önce her mesh düğümünde:

```powershell
.\deploy\windows\Test-YankiPrerequisites.ps1 -EnableMesh -MeshCertificateThumbprint <mesh-parmak-izi> `
    -MeshPeers api-02.corp.example, api-03.corp.example `
    -SqlConnectionString 'Server=yanki-ag.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true'
```

`MeshCertificate` iki amacı, `MeshPeers` peer portlarına erişimi, `ClockSkew` SQL Server saatine farkı
denetler. Kurulumdan sonra `yanki doctor`'ın `mesh-peers` satırı karşılıklı TLS el sıkışmasını her
canlı peer'e karşı dener.

```powershell
# node-01 ve node-02 (api + worker, mesh)
.\deploy\windows\Install-Yanki.ps1 `
    -ServiceAccount 'CORP\yanki$' -Roles api,worker `
    -SqlConnectionString 'Server=yanki-ag.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -CertificateThumbprint <parmak-izi> `
    -EnableMesh -MeshCertificateThumbprint <mesh-parmak-izi> `
    -MeshPeerSubjects 'CN=node-02.corp.example' `
    -MeshRemoteAddress <node-02 adresi>

# node-03 (search, M3): indeks dizinini hızlı diske verin (bölüm 4.5), ör. appsettings.json'da
#   "Yanki": { "Search": { "IndexDirectory": "D:\\YankiData\\search" } }
.\deploy\windows\Install-Yanki.ps1 `
    -ServiceAccount 'CORP\yanki$' -Roles search `
    -SqlConnectionString 'Server=yanki-ag.corp;Database=Yanki;Integrated Security=true;Encrypt=true' `
    -CertificateThumbprint <parmak-izi> `
    -DataDir D:\YankiData          # indeks NVMe üzerinde olsun
```

`yanki migrate` yalnızca ilk düğümde gereklidir; diğerlerinde zararsızdır (kilit alır,
bekleyen göç yoksa hiçbir şey yapmaz).

Medya düğümü:

```powershell
.\deploy\livekit\Get-LiveKit.ps1          # varsayılan sürüm 1.14.0 (aşağıya bakın)
# İnternetsiz düğüm: arşivi ve WinSW-x64.exe'yi başka makinede indirip bir klasöre koyun ve
# iki betiğe de -SourceDir ile verin:
#   .\deploy\livekit\Get-LiveKit.ps1 -SourceDir C:\Media\livekit-1.14.0
#   .\deploy\livekit\Install-LiveKitService.ps1 -SourceDir C:\Media\livekit-1.14.0 ...
# İlk çalıştırma şablonu C:\Program Files\LiveKit\livekit.yaml olarak kopyalar, servisi başlatmaz
.\deploy\livekit\Install-LiveKitService.ps1 -SignalRemoteAddress 10.20.30.0/24 `
    -ServiceAccount 'NT AUTHORITY\NetworkService' -NoStart
# C:\Program Files\LiveKit\livekit.yaml içindeki "<...>" yer tutucularını doldurun
.\deploy\livekit\Install-LiveKitService.ps1 -SignalRemoteAddress 10.20.30.0/24 `
    -ServiceAccount 'NT AUTHORITY\NetworkService'
```

`Get-LiveKit.ps1`'in varsayılan sürümü, `Test-LiveKitInstall.ps1`'in tam koşusunu geçen en
yeni sürümdür (bugün 1.14.0; `docs/livekit-windows-spike.md` §1.9). Arşivin SHA-256'sı hem sürümün
`checksums.txt`'ine hem betikte sabitlenmiş değere karşı denetlenir; `-SourceDir` ile hiçbir şey indirilmez
(sabitlenmemiş bir sürüm için `checksums.txt` de o klasörde olmalıdır). İnternetsiz düğümde WinSW de oradan gelir:
`Install-LiveKitService.ps1 -SourceDir <klasör>` WinSW 2.12.0'ın `WinSW-x64.exe` dosyasını o klasörden alır, hiçbir
şey indirmez ve dosyayı bir şey değiştirmeden önce (ve kurduğu kopyayı bir kez daha) betikte sabitlenmiş özetle
denetler; uymazsa dosyaya dokunmadan durur. `-SourceDir`, `livekit-service.exe` henüz yokken, yani ilk kurulumda
gerekir; sonraki çalıştırmalar kurulu dosyayı denetler. (Bu yol laboratuvarda, önbellekler boşken, bu sırayla
koşuldu: `Get-LiveKit.ps1 -SourceDir`, `Install-LiveKitService.ps1 -SourceDir ... -NoStart`, kopyayı doldurma,
`Install-LiveKitService.ps1 -SourceDir ...`; hiçbir şey indirilmedi, `docs/livekit-windows-spike.md` §1.10.
`Get-LiveKit.ps1` arşivi `-SourceDir` ile de `%TEMP%\livekit-download\extract-<sürüm>`'e açar ve orada bırakır;
kurulumdan sonra silinebilir.) Bir
medya düğümü
kazara sürüm değiştirmesin diye `-Version latest` hiçbir zaman varsayılan değildir; yalnızca
açıkça istenir ve önce bir laboratuvar VM'inde kabul testinden geçirilmelidir.

**Doldurulacak yer tutucular (M5).** `rtc.node_ip` (istemcilerin medya düğümüne ulaştığı adres),
`turn.domain` (bu adrese çözülen ad; sertifikanın adı, bölüm 3), `turn.cert_file` ve `turn.key_file`,
`turn.allow_restricted_peer_cidrs` (yalnız `node_ip`, `/32` ile: gömülü TURN özel adreslere aktarmayı
varsayılan olarak reddeder; bu satır olmadan TURN üzerinden gelen hiçbir istemci medya alamaz, laboratuvarda
görüldü), `keys` (bu düğümün API anahtar adı ve en az 32 karakterlik sırrı) ve `webhook` (`api_key` bu düğümün
anahtar adı, `urls` Yankı'nın `/internal/livekit/webhook/<düğüm adı>` adresi: istemcilerin açtığı ad ve sonunda bu düğümün
`Yanki:Media:Nodes` altındaki adı, ör. `https://yanki.corp.example/internal/livekit/webhook/media-01`). Şablon ayrıca
`token_revocation.enabled: true` taşır (aşağıda).

**Sertifikasız biçim: TURN/TLS kapalı.** Yalnız TCP 443'e çıkabilen istemcisi olmayan bir kurulumda (`docs/pilot.md` §1 madde 9,
seçenek a) TURN sertifikası gerekmez. Kopyada tek satır değişir: `turn.tls_port: 443` yerine `turn.tls_port: 0`.
`turn.domain`, `turn.cert_file` ve `turn.key_file` yer tutucu olarak kalabilir (LiveKit onları yalnız `tls_port` sıfırdan
büyükken okur, `Install-LiveKitService.ps1` `"<"` ile başlayan değerleri atlar); `turn.allow_restricted_peer_cidrs` yine
doldurulur (UDP TURN için okunur; adres olmayan bir değerle LiveKit başlamaz). **`turn.enabled: false` yazmayın**: LiveKit
başlar, ama istemciye kendi STUN adresi yerine internetteki genel STUN sunucularını (Google, Twilio) verir
(`docs/livekit-windows-spike.md` §1.9; `docs/m5-plan.md` T8). Portlar: istemcilerden UDP 7882–7897, 3478 ve 30000–40000 ile
TCP 7881; betik TCP 443 kuralını yine açar, arkasında dinleyen olmaz.

- *Denenen* (2026-12-25, bir geliştirme makinesi; 1.14.0'ın özeti denetlenmiş ikilisi, düz süreç; şablon bu biçimde dolduruldu,
  ayrıca yalnız bu deneme için bütün dinleyiciler `127.0.0.1`'e bağlandı ve TCP 7881 kapatıldı): sunucu yapılandırmayı kabul etti
  ve başladı, HTTP kapısı 200 yanıtladı, UDP 3478 ve medya aralığı açıldı, TURN/TLS dinleyicisi açılmadı; odaya katılan istemciye
  verilen tek ICE sunucusu `turn:<node_ip>:3478?transport=udp` idi. Aynı denemede `turn.enabled: false` istemciye üç genel STUN
  adresi verdirdi.
- *Denenmeyen*: hizmet kurulumu, gerçek bir ağda ses ve görüntü, güvenlik duvarı kuralları. Kabul testi
  (`Test-LiveKitInstall.ps1`) bu biçimi sınayamaz: TURN adını, sertifikayı ve anahtarı zorunlu ister ve TCP 443'ün
  dinlendiğini denetler.
- *Bedeli*: UDP'yi ve TCP 7881'i kesen bir ağdaki istemcinin medya düğümüne hiçbir yolu yoktur; aramaya bağlanamaz.

**Medya düğümü Yankı ile aynı sunucudaysa.** TURN/TLS 443'te dinler; `yanki.exe` (ya da IIS) aynı sunucuda 443'ü
tutuyorsa medya düğümüne ikinci bir adres verin, `rtc.node_ip` ve `turn.domain` o adresi göstersin ve
`turn.bind_addresses` yalnız o adresi listelesin. Ayrı bir medya sunucusunda gerekmez.

**Anahtarlar ve değişimi.** Her medya düğümünün kendi anahtar adı ve sırrı vardır; iki düğüm aynı adı taşımaz
(Yankı bir webhook'u adresindeki düğüm adıyla o düğüm için tuttuğu anahtara karşı denetler). Yankı bu çifti bir ayardan
okumaz: çift küme için bir kez, herhangi bir `api` düğümünde yükseltilmiş bir yönetici oturumunda korumalı anahtar halkasına
konur ve her `api` düğümü bu düğümün belirteçlerini onunla üretir:

```powershell
# Sır standart girdiden okunur; konsolda yazılırken gösterilmez. Komut satırında yalnız anahtarın adı vardır.
yanki media-node set-key media-01 --key-name <livekit.yaml'daki anahtar adı>
# Ya da bir dosyadan (tek satır; dosyayı sonra silin):
yanki media-node set-key media-01 --key-name <anahtar adı> --secret-file C:\Gecici\media-01.secret
```

Düğüm adı `Yanki:Media:Nodes` altında yazılı olmalıdır; sır 32–512 basılabilir ASCII karakterdir (boşluksuz). Komut sırrı
ve anahtarın adını hiçbir çıktıya yazmaz; `yanki doctor`'un `media-nodes` satırı anahtarın girilip girilmediğini ve düğümün
onu kabul edip etmediğini söyler (bölüm 20). `webhook.api_key` bu düğümün anahtar adıdır; istekler onun sırrıyla imzalanır ve
Yankı imzayı bu düğüm için tuttuğu anahtarla denetler.
LiveKit `livekit.yaml`'ı yalnız başlarken okur. Bir düğümün anahtarını değiştirmek için, sırayla:
1. Yeni çifti o düğümün `keys` bölümüne eskisinin yanına ekleyin ve servisi yeniden başlatın (LiveKit iki anahtarla
   imzalanmış belirteci de kabul eder).
2. Yeni çifti Yankı'da o düğüm için ayarlayın ve **bir dakika** bekleyin (her `api` düğümü anahtarı en çok 60 sn
   bellekte tutar; bu sürede bazı `api` düğümleri eskiyle, bazıları yeniyle belirteç üretir). LiveKit iki anahtarı da kabul
   eder; Yankı'nın sinyal vekili ise yalnız kendi `api` düğümünün o anda tuttuğu anahtarı (bölüm 18, "Anahtar değişimi").
   Birden çok `api` düğümü olan kümede bu dakika içinde bir `api` düğümünün verdiği belirteç, sinyal bağlantısı öteki
   anahtarı tutan bir `api` düğümüne düşerse vekilden 401 alır ve kitaplık bunu yeniden denemez: o düğümde bu dakikada
   başlayan bir aramaya katılım kurulamayabilir.
3. `webhook.api_key`'i yeni anahtar adına çevirip servisi yeniden başlatın.
4. Eski çifti `keys`'ten silip servisi yeniden başlatın.
İkinci adım `yanki media-node set-key` komutudur. İkinci adımdan üçüncü adımın yeniden başlatmasına kadar düğüm webhook'ları hâlâ eski anahtarla imzalar ve Yankı onları
reddeder; reddedilen olay yaklaşık 15 sn denenip kaybolur (aşağıda "Webhook"). Her yeniden başlatma da o düğümdeki
aramaları keser (aşağıda "Dolu bir düğümü durdurmak") ve bellekteki belirteç iptal listesini siler. Değişimi bu yüzden
düğümde arama yokken ve sakin bir saatte yapın; o zaman 2. ve 3. adım arasında gönderilecek olay da yoktur. Aramayı bir
düğümden uzak tutmanın bir yolu bugün yoktur: 2. adımdan sonraki dakikada o düğümde yeni bir arama başlayabilir (yukarıda,
2. adım). Arama sürerken yapılırsa
kaybolan olayları Yankı yalnız oda hizmetiyle mutabakatında görür. Bağlı bir istemcinin belirtecini LiveKit kendisi
yeniler ve yenisini katılımın anahtarıyla imzalar (LiveKit #5088; laboratuvarda 300 sn'de bir yeniledi): süren bir arama eski anahtarı kendiliğinden bırakmaz, eski
çift ancak 4. adımın yeniden başlatmasıyla, o düğümdeki bağlantılarla birlikte biter.

**Çıkarılan katılımcı (LiveKit 1.14.0).** `token_revocation.enabled: true` iken oda hizmetinin
`RemoveParticipant` çağrısı o kişinin o odadaki eski belirteçlerini geçersiz kılar (`401 invalid token: revoked`).
İki sınırı vardır: çağrı `revoke_token_ts` taşımazsa, çıkarmadan önceki son 60 saniyede üretilen belirteçler
geçerli kalır (LiveKit saat kayması payı); liste düğümün belleğindedir ve servis yeniden başlayınca kaybolur.
Yankı bu yüzden çıkarılanı kendisi de dışarıda tutar. Yankı her çıkarmada `revoke_token_ts`'yi `api` düğümünün saatinden bir
saniye sonrası olarak yazar: o kişinin o odadaki, o saniyeye kadar üretilmiş bütün belirteçleri (LiveKit'in katılımda verdiği
yenilenmiş belirteç dahil) reddedilir; LiveKit bu anı yalnız kendi saatinin altmış saniye yakınındaysa kabul eder. `api`
düğümleri ile medya düğümünün saatleri bu yüzden etki alanının saatine bağlı olmalıdır (Windows'un varsayılanı).

Doldurulan dosya, betiğin `InstallDir`'e kopyaladığı `livekit.yaml`'dır; depodaki
`deploy/livekit/livekit.yaml` şablondur ve **hiçbir zaman doldurulmaz** (gerçek anahtar çifti
bir commit'le herkese açık depoya gider). Var olan bir `InstallDir\livekit.yaml` hiçbir zaman
şablonla ezilmez. İkinci çalıştırma, kopyanın adını verdiği TURN sertifikasına ve anahtarına
servis hesabı için okuma izni verir ve servisi başlatır.

LiveKit bir konsol programıdır; WinSW 2.12.0 sarmalayıcısıyla (`livekit-service.exe`)
`LiveKit` adlı Windows servisi olur: gecikmeli otomatik başlatma, 5/10/30 sn'de yeniden
başlatma, `livekit-server.exe` yüksek öncelikte. Betik idempotent'tir; ikinci çalıştırma
servisi yeniden oluşturur ve kuralları günceller.

**Durdurma.** WinSW LiveKit'e Ctrl+C gönderir; LiveKit kendi logunda
`exit requested, shutting down` yazar. Boş bir düğümde hemen 0 koduyla çıkar; bağlı katılımcı varken
`stoptimeout`'a (30 sn) kadar onların ayrılmasını bekler ve WinSW onu öldürür (aşağıda "Dolu bir düğümü
durdurmak"). Bunun için `livekit.xml`'de `stopparentprocessfirst` **true** olmalıdır
(WinSW'nin varsayılanı). Sıra önemlidir: `livekit-server.exe`'nin bir alt süreci vardır,
konsolunun `conhost.exe`'si. false iken WinSW önce onu öldürür, Ctrl+C artık LiveKit'e
ulaşamaz ("Failed to attach to console") ve LiveKit boşaltma olmadan hemen öldürülür (çıkış
kodu -1); bir laboratuvar VM'inde 1.13.6 ve 1.13.11 ile ölçüldü. true iken WinSW 2.12.0
nadiren, LiveKit çıktıktan hemen sonra "The handle is invalid" ile çöker (bir kez görüldü);
SCM bunu hata sayar ve servisi 5 sn sonra yeniden başlatır. Betiğin kendi durdurmaları
(yeniden kurulum, `-Remove`) bu yüzden önce kurtarma eylemlerini kaldırır ve `stopwait` hata
bildirse bile "servis Stopped, sarmalayıcı ve LiveKit süreci kalmadı" durumunu başarı sayar.
Durdurma ya da kaydın silinmesi başarısız olursa ya da Ctrl+C ile kesilirse, servis hâlâ
kayıtlıysa kurtarma eylemleri geri yüklenir (pencere kapatılır ya da süreç öldürülürse bu
olamaz: betiği yeniden çalıştırın). WinSW ve `sc.exe` yalnızca çıkış koduna göre
değerlendirilir; WinSW'nin stderr'e yazdığı bir log4net hatası (ör. log dosyasını başka bir
süreç tutuyorsa) çalıştırmayı bitirmez, başlatılamayan bir program (engellenmiş, karantinaya
alınmış) bitirir.
Elle yapılan bir `Stop-Service LiveKit` sonrasında servis nadiren 5 sn sonra kendiliğinden
geri gelir: yeniden durdurun.
**Dolu bir düğümü durdurmak (1.14.0, laboratuvar).** LiveKit Ctrl+C'yi alınca bağlı katılımcıları çıkarmaz,
onların kendiliğinden ayrılmasını bekler (logunda beş saniyede bir `waiting for participants to exit`); WinSW onu
`stoptimeout` (30 sn) dolunca öldürür. Bağlı tek katılımcıyla `Stop-Service` 30,1 sn sürdü, katılımcıya ayrılma
nedeni gitmedi ve o odanın `participant_left` ve `room_finished` webhook'ları hiç gönderilmedi. Düğümü bakıma
alırken önce aramaların bitmesini bekleyin; webhook gelmediği için böyle kesilen aramaları Yankı ancak oda hizmetiyle
yaptığı mutabakatla görür.

`Install-LiveKitService.ps1` ve `Test-LiveKitInstall.ps1` yalnızca **Windows PowerShell 5.1**
(Desktop sürümü) ile çalışır; ACL kodu yalnızca .NET Framework'te olan
`FileInfo.GetAccessControl/SetAccessControl` yöntemlerini kullandığından PowerShell 7 baştan
reddedilir (`#Requires -PSEdition Desktop`). `-WhatIf` `powershell.exe -File` ile de, yükseltilmemiş bir oturumda da çalışır;
böyle bir oturumun okuyamadığı şeyler (betiğin kısıtladığı `livekit.yaml` ve log klasörü)
sonda "Not previewed" olarak sayılır.

**WinSW ikili dosyası.** `InstallDir\livekit-service.exe` her çalıştırmada sabitlenmiş SHA-256
ile karşılaştırılır; uymazsa betik durur (bilerek başka bir WinSW sürümü kullanılıyorsa
`-WinSwVersion` ve `-WinSwSha256` verin). İlk kurulumda indirilen dosya `InstallDir` içinde
geçici bir adla doğrulanır ve ancak eşleşirse `livekit-service.exe` adını alır.

**Servis hesabı.** Varsayılan `LocalSystem`'dir; önerilen `NT AUTHORITY\NetworkService`
(ya da bir gMSA). Betik ve WinSW her çalıştırmada yalnızca şunları verir ya da daraltır:

| Nesne | İzin | Neden |
|---|---|---|
| `livekit.yaml` (API sırrını tutar) | Devralma kapalı; SYSTEM ve Administrators tam denetim, servis hesabı okuma (LocalSystem'de ek hesap yok). Hesap değişirken önceki hesap, servisi durdurulana kadar okumayı korur | Sıradan kullanıcılar sırrı okuyamasın. Dosyayı okumak/düzenlemek için yükseltilmiş oturum gerekir |
| Varsayılan log klasörü (`%ProgramData%\Yanki\logs\livekit`) | DACL'yi betik sahiplenir: devralma kapalı; SYSTEM ve Administrators tam denetim, servis hesabı Değiştirme (Modify, dosyalara devredilir), başka kimse yok; sahibi SYSTEM ya da Administrators değilse Administrators yapılır. Klasörün kendisi bir bağlantıysa (junction, sembolik bağlantı) betik durur; `%ProgramData%` ile klasör arasındaki bir klasör bağlantıysa ya da sahibi SYSTEM, Administrators veya TrustedInstaller değilse uyarır (o klasörün sahibi log klasörünü taşıyabilir ya da yolu başka yere yönlendirebilir) | `%ProgramData%` her kullanıcıya dosya oluşturma hakkı verir; böyle biri log dosyalarını önceden oluşturup servisin onlara yazmasını engelleyebilirdi. Servis hesabı, daha önce LocalSystem'in ya da yükseltilmiş `install` komutunun oluşturduğu dosyalara yazabilmeli (yoksa sarmalayıcı `UnauthorizedAccessException` ile çöker) |
| Özel bir `-LogDir` (zaten varsa) | Yalnızca servis hesabına Değiştirme eklenir; Users, Authenticated Users ya da Everyone orada dosya oluşturup değiştirebiliyorsa ya da sahibi SYSTEM/Administrators değilse uyarı | Klasörün sahibi operatördür |
| `livekit.yaml` içindeki `turn.cert_file` ve `turn.key_file` | Servis hesabına okuma (yalnızca bir izin girdisi eklenir). Göreli yol `InstallDir`'e, sürücüsüz yol (`\certs\key.pem`) `InstallDir`'in sürücüsüne göredir, LiveKit'in çözdüğü gibi; `X:ad` biçimi uyarı verir | Gömülü TURN/TLS sertifikayı ve anahtarı okuyabilsin |
| `turn.key_file` (özel anahtar), LocalSystem dahil her hesapta, servis hesabına okuma verilmeden **önce** | Devralma her zaman kapatılır (devralınan girdiler açık girdi olarak kalır), sonra Users, Authenticated Users, Everyone, ALL APPLICATION PACKAGES ve ALL RESTRICTED APPLICATION PACKAGES'ın bütün izin girdileri (koşullu olanlar da) silinir, reddetme girdileri öne alınır; SYSTEM ya da Administrators'ın dosyayı okuyabilen koşulsuz bir izin girdisi kalmadıysa ona tam denetim eklenir ve hepsi tek seferde yazılır. Diğer girdiler saklandıkları gibi kalır: türü, hak maskesi ve koşulu değişmez. Aynı tür, hesap ve bayraklı düz girdiler aynı haklarla tek girdide birleşebilir; bir dosyada etkisi olmayan girdiler ve bayrak bitleri (maskesi 0, yalnızca devredilen, izin ve reddetme dışındaki türler) geri yazılmaz. Hiç DACL'si olmayan (herkese tam denetim veren) bir anahtar bir DACL alır. Anahtar böylece iki yazma arasında hiç açık kalmaz; okuma verilemezse kapalı kalır | Şablonun önerdiği `C:\Program Files\LiveKit\` altında anahtar devralmayla Users'a ve AppContainer süreçlerine okunur olurdu. Klasöre **taşınan** bir anahtar eski DACL'sini taşır ve bu grupları göstermez; karar bu yüzden gösterilene değil, korumanın açık olup olmadığına göre verilir |
| Servis hesabının "Log on as a service" hakkı (LocalSystem'de yok) | WinSW `install` sırasında verir (`livekit.xml` içinde `<allowservicelogon>`) | Servis o hesapla başlayabilsin. gMSA ya da etki alanı hesabında yerel güvenlik ilkesi değişir |

`-ServiceAccount` mevcut servisin hesabından farklıysa betik, eski servisi durdurduktan sonra
ve kaydını silmeden önce önceki hesap için eklediği girdileri geri alır: yalnızca betiğin
oluşturduğunun tam aynısı olan açık bir girdiyi (log klasöründe devredilen Modify, `livekit.yaml`'da
ve TURN dosyasında okuma). O hesabın başka bir girdisi (örneğin operatörün verdiği ya da
betiğin girdisiyle birleşmiş geniş bir izin) dokunulmadan kalır ve bir uyarıda adıyla anılır.
Sınır: betiğinkiyle birebir aynı bir girdi ayırt edilemez ve kaldırılır; aynı devralma
ayarlarıyla verilmiş daha dar bir girdi de (ör. log klasöründe `Read & execute`, TURN
dosyasında yalnızca `ReadData`) betiğin girdisi eklenirken onunla birleşir ve onunla birlikte
gider. O hesabı paylaşan başka bir kullanıcı (ör. aynı kimlikle çalışan bir log toplayıcı)
varsa iznini hesap değişikliğinden sonra yeniden verin. Bu
temizlik başarısız olursa uyarıdır, hata değil. Önceki hesabın "Log on as a service" hakkı
geri alınmaz (başka servisler ona dayanıyor olabilir); gerekiyorsa yerel güvenlik ilkesinden
elle kaldırın.

**Güvenlik duvarı.** Kurallar servis adımından **önce** açılır (`-NoStart` ile de): ilk
başlatması başarısız olan bir düğüm, yapılandırması düzeltilip servis başlatıldığında
kurallarıyla hazırdır ve bir güvenlik duvarı hatası çalışan bir düğümü durmuş bırakmaz:
reddedilen bir kural (ör. geçersiz bir `-SignalRemoteAddress`) çalıştırmayı servise
dokunmadan bitirir.
Kurallar `-FirewallProfile` profili içindir (varsayılan `Domain`; etki alanı dışı bir
laboratuvarda `Any`). Makinenin etkin ağlarından hiçbiri o profilde değilse betik uyarır:
kurallar var ve "Enabled" görünür ama hiçbir şeye uygulanmaz. TCP 7880'e erişebilecekleri
`-SignalRemoteAddress` belirler; düğüme karşı `lk` çalıştıran her makine (Spike A'nın yük
üreteci) bu adreslerin içinde olmalıdır.

Betik servisi ancak sarmalayıcı süreç ve onun `livekit-server.exe` alt süreci, "Running"
bildiriminden 8 sn sonra hâlâ aynıysa başlamış sayar (30 sn içinde hiç "Running" görülmezse
de aynı başarısızlık yoluna girer; hemen çıkan bir LiveKit'te servis bir saniyeden çok daha
kısa süre Running kalır ve çoğu zaman hiç görülmez). Değilse SCM'nin yeniden başlatma döngüsünü bitirir:
kurtarma eylemlerini geçici olarak kaldırır, servisi her başlarken gördüğünde durdurur,
en uzun yeniden başlatma gecikmesinden (30 sn) uzun süre Stopped kalmasını bekler ve
kurtarma eylemlerini (5/10/30 sn) geri yükler. Ardından log klasörünü ve olay günlüklerini
göstererek hata verir ve mesajda ne kurabildiğini söyler: "no restart pending" yalnızca
kurtarma eylemleri gerçekten kaldırılıp servis 35 sn Stopped kaldıysa yazılır; durdurma
reddedildiyse (`-Confirm`), kurtarma eylemleri kaldırılamadıysa ya da servis artık kayıtlı
değilse mesaj bunu söyler. Servis kayıtlı ama durmuş kalır: sebebi giderip betiği yeniden ya da
`Start-Service LiveKit` çalıştırın. Başarısız bir başlatma bu beklemeler yüzünden bir ila iki
dakika sürer; Ctrl+C ile kesilirse kurtarma eylemleri geri yüklenir, pencere kapatılır ya da
süreç öldürülürse kaldırılmış kalabilir: betiği yeniden çalıştırın, onları geri yükler.

LiveKit bir başlangıç hatasını (yapılandırma, TURN sertifikası, kullanımda port) JSON
logunda değil, `livekit-service.out.log` içinde **tek düz satır** olarak yazar, ör.
`TURN tls cert required: open C:\…\turn-cert.pem: The system cannot find the path specified.`
1.13.9'a kadar süreç ardından 0 koduyla çıkar: servis normal biçimde durur, 7031 olayı ve
yeniden başlatma olmaz. 1.13.10'dan itibaren 1 koduyla çıkar: SCM 7031 yazar ve servisi
5/10/30 sn'de yeniden başlatır. WinSW çöktüğünde `livekit-server.exe` sahipsiz kalır ve
portları tutmaya devam eder; betik servisi durdurduğu/kaldırdığı her yolda (yeniden kurulum,
`-Remove`, başarısız başlatma) `InstallDir` altından çalışan ve servisin alt süreci olmayan
`livekit-server.exe`'leri durdurur. Başka klasördeki LiveKit süreçlerine dokunmaz.

`-Remove` servisi ve "LiveKit" güvenlik duvarı grubunu kaldırır; `InstallDir` ve log
klasöründeki dosyalar ve dosya izinleri kalır.

**Webhook (M5).** Şablonda webhook bloğu açıktır. LiveKit her olayı (oda açıldı ve bitti, katılımcı katıldı ve
ayrıldı, iz yayımlandı ve kaldırıldı) `webhook.urls` adresine POST eder; bir istek 10 sn içinde yanıt almazsa ya da
bağlantı kurulamazsa aynı olay 1, 2, 4 ve 8 sn arayla dört kez daha denenir, sonra bırakılır. Bir odanın olayları
sırayla gönderilir: biri denenirken arkasındakiler bekler ve 30 sn'den uzun bekleyen olay gönderilmeden atılır
(`dropped webhook ... "reason":"age"`). Uç bağlantıyı reddediyorsa bir olay yaklaşık 15 sn, yanıt vermiyorsa
yaklaşık 65 sn denenir; o sürede ulaşılamazsa olay ve o odanın arkada bekleyen olayları kaybolur ve uç geri
gelince yeniden gönderilmez. Bir olay birden çok kez gelebilir (yanıtı geciken uca aynı olay kimliği beş kez geldi):
uç olay kimliğine (`id`) göre yinelemeyi tanımalıdır. Katılım bundan etkilenmez. Laboratuvarda görülenler `docs/livekit-windows-spike.md`
§1.9'dadır. Uç henüz yokken (Yankı M5'ten önceki bir sürümdeyken) LiveKit her olay için `failed to send webhook`
uyarısı yazar; zararsızdır. **Webhook gövdesi odanın TURN parolasını taşır** (`room.turnPassword`): gövde günlüğe
yazılmaz.

**Medya düğümü Yankı'nın HTTPS sertifikasının zincirine güvenmelidir.** LiveKit webhook'u HTTPS ile gönderir ve Yankı'nın
sertifikasını medya düğümünün kendi Windows deposuna (makinenin güvenilen kökleri) karşı denetler; medya düğümü Yankı ile
aynı sunucuda olsa da böyledir. Sertifikayı veren yetkilinin kökü o makinede güvenilir değilse LiveKit her olayı
`x509: certificate signed by unknown authority` ile bırakır: aramalar yine kurulur ve medya akar, ama katılım ve ayrılışlar
Yankı'ya yalnız 30 sn'lik mutabakatla ulaşır ve `yanki doctor`'ın `media-nodes` satırı Warning verir (`webhook: not
received`, bölüm 20). Kurumun yetkilisi etki alanının makinelerine zaten dağıtılmışsa bir şey gerekmez; değilse kökü medya
düğümünün `LocalMachine\Root`'una koymak yeter. Laboratuvarda LiveKit yeniden başlatılmadan bir sonraki olayda kabul etti ve
ayrılış Yankı'ya yarım saniye içinde ulaştı (`docs/m5-measurements.md` bölüm 17).

**Kabul testi.** `deploy\livekit\Test-LiveKitInstall.ps1` bir medya düğümünün kurulumunu
baştan sona sınar; servis kurup kaldırdığı için yalnızca atılabilir bir VM'de çalıştırın:

```powershell
.\deploy\livekit\Test-LiveKitInstall.ps1 -AcknowledgeServiceInstall `
    -NodeIp 10.20.30.41 -TurnDomain media-01.yanki.corp `
    -CertFile C:\certs\turn-cert.pem -KeyFile C:\certs\turn-key.pem
# İnternetsiz VM: -SourceDir <arşivin klasörü> (yalnız Get-LiveKit.ps1'e geçer);
# WinSW ve lk önceden %TEMP% önbelleklerine konur
```

Şablonun doldurulmuş bir kopyasını `InstallDir`'e kendisi yazar (şablona dokunmaz), API sırrını
makinede rastgele üretir (hiçbir yere yazdırmaz); `-KeyFile`'ın iki kopyasını `InstallDir`'e
koyar (biri beş geniş grubun hepsine açık izin verir, diğeri oraya taşınmıştır), böylece anahtar
denetimleri düzeltme olmadan ve `InstallDir` nerede olursa olsun geçemez; bu üç dosyayı
çalıştırma başarılı da olsa başarısız da olsa sonda siler. Dört adımı koşar: `-NoStart` kurulumu; **başarısız
başlatma** (kurallar silinir, `turn.cert_file` olmayan bir dosyayı gösterir: betik "did not stay
up ... no restart pending" ile hata vermeli, `livekit-service.out.log` dosyayı anmalı, altı
kural yeniden var olmalı, kurtarma eylemleri 5/10/30 sn'ye dönmeli ve 35 sn boyunca 7031/7034
olmamalı); LocalSystem kurulumu (`livekit.yaml`, anahtar ve log klasörü kısıtlı), çalışırken
ikinci kurulum (LiveKit Ctrl+C almış olmalı: logunda `exit requested, shutting down`),
`livekit-server.exe` öldürülünce 20 sn içinde toparlanma; 1 yayıncı / 4 aboneyle 30 sn'lik
medya denetimi (`Invoke-LiveKitLoadTest.ps1 -SkipCpuCheck`, her abone izini almalı) ve olmayan
bir odaya karşı mutlaka başarısız olması gereken negatif deneme; taşınmış anahtarla
NetworkService'e geçiş ve 45 sn sonra aynı süreçle ayakta olması (7031 yok, anahtar kapalı),
ardından LocalSystem'e dönüş (NETWORK SERVICE için hiçbir girdi kalmaz); `-Remove`. Kurulum
betiğinin çalışan düğümü durdurduğu dört yerin hepsinde (ikinci kurulum, iki hesap değişikliği,
`-Remove`) LiveKit'in Ctrl+C almış olması denetlenir. Her adımda bir PASS/FAIL satırı basar, ilk başarısız adımda durur ve 1 ile çıkar.
LocalSystem kurulumundan önce eski betiklerin açtığı `LiveKit - TURN over TLS (TCP 5349)` kuralını koyar ve kurulumun
onu kaldırmasını bekler; TCP 443'ün LiveKit tarafından dinlendiğini denetler.
2026-11-25'te bir laboratuvar VM'inde (Windows Server 2025) LiveKit 1.13.6 ve 1.13.11 ile, 2026-12-14'te bugünkü
haliyle LiveKit 1.14.0 ile tüm denetimler geçti (`docs/livekit-windows-spike.md` §1.5 ve §1.9); o koşularda şablon tek
UDP portuydu (7882). **2026-12-21'den beri test medya aralığının tamamını okur** (`rtc.udp_port`; yoksa
`port_range_start`–`port_range_end`, o da yoksa 50000–60000, kurulum betiğinin medya kuralı için okuduğu gibi).
`rtc.udp_port` yazılıysa aralığın başından işlemci sayısı kadar portun (aralık daha kısaysa aralığın hepsinin)
`livekit-server.exe` tarafından düğümün adresinde ya da bütün adreslerde bağlı olduğunu denetler; `rtc.udp_port` yoksa
LiveKit portu bağlantı başına açar, başlangıçta hiçbirini bağlamaz ve test bağlı portları denetlemediğini yazar. Güvenlik
duvarını Windows'un uyguladığı etkin ilke deposundan okur (yerel kurallar ve grup ilkesinin kuralları birlikte): etkin
profilde grup ilkesinin yerel kuralları kapatmadığını (`AllowLocalFirewallRules`; kapatılmışsa "LiveKit" grubunun kuralları
geçersizdir), aralığın her portunun "LiveKit" grubunun etkin bir UDP kuralınca açıldığını ve etkin, gelen, hangi depodan ya
da gruptan olursa olsun hiçbir engelleme kuralının (programı "Any" ya da `livekit-server.exe`, hizmeti "Any" ya da
`LiveKit` olan, etkin bir profilde) aralıktan bir portu kapatmadığını; kapatan kuralı port ve adıyla basar. Aralıklı
şablonla laboratuvarda (8 işlemcili düğüm, 7882–7897'nin 7882–7889'u bağlı) 127 denetimin hepsi geçti; aralığın bağlı
olmayan bir portunu (7890) kapatan bir engelleme kuralıyla test o denetimde FAIL verip kuralın adını söyledi
(`docs/m5-measurements.md` §16). O koşu güvenlik duvarını yalnız yerel depodan okuyordu; etkin depodan okuma ve profil
denetimi incelemeden sonra eklendi. Bugünkü biçimiyle 2026-12-21'de pilot provasında aynı düğümde iki kez koştu
(`docs/m5-measurements.md` §21): olduğu gibi **132 denetimin hepsi geçti** (beş denetim noktasının her birinde etkin profilde
yerel kuralların geçerli olduğu satırı da), 287 sn; aralığın bağlı olmayan bir portunu (7890) kapatan yerel bir engelleme
kuralıyla ilk kurulumdan sonraki denetimde FAIL verdi, kapatan kuralı adıyla söyledi ve 1 ile çıktı (135 sn).

`Invoke-LiveKitLoadTest.ps1` odayı kendisi oluşturur (`room.auto_create: false`) ve
sonra siler; anahtar ve sır `lk`'ya yalnızca ortam değişkenleriyle (`LIVEKIT_URL`,
`LIVEKIT_API_KEY`, `LIVEKIT_API_SECRET`) geçer. Katılımcılardan biri bağlanamazsa, bir
abone beklenen iz sayısını almazsa ya da kayıp %1'i aşarsa FAIL basar ve 0 dışı kodla çıkar.
Beklenen iz sayısı abone başına `min(yayıncı, düzenin üst sınırı)`'dır: `-Layout` `lk`'ya
`--layout` olarak geçer; `speaker` (varsayılan, `lk`'nın da varsayılanı) her aboneyi en çok 6
katılımcıya abone eder, `3x3` 9'a, `4x4` 16'ya, `5x5` 25'e. `lk`'nın tablosu beklenen
sütununda hep yayıncı sayısını basar (8 yayıncı, speaker: sağlıklı bir abone `6/8`).
Yayıncı sayısı üst sınırı aşarsa, katılıp hiç yayın yapmayan bir yayıncı hiçbir denetime
yansımaz (`lk` yayın hatalarını hiçbir yerde bildirmez); betik bunu kaç yayıncı için
geçerli olduğuyla birlikte açıkça yazar. Spike A bu yüzden `-Layout 3x3` kullanır. CPU
yalnızca yük gerçekten koştuysa ve `livekit-server.exe` örneklenen makinede
(`-NodeComputerName`, varsayılan betiğin çalıştığı makine) her örnekte görüldüyse
değerlendirilir; yük üretecinden SFU'yu örneklemeyi unutmak böylece PASS üretmez.
`-SkipCpuCheck` CPU'yu yalnızca bilgi olarak basar (işlev denetimi için; Spike A'da
kullanılmaz). `lk`'nın kendi koruma süresi katılımcı sayısıyla büyür (`lk` saniyede 5
katılımcı bağlar, ardından `--duration` kadar bekler).

### 4.3 Portlar

| Port | Protokol | Nerede | Kim erişir |
|---|---|---|---|
| 8443 | TCP | Yankı düğümü | İstemciler / yük dengeleyici |
| 8080 | TCP | Yankı düğümü | Yalnızca TLS'i yük dengeleyici sonlandırıyorsa (`-EnableHttp`) |
| 9443 | TCP | Yankı `api` düğümü | Mesh (M2, `Yanki:Cluster:Enabled`): yalnızca diğer `api` düğümleri, karşılıklı TLS (`Set-YankiFirewall.ps1 -EnableMesh -MeshRemoteAddress`); tek bir adreste dinlemesi için `Yanki:Cluster:MeshListenAddress` (bölüm 4.2) |
| 9445 | TCP | Push aktarıcısı (DMZ) | Yalnız iç `api` düğümleri, karşılıklı TLS (M5, `Set-YankiFirewall.ps1 -PushRelay -RelayRemoteAddress`; bölüm 21). Aktarıcı dışarıya yalnız TCP 443'le çıkar |
| 7880 | TCP | LiveKit | Yalnızca Yankı `api` düğümleri (sinyal vekili ve oda hizmeti çağrıları) |
| 7881 | TCP | LiveKit | İstemciler (UDP engelliyse ICE/TCP) |
| 7882–7897 | UDP | LiveKit | İstemciler (birincil medya; şablondaki aralık, en az işlemci sayısı kadar port: aşağıda) |
| 3478 | UDP | LiveKit | İstemciler (TURN) |
| 443 | TCP | LiveKit (TURN/TLS) | İstemciler (yalnız TCP 443'e çıkabilen ağlar). Medya düğümünün kendi adresinde; aynı sunucuda `yanki.exe` ya da IIS 443'ü tutuyorsa ikinci adreste |
| 30000–40000 | UDP | LiveKit | İstemciler (TURN aktarım tahsisleri) |

**Medya portları: tek port değil, aralık (M5).** `livekit.yaml`'daki `rtc.udp_port` bir port (`7882`) ya da bir aralık
(`"7882-7897"`) olabilir; aralıkta LiveKit işlemci başına bir UDP kanalı açar (aralığın başından, işlemci sayısı kadar;
fazlası kullanılmaz) ve bağlantıları bunlara dağıtır. Şablon ve öneri **aralıktır, en az düğümün işlemci sayısı kadar
port** (üreticinin önerisi): laboratuvardaki yük ölçümünde (8 işlemcili Windows Server sanal makinesi, 8 yayıncı ve
100 abone, 10 dakika, her yapılandırma iki kez) aynı toplantı tek portla `livekit-server`'a bir çekirdeğin yaklaşık
%100'ünü, 8 portla %35–39'unu harcattı; düğümün toplam işlemcisi %15–17'ye karşı %7–8 idi, kayıp ve katılım ikisinde de aynıydı
(`docs/livekit-windows-spike.md` §1.11 ve §4; geçici, gerçek donanımdaki ölçüm M7'den önce). Aralığı değiştirince
`Install-LiveKitService.ps1`'i yeniden çalıştırın: medya kuralını `livekit.yaml`'da yazan portlara göre açar (adı portları
taşır, ör. `LiveKit - media (UDP 7882-7897)`) ve başka portlar için kalmış medya kuralını kaldırır.

**Medya düğümünün trafiği yön yön (M5).** İstemciden medya düğümüne: UDP 7882–7897 (`rtc.udp_port`), TCP 7881, TCP 443 (TURN/TLS),
UDP 3478 ve UDP 30000–40000; istemci sinyalleşme için medya düğümüne değil Yankı'nın kendi adresine gider (vekil,
`/media/{node}/`). Yankı `api` düğümünden medya düğümüne: TCP 7880 (sinyal vekili ve oda hizmeti). Medya düğümünden
Yankı'ya: webhook isteği, `livekit.yaml`'daki `webhook.urls` adresine (Yankı'nın istemcilere açık adresi ve portu,
yük dengeleyiciden geçebilir; TLS ise medya düğümü o sertifikaya güvenmelidir). LiveKit TURN/TLS için istemcilere
her zaman `turns:<turn.domain>:443` adresini verir: `tls_port` 443 değilse (ve önünde 443'ü ona ileten bir yük
dengeleyici yoksa) bu yol hiç çalışmaz. 5349'u açan eski kural (`LiveKit - TURN over TLS (TCP 5349)`)
`Install-LiveKitService.ps1`'in her çalıştırmasında kaldırılır. Bu trafiğin ağda DSCP ile işaretlenmesi Windows'un ilke
tabanlı QoS'unun işidir, Yankı işaretlemez (bölüm 22.4).

**Dinleme portlarını seçerken (M4).** Yankı düğümünün dinlediği portlar istemci adresleri (`Yanki:Server:Urls`, komut
satırında `--urls`; her rolde açılır, `/healthz` ve `/readyz` de oradadır) ve `api`/`search` düğümünde mesh portudur
(`Yanki:Cluster:MeshPort`); başka bir dinleyici yoktur (metrikler SQL'e yazılır). Bu portlar Windows'un dinamik port
aralığının **dışından** seçilir (varsayılanı 49152–65535; `netsh int ipv4 show dynamicportrange protocol=tcp`). Hyper-V
rolü, kapsayıcılar ve benzeri özellikler açık bir sunucuda Windows bu aralıktan port blokları ayırır
(`netsh int ipv4 show excludedportrange protocol=tcp`); ayrılan bir porta hiçbir program bağlanamaz ve bloklar her
yeniden başlatmada yeniden seçilebilir. Dinamik aralıkta bir port bugün çalışsa da bir yama gecesinden sonra servisi
açılmaz bırakabilir. 8443 ve 9443 aralığın dışındadır. Dinamik aralıkta bir port zorunluysa bir yönetici onu Yankı için
ayırır: `netsh int ipv4 add excludedportrange protocol=tcp startport=<port> numberofports=1` (ve aynısı `ipv6` ile);
Microsoft'un `netsh interface` başvurusuna göre bu ayırma varsayılan olarak kalıcıdır (`store=persistent`; `store=active`
yalnız bir sonraki yeniden başlatmaya dek sürer). Ayırmayı port Windows'un ayırdığı bir aralıkta değilken
ve başka bir program onu tutmazken yapın (önce `show excludedportrange` ile bakın): bu bir önlemdir, başvurunun yazdığı
bir kural değildir; başvuru yalnız kalıcılığı belgeler.
Yöneticinin ayırdığı porta (listede `*` ile işaretli) programlar açıkça bağlanabilir; Windows onu yalnızca kendisi
kullanmaz. Yankı bu komutu hiçbir zaman kendisi çalıştırmaz. `yanki doctor`'ın `listen-ports` satırı bu kuralı denetler
(bölüm 9).

### 4.4 Web uygulaması (M3)

**Yerleşim.** Web uygulamasının derleme çıktısı (`clients/apps/web/dist`) yayında yanki.exe'nin yanındaki `web`
klasörüdür (`<InstallDir>\web`). `Build-Msi.ps1` önce uygulamanın derlenmiş olmasını ister
(`pnpm -C clients --filter @yanki/web build`; başka bir klasör için `-WebDist`) ve onu yayına alır. **Önceden
sıkıştırma web derlemesinin işidir** (P17 (e)): derleme her dosyanın yanına `.br` ve `.gz` kopyasını yazar; yayın,
MSI ve `Install-Yanki.ps1` klasörü derlemenin bıraktığı gibi taşır, kendileri sıkıştırmaz. Böylece düz bir
`dotnet publish`, MSI ve betikle kurulan düğüm aynı dosyaları sunar (önceden yalnız MSI sıkıştırıyordu). Kopyalar
yoksa düğüm dosyaları sıkıştırmadan gönderir; `Build-Msi.ps1` bunu uyarır, `Test-Msi.ps1` iki kodlamanın kopyalarını
arar. **Kaynak haritaları (`*.map`) dağıtılmaz ve sunulmaz** (P17 (d)): bir harita uygulamanın kaynak kodunu dışarı
verir. Web derlemesi haritaları `dist`'in dışına yazar (istemci hata raporlarını çözmek için saklanır); yayın
`web` klasörüne harita almaz, `Build-Msi.ps1` haritalı bir yayın klasörünü reddeder, `Test-Msi.ps1` pakette harita
olmadığını denetler ve düğüm klasörde unutulmuş bir haritaya da 404 döner. Yükseltmede klasör bütünüyle değişir (MSI
eski ürünü önce kaldırır, betik eski `web` klasörünü siler): eski derlemenin dosyaları birikmez. API'ye özel paket
için `Build-Msi.ps1 -SkipWeb`. Klasörün yeri `Yanki:Web:RootPath` ile değiştirilebilir (`docs/configuration.md`).

**`PublicUrl` gerekir.** Tarayıcı oturum çerezi yalnız `Yanki:Server:PublicUrl`'in kökeninden kabul edilir ve OIDC
girişi onu ister; ayarlı değilse sayfa açılır ama hiçbir tarayıcı giriş yapamaz. `Install-Yanki.ps1 -PublicUrl
https://yanki.corp.example` onu yazar (verilmezse `api` düğümünde betik uyarır); düğüm de uygulamayı `PublicUrl`'siz
sunduğunda açılışta bir Warning loglar.

**Hangi düğüm sunar.** Yalnız `api` rolündeki düğüm (uygulama `/api` ve `/ws` ile aynı kökende olmalı). `worker`,
`search`, `push-relay` düğümleri sunmaz. `web\index.html` yoksa `api` düğümü yine açılır ve yalnız API'yi sunar;
açılış logunda klasörü adlandıran bir Warning vardır.

**Yükseltmede operatörün yaptığı** (P17 (f), P1). v1'den önce sürümler arası karışık küme desteklenmez ve önceki
derlemenin dosyaları tutulmaz:
1. Bütün `api` düğümleri **aynı bakım penceresinde** yükseltilir; yük dengeleyicinin arkasında hiçbir an iki farklı
   sürüm birlikte trafik almaz. Pratikte: hepsi durdurulur, şema göçü bir kez uygulanır (`yanki migrate`, düğümler
   dururken), hepsi yeni sürümle başlatılır (§6'daki komutlar düğüm başına aynıdır, ama düğümler sırayla değil
   birlikte durur). Öteki rollerdeki düğümler de aynı pencerede yükseltilir.
2. Kullanıcılara bir şey yaptırılmaz. Yükseltmeden önce açılmış bir sekme, henüz yüklemediği bir parçayı (yeni
   sürümde artık olmayan, adı içerik özetli dosya) istediğinde 404 alır; uygulama bunu yakalar ve kullanıcıya
   sayfayı yeniden yüklemeyi önerir (iskelette vardır). Yeniden yükleme yeni sürümü getirir; `index.html` her
   kullanımda yeniden doğrulandığı için eski sayfa önbellekten gelmez.
3. Pencereden sonra `/readyz` ve `yanki doctor` her düğümde denetlenir (§6, 6. adım).

**Sunum kuralları.**
- `assets/` altındaki dosyaların adı içerik özetini taşır: `Cache-Control: public, max-age=31536000, immutable`.
  Geri kalan her şey (`index.html` başta) `Cache-Control: no-cache` ile gider: tarayıcı her kullanımda ETag ile sorar,
  yeni sürüm hemen görülür.
- İstemci `Accept-Encoding` ile kabul ediyorsa `x.br` (önce) ya da `x.gz`, `x`'in yerine gönderilir
  (`Content-Encoding`, `Vary: Accept-Encoding`). Tarayıcılar `br`'yi yalnız HTTPS'te ister; düz HTTP'li laboratuvar
  düğümü `.gz` alır.
- **SPA geri dönüşü**: hiçbir uca eşlenmeyen bir GET ya da HEAD, son yol parçasında nokta yoksa ve `/assets` altında
  değilse `index.html` alır (`/c/<id>`, `/admin/...` gibi istemci rotaları). Sunucu yolları için hiçbir zaman
  dönmez: `/api`, `/ws` (ve `Yanki:Realtime:Path`), `/healthz`, `/readyz`, `/openapi` ve altlarındaki her yol,
  ilk parçasında nokta olan her yol (gRPC hizmetleri, `/.well-known`). Bulunamayan bir dosya ya da API yolu her zaman
  API'nin hata biçiminde (`application/problem+json`) 404'tür.
- **Tek köken**: `Yanki:Server:PublicUrl` ayarlıysa uygulamaya başka bir şema, ad ya da portla gelen istek aynı yol
  ve sorguyla `PublicUrl`'in kökenine yönlendirilir (307; kalıcı değil, `PublicUrl` sonradan değişirse tarayıcılarda
  eski adres kalmasın). API istekleri yönlendirilmez. Karşılaştırma iletilen başlıklardan sonra yapılır: TLS yük
  dengeleyicide sonlanıyorsa `KnownProxies` dolu olmalıdır (§5), yoksa düğüm her isteği `http` görür ve tarayıcı
  sonsuz yönlendirmeye düşer. Yük dengeleyici `Host` başlığını değiştirmemeli ya da `X-Forwarded-Host` göndermelidir.

**Güvenlik başlıkları.** İstemci portundaki her yanıtta (mesh portunda değil):

| Başlık | Değer | Neden |
|---|---|---|
| `X-Content-Type-Options` | `nosniff` | Tarayıcı içerik türünü tahmin etmez; JSON ya da dosya betik diye çalıştırılamaz. |
| `X-Frame-Options` | `DENY` | `frame-ancestors`'ı tanımayan eski tarayıcılar için çerçeveleme yasağı. |
| `Referrer-Policy` | `same-origin` | Mesajdaki bir bağlantıya tıklayınca uygulamanın adresi (konuşma kimliği) dış siteye gitmez; aynı köken isteklerinde `Origin` başlığı korunur (`no-referrer` bazı formlarda `Origin: null` gönderir ve çerez denetimini bozardı). |
| `Strict-Transport-Security` | ASP.NET varsayılanı (30 gün) | Development dışında; mevcut davranış. |

Uygulamanın yanıtlarında (dosyalar, `index.html`, yönlendirme) ayrıca:

| Başlık | Değer | Neden |
|---|---|---|
| `Content-Security-Policy` | `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob:; font-src 'self'; connect-src 'self' wss://<PublicUrl'in adı>; media-src 'self' blob:; worker-src 'self'; manifest-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'` | Betik yalnız kökenden; `unsafe-inline` ve `unsafe-eval` yok, satır içi betik ya da `eval` enjekte edilse çalışmaz. Satır içi stil serbest: bileşen ve düzenleyici kitaplıkları çalışma anında stil ekler (T13). **`data:` hiçbir yönergede yoktur** (P17 (d)): bir mesajın ya da enjekte edilmiş biçimlemenin `data:` adresiyle görsel, yazı tipi ya da SVG yüklemesine kapı açılmaz; web derlemesi her varlığı dosya olarak yazar (satır içine almaz), uygulamanın kendi ürettiği görseller `blob:`'dur. `connect-src` WebSocket kökenini de açıkça adlandırır (`'self'`'i ws şemalarına eşlemeyen tarayıcılar için; `PublicUrl` yoksa yalnız `'self'`). `form-action 'self'`: OIDC girişi form gönderimiyle değil bağlantıyla başlatılmalıdır (tarayıcı form yönlendirmesini de denetler). `frame-ancestors 'none'`: tıklama hilesine karşı. |
| `Cross-Origin-Opener-Policy` | `same-origin` | Uygulamanın açtığı ya da onu açan başka kökenden bir pencere onun `window`'una ulaşamaz. Giriş akışları tam sayfa yönlendirmedir, açılır pencere kullanmaz. |
| `Cross-Origin-Resource-Policy` | `same-origin` | Uygulamanın dosyaları başka bir siteye gömülemez. API yanıtlarına konmaz (M4 masaüstü istemcisi başka bir kökenden yükleyebilir). |
| `Permissions-Policy` | `camera=(self), microphone=(self), display-capture=(self), geolocation=(), payment=(), usb=()` | Aramalar (M5) yalnız kendi kökeninde kamera, mikrofon ve ekran paylaşımı ister; gerisi kapalı. |

Uygulamanın olmayan her yanıtta (API, problar, hatalar) `Content-Security-Policy: default-src 'none'; frame-ancestors
'none'`: bu yanıtların hiçbiri sayfa olarak çizilmek için değildir. Bir ucun kendi koyduğu başlık korunur. Bilerek
konmayanlar: `Cross-Origin-Embedder-Policy` (paylaşılan bellek kullanılmıyor; konursa her alt kaynak CORP ister),
Trusted Types (seçilen düzenleyici kitaplığıyla denenmeden açılmaz), CSP rapor adresi (istemci hata raporu ucu M3'te
gelince değerlendirilir). Çerezin kendisi (`HttpOnly`, `Secure`, `SameSite`) ve yazma isteklerindeki `Origin` denetimi
`docs/identity-sessions.md`'dedir.

Başlıklar istemci portunun `/api/v1/sync` ve geçmiş dahil her yanıtında yazılır (API yanıtında dört başlık; değerler
açılışta bir kez kurulur).

**OIDC dönüşünde hata** (P17 (i)). Uygulamayı `PublicUrl` ile sunan düğümde, OIDC geri çağrısında başarısız olan bir
tarayıcı JSON yanıtında kalmaz: `PublicUrl`'in kökenindeki `/signin?error=<kod>` sayfasına 303 ile gönderilir. Kodlar
kapalı bir kümedir (`docs/identity-oidc.md`); yönlendirmede sağlayıcının yanıtından ya da istekten hiçbir şey taşınmaz.
Uygulama sunulmuyorsa ya da `PublicUrl` yoksa geri çağrı eskisi gibi hata yanıtı döner.

### 4.5 Arama düğümü (M3)

`search` rolündeki düğüm kendi Lucene.NET indeksini tutar ve onu yalnız SQL'den kurar (plan T9); mesh yayınına ve iş
kuyruğuna dayanmaz. İndeks bir önbellektir: silinebilir, yedeklenmez, `yanki search rebuild` ile yeniden kurulur.

**İndeks dizini.** `Yanki:Search:IndexDirectory` (kodun varsayılanı `%ProgramData%\Yanki\search`; `Install-Yanki.ps1`'in
şablondan ürettiği yapılandırma onu `<DataDir>\index` yapar, ör. `D:\YankiData\index`; başka bir hızlı diske koymak için
açıkça yazın). İçinde:

| Ne | Anlamı |
|---|---|
| `gen-<utc>-<rastgele>\` | Bir indeks (kuşak). Biri hizmet verir; yeniden kurma yanına ikincisini yazar |
| `current` | Hizmet veren kuşağın adı. Yer değiştirme bu dosyanın tek bir atomik yeniden adlandırmasıdır |
| `<kuşak>.feed.json` | Beslemenin son commit'teki durumu: güvenli an (aşağıda, saklama süresi), açık onarım boşlukları |
| `<kuşak>.open` | O kuşağı açık tutan sürecin kilidi; kilidi tutulan kuşak silinmez |
| `rebuild.lock`, `rebuild.json` | Aynı anda tek yeniden kurma; son yeniden kurmanın başlangıcı, bitişi ve belge sayısı |

Dizin yoksa düğüm onu korumalı bir ACL ile kurar (servis hesabı, SYSTEM ve Administrators; kalıtım yok): dosyalar mesaj
metni taşır. Önceden var olan dizine dokunmaz; `doctor` (`search-index`) geniş grupların okuma iznini hata sayar.
`Install-Yanki.ps1` (tam kurulum ve `-AclOnly`) `<DataDir>\index`'i aynı korumalı ACL ile kendisi kurar ve her
çalıştırmada bu ACL'i yeniden uygular (önceki sürümleri klasörü `%ProgramData%`'nın kalıtımla gelen, `BUILTIN\Users`'a
okuma veren ACL'iyle açıyordu; `doctor` bunu hata sayardı). Yapılandırmada başka bir `IndexDirectory` yazılıysa betik o
klasöre dokunmaz. İndeks diskinin şifrelenmesi pilot kılavuzunda önerilir (`docs/pilot.md`).

**Besleme.** Yeni mesajlar `messages`'ın zaman sıralı kimlik indeksinden okunur; gönderim yoluna iş eklenmez. Üç okuma vardır:
*hızlı okuma* commit edilmiş mesajları hemen indeksler (commit'ten aranabilir olmaya hedef ≤ 2 sn); *yeniden bakma okuması*
(P20 (et)) her turda SQL Server'ın saatine göre `FeedRecheckMarginMs`'ten (varsayılan 1.000 ms) eski kimlikleri yalnız anahtar
olarak okur ve hızlı okumanın atladığını indeksler: kimliği daha büyük bir mesaj okunduktan sonra commit olan satırı
(eşzamanlı gönderimde olağan; iki `api` düğümünün saat farkı da yol açar). Bu pay `Yanki:Cluster:MaxClockSkewMs` artı commit
süresinden büyük olmalıdır (saati SQL Server'ınkinin gerisinde olan `api` düğümünün kimlikleri o kadar eski görünür) ve
`FeedMarginMs`'ten küçük (küçük değilse okuma kapalıdır); bu koşullar tutmazsa düğüm açılışta uyarır (olay 3624), `doctor`
(`search-feed`) uyarı verir. *Kesinleşen okuma* aynısını `FeedMarginMs`'ten eski kimlikler için yapar ve ikisinin de
kaçırdığını (daha da geç commit olanı) indeksler; indeksle birlikte saklanan imleç yalnız kesinleşen okumayla ilerler. Bir
satır bu okumalardan yalnız biriyle uygulanır. Düzenleme ve silme `message_changes`'tan okunur; imleç ilk eksik kimliğin ötesine, o boşluk `FeedMarginMs`'ten eski olmadan geçmez (`docs/data-model.md`); boşluğun
ötesindeki düzenleme ve silmeler ise beklemeden uygulanır. Payı aşacak kadar geç commit olan bir mesajı konuşmanın boşluksuz
`seq`'i ele verir (ya da son mesajsa dakikada bir yapılan `last_seq` denetimi; denetim son 15 dakikada görülen konuşmalar
arasında, en uzun süredir denetlenmeyenden başlayarak döner, turda en çok 5.000 konuşma): o aralık yeniden okunur ve
indekslenir (onarım yolu; logda olay 3607, ölçü aleti `yanki.search.feed_repairs`). Açık onarım boşlukları her commit'ten önce
ve sonra `<kuşak>.feed.json`'a yazılır. Her açılışta (ve yeni kuşağa geçişte) besleme, kesinleşen imlecin 15 dakika gerisinden
başlar ve o penceredeki mesajları yeniden uygular: kapanıştan hemen önce ya da kapalıyken geç commit olan mesaj da böylece
bulunur. `feed.json`'dan geri yüklenen boşlukların konuşmaları bu yeniden uygulama bitip kesinleşen okuma yetişene kadar
yayımlanmaz (aşağıda "Aranabilir olma"; istek onları kendi son `seq`'iyle sınırlar ve boşluk varsaymaz): geri yüklenen boşluk
konuşmanın en büyük `seq`'ini bilmez, yeniden uygulama onu yeniden öğretir. Boşluk `seq`'inin belgesi indekste olmadığından
görünmez; bu sürede yalnız sayarak durma gecikir. Okumaların hepsi RCSI altında tek ifadedir, paylaşılan kilit almaz,
ifadeden sonra hiçbir şey tutmaz; parti `FeedBatchSize` satırdır.

Okunan her satır indekse yazılır: türü ne olursa olsun, metinsiz satır da (sözcüğü olmayan bir belge olarak) ve silinmiş
satır da. Silinmiş mesaj bir *yer tutucu* belgedir (kimlik, konuşma, `seq`, zaman; metin, gövde, gönderen yok; hiçbir
sorgunun sonucu olmaz; P20 (dz)): indekste her konuşmanın beslenen her `seq`'inin tam bir belgesi vardır ve sorgu bir
konuşmada görünür mesajları buna dayanarak sayar. Bu yüzden `search status`'un ve `search_nodes`'un belge sayısı silinmiş
mesajları da sayar.

**Aranabilir olma.** Parti uygulamak indeksin okuyucusunu yeniden açmaz (P20 (ef)): okuyucu, son yenilemeden beri bir şey
uygulandıysa `RefreshIntervalMs`'te bir (varsayılan 500 ms) ve beslemenin her commit'inde (en çok saniyede bir) yenilenir.
Commit'ten aranabilir olmaya gecikme böylece yoklama aralığı (`FeedPollIntervalMs`, 250 ms) + okuma + yenileme aralığı + bir
yeniden açılıştır; boşta yarım saniye civarı, en kötüsü kabaca 1 sn artı yeniden açılış (500M belgede ölçülen yeniden açılış
p50 115–122 ms, en kötüsü 1,5–1,9 sn: `docs/m3-measurements.md` §2.8). Yeni ya da birleşmiş kesimin zaman özeti hiçbir sorgu
onu görmeden hesaplanır. Düğüm her yenilemeyle konuşma başına uyguladığı en büyük `seq`'i ve onun altında henüz hiçbir
okumanın uygulamadığı `seq`'leri (açık boşluklar; az ve kısa ömürlü) de yayımlar (P20 (es); `docs/protocol.md` "Arama",
Yetki): bir mesaj o sorguda `seq`'i bu en büyük `seq`'i aşmıyorsa ve bir boşlukta değilse görünür. Boşluk yalnız kendi
`seq`'lerini saklar, konuşmanın daha yeni mesajlarını saklamaz; aranabilir olan hiçbir şey bir yenilemeden uzun saklanmaz.
Sorgunun sayarak durması boşluk `seq`'lerini görülmüş sayar, boşluk kapsamın tamamlanmasını engellemez. Hızlı okumanın
atladığı satırın kendisi yeniden bakma okumasıyla, kimliği `FeedRecheckMarginMs` eskiyince uygulanır (gecikmesi yaklaşık bu
pay + yoklama aralığı + yenileme aralığı); daha da geç commit olan satır kesinleşen okumaya, yaklaşık `FeedMarginMs`'e
(varsayılan 10 sn) kalır, gerçekten kaçırılmış satır onarım okumasına (en az 2 × `FeedMarginMs`). Onarım bir `seq` için satır
bulamazsa o konuşma ve `seq` için türetilmiş anahtarlı bir yer tutucu yazar (olay 3623): her `seq`'in belgesi olur, boşluk
kapanır. Ölçü aletleri: `yanki.search.feed_lag` gecikmeyi satırı uygulayan okumaya göre etiketler (`kind`: `new` hızlı okuma,
yetişmiş sayfa başına bir örnek; `recheck` ve `settle` her geç satır için bir örnek); `yanki.search.feed_late_rows`
(`kind`: `recheck`, `settle`) geç commit olan satırları, `yanki.search.feed_seq_placeholders` yer tutucuları sayar. Açılıştaki
yeniden uygulamanın satırları geç sayılmaz.

**Sorgunun yürüyüşü** (P18 (e), P20 (dz), (eb); `m3-search-speed`). Sorgu kesimleri en yeni zamanlısından başlayarak, her
kesimi sonundan geriye büyüyen pencerelerle okur ve toplanan k'ıncı sonuç okunmamış her şeyden iyi olunca durur. Bir belgeye
ancak sorgunun *gereklerini* taşıyorsa bakılır: her sözcüğün kökü (ya da yazım toleranslı listede seçeneklerinden biri; tırnaklı
tek sözcükte tam biçimi; öbekte her sözcüğün kökü) ve `from` varsa göndericilerden biri. Gerekler kayıt listeleridir; sonuç
olabilecek her belge hepsini taşır, bu yüzden bakılan belgeler sonuçları kapsar ve her biri önceki denetimlerin aynısından
geçer (yetki ve görünürlük, yer tutucu, zaman ve gönderen süzgeci, sözcüklerin eşleşme sınıfı, imleç): sonuçlar, sıraları ve
imleç gereklerden önceki yürüyüşünkilerle aynıdır. İki biçim (P20 (eb)) yalnız neyin önden okunduğunda ayrılır. *Terimden
yürüyen* biçim gereklerin en seyreğinin kayıtlarını okur, ötekileri onun belgesine ilerletir (birbirine atlayarak; en çok
reddeden gerek bir sonraki denemede öne alınır). *Konuşmalardan yürüyen* biçim kapsamların bir penceredeki görünür belgelerini
sayarak okur (sayım tamamlanan kapsam daha eski kesimlerde okunmaz) ve gereklerin tuttuklarını denetler; pencere pencere
okuduğu için sayfası erken dolan sorgu kesimin geri kalanını okumaz. Biçimi seçim kuralı belirler: iki biçimin işi, gereklerin
indeksteki payları birbirinden bağımsızmış gibi çarpılarak tahmin edilir (`FormSelection`; sabitleri 500M'lik indekste iki
biçim zorlanarak uydurulmuştur). Yazım toleranslı ilk sayfa, katı yürüyüş sayfadan az sonuç bulduğunda istenir; o yürüyüş
sonuna kadar gitmiştir, katı sonuçların hepsi bellidir: toleranslı yürüyüş onlardan başlar ve yalnız bir seçenekle eşleşen
belgeleri arar; sekizden çok terimli sorguda (her terim sayılır, tırnaklı öbek tek terimdir) bu yürüyüş hiç yapılmaz
ve terim sözlüğü açılmaz (P20 (he)). Sayfasını doldurmadan çok iş yapmış bir terim yürüyüşü (seyrek eşleşme ya da hiç
eşleşmeyen yaygın sözcükler) sonraki kesimlerini birkaç iş parçacığında yan yana okur (sürecin kullanabildiği işlemcilerin yarısı, en çok 8). Her yürüyüş
`Debug` düzeyinde biçimini, iki tahminini ve işini loglar (olay 3503: kesim, sözlük araması, posting, ilerletme, aday, sonuç,
süre; sorgu metni ve kimlik yok).

**Hazır olma.** Düğüm sorgu alır (`search_nodes.ready`, `/readyz`'deki `search` denetimi) ancak indeks açık ve ısıtılmışsa,
saklama süresinin içindeyse ve besleme son 30 sn içinde yetişmişse. *Isıtma* (P20 (ee); durum `warming_up`): açılan
indeksin her kesiminin zaman özeti paralel hesaplanır (her zaman sonuna kadar), sonra kesimlerin doc values'ı baştan sona
bir kez okunur ve terim sözlükleri açılır (konuşma sözlüğü sonuna kadar yürünür), en çok `WarmUpLimitSeconds` (varsayılan
120 sn) boyunca: ilk sorgular diski ödemesin diye (`docs/m3-measurements.md` §2.8: soğuk ilk sorgu saniyeler, ılık olan
milisaniyeler). Süre dolarsa düğüm yine hazır olur ve ne kadarını okuduğunu loglar (olay 3622; bitince 3621). Isıtma
açılışta, düğümün kendi yeniden kurmasından sonra ve başka süreçte yeniden kurulmuş kuşağa geçmeden önce yapılır; son
durumda yeni kuşak ısıtmadan sonra kendi beslemesiyle bir kez yetiştirilir (yeniden kurmanın commit'i ısıtma kadar eskidir) ve
geçiş ancak o zaman olur; eski kuşak o ana kadar hizmet vermeyi ve beslenmeyi sürdürür, düğüm bu sürede hazır kalır. Hata
sonrası yeniden açılan indeks de kendi beslemesi bir kez yetişene kadar hazır sayılmaz. SQL'e ulaşamayan düğüm silinmiş metni sunmamak için 30 sn
sonra sorgu almaz. Yalnız `search` rolündeki düğümde hazır olmamak `/readyz`'i 503 yapar; `api` rolünü de taşıyan düğümde
`Degraded` (200) olur, düğüm sohbete hizmet etmeyi sürdürür. Durduran düğüm satırını `ready = false` yapar.

**İlk açılış ve yeniden kurma.** Hizmet veren kuşak yoksa ya da bu sürümün okuyamadığı bir kuşaksa (başka bir indeks biçimi,
bozuk dosyalar; olay 3616) düğüm açılışta yenisini kendisi kurar (bu sürede hazır değildir); okunamayan kuşak yer değiştirmeden
sonra silinir. *Biçim değişikliği:* indeks biçimi 5'tir (yer tutucular, normsuz metin alanları, yeni kök kuralı ve korunan kök
listesine eklenen teknik sözcükler, P20 (eg), (er); 4 ile gönderen de bir terimdir, `from` süzgeci kendi kayıt listesinden
okunur: aşağıda "Sorgunun yürüyüşü"; 50M mesajlık indekste dizini %1,4 büyütür, kurmayı %6 yavaşlatır; 5 ile, M4'te
(`m4-search-files`), dosya mesajının eklerinin adları metin alanlarına girer (her ad, bir kişinin yazabileceği biçimleriyle: sözcüklerine kesilmiş, olduğu gibi, uzantısız ve birleşik parçalarıyla;
ad başına ilk ikisinden sonra en çok 16 biçim ve zincirin en çok 34 çalışması, protokolün "Dosya adları"; bir değer adın her
birimi için en çok bir sözcük tutar, bu yüzden 100 birimlik bir ad dizine en çok 18 × 100 = 1.800 sözcük koyar), ekleri saklanır ve `has=file` süzgecinin terimi
eklenir; 10M mesajın %3'ü dosya mesajıyken dizin dosyasız biçime göre %2,5 büyür (adların yalnız kesilmiş sözcükleriyle
%1,6 olurdu; biçimler dizine %1,0 katar): biçim 4 ile kurulmuş bir indeks dosya mesajlarının adlarını ve süzgecini bilmezdi, bu yüzden M4'e yükseltilen her arama
düğümü indeksini ilk açılışta baştan kurar). Kök kuralındaki ya
da listesindeki her değişiklik biçimi artırır (bir test bunu denetler). Daha eski biçimli indeks taşıyan bir düğüm bu sürüme yükseltildiğinde ilk açılışta indeksini okuyamaz ve baştan
kurar; bu süre boyunca hazır değildir (yaklaşık saniyede 40 bin mesaj: 500M mesajda 3–4 saat). Birden çok arama düğümü varsa
onları birer birer yükseltin ve sonrakine öncekinin hazır olmasını bekleyerek geçin; tek arama düğümünde arama yeniden kurma
bitene kadar `503` döner. Yeniden kurmanın SQL'e yükü `RebuildRowsPerSecond` ile sınırlanabilir (varsayılan sınırsız; sınır süreyi
uzatır, `ChangeRetentionHours` onu yine karşılamalıdır). Sınırsız tarama işlemcilerini `api` rolüyle paylaşınca gönderimler
bekler: M3'ün tatbikatında (`docs/m3-measurements.md` §8.6; 112M belge, 194 dakikalık kurma) yükün ısınmasından sonra 100 ms'yi
aşan gönderim→ack'lerin hepsi kurmanın içindeydi (fan-out 895, sohbet 2.324; en uzunu ~0,9 sn), koşunun p99'u ise sınırın
altında kaldı (16,2 / 19,2 ms). Yeniden kurma `api` rolüyle aynı işlemcileri paylaşıyorsa `RebuildRowsPerSecond` verin ya da
yeniden kurmayı, işlemcilerini `api` rolünün paylaşmadığı bir arama düğümünde koşturun.
Operatörün kurdurması:

```powershell
& 'C:\Program Files\Yanki\yanki.exe' search rebuild --data-dir D:\YankiData   # yükseltilmiş istem ya da servis hesabı
& 'C:\Program Files\Yanki\yanki.exe' search status --data-dir D:\YankiData
```

`rebuild` aynı makinede, servis çalışırken koşar: eski indeks hizmet vermeyi ve beslenmeyi sürdürür; yeni kuşak SQL'den
zaman sırasıyla kurulur (mesaj kimliği sırası; P18 (e)), yetiştirilir, sonra `current` yer değiştirir. Çalışan servis yeni kuşağı en
geç bir saniye içinde görür, onu ısıtıp yetiştirdikten sonra ona geçer (500M belgede dakikalar sürebilir), eski kuşağı
kapatıp siler; durmuş servis bir sonraki açılışta yenisini açar. Ctrl+C,
SQL hatası ya da çökme eski kuşağı değiştirmez; yarım kuşak ve yer değiştirmeden sonra silinememiş eski kuşak, servisin
indeksi açışında ya da yeni kuşağa geçişinde (ya da bir sonraki yeniden kurmanın başında) silinir. Yarım kalan yeniden
kurma sürdürülmez, yeniden başlatılır. Aynı dizinde ikinci bir `rebuild` (ya da servisin kendi yeniden kurması sürerken)
reddedilir. Dizin henüz yoksa `rebuild` onu kurmaz ve hata verir: servisi bir kez başlatın, dizini kendi hesabı için o
kurar ve ilk indeksi de kendisi kurar. `status` her arama düğümünün satırını yazar: hazır mı, belge sayısı, imleçler,
gecikme, indeks boyutu, son yeniden kurma.

**Saklama süresi.** `message_changes` `worker` düğümlerinde beş dakikada bir süpürülür: `ChangeRetentionHours`'tan eski
satırlar, ama sayılan bir arama düğümünün okumadığı satır asla (satırı saklama süresinden yeni ve okumadığı ilk değişikliği
saklama süresinden genç olan düğüm sayılır). Partiler 1.000 satırdır (kilit yükseltme eşiğinin altında), aralarında
bekleme vardır. Düğüm, indeksinin son yetiştiği anı (`<kuşak>.feed.json`'daki güvenli an) ve okumadığı ilk değişikliğin
yaşını denetler; ikisinden biri saklama süresine (on dakikalık payla) yaklaşmışsa hazır değildir ve yeniden kurar. Bu
yüzden süre, ölçülen en uzun yeniden kurma ile izin verilen kesintinin toplamından uzun olmalıdır: `doctor`
(`search-retention`) en uzun yeniden kurmadan kısa süreyi hata, bir günden az pay bırakanı uyarı sayar. Saklama süresine
(on dakikalık payla) yaklaşacak kadar uzun süren bir yeniden kurma, taraması sırasında yapılan değişikliklerin
süpürülmüş olabileceği için yer değiştirmez ve başarısız olur (olay 3606; `rebuild` komutu nedenini yazar); eski indeks
geçerli kalır, süreyi uzatın.

**Silinen metin.** Silinen ya da kaldırılan mesaj, silme commit olduktan sonra beslemenin bir sonraki turundan sonraki ilk
yenilemede aramadan düşer (yukarıda "Aranabilir olma"); indekste yerini metinsiz yer tutucusu alır. Düzenlenen mesajın eski
metni de aynı yenilemede aramadan çıkar. İkisinin de metni (saklanan
gövde ve terimler) indeks dosyalarında, o belgeyi taşıyan kesim (segment) yeniden yazılana kadar durur. Düğüm bunu
`DeletedTextMaxAgeHours` (varsayılan 168 sa) ile sınırlar: indekse ulaşan ilk silmenin anı indeksin her commit'inde
saklanır (yeniden başlatmada ve kapalı kalınca sürer); bu silme, sınırdan "son geçişin iki katı (en az 1 sa, en çok sınırın
yarısı)" kadar az eskiyince düğüm silme içeren her kesimi ayrı ayrı yeniden yazar (olay 3617, bitince 3618, hata 3619).
Kesimler birer birer yeniden yazılır ve her kesimden sonra commit edilir: kesimin içindeki sıra korunur, kesimler büyümez,
eski kesimin dosyaları onu okuyan son sorgu bitince silinir. Besleme ve sorgular geçiş boyunca sürer (birleştirme
sırasında bekleyen tek iş geçişin o anki kesimidir, beslemeyi durdurmaz); geçiş sırasında gelen silmeler bir sonraki geçişi
bekler. Başarısız olan (3619) ya da doğal birleştirmelerin tuttuğu bir kesimi üç turda yeniden yazamayan (olay 3620) geçişten
sonra saat eski değerinde kalır; düğüm aynı indeksi yeniden denemeden önce bir öncelik süresi (son geçişin iki katı, en az
1 sa) bekler. Bu bekleme bellekte tutulur, yeniden başlatma onu sıfırlar. Yeniden kurma da metni temizler: eski kuşak yer
değiştirmeden sonra silinir. Kapalı kalan düğümde süre işler, açılışta geçiş hemen başlar.

Maliyet (tanı amaçlı, paylaşılan geliştirme makinesi, yerel disk, Türkçe kök ve eklerden üretilmiş metin; belgelerin %1'i
silinmiş): geçiş yalnız silme taşıyan kesimleri okuyup yazar, süre onların boyutuyla doğrusal büyür. Silmeler bütün geçmişe
dağılmışken (her kesimde silme var) 1M belgede (197 MB) 5,5 sn, 3M belgede (560 MB) 19,8 sn, yani yaklaşık 28–35 MB/sn;
silmeler yalnız en yeni %5'teyken 3M belgede 2,0 sn (34 MB yeniden yazıldı). Geçiş sırasında bir sorgunun p50'si değişmedi
(1,5 ms; boşta 2,1 ms), en kötüsü 91 ms'ye çıktı. Bu sayılar kesimleri tek seferde birleştiriciye veren ilk sürümle
ölçüldü; kesimleri birer birer veren ve her kesimden sonra commit eden sürüm 1M belgede (151 MB, 17 kesimin hepsinde silme,
geçiş sırasında 20 ms arayla tek mesajlık partiler) 5,3 sn yerine 6,0 sn sürdü. Aynı ölçümde geçiş sırasındaki en uzun
besleme partisi ilk sürümde 3.630 ms idi (besleme geçişin büyük kısmında durdu), şimdi 110 ms'dir (p50 22 ms); dizinin
geçiş sırasındaki en büyük fazlası ilk sürümde +137 MB idi (silme taşıyan kesimlerin hepsi geçiş bitene kadar iki kopya),
şimdi +47 MB'dir. 500M belgede (yaklaşık 90 GB) silmeler bütün geçmişe yayılmışsa bir geçiş hesapla 45–60 dakikadır
(kesim başına commit bunu birkaç yüzde uzatır) ve haftada bir kez indeksin tamamı kadar okuma ve yazma demektir; diskin
boş alanı en büyük kesim kadar ve o sırada uzun süren sorguların tuttuğu eski kesimler kadar fazladan yer ister.

**Açılışın maliyeti.** Her açılışta besleme kesinleşen imlecin 15 dakika gerisinden başlar (yukarıda) ve o penceredeki her
mesajı yeniden okuyup uygular; düğüm bu sürede hazır değildir (öteki arama düğümü sorguları alır). Ölçülen (tanı amaçlı,
yerel LocalDB): saniyede 700 mesajlık canlı hızın 15 dakikası, 630 bin mesaj, yeniden başlatmada 48 sn; ilk açılışta aynı
630 bin mesajın yeniden kurulması 132 sn. Süre penceredeki mesaj sayısıyla doğrusal büyür (saniyede 200 mesajda yaklaşık
15 sn).

Isıtma bu süreye eklenir (yukarıda "Hazır olma"): zaman özetleri bütün kesimler için, doc values ve terim sözlükleri en çok
`WarmUpLimitSeconds` boyunca. Süresi indeksin doc values boyutuyla doğrusal büyür: 300 bin belgelik bir indekste 0,2 sn
(özetler 21–23 ms, okuma 175–206 ms; tanı amaçlı, paylaşılan makine, dosyalar işletim sisteminin önbelleğinde); 500M
belgede doc values 11,5 GB'tır ve özetler tek başına 21–27 sn sürmüştür (`docs/m3-measurements.md` §2.8), okuma diskin
sıralı okuma hızına bağlıdır. Bu yüzden düğümün belleği doc values'ı ve terim dizinini birlikte taşıyacak kadar olmalıdır.

---

## 5. Yük dengeleyici

- **Sağlık probu:** `GET https://<düğüm>:8443/readyz`. 200 → düğüm trafik alabilir,
  503 → almamalı. Prob aralığı 5 sn, 2 ardışık başarısızlıkta havuzdan çıkarma.
  `/healthz` yalnızca sürecin ayakta olduğunu söyler; **yük dengeleyici `/readyz`
  kullanmalıdır**, aksi halde boşaltma çalışmaz.
- **`/readyz`'in denetimleri** (yanıt gövdesinde `checks`, adlarıyla): `sql` (SQL Server'a ulaşılıyor ve şema var), `drain`
  (düğüm boşaltmada değil), `sessions` (yalnız `api` rolünde: düğüm açıldığından beri oturum sonu yoklaması en az bir kez
  başarılı oldu), `search` (`search` rolünde indeks sorgu alıyor; §4.5), `files-share` (§13) ve `files-scanner` (§14). Yeni
  açılan bir `api` düğümü `sessions` denetimi geçene kadar hazır değildir: o ana kadar oturumu SQL'den okunması gereken
  her isteği geçici hatayla (503) geri çevirir (K4, `docs/identity-sessions.md`). Bu, açılışta çoğunlukla tek bir SQL
  okumasıdır (yoklama açılışta hemen, sonra 250 ms'de bir koşar); `sessions` bir kez geçtikten sonra düğüm kapanana dek
  geçer, sonraki yoklamaların başarısızlığı onu düşürmez (o durumda SQL'e ulaşılamıyorsa `sql` düşer).
- **Oturum yapışkanlığı gerekmez.** WebSocket bağlantısı doğal olarak bir düğüme bağlıdır;
  kopunca istemci yeniden bağlanır ve başka bir düğüme düşebilir — `seq` tabanlı resync bunu
  görünmez kılar.
- **Zaman aşımları:** boşta kalan WebSocket bağlantısı için en az 120 sn (uygulama
  heartbeat'i 25 sn'dir). Daha kısa bir değer bağlantıları gereksiz yere koparır.
- TLS'i yük dengeleyici sonlandırıyorsa arka uçta 8080 kullanılabilir; bu durumda 8080
  yalnızca yük dengeleyicinin alt ağına açılmalıdır (`Set-YankiFirewall.ps1 -EnableHttp`).
  `-EnableHttp` yalnızca güvenlik duvarını açar; `<DataDir>\appsettings.json`'da şu üç
  ayarı elle yapın (betik http/https karışık listeyi bilerek reddeder):
  `Yanki:Server:Urls` içine `http://+:8080`, `Yanki:Server:AllowInsecureHttp: true` ve
  `Yanki:Server:KnownProxies` içine yük dengeleyicinin IP adresleri. Var olan dosya
  sonraki kurulumlarda korunur.

---

## 6. Yuvarlanan yükseltme

Amaç: kullanıcı bir toplantıdan düşmez, mesaj kaybolmaz, yeniden bağlanma dalgası tek bir
düğüme yığılmaz.

> **v1'den önce bu bölümün düğüm düğüm sırası uygulanmaz** (`docs/m3-plan.md` P1, P17 (f)): sürümler arası karışık
> küme desteklenmez; bütün düğümler aynı pencerede durdurulur, göç düğümler dururken bir kez uygulanır, hepsi yeni
> sürümle başlatılır (§4.4 "Yükseltmede operatörün yaptığı"). Aşağıdaki adımlar ve komutlar her düğüm için aynıdır.

Düğüm başına sıra (aynı anda **tek** düğüm):

1. **Boşalt.** Düğüme boşaltma sinyali verilir. `/readyz` derhal **503** dönmeye başlar;
   yük dengeleyici düğümü havuzdan çıkarır ve yeni bağlantı gelmez.
2. **İstemcileri nazikçe gönder.** Düğüm açık WebSocket oturumlarına
   `Reconnect{delayMs: 10000}` çerçevesi gönderir; boşaltma sırasında
   gelen yeni bağlantılar 1013 koduyla kapatılır. İstemciler yeniden bağlanmayı
   `[0, delayMs]` aralığında rastgele geciktirir — en fazla 10 sn'lik pencere, tek bir
   düğüme yığılan sürü etkisini önler.
3. **Boşaltma süresini bekle** (`Yanki:Server:DrainSeconds`, varsayılan 30 sn). Bu süre
   boyunca düğüm devam eden istekleri tamamlar; yeni istek almaz. Kapanma süresi (`DrainSeconds` + 15 sn) bittiğinde hâlâ
   süren bir dosya parçası ya da indirme kesilir: istemci parçayı başka bir düğüme yeniden gönderir, indirme yeniden
   başlar. Bu yüzden yavaş bir aktarım sürerken durdurma kapanma süresinin tamamını alabilir; yine de istenen bir
   durdurmadır ve 0 ile biter (bölüm 12.5).
4. **Şemayı uygula — yalnızca ilk yükseltilen düğümden, bir kez.** Yeni sürümün
   `yanki migrate`'i, diğer düğümler yeniden başlamadan önce çalışır. `Install-Yanki.ps1`
   bunu servisi başlatmadan önce kendisi yapar; sonraki düğümlerde tekrar çalışması
   zararsızdır (bekleyen göç yoktur) ya da `-SkipMigrate` ile atlanır.
5. **Durdur, değiştir, başlat.**

```powershell
# 1-3: sürücü betiği yerine servis üzerinden en basit yol
Stop-Service Yanki            # boşaltma koordinatörü 503 + Reconnect + boşaltma süresini kendi yürütür
.\deploy\windows\Install-Yanki.ps1 -SourceDir <yeni-yayın>
# Özel veri klasörüyle kurulmuş düğümde (ör. node-03) klasörü açıkça verin:
#   .\deploy\windows\Install-Yanki.ps1 -SourceDir <yeni-yayın> -DataDir D:\YankiData
# Install-Yanki.ps1 servisi zaten durdurur, dosyaları değiştirir, migrate çalıştırır ve
# başlatır; var olan appsettings.json ve servis hesabı korunur. -DataDir verilmezse var
# olan servisin --data-dir'i kullanılır; verilen -DataDir ondan farklıysa betik durur.
```

MSI ile kurulmuş düğümde aynı adım (`SERVICE_ACCOUNT` ve `DATADIR` hatırlanır, verilmez;
bölüm 4.1):

```powershell
Stop-Service Yanki            # önce: MSI'nin kendi durdurması boşaltmayı beklemek için tasarlanmadı
$p = Start-Process msiexec.exe -Wait -PassThru -ArgumentList '/i','Yanki.Server-<yeni-sürüm>.msi','/qn','/norestart','/l*v','upgrade.log'
if ($p.ExitCode -ne 0) { throw "msiexec exited with $($p.ExitCode); see upgrade.log" }
& 'C:\Program Files\Yanki\yanki.exe' migrate --data-dir 'D:\YankiData'   # yalnızca ilk düğümde
Start-Service Yanki
```

6. **Doğrula**, sonra bir sonraki düğüme geç:

```powershell
Invoke-WebRequest https://node-01.corp:8443/readyz -UseBasicParsing   # 200 olmalı
& 'C:\Program Files\Yanki\yanki.exe' doctor
# Özel veri klasörüyle kurulmuş düğümde klasörü verin (yoksa doctor varsayılan klasörün yapılandırmasını okur):
#   & 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir D:\YankiData
(Get-Item 'C:\Program Files\Yanki\yanki.exe').VersionInfo.ProductVersion   # <sürüm>+<işleme>: yeni yayınınkiyle aynı olmalı
```

`doctor`'ın `runtime` denetimindeki `installedBuild` satırı kurulu programın sürümünü ve işlemesini yazar
(`<sürüm>+<işleme>`, dosyanın `ProductVersion`'ıyla aynı); `yankiVersion` ve admin panelinin Düğümler ekranı yalnız sürüm
numarasını gösterir, aynı numaralı iki yapıyı ayırmaz (`docs/pilot.md` §7). Satır diskteki dosyayı anlatır: yükseltmeden sonra
yeniden başlatılmamış bir servis hâlâ eski yapıyı çalıştırıyor olabilir.

Kurallar:

- **Veritabanı göçleri geriye uyumlu olmalıdır.** Yuvarlanan yükseltme sırasında eski ve yeni
  sürüm aynı şemaya aynı anda yazar. Sütun silme ve yeniden adlandırma iki sürüme yayılır:
  önce yaz-ve-oku, sonra bir sonraki sürümde temizle.
- Küme içinde **en fazla bir minör sürüm farkı** kabul edilir. Planlı (M2): mesh el
  sıkışması sürümü taşıyacak ve uyumsuzluğu loglayacak.
- MSI ile yükseltme `MajorUpgrade Schedule="afterInstallInitialize"` kullanır: eski sürüm
  önce kaldırılır, sonra yenisi kurulur. Servis önce `Stop-Service Yanki` ile durdurulur
  (bölüm 4.1, "Bilinen açıklar"). `DataDir` klasörü ve `appsettings.json` yükseltmede
  silinmez; yeni servis, `HKLM\SOFTWARE\Yanki` altında hatırlanan hesap ve `--data-dir` ile
  kaydedilir (laboratuvar VM'inde doğrulandı, bölüm 4.1). Kurtarma ayarı ve gecikmeli
  başlatma yükseltmede yeniden uygulanır. MSI servisi başlatmaz: `yanki migrate` (ilk
  düğümde), sonra `Start-Service Yanki`.
- M3'ten M4'e yükseltme ve M3'e dönüş: aşağıda, "M3'ten M4'e".

Geri alma: bir önceki yayın klasörünü `Install-Yanki.ps1 -SourceDir <eski-yayın> -SkipMigrate`
ile geri kopyalayın (yapılandırma ve servis hesabı korunur; özel veri klasörüyle kurulmuş
düğümde `-DataDir D:\YankiData` ekleyin) ya da MSI ile kurulmuş düğümde yeni sürümü
kaldırıp eskisini kurun:

```powershell
Stop-Service Yanki
$p = Start-Process msiexec.exe -Wait -PassThru -ArgumentList '/x','Yanki.Server-<yeni-sürüm>.msi','/qn','/norestart','/l*v','rollback-x.log'
if ($p.ExitCode -ne 0) { throw "msiexec /x exited with $($p.ExitCode); see rollback-x.log" }
$p = Start-Process msiexec.exe -Wait -PassThru -ArgumentList '/i','Yanki.Server-<eski-sürüm>.msi','/qn','/norestart','/l*v','rollback-i.log'
if ($p.ExitCode -ne 0) { throw "msiexec /i exited with $($p.ExitCode); see rollback-i.log" }
Start-Service Yanki
```

`msiexec /x` hatırlanan değerleri silmediği için eski sürüm aynı hesap ve klasörle kurulur
(laboratuvar VM'inde elle denendi). Eski sürüm hatırlama özelliğinden önceki bir sürümse
`SERVICE_ACCOUNT=` ve `DATADIR=` değerlerini bu komutta verin.

Şema geriye uyumlu olduğu için veri geri alma gerekmez.

### M3'ten M4'e

M4 yapısı özellik düzeyi 4'ü duyurur (`docs/protocol.md` "Düzey 4 (T14)"). §4.4'ün kuralı M4 için de geçerlidir: v1'den önce
karışık sürümlü küme yoktur, bütün düğümler tek bakım penceresinde yükseltilir. Bu bölümün yukarıdaki yuvarlanan yükseltmesi
M3'ten M4'e **uygulanmaz**: düğümler birlikte durur, göç bir kez çalışır, düğümler yeni yapıyla birlikte başlar. Sıra:

1. **Hazırlık** (pencereden önce): dosya payı ve servis hesabının hakları (§13.1), `Yanki:Files` ayarları, tarayıcı
   kanıtının ne zaman alınacağı (§14.2). Pencerenin başında veritabanı yedeği, sonra pay yedeği (§13.4).
2. **Bütün düğümler durur** (her biri `Stop-Service Yanki` ile boşaltarak). Açık sekmeler `Reconnect` alır, pencere
   boyunca bağlanamaz ve çevrimdışı görünür; yazılanlar sekmenin işlem kuyruğunda bekler, bağlantı dönünce bir kez gider.
3. **Göç, bir kez, düğümler dururken**: yeni sürümün `yanki migrate`'i, şemayı değiştirme hakkı olan hesapla (kurulumu
   yapan yönetici ya da DBA; §4.1 "SQL izinleri"). `M4Files` dosya tablolarını ekler ve var olan tablolardan yalnız bir
   indeksi değiştirir: `IX_conversation_members_user_id`'yi `joined_at` eklenmiş INCLUDE listesiyle yeniden kurar
   (`docs/data-model.md`, "`M4Files` göçü"). Süresi üyelik satırı sayısıyla büyür ve bu sürede `conversation_members`
   kilitlidir. **Büyük tablo kuralı**: tablo 100.000 satırı aşıyorsa düğüm göçü açılışta (`MigrateOnStartup`) uygulamaz ve
   başlamaz; açık `yanki migrate` adımı şarttır. `attachments` tablosunda satır varsa göç hiçbir şey değiştirmeden durur
   (M3'te o tabloya yazan kod yoktur; yazanı önce bulun). Büyük bir veritabanındaki süre M4'ün ölçümüyle kaydedilecek.
4. **Düğümler yeni sürümle başlar**, hepsi aynı pencerede (komutlar düğüm başına yukarıdakilerle aynıdır). Düzeyi 4 olan
   düğüm mesh'te düzeyi 3 olan eşi reddeder (log: el sıkışma reddi, neden `feature_level`): eski sürümde unutulmuş bir düğüm
   kümeye katılmaz, onu da yükseltin.
5. **Doğrula**: her düğümde `/readyz` ve `yanki doctor` (`files-share`, `files-scanner` satırları dahil, §13.2, §14.4).

**Eski sekmeler.** Yükseltmeden önce açılmış bir sekme (M3 kodu) yeni düğüme bağlanır ve çalışmaya devam eder: kendi
düzeyi 3'tür, düğüm 4 duyurur. Dosya mesajını "desteklenmeyen mesaj" satırıyla görür; açıklamasız bir dosya mesajının
konuşma listesindeki satırı "Mesaj" der, sekmenin bildirimi boş metinle çıkar (kabul edilen geçiş durumu, `docs/m4-plan.md`
T10). Sekme henüz yüklemediği bir parçayı istediğinde yeniden yüklemeyi önerir (§4.4); yeniden yükleme M4 kodunu getirir ve
tarayıcıdaki yerel depoyu v3'e yükseltir: saklanan mesaj durumları bir kez yeniden çekilir, bekleyen gönderimler ve taslaklar
kalır. Masaüstü uygulaması arayüzü sunucudan yüklediği için (§16) aynı yoldan geçer.

**Pencere tek tutulmazsa** (desteklenmez, ama ne olduğu bilinsin): düzeyi 4 ve 3 olan düğümler mesh'te birbirine bağlanmaz.
Canlı olaylar karşı taraftaki bağlantılara gitmez; yeni mesajlar oraya düğümün erişilemeyen eş için yaptığı periyodik
yakalamayla, değişiklikler (düzenleme, tarama sonucu) istemcinin uzlaşmasıyla gecikerek ulaşır; SQL'deki hiçbir şey kaybolmaz.
WebSocket'i düzeyi 3 olan düğümde duran M4 sekmesi o bağlantıda düzey 3'tedir: dosyalı gönderimi gönderilmez, kuyrukta bekler,
yükleme yerelde reddedilir; sekme düzeyi 4 olan düğüme bağlanınca gönderim aynı `clientMsgId` ile bir kez gider (tekrar
denetimi ikinci bir mesaj yazdırmaz). Yük dengeleyicinin eski düğüme düşürdüğü bir yükleme ya da indirme isteği `404` alır
(o düğümde bu uçlar yoktur): dosyayı gönderen kullanıcı yüklemenin düştüğünü görür ve dosyayı yeniden ekler. Eski düğümden
okunan geçmiş sayfası dosya mesajını eksiz taşır ve istemci onu bir sonraki `rev`'e kadar öyle saklar.

**M4'ten M3'e dönüş.** Önceki yayına `Install-Yanki.ps1 -SourceDir <M3-yayını> -SkipMigrate` ya da MSI ile (yukarıdaki "Geri
alma") bütün düğümlerde aynı pencerede dönülür. Şema M4'te kalabilir: M3 kodu M4'ün tablolarını okumaz, bilmediği uygulanmış
göçü bekleyen saymaz (bu, M4'e yeniden yükseltmede dosyaları korumanın tek yoludur). Gönderilmiş dosya mesajları M3 sekmesinde
"desteklenmeyen mesaj"dır. **Yerel veri** (`docs/m4-plan.md` T12): M4'ü açmış her tarayıcının ve masaüstü uygulamasının yerel
deposu v3'tür ve M3 kodu kendisinden yeni depoyu açmayı reddeder; bu tarayıcılarda kullanıcı uygulamanın site verisini elle
siler (tarayıcının site ayarları; masaüstünde `%LOCALAPPDATA%\Yanki\Desktop\WebView2` profili, §16), sonra yeniden
eşitlenir. Bekleyen gönderimler bu silmeyle kaybolur: dönüşten önce kullanıcılardan bekleyen gönderim bırakmamaları istenir.
**Göçün geri yönü** (`M4Files`'ın `Down`'ı) M4'ün tablolarını ve satırlarını düşürür, `attachments`'ı M3 biçimiyle boş kurar
ve üye indeksini M3 listesiyle yeniden kurar (ileri yön gibi süresi üyelik satırı sayısıyla büyür, düğümler durmuşken).
Ürün geri yönü çalıştıran bir komut taşımaz: DBA, M4 kaynağından üretilmiş göç betiğini çalıştırır; yalnız M4'ten kalıcı
olarak vazgeçildiğinde gerekir, çünkü yüklenmiş her dosyanın kaydını siler. Ondan sonra paydaki klasörler elle silinir (§13.5).

### M4'ten M5'e

M5 yapısı özellik düzeyi 5'i duyurur (`docs/protocol.md` "Düzey 5 (T16)"; `m5-level5`). M3'ten M4'e geçişteki kural aynen
geçerlidir: düzeyi 5 olan düğüm mesh'te düzeyi 4 olan eşi reddeder (eşin kendisi kabul etse de bağlantı iki yanın kabulünü
ister), yani kademeli yükseltme yoktur; bütün düğümler tek bakım penceresinde birlikte durur ve yeni yapıyla birlikte başlar.

1. **Hazırlık** (pencereden önce): aramalar kullanılacaksa medya düğümleri ve `Yanki:Media` ayarları (bölüm 4'teki LiveKit
   kurulumu, §18, §20); push açılacaksa §19 ve aktarıcı (§21). İkisi de isteğe bağlıdır: medya düğümü yazılmamış kurulumda
   aramalar duyurulmaz ve arama işleri dinlenir, push kurulumda kapalıdır. Pencerenin başında veritabanı yedeği.
2. **Bütün düğümler durur** (M3'ten M4'e geçişteki 2. adım gibi).
3. **Göç, bir kez, düğümler dururken**: `yanki migrate`. `M5Calls` yalnız ekler (iki yeni tablo; o güne dek hiç yazılmamış iki
   arama tablosuna boş bırakılabilir sütunlar ve indeksler; `docs/data-model.md` "`M5Calls` göçü"): sıcak tablolara dokunmaz,
   büyük tablo kuralına girmez, süresi veri miktarından bağımsızdır.
4. **Düğümler yeni sürümle başlar**, hepsi aynı pencerede. Eski sürümde unutulmuş bir düğüm kümeye katılmaz (log: el sıkışma
   reddi, neden `feature_level`); onu da yükseltin. Bütün `api` düğümleri aynı medya düğümü listesini taşımalıdır.
5. **Doğrula**: her düğümde `/readyz` ve `yanki doctor` (medya ve push satırları, §19, §20).

**Eski sekmeler.** Yükseltmeden önce açılmış bir sekme (M4 kodu) yeni düğüme bağlanır ve çalışmaya devam eder: kendi düzeyi
4'tür, düğüm 5 duyurur. Arama ipucunu bilinmeyen çerçeve olarak yok sayar, çalmaz, arama ve toplantı sunmaz; arama kartını
"desteklenmeyen mesaj" satırıyla görür ve kendi kartı yüzünden okunmamış sayısı bir sonraki eşitlemeye dek ayrışabilir (kabul
edilen geçiş durumu, `docs/m5-plan.md` T10, P12). Sekme yeniden yüklenince M5 kodu gelir; yerel depo v3 kalır (göç yoktur).
Masaüstü uygulaması arayüzü sunucudan yüklediği için aynı yoldan geçer.

**Pencere tek tutulmazsa** (desteklenmez): düzeyi 5 ve 4 olan düğümler mesh'te birbirine bağlanmaz; canlı olaylar karşı
taraftaki bağlantılara gitmez, mesajlar periyodik yakalamayla ve istemcinin uzlaşmasıyla gecikerek ulaşır, SQL'deki hiçbir şey
kaybolmaz. Düzeyi 4 olan düğüme bağlanan M5 sekmesinin etkin düzeyi 4'tür: arama sunmaz, çalmaz, M5 uçlarını çağırmaz, abone
olmaz; eski düğüm arama ipucu yayımlamaz. Yük dengeleyicinin eski düğüme düşürdüğü bir arama, toplantı, cihaz ya da push isteği
`404` alır (o düğümde bu uçlar yoktur).

**M5'ten M4'e dönüş.** Önceki yayına bütün düğümlerde aynı pencerede dönülür (yukarıdaki "Geri alma"). Şema M5'te kalabilir:
M4 kodu M5'in tablolarını ve sütunlarını okumaz. Sürmekte olan aramalar dönüşle kesilir, ama SQL'de canlı kalır: M4'te
onları bitirecek arama işleri yoktur. Yeniden M5'e yükseltilince bir M5 düğümünün mutabakatı onları bulur, odası kaybolmuşsa
yeniden kurar (`docs/m5-plan.md` P29) ve ondan sonra 45 saniye bekler (P46, P48); geri gelmeyen koltukları ancak sonra "ayrıldı"
bulup aramayı bitirir. Yani yükseltmeden sonraki bir iki dakika konuşmada eski arama "sürüyor, katıl" diye görünür ve
kartı o anda, yeniden yükseltmenin tarihiyle yazılır. Medya düğümü artık yapılandırmada değilse mutabakat böyle bir aramaya hiç
dokunmaz (P45). Bunu istemeyen, dönüş penceresinden önce sürmekte olan aramaların bitmesini bekler. Arama kartları M4 sekmesinde
"desteklenmeyen mesaj"dır. Yerel depo v3 kaldığı için tarayıcıda silinecek bir şey yoktur; tarayıcıdaki push aboneliği
kullanılmaz kalır (M4 düğümü push göndermez). `M5Calls`'ın geri yönü yalnız M5'ten kalıcı olarak vazgeçildiğinde gerekir: M5'te
yazılmış arama, abonelik ve sır satırlarını siler. Dönüş henüz laboratuvarda denenmedi.

---

## 7. Yedekleme ve geri yükleme

Yedeklenmesi gereken **iki** şey vardır. Üçüncüsü yoktur.

| Ne | Nasıl | Sıklık |
|---|---|---|
| SQL Server `Yanki` veritabanı | SQL native backup (FULL + DIFF + LOG), sıkıştırılmış ve doğrulanmış | FULL haftalık, DIFF günlük, LOG 15 dk |
| Dosya payı (`Yanki:Files:ShareUnc`, M4) | Müşterinin standart dosya yedeklemesi veya DFS replikasyonu; **veritabanı yedeğinden sonra** (§13.4) | Günlük |

Yedeklenmesi **gerekmeyenler**: Lucene.NET arama indeksi (M3; türetilmiş veridir, SQL'den yeniden kurulur,
bölüm 4.5), loglar, `InstallDir` (MSI'den yeniden kurulur).

```sql
BACKUP DATABASE [Yanki] TO DISK = N'\\yedek\sql\Yanki_FULL.bak'
  WITH COMPRESSION, CHECKSUM, INIT, STATS = 5;
BACKUP LOG [Yanki] TO DISK = N'\\yedek\sql\Yanki_LOG.trn'
  WITH COMPRESSION, CHECKSUM, STATS = 5;
```

Geri yükleme sırası:

1. Bütün Yankı düğümlerinde servisi durdurun (`Stop-Service Yanki`).
2. Veritabanını geri yükleyin (`RESTORE DATABASE … WITH NORECOVERY`, log zinciri, sonra
   `WITH RECOVERY`).
3. Dosya payını, veritabanının geri yüklendiği andan **sonra** alınmış yedekten geri yükleyin. **Pay ile veritabanı
   arasındaki zaman farkı önemlidir**: pay veritabanından eskiyse bazı ek satırlarının dosyası bulunamaz. Pay
   yedeği veritabanı yedeğinden *sonra* alınır; nedeni ve fazla dosyaların ne olduğu §13.4'tedir.
4. `search` düğümlerinde, servisler başlamadan, indeks dizininin içini silin
   (`Yanki:Search:IndexDirectory`); servis açılışta indeksi geri yüklenen veritabanından yeniden kurar. Geri
   yükleme `message_changes`'i ve mesajları geri götürdüğü için eski indeks yeni veritabanıyla uyuşmaz.
5. İstemcilere veritabanının geri gittiği bildirilmelidir. `RESTORE` ile yapılan dönüşü `api` düğümleri açılışta kendileri fark
   eder (düğüm logunda ve Uygulama günlüğünde olay **3807**, Warning; küme başına bir kez). `yanki doctor`'ın `sql` satırı "After a
   restore run 'yanki lineage renew'" diyorsa (kullanılabilirlik grubundaki veritabanı; çatalı okuyamayan servis hesabı) ya da
   veritabanı `RESTORE` olmadan geri götürüldüyse (disk ya da sanal makine anlık görüntüsü, kopyalanıp geri konan `.mdf`/`.ldf`:
   bunu ne SQL Server ne `doctor` söyler) servisler başlamadan **bir** düğümde, yükseltilmiş istemde ve veritabanına yazabilen bir
   hesapla `yanki lineage renew` çalıştırın. Gereksiz yere çalıştırmanın bedeli herkesin listesinin bir kez yeniden yüklenmesidir.
6. Servisleri başlatın (`Start-Service Yanki`); her düğümde `yanki doctor`.

Geri yüklemeden sonra kullanıcıların konuşma listesi ve mesajları kendiliğinden bir kez yeniden yüklenir, yedekten sonra yazılmış
mesajlar ekranlardan kalkar; gönderilmemiş mesajlar korunur ve gönderilir. Bunun için düğümün de açık sayfanın da `lineage`'ı bilen
bir sürümde olması gerekir: daha eski bir sürüme dönüldüyse kullanıcılar oturumu kapatıp yeniden açar (yerel veriler silinir;
kapatmadan önce bekleyen mesajların gitmesini beklesinler).

Kurtarma hedefleri: RPO 15 dakika (log yedeği aralığı), RTO 1 saat (tek veritabanı +
pay geri yükleme).

---

## 8. Log konumları

| Ne | Nerede |
|---|---|
| Yankı düğümü (JSON, günlük döner, son 30 dosya tutulur — `Yanki:Logging:RetainedFileCount`) | `<DataDir>\logs\yanki<yyyyMMdd>.log`, ör. `yanki20261124.log` |
| Yankı uyarı ve hataları | Windows Olay Günlüğü → Application, kaynak `Yanki` (her iki kurulum yolu da kaynağı oluşturur); 503 alan ve kesilen isteklerin istek satırları hariç (aşağıda) |
| LiveKit (JSON, WinSW boyuta göre döndürür, 50 MB × 10) | `%ProgramData%\Yanki\logs\livekit\livekit-service.err.log` — LiveKit kendi logunu stderr'e yazar. Başlangıç hatası (yapılandırma, TURN sertifikası, port) tek düz satır olarak `livekit-service.out.log` içindedir, o dosya başka zaman boş kalır; `livekit-service.wrapper.log` WinSW'nin kendi logudur |
| LiveKit servisinin çökmeleri | Olay Günlüğü → System, kaynak `Service Control Manager`, olay 7031 ("terminated unexpectedly"); sarmalayıcının kendi hatası Application, kaynak `.NET Runtime` (`livekit-service.exe`) |
| MSI kurulumu | `msiexec /l*v <dosya>` ile verdiğiniz yol |
| Arama indeksi (log değil, veri) | `Yanki:Search:IndexDirectory` (varsayılan `%ProgramData%\Yanki\search`, bölüm 4.5) |

Düğüm logunda yoklamalar (`/healthz`, `/readyz`: varsayılan düzeyde satırları yazılmaz, §10) dışında her isteğin bir istek
satırı vardır (`HTTP GET … responded 200 in … ms`) ve düzeyi ne olduğunu söyler:
Information olağan bir yanıt, Warning düğümün bilerek verdiği bir 503 ("sonra deneyin") ya da bilerek kestiği bir yanıt
(`ResponseCut` özelliğiyle), Error 503 dışındaki her 5xx ve yakalanmamış bir kural dışı durumla biten istek (§13.3). 503 alan
ve kesilen isteklerin istek satırları yalnız düğüm logundadır, Uygulama günlüğüne gitmez: bir kesintiyi orada yanıtı veren
yerin kendi satırı anlatır (dosya uçlarında 4040, SQL'de 1091, ikisi de oran sınırlı; girişlerin ve oturum aramasının
oran sınırsız satırları, §13.3).

Bir isteği izlemek için JSON log satırlarındaki izleme kimliğini (`@tr`) kullanın. Düğümler
arası izleme bugün yoktur; mesh M2'de gelir.

Servis başlarken (host ve logger daha yokken) biten hatalar ayrıca
`<DataDir>\logs\yanki-startup.log` dosyasına ve Olay Günlüğü'ne (kaynak `Yanki`) yazılır.
Elle çalıştırılan komutlar (`doctor`, `config validate`, `migrate`) bu ikisine yazmaz; hatayı
yalnızca konsola basar.

---

## 9. `yanki doctor`

Her düğümde çalıştırılabilir; kurulumun son adımı olarak `Install-Yanki.ps1` zaten
çalıştırır.

```powershell
& 'C:\Program Files\Yanki\yanki.exe' doctor --data-dir C:\ProgramData\Yanki
```

Bugün var olan denetimler (tam liste):

| Denetim | Ne bakar |
|---|---|
| `config` | Bütün `Yanki` seçenek bölümleri bağlanıp doğrulanabiliyor mu; arıza tatbikatı (`Yanki:Operations:FaultDrillAfterSeconds`) ayarlıysa Error (§12.5) |
| `certificate` | Yapılandırılan TLS sertifikası bulunuyor mu, süresi geçmemiş mi, gerçek düğümde geliştirme sertifikası mı |
| `identity` | `doctor`'ın hangi hesapla çalıştırıldığını bildirir (bilgi amaçlı); servis hesabının kendisini sınamaz |
| `listen-ports` | (M4) Düğümün rollerinin dinlediği her TCP portu (istemci adresleri; mesh açıksa `api`/`search` düğümünde mesh portu) Windows'un şu anki port aralıklarına göre: Windows'un kendi ağ işleri için ayırdığı bir aralıktaysa Error (aralığı adıyla; düğüm orada dinleyemez, 10013), dinamik aralıktaysa Warning (ayrılan aralıklar her yeniden başlatmada oradan yeniden seçilir), yöneticinin kendi ayırmasındaysa OK. Aralıkları salt okunur `netsh int ipv4|ipv6 show excludedportrange` ve `show dynamicportrange` ile okur (yalnız sayılara bakar, sistemin dilindeki sözcüklere bakmaz; yönetici yetkisi gerekmez); okuyamazsa Warning ("not judged"), geçmez. Sistemde hiçbir şeyi değiştirmez (§4.3) |
| `log-directory` | Log klasörü var mı / oluşturulabiliyor mu, bu hesap yazabiliyor mu |
| `os` | İşletim sistemi ve sürümü; istemci Windows sürümü (Windows 10/11) Development dışında uyarıdır ("yalnızca laboratuvar") |
| `runtime` | .NET çalışma zamanı ve sunucu GC açık mı |
| `search-index` | (`search` rolünde) İndeks dizini tam yola çözülüyor mu, bu hesap yazabiliyor mu, geniş gruplar (Everyone, Authenticated Users, BUILTIN\Users …) okuyabiliyor mu (Error); hizmet veren kuşak ve boyutu |
| `search-feed` | (`search` rolünde) `Yanki:Search:FeedRecheckMarginMs` `Yanki:Cluster:MaxClockSkewMs`'ten büyük ve `FeedMarginMs`'ten küçük mü (değilse Warning: sıra dışı commit olan satır yaklaşık `FeedMarginMs` sonra aranabilir olur; 0 bilerek kapatmadır) |
| `search-retention` | (`search` ya da `worker` rolünde) `message_changes` saklama süresi ölçülen en uzun yeniden kurmadan uzun mu (değilse Error), bir günlük kesinti payı kalıyor mu (değilse Warning); hazır olmayan arama düğümleri (Warning; saklama süresinden uzun süredir yazılmamış satırlar artık olmayan süreçlerindir, yok sayılır ve ayrıca listelenir) |
| `files-share` | (M4; `api` ya da `worker` rolünde) Dosya payı (§13): `doctor`'ın çalıştığı kimlikle kök, yazma, diske boşaltma, yeniden adlandırma, geri okuma, silme ve gecikme (bir adım başarısızsa Error, 500 ms'den yavaşsa Warning); çalışan hizmetin kendi kimliğiyle kaydettiği son denetim (`file_share_checks`: başarısızsa Error, kayıt yoksa ya da 5 dakikadan eskiyse Warning). Pay yazılmamışsa Warning |
| `files-scanner` | (M4) Kötü amaçlı yazılım taraması (§14): tarama açık mı, AMSI sağlayıcısı kayıtlı mı, bu `worker` düğümünün geçerli bir kanıtı var mı ve hangi boyut için (yoksa Error: `yanki doctor --prove-scanner`; pay yazılmamış düğümde Warning, §14.4), hangi düğümler tarar ve yayınlar, son 24 saatte taranamayan (varsa Warning) ve taranmayan dosya sayısı. Kendisi tarama yapmaz |
| `push-relay` | (M5) Aktarıcı portu açık düğümde: kip, sertifika, kabul edilen iç düğümler, her izinli son ek için aktarıcıda ad çözümü ve 443'te TLS el sıkışması (hiçbir şey gönderilmez; §21.4) |
| `push-relay-link` | (M5) Push'u aktarıcı üzerinden gönderen `api` düğümünde: aktarıcıya karşılıklı TLS, sabitlenen kimlik ve aktarıcının hiçbir şey göndermeden reddettiği bir çağrı (§21.4) |
| `sql` | `doctor`'ın hangi hesapla bağlandığı (`checkedAs`: çalıştıran kişinin Windows kimliği ya da bağlantı dizesindeki SQL girişi; servis hesabı değildir, servisin girip giremediğini `/readyz` söyler), veritabanına erişim (ana bağlantı dizesiyle ve oturum denetimi havuzunun `Application Name`'iyle; ikincisi reddedilirse Error, `docs/configuration.md` "Oturum denetimi havuzu"), beklenen ayarlar (`READ_COMMITTED_SNAPSHOT` ve `AUTO_UPDATE_STATISTICS_ASYNC` açık; kapalıysa uyarı, `docs/data-model.md` "İstatistikler") ve bekleyen göçler (bekleyen göç uyarıdır: `yanki migrate`). Satırın sonu geri yüklemeyi düğümlerin kendilerinin mi fark ettiğini, yoksa `yanki lineage renew`'un mu gerektiğini söyler (`restoreDetection`: `automatic`, `manual`, `not recorded`, `restore pending`, `unreadable`; düğümlerin kaydettiğine bakar, `doctor`'ı çalıştıran hesabın hakkına değil; düzeyi değiştirmez, §7) |

Mesh eşleri ve `jobs` gecikmesi (M2) ve LiveKit (M5) denetimleri ilgili
özellikle gelir; SQL'e göre saat kayması denetimi M2 için açık bir iştir. Disk alanı ve saat
kaynağı bugün yalnızca kurulum öncesinde `Test-YankiPrerequisites.ps1` ile denetlenir. Çıkış kodu 0 sağlıklı, 0 dışı bir şey bozuk
demektir (yalnızca Error satırları çıkış kodunu değiştirir). Bir düğümü havuza almadan önce
`doctor` ve `/readyz` birlikte yeşil olmalıdır.

---

## 10. Sorun giderme

| Belirti | Muhtemel sebep | Bakılacak yer |
|---|---|---|
| Servis başlıyor, hemen duruyor | `appsettings.json` bozuk ya da zorunlu bir alan (ör. bağlantı dizesi) eksik/geçersiz | `<DataDir>\logs\yanki-startup.log`, Olay Günlüğü (kaynak `Yanki`), `yanki config validate --data-dir <DataDir>` (bozuk JSON'da dosya adı ve hata ile çıkış kodu 3), ardından `yanki doctor` |
| (M3) Sistem günlüğünde "The Yanki service terminated with the following error: The process terminated unexpectedly" (7023) ve hemen ardından kurtarma eylemini söyleyen 7031, servis birkaç saniye sonra yeniden çalışıyor | Düğüm bir arka plan hizmeti ya da mesh döngüsü çöktüğü için kendini durdurdu: süreç **4** ile bitti, SCM'ye **1067** (ERROR_PROCESS_ABORTED) bildirildi; satır sebebi söylemez (§12.5). İstenen bir durdurma (açılış sırasında gelen dahil) bu satırları üretmez | Düğüm logunda olay 3851 (JSON logda düzey `Fatal`, logging düzeyi adıyla Critical; düşen hizmetin adı) ve hemen önceki Error satırı; Uygulama günlüğünde (kaynak `Yanki`) aynı olay 3851 numarasıyla (M4'ten önceki sürümlerde başka bir numarayla, §12.5). Ad `FaultDrillService` ise arıza tatbikatı ayarlı kalmıştır: `Yanki:Operations:FaultDrillAfterSeconds`'ı kaldırın (`yanki doctor` `config` satırı da söyler) |
| (M4) Servis çalışıyor, `/readyz` 503, `sql` girdisi "SQL Server accepted this node's login but would not open the database for it (SQL error 4060)" ya da "refused this node's login (SQL error 18456)"; `Install-Yanki.ps1` 2 koduyla "Installed, NOT READY" dedi | Servis hesabının SQL Server'da girişi (18456) ya da veritabanında kullanıcısı (4060, 4064, 916) yok; 229/230 ise okuma hakkı yok. `doctor`'ın `sql` satırı OK olabilir: `doctor` sizin kimliğinizle bağlanır (`checkedAs`) | Düğüm logunda olay **1093** (Warning, SQL hata numarasıyla; sebep değişince bir kez) ve yanında, düğümün açılışından 60 sn sonra hâlâ hazır değilse, **3855** (Warning, düğüm hazır değil: düşen denetimler ve kısa sebepleri; ilk 60 sn içinde aynı satır 3859, Information; aşağıdaki satır). DBA §4.1 "SQL izinleri"ndeki komutları servis hesabı için çalıştırır, sonra `/readyz`'e bakılır: yeniden başlatma gerekmez, düğüm birkaç saniye içinde kendiliğinden hazır olur (laboratuvarda yetkiden 6,8 sn sonra, aynı süreç; `docs/m4-measurements.md` §11.2) ve **3857**'yi yazar (Uygulama günlüğüne de; 3855'i kapatır); betik de 2 koduyla biterken bunu söyler. `Restart-Service Yanki` zarar vermez: yeni sürecin ilk hazır yanıtı da 3857'dir ve önceki sürecin açık bıraktığı 3855'i kapatır. Yanıtta hesap, sunucu ya da veritabanı adı yazmaz (`/readyz` kimlik sormaz) |
| (M4) Düğüm hazır değil (`/readyz` 503) ya da bir süre hazır değildi; Uygulama günlüğünde (kaynak `Yanki`) olay **3855**, ardından belki **3857** | Bir hazır olma denetimi (`sql`, `sessions`, `drain`, yalnız `search` rolündeki düğümde `search`) `Unhealthy`. Yoklamanın yanıtı bir olay değildir: düğüm yük dengeleyici saniyede bir sorsa da her yoklamada satır yazmaz (M4'e dek her 503 yoklama iki Error satırı yazıyordu, `docs/m4-measurements.md` §11.6) | **3855** (Warning): hazır olması gereken bir düğüm hazır değil. Düşen denetimlerin kümesi değişince bir satır, denetimlerin adları ve kısa sebepleriyle (yanıtın gövdesindeki gibi; hesap, sunucu ya da veritabanı adı yok; denetim hata fırlattıysa yalnız hatanın türü; hatanın kendisi, iletisi ve yığın iziyle, aynı anda bir kez **3858** (Information, yalnız JSON logda) satırındadır). **3856** (Warning): hâlâ hazır değil, en çok on dakikada bir (yalnız bir 3855'ten sonra). **3857** (Information, Uygulama günlüğüne de gider, §12.5): hazır; sürecin ilk hazır yanıtında (her açılışta bir kez, bekletilmeden: bir süreç kendinden önceki sürecin ne yazdığını bilemez) ve ondan sonra yalnız bir 3855 yazılmış bir dönemin sonunda yazılır. Beklenen iki hazır olmama Warning değildir, **3859** (Information, yalnız JSON logda) yazılır: açılışta, düğüm bir kez hazır olana dek, düğümün açılışından (ilk yoklamadan değil) 60 sn boyunca (ör. ilk oturum yoklamasından önce `sessions`); ve istenen bir durdurmada yalnız `drain`. Düğüm 60 sn dolunca hâlâ hazır değilse ondan sonraki ilk yoklamada 3855'i yazar, sonra hatırlatmaları; `drain`'in yanında başka bir denetim de düşerse satır 3855'tir. Bir kez hazır olmuş düğüm başka bir sebeple hazırlığını kaybederse 3855 hemen yazılır (aşağıdaki bir dakikalık bekletmeyle). Sürecin ilk hazır yanıtından sonra 3855 yazılmamış bir dönemin sonu **3860**'tır (Information, yalnız JSON logda): ör. durdurmaya varmadan biten bir boşaltma. Olağan bir açılış böylece Information düzeyinde 3857'yi (pay ayarlıysa ve düğüm `api` ya da `worker` rolündeyse bir de 4001'i, §13.2) yazar, Warning yazmaz. Düğüm hazırlığını yalnız sorulduğunda değerlendirir: satırları yoklamalar yazar. Bir dakika içindeki değişiklikler bekletilir ve sayılır: gidip gelen bir denetim dakikada en çok bir satır yazar, satır son satırdan beri kaç değişiklik görüldüğünü söyler. Bekletilen dakikada beklenmeyen bir hazır olmama kümesi görüldüyse ve açık bir 3855 yoksa, dakikayı bitiren yoklama düğümü hazır bulsa da o dakika için bir 3855 yazılır (o dakikada düşen denetimler ve değişiklik sayısıyla), hemen ardından onu kapatan 3857: dakikayı bitiren yoklama düğümü hazır bulmazsa o dakika yalnız 3855 yazılır ve onu düğümün bir sonraki 3857'si kapatır: bir saat gidip gelen düğüm dakikada en çok bir Warning ve bir kapanış satırı yazar. Yalnız beklenen kümelerin (ör. `drain`) bekletildiği dakika JSON logda kalır. SQL'in sebebi ayrıca 1093'tedir (sebep değişince bir kez); `sessions` için 2103/2104. `/healthz` ve `/readyz`'in istek satırları ne yanıtlarsa yanıtlasınlar Warning ve üstünde yazılmaz; çerçevenin denetim başına satırı da. Bir izleme kuralı şuna dayanabilir: Uygulama günlüğünde bir 3855 her zaman hazır olması gereken bir düğümün hazır olmadığını söyler (olağan bir açılış ya da durdurma onu yazmaz), aynı düğümün ondan sonraki 3857'si onu kapatır (yeniden başlatmadan sonra da: yeni sürecin ilk hazır yanıtı); açık bir 3855 varken durdurulan düğümde uyarı bir sonraki açılışın 3857'sine dek açık kalır |
| (M4) Sunucunun yeniden başlatılmasından (ör. bir yama gecesinden) sonra servis açılmıyor ya da her 30 saniyede bir yeniden başlıyor; düğüm logunda ve Uygulama günlüğünde (kaynak `Yanki`) olay **3854**: "Yanki cannot listen on … and does not start: Windows refused the port (socket error 10013, access denied). Windows has reserved TCP port … it lies in the excluded range …" | Dinleme portu Windows'un dinamik aralığında ve Windows açılışta onu içeren bir bloğu kendi ağ işleri (Hyper-V, kapsayıcılar) için ayırdı; bloklar her yeniden başlatmada yeniden seçilebilir (§4.3). Satır "is not in a range Windows reserves at this moment" diyorsa portu başka bir program özel kullanımla tutuyor olabilir. 10048 ("another program already listens") ise başka bir program o portta dinliyordur | Satır adresi ve ayarı (`Yanki:Server:Urls` girdisi, `--urls` girdisi ya da `Yanki:Cluster:MeshPort`) yazar. `netsh int ipv4 show excludedportrange protocol=tcp` (ve `ipv6`) ayrılan aralıkları, `Get-NetTCPConnection -LocalPort <port>` portu tutan süreci gösterir. Kalıcı çare: dinamik aralığın dışında bir port (`yanki doctor`, `listen-ports`), ya da bir yöneticinin portu Yankı için ayırması (§4.3). Süreç 1 ile biter; kurtarma eylemleri servisi 5, 10, 30 sn sonra ve ardından her 30 sn'de bir yeniden dener (§12.5), Windows aralığı bıraktığında servis kendiliğinden açılır |
| `yanki config validate` ya da servis açılışı "…: the value is not valid; expected …" (çıkış kodu 3) | Bir değer ayarının türüne çevrilemiyor (bool, sayı, süre, enum) | Satırdaki anahtar ve beklenen biçim; değerin kendisi güvenlik için yazılmaz |
| Servis başlamıyor, Olay Günlüğü "logon failure" | gMSA host'a kurulmamış ya da "Log on as a service" yok; parolalı hesapta MSI yükseltmesi `SERVICE_PASSWORD=` verilmeden yapılmış | `Test-ADServiceAccount -Identity yanki`, GPO kullanıcı hakları; bölüm 4.1 "MSI … hatırlar" |
| MSI yükseltmesi 1603 ile duruyor, logda `Error 1327. Invalid Drive` | Hatırlanan veri klasörünün sürücüsü artık yok | Komuta `DATADIR=<klasör>` ekleyin (bölüm 4.1) |
| Servis başlamıyor (çıkış kodu 3); Uygulama günlüğünde (kaynak `Yanki`) ve `yanki-startup.log`'da "The private key of … is not accessible to …" | gMSA sertifikanın özel anahtarını okuyamıyor | Bölüm 3, 2. adım: izin anahtar dosyasına gitmiş mi; sonra `Start-Service Yanki` |
| İstemci 401, tarayıcıda kimlik istemi | SPN eksik veya iki hesapta kayıtlı | `setspn -Q HTTP/yanki.corp` |
| (M4) Yeni açılan `api` düğümü `/readyz` 503, yalnız `sessions` girdisi `Unhealthy` ("The session end poll has not succeeded yet …") | Düğümün oturum sonu yoklaması açılıştan beri hiç başarılı olmadı: oturum tablosunu okuyamıyor (SQL yavaş ya da kilit arkasında; `sql` denetimi yeşil olabilir, o ayrı bir bağlantı havuzunu dener). Bu sürede düğüm oturumu SQL'den okunacak her isteği 503 ile geri çevirir; hazır olmaması yük dengeleyicinin oraya kimseyi göndermemesi içindir | Düğüm logunda olay **2103** (Warning, yoklama başarısız; başarısızlık serisinin başında bir kez, istisnasıyla) ve **2104** (toparlandı); `yanki doctor` (`sql`). Bir kez geçtikten sonra `sessions` düğüm kapanana dek düşmez |
| Yük dengeleyici bütün düğümleri "down" görüyor | Prob `/healthz` yerine `/readyz` olmalı ya da düğüm boşaltmada | `Invoke-WebRequest .../readyz` |
| Mesajlar geliyor ama gecikmeli, farklı düğümlerde | Mesh kurulmamış ya da peer'ler birbirinin sertifikasını reddediyor | `yanki doctor` (`mesh`, `mesh-peers`, `clock`); düğüm logunda "Mesh TLS: refused" Warning'i ve parmak izi; `Test-NetConnection <eş> -Port 9443` |
| İstemciler ara sıra 503 (`/sync`, geçmiş) ya da WebSocket `UNAVAILABLE` alıyor | Veritabanına o an ulaşılamadı: havuzdan bağlantı alınamadı (`connection`) ya da ifade başarısız oldu (`statement`) | Düğüm logunda olay 1091 (Warning): yer (`GET /api/v1/sync`, `ws SendMessage`, `ws replay page` …), aşama, tür (`pool_timeout`, `sql_error`), SQL hata numarası ve sınıfı, süre; saniyede en çok bir satır, sonraki satır arada yazılmayanların sayısını verir. Bağlantı aşamasında 1 ms'nin altında süren hata SQL'e gitmemiştir (havuzun önceki hatası). Belirteç, bağlantı dizesi ve sağlayıcının ileti metni yazılmaz |
| Gönderimler ara sıra yüzlerce milisaniye geç onaylanıyor, aynı anda birçok konuşmada | SQL bir an yavaşladı (log, denetim noktası, istatistik güncellemesi, sayfa mandalı) ya da çok üyeli bir konuşmanın satır kilidinin arkasında sıra oluştu | Düğüm logunda olay 1092 (Warning, saniyede en çok bir satır): yavaş gönderimin başlangıcı, bağlantı ve parti süresi, partinin SQL oturumunda beklediği türler (`LCK_M_X` konuşma satırı kilidi, `PAGELATCH_*` sayfa mandalı, `WRITELOG` log yazımı) ve aradaki yavaş gönderimlerin sayısı; ölçü aleti dökümünde `yanki.data.connection_wait` ve `yanki.data.statement_duration` (`docs/realtime.md`) |
| (M3) Aramada yeni mesajlar çıkmıyor ya da arama 503 dönüyor | Hiçbir `search` düğümü hazır değil: kapalı, ilk indeksini kuruyor, SQL'e ulaşamıyor ya da saklama süresinin gerisinde kalıp yeniden kuruyor | `yanki search status` (hazır mı, imleçler, gecikme, son yeniden kurma); `search` düğümünde `doctor` (`search-index`, `search-retention`); düğüm logunda olaylar 3600–3615 (3602 saklama süresi, 3606 başarısız yeniden kurma, 3608 SQL'e ulaşılamadı) |
| (M3) Silinen bir mesaj aramada hâlâ çıkıyor | Düğüm SQL'e ulaşamıyor (30 sn sonra hazır olmaktan çıkar) ya da beslemesi geride | `yanki search status` (değişiklik imleci ilerliyor mu, gecikme); düğüm logunda 3608 |
| Toplantıda bağlanıyor ama ses/görüntü yok | TURN aktarım aralığı (30000–40000/UDP) kapalı; ya da `node_ip` yanlış | `Get-NetFirewallRule -Group LiveKit`; `livekit.yaml` içinde `rtc.node_ip` |
| Yalnız TURN'den geçebilen istemcilerin (UDP'si ve 7881'i kapalı) her katılımı ~3 sn sürüyor, ötekiler hızlı | `turn.domain` `.local` ile bitiyor: Chromium o adı önce mDNS'le çözmeye çalışır ve 3 sn bekler (bölüm 3, TURN/TLS sertifikası) | `livekit.yaml`'da `turn.domain` (masaüstü uygulaması için de yeterli denetim budur); tarayıcıda ayrıca: Edge'in bütün pencereleri kapalıyken ya da ayrı bir `--user-data-dir` ile `--enable-logging --v=0` verilerek başlatılırsa (Edge zaten açıksa anahtar yok sayılır) o profil klasöründeki `chrome_debug.log`'da `Failed to resolve address for <ad>.` |
| Yalnız TURN'den geçebilen istemciler (UDP'si ve 7881'i kapalı) katılamıyor, ötekiler katılıyor | `turn.allow_restricted_peer_cidrs` `node_ip`'i listelemiyor (TURN özel adrese aktarmayı reddeder); ya da TURN/TLS sertifikasına istemci güvenmiyor, süresi dolmuş ya da adı `turn.domain` değil; ya da 443 başka bir programda | `livekit.yaml`'ın `turn` bölümü; istemciden `Test-NetConnection <turn.domain> -Port 443` ve tarayıcıda sertifikanın zinciri; düğümde `Get-NetTCPConnection -LocalPort 443 -State Listen` |
| LiveKit servisi başlamıyor ve aynı sunucuda IIS ya da `yanki.exe` var (sebep `livekit-service.out.log`'un son satırında) | Aynı sunucuda IIS ya da `yanki.exe` 443'ü tutuyor | Medya için ikinci adres: `turn.bind_addresses` ve `rtc.node_ip` (bölüm 4.2) |
| Toplantıya hiç katılınamıyor | 7880 proxy'si veya LiveKit servisi kapalı | `Get-Service LiveKit`, `%ProgramData%\Yanki\logs\livekit\livekit-service.err.log` |
| LiveKit servisi birkaç saniyede bir yeniden başlıyor (System günlüğünde 7031) | Servis hesabı log dosyalarına yazamıyor (Application günlüğünde `.NET Runtime`, `UnauthorizedAccessException` … `livekit-service.err.log`); ya da LiveKit 1.13.10+ yapılandırmayı/TURN sertifikasını reddediyor | `Install-LiveKitService.ps1`'i aynı `-ServiceAccount` ile yeniden çalıştırın (izinleri yeniden verir); sebep `livekit-service.out.log`'un son satırında |
| `Stop-Service LiveKit`'ten ~5 sn sonra servis yeniden Running (System günlüğünde 7031/7034) | WinSW 2.12.0 LiveKit çıktıktan hemen sonra nadiren "The handle is invalid" ile çöker (`livekit-service.wrapper.log`); SCM bunu hata sayıp yeniden başlatır | Servisi yeniden durdurun. Kurulum betiğinin kendi durdurmaları bu durumu kendileri ele alır |
| LiveKit servisi başlıyor ve hemen duruyor, 7031 yok (LiveKit 1.13.9 ve öncesi) | LiveKit yapılandırmayı, TURN sertifikasını ya da portu reddetti ve 0 koduyla çıktı | `livekit-service.out.log`'un son satırı (JSON logda değil); düzeltip betiği yeniden çalıştırın |
| LiveKit servisi durmuş ama 7880 hâlâ yanıt veriyor | Çöken sarmalayıcıdan kalan sahipsiz `livekit-server.exe` | `Install-LiveKitService.ps1` (yeniden kurulum) ya da `-Remove` onu durdurur |
| Yük testinde her katılımcı `could not connect … not found` | Oda yok: `room.auto_create: false` | `Invoke-LiveKitLoadTest.ps1` odayı kendisi oluşturur; `lk load-test`'i elle çalıştırıyorsanız önce `lk room create <oda>` |
| (M4) Dosya yüklenmiyor | Pay erişimi ya da AMSI karantinası | Pay denetimi (M4 ile `doctor`'a gelir); `jobs` tablosunda tarama işleri |
| (M4) Dosya ya da önizleme inmiyor; sohbet çalışıyor | `503`: düğüm payı okuyamıyor (kapalı, ayarlanmamış ya da bu düğümün denetimi başarısız); `409 file_unavailable`: dosyanın durumu izin vermiyor (taranıyor, zararlı, taranamadı, ya da taranmadı ve politika taranmamış indirmeye kapalı, K5) ya da paydaki dosya nesnesi satırıyla uyuşmuyor (yok ya da boyu farklı); önizlemede nesne uyuşmazlığı `404` döner | `doctor` (`files-share`); düğüm logunda olay 4040 (pay okunamadı ya da nesne o an açılamadı, `503`) ve 4041 (nesne satırıyla uyuşmuyor; dosyada `409`, önizlemede `404`; ekin kimliğini yazar, adını yazmaz), saniyede en çok birer satır. 4041 çoğunlukla payın veritabanından eski bir yedekten geri yüklendiğini gösterir (§13.4). Üye olmayana, görünürlük sınırının altındakine ve silinmiş mesajın dosyasına yanıt her zaman `404`'tür; log yazılmaz |
| Yeniden başlatmadan sonra herkes aynı anda bağlanıyor | `Reconnect{delayMs}` gönderilmeden servis durdurulmuş | Boşaltmayı bölüm 6'daki sıraya göre yapın |
| (M3) Bir yeniden bağlanma dalgasında (bir düğüm düştü, ağ kesildi) gönderimler yavaşlıyor ya da istemciler geç yetişiyor | Yetişme işi SQL'in ya da düğümün işlemcisini dolduruyor; ya da yakalama kabulünün sınırı bu SQL Server ve düğüm sayısı için yanlış | Ölçü aleti dökümünde `yanki.realtime.inbound.catch_up_wait` (`kind`: `resume`, `sync`, `changes`), `catch_up_in_flight`, `catch_up_queued`, `catch_up_rejected`; dakikalık metriklerde `catch_up.wait_ms`, `catch_up.queued`, `ws.replay_ms`, `http.request_ms{route=/api/v1/sync}`, `delivery.resyncs`. Boyut ve yorum: aşağıda "Yakalama kabulü" |

**Yakalama kabulü** (`Yanki:Realtime:CatchUpMaxConcurrentReads`, `CatchUpMaxQueuedReads`; `docs/realtime.md` "Yakalama
kabulü", `docs/configuration.md`). Düğüm yeniden bağlanan istemcilerin resume okumalarını, `/sync`'ini ve `/changes`'ini
aynı anda en çok sınır kadar çalıştırır; gerisi sırayla bekler (başlamış oynatmaların sonraki okumaları önce), gönderimler
hiç beklemez. Sınırı SQL Server'a ve düğüm sayısına göre, bir düğüm eksikken doğru olacak biçimde verin: düğüm başına
`2 × SQL zamanlayıcıları / (api düğümü sayısı − 1)`, tek düğümde `2 × SQL zamanlayıcıları` (SQL'de
`SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = 'VISIBLE ONLINE'`). Varsayılan 16 = 8 zamanlayıcı, tek düğüm ya da
çift. Bedeli: bütün düğümlere aynı anda vuran bir dalgada SQL'e sınırın N/(N−1) katı gider (çiftte iki katı), dalganın
saniyeleri boyunca (`docs/configuration.md`, "Bir düğüm düştüğünde"). Ölçü aletleri nasıl okunur:

- `catch_up_wait` p99'u yüzlerce milisaniyede ve `catch_up_queued` binlerdeyse sınır dalgayı yayıyor: bu, korumanın işidir.
  İstemcilerin `ResyncRequired`'ı (`delivery.resyncs`, `replay_buffer` nedeni) artıyorsa sınır SQL'in kaldırabileceğinden
  küçüktür; SQL'in işlemcisi dalgada boştaysa yükseltin.
- `catch_up_in_flight` sınıra dayanmadığı hâlde gönderimler dalgada yavaşsa darboğaz SQL değil düğümün kendisidir (bağlantı
  kabulü, `Hello`, çerçeveler): düğüm sayısı ya da işlemcisi artırılır, sınır değil.
- `catch_up_rejected` sıfırdan büyükse HTTP bekleyenler `CatchUpMaxQueuedReads`'e vardı ya da bir kullanıcının düğümde 16 HTTP yetişme
  okuması zaten bekliyor ya da çalışıyordu ve istek `429` aldı (istemciler `retryAfterMs` sonra yeniden dener). İlki ancak düğümün
  kaldırabileceğinden çok daha büyük bir dalgada olur; dalga yokken artan bir sayı döngüye girmiş bir istemciye işarettir.

Ölçüm (`m3-wave`, 2026-12-02; tanıdır, ölçüt kaydı değildir). Paylaşılan geliştirme makinesi (16 fiziksel çekirdek / 32
mantıksal işlemci), yük aracının `m3pair` kümesi: 15.050 kullanıcı, 50M mesaj, SQL Server 2025 Express LocalDB (8 zamanlayıcı);
üreteç işlemci 0-7, SQL 8-15 (iş nesnesiyle), tek `api` düğümü 16-23 (8 işlemci; madde 3'ün ölçümünde 16'ydı). Madde 3'ün yükü
(15.000 bağlantı, 1k kanala 200 msg/s, 500 msg/s sohbet), kararlı durumun 12. dakikasında bağlantıların üçte biri (5.000)
düşürülür; her biri `[0, 2 sn]` sonra resume kümesiyle döner ve `[0, 8 sn]` içinde `/sync` yapar. Sayılar dalga dakikasında
gönderim→ack p99'udur (fan-out diğerleri / yeniden bağlananlar, sohbet diğerleri / yeniden bağlananlar), aynı makine durumunda
aynı gün alınmış önce (sınırsız `/sync`, resume okumalarında 32) ve sonra (16) koşularıdır:

| Koşu | Fan-out p99 | Sohbet p99 | `ReplayComplete` p50 / p99 / en geç | Kabul beklemesi (resume) p50 / p99 | SQL'de aynı anda yetişme ifadesi (tepe) / çalıştırılmayı bekleyen görev (tepe) | `ResyncRequired` |
|---|---|---|---|---|---|---|
| önce (1. koşu), 20 dk | 35,4 / 33,7 ms | 41,3 / 25,8 ms | 1,13 / 2,10 / 2,44 sn | — | 25 / 14,8 | 0 |
| önce (2. koşu), 20 dk | 49,0 / 49,7 ms | 53,2 / 38,1 ms | 1,11 / 2,16 / 2,41 sn | — | 21 / 12,5 | 0 |
| sonra (16), 20 dk | 32,8 / 25,2 ms | 34,6 / 23,7 ms | 1,32 / 2,59 / 2,96 sn | 215 / 375 ms | 14 / 8,4 | 1 |
| önce, 6 dk, düşen üçte iki (10.000) | 112,9 / 106,6 ms | 103,6 / 87,4 ms | 1,49 / 3,73 / 4,58 sn | — | 40 / 13,4 | 38 |
| sonra (16), aynı | 80,9 / 48,1 ms | 75,1 / 47,5 ms | 1,74 / 4,27 / 5,26 sn | 279 / 673 ms | 16 / 4,2 | 99 |

Üçte birlik dalgada aynı yapının iki "önce" koşusu birbirinden, sonra koşusunun öncekinden ayrıldığı kadar ayrılır (fan-out
diğerleri 35,4 ve 49,0 ms); "sonra" satırı da ilk sonra koşusu SQL'in günlük yazmasındaki bir duraklama (`WRITELOG`) yüzünden
atıldıktan sonra alınmış ikincisidir. Bu dalgada sınırın etkisi koşudan koşuya oynamanın içindedir ve bu sayılarla
gösterilmiş değildir; sınırın gerçekten bağladığını üçte ikilik dalga gösterir (SQL'de aynı anda yetişme ifadesi 40'tan 16'ya,
gönderimlerin `LCK_M_U` payı %44'ten sıfıra). Madde 3'ün düzeninde (düğüm 16 işlemci) yeniden ölçümü lider yapar.

Kalan kuyruk dalganın ilk üç saniyesindedir ve iki grupta (yeniden bağlananlar ve öbürleri; bir konuşmayı düşen bir istemciyle
paylaşan sohbet ve paylaşmayan) aynıdır: o saniyelerde düğümün 8 işlemcisi %87–96 doludur (bağlantı kabulü, `Hello`, oturum
araması, `Welcome`), SQL ise sınırın altında kalır. Bu, düzenin payıdır; madde 3'ün düzeninde düğüm 16 işlemcidir. Sınır
4 ve 8'e çekilince gönderimler belirgin iyileşmedi, istemcilerin bedeli büyüdü (8'de `ReplayComplete` p99 3,8 sn ve 178
`ResyncRequired`, 4'te 5,5 sn ve 451): varsayılan 16 bu yüzdendir. Büyük dalgada sınırsız düğümde gönderimlerin SQL'deki
örneklerinin %44'ü bir satır kilidinin arkasındaydı (`LCK_M_U`, işlemci baskısı altında yavaşlayan bir yazmanın arkasındaki
sıra); sınırla bu görülmedi.

Kaldırma:

```powershell
.\deploy\windows\Uninstall-Yanki.ps1 -WhatIf
.\deploy\windows\Uninstall-Yanki.ps1              # veri korunur
.\deploy\windows\Uninstall-Yanki.ps1 -RemoveData  # yapılandırma, log ve indeks de silinir
```

MSI ile kurulmuş düğümde servisi önce durdurun (MSI'nin kendi durdurması boşaltmayı
beklemek için tasarlanmadı, bölüm 4.1 "Bilinen açıklar"). `msiexec /x` veri klasörünü ve
`HKLM\SOFTWARE\Yanki` anahtarını bırakır; güvenlik duvarı kurallarını da MSI değil
`Set-YankiFirewall.ps1` yönetir. Düğümü tamamen temizlerken üçünü de elle kaldırın:

```powershell
Stop-Service Yanki
$p = Start-Process msiexec.exe -Wait -PassThru -ArgumentList '/x','Yanki.Server-<sürüm>.msi','/qn','/norestart','/l*v','uninstall.log'
if ($p.ExitCode -ne 0) { throw "msiexec /x exited with $($p.ExitCode); see uninstall.log" }
# Tamamen temizlemek için (yapılandırma ve loglar da gider):
#   .\deploy\windows\Set-YankiFirewall.ps1 -Remove
#   Remove-Item -Recurse -Force 'D:\YankiData'; Remove-Item HKLM:\SOFTWARE\Yanki
```

Hiçbir durumda SQL veritabanı ve dosya payı silinmez; onlar elle kaldırılır.

---

## 11. Kimlik kurulumu (M1)

Bir düğümde kimliğin çalışması için gerekenler, kurulum sırasıyla. Modülün ayrıntısı `docs/identity.md` ve
`docs/identity-*.md`'dedir; burada yalnız işletim adımları ve laboratuvarda ölçülenler durur. "Laboratuvarda ölçüldü"
dediğimiz her değer, aksi yazmadıkça, 2026-11-26'daki son tam koşudandır (boş veritabanı, ilk kaynak 11.3'teki komutla).

### 11.1 Servis kimliği ve SPN

- Üretim: servis gMSA ile çalışır ve `HTTP/<ad>` SPN'i yalnız gMSA'dadır (bölüm 2). İstemciler düğüme **o adla**
  bağlanır; yük dengeleyicinin adı SPN'in adıdır.
- Laboratuvar: LocalSystem veya NetworkService ile çalışan düğümde bilet bilgisayar hesabına kesilir; etki alanının
  `HOST/<fqdn>` SPN'i `HTTP/<fqdn>`'i de karşılar, ek SPN gerekmez (laboratuvarda ölçüldü: bilgisayar hesabının
  mevcut SPN'leriyle Kerberos girişi 200, olay 2411 `Kerberos` 21/21, oturumun `authMethod`'u `kerberos`).
- **NTLM'e düşen istekler (K5, varsayılan ret, 403 + olay 2412):** IP adresiyle veya `localhost` ile gelen istek
  (SPN yok; son koşuda 403 ve bu isteğin yazdığı audit satırı `ntlm_not_allowed`) ve **düğümün kendi üzerinden, oturumun
  varsayılan kimliğiyle** yapılan istek. Windows yerel makineye giden varsayılan kimlik bilgisini Kerberos yerine NTLM
  döngüsüyle doğrular; aynı gün önceki bir tanı koşusunda düğümün kendisinden `-UseDefaultCredentials` ile yapılan giriş
  NTLM'e düştü, aynı hesabın açık kimlik bilgisiyle (`-Credential`) yapılan girişi Kerberos oldu. Kerberos'u varsayılan kimlikle sınamak için istek **başka bir etki alanı üyesinden** gelmelidir.
- NTLM'e açıkça izin: `Yanki:Identity:Negotiate:AllowNtlm=true` (laboratuvarda sınandı: IP ile giriş 200,
  `authMethod` `ntlm`). Yalnız geri dönüş için; NTLM bir parola denemesidir (`docs/identity-signin.md`).

### 11.2 HTTPS

LDAP formu düz HTTP'yi reddeder (`403 https_required`); tek istisna `Yanki:Server:AllowInsecureHttp=true` olan
laboratuvar düğümüdür. Sertifika bölüm 3'teki gibi `LocalMachine\My`'den okunur; SAN'lar istemcilerin kullandığı her adı
(ve IP ile bağlanılacaksa adresi) taşır. Laboratuvar kabulü kendinden imzalı bir sertifikayla yapıldı; sürücü onu
parmak iziyle sabitler, probe `--ca-file` ile güvenir; hiçbir makinenin güven deposuna sertifika eklenmez. Dikkat:
`New-SelfSignedCertificate -CertStoreLocation Cert:\LocalMachine\My` aynı sertifikanın bir kopyasını
`LocalMachine\CA`'ya (ara sertifika yetkilileri) da koyar (laboratuvarda 2026-12-08'de görüldü); sertifikayı ürettikten
hemen sonra o kopyayı silin, işiniz bitince `My`'deki asıl sertifikayı da.

### 11.3 Active Directory kimlik kaynağı

Kaynak `identity_sources` satırıdır; yapılandırması `docs/identity-directory.md` "Kaynak yapılandırması"ndadır.

**İlk kaynak (yeni kurulum, henüz org_admin yok):** düğümde yükseltilmiş yerel yönetici olarak, admin API'sinin
`POST /api/v1/admin/identity-sources` gövdesiyle aynı JSON belgesi:

```powershell
@'
{ "kind": "active-directory", "name": "corp", "homeDomain": "corp.example", "enabled": true,
  "config": { "domain": "corp.example", "servers": ["dc1.corp.example"], "transport": "ldaps",
              "baseDn": "DC=corp,DC=example", "upnSuffixes": ["corp.example"],
              "adminGroupDn": "CN=Yanki Admins,OU=Groups,DC=corp,DC=example" } }
'@ | Set-Content -Encoding UTF8 .\corp-source.json
& "$env:ProgramFiles\Yanki\yanki.exe" identity-source add --file .\corp-source.json --data-dir "$env:ProgramData\Yanki"
# veya standart girdiden (UTF-8 okunur; Windows PowerShell 5.1 önce: $OutputEncoding = [Text.UTF8Encoding]::new($false)):
# Get-Content .\corp-source.json -Raw -Encoding UTF8 | yanki identity-source add --file - --data-dir ...
```

- Standart girdi, konsol kod sayfası ne olursa olsun **UTF-8** okunur (BOM varsa ona göre). Windows PowerShell 5.1 yerel
  bir programa varsayılan olarak ASCII gönderir (`$OutputEncoding`): `ı`, `ö` gibi harfler `?` olur ve geçerli bir DN
  olarak saklanır. Bu kabukta borudan önce `$OutputEncoding = [Text.UTF8Encoding]::new($false)` yapın ya da Türkçe karakterli
  belgeyi (OU, grup adı) `--file <yol>` ile verin; dosya UTF-8 okunur, BOM'la da olur.

- Belge admin API'siyle aynı doğrulamadan, aynı sır korumasından ve aynı ad kuralından geçer; audit satırı
  `identity_source.create`, `via = "cli"` ve işletmecinin SID'iyle. Çıkış 0 eklendi, 1 reddedildi; hata iletisi belgeyi
  yazdırmaz (`docs/admin-api.md`). SQL'e elle bir şey yazılmaz.
- **Ne kadar beklenir (laboratuvarda ölçüldü):** servis çalışırken komut 386 ms'de döndü; LDAP formuyla giriş komuttan
  **1,3 sn** sonra 200 oldu (giriş kullanıcıyı dizinden kendisi okur ve oluşturur), admin grubunun üyesi o oturumla
  `org_admin`'di ve admin API'si 200 döndü. Düğümün kendi sync'i (API çağrısı olmadan) komuttan **51 sn** sonra koştu:
  zamanlayıcı her `Yanki:Identity:Directory:SchedulerInterval`'de (varsayılan 1 dk) etkin kaynakları okur ve raporu
  olmayan kaynağı hemen sıraya alır. **Servisi yeniden başlatmak gerekmez**; en kötü bekleme sync için bir zamanlayıcı
  aralığı (servis yeni başladıysa artı `StartDelay`, 30 sn) artı sync'in süresidir. Negotiate girişi bu koşuda yalnız
  sync'ten sonra denendi.
- Komut düğümün yapılandırmasıyla SQL'e bağlanır (çalıştıranın Windows kimliği). Belge bir sır taşıyorsa çalıştıran hesap
  anahtar halkasını kullanabilmelidir (11.5); servis kimliğiyle bağlanan ilk kaynak genellikle sır taşımaz.

Sonraki kaynaklar ve her değişiklik bir org_admin ile admin API'sinden yapılır:

```powershell
$body = @{
    kind = 'active-directory'; name = 'corp'; homeDomain = 'corp.example'; enabled = $true
    config = @{
        domain = 'corp.example'; servers = @('dc1.corp.example'); transport = 'ldaps'
        baseDn = 'DC=corp,DC=example'; upnSuffixes = @('corp.example')
        adminGroupDn = 'CN=Yanki Admins,OU=Groups,DC=corp,DC=example'
    }
} | ConvertTo-Json -Depth 5
Invoke-RestMethod -Method Post -Uri https://yanki.corp/api/v1/admin/identity-sources `
    -Headers @{ Authorization = "Bearer $token" } -ContentType application/json -Body $body
```

- `transport = 'ldaps'` için DC'nin LDAPS sertifikası düğümün güven deposunca doğrulanmalıdır; yoksa
  `transport = 'negotiate'` (389, imzalı + şifreli bind) kullanılır. Düz LDAP seçeneği yoktur.
- Sync servis kimliğiyle (gMSA; laboratuvarda bilgisayar hesabı) bağlanır; hesabın `baseDn` altını okuyabilmesi yeter.

### 11.4 Admin grubu ve acil durum yetkisi

- `adminGroupDn` grubunun (iç içe gruplar dahil) üyeleri her sync'te ve her girişte `org_admin` olur; gruptan çıkan
  kullanıcı bir sonraki sync'ten sonra admin uçlarında 403 alır (laboratuvarda ölçüldü: önce 200, çıkarma + sync → 403,
  yeniden ekleme + giriş → 200;
  `globalCatalog: true` ise grup evrensel olmalıdır).
- Acil durum: yükseltilmiş yerel yönetici olarak `yanki admin grant <upn> --data-dir <DataDir>`; kullanıcı en az bir kez
  sync edilmiş veya giriş yapmış olmalıdır. Kaldırma `yanki admin revoke <upn>`. Her ikisi `audit_logs`'a SID ile yazar.

### 11.5 Anahtar halkası tanımlayıcısı

`Yanki:Identity:KeyRing:ProtectionDescriptor` (`docs/identity.md` "Sırlar ve anahtar halkası"):

- Birden çok makinede: `SID=<düğüm bilgisayar hesaplarının (veya gMSA'nın) grubu>`. Etki alanında bir **KDS kök anahtarı**
  gerekir (`Add-KdsRootKey`; gMSA için zaten gerekir). Var olup olmadığı salt okunur görülebilir:
  `CN=Master Root Keys,CN=Group Key Distribution Service,CN=Services,<yapılandırma bağlamı>` altında nesne sayısı.
- Tek makine (laboratuvar; aynı makinedeki iki süreç dahil): `LOCAL=machine`.
- Tanımlayıcı yoksa düğüm açılır ama sır yazılamaz (`yanki doctor keyring` Error).

### 11.6 `yanki doctor`

Kimliğin satırları: `ad` (her etkin AD kaynağı için bağlanma + arama süresi ve son sync; hesapların bitiş tarihi
görülmüyorsa, ör. `globalCatalog: true`, uyarı: `docs/identity-directory.md`), `keyring` (gerçek bir
koru/çöz gidiş-dönüşü), `oidc` (`PublicUrl` https değilse OIDC kapalı uyarısı). Örnek (laboratuvar):

```
ad             OK        93 ms   1 source(s): 0 unreachable, 0 with sync problems.
    corp: bind and search ok in 41 ms; last sync succeeded (0 errors) 0 min ago
keyring        OK        719 ms  Key ring in SQL, protected with DPAPI-NG; round trip succeeded.
oidc           WARNING   57 ms   OIDC sign-in is disabled on this node: Yanki:Server:PublicUrl is not set …
```

Kurulum sırasında (`Install-Yanki.ps1`'in son adımı) tanımlayıcı henüz yazılmadıysa `keyring` Error verir; tanımlayıcı
eklenip servis yeniden başlatıldıktan sonra yeniden çalıştırın.

### 11.7 Laboratuvar kabulü (`deploy/lab/Test-YankiSignIn.ps1`)

M1 çıkış kriterinin sürücüsü. Bütün adlar ve adresler parametredir; parola ve token hiçbir yere yazılmaz.

```powershell
# Negotiate (Kerberos), NTLM reddi, iptal: tek ve iki düğüm
.\deploy\lab\Test-YankiSignIn.ps1 -NodeUrl https://node1.corp.example:8443 -SecondNodeUrl https://node2.corp.example:8443 `
    -NodeAddressUrl https://192.0.2.10:8443 -TrustedCertificateThumbprint <parmak-izi>
# LDAP formu, hız sınırı, AD'de devre dışı bırakılan kullanıcı, probe sonuçları
.\deploy\lab\Test-YankiSignIn.ps1 -NodeUrl https://node1.corp.example:8443 -SkipNegotiate -AdminCredential (Get-Credential) `
    -LdapCredential (Get-Credential) -RateLimitUserName spare@corp.example -DisableAccountDn 'CN=…' `
    -IdentitySourceId <kaynak> -SqlConnectionString '<düğümün bağlantı dizesi>' -ProbeResultPath .\probe-*.jsonl
```

Tek etki alanı üyesi düğümün kendisi olan laboratuvarda `-WindowsCredential` ile çalıştırın (11.1, NTLM döngüsü).
Probe (`clients/tools/signin-probe`, `pnpm --filter @yanki/signin-probe build`) Node 22+ olan herhangi bir makineden
düğümün adresine çalışır; parolalar yalnız `YANKI_PROBE_PASSWORD` / `YANKI_PROBE_ADMIN_PASSWORD` veya stdin'den gelir.
Probe, sürücü ve `@yanki/core` parolayı `http://` bir kökene göndermez (düğümün 403 `https_required` yanıtı parola ağdan
geçtikten sonra gelir); düz HTTP laboratuvar istisnası için açıkça `--allow-insecure-http` / `-AllowInsecureHttp` /
`allowInsecurePasswordOverHttp: true` gerekir. `-SqlConnectionString` yalnız Windows kimlik doğrulamasıyla kabul edilir
(`Password=` içeren dize reddedilir: komut satırında görünürdü).

| Denetim | Neyi kanıtlar | Ne olursa FAIL |
|---|---|---|
| `negotiate-sign-in` | Negotiate ucu 200 ve gövdede token | NTLM'e düşen istek (403), kullanıcı bulunamaz/etkin değil (403), dizin yok (503) |
| `kerberos-ticket` | çağıranın bilet önbelleğinde `HTTP/<düğüm>` | bilet yok (NTLM kullanıldı veya başka ad); `-WindowsCredential` ile atlanır |
| `session-auth-method` | admin listesinde oturumun `authMethod`'u `kerberos` | `ntlm` veya oturum listelenmiyor; çağıran org_admin değil (403) |
| `ntlm-refused` / `ntlm-allowed` | K5: adresle giriş 403 / `AllowNtlm` ile 200 ve `ntlm`; `-SqlConnectionString` ile reddin nedeni audit'ten: istekten önce var olan `sign_in.negotiate.refused` satırları kimlikleriyle ayrılır (`at` düğümün saatidir, saat karşılaştırılmaz) ve bu isteğin yazdığı satırın sonucu `ntlm_not_allowed` olmalıdır; audit kapısı bu istek için satır yazmadıysa en yeni eski satır okunur ve ayrıntı "reason NOT tied to this request" der (403 gövdesi başka Negotiate retleriyle aynıdır) | NTLM kapalıyken 200; açıkken ret; reddin nedeni NTLM değil |
| `ldap-sign-in`, `sign-out`, `non-admin-forbidden` | LDAP formu 200, çıkıştan sonra token 401, admin olmayan 403 | başka herhangi bir durum kodu |
| `revoke-one-node` / `revoke-two-nodes` | iptal isteğinin gönderilmesinden WS kapanışına kadar süre 0 ile `-MaxCloseMs` (1000) arasında, kapanış 1008 + `UNAUTHENTICATED` | süre sınırı aşılırsa, WS iptal gönderilmeden kapanırsa, başka kapanış kodu/hata, 10 sn'de kapanmayan WS |
| `two-distinct-nodes` | iki varyantın `Welcome.nodeId`'si farklı | iki URL aynı düğüme gidiyor |
| `ldap-wrong-password`, `ldap-rate-limit` | aynı 401 gövdesi, sonra 429 + `Retry-After` | gövdeler farklı (bilgi sızıntısı) veya sınır yok |
| `disabled-user` | AD'de devre dışı + sync → WS 1008 + `UNAUTHENTICATED` (sync isteğinden kapanışa süre yazılır); `-SqlConnectionString` ile `revoked_at`'ten kapanışa ≤ 1000 ms: `revoked_at` veritabanı sunucusunun saatidir, sürücü aynı sorguda `SYSUTCDATETIME()`'ı okur ve farkı gidiş-dönüşün ortasına yerleştirir (belirsizlik: gidiş-dönüşün yarısı + bir saat tıkı) | sync kullanıcıyı devre dışı bırakmıyor, WS açık kalıyor, kapanış `revoked_at`'ten önce |
| `probe <ad>` | `@yanki/core` ile Welcome ve sunucunun kapatması; ölçülen süre 0 ile 1000 ms arasında; iki düğüm varyantında (`--revoke-url` farklı) iptali alan düğümün `/api/v1/ping` `nodeId`'si Welcome düğümünden farklı | `result.ok` false, süre aşımı, negatif süre, iptal Welcome düğümüne gitti |

---

## 12. İşletim verileri (M3): metrikler, istemci hataları, kayıp denetimi, saklama, çıkış kodu

Yankı ayrı bir metrik ya da hata ürünü (Prometheus, Grafana, Sentry) kullanmaz. Operatörün gördüğü her şey düğümün kendisinden
ve SQL'den gelir: düğüm seçilmiş serileri dakikada bir `metrics_1m`'e, istemcilerin hata raporlarını `client_errors`'a, pilotun
kayıp kanıtını `loss_audits`'e yazar; admin paneli bunları okur (`docs/admin-api.md`). Seçenekler `docs/configuration.md`
"M3 seçenekleri"ndedir (`Yanki:Operations:*`).

### 12.1 Dakikalık metrikler (`metrics_1m`)

Her düğüm, rolü ne olursa olsun, süreç içi bir dinleyiciyle aşağıdaki serileri toplar ve her UTC dakikasının sonunda dakikayı
kapatır; satırlar `MetricsFlushIntervalSeconds` aralığıyla (varsayılan 60 sn) SQL'e yazılır, bir satır her zaman bir düğümün bir
dakikasıdır (`bucket` dakikanın başı, UTC). SQL yazılamazsa satırlar bellekte bekler (en çok ~1.200 satır, en az yaklaşık 20 dakika);
daha eskileri bırakılır ve `yanki.ops.metric_rows_written{result=failed}` sayılır. Düğüm durdurulurken süren dakika da kapatılıp
yazılır.

Satırın alanları serinin türüne göre okunur:

| Tür | `count` | `sum` | `min` / `max` | `p50` / `p95` / `p99` |
|---|---|---|---|---|
| dağılım (ms) | ölçüm sayısı | toplam | en küçük / en büyük | yüzdelikler (kova genişliği en çok %12,5; değer gerçeğin ~%6'sı içinde) |
| toplam | ekleme sayısı | dakikadaki toplam | = `sum` | yok |
| olay | olay sayısı | = `count` | = `sum` | yok |
| düzey | değişiklik sayısı | dakika sonundaki düzey | dakika içindeki aralık | yok |
| anlık değer | 1 | dakika sonunda okunan değer | = `sum` | yok |
| artış | 1 | önceki dakikadan beri artış | = `sum` | yok |

Dağılım, toplam ve olay serileri o dakikada ölçüm yoksa satır yazmaz (satır yok = sıfır); düzey, anlık değer ve artış her dakika
yazılır (artış süreç başladıktan sonraki ikinci dakikadan itibaren; `media.nodes_healthy`'nin istisnası kendi
satırındadır). Seri adı süzdüğü etiketi de taşır (`{tür=değer}`); adlar
64 karakteri geçmez ve kapalı bir kümedir: kullanıcı, oturum, konuşma ya da başka bir kimlik hiçbir seride yoktur. Katalogda
55 seri vardır: bir düğüm dakikada en çok 55 satır yazar (üç düğümde 30 günlük saklama en çok yaklaşık 7,1M satır); dağılım,
toplam ve olay serileri ölçüm yoksa satır yazmadığı için gerçek sayı bunun altındadır. Sıcak HTTP yollarının her biri kendi
serisini taşır (`docs/m3-plan.md` P20, `m3-ops` girdisi): değer web host'unun her istek için zaten kaydettiği süredir
(`http.server.request.duration`), seriyi yol şablonu ayırır (kapalı küme: eşlenen yollar); istek başına yeni bir ölçüm yapılmaz.
Çekirdekte adı geçen `yanki.chat.command_duration` ve `yanki.data.call_duration` ölçü aletleri üretilmez: seriler sıcak yolların
zaten kaydettiği aletleri okur.

| Seri | Tür | Ne için bakılır |
|---|---|---|
| `ws.request_ms{type=sendMessage}` | dağılım | Gönderimin sunucu tarafı: isteğin soketten okunmasından `Ack`'in kuyruğa girmesine, SQL dahil (uçtan uca send→ack p99 bütçesi 30 ms) |
| `ws.request_ms{type=editMessage}`, `ws.request_ms{type=addReaction}` | dağılım | Düzenleme ve tepkinin aynı süresi (`rev` trafiği) |
| `ws.request_errors` | toplam | Hata koduyla yanıtlanan WebSocket istekleri (`ok` dışındaki her kod) |
| `ws.rate_limited` | toplam | `RATE_LIMITED` yanıtları: bütçesinden hızlı istemciler |
| `ws.connections` | düzey | Düğümdeki açık WebSocket bağlantıları (yük dengesi, yeniden bağlanma dalgaları) |
| `ws.replay_ms` | dağılım | `Welcome`'dan `ReplayComplete`'e: yeniden bağlanan istemcinin yetişme süresi |
| `catch_up.wait_ms` | dağılım | Kabul edilen yetişme okumasının (resume okuması, `/sync`, `/changes`) yakalama kabulünde beklediği süre (yer boşsa 0) |
| `catch_up.queued` | dağılım | Bir yetişme okuması beklemeye girerken bekleyenler, kendisi dahil: dalgada kabulün kuyruğu |
| `delivery.fanout_ms{kind=message_appended}` | dağılım | Yeni mesajın yerel bağlantılara dağıtılması (uçtan uca fan-out p99 bütçesi 150 ms) |
| `delivery.fanout_ms{kind=message_changed}` | dağılım | Düzenleme, tepki ya da silmenin dağıtılması |
| `delivery.frames` | toplam | Bağlantılara kuyruklanan olay çerçeveleri: düğümün teslim hacmi |
| `delivery.queue_overflows` | toplam | Çıkış kuyruğu taşmaları (0 olmalı; konuşmanın `ResyncRequired`'ı kuyrukta beklerken gelen taşma ikincisini koymaz) |
| `delivery.resyncs` | toplam | Bağlantılara gönderilen `ResyncRequired` çerçeveleri (istemciyi yeniden yüklemeye zorlar); taşma nedeninde (`queue_overflow`) yalnız taşmanın kuyruğa gerçekten koyduğu sayılır, öteki nedenler kuyruğa verilen her birini sayar. Sayılan, kuyruğa konandır: gönderilmeden önce tam bir yeniden eşitlemenin yerini aldığı çerçeve de sayılmıştır, bu yüzden üst üste taşan tek bir yavaş bağlantıda seri istemcinin aldığından yüksek okunabilir |
| `delivery.gap_fills` | toplam | Sıralayıcının SQL'den doldurduğu boşluklar (sırasız gelen olaylar) |
| `sql.append_wait_ms{operation=append}` | dağılım | Gönderimde açık SQL bağlantısı bekleme (havuz baskısı) |
| `sql.statement_ms{operation=append}` | dağılım | Gönderim partisinin kendisi (send→ack'in SQL Server payı) |
| `session.lookup_ms` | dağılım | Önbellekte bulunmayan oturum aramaları (her `Hello` ve HTTP isteği birini bekleyebilir) |
| `session.lookup_timeouts` | toplam | Süre sınırını aşan oturum aramaları (istek "unavailable" ile reddedilir) |
| `mesh.links` | düzey | Eş düğümlere kurulu bağlantılar (eş sayısına eşit olmalı) |
| `mesh.frames_dropped` | toplam | Mesh'te geri basınçla atılan çerçeveler (yakalama ile telafi edilir) |
| `mesh.round_trip_ms` | dağılım | Düğümler arası nabız gidiş-dönüşü (ağ sağlığı) |
| `mesh.clock_skew_ms` | dağılım | Eşlerle saat farkı (saat hizmetinin sağlığı) |
| `http.request_ms{route=/api}` | dağılım | HTTP API istekleri (`/sync`, geçmiş, arama, admin), host'un ölçtüğü; WebSocket'in bağlantı boyu süren yükseltme isteği dışarıda |
| `http.request_ms{route=/api/v1/sync}` | dağılım | `GET /sync`: soğuk açılış, yeniden bağlanma ve dönemsel uzlaşma bütün konuşmaları okur |
| `http.request_ms{route=/api/v1/conversations/{id}/messages}` | dağılım | Geçmiş sayfası (geriye kaydırma, boşluk doldurma, bir `seq`'e atlama) |
| `http.request_ms{route=/api/v1/conversations/{id}/changes}` | dağılım | Değişiklik sayfası (yeniden bağlanmadan sonra `rev` yakalaması) |
| `http.request_ms{route=/api/v1/search}` | dağılım | Arama ucu, host'un ölçtüğü (`search.request_ms` `api` düğümünün kendi ölçümüdür) |
| `http.5xx` | olay | 500–599 yanıtları (SQL'e ulaşılamaması, hatalar) |
| `search.request_ms` | dağılım | `api` düğümünde bir arama, yetki okuması ve yedeğe geçiş dahil (p99 bütçesi 100 ms) |
| `search.failovers` | toplam | Başka bir arama düğümüne gönderilen aramalar (bir arama düğümü sorunlu) |
| `search.feed_lag_ms` | dağılım | Commit'ten aranabilir olmaya (bütçe 2 sn) |
| `search.index_documents` | anlık değer | Arama düğümünün hizmet veren indeksindeki belge sayısı |
| `ops.client_errors` | toplam | Saklanan istemci hata raporları (bozuk bir istemci sürümü ilk burada görünür) |
| `files.verdicts{outcome=harmful}` | toplam | (M4) Tarayıcının zararlı bulduğu dosyalar (her biri olay 4301 ve bir denetim satırı da yazar) |
| `files.verdicts{outcome=failed}` | toplam | (M4) Taranamayan dosyalar (parça uyuşmazlığı, tarayıcı hatası, süre): hiçbir zaman indirilemez |
| `files.check_ms` | dağılım | (M4) `worker` düğümünde bir dosyanın denetimi: okuma, özet ve tarama (yavaş pay ya da tarayıcı burada görünür) |
| `files.scan_stuck_calls` | anlık değer | (M4) Dosyasının tarama süresini aşıp hâlâ dönmeyen sağlayıcı çağrıları (takılı; olay 4316). 0 olmalıdır; `doctor`'ın `files-scanner` satırı bu satırı okur. Takılı çağrılar dönünce kendiliğinden 0'a iner; dönmüyorlarsa çıkış hizmetin yeniden başlatılmasıdır (§14.6) |
| `http.request_ms{route=/api/v1/uploads/{id}/parts/{part}}` | dağılım | (M4) Bir yükleme parçası (8 MiB): alındı, yazıldı, diske boşaltıldı, kaydedildi; yanıt ondan sonra |
| `files.upload_stalled_parts` | toplam | (M4) Gövdesi 30 sn ilerlemediği için kesilen parça istekleri (olay 4012): çoğunlukla istemcilerin ağı sessizce gidiyor (ağ değişimi, düşen yol); arada bir sıfırdan farklı olması olağandır. Yavaş pay ya da kesintisiyle birlikte yükselirse HTTP/2'de aynı bağlantının okumayan akışlarının alma penceresini tutması da olabilir (`docs/protocol.md` "HTTP/2'de sınır"): istemci canlıdır, parçayı yeniden gönderir |
| `files.sweep_stopped` | toplam | (M4) Bitmeden duran süpürücü geçişleri (pay erişilemez, SQL hatası, başka hata; olay 4070) |
| `media.nodes_healthy` | anlık değer | (M5) `api` düğümünün yoklamasının sağlıklı bulduğu medya düğümü sayısı. Yapılandırılan sayının altındaysa bir medya düğümü yok (olay 5301); 0 ise hiçbir arama başlayamaz, yeni arama ve katılma istekleri hemen 503 alır. O 503'leri ayrıca sayan bir seri yoktur (`http.5xx`'in içinde, öteki hatalarla karışıktırlar): kesintinin göstergesi bu satırdır. Dakikanın sonunda bir kez okunur: iki okuma arasına sığan kısa bir kesinti yalnız logdadır (5301, ardından 5300). Satırı yalnız en az bir medya düğümü yapılandırılmış `api` düğümü yazar: `api` rolü olmayan düğümde ve medya düğümü yapılandırılmamış kurulumda satır yoktur. Yapılandırma yalnız başlarken okunur. Düğüm yeniden başlarken ilk yoklama bitmeden (en çok ~1,5 sn) kapanan dakika da 0 yazabilir: tek bir dakikalık 0, düğümün başlama anındaysa kesinti değildir |
| `media.signal_connections` | düzey | (M5) Düğümden geçen açık medya sinyali bağlantıları: yaklaşık olarak aramalardaki kişi sayısı. Aramalar sürerken birden 0'a inmesi medya düğümünün, ağın ya da bu düğümün gittiğini söyler. `api` olmayan düğümde hep 0'dır |
| `media.placements{result=none}` | toplam | (M5) Bir aramayı medya düğümüne yerleştirme denemelerinden, hiçbir düğümün almadıkları (olay 5306). İki nedeni vardır: sağlıklı sayılan medya düğümü aramayı (yeni ya da süren) almadı ya da sağlıklı düğüm kalmadığı için süren bir arama taşınamadı (o zaman yanında 5301 vardır ve aynı kesintidir). Arama değil deneme sayılır: kesintide bir istemcinin süren arama için yerini her yeniden sorması bir deneme ekler. **`media.nodes_healthy` 0 iken hemen reddedilen yeni aramalar ve katılmalar burada sayılmaz**, 5306 da yazmaz: satırın olmaması kimsenin reddedilmediğini göstermez, kesinti için `media.nodes_healthy` okunur. 0 olmalıdır |
| `media.proxy_failures` | toplam | (M5) Medya düğümünün bağlantıyı reddettiği ya da süresinde yanıtlamadığı sinyal istekleri (olay 5402'nin yalnız `connect` ve `timed_out` türleri). Kurulmuş bir bağlantının sıfırlanarak bitmesi (`upgrade`) olağan kapatmada da görülür ve sayılmaz. 0 olmalıdır |
| `media.webhook_refused` | toplam | (M5) Medya düğümünden gelip reddedilen ya da alınamayan olaylar (yanlış anahtar ya da saat, bilinmeyen düğüm adı, SQL'e ulaşılamaması, dolu kuyruk): katılma ve ayrılma aramaya ancak mutabakatla, geç ulaşır |
| `calls.job_actions{action=media_gone}` | toplam | (M5) Medyası 45 sn dönmediği için "ayrıldı" bulunan koltuklar (olay 5119). Tek tük olağandır (kapanan sekme, kopan ağ); aynı dakikalarda çok sayıda ise medya düğümü ya da ağ arızası, ya da Yankı'nın uzun süren bir yeniden başlatmasıdır |
| `calls.job_actions{action=unplaced_ended}` | toplam | (M5) Başlatılması yerleşmeden yarıda kesilen (çoğunlukla o anda Yankı düğümü durmuş olan) ve bir dakika sonra "başarısız" bitirilen toplantılar (olay 5114). 0 olmalıdır. Medya düğümü almadığı için reddedilen aramalar ve hiç yerleşmemiş çalan aramalar (onları zil geçişi bitirir) burada sayılmaz |
| `calls.job_passes_failed` | toplam | (M5) Arama işlerinin (zil, mutabakat, zil duyurusu) başarısız olan ya da süre bütçesini aşan geçişleri (olay 5100, 5101 ve duyurunun kendi olayları). Tek geçiş zararsızdır; dakikalarca sürerse zil ve bitiş gecikir (SQL ya da medya düğümü yavaş ya da yok). Geçişin içinde tek bir aramanın başarısız olması geçişi başarısız yapmaz: yalnız logdadır (5110, 5111, 5112, 5116, 5120); listeye yanıt vermeyen medya düğümü (5105) ve dolan düğüm payı (5121) da öyle |
| `process.cpu_ms` | artış | Sürecin dakikada kullandığı işlemci süresi (60.000 = bir çekirdek tam dolu) |
| `process.working_set_bytes` | anlık değer | Sürecin fiziksel belleği |
| `gc.pause_ms` | artış | Dakikada çöp toplayıcının süreci durdurduğu süre (gecikme sıçramaları) |
| `gc.collections{generation=gen2}` | artış | Dakikadaki tam toplamalar (bellek baskısı) |
| `gc.allocated_bytes` | artış | Dakikada ayrılan bellek (ayırma hızı) |
| `threadpool.queue_length` | anlık değer | İş parçacığı bekleyen işler (iş parçacığı havuzunun tükenmesi) |

**Metrikler ekranında okuma.** Toplam serisi olaysız dakikaya satır yazmaz; ekran o dakikaları 0 çizer. Yazma aralığı en çok
10 dakika olabildiği için pencerenin son 11 dakikası yalnız satırı varsa çizilir: bir seri olaysız kaldığında çizgi ve "son" değer
0'a yaklaşık 11 dakika sonra iner. Grafiğin tablosu yalnız satırı olan dakikaları listeler. Düğümün kapalı olduğu ya da
satırlarını yazamadığı dakikalar da 0 görünür: düğümün o sırada yazdığını `ws.connections` satırları gösterir. Pencerede hiç
satırı olmayan seri listede çıkmaz. Her düğüm ayrı çizilir: arama işleri hangi `api` düğümünde koştuysa `calls.*` satırı
onundur, kümenin toplamı için düğümler toplanır; `media.nodes_healthy` ise her `api` düğümünün kendi görüşüdür, toplanmaz.

Dinleyici yalnız bu listedeki ölçü aletlerini açar; her ölçüm bir etiket denetimi, kısa bir kilit ve birkaç toplamadır (sözlük
araması, bellek ayırma, saat okuması yok). Alıcı başına ya da yazılan çerçeve başına kaydedilen hiçbir ölçü aletini (`yanki.realtime.frames`) okumaz: bir gönderim dinleyiciye birkaç kez gelir, büyük bir kanalın üye sayısı kadar değil. Gönderim ve fan-out üzerindeki bedel için `m3-ops`'un elinde bir
mikro ölçüm (ölçüm başına ~52 ns) ve yük üretecinin kendi gecikme sınırını aştığı için geçersiz sayılan bir önce/sonra çifti
vardır; geçerli bir çift ve `/sync` ile geçmiş üzerindeki host süre ölçüsünün (`http.server.request.duration`) bedeli henüz
ölçülmedi (açık nokta). Sıcak HTTP yollarının dört serisi aynı ölçüme her istekte dört etiket denetimi ve eşleşen serinin
toplamasını ekler: bir mikro ölçümde (paylaşılan geliştirme makinesi, Release, ölçüm başına 5M kayıt, beşer koşu) ölçüm başına
24–30 ns'den 62–78 ns'ye (istek başına yaklaşık 40 ns; tanı amaçlı). Liste koddadır (`MinuteSeriesCatalog`); bir seri eklemek ya da çıkarmak bir kod değişikliğidir. Ayrıntılı, etiket
başına döküm (`Yanki:Realtime:InstrumentDumpPath`) yük ve tanı koşuları içindir ve ayrıca açılır.

### 12.2 İstemci hata raporları (`POST /api/v1/client-errors`)

İstemciler hata raporlarını bu uca gönderir; biçimi OpenAPI belgesindedir (`api/openapi/yanki.v1.json`, `ClientErrorRequest`).
M3'te web uygulaması şu türleri gönderir: beklenmeyen hatalar (`unhandled`), yüklenemeyen parçalar (`chunk_load`), CSP ihlalleri
(`csp_violation`), kayıp denetiminin uyuşmazlıkları (`audit_mismatch`) ve denetimin bitiş raporu (`audit_completed`). Ucun kapalı
kümesinde `operation_failed` ve `ws_close` da vardır; M3'te hiçbir istemci bunları göndermiyordu, `ws_close`'u bugün de
göndermez: kalıcı hataya düşen gönderimler
denetimin bitiş raporundaki sayıdadır (Yönetim → Kayıp denetimi, "Kalıcı hatalı işlem"), kalıcı hataya düşen bir düzenleme,
silme ya da tepki yalnız kullanıcının ekranında görünür ve beklenmeyen WebSocket kapanışları rapor edilmez. **M5'ten beri** web
uygulaması `operation_failed`'i yalnız aramanın aygıtları için gönderir: bir mikrofon, kamera ya da ekran paylaşımı açılamadığında
(tarayıcının hata adıyla, ör. "NotReadableError: camera could not be opened") ya da açık bir mikrofon veya kamera, aygıt hâlâ
listedeyken kendiliğinden bittiğinde ("TrackEnded: camera ended after opening"). Hata adının yanında yalnız aygıtın türü gider
(`context.device`); hatanın metni, aygıtın adı ve kimliği gitmez. Raporlanmayanlar: kişinin tarayıcıda reddettiği ya da
arama sırasında geri aldığı izin, kapatılan paylaşım seçicisi (ilkenin reddi ondan ayırt edilemeyebilir), çıkarılan aygıt. Aynı
sayfada aynı hata on dakikada bir kez gider. Uç:

- **Oturum ister.** Oturum açmadan önceki hatalar v1'de toplanmaz.
- **Sırayla denetler:** gövde boyutu (`MaxClientErrorBytes`, varsayılan 16 KB; aşarsa 413), biçim ve tür (kapalı küme; tür,
  `audit` alanı yalnız `audit_completed`'de ve orada zorunlu, `context` bir nesne; değilse 400), kullanıcı başına düğüm kovası
  (`ClientErrorsPerMinute` = 10, `ClientErrorBurst` = 20; aşarsa 429 ve `Retry-After`). Kova düğüm başınadır: birden çok `api`
  düğümünde etkin sınır düğüm sayısıyla çarpılır.
- **Sunucuda yeniden ayıklar** (istemci de ayıklar): yetkilendirme değerleri, JWT biçimli dizgiler ve harf-rakam karışık uzun
  diziler `<token>`, e-posta ve UPN'ler `<email>`, URL'lerin sorgu ve parça kısmı `?<query>`, profil yollarının kullanıcı kısmı
  (`C:\Users\…`, `/home/…`) `<user>` olur; denetim karakterleri atılır. Mesaj 1.024, yığın 8.192 karaktere kesilir. `context`
  nesnesinden adı içerik ya da kimlik çağrıştıran anahtarlar (`token`, `session`, `body`, `text`, `name`, `email`, `user`, `url`,
  `path` … içeren) değerleriyle atılır; kalan dizgiler 256 karaktere kesilir, en çok üç düzey ve düzey başına 32 öğe tutulur, 4 KB'ı
  aşan bağlam `{"truncated":true}` olur. Konuşma ve mesaj kimlikleri (UUID), `seq`'ler ve kodlar kalır.
- **Saklar:** kullanıcının kimliği, istemcinin bildirdiği zaman (sıralama için kullanılmaz), sunucunun alış zamanı, platform
  (tarayıcı sekmesi `web`, masaüstü uygulaması `windows`; sunucu buna göre hiçbir şeyi farklı yapmaz, yalnız gösterir),
  web uygulamasının sürümü (masaüstünde de; yalnız `1.2.3+abc` biçiminde), tür, ayıklanmış mesaj, yığın ve bağlam. Oturum kimliği, IP adresi ve kullanıcı adı
  saklanmaz.
- **Toplu yazar:** rapor düğümün kuyruğuna girer (en çok 4.096); arka plan yazıcısı (`api` rolü) tek ifadede en çok 200 rapor
  ekler. Kuyruk doluysa uç 503 döner. SQL geçici olarak yazılamazsa toplu iş beş tura kadar bekletilir, sonra bırakılır
  (`yanki.ops.client_errors{result=dropped}`).
- **Kayıp denetiminin bitirme bildirimi** (`audit_completed`) aynı uçtan gelir ama hata olarak saklanmaz: sayıları o oturumun o
  günkü `loss_audits` satırına yazılır (12.3); kayıp denetimi kapalıyken 204 döner ve hiçbir yere yazılmaz.

Admin paneli raporları yeniden eskiye, türe ve zamana göre süzerek okur. Ölçü aleti `yanki.ops.client_errors{kind, result}`
(`stored`, `refused`, `rate_limited`, `dropped`) her sonucu sayar.

### 12.3 Kayıp denetimi kaydı (`loss_audits`)

Pilotun kayıp kanıtıdır (çıkış kriteri 8, `docs/data-model.md` "loss_audits"). `Yanki:Operations:LossAuditEnabled` varsayılan
olarak kapalıdır ve pilotta açılır; kapalıyken hiçbir yola iş eklemez (kayıt yapan nesne kuyruk bile kurmaz, yazıcısı hemen
biter). Düğüm seçeneği her `Welcome`'da istemcilere duyurur (`limits.lossAuditEnabled`): duyurulmamışsa istemci denetlemez,
özet ucunu çağırmaz ve tamamlanma bildirimi göndermez (`docs/protocol.md`, "Kayıp denetimi özeti (T12)"). Açıkken:

- Bir (UTC gün, oturum) satırını o oturumun o günkü **ilk başarılı `/sync` yanıtı** doğurur: kayıt yanıt gönderildikten sonra,
  yanıt yolunun dışında, yalnız bir kuyruğa ekleme olarak yapılır. Bir düğüm bir oturum-gün için ilk görmeyi en çok bir kez
  kuyruğa koyar; aynı oturumun sonraki `/sync`'leri yalnız sayılır (`result=coalesced`).
- Yazıcı (`api` rolü) kuyruğu iki saniye biriktirir, aynı oturum-günün bütün olaylarını tek değişikliğe katlar ve en çok 1.000
  oturum-günlük ifadelerle yazar: önce yoksa-ekle (başka düğümün eklediği satıra dokunmaz), sonra sayaçlar. Bir yeniden bağlanma
  dalgası böylece birkaç ifade olur.
- Özet isteği (`requests`) ve bitirme bildirimi (`audits_completed`, `last_completed_at`, `conversations_checked` ve
  `mismatches` toplanır; `failed_operations` son bildirilen değerdir; platform ve sürüm, 12.2'deki değerlerle) aynı satırı günceller. Satır henüz yoksa
  (ör. gece yarısını WebSocket'te geçiren bir oturum o gün `/sync` yapmadan denetim bildirdiyse) bu güncellemeler de satırı
  doğurur (karar, `docs/m3-plan.md` P20; `docs/data-model.md` "loss_audits"); hiç denetim yapmayan oturumun satırı raporda
  **tamamlanmamış** görünür. Gece yarısını WebSocket'te geçirip o gün ne `/sync` ne denetim yapan oturumun o gün için satırı
  yoktur.
- Rapor satırın ilk görülme anını ve son görülmenin alt sınırı olarak ilk görülme ile son bitirme bildiriminden geç olanını
  gösterir (karar, P20). Özet istekleri bu alt sınırı ilerletmez: tabloda özet isteğinin zamanı için sütun yoktur; gün boyu özet
  isteyip denetimi bitirmeyen bir oturum, ilk görülmesiyle aynı son görülmeyi gösterir.
- Rapor sayfalıdır (P20 (a)): admin ucu bir günü oturum kimliği sırasıyla `limit` (1–500, varsayılan 100) satırlık sayfalarla ve
  `nextCursor` ile verir; okuyucu kümelenmiş anahtar `(day, session_id)` boyunca anahtar kümesiyle okur. Günün satır sayısı ne
  olursa olsun her okuma sınırlıdır ve hata vermez.
- SQL geçici olarak yazılamazsa katlanmış değişiklikler bir sonraki tura kalır (en çok 100.000 oturum-gün); düğüm dururken kalan
  kuyruk beş saniye içinde bir kez daha yazılır. Bırakılan değişikliklerin oturum-günleri unutulur: oturumun o düğümdeki bir
  sonraki `/sync`'i satırı yeniden kuyruğa koyar. Kuyruk doluysa (65.536 olay) olay bırakılır ve sayılır
  (`yanki.ops.loss_audit_records{type, result}`).

### 12.4 Saklama süpürücüsü

`worker` rolündeki her düğüm başladıktan iki dakika sonra ve sonra `RetentionSweepIntervalMinutes` (varsayılan 60 dk) aralıkla
şunları siler:

| Tablo | Ölçüt | Varsayılan |
|---|---|---|
| `metrics_1m` | `bucket` (kümelenmiş anahtarın başı) | `MetricsRetentionDays` = 30 gün |
| `client_errors` | `received_at` | `ClientErrorRetentionDays` = 30 gün |
| `loss_audits` | `day` (kümelenmiş anahtarın başı) | `LossAuditRetentionDays` = 30 gün |
| `jobs` | başarıyla tamamlananlar (`state` = Succeeded), `completed_at` | `CompletedJobRetentionDays` = 7 gün |
| `jobs` | ölü kuyruğa düşenler ve iptal edilenler (`state` = Dead, Cancelled), `completed_at` | `FailedJobRetentionDays` = 30 gün |

Her silme kendi kısa ifadesidir, en çok 1.000 satır (SQL Server'ın kilit yükseltme eşiğinin altında), iki silme arasında 50 ms
beklenir; tablo başına bir süpürme en çok 500.000 satır siler, kalanı sonraki süpürmeye kalır. Birden çok `worker` düğümü aynı
anda süpürebilir. **Denetim kaydı (`audit_logs`) hiçbir zaman silinmez** (K11 (c)); arama değişiklik tablosunu
(`message_changes`) arama düğümü kendisi süpürür. Deneme hakkını tüketip ölü kuyruğa düşen (`Dead`) ve iptal edilen
(`Cancelled`) işler operatörün incelemesi için daha uzun kalır, sonra silinir (P20). Silinen satırlar
`yanki.ops.retention_deleted{table}` ile sayılır (iki `jobs` süpürmesi aynı `table=jobs` etiketini taşır) ve silme olan her tablo
için Information düzeyinde bir log satırı yazılır.

### 12.5 Çıkış kodu

`yanki serve` (ve servis) bir arka plan hizmeti çöktüğünde kendini durdurur (hata Critical düzeyinde loglanır; JSON logda düzey `Fatal` yazar). Durma başladığı
anda görevi başarısız biten bir hizmet varsa (hata ya da durma istenmeden gelen iptal) süreç **4** (`ServiceFailed`) koduyla çıkar; servis olarak çalışırken Hizmet Denetim
Yöneticisi'ne son `SERVICE_STOPPED` durumunda **1067** bildirilir (aşağıda, "Sistem günlüğünde ne görünür"; SCM sürecin dönüş
değerini değil bu durumu okur). Operatörün ya da
SCM'nin istediği durdurma 0 ile biter ve yeniden başlatılmaz: düğüm açılışını bitirmişken de, **henüz açılırken** de
(M4; laboratuvarda 2026-12-08'de açılmakta olan düğüme gelen `Stop-Service` düğümü 4 ile bitirmiş ve SCM onu yeniden
başlatmıştı; düzeltmeden sonra 2026-12-09'da gerçek serviste görüldü: `Start-Service`'ten 771 ms sonra verilen durdurma 0 ile
bitti, 3851 yazılmadı, Sistem günlüğünde yalnız iki 7036 vardı, servis durmuş kaldı; `docs/m4-measurements.md` §11.2). Kural tektir:
durdurma başladığı anda başarısız biten bir hizmet yoksa durdurma istenmiştir; sonradan gelen iptaller, durdurmanın süresi
(`ShutdownTimeout`) dolsa bile, durdurmanındır. Açılış sırasında istenen durdurmada host açılışın kalanını bırakır; düğüm
logunda (ve Uygulama günlüğünde) çerçevenin kendi "Hosting failed to start" Error satırı `TaskCanceledException` ile
görünebilir: bu bir arıza değildir, 3851 yazılmaz, süreç 0 ile biter. O an çalışan arka plan hizmetlerinin iptali bu yolda
satır yazmaz (durdurma başlamıştır; çerçeve iptali durdurmanın sayar); bu tek satır çerçevenindir ve bilerek bırakıldı
(yalnız reddedilen kapının satırı gizlenir, m4-lab2-findings). Açılışın kendisi başka bir sebeple başarısızsa (port
kullanımda, sertifika kullanılamıyor, bir hizmet açılırken hata veriyor) süreç bugünkü gibi 1 ile biter; durdurma
istenmeden iptal edilen bir açılış da 1'dir. Kurtarma eylemlerinin bu durumda da çalışması için servisin "hata dışı durmalarda da
kurtarma" bayrağı açık olmalıdır (`sc.exe failureflag Yanki 1`; kurulum betiği ve MSI ayarlar, bölüm 4.1 "Hata bayrağı"). Mesh döngüsünün
kendi korumasındaki bir çöküş (Critical log, JSON logda `Fatal`; host durur) bir arka plan hizmetinin görevi değildir; koruma durdurmadan önce
süreç içi bir arıza işaretini (`HostFault`) kaldırır ve çıkış kodunu belirleyen gözlemci onu da okur: süreç yine **4** ile biter
(T11); SCM'ye yine 1067 bildirilir. Diğer kodlar: 1 genel hata (başlatma dahil), 3 geçersiz yapılandırma.

**Dinleyici portu alınamadığında (M4).** Windows bir dinleyicinin bağlanmasını 10013 (port Windows'un ayırdığı bir
aralıkta ya da başka bir program onu özel kullanımla tutuyor) ya da 10048 (başka bir program o portta dinliyor) ile
reddederse düğüm açılmaz ve tek bir İngilizce satır yazar: adres, ayar, sebep ve çare; yığın izi yazılmaz. Satır düğüm
logunda olay **3854** (Critical; JSON logda `Fatal`) ve servis olarak çalışırken Uygulama günlüğünde (kaynak `Yanki`,
olay 3854) yer alır; konsolda (stderr) ve servis olarak `yanki-startup.log`'da aynı satır görünür. Çerçevenin bu hata için
yazdığı "Hosting failed to start" satırı yazılmaz; açılışın başka her hatası eskisi gibi tam yığın iziyle bildirilir.
Süreç **1** ile biter. Servis açılışını Kestrel bağlanmadan önce tamamlanmış bildirdiği için SCM bunu beklenmeyen bir
bitiş sayar (Sistem günlüğünde 7031, kurtarma eylemini söyler; 7023 yazılmaz) ve kurtarma eylemleri 5, 10, 30 sn sonra,
ardından her 30 sn'de bir yeniden başlatır; sayaç 24 saat düşüş olmazsa sıfırlanır. Yani servis kendiliğinden durmaz:
Windows aralığı bırakana ya da port değiştirilene dek her denemede bir 3854 ve bir 7031 yazar ve aralık bırakıldığında
kendiliğinden açılır. Laboratuvarda gerçek serviste görüldü (2026-12-09, `docs/m4-measurements.md` §11.2): her denemede
7031 *"The Yanki service terminated unexpectedly. It has done this 1 time(s). The following corrective action will be taken in
5000 milliseconds: Restart the service."* (sonra 10000, 30000, 30000 …), 7023 yok, servisin çıkış kodu
(`Win32_Service.ExitCode`) 1067; kapı bırakıldıktan sonraki ilk denemede servis kendiliğinden açıldı (13 sn). **Yöneticinin
her denemede gördüğü**: Uygulama günlüğünde 3854 (Error düzeyinde tek satır) ve Sistem günlüğünde SCM'nin 7031'i; düğüm
logunda Error ya da üstünde yalnız 3854 (yanında "Application is shutting down..." Information). O sürümün laboratuvarda
3854'ün ardından yazdığı yığın izli üç satır ("BackgroundService failed", "BackgroundServiceExceptionBehavior … StopHost",
"An error occurred stopping the application") kalktı (m4-lab2-findings): başarısız bir açılıştan sonra host durdurulmadan
kapsayıcısı atılıyordu; bu, o an çalışan arka plan hizmetlerini (pay denetiminin zamanlayıcısı) durdurma başlamadan iptal
ediyor, çerçeve bu iptali hata sayıp uygulamayı durduruyor ve çıkış gözlemcisi atılmış kapsayıcıya soruyordu. Şimdi kendi
sebebiyle başarısız olan her açılış (reddedilen kapı, kullanılamayan sertifika, açılırken hata veren hizmet) kapsayıcı
atılmadan önce durdurmayı başlatır; çerçeve iptalleri durdurmanın sayar ve yazmaz, süreç kodu yine açılışın hatasınındır
(3851 yazılmaz; boşaltma yapılmaz, düğüm hiç hizmet vermedi). Açılışın başka hataları eskisi gibi tam yığın iziyle
bildirilir.

**Sistem günlüğünde ne görünür.** .NET'in Windows servis yaşam döngüsü (`ServiceBase`) son `SERVICE_STOPPED` durumunda
kodu `dwWin32ExitCode` alanında bildirir; servise özgü kod alanını (`dwServiceSpecificExitCode`) ayarlamanın açık bir yolu
yoktur (yalnız `ExitCode` özelliği var; .NET 10.0.15'te bakıldı), o alana yazmak sınıfın özel alanına yansıma ile dokunmak
olurdu. Service Control Manager bildirilen kodu bir Win32 hatası sayar ve Sistem günlüğüne o hatanın sistem metniyle yazar
(olay 7023). Sürecin kodu 4 orada *"The system cannot open the file"* diye okunur ve yöneticiyi olmayan bir dosya sorununa
gönderirdi; bu yüzden düğüm SCM'ye 4'ü değil, metni doğru olan **1067**'yi (ERROR_PROCESS_ABORTED) bildirir. Laboratuvarda
görülen satır (2026-12-08, Windows Server 2025): *"The Yanki service terminated with the following error: The process
terminated unexpectedly."* (7023) ve aynı saniyede, kurtarma eylemi çalıştığı için, **7031**: *"The Yanki service terminated
unexpectedly. It has done this 1 time(s). The following corrective action will be taken in 5000 milliseconds: Restart the
service."* Yani düğümün kendini durdurduğu yerde 7023'ün ardından 7031 de gelir. Ayırt eden 7023'tür: 7023 varsa düğüm
kendini durdurmuştur; 7023 olmadan yalnız 7031/7034 varsa süreç gerçekten çökmüştür (bu laboratuvarda görülmedi) ya da
açılışı başarısız olup 1 ile bitmiştir (Uygulama günlüğünde ör. 3854, aşağıda "Dinleyici portu alınamadığında"). `sc.exe query Yanki` durmuş
serviste `WIN32_EXIT_CODE` alanında 1067 gösterir. Sürecin kendi kodu 4 kalır (komut satırında `yanki serve` ya da süreci izleyen
bir araç onu görür). Satır sebebi söylemez: asıl sebep düğüm logunda olay **3851**'dedir (JSON logda `Fatal`, logging düzeyi Critical; düşen hizmetin ya da
mesh döngüsünün adı) ve aynı metin Uygulama günlüğünde (kaynak `Yanki`, düzeyi Error, olay numarası **3851**) yer alır
(aşağıda "Uygulama günlüğünün olay numaraları"). Kurtarma eylemleri bu durumda çalışır
(hata bayrağı açıkken sıfır olmayan her kod yeter). Yeniden başlatma provası bu satırların gerçek metnini çıktısına yazar.

**Bir döngünün tek bir turunun hatası düğümü durdurmaz (M5).** Düğümün sürekli çalışan döngüleri (süpürücüler, heartbeat'ler,
kuyrukları yazan ve işleyen döngüler) yalnız düğümün durdurulmasıyla biter. Beklenmeyen bir hata, ya da durdurmadan gelmeyen bir
iptal (bir çağrının kendi süre sınırı gibi), başarısız bir turdur: loglanır, döngü olağan aralığını bekler ve sürer. Çoğu döngü
bunu zaten bilinen olayıyla söyler (1104, 1107, 1610, 1617, 3804, 3850, 4306, 5305 …); yalnız bunun için olanlar:

| Olay | Düzey | Anlamı |
|---|---|---|
| 1018 | Error | Bir gerçek zamanlı bağlantının süpürülmesi (`Hello` ve kapanış süreleri) başarısız; ötekiler süpürülür, sonraki tur yine bakar. Dakikada en çok bir satır, bastırılanların sayısıyla |
| 1583 | Warning | Süreç duraklamaları log için okunamadı (yalnız `Yanki:Realtime:InstrumentDumpPath` ayarlıyken) |
| 1621 | Error | Mesh bakımının (bağlantı heartbeat'i, bağlantı zaman aşımı, düzenli yakalama) bir eş için başarısız (satır eşin düğüm kimliğini yazar; `(all)` turun tamamıdır); öteki eşlerin bakımı sürer, sonraki tik yeniden dener. Dakikada en çok bir satır, bastırılanların sayısıyla. Yineleniyorsa düğümün mesh'i sağlıklı değildir: düğümü yeniden başlatın |
| 3806 | Warning | İstemci hata raporları ya da kayıp denetimi satırları beklenmeyen bir hatayla yazılamadı (yalnız hata sınıfı yazılır); sonraki deneme için tutulur |
| 3807 | Warning | Veritabanının, düğümler onun üzerinde son çalıştığından beri yedekten geri yüklendiği anlaşıldı: `/sync` yeni bir `lineage` değeri verir ve her istemci tuttuğu sohbetleri bırakıp yeniden yükler. Küme başına bir kez yazılır (bölüm 7) |
| 3808 | Warning | Veritabanının geri yüklenip yüklenmediği okunamadı; `/sync` bilinen son `lineage` değerini vermeyi sürdürür (ilk okumadan önce hiçbirini). Yeniden denenir; okuma düzelene dek bir kez yazılır |
| 4004 | Warning | Dosya payının bir denetimi beklenmeyen bir hatayla bitti; payın bilinen durumu değişmez, sonraki denetim zamanında çalışır. Dakikada en çok bir satır, bastırılanların sayısıyla |

3851 bir döngünün adıyla yine de görülürse bu beklenmeyen bir durumdur; düğüm logundaki önceki satırla birlikte bildirin.

**Arıza tatbikatı.** Çalışan sağlıklı bir düğümü bilerek düşürmenin tek yolu `Yanki:Operations:FaultDrillAfterSeconds`'tır
(`docs/configuration.md`, M3 seçenekleri): düğüm açıldıktan o kadar saniye sonra bir arka plan hizmeti bilerek hata verir
ve süreç gerçek arızadaki yoldan (aynı gözlemci, olay 3851, süreç kodu 4, SCM'ye 1067) biter; düğüm logunda önce 3852 (açılışta, Warning)
ve 3853 (tatbikat şimdi düşürüyor) görünür. **Normal işletimde asla ayarlanmaz**: ayarlı bir düğüm her açılışından sonra
yeniden düşer (kurtarma eylemleri 5, 10, 30 sn sonra yeniden başlatır; ondan sonraki her düşüşte son eylem, 30 sn sonra
yeniden başlatma, tekrarlanır; sayaç ancak 24 saat hiç düşüş olmazsa sıfırlanır: servis kendiliğinden durmaz, ayar
kaldırılana kadar düşüp yeniden başlar ve her döngünün bir kısmında kapalıdır). `doctor`'ın `config` satırı
ayarlıyken Error verir. Prova `deploy\windows\Invoke-YankiFaultDrill.ps1` ile yapılır (yalnız atılabilir makinede):
değişkeni yalnız durmuş servisin ortamına koyar, servisin 1067 ile bitip yeni bir süreçte yeniden başladığını görür,
değişkeni kaldırır ve istenen durdurmanın 0 ile bittiğini ve yeniden başlatılmadığını denetler. `msi\Test-Msi.ps1
-RehearseService` ve `Test-YankiInstall.ps1` onu çağırır.

**Uygulama günlüğünün olay numaraları (M4).** Düğüm Warning ve üstü satırlarını (503 alan ve kesilen isteklerin Warning istek satırları hariç: onlar yalnız düğüm logundadır, §8), bir de bir Warning'ini kapatan iki Information satırını Uygulama günlüğüne (kaynak `Yanki`)
yazar. Düğümün kendi kodunun bir olay numarası taşıyan satırı orada **aynı numarayla** görünür (3851, 1091, 4000, 4316 …):
bu kılavuzdaki numaralar bir izleme kuralında (System Center, Event Forwarding, `Get-WinEvent -FilterHashtable
@{LogName='Application'; ProviderName='Yanki'; Id=3851}`) kullanılabilir. Hazır olmama için kural 3855'e (hazır değil ya da
düşen denetimler değişti) ve 3856'ya (hâlâ hazır değil, on dakikada bir) yazılır; bir 3855 her zaman hazır olması gereken bir
düğümün hazır olmadığını söyler: açılışın ilk 60 sn'si ve istenen bir durdurmanın boşaltması 3855 yazmaz (3859, yalnız JSON
logda; §10). Kapanış kuralı tek cümledir: bir düğümün Warning 3855'ini o düğümün bir sonraki **3857**'si (hazır,
Information), Warning 4000'ini ve 4003'ünü bir sonraki **4001**'i (pay erişilebilir, Information; §13.2) kapatır. Uygulama günlüğü
Information düzeyinde yalnız bu iki kapanış satırını alır, numarasıyla. Bir süreç kendinden önceki sürecin ne yazdığını
bilemediği için düğüm ikisini her açılışta birer kez yazar (3857 ilk hazır yanıtta; 4001 payın ilk geçen denetiminde,
yalnız pay ayarlıysa ve düğüm `api` ya da `worker` rolündeyse, §13.2), ondan sonra yalnız Warning'lerinin ardından: olağan
bir açılış 3857'yi (pay denetleyen düğümde bir de 4001'i) yazar, Warning yazmaz. Açık bir Warning
varken durdurulan düğümde uyarı bir sonraki açılışın 3857'sine (4000 için 4001'ine) dek açık kalır. Bir dakikalık bekletme
içinde gidip gelen düğüm dakikada en çok bir 3855 yazar; onu düğümün bir sonraki 3857'si kapatır (dakikayı bitiren yoklama
düğümü hazır bulduysa hemen ardından, bulmadıysa düğüm yeniden hazır olunca; §10). Logging düzeyi (`Yanki:Logging:MinimumLevel`)
Information'ın üstüne çekilirse bu iki satır hiçbir yere yazılmaz. Yoklamaların kendisi Uygulama günlüğüne satır yazmaz. Düğümün numaraları 1–49.999 aralığındadır
(bugün hepsi 5.000'in altında). Numarası olmayan satırlar ve çerçevenin, kütüphanelerin satırları (onların küçük
numaraları kütüphaneden kütüphaneye çakışır) 50.000–65.535 aralığında, ileti kalıbından türetilen bir numara alır: aynı
metin her süreçte aynı numarayı alır, hiçbir zaman düğümün bir numarasına denk gelmez. M4'ten önceki sürümler numarayı
ileti kalıbından türetiyordu (laboratuvarda 3851, 62525 olarak görünmüştü): eski bir düğümde kural numarayla değil
kaynak ve metinle yazılır. Düğümün her numarası tek bir olayındır (bir birim testi yeni bir çakışmayı yakalar). M0–M2'den
kalan birkaç ortak numara M4'te ayrıldı: veritabanı göçünün satırları 1001–1005'ten 1094–1098'e, oturum sonunun bağlantı
kapatma satırı 1101'den 1109'a, gelen çerçeve hattının dört satırı 2101 ve 2103–2105'ten 3401–3404'e, aynı hattın
kaldırılmış ayar uyarısı 2111'den 3405'e taşındı; 1000–1017 gerçek zamanlı bağlantının, 1100–1108 teslimatın, 2100–2199
oturumların numaraları olarak kaldı.

---

## 13. Dosya payı (M4)

Yüklenen dosyaların baytları bir SMB/DFS payında, satırları SQL'de durur (`docs/data-model.md` "Dosyalar (M4)"). Pay üçüncü
bir ürün değildir: müşterinin var olan dosya sunucusudur. Yalnız `api` ve `worker` rolündeki düğümler kullanır.

### 13.1 Payın sağlaması gerekenler

- **Ayar**: `Yanki:Files:ShareUnc` (`docs/configuration.md` "`Yanki:Files`"); `Install-Yanki.ps1 -FileShare` onu yazar. Bütün
  `api` ve `worker` düğümleri **aynı** payı görür: bir yüklemenin parçaları farklı düğümlere gidebilir, tamamlama ve tarama
  başka düğümde olabilir.
- **Hizmet hesabının hakları**: kök klasörde ve altında değiştirme (Modify): dosya ve klasör oluşturma, yazma, okuma, silme,
  yeniden adlandırma. Kökü Yankı oluşturmaz; yoksa pay "erişilemez" sayılır. Paylaşım izni ve NTFS izni birlikte bu hakları
  vermelidir.
- **Payı açan sunucu**: Windows Server 2025'te ilk SMB payı (gizli `$` payı da) açılınca Windows dosya sunucusu rol
  hizmetini kurulu işaretler (`FS-FileServer`) ve güvenlik duvarına kurallar ekler: Domain profilinde açık "File and Printer
  Sharing (Restrictive)" kuralları ve her profilde açık "File Server Remote Management" (DCOM, WMI, SMB) kuralları; payı
  kaldırmak bunları geri almaz (laboratuvarda görüldü, `docs/m4-measurements.md` §10.1). Yeni kuralların açıldığı profil
  sunucudan sunucuya değişti (ikinci bir sunucuda Domain yerine Public, `docs/m4-measurements.md` §11.3). Rol hizmetini kaldırmak için Windows önce
  bütün payların kaldırılmasını ister ve "the target server may need to be restarted" der. Pay çoğu kurulumda zaten olan bir
  dosya sunucusundadır; bir sunucuda ilk payı açan yönetici bu değişikliği bilmelidir.
- **Sunucunun gerçek zamanlı koruması ve pay klasörü.** İki düzen de desteklenir; hangisinin seçileceği kurumun güvenlik
  kararıdır ve Yankı ikisinde de doğru davranır:
  - *Pay klasörü gerçek zamanlı taramanın kapsamındaysa* (Windows'ta Defender'ın varsayılanı), zararlı bir yüklemeyi çoğu kez
    dosya sunucusunun koruması Yankı'nın kendi taramasından önce görür: parça yazılıp kapanınca geçici dosyayı algılar, bir
    süre sonra karantinaya alır (laboratuvarda yerel klasörde 7 ms ve 10 sn, `docs/m4-measurements.md` §10.3 (d)). Yankı bunu
    iki biçimde görür ve kaydeder: dosya sistemi bir çağrıyı "dosya virüslü" diye reddederse (Windows'un `ERROR_VIRUS_INFECTED`
    225 ve `ERROR_VIRUS_DELETED` 226 hataları; SMB üzerinden de aynı kodlar gelir) dosya **zararlı** biter: denetim satırı
    `file.harmful` (`cause` `file-system`, `site` reddin olduğu adım), olay 4301 ve 4320 ve admin panelinin zararlı listesi.
    Çok parçalı bir yüklemede ret en sık bir sonraki parçanın açılışında gelir (`site` `part`); o anda henüz ek satırı yoktur,
    Yankı onu o an son hâliyle, zararlı olarak yazar (gönderen, açılışın bildirdiği ad, tür ve boyut; SHA-256 yok, çünkü
    dosyanın bütünü hiç oluşmadı; içerik yok, hiçbir mesaja bağlanamaz) ve dosya zararlı listesinde öteki zararlı dosyalar
    gibi görünür (§14.5). İndirmenin yanıtı başladıktan sonra bir okuma reddedilirse dosya (önizlemede küçük resim) aynı
    yoldan zararlı biter (`site` `download` ya da `preview`) ve bağlantı kesilir: istemci kısalmış gövdeyi bütün dosya sanamaz,
    sonraki istek zararlı dosyanın yanıtını alır. Küçük resim parçasının reddi listede görünmez (küçük resimler listelenmez): yükleme iptal edilir,
    denetim satırı yükleme kimliğiyle yazılır. Karantina dosyayı aldıysa ve pay ulaşılabilir durumdaysa yükleme hemen sona erer, ek **taranamadı (içerik kayboldu)** olur,
    olay 4321 "sunucunun koruma geçmişine bakın" der. Kişi ikisinde de yüklemenin bittiğini görür (`404`, `docs/protocol.md`
    "Tamamlama sırası"), "pay ulaşılamıyor" diye bir saat bekletilmez. Algılamanın kendisi dosya sunucusunun Defender
    günlüğündedir (Operational 1116 ve 1117, koruma geçmişinde bir öğe); bir 4320 ya da 4321 gördüğünüzde aynı anda orada
    arayın.
  - *Pay klasörü gerçek zamanlı taramanın dışında tutulursa*, dosyaya yalnız Yankı'nın kendi taraması (§14) karar verir;
    karar her dosyada `worker` düğümünün AMSI çağrısıyla verilir ve aynı kayıtları bırakır (`cause` `scanner`). Klasörün dışında
    tutulması, payda taranmamış baytların bir süre durması demektir (§13.1 "Kim okuyabilir"). **Dışlama iki yerde gerekir**:
    dosya sunucusunda klasörün yerel yolu ve payı okuyan her `api` ve `worker` düğümünde payın UNC yolu
    (`\\sunucu\pay$`). Yalnız dosya sunucusunda dışlanırsa düğümün kendi gerçek zamanlı koruması, `yanki.exe` dosyayı
    denetim için açınca onu ağ dosyası olarak tarar ve karar yine onundur (`site` `check`, `cause` `file-system`;
    Defender'da "Detection Origin: Network share", süreç `yanki.exe`). Laboratuvarda görüldü (`docs/m4-measurements.md`
    §11.4).
  Gerçek bir UNC payında (laboratuvar, 2026-12-09, `docs/m4-measurements.md` §11.3, §11.4): dosya sunucusunun koruması SMB
  üzerinden yazılan parçayı dosya kapanınca algıladı; parçanın yazması başarılı oldu (204), algılama tamamlamadan birkaç ms
  önceydi ve tamamlama 404 aldı, ek `site` `complete` ile zararlı bitti; karantina 5 sn sonra geldi ve karantinaya öğe girmedi
  (Yankı içeriği önce sildi). Hangi Windows kodunun geldiği o sürümde görünmedi; olay 4320 artık onu kendi alanında
  (`WindowsError`: 225 `ERROR_VIRUS_INFECTED`, 226 `ERROR_VIRUS_DELETED`) adımla birlikte yazar.
- **Kim okuyabilir**: yalnız hizmet hesabı(ları), SYSTEM ve yöneticiler. Payda taranmamış ya da zararlı bulunmuş dosyalar
  durabilir; yetki denetimi uygulamadadır, payda değil. Kullanıcı grupları paya erişmemelidir.
- **Yerleşim** (elle değiştirilmez): `tmp/` süren yüklemelerin geçici dosyaları, `files/{yıl}/{ay}/` tamamlanmış dosyalar,
  `probe/` denetimin birkaç saniyelik dosyaları. Dosya adları kimliktir; kullanıcının verdiği ad payda hiçbir yerde geçmez.
  Geçici ve son dosyalar aynı paydadır, yerine alma sunucu tarafında bir yeniden adlandırmadır.
- **Kapasite**: en çok dosya sınırı (varsayılan 100 MiB) × eşzamanlı yükleme kadar geçici alan, artı tutulan dosyalar,
  artı silinen mesajların bekleme süresindeki (`DeletedContentGraceDays`, 7 gün) dosyaları. Süresi geçen oturumların geçici
  dosyaları açılıştan yaklaşık 25 saat, bağlanmamış yüklemeler tamamlanmadan yedi gün bir saat sonra süpürülür (§13.6).

### 13.2 `doctor`'ın `files-share` satırı ve hazır olma

`yanki doctor` payı iki kimlikle anlatır:

- **Kendi kimliği** (`checkedAs`): `probe/` altında bir dosya oluşturur, yazar, diske boşaltır, yeniden adlandırır, geri okur,
  siler ve süreyi ölçer. Bir adım başarısızsa satır Error'dur ve adımı söyler (`failedStep`: `Root` kök yok ya da erişilemez,
  `Write`, `Flush`, `Rename`, `Read`, `Delete`; bir çağrı sınırını aşınca `Timeout`, aşağıda); 500 ms'den yavaşsa Warning.
- **Hizmetin kimliği** (`serviceIdentity`): `doctor` hizmet hesabıyla çalışamaz (gMSA'yla oturum açılmaz). Çalışan düğüm aynı
  denetimi `Yanki:Files:ShareProbeIntervalSeconds`'ta bir (15 sn) kendi kimliğiyle yapar ve sonucu `file_share_checks`'e yazar
  (sonuç değişince ve en az dakikada bir); `doctor` o satırı okur. Hizmetin son denetimi başarısızsa Error, satır yoksa (hizmet
  M4'ten beri hiç çalışmadı) ya da beş dakikadan eskiyse (hizmet çalışmıyor ya da SQL'e yazamıyor) Warning. Düğüm payın
  gittiğini çoğu kez bir dosya çağrısında öğrenir (olay 4010 ya da 4040; `/readyz` hemen `Degraded` olur). Böyle bir çağrı
  düğümün bildiği durumu "erişilemez"e çevirdiğinde düğüm satırını **o an** yazar (adım `Root`, varsa çağrının hata kodu;
  süresini aşan bir çağrıda adım `Timeout`),
  durum değişiminde bir kez, çağrı başına değil; başarılı bir parçanın yolunda hiçbir şey yapılmaz. Böylece `doctor`, `/readyz`
  503 verirken artık son denetimin eski "OK"unu göstermez (M4'ün laboratuvar kaydında kesintinin 11. saniyesinde göstermişti,
  `docs/m4-measurements.md` §11.3, §11.6). Payın geri geldiğini yine yalnız denetim söyler: bir sonraki geçen denetim satırı
  "erişilebilir"e çevirir (denetim, satırın söylediğinden farklı bir sonuç bulduğunda satırı her zaman yazar).

**Pay düşünce sohbet sürer** (çıkış kriteri 10). Düğümün kendi denetimi başarısız olunca düğüm logu olay **4000**'i
(Warning) yazar (bir dosya çağrısı payı erişilemez bulunca çağrının satırı 4010 ya da 4040'tır, süresini aşan bir çağrı ayrıca
**4003**'ü yazar; 4000 sonraki denetimde gelir); `/readyz` 200 döner ve `files-share` girdisi `Degraded` olur
(yük dengeleyici düğümü havuzda tutar), yükleme ve indirme uçları 503 verir. Mesajlaşma, `/sync`, arama ve geri kalan her şey
paya bakmaz. Pay erişilemezken bir denetim geçince olay **4001** (Information; 4000'i kapattığı için Uygulama günlüğüne de
yazılır, §12.5) yazılır ve dosya uçları yeniden çalışır; 4001 sürecin ilk geçen denetiminde de bir kez yazılır (önceki bir
sürecin açık bıraktığı 4000'i kapatır; bir 4000'i ya da 4003'ü o düğümün bir sonraki 4001'i kapatır). Bir denetim
`ShareProbeTimeoutSeconds`'tan (5 sn) uzun sürerse de pay erişilemez sayılır. Denetimin SQL'e yazılamaması olay **4002**'dir;
düğümün davranışını değiştirmez. Pay ayarlanmamışsa dosyalar o düğümde kapalıdır, `/readyz` sağlıklıdır, `doctor` Warning
verir; o düğümde `files-scanner` satırı da en çok Warning'dir (tarayacak dosya yoktur, §14.4).

**Yanıt vermeyen dosya sunucusu.** Susan bir sunucuda SMB bir dosya çağrısını kendi süresince bekletir (laboratuvar,
2026-12-13: indirme açılışı 30–33 sn, yükleme açılışı 18,6 sn, parçanın yazması 16,6 sn; `docs/m4-measurements.md` §12.2).
Bu yüzden düğümün paya giden her eşzamanlı dosya sistemi çağrısı (oluşturma, açma, bilgi, yerine alma, silme, listeleme,
diske boşaltma, kapatma) isteğin iş parçacığında değil, deponun **kendi işçilerinde** koşar; isteklerin işçi sayısı
`Yanki:Files:ShareCallWorkers`'tır (64). Payın denetimi (düğümün 15 sn'lik denetimi ve `doctor`'ınki) bu sınırın dışında
**kendi işçisinde** koşar: isteklerin dolu kuyruğu bir denetimi ne geciktirir ne düşürür; denetim payı ölçer, kuyruğu değil.
Açık bir dosyada okuma ve yazma iş parçacığı tutmayan G/Ç olarak istenir, her çağrı
en çok 1 MiB; G/Ç'yi **başlatan çağrı da** isteğin iş parçacığında değil, deponun üçüncü işçi yolunda, **G/Ç yolunda**
yapılır (denetimin kendi dosyalarınınki denetimin işçisinde). Yani deponun üç yolu vardır: isteklerin işçileri (açma,
boşaltma, kapatma ve öteki çağrılar; `ShareCallWorkers` kadar), G/Ç yolu (yalnız okuma ve yazmayı başlatır; yine
`ShareCallWorkers` kadar, böylece bir okuma ya da yazma hiçbir zaman bir boşaltmanın arkasında beklemez) ve denetimin
işçisi (bir). Susan bir sunucunun tutabileceği iş parçacığı en çok `2 × ShareCallWorkers + 1`'dir (varsayılanla 129).
Windows, dosyayı uzatan bir yazmayı (her parça geçici nesneyi uzatır) iş parçacığı
tutmayacak biçimde açılmış bir dosyada da eşzamanlı tamamlayabilir. Laboratuvarın tek SMB sunucusunda (2026-12-13, Windows
Server 2025, `docs/m4-measurements.md` §15.2) hiçbir okuma ya da yazma çağrının içinde tamamlanmadı, ama G/Ç'yi **başlatan
çağrı** bloklanabildi: sağlıklı payda dosyayı uzatan 1 MiB'lık yazmanınki boşta yaklaşık 1 ms, yük altında ortanca 33–36 ms
(en çok 115 ms) sürdü; bağlantısı kopan susan sunucuda, sessizlikten önce açılmış bir dosyada ilk uzatan yazmayı ve okumaları
başlatan çağrılar 16,5–33 sn bloklandı (üzerine yazma hemen beklemeye geçti). Bu sonucu değiştirmez: G/Ç beklemeye geçerse işçi hemen serbest kalır ve tamamlanma iş
parçacığı tutmadan beklenir; çağrı eşzamanlı takılırsa takılan isteğin değil G/Ç yolunun iş parçacığıdır, yani öteki çağrılar
gibi yolun sınırına ve `workers_in_use{lane=io}`'ya sayılır, sınırda 503 verdirir ve payı işaretler (başlatma ile tamamlanma birlikte
tek bir sınırın içindedir). Boş işçi bulamayan bir okuma ya da yazma payı işaretlemez ve dosyayı bozuk saymaz; sınırı aşan
bir okuma ya da yazmadan sonra o dosyaya bir daha dokunulmaz. Sınırı aşan bir yazma, isteğe 503 verildikten sonra da
payda tamamlanabilir (parça yinelenebilir, kuralları değişmez). Bu makinede, başlatan çağrıyı yapay olarak eşzamanlı
bekleten bir depoyla gösterildi (`m4-share-writes`; 200 dosya isteği, 10 sn sessizlik, 2 sn sınır; aynı makine, sayılar
tanı amaçlıdır; `docs/m4-measurements.md` §17.3). Okuma ve yazma isteklerin işçilerinde başlatılırken (iki koşu): 50 ve 63 okuma ya da yazma başlatırken
takıldı, hepsi işçide, hiçbiri havuzda; sohbetin onayı en çok 1,9 ve 3,3 ms, her dosya isteği 503'ünü en geç 2,05 ve
2,08 sn'de aldı, pay tarafından tutulan iş parçacığı en çok 65. Ayrı G/Ç yoluyla (2026-12-13, bir koşu): 64 yazma
başlatırken takıldı, hepsi G/Ç yolunda, hiçbiri havuzda; pay tarafından tutulan iş parçacığı en çok 129 (64 istek işçisi,
64 G/Ç işçisi, denetiminki; sınır `2 × 64 + 1`); sohbetin onayı en çok 2,3 ms, hazır olma ucu en çok 3,7 ms, her dosya
isteği 503'ünü en geç 2,06 sn'de aldı, düğüm kendiliğinden toparlandı. Aynı sınama okuma ve yazmayı isteğin iş
parçacığında başlatan yapıda (`m4-share-writes`'tan önce) düşer: aynı gün 32 yazma havuzun iş parçacığını tuttu, sohbetin
onayı ve hazır olma ucu 6,6 sn'ye çıktı, havuz kuyruğu 296 oldu, parçalar yanıtlarını 10 sn sonra aldı (bir önceki
denemede 45 yazma, 8,7 sn, kuyruk 263).
**Gerçek bir SMB sunucusunda, çok istekle** (laboratuvar, 2026-12-13, tek düğüm, 200 istemci yüklerken iki sessizlik;
`docs/m4-measurements.md` §15.4; sessizlik, düğümde Windows'un pay sunucusuna giden bağlantıları düşürmesine yol açan bir engel
kuralıdır; dosya sunucusu ayrı bir makine değil, veritabanı sunucusuyla aynı makineydi; hizmet LocalSystem olarak koştu.
Gösterilmeyenlerden bazıları (tam liste §15.6): açık bir oturumda yanıt vermeyi bırakan sunucu, DFS, çok kanallı SMB, ayrı bir dosya sunucusu
makinesi, başka Windows ve SMB sürümleri, yavaş bir bağlantı, birden çok düğüm): sınırı aşan ilk çağrı sessizliğin 4,8 ve 4,9. saniyesinde 4003'ü yazdı, yoldaki 196 parçanın
185'i en geç 6,0 sn'de 503 aldı, yazması bitmiş 11'i 204 aldı (§15.4), her sessizlikte başlayan 2.200'ü aşkın dosya isteğinin hiçbiri 1 sn sürmedi; depo SMB'nin kendi
süresince (yaklaşık 34 sn) sınırı kadar, 64 + 64 + 1 iş parçacığı tuttu (ölçer); yığınlarda G/Ç yolunun 64'ü yazmayı başlatırken,
isteklerin yolundan 37–41'i tutamaç kapatırken bloklanmış görüldü, öteki 23'ün beklediği çağrı görülmedi. Havuzun iş
parçacığı sayısı 3–6'da, kuyruğu ortanca 0'da kaldı ve yığınların anlık görüntülerinde hiçbir havuz iş parçacığı paya giden bir
çağrıda görülmedi; sohbetin onayı
sessizlikte ortanca 2,3 ms, düğüm kendiliğinden döndü. Gövdesi akan indirmeler 503 değil, bağlantının kesilmesini aldı (§13.3).
Her çağrının bir **sınırı** vardır, denetimin kendi zaman aşımı (`ShareProbeTimeoutSeconds`, 5 sn):

- Sınırı aşan ilk çağrı isteğe **o an** 503 verdirir ve payı **o an** erişilemez yapar: düğüm `file_share_checks` satırını
  hemen yazar (`failedStep: Timeout`), olay **4003** (Warning) hangi çağrının aştığını söyler (durum değişiminde bir kez).
  Sonraki istekler paya dokunmadan 503'ü hemen alır.
- **"Boş işçi yok" hiçbir zaman pay hakkında bir kanıt değildir.** Boş işçi bulamayan bir istek çağrısı iş parçacığı
  tutmadan en çok aynı süre bekler, sonra 503 alır; payı işaretlemez, olay yazmaz (paya sorulmadı). Denetimin işçisi
  yalnız önceki bir denetimin sınırı aşıp hâlâ dönmeyen çağrısı (ya da o çağrının arkasında bekleyen tanıtıcı kapatması)
  tutuyorsa dolu olur (pay o an zaten erişilemez sayılmıştır); denetim kendi kapatmalarını da sınırı içinde bekler, pay
  erişilemez sayılırken bile arka plana bırakmaz, yani işçisini sayılmayan bir işle meşgul etmez. İşçi doluyken sonraki
  denetim kuyrukta beklemez, paya dokunmaz ve "çalışamadı" der: düğüm durumu, olayları ve `file_share_checks` satırını
  olduğu gibi bırakır, `doctor` aynı durumda Warning verir ("tekrar çalıştırın"). Denetimin kendi kapatması sınırı aşarsa
  o denetim zaman aşımı (`Timeout`) bildirir: susan payla kendisi karşılaşmıştır. Yani paya
  dokunan bir istek susan bir sunucuda en çok iki sınır (5 + 5 sn) bekler, düğüm kesintiyi denetimden önce, ilk aşan
  çağrıda öğrenir.
- Susan sunucu en çok iki yolun işçileri (her biri `ShareCallWorkers` kadar), artı denetimin işçisi, iş parçacığı tutar
  (varsayılanla 129), iş parçacığı havuzundan hiçbirini. Bloklanmış çağrı dosya
  sistemi dönene kadar işçisinde kalır; geç dönen sonucu atılır: geç açılan dosya kapatılır, geç gelen bir hata payı
  yeniden işaretlemez (arada bir denetim payı erişilebilir bulmuş olabilir). Pay yalnız bir denetim geçince erişilebilir
  olur, bir çağrı onu hiçbir zaman erişilebilir yapmaz.
- Pay bilinen kesintideyken dosyanın kapatılması beklenmez (yoldaki parçanın §12.2'deki ikinci SMB beklemesi yoktur).
- **Yavaş ama yaşayan pay:** 1 MiB'lık bir okuma ya da yazma veya bir parçanın (8 MiB) diske boşaltılması 5 sn'yi aşarsa
  pay erişilemez sayılır; yani düğümle dosya sunucusu arasında saniyede yaklaşık 1,6 MiB'tan yavaş bir bağlantı (diske
  boşaltma, istemci önbelleği parçanın tamamını tutmuşsa) susan bir sunucu gibi görünür. Böyle bir bağlantıda
  `ShareProbeTimeoutSeconds` büyütülür (sınır onunla birlikte büyür).
- İşçi sayısının sağlıklı paydaki bedeli (bu makinede yerel klasörle ölçüldü; koşulları ve sayıları
  `docs/m4-measurements.md` §17.4): bir açma ya da kapatma işçiye geçerken
  yaklaşık 20 µs ekler (açma+kapatma 21–32 µs'ten 60–62 µs'e), aynı anda gelen 200 açma+kapatma 4–7 ms yerine 6–9 ms'de
  biter; 100 MiB'lık yükleme ve indirmenin uçtan uca süresi ölçüm saçılımının içinde değişmedi. Okuma ve yazmanın G/Ç
  yolunda başlatılması (`m4-share-writes`; 2026-12-13, dosya önbelleğinden, boşta bir depoda, önce ve sonra altışar koşu,
  aynı oturumda iki turda): 1 MiB'lık okuma 52–106 µs'ten 67–124 µs'e (ortanca yaklaşık 72'den 89 µs'e, bir geçiş), var
  olan baytların üzerine 1 MiB'lık yazma 99–113 µs'ten 80–144 µs'e (ortanca yaklaşık 105'ten 128 µs'e: altı koşunun beşi
  önceki her koşudan yavaş), dosyayı uzatan 1 MiB'lık yazma 304–339 µs'ten
  318–420 µs'e (ortanca 318'den 350 µs'e); 100 MiB'lık yükleme 178–336 ms'ye karşı 189–342 ms, indirme 104–158 ms'ye
  karşı 86–167 ms (ilk koşular her iki yanda en yavaşı), yani uçtan uca saçılımın içinde. **Okuyucunun önden okuması:**
  okuyucu son çağrısının baytlarını tutar ve sıralı okumada çağrısını iki katına, en çok **256 KiB**'a çıkarır (aralık
  okuması yalnız istediğini getirir); açık bir indirme okumaları arasında en çok 256 KiB (ya da kendi okuması daha
  büyükse o kadar, en çok 1 MiB) tutar, indirme ucunun 64 KiB'lık kopyasıyla 100 MiB'lık indirme yaklaşık 400 geçiş
  yapar. Önden okuma bunu hak ettiği için kaldı (aynı gün, ikişer ya da üçer koşu): kapalıyken (her okuma istediğini
  getirir) 100 MiB'lık indirme boşta 120–183 ms, 256 KiB'la 86–167 ms (ortanca yaklaşık 138'e karşı 116 ms), aşağıdaki yan
  yükte 50 istemciyle saniyede 2.327–2.507 MiB'a karşı 3.181–3.451 MiB (200 istemcide fark saçılımın içinde). 1 MiB'lık
  pencere boşta 90–102 ms, yan yükte 50 istemciyle 5.326–6.094 MiB/s, 200 istemciyle 392–402 / 164–177 MiB/s verdi;
  açık indirme başına dört kat bellek tuttuğu için alınmadı (yüzlerce indirme aynı anda yüzlerce MiB tutardı). Uzun çağrı bir parçanın
  diske boşaltılmasıdır (parça başına bir; SMB'de yüzlerce milisaniye sürebilir): işçiler aynı anda en çok işçi sayısı
  kadar boşaltma taşır, yani saniyede yaklaşık işçi sayısı ÷ boşaltma süresi kadar parça (64 işçi, 500 ms: 128 parça/sn;
  çıkış kriterinin 8. satırının yükü saniyede yaklaşık on altı 8 MiB parçadır). **Varsayılan 64**, çünkü sınır fırtınada
  iş parçacığını sınırlamak içindir, sağlıklı payı kısmak için değil: susan bir sunucunun tuttuğu 64 iş parçacığı düğüme
  fark edilir bir şey ödetmez, sağlıklı ama yoğun bir payın işçi yokluğundan reddettiği parça ise kişiye yüklemesini
  ödetir. Bu makinede ölçüldü (2026-12-13, yerel klasör, her boşaltmaya, denetiminkine de, 200 ya da 500 ms eklenerek;
  istemciler oluşturma, açma, 1 MiB yazma, boşaltma, kapatma, silmeyi 15 sn arka arkaya yapar, yanında saniyede bir
  denetim; `ShareFlushLoadTests`, `YANKI_FILES_MEASURE=1`):

  | İstemci | Boşaltma | Denetimler (15'i de geçti) | Parça p50 / p99 | İşçi yokluğundan 503 | Depo iş parçacığı en çok |
  |---|---|---|---|---|---|
  | 50 | +200 ms | 208–238 ms | 233 / 266 ms | 0 | 51 + 1 |
  | 50 | +500 ms | 507–530 ms | 516 / 546 ms | 0 | 51 + 1 |
  | 200 | +200 ms | 208–224 ms | 671 / 984 ms | 0 | 64 + 1 |
  | 200 | +500 ms | 516–526 ms | 1.574 / 2.606 ms | 0 | 64 + 1 |

  **Yanında indirme ve büyük parçalarla** (`m4-share-writes`, `YANKI_FLUSH_SIDE=1`): aynı yükün yanında art arda
  100 MiB'lık indirmeler (64 KiB'lık okumalar) ve 8 MiB'lık parça yazan iki istemci. Okuma ve yazma isteklerin işçilerinde
  başlatıldığında açmalar ve boşaltmalarla aynı sırada beklerdi; 200 istemcide indirme saniyede 357–389 / 136–143 MiB'tan
  0,8 / 0,3 MiB'a inmiş, 8 MiB'lık parçanın ortancası iki katına çıkmıştı. Ayrı G/Ç yoluyla, okuma ve yazmayı isteğin iş
  parçacığında başlatan yapıyla (önce) karşılaştırma, aynı oturumda (2026-12-13, dosya önbelleğinden, işlemci 0–23; 50
  istemcili satırlar ikişer, 200 istemcili satırlar beşer koşu; sayılar tanı amaçlıdır; indirme MiB/s, parça ortancası ms):

  | İstemci | Boşaltma | Yazma gecikmesi | İndirme önce | İndirme sonra | 8 MiB parça önce | 8 MiB parça sonra |
  |---|---|---|---|---|---|---|
  | 50 | +200 ms | 0 | 1.797–2.637 | 3.181–3.208 | 219 | 220–223 |
  | 50 | +500 ms | 0 | 2.448–2.813 | 3.336–3.451 | 518–521 | 517–539 |
  | 200 | +200 ms | 0 | 359–394 | 385–419 | 701–727 | 708–789 |
  | 200 | +500 ms | 0 | 148–157 | 146–164 | 1.571–1.648 | 1.563–2.266 (ortanca 1.630) |
  | 50 | +200 ms | 10 ms | 2.302–2.476 | 3.113–3.131 | 338 | 342–347 |
  | 50 | +500 ms | 10 ms | 2.553–2.764 | 3.352–3.365 | 639 | 642–652 |
  | 200 | +200 ms | 10 ms | 271–309 | 270–320 | 773–1.117 (ortanca 1.056) | 984–1.314 (ortanca 1.181) |
  | 200 | +500 ms | 10 ms | 119–133 | 115–131 | 1.677–2.232 (ortanca 1.820) | 2.119–3.301 (ortanca 3.254) |

  Bütün koşularda 15 denetimin 15'i geçti (en çok 582 ms, sınır 5 sn), hiçbir istek, indirme ya da parça işçi yokluğundan
  503 almadı, başka hata olmadı; depo iş parçacığı en çok 64 + 64 + 1. "10 ms" satırlarında her yazma (denetiminki de)
  başlatan iş parçacığını 10 ms eşzamanlı tutar (sağlıklı bir payın eşzamanlı tamamladığı yazma): önce bu yazmaların hepsi
  havuzun iş parçacığındaydı, sonra hepsi G/Ç yolunda (denetiminkiler denetimin işçisinde), hiçbiri havuzda. Tek kaçan
  satır son satırın 8 MiB parçasıdır (ortanca %79 yavaş): parçanın sekiz eşzamanlı 10 ms'lik yazması artık aynı dalgadaki
  istemcilerin yazmalarıyla G/Ç yolunun sırasını paylaşır ve parça boşaltma sırasına biraz geç girer; 500 ms'lik
  boşaltmalarla 200 istemci dalgalar halinde ilerlediği için bu, parçayı bir sonraki dalgaya kaydırır (koşuların
  ortancaları kümelenir: önce 1,7–1,8 ve 2,1–2,2 sn, sonra 2,1–2,2 ve 3,2–3,3 sn). Gecikmesiz aynı satır kaçmaz (tek
  koşudaki 2.266 ms dışında). Ayarlanmadı; liderin kararı. 10 ms bir varsayımdır: laboratuvarın gerçek payında, yük altında
  (düğümün işlemcisi doymuşken), dosyayı uzatan yazmayı başlatan çağrı ortanca 33–36 ms (en çok 115 ms) sürdü
  (`docs/m4-measurements.md` §15.2) ve deponun o gecikmedeki bedeli ölçülmedi. Bu bölümdeki yerel ölçümlerin koşulları ve
  günlükten okunan sayıları `docs/m4-measurements.md` §17'dedir.
  **Gerçek bir SMB payında** (laboratuvar, 2026-12-13, 100 yükleyen ve 100 indiren istemci, düğüm iki işlemcili ve yükün
  sınırı oydu; `docs/m4-measurements.md` §15.3): 8 MiB'lık boşaltma boşta yaklaşık 6 ms, bu yük altında ortanca 10–68 ms, en
  çok 205 ms sürdü (tablonun +200 ms satırının altında); denetimlerin hepsi geçti (ortanca 1,3 sn, en çok 2,6 sn), işçi yokluğundan 503 yoktu,
  G/Ç yolu sınırına (64) değdi, istekler yolu en çok 45.

  Denetimin süresi yalnız kendi boşaltmasıdır, istek sayısından bağımsızdır (eski düzende, 16 işçi ve ortak sırayla, 200
  istemci ve 500 ms'de her denetim düşmüş, 38 istek işçi yokluğundan 503 almıştı). **Ne zaman değiştirilir:** sağlıklı ama
  yoğun bir payda istekler işçi yokluğundan 503 alıyorsa (yükleme ya da indirme 503 verirken `/readyz`'de `files-share`
  sağlıklı, olay 4000 ya da 4003 yok, `yanki.files.share.workers_in_use`'ın `lane=requests` ya da `lane=io` değeri
  sınırda) büyütülür (en çok 256; iki yol birlikte büyür, susan sunucunun tutabileceği iş parçacığı da iki katı artı bir
  olur); küçültmek yalnız susan bir sunucunun tutacağı iş parçacığını azaltır ve yoğun payda 503'ü erken getirir.

**Sessizlikte ne okunur** (hata ayıklayıcı olmadan, düğümün süreci dışından, saniyelik): .NET'in kendi ölçerleri
`System.Runtime`'da iş parçacığı havuzunun iş parçacıkları (`dotnet.thread_pool.thread.count`) ve kuyruğu
(`dotnet.thread_pool.queue.length`); deponun işçileri `Yanki.Files` ölçerinde `yanki.files.share.workers_in_use` (anlık değer,
`lane`: `requests` en çok `ShareCallWorkers`, `io` okuma ve yazmayı başlatan G/Ç yolu, en çok yine `ShareCallWorkers`,
`check` denetimin işçisi, 0 ya da 1). Üçü de `dotnet-counters`'ın kullandığı
EventPipe sağlayıcısıyla okunur (laboratuvar kaydının ölçüm aracı, `docs/m4-measurements.md`). Dakikalık serilerde (§12.1)
yalnız havuzun kuyruğu vardır (`threadpool.queue_length`). Susan bir sunucuda `requests` sınıra çıkar (yolda yazması olan parçalar varsa `io` da). Havuzun iş
parçacığı sayısının sessizliğin başında artması tek başına bir şey kanıtlamaz: aynı anda gelen yüzlerce istek havuzu
kendisi büyütür. Yerelde 200 isteklik 20 sn'lik koşuda havuz sessizlikten önce 11, sessizliğin ilk örneğinde 44 iş
parçacığıydı ve hiçbir pay çağrısı havuzun iş parçacığında beklemiyordu; 10 sn'lik
koşuda 41'den 44'e çıktı (bu artışın bir kısmı testin aynı süreçteki HTTP istemcilerinden de gelebilir). Havuz boşta kalan
iş parçacıklarını da hemen bırakmaz: 20 sn'lik koşuda istekler 503'lerini aldıktan sonra sessizlik sürerken sayı 44'te
kaldı, kuyruk en çok 4'tü. Bir çağrının isteğin iş parçacığını tuttuğunun (yapı gereği olmamalı; laboratuvar yine de
bakar) işareti sayının kendisi değil, istekler 503'lerini aldıktan sonra sessizlik sürerken **kuyruğun boşalmaması ve sayının saniye
saniye artmaya devam etmesidir** (havuz aç kaldığında iş parçacığı ekler). Laboratuvar karşılaştırma için aynı istek
dalgasını önce sağlıklı bir paya gönderip havuzun sayısını ve kuyruğunu aynı biçimde okur; sessizlikteki okumayı o
koşuyla karşılaştırır.

Yerelde gösterildi (2026-12-13, tek düğüm, gerçek SQL, yerel klasör deponun kendi çağrılarında susan bir SMB sunucusu gibi
bekletilerek, `ShareSilenceTests`): 20 sn'lik sessizliğe aynı anda 50 ve 200 dosya isteği (indirme açılışı, yükleme açılışı,
yoldaki parça) girince, bu değişiklikten önce sohbetin gönderim onayı en çok 10,5 ve 16,4 sn, `/readyz` en çok 8,0 ve 13,3 sn
sürdü, havuzun kuyruğu 50 ve 157'ye çıktı ve dosya istekleri sessizlik bitene kadar (18–20 sn) bekledi; sonra onay en çok 2 ve
23 ms, `/readyz` en çok 1,2 ms, kuyruk en çok 4, her dosya isteği 5,0–5,1 sn'de 503 aldı ve depo en çok 16 iş parçacığı tuttu.
64 işçiyle aynı 200 istek: gönderim onayı en çok 2,6 ms, `/readyz` en çok 3,6 ms, havuzun kuyruğu en çok 4, her dosya isteği
5,03–5,07 sn'de 503, susan sunucu en çok 65 iş parçacığı tuttu (64 istek işçisi ve denetimin işçisi), hiçbiri havuzdan
değildi; düğüm kendiliğinden döndü (koşulları ve sayıları `docs/m4-measurements.md` §17.2). Laboratuvarda gerçek bir SMB
sunucusuyla 200 istemcilik yük altında iki kez tekrarlandı (yukarıda "Gerçek bir SMB sunucusunda, çok istekle";
`docs/m4-measurements.md` §15.4).

`doctor`'ın kendi kimliğiyle denetimi de aynı depodan, denetimin kendi işçisinde geçer: her çağrısı aynı sınırla koşar,
susan bir sunucuda en geç bir sınırda `Timeout` der (işçisi boştadır; bu değişiklikten önce sınırsızdı; laboratuvarda
7–10 sn bekleyip `Root` demişti). Sınırı aşan bir
denetim, düğümünki de, bıraktığı denetim nesnesini silmeye uğraşmaz (susan payda her silme bir sınır daha bekler ve bir işçiyi
SMB'nin süresince tutardı); `probe/` altında kalan 4 KiB'lık nesne zararsızdır. `doctor` kendi sürecinde koşar ama düğümün log
klasörüne yazar; bulduğunu **yalnız kendi satırında** söyler: sınırı aşan çağrısı satırda `failedStep: Timeout` olur, düğümün
olayı 4003'ü yazmaz (laboratuvarda bir kesinti sırasında çalıştırılan `doctor` ikinci bir 4003 yazmıştı,
`docs/m4-measurements.md` §15.7). 4000, 4001 ve 4002'yi yalnız düğümün kendi denetimi yazar; `doctor` onu başlatmaz.

### 13.3 Pay kesintisinde ne olur

- Süren yüklemeler 503 alır; kaydedilmiş parçalar SQL'dedir, pay dönünce yükleme kaldığı yerden sürer. Yanıt vermeyen bir
  sunucuda o anda paya dokunan istek 503'ü en çok iki çağrı sınırında (5 + 5 sn) alır, düğüm kesintiyi öğrendikten sonra
  hemen (§13.2, "Yanıt vermeyen dosya sunucusu"). İstemci kesinti boyunca
  dosya baytı göndermez (`docs/protocol.md` "Yükleme (T8)", **Pay beklerken**): ilk 503'ü almış parça bir kez gitmiştir; sonra
  bekleyen her yükleme geri çekilmenin aralığında yüklemenin durumunu sorar: aralık yaklaşık 1 sn'den başlar, her soruda iki
  katına çıkar, azami aralığa (30 sn ±%20) varır ve orada kalır; bir parça ya da tamamlama geçince yeniden kısadan başlar.
  Kesinti dosya seçilmeden önce başladıysa istemci yalnız yükleme açma isteğini (küçük JSON, dosya baytı yok) 503 aldıkça aynı
  katlanan aralıkla yineler (`docs/protocol.md`, "Pay beklerken" ve hata tablosunun 503 satırı). Kural budur (liderin kararı,
  2026-12-09; laboratuvarda durum okumaları ve açma istekleri arasında 1,6, 3,8, 8, 18 sn, sonra 30 sn ±%20 görüldü,
  `docs/m4-measurements.md` §11.3): soru iki tarafa da parça baytı ödetmez, birkaç saniyelik bir kesinti kişiye birkaç saniyede
  döner, uzun bir kesinti yarım dakikada bir küçük istektir. Bu soru düğümde her
  zamanki tek SQL okumasıdır ve düğümün bildiği pay durumuyla yanıtlanır, paya bakmaz. Pay dönünce düğüm bunu çoğu kez bir denetim
  aralığında (§13.2) öğrenir. Yanıt vermeyen bir sunucu geri geldiğinde daha uzun sürebilir: denetimin çağrıları kendi
  işçisinde ve sınırla koşar, istek çağrıları onu tutamaz; ama önceki bir denetimin sınırı aşan çağrısı o işçide hâlâ
  bloklanmışsa sonraki denetimler çalışamaz (durumu değiştirmezler, pay erişilemez kalır), ta ki o çağrı dönene kadar
  (sınırı SMB'nin kendi zaman aşımıdır, `ShareProbeTimeoutSeconds` değil), sonra en çok bir denetim aralığı
  daha (bu değişiklikten önceki laboratuvar turu, 2026-12-13: 5,0 ve 26,5 sn, `docs/m4-measurements.md` §12.2). Bloklanmış
  bir denetim olmadan da sunucu döndükten sonraki ilk denetim geçmeyebilir, büyük olasılıkla SMB istemcisi sunucuya henüz
  yeniden bağlanmadığı için (laboratuvarda açık tutamaklar kural kalktıktan 19 ve 39 sn sonra yeniden bağlandı,
  `docs/m4-measurements.md` §15.2); düğüm dönüşü ondan sonraki ilk geçen denetimde öğrenir. Laboratuvarın çok istekli
  turunda denetimin işçisi boştaydı: bir koşuda kural kalktıktan 0,1 sn sonraki denetim geçmedi ve dönüş bir aralık sonra
  (15,1 sn) öğrenildi, ötekinde 10,9 sn sonraki denetim de geçmedi ve dönüş 25,9 sn sürdü (§15.4). Geçmeyen denetimin adımı,
  durum değişmediği için logda yazmaz. İstemci de bir bekleme aralığında (uzun kesintide en çok 30 sn; pay yeni gidip geldiyse en çok
  16 aralıkta); parça o zaman bir kez daha gider. Üç saatlik bir kesintide
  bekleyen bir 8 MiB parça için: istemci parçayı bir kez (8 MiB) ve yaklaşık 360 durum isteği gönderir (her biri yalnız
  başlıklar), düğüm yaklaşık 360 küçük JSON yanıtı ve 360 SQL okuması öder; parçanın gövdesini her aralıkta yeniden okuyup özetlemez.
- İndirme ve önizleme 503 alır; kullanıcı mesajı ve dosyanın adını görmeye devam eder, dosya pay dönünce iner. Yanıtının
  gövdesi akmakta olan bir indirme 503 alamaz: okuması sınırı aşınca bağlantısı kesilir ve istemci yarıda kalmış bir aktarım
  görür (laboratuvarda sessizliğin başında yoldaki 100 indirmenin hepsi 4,9–5,4. saniyede kesildi, `docs/m4-measurements.md`
  §15.4). Düğüm bilinen bir kesintiyi yakalanmamış kural dışı durum olarak yazmaz: kesilen indirme ya da önizleme, 503'lerle
  aynı oran sınırının arkasından olay **4040** ile sayılır (iki uç birlikte saniyede en çok bir satır, `Outcome: connection
  cut`; yazılmayanlar bir sonraki satırın `Suppressed` sayısındadır), yığın yazılmaz (bu değişiklikten önce indirme başına
  yığınlı iki Error ve bir Warning, sessizlik başına 300 satır, `docs/m4-measurements.md` §15.7). Kesilen isteğin istek
  satırı **Warning**'dir, durumu gönderilmiş olandır (`StatusCode: 200`) ve kesildiğini ve nedenini söyleyen bir özellik
  taşır: `ResponseCut: "file share unavailable"`; bu özellik yalnız düğümün bilerek kestiği yanıtlarda bulunur. Bu satır
  yalnız düğüm logundadır (aşağıda). İlk okuması
  sınırı aşan, yani gövdesi henüz başlamamış indirme 503 alır. Payın "erişilemez" dışındaki bir hatası eskisi gibi
  yığınıyla Error yazar (istek satırı da Error'dır ve kesildi işareti taşımaz). 503 yetki ve
  durum denetiminden sonra verilir: üye olmayan yine 404, indirilemeyen durumdaki dosya yine 409 alır.
- **İstek satırlarının düzeyi** (bütün uçlar için, yalnız dosya uçları değil): `503` alan bir isteğin satırı **Warning**'dir:
  düğümün bilerek verdiği "sonra deneyin" yanıtıdır (pay ya da SQL erişilemiyor, oturum araması geçici olarak yapılamıyor,
  giriş için dizin ya da veritabanı yok, hazır arama düğümü yok, güncelleme paketinin akış yuvaları dolu (olay 1091, tür
  `update_streams_busy`, §15.6), istemci hata kuyruğu dolu). `500` ve 503 dışındaki her 5xx
  ile yakalanmamış bir kural dışı durumla biten her istek (istek önceden 503 koymuş olsa da) **Error**'dır. Bilerek kesilen
  yanıt (yukarıda) Warning'dir; geri kalan her istek Information'dır. `/healthz` ve `/readyz`'in satırları ne yanıtlarsa
  yanıtlasınlar Warning ve üstünde yazılmaz (§10).
- **503 alan ve kesilen isteklerin satırları yalnız düğüm logundadır** (§8). Uygulama günlüğüne gitmezler: istek başına
  birer satırdırlar ve hiçbir oran sınırının arkasında değildirler (laboratuvarda bir kesinti 2.600 isteğe 503 verdi;
  bir sessizliğin başında yoldaki 100 indirme kesildi). Bir kesintiyi Uygulama günlüğünde yanıtı veren yerin kendi satırı
  anlatır: dosya uçlarında payın kesintisi için **4040** ve SQL'in kesintisi için **1091** (ikisi de oran sınırlı, saniyede en
  çok bir satır), payın durumu için 4000/4003 ve onları kapatan 4001 (§13.2), girişlerde 2404, 2407, 2415, 2417 (aşağıda),
  oturum aramasında 2109. Girişlerin ve oturum aramasının bu satırları oran sınırlı **değildir**: başarısız olan her giriş ya
  da her oturum araması bir satır yazar (2109 için önbellekte bulunmayan her kimlikli istek), yani bir SQL ya da dizin
  kesintisinde bunlar istek başına bir kayıttır. 503 dışındaki 5xx'lerin ve yakalanmamış kural dışı durumların istek satırları Uygulama günlüğüne
  eskisi gibi gider.
- **Beklenmeyen bir kural dışı durum yakalandığı yerde de Error'dır.** Geniş bir küme yakalayıp 503 veren üç yer 503'lerini
  korur (kapalı kalmak doğrudur, kişi yeniden deneyebilir), ama kendi satırlarının düzeyi kural dışı durumun türüne göredir:
  bağımlılıktan beklenen bir tür **Warning**, başka her tür **Error**. Beklenen türler açık bir listedir: dizin ve taşıması
  (`LdapOperationException`, `DirectoryUnavailableException`, LDAP kütüphanesinin `DirectoryException`'ı), SQL ve istemcisi
  (`DbException`, yani `SqlException`; SqlClient'ın kendi fırlattığı `InvalidOperationException`, ör. bağlantı havuzu
  tükendi), zaman aşımı (`TimeoutException`), iptal (`OperationCanceledException`); oturum aramasında bir de düğümün oturum
  sonu yoklaması bir kez başarmadan gelen "henüz denetlenemiyor". Kodumuzun fırlattığı bir `InvalidOperationException`,
  bir `NullReferenceException` ya da listede olmayan her tür bir kod hatasıdır. LDAP girişi (olay **2404**,
  `directory_error`) ve Negotiate girişi (olay **2415**) beklenen türü Warning olarak yalnız türüyle yazar, beklenmeyeni
  Error olarak türü ve yığın iziyle, iletisi olmadan (çağrı kullanıcının adını, LDAP'ta parolasını taşıyordu; bir iletinin
  onları içermediğine güvenilmez). Oturum araması (olay **2109**) ikisini de kural dışı durumla birlikte yazar, beklenmeyeni
  Error olarak. Olay numaraları değişmedi, düzey satırdadır. Bu üç yolda bir kod hatası böylece bir dizin ya da SQL
  kesintisi gibi görünmez: Error'a bakan bir izleme kuralı onu görür.
- **Kesinti, kaybolan içerik ve virüslü içerik ayrı şeylerdir.** Ürün üçünü şöyle ayırır: dosya sistemi bir çağrıyı virüs
  hatasıyla (225, 226) reddederse içerik **virüslüdür** (dosya zararlı biter); bir yüklemenin bütün nesneleri (önce geçici, sonra
  son dosya) okumak için açılınca "dosya yok" derken payın kökü yanıt veriyorsa ve düğümün pay durumu (§13.2) iki bakışın da
  başında ve sonunda "erişilebilir" diyorsa, aralarında iki saniye olan iki bakışta, içerik **kaybolmuştur** (yükleme biter, ek taranamadı:
  içerik kayboldu); bunun dışındaki her şey (ağ hata kodları, kök yok ya da erişilemez, erişim reddi, meşgul nesne, durum
  "erişilemez") **kesintidir** ve eskisi gibi `503` ile yeniden denenir. Yavaş ya da gidip gelen bir payda "yok" yanıtı ancak
  kök yanıt verirken ve durum iki bakış boyunca açıkken sayılır; arada düşen pay yargıyı "bilinmiyor"a çevirir, hiçbir zaman
  "kayboldu"ya. İki saniyelik ara, başka bir hedefe (DFS, küme düğümü) geçmekte olan bir payın o sırada bir ağ hatası ya da
  "erişilemez" durumuyla görünmesine ve geri gelen bir nesnenin ikinci bakışta bulunmasına zaman tanır; bu ara yalnız bir
  nesne bulunamadığında beklenir, başarılı yüklemenin yolunda değildir. Denetimin kuralı (§13.2) değişmedi. Bütün düğümlerin aynı payı görmesi (§13.1) burada da şarttır: kökü yanıt
  veren ama nesneleri taşımayan bir hedef (yanlış klasör, eşzamanlanmamış bir DFS hedefi) "kayboldu" sayılır.
- Tarama işleri payı erişilemez bulunca yeniden denenir. Süpürücü bir kesintiyi "dosya yok" ya da "klasör boş" diye okumaz
  (depo kesintiyi ayrı bir hata olarak verir): o turu bırakır, olay **4070**'i yazar ve on dakika sonraki turda kaldığı yerden
  başlar; içeriği silinmemiş hiçbir satırı silmez (§13.6).

### 13.4 Yedek sırası

Kod iki kurala uyar: **satır dosyadan önce yazılır** (tamamlama son anahtarı SQL'e yazar, sonra dosyayı yerine alır) ve
**dosya satırdan önce silinir** (süpürücü önce içeriği, sonra satırı siler). Bu yüzden:

1. Önce veritabanı yedeği, **sonra** pay yedeği alınır, aralarındaki süre olabildiğince kısa tutulur. Veritabanı yedeğindeki
   her ek satırının dosyası, sonra alınan pay yedeğinde vardır. İki yedek arasında silinen bir mesajın dosyası da oradadır:
   süpürücü silinen mesajın içeriğini silmeden `Yanki:Files:DeletedContentGraceDays` (varsayılan 7) gün sonra kaldırır, bu süre
   iki yedek arasındaki en uzun süreden uzun olduğu sürece pay yedeği dosyayı hâlâ içerir. Geri yüklenen daha eski veritabanında
   o mesaj silinmemiş döner ve dosyası indirilebilir. **Bu yüzden bekleme süresi, iki yedek arasındaki en uzun süreden uzun
   tutulur**; yalnız veritabanını canlı paya karşı geri yükleme ihtimaliniz varsa, geri yükleyeceğiniz en eski veritabanı
   yedeğinin yaşından da uzun. Süre 0 ya da kısa ayarlıysa açık geri gelir: süreden önce silinen mesaj geri yüklemeden sonra
   görünür, ama dosyasının indirmesi başarısız olur.
   Beklemeyen iki tür bu açığı doğurmaz: süresi geçen bağlanmamış yükleme geri yüklenen veritabanında da süresi geçmiş olarak
   döner (yaşı tamamlandığı andan sayılır) ve hiçbir mesaja bağlanamaz; zararlı bulunan dosyanın içeriği beklemeden silinir,
   daha eski veritabanında satırı "taranıyor" ya da "temiz" dönebilir ama dosyası payda olmadığı için indirme başarısız olur:
   zararlı baytlar hiçbir yoldan geri gelmez.
2. Pay yedeğinde veritabanından yeni fazla dosyalar olabilir (yedekler arasında tamamlanan yüklemeler). Zararsızdır ve
   kendiliğinden kısmen temizlenir: oturumu ya da satırı olmayan, bir oturumun yaşayabileceğinden eski geçici dosyaları süpürücü
   siler. **Satırı olmayan son dosyaları (`files/…`) süpürücü silmez**; günde bir sayar ve olay **4072**'yi yazar (§13.6).
   Olağan işleyişte ürünün hiçbir yolu satırsız son dosya bırakmaz: satır dosyadan önce yazılır, her silme (iptal, süpürücü,
   zararlı dosya) önce içeriği, sonra satırı siler (iptal satırı önce silinmek üzere işaretler) ve iki adım arasında çöken bir
   düğüm satırı bırakır, yalnız dosyayı değil. Satırsız bir son dosya şuralardan gelir: daha eski bir veritabanı yedeğinin
   geri yüklenmesi; paya bağlanmış başka bir veritabanı; elle silinmiş bir satır (son ikisinde dosya doğru veritabanında hâlâ
   bir mesajındır); M4 göçünün geri yönü (§13.5); veritabanının kendisinin commit edilmiş bir işlemi kaybetmesi (zaman
   uyumsuz bir kopyaya veri kaybıyla geçiş). Yönetici, veritabanının bu payın doğru veritabanı olduğundan emin olduktan sonra
   bu dosyaları elle siler (M4'te bunun için komut yoktur).
3. Geri yüklemede aynı sıra: veritabanı, sonra aynı ya da daha sonraki ana ait pay yedeği (§7, 3. adım).

### 13.5 M4'ten M3'e dönüş

M4'ün göçünün geri yönü (`M4Files`'ın `Down`'ı) dosya tablolarını ve satırlarını düşürür; M3 kodu onları okumaz. Üye
indeksini de M3'ün INCLUDE listesiyle yeniden kurar: ileri yön gibi süresi üyelik satırı sayısıyla büyür. Paydaki
`tmp/`, `files/` ve `probe/` klasörleri ondan sonra elle silinir (satırsız dosyalardır).

### 13.6 Süpürücü: payda ne ne kadar kalır

`worker` rolündeki her düğümde çalışan süpürücü payı ve veritabanını aynı hikâyeyi anlatır tutar: artık kimsenin
ulaşamayacağını kaldırır, yarıda kalmış bir tamamlamanın işini bitirir. Düğüm açıldıktan üç dakika sonra, sonra on dakikada
bir tur atar; son dosyaların listesini açılıştan bir saat sonra, sonra günde bir okur. Birden çok `worker` düğümü aynı anda
süpürebilir.

| Ne | Ne zaman gider | Nasıl |
|---|---|---|
| Süren yüklemenin geçici dosyası (`tmp/`), parçaları ve oturumu (açık; iptal edilmiş olan bir sonraki satırda, süresi geçtiyse burada da) | açılıştan 24 saat + 1 saat sonra | oturum önce SQL'de "iptal" işaretlenir (artık hiçbir tamamlama onu eke çeviremez), sonra geçici dosya ve (o kimlikte ek satırı yoksa) aynı kimliğin son dosyası, sonra oturum ve parçaları; hiç tamamlanmamış dosyanın tamamlanmış küçük resmi de onunla gider. Kimliğinde satır olmayan son dosya ancak elle silinmiş bir satırdan kalır (iptal satırı silmez, işaretler; aşağıdaki satır) |
| İptal edilmiş yükleme (dosya ve küçük resimleri) | iptalde; iptal bitiremediyse payın erişilebilir olduğu ilk turda | iptal oturumları "iptal", tamamlanmış satırları silinmek üzere (`deleted_at`) işaretler, sonra içeriği, en son satırları ve oturumları siler. Pay o an erişilemezse iptal yine `204` döner ve paya dokunmaz; pay silmeyi reddederse ya da düğüm arada durursa da işaretler kalır. Süpürücü işaretli satırı beklemeden (bağlı bir mesajı yoktur) içerik, sonra satır sırasıyla kaldırır; "iptal" işaretli oturumu da süresini beklemeden: o kimlikte ek satırı yoksa önce geçici dosyası (ve aynı kimliğin son dosyası, hiç tamamlanmamış dosyanın küçük resminin içeriği), sonra oturum ve parçaları (ek satırı varsa önce satır gider, oturum sonraki turda). Pay o turda da erişilemezse tur durur (4070), işaretler kalır, bir sonraki tur yeniden dener; bir yazıcının tuttuğu dosya da sonraki tura kalır. O satır duran kısa süre boyunca aynı dosyaya yeni bir küçük resim tamamlanamaz (`409`); istemcimiz iptal ettiği küçük resmin yerine yenisini yüklemez |
| Tamamlanmış yüklemenin oturum satırı ve parçaları | 25 saat dolduktan ve dosyanın denetim işi sonucunu yazdıktan sonra | yalnız satırlar (dosya ekindir) |
| Hiçbir mesaja bağlanmamış dosya ve küçük resmi | tamamlandıktan 7 gün + 1 saat sonra | satır önce konuşma kilidi altında, hâlâ bağlanmamışsa silinmek üzere işaretlenir (bu arada bağlanmışsa hiçbir şeyi silinmez), sonra içerik, sonra satır; bekleme yoktur (yarıda kalırsa işaretli satır bir sonraki turda gider) |
| Silinen mesajın ekleri ve küçük resimleri | silmeden `DeletedContentGraceDays` (7) gün sonra | içerik, sonra satır. Bekleme süresi yalnız bir mesaja bağlanmış satırlar içindir: eski bir veritabanı yedeği mesajı geri getirdiğinde dosyası payda olsun diye (§13.4). **Bu süre boyunca dosya payda durur ama ürün içinden okunamaz** (mesaj silinmiştir; indirme ve önizleme `404`); yalnız paya erişen hesaplar onu görebilir (§13.1) |
| Zararlı bulunan dosyanın ve küçük resminin içeriği (tarama silemediyse) | bir sonraki turda; denetim satırı eksikse kararından en az 15 dk sonra | içerik gider; satır ve denetim satırı kalır, `content_deleted_at` yazılır (K7); küçük resmin satırı da kalır, içeriği gitti diye işaretlenir. Zararlı satırları süpürücü hiç silmez. Zararlı bulunan bir dosyanın (ya da küçük resmin) denetim satırını yazacak süreç satırdan önce sona erdiyse (öldürme, çökme, süresi dolan boşaltma), süpürücünün zararlı geçişi bu satırı bulgu olmadan (`cause` `null`) yazar ve olay 4301'i kendi düğümünde verir; bu yüzden böyle bir dosyanın içeriği payda en çok 15 dakika (karar anından) daha kalabilir. Satır, dosya o arada iptal edilmiş, mesajı silinmiş ya da küçük resmin dosyası kaldırılmış olsa da yazılır: satırı eksik zararlı bir satırın içeriği, satır yazılmadan gitti diye işaretlenmez |
| Yerine alması yarım kalmış ek (`stored_at` boş, zararlı değil: zararlı ekin içeriği hangi anahtarda olursa olsun zararlı geçişinindir, yerine alınmaz) | tamamlamadan 15 dk sonra | dosya son anahtardaysa kayda geçer; yalnız geçici dosya varsa yerine alınır ve kayda geçer (dosya sistemi yerine almayı virüs hatasıyla reddederse dosya zararlı biter, §13.1); ikisi de varsa dokunulmaz ve olay 4073 sayar; hiçbiri yoksa ve pay yanıt veriyorsa (§13.3) içerik kayıptır: bekleyen ek taranamadı (içerik kayboldu) olur, içeriği yok diye işaretlenir ve bir daha okunmaz (bağlanamayan dosya 7 gün sonra bağlanmamış dosya olarak gider); pay yanıt veremiyorsa dokunulmaz ve 4073 sayar |
| Hiçbir oturumun ve satırın adlandırmadığı geçici dosya | kimliğinin zamanı da son yazımı da 25 saatten eskiyse | silinir (açılış her zaman yeni bir kimlik alır: o kadar eski bir kimliğe artık oturum açılamaz) |
| Hiçbir satırın ve hiçbir oturumun adlandırmadığı son dosya (`files/…`) | **hiç** | günde bir sayılır, olay 4072; nereden geldiği, neden silinmediği ve ne yapılacağı §13.4, 2. madde |

**Kurallar.** Silinen her anahtar veritabanının kendi değeridir: satırın kaydettiği son anahtar (yalnız satırın kimliğinden
yapılan anahtarla birebir aynıysa; değilse satıra dokunulmaz ve 4073 sayar), veritabanının bildiği bir kimliğin geçici
anahtarı ya da iptal işaretlenmiş (iptaliyle ya da süresi geçince), ek satırı olmayan bir oturumun kimliğinin son anahtarı; tek istisna
yukarıdaki eski, adsız geçici dosyadır. Sıra her yerde önce içerik, sonra satırdır ve hiçbir pay
çağrısı bir SQL işleminin içinde yapılmaz: satır önce kısa bir SQL deyimiyle sahiplenilir, pay işlemi işlem açık değilken
yapılır, satır sonra sahiplenmeyi yeniden denetleyen kısa bir işlemde silinir. Pay ulaşılamaz ya da listelenemezse tur durur
(boş liste ya da "dosya yok" sayılmaz). Bir yazıcının hâlâ açık tuttuğu dosya bir sonraki tura kalır. Ömürler başka bir
düğümün saatiyle yazılır; süpürücü her ömre bir saat ekler, saati bir saate kadar ileride olan düğüm de hiçbir şeyi erken
silmez (bekleme süresi bir ömür değil, silinmiş bir mesajın olgusudur; ona pay eklenmez).

**Yük.** Her geçiş yalnız kendi süzgeçli indeksinin aralığını okur, 100'lük sayfalarla, nesneleri tek tek işler, sayfalar
arasında 100 ms bekler ve bir turda en çok 5.000 nesneye bakar; kalanı sonraki tura kalır. İki okuması olan iki geçiş bu
sınırı paylaşır: oturum geçişinde süresi geçmiş ve süresi geçmemiş iptal edilmiş oturumlar (süresi geçmişler sınıra
ulaşırsa iptal edilmişler sonraki tura kalır), zararlı geçişinde zararlı dosyalar ve zararlı dosyaların küçük resimleri
(dosyalar sınıra ulaşırsa küçük resimler sonraki tura kalır). İkinci okuma birincinin bıraktığını alır ve son sayfa
yalnız sınırdan kalanı ister: bir geçiş 5.000'i aşmaz. Birikmiş iş her turda azaldıkça ikinci okuma sırasını alır;
kaldırılamayan (meşgul, yabancı anahtarlı) 5.000 nesne birinci okumanın başında kalırsa ikinci okuma beklemeyi sürdürür,
tıpkı tek okumalı bir geçişte o 5.000'in arkasındakilerin beklemesi gibi (bunu `pass=harmful` için
`yanki.files.sweep.items`'ın `busy` ve `foreign` sayıları gösterir; yabancı anahtarlıları olay 4073 de sayar, meşgulleri
hiçbir olay saymaz).
5.000 nesne, nesne başına iki dört
pay meta veri çağrısı (silme, varlık) ve iki üç kısa SQL deyimiyle LAN'daki bir payda yaklaşık bir dakikadır. Zararlı
dosyaların küçük resimlerini arayan sorgu her turda bütün zararlı satırları (`IX_attachments_by_state`'in `scan_status = 2`
aralığı, satırlar kalıcıdır ama azdır) ve her biri için `UQ (thumbnail_of)`'te bir arama okur. Süresi geçmemiş iptal
edilmiş oturumları arayan okuma (`upload_sessions`'ta `state` üzerinde indeks yoktur) kümelenmiş anahtarı (zamana göre sıralı
UUIDv7) yaklaşık son 26 saatlik aralığında, tek bir alt sınırdan başlayan bir aramayla okur: sınır, aralığın başı ile
sayfa imlecinin hemen sonrasından büyük olanıdır, yani her sayfa kaldığı yerden okur (aralığın başından değil). 39 saatte
açılmış, üçte biri aralığın altında kalan 300.000 oturumluk bir tabloda (7.318 sayfa) iptal edilmiş oturum yokken aralığın
tamamı 4.913 mantıksal okuma, ortanca 16,9 ms; imleci aralığın dörtte üçünde olan bir sayfa 1.231 okuma, 4,4 ms; 200'de
biri iptal edilmişken ilk sayfa 684 okuma, 2,8 ms, imleci dörtte üçte olan sayfa 494 okuma, 2,1 ms (2026-12-13, LocalDB,
bu makine, tanı amaçlı; `CancelledSessionReadPlanTests`). Dosya içeriği
hiçbir zaman okunmaz. Bir milyon son dosyalık payda günlük liste yalnız dizin kayıtlarını okur: ay ay listeleme (birkaç dakika,
SMB'nin dizin sorgusu başına birkaç yüz kayıt), 500 anahtarlık 2.000 SQL araması (`UQ (object_key)`'de birer arama; toplam on
saniyeler) ve aralarında 2.000 × 100 ms bekleme: yaklaşık 5–8 dakika, günde bir, her `worker` düğümünde.

**Görmediği yetimler.** Kaydedilmiş (`stored_at` dolu) ama dosyası paydan kaybolmuş satır aranmaz (indirme başarısız olur;
dosya sistemi indirmede onu virüslü diye reddederse dosya zararlı biter, §13.1).
Dosyası süpürücüden geçmeden silinmiş (oturumu yükleme yolunca doğrudan silinmiş) ya da dosyası kaldırıldıktan sonra
tamamlanmış küçük resim satırı kendi başına okunmaz. Geçerli anahtar biçiminde olmayan ya da `tmp/`, `files/`, `probe/`
dışındaki dosyalar listelenmez. Zararlı satırlar bilerek kalır (K7).

**Log ve ölçüler.** Bir geçiş bitmeden durduğunda olay **4070** (Warning): hangi geçiş, neden (`share-unavailable`,
`sql-error`, `failed`), o ana kadar kaç nesne kaldırdığı; yöneticinin arayacağı satır budur. Zararlı geçişi, kararı veren süreç denetim
satırını yazamadan sona ermiş bir zararlı satır için **4301**'i (zararlı bulundu) verir: olay
süpürücünün düğümünde çıkar ve bulgu taşımaz (denetim satırında `cause` `null`). Bir şey kaldıran ya da onaran geçiş
**4071** (Information), satırsız son dosyalar **4072** (Warning, yalnız sayı), çözülemeyen nesneler **4073** (Warning: iki
dosyalı, dosyasız, yabancı anahtarlı). Ölçüler `Yanki.Files` ölçerinde: `yanki.files.sweep.items{pass, result}` ve
`yanki.files.sweep.passes{pass, result}`; `pass` ∈ `sessions`, `unbound`, `deleted`, `harmful`, `unstored`, `temporary`,
`final-listing`; nesne `result` ∈ `removed`, `repaired`, `changed`, `busy`, `waiting`, `conflict`, `missing`, `orphan`,
`foreign`; geçiş `result` ∈ `complete`, `partial`, `share-unavailable`, `sql-error`, `failed`. Dakikalık serilere (`metrics_1m`,
§12) yalnız bitmeden duran geçişler girer (`files.sweep_stopped`); geri kalanını loglar söyler. Loglarda anahtar, kimlik ve
dosya adı yoktur.

### 13.7 Olay numaraları (M4)

M4'ün olayları Yankı'nın günlüğünde (ve Windows olay günlüğünde) şu aralıklardadır (`YankiLogEventIds`); her biri yalnız
kimlik, sayı ve durum taşır, hiçbiri dosya adı, kullanıcı ya da konuşma–kullanıcı çifti taşımaz. 4100–4199 M1'in dizin
koduna aittir.

| Aralık | Sahibi | Kullanılan | Ayrıntı |
|---|---|---|---|
| 4000–4009 | Dosya payının denetimi ve deposu | 4000 pay erişilemez, 4001 pay erişilebilir (sürecin ilk geçen denetiminde bir kez, sonra yalnız bir 4000'den ya da 4003'ten sonra; Uygulama günlüğüne de gider), 4002 denetim SQL'e yazılamadı (dosya çağrısının bulduğu kesintinin kaydı dahil), 4003 (Warning) bir dosya çağrısı sınırını aştı, pay erişilemez sayıldı (çağrıyı adlandırır; durum değişiminde bir kez), 4004 (Warning) bir denetim beklenmeyen bir hatayla bitti, durum değişmedi (§12.5) | §13.2 |
| 4010–4039 | Yükleme | 4010 (Warning) yükleme sırasında pay hatası (`503` ya da süpürücüye kalır), 4011 (Error) tamamlama kayıtlı bir yüklemenin ne geçici ne son dosyasını buldu ve pay ikinci bakışta yanıt veremedi (`503`; pay yanıt verirken içerik yoksa yükleme biter ve 4321 yazılır, §13.3), 4012 (Information) gövdesi 30 sn hiç ilerlemeyen bir parça isteği kesildi (hiçbir şey kaydedilmedi, istemci parçayı yeniden gönderir; saniyede en çok bir satır, bastırılanların sayısıyla; sayacı `yanki.files.upload.stalled_parts{kind}`, dakikalık serisi `files.upload_stalled_parts`) | `docs/protocol.md` "Yükleme (T8)", "Durgun parça" |
| 4040–4069 | İndirme ve önizleme | 4040 pay okunamadı (`503`, ya da gövdesi başlamış yanıt kesildi; §13.3), 4041 paydaki nesne satırıyla uyuşmuyor | §10 |
| 4070–4099 | Süpürücü | 4070 geçiş durdu, 4071 geçiş kaldırdı/onardı, 4072 satırsız son dosyalar, 4073 çözülemeyen nesneler | §13.6 |
| 4300–4399 | Tarama işi, tarayıcı ve dosya sisteminin aldığı içerik | 4300–4323 | §14.6 |
| 4700–4799 | Dosya mesajı | 4701 yayın döngüsü bir turda başarısız, 4702 bir yayın işi başarısız (kuyruk yeniden dener), 4703 `Welcome`'ın dosya politikası okunamadı (son değerler duyurulur) | §14.6 |
| 4900–4999 | Masaüstü güncellemeleri | 4901 paket SQL'den düğümün önbelleğine okundu, 4902 saklanan paketin özeti tutmuyor (verilmez) | §15.6 |

### 13.8 Dosya politikası ve dosya listeleri (admin paneli)

Admin panelinin **Dosyalar ve tarama** ekranı (`FilesRead`; yazmak için `FilesPolicyWrite`, ikisi de kurum yöneticisinindir)
dört şey gösterir: her `worker` düğümünde tarayıcının durumu, politika, listeler ve dosya sayıları. Uçlar `docs/protocol.md`
"Dosya yönetimi (M4)"dür. Yönetici bir konuşmayı ya da mesajı görmez (`docs/admin-api.md` "K11 (a)"): hiçbir yanıt dosyanın
adını, içeriğini, konuşmasını ya da mesajını taşımaz. Kullanıcının verdiği ad da gösterilmez, çünkü ad bir mesajın
parçasıdır.

**Politika** SQL'de tek satırdır (`file_policy`) ve bütün düğümler aynısını uygular. Satır yoksa ürünün varsayılanları
geçerlidir. Üç değer:

| Değer | Kullanıcı için anlamı | Varsayılan |
|---|---|---|
| Dosya sınırı (`maxFileBytes`) | Bundan büyük dosya gönderilemez; yükleme başlamadan `422 limit_exceeded` ile reddedilir. 1 bayt ile 128 MiB arasıdır, tarama açık da kapalı da (tarayıcının okuduğu gösterilen boyut, §14.1); üstü `400` | 100 MiB |
| Yasaklı uzantılar (`blockedExtensions`) | Adı bu uzantılardan biriyle biten dosya yüklenemez (`422 file_type_blocked`); büyük-küçük harf ve addaki sondaki nokta ya da boşluk fark etmez. Liste küçük harf, noktasızdır; en çok 200 öğe, her biri 1–32 karakter (`a-z 0-9 - _`, ilki harf ya da rakam) | Çalıştırılabilirler ve betikler: `appref-ms appx bat chm cmd com cpl dll exe gadget hta inf jar js jse lnk msi msix msp pif ps1 psd1 psm1 reg scr settingcontent-ms sys vbe vbs wsf wsh` |
| Taranmadan indirilebilir (`unscannedDownloadAllowed`) | Açıkken "taranmadı" durumundaki dosyalar indirilebilir ve önizlemeleri görünür (her yerde öyle işaretli); kapalıyken kimse indiremez. **Açmak daha önce gönderilmiş mesajlardaki taranmamış dosyaları ve önizlemelerini de açar**; ekran bunu söyler ve onay ister | kapalı |

- **Yazım** nesnenin tamamıdır: üç değer ve okunan politikanın `revision`'ı vardır ve geçerlidir, yoksa `400` ve hiçbir şey
  yazılmaz. Yazım ve denetim kaydı aynı işlemdedir: `audit_logs`'ta eylem `file_policy.update`, hedef `file_policy` / `1`,
  yapan yönetici ve istemci adresi, verisinde önceki ve yeni değerler (`from`, `to`, satır yokken `fromDefault`, listeye
  eklenen ve çıkarılanlar). Değerleri değiştirmeyen yazım satır yazmaz. Log olay **3910**'u yazar (yalnız "değişti",
  "değişmedi" ya da "reddedildi"; değerler denetim kaydındadır).
- **İki yönetici** (ya da bir betik ve panel) birbirini sessizce ezemez. Okuma politikanın `revision`'ını verir (üç değerden
  türetilir); yazım dayandığı `revision`'ı taşımak zorundadır ve saklanan politika artık o değilse sunucu yazımı `409` ile
  reddeder, yanıtta saklanan politika vardır. Karşılaştırma yazımın kendi kilidi altında yapılır: aynı okumadan aynı anda
  gelen iki yazımdan biri kaydedilir, öteki reddedilir. Ekran reddi "politikayı başka biri kaydetti" diye, saklanan
  değerlerle gösterir ve onları yüklemeyi önerir; ayrıca her yazımdan önce (onay penceresinden sonra da) politikayı yeniden
  okur ki onay istenmeden önce fark edilsin. Betik yazarken önce `GET` yapar ve `revision`'ı aynen gönderir; `409` alırsa
  yeniden okur ve kararını yeni değerlere göre verir.
- **Ne zaman uygulanır**: her düğüm, yazımı yapan da, en geç **30 sn** içinde (her düğüm politikayı 30 sn önbellekler;
  yazan düğüm önbelleğini boşaltır, ama o anda süren bir okuma eski değeri yeniden önbelleğe koyabilir). Kullanıcının uygulaması sınırı ve indirme ayarını bağlantı açılışında (`Welcome`) öğrenir ve
  bağlantı boyunca değiştirmez: duyurulan değerler en çok 60 sn eskidir (düğümün 30 sn'lik önbelleğinin üstünde duyurunun
  kendi 30 sn'si), değişiklik uygulamaya değişiklikten en geç 60 sn sonra açtığı ilk bağlantıda ulaşır. Sunucu her yükleme
  açılışında ve her indirmede politikayı (30 sn'lik önbellekten) yeniden denetler, ama uygulama bildiği sınırdan büyük
  dosyayı sunucuya sormadan reddeder: **sınır yükseltildiyse kullanıcı, uygulaması yeniden bağlanana kadar (değişiklikten
  60 sn sonra sayfayı yenilemek ya da uygulamayı yeniden açmak yeter) büyük dosyayı gönderemez**. Sınır düşürüldüyse sunucu reddeder.
- **Sınırı değiştirmek kanıtı etkilemez**: kanıt sınama dosyasının kendisidir, boyutla ilgisi yoktur (§14.1). Sınırın en çok
  128 MiB olması tarayıcının o boyuta kadar okuduğunun süreyle ölçülmesinden gelir, bir algılamadan değil.
- Taramanın açık olması politikanın parçası değildir: düğüm yapılandırmasıdır (`Yanki:Files:ScanWithAmsi`), panelden
  okunmaz ve değiştirilmez.

**Dosyalar taranıyor mu?** Ekranın en üstü `worker` rolüyle kayıtlı her düğümü (`cluster_nodes`) tarayıcı kanıtıyla
(`scanner_proofs`) gösterir: şu an çalışıyor mu (yoksa son görülme anı), kanıtın sonucu, hangi tarayıcı ve sürümüyle, hangi
boyutta yapıldığı (bugünkü kuralda sınama metninin 68 baytı), ne zaman yapıldığı ve en büyük yaş kuralına göre
(`ScannerProofMaxAgeDays`, yanıt veren düğümün ayarı) ne zamana kadar geçerli olduğu. Kanıt algılamışsa ve süresi dolmamışsa
"geçerli"dir (`coversLimit` her satırda doğrudur: kanıt dosya sınırına bağlı değildir); geçerli kanıtı olmayan her düğüm adıyla ve
açık sözle söylenir: o düğümde sağlayıcının bir şey algılamadığı dosyalar "taranmadı" biter ve "taranmadan indirilebilir"
kapalıyken kimse indiremez (algılama yine dosyayı zararlı bitirir). Kanıtı `worker` düğümü kendisi yapar ya da düğümde
`yanki doctor --prove-scanner` yapar (§14.2). Hiç
`worker` düğümü yoksa dosyalar denetlenmez ve "taranıyor" durumunda kalır; ekran bunu da söyler. Veritabanının tutmadığı
şeyler panelde yoktur ve ekran bunu söyler: taramanın düğümün yapılandırmasında açık olup olmadığı (`Yanki:Files:ScanWithAmsi`),
düğümde şu an kayıtlı tarayıcı (kanıttan sonra değiştiyse kanıt bayattır) ve Microsoft Defender'ın kendi durumu; bunları
düğümde `yanki doctor`'ın `files-scanner` satırı gösterir (§14.4). Tarama kapalıysa ya da Defender pasifse kanıt panelde
geçerli görünse de dosyalar "taranmadı" biter.

**Listeler**: zararlı bulunanlar, taranamayanlar, taranmayanlar; tamamlanma zamanına göre yeniden eskiye, 100'lük sayfalar.
Küçük resimler listelenmez (zararlı bulunan küçük resim denetim kaydında `file.harmful`, `kind` `thumbnail` olarak durur;
`thumbnailOf` dosyasının, yani listedeki satırın kimliğidir). Zararlı listesindeki her satırın denetim kaydında aynı
kimlikle (`target_id`) bir `file.harmful` satırı vardır; konuşma ve mesaj ikisinde de yoktur.
Her liste amacının gerektirdiğini gösterir:

- **Zararlı** bir güvenlik kaydıdır: gönderen, zaman, tür, boyut, SHA-256 (dosyayı başka bir yerdeki kopyasıyla, örneğin
  güvenlik ekibinin elindeki örnekle, içeriği açmadan karşılaştırmaya yarar), tarayıcının sonucu ve içeriğin durumu.
- **Taranamayan** ve **taranmayan** işletim sinyalidir: zaman, tür, boyut, neden (parça uyuşmazlığı, tarayıcı hatası, süre,
  ölü kutusu, içerik paydan kayboldu, kanıt yok, tarama kapalı) ve durumu yazan düğüm. Gönderen ve SHA-256 gösterilmez: taramanın olmadığı bir
  kurulumda taranmayan listesi gönderilen her dosyadır ve kimin ne gönderdiğinin kaydına dönüşmemelidir.

Listelerden işlem yapılmaz: zararlı dosyanın içeriği zaten silinmiştir ve konuşmanın üyeleri durumunu görür; bir mesajı
kaldırmak M3'teki gibi bir katılımcının kopyaladığı bağlantıyla moderasyon ekranından yapılır. Liste dolduğunda:

- **Zararlı**: satırlar kalıcıdır (K7), içerik silinmiştir ("İçerik: Silindi"); "Silinecek" görünen satırın içeriğini pay o an
  silememiştir ve süpürücü bir sonraki turda siler (§13.6, olay 4302). Aynı gönderenden ya da aynı SHA-256'dan tekrar eden
  satırlar güvenlik ekibine bildirilir.
- **Taranamayan**: kalıcıdır ve dosya hiç indirilemez; kullanıcı dosyayı yeniden yükleyebilir. Çoğalıyorsa satırların
  nedenine ve düğümüne bakın, ayrıntı `yanki doctor` ve olay 4300'dedir: parça uyuşmazlığı (pay ya da ağ), tarayıcı hatası,
  süre (`ScanDeadlineMinutes`) ya da ölü kutusu (§14.5, §14.6). **İçerik paydan kayboldu** (olay 4321) çoğu kez dosya
  sunucusunun gerçek zamanlı korumasının içeriği karantinaya aldığını gösterir: o sunucunun koruma geçmişine bakın (§13.1).
- **Taranmayan**: tarama kapalı ya da kanıt geçersizdi (satırın nedeni ve düğümü hangisi olduğunu söyler; ekranın üstü
  düğümün kanıtını gösterir). Önce nedeni giderin; kanıt yenilendikten sonra tamamlanan dosyalar taranır, önceden
  "taranmadı" bitenler yeniden taranmaz. Bu dosyaların indirilmesine izin vermek ancak riskin bilinerek kabul edildiği
  durumda "taranmadan indirilebilir"le yapılır: kanıtı geçersiz düğümde de Yankı dosyaları sağlayıcıya verir ve algılanan dosya
  zararlı biter, ama sağlayıcının gerçekten taradığı kanıtlanmamıştır; algılanmamış zararlı bir dosya da indirilir (§14.1).

**Sayılar**: ekranın sonunda dakikalık dosya serileri son 24 saat için, Metrikler ekranındaki gibi düğüm başına çizilir:
zararlı ve taranamayan dosyalar (`files.verdicts{outcome=…}`), denetim süresi (`files.check_ms`, p99), yükleme parçası süresi
(`http.request_ms{route=/api/v1/uploads/{id}/parts/{part}}`, p99) ve bitmeden duran temizlik geçişleri
(`files.sweep_stopped`).

**Denetim kaydı ekranı**: kullanıcısı olmayan satırı "Sistem ya da komut satırı" diye gösterir; satır bir hesap adı
taşıyorsa (masaüstü güncellemesini yayımlayan ve geri çeken komutlar, §15.5) o adı "Windows hesabı" notuyla gösterir.

## 14. Kötü amaçlı yazılım taraması (M4)

Her tamamlanan yüklemeden sonra `worker` rolündeki bir düğüm dosyayı **bir kez** okur: her parçanın SHA-256'sını SQL'deki
kaydıyla karşılaştırır, bütün dosyanın SHA-256'sını eke yazar ve tarama açıksa aynı baytları Windows'un kötü amaçlı yazılım
tarama arayüzüne (AMSI; sunucuda Microsoft Defender ya da AMSI sağlayıcısı olan başka bir ürün) **tek arabellek** olarak verir.
Bir düğüm aynı anda en çok iki dosya tarar. Tarayıcı dördüncü bir ürün değildir: Windows Server'ın kendi bileşenidir.

### 14.1 Neden kanıt gerekir

AMSI, sağlayıcıya özgü bir boyutun üstündeki arabelleği **taramadan** "algılanmadı" diye yanıtlayabilir (ön çalışma: bu
makinedeki Defender yapısı 128 MiB'a kadar okumaya zaman harcıyor, üstünü 3–5 ms'de geçiriyor; bu bir süre çıkarımıdır,
algılama değil, aşağıdaki ikinci madde); sağlayıcı yokken ya da kapalıyken ne
döndüğü belgelenmemiştir. Bu yüzden "algılanmadı" yanıtı tek başına "temiz" değildir.

- **Kanıt** standart antivirüs sınama dosyasının tanımındaki hâlidir: arabellek yalnız sınama metnidir (68 bayt), tek çağrıyla
  taranır. Algılanması, kayıtlı sağlayıcının AMSI üzerinden algılama bildirdiğini kanıtlar; **boyut hakkında bir şey söylemez**
  ve dosya sınırına bağlı değildir (sınır değişince kanıt bayatlamaz). Kanıt şu an kayıtlı sağlayıcının kimliği ve sürümüyle
  `scanner_proofs`'a yazılır.
- **Boyut sınırı bir süre ölçümüdür, algılama değil.** Dosya sınırının en çok 128 MiB olması ön çalışmanın ölçümüne dayanır:
  sağlayıcı o boyuta kadar arabelleği okumaya zaman harcadı, üstünü okumadan geçirdi. Laboratuvar (2026-12-13, motor
  1.1.26110.6) ikisini de süreyle gördü: 128 MiB'a kadar okuma zaman alır (128 MiB'ta 176–181 ms), 129 ve 192 MiB'lık
  zararsız arabellekler 3–5 ms'de geçirilir (`docs/m4-measurements.md` §12.3, §13.4). Hiçbir sınama, bir arabelleğin içindeki
  zararlı bir parçanın her boyutta algılandığını göstermez.
- **"Temiz"** şunu söyler: dosyanın bütün baytları, sınama dosyasını algıladığı görülmüş (geçerli kanıtı olan) sağlayıcıya tek
  arabellek olarak verildi ve sağlayıcı algılama bildirmedi. Kanıt yoksa, başka bir sağlayıcı ya da sürümle yapılmışsa,
  süresi dolmuşsa, Defender kapalı ya da pasifse ya da tarama sırasında sağlayıcı değiştiyse bu dosya **taranmadı** biter.
- **Kanıt yokken de tarama yapılır.** Bir sağlayıcı kayıtlıysa her dosya ona verilir, kanıt olsun olmasın. **Algılama her
  zaman geçerlidir**: dosya zararlı biter (içerik silinir, denetim satırı, olay 4301). Kanıtsız düğümde "algılanmadı" ya da
  sağlayıcı hatası dosyayı **taranmadı** bırakır; "taranmadan indirilebilir" açıksa böyle bir dosya indirilir. Kanıtsız düğüm
  zararlı bir dosyayı ancak sağlayıcı onu algılamazsa geçirir; kanıt, sağlayıcının gerçekten algıladığını gösteren şeydir.

**Laboratuvarda görülen** (2026-12-08, `docs/m4-measurements.md` §10.3): Windows Server 2025 üzerindeki Defender, platform
4.18.26100.4 ve motor 1.1.26100.4 sürümleriyle, sınama metnini yalnız arabelleğin tamamı o metinken algıladı (68 bayt); 69
baytlık ya da daha büyük bir arabelleğin sonunda algılamadı (100 MiB ve 128 MiB dahil). Bu, sınama dosyasının kendi tanımıdır.
Kanıt bu yüzden yalnız metindir. 2026-12-09'da (platform aynı, motor 1.1.26110.6) bu kanıt gerçek tarayıcıda geçerli oldu:
hizmet onu ilk açılışında kendisi yaptı, 1 MiB ve 100 MiB'lık zararsız dosyalar "temiz", sınama metni "zararlı" bitti
(`docs/m4-measurements.md` §11.4). 2026-12-13'te (aynı sürümler) sağlayıcı çağrısının kendi süresi ölçüldü
(`yanki.files.scan_duration`): 1 MiB 6–14 ms, 100 MiB 142–146 ms, 128 MiB 176 ms; süre boyutla doğrusal büyür (birkaç ms sabit, sonra yaklaşık 0,7–0,9 GiB/sn), yani
sağlayıcı arabelleği bu boyutlara kadar okur (süreden çıkarım). Ama son 68 baytı sınama metni olan 128 MiB'lık bir dosya
ürünün taramasında **algılanmadı ve "temiz" bitti** (`docs/m4-measurements.md` §12.3): sağlayıcı metni arabelleğin
sonundayken sınanan hiçbir boyutta tanımadı. Bir arabelleğin içindeki zararlı içeriğin bulunduğu, zararsız sınama metniyle gösterilemez.

### 14.2 Kurulumdan sonra operatörün yapacakları

1. Sunucuda Defender (ya da AMSI sağlayıcısı olan ürün) kurulu ve gerçek zamanlı koruma açık olmalıdır. Yankı Defender'ın
   hiçbir ayarını değiştirmez. Sağlayıcının kaydına (`HKLM\SOFTWARE\Microsoft\AMSI\Providers`) ve DLL'inin dosya sürümüne
   bakar; kayıtlı tek sağlayıcı Defender ise Defender'ın kendi durumunu da yalnız okur (§14.3).
2. `Yanki:Node:Id` sabit olmalıdır (`Install-Yanki.ps1` yazar). Kanıt düğüm kimliğiyle saklanır; kimlik her açılışta
   üretilirse hizmet `doctor`'ın yazdığı kanıtı göremez ve komut bunu reddeder.
3. Her `worker` düğümünde, yönetici olarak:

   ```powershell
   & 'C:\Program Files\Yanki\yanki.exe' doctor --prove-scanner --data-dir C:\ProgramData\Yanki
   ```

   Komut standart sınama metnini (68 bayt) bellekte kurar, arabelleğin tamamı olarak tek çağrıyla taratır ve sonucu
   (algılandı ya da algılanmadı) `scanner_proofs`'a yazar; ardından olağan `doctor` raporunu basar. Diske hiçbir şey yazılmaz.
   Kendiliğinden yenileme açıkken (varsayılan, aşağıda) bu adım isteğe bağlıdır: çalışan `worker` hizmeti kanıtı ilk bakımında
   (30 sn içinde) kendisi yapar; komut onu hemen yapmak ve sonucu görmek içindir. Sınama metni zararsızdır ama Defender onu gerçek bir **algılama** olarak olay günlüğüne
   yazar ve merkezi izlemeye (SOC) bildirebilir: güvenlik ekibine önceden haber verin. Laboratuvarda her algılayan kanıt
   Defender'ın Operational günlüğüne bir **1116** (Warning, `Virus:DOS/EICAR_Test_File`, kaynak AMSI, yol
   `amsi:_\Device\…\yanki.exe`, kullanıcı komutu çalıştıran hesap) ve 9–12 sn sonra bir **1117** ("Action: Quarantine",
   başarılı; kullanıcısı `NT AUTHORITY\SYSTEM`; karantinaya öğe girmez, `yanki.exe` ve hizmet etkilenmez) yazdı ve algılama geçmişine bir öğe ekledi; her yeni
   kanıt aynısını yeniden ekler. Algılamayan deneme Defender'da iz bırakmaz. Algılanmazsa çıkış kodu 0 değildir ve o
   düğümde sağlayıcının bir şey algılamadığı dosyalar "taranmadı" biter (algılama yine sayılır, §14.1).
4. `yanki doctor`'ın `files-scanner` satırı Ok olmalıdır (§14.4).

**Kanıtın kendiliğinden yenilenmesi** (`Yanki:Files:ScannerProofAutomatic`, `docs/configuration.md`). `worker` düğümü kanıtı
kendisi yapar: saklı kanıt sağlayıcının bugünkü kimliğine ve sürümüne uymuyorsa (kanıt yok, başka bir sağlayıcı ya da sürüm,
son deneme algılamadı) ve kanıt en uzun ömrüne bir gün kala (ömrün onda birinden fazla değil). **Hizmet yalnız açıldı diye
kanıt yapmaz**: geçerli bir kanıtı olan düğüm açılışta hiçbir şey taramaz. Bakım 30 saniyede bir bakar. Başarısız deneme bir
dakika sonra, sonra iki, dört… dakika sonra, en çok saatte bir yeniden denenir (yeniden başlatma bu bekleyişi atlatmaz:
son deneme `scanner_proofs`'tadır); olay **4319** bunu bir kez söyler ve kanıt başarılı olana kadar yinelenmez, düğümün
sağlığında `files-scanner` **bozulmuş** (Degraded) olur, `doctor` Error verir. Başarılı yenileme olay **4318**'dir. Kanıt hiçbir
şekilde sayılamayacakken (sağlayıcı yok, sürümü okunamıyor, Defender kapalı ya da pasif) deneme yapılmaz; bunlar operatörün
düzelteceği şeylerdir ve `doctor` söyler. `Yanki:Node:Id` sabit değilse kendiliğinden yenileme çalışmaz (her açılışta yeni bir
kimlik, her açılışta yeni bir kanıt demek olurdu): olay **4322** bir kez söyler, düğümün sağlığında `files-scanner` bozulmuş
olur ve `doctor`'ın `proofRenewal` satırı "CANNOT RUN" der; bu düğüm kendini yenileyen düğüm sayılmaz, §14.3'teki bitiş
uyarıları (yedi gün önce `doctor` ve olay 4313) açık kalır. Kanıt denemesi bakımın içinde değil yanında çalışır: sağlayıcının
kanıt çağrısı takılırsa bakım sürer (talepler yenilenir, süresi dolan dosyalar taranamadı biter), yeni bir kanıt denemesi
başlatılmaz, beş dakika sonra olay **4323** (Error, bir kez) yazılır ve takılı çağrı bir dosyanınki gibi sağlıkta, sayaçta ve
`doctor`'da görünür. Çıkış yine hizmetin yeniden başlatılmasıdır.

- **Kapatmak**: `Yanki:Files:ScannerProofAutomatic` = `false`. O zaman kanıtı yalnız operatör yapar (3. adım) ve §14.3'teki
  uyarılar (yedi gün önce `doctor` ve olay 4313) geçerlidir. Taramayı kapatmaz. Ayar boşken `Development` ortamında kapalıdır
  (geliştirici makinesi sınama metnini kendiliğinden üretmez); üretimde açıktır.
- **Güvenlik ekibine söylenecek**: her başarılı kanıt, hizmetin çalıştığı sunucuda Defender'ın Operational günlüğüne bir
  **1116** (Warning, `Virus:DOS/EICAR_Test_File`, kaynak AMSI, yol `amsi:_\Device\…\yanki.exe`) ve bir **1117** ("Action:
  Quarantine", başarılı; karantinaya öğe girmez, `yanki.exe` ve hizmet etkilenmez) yazar ve koruma geçmişine bir öğe ekler;
  kullanıcı olarak hizmet hesabı görünür (operatörün komutunda komutu çalıştıran hesap). Başarısız deneme Defender'da hiçbir şey
  bırakmaz. Beklenecek sıklık: sağlıklı bir sağlayıcıyla `worker` düğümü başına yaklaşık 29 günde bir ve sağlayıcının sürümü
  her değiştiğinde bir (Defender platform güncellemeleri, aşağı yukarı ayda bir): düğüm başına ayda bir ile üç arasında, çoğu
  haftada hiç. Hiç algılamayan bir sağlayıcıyla haftada 170 kadar deneme olur ve hiçbiri Defender'da iz bırakmaz. Bu
  olayların bir SOC kuralını tetiklememesi için, hizmet hesabının `yanki.exe` üzerinden ürettiği
  `Virus:DOS/EICAR_Test_File` algılamaları beklenen kayıt olarak tanımlanabilir; bu kurumun kararıdır. Yüklenen bir
  dosyanın algılanması da (laboratuvarda sınama metni) aynı çifti bırakır: Yankı'nın kendi taraması kaynak AMSI ile, gerçek zamanlı korumanın kararı kaynak
  Real-Time Protection ile (dosya sunucusunda süreç `System`, payı UNC'den okuyan düğümde süreç `yanki.exe`); Yankı içeriği
  karantinadan önce sildiği için karantinaya öğe girmez (laboratuvar, `docs/m4-measurements.md` §11.4).

### 14.3 Sağlayıcı değişince ve kanıt eskiyince

Kanıt şu durumlarda bayatlar: Defender platform güncellemesi (sağlayıcı DLL'inin sürümü değişir), başka bir antivirüs ürününün
kurulması ya da kaldırılması, sağlayıcının kaydının değişmesi. Dosya sınırının değişmesi kanıtı etkilemez (§14.1). Kendiliğinden
yenileme açıkken düğüm bunu bir sonraki bakımında (30 sn içinde) görür ve kanıtı kendisi yeniler (§14.2). Kapalıyken, kanıt
yenilenene kadar o düğümde sağlayıcının bir şey algılamadığı yeni dosyalar **taranmadı** biter; düğüm bunu olay **4303**
(Warning) ile yazar, `doctor` Error verir; yapılacak: §14.2'nin 3. adımı, olağan Windows güncellemesinden sonra her `worker`
düğümünde.

**En uzun ömür.** Kanıt `Yanki:Files:ScannerProofMaxAgeDays` (varsayılan 30, 1–365) günden eskiyse geçerli değildir ve o
düğümde sağlayıcının bir şey algılamadığı dosyalar, kanıt yenilenene kadar **taranmadı** biter. Kendiliğinden yenileme kanıtı
ömrünün bitmesinden bir gün önce yeniler, arada "taranmadı" biten dosya olmaz. 30 gün varsayılanı kendiliğinden yenilemeyle
de korundu: bozulan bir sağlayıcı en geç bir ayda fark edilir ve sağlıklı bir düğüm ayda yalnız bir algılama kaydı bırakır. Bu bilerek kapalı tarafa düşer: duran bir indirme
görülür, hiç taranmamış bir dosyaya "temiz" denmesi görülmez. Sağlayıcı sessizce taramayı bırakırsa (gerçek zamanlı koruma
kapatılır, motor güncellenir) kaydı ve sürümü değişmez; kanıtın yaşı bu durumu en geç bu kadar günde sınırlar.

- Kendiliğinden yenileme kapalıyken bitişten **yedi gün önce** başlayarak `doctor` Warning verir ve bitiş anını yazar
  (`proofExpiresAt`); her `worker` düğümü günde bir olay **4313** (Warning) yazar. Bittiğinde `doctor` Error verir ve açıkça
  "EXPIRED" der; düğüm olay **4303**'ü (Warning) dosya beklemeden, kuyruk bakımında (30 sn) yazar.
- Yapılacak (kapalıyken): bitişten önce, olağan bakım penceresinde her `worker` düğümünde §14.2'nin 3. adımı. Bitmişse aynı
  adım; ondan sonra tamamlanan dosyalar yeniden kanıtla değerlendirilir, arada "taranmadı" biten dosyalar yeniden taranmaz
  (§14.5).

**Defender'ın kendi durumu.** Kayıtlı tek AMSI sağlayıcısı Microsoft Defender ise düğüm Defender'ın durumunu belgelenmiş
yönetim sınıfından, **yalnız okuyarak** alır: WMI ad alanı `root\Microsoft\Windows\Defender`, sınıf `MSFT_MpComputerStatus`,
alanlar `AMRunningMode`, `AMServiceEnabled`, `AntivirusEnabled`, `RealTimeProtectionEnabled`. Bir tarama kanıta güvenmeden önce
okunur (en çok dakikada bir; `doctor` her çalışmada yeniden okur). Gerçek zamanlı koruma ya da virüs koruması kapalıysa
(`RealTimeProtectionEnabled` / `AntivirusEnabled` false) ya da kötü amaçlı yazılım hizmeti normal çalışmıyorsa
(`AMServiceEnabled` false ya da `AMRunningMode` `Normal` dışında: `Passive`, `EDR Block Mode` ve tanınmayan her değer) kanıt
geçerli sayılmaz, sağlayıcının bir şey algılamadığı dosyalar **taranmadı** biter (dosyalar yine sağlayıcıya verilir), `doctor` Error verir ve nedeni `defenderStatus`'ta yazar; durum her
değiştiğinde olay **4314** yazılır. Durum düzelince (koruma açılınca) aynı kanıt yeniden geçerlidir; yeni bir kanıt gerekmez,
ama yaşı işlemeye devam eder. Kendiliğinden yenileme Defender kapalı ya da pasifken kanıt yapmaz.

Durum **okunamıyorsa** (hizmet hesabının ad alanında okuma hakkı yok, sınıf ya da ad alanı yok, beklenen alanlar eksik)
düğüm bunu "bilinmiyor" sayar: kanıt bu yüzden geçersiz sayılmaz, tek güvence kanıtın en uzun ömrüdür, `doctor` Warning verir
ve `defenderStatus` "status unknown" ile nedenini yazar. Nedeni: okuma hakkı hizmet hesabına ve ortama göre değişir;
okunamaması Defender'ın kapalı olduğunu göstermez ve kapalı tarafa düşmek her böyle düğümde bütün dosyaları kalıcı olarak
"taranmadı" bırakırdı. Kurulumdan sonra `doctor`'da `defenderStatus`'ın "active" olduğuna bakın; "status unknown" ise hizmet
hesabına `root\Microsoft\Windows\Defender` ad alanında okuma hakkı verin.

**Sınırları.** Kural yalnız kayıtlı **tek** sağlayıcı Defender iken uygulanır. Başka bir ürünün AMSI sağlayıcısı kayıtlıysa
(Defender'la birlikte de) Defender'ın durumu kuralı belirlemez; o zaman güvence yalnız kanıt ve en uzun ömrüdür (`doctor`
`defenderStatus`'ta "not applicable" yazar). Durumun "açık" demesi AMSI'nin her arabelleği taradığını kanıtlamaz (onu kanıt
kanıtlar); imza ya da motor güncellemesi kaydı değiştirmez ve durumda görünmez. AMSI'nin gerçek zamanlı koruma kapalıyken ya
da pasif kipte ne yanıt verdiği belgelenmemiştir ve laboratuvarda gösterilmedi (Defender'ın bir ayarını değiştirmeyi ister;
buna izin verilmedi, `docs/m4-measurements.md` §12.6). Kuralın o durumda kanıtı geçersiz sayması bu yüzdendir.

### 14.4 `doctor`'ın `files-scanner` satırı

| Ayrıntı | Anlamı |
|---|---|
| `scanning` | `Yanki:Files:ScanWithAmsi` (`on`/`off`) |
| `provider`, `providerVersion` | Şu an kayıtlı sağlayıcı(lar): CLSID ve ad; DLL'in dosya sürümü ve adı |
| `proof`, `provenBytes`, `proofCheckedAt`, `proofAgeDays` | Bu düğümün kanıtı: geçerli mi, değilse neden; hangi boyutta, ne zaman, kaç gün önce |
| `proofMaxAgeDays`, `proofExpiresAt` | Kanıtın en uzun ömrü (`Yanki:Files:ScannerProofMaxAgeDays`) ve kanıtın biteceği an (§14.3) |
| `proofRenewal` | Kanıtı kim yapar: `automatic` (çalışan `worker` kendisi) ya da `off` (yalnız `doctor --prove-scanner`), §14.2 |
| `defenderStatus` | Defender'ın durumu: `active`, `real-time protection off`, `not running normally`, `status unknown (neden)` ya da sağlayıcı tek başına Defender değilse `not applicable` (§14.3) |
| `fileLimitBytes` | Yürürlükteki dosya sınırı (politika) |
| `thisNodeScans`, `thisNodePublishes` | Bu düğüm tarar mı; sonucu kendisi mi yayınlar (`api` rolü) yoksa `api` düğümlerinin aldığı `file-verdict-publish` işine mi devreder |
| `scanners`, `publishers` | Canlı `worker` düğümleri kanıtlarıyla (algıladı mı, ne zaman), canlı `api` düğümleri |
| `failedLast24h`, `notScannedLast24h` | Son 24 saatte "taranamadı" ve "taranmadı" biten dosya sayısı |
| `stuckCalls`, `stuckSince` | Çalışan hizmetin dakikalık serisine (`files.scan_stuck_calls`) göre bu düğümde takılı sağlayıcı çağrısı sayısı ve ne zamandan beri; hizmet son dakikalarda satır yazmadıysa "unknown" (§14.6) |

Önem: `worker` olmayan düğümde Ok; tarama kapalıysa Warning; takılı çağrı varsa, sağlayıcı yoksa, kanıt geçerli değilse, bitmişse ya da
Defender'ın durumu kapalı/pasif diyorsa Error (iletisi kendiliğinden yenilemenin açık olup olmadığını söyler); kendiliğinden
yenileme kapalıyken kanıt yedi gün içinde bitecekse, Defender'ın durumu okunamıyorsa ya da son 24 saatte taranamayan dosya varsa
Warning. Çalışan hizmetin kendiliğinden yenilemesi başarısız oluyorsa bunu düğümün sağlığı (`files-scanner`, Degraded) ve olay
4319 söyler; `doctor` başka bir süreçtir, saklı başarısız denemeyi "the last proof attempt did not detect" diye gösterir.
**Pay yazılmamış düğümde** (`Yanki:Files:ShareUnc` boş: dosyalar o düğümde kapalıdır, yükleme ve indirme 503 verir) satır
`files-share` satırından sert değildir (M4): Error olacak her durum Warning olur, ileti "Files are off on this node
(Yanki:Files:ShareUnc is not set), so nothing is scanned here; once a share is configured this is an error: …" diye başlar ve
asıl sebebi yazar, ayrıntılarda `share: not configured` görünür. Pay yazılır yazılmaz satır yine yukarıdaki gibidir. Dosyalarla
açılacak bir düğümde §14.2'nin adımları payla birlikte yapılır.

### 14.5 Kullanıcılar için durumlar

- **Taranıyor**: iş henüz bitmedi; dosya indirilemez.
- **Temiz**: indirilebilir.
- **Zararlı**: tarayıcı zararlı dedi (geçerli kanıt olsun olmasın) ya da dosya sistemi içeriği virüslü diye reddetti (sunucunun
  gerçek zamanlı koruması, §13.1). İçerik paydan silinir; ek satırı ve bir denetim satırı (`audit_logs`, eylem `file.harmful`,
  hedef ek kimliği, yani admin panelinin zararlı listesindeki satırın kimliği; verisinde gönderen, tamamlanma anı, tür, boyut,
  SHA-256, kaynağı (`cause`: `scanner` ya da `file-system` ve reddin adımı `site`), tarayıcının sonucu ve düğüm; konuşma, mesaj ve
  dosya adı yok, `docs/data-model.md`) kalır. Dosya sistemi bir dosyanın parçasını henüz ek satırı yokken reddettiyse ek
  satırı o an zararlı olarak yazılır (SHA-256'sı yoktur, tamamlanma anı reddin anıdır) ve dosya listede öteki zararlı
  dosyalar gibi görünür; bir küçük resmin parçası reddedildiyse yükleme iptal edilir ve denetim satırı yükleme kimliğiyle
  yazılır (küçük resimler listelenmez). Dosyanın küçük resmi de silinir; dosya zararlı bulunduktan
  sonra tamamlanan bir küçük resim taranmaz, zararlı biter ve o da silinir. Silme o an başarısız olursa
  (pay erişilemez, dosyada açık bir tutamaç) olay **4302** yazılır ve satır `scan_status = 2`, `content_deleted_at` boş kalır;
  süpürücü (§13.6) bu satırları bulup içeriği sonra siler. Hiç kimse, gönderen dahil, dosyayı hiçbir yoldan alamaz.
- **Taranamadı**: bir parçanın baytları kaydıyla uyuşmadı, tarayıcı denemeler bitene kadar hata verdi (düğümün geçerli kanıtı
  olsun olmasın: hata her düğümde aynı denemelerle yinelenir; bir yinelemenin algılaması zararlı, kanıtsız düğümde "bir şey
  bulmadı" yanıtı taranmadı biter) (ya da yönetici politikası içeriği engelledi,
  ya da sağlayıcı bir risk düzeyi bildirdi), tarama `Yanki:Files:ScanDeadlineMinutes` (60 dk) içinde bitmedi, iş ölü kutusuna
  düştü ya da içerik pay ulaşılabilirken paydan kayboldu (olay 4321 yazar, 4300 değil; §13.1, §13.3). Kalıcıdır (onun yerine yalnız geç dönüp "zararlı" diyen bir tarama geçebilir, §14.6) ve dosya hiçbir zaman indirilemez. Her biri olay **4300** (Warning) yazar; admin panelinin "taranamayan
  dosyalar" listesi ve `doctor` satırı gösterir. Kullanıcı dosyayı yeniden yükleyebilir.
- **Taranmadı**: tarama kapalı, sağlayıcı yok, dosya sağlayıcının okuduğu gösterilen boyuttan büyük, ya da düğümün geçerli
  kanıtı yok (yok, bayat, süresi dolmuş ya da Defender kapalı/pasif) ve sağlayıcı bir şey algılamadı (hata verdiyse dosya
  taranamadı biter, yukarıda). Dosya
  her yerde "taranmadı" diye işaretli görünür ve yalnız yönetici admin panelinde "taranmadan indirilebilir" ayarını açtıysa
  indirilebilir (K5); varsayılan olarak indirilemez. Ayar açıkken sağlayıcının algılamadığı zararlı bir dosya da indirilir;
  algıladığı dosya zararlı biter (§14.1). Kanıt sonradan yapılınca eski dosyalar yeniden taranmaz.

### 14.6 Kuyruk, olaylar ve metrikler

- Tarama işinin talebi `Yanki:Files:ScanJobStaleSeconds`'tan (300 sn) eskiyse geri alınır; beş denemeden sonra iş ölü kutusuna
  düşer ve dosya "taranamadı" olur. Çalışan bir işçi, o an yürüttüğü işlerin taleplerini 30 saniyede bir yeniler (sağlayıcı
  çağrısı takılı olsa da); bu süreden eski bir talep ölmüş ya da SQL'e ulaşamayan bir işçinindir. Her `worker` düğümü 30 saniyede bir canlı işi olmayan bekleyen dosyaları bulur: süresi
  geçmişse "taranamadı (süre)", son işi ölü kutusundaysa "taranamadı (ölü kutusu)" yazar, değilse yeni iş ekler.
- Pay o an okunamazsa (kesinti, erişim reddi) ya da düğüm kapanırken tarama yarıda kalırsa deneme **harcanmaz**: iş biter ve
  dosya bekler kalır, bakım ona yeni iş verir. Böyle bir kesinti yalnız tarama süresini (60 dk) aşarsa dosyayı "taranamadı
  (süre)" yapar; ölü kutusu sağlayıcının ya da denetimin kendisinin tekrarlayan hatalarına kalır.
- Sonucu yazan işlem, `rev` aldığında o `rev`'in yayın işini (`file-verdict-publish`) aynı işlemde yazar; bu iş güvenlik
  ağıdır: sonucu yazıp yayınlayamadan duran düğüm yayını kaybetmez ve yalnız `worker` rolündeki düğümün sonucu yalnız bu yolla
  yayınlanır (işi bir `api` düğümü alır; olay 4701, 4702: başarısız tur ve deneme). Tarama `api` rolünü de taşıyan düğümde
  sonucu ayrıca hemen yayınlar (okuyan "temiz"i işin yoklamasını beklemeden görür) ve yayın başarılıysa aynı `rev`'in işini
  anahtarıyla tamamlar; iş o sırada başka bir `api` düğümünce alınmamışsa bir daha çalışmaz. Böylece olağan durumda sonuç bir
  kez okunur ve üyelere bir kez yayılır; iş yazımla tamamlama arasındaki kısa anda alınmışsa aynı `rev` ikinci kez gelir, bu
  istemcinin vardığı durumu değiştirmez. Doğrudan yayın başarısızsa iş olduğu gibi kalır ve yayınlar (olay 4305); iş
  tamamlanamazsa (olay 4315) aynı `rev` bir kez daha yayınlanır. İşaretli (`deleted_at`: iptal edilmiş, mesajı silinmiş) ya da silinmiş satırın işi sonuç
  yazmadan biter; bakım ona yeni iş vermez.
- **Takılan sağlayıcı çağrısı.** Sağlayıcı çağrısı eşzamanlıdır ve iptal edilemez. Dosyasının tarama süresi
  (`Yanki:Files:ScanDeadlineMinutes`, 60 dk) dolduğunda hâlâ dönmemiş çağrı **takılı** sayılır. Süre denetimi tarama
  yuvalarını beklemez, bakım kendi döngüsünde 30 saniyede bir çalışır: takılı çağrının dosyası ve arkasında kuyrukta bekleyen
  her dosya kendi süresi dolunca **taranamadı (süre)** olur. Çağrı sonradan dönerse kural, sonucu yazanın kuralıdır: zararlı
  her durumun yerine geçer, zararlının yerine hiçbir şey geçmez. Geç dönen **zararlı** yanıt bu yüzden olağan yoldaki gibi
  yazılır (içerik paydan silinir, denetim satırı ve olay 4301 yazılır, dosya bir mesaja bağlıysa istemcilere değişiklik
  gider; dosya zaten zararlıysa hiçbir şey değişmez); geç dönen her başka yanıt atılır (olay **4317**) ve hâlâ bekleyen
  dosya taranamadı (süre) olur. Bakımın ve yazımın sırası sonucu değiştirmez. Takılı çağrı yüksek sesle söylenir: olay **4316** (Error, çağrı başına bir kez), sayaç
  `yanki.files.scan.stuck_calls` ve dakikalık serisi `files.scan_stuck_calls`, düğümün sağlığında `files-scanner` girdisi
  **bozulmuş** (Degraded; düğüm hazır kalır, `/readyz` 200, sohbet sürer) ve `doctor`'ın `files-scanner` satırı kaç çağrının
  ne zamandan beri takılı olduğunu yazarak Error verir. İş parçacığı terk edilmez, yeni yuva açılmaz: iki çağrı takılıysa
  düğüm yeni dosya taramaz (dosyalar süreleri dolunca taranamadı biter; başka `worker` düğümü varsa işi o alır).
  **Çıkış hizmetin yeniden başlatılmasıdır**; sağlayıcının neden takıldığı (güncelleme, bozuk kurulum) Defender'ın ya da
  ürünün kendi günlüğündedir. Yeniden başlatmadan sonra takılı çağrıların dosyaları zaten taranamadı bitmiştir; operatör
  isterse kullanıcı yeniden yükler.
- Olaylar 4300–4323: 4300 taranamadı, 4301 zararlı bulundu, 4302 zararlı içerik silinemedi (süpürücüye kaldı), 4303 geçerli
  kanıt yok, 4304 bir deneme başarısız, 4305 doğrudan yayın başarısız (yayın işi yayınlar),
  4306 kuyruk bakımı başarısız, 4307 sonuç yazıcısı kayıtlı değil (Error), 4308 kuyruk bakımı özeti, 4309 talep başka işçiye
  geçti, 4310 kanıt denemesi, 4311 pay o an okunamadı (yeniden denenir), 4312 tarama düğüm kapanırken yarıda kaldı, 4313
  kanıt yakında bitiyor (günde bir, yedi gün önceden), 4314 Defender'ın durumu değişti (etkin değilse ya da okunamıyorsa
  Warning), 4315 doğrudan yayınlanan sonucun yayın işi tamamlanamadı (iş aynı `rev`'i bir kez daha yayınlar), 4316
  sağlayıcı çağrısı takıldı (Error), 4317 geç dönen çağrının sonucu atıldı, 4318 kanıt kendiliğinden yenilendi, 4319
  kendiliğinden kanıt başarısız (başarılı olana kadar bir kez), 4320 dosya sistemi içeriği virüslü diye reddetti (adımıyla ve
  Windows'un koduyla: `WindowsError` 225 ya da 226),
  4321 içerik pay ulaşılabilirken paydan kayboldu (adımıyla), 4322 kendiliğinden kanıt çalışamıyor (`Yanki:Node:Id` yok; bir
  kez), 4323 düğümün kendi kanıtının sağlayıcı çağrısı beş dakikadır dönmüyor (Error, bir kez). Hiçbiri dosya adı, kullanıcı ya da konuşma taşımaz.
- Metrikler (`Yanki.Files` ölçeri): `yanki.files.verdicts` (`outcome`: `clean`, `harmful`, `failed`, `not_scanned`; `detail`,
  `content_missing` dahil;
  `kind`: `file`, `thumbnail`), `yanki.files.check_duration` (`mode`: `hash`, `scan`; ms) ve `yanki.files.scan_duration` (yalnız
  sağlayıcı çağrısı; ms) ve `yanki.files.scan.stuck_calls` (takılı çağrılar). Dakikalık serilere (§12) zararlı ve taranamadı
  sonuçların sayısı (`files.verdicts{outcome=…}`), denetim süresi (`files.check_ms`) ve takılı çağrılar
  (`files.scan_stuck_calls`) girer.

---

## 15. Masaüstü güncellemeleri (M4)

Masaüstü uygulaması (ince Tauri kabuğu) kendini sunucudaki iki oturumsuz uçtan günceller: `GET /updates/desktop/manifest`
(imzalı bildirim) ve `GET /updates/desktop/packages/{sürüm}` (paket). Tel kuralları `docs/protocol.md` "Güncellemeler (M4; T5,
T6)"tedir; tablolar `docs/data-model.md`'de (`desktop_releases`, `desktop_update_envelopes`). Masaüstünün **neyi kuracağına
imzalar karar verir**, sunucu değil: düğüm yalnız saklananı verir. İki ayrı imza vardır ve ikisi de kabukta doğrulanır:

- **Paketin Authenticode imzası** (MSI'ın kendisinde; `m4-desktop-msi`'ın imzalama adımı): kabuk beklenen imzalayanı kimliğiyle
  denetler.
- **Bildirimin güncelleme imzası** (ECDSA P-256 / SHA-256): sürümü, paketin boyutunu ve SHA-256'sını ve geri gitmeyen bir sıra
  numarasını (`sequence`) imzalar. Kabuk yalnız içine derlenmiş açık anahtarlardan birinin imzasını kabul eder.

### 15.1 Güncelleme anahtarı (K3)

- **Anahtar sunucuda durmaz.** Ne düğümde, ne depoda, ne CI'da. `yanki updates sign` anahtarın bulunduğu makinede çalışır,
  hiçbir veritabanına bağlanmaz ve yapılandırma okumaz; çıktısı bir zarf dosyasıdır (birkaç yüz bayt, gizli değildir).
- Anahtar Windows'un elindedir: bir sertifikanın özel anahtarı, `My` deposunda (`--store CurrentUser` varsayılan ya da
  `LocalMachine`), parmak iziyle bulunur (`--thumbprint`). Anahtar yazılım anahtar deposunda ya da CNG sağlayıcısı olan bir
  donanım modülünde (akıllı kart, HSM) durabilir; komut onu dışa aktarmaz, modül PIN isteyebilir. Anahtar **ECDSA P-256**
  olmalıdır. Sertifikanın kendisi önemsizdir (kabuk sertifikayı değil açık anahtarı taşır): süresi, vereni ve zinciri
  denetlenmez, kendinden imzalı olabilir.
- Zarftaki `keyId` açık anahtarın kimliğidir (SubjectPublicKeyInfo'nun SHA-256'sının ilk 8 baytı, 16 küçük harf onaltılık
  rakam). `sign` onu imzaladıktan hemen sonra yazar; zarf dosyasında da `keyId` alanı olarak durur.
- **Düğüm hangi anahtarlara güvenildiğini bilir**: `Yanki:Updates:TrustedKeyIds` (`docs/configuration.md`). Liste, masaüstü
  kabuğuna derlenmiş anahtarların kimlikleridir: kabuğu derleyen, içine koyduğu her açık anahtarın `keyId`'sini buraya aynen
  verir (deneme anahtarınınki M4'te; üretim anahtarı kararlaştırılınca onunki). Liste `publish`, `withdraw` ya da `list`
  çalıştırılan **her düğümde** ayarlanır. `publish` ve `withdraw`, `keyId`'si listede olmayan zarfı hiçbir şey yazmadan
  reddeder ve ayarın adını ve zarfın `keyId`'sini yazar; liste boş ya da ayarlanmamışsa her zarfı reddeder ve önce listenin
  ayarlanmasını ister. Gerekçe: yanlış anahtarla (ör. deneme anahtarı ya da değiştirilmiş eski anahtar) imzalanmış bir zarf
  yayımlansaydı her kabuk onu reddederdi ve o sürüm bir daha yayımlanamazdı. `list`, verilen zarfın anahtarının yanında listede
  olup olmadığını yazar. Anahtar değiştirilirken (aşağıda) yeni anahtarın kimliği, onu taşıyan kabuk sürümünü masaüstleri kurduktan
  sonra, yeni anahtarla ilk imzadan önce listeye eklenir; eskisi, onunla imza bittiğinde çıkarılır.
- **M4'te deneme anahtarı** kullanılır (laboratuvar ve CI turu). Üretim anahtarının türü ve kimde, hangi makinede ya da modülde
  duracağı M7'nin sürüm adayından önce kararlaştırılır. Anahtar değiştirmek iki adımdır: önce yeni anahtarı da taşıyan bir kabuk
  sürümü eski anahtarla imzalanıp yayımlanır, masaüstleri onu kurduktan sonra yeni anahtarla imzalanmaya başlanır.
- Anahtar ele geçirildiyse: o anahtarla imzalanmış her bildirim kabuğa geçerli görünür; kabuğu koruyan yalnız paketin
  Authenticode denetimi kalır (beklenen imzalayan). Yeni anahtarı taşıyan ve eskisini bırakan bir kabuk sürümü, henüz
  ele geçirilmemiş Authenticode imzasıyla hemen yayımlanır. Anahtarı bu yüzden bir modülde ve tek bir yerde tutun.

### 15.2 Yeni sürüm yayımlamak

Sıra (her adımda kimin ne yaptığı):

1. **Derleme**: masaüstü MSI'ı yeni bir `MAJOR.MINOR.BUILD` sürümüyle derlenir ve Authenticode ile imzalanır. Bir sürüm
   yalnız bir kez yayımlanır; hatalı çıkanın yerine her zaman daha yüksek bir sürüm gelir.
2. **Sıra numarası** (bir düğümde, SQL'e erişebilen bir hesapla): `yanki updates list`. Son satır "Next sequence: N"dir.
3. **İmza** (anahtarın bulunduğu makinede, anahtarın sahibi):

   ```powershell
   yanki updates sign --thumbprint <parmak izi> --sequence <N> `
       --version 1.4.0 --package .\yanki-desktop-1.4.0.msi --out .\yanki-update-<N>.json
   ```

   Boyut ve SHA-256 paketten hesaplanır; `publishedAt` imza anıdır. Komut imzayı yazmadan önce kendisi doğrular, var olan bir
   dosyanın üstüne yazmaz.
4. **Yayın** (bir düğümde): zarf dosyasını ve **aynı** paketi düğüme kopyalayın, sonra

   ```powershell
   yanki updates publish --envelope .\yanki-update-<N>.json --package .\yanki-desktop-1.4.0.msi
   ```

   `publish` zarfın `keyId`'sinin `Yanki:Updates:TrustedKeyIds`'te olduğunu (15.1), imzanın dosyanın kendi açık anahtarıyla
   doğrulandığını, bildirimin kanonik biçimde olduğunu, bir sürüm
   sunduğunu, paketin boyutunun ve SHA-256'sının bildirimdekiyle aynı olduğunu, sürümün daha önce yayımlanmadığını (geri
   çekilmiş olsa da) ve sırasının saklanan her zarfınkinden büyük olduğunu denetler; paketi ve zarfı **tek işlemde** SQL'e
   yazar ve yazılan baytların uzunluğunu ve SHA-256'sını SQL'in içinde yeniden denetler. Paket en çok 64 MiB olabilir.
5. **Denetim**: `yanki updates list` yeni sürümü ve "Served envelope: sequence N"i gösterir. Bütün düğümler onu hemen verir;
   masaüstleri bir sonraki bakışlarında (açılışta, sonra 6 saatte bir) kurar.

Kabuk paketi `yanki-desktop-<sürüm>.bin` adıyla, `application/octet-stream` olarak alır (WebView2 `.msi` indirmesini
bitirmez; kabuk dosyayı kurarken adlandırır).

### 15.3 Geri çekme

Geri çekme **imzalı bir ifadedir**, silme değildir: sırası daha yüksek yeni bir zarf yayımlanır ve geri çekilen sürüm işaretlenir.
Kabuk kabul ettiği en yüksek sırayı saklar; geri çekmeyi gören bir kabuk, geri çekilen sürümün eski bildirimini bir daha kabul
etmez. Geri çekilen sürümün paketi her düğümde hemen `404` olur. Geri çekilen sürüm **hiçbir zaman yeniden sunulmaz** (ne
yayımlamayla ne başka bir geri çekmenin geri dönüşü olarak).

Zarf iki türlüdür:

- **Hiçbir sürüm sunmayan** (masaüstleri oldukları sürümde kalır):

  ```powershell
  yanki updates sign --thumbprint <parmak izi> --sequence <N> --offer-none --out .\yanki-withdraw-<N>.json
  ```

- **Önceki bir sürüme dönen** (yayımlanmış, geri çekilmemiş başka bir sürüm; onu henüz kurmamış masaüstlerine sunulur): o sürümün
  **kendi paketi** ve `yanki updates list`'in o sürüm için yazdığı `published-at` değeri **aynen** verilir:

  ```powershell
  yanki updates sign --thumbprint <parmak izi> --sequence <N> --version 1.3.0 `
      --package .\yanki-desktop-1.3.0.msi --published-at 2026-11-20T08:15:00.000Z --out .\yanki-withdraw-<N>.json
  ```

Sonra düğümde: `yanki updates withdraw 1.4.0 --envelope .\yanki-withdraw-<N>.json`. `withdraw` sıranın en yüksek olduğunu,
geri çekilenin yayımlanmış ve henüz geri çekilmemiş olduğunu, zarfın sunduğu sürümün (varsa) yayımlanmış, geri çekilmemiş ve
geri çekilenden başka olduğunu ve zarfın onu saklanan boyut, SHA-256 ve yayım anıyla anlattığını denetler; hepsini tek işlemde
yazar.

**Şu an sunulan sürüm dışında eski bir sürümü geri çekmek** (ör. 1.5.0 sunulurken hatalı eski 1.3.0'ı temizlemek): zarf
**şu an sunulan sürümü** (1.5.0'ı, kendi paketi ve `published-at`'iyle) sunmalıdır; yoksa geri çekme 1.5.0'ın dağıtımını da
durdururdu. `withdraw` sunulan sürüm yayımda kalırken hiçbir şey sunmayan ya da daha düşük bir sürüm sunan zarfı reddeder ve
imzalanacak değerleri yazar. 1.5.0'ın sunulması da durdurulacaksa önce 1.5.0 geri çekilir.

### 15.4 Hatalı bir sürüm çıktıysa

1. Hemen geri çekin (15.3; çoğu zaman "hiçbir sürüm sunmayan" zarfla). Kurmamış masaüstleri artık kurmaz.
2. **Kurmuş olanlar o sürümde kalır**: kabuk kendi sürümünden küçük ya da ona eşit bir sürümü kurmaz, MSI da sürüm düşürmeyi
   reddeder. Düzeltmeyi **daha yüksek** bir sürümle (ör. 1.4.1) ve bir sonraki sırayla yayımlayın (15.2); hatalı sürümdeki
   masaüstleri onu kurar.
3. Hatalı sürüm güncelleyicinin kendisini bozduysa masaüstleri kendiliğinden düzelemez: düzeltilmiş MSI'ı BT, makine kapsamındaki
   kurulumlar gibi kendi dağıtımıyla verir.

### 15.5 Komutların davranışı

- Reddedilen ya da yarıda kalan bir komut **hiçbir şeyi değiştirmez** (çıkış kodu 1, ne bulunduğunu ve ne yapılacağını söyleyen
  bir paragraf): örneğin "sıra 5 en yüksek saklanan sıra 7'den büyük değil; `--sequence 8` ya da daha büyüğüyle yeniden imzalayın".
- Aynı komutu yeniden çalıştırmak güvenlidir: aynı zarf zaten saklandıysa komut "zaten yapıldı, bir şey değişmedi" der ve 0 ile
  biter (bağlantı koptu ve işlemin tamamlanıp tamamlanmadığı bilinmiyorsa yeniden çalıştırın). O sürüm o arada geri çekildiyse
  ya da masaüstlerine artık daha yüksek bir sıra veriliyorsa `publish` bunu ayrıca yazar: eski bir `publish`'i yeniden çalıştırmak
  sürümü yeniden yayına almaz.
- İki operatör ya da iki düğüm aynı anda yayımlarsa işlemler SQL'deki bir uygulama kilidiyle sıraya girer ve sıra karar verir:
  ikincisi birincinin yazdığını görür, sırası artık büyük değilse reddedilir. Kilit 30 sn'de alınamazsa komut "SQL'e
  ulaşılamadı" gibi biter ve yeniden çalıştırılabilir.
- Her başarılı `publish` ve `withdraw`, zarfı yazdığı işlemin içinde denetim günlüğüne (`audit_logs`) bir satır yazar:
  `desktop_update.publish` ya da `desktop_update.withdraw`, hedef `desktop_release` / sürüm, verisinde sürüm, sıra ve `keyId`
  (geri çekmede zarfın sunduğu sürüm ya da `null`); aktör komutu çalıştıran Windows hesabıdır (`actor_name` `DOMAIN\hesap`,
  kullanıcı kimliği yoktur). Hiçbir şeyi değiştirmeyen yeniden çalıştırma satır yazmaz (`docs/data-model.md`).
- `publish`, `withdraw` ve `list` düğümün yapılandırmasıyla SQL'e bağlanır (`--data-dir`, `--set` diğer komutlardaki gibi); düğümü
  başlatmaz, hiçbir şey dinlemez, herhangi bir rolde çalışır.

### 15.6 Uçların bedeli ve düğümün korunması

- **Bildirim**: istek başına `desktop_update_envelopes`'te tek bir geriye doğru anahtar araması (birkaç satırlık tablo); ölçüm:
  istek başına ~0,5 ms (işlem içi sınama sunucusu, LocalDB, tanı amaçlı). On bin masaüstü 6 saatte bir bakar: ortalama saniyede
  ~0,5 istek; pazartesi sabahı on bin açılış yarım saate yayılsa saniyede ~6 istek.
- **Paket**: istek başına `desktop_releases`'te tek bir anahtar araması (paket sütunu okunmaz); aynı sorgu sürümün en yüksek
  iki zarftan biri tarafından sunulup sunulmadığını da söyler. **Sunulan sürümler** (masaüstlerine şimdi ve hemen önce sunulan)
  düğümün belleğindeki önbellekten verilir: her düğüm böyle bir sürümün paketini SQL'den **bir kez** okur (15 MB'ta ~70–80 ms;
  okuma isteğe değil düğümün ömrüne bağlıdır, vazgeçen istemci okumayı durdurmaz), uzunluğunu ve SHA-256'sını satırınkiyle
  denetler (olay **4901**, Information); tutmuyorsa paketi vermez ve o sürümü SQL'den bir daha okumaz (olay **4902**, Error; o
  sürümü geri çekip yeni sürüm yayımlayın). Önbellek en çok iki sürüm tutar (en çok 2 × 64 MiB, pratikte ~30 MB). Paket her
  isteğe aynı arabellekten yazılır; istek başına kopya yoktur (ölçüm: aynı anda on 15 MB indirme süreçte toplam ~3,3 MiB ayırdı).
  **Neden doğrudan SQL'den akıtılmıyor**: akıtma, her indirme boyunca bir SQL bağlantısını ve bir SQL işçisini istemcinin
  hızına bağlar (yavaş bağlantıdaki bir masaüstünde onlarca saniye); sabah açılışında yüzlerce eşzamanlı indirme, sohbetin
  kullandığı bağlantı havuzunu boşaltırdı. Önbellekten verilen indirme hiçbir SQL bağlantısı tutmaz.
- **Sunulmayan eski sürümler** (yayımlanmış, geri çekilmemiş, ama en yüksek iki zarfın hiçbiri sunmuyor) önbelleğe girmez: SQL'den
  akıtılır, düğüm başına aynı anda en çok **iki** tane; fazlası hemen `503` alır (olay 1091, tür `update_streams_busy`). Kabuk
  yalnız kendisine sunulanı indirir, bu yüzden bu yol seyrektir; sırayla eski sürümleri isteyen biri önbelleği döndüremez,
  düğüme kopya tutturamaz, SQL'den en çok iki akış okutabilir.
- Geri çekme her düğümde commit'iyle geçerlidir: paket isteği her seferinde satırı okur.
- Uçlar oturumsuzdur ve yalnız `api` düğümlerinde açıktır; sürüm bilgisi gizli değildir. SQL'e ulaşılamazken ikisi de `503`
  verir (olay 1091, saniyede en çok bir satır).
- **Kalan risk** (M4'te bildirimin bitiş zamanı yoktur): daha yeni sırayı henüz görmemiş bir kabuğa, sunucunun yanıtlarını
  denetleyen biri eski imzalı bir bildirimi verebilir (aynı kişi güncellemeyi hiç vermeyebilir de). Bitiş zamanı M7'nin
  sertleştirme işidir.

### 15.7 Masaüstünün tarafı

Güncelleyici kabuğun kendi kodudur (`clients/apps/desktop/src-tauri/src/update.rs`; README "Güncelleyici"). Masaüstüne neyi
kuracağını iki imza söyler, ikisi de masaüstünde doğrulanır; sunucu, ağ ve penceredeki sayfa buna karışamaz.

**Ne zaman bakar.** Açılıştan 20 sn ile 3 dk arasında rastgele bir anda, sonra 6 saatte bir (her seferinde 0–60 dk rastgele
sapmayla) ve sayfa "bak" dediğinde; sayfanın isteği on dakikada en çok bir kez ve süren bir bakış yokken yerine getirilir.
Bildirimi kabuk kendisi alır: sabitlenmiş kökenden (o yoksa aynı adresle önceki çalışmada sabitlenen kökenden, o da yoksa
yapılandırılan adresin kökeninden) `GET /updates/desktop/manifest`. On bin masaüstünün ortalama yükü 15.6'dadır.

**Nasıl indirir.** Önce WebView2'nin kendi ağ yığınıyla (uygulamanın geri kalanıyla aynı proxy, PAC ve sertifika davranışı).
Bunun dayandığı DevTools yöntemi yoksa ya da hata verirse aynı istek **WinHTTP** ile yinelenir: Windows'un belgeli arayüzü,
makinenin proxy ayarı (otomatik algılama, PAC ya da sabit proxy; Windows 8.1 ve sonrası), Windows sertifika deposu, çerez
yok. İkinci yol yalnız birinci başarısız olunca kullanılır; gelen baytlara iki yolda da aynı denetimler uygulanır. Proxy
kimlik doğrulaması isteyen (407) bir proxy'de ikinci yol sınanmadı (laboratuvar listesinde).

**Ne yapar** (sırayla; biri tutmazsa durur ve bir sonraki bakışı bekler):

1. Bildirim zarfının anahtarı kabuğa derlenmiş anahtarlardan biri mi, imza tutuyor mu, ürün, platform ve kanal kendisininki
   mi, sıra kabul ettiği en yüksek sıradan geri mi gidiyor (protokolün "Kabuğun kuralı").
2. Kabul ettiği sırayı **önce saklar**, sonra davranır: `%LOCALAPPDATA%\Yanki\Desktop\update-state.json` (yalnız kabuk
   yazar; sayfanın dosya sistemine yolu yoktur). Saklayamazsa (disk dolu) hiçbir şey yapmaz.
3. Bildirim sürüm sunmuyorsa (geri çekme) ya da çalışan sürümü sunuyorsa bir şey yapmaz (`update.current`). Çalışandan
   **küçük** bir sürüm sunuyorsa onu reddeder (`update.refused`, aşağıda): hiçbir şey indirmez, durum boşa döner, sırayı
   yine de saklar (daha eski bir zarfın yeniden gösterilmesi reddedilmeye devam eder). Büyük ve küçük, kabuğun "daha yeni"
   kararındaki karşılaştırmadır (`MAJOR.MINOR.BUILD`, parça parça sayı olarak).
4. **Kurulum türü** (kurucunun `SOFTWARE\Yanki\Desktop\InstallDir` değeri): makinede makine kurulumu varsa (HKLM'de
   `InstallDir` mevcut) kabuk hangi klasörden çalışırsa çalışsın yalnız "yeni sürüm var" der, hiçbir şey indirmez;
   güncellemeyi BT aynı MSI ile dağıtır (K4; kullanıcının kendi kopyası da böyle, 17.1). Makine kurulumu yokken HKCU'nun
   klasöründe çalışıyorsa (kullanıcının kendine kurduğu) kendini günceller. İkisi de değilse (kurulmamış, kopyalanmış
   klasör) hiç bakmaz.
5. Paketi kabuğun kendi klasörüne (`...\Desktop\updates\`) indirir; boyutu ve SHA-256'yı imzalı bildirimle karşılaştırır.
   Reddettiği bir paketi her bakışta yeniden indirmez: imzalayanı reddedilen paket (aynı SHA-256) bir daha indirilmez,
   imzalı olmayan baytlar geldiyse aynı paket bir gün sonra yeniden indirilir; yeni bir zarf (başka SHA-256) hemen.
6. Dosyayı kimsenin yazamayacağı, adını değiştiremeyeceği ve silemeyeceği biçimde açar; aynı tanıtıcıdan boyutu, SHA-256'yı
   ve **Authenticode** imzasını (dosyanın kendi gömülü imzası, Windows'un güvendiği bir köke zincir, kod imzalama; iptal
   listesi çevrimiçi denetlenmez) yeniden denetler ve imzalayanı **kimliğiyle** karşılaştırır: imzalayan sertifikanın açık
   anahtarının SHA-256'sı kabuğa derlenmiş listede olmalıdır (görünen ad değil; liste sertifika değişimine izin verir).
7. Kullanıcı uzaktayken (pencere kapalı, tepside; ya da on dakikadır klavye ve fare kullanılmamış) bildirimi bir kez daha
   alır: paket hâlâ sunuluyorsa (aynı sürüm, aynı SHA-256; arada geri çekilmemiş ve daha yenisi çıkmamış) aynı denetimi bir
   kez daha yapar ve tanıtıcı açıkken `msiexec /i <dosya> /qn /norestart RELAUNCH=1`'i başlatır. Paket artık sunulmuyorsa
   silinir ve hiçbir şey kurulmaz.
8. Başlattığı `msiexec`'i **beş saniye** izler (tanıtıcı hâlâ açık). Kurulum başlamadan gelen retler bu sürede döner:
   kurulumun yasak olduğu paket açılırken, başka bir kurulumun sürdüğü kurulumun ilk adımında; Windows Installer hizmetinin
   soğuk başlaması bir iki saniye ekler. Daha uzun beklemek yalnız sürmekte olan kurulumu geciktirirdi (paketin Yeniden
   Başlatma Yöneticisi `InstallValidate`'te hâlâ bekleyen kabuğu kapatır). Kimse beklemez: devir yalnız kullanıcı uzaktayken
   yapılır. Sonuç `msiexec`'in çıkış kodudur:

   | `msiexec` | Kabuk ne yapar | Kullanıcı ne görür | Günlük |
   |---|---|---|---|
   | Beş saniyenin sonunda hâlâ çalışıyor, ya da 0, 3010 (1641) ile bitti | Kurulum sürüyor: kabuk kapanır; kurucu dosyaları değiştirir ve yeni sürümü `--after-update` ile açar (devir pencere tepsideyken yapıldıysa yeni sürüm de tepside açılır) | "Yeniden başlıyor", sonra "güncellendi" | `update.installer-running` (`code` yoksa süreç sürüyordu) |
   | 1618 (başka bir kurulum sürüyor: Windows Update, yazılım dağıtımı, başka bir MSI) | Hiçbir şey kurulmadı, paket sağlam: uygulama açık kalır, doğrulanmış paket saklanır, deneme sayılmaz. En erken **15 dakika** sonra (15–20 dk arası rastgele bir anda) yeniden bakar ve yine kullanıcı uzaktayken devreder; arada sayfanın "bak"ı devri öne almaz. Döngü olmaz: her deneme sessiz anı ve bildirimin yeniden alınmasını bekler | "Hazır, uzaklaştığınızda yeniden başlayacak" kalır | `update.install-busy`, sonra `update.not-installing` (`another installation was running`) ya da yeni devir |
   | Başka her kod (ör. 1625: kullanıcı kurulumu ilkeyle yasak; 1603) | Kurulum başlamadan reddedildi: uygulama açık kalır, durum "kurulamadı" olur, kod kaydedilir; o paket kullanıcı istemeden yeniden denenmez (aşağıda) | "Kurulamadı; tepsi menüsünden yeniden deneyin ya da BT'ye başvurun" | `update.install-refused` (`code`) |

**Kurulum başarısız olursa** eski sürüm kurulu kalır. Kurulum başlamadan reddedildiyse (8. adım) uygulama hiç kapanmaz.
Kabuk kapandıktan sonra başarısız olduysa uygulama kullanıcı yeniden açana kadar kapalıdır; açılışta sürüm değişmemişse
(`update.install-failed`) durum "kurulamadı" olur. Her iki durumda da o paket kullanıcı istemeden yeniden denenmez (17.1,
liderin ikinci kuralı); daha yeni bir paket (yeni sürüm ya da yeniden yayımlanmış paket) hemen denenir.

**Kullanıcının yeniden denemesi.** Durum "kurulamadı" iken (yalnız kullanıcının kendi kopyasında) tepsi simgesinin menüsünde
**"Güncellemeyi yeniden dene"** (İngilizce Windows'ta "Try the update again") bulunur. Seçilince o paketin bir kez daha
devredilmesine izin verilir ve kabuk hemen bakar; devir yine kullanıcı uzaktayken (pencere tepsideyken hemen) yapılır ve
uygulama kurulum için kapanır. Aynı paket için günde en çok bir kez: deneme yine başarısız olursa öğe ertesi güne kadar
menüde görünmez, böylece kurulumun hiç olamayacağı bir makinede uygulama tekrar tekrar kapanmaz. Sayfanın bu yola erişimi
yoktur (köprü değişmedi). **Yöneticinin yapacağı**: kodu günlükten okuyun (`update.install-refused` ya da açılıştaki
`update.install-failed`'in `code`'u; kabuk kapandıktan sonraki bir hatanın kodu kabukta yoktur, Windows Uygulama
günlüğünde MsiInstaller kaynağının 1033 olayındadır). 1625'te kullanıcı kurulumuna izin verin ya da uygulamayı makineye
kurun (17.1); 1603'te `msiexec /i <paket> /l*v <log>` ile aynı makinede kurulumu elle deneyip logu okuyun; düzeltmeden
sonra kullanıcıya menüden yeniden denemesini söyleyin ya da düzeltilmiş paketi yayımlayın (yeni SHA-256 hemen denenir).

**Sürüm değerleri derlemede verilir, depoda durmaz.** Kabuğun güvendiği bildirim anahtarları `YANKI_UPDATE_KEYS` (açık
anahtarların SubjectPublicKeyInfo DER'i, standart base64, virgülle), beklenen imzalayanlar `YANKI_UPDATE_SIGNERS`
(imzalayan sertifikanın SubjectPublicKeyInfo'sunun SHA-256'sı, 64 küçük onaltılık rakam, virgülle) ortam değişkenleriyle
`cargo build`'e verilir; ikisi de açık değerdir, ama depoda olmadıkları için bir çatallamanın ya da geliştiricinin
derlemesi hiçbir şey kurmaz. Anahtar yoksa kabuk hiç bakmaz; imzalayan yoksa yalnız "yeni sürüm var" der. Biçimi
yanlış bir değer derlemeyi durdurur. `YANKI_UPDATE_KEYS`'teki her anahtarın `keyId`'si düğümlerin
`Yanki:Updates:TrustedKeyIds` listesine aynen yazılır (15.1). Sürüm numarası kabuğun `Cargo.toml`'undaki `version`'dır ve
MSI'ın sürümüyle aynı olmalıdır.

**Kullanıcı ne görür.** Pencerenin köşesinde küçük, odak almayan bir not (yalnız masaüstü uygulamasında): BT'nin kopyasında
"yeni sürüm çıktı, BT güncelleyecek"; kendi kopyasında "yeni sürüm hazırlanıyor", "hazır, uzaklaştığınızda yeniden
başlayacak", "yeniden başlıyor"; yeni sürüm açıldığında "güncellendi"; kurulum olmadıysa "yeni sürüm kurulamadı,
kullandığınız sürüm çalışıyor; tepsi menüsündeki 'Güncellemeyi yeniden dene' ile tekrar deneyebilir ya da BT'ye
başvurabilirsiniz". Başka bir kurulum sürdüğü için ertelenen devirde not "hazır" kalır. Soru sormaz, onay istemez. **Yönetici** ne gördüğünü
`yanki updates list` ve denetim günlüğüyle bilir; masaüstlerinin hangi sürümde olduğu sunucuya bildirilmez (M4'te yok).

**Bir masaüstü neden güncellenmedi.** Kabuğun günlüğü `%LOCALAPPDATA%\Yanki\Desktop\logs\shell.jsonl`'dir (kişisel veri
taşımaz; düğümün kökenini taşır). `update.` ile başlayan satırlar:

| Satır | Anlamı |
|---|---|
| `update.start` | Açılış: kurulum türü (`installKind`: `user`, `machine`, `none`; `kind` günlüğün kendi anahtarıdır, olayın adı), derlenmiş anahtar ve imzalayan sayısı, son denemenin sonucu (`last`) |
| `update.off` | Bakmıyor: `not installed` (kurulum klasöründe çalışmıyor) ya da `no trusted key` (anahtarsız derleme) |
| `update.manifest` | Bildirim isteği: neden (`trigger`: `schedule`, `page`, devirden önceki `hand-over`), köken, yol (`devtools`, `winhttp`), birinci yolun hatası, HTTP durumu |
| `update.refused` | Ret: `step` (`manifest`, `package`, `hand-over`) ve `reason` (`envelope`, `unknown key`, `signature`, `manifest form`, `repeated key`, `product, platform or channel`, `sequence`, `older than the running version`: geçerli bildirim çalışandan eski bir sürüm sunuyor, `offered` ve `running` iki sürümü taşır; `size`, `sha256`, `signer`, `authenticode 0x…`, `http …`, `refused before`: aynı paket daha önce reddedildi) |
| `update.current` | Kurulacak bir şey yok: bildirim çalışan sürümü sunuyor ya da hiçbir sürüm sunmuyor (geri çekme) |
| `update.not-installing` | Yeni sürüm var ama bu kopya kurmuyor: `installed for the machine`, `no pinned signer in this build`, `earlier attempts failed` |
| `update.package` | Paket indirmesi: yol, süre, hata |
| `update.offer-changed` / `update.recheck-failed` | Devirden hemen önce: paket artık sunulmuyor (geri çekildi, daha yenisi var ya da çalışandan eskisi sunuluyor: o durumda önce `update.refused` da yazılır; paket silindi) / bildirim alınamadı (devir bir sonraki bakışa kaldı) |
| `update.handed-over` | `msiexec`'e verildi (`attempt`: o paketin kaçıncı devri) |
| `update.installer-running` | İzlemenin sonu: kurulum sürüyor (`code` yok) ya da başarıyla bitti (`code` 0, 3010); kabuk kapanıyor |
| `update.install-busy` | `msiexec` 1618 döndü: başka bir kurulum sürüyor; deneme sayılmadı, paket saklandı, `retryMs` sonra yeniden |
| `update.install-refused` | `msiexec` kurulum başlamadan başka bir kodla döndü (`code`); uygulama açık, durum "kurulamadı" |
| `update.applied` / `update.install-failed` | Açılışta son devrin sonucu: yeni sürüm çalışıyor / eski sürüm hâlâ çalışıyor (`code`: devirde döndüyse `msiexec`'in kodu; `granted`: kullanıcının izni kullanılmadı) |
| `update.user-retry` | Kullanıcı tepsi menüsünden yeniden denemeyi seçti (`accepted`: izin verildi mi) |
| `tray.menu` | Tepsi menüsü yeniden kuruldu (`items`; `update-retry` yeniden deneme öğesidir) |
| `update.store-failed` | Sıra ya da deneme kaydı yazılamadı (disk); bu bakışta hiçbir şey yapılmadı |

Bildirim reddi çoğu zaman yayın tarafını gösterir (`unknown key`: kabuğa derlenmemiş anahtarla imza; `sequence`: daha eski bir
zarf ya da elle silinip yeniden kurulmuş bir veritabanı); `signer` ve `authenticode` MSI'ın imzasını ya da kabuğa derlenmiş
imzalayan listesini. `update-state.json`'u silmek kabuğun kabul ettiği sırayı, son denemeyi ve reddedilen paketi unutturur (yalnız o kullanıcının kendisi
yapabilir); masaüstü bir sonraki bakışta sunulan zarfı yeniden kabul eder.

**Reddedilen güncellemeyi kim görür.** Bir paket kurulmadığında bunu bildiren, kabuğun kendi günlüğündeki tek bir
`update.refused` satırıdır; onu BT okur. Kişi bir şey görmez (ret için not yoktur: yapabileceği bir şey yoktur) ve
sunucuya haber gitmez (masaüstleri M4'te sunucuya bir şey bildirmez). `step` reddin nerede olduğunu, `reason` nedenini
söyler; aşağıdakiler sınama derlemesinin bir koşusundan alınmış gerçek satırlardır (`t` alanı çıkarıldı):

| Ne geldi | Günlükte |
|---|---|
| Değiştirilmiş paket (bir bayt) | `{"kind":"update.refused","reason":"sha256","step":"package"}` |
| Paketi başka biri imzalamış | `{"kind":"update.refused","reason":"signer","step":"package"}` |
| Kabuğa derlenmemiş anahtarla imzalı bildirim | `{"kind":"update.refused","reason":"unknown key","step":"manifest"}` |
| Başka ürünün bildirimi | `{"kind":"update.refused","reason":"product, platform or channel","step":"manifest"}` |
| Daha eski bir zarf yeniden gösterildi | `{"kind":"update.refused","reason":"sequence","step":"manifest"}` |
| Geçerli bildirim çalışandan eski sürüm sunuyor | `{"kind":"update.refused","offered":"0.4.0","reason":"older than the running version","running":"0.5.0","step":"manifest"}` |
| Karşılaştırma için, ret değil: çalışan sürüm sunuluyor / geri çekme | `{"kind":"update.current","offered":"0.2.0"}` / `{"kind":"update.current","offered":null}` |

**Bir sürümü eskisiyle geri almak.** BT bir sürümü eskisini yeniden sunarak geri alırsa (15.3'teki önceki sürüme dönen
zarf), yeni sürümü kurmuş masaüstleri geri gitmez (tasarım gereği) ve bunu her bakışta `older than the running version` ile
yazar; onları düzeltmek için düzeltmeyi daha yüksek bir sürümle yayımlayın (15.2, 15.4).

**Laboratuvarın ve CI koşucusunun sınayacakları** (bu makinede kurulum yapılmaz, K13): gerçek `msiexec` devri ve yeniden
açılma (`--after-update`), tanıtıcı açıkken `msiexec`'in paketi okuyabilmesi, imzalı bir pakette Authenticode kabulü
(deneme sertifikasının kökü koşucuda güvenilir olmalıdır), başarısız bir kurulumdan sonra eski sürümün açılması, beş
saniyelik izlemenin gerçek kodları yakalaması (başka bir kurulum sürerken 1618, `DisableUserInstalls` ilkesiyle 1625 ve
`msiexec`'in `InstallValidate`'e kaç saniyede vardığı), PAC/WPAD ve proxy kimlik doğrulamasıyla iki yol. Senaryo: `node harness/main.ts updatereal` (yalnız CI; README).

**Laboratuvarda görülen** (2026-12-13, `docs/m4-measurements.md` §13; istemci Windows Server 2025, etkileşimli oturum yok,
makine kapsamı): bildirim WebView2'nin yolundan (`route: devtools`) doğrudan, açık proxy'den ve PAC'tan alındı; makine kurulumunda
kabuk yalnız "yeni sürüm var" dedi (`installed for the machine`) ve hiçbir şey indirmedi; geçerli imzalı ama çalışandan eski
bir sürüm sunan bildirim `older than the running version` ile reddedildi. Bunların hepsi bölüm 16'daki ilke
`UseSystemProxyResolver` = 0 ile görüldü: kabuğun varsayılan proxy çözümleyicisi açıkken **sayfanın kendisi hiçbir yapılandırmada
yüklenmedi**, proxy'siz doğrudan durumda da (WebView2 düğüme hiç bağlanmadı, sayfa `about:blank`'te kaldı); güncelleme bakışının
WebView2 yolu zaman aşımına düştü ve bildirim WinHTTP'den alındı. Neden ikinci turda daraltıldı (§14.2, bölüm 16'nın "Proxy"
paragrafı). *(Bu, kabuğun geri çekilmesinden önceydi. Geri çekilmeden beri (`m4-resolver-fallback`, üçüncü tur,
`docs/m4-measurements.md` §16.2) aynı istemcide kabuğun varsayılanıyla sayfa ilk açılışta yaklaşık 5,6 sn'de, sonraki
açılışlarda beklemeden yüklenir, üç yapılandırmada da.)*

İkinci turda (§14.3; kurulum kullanıcı kapsamında, **yükseltilmiş** hesapla; uygulama aynı kullanıcının yükseltilmemiş
oturumunda, çünkü oturum 0'da yükseltilmiş kabuk WebView2'sini kuramaz; ilke yine 0) kabuğun kendi turu üç yapılandırmada
**devire kadar** görüldü: bildirim ve paket WebView2'nin yolundan (proxy ve PAC'ta proxy'den), boyut, SHA-256, Authenticode ve
sabitlenmiş imzalayan geçti, öteki imzalayanın paketi `signer` ile reddedildi, paket tutulurken `msiexec`'e devredildi ve beş
saniyelik izleme gerçek kodu yakaladı: **1625** (yükseltilmemiş kabuğun kullanıcı kapsamlı kurulumu sunucu Windows'unun
`DisableMSI` varsayılanıyla reddedildi; `update.install-refused`, uygulama açık kaldı, oturum ve yerel veri durdu). Kurulumun
kendisi ve yeni sürümün `--after-update` ile açılması o turda görülmedi. Üçüncü turda (§16.3; doğrudan yapılandırma, ilke yok,
yani kabuğun varsayılan çözümleyicisi ve geri çekilmesiyle) aynı devir yine 1625 aldı; ardından kabuğun doğrulayıp tuttuğu
paket yükseltilmiş oturumdan `msiexec /i … /qn /norestart` ile (`RELAUNCH=1` bırakılarak) kuruldu, yeni sürüm yükseltilmemiş
oturumda `--after-update` ile açıldı: `update.applied`, oturum ve yerel veri durdu. Kabuğun kendi `msiexec`'inin başarması,
kurucunun `RELAUNCH=1` ile yeni sürümü başlatması, paketin WinHTTP yolu ve 407 gerçek bir makinede hâlâ görülmedi.

---

## 16. Masaüstü uygulaması (M4)

Masaüstü uygulaması (`yanki-desktop.exe`, Tauri 2 ve WebView2) web uygulamasını kurumun kendi Yankı sunucusundan yükleyen ince
bir penceredir; arayüzün sürümü sunucununkidir. Paketleme ve sessiz kurulum `m4-desktop-msi`'nin, güncelleme
`m4-desktop-update`'in işidir; bu bölüm kabuğun kendisini anlatır.

**Sunucu adresi.** Sırayla: ilke anahtarı `HKLM\SOFTWARE\Policies\Yanki\Desktop`, değer `ServerUrl` (REG_SZ); kurulumun
yazdığı `HKLM\SOFTWARE\Yanki\Desktop\ServerUrl` (makine kapsamı) ya da `HKCU\Software\Yanki\Desktop\ServerUrl` (kullanıcı
kapsamı); hiçbiri yoksa ilk açılışta kullanıcıya sorulur. Yalnız `https` adresi kabul edilir (`http` yalnız loopback'te,
geliştirme için). İlkedeki adres geçersizse uygulama bunu söyler ve kullanıcıya sormaz; kurulumun değeri geçersizse
kullanıcıya sorulur.

**Köken ve köprü.** Uygulama adresi yükler, sunucunun yönlendirmelerini izler; hata olmayan bir sayfa yüklendiğinde o
kökenin `GET /api/v1/ping` yanıtını **kendisi**, WebView2'nin ağ yığınından (aynı proxy, PAC ve sertifika deposuyla) alır
ve yalnız `publicOrigin` o kökene eşitse kökeni sabitler; masaüstü özellikleri (bildirim, tepsi sayacı, dış bağlantı)
yalnız o kökendeki sayfaya açıktır. Bu yüzden `Yanki:Server:PublicUrl` istemcilerin gördüğü https adresi olmalıdır;
ayarlanmamışsa masaüstü uygulaması çalışır ama bildirim ve sayaç vermez. Kimlik sağlayıcısının sayfası (ADFS) aynı
pencerede açılır; oraya köprü verilmez.

**Dış bağlantılar.** Mesajdaki bir bağlantı (tıklama, Enter, Ctrl ya da Shift ile tıklama, orta tuş) sistemin varsayılan
tarayıcısında açılır ve uygulama o adrese hiçbir istek göndermez: tek kullanımlık bir oturum açma ya da onay bağlantısı
tarayıcıya kullanılmadan ulaşır. Uygulama yapılandırılan sunucudan (ve yönlendirdiği kimlik sağlayıcısından) başka bir
adrese kendi penceresinde gitmez: belge hiç yüklenmez; sayfanın kendisinin başlattığı bir gezinmede WebView2 o tek isteği
zaten göndermiş olabilir.

**Proxy.** Uygulama Windows'un proxy ayarlarını (açık proxy, PAC, otomatik algılama) kullanır; kökenin doğrulanması da
(yukarıda) aynı yoldan geçer. Varsayılan olarak proxy WinHTTP'nin çözümleyicisiyle çözülür: uygulama WebView2'ye
`--use-system-proxy-resolver` tarayıcı bayrağını verir. Neden: kurumlarda Windows'un varsayılanı olan "Ayarları otomatik
algıla" açıkken WebView2'nin kendi çözümleyicisi her açılışta WPAD aramasını baştan yapar ve ilk isteği ~1 sn bekletir;
WinHTTP sistemin paylaşılan önbelleğini kullanır (ölçümde açılışta gezinmeden ilk yanıta ~0,95 sn yerine ~0,05 sn). Bayrak
Microsoft'un WebView2 tarayıcı bayrakları sayfasındadır ve sayfa şunu söyler: "For production apps, do not use these flags."
Bir WebView2 sürümü bayrağı kaldırırsa ya da değiştirirse bedeli o ~1 sn'lik beklemenin geri gelmesidir.
**Bayrağın kendisi ise bir makinede arızaya yol açtı** (laboratuvar, `docs/m4-measurements.md` §14.2: Windows Server 2025,
WebView2 158, kişisiz oturum 0): bayrak WebView2'ye çözümlemeyi kum havuzlu ayrı bir süreçte yaptırır; o makinede bu süreç
başlarken bir hata raporu yazdı ve ya öldü (§14.2) ya da yaşadığı hâlde çözümlemeyi hiç yanıtlamadı (§16.2); WebView2 onu
yeniden başlatmadı ve doğrudan bağlantıya da dönmedi, sayfa boş kaldı (10 dakikada da). Windows'un
kendi çözümlemesi aynı oturumda milisaniyede yanıt verdi; kurulu Edge aynı bayrakla aynı biçimde takıldı. Kişili bir oturumda
görülüp görülmediği bilinmiyor; CI koşucusunda (etkileşimli oturum) bayrakla çalışır.

**Uygulama bayrağa güvenmez: geri çekilir.** Bayraklı bir açılışta uygulama sunucuya giden ilk gezinmeyi izler ve iki durumda
WebView2'yi aynı profille, **bayraksız** yeniden başlatır (oturum ve yerel veri yerinde kalır, ikinci pencere açılmaz, pencere
ilk boyamaya kadar gizli kalır, hiçbir şey öne geçmez):
- *WebView2 söylerse*: WebView2 bir yardımcı sürecin bittiğini bildirir ve süreç proxy çözümleyicisidir (WebView2'nin verdiği ad
  `WinHttp` içerir ya da İngilizce "proxy resolver"dır): beklemeden. Başka bir yardımcı süreç biterse aşağıdaki denetim hemen
  yapılır.
- *Yanıt gelmezse*: ilk gezinmeden 3 sn sonra WebView2'den hiçbir yanıt (ne sayfa ne hata) yoksa uygulama düğümün
  `/api/v1/ping` adresini Windows üzerinden (WinHTTP, Windows'un proxy ayarlarıyla) ister ve WebView2'nin sayfa isteğini ağa hiç
  gönderip göndermediğine bakar. **Yalnız Windows ping'in kendi yanıtını (2xx) alırken WebView2 isteği hiç göndermemişse ve
  Windows yanıt verdikten 1 sn sonra da göndermemişse** (istek proxy çözümlemesinde kalmış) geri çekilir. Bir proxy'nin kendi
  yanıtı (407, 502, 503, 504) ya da hazır olmayan bir düğümün yanıtı düğüme ulaşmak sayılmaz. WebView2 isteği ancak bağlantı
  (proxy tüneli ve TLS dahil) kurulunca gönderilmiş sayılır; ikinci okuma bu yüzden vardır: WebView2, Windows'tan 3 sn önce
  başlamış olarak, Windows'un bütün turu artı bir saniye içinde göndermemişse takılmıştır. Yavaş bir sunucu ya da ağ geri
  çekilme değildir (istek gönderilmiştir); Windows da sunucunun ping'ine ulaşamıyorsa bu bir ağ sorunudur: geri çekilme yok,
  hiçbir şey hatırlanmaz, sayfa bugünkü gibi davranır (WebView2 hatasını bildirince "sunucuya ulaşılamıyor" sayfası). Sayfa
  yanıt bekledikçe denetim 10 sn, 30 sn, sonra dakikada bir yinelenir (şirket ağına sonradan bağlanan dizüstü boş kalmaz).

"Geri çekilme yok, hiçbir şey hatırlanmaz" yalnız süre tetiği içindir: WebView2'nin olayı Windows'a sormadan geri çeker.
Laboratuvarın etkilenen istemcisinde düğüm durmuşken Windows'un denetimi kendi 5 sn'lik süresini beklerken çözümleyici süreci
öldü ve uygulama olayla geri çekilip kaydı yazdı; sayfa düğüm geri gelince kendiliğinden yüklendi (§16.2).

Bir çalışmada en çok bir geri çekilme olur; bayraksız başlamış bir çalışma hiç geri çekilmez; geri çekilmeden sonra sayfa yine
yüklenmezse bugünkü davranış sürer. Yeniden başlatma ilk WebView2 tarayıcı sürecinin bitmesini en çok 10 sn bekler, sonra
yarım saniye arayla on kez dener; bayraksız WebView2 yine kurulamazsa (ilk tarayıcı süreci yaşıyorsa) uygulama onu ilk açılıştaki
gibi bayrakla kurar (`proxy-resolver.rebuild-failed`, ardından `proxy-resolver.restored`): bugünkü davranış, uygulama ve tepsi
açık kalır, kayıt yazılmıştır ve sonraki açılış bayraksızdır. O da kurulamazsa uygulama `webview.create-failed` satırıyla ve
çıkış kodu 3 ile biter (aşağıda, web görünümü kurulamazsa). Geri çekilen uygulama bunu kullanıcının veri klasöründe `proxy-resolver.json` dosyasına,
WebView2 çalışma zamanının sürümüyle yazar; aynı sürümle sonraki açılışlar **beklemeden** bayraksız açılır, WebView2 güncellenince
bayrak yeniden denenir. Kaydı silmek (uygulama kapalıyken) de bayrağı yeniden denetir. Bedeli: etkilenen bir makinede ilk açılış
yaklaşık 6 sn boş pencere (3 sn bekleme, denetim ve 1 sn sonraki ikinci okuma, yeniden başlatma; laboratuvarın etkilenen istemcisinde 17 ilk açılışta
sayfa süreç başlangıcından 5,5–5,8 sn sonra yüklendi, ortanca 5,6 sn, tetik her seferinde süre, §16.2), sonraki açılışlarda bayraksız WebView2'nin kendi
çözümleyicisi ("otomatik algıla" açıksa ~1 sn bekleme). Haksız bir kayıt (sağlıklı bir makinede geri çekilme) aynı bedeli WebView2'nin
bir sonraki güncellemesine (genellikle bir ay içinde) kadar taşır; ilke `1` ya da kaydı silmek onu hemen kaldırır.

**Logda görülenler** (`shell.jsonl`; kişi ya da adres yazılmaz, köken zaten loglanır): `proxy-resolver.fallback` (tetik:
`deadline`, `event` ya da `event-check` (başka bir yardımcı süreç bitti ve hemen yapılan denetim geri çekildi); ilk gezinmeden
beri geçen süre, Windows'un yanıtı ve süresi, WebView2'nin sürümü; kaydın `trigger` alanı aynı üç değerden biridir), ardından
`proxy-resolver.recorded` ve `proxy-resolver.rebuilt`; DevTools izlemesi kurulamadıysa ya da 1 sn'de yanıt vermediyse
`proxy-resolver.watch-failed` (ilk gezinme yine başlar, karar yalnız Windows'un yanıtına dayanır); geri çekilmeyen bir denetim `proxy-resolver.check` (`verdict`: `Network`,
`EngineSent` ya da `Answered`); kayıt yüzünden bayraksız açılış `proxy-resolver.skipped`; sürüm değiştiği için yeniden deneme
`proxy-resolver.retry`; ilke `1` yüzünden kaydın yok sayılması `proxy-resolver.record-ignored`; WebView2'nin bildirdiği her biten
süreç `webview.process-failed`. Bir makinenin etkilendiği yalnız bu logdan görülür: `proxy-resolver.fallback` ya da `skipped`.

**İlke** (yeni derleme gerekmez): makine ilkesi `HKLM\SOFTWARE\Policies\Yanki\Desktop`, değer `UseSystemProxyResolver`
(REG_DWORD): **yok** = açık, geri çekilme ve kayıtla; **`1`** = açık, geri çekilmeyle, ama kayıt yok sayılır (her açılış bayrağı
dener: yöneticinin "yeniden dene" yolu); **`0`** = kapalı (WebView2'nin kendi çözümleyicisi; hiçbir şey denenmez, hatırlanmaz).
Uygulama açılışta okur, yalnız okur. Başka bir sayı yok sayılmış (varsayılan) sayılır ve uygulama logunda görünür
(`policy.proxy-resolver-invalid`); REG_SZ gibi başka türde bir değer yok sayılır. PAC ve WPAD'in bayrak açıkken ve kapalıyken doğru çalıştığı sürüm adayından
önce laboratuvarda sınanır (bayrak kapalıyken açık proxy ve PAC laboratuvarda çalıştı, §13 ve §14; bayrak açıkken laboratuvar
makinesinde üçü de ancak geri çekilmeyle çalıştı, §16.2; WPAD sınanmadı). Bayrak açıkken WebView2 komut satırındaki `--proxy-server`'ı kullanmaz; kendi proxy'sini veren
test koşuları bu yüzden `--test-own-proxy-resolver` da verir (yalnız test derlemesinde vardır).

**Windows ile oturum açma.** Tarayıcıdaki gibi Windows'un bölge ayarı belirler: sunucu ve ADFS "Yerel intranet"
bölgesindeyse oturum sessiz açılır. Bölge ayarı kullanılmayan kurumlar için isteğe bağlı ilke değeri
`HKLM\SOFTWARE\Policies\Yanki\Desktop\AuthServerAllowlist` (REG_SZ; virgülle ayrılmış ana makine adları ya da `*.alan`
desenleri, ör. `yanki.corp.example,adfs.corp.example`) uygulamaya WebView2'nin `--auth-server-allowlist` anahtarını
verdirir. Bu, Microsoft'un WebView2 için desteklediği bir ayar değildir; her WebView2 ana sürümünde yeniden sınanır.
Geçersiz bir değer (boşluk, şema, kapı, başka bir anahtar) bütünüyle yok sayılır ve uygulama logunda görünür.

**Sunucudan başka yere giden bağlantılar.** Uygulamanın kendisi yalnız yapılandırılan sunucuya (ve yönlendirdiği kimlik
sağlayıcısına) gider. Kabuk WebView2'de belgeli yollarla kapatabildiğini kapatır: SmartScreen itibar denetimi
(`IsReputationCheckingRequired = false`; indirilen dosyalar Microsoft'a sorulmaz) ve tarayıcı eklentileri (ortam seçeneği
`AreBrowserExtensionsEnabled = false`, açıkça verilir; WebView2'nin varsayılanı da kapalıdır). Bir test
proxy'siyle gözlenen (WebView2 158, yeni profil, oturum açık uygulama, 45 sn): WebView2 açılışta Microsoft'un yapılandırma
ve deney hizmetine (`config.edge.skype.com:443`) bağlanmayı dener; kabuk bunu kapatamaz. Kapalı ağda bu bağlantı yalnız
başarısız olur, uygulamayı etkilemez. Durdurmak için WebView2 ilkesi: `HKLM\SOFTWARE\Policies\Microsoft\Edge\WebView2`,
`ExperimentationAndConfigurationServiceControl` = `0` (REG_DWORD, "RestrictedMode"; Microsoft önermez, ama yapılandırma
yükünü de kapatır). WebView2'nin ağ yığını dışında kalan ve bu gözlemin göremediği iki yol: WebView2 çalışma zamanının
güncellemesi (Microsoft Edge Update hizmeti; Edge güncelleme ilkeleriyle yönetilir) ve tanılama verisi ile çökme raporları.
Microsoft'un "Data and privacy in WebView2" sayfasına göre: WebView2 zorunlu tanılama verisini her durumda, isteğe bağlı olanı
Windows'un "Tanılama verileri" ayarına (kurumda Windows'un tanılama verisi ilkesine) göre gönderir; bir WebView2 süreci çökerse
döküm dosyaları Microsoft'a gönderilir. Uygulamanın kapatabileceği tek desteklenen ayar ortam seçeneği
`IsCustomCrashReportingEnabled`'dır ("Windows won't send crash data to the Microsoft endpoint"); uygulamanın kullandığı web görünümü
kitaplığı (wry 0.58) bu seçeneği dışarı açmaz, bu yüzden **Yankı bugün çökme dökümlerinin gönderilmesini kapatmaz** (ileride
kitaplık açarsa kapatılacak). Yönetici dışarı gideni Windows'un tanılama verisi ilkesiyle en aza indirir ve kapalı ağda bu
bağlantılar yalnız başarısız olur; dökümlerin gönderildiği adresleri kurumun proxy'si ya da güvenlik duvarında engellemek de
uygulamayı etkilemez.

**Kamera, mikrofon ve ekran paylaşımı (M5).** Uygulama kamerayı ve mikrofonu yalnız kurumun kendi Yankı sunucusuna
(sabitlenen köken, yukarıda "Köken ve köprü") ve yalnız sayfanın kendisine, kullanıcıya her seferinde sormadan verir; her
verilişte loguna bir `permission` satırı yazar (aygıt ve köken; kişi yazılmaz). Başka bir kökenin sayfası (kimlik
sağlayıcısınınki dahil) ve bir sayfanın içindeki hiçbir çerçeve (sunucunun kendi kökeninden olsa da) kamera ve mikrofon
alamaz. Yanıt WebView2 profiline kaydedilmez; eski bir sürümün ya da WebView2'nin kendi sorusunun profile bıraktığı kamera ve
mikrofon yanıtları her açılışta, ilk sayfadan önce silinir (`permission.saved`, `permission.cleared`). Silme bitmedikçe,
başarısız olduysa (`permission.clear-failed`) ya da yanıtın kaydedilmeyeceği sağlanamıyorsa kamera ve mikrofon verilmez
(sorulmaz da; `permission` satırında `reason: uncleared` ya da `unsaved`). İlke: `SOFTWARE\Policies\Yanki\Desktop` altında
`AutoGrantCameraMicrophone` (REG_DWORD; bilgisayar için `HKLM`'de ya da kullanıcı için `HKCU`'da, bilgisayarınki önce gelir;
ADMX'te "Kamera ve mikrofonu Yankı sunucusuna sormadan ver"): **yok** ya da **`1`** = sormadan verilir; **`0`** = istek
WebView2'nin kendi sorusuna bırakılır ve profilde kalan yanıt sonraki açılışta silinir (açılıştan sonraki ilk istek yeniden
sorulur; WebView2'nin kişinin yanıtını aynı oturum için saklayıp saklamadığı henüz doğrulanmadı, CI yoklamasının `ask`
adımı gösterecek). Başka bir sayı ya da REG_DWORD olmayan bir değer yok sayılır, sıradaki yere bakılır ve logda görünür
(`policy.media-invalid`); okunan değer `policy.media` satırındadır; uygulama açılışta okur. Ekran paylaşımı yalnız
sunucunun sayfasından başlar; başka bir kökenden ya da bir çerçeveden gelen istek seçici açılmadan iptal edilir
(`capture.starting`); paylaşılacak ekranı ya da pencereyi kullanıcı WebView2'nin kendi seçicisinde seçer. Bu kurallar
WebView2 çalışma ortamının **130.0.2903.40 ya da yenisini** ister (en yeni gereken arabirim ekran paylaşımının başlangıç
olayı, `ICoreWebView2_27`, SDK 1.0.2903.40). Daha eski bir ortamda uygulama açılışta `media.runtime-too-old` satırını
(eksik arabirimlerle) yazar; kamera ve mikrofon o zaman verilmez, ama ekran paylaşımının başlangıcı izlenemez ve bir
çerçeveden gelen istek de seçiciye ulaşır. Sabit sürümlü (fixed-version) ya da güncellemesi bekletilen bir çalışma ortamı
dağıtan kurum bu sürümü gözetir. Windows'un kamera ve mikrofon için kendi gizlilik ayarı ("Masaüstü uygulamalarının
kameranıza erişmesine izin verin" ve mikrofon için aynısı) uygulamaya da uygulanır: kapalıysa ilke ne derse desin aygıt
açılmaz. Kullanıcı o zaman uygulamada kameranın ya da mikrofonun açılamadığını ve Windows'un gizlilik ayarına bakması
gerektiğini okur.

**Gelen arama (M5).** Uygulama açıkken (tepside de) gelen bir birebir ya da küçük grup araması masaüstünde şöyle çalar.
Pencere önde ve kullanılıyorsa arama uygulamanın kendi penceresinde çalar (gelen arama kutusu ve sesi), Windows bildirimi
çıkmaz. Pencere küçültülmüş, tepside ya da başka bir pencerenin arkasındaysa Windows'un **gelen arama bildirimi** çıkar:
arayanın adı ve aramanın türü, **Yanıtla** ve **Reddet** düğmeleri, Windows'un kendi yinelenen arama sesi; pencere kendiliğinden
öne gelmez. Yanıtla'ya (ya da bildirimin kendisine) basmak pencereyi açar ve aramayı bağlar; Reddet pencereyi açmaz. Arama başka
bir cihazda yanıtlanınca, iptal edilince ya da süresi dolunca bildirim kalkar; uygulama kapanınca da. Bildirimin metinleri
uygulamanın logunda yoktur (logda çağrının kimliği ve kararlar: `ring.decided`, `ring.action`, `ring.ended`). İkisi asla
birlikte çalmaz. Kişi Windows'ta Yankı'nın bildirimlerini kapattıysa ya da bir ilke kapattıysa uygulama bildirim kurmaz, arama
pencerede çalar (pencere öne gelmeden; görev çubuğu ve tepsi); Windows bildirimi gösteremezse de öyle (logda `ring.failed` ya da
`ring.not-shown`). *Microsoft'un belgesinden, henüz görülmedi:* Windows 11'de "Rahatsız etmeyin" açıkken bildirimler ekrana
gelmeden bildirim merkezine gider; Ayarlar > Sistem > Bildirimler'deki öncelik ayarlarında "Aramalar ve anımsatıcılar"
seçiliyse arama bildirimi yine görünür (Microsoft destek, "Notifications and Do Not Disturb in Windows"). Uygulama "Rahatsız
etmeyin"in açık olduğunu bilemez; bu ayar altında bildirim gösterilmezse arama yalnız pencerede ve sessiz kalabilir. Kurum
aramaların her zaman duyulmasını istiyorsa bu seçeneği ilkeyle açık tutar. Gerçek bildirim, düğmeleri ve "Rahatsız etmeyin"
altındaki davranışı laboratuvarda ya da pilotta bir kişi görür (masaüstü README'si, "Kişinin ekranında beş dakika"). Arama
sürerken pencere küçültülür ya da tepsiye kapatılırsa **ses sürer**, görüntü çizilmez (pencere geri gelince yeniden çizilir).
Başka bir aramadaki kişiye gelen ikinci arama zil çalmaz (K8).

**Pencere görülüyor mu.** Uygulama bir mesajı ancak kişi pencereyi görüp kullanabiliyorsa okundu sayar: pencere açık,
küçültülmemiş ve öndeki pencere, oturum kilitli değil ve bağlı (uzak masaüstü oturumu koptuysa değil). Pencere tepside,
küçültülmüş ya da başka bir pencerenin arkasındayken gelen mesaj okunmamış kalır, tepsi sayacı artar ve, kişi Ayarlar →
"Bildirimler" → "Masaüstü bildirimlerini göster"i açtıysa (varsayılan kapalıdır, `docs/pilot.md` §5), bildirim çıkar;
pencere yeniden öne gelince açık sohbet okunur. Tepside ve küçültülmüşken sayfa arka plandaki bir tarayıcı sekmesi gibi
tutulur (zamanlayıcıları seyrekleşir); gerçek zamanlı bağlantı açık kalır, mesaj hemen gelir. Uygulama logunda her değişiklik
`presence` satırıdır (öndeki pencere, kilit, bağlantı, görünürlük; kişi ya da pencere başlığı yazılmaz).

**Çıkış ve güncelleme.** "Çık", uygulamanın ikinci açılışının `--quit`'i ve güncellemeden önceki kapanış aynı yoldan
biter: sürmekte olan bir aramadan önce ayrılınır, pencere kapanır, sayfa kendini gizli bulur ve yazılmakta olan taslağı
kaydeder, uygulama en çok 300 ms sonra biter. Soru yalnız bir durumda sorulur: cihaz bir aramadayken tepsideki "Çık" bir kez
"Aramadasınız; ayrılıp çıkılsın mı?" diye sorar (Windows'un dilinde) ve yalnız "Evet"te çıkar; aramasız hiçbir şey
sorulmaz. `--quit` ve kurulum soru soramaz (bir betik ya da kurulum yanıt bekleyemez): aramadan ayrılıp hemen kapanır. `yanki-desktop.exe --quit` komutunun çıkış kodu bir betiğe ne olduğunu söyler: **0** uygulama kapandı ya da
zaten çalışmıyordu (o zaman hemen döner); **4** çalışan uygulama sekiz saniyede yanıt vermedi; **5** uygulama başka bir
yetki düzeyinde çalışıyor (örneğin yönetici olarak başlatılmış) ve bu komut ona ulaşamadı: aynı yetkiyle yeniden verilir.
Windows'ta oturum kapatma ve bilgisayarı kapatmada pencere Windows'un sorusuyla gizlenir ve sayfa taslağı
Windows'un soru ile kapanış arasında bıraktığı sürede kaydeder; çıkıştan farklı olarak uygulama kendi beklemesini eklemez
ve bunları geciktirmez, bu yüzden o anda meşgul bir sayfa taslağı kaybedebilir (masaüstü README'sindeki `sessionend`
satırı). İptal edilen kapanıştan sonra pencere eskisi gibi çalışır. Süren bir yükleme çıkışla yarıda kalır: sonraki açılış dosyayı adıyla yeniden eklemeyi ister. Güncelleme ise
sayfanın elinde iş varken (süren yükleme, gönderilmeyi bekleyen dosya ya da mesaj, **sürmekte olan bir arama**) uygulamayı
kapatmaz: dakikada bir yeniden bakar, en çok dört saat bekler, sonra yine kurar (log: `update.postponed`,
`update.postpone-ended`); dört saati aşan kesintisiz bir aramada güncelleme daha fazla beklemez ve aramadan ayrılarak kurar.
Arama bu bekletmeye M4'ten kalma kurulu uygulamalarda da girer. **BT'nin uzaktan ittiği bir kurulum** (dağıtım aracı,
`msiexec` ile) ise uygulamayı sormadan kapatır ve sürmekte olan aramayı keser; bu yüzden masaüstü uygulamasının dağıtımı mesai
dışında yapılır. Tepsideki "Güncellemeyi
yeniden dene" de aynı beklemeye uyar.

**Sayfanın süreci çökerse (M5).** Sayfayı çizen WebView2 süreci biterse ya da yanıt vermezse uygulama sayfayı kendisi
yeniden yükler; kişi boş ya da donmuş bir pencereyle kalmaz, uygulamayı tepsiden kapatıp açması gerekmez. WebView2'nin
kendi belgesindeki ("Handling process-related events in WebView2") ayrıma göre: sayfanın işleyici süreci bittiyse sayfa
hemen yeniden yüklenir (kişi uygulamada nerede idiyse oraya; ölçülen: süreç bittikten ~0,1 sn sonra sayfa yüklenmiş);
işleyici yanıt vermiyorsa (WebView2 bunu sürdükçe ~15 sn'de bir bildirir) ikinci bildirim 40 sn içinde gelirse yeniden
yüklenir (tek bildirim meşgul bir makine de olabilir, yeniden yükleme de süren aramadan çıkarır; bu yol ölçülmedi ve
WebView2 bildirimi uygulama sayfaya DevTools ile bağlıyken vermeyebilir, masaüstü README'si "Sayfa süreci çökerse");
WebView2'nin ana süreci
bittiyse pencere açılıştaki gibi yeniden kurulur (aynı profil, oturum yerinde; ölçülen 0,4–1,3 sn). Sayfanın atlattığı
süreçler (bir çerçevenin işleyicisi, GPU, yardımcı süreçler) yalnız loga yazılır; WebView2 onları kendisi yeniden başlatır.
**Döngü koruması:** bir dakika içindeki çöküşler sayılır; birincisi hemen, ikincisi 3 sn sonra yeniden yükler, üçüncüsünde
uygulama durur ve kendi "Uygulama gösterilemiyor" sayfasını bir "Şimdi dene" düğmesiyle gösterir; kişi basana (ya da
uygulamanın başka bir gezinmesine) dek kendiliğinden hiçbir şey yüklemez. Her açılışta çöken bir sayfa böylece üç
yüklemeden sonra durur; o sırada WebView2'nin ana süreci de biterse pencere aynı sayfayla yeniden kurulur. Uygulama çıkarken
yeniden yükleme yapılmaz; güncellemeye devrederken bekler, devir geri dönerse (kurucu meşgul ya da başarısız) yapılır. Ölen sayfanın söyledikleri
onunla gider: süren arama (tepsideki "Çık" artık sormaz) ve "elimde iş var" (güncelleme ölen bir sayfa yüzünden
beklemez); geri gelen sayfa kendininkini söyler. Köken, köprü, kamera ve mikrofon kuralları geri gelen sayfa için ilk
sayfadakiyle aynıdır. **Aramadaki kişi:** geri gelen sayfa aramaya kendiliğinden geri katılmaz (P55: bunun için gerekeni sayfa
yalnız düzenli ayrılırken yazar, çöken süreç yazamaz; M5'te sayfa aramaya kendiliğinden dönmez, bant ya da bağlantı döndürür).
Ölen sayfanın medya oturumu bir medya ayrılışıdır, ayrılış değildir (P48): koltuk medya sunucusu oturumu kapatıp bildirince
işaretlenir ve 45 sn içinde aynı koltuğun yeni medya oturumu gelmezse "ayrıldı" olur. Bekleme boyunca kişi uygulamayı görür;
1:1 ve grup aramasında konuşmanın bandını da görür ("Buraya taşı"; isterse aramayı banttan yeniden alır), bağlantıyla girilen
toplantıda bant yoktur ve kişi bağlantıyı yeniden açar; 1:1 aramada öteki taraf aramada kalır ve
karşısındakinin bağlantısının koptuğunu okur. Ölçülen (tanı amaçlı, üç koşu, süreler çöküşten): 1:1 aramada sayfa 1,0–1,4
sn'de geri gelir ve bant 1,1–1,5 sn'de görünür; medya sunucusu ölen oturumu 20,5–22,3 sn'de kapatır ve öteki taraf "bağlantısı
koptu"yu hemen ardından (20,7–22,8 sn) okur; kişi banda basmazsa arama bildirimden 61–64 sn sonra iki taraf için "tamamlandı"
biter (öteki taraf bitişi çöküşten 84–85 sn sonra görür). Bağlantıyla girilen toplantıda sayfa 1,0–1,1 sn'de geri gelir ama
toplantı ekranında değil, sohbet listesinde (toplantının bandı yoktur; kişi bağlantıyı yeniden açar); medya sunucusu oturumu
~22 sn'de kapatır, koltuk bildirimden 66 sn sonra (çöküşten ~88 sn) "ayrıldı" olur, toplantı ötekiler için sürer. Kuralın
sınırı bildirimden 45–75 sn'dir; yüklü bir sunucuda mutabakatın geçişi kayarsa biraz daha geç olabilir.
Logda (`shell.jsonl`): `webview.process-failed` (her biten süreç; `page`: `renderer`, `unresponsive`, `browser` ya da
`survived`), `page.recovery` (karar: `reload`, `wait`, `give-up`, `resting`; kaçıncı çöküş, bekleme), `page.gone`,
`page.reload`, `page.gave-up` (bir dakikadaki çöküş sayısı), `page.crashed-shown`, `page.retry` (kişinin düğmesi),
`page.reload-skipped` (`leaving`, `navigated`), `page.reload-held` ve `webview.recreate-held` (güncelleme devri sürerken),
`webview.recreate`, `webview.recreated` (süre), `webview.recreate-retry`, `webview.recreate-skipped`, `proxy-resolver.rearmed`. Yeniden kurulamayan pencere açılıştaki gibi `webview.create-failed`
ve çıkış kodu 3 ile biter.

**Pencere, tepsi, indirme.** Pencereyi kapatmak uygulamayı tepside bırakır; tepsi menüsündeki "Çık" uygulamayı bitirir.
Adresi kullanıcı verdiyse tepsi menüsünde "Sunucu adresini değiştir" de bulunur (ilkeyle ya da kurulumla verilen adres
uygulamadan değiştirilemez); kullanıcının verdiği adres 404 gibi bir hata dönerse ya da Yankı sunucusu olmayan bir sayfaya
çıkarsa uygulama "sunucuya ulaşılamıyor" sayfasını gösterir ve adresi değiştirmeyi önerir.
Tepsi simgesi ve görev çubuğu düğmesi okunmamış konuşma sayısını gösterir. Tepsi menüsündeki "Oturum açılınca başlat"
kullanıcının `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` anahtarına `Yanki` değerini yazar (uygulama tepside,
pencere açılmadan başlar). İndirmeler kullanıcının İndirilenler klasörüne gider, ilerleme görev çubuğu düğmesinde görünür;
çalıştırılabilir türler (exe, msi, ps1 ve benzerleri) ancak kullanıcı onaylarsa kaydedilir.

**Kullanıcı verisi.** `%LOCALAPPDATA%\Yanki\Desktop`: WebView2 profili (`WebView2\`: oturum çerezi, IndexedDB, önbellek),
`settings.json` (kullanıcının verdiği adres), `state.json` (sabitlenen köken), `window-state.json`, `proxy-resolver.json` (yalnız
proxy çözümleyicisinden geri çekilmiş bir makinede: WebView2 sürümü, yukarıda "Proxy"), `logs\shell.jsonl`
(kabuğun logu: köken ve olay türleri; belirteç, mesaj, dosya adı ya da tam adres yazılmaz). Uygulamayı sıfırlamak için
uygulama kapalıyken bu klasör silinir.

## 17. Masaüstü kurulumu (M4)

Masaüstü uygulaması tek bir MSI paketiyle dağıtılır: `Yanki.Desktop-<sürüm>.msi` (WiX 6, x64; kaynak `deploy/desktop`). Aynı
paket iki türlü kurulur (Windows Installer 5.0'ın "tek paket, iki kapsam" yazımı; `ALLUSERS=2`, `MSIINSTALLPERUSER=1`).
Paket yalnız dosyaları, kayıt değerlerini, Başlat menüsü kısayolunu ve `yanki://` bağlantısını yazar; hizmet kurmaz,
güvenlik duvarına, proxy'ye, sertifika deposuna ve ilke anahtarına dokunmaz; yükseltilmiş çalışan özel eylemi yoktur.

### 17.1 İki kurulum türü

| | Kullanıcı kapsamı (varsayılan) | Makine kapsamı |
|---|---|---|
| Komut | `msiexec /i Yanki.Desktop-<sürüm>.msi /qn SERVER_URL=https://yanki.corp.example` | `msiexec /i Yanki.Desktop-<sürüm>.msi /qn ALLUSERS=1 SERVER_URL=https://yanki.corp.example` |
| Kim çalıştırır | Kullanıcının kendisi; yönetici hakkı gerekmez, UAC sorusu çıkmaz | Yükseltilmiş komut satırı ya da SYSTEM (yazılım dağıtım aracı) |
| Dosyalar | `%LOCALAPPDATA%\Programs\Yanki\Desktop` | `%ProgramFiles%\Yanki\Desktop` |
| Kayıt | `HKCU\Software\Yanki\Desktop` (`InstallDir`, `ServerUrl`), `HKCU\Software\Classes\yanki` | `HKLM\SOFTWARE\Yanki\Desktop`, `HKLM\SOFTWARE\Classes\yanki` |
| Kısayol | Kullanıcının Başlat menüsü | Ortak Başlat menüsü |
| Güncelleme | Uygulama kendini günceller (bölüm 15; paketi aynı kullanıcı olarak yeniden çalıştırır) | Uygulama yalnız "yeni sürüm var" der; BT yeni paketi aynı komutla dağıtır |

**Windows Server'da kullanıcı kapsamı standart kullanıcıya kapalıdır.** Sunucu Windows'unda Windows Installer'ın
`DisableMSI` ilkesi anahtar hiç yokken de 1 sayılır: yönetici olmayan bir kullanıcının kendi profiline kurulumu **1625** ile
biter (laboratuvarda Windows Server 2025'te görüldü, `docs/m4-measurements.md` §13.3); tablodaki "yönetici hakkı gerekmez" bu
yüzden istemci Windows'u içindir. Uygulamayı sunucu Windows'unda kullandıracak kurumlar (örneğin Uzak Masaüstü oturum
sunucuları) makine kapsamını kurar; güncelleme o zaman BT'nindir. İstemci Windows'unda standart bir kullanıcının UAC sorusu
olmadan kurması ve güncellemesi beklenen davranıştır (paket çift kiplidir, `docs/m4-measurements.md` §13.3), ama M4'te
**gösterilmedi**: CI'ın güncelleme turu yükseltilmiş bir süreçte koşar (§17.8), laboratuvarın istemcisi Windows Server'dır
(M4'ün kapanışında 5. satırın adlı sapması, `docs/m4-measurements.md` 7A).

Varsayılan kullanıcı kapsamıdır: SYSTEM olarak çalışan bir dağıtım aracı `ALLUSERS=1` vermezse paket SYSTEM hesabına
kurulur ve hiçbir kullanıcı görmez. Makine kapsamı için `ALLUSERS=1` her zaman açıkça verilir.

Kısayolun adı "Yankı"dır ve uygulamanın kimliğini (`System.AppUserModel.ID` = `Yanki.Desktop`) taşır: Windows bildirimleri
uygulamanın adıyla bu kısayol sayesinde gösterir. Grup İlkesi ile yazılım ataması (önyüklemede, SYSTEM olarak) M4'te
sınanmaz (M7).

**İkisi aynı makinede: desteklenmez.** Her derlenen paketin tek bir ürün kodu (`ProductCode`) vardır ve Windows Installer
bir ürünü kurulduğu bağlamda sürdürür (Microsoft, "Single Package Authoring": sonraki güncelleme, onarım ve kaldırma aynı
bağlamda yapılır). Bir sürüm makine kapsamında kuruluyken aynı paketi bir kullanıcının çalıştırması büyük olasılıkla
ikinci bir kopya kurmaz, makine ürününün bakım kipine girer. Uygulama buna iki kuralla uyar: makinede makine kurulumu
varsa (`HKLM\SOFTWARE\Yanki\Desktop\InstallDir` mevcut) kullanıcının kendi kurduğu kopya kendini güncellemez, yalnız yeni
sürüm olduğunu söyler; ve sonunda sürümü değişmemiş bir güncelleme denemesi o sürüm için kullanıcı istemeden yeniden
denenmez (uygulama her açılışta kapanıp aynı denemeyi tekrarlamaz).

Kullanıcının gördüğü: kendi kurduğu eski bir kopyası olan kişi, BT uygulamayı makineye kurduktan sonra Başlat menüsünde iki
"Yankı" görür. Kendi kopyasını açarsa o kopya güncellenmez, yalnız yeni sürüm olduğunu söyler; `yanki://` bağlantıları da
onun kopyasını açar (kullanıcının kaydı makinenin kaydından önce gelir). Makine kopyası yeni sürümdür ve düzgün çalışır.
Makine kopyası `SERVER_URL` verilmeden kurulmuşsa ve kullanıcının kopyası bir adresle kurulmuşsa, makine kopyası da o
adresi kullanır (uygulama önce makinenin, yoksa kullanıcının kurulum adresine bakar); kullanıcı kopyası kaldırılınca o
kayıt da gider ve 17.2'deki sıra geçerli olur. İki tür yan yana bir geçiş durumudur; bu iki etki o durum bitince kalmaz.

BT'nin yapacağı: makine kapsamına geçmeden **önce** (olmadıysa hemen sonra) kullanıcı kopyalarını kaldırmak. Bulmak için,
yükseltilmiş PowerShell'de makinedeki her profilin kullanıcı kopyası listelenir (paket kullanıcı kapsamında hep bu klasöre
kurar):

```powershell
Get-ChildItem -Path "$env:SystemDrive\Users\*\AppData\Local\Programs\Yanki\Desktop\yanki-desktop.exe" -ErrorAction SilentlyContinue |
    Select-Object FullName, @{ n = 'Version'; e = { $_.VersionInfo.ProductVersion } }
```

Yazılım envanteri tutan dağıtım aracı da kullanıcı kapsamındaki kurulumları kullanıcı başına raporlar. Kaldırma o
kullanıcının kendi oturumunda yapılır: kullanıcı "Yüklü uygulamalar"dan kaldırır, ya da dağıtım aracı kullanıcı olarak
`msiexec /x Yanki.Desktop-<o kopyanın sürümü>.msi /qn` çalıştırır (kurulmuş olan paketin kendisiyle; ürün kodu pakete
bağlıdır). Kullanıcı verisi (17.6) kalır; makine kopyası da aynı veri klasörünü kullanır.

**Kaldırma sırası serbesttir.** İki tür hiçbir bileşeni paylaşmaz: paketin yazdığı her şey (dosyalar, kayıt değerleri,
`yanki://` anahtarı, kısayol) biri kullanıcı kapsamı, biri makine kapsamı için iki ayrı bileşendedir (ayrı bileşen
kimlikleri, birbirini dışlayan koşullar). Bu yüzden kullanıcı kopyasını makine kopyası kuruluyken kaldırmak kullanıcının
profilinde hiçbir şey bırakmaz ve makine kopyasına dokunmaz; makine kopyasını kullanıcı kopyası dururken kaldırmak da
kullanıcı kopyasını eksiksiz bırakır. (2026-12-08'den önceki paketlerde iki tür aynı bileşen kimliklerini taşıyordu ve
Windows Installer öteki türün ürününü bu bileşenlerin ikinci sahibi sayıyordu: makine kopyasının yanında kaldırılan
kullanıcı kopyası `HKCU\Software\Yanki\Desktop` değerlerini ve Başlat menüsü kısayolunu geride bırakıyordu. O yapıda
bir sürüm hiç dağıtılmadı.) Yukarıdaki iki kural ve BT'ye önerilen sıra yine geçerlidir: iki türün bir kullanıcıda
birlikte yaşaması desteklenmez. Prova her iki sırayı da sınar (bölüm 17.7, `-Rehearse`).

### 17.2 Sunucu adresi (`SERVER_URL`)

- Kurulum `SERVER_URL`'ü kurulum türünün kovanında `SOFTWARE\Yanki\Desktop\ServerUrl` değerine yazar; paket adresi
  denetlemez, uygulama açılışta denetler (yalnız `https`; geçersiz değeri atlar ve kullanıcıya sorar, bölüm 16).
- `SERVER_URL` verilmeyen kurulum (güncelleme, onarım, BT'nin adres vermeden dağıttığı yeni sürüm) aynı türdeki önceki
  kurulumun yazdığı adresi korur.
- **Adresi değiştirmek**: yeni bir sürüm `SERVER_URL` ile kurulur, ya da kurulu paket kayıt değerleri yeniden yazılarak
  yeniden kurulur: `msiexec /i Yanki.Desktop-<sürüm>.msi /qn REINSTALL=ALL REINSTALLMODE=omus SERVER_URL=https://yeni.corp.example`
  (makine kapsamında yükseltilmiş; kullanıcı kapsamında her kullanıcı kendi oturumunda). Kurulu paketi yalnız
  `/i ... SERVER_URL=...` ile yeniden çalıştırmak **adresi değiştirmez**: Windows Installer bakım kipine girer, hiçbir
  bileşeni yeniden kurmaz ve 0 ile çıkar. Çok kullanıcıyı yeni adrese taşımanın en kolay yolu ilkedir (aşağıda).
- **Adres değiştirme de 3010 ile bitebilir** (güncelleme gibi): `REINSTALLMODE=omus` Başlat menüsü kısayolunu yeniden
  yazar; kurulumun değiştirmesi gereken bir dosyayı o anda başka bir süreç açık tutuyorsa Windows Installer onu bir sonraki
  yeniden başlatmaya bırakır ve 3010 döner. 3010 bir başarı kodudur: kurulumun işi bitmiştir, `ServerUrl` yeni adresle
  yazılmıştır ve uygulama onu bir sonraki açılışında okur. Tutulan dosya için Windows Installer ya dosyayı yeniden
  adlandırıp yenisini hemen yerine koyar ve eskisini yeniden başlatmada siler, ya da yenisini yeniden başlatmada yerine
  koyar (Microsoft, "Windows Installer Error Messages", 1902 ve 1903); kısayol ya da program o arada eski haliyle
  kalabilir. Dağıtım aracı 3010'u başarı saymalıdır (17.5, "Çıkış kodları"). CI'daki prova bu adımda 2026-12-08'de bir
  kez 3010 aldı; adres yine yazılmıştı.
- Hiç adres yoksa uygulama ilk açılışta kullanıcıya sorar.
- **Kurumun kendi sertifika yetkilisi.** Sunucunun sertifikasını kurumun kendi CA'sı verdiyse, o CA'nın kökü (ve varsa ara
  sertifikaları) istemci makinelerin güvenilen depolarında olmalıdır: kök "Güvenilen Kök Sertifika Yetkilileri"nde, ara
  sertifikalar "Ara Sertifika Yetkilileri"nde, olağan yolla ilkeyle (Grup İlkesi) dağıtılmış. Paket hiçbir sertifika
  kurmaz; uygulama (WebView2) da güncelleyicisi de (WinHTTP) yalnız Windows'un sertifika deposuna bakar, kendi güven
  listeleri yoktur. Kök eksikse uygulama sunucuya bağlanamaz ve güncelleme indirilemez; kurulumdan önce bir istemcide
  tarayıcıyla sunucu adresinin uyarısız açıldığına bakmak yeterlidir.
- **İlke her ikisinden önce gelir**: `HKLM\SOFTWARE\Policies\Yanki\Desktop\ServerUrl`. Paket ilke anahtarını hiçbir zaman
  yazmaz; o yöneticinindir (17.4).

### 17.3 Ön koşul: WebView2 Runtime (K6)

Uygulama Microsoft Edge WebView2 Runtime içinde çalışır; paket onu taşımaz ve kurmaz. Kurulum, Microsoft'un "Distribute your
app and the WebView2 Runtime" sayfasındaki yolla runtime'ın kayıtlı sürümünü (`pv`) arar ve bulamazsa Türkçe ve İngilizce
bir iletiyle durur (`/qn`'de ileti kurulum logundadır, çıkış kodu 1603). Makine kapsamı yalnız makineye kurulmuş runtime'ı
kabul eder (kurulumu çalıştıran hesabın, ör. SYSTEM'in, kullanıcıya özel runtime'ı uygulamayı kullanacak kişilerde
yoktur); kullanıcı kapsamı ikisinden birini kabul eder. Windows 11'de ve güncel Windows 10'da runtime vardır. Olmayan
makineye BT, Microsoft'un "Evergreen Standalone Installer"ını yükseltilmiş olarak dağıtır
(`MicrosoftEdgeWebView2RuntimeInstallerX64.exe /silent /install`), sonra Yankı'yı. Runtime'ın kendi güncellemesi Microsoft
Edge Update'in işidir (bölüm 16).

### 17.4 İlke şablonları

`deploy/desktop/policy`: `Yanki.admx` ile `en-US\Yanki.adml` ve `tr-TR\Yanki.adml`. Merkezi depoya
(`\\<alan>\SYSVOL\<alan>\Policies\PolicyDefinitions`) ya da `%SystemRoot%\PolicyDefinitions`'a kopyalanır; Grup İlkesi
Düzenleyicisi'nde "Bilgisayar Yapılandırması → Yönetim Şablonları → Yankı → Masaüstü uygulaması" altında görünür. Dört ilke,
`SOFTWARE\Policies\Yanki\Desktop` altında; ilk üçü yalnız makine ilkesidir (`HKLM`), dördüncüsü (M5) bilgisayar ya da
kullanıcı için verilebilir (önce `HKLM`, sonra `HKCU`) ve bu yüzden "Kullanıcı Yapılandırması → Yönetim Şablonları → Yankı →
Masaüstü uygulaması" altında da görünür; uygulama açılırken okur:

| İlke | Değer | Ne yapar |
|---|---|---|
| Sunucu adresi | `ServerUrl` (REG_SZ) | Kurulumun ve kullanıcının adresinden önce gelir; kullanıcı değiştiremez (bölüm 16) |
| Windows ile oturum açmaya izin verilen sunucular | `AuthServerAllowlist` (REG_SZ) | Yerel intranet bölgesi kullanılmayan kurumlarda sessiz oturum açma (bölüm 16) |
| Proxy'yi Windows (WinHTTP) ile çözümle | `UseSystemProxyResolver` (REG_DWORD; Etkin 1, Devre dışı 0) | Yapılandırılmamış: WinHTTP, arızada geri çekilme ve kaydı; Etkin: aynı, ama kayıt yok sayılır (her açılış yeniden dener); Devre dışı: WebView2'nin kendi çözümleyicisi, geri çekilme yok (bölüm 16) |
| Kamera ve mikrofonu Yankı sunucusuna sormadan ver | `AutoGrantCameraMicrophone` (REG_DWORD; Etkin 1, Devre dışı 0) | Yapılandırılmamış ya da Etkin: kamera ve mikrofon yalnız sabitlenen kökene sorusuz verilir; Devre dışı: WebView2'nin kendi sorusu (bölüm 16, "Kamera, mikrofon ve ekran paylaşımı") |

### 17.5 Güncelleme, sürüm düşürme, onarım

- **Kendini güncelleyen kopya** (yalnız kullanıcı kapsamı ve makinede makine kurulumu yokken, 17.1): uygulama doğruladığı paketi `msiexec /i <dosya> /qn /norestart
  RELAUNCH=1` ile çalıştırır. Çalışan uygulamayı Windows Installer kendisi kapatır: dosyaları değiştirmeden önce Yeniden
  Başlatma Yöneticisi ile (sessiz kurulumda her zaman; `RELAUNCH=1` ile yanıt vermeyen süreç de sonlandırılır,
  `MSIRMSHUTDOWN=1`). Uygulama bu isteği oturum sonu işleyicisinden alır ve sayfaya, tepsi menüsünden "Çık"ta olduğu gibi,
  görünmediğini söyleyip elindekini (taslakları) yazması için en çok 300 ms tanır; Windows bu iletilere beş saniye,
  Yeniden Başlatma Yöneticisi zorla kapatmadan önce otuz saniye tanır. Logunda devrin (`update.handed-over`) ardından
  `presence.session-end` (`closeApp: true`), `presence.session-grace` ve `process.exit` görünür. Kurucu uygulamayı devirden
  sonraki beş saniyelik izlemenin sonuna kadar kapatmamışsa ve kurulum sürüyorsa uygulama kendisi çıkar
  (`update.installer-running`, ardından `process.quit`). Eski sürüm yeni dosyalardan önce, aynı kurulum işlemi içinde
  kaldırılır (yarıda kalan güncelleme eski sürüme döner). Kurulum bitince paket yeni sürümü aynı kullanıcı olarak,
  beklemeden, `--after-update` ile başlatır; **kurulum hatayla biterse** paketin ölümcül hata eylemi kurulu kalan eski
  sürümü aynı biçimde başlatır. Kişinin gördüğü: uygulama birkaç saniye kaybolur ve kendiliğinden geri gelir (devir
  pencere tepsideyken yapıldıysa tepside, değilse öne gelmeden); başarıda "güncellendi", hatada "güncelleme kurulamadı"
  notu. Hata aynı paketle kendiliğinden yeniden denenmez; kişi tepsi menüsünden günde bir kez bir kez daha deneyebilir.
  Her yolda tek örnek çalışır: paketin başlatmalarından yalnız biri çalışır (kurulum ya başarılı ya hatalı biter), bu
  güncellemede uygulama Yeniden Başlatma Yöneticisi'ne yeniden başlatma için kaydolmaz, ve hâlâ çalışan bir uygulamaya
  ulaşan başlatma hiçbir şey değiştirmez, pencere göstermez.
  `RELAUNCH` makine kapsamında ve SYSTEM hesabıyla yapılan kurulumda hiçbir şey başlatmaz.
- **Kabuğun başlatmadığı kurulum** (BT'nin makine kapsamı güncellemesi, `msiexec /i <yeni paket> /qn ALLUSERS=1`; ya da
  paketi elle çalıştıran kişi). Ne olduğu, kurulumun nereden çalıştığına bağlıdır:
  - **SYSTEM olarak, başka bir oturumdan** (yazılım dağıtım araçlarının olağan yolu): Yeniden Başlatma Yöneticisi bu
    durumda başka bir kullanıcı oturumundaki uygulamayı ne kapatabilir ne yeniden başlatabilir (Microsoft, `RmShutdown`,
    "Remarks"). Açık Yankı'lar açık kalır, değişemeyen dosya yeniden başlatmada değişir ve çıkış kodu 3010'dur; yeni
    sürüm bilgisayar yeniden başlayınca çalışır. Kişi bir şey görmez. Bunu önlemek için güncelleme kullanıcıların
    çalışmadığı saatte dağıtılır ya da 3010'dan sonra yeniden başlatma planlanır. (Bu yol CI'da sınanamaz: koşucunun tek
    oturumu vardır.)
  - **Kişinin kendi oturumunda** (BT masada yükseltilmiş komutla, ya da kişi paketi kendisi çalıştırır): Windows
    Installer uygulamayı Yeniden Başlatma Yöneticisi ile kapatır. Uygulama kapatma isteğinde yeniden başlatma için
    kaydolur (yalnız bu istekte, yalnız kurulumun kapatması için: bir çökme, donma ya da güncelleme yeniden başlatması onu
    başlatmaz; oturum kapatma ve kapanışta kayıt yapılmaz) ve sayfaya aynı anı tanır. Windows Installer kayıtlı
    uygulamaları kurulumdan sonra yeniden başlatır: Yankı yeni sürümle, kapandığı gibi (tepside ya da öne gelmeden) geri
    gelir. Windows'un kendi sınırları: yalnız en az 60 saniyedir çalışan uygulama yeniden başlatılır; yükseltilmiş
    çalışan ve oturumdaki kullanıcıdan başka bir hesapla çalışan uygulama yeniden başlatılmaz; hatalı biten kurulumdan
    sonra yeniden başlatılıp başlatılmadığını Microsoft'un belgesi söylemez. Bu durumlarda kişi Yankı'yı kendisi açar
    (ya da oturum açılınca başlatma açıksa bir sonraki oturumda açılır). Bu yeniden başlatma CI'da görüldü
    (2026-12-08, `machineclose`: makine kurulumu aynı oturumdan yükseltilmiş güncellenince Yankı yeni sürümle ve tek
    örnek olarak geri geldi; pencerenin gösterilip gösterilmediğini o koşunun çıktısı ayırt etmiyordu, durum artık
    pencereyi de şart koşar. Orada kabuk da kurulum da yükseltilmiş çalışıyordu, yani Windows bu durumda yükseltilmiş
    uygulamayı da yeniden başlattı). Yükseltilmemiş bir kişinin oturumu laboratuvarda bakılacaktır.
    Kaldırmada da uygulama kaydolur; kaldırmadan sonra Windows silinmiş dosyayı başlatamaz ve bir şey açılmaz.
- **"Otomatik uygulama kapatmayı devre dışı bırak" ilkesi** (`DisableAutomaticApplicationShutdown`, makine ilkesi,
  `HKLM\Software\Policies\Microsoft\Windows\Installer`): 1 iken Windows Installer Yeniden Başlatma Yöneticisi'ni hiç
  kullanmaz, 2 iken yalnız kullanılan dosyaları bulmak için kullanır (Microsoft, "DisableAutomaticApplicationShutdown").
  İkisinde de kurulum uygulamayı kapatmaz ve yeniden başlatmaz. Kendini güncelleyen kopya yine beş saniye sonra kendisi
  çıkar; dosyası o anda hâlâ kullanılıyorsa güncelleme yeniden başlatma ister (3010) ve paketin başlattığı uygulama
  henüz eski sürümdür: kişi "güncelleme kurulamadı" notunu görür, yeni sürüm bilgisayar yeniden başlayınca çalışır.
  Kabuğun başlatmadığı kurulumda açık Yankı'lar açık kalır ve 3010 döner. Bu ilkenin olduğu makinelerde güncelleme
  kullanıcıların çalışmadığı saatte ve yeniden başlatmayla planlanır. (İlkeli yol CI'da sınanmaz; bu madde Microsoft'un
  belgesinden çıkarılmıştır.)
- **Sürüm düşürme reddedilir**: daha yeni bir sürüm kuruluyken eski paket Türkçe ve İngilizce bir iletiyle durur (1603).
  Eski sürüme dönmek için önce kaldırılır, sonra eski paket kurulur. Aynı sürümden yeniden derlenmiş bir paket (yeni ürün
  kodu) kurulu olanı yükseltir; kurulu paketin kendisini yeniden çalıştırmak ise bakım kipidir ve bir şey değiştirmez
  (değer yeniden yazmak için 17.2'deki `REINSTALL` komutu).
- **Onarım**: `msiexec /fa Yanki.Desktop-<sürüm>.msi /qn` (makine kapsamında yükseltilmiş). Adres korunur, uygulama
  başlatılmaz.
- **Çıkış kodları**: 0 başarılı; 3010 başarılı, yeniden başlatma gerekir (yalnız kurulumun değiştirmesi gereken bir dosyayı
  o anda başka bir süreç tuttuysa; güncellemede de, onarımda da, adres değiştirmede de olabilir, 17.2: kayıt değerleri
  yazılmıştır, yalnız tutulan dosya yeniden başlatmayı bekler); 1618 başka bir kurulum sürüyor (sonra yeniden denenir).
  Dağıtım aracı 0'ı ve 3010'u başarı saymalıdır: Configuration Manager Windows Installer dağıtım türüne bunları
  kendiliğinden ekler (0 "Success (no reboot)", 3010 "Soft Reboot", 1641 "Hard Reboot", 1618 "Fast Retry"; Microsoft,
  "Create applications", "Default return codes"); başka bir araçta 3010'un başarı olarak tanımlı olduğuna bakılır, yoksa
  başarılı bir kurulum hata olarak raporlanır. Diğer her kod kalıcı başarısızlıktır ve aynı koşulda yeniden denemek
  sonucu değiştirmez: 1603 (WebView2 yok, daha yeni sürüm kurulu ya da başka hata; ayrıntı `/l*v <log>` ile alınan
  logdadır), 1625 (kurulum sistem ilkesiyle yasak: `DisableUserInstalls` ya da `DisableMSI` ilkesi kullanıcı kapsamını
  engeller; o makinelerde makine kapsamı kullanılır), 1730 ve diğerleri. Kendini güncelleyen kopya bu durumda yalnız
  "yeni sürüm var" der. Makine kapsamı yükseltme ister: yükseltilmemiş bir oturumdan `/qn ALLUSERS=1` başarısız olur.

### 17.6 Kaldırma ve kalanlar

`msiexec /x Yanki.Desktop-<sürüm>.msi /qn` (ya da "Yüklü uygulamalar"). Paketin yazdığı her şey gider: dosyalar ve klasör,
`SOFTWARE\Yanki\Desktop` (`InstallDir`, `ServerUrl`), `yanki://` anahtarının tamamı, kısayol. Makinede öteki türden bir
kopya kurulu olsa da böyledir ve o kopyaya dokunulmaz (iki tür bileşen paylaşmaz, 17.1). Bilerek kalanlar:

- **Kullanıcı verisi** `%LOCALAPPDATA%\Yanki\Desktop` (oturum çerezi, yerel veri, ayarlar, log, proxy çözümleyicisinin kaydı
  `proxy-resolver.json`; bölüm 16), uygulamayı kullanan her kullanıcıda. Yeniden kurulumda oturum ve yerel veri yerinde bulunur. Silmek için uygulama kapalıyken klasör
  silinir.
- Kullanıcı "Oturum açılınca başlat"ı açtıysa uygulamanın kendisinin yazdığı `HKCU\...\CurrentVersion\Run\Yanki` değeri
  (kurulum onu yazmadığı için kaldırmaz; artık olmayan dosyayı gösterir, Windows açılışta atlar; Görev Yöneticisi'nin
  "Başlangıç uygulamaları" sekmesinden ya da yeniden kurup ayarı kapatarak silinir).
- İlke anahtarı (`HKLM\SOFTWARE\Policies\Yanki\Desktop`): yöneticinindir.

### 17.7 Paketin üretilmesi ve imza (K3)

`.\deploy\desktop\Build-DesktopMsi.ps1`: kabuğu ürün derlemesiyle (`cargo build --release`, deneme özelliği olmadan) derler,
ikilinin deneme derlemesi olmadığını denetler ve paketi `artifacts\Yanki.Desktop-<sürüm>.msi` olarak üretir. Sürüm kabuğun
kendi sürümüdür (`Cargo.toml`; `tauri.conf.json` aynı olmalı); paket ile içindeki ikili hep aynı sürümü söyler. Paket
ikilinin yanına `LICENSE.txt`, `THIRD-PARTY-NOTICES.md` ve `THIRD-PARTY-NOTICES-rust-std.html`'i kurar. Sonuncusu Rust
standart kütüphanesinin bildirimleridir (bölüm 4.1): ikiliyi derleyen araç zincirinin kendi dosyası
(`rustc --print sysroot` altında `share/doc/rust/COPYRIGHT-library.html`), derleme sırasında değiştirilmeden kopyalanır.
Dosya yoksa, ya da ikili o araç zinciriyle derlenmemişse (ikili, onu derleyen araç zincirinin sürüm kimliğini taşır;
`-SkipCargo` ile önceden derlenmiş ikili başka bir araç zincirinden kalmış olabilir) derleme durur.
`.\deploy\desktop\Test-DesktopMsi.ps1` paketi kurmadan denetler; `-Rehearse` yalnız atılabilir bir makinede (CI koşucusu,
laboratuvar) gerçekten kurar.

İmza: derleme bir sertifika adıyla çağrılırsa (`-CertificateThumbprint` ile `My` deposundan, ör. donanım anahtarındaki
üretim sertifikası; ya da `-CertificateFile` ile bir PFX, ör. derleme makinesindeki atılabilir deneme sertifikası) önce
ikiliyi, sonra paketi `Sign-DesktopPackage.ps1` ile imzalar (SHA-256, isteğe bağlı RFC 3161 zaman damgası `-TimestampUrl`)
ve her dosyanın imzalayanının adı verilen sertifika olduğunu doğrular. Betik sertifika ya da anahtar üretmez, depoya bir şey
almaz, hiçbir şeye güven vermez, `signtool`'a otomatik seçim (`/a`) vermez. Deneme sertifikasıyla imzalanmış paket o
sertifikaya güvenmeyen makinede `-AllowUntrustedRoot` ister. Üretim anahtarı ve sertifikası hiçbir zaman depoya ya da CI'a
konmaz; türü ve yeri M7'nin sürüm adayından önce kararlaştırılır.

### 17.8 CI'daki masaüstü işleri: ne gösterir, ne göstermez

Masaüstünün işleri kendi iş akışındadır: `.github/workflows/desktop.yml` (`ci.yml`'den ayrı; kendi eşzamanlılık
grubu vardır, uzun bir masaüstü koşusu bir gönderimin sözleşme denetimlerini hiçbir zaman iptal ettiremez). Çekme
isteğinde istek başına bir grup vardır ve yeni gönderim eskisini durdurur; `main`'de, etikette, haftalık koşuda ve elle
başlatmada her işlemenin (commit) kendi grubu vardır, hiçbir koşu iptal edilmez ya da yerine başkası konmaz. Kurma,
imzalama ve gerçek güncelleme yalnız GitHub'ın her işten sonra attığı Windows koşucusunda yapılır; geliştirme makinesinde
bunların hiçbiri yapılmaz (K13).

- **`desktop-scope`** (Linux, saniyeler): olaya göre diğer iki işin koşup koşmayacağına karar verir. "Masaüstüne
  dokunur": çekme isteğinde birleştirme işlemesinin tabana göre farkı, `main`'e gönderimde gönderimden önceki işlemeye
  göre fark, şu yollardan birine değiyorsa: `clients/apps/desktop`, `deploy/desktop`, web'in `src/platform`'u, uçtan uca
  düzeneğin `rig`'i, güncelleme uçları, komutları ve deposu, kilit dosyası, bildirim dosyası, `desktop.yml`. Önceki
  işleme bilinmiyorsa (yeni dal, zorla gönderim) dokunmuş sayılır. Yol süzgeci yerine iş: süzgeçle atlanan bir iş akışı
  zorunlu denetimi "bekliyor"da bırakır ve çekme isteğini kilitler, koşulla atlanan iş ise "skipped" görünür ve geçmiş
  sayılır; kurma işinin tetikleri (etiket, haftalık koşu, elle başlatma) zaten yol süzgeciyle yazılamaz.
- **`desktop`** (Windows; önbellekle yaklaşık 25, önbelleksiz yaklaşık 40 dakika): masaüstüne dokunan çekme isteğinde ve
  `main`'e gönderimde, her sürüm etiketinde ve elle başlatmada. Rust araç zinciri burada ve yalnız burada tam sürümle
  sabitlenir (1.99.1). Kabuğun biçim, uyarı ve test denetimleri (ürün ve deneme derlemesi), deneme derlemesiyle
  senaryolar (README'deki liste; `network`, `stall`, `startup` gözlem ve ölçümdür, koşmaz), ürün MSI'ının derlenmesi ve
  kurmadan denetimi (Rust standart kütüphanesinin bildirimleri dahil). Önbellek (indirilen kutular ve derleme çıktıları)
  yalnız `main`'e gönderimde yazılır, etikette hiç okunmaz; çekme isteğinin yazabileceği önbellek GitHub'ın kuralıyla
  yalnız o isteğe görünür. Paket yalnız sürüm etiketinde yüklenir: imzasızdır ve içindeki kabuk hiçbir güncelleme
  anahtarına güvenmez (kendini hiç güncellemez); `THIRD-PARTY-NOTICES.md`'de "Decision pending" altında paket varken
  sürüm çıkmaz (§4.1, "Çıkış kodu 2").
- **`desktop-install`** (Windows; yaklaşık 50–65 dakika; masaüstüne dokunan `main` gönderiminde, her sürüm etiketinde,
  elle başlatmada ve haftada bir (pazartesi 04:23 UTC, varsayılan dalda: barındırılan görüntünün değişmesi gönderim
  olmadan da görünsün); çekme isteğinde hiçbir zaman): çıkış kriterinin 5. satırının kanıtı. Koşucuda yalnız o koşu için
  bir imza kimliği üretilir (`New-DesktopCiIdentity.ps1`): bir kök (yalnız o koşucunun makine kök deposuna güvenilir
  olarak eklenir, özel anahtarı hemen silinir), altında iki kod imzalama sertifikası (koşunun imzalayanı ve "başka
  imzalayan") ve bir güncelleme anahtarı: Windows'un tuttuğu, dışa aktarılamayan bir P-256 anahtarı (CurrentUser\My'de,
  kendi imzalı bir sertifikanın içinde; üretim anahtarının bir donanım modülünde bulunduğu gibi parmak iziyle bulunur).
  Derlemeye yalnız açık değerler girer (`YANKI_UPDATE_KEYS`, `YANKI_UPDATE_SIGNERS`). A sürümü (depo sürümünün bir altı,
  yalnız koşucunun kopyasında) ve B sürümü (depodaki) bu değerlerle derlenip imzalanır, B bir de başka imzalayanla
  imzalanır (`Build-DesktopCiPackages.ps1`). Sonra: imzası zorunlu tutularak kurmadan denetim; kurulum paketinin provası
  (kullanıcıya ve makineye kurulum, güncelleme, sürüm düşürmenin reddi, onarım, adres değişikliği, kaldırma, karışık
  durum ve iki sırada kaldırma: biri kaldırılınca kendisinden hiçbir şey kalmaz, öteki eksiksiz durur; satırları
  adımın günlüğündedir); gerçek güncelleme turu (`harness/main.ts updatereal`):
  - A kullanıcıya kurulur ve oturum açılınca başlatılır gibi (`--background`) açılır; kabuk kurulum türünü `user` okumalıdır.
  - **Oturum açma** (`signedin`): düğümün tohumlanmış bir kullanıcısı kurulu kabukta oturum açar (senaryoların yaptığı
    gibi oturum çereziyle; çerez, yalnız bu açılış için 127.0.0.1'de açılan DevTools kapısından konur). Kapıyı ürünün
    kendi bir anahtarı açmaz: WebView2'nin her uygulamada okuduğu makine ilkesi açar
    (`HKLM\SOFTWARE\Policies\Microsoft\Edge\WebView2\AdditionalBrowserArguments`, `yanki-desktop.exe` adlı değer;
    açılıştan önce yazılır, durum bitince silinir). Ortam değişkeni (`WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS`) kullanılmaz:
    ilk gerçek koşu (2026-12-08) onunla kapıyı 90 saniye kapalı buldu. Belgelenmiş ve olası neden yükseltmedir:
    koşucunun hesabı yükseltilmiş çalışır ve yükseltilmiş uygulamada WebView2 ortam değişkenlerini ve HKCU geçersiz
    kılmalarını yok sayar, HKLM ilkesini uygular (Microsoft, "Develop secure WebView2 apps"). Tek açıklama bu değildir:
    bir geliştirici makinesinde değişken yükseltilmemiş süreçte de kapıyı açmadı (aynı anahtar API'yle verilince açtı)
    ve bunun nedeni bilinmiyor. İlke yolu ilk koşusunda (2026-12-08, `81dd42b`) kapıyı açtı: oturum o kullanıcı olarak
    yanıtlandı ve işaret yazıldı (geliştirici makinesinde koşmaz: oraya HKLM yazılmaz). Bir durum
    düşerse tur, kabuğun o anki hâlini günlüğe yazar: kabuk süreci yaşıyor mu, `shell.jsonl`'nin son 40 satırı, kabuğun
    ve profilindeki WebView2 süreçlerinin komut satırları (tanıtıcılar `<handle>` ile değiştirilmiş), ilkenin değeri.
    Uygulama düğüme oturumunu sorar ve o kullanıcı olarak 200 alır,
    kendi yerel veritabanını (`yanki-chat-…`) açar; koşu, kökenin deposuna (IndexedDB ve localStorage) bir işaret yazar.
  - Değiştirilmiş paket, bilinmeyen anahtarla imzalanmış bildirim ve güvenilir ama sabitlenmemiş imzalayanlı paket
    reddedilir. Güvenilen anahtarla imzalanan bütün zarfları ürünün komutu yazar: `yanki updates sign --thumbprint`,
    anahtarı Windows deposunda bularak (yalnız bilinmeyen anahtarın zarfını düzenek kendisi yapar).
  - B'nin zarfı aynı komutla imzalanır ve düğümde `yanki updates publish` ile yayımlanır.
  - Windows Installer makine ilkesiyle bir anlığına kapatılır (`DisableMSI` = 2): kabuğun beş saniyelik izlemesi
    kurucunun gerçek ret kodunu görür, uygulama açık kalır; ilke kaldırılır.
  - **Kabuk kapandıktan sonra kurulum hatası** (`installfailed`): B'nin bu koşuya özgü, atılabilir bir kopyası (tur onu
    Windows Installer'ın kendi nesnesiyle değiştirir: `InstallFinalize`'tan hemen önce, betik yürütülürken başarısız
    olan tek bir ertelenmiş eylem (`YankiCiFailLate`, `cmd.exe /c exit 1`; A kaldırılıp B'nin dosyaları yazıldıktan
    sonra, A'yı yalnız geri alma yerine koyar) ve kendine ait bir paket kodu; gerçek B'ye dokunulmaz) sunulur. Kopyayı
    değiştiren betik kendi sürecinde koşar ve imzadan önce biter (`failingpackage`): Windows Installer'ın görünüm, özet
    bilgisi ve veritabanı nesneleri dosyayı .NET onları bıraktığında kapatır, süreç bitince ise Windows hepsini kapatır.
    İlk gerçek koşu (2026-12-08) aynı süreçte imzaladı ve signtool dosyayı kullanımda buldu. Betik bittikten sonra kopya
    ayrı bir süreçte salt okunur geri okunur ve gerçek B ile karşılaştırılır: paket kodu betiğin yazdığıdır ve B'ninki
    değildir, `YankiCiFailLate` CustomAction'da (tür 1058) ve InstallExecuteSequence'ta betiğin yazdığı yerdedir
    (InstallFiles ile InstallFinalize arasında), bu iki tabloda birer satır fazla, öbür her tablonun satır sayısı B'ninkiyle
    aynıdır; bir fark durumu düşürür. Sonra kopya ayrı bir süreçte paylaşımsız açılabilmelidir (açılamazsa durum düşer ve tutanı tur dışında bir şey olarak adlandırır; kaç denemede
    açıldığı yazılır), en son ayrı bir süreçte koşunun imzalayanıyla yeniden imzalanır. A onu devreder, kurucu A'yı
    kapatır, kurulum hatayla biter; paketin ölümcül hata eylemi kurulu kalan A'yı `--after-update` ile başlatır. Beklenen:
    Windows Installer'ın uygulama günlüğündeki kaydı (olay 11722) başarısız eylem olarak `YankiCiFailLate`'i adlandırır,
    A tepside geri gelir, durum "failed", tepsi menüsünde "bir kez daha dene" var, A'nın ilk bakışı aynı paketi yeniden
    devretmez ("earlier attempts failed"), kurulu dosya A'dır, tek bir `yanki-desktop.exe` çalışır.
  - Oturumu açık A, B'yi bulur, WebView2'nin yığınıyla indirir (WinHTTP'ye düşerse durum başarısızdır), imzaları
    doğrular, dosyayı tutarken `msiexec`'e verir. A iki yoldan biriyle biter, ikisi de doğrudur: kurucu onu Yeniden
    Başlatma Yöneticisi ile kapatır (kabuğun oturum sonu işleyicisi; ilk gerçek koşuda böyle oldu) ya da kabuğun beş
    saniyelik izlemesi kurulumun sürdüğünü görür ve kabuk kendisi çıkar. Tur hangisinin olduğunu ve devirden kaç ms sonra
    olduğunu yazar; A'nın süreci 60 saniyede bitmezse ya da ikisinin hiçbiri olmadıysa durum düşer (kurucunun
    kapatması sayılmak için Windows'un `session-end` satırı, ondan sonra `process.exit` ve sürecin 0 koduyla bitmesi
    gerekir: yalnız sorgu ya da zorla sonlandırılan süreç sayılmaz; 2026-12-08'den sonraki kabukta ayrıca sayfanın anı,
    `presence.session-grace`). A yeniden başlatma için kaydolmamış olmalıdır (kendi devri) ve B oturduktan 10 saniye sonra
    tek bir `yanki-desktop.exe` çalışmalıdır. B kurulur ve
    kurucu onu `--after-update` ile tepside açar (turun başlattığı süreçten başka bir süreç); kabuğun verisi
    (sabitlenen köken, WebView2 profili) yerinde kalır.
  - **Oturum durur** (`sessionkept`): kurucunun başlattığı B'nin penceresi düğüme oturumunu aynı çerezle sorar ve 200
    alır; kullanıcının oturum açtığı andan beri oturum açma sayfasının ya da bir oturum açmanın hiçbir isteği yoktur
    (`/api/v1/auth/` altında `session` dışındaki her yol). Ön uç çerezin değerini değil, SHA-256'sının ilk 16 onaltılık
    hanesini kaydeder.
  - **Yerel veri durur** (`localdatakept`): B bir kez daha DevTools kapısıyla (aynı makine ilkesiyle) açılır: işaret IndexedDB'de ve
    localStorage'da, uygulamanın kendi veritabanı yerinde, oturum aynı kullanıcıya aittir.
  - Geçerli imzalı ama eski sürüm (A, daha büyük sırayla "en yeni" diye) B'ye sunulur ve hiçbir şey indirilmez; B kaldırılır.
  - **Makine kurulumu dışarıdan güncellenir** (`machineclose`): A makineye kurulur ve kişinin açtığı gibi (pencere
    görünür) açılır; sayfaya, gizlendiğini öğrenince 150 ms meşgul kalıp sonra depoya bir işaret yazan bir dinleyici
    konur; A bir dakikadan uzun çalıştıktan sonra tur B'yi makineye kurar (yükseltilmiş, kişinin oturumunda: BT'nin
    masadan ya da kişinin elle yaptığı kurulum gibi). Beklenen: A kurucunun kapatma isteğiyle (`closeApp`) düzenli biter,
    yeniden başlatma için kaydolur, sayfanın işareti bir sonraki açılışta depodadır ve anın içinde yazılmıştır (zamanı
    Windows'un ilk sözünden sonra, `presence.session-grace` ve `process.exit` satırlarından öncedir: WebView2'nin
    süreçleri kabuktan uzun yaşadığından yalnız depoda olması anın verildiğini göstermez), kurulu dosya B'dir.
    Yeniden başlatma: Microsoft'un belgesi yükseltilmiş çalışan uygulamanın yeniden başlatılmadığını söyler
    (`RmRestart`) ve koşucunun kabuğu yükseltilmiş çalışır; yine de durumun ilk koşusunda (2026-12-08) yeniden
    başlatma geldi: tek örnek B. Gelirse tek örnek B olmalı, `--restarted` ile ve öne gelmeden; gelmezse
    (msiexec döndükten sonra 60 s içinde) durum düşer, gözlemi msiexec'in dönüş zamanını, çalışan süreç sayısını ve
    logun msiexec'in başlangıcından sonraki satırlarını yazar. Penceresi gösterilmeyen bir yeniden başlatma da durumu
    düşürür: A'nın penceresi gösteriliyordu, yeniden başlatılan örnek de başlamasından sonra 90 s içinde kendi
    `window.shown` satırını (`UpdaterRelaunch`, öne gelmeden) yazmalıdır.
    Gerçek bir kişinin yükseltilmemiş oturumunda yeniden başlatma CI'da gösterilemez; SYSTEM olarak başka oturumdan
    çalışan dağıtım aracı da (tek oturum).

  Her durum sert denetimdir: biri düşerse iş kırmızıdır ve tur orada durur. Tur nasıl biterse bitsin sonunda kendi
  güvenlik ağı koşar: paketin UpgradeCode'una ait, kullanıcıya ya da makineye kurulu kalan her ürünü ürün koduyla
  kaldırır (paket yoluyla değil: kurulu kalan, kendi paket kodu olan başarısız kopya olabilir; süren bir kurulum 1618
  dönerse beş dakikaya kadar yeniden dener; kaldırmadan önce hâlâ çalışan `yanki-desktop.exe`'den `--quit` ile çıkmasını
  ister, 60 saniyede çıkmayanı durdurur), turun bir anlığına koyduğu iki makine ilkesinden kalanı siler ve ne
  bulduğunu `clean-up:` satırlarıyla yazar; kurulu ürünler listelenemezse temiz demez, "bilinmiyor" yazar ve kaldırmadan
  sonra listeyi yeniden okur. Sonuç, sürümler, kabuğun okuduğu kurulum türü ve her durumun
  beklenen ve görülen sonucuyla işin özet sayfasına yazılır (ad, yol, anahtar yok). Bu iş hiçbir sır okumaz (okuyacak
  sır yoktur), önbellek kullanmaz, hiçbir şey yüklemez.

**WebView2 çalışma zamanı.** Barındırılan görüntünün yazılım listesi WebView2 Runtime'ı anmaz. Her iki iş
`Confirm-WebView2Runtime.ps1 -InstallIfMissing` ile bakar: makine kapsamında çalışma zamanı yoksa, yalnız o koşucuda,
Microsoft'un Evergreen Bootstrapper'ı Microsoft'un adresinden indirilir (WebView2 indirme sayfasındaki "Get the Link",
`https://go.microsoft.com/fwlink/p/?LinkId=2124703`), Authenticode imzasının Microsoft'a ait ve geçerli olduğu
denetlenir ve satıcının "Distribute your app and the WebView2 Runtime" sayfasındaki gibi yükseltilmiş süreçten
`/silent /install` ile makineye kurulur. Bulunan ya da kurulan sürüm adımın günlüğüne yazılır. Ürün çalışma zamanını
taşımaz ve kurmaz (K6); bu kural sevk edilen paketle ilgilidir, deneme makinesiyle değil.

**Çatallanmış depodan gelen çekme isteği** yalnız `desktop-scope` ve `desktop`'ı koşturur: iş tanımı `secrets.` içermez,
`GITHUB_TOKEN` salt okunurdur (`permissions: contents: read`), imzalama ve kurma işi çekme isteğinde koşmaz, isteğin
önbelleği `main`'e görünmez, yüklenen tek şey başarısızlıkta senaryoların sonuç dosyalarıdır.

**CI'ın göstermedikleri**: alan gerektirenler, yani alan üyesi makinede sessiz Windows oturumu ve kimlik sağlayıcısıyla
oturum açma (koşucudaki oturum tohumlanmış kullanıcının oturum çerezidir); kurumsal proxy, PAC ve WPAD (iki indirme yolu, vekil
çözümleyici anahtarı açık ve kapalı, kimlik soran vekil); özel CA'lı https düğüm (koşucuda düğüm 127.0.0.1 üzerinde http'dir);
standart (yönetici olmayan) hesapla yükseltme istemeden kurulum (koşucunun hesabı yöneticidir); BT'nin gerçek dağıtımı (Grup
İlkesi, makine kapsamında güncellemenin BT'ce yapılması); 1618 (başka kurulum sürerken); imza anahtarının gerçek bir donanım
modülünde (akıllı kart, HSM) durması ve PIN sorması (koşucudaki anahtar Windows'un yazılım anahtar deposundadır; bulunuşu ve
kullanılışı aynı yoldandır); gerçek bildirimler ve sistem tarayıcısı; internete çıkışı olmayan makine (koşucunun interneti
vardır). TLS güveni, Negotiate oturumu ya da proxy işleyişine dokunan bir değişikliği CI sınamaz.

**Bunlardan laboratuvarda bir kez görülenler** (CI'da değil; K2b, 2026-12-13, `docs/m4-measurements.md` §13; istemci Windows
10/11 değil Windows Server 2025, alan üyesi, etkileşimli oturum yok, makine kapsamında kurulum; hepsi bölüm 16'daki
`UseSystemProxyResolver` = 0 ilkesiyle, çünkü kabuğun varsayılanıyla sayfa proxy'siz doğrudan durumda da yüklenmedi; bu,
geri çekilmeden önceydi: geri çekilmeden beri aynı istemcide varsayılanla sayfa ilk açılışta yaklaşık 5,6 sn'de, sonraki
açılışlarda beklemeden yüklenir, aşağıdaki üçüncü tur ve `docs/m4-measurements.md` §16.2):
internete çıkışı olmayan makinede sessiz kurulum (kanıt giden engelleme kuralı, kuraldan sonraki denemeler, anlık bağlantı
örneklemeleri ve proxy'nin günlüğü; kural kendinden önce kurulmuş bağlantıları kesmedi); özel CA'lı https düğüm (kök yalnız
makine deposunda); alan üyesi makinede sessiz Windows oturumu (`kerberos`) ve belgeli oturum kapatmadan sonra form; açık proxy
ve PAC; mesaj ve dosya iki yönde; güncelleme bildiriminin üç ağ yolu ve eski sürüm reddi; BT'nin makine kapsamındaki
güncellemesi (aynı etkileşimsiz oturumda uygulamayı kapatamadı, kurulum 0 ile bitti, kişi yeniden açınca yeni sürüm; oturum ve
yerel veri durdu). İkinci turda (§14.3, aynı koşullar ve aynı ilke): kullanıcı kapsamında, **yükseltilmiş hesapla** sessiz
kurulum üç yapılandırmada; kabuğun kendi turu devire kadar (bildirim ve paket WebView2'nin yolundan, proxy ve PAC'ta proxy'den;
Authenticode ve sabitlenmiş imzalayan; öteki imzalayanın reddi; devir ve beş saniyelik izlemenin gerçek 1625'i, uygulama açık
kaldı); internetsizliğin kanıtı olarak güvenlik duvarının engellenen paket günlüğü (o süre içinde internete 136 deneme
düşürüldü; izin verilenler günlüğe yazılmadı, "geçen yok" bütün süreçlerin anlık bağlantı örneklemelerine dayanır). Üçüncü
turda (§16; ilke yok, yani kabuğun varsayılanı): üç yapılandırmada makine kapsamında ilk açılışın gerçek arızada geri çekilip
yüklenmesi (tetik her seferinde süre), sessiz oturum, mesaj, dosya ve bildirim; kullanıcı kapsamında (doğrudan, kurulum
yükseltilmiş oturumdan) kabuğun tuttuğu paketin kurulması, yeni sürümün `--after-update` ile açılması, oturum ve yerel verinin
durması; web görünümü kurulamayan kabuğun `webview.create-failed` satırı ve 3 çıkış kodu.

**Laboratuvarda da gösterilmeyenler** (bu turlardan sonra): kimlik sağlayıcısıyla (ADFS) oturum açma ve alan üyesi olmayan
makinede form; kabuğun varsayılan proxy çözümleyicisinin geri çekilmesiz çalışması (o makinede çözümleyici süreci arızalı,
§14.2, §16.2; kişili bir oturumda bakılmadı), WPAD, kimlik soran vekil; kabuğun kendi devrettiği `msiexec`'in başarması ve
kurucunun yeni sürümü `RELAUNCH=1` ile başlatması (yeni sürümün açılışı, oturum ve yerel veri yükseltilmiş oturumdan yapılan
kurulumla görüldü, §16.3), WinHTTP indirme yolu (laboratuvar makinesinde kişisiz oturumda yükseltilmiş kabuk WebView2'yi kuramaz, yükseltilmemiş kabuğun
kurulumunu `DisableMSI` varsayılanı reddeder; etkileşimli bir oturum ya da `DisableMSI` = 0 gerekir); standart (yönetici olmayan) hesapla
yükseltme istemeden kurulum ve güncelleme (sunucu Windows'unda yükseltilmemiş kullanıcının kendine kurması `DisableMSI`
varsayılanıyla 1625 ile engellidir, Windows 10/11 istemcisi gerekir); BT'nin gerçek dağıtımı (Grup İlkesi, SYSTEM olarak başka
oturumdan); 1618; imza anahtarının gerçek bir donanım modülünde durması (laboratuvardaki anahtar da yazılım anahtar
deposundaydı); kişi gerektirenler: gerçek bildirimler, sistem tarayıcısı, tepsiye tıklamada öne gelme, Yeniden Başlatma
Yöneticisi'nin kişinin yükseltilmemiş oturumundaki yeniden başlatması. Koşucunun Windows sürümü ve WebView2 çalışma zamanı GitHub'ın görüntüsününkidir
(adımın günlüğünde yazılır). Haftalık koşu, depoda 60 gün hiçbir etkinlik olmazsa GitHub tarafından kapatılır.

## 18. Medya sinyal vekili (M5)

Tarayıcı, masaüstü uygulaması ve telefon LiveKit'in sinyal bağlantısını medya düğümüne doğrudan değil, yanki.exe'nin kendi
adresi üzerinden kurar (`docs/m5-plan.md` T7): istemciye verilen adres `wss://<PublicUrl'nin adı>/media/<düğüm adı>`'dır ve
`api` düğümü onu, adı `Yanki:Media:Nodes` altında yazılı medya düğümünün `Url`'ine iletir. Tek ad, tek sertifika; web
uygulamasının içerik güvenlik politikası değişmez. Medyanın kendisi (UDP, TURN/TLS) vekilden geçmez, doğrudan medya
düğümüne gider.

**Ne iletilir.** Yalnız LiveKit'in dört sinyal yolu: `/media/<düğüm>/rtc` ve `/media/<düğüm>/rtc/v1` (WebSocket) ile
ikisinin doğrulama isteği `.../rtc/validate` ve `.../rtc/v1/validate` (düz `GET`). `/media/<düğüm>`'e gelen `HEAD`'i
(kitaplığın erişilebilirlik denetimi) vekil kendisi 200 ile yanıtlar. Başka her şey yerinde reddedilir ve medya düğümüne
hiçbir bağlantı açılmaz: yazılı olmayan düğüm adı ya da yol 404, beklenmeyen yöntem 405, gövdeli istek 400. Medya
düğümünün yönetim uçları (RoomService), ölçüleri ve başka yolları vekilden erişilemez. `/media` altındaki hiçbir istek web
uygulamasının sayfasını ya da `PublicUrl` yönlendirmesini almaz. Üst akış adresi yalnız yapılandırmadan gelir.

**Belirteç denetimi.** Vekil, iletmeden önce adresteki `access_token`'ın imzasını (HS256, düğümün API sırrıyla), düzenleyenini
(düğümün API anahtarı) ve süresini (LiveKit'in kendi altmış saniyelik payıyla) denetler; tutmayan istek 401 alır. Düğümün
anahtarı okunamıyorsa (anahtar girilmemiş, bu düğümde sır koruması yok, veritabanı yok) istekler 503 alır ve 5403 yazılır.
Belirteç biçiminde olmayan bir değer anahtar hiç okunmadan 401 alır. İzinlerin anlamına medya düğümü karar verir.

**Anahtar değişimi.** Vekil her düğüm için yalnız anahtar deposunun o anda verdiği anahtarı tanır; LiveKit'in
anahtar dosyası ise birkaç anahtar tutabilir. Anahtar önce depoda değiştirildiği için, değişimden sonra eski anahtarla
imzalanmış her belirteç (görüşmedeki katılımcıya LiveKit'in verdiği yenileme belirteci de) vekilden 401 alır ve kitaplık
bunu yeniden denemez: görüşmedeki bir istemcinin sinyal bağlantısı bir sonraki yeniden bağlanmada kurulamaz. M5'in
kuralı: bir düğümün anahtarı o düğümde arama yokken ve sakin bir saatte değiştirilir (sıra bölüm 4.2, "Anahtarlar ve
değişimi"); o zaman yenilenecek belirteç de yoktur. Kural değişimden sonraki dakikayı kapatmaz: her `api` düğümü anahtarı en çok 60 sn
bellekte tutar (`yanki media-node set-key` kendi sürecinde yazar, çalışan düğümlerin belleğini yenilemez), bu yüzden
birden çok `api` düğümü olan kümede değişimden sonraki dakikada düğümler farklı anahtar tutar. Bir `api` düğümünün eski
(ya da yeni) anahtarla verdiği katılım belirteci, sinyal bağlantısı öteki anahtarı tutan bir `api` düğümünün vekiline
düşerse 401 alır ve kitaplık yeniden denemez: o medya düğümünde o dakikada başlayan bir aramaya katılım, düğümde değişim
başlarken hiç arama olmasa da kurulamayabilir. Yeni aramaları bir medya düğümünden uzak tutmanın yolu bugün yoktur; bu
yüzden değişim sakin bir saatte yapılır. Tek `api` düğümünde belirteci üreten ve denetleyen aynı bellektir; orada yalnız
belleğin yenilendiği anda, belirteci o andan hemen önce almış ve bağlantısını hemen sonra açan bir katılım düşer.
Kural `docs/m5-plan.md` §4'te iki kayıtta verildi: `m5-media-proxy`'nin kaydında liderin 1. kararı (anahtar arama yokken
değiştirilir) ve `m5-livekit-qualify`'ın kaydında liderin 2. kararı (webhook imzasının aralığı); değişimden sonraki bu
dakika o kayıtlarda anılmaz. Eski anahtarın bir süre kabul edildiği aralıksız değişim M7'nin izleme listesindedir.

**Başlıklar.** Medya düğümüne yalnız WebSocket el sıkışmasının başlıkları, `User-Agent` ve `Accept` gider; çerez,
`Authorization` ve istemcinin bütün iletim başlıkları (`X-Forwarded-*`, `Forwarded`, `X-Real-IP`, `CF-Connecting-IP`)
atılır ve vekil tek bir `X-Forwarded-For` yazar: istemcinin adresi, yük dengeleyici `Yanki:Server:KnownProxies`'te
yazılıysa onun ilettiği adres. LiveKit bunu katılımcının istemci bilgisine ve kendi günlüğüne yazar. Medya düğümünün
yanıtından yalnız el sıkışma başlıkları ve içeriğin türü, uzunluğu ve önbellek kuralı geçer; çerez, CORS, çerçeve, HSTS ve
içerik güvenlik politikası başlıkları ile yönlendirme atılır.

**Ağ.** Medya düğümünün HTTP kapısı (LiveKit `port`, varsayılan 7880) yalnız `api` düğümlerinden erişilebilir olmalıdır;
istemcilerin ona yolu gerekmez. Vekil sistem proxy'sini kullanmaz, yönlendirme izlemez; bağlantı kurma süresi 5 sn'dir.
Medya düğümü bağlantıyı reddederse ya da yanıt vermezse istemci 502 ya da 504 alır ve kitaplık yeniden dener; çalışan bir
bağlantının medya düğümü tarafı koparsa istemcinin bağlantısı da hemen kapanır. Bir sinyal bağlantısı arama boyunca açık
kalır ve `api` düğümünde iş parçacığı tutmaz.

**Durdurma.** Düğüm boşaltmaya başlar başlamaz vekilden geçen bütün bağlantılar kapatılır ve boşaltma sürerken gelen
istekler 503 alır: kitaplık başka bir `api` düğümü üzerinden sürdürür, durdurma kapanış süresini beklemez.

**Günlükte ne görülür.** Belirteç adresin sorgusundadır; o yüzden vekilin hiçbir satırı sorguyu yazmaz. YARP'ın kendi
günlük kategorileri (`Yarp.*`) her düzeyde kapalıdır (iletme satırı adresi sorgusuyla yazardı); çerçevenin istek başlangıcı
satırı (`Microsoft.AspNetCore.Hosting.Diagnostics`) Warning'in altında yazılmaz. İstek günlüğü yolu sorgusuz yazar. Vekilin
kendi satırları (`Yanki.Media.Proxy.MediaSignalProxy`):

| Olay | Düzey | Ne zaman | Alanlar |
|---|---|---|---|
| 5400 | Debug | İstek yerinde reddedildi | düğüm (yalnız yazılı bir adsa; değilse `-`), yol, neden, durum kodu |
| 5401 | Information | Vekilli bir sinyal bağlantısı bitti | düğüm, yol, sonuç (`completed`, `client_closed`, `closed_by_drain`, `upstream_*`), süre |
| 5402 | Warning | Medya düğümü bir isteği karşılayamadı ya da kurulmuş bir bağlantı onun yanından koptu (`upgrade`; aşağıda). Dakikada en çok bir satır, düğüm başına | düğüm, yol, hata, istisnanın türü, soket hata kodu, durum, süre, yazılmayanların sayısı |
| 5403 | Warning | Düğümün anahtarı okunamıyor (dakikada en çok bir satır, düğüm başına) | düğüm, neden |
| 5404 | Debug | Bir doğrulama isteği iletildi | düğüm, yol, durum, sonuç, süre |
| 5405 | Information | Boşaltma vekilli bağlantıları kapatıyor | sayı |

"İstemciler medya düğümüne ulaşamıyor" şikâyetinde önce 5402'ye bakılır: `connect` ve `ConnectionRefused` düğümün kapalı
olduğunu, `timed_out` ağın ya da güvenlik duvarının yolu kestiğini söyler. Gerçek arıza bu ikisidir; dakikalık seri
`media.proxy_failures` da yalnız bunları sayar (bölüm 12.1). **`upgrade` ve durum 101 başka bir şeydir:** istek kabul edilmiş,
bağlantı kurulmuş ve yazılan süre kadar yaşamış, sonra medya düğümünün yanından kopmuştur (çoğunlukla `IOException`,
`ConnectionReset`); süre bir yanıt gecikmesi değildir. Olağan bir kapatmada da görülür. Yanında 5301 varsa medya düğümünün
gidişinin izidir; birkaç saniyede geri gelen bir medya düğümü 5301 yazdırmayabilir, o yüzden aynı anda birçok arama koptuysa
medya düğümünün Sistem günlüğüne de bakılır (7031). Dakikada tek satır yazıldığı için bir `upgrade` satırı aynı dakikadaki bir
`connect`'i gizleyebilir (yazılmayanların sayısı tür ayırmaz); seri gizlemez. Medya yollarındaki 502 ve 504'ün istek satırları
Warning'dir ve Uygulama günlüğüne gitmez (5402 gider). Ölçüler (`Yanki.Media` ölçeri): `yanki.media.proxy.connections_open`,
`yanki.media.proxy.connections_opened` (`route`), `yanki.media.proxy.refused` (`reason`: `unknown_node`, `unknown_path`,
`method`, `body`, `token_missing`, `token_invalid`, `token_expired`, `key_unavailable`, `draining`),
`yanki.media.proxy.upstream_failures` (`error`: `connect`, `timed_out`, `response`, `upgrade`, `other`).

## 19. Push'u açmak (M5)

Push kurulumda kapalıdır (`docs/m5-plan.md` K4): `Yanki:Push:Enabled` `false` iken hiçbir düğüm push kuralını koşturmaz, iş
kuyruğuna push işi yazmaz, dışarıya tek istek atmaz; bağlantı açılışında web push anahtarı duyurulmaz, web uygulaması abone
olmaz ve abonelik isteği `409 push_disabled` alır. Tarayıcı push'u her zaman tarayıcı üreticisinin internetteki hizmetinden
geçer (Edge'de `*.notify.windows.com`, Chrome'da `fcm.googleapis.com`, Firefox'ta `updates.push.services.mozilla.com`):
interneti olmayan ağda çalışmaz. Masaüstü uygulamasının push'a ihtiyacı yoktur (bildirimi açık bağlantısından alır).

**Açmak.**

1. Anahtar: yükseltilmiş bir komut isteminde, anahtar halkasına yazabilen bir düğümde (kimlik kaynaklarının sırlarında olduğu
   gibi) `yanki push key generate`. Komut sunucunun web push (VAPID, P-256) anahtar çiftini üretir, gizli yarısını korumalı
   anahtar halkasına (`cluster_secrets`, `web-push`) yazar ve yalnız açık yarısını yazdırır. Her düğüm yeni anahtarı en geç bir
   dakikada kullanır.
2. Ayarlar (`docs/configuration.md` "`Yanki:Push`"): `Enabled` `true`; `AllowedHosts` izin verilen push hizmetlerinin ana
   bilgisayar son ekleri (ör. `notify.windows.com`, `fcm.googleapis.com`); dışarıya aktarıcıdan çıkılıyorsa `Relay:Url` ve
   aktarıcının sertifikası (`Relay:AllowedThumbprints` ya da `Relay:AllowedSubjects`; aktarıcının kurulumu kendi bölümündedir),
   iç düğümler push hizmetlerine kendileri çıkabiliyorsa onun yerine `DirectSend` `true` (kapalı gelir); `Subject`, push
   hizmetlerine verilecek iletişim adresi (`mailto:push-admin@corp.example` ya da bir `https:` adresi; aşağıda "Push hizmetine
   giden kimlik"). Ayarlar başlangıçta okunur: düğümler yeniden başlatılır.
3. `yanki doctor`'ın `push` satırı: push kapalıyken OK; açıkken `Subject` yoksa (satır neyin eksik olduğunu ve nasıl
   verileceğini söyler), anahtar yoksa, bu düğüm anahtarı okuyamıyorsa ya da dışarı çıkış yolu yoksa (aktarıcı istemcisi yok ve
   `DirectSend` kapalı) Error, doğrudan gönderimde Warning (düğümün dışarı HTTPS çıkışı
   gerekir), aktarıcıyla OK. Satır yol ile izinli listenin uzunluğunu yazar; anahtar, adres ya da liste girdisi yazmaz. Push
   açık ama işlemez durumdayken web istemcilerine anahtar duyurulmaz, yani abone olmazlar: bağlantı açılışındaki duyuru push'un
   bu satırla aynı "işler mi" yanıtından okunur (`Enabled` tek başına yetmez), yalnız `api` düğümünde. `push` satırı `api`
   olmayan düğümde "Not an api node" der ve bir şey denetlemez.

**Kim, ne zaman, ne alır** (`docs/protocol.md` "Push kuralı (T15 a)"). Kural tek bir `api` düğümünde, iş kuyruğundaki
`push-rule` işini sahiplenen düğümde koşar: yeni mesajları kimlik sırasıyla okur (gönderim yoluna dokunmaz) ve çalan arama
satırlarına bakar. Birebir ve grupta her mesaj, kanalda anma; sessize alınmış konuşmaya ve `none` düzeyine gitmez. Çalan arama
sessize almaya ve düzeye bakmaz; cevapsız arama bakar. Bağlantısı kümenin herhangi bir `api` düğümünde açık oturuma hiçbir push
gitmez; kişinin başka bir cihazı bağlıyken öteki cihazlar on saniye bekler ve mesaj o arada okunduysa push gitmez. Push
içeriksizdir: yalnız tür ve kimlikler, abonelik anahtarlarıyla şifrelenmiş (RFC 8291) ve sunucunun anahtarıyla imzalı (RFC 8292).
TTL mesajda ve cevapsız aramada bir gün, gelen aramada ayarlı çalma süresidir (`Yanki:Media:RingSeconds`; her zilde ve her
arananda aynı); gelen arama `Urgency: high`, ötekiler
`normal`; aynı cihazda aynı konuşmanın (gelen aramada aynı aramanın) teslim edilmemiş eski push'unun yerini yenisi alır. Push hizmetinin
yanıtı: 2xx tamam; 404 ve 410 aboneliği siler; 429 ve 5xx en çok üç denemeyle sonra yeniden denenir; başka her yanıt sayılır ve
bırakılır. Gelen arama push'u her denemeden (ilki ve her yeniden deneme) hemen önce kişinin satırını yeniden okur: satır artık
çalmıyorsa (başka cihazda yanıtlandı, reddedildi, iptal edildi) gitmez ve `not_ringing` sayılır. Mesajın yazılmasından isteğin
çıkışına gecikme tipik olarak bir iki saniyedir (bir saniyelik oturma payı dahil).

**Sınırlar.** Kuralı koşturan düğüm durunca iş, imlecini taşıyarak başka bir `api` düğümüne geçer; düğüm ölürse öteki düğümler
sahipsiz kalan işi yirmi saniye sonra serbest bırakır ve yeni sahip en çok son otuz saniyeyi yeniden okur (bir mesajın push'u
iki kez gidebilir), on saniye bekleyen push'lar ise kaybolur. İşin ne kadar süre sahipsiz kaldığını yeni sahip, işi aldığı
SQL deyiminin içinde, SQL Server'ın saatiyle okur: önceki sahibin son yenilemesinden (ölen düğümün talebi serbest
bırakılırken bu an silinmez) ya da düzenli devirde işin yazılışından bu yana geçen süre (`docs/m5-plan.md` P39). İş
`jobs`'ta tek satırdır (P47 a): sahip yarım dakikada bir ve durunca satırı tamamlamaz, imleciyle yeniden bekleyen yapar
(yarım dakikalık yazımda onu hemen yeniden alır); yeniden yazılan satırın damgası yeni bir yazılışınkidir. Push hiç
açılmamış kurulumda satır yoktur; push kapatılınca son sahibin devrettiği bekleyen satır imleciyle kalır (bugüne dek de
böyleydi), push yeniden açılınca alınır ve bir dakikadan eski olduğu için kural şimdiden başlar. Bu
damgaları düğümler kendi saatleriyle yazdığı için her sahip, saatinin SQL Server'ınkinden farkını da işe yazar ve yeni sahip
süreyi onunla düzeltir: hiçbir düğümün saati ya da onun SQL Server'ınkinden farkı sonucu değiştirmez. Süre bir dakikayı
aşarsa (push kapalıydı, ya da iş o kadar süre sahipsiz kaldı; P33) yeni sahip imleci kullanmaz, şimdiden başlar ve hiçbir
şeyi yeniden oynatmaz: o aradaki mesajların push'u gitmez, devralınan çalan satırlar da bırakılır (o an hâlâ çalan satırın
zili yeni sayılıp gider). Daha kısaysa (sahip değişimi) kaldığı yerden sürer. Düğüm ölümünde süre son yenilemeden yirmi
saniyelik serbest bırakma ve iki saniyelik teklif aralığıyla olağan olarak yirmi iki saniye kadardır; sınırın altında otuz
sekiz saniyelik pay kalır. Bunun yanında, işin serbest bırakılmasının kendisi düğümlerin saatiyle karar verilir: saati
ötekilerden ileri olan düğüm canlı sahibin talebini erken bırakır, geri olan ölü sahibinkini geç bırakır (bu durumda iş
gerçekten o kadar sahipsiz kalmıştır). Canlı sahip talebini beş saniyede bir yeniler, talep yirmi saniyede bayatlar: bir
düğümün saati sahibinkinden on beş saniyeye yakın (yenileme aralığı ve bir geçiş düşülünce kalan pay) ileriyse canlı talebi
bırakır, bu yüzden düğümlerin saatleri birbirine bundan çok daha yakın olmalıdır (Windows etki alanının saat eşitlemesi
yeter). Yeni sahip işi aldıktan sonraki ilk geçişte işi kendi damgası ve saat farkıyla yeniden yazar, başaramazsa her
geçişte yeniden dener: o yazıma dek iş yeni sahibin damgasını önceki sahibin saat farkıyla taşır, bu arada yeni sahip de
ölürse sonraki sahibin süresi iki düğümün saat farkları arasındaki fark kadar kayar. Saat farkı taşımayan, önceki sürümün yükü
(sürüm yükseltmedeki ilk devir) SQL Server'ın saatiyle yazılmış sayılır; yeni sürüm, yükseltme sürerken önceki sürümün
düğümleri için yazım anını da yazmaya devam eder. İş imleçle birlikte çalmakta olan ve zili bildirilmiş satırları da
taşır: düzenli devirde (düğümün durması, sürüm yükseltme) yeni sahip bu satırları yeniden çaldırmaz ve cevapsız biterlerse
bildirir. Düğüm ölür ya da sahipliği kaybederse iş en çok otuz saniye önceki yazımdan devralınır: o arada çalmaya başlamış
satırların zili ikinci kez gidebilir, o arada başlayıp biten satırların cevapsız arama push'u gitmez.

Bir oturumun bağlı olup olmadığını kuralın düğümü kümenin bütününde bilir (`docs/m5-plan.md` P22): düğümler arası durum
bilgisi (`NodePresence`) kişilerle birlikte bağlı oturumları da taşır, bağlantı açılışı ve kapanışı bunu yayınlar
(`docs/cluster.md` "Presence"). Yanıt mesh kadar tazedir: başka düğüme geçen istemci yeniden bağlanırken kısa bir an iki
düğümde ya da hiçbirinde bağlı görünür, o anda verilen karar push gönderir; `NodeBye` demeden ölen düğümün oturumları,
düğüm `cluster_nodes`'tan düşene dek (varsayılanla yirmi saniye kadar) bağlı sayılır ve o sürede onlara push gitmez (istemci
başka düğüme bağlanıp kaçırdığını okur); bölünmede peer'in son listesi bağlantı geri gelene dek durur. **Sürüm yükseltme:**
oturum taşımayan eski sürüm düğümün oturumları "bağlı değil" sayılır; karışık sürüm süresince o düğüme bağlı bir sekme,
kişinin öteki cihazı gibi on saniye sonra okunmamış mesajın push'unu, zili ve cevapsız aramayı hemen alabilir (tarayıcı sekmesi
açıkken de işletim sistemi bildirimi çıkabilir). Bütün düğümler yeni sürüme geçince biter.

Kimliği daha sonraki bir mesajdan önce okunup kaydı geç commit edilen mesaj (düğüm saatleri arasındaki kayma, uzun süren commit)
ikinci bir okumayla bulunur: imlecin gerisi kimlikler üç saniye eskiyince yeniden okunur ve ilk okumanın görmediği mesaj o
zaman push alır (`late` sayılır). Kimliğinin zamanından üç saniyeden geç commit edilen ya da sahip değişirken geciken mesaj push
almaz.

**Anahtar değişimi.** Yeni anahtar eski anahtarla yapılmış her aboneliği geçersiz kılar. `yanki push key generate` var olan bir
anahtarı yalnız `--replace` ile değiştirir; değiştirince bütün abonelikleri siler (5508 yazılır) ve tarayıcılar yeni anahtar
duyurulunca yeniden abone olur.

**Push hizmetine giden kimlik** (`docs/m5-plan.md` P23, P24). Push hizmeti üçüncü taraftır (Google, Microsoft, Mozilla, Apple);
bir push isteğinde gördüğü her şey şudur: kendi adresi (tarayıcının aboneliği; adresi tarayıcı ve hizmet seçer), `TTL`,
`Urgency`, `Topic`, `Content-Encoding: aes128gcm`, imzalı `Authorization` ve şifreli gövde. Bizden giden kimlik yoktur:

- İmzanın iletişim alanı (`sub`) `Yanki:Push:Subject` ayarıdır; kurum seçer ve bir paylaşılan posta kutusu ya da genel bir
  sayfa olması önerilir. Sunucunun kendi adresi hiçbir zaman kullanılmaz (iç sunucu adı her istekle dışarı giderdi). Ayar
  yokken push açık olsa da çalışmaz: hiçbir şey gönderilmez, anahtar duyurulmaz, `doctor` Error der. İmzanın öteki alanları
  isteğin gittiği hizmetin kökeni (`aud`), bitiş zamanı ve sunucunun açık anahtarıdır (`k`); açık anahtar bu sunucunun bütün
  aboneliklerinde aynıdır, çünkü tarayıcı aboneliği o anahtara bağlar (RFC 8292'nin amacı budur).
- `Topic` konuşmanın ya da aramanın kimliği değildir: aboneliğe özgü, sunucunun push anahtarından türetilen anahtarla
  hesaplanmış bir özettir. Hizmet aynı konuşmadaki iki kişinin cihazlarını konu başlığından eşleştiremez; anahtar değişince
  bütün konu değerleri de değişir.
- Gövde her türde aynı uzunluktadır (358 bayt): mesaj, cevapsız arama ve gelen arama uzunluktan ayırt edilmez. `Urgency` ve
  `TTL` gelen aramayı yine belli eder (çalan bir telefonun hemen uyanması için gereklidir).
- Zamanlama abonelikleri hâlâ birbirine bağlayabilir: bir mesajın push'ları bütün üyelerin cihazlarına, bir aramanın zili
  bütün arananların cihazlarına aynı anda çıkar (ortamın doğasıdır, gizlenmeye çalışılmaz; `docs/m5-plan.md` P33). Hizmet
  bundan hangi aboneliklerin bir aramayı ya da konuşmayı paylaştığını tahmin edebilir; konu başlığı bu bilgiyi kalıcı ve kesin
  kılmaz. Gelen aramanın `TTL`'si artık çalmanın kalan süresi değil ayarlı çalma süresidir: her zilde ve her arananda aynı
  sayıdır, aramaları birbirinden ayırmaz. Gönderen her denemeden önce satıra yine bakar ve çalma bitince göndermez; çalma
  süresi içinde hizmette bekleyip geç ulaşan zil, hizmet işçisinin sunucudan okuduğu içerikle gösterilir (`POST
  /api/v1/push/notification`, `docs/protocol.md` "Bildirimin içeriği").

Safari: Apple'ın belgesi ("Sending web push notifications in web apps and browsers") ağ çıkışı kısıtlıysa
`https://*.push.apple.com`'a izin verilmesini söyler; izinli listeye `push.apple.com` eklenir (belgeden, görülmedi). Aynı
belge iletişim alanı bir URL ya da `mailto:` değilse isteği reddeder; alanın hiç olmadığı isteği reddettiği belgede yazmıyor,
bildirilmiştir. `Subject` her hizmet için zorunludur.

**Kapatmak.** `Enabled` `false` ve düğümlerin yeniden başlatılması: kural durur, dışarıya istek gitmez, bağlantı açılışında
anahtar duyurulmaz; web istemcileri yeniden abone olmaz, tarayıcıdaki aboneliği ise yalnız bir abonelik isteği `409
push_disabled` alınca ya da çıkışta bırakır (`docs/protocol.md` "Cihazlar ve web push", Duyuru; P21). Sunucudaki abonelik
satırları kalır ve kullanılmaz.

**Oturumun sonu.** Çıkış, bir oturumun ya da kişinin bütün oturumlarının iptali ve dizinin hesabı kapatması o oturumların
aboneliklerini iptalin kendi SQL işleminde siler (`docs/m5-plan.md` P25): iptal commit edildiyse abonelikler de gitmiştir,
edilmediyse ikisi de yerindedir (ortak bilgisayarda sonraki kişiye bildirim gitmez). Aynı anda gelen bir abonelik kaydı iptali
bekletir ya da oturumu bitmiş bulur; satır geride kalmaz. Süresi dolan oturumun aboneliği kurala hiç okunmaz ve oturum
süpürücüsünün silmesiyle gider.

**Günlük ve ölçüler.** Olaylar (`Yanki.Push`); hiçbir satır, ölçü ya da hata metni abonelik adresi, anahtar, başlık değeri ya
da kişi taşımaz:

| Olay | Düzey | Ne zaman |
|---|---|---|
| 5500 | Information | Push kuralı bu `api` düğümüne geçti |
| 5501 | Information | Bu düğüm push kuralını bıraktı |
| 5502 | Warning | Kuralın bir turu başarısız oldu; sonraki turda yeniden denenir |
| 5503 | Warning | Push açık ama bu düğümde işlemez (anahtar yok, çıkış yolu yok, anahtar okunamıyor); dakikada en çok bir satır |
| 5504 | Debug | Bir push bırakıldı (push hizmeti ya da çıkış yolu reddetti); her zaman sayılır |
| 5505 | Debug | Push hizmetinin "yok" dediği abonelik silindi |
| 5506 | Warning | Gönderim ya da gecikme kuyruğu doldu, push'lar bırakıldı; dakikada en çok bir satır |
| 5507 | — | Kullanılmıyor: oturum sonundaki silme iptalin işlemine girdi, ayrıca başarısız olamaz (numara yeniden verilmez) |
| 5508 | Warning | Web push anahtarı değiştirildi (`--replace`); bütün abonelikler silindi |
| 5509 | Warning | Bir push beklenmeyen bir hatayla gönderilemedi ve bırakıldı (`not_operable` sayılır); gönderim sürer. Dakikada en çok bir satır, yalnız türü ve hata sınıfını yazar |

Web push anahtarı SQL Server'a o an ulaşılamadığı için okunamazsa push bırakılmaz: bekletilir ve yeniden denenir (`retry`
sayılır, 5503 yazılır); toplam üç denemeden sonra bırakılır (`retry_exhausted`).

Ölçüler (`Yanki.Push` ölçeri): `yanki.push.attempts` (`kind`, `outcome`:
`accepted`, `gone`, `retry`, `retry_exhausted`, `rejected`, `refused`, `expired`, `overflow`, `not_operable`,
`bad_subscription`, `not_ringing`), `yanki.push.delay` (ms, `kind`), `yanki.push.rule.decisions` (`kind`, `decision`: `now`,
`delayed`, `connected`, `read_meanwhile`, `session_ended`; `late` cihaz değil, ikinci okumanın bulduğu mesajı sayar).

## 20. Medya düğümleri: sağlık, webhook ve `doctor` (M5)

Bu bölüm medya düğümlerinin (LiveKit) Yankı tarafını anlatır; kurulum, kapılar, anahtarlar ve TURN bölüm 4'tedir, sinyal
vekili bölüm 18'dedir.

**Sağlık ve yerleştirme.** Her `api` düğümü `Yanki:Media:Nodes` altındaki her medya düğümünü iki saniyede bir yoklar: o düğüm
için tutulan anahtarla imzalanmış bir oda hizmeti çağrısı (`ListRooms`), en çok 1,5 sn. Bir yoklama başarılıysa düğüm
sağlıklıdır (yalnız LiveKit'in oda listesi sayılır: adresteki başka bir sunucunun 404'ü ya da gövdesiz bir yanıtı yanlış
adrestir, `not_livekit`); sağlıklı bir düğüm art arda iki yoklamada yanıt vermezse (bağlantı yok, süre doldu, 5xx, anahtar
reddedildi, anahtar okunamıyor ya da adres LiveKit değil) sağlıksızdır. Bir arama çağrısı düğümü yanıtsız bulunca yoklama beklemeden yinelenir; ölen düğüm böylece
birkaç saniye içinde bilinir. Yeni arama, sağlıklı düğümler arasında süren aramalarında en az kişinin oturduğu düğüme kurulur.
Düğümü sağlıksız olan bir aramanın istemcisi yerini sorduğunda (sinyali iki saniyeden uzun kopuk kalınca, T6) oda sağlıklı
başka bir düğüme taşınır: ilk soran taşır, ötekiler aynı yeri alır; eski düğüme ulaşılabiliyorsa eski oda silinir, değilse o
düğüm geri geldiğinde odası aramanın yeri değildir, olayları yok sayılır ve mutabakat onu siler.

**Hazır olma.** Sağlıklı medya düğümü yokken `api` düğümü hazır kalır: `/readyz` 200 ve `Degraded` döner (`media-nodes`
denetimi); aramalar 503 alır, sohbet etkilenmez (M4'teki dosya payının kalıbı). Medya düğümü yapılandırılmamışsa denetim
sağlıklıdır ve aramalar kapalıdır.

**Yönetim panelinde** (kurum yöneticisi, `MediaRead`; salt okunur, panelden arama bitirilemez) üç ekran vardır. *Medya
düğümleri*: yapılandırılmış her düğüm adıyla, sağlıklı mı ve son yoklamanın zamanı, üzerinde süren arama ve katılmış kişi
sayısı. Sağlık **yanıt veren `api` düğümünün son yoklamasıdır**, kümenin ortak görüşü değil: yük dengeleyicinin arkasında iki
yenileme iki ayrı sunucudan iki ayrı yanıt alabilir. Hiç yoklanmamış düğüm "henüz yoklanmadı" diye sağlıksız görünür; yoklaması
başarısız düğüm nedeniyle görünür: yanıt, son başarısız yoklamanın nedenini kapalı bir kümeden taşır (`failure`: `unreachable`,
`key_refused`, `key_missing`, `server_error`, `not_livekit`; 5301'in ve `yanki doctor`'un adları) ve ekran her birini bir
cümleyle söyler. Sağlıklı düğümde (tek başarısız yoklama onu sağlıksız yapmaz) ve hiç yoklanmamış düğümde neden yoktur. Sayılar
kayıtlardandır (LiveKit'e sorulmaz). *Süren aramalar*: çalan ve süren aramalar ile toplantılar yeniden eskiye, sayfa sayfa:
tür, durum, başlangıç, kişiler (adları, durumları, rolleri), konuşma ve medya düğümü; başlık ve bağlantı sırrı gösterilmez.
Yanıt veren düğümün yapılandırmasında olmayan bir medya düğümündeki arama "bu sunucunun yapılandırmasında yok" diye
işaretlidir: mutabakat böyle bir aramaya dokunmaz (aşağıda "Medya düğümünü hizmetten çıkarmak"), onu bulmanın yeri bu
listedir. Hiç yerleşmemiş arama "henüz yerleşmedi" der. "Çıkarıldı" satırı çıkaranı adıyla gösterir (`removedBy`,
`call_participants.removed_by`; yalnız yöneticinin yanıtında, kişilerin kendi arama yanıtlarında yoktur). *Push bildirimleri*: push'un bu sunucunun ayarında açık olup olmadığı, iç sunucuların
doğrudan mı aktarıcı üzerinden mi gönderdiği, kayıtlı cihaz ve saklanan web push aboneliği sayısı; push kapalıysa yalnız bunu
söyler. Push'un gerçekten çalışıp çalışmadığını (iletişim adresi, anahtar, aktarıcı) ekran bilmez: `yanki doctor` söyler.

**Webhook.** `POST /internal/livekit/webhook/<düğüm adı>` (bölüm 4'teki `webhook.urls`). Yanıtlar: alınan olay, yinelenen olay
(aynı olay kimliği on dakika içinde, aynı `api` düğümünde) ya da Yankı'nın işlemediği olay (iz yayımlandı vb.) `200`; imza,
düzenleyen (`iss` bu düğümün anahtar adı olmalı), süre ya da gövdenin SHA-256 özeti tutmazsa `401`; yazılı olmayan düğüm adı
`404`; 64 KB'tan büyük gövde `413`; düğümün anahtarı bu makinede okunamıyorsa ya da olay kuyruğu doluysa `503` (LiveKit yeniden
dener). Olay doğrulanınca hemen yanıtlanır ve arama koduna sırayla (oda başına LiveKit'in sırasıyla) verilir; işlenemeyen olay
düşer ve mutabakat (30 sn) onarır. LiveKit `participant_joined`'ı ancak katılımcının medyası kurulunca gönderir; medyası hiç
kurulamayan bağlantının olayı `participant_connection_aborted`'dır ve Yankı onu işlemez. Kaynak adresi koşul değildir. Gövde
(odanın TURN parolasını taşır) ve `Authorization` başlığı hiçbir satıra yazılmaz.

**`yanki doctor` (`media-nodes`).** `api` düğümünde, her medya düğümü için: anahtar girilmiş ve bu makinede okunabiliyor;
düğüm oda hizmetini o anahtarla yanıtlıyor; LiveKit sürümü (sabitlenen 1.14.0 değilse uyarı); webhook bu kümeye geliyor.
Sürüm ve webhook için denetim düğümde `yanki-doctor-…` adlı bir sınama odası açar, odaya gizli bir katılımcı olarak bağlanıp
katılım yanıtındaki sürümü okur, LiveKit'in o odanın `room_started` olayını webhook adresine göndermesini ve onu doğrulayan
`api` düğümünün odaya bıraktığı işareti bekler (en çok 5 sn), sonra odayı siler. İşaret gelmezse uyarıdır: `webhook.urls`
bu kümenin adresini ve düğümün adını göstermiyor, `webhook.api_key` girilen anahtar değil ya da çalışan bir `api` düğümü yok.
Çıktıda düğüm adı, adresi, sürüm ve sonuçlar vardır; anahtarın adı, sır ve belirteç yoktur.

**Günlük olayları** (`Yanki.Media.*`; düğüm adları, yöntem adları, arama kimlikleri, kapalı kümeden nedenler; belirteç,
anahtar, sır, webhook gövdesi, kullanıcı ile oda birlikte hiçbir zaman):

| Olay | Düzey | Ne zaman |
|---|---|---|
| 5300 | Information | Medya düğümü sağlıklı oldu |
| 5301 | Warning | Medya düğümü sağlıksız oldu (`unreachable`, `key_refused`, `key_missing`, `server_error`, `not_livekit`: adres yanıt veriyor ama LiveKit'in oda servisi değil, ör. yanlış port ya da yol) |
| 5302 | Warning | Bir oda hizmeti çağrısı başarısız (dakikada en çok bir satır, düğüm başına) |
| 5303 | Warning | Bir webhook isteği reddedildi (neden: `unknown_node`, `token_missing`, `token_invalid`, `token_expired`, `digest`, `key_unavailable`; dakikada en çok bir satır, düğüm ve neden başına) |
| 5304 | Warning | Webhook olay kuyruğu dolu, 503 verildi |
| 5305 | Warning | Bir webhook olayı işlenemedi (mutabakat onarır) |
| 5306 | Warning | Hiçbir sağlıklı medya düğümü aramayı alamadı (aramalar 503) |
| 5307 | Information | Bir aramanın odası başka düğüme taşındı |
| 5308 | Debug | Taşımadan kalan oda silinemedi (mutabakat siler) |

**Ölçüler** (`Yanki.Media` ölçeri): `yanki.media.nodes.healthy`, `yanki.media.room_service.calls` (`method`, `result`),
`yanki.media.webhook.events` (`event`), `yanki.media.webhook.refused` (`reason`), `yanki.media.webhook.duplicates`,
`yanki.media.placements` (`result`: `placed`, `moved`, `none`; `moved` hem mutabakatın hem bir isteğin taşımasını sayar).
Hiçbir etiket düğüm adı, oda ya da kimlik taşımaz.

**Aramaların günlük olayları** (durum makinesi `Yanki.Data.Calls`, ipuçları ve bağlantı açılışındaki duyuru
`Yanki.Realtime`; arama kimlikleri, kapalı kümeden etkiler ve olaylar; kişi, belirteç ve anahtar hiçbir zaman):

| Olay | Düzey | Ne zaman |
|---|---|---|
| 5000 | Warning | Kayıttan sonra medya tarafının etkisi (`remove`, `disconnect`, `publish`, `role`, `mute`, `delete`) başarısız oldu; kayıt geçerlidir, mutabakat onarır. `role` (P50) onarılmaz: rol değişmiştir, kişi rolünü sayfasının sonraki okumasında görür (en geç medyası yeniden bağlanınca ya da sayfa yeniden açılınca). Bir medya düğümü yeniden başlayınca o düğümdeki her toplantı katılımcısının sayfası, medyası yeniden bağlanınca kişinin arama listesini bir kez okur (`GET /api/v1/calls`, katılımcı listesi yok; P53) |
| 5001 | Warning | Bir aramada art arda çok sayıda korumalı yazma başka yazanlara yenildi; istek "şimdi değil" (503) yanıtlandı |
| 5002 | Warning | Arama bittikten sonra kartın tetiklenmesi başarısız oldu; kartın kurtarması aramayı yeniden bulur |
| 5003 | Information | Başka bir yerleşimin ya da eski bir oturumun medya olayı yok sayıldı |
| 5010 | Warning | Bir arama ipucu yayımlanamadı; istemcilerin okuması ve yeniden duyuru yerine koyar |
| 5011 | Debug | Küme bağlantısı kurulunca ipuçlarının onarımı: okunan canlı arama, kuyruğa konan ipucu sayısı, süre |
| 5012 | Warning | Küme bağlantısından sonraki ipucu onarımı başarısız oldu; istemcilerin okuması ve yeniden duyuru yerine koyar |
| 5013 | Warning | Bağlantı açılışında duyurulacak web push anahtarı okunamadı; sonraki okumaya kadar son iyi anahtar duyurulur |
| 5014 | Warning | Düğümün çalma duyurusu (P70) geçişi 1,5 sn'lik payını aştı; okuduğu çalan arama sayısı yazılır, sonraki geçiş ulaşamadığı aramalardan başlar |
| 5015 | Warning | Düğümün çalma duyurusu geçişi 5 sn'de kesildi (asılan bir okuma); sonraki geçiş her zamanki gibi koşar |
| 5016 | Warning | Düğümün çalma duyurusu geçişi başarısız oldu; sonraki geçiş her zamanki gibi koşar, istemcinin okuması kaybolan çalmayı yerine koyar |
| 5017 | Debug | Düğümün çalma duyurusu: okunan çalan arama, yerel bağlantılara giden ipucu ve durdurma sayısı, süre |
| 5020 | Information | Bir istek ("aramam nerede", kabul ya da katılma) aramanın odasını başka düğüme taşıdı (5307'nin istekteki karşılığı; yalnız taşımayı yazan istek yazar) |

**Arama işleri ve mutabakat** (`m5-calls-jobs`; `Yanki.Server.CallJobs`). İstek gelmeden aramaya olanlar `api` düğümlerinde iş
kuyruğunda (`jobs`) iki zincir olarak koşar; her `api` düğümü katılır, bir geçişi tek düğüm koşar, ayar yoktur:

- *Çalma* (`call-ring`, üç saniyede bir): bitişi geçmiş çalan satırlar `MISSED` olur (kimsenin yanıtlamadığı arama `MISSED`
  biter, yanıtlanmış grup araması sürer). Geçişin ortasında ölen düğümün geçişini başka bir `api` düğümü en geç dokuz saniyede
  alır. Bitişi gelmemiş çalan aramanın yeniden duyurusu bu zincirde değildir (P70): her `api` düğümü üç saniyede bir çalan
  satırları SQL'den okur ve yalnız kendi bağlantılarına duyurur (ilk ipucu kaybolan cihaz da çalar, küme bağlantısı kopuk
  kalsa da); duyurduğu satır artık çalmıyorsa o kişinin güncel ipucunu bir kez gönderir (öteki cihazdaki kabul, iptal,
  süre dolumu çalmayı durdurur). Bir küme bağlantısı düşünce düğüm bu geçişi beklemeden bir kez daha koşar (bağlantıdan az önce
  gelen çalma çalarken hatırlansın). Bağlantısı olmayan ve boşaltılan düğüm okumaz. Olaylar 5014–5017.
- *Mutabakat* (`call-reconcile`, otuz saniyede bir): sağlıklı her medya düğümünün odaları ve katılımcıları kayıtlarla
  karşılaştırılır; kaybolan webhook'un yapacağı uygulanır (katılım, ayrılış), oturumu biten koltuk boşaltılır, çıkarılmış ama
  odaya dönmüş kişi ve aramanın konuşmasının artık üyesi olmayan kişinin koltuksuz bağlantısı iptal anı yazılarak yeniden
  çıkarılır (konuşmadan çıkıştaki iptal medya düğümüne ulaşmadıysa böyle yeniden yazılır), koltuğu olmayan başka bir bağlantı
  (aramadan ayrılmış üye) yalnız düşürülür ve kişi hemen geri dönebilir, kaybolan oda yeniden kurulur (arama bitmez), biten aramanın odası
  ve başka düğüme taşınmış aramanın iki geçişte görülen hayalet odası silinir. **Adı Yankı'nın bir araması olmayan oda
  sayılır, günlüğe yazılır ve olduğu gibi bırakılır**; `doctor`'ın sınama odaları sayılmaz. Yanıt vermeyen düğümün aramaları
  bu yüzden bitmez (taşıma ve sağlık yoklamasının işidir). Aynı geçiş, düğümüyle kaybolmuş arama kartlarını da yazar.
  Kaybolan odayı istemcinin "aramam nerede" isteği de fark eder: arama başına üç saniyede bir medya düğümüne tek bir oda sorgusu,
  oda yoksa aynı korumalı yoldan yeniden kurulur (hangisi önce gelirse; 5115).
  **Medyanın gitmesi ayrılış değildir** (P48): LiveKit bir koltuğun medya oturumunun ayrıldığını bildirince (sekme kapandı ya da
  yenilendi, kitaplık tam yeniden bağlanıyor, ağ uzunca koptu) ya da mutabakat koltuğu odada bulamayınca koltuk sürer ve
  "medyası şu andan beri yok" diye işaretlenir; aynı koltuğun yeni medya oturumu işareti kaldırır. **45 saniye** sonra hâlâ
  işaretli olan koltuğu mutabakat "ayrıldı" bulur (işaretten 45 ile 45 + 30 saniye arasında, geçişin kendi süresiyle; 5119):
  bire bir arama ve oturanı kalmayan grup araması biter. Yargı SQL'den verilir, aramanın medya düğümü sağlıksız, yanıtsız ya da
  yapılandırmadan çıkmış olsa da; zincir canlı arama oldukça koşar ve düğümü ölürse başka `api` düğümüne geçer. Yeri değişen
  (odası yeniden kurulan ya da başka düğüme taşınan) bir aramanın kişileri yeni yere birer birer, her biri kendi bağlantısı
  kopunca döner; bu yüzden yer değişince bütün koltuklar o anda işaretlenir ve her biri değişiklikten itibaren aynı 45 saniyeyi
  alır (P46 bu kuralın özel hâlidir). Kişinin kendi ayrılışı (kapatma), çıkarma ve oturumun bitişi koltuğu her zaman hemen
  boşaltır. Yer bu sürede yeniden değişirse süre baştan başlar; aynı yerin yeniden yazılması (aynı odayı bulan ikinci istek)
  süreyi uzatmaz. Sekmesini kapatan kişinin bire bir aramadaki karşısı o süre boyunca "bağlantısı koptu, bekleniyor" görür ve
  isterse kapatır (P52 b). Yankı kurduğu her odaya kendi sürelerini verir: kimse
  katılmadıysa kuruluşundan, son kişi ayrıldıysa ayrılışından **120 saniye** sonra kapanır (`deploy/livekit/livekit.yaml`'daki
  `empty_timeout` 60 ve `departure_timeout` 15 saniye yalnız başka yoldan açılan odalar içindir). 120 saniye, 45 saniyenin ve
  bir mutabakat geçişinin (30 saniye) toplamından uzundur: dönmeyen koltuğu oda kapanmadan Yankı'nın kendisi "ayrıldı" bulur,
  arama olağan kuralla biter (dönenlerin hepsi kapattıysa ya da kimse dönmediyse "tamamlandı") ve odayı Yankı siler. Düğümün
  kendi süreleri bu odalarda geçerli olsaydı oda yargıdan önce kapanır, arama `room_finished` kuralıyla "başarısız" biterdi
  (oturanların hepsinin medyası gitmişse artık "tamamlandı" biter: bekleniyorlardı, kaybolmadılar);
  gerçek medya sunucusuyla ölçüldü (`docs/m5-measurements.md`). Biten aramanın odasını Yankı hemen sildiği için 120 saniye
  ancak Yankı'nın silemediği bir odada (silme isteği düğüme ulaşmadı) görünür.

Her zincir `jobs`'ta **tek bir satırdır** (türü `call-ring` ya da `call-reconcile`): geçiş bitince satır tamamlanmaz, bir
sonraki geçişe ertelenir. Yöneticinin iş listesinde (yeniden eskiye, kimliğe göre) aramaları kullanan kurulumda bu iki satır
görünür: durumu bekleyen ya da koşan, `attempts` satırın o güne dek koştuğu geçiş sayısı, `run_at` sonraki geçiş, oluşturulma
zamanı zincirin başladığı an; tamamlanmış geçiş satırı birikmez. Panel bu satırları (ve push kuralının bekleyen
ya da koşan satırını, `push-rule`) "sürekli" diye işaretler ve zincirlerin sayısını geçiş olarak okur; bu türlerin "başarısız"
(dead) satırı ise her işinki gibi bir arızadır. Push kuralı da tek satırdır (P47 a): yarım dakikada bir satırını imleciyle
yeniden yazıp yeniden alır, tamamlanmış `push-rule` satırı birikmez; sayısı satırın kaç kez alındığıdır. Bu sürümden önceki
push kuralı her yarım dakikada tamamlanmış bir satır bırakıyordu; yükseltmeden önce kalmış bu satırlar
`CompletedJobRetentionDays` dolunca öteki tamamlanmış işlerle birlikte silinir. **Medya düğümü yapılandırılmamış `api` düğümünde zincirler
dinlenir**: geçiş koşmaz, satır tutulmaz (dizin eşitleme gibi öteki işler listede yalnız kalır); düğüm dakikada bir çalan ya da
canlı arama arar. Yapılandırma değişmeden önceden kalmış çalan ya da canlı bir arama varsa zincirler o arama bitene kadar koşar
(5118): çalan arama süresi dolunca cevapsız biter; hiç yerleşmemiş, çalma süresi olmayan arama bir dakikada başarısız biter; artık yapılandırılmamış bir
düğümdeki canlı aramayı mutabakat listeleyemez, o arama katılımcıların ayrılması ya da oturumlarının bitmesiyle biter. Sonra
zincirler yine dinlenir ve satırları, vadeleri bir dakikayı geçince bir sonraki bakışta silinir (5117; son aramanın bitişinden en
geç üç dakika sonra). Dinlenen düğüm, zinciri hâlâ koşturan bir düğümün satırına dokunmaz (o satırın vadesi hiç bir dakika
gecikmez); medya düğümü eklenirken yeniden başlatılmış ve henüz başlatılmamış düğümler bu yüzden sıralı yeniden başlatma boyunca bir
arada çalışabilir. `Yanki:Media:Nodes` her `Yanki:Media` ayarı gibi düğüm başlarken okunur:
**medya düğümü eklemek ya da çıkarmak düğümün yeniden başlatılmasını ister**; aramalar, `Welcome`'daki duyuru ve bu zincirler
yeni ayarı ancak o zaman görür. Kümedeki bütün `api` düğümlerinin `Yanki:Media:Nodes`'u (yeniden başlatma bitince) aynı olmalıdır.

**Medya düğümünü hizmetten çıkarmak.** Bugün aramaları hiç bölmeden yapılamaz; sakin bir saatte yapılan bir iştir. Neden:
yeniden başlatılan `api` düğümü çıkarılan medya düğümünü artık tanımaz. Sinyal bağlantısı o `api` düğümüne düşen bir istemci
medya düğümüne ulaşamaz (vekil yazılı olmayan düğüme 404 verir), iki saniye sonra "aramam nerede" der ve arama tanınan, sağlıklı
bir düğüme taşınır. Aramanın öteki kişilerine bu söylenmez; sinyalleri henüz yeniden başlatılmamış bir `api` düğümünden geçenler
önce eski odada kalır ve konuşmayı sürdürdüklerini sanır. Eski oda da kalmaz: mutabakat zinciri her `api` düğümünün
alabileceği tek bir satırdır ve henüz yeniden başlatılmamış (eski medya düğümünü hâlâ tanıyan) `api` düğümleri art arda iki
geçiş koşturduğunda, eski oda başka düğümde yaşayan bir aramanın hayalet odası sayılıp silinir (çoğunlukla taşımadan 30–60
saniye sonra; geçişleri yeniden başlatılmış düğümler alırsa daha geç). Odası silinen kişilerin bağlantısı kopar, yerlerini sorar
ve yeni odaya gelir; kendi `api` düğümleri daha önce yeniden başlarsa yine böyle sorarlar. Taşımadan sonraki 45 saniye
içinde dönen kişinin koltuğu sürer; dönmeyen kişi sonra "ayrıldı" bulunur ve **bire bir arama biter** (grup araması yeni
odadakilerle sürer). Hayalet oda 45 saniyeden sonra silinirse eski odada kalmış kişi dönmeye vakit bulmadan ayrılmış sayılmış
olabilir; bire bir arama o zaman biter. Mutabakat ise tanımadığı medya düğümündeki canlı aramayı ne bitirir ne taşır; böyle bir
arama, kişileri ayrılınca ya da oturumları bitince biter, biri ona katılınca taşınır.

Bu yüzden önerilen sıra şudur: (1) sakin bir saat seçin; kalan medya düğümlerinin o saatteki aramaları taşıyabildiğinden emin
olun. (2) Çıkarılacak düğümün LiveKit hizmetini, düğüm hâlâ her `api` düğümünün listesindeyken durdurun. Katılımcısı olan
düğümde `Stop-Service` yaklaşık 30 saniye sürer: LiveKit bu sürede kimseyi çıkarmaz, katılımcıların kendiliğinden ayrılmasını
bekler ve hizmet sarmalayıcısı onu `stoptimeout` (30 saniye) dolunca sonlandırır (`docs/livekit-windows-spike.md`); bu bekleme
olağandır, durdurmayı kesmeyin. LiveKit yanıt vermeyi bırakınca `api` düğümleri onu birkaç saniyede sağlıksız bulur (5301,
`unreachable`) ve ona yeni arama kurmaz; oradaki aramaların istemcileri süreç sonlanınca sinyallerini birlikte kaybeder, iki
saniye sonra yerlerini sorar ve ilk soran odayı sağlıklı bir düğüme taşır, ötekiler aynı yeri alır. Herkesin sesi ve
görüntüsü birkaç saniye kesilir. Kişiler aynı anda koptuğu için genellikle birkaç saniye arayla döner; taşımadan sonraki 45 saniye
içinde dönen kişinin koltuğu sürer, bire bir arama bu yüzden bitmez. 45 saniye içinde dönemeyen kişi (uygulaması kapalı, ağı
kopuk) her zamanki gibi ayrılmış sayılır. (3) Sonra düğümü
bütün `api` düğümlerinin `Yanki:Media:Nodes`'undan çıkarın ve onları birer birer yeniden başlatın; kişileri dönen aramalar artık
başka düğümlerde olduğundan sıra önemli değildir. Kişilerinden hiçbiri yerini sormayan bir arama (uygulamaları kapalı, oturumları
sürüyor) ise çıkarılan düğümde canlı kalır ve canlı görünür: mutabakat düğümü sağlıksızken atlar, ayardan çıkınca ona hiç
dokunmaz. Böyle bir arama koltuklarının oturumları bitince biter; Yankı onu bugün kendiliğinden temizlemez. (4) LiveKit'i ancak bundan sonra kaldırın. Sıra ters çevrilirse (önce ayar, sonra yeniden
başlatma, hizmet hâlâ çalışırken) yukarıdaki bölünme olur.

Günlükte görülenler: hizmet durunca her `api` düğümünde 5301 (`unreachable`) ve vekilin 5402'si (`connect`); sağlıklı hiçbir
düğüm aramayı alamazsa 5306. İstemcinin "aramam nerede" isteğiyle yapılan taşıma 5020 ile (taşımayı yazan istek başına bir
satır) ve `yanki.media.placements`'ta `moved` olarak görünür; mutabakatın kurduğu oda 5106 ile görünür. Düğüm ayardan çıktıktan sonra ona gelen sinyal istekleri yalnız Debug düzeyinde (5400) ve
`yanki.media.proxy.refused` ölçüsünde (`unknown_node`) görünür; mutabakat tanımadığı düğümdeki aramalar için satır yazmaz. Dönmeyen
koltuklar `yanki.calls.jobs.actions`'ta 45 saniye sonra `media_gone` olarak sayılır (5119); odada bulunmayıp işaretlenen
koltuk `absent` olarak sayılır.

**Medya düğümü eklemek.** LiveKit'i bölüm 4'teki gibi kurun ve anahtarını girin, sonra düğümü bütün `api` düğümlerinin
`Yanki:Media:Nodes`'una ekleyip onları birer birer yeniden başlatın. Süren aramalara dokunulmaz: hepsi her `api` düğümünün
tanıdığı düğümlerdedir ve henüz yeniden başlatılmamış düğümlerin mutabakatı yeni düğümdeki aramalara dokunmaz. Ancak yeniden
başlatılmış `api` düğümleri yeni aramaları en az dolu düğüme, yani çoğunlukla yeni düğüme kurar; o aramanın bir kişisinin
istekleri henüz yeniden başlatılmamış bir `api` düğümüne düşerse o düğüm yeni medya düğümünü tanımadığı için aramayı tanıdığı bir
düğüme taşır ve arama yukarıdaki gibi bölünebilir. Bu yüzden ekleme de sakin bir saatte ve `api` düğümleri birbiri ardına
yeniden başlatılarak yapılır. Sıralı yeniden başlatma bitince bütün `api` düğümlerinin listesi aynı olmalıdır; Yankı bugün
listeleri karşılaştırmaz, denetim operatördedir.

| Olay | Düzey | Ne zaman |
|---|---|---|
| 5100 | Warning | Bir geçiş başarısız oldu; zincir sonraki geçişle sürer |
| 5101 | Warning | Bir geçiş süresini aştı ve durduruldu; zincir sürer |
| 5102 | Information | Ölen düğümün yarım bıraktığı geçiş başka düğüme bırakıldı |
| 5103 | Debug | Çalma geçişi: kaç arama bitişe uğradı |
| 5104 | Information | Medya düğümünde Yankı'ya ait olmayan oda(lar) bırakıldı (geçiş ve düğüm başına bir satır) |
| 5105 | Information | Medya düğümü mutabakatın listesine yanıt vermedi; aramalarına dokunulmadı |
| 5106 | Information | Bir aramanın kaybolan odası yeniden kuruldu |
| 5107 | Information | Bir oda silindi (`ended`: arama bitmiş; `ghost`: arama başka düğümde) |
| 5108 | Warning | Arama kartı şimdi yazılamadı; sonraki mutabakat geçişi yeniden dener |
| 5109 | Debug | Mutabakat geçişi: canlı arama, listelenen düğüm, uygulanan fark, yazılan kart sayısı |
| 5110 | Warning | Bir fark uygulanamadı; sonraki geçiş yeniden dener |
| 5111 | Warning | Çalma geçişi bir aramayı işleyemedi; geçiş öteki aramalarla sürer, sonraki geçiş yeniden dener |
| 5112 | Warning | Mutabakat, oturumu biten bir koltuğu şimdi boşaltamadı; sonraki geçiş yeniden dener |
| 5113 | Warning | Webinar'da izleyici koltuğundaki bir bağlantı yayın yapabiliyordu; yayın hakkı kapatıldı (eski bir belirteçle girilmiş olabilir; olmaması gerekir) |
| 5114 | Information | Hiç yerleşmemiş, çalma süresi olmayan arama bir dakikadan sonra "başarısız" bitirildi (kimseye duyurulmamıştı) |
| 5115 | Information | "Aramam nerede" isteği aramanın odasını düğümünde bulamadı; oda yeniden kuruldu (nereye kurulduğu yazılır) |
| 5116 | Warning | Mutabakat hiç yerleşmemiş bir aramayı şimdi bitiremedi; sonraki geçiş yeniden dener |
| 5117 | Information | Arama işleri bu düğümde dinleniyor: medya düğümü yapılandırılmamış, çalan ya da canlı arama yok (dakikada bir yeniden bakılır) |
| 5118 | Information | Medya düğümü yapılandırılmamış düğümde çalan ya da canlı bir arama var; arama işleri o arama bitene kadar koşuyor |
| 5119 | Information | Medyası 45 saniye boyunca dönmeyen bir koltuk "ayrıldı" bulundu (P48; bire bir arama ve oturanı kalmayan grup araması biter) |
| 5120 | Warning | Mutabakat, medyası dönmeyen bir koltuğu şimdi boşaltamadı; sonraki geçiş yeniden dener |
| 5121 | Warning | Mutabakat medya düğümlerini karşılaştırmayı geçişin payı (20 saniye) dolunca kesti (yavaş yanıt veren düğüm ya da çok oda); medyası dönmeyen koltuklar yine yargılanır, karşılaştırılmayan düğümler sonraki geçişindir |

**Ölçüler** (`Yanki.CallJobs` ölçeri): `yanki.calls.jobs.passes` (`job`: `ring`, `reconcile`, `announce`; `result`: `ok`,
`failed`, `overrun`), `yanki.calls.jobs.actions` (`action`: `ring_expired`, `reannounced`, `ring_stop_told`, `ring_failed`, `joined`,
`absent`, `session_ended`, `room_recreated`, `room_deleted`, `foreign_room`, `viewer_publish_off`, `unplaced_ended`, `media_gone`,
`nodes_share_used`), `yanki.calls.cards` (`result`: `written`, `repeated`, `none`, `failed`). P70'ten beri `job=announce`,
`reannounced` ve `ring_stop_told` her `api` düğümünün kendi çalma duyurusundandır ve **düğüm başına** sayar: `reannounced` o
düğümün kendi bağlantılarına gönderdiği kişiye ait çalma ipucu (çalan satır ve geçiş başına bir), `ring_stop_told` gönderdiği
durdurma; `announce` yalnız okuyan geçişleri sayar (bağlantısız ve boşaltılan düğümün geçişi okumaz, sayılmaz).

**Toplantılar ve konuşmadan çıkanlar** (`m5-meetings`; `Yanki.Server.Endpoints.Meetings`). Bir konuşmadan çıkan ya da çıkarılan
kişi o konuşmanın süren aramasından çıkar (P19): koltuğu varsa ayrılmış sayılır, çalıyorsa çalması reddedilmiş gibi biter
(çalan kimse kalmadıysa arama son retteki gibi "reddedildi" biter).
Bunu önce değişikliği yazan düğüm hemen yapar; o düğüm arada durduysa ya da kuyruğu dolduysa mutabakat geçişi (`call-reconcile`)
üyesi olmadığı konuşmanın aramasında hâlâ çalan ya da oturan herkesi bulur ve çıkarır (geçiş başına en çok 500 satır ve
geçişin süresinden kendi payı; kalanı sonraki geçişler alır). Bu yüzden aramaların bir kısmı, kimse kapatmadan, katılımcıları
konuşmadan çıktığı için biter. Ayar yoktur.

| Olay | Düzey | Ne zaman |
|---|---|---|
| 5200 | Warning | Toplantı sahibinin susturması medya düğümüne ulaşmadı; istek `503 media_unavailable` aldı |
| 5201 | Warning | Konuşmadan çıkanların kuyruğu dolu; bu düğüm onları aramadan çıkarmadı (mutabakat çıkarır) |
| 5202 | Information | Konuşmadan çıkan kişiler aramadan çıkarıldı (arama ve sayı) |
| 5203 | Warning | Konuşmadan çıkanları aramadan çıkarmak denemelerden sonra başarısız oldu (mutabakat çıkarır) |
| 5204 | Information | Mutabakat, konuşmasının üyesi olmayan kişileri aramadan çıkardı (sayı) |
| 5205 | Warning | Mutabakat bir aramadan eski bir üyeyi şimdi çıkaramadı; sonraki geçiş yeniden dener |
| 5206 | Warning | Mutabakat, aramalarda kalan eski üyeleri okuyamadı; geçiş sürer, sonraki geçiş yeniden okur |

## 21. Push aktarıcısı (M5)

Tarayıcı push'u her zaman tarayıcı üreticisinin internetteki hizmetinden geçer (Edge'de Microsoft'unki, Chrome'da
Google'ınki). İç düğümler internete çıkmaz; dışarı yalnız DMZ'deki **aktarıcı** çıkar (`push-relay` rolü,
`docs/m5-plan.md` K4 ve T15 c, sözleşmesi `api/proto/yanki/cluster/v1/relay.proto`). Push kurulumda kapalıdır
(`Yanki:Push:Enabled` `false`); kapalıyken hiçbir düğüm dışarı istek atmaz ve aktarıcı gerekmez.

**Resim.** İçeride bildirim kuralını koşan `api` düğümü push isteğini kendisi hazırlar: web push'ta gövdeyi şifreler ve
VAPID imzasını atar (anahtar içeride, anahtar halkasındadır). Sonra **kendisi** DMZ'deki aktarıcıya bağlanır (karşılıklı
TLS, `Yanki:Push:Relay:Url`), isteği tek bir çağrıyla verir ve push hizmetinin yanıt kodunu geri alır. Aktarıcı içeriye
hiçbir zaman bağlanmaz; SQL'e, dizine, anahtar halkasına ve öteki düğümlerin dinleyicilerine erişimi yoktur, kullanıcı
verisi ve anahtar tutmaz, çağrılar arasında hiçbir şey saklamaz (yeniden başlarken kuyruk yoktur: yeniden deneme içerideki
kuralın işidir). Ele geçirilmiş bir aktarıcıyla elde edilebilecek tek şey, izinli push hizmetlerine istek göndermektir.

**İki tür aktarıcı düğümü.** Tek rolü `push-relay` olan süreç (`yanki config validate`'in "push relay (effective)"
satırı ve açılıştaki 5660 bunu `relay only` diye söyler) yalnız aktarıcıyı ve sunucunun kendi parçalarını kurar:
`Yanki:Database` okunmaz ve istenmez, `cluster_nodes` satırı yazılmaz, anahtar halkası, kimlik, sohbet, arama ve dosya
modülleri yoktur; `/readyz` yalnız boşaltmaya bakar; istemci adresinde yalnız `/healthz`, `/readyz` ve `/api/v1/ping`
vardır. `push-relay` başka rollerle birlikteyse (`all`) düğüm olağan bir düğümdür ve aktarıcı çağrısını da sunar, ama
yalnız `Yanki:Push:Relay:AllowedClientThumbprints` ya da `AllowedClientSubjects` bir iç düğüm adlandırıyorsa: aktarıcıyı
hiç yapılandırmamış tek sunuculu kurulum ek bir port açmaz.

**Aktarıcı portu** (`Yanki:Push:Relay:Port`, varsayılan 9445; `ListenAddress` ile tek adrese, iç düğümlere bakan ağ
kartına bağlanır) yalnız HTTP/2 üzerinden TLS'tir, istemci sertifikası ister ve yalnız aktarıcının çağrısını sunar: küme
yayını, arama hizmeti, sağlık uçları ve başka hiçbir şey orada yoktur (port kapısı; mesh portu da aktarıcı çağrısını
sunmaz).

### 21.1 Kimlikler ve sertifikalar

- **Aktarıcının sertifikası** (`Yanki:Push:Relay:Certificate`, `Store` ya da `Pfx`; geliştirme sertifikası reddedilir):
  TLS sunucu kimlik doğrulaması (EKU 1.3.6.1.5.5.7.3.1) yeter; aktarıcı kimseyi aramadığı için istemci kullanımı
  gerekmez. Şirketin sertifika yetkilisinden ya da kendinden imzalı olabilir: iç düğümler onu parmak iziyle sabitler
  (`Yanki:Push:Relay:AllowedThumbprints`; özneyle tanımak, `AllowedSubjects`, iç düğümde hatasız doğrulanan zincir ister).
  **Bu sertifika yalnız aktarıcınındır ve yalnız sunucu kullanımı (EKU'da yalnız 1.3.6.1.5.5.7.3.1) taşımalıdır.** Asıl
  koruma budur: mesh'in her dinleyicisi (`api` düğümlerinin yayını, `search` düğümlerinin arama hizmeti) arayandan istemci
  kullanımı ister ve yalnız sunucu kullanımlı sertifikayı hangi listede olursa olsun `WrongUsage` ile reddeder;
  `yanki doctor`'ın `push-relay` satırı istemci kullanımı da taşıyan aktarıcı sertifikasını uyarır. Ayrıca aktarıcıyı
  kendi yapılandırmasında adlandıran düğüm (`Yanki:Push:Relay:AllowedThumbprints` / `AllowedSubjects`, pratikte push
  gönderen `api` düğümleri) bu kimliği mesh'in izin listesinde kabul etmez (açılış reddeder) ve mesh politikası onu
  listeye bakmadan reddeder (`RelayIdentity`). Aktarıcıyı adlandırmayan düğümde (ör. yalnız `search` rolündeki düğüm) bu
  ikinci çit yoktur: aktarıcının kimliğini mesh'in hiçbir izin listesine koymayın (ortak bir özne listesine de), ya da
  o düğümlerin `Yanki:Push:Relay:AllowedThumbprints` listesine de yazın.
- **İç düğümün kimliği** `Yanki:Cluster:Certificate`'tir (mesh kapalı tek sunuculu kurulumda da): TLS istemci kimlik
  doğrulaması (1.3.6.1.5.5.7.3.2) taşımalıdır; Computer şablonu taşır. Push açık ve `DirectSend` kapalıyken `api` düğümü
  bu sertifikayı açılışta yükler; yüklenemiyorsa açılmaz. Aktarıcı iç düğümleri
  `Yanki:Push:Relay:AllowedClientThumbprints` ile tanır. **DMZ'de parmak izi kullanılır; kurulum betiği yalnız onu
  kabul eder**: Windows zinciri çağıran süreçte kurar, iptal listesi ve AIA indirmeleri (çoğu zaman `http://`, 80)
  `yanki.exe`'den çıkar ve betiğin güvenlik duvarı `yanki.exe`'yi 443 dışına çıkarmaz (§21.2). Özneyle tanıma hatasız
  zincir ve bilinen iptal durumu ister; iptal listesine ulaşamayan aktarıcı her iç düğümü `UntrustedChain` ile reddeder.
  Yalnız parmak izleri yazılıysa aktarıcı iptal listesi hiç aramaz; sabitlenen bir sertifika listeden çıkarılarak geri
  alınır. `AllowedClientSubjects` yalnız elle yazılır ve ancak iç yetkilinin iptal listesi adreslerine giden yol da elle
  açılmışsa (`yanki.exe` için 80'e izin, DMZ güvenlik duvarında o adresler) işe yarar.
- **Hizmet hesabı.** Aktarıcı makinesi çoğu zaman etki alanı üyesi değildir, gMSA kullanılamaz. `Install-Yanki.ps1
  -Roles push-relay` hizmeti `NT AUTHORITY\LocalService` ile kurar (parolasız, yerel ve en az yetkili yerleşik hesap;
  ağda anonim görünür, aktarıcının Windows kimliğiyle kimliğini doğrulayacağı bir yer yoktur), veri klasörüne yazma ve
  aktarıcı sertifikasının özel anahtarına okuma izni verir. Başka bir hesap `-ServiceAccount` ile verilir.
- **Yenileme.** Aktarıcı sertifikası değişince yeni parmak izi önce her iç düğümün `AllowedThumbprints` listesine
  **eklenir** (iki parmak izi bir süre birlikte durabilir), sonra aktarıcıda sertifika değiştirilir, yeni
  anahtarında hizmet hesabına okuma izni verilir (`Install-Yanki.ps1 -AclOnly -Roles push-relay …`, komutun tamamı §3, 2. adım (a);
  izin yoksa hizmet başlamaz) ve hizmet yeniden başlatılır, en sonda eski parmak izi listelerden çıkarılır. İç düğümün sertifikası için aynı sıra aktarıcının
  `AllowedClientThumbprints` listesiyle izlenir. `yanki doctor`'ın `push-relay` satırı 30 günden az kalan süreyi uyarır.

### 21.2 Kurulum

Aktarıcı makinesinde (yönetici olarak; SQL ön koşulu yoktur):

```powershell
.\Install-Yanki.ps1 -Roles push-relay -RelayCertificateThumbprint <aktarıcı sertifikası> `
    -RelayClientThumbprints <api-01'in küme sertifikası>, <api-02'ninki> `
    -RelayRemoteAddress 10.20.0.21, 10.20.0.22 -RelayListenAddress 10.30.0.5
```

Betik `appsettings.relay.template.json`'u yazar (veritabanı bölümü yok), `yanki migrate` çalıştırmaz, sağlık adresini
yalnız `http://127.0.0.1:9446`'da açar, hizmeti kurar, güvenlik duvarını aşağıdaki gibi ayarlar, `/readyz`'i bekler ve
`yanki doctor`'ı çalıştırır. `-PushAllowedHosts` verilmezse izinli liste `notify.windows.com` ve `fcm.googleapis.com`'dur.
İç düğümler yalnız parmak iziyle (`-RelayClientThumbprints`) verilir (§21.1).

**`yanki doctor` internete çıkar.** Aktarıcıdaki `push-relay` satırı her izinli push hizmetinin adını çözer ve onunla
TCP 443'te TLS el sıkışması yapar (hiçbir şey göndermez; §21.4). Dışarı çıkış henüz izinli değilse (bir laboratuvarda,
DMZ'nin kuralı açılmadan önce) betiği `-SkipDoctor` ile çalıştırın ve satırı çıkış açıldıktan sonra elle çalıştırın.

**Kök sertifikalar önceden kurulu olmalıdır.** Windows eksik bir kök sertifikayı ilk kullanımda Windows Update'ten
indirir; bu indirme de `yanki.exe`'den çıkar ve 80'deki engele takılır. Push hizmetlerinin zincirlerinin kökleri
aktarıcının `LocalMachine\Root` deposunda yoksa el sıkışma güvenilmeyen zincirle düşer ve her push `Unreachable` olur.
Denetim: internete çıkabilen bir makinede her push hizmetinin sertifika zincirindeki kökün parmak izi alınır ve
aktarıcıda `Test-Path Cert:\LocalMachine\Root\<parmak izi>` ile aranır; eksik kök (yalnız açık sertifikası) o depoya
eklenir. Çıkış açıldıktan sonra `push-relay` satırı aynı şeyi gösterir (güvenilmeyen zincir Error'dur).

Güvenlik duvarı (`Set-YankiFirewall.ps1 -PushRelay`; `Yanki` grubunda, `-Remove` hepsini kaldırır):

| Yön | Kural | Ne |
|---|---|---|
| Gelen | `Yanki - Push relay (inner nodes)` | TCP 9445, yalnız `-RelayRemoteAddress` (iç düğümler). 8443 açılmaz |
| Giden | `Yanki - Push relay out (TCP 443)` | `yanki.exe`, TCP 443, her hedef |
| Giden | `Yanki - Push relay out (other TCP blocked)` | `yanki.exe`, 443 dışındaki bütün TCP portları: engel |
| Giden | `Yanki - Push relay out (UDP blocked)` | `yanki.exe`, bütün UDP: engel (ad çözümlemesi DNS İstemcisi hizmetinindir, etkilenmez) |

Windows Güvenlik Duvarı'nda engel kuralı izin kuralından önce gelir; profilin varsayılan giden eylemi ne olursa olsun
`yanki.exe` 443 dışına çıkamaz. Windows Güvenlik Duvarı ada göre süzemez: hedefleri push hizmetlerinin adlarıyla sınırlamak
DMZ'nin kendi güvenlik duvarının ya da çıkış denetiminin işidir (aşağıdaki adresler). Profil varsayılanı `-PushRelay`'le
`Any`'dir (DMZ makinesi çoğu zaman alansızdır).

İç düğümlerde (`api`) `appsettings.json`'a elle:

```json
"Push": {
  "Enabled": true,
  "AllowedHosts": [ "notify.windows.com", "fcm.googleapis.com" ],
  "Subject": "mailto:push-admin@corp.example",
  "Relay": { "Url": "https://relay.corp.example:9445", "AllowedThumbprints": [ "<aktarıcı sertifikası>" ] }
}
```

`Yanki:Cluster:Certificate`'in yazılı olması gerekir (mesh kapalı olsa da): push'u aktarıcı üzerinden gönderen `api`
düğümü onsuz açılmaz ve nedenini söyler. `Subject` için §19'a bakın; yoksa push "çalışamaz" kalır ve aktarıcı
üzerinden hiçbir push gönderilmez; bağlantıyı yalnız `yanki doctor`'ın `push-relay-link` satırı dener (karşılıklı TLS
ile bir yoklama; düğüm aktarıcıda tanımlı değilse aktarıcının günlüğünde 5661 olayı görünür). Güvenlik duvarında iç düğümden aktarıcıya
TCP 9445 açılır; ters yön gerekmez. Tek sunuculu kurulumda (`all`) aktarıcı ayrı bir makine olmalıdır: aynı makine
internete çıkabiliyorsa `Yanki:Push:DirectSend` daha yalındır.

### 21.3 Aktarıcının çıkması gereken adresler (bugün: web push)

| Hizmet | İzinli son ek | `doctor`'ın sınadığı ad | Kaynak |
|---|---|---|---|
| Microsoft'un push hizmeti (Edge'in aboneliği) | `notify.windows.com` (WNS'nin "CloudServiceDNS"i `*.notify.windows.com`), TCP 443 | `cloud.notify.windows.com` | Microsoft Learn, "Adding WNS Traffic to the Firewall Allowlist" (2025-07-29 güncellemesi); sınanan ad "Windows Push Notification Services (WNS) overview"un gönderim örneğindeki adrestir (2026-08-30 güncellemesi) |
| Google'ın push hizmeti (Chrome'un aboneliği) | `fcm.googleapis.com`, TCP 443 | `fcm.googleapis.com` | Firebase, "Configure your Network for FCM" |

Microsoft, WNS'nin vekil sunucu ardında çalışmayabileceğini ve doğrudan bağlantının en iyisi olduğunu yazar; aktarıcı vekil
kullanmaz. Tarayıcıların kendisi de (istemci tarafı) kendi push bağlantısına çıkabilmelidir (Edge için `*.wns.windows.com`);
o aktarıcının değil istemci ağının kuralıdır. **M6** mobil sağlayıcıların adreslerini (Apple'ın ve Google'ın, Google'ın
belirteç ucu dahil) izinli listeye ekler; aktarıcının kodu ve sözleşmesi değişmez.

**Aktarıcının kendi denetimleri** (iç düğüm denetlemiş olsa da her istekte): hedef `https` ve 443'tür (değilse
`NOT_HTTPS_443`), adı izinli bir son ekle bütün etiketlerinden eşleşir (`evilnotify.windows.com` eşleşmez; IP adresi hiç
eşleşmez; `NOT_ALLOWED`), yönlendirme izlenmez (`REDIRECT`), bekleme sınırı aşılmaz (`DEADLINE`). Ad aktarıcıda çözülür
ve **yanıttaki adreslerden biri bile** iç ya da ayrılmış bir aralıktaysa istek gönderilmez (`NOT_ALLOWED`, 5602): IPv4'te
0/8, 10/8, 100.64/10, 127/8, 169.254/16, 172.16/12, 192.0.0/24, 192.0.2/24, 192.168/16, 198.18/15, 198.51.100/24,
203.0.113/24, 224/4 ve 240/4; IPv6'da ::, ::1, fc00::/7, fe80::/10, fec0::/10, ff00::/8, 2001:db8::/32, 100::/64 ve IPv4
taşıyan biçimlerin (::ffff:0:0/96, 64:ff9b::/96, 2002::/16) içindeki IPv4. Bağlantı çözülen adreslerin kendisine açılır,
ad ikinci kez çözülmez. Yalnız kapalı başlık kümesi (`TTL`, `Urgency`, `Topic`, `Content-Encoding`, `Content-Type`,
`Authorization`) yazılır; satır sonu ya da denetim karakteri taşıyan değer, bilinmeyen ya da yinelenen başlık, 4096
baytı aşan gövde ve 1–30000 ms dışındaki bekleme isteği hiçbir şey gönderilmeden `INVALID_ARGUMENT` alır.

### 21.4 Günlük ve `doctor`

Hiçbir satır hedef adresi, yolunu ya da sorgusunu (tarayıcının aboneliği kişiyi tanımlar), bir başlık değerini (VAPID
imzası, M6'da sağlayıcının belirteci), gövdeyi ya da adın çözüldüğü adresi yazmaz; yalnız eşleşen izinli son eki, durumu
ya da ret nedenini ve süreyi.

| Olay | Düzey | Nerede | Ne zaman |
|---|---|---|---|
| 5600 | Debug | aktarıcı | Push hizmeti kabul etti (2xx): son ek, durum, süre |
| 5601 | Information | aktarıcı | Gönderilmedi ya da yanıt gelmedi: son ek (eşleşmediyse `-`), neden, süre, istisnanın türü |
| 5602 | Warning | aktarıcı | İzinli bir ad iç ya da ayrılmış bir adrese çözüldü (DMZ'nin DNS'ine bakın) |
| 5603 | Information | aktarıcı | Push hizmeti 2xx dışında yanıt verdi (404/410 abonelik yok, 429/5xx sonra): son ek, durum, süre |
| 5620 | Information | aktarıcı | Sınır dışı istek, `INVALID_ARGUMENT`: alanın adı |
| 5621 | Warning | aktarıcı | Çağrıda iç düğümün sertifikası reddedildi: karar, parmak izi |
| 5640 | Information | iç düğüm | Push aktarıcı üzerinden yanıt almadı: son ek, neden (`RelayUnreachable` dahil), gRPC durumu, süre |
| 5641 | Warning | iç düğüm | Aktarıcının sertifikası reddedildi (sabitlenen değil): karar, parmak izi |
| 5642 | Debug | iç düğüm | Push hizmeti aktarıcı üzerinden yanıt verdi |
| 5660 | Information | her ikisi | Açılışta bir kez: düğüm aktarıcı açısından nedir (`relay only` / `combined` / gönderen) |
| 5661 | Warning | aktarıcı | Aktarıcı portu TLS el sıkışmasında bir iç düğümün sertifikasını reddetti |

`yanki doctor`'ın iki satırı vardır. **`push-relay`** (aktarıcıda; **internete çıkar**, ayrıntısındaki `egressProbe`
bunu söyler, §21.2): kip, port ve adresi ve orada bir şeyin yanıt verip vermediği (yanıt yoksa Warning: hizmet çalışıyor
mu?), sertifikanın yüklenmesi, özel anahtarı (doctor'ı çalıştıranın hesabıyla), sunucu kullanımı ve süresi (istemci
kullanımı da taşıyorsa Warning, §21.1), kabul edilen iç düğümlerin sayısı ve her izinli son ek için aktarıcıda ad çözümü
(iç adres Error) ile 443'te TLS el sıkışması; el sıkışmadan sonra hiçbir şey gönderilmez. Varsayılan son eklerde sınanan
ad üreticinin belgelediği push adıdır (§21.3) ve gerçek bir push gibi, adıyla birlikte doğrulanır: çözülmüyorsa ya da el
sıkışma düşüyorsa Error'dur. Yöneticinin eklediği son ekte sınanan son ekin kendi adıdır: adresi yoksa Warning'dir (push
sunucuları onun altındaki adlardır; gerçek ilk push sınar) ve başka bir ada verilmiş sertifika kabul edilir. Güvenilmeyen
zincir (DMZ'de içeriği açan bir vekil, eksik kök sertifika) her durumda Error'dur. **`push-relay-link`**
(push'u aktarıcı üzerinden gönderen `api` düğümünde): aktarıcıya kendi sertifikasıyla bağlanır, aktarıcının sabitlenen
kimliğini denetler ve aktarıcının hiçbir şey göndermeden reddettiği boş bir çağrı yapar; `INVALID_ARGUMENT` gelirse iki
taraf birbirini kabul etmiş ve aktarıcı çağrısını sunuyor demektir. Öteki düğümlerde neden denetlenecek bir şey olmadığını
söyler.

### 21.5 Push hizmetine ulaşılamıyorsa

Aktarıcıda 5601 `Unreachable` (ad çözülmüyor, bağlantı ya da TLS kurulamıyor) ya da `Deadline` satırları görülür, iç
düğümde aynı nedenle 5640. Sohbet etkilenmez: push gönderim yolunun dışındadır, kişi açık bağlantısından ve masaüstü
bildiriminden haber almaya devam eder. Aktarıcı hiçbir şeyi biriktirmez; yeniden denemeye içerideki kural karar verir.
Bakılacaklar: aktarıcıda `yanki doctor`'ın `push-relay` satırı (hangi son ekte ad, hangisinde el sıkışma düşüyor), DMZ
güvenlik duvarının yukarıdaki adlara 443'ü açıp açmadığı, DMZ'nin DNS'i, TLS'i açan bir çıkış vekili (güvenilmeyen
zincir). İç düğümde `RelayUnreachable` ise yol aktarıcıya kadar kopuktur: `push-relay-link` satırı, 9445'in iç düğümden
açık olduğu, iki yanın parmak izleri (5641 / 5661) ve aktarıcı hizmetinin çalıştığı.

## 22. Aramalar için tarayıcı, Windows ve ağ ayarları (M5)

Bu bölüm BT'nin istemci bilgisayarlarında ve ağda aramalar için ayarlayabileceklerini anlatır: Edge'in uyuyan sekmeleri,
zil sesi ve tarayıcının kendiliğinden çalma kuralı, kamera ve mikrofon izni, ses için DSCP. Hiçbiri zorunlu değildir;
Yankı hiçbirini kendisi ayarlamaz.

**Aramaların işletimi: nerede ne anlatılır.**

| Konu | Bölüm |
|---|---|
| Medya düğümünün (LiveKit) kurulumu, doldurulacak yer tutucular, kabul testi | 4.2 "Medya düğümü" |
| Medya düğümünün anahtarları ve değişimi | 4.2 "Anahtarlar ve değişimi"; vekilin tarafı 18 "Anahtar değişimi" |
| TURN/TLS sertifikası: ad, yetkili, dosya, yenileme | 3 "TURN/TLS sertifikası (M5)" |
| Kapılar ve medya düğümünün trafiği | 4.3 |
| Tek sunucuda Yankı ile medya düğümü: ikinci adres | 4.2 "Medya düğümü Yankı ile aynı sunucudaysa"; 10 (sorun giderme tablosu) |
| İkinci medya düğümü: eklemek, hizmetten çıkarmak | 20 "Medya düğümü eklemek", "Medya düğümünü hizmetten çıkarmak" |
| Sağlık, hazır olma, webhook, `yanki doctor`'ın `media-nodes` satırı | 20 |
| Push aktarıcısının DMZ kurulumu ve çıkış adresleri | 21.2, 21.3 (push'u açmak 19) |
| Windows'un kamera ve mikrofon gizlilik ayarı | Masaüstü uygulaması: 16 "Kamera, mikrofon ve ekran paylaşımı"; tarayıcı: 22.3 |
| Zil bildirimi ve "Rahatsız etmeyin" | Masaüstü uygulaması: 16 "Gelen arama"; tarayıcı: 22.2 |
| BT'nin ittiği güncellemenin aramayı kesmesi | 16 "Çıkış ve güncelleme" |
| Edge'in uyuyan sekmeleri | 22.1 |
| Zil sesi ve kendiliğinden çalma | 22.2 |
| Ses için DSCP | 22.4 |

İlke adları üreticilerin kendi listelerinden alındı: Microsoft Learn, "Microsoft Edge Browser Policy Documentation" (her
ilkenin kendi sayfası) ve Google'ın "Chrome Enterprise policy list"i. Değer olarak Yankı'nın istemcilere açık kökeni yazılır
(şema, ad ve port; ör. `https://yanki.corp.example:8443`). **Bu bölümdeki ilkelerin hiçbiri laboratuvarda ya da pilotta
henüz denenmedi**; tarayıcıda zilin davranışı pilotun gösterecekleri arasındadır (`docs/pilot.md` §6.7, "Tarayıcıda zilin
sesi").

### 22.1 Edge'in uyuyan sekmeleri

Tarayıcıda arama yalnız açık bir Yankı sekmesi varken çalar ve o sekmede yaşar (`docs/m5-plan.md` K5). Edge kullanılmayan
arka plan sekmelerini bir süre sonra uyutur (varsayılan olarak açıktır); Microsoft'un belgesine göre arka planda iş yapan
sekmeleri (bildirim gösteren, ses çalan, görüntü akıtan) uyutmamak için sezgiler kullanır ve uyutmak sekmeyi
dondurmaktır (`SleepingTabsEnabled` ilkesinin sayfası).

**Ürünün yaptığı (koddan).** Web uygulamasının uyuyan sekme için ayrı bir davranışı yoktur. Donmuş sayfa kod çalıştırmaz:
uyurken gelen aramada o sekme zil kutusunu göstermez, ses çalmaz, bildirim çıkarmaz ve sekmenin başlığını değiştirmez.
Kişi sekmeye dönünce sayfa uyanır; bağlantısı kopmuşsa yeniden kurar ve her bağlantı açılışından sonra aramaları
sunucudan gecikmesiz okur (`docs/protocol.md`, aramalar, "Okuma"): zil hâlâ sürüyorsa zil kutusu ve başlıktaki işaret o
anda görünür, ses ise 22.2'deki kurala bağlıdır (sekmeye sekme şeridinden ya da görev çubuğundan dönmek sayfaya tıklamak
sayılmaz); bittiyse
cevapsız arama konuşmada kart olarak kalır. Push pilotta ve kurulumda kapalıdır (bölüm 19); push açılsa bile uyuyan
sekmenin bağlantısı sunucuya açık görünüyorsa o cihaza push gitmez (bölüm 19, "Kim, ne zaman, ne alır").
**Süren bir arama:** aramadaki sekme ses çalar ve mikrofonu kullanır; Edge'in belgesi ses çalan sekmeyi uyutmamayı yazar,
ama sessiz bir toplantıda (kimse konuşmuyorken) aramadaki sekmenin uyanık tutulduğu belgede yazmıyor.

**Kimsenin görmediği.** Uyuyan sekmede ve arka sekmede zil, bağlantı ve süren arama hiç görülmedi: ön çalışmanın
sürücüsü sayfayı her zaman önde ve görünür gösterdi (`docs/spike-media.md` §5), plan bunları pilota bıraktı
(`docs/m5-plan.md` T13). Uyurken WebSocket'in açık kalıp kalmadığı, uyanınca zilin ne kadar sürede göründüğü ve aramadaki
sekmenin gerçekten uyanık kaldığı pilotta görülür.

**İlke.** BT Yankı'nın adresini uyutulmayacak siteler listesine koyar:

| İlke | Grup İlkesi'nde | Ne yapar |
|---|---|---|
| `SleepingTabsBlockedForUrls` ("Block sleeping tabs on specific sites"; Edge 88 ve sonrası) | Yönetim Şablonları > Microsoft Edge > Sleeping tabs settings (`MSEdge.admx`); kayıt defterinde `SOFTWARE\Policies\Microsoft\Edge\SleepingTabsBlockedForUrls` altında `1`, `2`, ... (REG_SZ) | Listedeki siteler uyutulmaz; Microsoft'a göre enerji tasarrufu ve sekme atma gibi öteki iyileştirmelerin de dışında kalır. `SleepingTabsEnabled` ne olursa olsun geçerlidir |

Chrome'da Edge'in uyuyan sekme ilkesi yoktur; Chrome arka sekmeyi atabilir ya da dondurabilir. Google'ın listesindeki
karşılık `TabDiscardingExceptions` ilkesidir (denenmedi; dondurmayı da kapsayıp kapsamadığı okunmadı).
Masaüstü uygulaması bir tarayıcı sekmesi değildir, uyutulmaz: pencere küçültülmüş ya da tepsideyken
bağlantı açık kalır ve gelen aramayı Windows'un arama bildirimi çalar (bölüm 16, "Gelen arama", "Pencere görülüyor mu").
Aramaların her zaman ulaşması isteniyorsa güvenilir istemci masaüstü uygulamasıdır (K5).

### 22.2 Zil sesi ve tarayıcının kendiliğinden çalma kuralı (T13)

**Tarayıcının kuralı.** Edge, sayfa yüklendiğinden beri kişinin hiç tıklamadığı (ya da tuşa basmadığı) bir sekmede ses
çalınmasını her yoldan reddeder, sekme önde olsa da; kişi sekmeye bir kez tıkladıysa ses çalar. Ön çalışma bunu yeni ve
sessiz bir profille ölçtü; önceki oturumda zil duymuş bir profil sonucu değiştirmedi, ama gerçek kullanıcının uzun süre
kullanılmış profili ölçülemedi (`docs/spike-media.md` §5, "Zil ve kendiliğinden çalma").

**Ürünün yaptığı (koddan).** Sayfanın zil sesi Web Audio ile yapılır (dosya yok). Zil başlarken sayfa sesi dener; tarayıcı
reddederse hata göstermez, yazmaz ve zil sesiz sürer: zil kutusu (arayan, Yanıtla, Reddet; Ctrl+Shift+Boşluk odağı kutuya taşır),
sekmenin başlığının önündeki "X arıyor" işareti ve sayfa görülmüyorsa (sekme arkada ya da pencere odakta değil) tarayıcının
"X arıyor" bildirimi, bu son yalnız kişi Yankı'nın bildirimlerini açtıysa ve tarayıcı bildirim izni verildiyse. Zil
sürdükçe sayfa kişinin sayfadaki ilk tıklamasını ya da tuşunu bekler ve sesi o anda başlatır; kutunun içindeki tıklama
ve tuş (yanıtlamak ya da reddetmek) ve odağı kutuya taşıyan Ctrl+Shift+Boşluk sesi başlatmaz. Zil bitince ses durur. Kişi başka bir aramadayken gelen sessiz zilde (K8) ses hiç
denenmez. Bildirimin
kendi sesi tarayıcının ve Windows'un bildirim ayarlarına bağlıdır. Tarayıcının bildirimi Windows'un bildirimi olarak
gösterildiği için "Rahatsız etmeyin" açıkken onun da ekrana gelmeyip bildirim merkezine gitmesi beklenir; bu görülmedi ve
tarayıcı bildiriminin bir arama bildirimi gibi "Aramalar ve anımsatıcılar" önceliğinden yararlandığı da görülmedi
(masaüstü uygulamasının arama bildirimi için bölüm 16, "Gelen arama"). Sekme önde ve kullanılıyorsa bildirim zaten çıkmaz;
zil kutusu ve (izin verilmişse) ses "Rahatsız etmeyin"den bağımsız olarak sayfadadır.

**İlke.** BT Yankı'nın adresinde kendiliğinden çalmaya izin verebilir:

| İlke | Grup İlkesi'nde | Ne yapar |
|---|---|---|
| `AutoplayAllowlist` ("Allow media autoplay on specific sites"; Edge 93 ve sonrası) | Yönetim Şablonları > Microsoft Edge (`MSEdge.admx`; yalnız zorunlu); kayıt defterinde `SOFTWARE\Policies\Microsoft\Edge\AutoplayAllowlist` altında `1`, `2`, ... (REG_SZ) | Listedeki sitelerde ortam kendiliğinden çalar. `*` kabul edilmez. Yapılandırılmamışsa `AutoplayAllowed` ilkesinin genel değeri ya da kişinin kendi ayarı geçerlidir |

`AutoplayAllowed` bütün sitelere izin verdiği için önerilmez. Chrome'da aynı adlı `AutoplayAllowlist` ilkesi Google'ın
listesindedir. **Doğrulanmadı:** ilkenin Yankı'nın zilinde (Web Audio) sesi tıklamasız açtığı görülmedi; plan bunu
laboratuvara ya da pilota bırakır (T13). İlke açılırsa pilotun ses maddesi ilkeyle ve ilkesiz ayrı yazılır.

**Masaüstü uygulaması ilkeye ihtiyaç duymaz.** Uygulamanın sayfası, uygulamanın kendi sayfaya yaptığı çağrılar yüzünden
kullanıcı etkileşimi almış sayılır ve zil sesi pencere gizliyken de çalar (`docs/spike-shell-media.md` §4; WebView2'nin
belgelenmiş bir arayüzü değil, bir yan etkisidir). Pencere görülmüyorken zili zaten Windows'un arama bildirimi kendi
yinelenen sesiyle çalar; pencere önde ve kullanılıyorsa sesi sayfa çalar (bölüm 16, "Gelen arama"). WebView2'de bir kökene
kendiliğinden çalma izni verecek bir yol da yoktur (aynı belge).

### 22.3 Tarayıcıda kamera ve mikrofon izni, Windows'un gizlilik ayarı

Tarayıcı ilk aramada kamera ve mikrofon için kişiye sorar. BT soruyu Yankı'nın adresi için kaldırabilir:
`VideoCaptureAllowedUrls` ("Sites that can access video capture devices without requesting permission") ve
`AudioCaptureAllowedUrls` ("Sites that can access audio capture devices without requesting permission"); ikisi de Edge 77 ve
sonrası, Yönetim Şablonları > Microsoft Edge, yalnız zorunlu, `*` kabul edilmez (denenmedi). Windows'un kendi gizlilik ayarı
(Ayarlar > Gizlilik ve güvenlik > Kamera ve Mikrofon; erişim ve "masaüstü uygulamalarının erişmesine izin ver") tarayıcıya
da uygulanır: kapalıysa tarayıcının izni ne olursa olsun aygıt açılmaz. Web uygulaması bu durumu tarayıcının "sistem
reddetti" yanıtından tanır ve kişiye Windows'un mikrofona (ya da kameraya) erişimi engellediğini ve bu ayarın yolunu
söyler; aygıt başka bir program tarafından tutuluyorsa o programı kapatmasını ya da aynı ayara bakmasını söyler. Masaüstü
uygulamasının kuralı ve ilkesi bölüm 16'dadır.

### 22.4 Ses için DSCP

**Öneri.** Aramaların medyası ağda öncelikli bir sınıfla işaretlenecekse bunu Windows'un **ilke tabanlı QoS**'u yapar:
Grup İlkesi'nde Bilgisayar Yapılandırması > İlkeler > Windows Ayarları > İlke Tabanlı QoS (Microsoft Learn, "Quality of
Service (QoS) Policy"). İlke giden trafiğe, gönderen programa, kaynak ve hedef adrese, protokole ve porta göre bir DSCP değeri
yazar; her yön kendi gönderdiğini işaretler, bu yüzden iki yanda da ilke gerekir:

- **İstemcilerde** (tarayıcı ve masaüstü uygulaması): hedef medya düğümünün adresi, UDP 7882–7897 (`rtc.udp_port`), UDP 3478 ve
  UDP 30000–40000 (TURN), TCP 7881 ve medya düğümünün TCP 443'ü (TURN/TLS). Programa göre değil hedefe göre eşlemek
  önerilir: medya soketini tarayıcının ve WebView2'nin hangi sürecinin açtığı burada doğrulanmadı, hedef ise bellidir.
  Yankı'nın kendi adresine (8443, sinyal) giden trafik medya değildir, işaretlenmez.
- **Medya düğümünde**: `livekit-server.exe`'nin aynı kaynak portlarından giden trafiği.

**Hangi değer.** Sesin olağan sınıfı EF'dir (DSCP 46; Microsoft'un aynı sayfası sesli görüşme uygulaması için 46'yı örnek
verir). Ama Yankı'da ses ve görüntü aynı medya düğümünün aynı portlarına ve aynı programlardan gider: porta ya da programa
göre eşleyen bir ilke sesi görüntüden ayıramaz, işaret bütün medya akışına konur. `docs/plan-v1.md` §3.9'un önerisi de
bütün medya için tek bir işarettir: **AF41** (DSCP 34; "DSCP AF41 GPO ile"). Bütün akışı EF'ye koymak (görüntü de düşük gecikme kuyruğuna
girer) ağ ekibinin kuyruk tasarımına bağlı bir karardır. İşaretin bir işe yaraması için anahtarların ve yönlendiricilerin onu
koruması ve ona göre kuyruklaması gerekir; bu da ağ ekibinin işidir. TURN/TLS yolunda (TCP 443) ses ve görüntü tek bir TCP
bağlantısındadır; işaret konabilir ama TCP'nin kendi yeniden gönderimi gecikmeyi yine belirler.

**Ürünün ve medya sunucusunun yaptığı.** Yankı paketleri kendisi işaretlemez ve ses için hiçbir öncelik istemez: web
uygulamasının kodunda `networkPriority` ya da `priority` yoktur ve kullandığı LiveKit istemci kitaplığı (2.26.3) bu
alanları yalnız hazır ayarı bir öncelik taşıyan gönderime yazar; ses ve kamera hazır ayarları taşımaz, uygulamanın ekran
paylaşımı için kullandığı hazır ayar (`ScreenSharePresets.h1080fps15`) `medium` taşır (kitaplığın kaynağı, `options.ts` ve
`publishUtils.ts`). Tarayıcının bu öncelikten ya da kendiliğinden bir DSCP işareti koyup koymadığı denenmedi. LiveKit
1.14.0'ın örnek yapılandırmasında (`config-sample.yaml`) ve depodaki şablonda (`deploy/livekit/livekit.yaml`)
işaretlemeyle ilgili bir ayar yoktur.

**Ölçülmedi.** İşaretleme laboratuvarda da pilotta da kurulmadı ve ölçülmedi; pilotta gerekmez (`docs/pilot.md` §5). Bir
ilkenin paketleri gerçekten işaretlediği, kurulumda bir ağ yakalamasıyla (medya düğümünde ya da istemcide) görülür.
