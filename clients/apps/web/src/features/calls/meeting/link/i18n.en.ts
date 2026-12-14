// Texts of a meeting's link: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  linkTitle: 'Meeting link',
  linkJoining: 'Joining the meeting…',
  linkInCall: 'You are in a call. Leave it and join this meeting?',
  linkJoin: 'Leave and join',
  linkCancel: 'Cancel',
  linkClose: 'Close',
  linkNotFound: 'This meeting link is not valid, or the meeting no longer exists.',
  linkEnded: 'This meeting has ended.',
  linkRemoved: 'The host removed you from this meeting; you cannot join it again.',
  linkFull: 'The meeting is full. You can try again a little later.',
  linkMedia: 'Meetings are not available right now. Messaging keeps working.',
  linkUnavailable: 'Meetings are not available on this server.',
  linkBusy: 'Too many attempts. Wait a moment and try again.',
  linkNetwork: 'The server could not be reached. Check your connection and try again.',
  linkFailed: 'The meeting could not be joined. Try again.',
  linkRetry: 'Try again',
  createTitle: 'New meeting',
  createName: 'Title (optional)',
  createWebinar: 'Webinar: only hosts speak, everyone else watches',
  createStart: 'Start the meeting',
  createFailed: 'The meeting could not be started. Try again.',
  createNameTooLong: 'The title can be at most {max} characters.',
  createInCall: 'You are in a call. Leave it and start this meeting?',
  createLeaveStart: 'Leave and start',
  createTitleRefused: 'The server did not accept this title. Try a shorter one.',
} satisfies TranslationOf<typeof tr>;
