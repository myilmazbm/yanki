// Texts of the settings screen (a lazy part): the source catalog. The browser tab's and the
// notifications' texts stay in `../i18n.tr.ts` (first load).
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
    'Sessize almadığınız sohbetlerde, o an okumadığınız yeni mesajlar için. Her sohbetin bildirim düzeyi sohbet listesindeki menüsündedir. “Bütün mesajlar” düzeyinde başlayan toplantılar da bildirilir; bir kanaldaki yanıtlar yalnız sizden bahsedilince ya da herkese seslenilince. “Yalnız benden bahsedilince” düzeyinde herkese seslenen mesajlar gruplarda bildirilir, kanallarda bildirilmez.',
  notifyDenied:
    'Tarayıcı bu site için bildirimleri engellemiş. Açmak için tarayıcının site ayarlarından bildirimlere izin verin.',
  notifyUnsupported: 'Bu tarayıcı bildirim göstermiyor.',
  notifyAsking: 'Tarayıcı izin istiyor…',
  notifyContent: 'Bildirimde görünenler',
  contentFull: 'Gönderen ve mesajın başı',
  contentSender: 'Yalnız sohbetin adı',
  contentHidden: 'Hiçbir ayrıntı yok',
  contentHiddenHint: 'Yalnız "yeni mesaj" yazar; ekranı başkaları görebiliyorsa seçin.',
  pushTitle: 'Yankı kapalıyken',
  pushOn:
    'Açık: bu tarayıcı, Yankı kapalıyken de yeni mesajlar ve aramalar için bildirim gösterir.',
  pushPending: 'Hazırlanıyor…',
  pushOff: 'Kapalı: Yankı kapalıyken bildirim almak için yukarıdaki bildirimleri açın.',
  pushPermission: 'Kapalı: tarayıcının bu site için bildirim izni yok.',
  pushNotOffered: 'Bu sunucu, Yankı kapalıyken tarayıcıya bildirim göndermiyor.',
  pushUnsupported: 'Bu tarayıcı, Yankı kapalıyken bildirim alamıyor.',
  pushDesktop:
    'Bu masaüstü uygulamasıdır: bildirimlerini Windows gösterir, tarayıcı bildirimine gerek yok.',
  pushRefused:
    'Kurumunuz bu tarayıcının bildirim hizmetine izin vermiyor; Yankı kapalıyken bildirim gelmez.',
  pushFailed: 'Şu an kurulamadı; biraz sonra yeniden denenecek.',
  account: 'Hesap',
  signedInAs: '{name} olarak oturum açtınız.',
  signOut: 'Oturumu kapat',
  signingOut: 'Oturum kapatılıyor…',
  signOutHint: 'Oturumu kapatınca bu tarayıcıdaki sohbet verileri silinir.',
});
