// Texts of the writing field: the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  fieldLabel: 'Mesaj yaz',
  placeholder: 'Bir mesaj yazın',
  send: 'Gönder',
  hint: 'Göndermek için Enter, yeni satır için Shift+Enter',
  offlineHint: 'Bağlantı yok. Yazdıklarınız sıraya alınır ve bağlantı gelince gönderilir.',
  archived: 'Bu konuşma arşivlendi; yeni mesaj yazılamaz.',
  counter: '{used} / {max}',
  tooLong: 'Mesaj çok uzun. Kısaltıp yeniden deneyin.',
  notQueued: 'Mesaj sıraya alınamadı. Yeniden deneyin.',
});
