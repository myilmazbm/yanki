// Texts of the writing field's lazy parts (the mention picker, the editor of a message): the
// source catalog. Out of the first load with the parts that use them.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  everyoneDetail: 'Konuşmadaki herkese seslenir',
  mentionListLabel: 'Bahsedilecek kişiler',
  mentionLoading: 'Kişiler yükleniyor',
  mentionFailed: 'Kişiler şu an yüklenemiyor.',
  mentionNone: 'Bu sohbette eşleşen kişi yok.',
  mentionTypeName: 'Bir ad yazmaya başlayın.',
  mentionCount: { other: '{count} öneri' },
  editLabel: 'Mesajı düzenle',
  editHint: 'Kaydetmek için Enter, vazgeçmek için Escape',
  editSave: 'Kaydet',
  editCancel: 'Vazgeç',
  editEmpty: 'Mesaj boş olamaz. Silmek için mesajın menüsünü kullanın.',
  editRemoved: 'Bu mesaj silindi; düzenleme kaydedilemez. Metni buradan kopyalayabilirsiniz.',
  editCancelled: 'Düzenleme bırakıldı.',
});
