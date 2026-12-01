// Texts of the reactions: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  summaryLabel: 'Reactions',
  chipLabel: { one: '{emoji} {count} reaction', other: '{emoji} {count} reactions' },
  chipMine: 'including yours',
  chipPending: 'saving',
  addReaction: 'Add reaction',
  pickerLabel: 'Choose a reaction',
  pickerHint: 'Move with the arrow keys, choose with Enter.',
  pickerLoading: 'Loading reactions',
  notQueued: 'The reaction could not be queued. Try again.',
  notQueuedOutdated: 'The reaction was not saved: this tab is out of date. Reload the page.',
  detailTitle: 'Who reacted',
  detailChoose: 'Reaction',
  detailListLabel: 'People who reacted with {emoji}',
  detailLoading: 'Loading who reacted',
  detailEmpty: 'No one has this reaction any more.',
  detailMore: 'Show more',
  detailBusy: 'Asked too often. Try again in a moment.',
  detailGone: 'This message no longer exists.',
  detailFailed: 'Who reacted could not be loaded.',
  detailRetry: 'Try again',
  close: 'Close',
} satisfies TranslationOf<typeof tr>;
