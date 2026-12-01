// Texts of the reactions: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  summaryLabel: 'Reactions',
  chipLabel: { one: '{emoji} {count} reaction', other: '{emoji} {count} reactions' },
  chipMine: 'including yours',
  chipPending: 'saving',
  notQueued: 'The reaction could not be queued. Try again.',
  notQueuedOutdated: 'The reaction was not saved: this tab is out of date. Reload the page.',
} satisfies TranslationOf<typeof tr>;
