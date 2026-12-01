// Texts of the shared people picker (teams, search, admin): the source catalog (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  hint: 'Adın ya da kullanıcı adının başını yazın.',
  results: 'Bulunan kişiler',
  searching: 'Aranıyor…',
  resultCount: { '=0': 'Kimse bulunamadı.', other: '{count} kişi bulundu.' },
  failed: 'Kişi araması yapılamadı. Biraz sonra yeniden deneyin.',
  rateLimited: 'Çok sık arandı. Biraz bekleyip yeniden deneyin.',
  unavailable: 'Kişi arama sunucu güncellenince kullanılabilir.',
  selected: 'Seçilen kişiler',
  remove: '{name} kişisini seçimden çıkar',
  added: '{name} seçildi.',
  removed: '{name} seçimden çıkarıldı.',
  inactive: 'etkin değil',
});
