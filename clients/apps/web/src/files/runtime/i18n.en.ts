// Texts of the uploads in the writing field: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  pastedName: 'Image {stamp}',
  trayLabel: 'Files to send',
  preparing: { one: 'Preparing {count} file', other: 'Preparing {count} files' },
  uploading: '{percent}% uploaded',
  uploaded: 'Uploaded',
  waitingOthers: 'Uploaded; waiting for the other files',
  outgoing: 'Will be sent when the upload finishes',
  outgoingStopped: 'A file could not be uploaded: will be sent once it is tried again or removed',
  remove: 'Remove',
  removeFile: 'Remove {name}',
  retry: 'Try again',
  retryFile: 'Upload {name} again',
  cancel: 'Cancel',
  dismiss: 'Close',
  progressLabel: 'Uploading {name}',
  refusedFeatureLevel: 'Sending files needs the server to be updated.',
  refusedTooMany: 'At most 10 files can go in one message. Choose fewer files.',
  refusedEmpty: '“{name}” is empty or a folder and cannot be sent.',
  refusedTooLarge: '“{name}” is too large to send (known limit: {max}).',
  refusedCaption: 'Your text is too long for a caption. Shorten it and add the files again.',
  refusedOther: 'The files could not be prepared. Add them again.',
  failedExpired: 'The upload expired; add the file again.',
  failedBlocked: 'This file type cannot be sent (blocked by the administrator).',
  failedTooLarge: 'The file is larger than allowed (known limit: {max}).',
  failedTooManyUnsent:
    'The server did not take the file: your unsent uploads are at the limit, or the file is larger than the server accepts now. Finish or cancel the sends that are waiting; if that does not help, reload the page and try again.',
  failedForbidden: 'Files cannot be sent to this conversation.',
  failedNotFound: 'The conversation or the upload no longer exists.',
  failedNetwork: 'The connection was lost; the upload stopped.',
  failedUnreadable: 'The file could not be read; it may have changed or moved.',
  failedRejected: 'The server did not accept the file.',
  notQueued: 'The files were uploaded but the message could not be queued.',
  notQueuedCaption:
    'The files were uploaded but the caption is too long. If you cancel, the text goes back into the field.',
  interrupted:
    'The upload was cancelled because the page was reloaded. Add the files again: {names}',
  announceQueued: 'Files uploaded, sending the message.',
  announceOutgoing: 'The message will be sent once the files are uploaded.',
  announceFailed: '{name} could not be uploaded.',
  sendBlocked: 'Not sent: first try this file again or remove it.',
} satisfies TranslationOf<typeof tr>;
