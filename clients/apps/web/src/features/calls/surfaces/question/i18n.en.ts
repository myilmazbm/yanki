// The question before a press leaves the call this device is in: English, key for key with the
// Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'You are in a call',
  startCall: 'You are in a call. Leave it and start this call?',
  startMeeting: 'You are in a call. Leave it and start this meeting?',
  joinCall: 'You are in a call. Leave it and join this call?',
  joinMeeting: 'You are in a call. Leave it and join this meeting?',
  answerCall: 'You are in a call. Leave it and answer this call?',
  leaveStart: 'Leave and start',
  leaveJoin: 'Leave and join',
  leaveAnswer: 'Leave and answer',
  stay: 'Cancel',
} satisfies TranslationOf<typeof tr>;
