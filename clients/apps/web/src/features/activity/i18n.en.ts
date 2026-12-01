// Texts of the Activity section: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'Activity',
  listLabel: 'Activity',
  loading: 'Loading activity',
  empty: 'No activity yet. Messages that mention you and replies in your threads show up here.',
  choose: 'Choose an item; the message opens in its conversation.',
  unavailable: 'Activity works once the server is updated.',
  more: 'Show older items',
  mentioned: '{name} mentioned you: {where}',
  everyone: '{name} mentioned everyone: {where}',
  replied: '{name} replied in a thread: {where}',
  notHeld: 'The message is no longer kept on this device.',
  deleted: 'This message was deleted.',
  someone: 'Someone',
  everyoneWord: '@channel',
  unread: 'unread',
} satisfies TranslationOf<typeof tr>;
