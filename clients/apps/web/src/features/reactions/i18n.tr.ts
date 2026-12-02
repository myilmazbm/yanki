// Texts of the reactions: the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  summaryLabel: 'Tepkiler',
  chipLabel: { other: '{emoji} {count} tepki' },
  chipMine: 'sizinki dahil',
  chipPending: 'kaydediliyor',
  chipPendingOffline: 'bağlantı gelince kaydedilecek',
  notQueued: 'Tepki sıraya alınamadı. Yeniden deneyin.',
  notQueuedOutdated: 'Tepki kaydedilmedi: bu sekme eski sürümde kaldı, sayfayı yeniden yükleyin.',
});
