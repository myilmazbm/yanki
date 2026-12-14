// Texts of the service worker's notifications (a push while Yankı is closed): the source catalog
// (Turkish). The general sentences are what a notification says when the content cannot be read
// or the person chose to show nothing.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  newMessage: 'Yeni mesaj',
  newMessageHidden: 'Yeni bir mesajınız var.',
  missedCall: 'Cevapsız arama',
  incomingCall: 'Gelen arama',
  sender: '{name}: {text}',
  calling: '{name} arıyor',
  missedFrom: 'Cevapsız arama: {name}',
  files: { other: '{count} dosya' },
  filesCaption: '{files}: {text}',
  user: 'Kullanıcı',
  group: 'Grup',
  general: 'Genel',
});
