import { createRoute, redirect } from '@tanstack/react-router';
import { ensureSession } from '../../platform/session.ts';
import { rootRoute } from '../../router/roots.ts';
import { safeReturnPath } from './oidc.ts';
import { SignInRoute } from './SignInPage.tsx';

export interface SignInSearch {
  /** Where to go after signing in (the session guard puts the requested page here). */
  readonly redirect?: string;
  /** Set by the shell's sign-out: `done`, or `unconfirmed` when the server could not confirm it. */
  readonly signout?: 'done' | 'unconfirmed';
  /** Set by the shell's sign-out when a sign-out step failed (T13: local data may be left). */
  readonly cleanup?: 'incomplete';
  /**
   * Set by the server's OIDC callback when the sign-in failed (P17 (i)); only mapped to a text of
   * the app's own (`oidcReturnError`), never shown.
   */
  readonly error?: string;
}

/** `/signin?redirect=<local path>`: public, outside the shell. */
export const signInRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: 'signin',
  validateSearch: (search: Record<string, unknown>): SignInSearch => ({
    ...(typeof search.redirect === 'string' ? { redirect: search.redirect } : {}),
    ...(search.signout === 'unconfirmed' || search.signout === 'done'
      ? { signout: search.signout }
      : {}),
    ...(search.cleanup === 'incomplete' ? { cleanup: 'incomplete' as const } : {}),
    ...(typeof search.error === 'string' ? { error: search.error } : {}),
  }),
  // A signed-in user (bookmark, back button) goes straight on: no form, and no second silent
  // Windows sign-in that would make the server create another session. When the server cannot be
  // asked, the page renders and its own methods report the problem.
  beforeLoad: async ({ context, search }) => {
    let signedIn = false;
    try {
      signedIn = (await ensureSession(context.services)).status === 'signed-in';
    } catch {
      return;
    }
    if (signedIn) {
      // eslint-disable-next-line @typescript-eslint/only-throw-error -- the router's redirect protocol
      throw redirect({ href: safeReturnPath(search.redirect), replace: true });
    }
  },
  component: SignInRoute,
});
