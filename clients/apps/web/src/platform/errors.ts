/**
 * Render errors the router's error components catch (T11). Every route with an error component
 * has a boundary of its own, so an error in a screen is caught by the nearest one and no boundary
 * further up sees it: the router's default catch (`defaultOnCatch`, `router/router.ts`) hands each
 * one here, once, and the registered reporter (the data layer's, while a session exists) sends it
 * with the same limits and scrubbing as every other report.
 *
 * A route that failed to load (its `beforeLoad` or loader threw: the session check, a sign-in step)
 * is rendered by the same boundary; that is not a render error and is not reported here.
 */

/** Something the router rendered (a route match), as far as this module reads it. */
export interface CaughtMatch {
  readonly status: string;
  readonly error?: unknown;
}

let reporter: ((error: unknown) => void) | null = null;

/**
 * Sends the render errors the router caught to `report` (one at a time; a later registration
 * replaces an earlier one). @returns a function that removes it.
 */
export function registerRenderErrorReporter(report: (error: unknown) => void): () => void {
  reporter = report;
  return () => {
    if (reporter === report) reporter = null;
  };
}

/**
 * The router's `defaultOnCatch`: reports `error` unless it is the load error of one of the
 * current matches (`matches()`, the router's state).
 */
export function reportCaughtError(error: unknown, matches: () => readonly CaughtMatch[]): void {
  if (matches().some((match) => match.status === 'error' && match.error === error)) return;
  reporter?.(error);
}
