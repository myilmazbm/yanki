// Texts of the writing field: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  fieldLabel: 'Write a message',
  placeholder: 'Type a message',
  send: 'Send',
  hint: 'Enter to send, Shift+Enter for a new line',
  offlineHint: 'No connection. What you write is queued and sent when the connection is back.',
  archived: 'This conversation is archived; no new messages can be written.',
  counter: '{used} / {max}',
  tooLong: 'The message is too long. Shorten it and try again.',
  notQueued: 'The message could not be queued. Try again.',
} satisfies TranslationOf<typeof tr>;
