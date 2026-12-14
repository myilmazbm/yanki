// Texts of the calls chunk (the ring, the call notices, the call window's stand-in): the source
// catalog (Turkish). Loaded with the chunk, out of the first load.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  // The ring: the tab's title, the notification, the shell's notification.
  ringTitle: '{name} arıyor',
  ringTitleUnknown: 'Gelen arama',
  ringNoticeTitle: '{name} arıyor',
  ringNoticeBody: 'Sesli arama',
  ringNoticeGroupBody: 'Sesli arama · {conversation}',
  ringNoticeHiddenBody: 'Gelen arama',
  missedNoticeTitle: 'Cevapsız arama',
  missedNoticeBody: '{name}',
  missedNoticeGroupBody: '{name} · {conversation}',
  missedNoticeHiddenBody: 'Cevapsız bir aramanız var.',
  someone: 'Biri',

  // What happened to a ring, said briefly.
  answeredElsewhere: 'Arama başka bir cihazınızda yanıtlandı.',
  callsRegion: 'Arama',
  close: 'Kapat',

  // Why an answer (or a decline) did not go through.
  problemEnded: 'Arama sona erdi.',
  problemElsewhere: 'Arama başka bir cihazınızda yanıtlandı.',
  problemFull: 'Arama dolu; şu an katılamazsınız. Biraz sonra yeniden deneyebilirsiniz.',
  problemMedia: 'Aramalar şu an kullanılamıyor. Mesajlaşma çalışmaya devam ediyor.',
  problemRemoved: 'Bu aramadan çıkarıldınız.',
  problemNetwork: 'Sunucuya ulaşılamadı. Bağlantınızı denetleyip yeniden deneyin.',
  problemBusy: 'Çok sık denendi. Biraz bekleyip yeniden deneyin.',
  problemUnavailable: 'Aramalar bu sunucuda kullanılamıyor.',
  problemFailed: 'Arama yanıtlanamadı. Yeniden deneyin.',
  declineFailed: 'Arama reddedilemedi; öteki cihazlarınızda çalmaya devam edebilir.',

  // The call window's stand-in (m5-web-call replaces it).
  standInBody: 'Aramadasınız. Ses ve görüntü bu sürümde henüz yok.',
  standInLeave: 'Ayrıl',
  outEnded: 'Arama bitti.',
  outElsewhere: 'Arama başka bir cihazınızda sürüyor.',
  outRemoved: 'Aramadan çıkarıldınız.',
  outSignedOut: 'Oturum kapandığı için aramadan çıkıldı.',
  dismiss: 'Kapat',
  untitledCall: 'Arama',

  // The call window's frame (m5-web-call): while the window's code loads, or when it could not.
  roomOpening: 'Arama açılıyor…',
  roomFailed: 'Arama ekranı yüklenemedi. Aramadan ayrılabilir ya da yeniden deneyebilirsiniz.',
  roomLeave: 'Ayrıl',
});
