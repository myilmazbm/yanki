# Spike A — LiveKit'i Windows Server üzerinde çalıştırmak

**Soru:** LiveKit SFU, üretim ayak izine ayrı bir Linux ürünü eklemeden doğrudan Windows
Server 2022/2025 üzerinde, hedef yükte kabul edilebilir kalitede çalışır mı?

**Neden önemli:** Ürün vaadi "mümkün olduğunca az ayrı ürün". Cevap evetse üretim ayak izi
üç üründe kalır (`yanki.exe`, SQL Server 2025, LiveKit). Hayırsa medya, Hyper-V üzerinde
mühürlü bir Linux cihaza taşınır (`deploy/hyperv/`) ve müşteri yine yalnızca zaten sahip
olduğu hipervizörü yönetir.

**Durum:** Geliştirme makinesinde ön doğrulama (§1) ve 2026-11-25'te Windows Server 2025
laboratuvar VM'inde kurulum + işlev denetimi (§1.2), ardından bağımsız bir incelemenin
bulgularıyla ikinci tur ve LiveKit 1.13.11 (§1.3) yapıldı. 2026-12-14'te LiveKit 1.14.0 aynı
laboratuvarda yeniden kabul edildi; TURN/TLS 443'te gerçek bir sertifika zinciriyle, webhook'lar
ve M5'in kodunun dayandığı üç davranış sınandı (§1.9); betiklerin sabit sürümü 1.14.0'dır. Spike A'nın
asıl konusu olan yük ölçümü aynı gün laboratuvarda, **geçici** olarak koşuldu (§1.11, §4: dört ölçüt karşılandı, port
aralığı önerildi); gerçek sunucu donanımındaki ölçüm (§2) M7'den önce yapılacak ve **açıktır**.

---

## 1. Ön doğrulama (2026-09-05, Windows 11 geliştirme makinesi)

| Adım | Sonuç |
|---|---|
| `livekit_1.13.6_windows_amd64.zip` indirildi (18.673.013 bayt) | SHA-256 `9df299b6…4a9475`, sürümün `checksums.txt` dosyasıyla **eşleşti** |
| `livekit-server.exe` (55.777.280 bayt), `--version` | `livekit-server version 1.13.6` |
| `--dev --bind 127.0.0.1` ile ~10 sn çalıştırıldı | Süreç ayakta; TCP 7880 dinliyor, `GET /` → 200 OK; TCP 7881 dinliyor; UDP 7882 bağlı |
| `deploy/livekit/livekit.yaml` (yer tutucular doldurulmuş) ile çalıştırıldı | Kabul edildi; TURN başladı (3478/UDP, 5349/TLS), `node_ip` açıkça kullanıldı |
| `lk 2.18.6` ile 30 sn'lik yerel yük testi (1 yayıncı, 4 abone) | 4/4 abone bağlandı, **%0 paket kaybı**, 1.3 Mbps/abone |

Windows üzerinde LiveKit **çalışıyor**. Ölçülmemiş olan tek şey, gerçek sunucu donanımında
gerçek yükte CPU ve kayıp davranışı — Spike A'nın asıl konusu bu.

### 1.1 Ön doğrulamadan çıkan iki kalıcı bulgu

**a) LiveKit'in kendi kapasite yönetimi Windows'ta devre dışı.** Başlangıçta:

```
ERROR livekit hwstats/cpu_null.go:38
  CPU monitoring unsupported on current platform. Server capacity management will be disabled
```

Sonuç: `livekit_node_cpu_load` benzeri düğüm yükü metriği ve LiveKit'in kendi yük tabanlı
kabul kontrolü yok. Bu, onaylanmış tasarımı **bozmuyor** — oda yerleşimini zaten Yankı
backend'i yapıyor, LiveKit değil — ama backend'in düğüm yükünü LiveKit'e soramayacağı
anlamına geliyor. Yük, düğümün kendi performans sayaçlarından okunmalı
(`Invoke-LiveKitLoadTest.ps1` bunu `Win32_PerfFormattedData_*` üzerinden yapıyor).
Linux cihaz alternatifinde bu sınırlama yok.

**b) Gömülü TURN, her aktarım tahsisi için ayrı bir UDP portu açıyor.**
`turn.relay_range_start`–`relay_range_end`, varsayılan **30000–40000/UDP**. Bu aralık
güvenlik duvarında açık değilse TURN el sıkışması başarılı olur ama medya akmaz — klasik
"bağlandı, ses yok" arızası. Aralık artık `livekit.yaml` içinde açıkça sabitlendi ve
`Install-LiveKitService.ps1` kuralı otomatik ekliyor.

### 1.2 Windows Server 2025 laboratuvar VM'i (2026-11-25)

**Bu bir işlev denetimidir, Spike A ölçümü değildir.** Makine 2 vCPU / 4 GB'lık bir
Hyper-V laboratuvar VM'idir (Windows Server 2025 Datacenter, etki alanı üyesi, özel bir
düğüm IP'si, kısa ömürlü öz-imzalı TURN sertifikası) ve yük üreteci SFU'nun kendisinde
çalıştı. Aşağıdaki CPU sayıları yalnızca "kurulum çalışıyor ve medya akıyor" demektir; §3
ölçütleri için §2'deki donanım ve ayrı yük üreteci gerekir.

Önce betikler `main`'deki halleriyle elle çalıştırıldı (ekip lideri):

| Adım | Sonuç |
|---|---|
| `Get-LiveKit.ps1 -Version 1.13.6` | 17,8 MB indirildi, `checksums.txt`'e karşı SHA-256 doğrulandı, 32 sn; ikinci çalıştırma "already current" |
| `Install-LiveKitService.ps1` (LocalSystem) | WinSW 2.12.0 SHA-256 doğrulandı; servis Running, gecikmeli otomatik başlatma, `sc qfailure` 5000/10000/30000 ms, sıfırlama 86400 sn; `livekit-server.exe` önceliği High; TCP 7880/7881/5349 dinliyor, UDP 3478 ve `<düğüm-IP>`:7882 bağlı; `GET /` → 200 "OK"; "LiveKit" grubunda altı kural |
| Çalışırken ikinci kurulum | 3,5 sn'de yeniden oluşturuldu, Running |
| `livekit-server.exe` öldürüldü | 5,6 sn sonra yeniden yanıt veriyor; `Stop-Service` 0,3 sn |
| Elle oda + `lk load-test` (1 yayıncı, 4 abone, 30 sn) | 4/4 iz, abone başına 1,3 Mbps, %0 kayıp; `livekit-server` CPU ort. %1,1, tepe tek çekirdeğin %11'i |

Bu çalıştırma şu hataları buldu; hepsi düzeltildi:

- `-ServiceAccount 'NT AUTHORITY\NetworkService'` ile servis birkaç saniyede bir çöküyordu
  (System 7031, Application `.NET Runtime 1026 … UnauthorizedAccessException …
  livekit-service.err.log`), kurulum betiği ise "started" deyip 0 ile çıkıyordu. Sebep:
  önceki LocalSystem çalıştırmasının oluşturduğu log dosyalarına NetworkService
  yazamıyordu. İlk kez NetworkService ile yapılan kurulumda (dosyaları servis kendisi
  oluşturduğu için) sorun çıkmadı; yani sorun yalnızca hesap değişiminde görülür. Artık
  betik log klasörüne Modify, `livekit.yaml` ve TURN dosyalarına okuma veriyor ve servisi
  ancak 8 sn sonra hâlâ aynı süreçle ayaktaysa başlamış sayıyor (`docs/operations.md` §4.2).
- Çöken sarmalayıcı `livekit-server.exe`'yi sahipsiz bırakıyordu (servis Stopped iken 7880
  yanıt veriyordu). Yeniden kurulum, `-Remove` ve başarısız başlatma artık bunları
  durduruyor.
- `Invoke-LiveKitLoadTest.ps1` odayı oluşturmuyordu (`room.auto_create: false` → her
  katılımcı `not found`) ve 5 katılımcının 0'ı bağlanmışken CPU'ya bakıp PASS diyordu.
  Artık odayı oluşturuyor, `lk`'nın abone özet tablosunu okuyor ve bağlantı/iz/kayıp
  denetimlerinden biri kalırsa FAIL ile 1 döndürüyor.
- LiveKit logunu stdout'a değil **stderr**'e yazıyor (`livekit-service.err.log`); şablonun
  webhook bloğu M5'e kadar kapatıldı.

Ardından yeni `deploy/livekit/Test-LiveKitInstall.ps1` aynı VM'de temiz bir sıfırlamadan
sonra koşuldu; **tüm denetimler PASS, çıkış 0, toplam 144 sn**:

| Adım | Ölçülen |
|---|---|
| LocalSystem kurulumu + yukarıdaki tüm servis/port/kural denetimleri | PASS; `livekit.yaml` devralmasız, Users/Everyone erişimi yok |
| Çalışırken ikinci kurulum | Yeni sarmalayıcı süreci, aynı denetimler PASS |
| `livekit-server.exe` öldürüldü | 5,9 sn'de geri geldi ve yanıt verdi (sınır 20 sn); sahipsiz süreç yok |
| `Invoke-LiveKitLoadTest.ps1` 1 yayıncı / 4 abone / 30 sn | 4/4 iz, abone başına 1,3 Mbps (toplam 5,1 Mbps), %0 kayıp; ana bilgisayar CPU ort. %4,2, tepe %5,9; `livekit-server` ort. %1,6, tepe tek çekirdeğin %4,7'si. Ağ sayaçları 0: trafik loopback üzerinden aktı |
| Negatif: oda oluşturulmadan yük testi | Beklendiği gibi FAIL, çıkış 1 ("could not connect … not found"), CPU değerlendirilmedi |
| LocalSystem'in üzerine NetworkService ile yeniden kurulum | 45 sn sonra aynı süreç Running, iki süreç de `NT AUTHORITY\NETWORK SERVICE`, `GET /` 200, System'de LiveKit için 7031 yok, Application'da `.NET Runtime` hatası yok |
| `-Remove` | Servis, kurallar ve `livekit-server.exe` yok |

Bir önceki tam koşu (aynı gün) de yeşildi: toparlanma 5,9 sn, CPU tepe %8,9.
Hatanın gerçekten yakalandığı da ayrıca denendi: LocalSystem kurulumundan sonra
`livekit-service.err.log` NetworkService'e kapatılıp NetworkService kurulumu yapıldığında
betiğin son hali yaklaşık 57 sn'de "did not stay up" ile hata verdi (8 sn bekleme, ardından
servisin en az 35 sn Stopped kalması beklenir). Servis kayıtlı ama Stopped kaldı, sahipsiz
`livekit-server.exe` durduruldu, betik döndükten sonra 60 sn boyunca yeni 7031 olmadı ve
LiveKit süreci kalmadı.

### 1.3 İkinci tur: bağımsız inceleme bulguları ve LiveKit 1.13.11 (2026-11-25)

Aynı laboratuvar VM'inde, bağımsız bir incelemenin bulguları önce düzeltilmemiş betiklerle
denendi, sonra düzeltmeyle yeniden koşuldu.

| Deneme | Düzeltmeden önce | Düzeltmeden sonra |
|---|---|---|
| `Invoke-LiveKitLoadTest.ps1` 8 yayıncı / 2 abone / 30 sn, sağlıklı düğüm | Abone başına `6/8`, toplam `12/16`, %0 kayıp, ama "every subscriber received its tracks" FAIL, CPU değerlendirilmedi, çıkış 1. Sebep: `lk`'nın varsayılan "speaker" düzeni her aboneyi en çok 6 katılımcıya abone eder; Spike A'nın varsayılan profili (8 yayıncı) hiç geçemezdi | Beklenen abone başına `min(yayıncı, 6)`: PASS, toplam 12/12, `livekit-server.exe` 6 örneğin 6'sında görüldü, CPU tepe %12,1, çıkış 0 |
| 1.13.6, `turn.cert_file` olmayan bir dosya, kurulum betiği (2 kez) | İkisinde de 61 sn sonra ham `WaitForStatus … Time out has expired`; servis yalnızca ~40 ms Running kaldı ve normal biçimde durdu (7031 yok, yeniden başlatma yok); sebep tek satır olarak `livekit-service.out.log`'da: `TURN tls cert required: open C:\nope\missing.pem: …` | İki koşuda da betik "did not stay up" ile hata verdi ve `out.log`'u gösterdi (o sürüm kodunda ~106 sn: 60 sn `WaitForStatus` + 8 sn + 35 sn sessizlik; bekleme sonra 30 sn'ye indirildi); servis Stopped, 7031 yok, kurtarma eylemleri yerinde |
| 1.13.11, aynı bozuk sertifika yolu (3 kez) | Üçünde de SCM döngüsü sürdü: her 30 sn'de bir 7031, servis her seferinde ~45 ms Running; betik dönüşünden sonra 3–4 yeni 7031 ve döngü sonsuz. Betik 1. koşuda "restart loop was ended" dedi (500 ms'lik yoklama hiçbir Running anını yakalamadı), 2. koşuda ham zaman aşımıyla düştü, 3. koşuda "did not stay Stopped within 140 s" uyarısının ardından yine "restart loop was ended" dedi | Üç koşuda da: betik kurtarma eylemlerini kaldırdı, önceden kuyruğa girmiş tek bir yeniden başlatma yine geldi (7034 "no corrective action" ya da yakalanıp düzgün durduruldu), servis 35 sn Stopped kaldıktan sonra "no restart pending" diyerek hata verdi (~114 sn); dönüşten sonra 100 sn boyunca 7031/7034 yok, LiveKit süreci yok, `sc qfailure` yine 5/10/30 sn |

Sürümler arasındaki fark: 1.13.6 bir başlangıç hatasından sonra 0 koduyla çıkar (WinSW bunu
normal durma olarak bildirir); 1.13.11 1 koduyla çıkar ve SCM'nin 5/10/30 sn kurtarma
merdiveni devreye girer, son adım sonsuza dek tekrarlanır. İkisinde de sebep JSON logda
değil, `livekit-service.out.log`'daki düz satırdadır. Düzeltilmiş betikte kurtarma eylemleri
beklerken kaldırılıp sonra geri yüklendiği için ikisinde de servis kayıtlı ve Stopped kalır;
son kod (30 sn başlatma sınırı) 1.13.11'de 84 sn'de hata verdi.

Ek olarak denendi: `-InstallDir 'C:/Program Files/LiveKit'` (eğik çizgiyle), göreli TURN
yolları (`cert_file: turn-cert.pem`, yorumlu ve tırnaklı `key_file`) ve betik `C:\`'den
başlatılınca NetworkService kurulumu sağlıklı başladı; dosyalar `InstallDir` altında bulundu,
anahtar yalnızca SYSTEM, Administrators ve servis hesabına açık kaldı (Program Files'ın verdiği
Users ve uygulama paketi okumaları silindi).

**Sürümler ve tam kabul koşuları.** `Get-LiveKit.ps1` artık varsayılan olarak `latest`'i değil,
tam kabul koşusunu geçen en yeni sürümü kurar. Düzeltilmiş betiklerle, temiz sıfırlamadan sonra:

| Sürüm | Sonuç | Notlar |
|---|---|---|
| 1.13.6 | 102 PASS, 0 FAIL, çıkış 0, 158 sn | Toparlanma 5,8 sn; 4/4 iz, 1,3 Mbps/abone, %0 kayıp; CPU tepe %6,0 (değerlendirilmedi, `-SkipCpuCheck`) |
| 1.13.11 (yeni varsayılan) | İki koşu, ikisi de 102 PASS, 0 FAIL, çıkış 0, 158 sn | Toparlanma 5,9 sn; 4/4 iz, 1,3 Mbps/abone, %0 kayıp; CPU tepe %9,4 (değerlendirilmedi) |

Farklar: başlangıç hatasında çıkış kodu (yukarıda). Bunun dışında kabul testinin gördüğü
davranış aynı. Bir ara koşuda (`stopparentprocessfirst` henüz true iken) 1.13.11 düğümünde bir
`stopwait`, WinSW 2.12.0'ın `ProcessHelper.GetChildren` içinde çıkmış sürecin `StartTime`'ını
okurken "The handle is invalid" ile çökmesine yol açtı; durdurma 7031 ve SCM yeniden
başlatmasına döndü. 132 ayrı durdurma/başlatma döngüsünde (120 boşta, 12 yük testinin hemen
ardından) yeniden üretilemedi. İkinci turda `stopparentprocessfirst` false yapıldı ve "LiveKit
alt süreç başlatmaz, Ctrl+C ile boşaltma iki ayarda da aynı" diye yazıldı; **bu yanlıştı**:
`livekit-server.exe`'nin konsolunun `conhost.exe`'si bir alt süreçtir ve false iken LiveKit
boşaltma olmadan öldürülür. Üçüncü turda true'ya dönüldü (§1.4). Yukarıdaki üç kabul koşusu
false ayarıyla yapıldı ve durdurmanın düzgün olup olmadığını denetlemiyordu.

### 1.4 Üçüncü tur: durdurma sırası ve izinler (2026-11-25)

**Durdurma sırası.** Aynı düğümde, gerçek servisle, `livekit-service.xml`'deki tek fark bu ayar;
her durdurma `Stop-Service LiveKit`, LiveKit sağlıklı ve boşta:

| | `stopparentprocessfirst` false (2. tur) | `stopparentprocessfirst` true (3. tur) |
|---|---|---|
| `livekit-server.exe`'nin alt süreçleri | `conhost.exe` (her koşuda bir tane) | aynı |
| `livekit-service.wrapper.log` | `Process <conhost> terminated.` → `WARN - Failed to attach to console. No process is on the other end of the pipe.` → `Process <livekit> terminated.` | `Process <livekit> canceled with code 0.` |
| LiveKit'in kendi logu (`err.log`) | durdurmaya dair satır yok | `"msg":"exit requested, shutting down"` |
| Application günlüğü (WinSW) | `Child process … terminated with -1` | `Child process … terminated with 0` |
| `Stop-Service` süresi | 0,27 sn | 0,26–0,27 sn |
| Koşular | 1.13.11'de 2, 1.13.6'da 1; hepsi aynı | 1.13.11'de 2, 1.13.6'da 1; hepsi aynı |

İnceleme doğrulandı: false iken LiveKit Ctrl+C almadan öldürülür. Boşta bir düğümde süre aynıdır,
çünkü boşaltılacak oturum yoktur; dolu bir düğümde false, katılımcıları uyarısız düşürür. true'ya
dönüldü; nadir "The handle is invalid" çökmesi (§1.3) için betiğin kendi durdurmaları kurtarma
eylemlerini önce kaldırır ve "Stopped, süreç kalmadı" durumunu başarı sayar. Bu çökme bu turda da
kasıtlı olarak üretilemedi; o yol yalnızca kod incelemesiyle doğrulandı. Kabul testi bu turda
kurulum betiğinin çalışan düğümü durdurduğu dört yerden ikisinden (ikinci kurulum, `-Remove`)
sonra LiveKit'in logunda bu satırı arıyordu; dördüncü turdan beri dördünde de (iki hesap
değişikliği dahil, §1.5).

**Diğer bulgular.** Önce düzeltilmemiş betiklerle (2. tur kodu), sonra düzeltmeyle:

| Deneme | Düzeltmeden önce | Düzeltmeden sonra |
|---|---|---|
| `InstallDir`'e taşınmış, devralması açık ama geniş grup göstermeyen anahtar, NetworkService kurulumu (yerel, Windows 11) | Koruma adımı "değişiklik yok" dedi; ardından servis hesabına okuma yazılınca Users ve iki uygulama paketi grubu yeniden devralındı (3 geniş girdi) | Devralma kapatıldı, son yazma bu oldu: 0 geniş girdi; önceki hesap temizliğinden sonra da 0 |
| Varsayılan log klasörü (VM) | `%ProgramData%`'dan devralınan `BUILTIN\Users Write` (dosya oluşturma) duruyordu | Devralma kapalı; yalnızca SYSTEM ve Administrators (LocalSystem), servis hesabı Değiştirme |
| Güvenlik duvarı hatası (geçersiz `-SignalRemoteAddress`), çalışan düğüm (VM) | Servis yeniden oluşturuldu, hata yazıldı ama betik "ready" dedi; sinyal kuralı güncellenmedi | Betik servis adımından önce durdu: "The LiveKit service was not stopped or re-created."; aynı sarmalayıcı süreç çalışmaya devam etti, `GET /` 200 |
| NetworkService'ten LocalSystem'e geçiş, servis kaydı başka bir tutamak yüzünden silinemiyor; sonra yeniden çalıştırma (VM) | 1. koşu 60 sn sonra hata; 2. koşu başarılı ama log klasöründe, sertifikada ve anahtarda NETWORK SERVICE girdileri kaldı | 1. koşu eski servisi durdurur durdurmaz girdileri kaldırdı, sonra aynı hatayı verdi; 2. koşudan sonra NETWORK SERVICE için 0 girdi |
| Önbellekte bozuk WinSW (önce yerel, sonra VM) | Kopya önce `livekit-service.exe` adıyla yazılıyordu; başka bir süreç onu açık tutarken silinemedi, kaldı ve sonraki koşu onu "present" diye kullandı | Kopya geçici adla doğrulanıyor: "`livekit-service.exe` was not created", geçici dosya ve önbellek silindi; kurulu ama sabitlemeye uymayan bir `livekit-service.exe` her koşuda reddediliyor (`-WinSwVersion`/`-WinSwSha256` adıyla) |
| `-FirewallProfile Private`, makinenin tek ağı etki alanında (VM) | Parametre yoktu (kurallar hep Domain) | Altı kural Private, uyarı: "None of this machine's active networks is in the firewall profile 'Private' (active: Domain)"; varsayılanla yeniden Domain |
| Önceki hesap için operatörün verdiği ReadAndExecute / Modify / FullControl (yerel) | Betiğin Read'i bunlardan çıkarıldı, girdiler bozuldu (ör. Modify → ExecuteFile, Write, Delete) | Dokunulmadı, adıyla uyarı verildi. Sınır: betiğinkiyle birebir aynı bir Read ayırt edilemez ve kaldırılır |
| `-InstallDir C:\`, sürücüsüz TURN yolu `\certs\key.pem`, `InstallDir` D: üzerinde (yerel) | `C:\` → `C:`; `\certs\key.pem` → `C:\certs\key.pem` | `C:\` kalır; `D:\certs\key.pem`; `X:ad` uyarı verir |
| Yükseltilmemiş `-WhatIf`, kurulu düğüm (yerel) | `UnauthorizedAccessException` ile düştü | Tamamlandı, sonda okunamayanları saydı ("Not previewed") |
| Başarısız başlatmada durdurma reddedildi / kurtarma eylemleri kaldırılamadı / servis yok (yerel) | Üçünde de "no restart pending" | Mesaj gerçek durumu söylüyor (Declined / Armed / Gone) |
| Yük testi 8 yayıncı / 2 abone / 30 sn (VM) | (2. tur) speaker düzeni, abone başına 6/8; 2 yayıncı hiçbir denetime girmiyordu ve bu yazılmıyordu | `-Layout speaker`: PASS 12/12 ve "not covered: 2 of 8 publishers" satırı; `-Layout 3x3`: abone başına 8/8, PASS 16/16, %0 kayıp |

Not: laboratuvar VM'inde (Windows Server 2025) `Move-Item` taşınan dosyanın devralınan
girdilerini açık girdiye çevirip DACL'yi korumalı yapar; incelemedeki "taşınmış anahtar"
durumu orada taşımayla oluşmaz (Windows 11 geliştirme makinesinde oluşur). Kabul testi bu
yüzden o durumu, taşımadan sonra korumalı bir DACL görürse doğrudan yazar
(`SetFileSecurity`, devralınmış işaretli SYSTEM ve Administrators, koruma yok); VM'de bu
durumda düzeltme olmadan sıradan bir DACL yazımı Users ve iki uygulama paketi grubunu
yeniden getirdi.

**Tam kabul koşuları** (son kod değişikliğinden sonra, her biri temiz sıfırlamadan):

| Sürüm | Sonuç | Notlar |
|---|---|---|
| 1.13.11 | İki koşu, ikisi de 114 PASS, 0 FAIL, çıkış 0, 278 sn | Başarısız başlatma adımı 84 sn; toparlanma 5,9 sn; 4/4 iz, %0 kayıp; denetlenen iki durdurmada `exit requested, shutting down` |
| 1.13.6 | 114 PASS, 0 FAIL, çıkış 0, 269 sn | Başarısız başlatma adımı 75 sn (0 koduyla çıkış, yeniden başlatma yok); gerisi aynı |

Süre artışı (158 → ~278 sn) yeni başarısız başlatma adımından (~85 sn bekleme dahil) ve
taşınmış anahtar adımından gelir; on dakikanın çok altındadır.

### 1.5 Dördüncü tur: düşük önemli bulgular (2026-11-25)

Üçüncü turun bağımsız incelemesi ikinci tur bulgularından H, I ve J'yi tam kapanmamış saydı ve
16 düşük önemli bulgu doğruladı; bunların ikisi ikinci tur bulgularının kalan kısımlarıydı,
ikisi üçüncü turdan eskiydi. Önce üçüncü tur koduyla, sonra düzeltmeyle:

| Deneme | Düzeltmeden önce | Düzeltmeden sonra |
|---|---|---|
| Kurulu düğümde `powershell.exe -File Install-LiveKitService.ps1 -WhatIf` (VM, yükseltilmiş; yerelde yükseltilmemiş) | "The property 'Hash' cannot be found": `Get-FileHash` 5.1'de genel `WhatIfPreference`'a uyan bir betik işlevidir ve hiçbir şey döndürmez | Kuru çalıştırma tamamlanır, `present … (SHA-256 verified)`. `Get-LiveKit.ps1 -WhatIf` önbellekteki arşivle aynı hatayı veriyordu (yerel), artık doğruluyor. Yük testinin karması `-WhatIf` altında hiç çalışmaz |
| `sc.exe`/WinSW stderr'e bir satır yazıp 0 ile çıkar (yerel, betiğin kendi çağırma biçimi) | `ErrorActionPreference Stop` altında çalıştırma o satırla biter; `Stop-ServiceForChange` içindeyse kurtarma eylemleri kaldırılmış kalır | Yalnızca çıkış kodu sayılır. Durdurma kesilirse ya da kayıt silinemezse kurtarma eylemleri geri gelir (işlev düzeyinde sahte servisle denendi) |
| NetworkService düğümünde LocalSystem'e geçiş, güvenlik duvarı adımında hata, ardından `Restart-Service` (VM) | `livekit.yaml`'dan NETWORK SERVICE okuması alınmıştı: yeniden başlatma başarısız, `out.log`'da `open …\livekit.yaml: Access is denied.`, üç 7031 | Önceki hesap okumayı korur; yeniden başlatma 20 sn içinde yanıt verir, 7031 yok. Sonraki normal çalıştırma okumayı eski servis durunca kaldırır |
| Anahtar klasörü devralınabilir bir Deny girdisi taşıyor (yerel) | Kural dışı DACL: "this access control list is not in canonical form"; Users anahtarda açık girdi olarak kaldı | Önce kapatılır, sonra okuma verilir; Deny yerinde, geniş grup yok |
| Anahtar klasörü yalnızca Everyone'a tam denetim veriyor, LocalSystem (yerel) | DACL boş kaldı: SYSTEM de okuyamaz | SYSTEM ve Administrators tam denetim eklendi ve yazıldı |
| Varsayılan log klasöründe izinleri okunamayan bir dosya (VM) | Çıplak `UnauthorizedAccessException`, adım 4'te durdu | Dosyayı adıyla anan uyarı, kurulum tamamlandı |
| Sahibi çözülemeyen bir SID olan özel log klasörü (VM) | `IdentityNotMappedException`, adım 4'te durdu | SID'i anan uyarı, kurulum tamamlandı |
| Varsayılan log klasörü bir junction (VM) | Junction'ın DACL'si değişti, gösterdiği klasör açık kaldı, "inheritance off" yazıldı | Betik durur: "is a junction or symbolic link" |
| `Yanki\logs` LOCAL SERVICE'e ait (VM) | Uyarı yok | Uyarı; `acl` satırı yalnızca klasörün kendisini anlatır ve üst klasörlere güvenilmediğini söyler |
| Yük testi `-Layout 3X3`, 8 yayıncı / 2 abone (VM) | `lk` speaker çalıştırdı: abone başına 6/8, FAIL | `3x3` geçer: 8/8, PASS 16/16 |
| Kabul testi, `-InstallDir C:\LiveKitAlt` (VM) | Ön koşul FAIL (5 grubun 3'ü); test anahtarı Everyone ve Authenticated Users'a okunur, `livekit.yaml` (üretilen sır) Users'a okunur kaldı | Tam koşu geçti (aşağıda); test sonunda üç dosyayı da siler |
| Kabul testi ilk kurulumda başarısız (bozuk WinSW önbelleği, VM) | Test anahtarı beş gruba, `livekit.yaml` Users'a okunur kaldı | İkisi de silindi |

Durdurma denetimi artık kurulum betiğinin çalışan düğümü durdurduğu dört yerin dördünde
yapılır. Denenemeyenler: incelemenin önerdiği tetik (başka bir sürecin `wrapper.log`'u yazma
paylaşımı olmadan açık tutması) VM'de WinSW'nin stderr'e yazmasına yol açmadı, bu yüzden
stderr davranışı yerelde, aynı çağırma biçimiyle gösterildi; gerçek bir Ctrl+C yerine
işlev düzeyinde bir kesinti kullanıldı.

**Tam kabul koşuları** (son kod değişikliğinden sonra, her biri temiz sıfırlamadan):

| Koşu | Sonuç | Notlar |
|---|---|---|
| 1.13.11 | 116 PASS, 0 FAIL, çıkış 0, 278 sn | Dört durdurmanın dördünde `exit requested, shutting down`; başarısız başlatma adımı 84 sn |
| 1.13.6 | 116 PASS, 0 FAIL, çıkış 0, 269 sn | Başarısız başlatma adımı 76 sn; gerisi aynı |
| 1.13.11, `-InstallDir C:\LiveKitAlt` (Program Files dışında) | 116 PASS, 0 FAIL, çıkış 0, 278 sn | Ön koşul 5/5; test sonunda `livekit.yaml` ve iki anahtar kopyası silindi |

### 1.6 Beşinci tur: dördüncü turun dar denetimi (2026-11-25)

Dördüncü turun dar denetimi altı düşük önemli bulgu doğruladı; üçü dördüncü turun
getirdiği gerilemelerdi. Önce dördüncü tur koduyla, sonra düzeltmeyle:

| Deneme | Düzeltmeden önce | Düzeltmeden sonra |
|---|---|---|
| Başlatılamayan WinSW (geçerli olmayan ya da olmayan program), önceki bir yerel komut 0 ile çıkmış (yerel, betiğin çağırma biçimi) | Hata yalnızca basıldı, eski 0 döndü: `WinSW install` başarılı sayıldı | Çalıştırma "could not be started" ile biter; stderr'e yazıp 0 ile çıkan bir komut yine zararsız |
| `Get-LiveKit.ps1 -DownloadDir .\cache`, PowerShell konumu süreç dizininden farklı (yerel) | `OpenRead` süreç dizinine göre çözdü: "Could not find a part of the path" | Yol PowerShell'in yaptığı gibi çözülür; karma `Get-FileHash` ile aynı |
| `cert_file` ve `key_file` aynı PEM, NetworkService (yerel) | Taşınmış PEM'de okuma kapatmadan önce yazıldı ve kapatma sorusu beklerken 3 geniş grup açıktı; Deny taşıyan klasörde "not in canonical form", 3 geniş grup kaldı | Önce bütün anahtarlar kapatılır, sonra her dosyaya bir kez okuma verilir; iki durumda da sonunda 0 geniş grup |
| `Protect-PrivateKeyFile`, inceleyicilerin durum matrisi (VM, `powershell.exe`, yükseltilmiş) | Klasörden devralınan Deny ve anahtarda açık bir Allow: "not in canonical form", 3 geniş grup kaldı. Yalnızca Everyone'a açık ve sahibi LOCAL SERVICE olan anahtar: boşaltılmış DACL yazıldı, yeniden okuma başarısız oldu, anahtar boş DACL ile kaldı | Yeni DACL bellekte kurallı sırayla kurulur ve bir kez yazılır: sekiz durumun hepsi korumalı, kurallı, 0 geniş grup, SYSTEM ve Administrators okuyabiliyor |
| Test betiğinin STATUS başlığı | §1.4'ü gösteriyordu | Bu bölümü ve §1.5'i gösterir |

Matrisin sekiz durumu: yerinde oluşturulmuş ve beş gruba açık; eski DACL ile taşınmış; zaten
korumalı; salt okunur öznitelik; klasörden devralınan Deny ile anahtarda açık bir Allow;
yalnızca Everyone'a açık; aynısı, sahibi LOCAL SERVICE; sertifika ve anahtar aynı dosya.

Son kod değişikliğinden sonra, temiz sıfırlamadan tam kabul koşusu: LiveKit 1.13.11, 116 PASS,
0 FAIL, çıkış 0, 278 sn.

### 1.7 Altıncı tur: anahtarın girdileri saklandıkları gibi (2026-11-25)

Beşinci turun denetimi, `Protect-PrivateKeyFile`'ın tuttuğu girdileri `FileSystemAccessRule` ile
yeniden kurduğunu gösterdi: koşullu bir izin koşulsuz oluyor, reddetme ve izin maskelerinde
SYNCHRONIZE biti değişiyor, yalnızca SYNCHRONIZE taşıyan bir reddetme girdisi betiği
durduruyordu. İşlev artık yeni DACL'yi güvenlik tanımlayıcısında saklanan girdilerden kurar:
geniş grupların izin girdileri (koşullu olanlar da) düşer, kalanlar bayt bayt kopyalanır (yalnızca
devralındı bayrağı silinir), reddetme girdileri öne alınır, gerekirse SYSTEM ve Administrators
eklenir, tek yazma. İnceleyicinin 21 durumluk matrisi, ikinci okuyucunun dokuz durumu (yerel,
`powershell.exe`) ve §1.6'nın sekiz durumu (VM): her durumda korumalı, kurallı, 0 geniş girdi;
tutulan her girdinin türü, maskesi ve koşulu öncekiyle bayt bayt aynı. Tek istisna yazma yolunun
kendisinden: aynı tür, hesap ve bayraklı düz girdiler maskelerinin birleşimiyle tek girdi olur
(bir durumda, `FullControl` ve `Modify` taşıyan aynı hesabın girdileri), bu aynı hakları verir.
Son kod değişikliğinden sonra tam kabul koşusu: LiveKit 1.13.11, 116 PASS, 0 FAIL, çıkış 0, 278 sn.

### 1.8 Yedinci tur: anahtar işlevinin kenar durumları (2026-11-25)

Altıncı turun son denetimi yaklaşık 75 DACL durumunu Win32 üzerinden yazıp okudu ve altı bulgu
doğruladı. Düzeltildi: hiç DACL'si olmayan anahtarda işlev hata verip anahtarı açık bırakıyordu
(altıncı turun gerilemesi; artık kapatılır ve `no DACL (everyone had full control) replaced`
yazılır); gizli bir anahtar dosyası `Get-Item`'da bulunamıyordu (üç işlevde `-Force`);
bilinmeyen türde bir girdi ya da 0x20 bayrağı yazmayı kural dışı sayıp durduruyordu (koruma biti
artık yüklenen tanımlayıcıda taşınır, bayrak PowerShell'in enum denetiminden geçmeden silinir);
bir nesne türü adlandıran nesne girdisi SYSTEM ve Administrators'ın okuması sayılıyordu. §1.7'deki
"tek istisna" cümlesi eksikti: yazma yolu birleştirmenin yanında bir dosyada etkisi olmayan
girdileri ve bayrak bitlerini de geri yazmaz; işlev açıklaması ve yardım metni bunu söyler.
Kabul edilen sınır: .NET'in değiştiremediği bir girdi (bilinmeyen tür) taşıyan anahtara servis
hesabının okuması eklenemez; betik dosyayı adıyla anan bir hatayla durur, anahtar kapalı kalır.
Bilinen ve bırakılan bir sınır daha: bileşik (compound, iki SID'li) bir girdi taşıyan anahtarın
izinlerini .NET okuyamaz; işlev dosyayı adıyla anmayan bir .NET hatasıyla durur ve anahtar
olduğu gibi kalır (dosyalarda görülmesi beklenmeyen bir girdi türü).
İnceleyicinin yaklaşık 75 durumu, altıncı turun 21 durumu, ikinci okuyucunun 9 durumu ve VM'deki
8 durum son koda karşı yeniden koşuldu. Kapanan anahtarların hepsi korumalı, önce-deny sıralı ve
geniş grup girdisiz bitti; tutulan girdiler yukarıda sayılan yazma yolu değişiklikleri dışında
bayt düzeyinde aynı kaldı. Bitmeyenler: Windows'un kabul etmediği iki girdi türü hiç kurulamadı,
bilinmeyen türde girdi taşıyan anahtarlar kapandı ama okuma izni eklenemedi (yukarıdaki kabul
edilen sınır) ve bileşik girdili anahtar okunamadı. Sembolik bağ durumu, gereken ayrıcalık
olmadığı için koşulamadı.
Son kod değişikliğinden sonra tam kabul koşusu: LiveKit 1.13.11, 116 PASS, 0 FAIL, çıkış 0, 278 sn.

### 1.9 Sekizinci tur: LiveKit 1.14.0, TURN/TLS 443'te, webhook'lar (2026-12-14)

**Bu da bir işlev denetimidir, Spike A ölçümü değildir** (yük ölçümü §4'tedir). Koşullar: medya düğümü
yine 2 vCPU / 4 GB'lık Windows Server 2025 laboratuvar VM'i (etki alanı üyesi, özel bir düğüm adresi); istemci
ayrı bir laboratuvar VM'i (Windows Server 2025, 4 vCPU / 6 GB, ekranında kimse yok), kurulu Edge 159.0.4402.55
başsız, sahte kamera ve mikrofonla, oturum 0'da PowerShell Direct ile sürüldü; sayfa `livekit-client` 2.26.3'ün
(npm'deki bütünlük özeti doğrulandı) etrafında birkaç satırdı ve istemcinin loopback'inden sunuldu. Sinyalleşme bu
turda vekilsiz, düğümün 7880'ine doğrudan gitti (vekil M5'in kodudur). LiveKit 1.14.0, `lk` 2.18.6 ve WinSW 2.12.0
geliştirme makinesine indirildi, özetleri üreticinin `checksums.txt`'iyle (WinSW için betikteki sabit özetle)
karşılaştırıldı ve VM'e kopyalandı; düğüm internete çıkmadı (`Get-LiveKit.ps1 -SourceDir`). TURN sertifikası
laboratuvarda betikle bellekte üretilen bir sınama kökünden geldi (kökün özel anahtarı hiç diske yazılmadı); kök
yalnız koşu süresince istemcinin makine deposundaki güvenilen köklerdeydi. Ham günlükler depo dışındadır.

**1.14.0 neyi değiştirdi (sürüm notları, #5335'in açıklaması ve `v1.14.0` etiketindeki kaynak).** M5'in yazacağı
şeylere dokunanlar:

| Değişiklik | Kimi ilgilendirir | Ne yapılır |
|---|---|---|
| `/rtc`'de `publish=<sonek>` parametresi reddedilir (400); kimlik yalnız belirteçten gelir | vekil, istemci | Vekil sorguya parametre eklemez; istemci kitaplığı bunu göndermez. Bir şey gerekmez |
| Veri blobu saklamak `canUpdateOwnMetadata` izni ister | belirteç | Yankı blob kullanmaz; belirteç bu izni açıkça `false` yazar (yazılmayan izin verilmiş sayılır, T5) |
| Odaya bağlı belirteç ajan kaydı yapamaz; `UpdateParticipant` ajan iznini veremez | belirteç, oda hizmeti | Ajan yok; bir şey gerekmez |
| `AddTrack` iz türüyle uyuşmayan kaynağı reddeder | istemci | Kamera `CAMERA`, mikrofon `MICROPHONE`, ekran `SCREEN_SHARE` (ve sesi) olarak yayımlanır; kitaplık zaten böyle yapar |
| Oda güncellemelerinde, `ListRooms`'ta ve webhook'larda `NumParticipants`/`NumPublishers` gizli katılımcıyı saymaz | mutabakat | Gizli katılımcı yok. Ayrıca: webhook'taki sayı güvenilir değildir (aşağıda), mutabakat `ListParticipants`'a bakar |
| Webhook isteği deneme başına 10 sn'de zaman aşımına uğrar, alıcının `Retry-After`'ı sınırlanır | webhook ucu | Uç 10 sn'den çok önce yanıt verir; işi kuyruğa bırakıp hemen 2xx döner |
| İstek, sinyal iletisi ve SDP boyutlarına sınır | vekil, istemci | Sınırlar SDK'nın gönderdiğinin çok üstünde; vekil kendi sınırını daha küçük koymaz |
| Oda adı, kimlik ve ad en çok 256, üstveri 512 KiB, öznitelikler 64 KiB (`limit.*` varsayılanları); belirteçteki oda yapılandırması sınırı aşarsa katılım 400 | sözleşme, belirteç | Oda adı (arama kimliği) ve kimlik (kullanıcı kimliği) bu sınırların çok altında; belirtece oda yapılandırması konmaz |
| `lk.` öznitelikleri kendi sınırına sayılır (`limit.max_lk_attributes_size` 2048) | — | Yok |
| `turn.per_user_relay_allocation_limit` 12'den 24'e çıktı ve artık kimlik başınadır (yeniden katılımlar aynı kotayı kullanır); yeni `turn.per_allocation_permission_limit` 32 | işletim | Aktarım aralığı boyutu şablonun yorumunda; başka bir şey gerekmez (düğümün günlüğünde iki değer de görüldü) |
| **Belirteç iptal listesi** (#4344): `token_revocation.enabled` (varsayılan kapalı) iken `RemoveParticipant` o kimliğin o odadaki eski belirteçlerini geçersiz kılar; Redis yokken liste sürecin belleğindedir | belirteç, oda hizmeti, T5 | Şablonda açık. Yankı çıkarırken `revoke_token_ts`'yi doldurur (aşağıdaki 60 sn boşluğu yüzünden). Liste yeniden başlatmada kaybolur: T5'in sunucu engeli kalır |
| İstemci katılımda tercih ettiği aday protokolünü (udp/tcp/tls) söyleyebilir (#5267) | istemci | İsteğe bağlı; TURN/TLS'e düşen istemcinin bir sonraki katılımını hızlandırabilir (sınanmadı) |
| `node_stats.host_cpu` (#5095) | düğüm seçimi | `/proc/stat` okur, yalnız Linux; Windows'ta düğüm yine `CPU monitoring unsupported` yazar (görüldü). T6 değişmez |
| İstemci adresi `X-Forwarded-For`'un ilk girdisinden alınır (#5091) | vekil | Vekil istemcinin gönderdiği başlığı aktarmaz, kendisininkini yazar (T7) |
| Temiz kapanışta kuyruktaki webhook'lar gönderilir (#5090) | webhook | Yalnız odalar o anda kapanabiliyorsa; bağlı katılımcı varken kapanış 30 sn'de öldürülür ve gönderilmez (aşağıda) |
| Yenilenen belirteç katılım belirtecinin API anahtarıyla imzalanır (#5088) | anahtar değişimi | Birden çok anahtarla değişim mümkündür (`docs/operations.md` 4.2) |
| DTLS 1.3, X25519MLKEM768 | istemci | Edge 159 ile medya kuruldu; bir şey gerekmez |
| Sinyal yolları: `/rtc`, `/rtc/validate`, `/rtc/v1`, `/rtc/v1/validate` (`pkg/service/rtcservice.go`) | vekil | Vekilin adıyla sayacağı yollar bunlardır |
| Başlangıç hatasında çıkış kodu 1 (1.13.10'dan beri, değişmedi) | kurulum betiği | Başarısız başlatma adımı 1.13.11'deki gibi işledi: 7031, kurtarma merdiveni betikçe bitirildi |

Notlardaki öteki maddeler (ajan, ingress, WHIP, SIP, Prometheus, iç hata düzeltmeleri) M5'in kullandığı yollara
dokunmaz. Sürüm notları ile kaynak arasında çelişki görülmedi.

**Kabul koşusu (`Test-LiveKitInstall.ps1`, 1.14.0).** Betikler depodaki halleriyle, düğümde yükseltilmiş Windows
PowerShell 5.1'de, bir yöneticinin çalıştıracağı gibi koşuldu. Üç tam koşu, üçü de temiz düğümde:

| Koşu | Sonuç | Notlar |
|---|---|---|
| 1 (şablon `allow_restricted_peer_cidrs`'siz) | PASS, çıkış 0, 289 sn | Çıktının yalnız son 60 satırı saklandı; o yüzden 2. koşu yapıldı |
| 2 (aynı kod) | 117 PASS, 0 FAIL, çıkış 0, 288 sn | Tam çıktı saklandı |
| 3 (`97bc95ec`, son şablon) | 117 PASS, 0 FAIL, çıkış 0, 290 sn | Tam çıktı saklandı |

1.13.11'e göre bir denetim fazladır (5349 kuralının kaldırılması). Ayrıntılar (2. ve 3. koşu aynı): ikinci
`Get-LiveKit.ps1` "current" dedi; başarısız başlatma 85 sn'de "did not stay up ... no restart pending" ile bitti,
`out.log` eksik sertifikayı andı, 35 sn boyunca 7031/7034 olmadı (koşu sırasında 1.14.0 da 1 koduyla çıktı ve SCM
7031 yazdı: davranış 1.13.11'inki); LocalSystem kurulumunda servis Gecikmeli Otomatik, kurtarma 5/10/30 sn, sıfırlama
86400 sn, `livekit-server.exe` yüksek öncelikte, TCP 7880/7881/443 ve UDP 3478/7882 LiveKit'te, altı kural; eski
5349 kuralı kurulumca kaldırıldı; çalışırken ikinci kurulum, iki hesap değişikliği ve `-Remove`'un dördünde de
`exit requested, shutting down`; süreç öldürülünce 5,9 sn ve 6,0 sn'de geri geldi; 1 yayıncı / 4 abone 30 sn: 4/4 iz,
abone başına 1,3 Mbps, %0 kayıp; olmayan odaya negatif deneme FAIL ile 1; NetworkService'e geçişte aynı süreç 45 sn
ayakta, 7031 yok, `.NET Runtime` hatası yok; LocalSystem'e dönüşte NETWORK SERVICE için girdi kalmadı.

**Dolu düğümde temiz durdurma (kabul testinin görmediği).** Bağlı bir katılımcı varken `Stop-Service LiveKit`
30,1 sn sürdü. LiveKit Ctrl+C'yi aldı (`exit requested, shutting down`), katılımcıyı çıkarmadı, beş saniyede bir
`waiting for participants to exit` yazdı ve WinSW onu `stoptimeout` (30 sn) dolunca öldürdü (`Stopping process`).
Katılımcıya ayrılma nedeni gitmedi; o odanın `participant_left` ve `room_finished` webhook'ları gönderilmedi.
"Boşaltma" bu sürümde "katılımcıların kendiliğinden ayrılmasını 30 sn beklemek" demektir; boş bir düğümde durdurma
anında biter (§1.4). M0'ın "boşaltır ve 0 ile çıkar" cümlesi yalnız boş düğüm için doğrudur.

**TURN/TLS 443'te.** Düğümün 443'ünde koşudan önce hiçbir şey dinlemiyordu (IIS yalnız 80'deydi; `http.sys`'te 443
bağlaması yoktu); ikinci adres gerekmedi. LiveKit 443'te dinledi (`turn.portTLS: 443` günlükte). Bulunanlar:

| Deneme | Sonuç |
|---|---|
| İstemci VM'den 443'e TLS el sıkışması, kök güvenilmezken | TLS 1.3, sertifika düğümün adıyla; Windows: `RemoteCertificateChainErrors` (`PartialChain`) |
| Aynısı, kök güvenilen köklerdeyken | `SslPolicyErrors=None`, zincir sunucu ← sınama kökü |
| Yalnız aktarmaya zorlanmış katılımcı (`iceTransportPolicy: relay`, sunucuda UDP TURN kapalı), şablonun ilk hali | TURN/TLS adayı oluştu (TLS el sıkışması ve tahsis başarılı) ama ICE "checking"den hemen "disconnected"a düştü; 15 sn'de `could not establish pc connection`. Sebep kaynakta: gömülü TURN özel, loopback ve bağlantı-yerel adreslere aktarmayı reddeder (`isRestrictedPeerIP`, 1.13.11'de var, 1.13.6'da yoktu); SFU'nun adresi özeldir. **Bu, kurum içi her kurulumda TURN'ün hiç çalışmaması demektir** |
| Aynısı, `turn.allow_restricted_peer_cidrs: ["<node_ip>/32"]` ile | Katıldı: bağlanma 3256 ms; seçilen aday çifti yerelde `relay`, `relayProtocol: "tls"`, `url: "turns:<turn.domain>:443?transport=tcp"`, uzakta SFU'nun `host` UDP 7882'si (tarayıcının `getStats()`'ı); ikinci katılımcıyla iki yönde medya (15 sn'de 303 ve 305 kare çözüldü, kayıp 0) |
| Aynısı, kök istemcinin güvenilen köklerinden çıkarılınca | Aday hiç oluşmadı: `icecandidateerror` 701 "Failed to establish connection" (`turns:...:443`); katılım 15 sn'de başarısız. **Edge TURN/TLS sertifikasını Windows'un makine deposuna karşı denetler** |
| Aktarmaya zorlanmadan, istemcide Edge'den düğüme bütün UDP kapalı (`Yanki lab:` giden kuralı), sunucuda UDP TURN açık | İstemci kendiliğinden ICE/TCP'ye geçti: aday çifti yerelde `prflx` TCP, uzakta 7881; bağlanma 255 ms ve 218 ms |
| Aynısı, 7881 de kapalı | İstemci kendiliğinden TURN/TLS'e geçti: `relay`, `relayProtocol: "tls"`, 443; bağlanma 3176 ms ve 3149 ms; ilk görüntü karesi bağlanmadan 0,1–0,2 sn sonra |

**7. çıkış satırı bu laboratuvarda karşılanmadı** (işlev denetimi; satırın ölçümü `m5-lab`'ındır): yukarıdaki tablonun TURN/TLS'li üç katılımının üçü de 3 sn'yi aştı (3149, 3176 ve 3256 ms) ve her
birinde sürenin yaklaşık 3,06 sn'si aktarma adayı gelene kadar geçti; bu aralık, sunucuda UDP TURN kapalıyken
aktarmaya zorlanan katılımda da aynıydı. **Sebebi bilinmiyor.** Aynı istemcide Edge'in bir adı çözmesi IP'ye göre
5 sn'den uzun sürdü (başsız `--dump-dom`, adla 6,4 sn, IP ile 1,1 sn; vekil algılamasını ve async DNS'i kapatmak
değiştirmedi), Windows'un çözücüsü aynı adı 4 ms'de çözdü; ama 5 sn'yi aşan bu fark sabit 3,06 sn'lik aralığa uymaz
ve ad çözümü sebep olarak gösterilmedi. Aday toplama ya da LiveKit'in TURN/TLS tahsisi de olabilir; öyleyse satır bu
laboratuvara özgü değildir, her istemcide kaçar. Gereken ölçüm (`m5-spike-a`, `m5-lab`): katılım süresini ad
çözümüne, TURN/TLS el sıkışmasına ve tahsise ayırmak (`getStats()`'ın aday zaman damgaları ve istemcinin ICE aday
olayları), `turn.domain` adıyla ve bir `hosts` girdisiyle ayrı ayrı. Planın bu riski nasıl taşıyacağı liderin
kararıdır. Ayrıca: sunucuda UDP TURN kapalıyken LiveKit
istemciye kendi STUN adresi yerine genel STUN sunucularını (`stun.l.google.com`, `global.stun.twilio.com`) verdi;
kurum içi ağda bunlar ulaşılmazdır, UDP TURN açık kalmalıdır (şablondaki gibi). Sertifika dosyası değiştirilip
servis yeniden başlatılmadan yapılan el sıkışması eski sertifikayı gösterdi, yeniden başlatmadan sonra yenisini:
**yeni sertifika ancak yeniden başlatmayla geçerli olur.**

**Webhook'lar.** Blok açık ve düğümün loopback'inde dinleyen küçük bir alıcıya yöneltilmişti (alıcı her isteği
kendisi doğruladı ve kaydetti; 159 istek):

- **Kimlik doğrulama (gözlendi, 159 isteğin hepsinde aynı):** `POST`, `Content-Type: application/webhook+json`,
  `User-Agent: LiveKit`; `Authorization` başlığı **"Bearer" öneki olmadan** yalın bir JWT'dir: `{"alg":"HS256","typ":"JWT"}`,
  iddiaları `iss` (API anahtarı), `nbf`, `iat`, `exp` (geçerlilik 300 sn) ve `sha256`. İmza `webhook.api_key`'in
  sırrıyla HS256'dır; `sha256` iddiası **gövdenin ham baytlarının SHA-256'sının standart (URL güvenli olmayan, dolgulu)
  Base64'üdür**. Doğrulama: imzayı anahtarın sırrıyla denetle, gövdenin özetini hesapla, iddiayla karşılaştır, sonra
  JSON'u ayrıştır. Kaynak (`protocol/webhook/resource_url_notifier.go`) aynısını yazar.
- **Bir odanın ömrü** (iki katılımcı, ikisi de yayımladı, sonra ayrıldı): `room_started` (oda oluşturulunca),
  `participant_joined` ×2, `track_published` ×4 (ses, görüntü), `track_unpublished` ×2 ve `participant_left` (önce
  izler, sonra ayrılış; katılımcı başına), en son `room_finished` (`roomEndReason: ROOM_END_IDLE_TIMEOUT`). Olay ile
  varış arası yerelde ~10–50 ms (sayfanın bağlanma anı ile `participant_joined`'ın varışı aynı saatte 14 ms). Son
  katılımcı ayrıldıktan 15,6 sn sonra `room_finished` (`departure_timeout: 15`).
- **İki oda:** her odanın olayları kendi sırasıyla geldi, iki odanınkiler birbirine karıştı (oda başına ayrı kuyruk;
  kaynak da böyle). Odalar arasında sıra yoktur.
- **Alıcı kapalı (bağlantı reddi, bir dakika):** her olay 5 kez denendi (1+2+4+8 sn bekleme, toplam 15 sn) ve
  `giving up after 5 attempt(s)` ile bırakıldı; o odanın arkada bekleyen olayları 30 sn'yi aşınca `dropped webhook ...
  reason: age` ile atıldı. Odanın 8 olayının 8'i kayboldu; alıcı geri gelince hiçbiri yeniden gönderilmedi. Katılım
  etkilenmedi (bağlanma 124 ms).
- **Alıcı yavaş (12 sn'de yanıt, sınır 10 sn):** aynı olay (aynı `id`) 5 kez geldi (0, 12, 24, 37, 55. sn; alıcı tek
  iş parçacıklıydı, aralıklar 10 sn'lik zaman aşımı ile 1/2/4/8 sn'lik beklemenin toplamıdır), 65 sn sonra bırakıldı;
  odanın öteki 7 olayı yaşları yüzünden atıldı. **Aynı olay birden çok kez gelir: uç `id` ile yinelemeyi tanır.**
- **Gövde odanın TURN parolasını taşır** (`room.turnPassword`; `CreateRoom` yanıtı da). Uç gövdeyi günlüğe yazmaz.
- Webhook'taki `numParticipants` güvenilir değildir: iki katılımcılı odada birinin `participant_left`'i bir koşuda
  `1`, ötekinde `2` taşıdı.

Örnek biçimler (kısaltılmış; kimlikler, adlar ve parola yerine `…`):

```json
{"event":"room_started","room":{"sid":"RM_…","name":"…","emptyTimeout":60,"departureTimeout":15,"creationTime":"…","creationTimeMs":"…","turnPassword":"…","enabledCodecs":[…]},"id":"EV_…","createdAt":"…"}
{"event":"participant_joined","room":{…},"participant":{"sid":"PA_…","identity":"…","state":"ACTIVE","joinedAt":"…","joinedAtMs":"…","version":2,"permission":{"canSubscribe":true,"canPublish":true,"canPublishData":true},"attributes":{"lk.rtc.joinRequestTime":"…"},"clientProtocol":3},"id":"EV_…","createdAt":"…"}
{"event":"track_published","room":{"sid":"RM_…","name":"…"},"participant":{"sid":"PA_…","identity":"…"},"track":{"sid":"TR_…","type":"VIDEO","source":"CAMERA","width":1280,"height":720,"simulcast":true,"mimeType":"video/VP8","layers":[…]},"id":"EV_…","createdAt":"…"}
{"event":"participant_left","room":{…,"numParticipants":1,"numPublishers":1},"participant":{"sid":"PA_…","identity":"…","state":"DISCONNECTED","disconnectReason":"CLIENT_INITIATED",…},"id":"EV_…","createdAt":"…"}
{"event":"room_finished","room":{"sid":"RM_…","name":"…",…},"id":"EV_…","createdAt":"…","roomEndReason":"ROOM_END_IDLE_TIMEOUT"}
```

**M5'in koduna gereken üç davranış.**

| Soru | Gözlenen |
|---|---|
| (a) `RemoveParticipant` ile çıkarılan, elindeki belirteçle hemen dönebilir mi? | `token_revocation` kapalıyken **evet** (3 dk önce üretilmiş belirteçle 1 sn sonra katıldı). Açıkken ve çağrı `revoke_token_ts` taşımazken: 3 dk'lık belirteç `invalid token: revoked` ile reddedildi, ama **çıkarmadan 1–10 sn önce üretilen belirteçle katıldı** (iptal, kaynakta 60 sn'lik saat kayması payıyla yalnız `nbf`'si çıkarmadan 60 sn'den eski belirteçleri vurur). `revoke_token_ts` = şimdi ile ikisi de reddedildi; çıkarmadan 1 sn sonra üretilen belirteç kabul edildi (yeniden kabul mümkün); başka kimliğin eski belirteci etkilenmedi; odada olmayan bir kimlik için de çağrı `{}` döndü ve iptal işledi |
| (a) Sunucu belirteci yeniledikten sonra? | Sunucu bağlı istemcinin belirtecini 300 sn'de yeniledi (yenisi 600 sn geçerli). `revoke_token_ts` ile çıkarılınca hem ilk hem yenilenmiş belirteç reddedildi |
| (a) Kendi kurulumumuzda onu dışarıda tutan bir şey var mı? | Evet: 1.14.0'ın iptal listesi Redis'siz de çalışır. Ama servis yeniden başlayınca iptal edilen belirteç yine kabul edildi (liste bellekte). T5'in sunucu engeli gerekli kalır; iptal listesi ona ek bir kattır |
| (b) Aynı kimlikle ikinci bağlantı | İlk bağlantı `DUPLICATE_IDENTITY` ile düştü (istemci bunu `Disconnected` nedeni olarak görür); webhook sırası: eski katılımcının `participant_left` (`disconnectReason: DUPLICATE_IDENTITY`), **sonra** yenisinin `participant_joined`; iki olay ayrı katılımcı `sid`'leri taşır. Eşleştirme `sid` ile yapılmalıdır (T5) |
| (c) Herkesin ayrıldığı oda | Son ayrılıştan 15,3 sn sonra `room_finished` (`ROOM_END_IDLE_TIMEOUT`), 16,1 sn sonra `ListRooms`'ta yok. Hiç kimsenin katılmadığı oda `CreateRoom`'dan 60,0 sn sonra kapandı (`empty_timeout`) |
| (c) `DeleteRoom` bağlı katılımcıya | Katılımcı `ROOM_DELETED` nedeniyle düştü (8 ms içinde); webhook: `participant_left` (`ROOM_DELETED`) sonra `room_finished` |

**Kalanlar ve sınırlar.** Anahtar değişimi (iki anahtarla) laboratuvarda denenmedi, `docs/operations.md` 4.2'deki
yol kaynağa (#5088) ve yapılandırmanın yalnız başlarken okunmasına dayanır. Süresi dolmuş sertifika tarayıcıyla
denenmedi (Windows'un el sıkışmasındaki yargısı ve güvenilmeyen kökteki davranış yazılı). arm64 arşivi denenmedi
(özeti betikte sabittir). Sinyal vekili, YARP ve gerçek bir arama bu turun konusu değildi. Kabul koşularının üçü de
`Get-LiveKit.ps1 -SourceDir` ile koştu; çevrim içi yol (indirme ve iki özet denetimi) ayrıca geliştirme makinesinde,
betiğin açma ve kurma adımlarından önceki satırlarıyla (kurma adımı `livekit-server.exe --version`'ı çalıştırır;
LiveKit orada çalıştırılmaz) Windows PowerShell 5.1'de denendi: `checksums.txt` ve arşiv indirildi, arşivin özeti
hem `checksums.txt`'e hem sabitlenmiş değere uydu; ikinci koşu önbelleği kullandı; önbellekteki arşive bir bayt
eklenince betik `SHA-256 mismatch` ile durdu ve arşivi sildi. `Install-LiveKitService.ps1 -SourceDir` (WinSW'yi
klasörden alan yol, bu turdan sonra eklendi) yalnız `-WhatIf` ile denendi.

### 1.10 Dokuzuncu tur: TURN/TLS katılımındaki üç saniye (2026-12-14)

**Bu bir teşhistir, ölçüm değildir** (7. çıkış satırının kayıtlı ölçümü `m5-lab`'ındır). Soru: §1.9'da TURN/TLS ile her
katılımda aktarma adayından önce geçen sabit ~3,06 sn nereden geliyor.

**Koşullar ve adlı sapmalar.** §1.9'un laboratuvarı: medya düğümü 2 vCPU / 4 GB Windows Server 2025 VM'i, istemci ayrı bir
Windows Server 2025 VM'i (4 vCPU / 6 GB, ekranında kimse yok); Edge 159.0.4402.55 başsız, sahte kamera ve mikrofonla,
oturum 0'da PowerShell Direct ile sürüldü; sayfa `livekit-client` 2.26.3'ün etrafında birkaç satır, istemcinin
loopback'inden sunuldu. Her seri yeni profilli **tek bir** Edge sürecinde art arda on katılımdır (katılımlar arası 1,5 sn);
"katılım süresi" `room.connect()`'in sürdüğü zamandır, aday anları sayfanın `icecandidate` olaylarından ve seçilen yol
`getStats()`'tan okundu. Sinyalleşme vekilsiz, düğümün 7880'ine IP adresiyle gitti. LiveKit 1.14.0 depodaki betiklerle,
internetsiz düğüm gibi kuruldu (aşağıda); şablon doldurulurken **webhook bloğu çıkarıldı** (bu tur webhook'a bakmadı).
TURN sertifikası koşunun kendi sınama kökünden (kökün özel anahtarı diske hiç yazılmadı), kök yalnız koşu süresince
istemcinin makine deposundaydı. Kısıtlı ağ §1.9'daki gibi istemcide iki giden `Yanki lab:` kuralıdır (Edge'den düğüme
bütün UDP ve TCP 7881). **Laboratuvarın etki alanı `.local` ile bitiyor**; `turn.domain` düğümün o etki alanındaki adıydı.
Makineler geliştirme makinesinin üstündedir ve koşu sırasında orada başka bir paketin test koşusu sürüyordu: milisaniyeler
tanısaldır, satır kapatmaz.

**`Install-LiveKitService.ps1 -SourceDir` (ilk gerçek koşu).** Klasöre `docs/operations.md`'nin söylediği üç dosya
kondu (arşiv, `checksums.txt`, `WinSW-x64.exe`); `%TEMP%`'teki önbelleklerin hiçbiri yoktu. `Get-LiveKit.ps1 -SourceDir`
arşivi iki özete karşı denetleyip kurdu; `Install-LiveKitService.ps1 -SourceDir ... -NoStart` `source ... (SHA-256
verified)` ve `copied WinSW-x64.exe 2.12.0 (17.4 MB), SHA-256 verified` yazdı, şablonu kopyaladı, altı kuralı ve servisi
kurdu, başlatmadı; doldurulan kopyayla ikinci çalıştırma kurulu WinSW'yi denetledi (`present ... (SHA-256 verified)`) ve
servisi başlattı. Hiçbir şey indirilmedi (`winsw-download` önbelleği hiç oluşmadı). Kılavuzun anlattığı gibi işledi.
Bir not: `Get-LiveKit.ps1` `-SourceDir` ile de arşivi `%TEMP%\livekit-download\extract-1.14.0`'a açar ve orada bırakır
(betiğin `-DownloadDir`'i; yanlış değil, yalnız yer kaplar).

**1. Yeniden üretim (on katılım her biri).**

| Seri | Katılım: en kısa / ortanca / en uzun | Aktarma adayı (katılımın başından) | Seçilen yol |
|---|---|---|---|
| Kısıtsız (UDP) | 63 / 67 / 105 ms | — | yerel `host` UDP → düğüm `host` UDP |
| UDP ve 7881 kapalı | 3101 / 3159 / 3223 ms | 3076–3140 ms | `relay`, `relayProtocol: tls`, `turns:<ad>:443` |
| Aynısı, aktarma zorlanmış (`iceTransportPolicy: relay`) | 3092 / 3113 / 3147 ms | 3074–3123 ms | aynı |

Gecikme her katılımda vardı, aynı tarayıcı sürecindeki onuncu katılımda da: bir kerelik bir önbellek değildir.

**2. Bir yavaş katılımın zaman çizelgesi** (UDP ve 7881 kapalı, istemci VM'in saati; kaynaklar: sayfanın olayları,
Chromium'un `--log-net-log` net günlüğü, `--enable-logging --v=0 --vmodule=...` ile WebRTC günlüğü; düğümde Windows'un
kendi `pktmon`'uyla TCP 443 ve UDP 3478 yakalaması ve LiveKit'in `debug`/`pion_level: debug` günlüğü, ikinci bir katılımda):

| An | Adım | Nerede görüldü |
|---|---|---|
| 0 ms | Katılım başlar | sayfa |
| +46 ms | Sinyalleşme yanıtı: ICE sunucuları `turn:<node_ip>:3478?transport=udp` ve `turns:<ad>:443?transport=tcp` | sayfa (`setConfiguration`) |
| +55 ms | Yerel `host` UDP adayı | sayfa |
| +115 ms | UDP TURN tahsis isteği düğümün IP'sine (kural yüzünden gitmiyor; 0,27, 0,78, 1,80 sn sonra yeniden) **ve "Starting TURN host lookup for `<ad>`:443"** | WebRTC günlüğü |
| +178 ms | Yerel `host` TCP adayı; 7881'e ICE/TCP bağlantısını yerel güvenlik duvarı reddeder (`-138`) | sayfa, WebRTC günlüğü |
| +3118 ms | **"Failed to resolve address for `<ad>.`, errorcode: -105"**: ad aramasından tam 3,003 sn sonra, sonuçsuz | ağ hizmetinin günlüğü |
| +3117 ms | TURN soketi açılır; vekil kararı `DIRECT`, 0 ms | net günlüğü |
| +3117→3119 ms | Aynı ad Windows'un çözücüsüyle (`HOST_RESOLVER_SYSTEM_TASK`) 2 ms'de düğümün adresine çözülür; yalnız A sorgusu (`ipv6_available: false`) | net günlüğü |
| +3119 ms | TCP bağlantısı 443'e (<1 ms) | net günlüğü; ikinci katılımın düğümdeki yakalamasında da ilk SYN ad aramasının başarısızlığından ~3 ms sonra (iki makinenin ayrı saatleriyle), öncesinde 443'e ve 3478'e hiçbir paket yok |
| +3120→3122 ms | TLS 1.3 el sıkışması; sertifika denetimi 1 ms (`is_issued_by_known_root: false`, ağdan iptal ya da yetkili getirme yok) | net günlüğü |
| +3123 ms | TURN tahsisi (401, sonra başarı; gidiş-dönüş 0,3 ve 0,5 ms), izin, kanal | WebRTC günlüğü; düğümde pion `AllocateRequest`, `Listening on relay address` |
| +3124 ms | Aktarma adayı | sayfa |
| +3178 ms | ICE `connected`; katılım 3189 ms'de biter | sayfa |

Üç saniyenin tamamı tek bir adımdadır: TURN sunucusunun adını çözmek. Ondan sonrası birkaç milisaniyedir.

**3. Neden ve kanıtı.** Chromium tarayıcıdaki WebRTC'nin ad sorularını ağ hizmetinin P2P yöneticisine sorar; o, adın sonuna
nokta ekler ve **ad `.local.` ile bitiyorsa çözümü yalnız çok noktaya yayın DNS'ine (mDNS) yaptırır**
(`services/network/p2p/socket_manager.cc`, `DnsRequest::Resolve`: `HasLocalTld` ve `HostResolverSource::MULTICAST_DNS`;
`enable_mdns` sayfa tarafında `WebRtcHideLocalIpsWithMdns` özelliğinden gelir, `third_party/blink/renderer/platform/p2p/
host_address_request.cc`). Etki alanının DNS'inde kayıtlı bir ada mDNS'te kimse yanıt vermez; Chromium'un mDNS işlemi
**3 sn'de** zaman aşımına uğrar (`net/dns/mdns_client.cc`: `kTransactionTimeout = base::Seconds(3)`). WebRTC'nin
`TurnPort`'u TCP/TLS sunucusunun adı çözülemeyince soketi adla açar ("socket layer will resolve the hostname",
`p2p/base/turn_port.cc`, `ResolveTurnAddress`); ağ hizmeti adı bu kez olağan DNS ile 2 ms'de çözer. Bu yüzden katılım
başarılıdır ama her seferinde üç saniye geç. (Kaynaklar 2026-12-14'te chromium.googlesource.com ve
webrtc.googlesource.com'un `main` dalından okundu; Edge 159'un kaynağı ayrıca okunmadı, davranış günlükte aynıdır.) UDP TURN
etkilenmez: LiveKit onu istemciye IP adresiyle verir (`turn:<node_ip>:3478`).

Kaldırarak kanıt, her biri on katılım, sunucu ve ağ yukarıdaki gibi:

| Değişiklik | UDP ve 7881 kapalı | Aynısı, aktarma zorlanmış |
|---|---|---|
| Yok (yukarıdaki seriler) | 3101 / 3159 / 3223 ms | 3092 / 3113 / 3147 ms |
| Yalnız tarayıcıya `--disable-features=WebRtcHideLocalIpsWithMdns` | 164 / 166 / 202 ms; aday 71–120 ms | 114 / 117 / 149 ms; aday 74–122 ms |
| Yalnız LiveKit'te `turn.domain` = düğümün IP adresi (sertifikanın SAN'ında o adres de var; tarayıcıya dokunulmadı) | 165 / 166 / 260 ms; aday 71–182 ms | 114 / 116 / 154 ms; aday 71–118 ms |

İki değişiklik de üç saniyeyi on katılımın onunda götürdü; seçilen yol hep `relay` / `tls` idi (IP'li seride
`turns:<node_ip>:443`). Tek bir neden var; başka bir şey üç saniyeye katkı yapmıyor.

**Ayıklananlar ve kanıtları.**
- *Vekil ve otomatik vekil algılama*: istemci hesabının ayarında "ayarları otomatik algıla" açık (Internet Settings
  bayrağı `0x09`; WinHTTP doğrudan), ama TURN soketinin vekil kararı net günlüğünde `DIRECT`, 0 ms; tarayıcıya
  `--no-proxy-server` ile beş katılım: 3147 / 3163 / 3227 ms, değişmedi. Laboratuvar makinesinde ayar değiştirilmedi.
- *Windows'un ad çözümü*: aynı ad Chromium'un sistem çözücüsüyle 2 ms'de, PowerShell'in TLS denemesinde (bağlantı dahil)
  38–43 ms'de çözüldü.
- *IPv6*: istemcide yalnız bağlantı-yerel IPv6 var; Chromium yalnız A sordu (`ipv6_available: false`).
- *TCP ve TLS, sertifika denetimi*: bağlantı <1 ms, el sıkışması 2 ms, denetim 1 ms, ağdan getirme yok. Sınama
  sertifikasında CRL ya da AIA adresi yoktur: şirket yetkilisinin bu adresleri taşıyan sertifikası denenmedi.
- *LiveKit'in TURN'ü*: düğüme üç saniye boyunca 443'ten de 3478'den de hiçbir paket gelmedi (yakalama); ilk SYN'den
  tahsisin yanıtına kadar ~4 ms.
- *Genel STUN sunucuları ve öteki adaylar*: bu serilerde ICE sunucusu listesinde STUN yoktu (UDP TURN açık); kapalı UDP
  TURN'ün yeniden denemeleri TLS bağlantı noktasını bekletmiyor (aday tahsisten 1 ms sonra geliyor). Genel STUN
  sunucularının beklemesi yalnız UDP TURN açıkken (şablonun varsayılanı) ayıklandı: §1.9'un UDP TURN kapalı, STUN
  sunucuları listede olan yapılandırması bu turda yeniden koşulmadı. Onun da aynı ad aramasıyla açıklandığı bir
  çıkarımdır (aynı `.local` adı, aynı ~3,06 sn), gözlem değil.
- §1.9'daki "Edge adla açılan sayfayı 5 sn'den geç yüklüyor" gözlemi başka bir yoldur (sayfa yükleme); bu turda
  incelenmedi ve TURN'ün üç saniyesiyle ilgisi yok (TURN yolundaki olağan ad çözümü 2 ms).

**4. Laboratuvarın dışında ne demek.** Neden LiveKit'te değil, **Chromium'un davranışındadır** ve TURN adı `.local` ile
biten her kurulumda Edge'i etkiler (ölçüldü); Chrome ve masaüstü uygulamasının WebView2'si aynı Chromium kodunu taşır,
ama ikisi de denenmedi: onlar için bu bir çıkarımdır.
Yalnız TURN/TLS'e düşen istemcide görünür: UDP ya da 7881 açıkken bağlantı o adayı beklemez. Bu laboratuvara özgü olan,
etki alanının `.local` ile bitmesidir; etki alanı `.local` ile biten bir şirkette medya düğümüne o etki alanında bir ad
vermek ilk akla gelen yoldur ve aynı üç saniyeyi getirir. Kaç şirketin böyle olduğunu bu laboratuvar söylemez. Yöneticinin yapacağı (`docs/operations.md`'ye yazıldı): `turn.domain` `.local` ile bitmeyen bir DNS
bölgesinde, `node_ip`'e çözülen bir ad olsun ve sertifika o adla alınsın; başka yol yoksa `turn.domain` düğümün IP adresi
olabilir, o zaman sertifikanın SAN'ında o adres bulunmalıdır. Neden giderilince bu laboratuvarda TURN/TLS ile katılım
ortanca 166 ms, en uzun 260 ms (IP'li seri, tarayıcıya dokunulmadan; on katılım); aynı istemcinin UDP ile katılımı ortanca
67 ms, en uzun 105 ms. Sinyalleşme bu sayılarda vekilden geçmedi; 7. satırın ölçümü vekil ve adla `m5-lab`'ındır.
Laboratuvarda DNS kaydı açılamadığı için `m5-lab` orada `turn.domain`'i IP adresi ve SAN'ında o adres olan sertifikayla
kurmalıdır, yoksa aynı üç saniyeyi ölçer.

**Laboratuvarda kalanlar.** Koşunun bütün izleri kaldırıldı ve denetlendi (`Yanki lab:` kuralları, LiveKit servisi,
kuralları, klasörleri ve önbellekleri, çalışma klasörleri, iki sınama kökü, istemcideki araç klasörü, Chromium'un
günlükleri ve yakalama dosyası; `pktmon` süzgeçleri koşudan önceki gibi boş). Aynı girişte, liderin 2026-12-14 kararıyla,
M4'ün ilk paylaşım denemelerinin (2026-12-08 düğüm, 2026-12-09 SQL makinesi) iki makineye eklettiği üç "File Server Remote
Management" kuralı kayıtla birebir uyduğu için kaldırıldı; aynı denemelerin paylaşım kurallarındaki öteki değişiklikleri
kayıtla karşılaştırılamadı (kuralların adları kayıttan sonra, kaydı olmayan bir anda değişti) ve yerinde bırakıldı. Ham
günlükler depo dışındadır.

### 1.11 Onuncu tur: yük ölçümü laboratuvarda — geçici (2026-12-14)

**Bu, Spike A'nın laboratuvardaki ölçümüdür ve geçicidir** (M5 planı K1): "Windows zorlanıyor mu" sorusunu yanıtlar, "bir
sunucu kaç toplantı taşır" sorusunu yanıtlamaz. Gerçek sunucu donanımındaki ölçüm M7'den önce yapılır; özet ve hüküm §4'te.

**Koşullar.**
- Medya düğümü: geliştirme makinesinin üstünde 8 işlemcili, 16 GB'lık bir sanal makine (Windows Server 2025, etki alanı
  üyesi, statik bellek), üzerinde LiveKit'ten başka bizim hiçbir şeyimiz yok. Yük üreteci aynı ana bilgisayarda ikinci bir
  sanal makine (4 işlemci, 6 GB, Windows Server 2025); ikisi aynı sanal anahtarda, aralarında fiziksel ağ kartı yok.
  Fiziksel makine (32 mantıksal işlemci) başka paketlerin işleriyle paylaşılır: her koşu, makinenin test süitleri ve yük
  koşuları için tutulan bayrağını tutarken koştu (o sırada başka süit ya da yük koşusu yoktu), ama ana bilgisayarın öteki
  işleri sürüyordu; o yüzden fiziksel makinenin yükü (hipervizörün mantıksal işlemci sayaçları) her koşuda ölçüldü.
- LiveKit 1.14.0, kabul edilmiş kurulumla: depodaki betikler, internetsiz düğüm gibi `-SourceDir` (arşiv ve `lk` 2.18.6
  geliştirme makinesine indirildi, özetleri üreticinin `checksums.txt`'ine karşı doğrulandı, sanal makinelere kopyalandı),
  servis LocalSystem, şablonun doldurulmuş kopyası. Adlı sapmalar: webhook bloğu çıkarıldı (koşuda Yankı düğümü yok);
  `turn.domain` düğümün adresi, sertifikanın SAN'ında o adres (laboratuvarın etki alanı `.local` ile biter, §1.10).
- Ölçüm: `Invoke-LiveKitLoadTest.ps1` üreteçte, Windows PowerShell 5.1'de, belgenin profiliyle: 8 görüntü yayıncısı, 100
  abone, `-Layout 3x3`, 10 dakika; sinyalleşme düğümün 7880'ine adresle. `lk` yayıncıları simulcast yayımlar, H.264 ve VP8
  dönüşümlü, "high" çözünürlük; 3x3'te her abone sekiz izin orta katmanını ister (`lk` kaynağı,
  `pkg/loadtester/loadtester.go`). Abonenin kaybı `lk`'nın RTP sıra boşluklarından sayılır: üretecin kendi düşürdüğü paket
  de kayıp görünür; o yüzden üretecin işlemcisi ve UDP alma hataları da ölçüldü.
- Sayaçlar, 5 sn'de bir: betiğin kendi CSV'si (düğüm, üreteçten uzaktan `Get-Counter`; 1. ölçüt bundan okunur); ayrıca
  düğümde ve üreteçte yerel bir örnekleyici (toplam ve süreç işlemcisi, çalışma kümesi, ağ, UDP datagramları ve alma
  hataları, ağ kartı düşürmeleri) ve geliştirme makinesinde hipervizör sayaçları. "Kararlı" = düğümün gönderdiği hızın
  90. yüzdeliğinin yarısını aştığı örnekler (katılımdan sonraki on dakika). Her koşudan sonra düğümün System ve
  Application günlüklerinde uyarı ve üstü olaylar ve LiveKit'in kendi `warn`/`error` satırları okundu.
- İki yapılandırma (planın T8'i): `rtc.udp_port: 7882` (tek port, tek UDP kanalı) ve `rtc.udp_port: "7882-7889"`
  (işlemci sayısı kadar port: LiveKit işlemci başına bir UDP kanalı açar, `mediatransportutil` `rtcconfig`). Sıra tek,
  aralık, tek, aralık; her değişiklikte `Install-LiveKitService.ps1` yeniden çalıştırıldı (servisi yeniden kurdu ve medya
  kuralını `livekit.yaml`'daki portlara göre açtı, aşağıda).

**Koşular** (UTC başlangıç; dört koşuda da betiğin bütün denetimleri PASS, çıkış 0, 626–628 sn):

| | 1: tek port | 2: aralık | 3: tek port | 4: aralık |
|---|---|---|---|---|
| Başlangıç | 19:37:48 | 20:06:59 | 20:44:40 | 21:11:07 |
| Katılım (`lk`) | 108/108, hata 0 | 108/108, hata 0 | 108/108, hata 0 | 108/108, hata 0 |
| Alınan izler | 800/800 | 800/800 | 800/800 | 800/800 |
| Kayıp: toplam / en kötü abone | 3 paket (%0) / %0,001 | 0 / %0 | 0 / %0 | 0 / %0 |
| Abonelerin aldığı toplam bit hızı (`lk`) | 432,8 Mbps | 433,3 Mbps | 433,2 Mbps | 433,3 Mbps |
| Düğüm toplam CPU, betiğin CSV'si: ortalama / **tepe** | 15,2 / **22,7** % | 6,4 / **18,0** % | 15,6 / **21,7** % | 6,9 / **12,2** % |
| Düğüm toplam CPU, yerel örnekleyici: kararlı ortalama / tepe | 16,4 / 43 % | 7,4 / 21 % | 16,9 / 32 % | 8,1 / 22 % |
| `livekit-server` CPU, bir çekirdeğin yüzdesi (betik): ortalama / tepe | 100,2 / 156,3 | 34,6 / 85,9 | 101,7 / 146,1 | 39,1 / 78,9 |
| `livekit-server` özel çalışma kümesi, tepe | 700 MB | 682 MB | 661 MB | 664 MB |
| Düğümün ağ çıkışı (betik, Mbit = 2^20 bit): ortalama / tepe | 441,8 / 591,0 | 436,9 / 546,7 | 440,1 / 550,4 | 438,7 / 554,6 |
| Düğümün gönderdiği UDP datagramı/sn, kararlı ortalama | 52.488 | 51.920 | 52.651 | 51.746 |
| UDP alma hatası ve ağ kartı düşürmesi (düğüm ve üreteç) | 0 | 0 | 0 | 0 |
| Üreteç toplam CPU (yerel): kararlı ortalama / tepe | 39,6 / 67 % | 23,1 / 46 % | 37,7 / 58 % | 19,0 / 33 % |
| Üreteçte `lk` CPU, bir çekirdeğin yüzdesi, kararlı ortalama | 115 | 58 | 113 | 55 |
| Fiziksel makine (hipervizör): kararlı ortalama / tepe | 23,8 / 92 % | 16,1 / 97 % | 21,9 / 43 % | 12,4 / 22 % |
| Düğümün olay günlüğü, uyarı ve üstü, koşu penceresinde | 0 | 0 | 0 | 0 |
| LiveKit `warn`/`error` satırları | 102 | 98 | 78 | 111 |

Okunuşu:
- **Dört ölçütün üçü dört koşuda da karşılandı**: tepe CPU %22,7'yi geçmedi (eşik %60), en kötü abonenin kaybı %0,001
  (eşik %1), 108 katılımcının hepsi girdi ve her abone sekiz izin sekizini aldı. 4. ölçüt aşağıda.
- **Sınır ne düğüm ne üreteçti.** Düğümün sekiz işlemcisi ortalama %7–17 kullanıldı; üretecin dört işlemcisi en çok %70'te (betiğin
  `GeneratorCpuPercent` sütunu, 3. koşu; sütun yalnız 3. ve 4. koşuda vardı; yerel örnekleyicinin tepesi %67, 1. koşu),
  UDP alma hatası ve ağ kartı düşürmesi iki tarafta da sıfır. Profil yarılamaya gerek kalmadan taşındı; ama bu profil bu
  düğümü zorlamadı, düğümün sınırı bu koşulardan okunamaz.
- **Tek port Windows'ta pahalıdır.** Aynı trafiği (aynı bit hızı, aynı datagram sayısı) tek portla gönderirken
  `livekit-server` bir çekirdeğin ~%100'ünü, sekiz portla ~%35–39'unu harcadı; düğümün toplam işlemcisi %15–17'ye karşı
  %7–8. Fark iki tekrarda da aynı yöndeydi ve büyüklüğü tuttu. Üreteçteki `lk`'nın işlemcisi de tek port koşularında
  iki katıydı (115'e karşı 58); bunun nedeni bu koşulardan çıkmıyor (fiziksel makinenin yükü de tek port koşularında
  biraz yüksekti, 22–24'e karşı 12–16), ama düğümdeki fark iki tekrarda da aynı. Karar: **şablon ve işletim belgesi
  aralık önerir**, en az düğümün işlemci sayısı kadar port (üreticinin önerisi de budur): şablonda `"7882-7897"` (§2'deki 16
  işlemcili düğüm için; LiveKit işlemci sayısından fazlasını açmaz). Tek port planda (plan-v1) yazılı olandı; yük altında
  ödenen bedeli bu ölçümle görüldü.
- Tepeler: 1. koşuda yerel örnekleyici düğümde bir kez %43 gördü (19:47:48, koşunun son 30 sn'si); aynı anda fiziksel
  makine %92'deydi, bizim iki sanal makinemizin sanal işlemcileri ise ortalama %31 ve %58'de: yükün bir kısmı makinenin
  başka işleriydi. Betiğin aynı koşudaki tepesi %22,7. 2. koşudaki fiziksel %97 de bizim değildi (aynı anda düğümün sanal
  işlemcileri %9, üretecinkiler %22, ana bilgisayarın kendi bölümü bir örnek önce %97); düğümün tepesi o koşuda %18–21.
  Sanal makine işlemcisi paylaşılan fiziksel işlemcilerde ölçüldüğü için bu tepeler tanısaldır.
- LiveKit'in `warn`/`error` satırlarının hepsi her koşunun son saniyesindedir ve tek türdür: gömülü TURN'ün "Failed to close
  conn: tls: failed to send closeNotify alert (but connection was closed anyway)"; `lk` katılımcıları çıkarken kapanan
  TURN/TLS bağlantıları başına bir satır. Koşu süresince hiçbir uyarı ya da hata yok. Düğümün olay günlüğünde koşu
  pencerelerinde hiçbir şey yok (oturumun tamamında yalnız sanal makinenin açılışına ait olaylar).
- Çalışma kümesi 108 katılımcıda ~620–700 MB'ta durdu; on dakikada büyüme eğilimi görülmedi (daha uzun koşu yapılmadı).

**Kısıtlı istemci (4. ölçüt).** İstemci sanal makinesinde, kurulu Edge 159.0.4402.55 başsız, sahte aygıtlarla ve sessiz,
sayfa `livekit-client` 2.26.3 (npm bütünlük özeti doğrulandı) ve istemcinin loopback'inden sunuldu; her seri yeni profilli
tek bir Edge sürecinde art arda katılımdır. Odada `lk`'nın bir yayıncısı ses ve simulcast görüntü yayımladı (`lk` aynı
makinede; kısıtlama kuralları yalnız Edge'i adlandırdığı için onun UDP'si açıktı). Kısıtlama koşunun kendi giden
`Yanki lab:` kurallarıdır (Edge'den düğüme bütün UDP; ikinci seride TCP 7881 de). Sinyalleşme vekilsiz, düğümün 7880'ine
adresle; `turn.domain` düğümün adresi. **Üç seri de tek port yapılandırmasında (`rtc.udp_port: 7882`) ve boş düğümde
koştu** (18:22–18:33 UTC, yük koşularından önce; ilk aralıklı yapılandırma 19:48'de): seçilen her çiftin uzak
ucu 7882 ya da 7881'dir, yük koşuları sırasında kısıtlı istemci çalışmadı. Aralıklı yapılandırmada TURN/TLS ölçülmedi.
Süreler katılımın başından; "ilk ses" ve "ilk görüntü paketi" `getStats()`'ın
`packetsReceived > 0` olduğu an, "ilk kare" `framesDecoded > 0` (20 ms'de bir yoklandı).

| Seri | Katılım | Seçilen yol (`getStats()`) | Bağlanma: en kısa / ortanca / en uzun | Aktarma adayı | İlk ses | İlk çözülen görüntü karesi |
|---|---|---|---|---|---|---|
| Kısıtsız | 10/10 | 10 × yerel `host` UDP → 7882 | 65 / 67 / 100 ms | — | 66 / 68 / 135 ms | 1368 / 1510 / 3459 ms |
| UDP kapalı | 10/10 | 8 × ICE/TCP 7881, 2 × `relay`/`tls` | 116 / 168 / 255 ms | 70 / 78 / 135 ms | 116 / 168 / 259 ms | 1398 / 1498 / 3502 ms |
| UDP ve 7881 kapalı | 12/12 | 12 × `relay`, `relayProtocol: tls`, 443 → 7882 | 165 / 169 / 201 ms | 72 / 85 / 119 ms | 165 / 171 / 232 ms | 1342 / 1525 / 3514 ms |

- **TURN/TLS ile ilk medya 3 sn'nin çok altında**: on iki katılımın en uzunu bağlanmada 201 ms, ilk seste 232 ms; kayıp 0,
  gidiş-dönüş 1 ms. `m5-lab-turn`'ün aynı yapılandırmadaki serisiyle (`turn.domain` = adres; bağlanma 165 / 166 / 260 ms,
  §1.10) uyuşuyor: üç saniye bu yolda, tek port yapılandırmasında ve boş düğümde tutuyor.
- **İlk görüntü karesi yolu değil yayıncıyı ölçer**: kısıtsız UDP'de de aynı 1,3–3,5 sn ve iki kümede (~1,5 ve ~3,45 sn).
  SFU yeni aboneye görüntüyü bir anahtar kareyle başlatır; `lk`'nın sentetik yayıncısı hazır kodlanmış bir dosyayı döngüyle
  gönderir ve anahtar kare isteğine yanıt vermez, abone dosyadaki bir sonraki anahtar kareyi bekler. Tarayıcıdaki gerçek
  bir yayıncı isteğe yeni bir anahtar kareyle yanıt verir; bu tur onu ölçmedi.
- UDP'si kapalı istemci çoğunlukla ICE/TCP'ye (7881) geçti, iki katılımda TURN/TLS'i seçti (yarış); süreler aynı aralıkta.
- Ölçülmeyenler: vekil üzerinden ve adla sinyalleşme, WebView2, yük altındaki düğümde TURN/TLS, **şablonun gönderdiği
  aralıklı yapılandırmada (`rtc.udp_port: "7882-7897"`) TURN/TLS** (TURN, `allow_restricted_peer_cidrs` altında
  `node_ip`'nin birden çok mux portuna aktarır; bu yol hiç sınanmadı). Bunlar `m5-lab`'ın ölçeceklerine girer (7. çıkış
  satırı `m5-lab`'ındır; aralıktaki TURN/TLS'in o pakete eklenmesi liderin planındadır). *Sonra (2026-12-21):* vekilli
  sinyalleşme, WebView2 ve aralıklı yapılandırmadaki TURN/TLS `m5-lab`'da ölçüldü; uzak uç aralığın portlarıydı, `.local`
  adında WebView2 de üç saniye bekledi. TURN/TLS hafif bir yükün yanında ölçüldü (başka odada sekiz tarayıcı yayıncısı, düğüm
  ~%4); **düğümün sınırına yakın yükte TURN/TLS ölçülmedi** (yük üreteçle sınırlıydı; `docs/m5-measurements.md` §16).

**Betiklerde değişenler** (bu turun gösterdiği):
- `Install-LiveKitService.ps1`: medya kuralı artık `livekit.yaml`'daki `rtc.udp_port`'u açar (bir port ya da aralık; yoksa
  `port_range_start`–`port_range_end`, o da yoksa LiveKit'in varsayılanı 50000–60000); kuralın adı portları taşır ve başka
  portlar için kalmış medya kuralı kaldırılır. Önceden kural 7882'ye sabitti: aralıklı düğümde 7883–7889'a gelen bağlantılar
  güvenlik duvarında kalırdı. Laboratuvarda dört yapılandırma değişikliğinde de kural doğru portlarla yeniden yazıldı.
  `turn.domain` `.local` ile bitiyorsa betik uyarır (§1.10; planın notu). İkisi `-WhatIf` ile geliştirme makinesinde
  sınandı (uyarı ve `UDP 7882-7889` kuralı göründü, hiçbir şey değişmedi).
- `Invoke-LiveKitLoadTest.ps1`: her örnek artık betiği çalıştıran makinenin (üretecin) toplam işlemcisini de taşır, özet
  ortalamasını ve tepesini yazar ve %90'dan sonra kayıp ve hataların üretecin olabileceğini söyler (3. ve 4. koşu bu
  sürümle koştu: üreteç ortalama %38,4 / tepe %70 ve %19,6 / %39). Ağ sütunları "Mbps" adını taşıyıp 2^20 bitle
  bölüyordu; artık 10^6 (yukarıdaki tablodaki betik değerleri eski bölmeyle). Belgede yazdığı başka her şey yazdığı gibi
  çalıştı: `-SkipDownload` ile PATH'teki `lk`, odayı yaratıp silme, uzaktan sayaçlar (`-NodeComputerName`), dört denetim.
- İki betik Windows PowerShell 5.1 ve PowerShell 7'nin kendi ayrıştırıcısıyla hatasız ayrıştı (çözümleyici indirilmedi),
  ikisi de yalnız ASCII.

**Laboratuvarda kalanlar.** Hiçbir şey: LiveKit servisi, kuralları, klasörleri ve önbellekleri, çalışma klasörleri,
sınama kökü (istemcinin güvenilen köklerinde 28 → 29 → 28), `Yanki lab:` kuralları ve istemcideki araç klasörü kaldırıldı;
üç makinenin güvenlik duvarı listeleri ile düğümün ve istemcinin servis, zamanlanmış görev, makine sertifikası ve klasör
listeleri koşudan öncekilerle aynı. SQL makinesine ve dizine dokunulmadı. Ham günlükler depo dışındadır.

---

## 2. Spike A kurulumu (gerçek donanım)

| Rol | Makine | Notlar |
|---|---|---|
| SFU | Windows Server 2022/2025, 16 vCPU / 32 GB / 10 GbE | Yalnız LiveKit; başka rol yok |
| Yük üreteci | Ayrı bir Windows makinesi (Windows PowerShell 5.1; ölçüm betiği `lk.exe`'yi indirir ve sayaçları Windows yollarıyla okur), aynı L2/L3. Linux'ta `lk load-test` elle çalıştırılabilir, ama betiğin denetimleri ve CSV'si o zaman yoktur | SFU'nun CPU'sunu kirletmemek için **asla** SFU üzerinde çalıştırılmaz |
| Kısıtlı istemci | UDP'si tamamen engellenmiş bir VLAN'daki bir iş istasyonu | TURN/TLS geri dönüşünü ölçmek için |

Kurulum:

```powershell
# SFU düğümünde, yükseltilmiş oturum
.\deploy\livekit\Get-LiveKit.ps1    # varsayılan: kabul testini geçen en yeni sürüm (§1.9)
# Şablonu C:\Program Files\LiveKit\livekit.yaml olarak kopyalar, servisi başlatmaz
# -SignalRemoteAddress hem API düğümlerini hem yük üretecini kapsamalıdır (lk TCP 7880'e bağlanır).
# -FirewallProfile varsayılanı Domain; SFU etki alanına bağlı değilse uygun profili verin
# (betik, etkin ağların hiçbiri o profilde değilse uyarır).
.\deploy\livekit\Install-LiveKitService.ps1 -SignalRemoteAddress <api-düğümü-CIDR>,<yük-üreteci-IP> -NoStart
# O kopyadaki "<...>" yer tutucuları doldurun (node_ip, turn.domain, sertifika,
# allow_restricted_peer_cidrs, keys, webhook adresi);
# depodaki deploy\livekit\livekit.yaml şablon olarak doldurulmamış kalır
.\deploy\livekit\Install-LiveKitService.ps1 -SignalRemoteAddress <api-düğümü-CIDR>,<yük-üreteci-IP>
```

Ölçüm (yük üreteci makinesinde):

```powershell
$env:LIVEKIT_API_SECRET = '<secret>'
.\deploy\livekit\Invoke-LiveKitLoadTest.ps1 `
    -Url ws://media-01.yanki.corp:7880 -ApiKey yanki `
    -NodeComputerName media-01 `
    -Room spike -VideoPublishers 8 -Subscribers 100 -Duration 10m -Layout 3x3
```

`-Layout 3x3` her aboneyi 9 katılımcıya kadar abone eder; böylece 8 yayıncının hepsi denetime
girer ve her abonenin 8 izin hepsini alması beklenir. Bu, varsayılan `speaker` düzeninden
(abone başına en çok 6 iz) **daha ağır** bir okumadır: SFU abone başına 8 iz iletir.

Betik `artifacts/livekit-spike/` altına bir CSV (5 sn'lik örneklerle toplam CPU,
`livekit-server` süreç CPU'su ve çalışma kümesi, ağ Mbps) ve `lk` çıktısının tamamını
(abone başına bit hızı ve paket kaybı tabloları) yazar.

---

## 3. Geçme / kalma ölçütleri

Dördü de sağlanmalıdır. Herhangi biri kalırsa Spike A başarısızdır.

| # | Ölçüt | Eşik | Kaynak |
|---|---|---|---|
| 1 | SFU ana bilgisayar CPU'su | 10 dakikalık koşunun **tepe** değeri **< %60** | `Invoke-LiveKitLoadTest.ps1` CSV'si, `TotalCpuPercent` |
| 2 | Bildirilen paket kaybı | Her abone için **< %1** (toplamda da) | `lk` özet tablosu, "Total Pkt. Loss" |
| 3 | Katılım başarısı | 108 katılımcının **tamamı** odaya girer; `lk` hata sayısı 0 | `lk` özet tablosu, "Error" sütunu |
| 4 | UDP engelli istemcinin TURN/TLS'e düşmesi | İlk medyaya kadar **< 3 sn** | Kısıtlı istemcide tarayıcı `getStats()` / `chrome://webrtc-internals`, ICE `relay` adayı seçilene kadar geçen süre |

Neden bu eşikler:

- **%60 CPU**, tek bir toplantı zirvesinin düğümü doyurmaması için baş boşluğu bırakır;
  10 GbE'de 8 yayıncı / 100 abone, 16 vCPU'luk bir düğümün hedef çalışma noktasıdır.
- **%1 kayıp** üzerinde Opus ve VP8/H.264 gizleme duyulur/görülür bozulmaya döner.
- **3 sn**, kullanıcının "bağlanıyor" ekranında kabul ettiği süredir; TURN/TLS'e geçiş
  kullanıcı için görünmez olmalıdır.

Ek olarak, geçse bile kaydedilecek gözlemler: `livekit-server` çalışma kümesi, ağ
tepe Mbps, ve koşu sırasında Windows Olay Günlüğü'nde SFU kaynaklı herhangi bir hata.

---

## 4. Sonuçlar

### Laboratuvar ölçümü — geçici (2026-12-14)

**Laboratuvar ölçümüdür, geçicidir** (M5 planı K1; ayrıntı, ham sayılar ve koşullar §1.11). Donanım: geliştirme
makinesinin üstünde 8 işlemcili, 16 GB'lık bir sanal makine; yük üreteci aynı ana bilgisayarda ikinci bir sanal makine
(4 işlemci, 6 GB); fiziksel işlemciler başka işlerle paylaşıldı. LiveKit 1.14.0, `lk` 2.18.6, profil §2'deki gibi
(8 yayıncı, 100 abone, 3x3, 10 dk); dört koşu, iki yapılandırma (tek UDP portu, işlemci sayısı kadar port).

| Ölçüt | Eşik | Ölçülen (dört koşunun en kötüsü) | Geçti / Kaldı |
|---|---|---|---|
| Tepe ana bilgisayar (düğüm) CPU'su | < %60 | %22,7 (tek port); aralıkta %18,0. Ölçüt §3'e göre betiğin CSV'sinden (`TotalCpuPercent`) okunur; 5 sn'lik yerel örnekleyici 1. koşuda bir kez %43 gördü, fiziksel makine o an %92'deyken (§1.11) | Geçti |
| Paket kaybı (en kötü abone) | < %1 | %0,001 (bir koşuda 3 paket; öteki üçünde 0) | Geçti |
| Katılım başarısı | 108/108, 0 hata | 108/108, 0 hata, 800/800 iz (dört koşuda da) | Geçti |
| TURN/TLS geri dönüş süresi | < 3 sn | ICE `relay`/`tls` ile bağlanma en çok 201 ms, ilk ses en çok 232 ms (12 katılım; vekilsiz, adresle; **tek UDP portu 7882, düğüm boştayken**; aralıklı yapılandırmada ölçülmedi, `m5-lab`'a kaldı) | Geçti (tek portta) |

Sınır ne düğüm ne üreteçti (düğüm ortalama %7–17, üreteç en çok %70: betiğin sütunu; yerel örnekleyici %67; iki tarafta UDP alma hatası 0). Port kararı:
**aralık**, en az işlemci sayısı kadar port (tek portta `livekit-server` aynı trafik için ~3 kat işlemci harcadı);
şablon ve `docs/operations.md` bunu önerir. Koşu bilgisi: 2026-12-14, LiveKit 1.14.0, `lk` 2.18.6, ham CSV ve `lk`
günlükleri depo dışında.

**Hüküm (geçici):**
1. "Windows'ta kal" bu ölçümle desteklenir: belgenin profili Windows Server'daki LiveKit'i zorlamadı (8 işlemcinin
   ortalama %7–17'si, tepe %23), kayıp ve katılım kusursuz, TURN/TLS'e düşen istemci 0,2 sn'de medyada (tek port
   yapılandırmasında, boş düğümde).
2. Söyleyemediği: bir sunucunun kaç toplantı taşıdığı ve nerede doyduğu (profil düğümü doyurmadı; tek bir sanal anahtar,
   fiziksel ağ kartı yok, işlemciler paylaşılır; sentetik `lk` istemcileri kodlama ve çözme yapmaz; on dakika).
3. M7'den önce gerçek donanımda ölçülecek: §2'deki düğüm, fiziksel ağ, birden çok ve daha güçlü üreteç; doyana dek artan
   eşzamanlı toplantılar (düğüm başı kapasite, %60 noktası), aralıklı yapılandırmayla; bir saatlik koşuda bellek; aralıklı
   yapılandırmada ve yük altındaki düğümde TURN/TLS (bu tur yalnız tek portta ve boş düğümde ölçtü; `m5-lab` önce) ve vekil üzerinden, adla, gerçek tarayıcı ve WebView2 istemcileriyle katılım.

### Gerçek donanım (M7'den önce)

Henüz koşulmadı; §2'deki kurulumla koşulduğunda yukarıdaki tablonun aynısı buraya yazılır (tarih, LiveKit sürümü, `lk`
sürümü, SFU donanımı, CSV dosya adı).

---

## 5. Başarısızlık durumunda: Hyper-V medya cihazı

Dört ölçütten biri bile kalırsa medya `deploy/hyperv/` altındaki Linux cihaza taşınır:

- `New-MediaAppliance.ps1` — Hyper-V üzerinde Generation 2 VM (16 vCPU / 32 GB, statik
  bellek; medya için dinamik bellek ve denetim noktaları kapalı). **İskelet durumunda**;
  temel imaj indirme ve cloud-init seed ISO üretimi `TODO(M1)` olarak işaretli.
- `cloud-init/user-data` — Ubuntu LTS + resmî LiveKit sürümü (sürüm sabitli, sha256
  doğrulamalı), `livekit.service` systemd birimi, ufw ile yalnızca medya portları,
  parolasız/anahtar tabanlı break-glass erişim. Cihaz mühürlüdür: elle yamalanmaz,
  yeniden kurulur.

Bu yol ayak izini dört ürüne çıkarmaz; **aynı LiveKit** ürününü farklı bir işletim
sisteminde çalıştırır. Müşteri açısından değişen tek şey, medya düğümünün bir Windows
servisi yerine bir Hyper-V VM'i olmasıdır.

**Karar kuralı:** Spike A geçerse Windows'ta kalınır ve `deploy/hyperv/` iskelet olarak
donar. Kalırsa `deploy/hyperv/` tamamlanır ve `deploy/livekit/` yalnızca laboratuvar
kurulumları için tutulur. Karar M1'in başında, tek seferde verilir; iki yol paralel
sürdürülmez.

**Bugünkü durum (2026-12-14): dondurulmuştur, tamamlanmamıştır.** Karar M1'de verilmedi; M5 de yedek yolu
tamamlamaz. `deploy/hyperv` içinde olanlar: `New-MediaAppliance.ps1` (Generation 2 VM'i parametreleriyle kurar;
temel imajın indirilmesi ve cloud-init seed ISO'sunun üretimi `TODO(M1)`; varsayılan LiveKit 1.13.6) ve
`cloud-init/user-data` (Ubuntu, LiveKit kurulum betiği, systemd birimi, ufw). Eksik ve eskimiş olanlar: TURN aktarım
aralığı (`turn.relay_range_*`) ve onun ufw kuralı yok (aktarılan medya akmaz), TURN/TLS 5349'da (1.14.0'ın istemciye
bildirdiği 443 değil), `allow_restricted_peer_cidrs` yok (§1.9: özel adresli düğümde TURN hiç çalışmaz), sürüm
`deploy/livekit` ile aynı değil, imaj ve seed üretimi yazılmadı. İki dosyanın başında bu durum yazılıdır. Tamamlamak,
ancak Spike A başarısız olursa sahibin vereceği bir karardır (M5 planı, K1); o gün ayrı bir iş paketi olur.

---

## 6. Port özeti

Her iki yolda da aynı portlar gerekir.

| Port | Protokol | Kim erişir | Not |
|---|---|---|---|
| 7880 | TCP | Yalnız Yankı API düğümleri | Sinyalleşme ve oda hizmeti; istemciler Yankı'nın adresinden (`/media/{node}/`) vekil üzerinden ulaşır |
| 7881 | TCP | İstemciler | UDP engelli istemciler için medya (ICE/TCP; §1.9'da UDP'si kapalı istemci bunu seçti) |
| 7882–7897 | UDP | İstemciler | Birincil medya (SRTP/ICE); `rtc.udp_port` aralığı, işlemci başına bir UDP kanalı (§4: aralık önerilir) |
| 3478 | UDP | İstemciler | Gömülü TURN |
| 443 | TCP | İstemciler | TURN over TLS (LiveKit istemciye her zaman 443'ü bildirir; 2026-12-14'e kadar 5349'du) |
| 30000–40000 | UDP | İstemciler | TURN aktarım tahsisleri — **unutulursa medya akmaz** |

Aralık kararı (§4) şablona ve `docs/operations.md`'ye girdi; `docs/plan-v1.md` §3, `docs/architecture.md` ve yedek
yolun `deploy/hyperv/cloud-init/user-data`'sı (`udp_port: 7882`, ufw 7882/udp) henüz tek portu yazar. Onların
güncellenmesi ve yedek yolun şimdi mi, kendi paketi açıldığında mı izleyeceği liderin kararıdır. Kabul testi
(`Test-LiveKitInstall.ps1`) 2026-12-21'den beri bütün aralığı okur: `rtc.udp_port` aralığında bağlı portlar, her portun
etkin bir LiveKit kuralıyla açık olması ve hiçbir engelleme kuralının bir portu kapatmaması (`docs/operations.md` §4.2,
"Kabul testi"; koşuları `docs/m5-measurements.md` bölüm 16 ve 21). (Güncelleme, 2026-12-21, kapanış denetimi: bu cümle
önce testin yalnız UDP 7882'yi ve kural sayısını denetlediğini yazıyordu.)

---

## 7. Tedarik zinciri notu

`Get-LiveKit.ps1` ve `Invoke-LiveKitLoadTest.ps1`, LiveKit ve `lk` sürümlerini yayının
`checksums.txt` dosyasına karşı doğrular. **WinSW bir `checksums.txt` yayımlamıyor ve
`WinSW-x64.exe` Authenticode ile imzalı değil** (2.12.0'da doğrulandı:
`Get-AuthenticodeSignature` → `NotSigned`). Bu yüzden beklenen SHA-256,
`Install-LiveKitService.ps1` içinde `-WinSwSha256` varsayılanı olarak sabitlenmiştir
(2.12.0 için `05b82d46…b3a0da`) ve indirmeden sonra doğrulanır. Sürüm yükseltilirken bu
hash elle doğrulanıp güncellenmelidir.
