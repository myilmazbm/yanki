// Texts of the settings screen and of the browser tab: English, key for key with the source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  notifyNewMessage: 'New message',
  notifyHiddenBody: 'You have a new message.',
  notifySender: '{name}: {text}',
  notifyUser: 'User',
  notifyGroup: 'Group',
  notifyGeneral: 'General',
} satisfies TranslationOf<typeof tr>;
