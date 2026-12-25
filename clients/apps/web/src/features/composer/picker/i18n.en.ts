// Texts of the writing field's lazy parts: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  everyoneDetail: 'Mentions everyone in the conversation',
  mentionListLabel: 'People to mention',
  mentionLoading: 'Loading people',
  mentionFailed: 'People cannot be loaded right now.',
  mentionNone: 'No one in this conversation matches.',
  mentionTypeName: 'Start typing a name.',
  mentionCount: { one: '{count} suggestion', other: '{count} suggestions' },
  editLabel: 'Edit message',
  editHint: 'Enter to save, Escape to cancel',
  editSave: 'Save',
  editCancel: 'Cancel',
  editEmpty: 'A message cannot be empty. To delete it, use the message menu.',
  editRemoved: 'This message was deleted; the edit cannot be saved. You can copy the text here.',
  editCancelled: 'Edit cancelled.',
} satisfies TranslationOf<typeof tr>;
