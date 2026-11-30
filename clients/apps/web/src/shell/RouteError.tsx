import { Link, useRouter } from '@tanstack/react-router';
import type { ErrorComponentProps } from '@tanstack/react-router';
import { isYankiAuthError } from '@yanki/core';
import { Banner, Button, useT } from '../ui/index.ts';
import { isChunkLoadError } from './chunks.ts';
import { shellMessages } from './messages.ts';

/**
 * A route that failed to load: a lazy chunk that is gone (offer a reload), the server not
 * answering the session check (offer a retry), anything else (retry).
 */
export function RouteError({ error }: ErrorComponentProps) {
  const t = useT(shellMessages);
  const router = useRouter();
  const chunk = isChunkLoadError(error);
  const unreachable =
    isYankiAuthError(error) && (error.reason === 'transport' || error.reason === 'unavailable');
  return (
    <div className="flex min-h-dvh w-full items-center justify-center bg-canvas p-4 text-fg">
      <Banner
        tone="danger"
        className="w-full max-w-(--yk-layout-dialog-sm)"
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
      >
        {chunk ? t('chunkFailed') : unreachable ? t('serverUnreachable') : t('routeError')}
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
