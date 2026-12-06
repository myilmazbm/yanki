// Texts of the writing field: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  fieldLabel: 'Write a message',
  placeholder: 'Type a message',
  send: 'Send',
  attach: 'Attach files',
  hint: 'Enter to send, Shift+Enter for a new line',
  offlineHint: 'No connection. What you write is queued and sent when the connection is back.',
  archived: 'This conversation is archived; no new messages can be written.',
  counter: '{used} / {max}',
  tooLong: 'The message is too long. Shorten it and try again.',
  notQueued: 'The message could not be queued. Try again.',
  outdated: 'This tab is out of date. Reload the page to write.',
  hintMentions: 'Enter to send, Shift+Enter for a new line, @ to mention someone',
  replyLabel: 'Write a reply',
  replyPlaceholder: 'Write a reply',
  sendReply: 'Send reply',
  threadsUnavailable: 'Threads become available once the server is updated.',
  tooManyMentions: 'A message can mention at most {max} people.',
  someone: 'User',
} satisfies TranslationOf<typeof tr>;
