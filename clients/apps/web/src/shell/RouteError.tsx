import { Link, useRouter } from '@tanstack/react-router';
import type { ErrorComponentProps } from '@tanstack/react-router';
import type { ReactNode } from 'react';
import { isYankiAuthError } from '@yanki/core';
import { SignInStepError, useSession } from '../platform/session.ts';
import { Banner, Button, useLocale, useT } from '../ui/index.ts';
import { isChunkLoadError } from './chunks.ts';
import { shellMessages } from './messages.ts';
import type { ShellTranslate } from './messages.ts';
import { useSignOut } from './useSignOut.ts';

/**
 * A route that failed to load: a lazy chunk that is gone (offer a reload), the server not
 * answering the session check (offer a retry), anything else (retry).
 */
export function RouteError({ error }: ErrorComponentProps) {
  const t = useT(shellMessages);
  const router = useRouter();
  const chunk = isChunkLoadError(error);
  return (
    <ErrorScreen
      text={chunk ? t('chunkFailed') : generalText(error, t)}
      action={
        <Button
          size="sm"
          className="enabled:border-line-strong"
          onClick={() => {
            if (chunk) window.location.reload();
            else void router.invalidate();
          }}
        >
          {chunk ? t('reload') : t('retry')}
        </Button>
      }
    />
  );
}

/**
 * The signed-in app could not open: the session check or a sign-in step of the lifecycle registry
 * failed (`platform/lifecycle.ts`). A step that says why ({@link SignInStepError}) has its text
 * shown; the user can retry (the steps resume at the failed one) or, with a session, sign out and
 * use another account.
 */
export function AppRouteError({ error }: ErrorComponentProps) {
  const t = useT(shellMessages);
  const locale = useLocale();
  const router = useRouter();
  const session = useSession();
  const { busy, signOut } = useSignOut();
  const chunk = isChunkLoadError(error);
  return (
    <ErrorScreen
      text={
        chunk
          ? t('chunkFailed')
          : error instanceof SignInStepError
            ? error.text(locale)
            : generalText(error, t)
      }
      action={
        <div className="flex flex-wrap gap-2">
          <Button
            size="sm"
            className="enabled:border-line-strong"
            onClick={() => {
              if (chunk) window.location.reload();
              else void router.invalidate();
            }}
          >
            {chunk ? t('reload') : t('retry')}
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

function generalText(error: unknown, t: ShellTranslate): string {
  const unreachable =
    isYankiAuthError(error) && (error.reason === 'transport' || error.reason === 'unavailable');
  return unreachable ? t('serverUnreachable') : t('routeError');
}

function ErrorScreen({ text, action }: { readonly text: string; readonly action: ReactNode }) {
  return (
    <div className="flex min-h-dvh w-full items-center justify-center bg-canvas p-4 text-fg">
      <Banner tone="danger" className="w-full max-w-(--yk-layout-dialog-sm)" action={action}>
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
