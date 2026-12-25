// Texts of the call window: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  windowLabel: 'Call: {name}',
  minimise: 'Minimise',
  connecting: 'Connecting…',
  reconnecting: 'Reconnecting…',
  connectionLost: 'The audio and video connection dropped. Finding the call again…',
  waiting: 'Waiting for the others…',
  otherDropped: "{name}'s connection dropped; waiting for them to come back. You can hang up.",
  audioBlocked: 'The browser did not start the call’s sound.',
  audioStart: 'Turn on sound',
  devices: 'Devices',
  retry: 'Try again',
  viewerNote:
    'You join as a viewer: you see and hear the meeting; your microphone and camera stay off.',

  checkTitle: 'Before you join',
  checkJoin: 'Join',
  checkLeave: 'Leave',
  checkShowAgain: 'Show this check before meetings and before joining a call',
  cameraOffPreview: 'Camera off',

  endTitle: 'End the call for everyone?',
  endBody: 'The call ends for everyone in it.',
  endConfirm: 'End for everyone',
  endCancel: 'Cancel',

  micWaiting:
    'The microphone has not been allowed yet. Turn it on, and choose “Allow” if you are asked.',
  cameraWaiting:
    'The camera has not been allowed yet. Turn it on, and choose “Allow” if you are asked.',
  speakerWaiting:
    'Speakers are listed once the microphone is allowed. Until then the sound comes from the system’s default speaker.',

  micWaitingShort: 'Not allowed yet: turn the microphone on',
  cameraWaitingShort: 'Not allowed yet: turn the camera on',
  speakerWaitingShort: 'Listed once the microphone is allowed',

  micDenied:
    'The browser does not allow the microphone. Allow it from the site icon (the lock) in the address bar, then try again.',
  cameraDenied:
    'The browser does not allow the camera. Allow it from the site icon (the lock) in the address bar, then try again.',
  micSystem:
    'Windows blocks access to the microphone. Turn on access, and access for desktop apps, in Settings > Privacy & security > Microphone, then try again.',
  cameraSystem:
    'Windows blocks access to the camera. Turn on access, and access for desktop apps, in Settings > Privacy & security > Camera, then try again.',
  micInUse:
    'The microphone could not be started. Another program may be using it: close that program. Otherwise check that access is on in Windows’ privacy setting (Settings > Privacy & security > Microphone).',
  cameraInUse:
    'The camera could not be started. Another program may be using it: close that program. Otherwise check that access is on in Windows’ privacy setting (Settings > Privacy & security > Camera).',
  micNone: 'No microphone was found. Plug one in or choose another.',
  cameraNone: 'No camera was found. Plug one in or choose another.',
  micFailed: 'The microphone could not be opened. Try again.',
  cameraFailed: 'The camera could not be opened. Try again.',
} satisfies TranslationOf<typeof tr>;
