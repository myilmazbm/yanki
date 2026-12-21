import { useRouter } from '@tanstack/react-router';
import { backoffDelayMs, isYankiAuthError, systemTimerHost } from '@yanki/core';
import type { NetworkMonitor, TimerHost } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useServices } from '../platform/services.tsx';
import { ensureSession, isLookupError } from '../platform/session.ts';
import { browserNetwork } from '../platform/webPlatform.ts';

/**
 * The start screen's own retries: the page asked for its session and the server did not answer (it
 * is away for an upgrade, the network is cut) or could not (5xx, 429).
 *
 * - **Waits** 2, 4, 8, 16, then 30 s, each times a random factor in [0.5, 1.5): tabs that failed at
 *   the same moment drift apart, and once at the cap their next tries lie spread over 30 s (15 to
 *   45 s after the last one), so a server that comes back does not meet all of them at once. A
 *   `Retry-After` of the answer is waited for first: what the two rules below bring during it comes
 *   within 2 s after its end, at a random moment (tabs refused together share that end).
 * - **Hidden tab:** no try. One at once when it becomes visible.
 * - **The browser reports the network back:** one try within 2 s, at a random moment: a whole
 *   building can hear that at the same instant (the realtime client's rule, docs/protocol.md).
 * - **Stops** at an answer (the page goes on) and at a refusal that asking again will not change
 *   (any other 4xx, a complete answer that is not the API's): the screen then only offers its button.
 *
 * A lookup without a complete answer is a passing failure too (`platform/services.tsx` sees to it):
 * one whose body breaks off, at that moment; one that is never fully answered, after 15 s. Until then
 * it is the one try that is out, the button's included.
 */
export const SESSION_RETRY_WAITS = { initialMs: 2_000, maxMs: 30_000, factor: 2, jitter: 0.5 };
export const NETWORK_BACK_SPREAD_MS = 2_000;
/** The longest `Retry-After` followed (a timer's range ends at 24 days; past it, it fires at once). */
const MAX_RETRY_AFTER_MS = 10 * 60_000;

/** Whether asking again can bring another answer. */
export function isPassing(error: unknown): boolean {
  return (
    isYankiAuthError(error) &&
    (error.reason === 'transport' ||
      error.reason === 'unavailable' ||
      error.reason === 'rate-limited')
  );
}

export interface SessionRetryOptions {
  /** The failure on the screen. */
  readonly error: unknown;
  readonly ask: () => Promise<unknown>;
  readonly onAnswer: () => void;
  /** A refusal that will not change: no further try. */
  readonly onRefused: (error: unknown) => void;
  readonly page: Pick<Document, 'visibilityState' | 'addEventListener' | 'removeEventListener'>;
  readonly network: NetworkMonitor;
  readonly timers: TimerHost;
  readonly random: () => number;
}

/** Starts the retries after a passing failure; returns the function that stops them. */
export function retrySession(options: SessionRetryOptions): () => void {
  const { page, timers, random } = options;
  let stopped = false;
  let asking = false;
  let attempt = 0;
  /** No try before this moment (`Retry-After`). */
  let notBefore = 0;
  let dueAt = 0;
  let timer: unknown = null;
  /** The page became visible or the network came back while a try was out. */
  let prompted = false;

  const clear = () => {
    if (timer !== null) timers.clearTimeout(timer);
    timer = null;
  };
  const arm = (at: number) => {
    clear();
    if (stopped || page.visibilityState === 'hidden') return;
    dueAt = at;
    timer = timers.setTimeout(ask, Math.max(0, dueAt - timers.now()));
  };
  /** A random moment in the two seconds from now, or from the end of the `Retry-After` wait. */
  const soon = () => Math.max(timers.now(), notBefore) + random() * NETWORK_BACK_SPREAD_MS;
  const failed = (error: unknown) => {
    const now = timers.now();
    const after = (isYankiAuthError(error) ? error.retryAfterMs : undefined) ?? 0;
    notBefore = now + Math.min(after, MAX_RETRY_AFTER_MS);
    const wait = backoffDelayMs(attempt, SESSION_RETRY_WAITS, random);
    attempt += 1;
    arm(notBefore + (prompted ? Math.min(wait, random() * NETWORK_BACK_SPREAD_MS) : wait));
    prompted = false;
  };
  function ask() {
    timer = null;
    asking = true;
    options.ask().then(
      () => {
        if (!stopped) options.onAnswer();
      },
      (error: unknown) => {
        asking = false;
        if (stopped) return;
        if (isPassing(error)) failed(error);
        else {
          stop();
          options.onRefused(error);
        }
      },
    );
  }
  const onVisibility = () => {
    if (page.visibilityState === 'hidden') clear();
    else if (asking) prompted = true;
    else arm(timers.now() < notBefore ? soon() : timers.now());
  };
  const offNetwork = options.network.subscribe((online) => {
    if (!online) return;
    if (asking) prompted = true;
    else {
      const at = soon();
      if (timer === null || at < dueAt) arm(at);
    }
  });
  function stop() {
    stopped = true;
    clear();
    offNetwork();
    page.removeEventListener('visibilitychange', onVisibility);
  }
  page.addEventListener('visibilitychange', onVisibility);
  failed(options.error);
  return stop;
}

/**
 * Runs {@link retrySession} while a screen shows `error`, when it is a passing failure of the
 * session lookup. The tries go past the router, so the screen (its focus, its text) stays until
 * there is an answer. `latest` is the failure to describe: `error`, or the refusal that ended the
 * tries.
 */
export function useSessionRetry(error: unknown): {
  readonly retrying: boolean;
  readonly latest: unknown;
} {
  const router = useRouter();
  const services = useServices();
  const [refused, setRefused] = useState<{ of: unknown; error: unknown }>();
  const passing = isLookupError(error) && isPassing(error);
  useEffect(() => {
    if (!passing) return;
    return retrySession({
      error,
      ask: () => ensureSession(services),
      onAnswer: () => void router.invalidate(),
      onRefused: (refusal) => {
        setRefused({ of: error, error: refusal });
      },
      page: document,
      network: browserNetwork,
      timers: systemTimerHost,
      random: Math.random,
    });
  }, [passing, error, router, services]);
  const ended = refused !== undefined && refused.of === error;
  return { retrying: passing && !ended, latest: ended ? refused.error : error };
}
