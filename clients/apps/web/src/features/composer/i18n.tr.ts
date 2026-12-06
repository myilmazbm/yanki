// Texts of the writing field: the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  fieldLabel: 'Mesaj yaz',
  placeholder: 'Bir mesaj yazın',
  send: 'Gönder',
  attach: 'Dosya ekle',
  hint: 'Göndermek için Enter, yeni satır için Shift+Enter',
  offlineHint: 'Bağlantı yok. Yazdıklarınız sıraya alınır ve bağlantı gelince gönderilir.',
  archived: 'Bu konuşma arşivlendi; yeni mesaj yazılamaz.',
  counter: '{used} / {max}',
  tooLong: 'Mesaj çok uzun. Kısaltıp yeniden deneyin.',
  notQueued: 'Mesaj sıraya alınamadı. Yeniden deneyin.',
  outdated: 'Bu sekme eski sürümde kaldı; yazmak için sayfayı yeniden yükleyin.',
  hintMentions: 'Göndermek için Enter, yeni satır için Shift+Enter, birinden bahsetmek için @',
  replyLabel: 'Yanıt yaz',
  replyPlaceholder: 'Yanıt yazın',
  sendReply: 'Yanıtı gönder',
  threadsUnavailable: 'Yanıt dizileri sunucu güncellenince kullanılabilir.',
  tooManyMentions: 'Bir mesajda en çok {max} kişiden bahsedilebilir.',
  someone: 'Kullanıcı',
});
