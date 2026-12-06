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
});
