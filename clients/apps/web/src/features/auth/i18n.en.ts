// Texts of the sign-in screens: English, key for key with the Turkish source.
import type { TranslationOf } from '@yanki/i18n';
import type tr from './i18n.tr.ts';

export default {
  title: 'Sign in',
  tryingWindows: 'Signing in with your Windows account…',
  windowsButton: 'Sign in with your Windows account',
  oidcHeading: 'Sign in with your organisation account',
  oidcButton: 'Sign in with {name}',
  or: 'or',
  ldapHeading: 'User name and password',
  userName: 'User name',
  userNameHint: 'in the form user@corp.example',
  password: 'Password',
  submit: 'Sign in',
  submitting: 'Signing in…',
  userNameShape: 'Write the user name in the form user@corp.example.',
  passwordRequired: 'Enter your password.',
  signInFailed: 'The user name or password is incorrect.',
  tooManyAttempts: 'Too many attempts. Try again in a while.',
  tooManyAttemptsFor: {
    one: 'Too many attempts. Try again in {count} second.',
    other: 'Too many attempts. Try again in {count} seconds.',
  },
  httpsRequired: 'Password sign-in works only over a secure (https) connection.',
  unavailable: 'Sign-in is not possible right now. Try again in a while.',
  notAvailable: 'This sign-in method is not enabled on this server.',
  network: 'The server could not be reached. Check your connection and try again.',
  unexpected: 'An unexpected answer arrived. Try again.',
  windowsRefused: 'Signing in with your Windows account did not work. Try another method.',
  oidcFailed:
    'Signing in with your organisation account did not work. If it keeps happening, contact your administrator.',
  oidcUnavailable:
    'Signing in with your organisation account is not possible right now. Try again in a while or choose another method.',
  oidcExpired: 'This sign-in attempt is no longer valid. Start the sign-in again.',
  oidcProvider: 'The sign-in was not completed at the identity provider. Try again.',
  oidcAccount: 'Your account cannot use {product}. Contact your administrator.',
  sessionRevoked: 'Your session was ended. Sign in again to continue.',
  sessionExpired: 'Your session has expired. Sign in again to continue.',
  signOutUnconfirmed:
    'The sign-out request did not reach the server; your session may still be active there.',
  retrySignOut: 'Try signing out again',
  signOutIncomplete:
    'Some steps of the sign-out did not finish in this browser; local data may not have been deleted. If this is a shared computer, tell your administrator.',
  previousDataLeft:
    'Data of the previous session could not be deleted and is still on this device; close the other {product} tabs and sign in again, and it is deleted when you sign in.',
  signOutDone: 'Signed out.',
} satisfies TranslationOf<typeof tr>;
