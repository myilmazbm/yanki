import type { MessageMentions } from '@yanki/core';
import type { FileSetView, FileView, TransferFailure } from '@yanki/core/uploads';
import { AlertCircle, File as FileIcon, Loader2, X } from 'lucide-react';
import { useEffect, useRef, useSyncExternalStore } from 'react';
import { useMessageLimits } from '../../data/index.ts';
import { announce, Button, cx, IconButton, useFormatters, useT } from '../../ui/index.ts';
import type { FileTarget } from '../hand.ts';
import { formatSize, shownName } from '../size.ts';
import { runtimeMessages } from './messages.ts';
import { drainHandoffs, filesRuntime, setKey, targetKey } from './runtime.ts';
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

const FAILURE_KEYS = {
  expired: 'failedExpired',
  blocked: 'failedBlocked',
  'too-large': 'failedTooLarge',
  'too-many-unsent': 'failedTooManyUnsent',
  forbidden: 'failedForbidden',
  'not-found': 'failedNotFound',
  network: 'failedNetwork',
  unreadable: 'failedUnreadable',
  rejected: 'failedRejected',
  aborted: 'failedNetwork',
} as const satisfies Record<TransferFailure, string>;

const EMPTY: FilesSnapshot = { sets: [], preparing: [], refusals: new Map(), interrupted: [] };

export interface FilesTrayProps {
  readonly target: FileTarget;
  /** The field's text as it would be sent: the caption of the field's oldest set (T12). */
  readonly caption: string;
  readonly mentions: MessageMentions;
  /** The field's draft (to empty it once the caption went). */
  readonly draft: string;
  /** Empties the field when its draft is still `draft`. */
  readonly onCaptionSent: (draft: string) => void;
  /** Whether the field's text is waiting to go as a caption (the field does not send it alone). */
  readonly onBusy: (busy: boolean) => void;
}

/**
 * The files of a writing field: each selection's files with their progress, the choices a failure
 * leaves, a refusal's reason, and what a reload left unfinished. Drawn above the field.
 */
export function FilesTray({
  target,
  caption,
  mentions,
  draft,
  onCaptionSent,
  onBusy,
}: FilesTrayProps) {
  const t = useT(runtimeMessages);
  const runtime = filesRuntime();
  const key = targetKey(target);
  const snapshot = useSyncExternalStore(
    runtime?.subscribe ?? noSubscribe,
    runtime?.getSnapshot ?? emptySnapshot,
  );
  // The field's text first (it is the caption of a set made now), then what waits is taken.
  useEffect(() => {
    if (runtime === null) return;
    runtime.setPastedWord((stamp) => t('pastedName', { stamp }));
    runtime.follow(target, { caption, mentions, draft });
  });
  useEffect(() => {
    drainHandoffs();
  }, [runtime]);
  const clear = useRef(onCaptionSent);
  useEffect(() => {
    clear.current = onCaptionSent;
  });
  useEffect(() => {
    if (runtime === null) return undefined;
    runtime.setClearer(key, (sent) => {
      clear.current(sent);
      announce(t('announceQueued'));
    });
    return () => {
      runtime.setClearer(key, null);
    };
  }, [runtime, key, t]);

  const sets = snapshot.sets.filter((set) => setKey(set) === key);
  const preparing = snapshot.preparing.filter((job) => job.key === key);
  const refusal = snapshot.refusals.get(key);
  const interrupted =
    target.parentId === undefined
      ? snapshot.interrupted.filter((set) => set.conversationId === target.conversationId)
      : [];
  const busy = sets.length > 0 || preparing.length > 0;
  useEffect(() => {
    onBusy(busy);
  }, [busy, onBusy]);
  useEffect(
    () => () => {
      onBusy(false);
    },
    [onBusy],
  );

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
        <SetView key={set.id} set={set} runtime={runtime} />
      ))}
      {busy && caption !== '' ? <p className="text-xs text-fg-muted">{t('captionNote')}</p> : null}
    </section>
  );
}

const noSubscribe = (): (() => void) => () => undefined;
const emptySnapshot = (): FilesSnapshot => EMPTY;

function SetView({ set, runtime }: { readonly set: FileSetView; readonly runtime: FilesRuntime }) {
  const t = useT(runtimeMessages);
  return (
    <ul className="flex flex-col gap-1">
      {set.files.map((file) => (
        <FileRow key={file.key} set={set} file={file} runtime={runtime} />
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
}: {
  readonly set: FileSetView;
  readonly file: FileView;
  readonly runtime: FilesRuntime;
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
  const status = failed
    ? t(FAILURE_KEYS[file.failure ?? 'rejected'])
    : file.state === 'done'
      ? set.files.every((other) => other.state === 'done')
        ? t('uploaded')
        : t('waitingOthers')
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
      </div>
      {failed && RETRYABLE.has(file.failure ?? 'rejected') ? (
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
  onDismiss,
}: {
  readonly refusal: Refusal;
  readonly onDismiss: () => void;
}) {
  const t = useT(runtimeMessages);
  const format = useFormatters();
  const { maxFileBytes } = useMessageLimits();
  const name = shownName(refusal.name ?? '');
  const text =
    refusal.reason === 'feature-level'
      ? t('refusedFeatureLevel')
      : refusal.reason === 'too-many-files'
        ? t('refusedTooMany')
        : refusal.reason === 'empty-file'
          ? t('refusedEmpty', { name })
          : refusal.reason === 'file-too-large'
            ? t('refusedTooLarge', { name, max: formatSize(maxFileBytes, format) })
            : refusal.reason === 'caption-too-long'
              ? t('refusedCaption')
              : t('refusedOther');
  return <Note tone="danger" text={text} onDismiss={onDismiss} />;
}
