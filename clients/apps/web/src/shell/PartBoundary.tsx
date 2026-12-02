import { useRouter } from '@tanstack/react-router';
import type { ErrorComponentProps } from '@tanstack/react-router';
import { Component, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useConnectionState } from '../platform/connection.ts';
import { Button, cx, useT } from '../ui/index.ts';
import { isChunkLoadError, isVersionChanged, judgeChunkFailure } from './chunks.ts';
import type { ChunkVerdict } from './chunks.ts';
import { retryFailedParts } from './lazyPart.ts';
import { shellMessages } from './messages.ts';

/**
 * The one line a feature whose code could not be loaded shows in its place: it says so, that it is
 * tried again when the connection is back, and offers to try now (and to close the note, where
 * `onDismiss` is given: a note that stands in for a dialog or a pane).
 */
export function PartNote({
  className,
  onRetry,
  onDismiss,
}: {
  readonly className?: string | undefined;
  readonly onRetry: () => void;
  readonly onDismiss?: (() => void) | undefined;
}) {
  const t = useT(shellMessages);
  return (
    <div
      role="status"
      className={cx('flex flex-wrap items-center gap-2 text-xs text-fg-muted', className)}
    >
      <span>{t('partFailed')}</span>
      <Button size="sm" variant="secondary" onClick={onRetry}>
        {t('retry')}
      </Button>
      {onDismiss === undefined ? null : (
        <Button size="sm" variant="ghost" onClick={onDismiss}>
          {t('dismiss')}
        </Button>
      )}
    </div>
  );
}

interface CatcherProps {
  readonly online: boolean;
  readonly onFailed?: (() => void) | undefined;
  readonly fallback: (retry: () => void) => ReactNode;
  readonly children: ReactNode;
}

interface CatcherState {
  readonly failure: { readonly error: unknown; readonly verdict: ChunkVerdict | 'pending' } | null;
}

/**
 * Catches a lazy part that could not be loaded, and only that: any other error (a bug of the
 * feature) goes on to the route's boundary, which reports it as before. A proven new version goes
 * on too (the route shows the reload offer). The failure is retried when the connection state
 * returns to open, and on the note's button.
 */
class PartCatcher extends Component<CatcherProps, CatcherState> {
  override state: CatcherState = { failure: null };

  static getDerivedStateFromError(error: unknown): CatcherState {
    return { failure: { error, verdict: 'pending' } };
  }

  override componentDidCatch(error: unknown): void {
    if (!isChunkLoadError(error)) return;
    this.props.onFailed?.();
    void judgeChunkFailure(error).then((verdict) => {
      this.setState((state) =>
        state.failure?.error === error ? { failure: { error, verdict } } : state,
      );
    });
  }

  override componentDidUpdate(previous: CatcherProps): void {
    if (this.state.failure !== null && this.props.online && !previous.online) this.retry();
  }

  retry = (): void => {
    retryFailedParts();
    this.setState({ failure: null });
  };

  override render(): ReactNode {
    const { failure } = this.state;
    if (failure === null) return this.props.children;
    if (!isChunkLoadError(failure.error) || failure.verdict === 'version' || isVersionChanged())
      throw failure.error;
    return this.props.fallback(this.retry);
  }
}

/**
 * The boundary of one lazy part (an action's code, a dialog, a picker, the thread panel): when the
 * part cannot be loaded, its place shows {@link PartNote} (with `keep` above it: what the place
 * showed before the part, such as the message under its editor), or nothing when `quiet`; the
 * rest of the screen stays. `onFailed` runs once a load fails: a dialog's site closes the dialog
 * there, so the retry (on the note or when the connection is back) only loads the code and never
 * opens a dialog the user asked for minutes ago; the next open shows it. `onDismiss` gives the
 * note a close control (a note that floats, or that stands in for a pane).
 */
export function PartBoundary({
  className,
  keep,
  quiet = false,
  onFailed,
  onDismiss,
  children,
}: {
  readonly className?: string | undefined;
  readonly keep?: ReactNode;
  readonly quiet?: boolean;
  readonly onFailed?: (() => void) | undefined;
  readonly onDismiss?: (() => void) | undefined;
  readonly children: ReactNode;
}) {
  const online = useConnectionState() === 'online';
  return (
    <PartCatcher
      online={online}
      onFailed={onFailed}
      fallback={(retry) =>
        quiet ? null : (
          <>
            {keep}
            <PartNote className={className} onRetry={retry} onDismiss={onDismiss} />
          </>
        )
      }
    >
      {children}
    </PartCatcher>
  );
}

/**
 * The verdict on `error` once it is known: `'pending'` while the shell asks the server, `undefined`
 * for an error that is not a failed load.
 */
export function useChunkVerdict(error: unknown): ChunkVerdict | 'pending' | undefined {
  const chunk = isChunkLoadError(error);
  const [verdict, setVerdict] = useState<{ error: unknown; verdict: ChunkVerdict }>();
  useEffect(() => {
    if (!chunk) return;
    let live = true;
    void judgeChunkFailure(error).then((result) => {
      if (live) setVerdict({ error, verdict: result });
    });
    return () => {
      live = false;
    };
  }, [chunk, error]);
  if (!chunk) return undefined;
  if (isVersionChanged()) return 'version';
  return verdict !== undefined && verdict.error === error ? verdict.verdict : 'pending';
}

/**
 * Runs `retry` when the connection state returns to open (not on the first render): a failed load
 * is tried again by itself.
 */
export function useRetryOnReconnect(retry: () => void): void {
  const online = useConnectionState() === 'online';
  const was = useRef(online);
  const latest = useRef(retry);
  useEffect(() => {
    latest.current = retry;
  });
  useEffect(() => {
    const returned = online && !was.current;
    was.current = online;
    if (returned) latest.current();
  }, [online]);
}

/**
 * The error component of a section's route (search, teams, activity, settings, new chat, admin):
 * a section whose code could not be loaded shows {@link PartNote} in its area; the rail and the
 * shell stay, and the load is tried again when the connection is back. Any other error, and a
 * proven new version, go on to the app's boundary as before.
 */
export function SectionError({ error }: ErrorComponentProps) {
  const router = useRouter();
  const verdict = useChunkVerdict(error);
  const retry = (): void => {
    void router.invalidate();
  };
  useRetryOnReconnect(retry);
  if (verdict === undefined || verdict === 'version') throw error;
  return (
    <div className="flex min-w-0 flex-1 items-start justify-center p-6">
      <PartNote className="text-sm" onRetry={retry} />
    </div>
  );
}
