// Texts of the settings screen and of the browser tab (title counter, notifications): the source
// catalog (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  title: 'Ayarlar',
  sections: 'Ayar bölümleri',
  general: 'Genel',
  language: 'Dil',
  languageSystem: 'Tarayıcının dili',
  languageTr: 'Türkçe',
  languageEn: 'English',
  theme: 'Tema',
  themeSystem: 'Sistemin teması',
  themeLight: 'Açık',
  themeDark: 'Koyu',
  keptHere: 'Bu seçim bu tarayıcıda saklanır.',
  keptForYou: 'Bu seçim bu tarayıcıda yalnız sizin için saklanır.',
  notifications: 'Bildirimler',
  notifyEnable: 'Masaüstü bildirimlerini göster',
  notifyEnableHint:
    'Sessize almadığınız sohbetlerde, o an okumadığınız yeni mesajlar için. Her sohbetin bildirim düzeyi sohbet listesindeki menüsündedir.',
  notifyDenied:
    'Tarayıcı bu site için bildirimleri engellemiş. Açmak için tarayıcının site ayarlarından bildirimlere izin verin.',
  notifyUnsupported: 'Bu tarayıcı bildirim göstermiyor.',
  notifyAsking: 'Tarayıcı izin istiyor…',
  notifyContent: 'Bildirimde görünenler',
  contentFull: 'Gönderen ve mesajın başı',
  contentSender: 'Yalnız sohbetin adı',
  contentHidden: 'Hiçbir ayrıntı yok',
  contentHiddenHint: 'Yalnız "yeni mesaj" yazar; ekranı başkaları görebiliyorsa seçin.',
  account: 'Hesap',
  signedInAs: '{name} olarak oturum açtınız.',
  signOut: 'Oturumu kapat',
  signingOut: 'Oturum kapatılıyor…',
  signOutHint: 'Oturumu kapatınca bu tarayıcıdaki sohbet verileri silinir.',
  notifyNewMessage: 'Yeni mesaj',
  notifyHiddenBody: 'Yeni bir mesajınız var.',
  notifySender: '{name}: {text}',
  notifyUser: 'Kullanıcı',
  notifyEveryone: 'kanal',
  notifyGroup: 'Grup',
  notifyGeneral: 'Genel',
});
