// Texts of the reaction picker and the dialog of who reacted: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  addReaction: 'Add reaction',
  pickerLabel: 'Choose a reaction',
  pickerHint: 'Move with the arrow keys, choose with Enter.',
  pickerLoading: 'Loading reactions',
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
