// Texts every place that turns a message into words shares: English, key for key with the Turkish
// source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  everyone: '@channel',
  fileOne: 'File: {name}',
  fileMany: { one: '{count} file', other: '{count} files' },
} satisfies TranslationOf<typeof tr>;
