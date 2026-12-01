// Texts of the reaction picker and the dialog of who reacted (loaded with it, out of the first load): the source catalog.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  addReaction: 'Tepki ekle',
  pickerLabel: 'Tepki seçin',
  pickerHint: 'Ok tuşlarıyla gezinin, Enter ile seçin.',
  pickerLoading: 'Tepkiler yükleniyor',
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
