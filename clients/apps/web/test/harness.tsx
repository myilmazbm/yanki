// Shared helpers of the app's component tests: a scripted node behind core's HTTP seam and the
// whole app rendered on a memory history.
import { createMemoryHistory } from '@tanstack/react-router';
import { render } from '@testing-library/react';
import type { HttpFetch, HttpRequestInitLike, HttpResponseLike } from '@yanki/core';
import { createAppServices } from '../src/platform/services.tsx';
import { App } from '../src/router/App.tsx';
import { createAppRouter } from '../src/router/router.ts';

const ORIGIN = 'http://localhost';

export const SESSION = {
  sessionId: '0193a2b4-0000-7000-8000-0000000000aa',
  userId: '0193a2b4-0000-7000-8000-0000000000bb',
  homeDomain: 'corp.example',
  displayName: 'Test User',
  isOrgAdmin: true,
};

type Handler = (init: HttpRequestInitLike) => HttpResponseLike;

export function respond(
  status: number,
  body?: unknown,
  headers: Record<string, string> = {},
): HttpResponseLike {
  const lower = Object.fromEntries(Object.entries(headers).map(([k, v]) => [k.toLowerCase(), v]));
  return {
    status,
    headers: { get: (name: string) => lower[name.toLowerCase()] ?? null },
    text: () => Promise.resolve(body === undefined ? '' : JSON.stringify(body)),
  };
}

/** A scripted node: each `METHOD path` answers from its queue (the last answer repeats). */
export function fakeNode(routes: Record<string, Handler[]>) {
  const calls: string[] = [];
  const fetch: HttpFetch = (url, init) => {
    const key = `${init.method} ${url.slice(ORIGIN.length)}`;
    calls.push(key);
    const queue = routes[key];
    const handler = queue === undefined ? undefined : queue.length > 1 ? queue.shift() : queue[0];
    return Promise.resolve(handler === undefined ? respond(404) : handler(init));
  };
  return { fetch, calls };
}

/** Renders the app at `path`; returns its router. */
export function renderApp(fetch: HttpFetch, path: string) {
  const services = createAppServices({ origin: ORIGIN, fetch });
  const router = createAppRouter(services, createMemoryHistory({ initialEntries: [path] }));
  render(<App services={services} router={router} />);
  return router;
}
