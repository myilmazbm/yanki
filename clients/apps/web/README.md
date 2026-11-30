# `@yanki/web`

Yankı'nın web uygulaması (M3, `docs/m3-plan.md` T13). Üretimde `yanki.exe` `dist/`'in yayımlanmış bir kopyasını kendi
kökeninden sunar; geliştirmede Vite sunucusu `/api` ve `/ws`'i yerel bir düğüme iletir. Ürüne geliştirme için hiçbir uç ya
da köken istisnası eklenmez.

## Komutlar (`clients/` içinden)

| Komut                            | Ne yapar                                                                                                         |
| -------------------------------- | ---------------------------------------------------------------------------------------------------------------- |
| `pnpm --filter @yanki/web dev`   | Geliştirme sunucusu, `http://localhost:5173`                                                                     |
| `pnpm --filter @yanki/web build` | Üretim derlemesi `dist/`'e (özetli adlar `assets/` altında; kaynak haritaları yazılır ama paketlerden bağlanmaz) |
| `pnpm --filter @yanki/web size`  | Derlemenin ilk yükleme parçaları, gzip; bütçe 250 kB, aşımda sıfır olmayan çıkış                                 |
| `pnpm --filter @yanki/web test`  | Bileşen testleri (jsdom; tarayıcı indirilmez)                                                                    |

## Geliştirme döngüsü

1. Yerel bir düğüm: Development ortamında `https://localhost:8443` dinler. Düğümün `Yanki:Server:PublicUrl`'i vekilin
   hedefiyle aynı köken olmalıdır (`YANKI_Server__PublicUrl=https://localhost:8443`): vekil `Origin`'i yalnız geliştirme
   yapılandırmasında bu kökene çevirir, düğümün çerez ve `Origin` kuralları değişmeden uygulanır. Başka bir düğüm için
   `YANKI_DEV_NODE=https://…` verin. Vekil düğümün geliştirme sertifikasını doğrulamaz (yalnız `vite.config.ts`).
2. Oturum: düğümün veritabanı `yanki-seed` ile tohumlandıysa, Vite'ı tohumlamadaki sırla başlatın
   (`YANKILOAD_RUN_SECRET`, `docs/load-tools.md`) ve tarayıcıda `http://localhost:5173/__dev/session?user=<sıra>` açın:
   geliştirme sunucusu o kullanıcının oturumunu, yük araçlarının türettiği gibi türetip düğümün çerezi olarak koyar ve `/`'e
   yönlendirir. Belirteç hiçbir yere yazılmaz. Bu yol yalnız `pnpm dev`'de vardır. LDAP'ı yapılandırılmış bir düğümde giriş
   sayfası da kullanılabilir (parolayla giriş `http://localhost`'ta yalnız geliştirme derlemesinde açıktır).

## Yapı

- `src/platform/`: web `Platform`'u (`createWebPlatform`; IndexedDB deposunu tek etkin sekme koruması verir), HTTP
  hizmetleri, dil seçimi ve metin katalogları.
- `src/router/`: yönlendirici yalnız toplar. Özellikler yollarını `features/<x>/routes.ts`'te `rootRoute`'a (açık sayfalar)
  ya da `appRoute`'a (oturum gerektiren, kabuğun içi) bağlar. `/admin` tembel bir parçadır.
- `src/shell/`: kabuk (üst çubuk, gezinme şeridi, bağlantı durumu, tembel parça yüklenemezse yeniden yükleme önerisi) ve
  bölümlerin üç bölmeli düzeni (`SectionLayout`).
- `src/features/<x>/`: her özellik kendi klasöründedir ve başka bir özelliğin dosyasını içe aktarmaz (ESLint). Metinleri
  `i18n.tr.ts` (kaynak ve tip) ve `i18n.en.ts`'tedir; eksik anahtar tip denetiminde kırar.
