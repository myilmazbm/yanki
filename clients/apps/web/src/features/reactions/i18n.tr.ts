// Texts of the reactions: the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  summaryLabel: 'Tepkiler',
  chipLabel: { other: '{emoji} {count} tepki' },
  chipMine: 'sizinki dahil',
  chipPending: 'kaydediliyor',
  addReaction: 'Tepki ekle',
  pickerLabel: 'Tepki seçin',
  pickerHint: 'Ok tuşlarıyla gezinin, Enter ile seçin.',
  pickerLoading: 'Tepkiler yükleniyor',
  notQueued: 'Tepki sıraya alınamadı. Yeniden deneyin.',
  notQueuedOutdated: 'Tepki kaydedilmedi: bu sekme eski sürümde kaldı, sayfayı yeniden yükleyin.',
  detailTitle: 'Tepki verenler',
  detailChoose: 'Tepki türü',
  detailListLabel: '{emoji} ile tepki verenler',
  detailLoading: 'Tepki verenler yükleniyor',
  detailEmpty: 'Bu tepkiyi veren kalmadı.',
  detailMore: 'Daha fazla göster',
  detailBusy: 'Çok sık istendi. Biraz sonra yeniden deneyin.',
  detailGone: 'Bu mesaj artık yok.',
  detailFailed: 'Tepki verenler yüklenemedi.',
  detailRetry: 'Yeniden dene',
  close: 'Kapat',
});
