import type { CurrentSessionResponse, SessionCheck } from '@yanki/core';
import type { Locale } from '@yanki/i18n';
import { useSyncExternalStore } from 'react';
import { MEETING_LINK_KEY } from './meetingLink.ts';
import type { AppServices } from './services.tsx';

/**
 * Who is signed in, as the screens see it, and the steps that run around it.
 *
 * The server's `GET /api/v1/auth/session` is the truth: it is asked once per page load (and after
 * each sign-in); the cookie itself is out of script's reach. The router reads the state through
 * {@link ensureSession} and {@link prepareSession}; screens through {@link useSession}.
 *
 * Code that must follow the session (the chat data layer, decision P17 (g)) registers through
 * `lifecycle.ts`, which re-exports the registration functions of this file.
 */
export type SessionState =
  | { readonly status: 'unknown' }
  | {
      readonly status: 'signed-out';
      /** The server ended the session the app was using ({@link endSession}). */
      readonly ended?: SessionEndReason;
      /**
       * The server's answer when the app's session check found no session (at page load, or
       * after a sign-in endpoint answered without creating one); absent after a sign-out or
       * {@link endSession}. Its `reason` is `revoked` when the presented session was ended on
       * purpose (P18 (b)): code that keeps data for the session reads it here instead of asking
       * the server again.
       */
      readonly check?: NoSessionCheck;
      /**
       * Local data of the previous session could not be deleted and is still on this device
       * ({@link endSession}, {@link markCleanupIncomplete}); the sign-in page says so.
       */
      readonly cleanupIncomplete?: boolean;
    }
  | { readonly status: 'signed-in'; readonly session: CurrentSessionResponse };

/** Why the server ended a session the app was using (see {@link endSession}). */
export type SessionEndReason = 'revoked' | 'expired';

/** The session check's answer when the server knows no session. */
export type NoSessionCheck = Extract<SessionCheck, { status: 'none' }>;

let state: SessionState = { status: 'unknown' };
const listeners = new Set<() => void>();

function setState(next: SessionState): void {
  state = next;
  for (const listener of listeners) listener();
}

/**
 * Calls `listener` after every change of the session state (read it with
 * {@link getSessionState}); the listener is not called for the state at subscription time.
 * Outside React this is how code learns that the page found no session (`signed-out` with
 * `check`, right after load), that the user signed out, or that the session ended.
 *
 * @returns a function that removes the listener.
 */
export function subscribeSession(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const subscribe = subscribeSession;

export function getSessionState(): SessionState {
  return state;
}

export function useSession(): SessionState {
  return useSyncExternalStore(subscribe, getSessionState);
}

/** Forget the cached answer and everything prepared for it (tests, or before asking again). */
export function resetSession(): void {
  abortPrepared();
  setState({ status: 'unknown' });
}

let pending: Promise<SessionState> | null = null;
const lookupErrors = new WeakSet();

/** Whether `error` is a failure of the session lookup itself ({@link ensureSession}), not of a sign-in step. */
export function isLookupError(error: unknown): boolean {
  return typeof error === 'object' && error !== null && lookupErrors.has(error);
}

/**
 * The current session, asking the server at most once at a time. A transport or server error
 * propagates (the router shows it with a retry); only the server's 401 means "signed out".
 */
export function ensureSession(services: AppServices): Promise<SessionState> {
  if (state.status !== 'unknown') return Promise.resolve(state);
  pending ??= services.auth
    .checkSession()
    .then((check) => {
      setState(
        check.status === 'active'
          ? { status: 'signed-in', session: check.session }
          : { status: 'signed-out', check },
      );
      return state;
    })
    .catch((error: unknown) => {
      if (typeof error === 'object' && error !== null) lookupErrors.add(error);
      throw error;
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

// ---- Sign-in steps ---------------------------------------------------------------------------

/** What a sign-in step gets. */
export interface SignInContext {
  readonly session: CurrentSessionResponse;
  readonly services: AppServices;
  /**
   * Aborted when this session ends in the app (sign-out, {@link endSession}) while the step or
   * what it started is still running.
   */
  readonly signal: AbortSignal;
}

/**
 * Work that runs once per signed-in session, after the server confirmed the session and before
 * the shell is shown (open the local store, start the engine). Steps run one after another in the
 * order they were registered; the shell waits for the last one (the router's pending screen shows
 * after a second). A step that throws stops the run: the app shows an error screen with a retry
 * and a sign-out, and the retry runs the steps again from the one that failed. A step that knows
 * why it failed throws a {@link SignInStepError}, whose text the screen shows; any other error
 * shows the general text. A step should await only what the shell needs and leave the rest
 * running under `signal`. When the session ends while a step runs ({@link endSession}), whatever
 * the step throws is ignored and the app goes to the sign-in page.
 */
export type SignInStep = (context: SignInContext) => Promise<void>;

/**
 * A sign-in step's failure that the user can be told about (local storage blocked or full, for
 * example). `text` returns the user-facing text in the given locale, from the step's own catalog
 * (`createTranslator(messages, locale)('key')`); it never contains data from the server or the
 * error itself. `message` is for diagnostics only and is never shown.
 */
export class SignInStepError extends Error {
  override readonly name = 'SignInStepError';
  readonly text: (locale: Locale) => string;

  constructor(message: string, text: (locale: Locale) => string, options?: ErrorOptions) {
    super(message, options);
    this.text = text;
  }
}

const signInSteps: SignInStep[] = [];

/** @returns a function that removes the step. */
export function registerSignInStep(step: SignInStep): () => void {
  signInSteps.push(step);
  return () => {
    const index = signInSteps.indexOf(step);
    if (index >= 0) signInSteps.splice(index, 1);
  };
}

interface Prepared {
  readonly sessionId: string;
  readonly controller: AbortController;
  /** Steps that finished for this session. */
  done: number;
  running: Promise<void> | null;
}

let prepared: Prepared | null = null;

function abortPrepared(): void {
  prepared?.controller.abort();
  prepared = null;
}

/**
 * Runs the sign-in steps for `session` unless they already ran for it. Concurrent callers share
 * one run; after a failure the next call resumes at the failed step.
 */
export function prepareSession(
  services: AppServices,
  session: CurrentSessionResponse,
): Promise<void> {
  if (prepared?.sessionId !== session.sessionId) {
    abortPrepared();
    prepared = {
      sessionId: session.sessionId,
      controller: new AbortController(),
      done: 0,
      running: null,
    };
  }
  const current = prepared;
  if (current.done >= signInSteps.length) return Promise.resolve();
  current.running ??= (async () => {
    try {
      while (current.done < signInSteps.length) {
        current.controller.signal.throwIfAborted();
        const step = signInSteps[current.done];
        if (step === undefined) break;
        await step({ session, services, signal: current.controller.signal });
        current.done += 1;
      }
    } finally {
      current.running = null;
    }
  })();
  return current.running;
}

// ---- Sign-out --------------------------------------------------------------------------------

/**
 * Work that must finish before the server session ends (T13: warn about a non-empty operation
 * queue, stop the engine, delete the local database). Steps run one after another in the order
 * they were registered and are never rolled back.
 *
 * - Resolving `'continue'` lets the sign-out go on.
 * - Resolving `'cancel'` cancels the sign-out quietly (the user chose to stay, for example at the
 *   queue warning): no later step runs and the app stays as it is. A step that can cancel must
 *   therefore be registered before any step that tears something down.
 * - Throwing is a failure, not a cancel: the later steps still run (a `'cancel'` from them is
 *   ignored then, since something may already be torn down), the server session is still ended
 *   and the app leaves the shell. The first error comes back in {@link SignOutResult.stepError}
 *   and the sign-in page warns that the sign-out did not finish in this browser.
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

/**
 * The user's sign-out: the steps, then the server. `afterServer` runs once the app no longer has
 * a session either way (the auth feature remembers not to sign in silently again).
 */
export async function signOut(
  services: AppServices,
  afterServer?: () => void,
): Promise<SignOutResult> {
  let stepError: unknown;
  let stepFailed = false;
  for (const step of [...signOutSteps]) {
    try {
      if ((await step()) === 'cancel' && !stepFailed) return { outcome: 'cancelled' };
    } catch (error) {
      if (!stepFailed) stepError = error;
      stepFailed = true;
    }
  }
  abortPrepared();
  let outcome: 'signed-out' | 'unconfirmed' = 'signed-out';
  try {
    await services.auth.signOut();
  } catch {
    outcome = 'unconfirmed';
  }
  afterServer?.();
  // P43 (h): a meeting link waiting in this tab was this session's: whoever signs in next here does not get it.
  // Only this tab's sign-out removes it; endSession (revoked, also by another tab's sign-out; expired) does not.
  try {
    sessionStorage.removeItem(MEETING_LINK_KEY);
  } catch {
    // Storage refused: nothing can be waiting in it.
  }
  setState({ status: 'signed-out' });
  return stepFailed ? { outcome, stepError } : { outcome };
}

/** What the code that ended a session tells the app about it. */
export interface EndSessionOptions {
  /**
   * The local data that had to go could not be deleted (owed until the next sign-in); the
   * sign-in page says that data of the previous session is still on this device.
   */
  readonly cleanupIncomplete?: boolean;
}

/**
 * The server ended the session the app was using: it was revoked (signed out elsewhere, disabled
 * by an administrator) or it expired. Called by the code that saw it (the data layer, on the
 * realtime client's or an HTTP call's answer) after it handled its own data (T13, K11 (d)); the
 * sign-out steps do not run. The running sign-in steps are aborted, and the shell leaves for the
 * sign-in page, which says that the session ended.
 */
export function endSession(reason: SessionEndReason, options: EndSessionOptions = {}): void {
  if (state.status === 'signed-out') {
    if (options.cleanupIncomplete === true) markCleanupIncomplete();
    return;
  }
  abortPrepared();
  setState({
    status: 'signed-out',
    ended: reason,
    ...(options.cleanupIncomplete === true ? { cleanupIncomplete: true } : {}),
  });
}

/**
 * Local data of a session that is over could not be deleted while the app is signed out (at a
 * page load without a session, or after the app already left the shell): the sign-in page says
 * so until the next sign-in, which pays the debt. Ignored while a session exists or is being
 * asked for (the sign-in steps pay or fail visibly then).
 */
export function markCleanupIncomplete(): void {
  if (state.status !== 'signed-out' || state.cleanupIncomplete === true) return;
  setState({ ...state, cleanupIncomplete: true });
}
