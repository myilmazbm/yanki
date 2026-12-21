// The page's half of web push (src/features/settings/push/webPush.ts): it subscribes only when
// every precondition holds, does nothing at all when no key is announced (P21), subscribes again
// for a new key or a new person, drops the browser's side when the server says "disabled", and
// leaves at sign-out whether the server can be reached or not.
import { expect, test } from 'vitest';
import { OWNER_KEY, REFUSED_KEY, WebPush } from '../../src/features/settings/push/webPush.ts';
import type {
  ContainerLike,
  PersonInputs,
  RegistrationLike,
  ServerInputs,
  SubscriptionLike,
  WebPushDeps,
} from '../../src/features/settings/push/webPush.ts';
import type { WorkerPrefs } from '../../src/sw/prefs.ts';

/** A base64url uncompressed P-256 point (65 bytes, first 0x04): only its shape matters here. */
function key(fill: number): string {
  const bytes = new Uint8Array(65).fill(fill);
  bytes[0] = 4;
  return btoa(String.fromCharCode(...bytes))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
}
const KEY_A = key(1);
const KEY_B = key(2);

interface Browser {
  readonly log: string[];
  readonly requests: { method: string; path: string; body?: unknown }[];
  readonly storage: Map<string, string>;
  prefs: WorkerPrefs | null;
  registered: boolean;
  subscription: (SubscriptionLike & { key: number }) | null;
  closedNotifications: number;
}

/** `answers`: the status (and code) each path answers, `'reject'` for a network error. */
function setUp(
  options: {
    shell?: boolean;
    container?: boolean;
    answers?: Record<string, { status: number; code?: string } | 'reject' | 'hang'>;
    /** The push service answers `subscribe` only once this settles. */
    subscribeGate?: Promise<void>;
    /** The browser's storage, shared by two page loads. */
    storage?: Map<string, string>;
    /** `false`: the browser does not report the key a subscription was made with. */
    reportsKey?: boolean;
  } = {},
) {
  const browser: Browser = {
    log: [],
    requests: [],
    storage: options.storage ?? new Map(),
    prefs: null,
    registered: false,
    subscription: null,
    closedNotifications: 0,
  };
  let made = 0;
  const makeSubscription = (fill: number): SubscriptionLike & { key: number } => {
    made += 1;
    const keyBytes = new Uint8Array(65).fill(fill);
    keyBytes[0] = 4;
    const subscription = {
      key: fill,
      endpoint: `https://push.example/${String(made)}`,
      ...(options.reportsKey === false
        ? {}
        : { options: { applicationServerKey: keyBytes.buffer } }),
      toJSON: () => ({ keys: { p256dh: 'p', auth: 'a' } }),
      unsubscribe: () => {
        browser.log.push(`unsubscribe ${subscription.endpoint}`);
        if (browser.subscription === subscription) browser.subscription = null;
        return Promise.resolve(true);
      },
    };
    return subscription;
  };
  const registration: RegistrationLike = {
    pushManager: {
      getSubscription: () => Promise.resolve(browser.subscription),
      subscribe: async ({ applicationServerKey }) => {
        await options.subscribeGate;
        const subscription = makeSubscription(applicationServerKey[1] ?? 0);
        browser.log.push(`subscribe ${subscription.endpoint}`);
        browser.subscription = subscription;
        return subscription;
      },
    },
    getNotifications: () => {
      browser.closedNotifications += 1;
      return Promise.resolve([{ close: () => undefined }]);
    },
    showNotification: () => Promise.resolve(),
    unregister: () => {
      browser.log.push('unregister');
      browser.registered = false;
      return Promise.resolve(true);
    },
  };
  const container: ContainerLike = {
    register: (url) => {
      browser.log.push(`register ${url}`);
      browser.registered = true;
      return Promise.resolve(registration);
    },
    getRegistration: () => {
      browser.log.push('getRegistration');
      return Promise.resolve(browser.registered ? registration : undefined);
    },
    ready: Promise.resolve(registration),
  };
  const deps: WebPushDeps = {
    inShell: () => options.shell === true,
    container: () => (options.container === false ? undefined : container),
    request: (method, path, body) => {
      browser.requests.push(body === undefined ? { method, path } : { method, path, body });
      const answer =
        options.answers?.[
          `${method} ${path.startsWith('/api/v1/devices/') ? '/api/v1/devices' : path}`
        ];
      if (answer === 'reject') return Promise.reject(new TypeError('Failed to fetch'));
      if (answer === 'hang') return new Promise(() => undefined);
      return Promise.resolve(answer ?? { status: method === 'DELETE' ? 204 : 201 });
    },
    device: () => ({
      id: 'device-1',
      platform: 'web',
      name: 'Edge, Windows',
      appVersion: '0.0.0-test',
    }),
    storage: {
      get: (name) => browser.storage.get(name) ?? null,
      set: (name, value) => {
        browser.storage.set(name, value);
      },
      remove: (name) => {
        browser.storage.delete(name);
      },
    },
    prefs: {
      write: (prefs) => {
        browser.prefs = prefs;
        return Promise.resolve();
      },
      clear: () => {
        browser.log.push('clear prefs');
        browser.prefs = null;
        return Promise.resolve();
      },
    },
    // The sign-out's bound passes at once (a hanging request is cut); nothing else fires.
    setTimer: (run, ms) => {
      if (ms === 3_000) setTimeout(run, 0);
      return () => undefined;
    },
  };
  return { push: new WebPush(deps), browser, makeSubscription };
}

const person: PersonInputs = {
  userId: 'user-a',
  enabled: true,
  permission: 'granted',
  content: 'full',
  locale: 'tr',
};

function server(level: number, webKey: string | undefined): ServerInputs {
  return { level, key: webKey, ringSeconds: 45, welcome: {} };
}

async function apply(push: WebPush, who: PersonInputs, from: ServerInputs) {
  push.setPerson(who);
  push.setServer(from);
  await push.settled();
}

test('every precondition held: registered, subscribed, told, the choice left for the worker', async () => {
  const { push, browser } = setUp();
  await apply(push, person, server(5, KEY_A));
  expect(push.status()).toBe('on');
  expect(browser.log).toEqual(['register /sw.js', 'subscribe https://push.example/1']);
  expect(browser.requests).toEqual([
    {
      method: 'PUT',
      path: '/api/v1/devices/device-1',
      body: { platform: 'web', name: 'Edge, Windows', appVersion: '0.0.0-test' },
    },
    {
      method: 'PUT',
      path: '/api/v1/push/web',
      body: { endpoint: 'https://push.example/1', p256dh: 'p', auth: 'a' },
    },
  ]);
  expect(browser.prefs).toEqual({ content: 'full', locale: 'tr', ringSeconds: 45 });
  expect(browser.storage.get(OWNER_KEY)).toBe('user-a');
  // A later Welcome with the same key and subscription tells the server nothing new.
  push.setServer(server(5, KEY_A));
  await push.settled();
  expect(browser.requests).toHaveLength(2);
});

test('each precondition missing in turn: nothing is registered or subscribed', async () => {
  const cases: [string, ReturnType<typeof setUp>, PersonInputs, ServerInputs, string][] = [
    ['shell', setUp({ shell: true }), person, server(5, KEY_A), 'desktop'],
    ['no worker', setUp({ container: false }), person, server(5, KEY_A), 'unsupported'],
    ['no key', setUp(), person, server(5, undefined), 'not-offered'],
    ['level 4', setUp(), person, server(4, KEY_A), 'not-offered'],
    ['switched off', setUp(), { ...person, enabled: false }, server(5, KEY_A), 'off'],
    ['not asked', setUp(), { ...person, permission: 'default' }, server(5, KEY_A), 'permission'],
    ['refused', setUp(), { ...person, permission: 'denied' }, server(5, KEY_A), 'permission'],
  ];
  for (const [name, { push, browser }, who, from, status] of cases) {
    await apply(push, who, from);
    expect([name, push.status()]).toEqual([name, status]);
    expect([name, browser.log.filter((line) => !line.startsWith('getRegistration'))]).toEqual([
      name,
      [],
    ]);
    expect([name, browser.requests, browser.prefs]).toEqual([name, [], null]);
  }
});

test('no key announced with a subscription in the browser: nothing happens at all (P21)', async () => {
  const { push, browser } = setUp();
  await apply(push, person, server(5, KEY_A));
  browser.log.length = 0;
  browser.requests.length = 0;
  push.setServer(server(5, undefined));
  await push.settled();
  expect(push.status()).toBe('not-offered');
  expect(browser.log).toEqual([]);
  expect(browser.requests).toEqual([]);
  expect(browser.subscription).not.toBeNull();
  expect(browser.prefs).not.toBeNull();
});

test('a changed key: the old subscription goes, a new one is made and told', async () => {
  const { push, browser } = setUp();
  await apply(push, person, server(5, KEY_A));
  push.setServer(server(5, KEY_B));
  await push.settled();
  expect(browser.log).toEqual([
    'register /sw.js',
    'subscribe https://push.example/1',
    'register /sw.js',
    'unsubscribe https://push.example/1',
    'subscribe https://push.example/2',
  ]);
  expect(browser.requests.at(-1)?.body).toMatchObject({ endpoint: 'https://push.example/2' });
  expect(push.status()).toBe('on');
});

test('"push disabled": the browser drops its subscription and asks no more on this connection', async () => {
  const { push, browser } = setUp({
    answers: { 'PUT /api/v1/push/web': { status: 409, code: 'push_disabled' } },
  });
  const welcome = server(5, KEY_A);
  await apply(push, person, welcome);
  expect(push.status()).toBe('not-offered');
  expect(browser.subscription).toBeNull();
  expect(browser.registered).toBe(false);
  expect(browser.prefs).toBeNull();
  const asked = browser.requests.length;
  push.setServer(welcome);
  await push.settled();
  expect(browser.requests).toHaveLength(asked);
});

test('sign-out with the server reachable: deleted there, dropped here', async () => {
  const { push, browser } = setUp();
  await apply(push, person, server(5, KEY_A));
  await push.signOut();
  expect(browser.requests.at(-1)).toEqual({ method: 'DELETE', path: '/api/v1/push/web' });
  expect(browser.subscription).toBeNull();
  expect(browser.registered).toBe(false);
  expect(browser.prefs).toBeNull();
  expect(browser.closedNotifications).toBe(1);
  expect(browser.storage.has(OWNER_KEY)).toBe(false);
  expect(push.activeRegistration()).toBeNull();
});

test('sign-out with the server unreachable or silent: the browser side goes all the same', async () => {
  for (const answer of ['reject', 'hang'] as const) {
    const { push, browser } = setUp({ answers: { 'DELETE /api/v1/push/web': answer } });
    await apply(push, person, server(5, KEY_A));
    await push.signOut();
    expect(browser.subscription).toBeNull();
    expect(browser.registered).toBe(false);
    expect(browser.prefs).toBeNull();
    expect(browser.storage.has(OWNER_KEY)).toBe(false);
  }
});

test('a second person on the same browser profile never inherits the subscription', async () => {
  const { push, browser, makeSubscription } = setUp();
  // The first person's session ended without a sign-out here (expired): the browser kept it.
  browser.registered = true;
  browser.subscription = makeSubscription(1);
  browser.storage.set(OWNER_KEY, 'user-a');
  browser.prefs = { content: 'full', locale: 'en', ringSeconds: 45 };
  await apply(push, { ...person, userId: 'user-b', content: 'hidden' }, server(5, KEY_A));
  expect(browser.log).toContain('unsubscribe https://push.example/1');
  expect(browser.subscription).toMatchObject({ endpoint: 'https://push.example/2' });
  expect(browser.storage.get(OWNER_KEY)).toBe('user-b');
  expect(browser.prefs).toEqual({ content: 'hidden', locale: 'tr', ringSeconds: 45 });
});

test('sign-out while the push service or our server never answers: it finishes, and nothing made late is kept', async () => {
  // The vendor's push host is blocked: subscribe hangs past the sign-out.
  let answer: () => void = () => undefined;
  const gate = new Promise<void>((resolve) => {
    answer = resolve;
  });
  const hung = setUp({ subscribeGate: gate });
  hung.push.setPerson(person);
  hung.push.setServer(server(5, KEY_A));
  await hung.push.signOut();
  expect(hung.browser.storage.has(OWNER_KEY)).toBe(false);
  // The subscription the push service makes after all is dropped, never stored or told.
  answer();
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(hung.browser.subscription).toBeNull();
  expect(hung.browser.storage.has(OWNER_KEY)).toBe(false);
  expect(hung.browser.prefs).toBeNull();
  expect(hung.browser.requests.filter((request) => request.method === 'PUT')).toEqual([]);

  // Our server's connection is half-open: the subscription's PUT hangs past the sign-out.
  const silent = setUp({ answers: { 'PUT /api/v1/push/web': 'hang' } });
  silent.push.setPerson(person);
  silent.push.setServer(server(5, KEY_A));
  await new Promise((resolve) => setTimeout(resolve, 0));
  await silent.push.signOut();
  expect(silent.browser.subscription).toBeNull();
  expect(silent.browser.storage.has(OWNER_KEY)).toBe(false);
  // The next person of this page is not queued behind the hung attempt.
  // (Its own PUT hangs as well: it gets as far as subscribing.)
  silent.push.setPerson({ ...person, userId: 'user-b' });
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(silent.push.status()).toBe('pending');
  expect(silent.browser.subscription).toMatchObject({ endpoint: 'https://push.example/2' });
});

test('"push endpoint refused" is kept across page loads under the announced key', async () => {
  const storage = new Map<string, string>();
  const refused = {
    answers: { 'PUT /api/v1/push/web': { status: 422, code: 'push_endpoint_refused' } },
  };
  const first = setUp({ ...refused, storage });
  await apply(first.push, person, server(5, KEY_A));
  expect(first.push.status()).toBe('refused');
  expect(first.browser.subscription).toBeNull();
  // The next page load: no subscription at the push service, no request.
  const second = setUp({ ...refused, storage });
  await apply(second.push, person, server(5, KEY_A));
  expect(second.push.status()).toBe('refused');
  expect(second.browser.log).toEqual([]);
  expect(second.browser.requests).toEqual([]);
  // A new key is asked once more; a sign-out forgets the refusal.
  const third = setUp({ storage });
  await apply(third.push, person, server(5, KEY_B));
  expect(third.push.status()).toBe('on');
  storage.set(REFUSED_KEY, KEY_B);
  await third.push.signOut();
  expect(storage.has(REFUSED_KEY)).toBe(false);
});

test('a browser that does not report the subscription key: a changed key still makes it anew', async () => {
  const { push, browser } = setUp({ reportsKey: false });
  await apply(push, person, server(5, KEY_A));
  push.setServer(server(5, KEY_A));
  await push.settled();
  expect(browser.log.filter((line) => line.startsWith('subscribe'))).toHaveLength(1);
  push.setServer(server(5, KEY_B));
  await push.settled();
  expect(browser.log).toContain('unsubscribe https://push.example/1');
  expect(browser.subscription).toMatchObject({ endpoint: 'https://push.example/2' });
});
