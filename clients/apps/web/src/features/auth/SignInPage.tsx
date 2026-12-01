import { useNavigate, useSearch } from '@tanstack/react-router';
import { brand } from '@yanki/tokens';
import { Building2, LoaderCircle } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { SubmitEvent } from 'react';
import { refreshSession, useSession } from '../../platform/session.ts';
import { useServices } from '../../platform/services.tsx';
import { requestShellFocus } from '../../shell/focus.ts';
import { Banner, Button, Logo, TextField, useT } from '../../ui/index.ts';
import { passwordSignInError } from './errors.ts';
import { authMessages } from './messages.ts';
import { listOidcSources, oidcReturnError, oidcStartHref, safeReturnPath } from './oidc.ts';
import type { OidcReturnError, OidcSource } from './oidc.ts';
import type { SignInSearch } from './routes.ts';
import {
  mayTrySilentWindowsSignIn,
  retryServerSignOut,
  signInWithWindows,
  skipSilentWindowsSignIn,
} from './session.ts';

/** A user principal name: what the LDAP endpoint accepts (`docs/identity-signin.md`). */
const UPN = /^[^@\s]+@[^@\s]+$/;

export interface SignInPageProps {
  /** Where to go after signing in (the guard puts the requested page here). */
  readonly redirect: string | undefined;
  /**
   * How the shell's sign-out ended: `done` (say so), `unconfirmed` (the server could not be
   * reached: say so and offer to ask again).
   */
  readonly signOut?: 'done' | 'unconfirmed' | undefined;
  /** A sign-out step failed: something may be left in this browser (T13). */
  readonly cleanupIncomplete?: boolean;
  /** The code the server's OIDC callback came back with (`/signin?error=<code>`). */
  readonly oidcError?: string | undefined;
}

const oidcErrorText = {
  expired: 'oidcExpired',
  provider: 'oidcProvider',
  unavailable: 'oidcUnavailable',
  failed: 'oidcFailed',
} as const satisfies Record<Exclude<OidcReturnError, 'account'>, string>;

/** A server-side failure of the last attempt; `attempt` remounts the alert so it is read again. */
interface AttemptError {
  readonly text: string;
  readonly attempt: number;
}

/**
 * The sign-in page: silent Windows sign-in first (Kerberos in the intranet zone), then the
 * organisation's OIDC buttons and the LDAP form (decision K3 of M1: the server is the relying
 * party; no OIDC library in the client).
 */
export function SignInPage({
  redirect,
  signOut,
  cleanupIncomplete = false,
  oidcError,
}: SignInPageProps) {
  const t = useT(authMessages);
  const services = useServices();
  const navigate = useNavigate();
  const session = useSession();
  const returnPath = safeReturnPath(redirect);
  const ended = session.status === 'signed-out' ? session.ended : undefined;
  // Data of the previous session is still on this device (a deletion is owed); not after a
  // sign-out, whose own notice says it.
  const dataLeft =
    session.status === 'signed-out' && session.cleanupIncomplete === true && !cleanupIncomplete;

  // Kept from the first render: the URL loses `error` below, the message stays until the next try.
  const [oidcFailure] = useState(() =>
    oidcError === undefined ? null : oidcReturnError(oidcError),
  );
  // The user just chose a method, signed out or was sent here by the server: no silent attempt
  // then, and reading starts at the heading.
  const arrivedWithNotice =
    oidcFailure !== null || signOut !== undefined || cleanupIncomplete || ended !== undefined;
  const [trying, setTrying] = useState<'windows' | 'password' | null>(() =>
    !arrivedWithNotice && mayTrySilentWindowsSignIn() ? 'windows' : null,
  );
  const [sources, setSources] = useState<readonly OidcSource[]>([]);
  const [error, setError] = useState<AttemptError | null>(null);
  const [fieldError, setFieldError] = useState<'userName' | 'password' | null>(null);
  const [userName, setUserName] = useState('');
  const [password, setPassword] = useState('');
  const [signOutNotice, setSignOutNotice] = useState<'unconfirmed' | 'retrying' | 'done' | null>(
    () => signOut ?? null,
  );
  const headingRef = useRef<HTMLHeadingElement>(null);
  const userNameRef = useRef<HTMLInputElement>(null);
  const passwordRef = useRef<HTMLInputElement>(null);

  const signedIn = session.status === 'signed-in';
  useEffect(() => {
    if (!signedIn) return;
    // The focused button or field disappears with this page: the shell takes the focus over.
    requestShellFocus();
    void navigate({ href: returnPath, replace: true });
  }, [signedIn, navigate, returnPath]);

  // Arriving after an action elsewhere (sign-out, a failed OIDC return, an ended session): start
  // reading at the page's heading, with the notice right below it.
  useEffect(() => {
    if (arrivedWithNotice) headingRef.current?.focus();
  }, [arrivedWithNotice]);

  // A reload or a shared link must not show an old OIDC failure again.
  useEffect(() => {
    if (oidcError === undefined) return;
    void navigate({
      to: '/signin',
      search: ({ error: _error, ...rest }) => rest,
      replace: true,
    });
  }, [oidcError, navigate]);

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
  const [attempts, setAttempts] = useState(0);
  useEffect(() => {
    if (windowsAttempt === null) return;
    let live = true;
    // Not in the intranet zone, not a domain machine, Negotiate off, or the handshake answered but
    // no session came of it (the browser kept no cookie): show the other methods.
    const refused = () => {
      skipSilentWindowsSignIn();
      if (!live) return;
      if (windowsAttempt === 'explicit') {
        setError({ text: t('windowsRefused'), attempt: attempts });
      }
      setWindowsAttempt(null);
      setTrying(null);
    };
    signInWithWindows(services).then((result) => {
      if (result.status !== 'signed-in') refused();
    }, refused);
    return () => {
      live = false;
    };
  }, [windowsAttempt, services, t, attempts]);

  function windowsSignIn() {
    if (trying !== null) return;
    setError(null);
    setAttempts((count) => count + 1);
    setTrying('windows');
    setWindowsAttempt('explicit');
  }

  async function passwordSignIn(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault();
    if (trying !== null) return;
    const name = userName.trim();
    if (!UPN.test(name)) {
      setFieldError('userName');
      userNameRef.current?.focus();
      return;
    }
    if (password === '') {
      setFieldError('password');
      passwordRef.current?.focus();
      return;
    }
    setFieldError(null);
    setError(null);
    const attempt = attempts + 1;
    setAttempts(attempt);
    setTrying('password');
    try {
      await services.auth.signInWithPassword(name, password);
      setPassword('');
      // The endpoint answered but no session came of it (the browser kept no cookie).
      if ((await refreshSession(services)).status !== 'signed-in') {
        setError({ text: t('unexpected'), attempt });
        setTrying(null);
      }
    } catch (failure) {
      setPassword('');
      setError({ text: passwordSignInError(failure, t), attempt });
      setTrying(null);
    }
  }

  async function retrySignOut() {
    setSignOutNotice('retrying');
    try {
      await retryServerSignOut(services);
      setSignOutNotice('done');
    } catch {
      setSignOutNotice('unconfirmed');
    }
  }

  const busy = trying !== null;
  const status =
    trying === 'windows'
      ? t('tryingWindows')
      : trying === 'password'
        ? t('submitting')
        : signOutNotice === 'done'
          ? t('signOutDone')
          : '';

  return (
    <main className="flex min-h-dvh items-center justify-center bg-canvas p-4 text-fg">
      <div className="flex w-full max-w-(--yk-layout-dialog-sm) flex-col gap-5 rounded-xl border border-line bg-surface p-6 shadow-popover">
        <div className="flex flex-col items-center gap-2 text-center">
          <Logo decorative className="size-(--yk-size-control-lg)" />
          <p className="text-2xl font-semibold">{brand.name}</p>
          <h1 ref={headingRef} tabIndex={-1} className="text-lg font-semibold text-fg-muted">
            {t('title')}
          </h1>
        </div>

        {/* Kept mounted so that the live region announces the attempt; the methods stay below it
            (disabled) so focus and the user's place survive an attempt. */}
        <p
          role="status"
          className="flex min-h-(--yk-text-md-line-height) items-center justify-center gap-2 text-sm text-fg-muted"
        >
          {busy ? (
            <LoaderCircle aria-hidden className="size-(--yk-size-icon-sm) animate-spin" />
          ) : null}
          {status}
        </p>

        {ended === undefined ? null : (
          <Banner tone="info">
            {t(ended === 'revoked' ? 'sessionRevoked' : 'sessionExpired')}
          </Banner>
        )}

        {oidcFailure === null || error !== null ? null : (
          <Banner tone="danger">
            {oidcFailure === 'account'
              ? t('oidcAccount', { product: brand.name })
              : t(oidcErrorText[oidcFailure])}
          </Banner>
        )}

        {signOutNotice === 'unconfirmed' || signOutNotice === 'retrying' ? (
          <Banner
            tone="warning"
            action={
              <Button
                size="sm"
                aria-disabled={signOutNotice === 'retrying'}
                className="aria-disabled:opacity-60"
                onClick={() => {
                  if (signOutNotice === 'unconfirmed') void retrySignOut();
                }}
              >
                {t('retrySignOut')}
              </Button>
            }
          >
            {t('signOutUnconfirmed')}
          </Banner>
        ) : null}

        {cleanupIncomplete ? <Banner tone="warning">{t('signOutIncomplete')}</Banner> : null}

        {dataLeft ? (
          <Banner tone="warning">{t('previousDataLeft', { product: brand.name })}</Banner>
        ) : null}

        {error === null ? null : (
          <Banner key={error.attempt} tone="danger">
            {error.text}
          </Banner>
        )}

        <Button
          aria-disabled={busy}
          onClick={windowsSignIn}
          className="w-full aria-disabled:opacity-60"
        >
          {t('windowsButton')}
        </Button>

        {sources.length > 0 && (
          <ul aria-label={t('oidcHeading')} className="flex flex-col gap-2">
            {sources.map((source) => (
              <li key={source.id}>
                <a
                  href={oidcStartHref(source, returnPath)}
                  className="inline-flex h-(--yk-size-control-md) w-full items-center justify-center gap-2 rounded-md border border-line-strong bg-surface px-3 text-md font-semibold text-fg hover:bg-hover"
                >
                  <Building2 aria-hidden className="size-(--yk-size-icon-sm) shrink-0" />
                  {t('oidcButton', { name: source.name })}
                </a>
              </li>
            ))}
          </ul>
        )}

        <div aria-hidden className="flex items-center gap-3 text-sm text-fg-muted">
          <span className="h-px flex-1 bg-line" />
          {t('or')}
          <span className="h-px flex-1 bg-line" />
        </div>

        <form
          noValidate
          aria-label={t('ldapHeading')}
          onSubmit={(event) => void passwordSignIn(event)}
          className="flex flex-col gap-3"
        >
          <TextField
            ref={userNameRef}
            label={t('userName')}
            hint={t('userNameHint')}
            {...(fieldError === 'userName' ? { error: t('userNameShape') } : {})}
            name="username"
            type="email"
            autoComplete="username"
            value={userName}
            onChange={(event) => {
              setUserName(event.target.value);
              if (fieldError === 'userName') setFieldError(null);
            }}
          />
          <TextField
            ref={passwordRef}
            label={t('password')}
            {...(fieldError === 'password' ? { error: t('passwordRequired') } : {})}
            name="password"
            type="password"
            autoComplete="current-password"
            value={password}
            onChange={(event) => {
              setPassword(event.target.value);
              if (fieldError === 'password') setFieldError(null);
            }}
          />
          <Button
            type="submit"
            variant="primary"
            aria-disabled={busy}
            className="mt-1 w-full aria-disabled:opacity-60"
          >
            {trying === 'password' ? t('submitting') : t('submit')}
          </Button>
        </form>
      </div>
    </main>
  );
}

/** The `/signin` route's component: the page with the route's search values. */
export function SignInRoute() {
  const search: SignInSearch = useSearch({ strict: false });
  return (
    <SignInPage
      redirect={search.redirect}
      signOut={search.signout}
      cleanupIncomplete={search.cleanup === 'incomplete'}
      oidcError={search.error}
    />
  );
}
