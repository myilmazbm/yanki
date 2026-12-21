import { Link, useRouter } from '@tanstack/react-router';
import type { ErrorComponentProps } from '@tanstack/react-router';
import { useEffect } from 'react';
import type { ReactNode } from 'react';
import { isYankiAuthError } from '@yanki/core';
import { isLookupError, SignInStepError, useSession } from '../platform/session.ts';
import { announce, Banner, Button, useLocale, useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';
import { useChunkVerdict, useRetryOnReconnect } from './PartBoundary.tsx';
import type { ShellTranslate } from './messages.ts';
import { useSessionRetry } from './sessionRetry.ts';
import { useSignOut } from './useSignOut.ts';

/**
 * A route that failed to load: a lazy chunk of a version that is gone (offer a reload), a chunk
 * the network did not bring (retry, also by itself when the connection is back), the server not
 * answering the session check (offer a retry), anything else (retry).
 */
export function RouteError({ error }: ErrorComponentProps) {
  const t = useT(shellMessages);
  const router = useRouter();
  const verdict = useChunkVerdict(error);
  const reload = verdict === 'version';
  const retry = (): void => {
    void router.invalidate();
  };
  useRetryOnReconnect(() => {
    if (verdict !== undefined && !reload) retry();
  });
  return (
    <ErrorScreen
      text={chunkText(verdict, t) ?? generalText(error, t)}
      action={
        <Button
          size="sm"
          onClick={() => {
            if (reload) window.location.reload();
            else retry();
          }}
        >
          {reload ? t('reload') : t('retry')}
        </Button>
      }
    />
  );
}

/**
 * The signed-in app could not open: the session check or a sign-in step of the lifecycle registry
 * failed (`platform/lifecycle.ts`). A step that says why ({@link SignInStepError}) has its text
 * shown; the user can retry (the steps resume at the failed one) or, with a session, sign out and
 * use another account. A session check that did not get through is asked again by itself
 * (`sessionRetry.ts`); the screen stays as it is meanwhile, the button included.
 */
export function AppRouteError({ error }: ErrorComponentProps) {
  const t = useT(shellMessages);
  const locale = useLocale();
  const router = useRouter();
  const session = useSession();
  const { busy, signOut } = useSignOut();
  const { retrying, latest } = useSessionRetry(error);
  const verdict = useChunkVerdict(error);
  const reload = verdict === 'version';
  const retry = (): void => {
    void router.invalidate();
  };
  // A part the network did not bring (the engine's, a section's that reached this far) loads when
  // the connection is back.
  useRetryOnReconnect(() => {
    if (verdict !== undefined && !reload) retry();
  });
  return (
    <ErrorScreen
      polite={isLookupError(error)}
      text={
        chunkText(verdict, t) ??
        (error instanceof SignInStepError
          ? error.text(locale)
          : `${generalText(latest, t)}${retrying ? ` ${t('retryingItself')}` : ''}`)
      }
      action={
        <div className="flex flex-wrap gap-2">
          <Button
            size="sm"
            onClick={() => {
              if (reload) window.location.reload();
              else retry();
            }}
          >
            {reload ? t('reload') : t('retry')}
          </Button>
          {session.status === 'signed-in' ? (
            <Button
              size="sm"
              variant="ghost"
              aria-disabled={busy}
              className="aria-disabled:opacity-60"
              onClick={() => void signOut()}
            >
              {busy ? t('signingOut') : t('signOut')}
            </Button>
          ) : null}
        </div>
      }
    />
  );
}

/**
 * A lazy part that failed: "a new version may have been published" only when that was proven, a
 * neutral connection text otherwise (also while the shell is still asking the server).
 */
function chunkText(verdict: ReturnType<typeof useChunkVerdict>, t: ShellTranslate) {
  if (verdict === undefined) return undefined;
  return verdict === 'version' ? t('chunkFailed') : t('appPartFailed');
}

function generalText(error: unknown, t: ShellTranslate): string {
  const unreachable =
    isYankiAuthError(error) && (error.reason === 'transport' || error.reason === 'unavailable');
  return unreachable ? t('serverUnreachable') : t('routeError');
}

function ErrorScreen({
  text,
  action,
  polite = false,
}: {
  readonly text: string;
  readonly action: ReactNode;
  /** Said politely, once per text, instead of as an alert. */
  readonly polite?: boolean;
}) {
  useEffect(() => {
    if (polite) announce(text);
  }, [polite, text]);
  return (
    <div className="flex min-h-dvh w-full items-center justify-center bg-canvas p-4 text-fg">
      <Banner
        tone="danger"
        quiet={polite}
        className="w-full max-w-(--yk-layout-dialog-sm)"
        action={action}
      >
        {text}
      </Banner>
    </div>
  );
}

export function NotFound() {
  const t = useT(shellMessages);
  return (
    <div className="flex min-h-dvh w-full flex-col items-center justify-center gap-3 bg-canvas p-6 text-center text-fg">
      <h1 className="text-xl font-semibold">{t('notFound')}</h1>
      <Link to="/" className="text-md text-accent-fg underline underline-offset-2">
        {t('goHome')}
      </Link>
    </div>
  );
}
