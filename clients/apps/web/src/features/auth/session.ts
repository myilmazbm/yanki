import type { CurrentSessionResponse } from '@yanki/core';
import { useSyncExternalStore } from 'react';
import type { AppServices } from '../../platform/services.tsx';

/**
 * Who is signed in, as the screens see it. The server's `GET /api/v1/auth/session` is the truth:
 * it is asked once per page load (and after each sign-in); the cookie itself is out of script's
 * reach. m3-web-data may fold this into its `session` slice; the router reads it only through
 * {@link ensureSession} and {@link useSession}.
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
 * Work that must finish before the server session ends (m3-web-data: warn about a non-empty
 * operation queue, stop the engine, delete the local database; T13). A step that throws cancels
 * the sign-out.
 */
export type SignOutStep = () => Promise<void>;

const signOutSteps: SignOutStep[] = [];

/** @returns a function that removes the step. */
export function registerSignOutStep(step: SignOutStep): () => void {
  signOutSteps.push(step);
  return () => {
    const index = signOutSteps.indexOf(step);
    if (index >= 0) signOutSteps.splice(index, 1);
  };
}

export async function signOut(services: AppServices): Promise<void> {
  for (const step of signOutSteps) await step();
  await services.auth.signOut();
  skipSilentWindowsSignIn();
  setState({ status: 'signed-out' });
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
