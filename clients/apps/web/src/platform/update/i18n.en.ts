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
  failed:
    'The new version of Yankı ({version}) could not be installed on this computer; the version you use keeps working. You can try again with “Try the update again” in the tray icon’s menu, or contact your IT department.',
} satisfies TranslationOf<typeof tr>;
