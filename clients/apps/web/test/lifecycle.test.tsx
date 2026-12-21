// The seam the chat data layer attaches through (P17 (g), platform/lifecycle.ts): it registers
// from its own folder and the app follows, without the router, the shell or the sign-in screens
// knowing about it. Pinned here because nothing else in this package exercises it.
import { createRoute } from '@tanstack/react-router';
import type { AnyRoute } from '@tanstack/react-router';
import { act, cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createTranslator } from '@yanki/i18n';
import { useState } from 'react';
import type { ReactNode } from 'react';
import { afterEach, beforeAll, beforeEach, expect, test } from 'vitest';
import { authMessages } from '../src/features/auth/messages.ts';
import type { ClientErrorReport } from '@yanki/core';
import { ErrorReporter } from '../src/data/reporter.ts';
import {
  endSession,
  getSessionState,
  markCleanupIncomplete,
  registerConnectionSource,
  registerRenderErrorReporter,
  registerShellGate,
  registerSignInStep,
  registerSignOutStep,
  SignInStepError,
  subscribeSession,
} from '../src/platform/lifecycle.ts';
import type { ConnectionState, SessionState, SignInContext } from '../src/platform/lifecycle.ts';
import { MEETING_LINK_KEY } from '../src/platform/meetingLink.ts';
import { resetSession } from '../src/platform/session.ts';
import { appRoute } from '../src/router/roots.ts';
import { shellMessages } from '../src/shell/messages.ts';
import { OtherTabScreen } from '../src/shell/OtherTabScreen.tsx';
import { fakeNode, renderApp, respond, SESSION } from './harness.tsx';

const auth = createTranslator(authMessages, 'tr');
const shell = createTranslator(shellMessages, 'tr');
const cleanups: (() => void)[] = [];

beforeAll(async () => {
  // The first test opens `/admin`, a lazy route: the router renders nothing until its modules are
  // transformed (with the React Compiler) on first import, which on a slow runner took longer than
  // the gate heading's wait. Loaded here first, so the waits below are for the app, not the transform.
  await import('../src/admin/admin.lazy.ts');
});

beforeEach(() => {
  window.scrollTo = () => undefined;
  resetSession();
  window.sessionStorage.clear();
});

afterEach(() => {
  cleanup();
  for (const remove of cleanups.splice(0)) remove();
});

/** Stands in for the single active tab guard: another tab holds the store until "Use here". */
function OtherTabGate({ children }: { readonly children: ReactNode }) {
  const [mine, setMine] = useState(false);
  return mine ? (
    children
  ) : (
    <OtherTabScreen
      onUseHere={() => {
        setMine(true);
      }}
    />
  );
}

test('sign-in steps, a gate in place of the shell, the connection source and the end of a session', async () => {
  const user = userEvent.setup();
  const contexts: SignInContext[] = [];
  let state: ConnectionState = 'connecting';
  const listeners = new Set<() => void>();
  cleanups.push(
    registerSignInStep((context) => {
      contexts.push(context);
      return Promise.resolve();
    }),
    registerShellGate(OtherTabGate),
  );
  const unregisterSource = registerConnectionSource({
    getState: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  });
  cleanups.push(unregisterSource);
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  const router = renderApp(node.fetch, '/admin');

  // The gate shows its screen instead of the shell and takes the focus.
  const heading = await screen.findByRole('heading', {
    name: shell('otherTabTitle', { product: 'Yankı' }),
  });
  expect(document.activeElement).toBe(heading);
  expect(contexts.map((context) => context.session.sessionId)).toEqual([SESSION.sessionId]);
  expect(screen.queryByRole('navigation')).toBeNull();

  await user.click(screen.getByRole('button', { name: shell('useHere') }));
  expect(await screen.findByRole('navigation', { name: shell('navLabel') })).toBeTruthy();
  // The screen that held the focus is gone: the shell's main pane takes it over.
  expect(document.activeElement?.id).toBe('main');

  // The registered source drives the indicator; removing it hands it back.
  expect(screen.getByText(shell('connecting'))).toBeTruthy();
  act(() => {
    state = 'online';
    for (const listener of listeners) listener();
  });
  expect(screen.queryByText(shell('connecting'))).toBeNull();

  // The server ended the session: the steps' signal aborts, the app leaves for the sign-in page
  // and says why, without a silent Windows sign-in, and comes back to the same page afterwards.
  act(() => {
    endSession('revoked');
  });
  expect(await screen.findByText(auth('sessionRevoked'))).toBeTruthy();
  expect(contexts[0]?.signal.aborted).toBe(true);
  expect(node.calls).not.toContain('POST /api/v1/auth/negotiate');
  expect(contexts).toHaveLength(1);
  expect(router.state.location.search).toEqual({ redirect: '/admin' });
});

test('a session that ends while a sign-in step runs leads to the sign-in page, not an error', async () => {
  let started!: () => void;
  const running = new Promise<void>((resolve) => {
    started = resolve;
  });
  cleanups.push(
    registerSignInStep(
      ({ signal }) =>
        new Promise<void>((_resolve, reject) => {
          started();
          signal.addEventListener('abort', () => {
            reject(signal.reason as Error);
          });
        }),
    ),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');

  await running;
  act(() => {
    endSession('expired');
  });
  expect(await screen.findByText(auth('sessionExpired'))).toBeTruthy();
  expect(screen.queryByText(shell('routeError'))).toBeNull();
});

test("a failed sign-in step shows the step's text and lets the user sign out", async () => {
  const user = userEvent.setup();
  cleanups.push(
    registerSignInStep(() =>
      Promise.reject(new SignInStepError('storage blocked', () => 'Yerel depo açılamadı.')),
    ),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'POST /api/v1/auth/signout': [() => respond(204)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');

  expect((await screen.findByRole('alert')).textContent).toContain('Yerel depo açılamadı.');
  await user.click(screen.getByRole('button', { name: shell('signOut') }));
  expect(await screen.findByText(auth('signOutDone'))).toBeTruthy();
  expect(node.calls).toContain('POST /api/v1/auth/signout');
});

test('a failed sign-out step does not skip the later ones, and the sign-in page warns', async () => {
  const user = userEvent.setup();
  const ran: string[] = [];
  cleanups.push(
    registerSignOutStep(() => {
      ran.push('stop');
      return Promise.reject(new Error('stop failed'));
    }),
    registerSignOutStep(() => {
      ran.push('delete');
      return Promise.resolve('continue');
    }),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'POST /api/v1/auth/signout': [() => respond(204)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');

  await user.click(
    await screen.findByRole('button', { name: shell('account', { name: SESSION.displayName }) }),
  );
  await user.click(await screen.findByRole('menuitem', { name: shell('signOut') }));
  expect(await screen.findByText(auth('signOutIncomplete'))).toBeTruthy();
  expect(ran).toEqual(['stop', 'delete']);
  expect(document.activeElement).toBe(screen.getByRole('heading', { name: auth('title') }));
});

test('a sign-out forgets a meeting link waiting in the tab; a cancelled one keeps it', async () => {
  const user = userEvent.setup();
  let stay = true;
  cleanups.push(registerSignOutStep(() => Promise.resolve(stay ? 'cancel' : 'continue')));
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'POST /api/v1/auth/signout': [() => respond(204)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');
  const account = await screen.findByRole('button', {
    name: shell('account', { name: SESSION.displayName }),
  });
  window.sessionStorage.setItem(MEETING_LINK_KEY, '/meet/0190f0a1-0000-7000-8000-000000000001#s');

  // The person chose to stay: the link still waits.
  await user.click(account);
  await user.click(await screen.findByRole('menuitem', { name: shell('signOut') }));
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).not.toBeNull();

  // Signed out: the next person to sign in in this tab finds no link.
  stay = false;
  await user.click(account);
  await user.click(await screen.findByRole('menuitem', { name: shell('signOut') }));
  expect(await screen.findByText(auth('signOutDone'))).toBeTruthy();
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
});

test("a page load without a session: subscribers read the check's reason from one request; an owed deletion is said", async () => {
  const seen: SessionState[] = [];
  cleanups.push(
    subscribeSession(() => {
      seen.push(getSessionState());
    }),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(401, { reason: 'revoked' })],
    'POST /api/v1/auth/negotiate': [() => respond(401)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');

  expect(await screen.findByRole('heading', { name: auth('title') })).toBeTruthy();
  expect(seen[0]).toEqual({ status: 'signed-out', check: { status: 'none', reason: 'revoked' } });
  expect(node.calls.filter((call) => call === 'GET /api/v1/auth/session')).toHaveLength(1);
  expect(screen.queryByText(auth('previousDataLeft', { product: 'Yankı' }))).toBeNull();

  // The data layer could not delete what the reason said to delete.
  act(() => {
    markCleanupIncomplete();
  });
  expect(await screen.findByText(auth('previousDataLeft', { product: 'Yankı' }))).toBeTruthy();
});

test('a session ended with its clean-up incomplete: the sign-in page says why and that data is left', async () => {
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');
  expect(await screen.findByRole('navigation', { name: shell('navLabel') })).toBeTruthy();

  act(() => {
    endSession('revoked', { cleanupIncomplete: true });
  });
  expect(await screen.findByText(auth('sessionRevoked'))).toBeTruthy();
  expect(screen.getByText(auth('previousDataLeft', { product: 'Yankı' }))).toBeTruthy();
});

test('a render error caught by a route error component reaches the reporter once, scrubbed; a failed load does not', async () => {
  const sent: ClientErrorReport[] = [];
  const reporter = new ErrorReporter({
    platform: 'web',
    send: (report) => {
      sent.push(report);
      return Promise.resolve();
    },
    appVersion: 'test',
    origin: 'http://localhost',
  });
  const caught: unknown[] = [];
  let fail = true;
  function Broken(): ReactNode {
    // A screen that echoes what the user typed into its error.
    if (fail) throw new Error('cannot render "draft: meet at noon" for ada@corp.example');
    return null;
  }
  cleanups.push(
    registerRenderErrorReporter((error) => {
      caught.push(error);
      reporter.report(error, 'render');
    }),
    registerShellGate(Broken),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/');

  expect((await screen.findByRole('alert')).textContent).toContain(shell('routeError'));
  expect(caught).toHaveLength(1);
  expect(sent).toHaveLength(1);
  expect(sent[0]?.context).toEqual({ source: 'render' });
  const text = JSON.stringify(sent[0]);
  expect(text).not.toContain('noon');
  expect(text).not.toContain('ada@');

  // A sign-in step that fails is the route's load error: shown, not reported.
  cleanup();
  fail = false;
  resetSession();
  cleanups.push(
    registerSignInStep(() => Promise.reject(new SignInStepError('blocked', () => 'Engellendi.'))),
  );
  renderApp(node.fetch, '/');
  expect((await screen.findByRole('alert')).textContent).toContain('Engellendi.');
  expect(caught).toHaveLength(1);
});

test('a render error in a nested route with its own error component is reported once, by that route', async () => {
  const caught: unknown[] = [];
  function Broken(): ReactNode {
    throw new Error('nested render failure');
  }
  function NestedError(): ReactNode {
    return <p>nested route error</p>;
  }
  // A feature route under the app route, as features hang theirs (router/roots.ts).
  const nested = createRoute({
    getParentRoute: () => appRoute,
    path: 'nested',
    component: Broken,
    errorComponent: NestedError,
  });
  const children: AnyRoute[] = [...(appRoute.children as readonly AnyRoute[])];
  appRoute.addChildren([...children, nested]);
  cleanups.push(
    () => {
      appRoute.addChildren(children);
    },
    registerRenderErrorReporter((error) => {
      caught.push(error);
    }),
  );
  const node = fakeNode({
    'GET /api/v1/auth/session': [() => respond(200, SESSION)],
    'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
  });
  renderApp(node.fetch, '/nested');

  expect(await screen.findByText('nested route error')).toBeTruthy();
  // The shell around it stays; the app route's boundary saw nothing.
  expect(screen.getByRole('navigation', { name: shell('navLabel') })).toBeTruthy();
  expect(screen.queryByText(shell('routeError'))).toBeNull();
  expect(caught).toHaveLength(1);
});
