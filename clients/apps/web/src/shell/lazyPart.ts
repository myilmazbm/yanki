import { createElement, use } from 'react';
import type { ComponentType } from 'react';

/**
 * Bumped by {@link retryFailedParts}: a part whose import failed in an earlier generation loads
 * again at its next render. React's own `lazy` keeps a rejected import for the page's life; a part
 * that failed while the network was cut must load when it is back, without a reload.
 */
let generation = 0;

/** The next render of every part that failed so far imports it again (a boundary's retry). */
export function retryFailedParts(): void {
  generation += 1;
}

interface Attempt<P> {
  readonly promise: Promise<ComponentType<P>>;
  /** Started by a render (its failure is shown) or by a preload (its failure is not kept). */
  readonly byRender: boolean;
  /** The generation the import failed in, `null` while it has not failed. */
  failedIn: number | null;
}

/** A component whose code is a lazy chunk, and the import as a function (the idle preload). */
export interface LazyPart<P extends object> {
  /** Renders the part; suspends while its code loads, throws the import's error when it failed. */
  readonly Component: ComponentType<P>;
  /**
   * Loads the code (again, after a failure): `true` once it is loaded. Never rejects: a failure is
   * a render's to report.
   */
  readonly preload: () => Promise<boolean>;
}

/**
 * A lazy part with a retry: React's `lazy` without its permanent memory of a failed import. A
 * render hands the same failed import back until the failures are retried
 * ({@link retryFailedParts}), so a boundary shows its note instead of the render importing in a
 * loop; a preload always tries again. `load` resolves to the component.
 */
export function lazyPart<P extends object>(
  name: string,
  load: () => Promise<ComponentType<P>>,
): LazyPart<P> {
  let loaded: ComponentType<P> | null = null;
  let attempt: Attempt<P> | null = null;

  const start = (byRender: boolean): Promise<ComponentType<P>> => {
    const current: Attempt<P> = {
      promise: load().then((component) => {
        loaded = component;
        return component;
      }),
      byRender,
      failedIn: null,
    };
    current.promise.catch(() => {
      current.failedIn = generation;
    });
    attempt = current;
    return current.promise;
  };

  const read = (): Promise<ComponentType<P>> => {
    if (attempt === null) return start(true);
    // A failure a render saw stays until the failures are retried; a preload's failure does not.
    if (attempt.failedIn !== null && (!attempt.byRender || attempt.failedIn !== generation))
      return start(true);
    return attempt.promise;
  };

  const preload = async (): Promise<boolean> => {
    if (loaded !== null) return true;
    // No attempt yet, or a failed one: start (again).
    const pending = attempt?.failedIn !== null ? start(false) : attempt.promise;
    try {
      await pending;
      return true;
    } catch {
      // The next render reports it.
      return false;
    }
  };

  function Part(props: P) {
    const component = loaded ?? use(read());
    return createElement(component, props);
  }
  Part.displayName = name;
  return { Component: Part, preload };
}

/** An idle period is waited for at most this long. */
const IDLE_TIMEOUT_MS = 5_000;

/** Resolves in the page's next idle period (a preload's moment), at the latest after 5 s. */
export function idle(): Promise<void> {
  return new Promise((resolve) => {
    if (typeof window.requestIdleCallback === 'function') {
      window.requestIdleCallback(
        () => {
          resolve();
        },
        { timeout: IDLE_TIMEOUT_MS },
      );
    } else {
      setTimeout(resolve, 50);
    }
  });
}
