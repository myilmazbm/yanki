import { useNavigate, useSearch } from '@tanstack/react-router';
import { useEffect, useId, useState } from 'react';
import type { SubmitEvent } from 'react';
import { useMessages } from '../../platform/i18n.tsx';
import { useServices } from '../../platform/services.tsx';
import { passwordSignInError } from './errors.ts';
import { authMessages } from './i18n.ts';
import { listOidcSources, oidcStartHref, safeReturnPath } from './oidc.ts';
import type { OidcSource } from './oidc.ts';
import {
  mayTrySilentWindowsSignIn,
  refreshSession,
  signInWithWindows,
  skipSilentWindowsSignIn,
  useSession,
} from './session.ts';

/** A user principal name: what the LDAP endpoint accepts (`docs/identity-signin.md`). */
const UPN = /^[^@\s]+@[^@\s]+$/;

export interface SignInPageProps {
  /** Where to go after signing in (the guard puts the requested page here). */
  readonly redirect: string | undefined;
}

/**
 * The sign-in page: silent Windows sign-in first (Kerberos in the intranet zone), then the
 * organisation's OIDC buttons and the LDAP form (decision K3 of M1: the server is the relying
 * party; no OIDC library in the client).
 */
export function SignInPage({ redirect }: SignInPageProps) {
  const t = useMessages(authMessages);
  const services = useServices();
  const navigate = useNavigate();
  const session = useSession();
  const returnPath = safeReturnPath(redirect);

  const [trying, setTrying] = useState<'windows' | 'password' | null>(() =>
    mayTrySilentWindowsSignIn() ? 'windows' : null,
  );
  const [sources, setSources] = useState<readonly OidcSource[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [userName, setUserName] = useState('');
  const [password, setPassword] = useState('');

  const signedIn = session.status === 'signed-in';
  useEffect(() => {
    if (signedIn) void navigate({ href: returnPath, replace: true });
  }, [signedIn, navigate, returnPath]);

  useEffect(() => {
    let live = true;
    void listOidcSources(services).then((list) => {
      if (live) setSources(list);
    });
    return () => {
      live = false;
    };
  }, [services]);

  // The silent attempt runs once per tab; the button runs the same call on request and says so
  // when it fails.
  const [windowsAttempt, setWindowsAttempt] = useState<'silent' | 'explicit' | null>(() =>
    trying === 'windows' ? 'silent' : null,
  );
  useEffect(() => {
    if (windowsAttempt === null) return;
    let live = true;
    signInWithWindows(services).catch(() => {
      // Not in the intranet zone, not a domain machine, Negotiate off: show the other methods.
      skipSilentWindowsSignIn();
      if (!live) return;
      if (windowsAttempt === 'explicit') setError(t.windowsRefused);
      setWindowsAttempt(null);
      setTrying(null);
    });
    return () => {
      live = false;
    };
  }, [windowsAttempt, services, t]);

  function windowsSignIn() {
    setError(null);
    setTrying('windows');
    setWindowsAttempt('explicit');
  }

  async function passwordSignIn(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault();
    const name = userName.trim();
    if (!UPN.test(name)) {
      setError(t.userNameShape);
      return;
    }
    if (password === '') {
      setError(t.passwordRequired);
      return;
    }
    setError(null);
    setTrying('password');
    try {
      await services.auth.signInWithPassword(name, password);
      setPassword('');
      await refreshSession(services);
    } catch (failure) {
      setPassword('');
      setError(passwordSignInError(failure, t));
      setTrying(null);
    }
  }

  const userNameId = useId();
  const hintId = useId();
  const passwordId = useId();
  const busy = trying !== null;

  return (
    <main className="flex min-h-screen items-center justify-center bg-neutral-100 p-4 text-neutral-900 dark:bg-neutral-950 dark:text-neutral-100">
      <div className="w-full max-w-sm space-y-6 rounded-lg bg-white p-6 shadow-sm dark:bg-neutral-900">
        <h1 className="text-xl font-semibold">{t.title}</h1>

        {trying === 'windows' ? (
          <p role="status" className="text-sm text-neutral-600 dark:text-neutral-400">
            {t.tryingWindows}
          </p>
        ) : (
          <>
            {error !== null && (
              <p
                role="alert"
                className="rounded-md bg-red-50 p-3 text-sm text-red-800 dark:bg-red-950 dark:text-red-200"
              >
                {error}
              </p>
            )}

            <button
              type="button"
              disabled={busy}
              onClick={windowsSignIn}
              className="w-full rounded-md border border-neutral-300 px-4 py-2 text-sm font-medium hover:bg-neutral-50 disabled:opacity-50 dark:border-neutral-700 dark:hover:bg-neutral-800"
            >
              {t.windowsButton}
            </button>

            {sources.length > 0 && (
              <section aria-label={t.oidcHeading} className="space-y-2">
                {sources.map((source) => (
                  <a
                    key={source.id}
                    href={oidcStartHref(source, returnPath)}
                    className="block w-full rounded-md border border-neutral-300 px-4 py-2 text-center text-sm font-medium hover:bg-neutral-50 dark:border-neutral-700 dark:hover:bg-neutral-800"
                  >
                    {t.oidcButton(source.name)}
                  </a>
                ))}
              </section>
            )}

            <form
              noValidate
              aria-label={t.ldapHeading}
              onSubmit={(event) => void passwordSignIn(event)}
              className="space-y-3"
            >
              <div className="space-y-1">
                <label htmlFor={userNameId} className="block text-sm font-medium">
                  {t.userName}
                </label>
                <input
                  id={userNameId}
                  name="username"
                  type="email"
                  autoComplete="username"
                  aria-describedby={hintId}
                  value={userName}
                  onChange={(event) => {
                    setUserName(event.target.value);
                  }}
                  className="w-full rounded-md border border-neutral-300 bg-transparent px-3 py-2 text-sm dark:border-neutral-700"
                />
                <p id={hintId} className="text-xs text-neutral-500">
                  {t.userNameHint}
                </p>
              </div>
              <div className="space-y-1">
                <label htmlFor={passwordId} className="block text-sm font-medium">
                  {t.password}
                </label>
                <input
                  id={passwordId}
                  name="password"
                  type="password"
                  autoComplete="current-password"
                  value={password}
                  onChange={(event) => {
                    setPassword(event.target.value);
                  }}
                  className="w-full rounded-md border border-neutral-300 bg-transparent px-3 py-2 text-sm dark:border-neutral-700"
                />
              </div>
              <button
                type="submit"
                disabled={busy}
                className="w-full rounded-md bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-50"
              >
                {trying === 'password' ? t.submitting : t.submit}
              </button>
            </form>
          </>
        )}
      </div>
    </main>
  );
}

/** The `/signin` route's component: the page with the route's `redirect` search value. */
export function SignInRoute() {
  const search: { redirect?: string } = useSearch({ strict: false });
  return <SignInPage redirect={search.redirect} />;
}
