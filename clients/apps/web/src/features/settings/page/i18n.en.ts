// Texts of the settings screen: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'Settings',
  sections: 'Settings sections',
  general: 'General',
  language: 'Language',
  languageSystem: "The browser's language",
  languageTr: 'Türkçe',
  languageEn: 'English',
  theme: 'Theme',
  themeSystem: "The system's theme",
  themeLight: 'Light',
  themeDark: 'Dark',
  keptHere: 'This choice is kept in this browser.',
  keptForYou: 'This choice is kept in this browser, for you only.',
  notifications: 'Notifications',
  notifyEnable: 'Show desktop notifications',
  notifyEnableHint:
    "For new messages you are not reading at the moment, in chats you have not muted. Each chat's notification level is in its menu in the chat list. At “every message”, meetings that start are announced too, and replies in a channel only when they mention you or everyone. At “only when I am mentioned”, messages that mention everyone are announced in groups, not in channels.",
  notifyDenied:
    "The browser blocks notifications for this site. To turn them on, allow notifications in the browser's site settings.",
  notifyUnsupported: 'This browser does not show notifications.',
  notifyAsking: 'The browser asks for permission…',
  notifyContent: 'What a notification shows',
  contentFull: 'The sender and the start of the message',
  contentSender: 'Only the name of the chat',
  contentHidden: 'No details',
  contentHiddenHint: 'It only says "new message"; choose it when others can see your screen.',
  pushTitle: 'While Yankı is closed',
  pushOn:
    'On: this browser shows notifications for new messages and calls even while Yankı is closed.',
  pushPending: 'Setting up…',
  pushOff: 'Off: turn on the notifications above to be notified while Yankı is closed.',
  pushPermission: 'Off: the browser does not allow notifications for this site.',
  pushNotOffered: 'This server does not send browser notifications while Yankı is closed.',
  pushUnsupported: 'This browser cannot be notified while Yankı is closed.',
  pushDesktop:
    'This is the desktop application: Windows shows its notifications; no browser notification is needed.',
  pushRefused:
    "Your organisation does not allow this browser's notification service; nothing arrives while Yankı is closed.",
  pushFailed: 'Could not be set up now; it is tried again shortly.',
  account: 'Account',
  signedInAs: 'You are signed in as {name}.',
  signOut: 'Sign out',
  signingOut: 'Signing out…',
  signOutHint: 'Signing out deletes the chat data kept in this browser.',
} satisfies TranslationOf<typeof tr>;
