// Texts of the desktop application's update note (shown only inside the desktop shell): the source catalog
// (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  available:
    'Yankı’nın yeni sürümü ({version}) çıktı. Bu bilgisayardaki uygulamayı BT biriminiz güncelleyecek.',
  downloading: 'Yankı’nın yeni sürümü ({version}) hazırlanıyor.',
  ready: 'Yeni sürüm hazır. Yankı, bilgisayardan uzaklaştığınızda yeniden başlayacak.',
  restarting: 'Yankı yeni sürüm için yeniden başlıyor…',
  updated: 'Yankı {version} sürümüne güncellendi.',
  failed:
    'Yankı’nın yeni sürümü ({version}) bu bilgisayara kurulamadı; kullandığınız sürüm çalışmaya devam ediyor. Tepsi simgesinin menüsündeki “Güncellemeyi yeniden dene” ile tekrar deneyebilir ya da BT biriminize başvurabilirsiniz.',
});
