// The note of a seat lost with the connection, with the way back: English, key for key with the
// Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  rejoin: 'Join again',
  ended: 'The call has ended.',
  full: 'The call is full; you cannot join right now. You can try again a little later.',
  media: 'Calls are not available right now. Messaging keeps working.',
  network: 'The server could not be reached. Check your connection and try again.',
  busy: 'Too many attempts. Wait a moment and try again.',
  removed: 'You were removed from this call.',
  failed: 'The call could not be joined. Try again.',
} satisfies TranslationOf<typeof tr>;
