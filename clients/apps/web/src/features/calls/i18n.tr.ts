// Texts of the calls chunk (the ring, the call notices, the call window's stand-in): the source
// catalog (Turkish). Loaded with the chunk, out of the first load.
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  // The ring: the tab's title, the notification, the shell's notification.
  ringTitle: '{name} arıyor',
  ringTitleUnknown: 'Gelen arama',
  ringNoticeTitle: '{name} arıyor',
  ringNoticeBody: 'Gelen arama',
  ringNoticeGroupBody: 'Gelen arama · {conversation}',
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

  // Why this device is out of its call (the call window's note), and the window's own words.
  outEnded: 'Arama bitti.',
  outDropped: 'Bağlantınız koptuğu için aramadan çıktınız; arama sürüyor.',
  outNotMember: 'Bu konuşmanın artık üyesi olmadığınız için aramadan çıktınız.',
  outElsewhere: 'Arama başka bir cihazınızda sürüyor.',
  outRemoved: 'Toplantı sahibi sizi toplantıdan çıkardı.',
  outSignedOut: 'Oturum kapandığı için aramadan çıkıldı.',
  dismiss: 'Kapat',
  untitledCall: 'Arama',

  // The surfaces in a conversation (m5-web-surfaces): the header's buttons, the "live, join" band
  // above the timeline, "call back" on a call card, and what a refused start or join says.
  // Not a bare "Ara": that is also the search's word, and the header's button is an icon whose
  // label is all a screen reader says.
  startCall: 'Arama başlat (çaldır)',
  startMeeting: 'Toplantı başlat',
  joinCall: 'Katıl',
  joinHere: 'Buraya taşı',
  answerCall: 'Yanıtla',
  returnToCall: 'Aramaya dön',
  callBack: 'Geri ara',
  bandCall: 'Bu konuşmada bir arama sürüyor.',
  bandMeeting: 'Bu konuşmada bir toplantı sürüyor.',
  bandHere: 'Bu aramadasınız (bu cihazda).',
  bandElsewhere:
    'Bu aramadasınız, başka bir cihazınızda. Burada katılırsanız arama bu cihaza taşınır.',
  bandSince: 'Başlangıç: {time}',
  ringNotAllowed:
    'Bu konuşmada kimse çaldırılamaz. Toplantı başlatabilirsiniz: üyeler onu konuşmanın üstünde görür ve katılır.',
  startFailed: 'Arama başlatılamadı. Yeniden deneyin.',
  startForbidden: 'Bu konuşmada arama başlatılamaz.',
  startNotFound: 'Bu konuşma bulunamadı ya da artık üyesi değilsiniz.',
  joinFailed: 'Aramaya katılınamadı. Yeniden deneyin.',
  joinForbidden: 'Bu aramaya katılamazsınız.',

  // The call window's frame (m5-web-call): while the window's code loads, or when it could not.
  roomOpening: 'Arama açılıyor…',
  roomFailed: 'Arama ekranı yüklenemedi. Aramadan ayrılabilir ya da yeniden deneyebilirsiniz.',
  roomLeave: 'Ayrıl',
});
