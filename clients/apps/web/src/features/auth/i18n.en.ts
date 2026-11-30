import type { AuthMessages } from './i18n.tr.ts';

export const en: AuthMessages = {
  title: 'Sign in to Yankı',
  tryingWindows: 'Signing in with your Windows account…',
  windowsButton: 'Sign in with your Windows account',
  oidcHeading: 'Sign in with your organisation account',
  oidcButton: (name) => `Sign in with ${name}`,
  ldapHeading: 'User name and password',
  userName: 'User name',
  userNameHint: 'in the form user@corp.example',
  password: 'Password',
  submit: 'Sign in',
  submitting: 'Signing in…',
  userNameShape: 'Write the user name in the form user@corp.example.',
  passwordRequired: 'Enter your password.',
  signInFailed: 'The user name or password is incorrect.',
  tooManyAttempts: (seconds) =>
    seconds === undefined
      ? 'Too many attempts. Try again in a while.'
      : `Too many attempts. Try again in ${String(seconds)} seconds.`,
  httpsRequired: 'Password sign-in works only over a secure (https) connection.',
  unavailable: 'Sign-in is not possible right now. Try again in a while.',
  notAvailable: 'This sign-in method is not enabled on this server.',
  network: 'The server could not be reached. Check your connection and try again.',
  unexpected: 'An unexpected answer arrived. Try again.',
  windowsRefused: 'Signing in with your Windows account did not work. Try another method.',
  signOutUnconfirmed:
    'The sign-out request did not reach the server; your session may still be active there.',
  retrySignOut: 'Try signing out again',
  signOutDone: 'Signed out.',
};
