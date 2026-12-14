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
  durationJoin: '{first} {second}',
  secondsShort: '{count} s',
  minutesShort: '{count} min',
  hoursShort: '{count} h',
  seconds: { one: '{count} second', other: '{count} seconds' },
  minutes: { one: '{count} minute', other: '{count} minutes' },
  hours: { one: '{count} hour', other: '{count} hours' },
} satisfies TranslationOf<typeof tr>;
