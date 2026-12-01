import type { Paged } from '../data/paged.ts';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import {
  announce,
  Banner,
  Button,
  Dialog,
  DialogClose,
  Spinner,
  useFormatters,
  useT,
} from '../ui/index.ts';
import { adminProblem } from './api.ts';
import { adminMessages } from './messages.ts';

/** A read that is not paged (nodes, search status, sessions): loading, its data or its failure. */
export function useAsync<T>(load: () => Promise<T>, key: string) {
  const [state, setState] = useState<{
    key: string;
    data?: T;
    error?: unknown;
    done: boolean;
  }>({ key, done: false });
  const loadRef = useRef(load);
  useEffect(() => {
    loadRef.current = load;
  });
  const generation = useRef(0);
  const run = useCallback((forKey: string) => {
    const mine = ++generation.current;
    loadRef.current().then(
      (data) => {
        if (mine === generation.current) setState({ key: forKey, data, done: true });
      },
      (error: unknown) => {
        if (mine === generation.current) setState({ key: forKey, error, done: true });
      },
    );
  }, []);
  useEffect(() => {
    run(key);
  }, [key, run]);
  const current = state.key === key ? state : { key, done: false };
  return {
    data: current.data,
    error: current.error,
    loading: !current.done,
    reload: () => {
      run(key);
    },
  };
}

/** The panel's formatting: every number with its unit, every time in the browser's time zone. */
export function useAdminFormat() {
  const t = useT(adminMessages);
  const format = useFormatters();
  const number = (value: number | string | null | undefined): string => {
    if (value === null || value === undefined || value === '') return t('none');
    const n = typeof value === 'number' ? value : Number(value);
    return Number.isFinite(n) ? format.number(n) : String(value);
  };
  return {
    number,
    time: (value: string | null | undefined): string =>
      value === null || value === undefined ? t('none') : format.dateTime(new Date(value)),
    ms: (value: number | string | null | undefined): string =>
      value === null || value === undefined ? t('none') : t('valueMs', { value: number(value) }),
    bytes: (value: number | string | null | undefined): string => {
      if (value === null || value === undefined) return t('none');
      let n = Number(value);
      let unit = 0;
      while (n >= 1024 && unit < 4) {
        n /= 1024;
        unit += 1;
      }
      const text = format.number(Math.round(n * 10) / 10);
      return (
        [
          t('valueB', { value: text }),
          t('valueKiB', { value: text }),
          t('valueMiB', { value: text }),
          t('valueGiB', { value: text }),
          t('valueTiB', { value: text }),
        ].at(unit) ?? text
      );
    },
    yesNo: (value: boolean): string => t(value ? 'yes' : 'no'),
  };
}

/** The browser's IANA time zone, for the panel's "times in …" note. */
export function timeZone(): string {
  return Intl.DateTimeFormat().resolvedOptions().timeZone;
}

export interface Column<T> {
  readonly header: string;
  readonly cell: (row: T) => ReactNode;
  /** Numbers align at the end. */
  readonly numeric?: boolean;
}

/** A dense, sober table with a caption for screen readers. */
export function DataTable<T>({
  caption,
  columns,
  rows,
  rowKey,
}: {
  readonly caption: string;
  readonly columns: readonly Column<T>[];
  readonly rows: readonly T[];
  readonly rowKey: (row: T) => string;
}) {
  const t = useT(adminMessages);
  if (rows.length === 0) return <p className="text-sm text-fg-muted">{t('emptyList')}</p>;
  return (
    <div className="overflow-x-auto rounded-md border border-line">
      <table className="w-full border-collapse text-sm">
        <caption className="sr-only">{caption}</caption>
        <thead className="bg-sunken">
          <tr>
            {columns.map((column) => (
              <th
                key={column.header}
                scope="col"
                className={`px-2 py-1.5 font-semibold whitespace-nowrap ${column.numeric === true ? 'text-end' : 'text-start'}`}
              >
                {column.header}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={rowKey(row)} className="border-t border-line bg-surface align-top">
              {columns.map((column) => (
                <td
                  key={column.header}
                  className={`px-2 py-1.5 ${column.numeric === true ? 'text-end tabular-nums' : ''}`}
                >
                  {column.cell(row)}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** Loading, failure and "more" around a paged list. */
export function PagedStatus<T>({ paged, children }: { paged: Paged<T>; children: ReactNode }) {
  const t = useT(adminMessages);
  return (
    <div className="flex flex-col gap-2">
      {paged.status === 'loading' ? <Spinner size="sm" label={t('loading')} /> : null}
      {paged.status === 'failed' ? (
        <Banner
          tone="danger"
          action={
            <Button size="sm" onClick={paged.refresh}>
              {t('retry')}
            </Button>
          }
        >
          {adminProblem(t, paged.error)}
        </Banner>
      ) : null}
      {paged.status === 'loading' && paged.items.length === 0 ? null : children}
      {paged.hasMore ? (
        <Button
          size="sm"
          className="self-start"
          disabled={paged.status === 'more'}
          onClick={paged.loadMore}
        >
          {paged.status === 'more' ? t('loading') : t('loadMore')}
        </Button>
      ) : paged.items.length > 0 ? (
        <p className="text-sm text-fg-muted">{t('endOfList', { count: paged.items.length })}</p>
      ) : null}
    </div>
  );
}

/** Loading and failure around an unpaged read. */
export function AsyncStatus({
  loading,
  error,
  onRetry,
}: {
  readonly loading: boolean;
  readonly error: unknown;
  readonly onRetry: () => void;
}) {
  const t = useT(adminMessages);
  if (loading) return <Spinner size="sm" label={t('loading')} />;
  if (error === undefined) return null;
  return (
    <Banner
      tone="danger"
      action={
        <Button size="sm" onClick={onRetry}>
          {t('retry')}
        </Button>
      }
    >
      {adminProblem(t, error)}
    </Banner>
  );
}

/**
 * A destructive or consequential action, confirmed with what it will do; the server's refusal is
 * told in the dialog in the panel's words (`refused` for the 403 of a store rule).
 */
export function ConfirmAction({
  open,
  onOpenChange,
  title,
  description,
  confirm,
  refused,
  danger = true,
  onConfirm,
}: {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  readonly title: string;
  readonly description: string;
  readonly confirm: string;
  /** The text of a 403: which rule of the store refused it. */
  readonly refused?: string;
  readonly danger?: boolean;
  /** Resolves with the text announced on success. */
  readonly onConfirm: () => Promise<string>;
}) {
  const t = useT(adminMessages);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next) setError(null);
        onOpenChange(next);
      }}
      title={title}
      description={description}
      footer={
        <>
          {busy ? <Spinner size="sm" label={t('working')} /> : null}
          <DialogClose>
            <Button>{t('cancel')}</Button>
          </DialogClose>
          <Button
            variant={danger ? 'danger' : 'primary'}
            disabled={busy}
            onClick={() => {
              setBusy(true);
              setError(null);
              onConfirm().then(
                (done) => {
                  setBusy(false);
                  announce(done);
                  onOpenChange(false);
                },
                (failure: unknown) => {
                  setBusy(false);
                  const forbidden =
                    refused !== undefined &&
                    typeof failure === 'object' &&
                    failure !== null &&
                    'status' in failure &&
                    failure.status === 403;
                  const text = forbidden ? refused : adminProblem(t, failure, true);
                  setError(text);
                  announce(text, 'assertive');
                },
              );
            }}
          >
            {confirm}
          </Button>
        </>
      }
    >
      {error === null ? null : <Banner tone="danger">{error}</Banner>}
    </Dialog>
  );
}

/** A screen's heading with its refresh button. */
export function ScreenHeader({
  title,
  description,
  onRefresh,
}: {
  readonly title: string;
  readonly description?: string;
  readonly onRefresh?: () => void;
}) {
  const t = useT(adminMessages);
  return (
    <div className="flex flex-col gap-1">
      <div className="flex items-center gap-2">
        <h2 className="min-w-0 flex-1 text-lg font-semibold">{title}</h2>
        {onRefresh === undefined ? null : (
          <Button size="sm" onClick={onRefresh}>
            {t('refresh')}
          </Button>
        )}
      </div>
      {description === undefined ? null : <p className="text-sm text-fg-muted">{description}</p>}
    </div>
  );
}
