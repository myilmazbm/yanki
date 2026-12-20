import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createTranslator } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest';
import { authMessages } from '../src/features/auth/messages.ts';
import { safeReturnPath } from '../src/features/auth/oidc.ts';
import { registerSignOutStep, resetSession } from '../src/platform/session.ts';
import { shellMessages } from '../src/shell/messages.ts';
import { fakeNode, renderApp, respond, SESSION } from './harness.tsx';

const auth = createTranslator(authMessages, 'tr');
const shell = createTranslator(shellMessages, 'tr');

const SOURCE_ID = '0193a2b4-0000-7000-8000-000000000001';
const SIGNED_IN = {
  sessionId: SESSION.sessionId,
  userId: SESSION.userId,
  expiresAt: '2030-01-01T00:00:00Z',
  absoluteExpiresAt: '2030-03-01T00:00:00Z',
};

beforeAll(async () => {
  // The admin page the flows open is a lazy route: its modules are transformed (with the React
  // Compiler) on first import, which under a loaded suite took longer than a heading's wait. Loaded
  // here first, so the waits below are for the sign-in, not for the transform.
  await import('../src/admin/admin.lazy.ts');
});

beforeEach(() => {
  // jsdom has no layout; the router's scroll restoration calls it.
  window.scrollTo = () => undefined;
  resetSession();
  window.sessionStorage.clear();
});

afterEach(() => {
  cleanup();
});

async function signOutFromMenu(user: ReturnType<typeof userEvent.setup>) {
  await user.click(
    await screen.findByRole('button', { name: shell('account', { name: SESSION.displayName }) }),
  );
  await user.click(await screen.findByRole('menuitem', { name: shell('signOut') }));
}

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
    const windows = await screen.findByRole('button', { name: auth('windowsButton') });
    await waitFor(() => {
      expect(windows.getAttribute('aria-disabled')).toBe('false');
    });
    expect(node.calls.filter((call) => call === 'POST /api/v1/auth/negotiate')).toHaveLength(1);
    const oidc = await screen.findByRole('link', { name: auth('oidcButton', { name: 'Corp' }) });
    expect(oidc.getAttribute('href')).toBe(
      `/api/v1/auth/oidc/${SOURCE_ID}/start?return_path=%2Fadmin`,
    );

    const userName = screen.getByRole('textbox', { name: auth('userName') });
    const password = screen.getByLabelText(auth('password'));

    // A name that is not a UPN never reaches the server (it would count against the name's
    // limit); the field says why and takes the focus.
    await user.type(userName, 'jdoe');
    await user.type(password, 'secret-1');
    await user.click(screen.getByRole('button', { name: auth('submit') }));
    expect(userName.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(userName);
    expect(screen.getByText(auth('userNameShape')).id).not.toBe('');
    expect(userName.getAttribute('aria-describedby')).toContain(
      screen.getByText(auth('userNameShape')).id,
    );
    expect(ldapBodies).toHaveLength(0);

    await user.clear(userName);
    await user.type(userName, 'jdoe@corp.example');
    await user.click(screen.getByRole('button', { name: auth('submit') }));
    expect((await screen.findByRole('alert')).textContent).toBe(auth('signInFailed'));
    expect((password as HTMLInputElement).value).toBe('');

    await user.type(password, 'secret-2');
    await user.click(screen.getByRole('button', { name: auth('submit') }));
    expect(await screen.findByRole('heading', { name: shell('adminTitle') })).toBeTruthy();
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

    await signOutFromMenu(user);
    expect(await screen.findByRole('button', { name: auth('windowsButton') })).toBeTruthy();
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

      // The user stays (for example at the queue warning): no request, no message.
      await signOutFromMenu(user);
      expect(
        await screen.findByRole('button', {
          name: shell('account', { name: SESSION.displayName }),
        }),
      ).toBeTruthy();
      expect(node.calls).not.toContain('POST /api/v1/auth/signout');
      expect(screen.queryByRole('alert')).toBeNull();

      // The server fails after the steps ran: the sign-in page says so, starts reading at its
      // heading, and asks again on request.
      cancel = false;
      await signOutFromMenu(user);
      expect(await screen.findByText(auth('signOutUnconfirmed'))).toBeTruthy();
      expect(document.activeElement).toBe(screen.getByRole('heading', { name: auth('title') }));
      await user.click(screen.getByRole('button', { name: auth('retrySignOut') }));
      expect(await screen.findByText(auth('signOutDone'))).toBeTruthy();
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

    expect(await screen.findByRole('heading', { name: shell('adminTitle') })).toBeTruthy();
    expect(node.calls).not.toContain('POST /api/v1/auth/negotiate');
  });

  it('shows a fixed text for a failed OIDC return, never the URL, and drops the code from it', async () => {
    for (const [code, text] of [
      ['oidc_account', auth('oidcAccount', { product: brand.name })],
      ['oidc_unavailable', auth('oidcUnavailable')],
      ['<b>Provider says no</b>', auth('oidcFailed')],
    ] as const) {
      resetSession();
      const node = fakeNode({
        'GET /api/v1/auth/session': [() => respond(401)],
        'GET /api/v1/auth/oidc/sources': [() => respond(200, [])],
      });
      const router = renderApp(node.fetch, `/signin?error=${encodeURIComponent(code)}`);
      expect((await screen.findByRole('alert')).textContent).toBe(text);
      expect(document.body.textContent).not.toContain('Provider says no');
      await waitFor(() => {
        expect(router.state.location.search).toEqual({});
      });
      // The user just chose a method: no silent Windows attempt on top of it.
      expect(node.calls).not.toContain('POST /api/v1/auth/negotiate');
      cleanup();
    }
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
