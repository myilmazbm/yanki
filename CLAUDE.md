# Yankı — çalışma kuralları (Claude Code için)

Yankı, tamamen on-prem çalışan kurumsal Teams/Skype tarzı iletişim platformudur. Öncelik sırası:
**çok hızlı → hatasız → az ayrı ürün (yönetilebilirlik)**. Kullanıcıyla Türkçe yazışılır; kod, tanımlayıcılar,
yorumlar ve log mesajları İngilizcedir.

## Kilitli mimari kararlar (değiştirmeden önce kullanıcıya sor)
- Backend **.NET 10 / C#**, tek binary `yanki.exe`, Windows servisi (gMSA), roller `api|worker|search|push-relay|all`.
- Üretim yalnızca **Windows Server**. Üretim ürünleri **tam olarak üç**: `yanki.exe`, **SQL Server 2025**, **LiveKit**.
  NATS/Redis/MinIO/coturn/Caddy/Prometheus/Grafana/Sentry/Elasticsearch **eklenmez**; işlev binary'ye veya SQL'e taşınır.
- Node'lar arası yayın: binary içinde gRPC tam-mesh (`api/proto/yanki/cluster/v1/mesh.proto`). **Doğruluk bus'a dayanmaz**;
  SQL'deki konuşma başına `seq` ve istemcinin resync'i esastır.
- Arama: gömülü Lucene.NET (`--role search`); dosyalar SMB/DFS (`IBlobStore`); virüs tarama Windows Defender AMSI.
- İstemciler: React web + Tauri 2 masaüstü (Windows öncelikli) + React Native/Expo mobil; ortak TS `@yanki/core`.
- Ölçek 10k–50k kullanıcı; çok-forest AD v1 (Negotiate/Kerberos + ADFS OIDC + LDAP bind); federasyon ve SAML v1.1.
- Tam plan: `docs/plan-v1.md`. Protokol kuralları: `docs/protocol.md` (normatif).

## Derleme / test
```bash
cd server && timeout 480 dotnet build Yanki.slnx -m:1 -p:NodeReuse=false     # uyarılar hatadır
cd server && dotnet test Yanki.slnx -m:1 -p:NodeReuse=false
cd clients && pnpm install && pnpm format:check && pnpm gen && pnpm typecheck && pnpm lint && pnpm test
cd clients/apps/desktop/src-tauri && cargo fmt --check && cargo clippy --release --all-targets --locked -- -D warnings && cargo test --release --locked   # masaüstü kabuğu; bir de --features test-run ile
```
- `dotnet add package` kullanılabilir, `timeout 120` ile sar (SDK 10'da asılabiliyordu; SDK 11.0.100 ile 2026-11-28'de asılmadı); takılırsa görevi
  durdur ve sürümü elle yaz: csproj'a `<PackageReference Include="X" />`, `server/Directory.Packages.props`'a
  `<PackageVersion Include="X" Version="…" />`. En son kararlı sürüm:
  `node -e "fetch('https://api.nuget.org/v3-flatcontainer/<küçük-harf-id>/index.json').then(r=>r.json()).then(j=>console.log(j.versions.filter(v=>!v.includes('-')).pop()))"`
  Komut ön sürümleri eler: kararlı hattı eski kalmış pakette yanlış sürümü gösterir (Lucene.Net için 3.0.3 verir, kullanılan
  4.8.0-beta00018'dir), yalnız ön sürümü olan pakette `undefined` yazar. Böyle paketlerde `j.versions`'ın tamamına bakılır, sürümü
  lider seçer ve yan paketler aynı ön sürüme sabitlenir (`docs/m3-plan.md` P18).
- Dondurulmuş sözleşme dosyası (akış, proto, OpenAPI) bilerek değişince kilit ayrı bir commit'te güncellenir:
  `YANKI_UPDATE_CONTRACT_LOCK=1 dotnet test server/tests/Yanki.ContractTests --filter ContractLockTests` (`api/fixtures/v1.lock.json`).
  Bu komut yalnız kilidin zaten listelediği girdilerin özetlerini yeniler. Yeni bir sohbet akışını dondurmak ayrı ve açık
  bir adımdır ve liderindir: aynı komuta `YANKI_FREEZE_CONTRACT_FLOWS=1` de eklenir (çıktı dondurduğu her akışı adıyla yazar).
  Ne dondurulmuş ne dışarıda bırakılmış bir akış kilit testini düşürür.
- `dotnet build` ve `dotnet test`'i `timeout` ile çalıştır. `-m:1 -p:NodeReuse=false` CI ile aynıdır ve soğuk derlemeye birkaç saniye ekler
  (çok düğümlü derleme SDK 10'da asılabiliyordu; SDK 11.0.100 ile 2026-11-28'de beş denemede asılmadı). Uzun süren bir komut arka
  plana alınırsa önce görevi durdur (yalnızca alt süreçleri öldürmek betiği durdurmaz); asılabilecek komutları `|| true` ile maskeleme.
- pnpm 11: build script izinleri `clients/pnpm-workspace.yaml` → `allowBuilds`. TypeScript **5.9'da sabit** (7.x'e geçme).
- SQL: `(localdb)\MSSQLLocalDB` (SQL Server 2025 Express LocalDB); `sqllocaldb start MSSQLLocalDB`.
- Proto değişince: `pnpm gen` (TS, commit'lenir) + .NET build (C#, build sırasında üretilir). `buf lint` temiz olmalı.
- HTTP API değişince: `api/openapi/yanki.v1.json` yeniden üretilir (`OpenApiDocumentTests`, `YANKI_UPDATE_OPENAPI=1` ile), sonra
  `pnpm gen` istemci tiplerini günceller (`clients/packages/core/src/api/gen`, commit'lenir). CI üretilen kodda fark kabul etmez.

## Paralel çalışma (ekip lideri modeli)
- Bağımsız iş paketleri Opus ajanlarına, her biri **kendi git worktree'sinde** (`../YANKI-wt/<paket>`, dal `wp/<paket>`) verilir;
  ajanlar ana checkout'a dokunmaz. Lider dalları `main`'e merge eder, derleme/test/inceleme yapar.
- Dosya sahipliği listeleri çakışmayı önler; `Directory.Packages.props` yalnızca eklemeyle değiştirilir.
- Commit mesajı sonu: `Co-Authored-By: Claude <model adı> <noreply@anthropic.com>`; lider de ajanlar da commit'i yazan modelin kendi adını yazar.

## Kod standartları
- `TreatWarningsAsErrors`, analizörler açık; `CancellationToken` her yerde; zaman için `TimeProvider`; `async void` yok; sync-over-async yok.
- Sıcak yollar (gönderim, geçmiş, sync, fan-out, arama) ölçümsüz değiştirilmez; hedefler `docs/plan-v1.md` §6.
- Token/parola/kişisel veri loglanmaz. Kullanıcıya görünen metinler i18n'e gider (tr kaynak, en takip).
