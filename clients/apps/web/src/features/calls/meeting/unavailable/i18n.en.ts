// Texts of a meeting's link where meetings do not exist: English, key for key with the Turkish
// source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  meetingsUnavailable: 'Meetings are not available on this server.',
} satisfies TranslationOf<typeof tr>;
