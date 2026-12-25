// The note of a seat lost with the connection, with the way back: the source catalog (Turkish).
// Loaded with the note's lazy chunk; its first sentence is the calls catalog's `outDropped`.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  rejoin: 'Yeniden katıl',
  ended: 'Arama sona erdi.',
  full: 'Arama dolu; şu an katılamazsınız. Biraz sonra yeniden deneyebilirsiniz.',
  media: 'Aramalar şu an kullanılamıyor. Mesajlaşma çalışmaya devam ediyor.',
  network: 'Sunucuya ulaşılamadı. Bağlantınızı denetleyip yeniden deneyin.',
  busy: 'Çok sık denendi. Biraz bekleyip yeniden deneyin.',
  removed: 'Bu aramadan çıkarıldınız.',
  failed: 'Aramaya katılınamadı. Yeniden deneyin.',
});
