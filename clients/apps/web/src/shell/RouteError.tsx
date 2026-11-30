import { Link, useRouter } from '@tanstack/react-router';
import type { ErrorComponentProps } from '@tanstack/react-router';
import { isYankiAuthError } from '@yanki/core';
import { useMessages } from '../platform/i18n.tsx';
import { isChunkLoadError } from './chunks.ts';
import { shellMessages } from './i18n.ts';

/**
 * A route that failed to load: a lazy chunk that is gone (offer a reload), the server not
 * answering the session check (offer a retry), anything else (retry).
 */
export function RouteError({ error }: ErrorComponentProps) {
  const t = useMessages(shellMessages);
  const router = useRouter();
  const chunk = isChunkLoadError(error);
  const unreachable =
    isYankiAuthError(error) && (error.reason === 'transport' || error.reason === 'unavailable');
  return (
    <div role="alert" className="m-auto max-w-md space-y-3 p-6 text-center">
      <p>{chunk ? t.chunkFailed : unreachable ? t.serverUnreachable : t.routeError}</p>
      <button
        type="button"
        onClick={() => {
          if (chunk) window.location.reload();
          else void router.invalidate();
        }}
        className="rounded border border-neutral-300 px-3 py-1 text-sm dark:border-neutral-700"
      >
        {chunk ? t.reload : t.retry}
      </button>
    </div>
  );
}

export function NotFound() {
  const t = useMessages(shellMessages);
  return (
    <div className="m-auto max-w-md space-y-3 p-6 text-center">
      <p>{t.notFound}</p>
      <Link to="/" className="text-sm text-indigo-700 underline dark:text-indigo-300">
        {t.goHome}
      </Link>
    </div>
  );
}
