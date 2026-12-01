// Texts of the threads: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  replies: { one: '{count} reply', other: '{count} replies' },
  lastReply: 'last reply {time}',
} satisfies TranslationOf<typeof tr>;
