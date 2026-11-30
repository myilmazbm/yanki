import { isYankiAuthError } from '@yanki/core';
import type { AuthTranslate } from './messages.ts';

/**
 * The text for a failed password sign-in. Switches on the error's reason and the server's problem
 * `code` (`docs/identity-signin.md`), never on message text. Every credential failure is the same
 * `sign_in_failed` by design: the screen does not tell an unknown user from a wrong password.
 */
export function passwordSignInError(error: unknown, t: AuthTranslate): string {
  if (!isYankiAuthError(error)) return t('unexpected');
  switch (error.reason) {
    case 'rejected':
      return error.code === 'https_required' ? t('httpsRequired') : t('signInFailed');
    case 'rate-limited':
      return error.retryAfterMs === undefined
        ? t('tooManyAttempts')
        : t('tooManyAttemptsFor', { count: Math.ceil(error.retryAfterMs / 1000) });
    case 'unavailable':
      return t('unavailable');
    case 'bad-request':
      // Thrown before any request when the origin is not https (core's rule), or the server's 4xx.
      if (error.status === undefined || error.code === 'https_required') return t('httpsRequired');
      return error.status === 404 ? t('notAvailable') : t('unexpected');
    case 'transport':
      return t('network');
    case 'protocol':
      return t('unexpected');
  }
}
