import type { CurrentSessionResponse } from '@yanki/core';
import { useSyncExternalStore } from 'react';
import type { AppServices } from '../../platform/services.tsx';

/**
 * Who is signed in, as the screens see it. The server's `GET /api/v1/auth/session` is the truth:
 * it is asked once per page load (and after each sign-in); the cookie itself is out of script's
 * reach. The router reads it only through {@link ensureSession} and {@link useSession}. How the
 * chat data layer attaches to sign-in and sign-out (this file, the guard in `router/roots.ts` or a
 * registration point in `platform/`) is not decided yet.
 */
export type SessionState =
  | { readonly status: 'unknown' }
  | { readonly status: 'signed-out' }
  | { readonly status: 'signed-in'; readonly session: CurrentSessionResponse };

let state: SessionState = { status: 'unknown' };
const listeners = new Set<() => void>();

function setState(next: SessionState): void {
  state = next;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function getSessionState(): SessionState {
  return state;
}

export function useSession(): SessionState {
  return useSyncExternalStore(subscribe, getSessionState);
}

/** Forget the cached answer (tests, or when the server says the session ended). */
export function resetSession(): void {
  setState({ status: 'unknown' });
}

let pending: Promise<SessionState> | null = null;

/**
 * The current session, asking the server at most once at a time. A transport or server error
 * propagates (the router shows it with a retry); only the server's 401 means "signed out".
 */
export function ensureSession(services: AppServices): Promise<SessionState> {
  if (state.status !== 'unknown') return Promise.resolve(state);
  pending ??= services.auth
    .getSession()
    .then((session) => {
      setState(session === null ? { status: 'signed-out' } : { status: 'signed-in', session });
      return state;
    })
    .finally(() => {
      pending = null;
    });
  return pending;
}

/** After a sign-in endpoint answered: read the session it created. */
export async function refreshSession(services: AppServices): Promise<SessionState> {
  resetSession();
  return ensureSession(services);
}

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

/**
 * Work that must finish before the server session ends (T13: warn about a non-empty operation
 * queue, stop the engine, delete the local database). Steps run one after another in the order
 * they were registered and are never rolled back.
 *
 * - Resolving `'continue'` lets the sign-out go on.
 * - Resolving `'cancel'` cancels the sign-out quietly (the user chose to stay, for example at the
 *   queue warning): no later step runs and the app stays as it is. A step that can cancel must
 *   therefore be registered before any step that tears something down.
 * - Throwing is a failure, not a cancel: the later steps are skipped, but the server session is
 *   still ended and the app leaves the shell, because earlier steps may already have stopped or
 *   deleted something. The error comes back in {@link SignOutResult.stepError}.
 */
export type SignOutStep = () => Promise<'continue' | 'cancel'>;

const signOutSteps: SignOutStep[] = [];

/** @returns a function that removes the step. */
export function registerSignOutStep(step: SignOutStep): () => void {
  signOutSteps.push(step);
  return () => {
    const index = signOutSteps.indexOf(step);
    if (index >= 0) signOutSteps.splice(index, 1);
  };
}

/**
 * How a sign-out ended. `cancelled`: a step cancelled, nothing else happened. `signed-out`: the
 * server ended the session. `unconfirmed`: the server could not be asked or refused (transport
 * error, 5xx); the session may still be active there. In both of the last two the app is signed
 * out locally and must leave the shell (the steps that ran are not undone).
 */
export type SignOutResult =
  | { readonly outcome: 'cancelled' }
  | { readonly outcome: 'signed-out' | 'unconfirmed'; readonly stepError?: unknown };

export async function signOut(services: AppServices): Promise<SignOutResult> {
  let stepError: unknown;
  let stepFailed = false;
  for (const step of signOutSteps) {
    try {
      if ((await step()) === 'cancel') return { outcome: 'cancelled' };
    } catch (error) {
      stepError = error;
      stepFailed = true;
      break;
    }
  }
  let outcome: 'signed-out' | 'unconfirmed' = 'signed-out';
  try {
    await services.auth.signOut();
  } catch {
    outcome = 'unconfirmed';
  }
  skipSilentWindowsSignIn();
  setState({ status: 'signed-out' });
  return stepFailed ? { outcome, stepError } : { outcome };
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
