// Texts every place that turns a message into words shares: the source catalog (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  /**
   * The word a mention of everyone (`<@everyone>`) is shown as, its "@" included (P20 (ha) 4):
   * the timeline, the chat list's last line, the notification, the activity line, the composer's
   * picker and the search snippet all read it here; no other catalog holds it.
   */
  everyone: '@kanal',
  /** A file message as one line (the chat list, the notification, the activity view; M4). */
  fileOne: 'Dosya: {name}',
  fileMany: { other: '{count} dosya' },
  /**
   * A call card as one line (M5, `callLine`): what the call was, then how it ended. It tells about
   * the call, never about the reader (docs/protocol.md "Arama kartı ve konuşmada süren arama").
   */
  callCall: 'Arama',
  callMeeting: 'Toplantı',
  callLine: '{what}, {how}',
  callMissed: 'yanıtlanmadı',
  callDeclined: 'reddedildi',
  callCancelled: 'arayan vazgeçti',
  callFailed: 'kurulamadı',
  callCut: '{duration} sonra kesildi',
  /** A duration's parts, short (the line) and spelled out (a screen reader's sentence). */
  durationJoin: '{first} {second}',
  secondsShort: '{count} sn',
  minutesShort: '{count} dk',
  hoursShort: '{count} sa',
  seconds: { other: '{count} saniye' },
  minutes: { other: '{count} dakika' },
  hours: { other: '{count} saat' },
});
