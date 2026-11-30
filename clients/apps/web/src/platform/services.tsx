import { createAuthClient } from '@yanki/core';
import type { AuthClient, HttpFetch, KvStore } from '@yanki/core';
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

export function createAppServices(options: AppServicesOptions): AppServices {
  return {
    origin: options.origin,
    fetch: options.fetch,
    auth: createAuthClient({
      baseUrl: options.origin,
      fetch: options.fetch,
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
