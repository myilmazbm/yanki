// Texts of the threads: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  replies: { one: '{count} reply', other: '{count} replies' },
  lastReply: 'last reply {time}',
  unseenMention: 'replies mention you',
  unseenEveryone: 'replies mention everyone',
  unseenReply: 'a reply you have not seen',
} satisfies TranslationOf<typeof tr>;
