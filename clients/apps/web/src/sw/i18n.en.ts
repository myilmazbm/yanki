// Texts of the service worker's notifications: English, key for key with the source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  newMessage: 'New message',
  newMessageHidden: 'You have a new message.',
  missedCall: 'Missed call',
  incomingCall: 'Incoming call',
  sender: '{name}: {text}',
  calling: '{name} is calling',
  missedFrom: 'Missed call: {name}',
  files: { one: '{count} file', other: '{count} files' },
  filesCaption: '{files}: {text}',
  user: 'User',
  group: 'Group',
  general: 'General',
} satisfies TranslationOf<typeof tr>;
