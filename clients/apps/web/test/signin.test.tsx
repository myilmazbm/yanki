import { createMemoryHistory } from '@tanstack/react-router';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { HttpFetch, HttpRequestInitLike, HttpResponseLike } from '@yanki/core';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { tr as authTr } from '../src/features/auth/i18n.tr.ts';
import { safeReturnPath } from '../src/features/auth/oidc.ts';
import { registerSignOutStep, resetSession } from '../src/features/auth/session.ts';
import { createAppServices } from '../src/platform/services.tsx';
import { App } from '../src/router/App.tsx';
import { createAppRouter } from '../src/router/router.ts';
import { tr as shellTr } from '../src/shell/i18n.tr.ts';

const ORIGIN = 'http://localhost';
const SOURCE_ID = '0193a2b4-0000-7000-8000-000000000001';
const SESSION = {
  sessionId: '0193a2b4-0000-7000-8000-0000000000aa',
  userId: '0193a2b4-0000-7000-8000-0000000000bb',
  homeDomain: 'corp.example',
  displayName: 'Test User',
  isOrgAdmin: true,
};
const SIGNED_IN = {
  sessionId: SESSION.sessionId,
  userId: SESSION.userId,
  expiresAt: '2030-01-01T00:00:00Z',
  absoluteExpiresAt: '2030-03-01T00:00:00Z',
};

type Handler = (init: HttpRequestInitLike) => HttpResponseLike;

function respond(status: number, body?: unknown, headers: Record<string, string> = {}) {
  const lower = Object.fromEntries(Object.entries(headers).map(([k, v]) => [k.toLowerCase(), v]));
  return {
    status,
    headers: { get: (name: string) => lower[name.toLowerCase()] ?? null },
    text: () => Promise.resolve(body === undefined ? '' : JSON.stringify(body)),
  };
}

/** A scripted node: each `METHOD path` answers from its queue (the last answer repeats). */
function fakeNode(routes: Record<string, Handler[]>) {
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

function renderApp(fetch: HttpFetch, path: string) {
  const services = createAppServices({ origin: ORIGIN, fetch });
  const router = createAppRouter(services, createMemoryHistory({ initialEntries: [path] }));
  render(<App services={services} locale="tr" router={router} />);
}

beforeEach(() => {
  // jsdom has no layout; the router's scroll restoration calls it.
  window.scrollTo = () => undefined;
  resetSession();
  window.sessionStorage.clear();
});

afterEach(() => {
  cleanup();
});

describe('sign-in', () => {
  it('signs in with the LDAP form after a failed silent Windows sign-in and opens the requested page', async () => {
    const user = userEvent.setup();
    const ldapBodies: string[] = [];
    const node = fakeNode({
      'GET /api/v1/auth/session': [() => respond(401), () => respond(200, SESSION)],
      'POST /api/v1/auth/negotiate': [
        () => respond(401, undefined, { 'WWW-Authenticate': 'Negotiate' }),
      ],
      'GET /api/v1/auth/oidc/sources': [() => respond(200, [{ id: SOURCE_ID, name: 'Corp' }])],
      'POST /api/v1/auth/ldap': [
        (init) => {
          ldapBodies.push(init.body ?? '');
          return respond(401, { title: 'x', status: 401, code: 'sign_in_failed' });
        },
        (init) => {
          ldapBodies.push(init.body ?? '');
          return respond(200, SIGNED_IN);
        },
      ],
    });
    renderApp(node.fetch, '/admin');

    // The silent attempt fails quietly; the methods appear, the OIDC button keeps the target.
    // The form stays on the page during the attempt (focus survives it), disabled until it ends.
    const windows = await screen.findByRole('button', { name: authTr.windowsButton });
    await waitFor(() => {
      expect(windows.getAttribute('aria-disabled')).toBe('false');
    });
    expect(node.calls.filter((call) => call === 'POST /api/v1/auth/negotiate')).toHaveLength(1);
    const oidc = await screen.findByRole('link', { name: authTr.oidcButton('Corp') });
    expect(oidc.getAttribute('href')).toBe(
      `/api/v1/auth/oidc/${SOURCE_ID}/start?return_path=%2Fadmin`,
    );

    const userName = screen.getByLabelText(authTr.userName);
    const password = screen.getByLabelText(authTr.password);

    // A name that is not a UPN never reaches the server (it would count against the name's limit).
    await user.type(userName, 'jdoe');
    await user.type(password, 'secret-1');
    await user.click(screen.getByRole('button', { name: authTr.submit }));
    expect((await screen.findByRole('alert')).textContent).toBe(authTr.userNameShape);
    expect(ldapBodies).toHaveLength(0);

    await user.clear(userName);
    await user.type(userName, 'jdoe@corp.example');
    await user.click(screen.getByRole('button', { name: authTr.submit }));
    expect((await screen.findByRole('alert')).textContent).toBe(authTr.signInFailed);
    expect((password as HTMLInputElement).value).toBe('');

    await user.type(password, 'secret-2');
    await user.click(screen.getByRole('button', { name: authTr.submit }));
    expect(await screen.findByRole('heading', { name: shellTr.adminTitle })).toBeTruthy();
    expect(JSON.parse(ldapBodies[1] ?? '{}')).toEqual({
      userName: 'jdoe@corp.example',
      password: 'secret-2',
    });
  });

  it('does not try Windows sign-in again after the user signed out', async () => {
    const user = userEvent.setup();
    const node = fakeNode({
      'GET /api/v1/auth/session': [() => respond(200, SESSION)],
      'POST /api/v1/auth/signout': [() => respond(204)],
      'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
    });
    renderApp(node.fetch, '/');

    await user.click(await screen.findByRole('button', { name: shellTr.signOut }));
    expect(await screen.findByRole('button', { name: authTr.windowsButton })).toBeTruthy();
    expect(node.calls).toContain('POST /api/v1/auth/signout');
    expect(node.calls).not.toContain('POST /api/v1/auth/negotiate');
  });

  it('leaves the shell when the server cannot confirm the sign-out, and a step can cancel quietly', async () => {
    const user = userEvent.setup();
    let cancel = true;
    const unregister = registerSignOutStep(() => Promise.resolve(cancel ? 'cancel' : 'continue'));
    const node = fakeNode({
      'GET /api/v1/auth/session': [() => respond(200, SESSION)],
      'POST /api/v1/auth/signout': [() => respond(503), () => respond(204)],
      'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
    });
    try {
      renderApp(node.fetch, '/');
      const signOutButton = await screen.findByRole('button', { name: shellTr.signOut });

      // The user stays (for example at the queue warning): no request, no message.
      await user.click(signOutButton);
      expect(await screen.findByRole('button', { name: shellTr.signOut })).toBeTruthy();
      expect(node.calls).not.toContain('POST /api/v1/auth/signout');
      expect(screen.queryByRole('alert')).toBeNull();

      // The server fails after the steps ran: the sign-in page says so and asks again on request.
      cancel = false;
      await user.click(screen.getByRole('button', { name: shellTr.signOut }));
      expect((await screen.findByRole('alert')).textContent).toContain(authTr.signOutUnconfirmed);
      await user.click(screen.getByRole('button', { name: authTr.retrySignOut }));
      expect(await screen.findByText(authTr.signOutDone)).toBeTruthy();
      expect(node.calls.filter((call) => call === 'POST /api/v1/auth/signout')).toHaveLength(2);
    } finally {
      unregister();
    }
  });

  it('sends a signed-in user who opens the sign-in page on, without a new Windows sign-in', async () => {
    const node = fakeNode({
      'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    });
    renderApp(node.fetch, '/signin?redirect=%2Fadmin');

    expect(await screen.findByRole('heading', { name: shellTr.adminTitle })).toBeTruthy();
    expect(node.calls).not.toContain('POST /api/v1/auth/negotiate');
  });

  it('keeps the post-sign-in navigation on this origin', () => {
    for (const unsafe of [
      '//evil.example/x',
      '/\\evil.example',
      'https://evil.example',
      'x',
      '/a\nb',
      // Longer than the server's 512-character limit for the OIDC return_path.
      `/search?q=${'a'.repeat(600)}`,
    ]) {
      expect(safeReturnPath(unsafe)).toBe('/');
    }
    expect(safeReturnPath('/signin?redirect=%2F')).toBe('/');
    expect(safeReturnPath('/admin?tab=nodes#top')).toBe('/admin?tab=nodes#top');
  });
});
