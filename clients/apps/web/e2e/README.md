# Uçtan uca akışlar (`m3-quality`)

Web uygulamasının akışları gerçek bir düğüme karşı, kurulu Microsoft Edge'de koşar. Akışların listesi ve neyi sabitledikleri:
`flows.md`. Gerçek tarayıcıda Negotiate, OIDC ve LDAP girişinin laboratuvar denetimi: `lab-signin.md`.

```bash
cd clients && pnpm install --frozen-lockfile
pnpm --filter @yanki/web e2e                     # bütün akışlar
pnpm --filter @yanki/web e2e reconnect tabs      # adında bu sözcükler geçen akış dosyaları
```

Windows'ta koşar (düğüm `yanki.exe`, veritabanı LocalDB). Gerekenler: .NET SDK (`global.json`), SQL Server Express LocalDB,
`sqlcmd`, kurulu Edge. Hiçbir şey indirilmez: `playwright install` çalıştırılmaz, Playwright paketlerinin kurulum betiği
yoktur, tarayıcı `msedge` kanalıyla sürülür.

## Bir koşu ne yapar

`rig/global-setup.ts` (Playwright'ın genel hazırlığı), sırayla:

1. Önceki koşulardan sahibi ve bekçisi ölmüş ne kaldıysa siler (`rig/run-state.ts`, `sweep`).
2. Koşunun klasörünü açar (`%TEMP%\yanki-web-e2e\runs\<koşu>`; `YANKIE2E_WORK` ile başka yer) ve koşucu ölürse
   temizleyecek bekçiyi ayrı süreç olarak başlatır (`rig/watchdog.ts`).
3. Web uygulamasının üretim derlemesini (`vite build`, `rig/web-build.ts`; `clients/tools/web-perf` de bunu kullanır)
   ve `yanki.exe` ile `yanki-seed`'i bu checkout'tan derler (`dotnet build`, artımlı; yapılandırma `YANKIE2E_CONFIGURATION`,
   varsayılan Debug). Derleme yeniden kullanılır, koşu web derlemesinin bir kopyasını sunar (A6 ve A16 onu değiştirir).
   Aynı anda **M3'ün web derlemesini** hazırlar (`rig/old-build.ts`, A16'nın eski sekmesi): pilotun M3 derlemesinin commit'i
   (`M3_COMMIT`) `git archive` ile depodan çıkarılır (checkout ve worktree yok), kendi kilit dosyasıyla kurulur (paketler
   çalışma alanının deposundan) ve kendi Vite ayarıyla derlenir; yalnız çıktısı çalışma kökünün `old-builds\<commit>`
   klasöründe, her dosyanın SHA-256'sını taşıyan kaydıyla kalır. Kayıt commit'i söylemiyorsa ya da bir dosya kayda uymuyorsa
   kopya silinir ve yeniden derlenir; yarıda kalan derleme bitmiş sayılamaz (adı ekli bir klasörde yapılır, en son yerine
   taşınır). İlk derleme bu makinede ~31 sn, sonraki koşularda denetim ~0,1 sn. Derlenemezse yalnız A16 bu nedenle düşer;
   commit'i olmayan sığ bir klon (CI'da `fetch-depth`) bunu söyler.
4. Kendi LocalDB örneğini (`YankiWebE2E-<koşu>`) ve dosyaları koşu klasöründe olan veritabanını kurar. Paylaşılan
   `MSSQLLocalDB` kullanılmaz: makinedeki öteki paketlerin yükünden ve adlarından ayrıdır, koşunun sonunda örnekle birlikte
   bütünüyle silinir.
5. `yanki-seed run` ile şemayı, 85 yük kullanıcısını (`load-000000` …, uydurma) ve her birinin oturumunu yazar; oturum
   belirteçleri koşu başına üretilen sırdan türer (`YANKILOAD_RUN_SECRET`, `docs/load-tools.md`), hiçbir yere yazılmaz,
   düğümün ortamına girmez. Kullanıcı 0 kurum yöneticisidir.
6. Düğümü başlatır: `--environment Production`, roller `api,worker,search`, yalnız `127.0.0.1` üzerinde boş bir port,
   `PublicUrl` o adres, web klasörü koşunun kopyası, indeks, veri ve log klasörleri koşu klasöründe (ProgramData'ya bir şey
   yazılmaz). Üretimin içerik güvenliği politikası ve öteki başlıklar olduğu gibi uygulanır. İki ayar farkı: kapanan
   dakikanın metrikleri 60 sn yerine 10 sn içinde yazılır (`Yanki:Operations:MetricsFlushIntervalSeconds`, seçeneğin en
   küçüğü; satır yine dakikalıktır), B10 düğümün ilk dakikasını en çok ~70 sn bekler; kayıp denetimi pilottaki gibi açıktır
   (`Yanki:Operations:LossAuditEnabled`, varsayılanı kapalı), B12 bir kişinin denetimini panele kadar izler. Uygulama ilk
   denetimini oturum listesi geldikten 1–3 sn sonra koşar; akış bunu kısaltan bir kapı kullanmaz, tamamlanmayı bekler.

Akış bir kişiyi tarayıcı bağlamı olarak açar ve tohumlanmış oturumu çerez olarak koyar (giriş formları geçilmez; dizin
yok). Sunucunun tuttuğunu aynı kişinin belirteciyle HTTP API'den okur.

Koşu bitince (başarılı ya da başarısız) düğüm durdurulur, LocalDB örneği ve koşu klasörü silinir. Düğümün logu
çalışma kökünün `results/node-logs` klasörüne, sınama düğümününki `results/node-logs-test` klasörüne kopyalanır (belirteç,
mesaj gövdesi, kişisel veri taşımaz). Koşucu
öldürülürse bekçi aynısını yapar; ikisi birden öldürülürse bir sonraki koşu başında silinir. Sonuçlar ve hata ekran
görüntüleri çalışma kökünün `results/flows` klasöründedir (checkout'ın dışında; CI'da yüklenecek klasör budur).
İz kaydı (trace) oturum çerezini taşıdığı için yalnız `YANKIE2E_TRACE=1` ile tutulur ve yüklenmez.

## Süre

Bu makinede (16 çekirdek, öteki paketlerin derlemeleriyle paylaşılan): bütün koşu yaklaşık 3 dk (27 akış; bugün 45 akış). Hazırlık yaklaşık
20 sn (web derlemesi 9 sn, artımlı sunucu derlemesi 2 sn, LocalDB 2 sn, tohum 2 sn, düğüm 1 sn); akışların her biri 1–7 sn;
bilinen kusuru `test.fail` ile sabitleyen akışlar beklenen öğe gelmediği için zaman aşımına kadar ~16 sn sürer.
`YANKIE2E_SKIP_BUILD=1` son derlemeleri yeniden kullanır.

## Akış yazarken

- Öğeler rol ve erişilebilir adla bulunur; adlar uygulamanın kendi kataloglarından gelir (`flows/text.ts`), kelime
  değişirse akış izler.
- Sabit süre beklenmez (`waitForTimeout` yok); beklenen şeyin görünmesi ya da `expect.poll` beklenir.
- Kayıp ve çift ekranla birlikte sunucunun tuttuğuyla denetlenir (`serverHistory`).
- Her akışın kendi kişileri vardır (`flows/people.ts`); bir akış başkasının sohbetini görmez, başkasının oturumunu bitirmez.
- Bağlantı kesmek: `person(n, { cuttable: true })` ve `cut()` / `restore()`; uygulamanın WebSocket'i bir Playwright
  rotasından geçer ve kesilince anormal kapanır (`setOffline` açık WebSocket'i kapatmaz). `deafen()` düğümün çerçevelerini
  tutar, `hold()` iki yönü de bekletir (takılan bağlantı: soket açık kalır, hiçbir şey geçmez; `restore` sırayla bırakır,
  arada kapanan soketin çerçevesi düğüme hiç varmaz).
- Tarama sonucunu tutmak (sınama düğümü): `verdicts.hold()` / `verdicts.release()` (fikstür). Tutulurken sınama düğümünün
  sahte tarayıcısı sonuç vermez (`--scan-hold-file` ile verilen dosya var oldukça bekler); akış dosyayı "taranıyor"
  görür, bırakınca sonucun canlı geldiğini görür. Her akıştan sonra fikstür bırakır; unutulan tutma da düğümde bir dakikada
  kendiliğinden biter, sonraki akışları durduramaz.
