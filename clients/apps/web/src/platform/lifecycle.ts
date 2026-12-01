/**
 * The application's lifecycle registry (decision P17 (g)): how the chat data layer
 * (`src/data/**`, `@yanki/hooks`) attaches to the app without changing the router, the shell or
 * the sign-in screens.
 *
 * `main.tsx` imports `src/data/attach.ts` when it exists, before the first render; that module
 * registers here at import time:
 *
 * - {@link registerSignInStep}: runs once per signed-in session before the shell shows (open the
 *   local store behind the single active tab guard, create the chat client, start the engine);
 * - {@link registerSignOutStep}: runs before the server session ends (queue warning, which may
 *   cancel; stop the engine; delete the local database);
 * - {@link registerShellGate}: a component wrapped around the shell, which may render something
 *   else in its place (`OtherTabScreen` from `shell/OtherTabScreen.tsx` while another tab holds
 *   the store) and may provide context to everything in the shell (the chat client's store);
 * - {@link registerConnectionSource}: takes the connection indicator over from the browser's
 *   network signal;
 * - {@link endSession}: the server ended the session (revoked, expired); the app leaves the shell;
 *   with `cleanupIncomplete` when the data that had to go could not be deleted;
 * - {@link markCleanupIncomplete}: while signed out, local data of an earlier session could not be
 *   deleted (the sign-in page says so until the next sign-in);
 * - {@link registerRenderErrorReporter}: receives every render error a route's error component
 *   caught;
 * - {@link SignInStepError}: what a sign-in step throws when the user can be told why it failed;
 * - {@link subscribeSession} with {@link getSessionState}: every change of the session state, also
 *   the one no step sees: the page loaded and the server knows no session (`signed-out` with the
 *   session check's answer in `check`, whose `reason` says `revoked` when the session was ended on
 *   purpose; no second request is needed).
 *
 * Every registration returns a function that removes it.
 */
import type { ComponentType, ReactNode } from 'react';
import { useSyncExternalStore } from 'react';

export { registerConnectionSource } from './connection.ts';
export type { ConnectionSource, ConnectionState } from './connection.ts';
export { registerRenderErrorReporter } from './errors.ts';
export {
  endSession,
  getSessionState,
  markCleanupIncomplete,
  registerSignInStep,
  registerSignOutStep,
  SignInStepError,
  subscribeSession,
} from './session.ts';
export type {
  EndSessionOptions,
  NoSessionCheck,
  SessionEndReason,
  SessionState,
  SignInContext,
  SignInStep,
  SignOutStep,
} from './session.ts';

/**
 * Wraps the shell of a signed-in session. Renders `children` (the shell) when the app may be used,
 * or its own screen in its place; it stays mounted for the whole session, so it can switch between
 * the two. Gates nest in registration order: the first registered is the outermost.
 */
export type ShellGate = ComponentType<{ readonly children: ReactNode }>;

let gates: readonly ShellGate[] = [];
const listeners = new Set<() => void>();

/** @returns a function that removes the gate. */
export function registerShellGate(gate: ShellGate): () => void {
  gates = [...gates, gate];
  for (const listener of listeners) listener();
  return () => {
    gates = gates.filter((existing) => existing !== gate);
    for (const listener of listeners) listener();
  };
}

/** The registered gates, outermost first (the shell's layout route). */
export function useShellGates(): readonly ShellGate[] {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    () => gates,
  );
}
