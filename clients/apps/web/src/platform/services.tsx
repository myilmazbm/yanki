import { createAuthClient } from '@yanki/core';
import type {
  AuthClient,
  HttpFetch,
  HttpRequestInitLike,
  HttpResponseLike,
  KvStore,
} from '@yanki/core';
import { createContext, use } from 'react';
import type { ReactNode } from 'react';

/**
 * What the screens of the app reach the server through. Created once in `main.tsx`; tests pass
 * their own `fetch`.
 */
export interface AppServices {
  /** The app's origin; every HTTP path is relative to it. */
  readonly origin: string;
  readonly fetch: HttpFetch;
  /** Sign-in, session and sign-out (cookie delivery: the token never reaches script). */
  readonly auth: AuthClient;
}

export interface AppServicesOptions {
  origin: string;
  fetch: HttpFetch;
}

/**
 * Password sign-in over plain http is refused before any request (core's rule), except on a
 * loopback origin of a development build, where `pnpm dev` serves the app.
 */
function isDevLoopback(origin: string): boolean {
  if (!import.meta.env.DEV) return false;
  const { protocol, hostname } = new URL(origin);
  // `URL.hostname` keeps the brackets of an IPv6 address.
  const host = hostname.replace(/^\[(.*)\]$/, '$1');
  return protocol === 'http:' && (host === 'localhost' || host === '127.0.0.1' || host === '::1');
}

/**
 * The auth client keeps only the session's ids here (cookie delivery). The server's answer to
 * `GET /api/v1/auth/session` is the truth on every start, so memory is enough.
 */
function memoryKv(): KvStore {
  const data = new Map<string, string>();
  return {
    get: (key) => Promise.resolve(data.get(key)),
    set: (key, value) => {
      data.set(key, value);
      return Promise.resolve();
    },
    delete: (key) => {
      data.delete(key);
      return Promise.resolve();
    },
    keys: (prefix = '') =>
      Promise.resolve([...data.keys()].filter((key) => key.startsWith(prefix))),
  };
}

const SESSION_LOOKUP_PATH = '/api/v1/auth/session';
/** How long one session lookup may take, its body included. */
const SESSION_LOOKUP_LIMIT_MS = 15_000;

/**
 * Whether the body, read without an error, has the length its answer declared. An answer without a
 * length, or with an encoded body (the length counts the encoded bytes), counts as complete: nothing
 * here can tell. `text()` drops a byte order mark, so exactly its 3 bytes may be missing.
 */
function hasDeclaredLength(body: string, headers: HttpResponseLike['headers']): boolean {
  const declared = headers.get('Content-Length');
  if (declared === null || !/^\d+$/.test(declared) || headers.get('Content-Encoding') !== null) {
    return true;
  }
  const missing = Number(declared) - new TextEncoder().encode(body).length;
  return missing <= 0 || missing === 3;
}

/**
 * Makes a session lookup without a complete answer fail as the fetch itself (reason `transport`),
 * which is asked again. The auth client would take it for a broken answer (`protocol`, or a `401`
 * without its reason), which nobody asks again; so the body is read here.
 *
 * - **No complete answer after {@link SESSION_LOOKUP_LIMIT_MS}:** a request accepted and never
 *   answered would otherwise hold every later try (`ensureSession` shares the one that is out).
 * - **The body breaks off** (the server went away in the middle of it): reading it fails, or it is
 *   shorter than declared. A `429` or 5xx goes on without its body: the status already means "ask
 *   again", and its `Retry-After` must not get lost.
 *
 * An answer that arrived complete is the auth client's to judge, whoever sent it.
 */
function wholeSessionLookup(fetch: HttpFetch): HttpFetch {
  return async (url, init) => {
    if (init.method !== 'GET' || new URL(url).pathname !== SESSION_LOOKUP_PATH) {
      return fetch(url, init);
    }
    const controller = new AbortController();
    const limited: HttpRequestInitLike & { signal: AbortSignal } = {
      ...init,
      signal: controller.signal,
    };
    const whole = async () => {
      const response = await fetch(url, limited);
      const body = response.text();
      const complete = await body.then(
        (text) => hasDeclaredLength(text, response.headers),
        () => false,
      );
      if (!complete && response.status !== 429 && response.status < 500) {
        throw new Error('the answer to the session lookup broke off');
      }
      return { status: response.status, headers: response.headers, text: () => body };
    };
    let timer: ReturnType<typeof setTimeout> | undefined;
    const limit = new Promise<never>((_, reject) => {
      timer = setTimeout(() => {
        // Rejected before the abort: what the abort does to the body cannot win the race.
        reject(new Error('the session lookup exceeded its time limit'));
        controller.abort();
      }, SESSION_LOOKUP_LIMIT_MS);
    });
    try {
      return await Promise.race([whole(), limit]);
    } finally {
      clearTimeout(timer);
    }
  };
}

export function createAppServices(options: AppServicesOptions): AppServices {
  return {
    origin: options.origin,
    fetch: options.fetch,
    auth: createAuthClient({
      baseUrl: options.origin,
      fetch: wholeSessionLookup(options.fetch),
      store: memoryKv(),
      delivery: 'cookie',
      allowInsecurePasswordOverHttp: isDevLoopback(options.origin),
    }),
  };
}

const ServicesContext = createContext<AppServices | null>(null);

export function ServicesProvider({
  services,
  children,
}: {
  services: AppServices;
  children: ReactNode;
}) {
  return <ServicesContext value={services}>{children}</ServicesContext>;
}

export function useServices(): AppServices {
  const services = use(ServicesContext);
  if (services === null) throw new Error('useServices outside ServicesProvider');
  return services;
}
