// Texts of the threads: the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  replies: { other: '{count} yanıt' },
  lastReply: 'son yanıt {time}',
  panelTitle: 'Yanıt dizisi',
  panelLabel: 'Yanıt dizisi: {name}',
  close: 'Yanıt dizisini kapat',
  loading: 'Yanıt dizisi yükleniyor',
  repliesLabel: 'Mesaj ve yanıtları',
  olderReplies: 'Önceki yanıtları göster',
  olderLoading: 'Önceki yanıtlar yükleniyor',
  failed: 'Yanıt dizisi sunucudan okunamadı; cihazdaki yanıtlar gösteriliyor.',
  retry: 'Yeniden dene',
  missing: 'Bu mesaj bulunamadı ya da artık görünmüyor.',
  hidden: 'Bu yanıtların ilk mesajı, konuşmaya katılmadan önceye ait olduğu için gösterilemiyor.',
  noReplies: 'Henüz yanıt yok. İlk yanıtı siz yazın.',
  unavailable: 'Yanıt dizileri sunucu güncellenince kullanılabilir.',
});
