// Texts of the call window (m5-web-call): the source catalog (Turkish). Loaded with the window's
// lazy chunk.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  windowLabel: 'Arama: {name}',
  minimise: 'Küçült',
  connecting: 'Bağlanıyor…',
  reconnecting: 'Yeniden bağlanıyor…',
  connectionLost: 'Ses ve görüntü bağlantısı koptu. Arama yeniden aranıyor…',
  waiting: 'Diğer kişiler bekleniyor…',
  otherDropped:
    '{name} adlı kişinin bağlantısı koptu, geri dönmesi bekleniyor. İsterseniz aramayı kapatabilirsiniz.',
  audioBlocked: 'Tarayıcı aramanın sesini başlatmadı.',
  audioStart: 'Sesi aç',
  devices: 'Aygıtlar',
  retry: 'Yeniden dene',
  viewerNote:
    'İzleyici olarak katılıyorsunuz: toplantıyı görür ve duyarsınız; mikrofonunuz ve kameranız açılmaz.',

  // Before joining.
  checkTitle: 'Katılmadan önce',
  checkJoin: 'Katıl',
  checkLeave: 'Ayrıl',
  checkShowAgain: 'Toplantılardan ve süren bir aramaya katılmadan önce bu denetimi göster',
  cameraOffPreview: 'Kamera kapalı',

  // Ending for everyone, asked once.
  endTitle: 'Arama herkes için bitirilsin mi?',
  endBody: 'Arama, içindeki herkes için sona erer.',
  endConfirm: 'Herkes için bitir',
  endCancel: 'Vazgeç',

  // The browser shows no devices before it is allowed to.
  micWaiting: 'Mikrofona henüz izin verilmedi. Mikrofonu açın; izin sorulursa “İzin ver” deyin.',
  cameraWaiting: 'Kameraya henüz izin verilmedi. Kamerayı açın; izin sorulursa “İzin ver” deyin.',
  speakerWaiting:
    'Hoparlörler mikrofona izin verilince listelenir. Ses şimdilik sistemin varsayılan hoparlöründen gelir.',

  // The same in one line of the menu.
  micWaitingShort: 'Henüz izin verilmedi: mikrofonu açın',
  cameraWaitingShort: 'Henüz izin verilmedi: kamerayı açın',
  speakerWaitingShort: 'Mikrofona izin verilince listelenir',

  // A microphone or camera that could not be used, in words a person can act on.
  micDenied:
    'Tarayıcı mikrofona izin vermiyor. Adres çubuğundaki site simgesinden (kilit) mikrofona izin verin, sonra yeniden deneyin.',
  cameraDenied:
    'Tarayıcı kameraya izin vermiyor. Adres çubuğundaki site simgesinden (kilit) kameraya izin verin, sonra yeniden deneyin.',
  micSystem:
    'Windows mikrofona erişimi engelliyor. Ayarlar > Gizlilik ve güvenlik > Mikrofon bölümünde erişimi ve masaüstü uygulamalarının erişimini açın, sonra yeniden deneyin.',
  cameraSystem:
    'Windows kameraya erişimi engelliyor. Ayarlar > Gizlilik ve güvenlik > Kamera bölümünde erişimi ve masaüstü uygulamalarının erişimini açın, sonra yeniden deneyin.',
  micInUse:
    'Mikrofon başlatılamadı. Başka bir program kullanıyor olabilir: o programı kapatın. Değilse Windows’un gizlilik ayarında (Ayarlar > Gizlilik ve güvenlik > Mikrofon) erişimin açık olduğuna bakın.',
  cameraInUse:
    'Kamera başlatılamadı. Başka bir program kullanıyor olabilir: o programı kapatın. Değilse Windows’un gizlilik ayarında (Ayarlar > Gizlilik ve güvenlik > Kamera) erişimin açık olduğuna bakın.',
  micNone: 'Mikrofon bulunamadı. Bir mikrofon takın ya da başkasını seçin.',
  cameraNone: 'Kamera bulunamadı. Bir kamera takın ya da başkasını seçin.',
  micFailed: 'Mikrofon açılamadı. Yeniden deneyin.',
  cameraFailed: 'Kamera açılamadı. Yeniden deneyin.',
});
