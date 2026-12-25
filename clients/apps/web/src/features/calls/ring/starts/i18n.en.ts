// The notification of a meeting that started in a conversation: English, key for key with the
// Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  started: '{name} started a meeting',
  startedNoName: 'A meeting started',
  startedHidden: 'A meeting started.',
  someone: 'Someone',
} satisfies TranslationOf<typeof tr>;
