// Texts of the shell: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  skipToContent: 'Skip to content',
  navLabel: 'Main navigation',
  navChat: 'Chat',
  navTeams: 'Teams',
  navActivity: 'Activity',
  navSearch: 'Search',
  navSettings: 'Settings',
  navAdmin: 'Administration',
  comingSoon: 'coming soon',
  listLabel: 'List',
  connecting: 'Connecting…',
  offline: 'You are offline. The app reconnects when the connection is back.',
  account: "{name}'s account",
  signOut: 'Sign out',
  signingOut: 'Signing out…',
  opening: 'Opening {product}',
  chunkFailed: 'A part of the app could not be loaded; a new version may have been published.',
  reload: 'Reload the page',
  partFailed: 'This part could not be loaded. It will be tried again when the connection is back.',
  appPartFailed: 'The app could not be loaded. It will be tried again when the connection is back.',
  routeError: 'Something went wrong.',
  serverUnreachable: 'The server cannot be reached.',
  retry: 'Try again',
  notFound: 'This page was not found.',
  goHome: 'Go to the start page',
  adminTitle: 'Administration',
  otherTabTitle: '{product} is open in another tab',
  otherTabBody:
    '{product} can be used in one tab at a time. If you use it here, the other tab waits.',
  useHere: 'Use here',
  takingOver: 'Moving to this tab…',
  threadPane: 'Thread',
  threadLoading: 'Loading the thread',
} satisfies TranslationOf<typeof tr>;
