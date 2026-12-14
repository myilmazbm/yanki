// Texts every place that turns a message into words shares: English, key for key with the Turkish
// source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  everyone: '@channel',
  fileOne: 'File: {name}',
  fileMany: { one: '{count} file', other: '{count} files' },
  callCall: 'Call',
  callMeeting: 'Meeting',
  callLine: '{what}, {how}',
  callMissed: 'not answered',
  callDeclined: 'declined',
  callCancelled: 'the caller hung up',
  callFailed: 'could not be set up',
  callCut: 'cut off after {duration}',
} satisfies TranslationOf<typeof tr>;
