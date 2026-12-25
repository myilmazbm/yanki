// The question before a press leaves the call this device is in: the source catalog (Turkish).
// Loaded with the question's lazy chunk. The meeting's sentences and the buttons are the ones of
// the meeting link and of creating a meeting (`meeting/link/i18n.tr.ts`; a test pins it).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  title: 'Aramadasınız',
  startCall: 'Bir aramadasınız. Ondan ayrılıp bu aramayı başlatmak ister misiniz?',
  startMeeting: 'Bir aramadasınız. Ondan ayrılıp bu toplantıyı başlatmak ister misiniz?',
  joinCall: 'Bir aramadasınız. Ondan ayrılıp bu aramaya katılmak ister misiniz?',
  joinMeeting: 'Bir aramadasınız. Ondan ayrılıp bu toplantıya katılmak ister misiniz?',
  answerCall: 'Bir aramadasınız. Ondan ayrılıp bu aramayı yanıtlamak ister misiniz?',
  leaveStart: 'Ayrıl ve başlat',
  leaveJoin: 'Ayrıl ve katıl',
  leaveAnswer: 'Ayrıl ve yanıtla',
  stay: 'Vazgeç',
});
