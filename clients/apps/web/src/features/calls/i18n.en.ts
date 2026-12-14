// Texts of the calls chunk: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  ringTitle: '{name} is calling',
  ringTitleUnknown: 'Incoming call',
  ringNoticeTitle: '{name} is calling',
  ringNoticeBody: 'Audio call',
  ringNoticeGroupBody: 'Audio call · {conversation}',
  ringNoticeHiddenBody: 'Incoming call',
  missedNoticeTitle: 'Missed call',
  missedNoticeBody: '{name}',
  missedNoticeGroupBody: '{name} · {conversation}',
  missedNoticeHiddenBody: 'You have a missed call.',
  someone: 'Someone',

  answeredElsewhere: 'The call was answered on another of your devices.',
  callsRegion: 'Call',
  close: 'Close',

  problemEnded: 'The call has ended.',
  problemElsewhere: 'The call was answered on another of your devices.',
  problemFull: 'The call is full; you cannot join right now. You can try again a little later.',
  problemMedia: 'Calls are not available right now. Messaging keeps working.',
  problemRemoved: 'You were removed from this call.',
  problemNetwork: 'The server could not be reached. Check your connection and try again.',
  problemBusy: 'Too many attempts. Wait a moment and try again.',
  problemUnavailable: 'Calls are not available on this server.',
  problemFailed: 'The call could not be answered. Try again.',
  declineFailed: 'The call could not be declined; it may keep ringing on your other devices.',

  standInBody: 'You are in the call. Audio and video are not in this version yet.',
  standInLeave: 'Leave',
  outEnded: 'The call has ended.',
  outElsewhere: 'The call continues on another of your devices.',
  outRemoved: 'You were removed from the call.',
  outSignedOut: 'You left the call because the session ended.',
  dismiss: 'Close',
  untitledCall: 'Call',

  roomOpening: 'Opening the call…',
  roomFailed: 'The call screen could not be loaded. You can leave the call or try again.',
  roomLeave: 'Leave',
} satisfies TranslationOf<typeof tr>;
