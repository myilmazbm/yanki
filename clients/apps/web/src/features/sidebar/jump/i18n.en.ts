// Texts of 'Go to a chat' (a lazy part, with its dialog): English, key for key with the Turkish
// source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  jumpShortcut:
    'Ctrl+G opens it from anywhere, the message field included (Ctrl+K when not typing).',
  jumpTitle: 'Go to a chat',
  jumpDescription: 'Type its name; Enter opens the selected chat.',
  jumpField: 'Chat name',
  jumpResults: 'Matching chats',
  jumpNoMatch: 'No chat has this name.',
} satisfies TranslationOf<typeof tr>;
