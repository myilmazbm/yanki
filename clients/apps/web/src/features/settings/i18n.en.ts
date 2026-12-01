// Texts of the settings screen and of the browser tab: English, key for key with the source.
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
    "For new messages you are not reading at the moment, in chats you have not muted. Each chat's notification level is in its menu in the chat list.",
  notifyDenied:
    "The browser blocks notifications for this site. To turn them on, allow notifications in the browser's site settings.",
  notifyUnsupported: 'This browser does not show notifications.',
  notifyAsking: 'The browser asks for permission…',
  notifyContent: 'What a notification shows',
  contentFull: 'The sender and the start of the message',
  contentSender: 'Only the name of the chat',
  contentHidden: 'No details',
  contentHiddenHint: 'It only says "new message"; choose it when others can see your screen.',
  account: 'Account',
  signedInAs: 'You are signed in as {name}.',
  signOut: 'Sign out',
  signingOut: 'Signing out…',
  signOutHint: 'Signing out deletes the chat data kept in this browser.',
  notifyNewMessage: 'New message',
  notifyHiddenBody: 'You have a new message.',
  notifySender: '{name}: {text}',
  notifyUser: 'User',
  notifyEveryone: 'channel',
  notifyGroup: 'Group',
  notifyGeneral: 'General',
} satisfies TranslationOf<typeof tr>;
