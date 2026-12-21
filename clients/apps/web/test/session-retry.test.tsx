// The start screen's own retries (src/shell/sessionRetry.ts): their waits, what holds them and what ends them, and the
// screen around them.
import { act, cleanup, screen, waitFor } from '@testing-library/react';
import { YankiAuthError } from '@yanki/core';
import type { HttpFetch, HttpResponseLike, YankiAuthErrorReason } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { authMessages } from '../src/features/auth/messages.ts';
import { createAppServices } from '../src/platform/services.tsx';
import { resetSession } from '../src/platform/session.ts';
import { shellMessages } from '../src/shell/messages.ts';
import { retrySession } from '../src/shell/sessionRetry.ts';
import { fakeNode, renderApp, respond, SESSION } from './harness.tsx';

const failure = (reason: YankiAuthErrorReason, retryAfterMs?: number) =>
  new YankiAuthError({ reason, retryAfterMs });

/** The schedule on a virtual clock; `asks` holds the time of every try. */
function start(options: { random?: number; first?: YankiAuthError } = {}) {
  let now = 0;
  let timer: { at: number; run: () => void } | null = null;
  let visibility: DocumentVisibilityState = 'visible';
  let onVisibility: () => void = () => undefined;
  let onNetwork: (online: boolean) => void = () => undefined;
  let answer: () => Promise<unknown> = () => Promise.reject(failure('transport'));
  const asks: number[] = [];
  const ended: string[] = [];
  const stop = retrySession({
    error: options.first ?? failure('transport'),
    ask: () => {
      asks.push(now);
      return answer();
    },
    onAnswer: () => ended.push('answer'),
    onRefused: () => ended.push('refused'),
    page: {
      get visibilityState() {
        return visibility;
      },
      addEventListener: (_type: string, listener: unknown) => {
        onVisibility = listener as () => void;
      },
      removeEventListener: () => {
        onVisibility = () => undefined;
      },
    },
    network: {
      online: true,
      subscribe: (listener) => {
        onNetwork = listener;
        return () => {
          onNetwork = () => undefined;
        };
      },
    },
    timers: {
      setTimeout: (run, ms) => (timer = { at: now + ms, run }),
      clearTimeout: () => {
        timer = null;
      },
      now: () => now,
    },
    random: () => options.random ?? 0.5,
  });
  return {
    asks,
    ended,
    stop,
    answers: (next: () => Promise<unknown>) => {
      answer = next;
    },
    /** Lets time pass, running what comes due (a try's answer arrives at once). */
    pass: async (ms: number) => {
      const until = now + ms;
      for (let due = timer; due !== null && due.at <= until; due = timer) {
        now = due.at;
        timer = null;
        due.run();
        await new Promise((resolve) => setTimeout(resolve, 0));
      }
      now = until;
    },
    see: (next: DocumentVisibilityState) => {
      visibility = next;
      onVisibility();
    },
    networkBack: () => {
      onNetwork(true);
    },
  };
}

const gaps = (asks: readonly number[]) => asks.map((at, i) => at - (asks[i - 1] ?? 0));

test('the waits grow to 30 s and spread by half either way', async () => {
  const middle = start();
  await middle.pass(120_000);
  expect(gaps(middle.asks)).toEqual([2_000, 4_000, 8_000, 16_000, 30_000, 30_000, 30_000]);
  const early = start({ random: 0 });
  await early.pass(60_000);
  expect(gaps(early.asks)).toEqual([1_000, 2_000, 4_000, 8_000, 15_000, 15_000, 15_000]);
  const late = start({ random: 0.999_999 });
  await late.pass(140_000);
  expect(gaps(late.asks)).toEqual([3_000, 6_000, 12_000, 24_000, 45_000, 45_000]);
});

test('no try while the tab is hidden, one at once when it is seen again', async () => {
  const page = start();
  page.see('hidden');
  await page.pass(600_000);
  expect(page.asks).toEqual([]);
  page.see('visible');
  await page.pass(0);
  expect(page.asks).toEqual([600_000]);
  // Then the growing waits go on where they were.
  await page.pass(4_000);
  expect(page.asks).toEqual([600_000, 604_000]);
});

test('the network coming back brings one try within two seconds, never a later one', async () => {
  const page = start();
  await page.pass(15_000); // tries at 2, 6, 14 s; the next at 30 s
  page.networkBack();
  await page.pass(1_000);
  expect(page.asks).toEqual([2_000, 6_000, 14_000, 16_000]);
});

test.each([
  [
    'the tab is seen again',
    (page: ReturnType<typeof start>) => {
      page.see('hidden');
      page.see('visible');
    },
  ],
  [
    'the network comes back',
    (page: ReturnType<typeof start>) => {
      page.networkBack();
    },
  ],
])('Retry-After is waited for first when %s, and its end is not met in step', async (_, happen) => {
  const asked = async (random: number) => {
    const page = start({ first: failure('rate-limited', 60_000), random });
    await page.pass(10_000);
    happen(page);
    await page.pass(52_000);
    return page.asks[0];
  };
  // Without the event the first tries would come 1 to 3 s after the wait.
  expect([await asked(0), await asked(0.25), await asked(0.75)]).toEqual([60_000, 60_500, 61_500]);
});

test.each(['rejected', 'bad-request', 'protocol'] as const)(
  'a refusal that will not change (%s) ends the tries',
  async (reason) => {
    const page = start();
    page.answers(() => Promise.reject(failure(reason)));
    await page.pass(600_000);
    page.see('visible');
    page.networkBack();
    await page.pass(600_000);
    expect({ asks: page.asks, ended: page.ended }).toEqual({ asks: [2_000], ended: ['refused'] });
  },
);

test('an answer ends them, and so does the screen going away', async () => {
  const page = start();
  page.answers(() => Promise.resolve());
  await page.pass(600_000);
  expect({ asks: page.asks, ended: page.ended }).toEqual({ asks: [2_000], ended: ['answer'] });
  const left = start();
  left.stop();
  await left.pass(600_000);
  expect(left.asks).toEqual([]);
});

const shell = createTranslator(shellMessages, 'tr');
const auth = createTranslator(authMessages, 'tr');
const SESSION_PATH = 'GET /api/v1/auth/session';

beforeEach(() => {
  window.scrollTo = () => undefined;
  resetSession();
  window.sessionStorage.setItem('yanki.auth.skipSilentWindows', '1');
  vi.spyOn(Math, 'random').mockReturnValue(0);
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
  window.sessionStorage.clear();
});

test('the start screen says it tries again, politely and once, keeps its button, and goes on by itself', async () => {
  const node = fakeNode({
    [SESSION_PATH]: [() => respond(503), () => respond(503), () => respond(401)],
  });
  const spoken: string[] = [];
  const watch = new MutationObserver(() => {
    const text = document.querySelector('[data-announcer="polite"]')?.textContent ?? '';
    if (text !== '' && spoken.at(-1) !== text) spoken.push(text);
    if (text === '') spoken.push('');
  });
  watch.observe(document.body, { childList: true, subtree: true, characterData: true });
  renderApp(node.fetch, '/chat');

  const text = `${shell('serverUnreachable')} ${shell('retryingItself')}`;
  await screen.findByText(text);
  expect(screen.queryByRole('alert')).toBeNull();
  const button = screen.getByRole('button', { name: shell('retry') });
  act(() => {
    button.focus();
  });
  // The second failure leaves the screen, and the focus on it, alone.
  await waitFor(
    () => {
      expect(node.calls.filter((call) => call === SESSION_PATH)).toHaveLength(2);
    },
    { timeout: 3_000 },
  );
  expect(document.activeElement).toBe(button);
  expect(button.isConnected).toBe(true);
  await screen.findByRole('heading', { name: auth('title') }, { timeout: 5_000 });
  watch.disconnect();
  expect(spoken.filter((said) => said === text)).toHaveLength(1);
});

test('a refusal at the first request shows the message without the promise to try again', async () => {
  const node = fakeNode({ [SESSION_PATH]: [() => respond(403)] });
  renderApp(node.fetch, '/chat');
  await screen.findByText(shell('routeError'));
  expect(screen.queryByText(new RegExp(shell('retryingItself')))).toBeNull();
  await new Promise((resolve) => setTimeout(resolve, 1_500));
  expect(node.calls.filter((call) => call === SESSION_PATH)).toHaveLength(1);
});

// ---- The lookup's own limit (platform/services.tsx) ----

/** Settles after `ms`, or rejects when the request is aborted, as a browser's fetch and body do. */
function after<T>(ms: number, value: T, signal: AbortSignal | undefined): Promise<T> {
  return new Promise((resolve, reject) => {
    if (ms !== Infinity) setTimeout(resolve, ms, value);
    signal?.addEventListener('abort', () => {
      reject(new DOMException('aborted', 'AbortError'));
    });
  });
}

/** A node whose answers to the session lookup take their time: headers, then the body. */
function slowNode(...answers: { status: number; body?: unknown; headers: number; rest: number }[]) {
  const signals: (AbortSignal | undefined)[] = [];
  const fetch: HttpFetch = (url, init) => {
    if (!url.endsWith('/api/v1/auth/session')) return Promise.resolve(respond(404));
    const { signal } = init as { signal?: AbortSignal };
    const answer = answers[Math.min(signals.length, answers.length - 1)];
    if (answer === undefined) throw new Error('no answer scripted');
    signals.push(signal);
    const text = JSON.stringify(answer.body ?? {});
    const response: HttpResponseLike = {
      status: answer.status,
      headers: { get: () => null },
      text: () => after(answer.rest, text, signal),
    };
    return after(answer.headers, response, signal);
  };
  return { fetch, signals };
}

const SILENT = { status: 200, headers: Infinity, rest: Infinity };
const SIGNED_OUT = { status: 401, headers: 0, rest: 0 };
/** The start screen, not the live region that says the same. */
const startScreen = () =>
  screen.getByText(`${shell('serverUnreachable')} ${shell('retryingItself')}`, {
    ignore: '[data-announcer]',
  });
const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));

test('a lookup that is never answered ends after 15 s; the button pressed meanwhile asks again then', async () => {
  vi.useFakeTimers();
  const node = slowNode(SILENT, SILENT, SIGNED_OUT);
  renderApp(node.fetch, '/chat');
  await pass(14_900);
  expect(screen.queryByRole('button', { name: shell('retry') })).toBeNull();
  await pass(200);
  startScreen();
  await pass(1_500); // the loop's own try (1 s), silent again
  expect(node.signals).toHaveLength(2);
  act(() => {
    screen.getByRole('button', { name: shell('retry') }).click();
  });
  await pass(10_000);
  expect(node.signals).toHaveLength(2);
  await pass(8_000);
  expect(node.signals).toHaveLength(3);
  expect(node.signals.map((signal) => signal?.aborted)).toEqual([true, true, false]);
  screen.getByRole('heading', { name: auth('title') });
});

test.each([200, 401])(
  'a body that never ends (%i) is cut by the same limit as a passing failure, and asked again',
  async (status) => {
    vi.useFakeTimers();
    const stalled = { status, headers: 10_000, rest: Infinity };
    const services = createAppServices({
      origin: 'http://localhost',
      fetch: slowNode(stalled).fetch,
    });
    const failed = services.auth.checkSession().catch((error: unknown) => error);
    await vi.advanceTimersByTimeAsync(15_000);
    expect(await failed).toMatchObject({ reason: 'transport' });

    const node = slowNode(stalled, SIGNED_OUT);
    renderApp(node.fetch, '/chat');
    await pass(15_100);
    startScreen();
    await pass(2_000);
    expect(node.signals).toHaveLength(2);
    screen.getByRole('heading', { name: auth('title') });
  },
);

test('a slow answer inside the limit is not cut', async () => {
  vi.useFakeTimers();
  const node = slowNode({ status: 200, body: SESSION, headers: 10_000, rest: 4_900 });
  const services = createAppServices({ origin: 'http://localhost', fetch: node.fetch });
  const check = services.auth.checkSession();
  await vi.advanceTimersByTimeAsync(14_900);
  expect(await check).toEqual({ status: 'active', session: SESSION });
  expect(vi.getTimerCount()).toBe(0);
  expect(node.signals[0]?.aborted).toBe(false);
});

// ---- An answer whose body breaks off, and a complete one that is not the API's ----

/** A browser's own response, its body cut by a connection error after `body`. */
function cut(status: number, body: string, headers: Record<string, string> = {}): Response {
  let sent = false;
  const stream = new ReadableStream<Uint8Array>({
    pull: (controller) => {
      if (sent) controller.error(new TypeError('network error'));
      else controller.enqueue(new TextEncoder().encode(body));
      sent = true;
    },
  });
  return new Response(stream, { status, headers });
}

const HALF = JSON.stringify(SESSION).slice(0, 60);
const PAGE = '<!doctype html><title>Bakım</title>';
const PAGE_BYTES = new TextEncoder().encode(PAGE).length;
const lookups = (node: ReturnType<typeof fakeNode>) =>
  node.calls.filter((call) => call === SESSION_PATH).length;

test.each<[string, () => HttpResponseLike]>([
  ['a 200 whose body fails midway', () => cut(200, HALF)],
  ['a 401 whose body fails midway', () => cut(401, '{"reason":')],
  [
    'a body one byte shorter than declared',
    () => new Response(PAGE, { headers: { 'Content-Length': (PAGE_BYTES + 1).toString() } }),
  ],
])('%s is a passing failure and asked again', async (_, broken) => {
  vi.useFakeTimers();
  const node = fakeNode({ [SESSION_PATH]: [broken, () => respond(401)] });
  renderApp(node.fetch, '/chat');
  await pass(100);
  startScreen();
  expect(lookups(node)).toBe(1);
  await pass(1_000);
  expect(lookups(node)).toBe(2);
  screen.getByRole('heading', { name: auth('title') });
});

test('a 503 whose body breaks off keeps its Retry-After', async () => {
  vi.useFakeTimers();
  const away = () => cut(503, '{"code":', { 'Retry-After': '60' });
  const node = fakeNode({ [SESSION_PATH]: [away, () => respond(401)] });
  renderApp(node.fetch, '/chat');
  await pass(59_000);
  startScreen();
  expect(lookups(node)).toBe(1);
  await pass(3_000);
  expect(lookups(node)).toBe(2);
});

test.each<[string, string, Record<string, string>]>([
  ['a page of its declared length', PAGE, { 'Content-Length': PAGE_BYTES.toString() }],
  [
    'a page with a byte order mark',
    `\uFEFF${PAGE}`,
    { 'Content-Length': (PAGE_BYTES + 3).toString() },
  ],
  [
    'a compressed page, declared longer than its text',
    PAGE,
    { 'Content-Length': (PAGE_BYTES + 20).toString(), 'Content-Encoding': 'gzip' },
  ],
  ['half an answer that ends without an error or a length', HALF, {}],
])('%s is complete: not the API, a final refusal', async (_, body, headers) => {
  vi.useFakeTimers();
  const node = fakeNode({ [SESSION_PATH]: [() => new Response(body, { headers })] });
  renderApp(node.fetch, '/chat');
  await pass(600_000);
  screen.getByText(shell('routeError'));
  screen.getByRole('button', { name: shell('retry') });
  expect(screen.queryByText(new RegExp(shell('retryingItself')))).toBeNull();
  expect(lookups(node)).toBe(1);
});
