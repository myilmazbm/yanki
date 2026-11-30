// The seam the chat data layer attaches through (P17 (g), platform/lifecycle.ts): it registers
// from its own folder and the app follows, without the router, the shell or the sign-in screens
// knowing about it. Pinned here because nothing else in this package exercises it.
import { act, cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createTranslator } from '@yanki/i18n';
import { useState } from 'react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { authMessages } from '../src/features/auth/messages.ts';
import {
  endSession,
  registerConnectionSource,
  registerShellGate,
  registerSignInStep,
  registerSignOutStep,
  SignInStepError,
} from '../src/platform/lifecycle.ts';
import type { ConnectionState, SignInContext } from '../src/platform/lifecycle.ts';
import { resetSession } from '../src/platform/session.ts';
import { shellMessages } from '../src/shell/messages.ts';
import { OtherTabScreen } from '../src/shell/OtherTabScreen.tsx';
import { fakeNode, renderApp, respond, SESSION } from './harness.tsx';

const auth = createTranslator(authMessages, 'tr');
const shell = createTranslator(shellMessages, 'tr');
const cleanups: (() => void)[] = [];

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
