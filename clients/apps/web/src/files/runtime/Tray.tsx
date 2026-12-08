import { MAX_FILE_BYTES_CEILING } from '@yanki/core/uploads';
import type { FileSetView, FileView, TransferFailure } from '@yanki/core/uploads';
import { AlertCircle, File as FileIcon, Loader2, X } from 'lucide-react';
import { useEffect, useRef, useSyncExternalStore } from 'react';
import { announce, Button, cx, IconButton, useFormatters, useT } from '../../ui/index.ts';
import type { FileTarget } from '../hand.ts';
import { formatSize, shownName } from '../size.ts';
import { runtimeMessages } from './messages.ts';
import { drainHandoffs, failedIn, filesRuntime, setKey, targetKey } from './runtime.ts';
export { connectFiles } from './runtime.ts';
import type { FilesRuntime, FilesSnapshot, Refusal } from './runtime.ts';

/** A failure a retry may help with; the others offer "remove" only. */
const RETRYABLE: ReadonlySet<TransferFailure> = new Set([
  'network',
  'unreadable',
  'expired',
  'not-found',
  'rejected',
  'too-many-unsent',
]);

/** The words of a failure; `too-large` names the known limit (`failedTooLarge`). */
const FAILURE_KEYS = {
  expired: 'failedExpired',
  blocked: 'failedBlocked',
  'too-many-unsent': 'failedTooManyUnsent',
  forbidden: 'failedForbidden',
  'not-found': 'failedNotFound',
  network: 'failedNetwork',
  unreadable: 'failedUnreadable',
  rejected: 'failedRejected',
  aborted: 'failedNetwork',
} as const satisfies Record<Exclude<TransferFailure, 'too-large'>, string>;

const EMPTY: FilesSnapshot = {
  sets: [],
  preparing: [],
  refusals: new Map(),
  blocked: new Map(),
  interrupted: [],
};

export interface FilesTrayProps {
  readonly target: FileTarget;
  /** Whether the field holds files that go when the person sends (a draft set, or being prepared). */
  readonly onFiles: (has: boolean) => void;
}

/**
 * The files of a writing field: each selection's files with their progress, the choices a failure
 * leaves, a refusal's reason, and what a reload left unfinished. Drawn above the field. A draft set
 * waits for the person to send; an outgoing one (sent while it still uploads) shows its caption and
 * goes when its uploads finish.
 */
export function FilesTray({ target, onFiles }: FilesTrayProps) {
  const t = useT(runtimeMessages);
  const runtime = filesRuntime();
  const key = targetKey(target);
  const snapshot = useSyncExternalStore(
    runtime?.subscribe ?? noSubscribe,
    runtime?.getSnapshot ?? emptySnapshot,
  );
  useEffect(() => {
    runtime?.setPastedWord((stamp) => t('pastedName', { stamp }));
  });
  useEffect(() => {
    drainHandoffs();
  }, [runtime]);
  useEffect(() => {
    if (runtime === null) return undefined;
    runtime.setNotice(key, (notice) => {
      if (notice === 'blocked') announce(t('sendBlocked'), 'assertive');
      else announce(t(notice === 'queued' ? 'announceQueued' : 'announceOutgoing'));
    });
    return () => {
      runtime.setNotice(key, null);
    };
  }, [runtime, key, t]);

  const sets = snapshot.sets.filter((set) => setKey(set) === key);
  const preparing = snapshot.preparing.filter((job) => job.key === key);
  const refusal = snapshot.refusals.get(key);
  const blocked = snapshot.blocked.has(key);
  const interrupted =
    target.parentId === undefined
      ? snapshot.interrupted.filter((set) => set.conversationId === target.conversationId)
      : [];
  const has =
    sets.some((set) => set.held === true) || preparing.some((job) => job.sending === undefined);
  useEffect(() => {
    onFiles(has);
  }, [has, onFiles]);
  useEffect(
    () => () => {
      onFiles(false);
    },
    [onFiles],
  );

  const busy = sets.length > 0 || preparing.length > 0;
  if (runtime === null || (!busy && refusal === undefined && interrupted.length === 0)) return null;
  return (
    <section aria-label={t('trayLabel')} className="mb-2 flex flex-col gap-1">
      {interrupted.length === 0 ? null : (
        <Note
          tone="warning"
          text={t('interrupted', {
            names: interrupted.flatMap((set) => set.names.map(shownName)).join(', '),
          })}
          onDismiss={() => {
            runtime.dismissInterrupted(target.conversationId);
          }}
        />
      )}
      {refusal === undefined ? null : (
        <RefusalNote
          refusal={refusal}
          runtime={runtime}
          onDismiss={() => {
            runtime.dismiss(key);
          }}
        />
      )}
      {preparing.map((job) => (
        <div key={job.id} className="flex items-center gap-2 text-xs text-fg-muted">
          <Loader2 aria-hidden className="size-(--yk-size-icon-sm) animate-spin" />
          <span className="min-w-0 flex-1 truncate">
            {t('preparing', { count: job.names.length })}
            {job.sending === undefined ? null : ` · ${t('outgoing')}`}
          </span>
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              runtime.cancelPreparing(job.id);
            }}
          >
            {t('cancel')}
          </Button>
        </div>
      ))}
      {sets.map((set) => (
        <SetView key={set.id} set={set} runtime={runtime} blocked={blocked} />
      ))}
    </section>
  );
}

const noSubscribe = (): (() => void) => () => undefined;

/**
 * The file limit this page knows: the one the connection was told when it opened (an
 * administrator's change since reaches it only at the next connection), so the words call it the
 * known limit.
 */
function knownLimit(runtime: FilesRuntime): number {
  return runtime.client.store.getState().limits.maxFileBytes;
}
const emptySnapshot = (): FilesSnapshot => EMPTY;

function SetView({
  set,
  runtime,
  blocked,
}: {
  readonly set: FileSetView;
  readonly runtime: FilesRuntime;
  /** A send was refused for a failed file of the field's draft sets. */
  readonly blocked: boolean;
}) {
  const t = useT(runtimeMessages);
  const outgoing = set.held !== true;
  return (
    <ul className="flex flex-col gap-1">
      {outgoing && set.notQueued === undefined ? (
        <li className="flex items-baseline gap-2 text-xs text-fg-muted">
          {set.caption === '' ? null : (
            <span className="min-w-0 truncate text-fg">“{shownName(set.caption)}”</span>
          )}
          <span className="shrink-0">{t(failedIn(set) ? 'outgoingStopped' : 'outgoing')}</span>
        </li>
      ) : null}
      {set.files.map((file) => (
        <FileRow
          key={file.key}
          set={set}
          file={file}
          runtime={runtime}
          blocked={blocked && !outgoing}
        />
      ))}
      {set.notQueued === undefined ? null : (
        <li className="flex flex-wrap items-center gap-2 text-xs text-danger-fg" role="alert">
          <AlertCircle aria-hidden className="size-(--yk-size-icon-sm)" />
          <span className="min-w-0 flex-1">
            {t(set.notQueued === 'body-too-long' ? 'notQueuedCaption' : 'notQueued')}
          </span>
          <Button
            size="sm"
            variant="secondary"
            onClick={() => {
              runtime.sender.retrySet(set.id);
            }}
          >
            {t('retry')}
          </Button>
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              runtime.cancelSet(set.id);
            }}
          >
            {t('cancel')}
          </Button>
        </li>
      )}
    </ul>
  );
}

function FileRow({
  set,
  file,
  runtime,
  blocked,
}: {
  readonly set: FileSetView;
  readonly file: FileView;
  readonly runtime: FilesRuntime;
  readonly blocked: boolean;
}) {
  const t = useT(runtimeMessages);
  const format = useFormatters();
  const name = shownName(file.name);
  const percent = Math.floor((100 * file.recordedBytes) / Math.max(1, file.size));
  const failed = file.state === 'failed';
  // A failure is said once (the row shows it too).
  const said = useRef(false);
  useEffect(() => {
    if (failed && !said.current) announce(t('announceFailed', { name }), 'assertive');
    said.current = failed;
  }, [failed, name, t]);
  // The server said it cannot take files now (its file share is out of reach): the row says why it
  // waits, once to a screen reader too; not for a lost connection (the page's own status says that)
  // nor for a refusal (a failure).
  const waiting = file.state === 'uploading' && file.serverUnavailable === true;
  const told = useRef(false);
  useEffect(() => {
    if (waiting && !told.current) announce(t('serverUnavailable'));
    told.current = waiting;
  }, [waiting, t]);
  const failure = file.failure ?? 'rejected';
  const status = failed
    ? failure === 'too-large'
      ? t('failedTooLarge', { max: formatSize(knownLimit(runtime), format) })
      : t(FAILURE_KEYS[failure])
    : file.state === 'done'
      ? set.files.every((other) => other.state === 'done')
        ? t('uploaded')
        : t('waitingOthers')
      : waiting
        ? t('serverUnavailable')
        : t('uploading', { percent: format.number(percent, 'integer') });
  return (
    <li
      className={cx(
        'flex items-center gap-2 rounded-md border px-2 py-1',
        failed ? 'border-danger' : 'border-line',
      )}
    >
      <FileIcon aria-hidden className="size-(--yk-size-icon-md) shrink-0 text-fg-muted" />
      <div className="min-w-0 flex-1">
        <div className="flex items-baseline gap-2 text-sm">
          <span className="min-w-0 truncate">{name}</span>
          <span className="shrink-0 text-xs text-fg-muted">{formatSize(file.size, format)}</span>
        </div>
        {file.state === 'uploading' ? (
          <div
            role="progressbar"
            aria-label={t('progressLabel', { name })}
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
            className="mt-1 h-1 overflow-hidden rounded-full bg-line"
          >
            <div className="h-full bg-accent" style={{ width: `${String(percent)}%` }} />
          </div>
        ) : null}
        <p className={cx('text-xs', failed ? 'text-danger-fg' : 'text-fg-muted')}>{status}</p>
        {failed && blocked ? (
          <p className="text-xs font-semibold text-danger-fg">{t('sendBlocked')}</p>
        ) : null}
      </div>
      {failed && RETRYABLE.has(failure) ? (
        <Button
          size="sm"
          variant="secondary"
          aria-label={t('retryFile', { name })}
          onClick={() => {
            runtime.sender.retryFile(set.id, file.key);
          }}
        >
          {t('retry')}
        </Button>
      ) : null}
      <IconButton
        label={t('removeFile', { name })}
        icon={<X aria-hidden />}
        size="sm"
        onClick={() => {
          runtime.cancelFile(set.id, file.key);
        }}
      />
    </li>
  );
}

function Note({
  tone,
  text,
  onDismiss,
}: {
  readonly tone: 'warning' | 'danger';
  readonly text: string;
  readonly onDismiss: () => void;
}) {
  const t = useT(runtimeMessages);
  return (
    <div
      role={tone === 'danger' ? 'alert' : 'status'}
      className={cx(
        'flex items-center gap-2 rounded-md border-s-2 bg-sunken px-2 py-1 text-xs',
        tone === 'danger' ? 'border-s-danger text-danger-fg' : 'border-s-warning',
      )}
    >
      <span className="min-w-0 flex-1">{text}</span>
      <Button size="sm" variant="ghost" onClick={onDismiss}>
        {t('dismiss')}
      </Button>
    </div>
  );
}

function RefusalNote({
  refusal,
  runtime,
  onDismiss,
}: {
  readonly refusal: Refusal;
  readonly runtime: FilesRuntime;
  readonly onDismiss: () => void;
}) {
  const t = useT(runtimeMessages);
  const format = useFormatters();
  const name = shownName(refusal.name ?? '');
  const text =
    refusal.reason === 'feature-level'
      ? t('refusedFeatureLevel')
      : refusal.reason === 'too-many-files'
        ? t('refusedTooMany')
        : refusal.reason === 'empty-file'
          ? t('refusedEmpty', { name })
          : refusal.reason === 'file-too-large'
            ? t('refusedTooLarge', {
                name,
                // Over M4's ceiling; the known limit when it is lower (a 25 MB node says 25 MB).
                max: formatSize(Math.min(knownLimit(runtime), MAX_FILE_BYTES_CEILING), format),
              })
            : refusal.reason === 'caption-too-long'
              ? t('refusedCaption')
              : t('refusedOther');
  return <Note tone="danger" text={text} onDismiss={onDismiss} />;
}
