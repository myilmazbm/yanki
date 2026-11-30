import { describe, expect, it } from 'vitest';
import {
  createAuthClient,
  DEFAULT_SESSION_KEY,
  isYankiAuthError,
  MemoryStorage,
  SESSION_DELIVERY_HEADER,
} from '../src/index.js';
import type { HttpFetch, HttpRequestInitLike, HttpResponseLike } from '../src/index.js';

interface Call {
  url: string;
  init: HttpRequestInitLike;
}

interface Reply {
  status: number;
  body?: unknown;
  headers?: Record<string, string>;
}

/** A scripted server: each request takes the next reply. */
function fakeFetch(...replies: Reply[]): { fetch: HttpFetch; calls: Call[] } {
  const calls: Call[] = [];
  const fetch: HttpFetch = (url, init) => {
    calls.push({ url, init });
    const reply = replies.shift();
    if (reply === undefined) return Promise.reject(new Error('unexpected request'));
    const headers = new Map(
      Object.entries(reply.headers ?? {}).map(([k, v]) => [k.toLowerCase(), v] as const),
    );
    const response: HttpResponseLike = {
      status: reply.status,
      headers: { get: (name) => headers.get(name.toLowerCase()) ?? null },
      text: () =>
        Promise.resolve(
          reply.body === undefined
            ? ''
            : typeof reply.body === 'string'
              ? reply.body
              : JSON.stringify(reply.body),
        ),
    };
    return Promise.resolve(response);
  };
  return { fetch, calls };
}

const signedIn = {
  sessionId: '0190f0a1-0000-7000-8000-0000000000a1',
  userId: '0190f0a1-0000-7000-8000-0000000000b1',
  expiresAt: '2026-12-26T10:00:00Z',
  absoluteExpiresAt: '2027-02-24T10:00:00Z',
  token: 'tok-123',
};

const current = {
  sessionId: signedIn.sessionId,
  userId: signedIn.userId,
  homeDomain: 'corp.example',
  displayName: 'Ada',
  isOrgAdmin: false,
};

describe('auth client', () => {
  it('signs in over the LDAP form, asks for the bearer token and keeps it in the store', async () => {
    const storage = new MemoryStorage();
    const { fetch, calls } = fakeFetch({ status: 200, body: signedIn });
    const auth = createAuthClient({ baseUrl: 'https://yanki.test/app/', fetch, store: storage.kv });

    const session = await auth.signInWithPassword('ada@corp.example', 'pw');

    expect(session).toEqual({
      sessionId: signedIn.sessionId,
      userId: signedIn.userId,
      expiresAt: signedIn.expiresAt,
      absoluteExpiresAt: signedIn.absoluteExpiresAt,
      delivery: 'bearer',
    });
    expect(session).not.toHaveProperty('token');
    expect(calls[0]?.url).toBe('https://yanki.test/api/v1/auth/ldap');
    expect(calls[0]?.init.method).toBe('POST');
    expect(calls[0]?.init.headers[SESSION_DELIVERY_HEADER]).toBe('bearer');
    expect(calls[0]?.init.headers['Content-Type']).toBe('application/json');
    expect(calls[0]?.init.credentials).toBe('omit');
    expect(JSON.parse(calls[0]?.init.body ?? '')).toEqual({
      userName: 'ada@corp.example',
      password: 'pw',
    });
    expect(await auth.getToken()).toBe('tok-123');

    // A new client over the same store (an app restart) finds the session.
    const restarted = createAuthClient({ baseUrl: 'https://yanki.test', fetch, store: storage.kv });
    expect(await restarted.getToken()).toBe('tok-123');
    expect((await restarted.current())?.sessionId).toBe(signedIn.sessionId);
  });

  it('never sends a password to an http origin unless explicitly allowed', async () => {
    const { fetch, calls } = fakeFetch({ status: 200, body: signedIn });
    const auth = createAuthClient({
      baseUrl: 'http://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });

    const error: unknown = await auth
      .signInWithPassword('ada@corp.example', 'pw')
      .catch((e: unknown) => e);

    expect(isYankiAuthError(error) && error.reason).toBe('bad-request');
    expect(calls).toHaveLength(0);

    const lab = createAuthClient({
      baseUrl: 'http://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
      allowInsecurePasswordOverHttp: true,
    });
    await lab.signInWithPassword('ada@corp.example', 'pw');
    expect(calls[0]?.url).toBe('http://yanki.test/api/v1/auth/ldap');
  });

  it('cookie delivery sends credentials, stores no token and resolves an empty token', async () => {
    const storage = new MemoryStorage();
    const body = { ...signedIn, token: undefined };
    const { fetch, calls } = fakeFetch({ status: 200, body });
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: storage.kv,
      delivery: 'cookie',
    });

    await auth.signInWithPassword('ada@corp.example', 'pw');

    expect(calls[0]?.init.headers).not.toHaveProperty(SESSION_DELIVERY_HEADER);
    expect(calls[0]?.init.credentials).toBe('include');
    expect(await auth.getToken()).toBe('');
    expect(await storage.kv.get(DEFAULT_SESSION_KEY)).not.toContain('tok');
  });

  it('maps the uniform 401 to rejected with the server code, and never stores anything', async () => {
    const storage = new MemoryStorage();
    const { fetch } = fakeFetch({
      status: 401,
      body: { title: 'Sign-in failed', status: 401, code: 'sign_in_failed' },
    });
    const auth = createAuthClient({ baseUrl: 'https://yanki.test', fetch, store: storage.kv });

    const error: unknown = await auth
      .signInWithPassword('ada@corp.example', 'wrong')
      .catch((e: unknown) => e);

    expect(isYankiAuthError(error)).toBe(true);
    expect(error).toMatchObject({ reason: 'rejected', status: 401, code: 'sign_in_failed' });
    expect((error as Error).message).not.toContain('wrong');
    expect(await storage.kv.keys()).toEqual([]);
  });

  it('maps 429 with Retry-After and 503', async () => {
    const { fetch } = fakeFetch(
      { status: 429, body: { code: 'too_many_attempts' }, headers: { 'Retry-After': '30' } },
      { status: 503, body: { code: 'sign_in_unavailable' } },
    );
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });

    await expect(auth.signInWithPassword('a@b.example', 'pw')).rejects.toMatchObject({
      reason: 'rate-limited',
      code: 'too_many_attempts',
      retryAfterMs: 30_000,
    });
    await expect(auth.signInWithPassword('a@b.example', 'pw')).rejects.toMatchObject({
      reason: 'unavailable',
      status: 503,
    });
  });

  it('refuses a bearer answer without a token as a protocol error', async () => {
    const { fetch } = fakeFetch({ status: 200, body: { ...signedIn, token: undefined } });
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });

    await expect(auth.signInWithPassword('a@b.example', 'pw')).rejects.toMatchObject({
      reason: 'protocol',
    });
  });

  it('reports a failed request as transport', async () => {
    const fetch: HttpFetch = () => Promise.reject(new TypeError('fetch failed'));
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });

    await expect(auth.signInWithWindows()).rejects.toMatchObject({ reason: 'transport' });
  });

  it('Windows sign-in posts to the Negotiate endpoint with credentials included', async () => {
    const { fetch, calls } = fakeFetch({ status: 200, body: signedIn });
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });

    await auth.signInWithWindows();

    expect(calls[0]?.url).toBe('https://yanki.test/api/v1/auth/negotiate');
    expect(calls[0]?.init.credentials).toBe('include');
    expect(calls[0]?.init.body).toBeUndefined();
    expect(await auth.getToken()).toBe('tok-123');
  });

  it('reads the session with the bearer token and forgets it on 401', async () => {
    const storage = new MemoryStorage();
    const { fetch, calls } = fakeFetch(
      { status: 200, body: signedIn },
      { status: 200, body: current },
      { status: 401 },
    );
    const auth = createAuthClient({ baseUrl: 'https://yanki.test', fetch, store: storage.kv });
    await auth.signInWithPassword('ada@corp.example', 'pw');

    expect(await auth.getSession()).toEqual(current);
    expect(calls[1]?.init.headers.Authorization).toBe('Bearer tok-123');
    expect(await auth.getSession()).toBeNull();
    expect(await auth.getToken()).toBe('');
    expect(await storage.kv.get(DEFAULT_SESSION_KEY)).toBeUndefined();
  });

  it('tells a revoked session from one without a reason (P18 b) and keeps the last answer', async () => {
    const storage = new MemoryStorage();
    const { fetch } = fakeFetch(
      { status: 200, body: signedIn },
      { status: 200, body: current },
      { status: 401, body: { reason: 'revoked' } },
      { status: 401 },
      { status: 401, body: { reason: 'something-else' } },
    );
    const auth = createAuthClient({ baseUrl: 'https://yanki.test', fetch, store: storage.kv });
    expect(auth.lastSessionCheck()).toBeUndefined();
    await auth.signInWithPassword('ada@corp.example', 'pw');

    expect(await auth.checkSession()).toEqual({ status: 'active', session: current });
    expect(await auth.checkSession()).toEqual({ status: 'none', reason: 'revoked' });
    expect(await storage.kv.get(DEFAULT_SESSION_KEY)).toBeUndefined();
    expect(auth.lastSessionCheck()).toEqual({ status: 'none', reason: 'revoked' });
    expect(await auth.getSession()).toBeNull();
    expect(auth.lastSessionCheck()).toEqual({ status: 'none' });
    expect(await auth.checkSession()).toEqual({ status: 'none' });
  });

  it('signs out on the server and forgets the session; 401 counts as already signed out', async () => {
    const storage = new MemoryStorage();
    const { fetch, calls } = fakeFetch(
      { status: 200, body: signedIn },
      { status: 204 },
      { status: 200, body: signedIn },
      { status: 401 },
    );
    const auth = createAuthClient({ baseUrl: 'https://yanki.test', fetch, store: storage.kv });

    await auth.signInWithPassword('ada@corp.example', 'pw');
    await auth.signOut();
    expect(calls[1]?.url).toBe('https://yanki.test/api/v1/auth/signout');
    expect(calls[1]?.init.headers.Authorization).toBe('Bearer tok-123');
    expect(await auth.current()).toBeNull();

    await auth.signInWithPassword('ada@corp.example', 'pw');
    await auth.signOut();
    expect(await auth.current()).toBeNull();
  });

  it('keeps the session when the server cannot sign out now', async () => {
    const { fetch } = fakeFetch({ status: 200, body: signedIn }, { status: 503 });
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch,
      store: new MemoryStorage().kv,
    });
    await auth.signInWithPassword('ada@corp.example', 'pw');

    await expect(auth.signOut()).rejects.toMatchObject({ reason: 'unavailable' });
    expect(await auth.getToken()).toBe('tok-123');
  });

  it('ignores a corrupt stored session', async () => {
    const storage = new MemoryStorage();
    await storage.kv.set(DEFAULT_SESSION_KEY, '{not json');
    const auth = createAuthClient({
      baseUrl: 'https://yanki.test',
      fetch: fakeFetch().fetch,
      store: storage.kv,
    });

    expect(await auth.current()).toBeNull();
    expect(await auth.getToken()).toBe('');
  });

  it('refuses a relative base URL', () => {
    expect(() =>
      createAuthClient({
        baseUrl: '/api',
        fetch: fakeFetch().fetch,
        store: new MemoryStorage().kv,
      }),
    ).toThrow(TypeError);
  });
});
