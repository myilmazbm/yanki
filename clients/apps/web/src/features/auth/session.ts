import { refreshSession, signOut } from '../../platform/session.ts';
import type { SessionState, SignOutResult } from '../../platform/session.ts';
import type { AppServices } from '../../platform/services.tsx';

/**
 * The sign-in methods' side of the session: Windows sign-in and when it may run silently. The
 * session state itself, the sign-in and sign-out steps and the end of a session live in
 * `platform/session.ts`.
 */

let windowsInFlight: Promise<SessionState> | null = null;

/**
 * Windows integrated sign-in, then the session it created. Concurrent callers share one request
 * (a remounted sign-in page must not start a second Negotiate handshake).
 */
export function signInWithWindows(services: AppServices): Promise<SessionState> {
  windowsInFlight ??= services.auth
    .signInWithWindows()
    .then(() => refreshSession(services))
    .finally(() => {
      windowsInFlight = null;
    });
  return windowsInFlight;
}

/** The user's sign-out; after it the sign-in page does not try Windows sign-in on its own. */
export function signOutUser(services: AppServices): Promise<SignOutResult> {
  return signOut(services, skipSilentWindowsSignIn);
}

/**
 * Ask the server again to end the session after an `unconfirmed` sign-out. Throws when it still
 * cannot be asked.
 */
export async function retryServerSignOut(services: AppServices): Promise<void> {
  await services.auth.signOut();
}

/** `sessionStorage` key: the silent Windows sign-in is not tried again in this tab. */
const SILENT_SKIP_KEY = 'yanki.auth.skipSilentWindows';

/**
 * Whether the sign-in screen may try Windows sign-in on its own. Not after a sign-out (it would
 * sign the user straight back in) and not after it failed once in this tab (a browser outside the
 * intranet zone may answer the challenge with a credential prompt).
 */
export function mayTrySilentWindowsSignIn(): boolean {
  try {
    return window.sessionStorage.getItem(SILENT_SKIP_KEY) === null;
  } catch {
    return false;
  }
}

export function skipSilentWindowsSignIn(): void {
  try {
    window.sessionStorage.setItem(SILENT_SKIP_KEY, '1');
  } catch {
    // Storage refused: the attempt may repeat on the next load; harmless.
  }
}
