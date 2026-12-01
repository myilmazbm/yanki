// Texts of a message's actions, its delete dialog and its refused-change note: English, key for
// key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  actionsLabel: 'Message actions',
  replyInThread: 'Reply in thread',
  moreActions: 'More actions',
  edit: 'Edit',
  editWindowPassed: 'The time to edit has passed',
  delete: 'Delete',
  removeAsModerator: 'Remove as a moderator',
  showReactions: 'Show who reacted',
  copyLink: 'Copy link to message',
  linkCopied: 'Link to the message copied.',
  linkCopyFailed:
    'The link could not be copied. The browser did not allow writing to the clipboard.',
  deleteTitle: 'Delete the message?',
  deleteBody: 'The message is deleted for everyone in the conversation. This cannot be undone.',
  removeTitle: 'Remove the message?',
  removeBody:
    'The message is removed for everyone and “removed by an administrator” is shown in its place. The removal is recorded in the audit log.',
  cancel: 'Cancel',
  confirmDelete: 'Delete',
  confirmRemove: 'Remove',
  deletedAnnounce: 'Message deleted.',
  removedAnnounce: 'Message removed.',
  notQueued: 'The change could not be queued. Try again.',
  notQueuedOutdated: 'Nothing was changed: this tab is out of date. Reload the page.',
  failedEdit: 'The edit was not saved: {reason}',
  failedDelete: 'The message was not deleted: {reason}',
  failedReaction: 'The reaction was not saved: {reason}',
  opForbidden: 'you are not allowed to, or the time for it has passed',
  opNotFound: 'the message no longer exists',
  opTooLong: 'the message is too long',
  opTooManyReactions: 'this message cannot take more different reactions',
  opInvalid: 'the server found the request invalid',
  opOther: 'the server did not accept it',
  dismiss: 'Dismiss',
} satisfies TranslationOf<typeof tr>;
