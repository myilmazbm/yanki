// Texts of the desktop application's update note: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  available:
    'A new version of Yankı ({version}) is out. Your IT department will update the application on this computer.',
  downloading: 'A new version of Yankı ({version}) is being prepared.',
  ready: 'The new version is ready. Yankı will restart when you are away from the computer.',
  restarting: 'Yankı is restarting for the new version…',
  updated: 'Yankı was updated to version {version}.',
} satisfies TranslationOf<typeof tr>;
