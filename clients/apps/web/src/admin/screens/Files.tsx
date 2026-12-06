import type { AdminMetricRow } from '@yanki/core';
import { X } from 'lucide-react';
import { useId, useMemo, useState } from 'react';
import { usePaged } from '../../data/paged.ts';
import { useServices } from '../../platform/services.tsx';
import {
  announce,
  Banner,
  Button,
  IconButton,
  RadioGroup,
  Spinner,
  Switch,
  useT,
} from '../../ui/index.ts';
import { adminProblem, useAdminApi } from '../api.ts';
import {
  createFilesApi,
  DEFAULT_BLOCKED_EXTENSIONS,
  isValidExtension,
  MAX_BLOCKED_EXTENSIONS,
  MAX_FILE_BYTES_CEILING,
  samePolicy,
} from '../files-api.ts';
import type { AdminFile, AdminFileState, FilePolicy, FilesApi } from '../files-api.ts';
import { adminMessages } from '../messages.ts';
import type { AdminTranslate } from '../messages.ts';
import {
  AsyncStatus,
  ConfirmAction,
  DataTable,
  PagedStatus,
  ScreenHeader,
  useAdminFormat,
  useAsync,
} from '../parts.tsx';
import { Chart, readWindow } from './Metrics.tsx';
import type { Statistic } from './Metrics.tsx';
import { UserCell } from './records.tsx';

const DAY = 86_400_000;
/** The signal reads one page of each list: enough to say "100 or more" and the newest. */
const SIGNAL_PAGE = 100;
const UNITS = { B: 1, KiB: 1024, MiB: 1024 * 1024 } as const;
type Unit = keyof typeof UNITS;

/**
 * The file series of `metrics_1m` (docs/operations.md 13.6, 14.6: the five the server keeps per
 * minute), drawn as the metrics screen draws every series.
 */
const FILE_SERIES = [
  'files.verdicts{outcome=harmful}',
  'files.verdicts{outcome=failed}',
  'files.check_ms',
  'http.request_ms{route=/api/v1/uploads/{id}/parts/{part}}',
  'files.sweep_stopped',
] as const;
type FileSeries = (typeof FILE_SERIES)[number];

/**
 * Files (K5, K7, T13; docs/operations.md 13.8): whether files are scanned on this installation, as
 * far as the panel can tell; the one file policy every node applies; the files the scanner found
 * harmful, could not scan or did not scan; and the file series. No file's name or content is ever
 * shown (the API returns none).
 */
export function FilesScreen() {
  const t = useT(adminMessages);
  const services = useServices();
  const files = useMemo(() => createFilesApi(services), [services]);
  const [round, setRound] = useState(0);
  return (
    <section className="flex flex-col gap-5">
      <ScreenHeader
        title={t('filesTitle')}
        description={t('filesHint')}
        onRefresh={() => {
          setRound((value) => value + 1);
        }}
      />
      <ScanningSignal key={`signal:${String(round)}`} files={files} />
      <PolicyForm key={`policy:${String(round)}`} files={files} />
      <FileLists key={`lists:${String(round)}`} files={files} />
      <FileNumbers key={`numbers:${String(round)}`} />
    </section>
  );
}

/**
 * What the panel can say about scanning without a per-node read (none exists in M4's admin API):
 * how many files ended "not scanned" or "could not be scanned" in the last 24 hours, from the
 * lists' first pages. A file that ends "not scanned" means scanning is off or a worker node holds
 * no valid scanner proof; `yanki doctor` says which, node by node.
 */
function ScanningSignal({ files }: { readonly files: FilesApi }) {
  const t = useT(adminMessages);
  const f = useAdminFormat();
  const signal = useAsync(async () => {
    const since = Date.now() - DAY;
    const [skipped, failed] = await Promise.all([
      files.files('not-scanned', { limit: SIGNAL_PAGE }),
      files.files('failed', { limit: SIGNAL_PAGE }),
    ]);
    const recent = (items: readonly AdminFile[]) =>
      items.filter((item) => Date.parse(item.createdAt) >= since);
    const count = (items: readonly AdminFile[], full: boolean) => {
      const n = recent(items).length;
      return n === items.length && full ? t('atLeast', { value: f.number(n) }) : f.number(n);
    };
    return {
      skipped: recent(skipped.items).length,
      skippedText: count(skipped.items, skipped.nextCursor !== undefined),
      newestSkipped: skipped.items.at(0)?.createdAt,
      failedText: count(failed.items, failed.nextCursor !== undefined),
    };
  }, 'signal');
  return (
    <section aria-labelledby="files-scanning" className="flex flex-col gap-2">
      <h3 id="files-scanning" className="text-md font-semibold">
        {t('scanningHeading')}
      </h3>
      <AsyncStatus loading={signal.loading} error={signal.error} onRetry={signal.reload} />
      {signal.data === undefined ? null : signal.data.skipped > 0 ? (
        <Banner tone="warning" title={t('scanningOffTitle', { count: signal.data.skippedText })}>
          {t('scanningOffBody', { newest: f.time(signal.data.newestSkipped) })}
        </Banner>
      ) : (
        <Banner tone="info" title={t('scanningQuietTitle')}>
          {t('scanningQuietBody')}
        </Banner>
      )}
      {signal.data === undefined ? null : (
        <p className="text-sm">{t('scanningFailed', { count: signal.data.failedText })}</p>
      )}
      <p className="text-sm text-fg-muted">{t('scanningPerNode')}</p>
    </section>
  );
}

/** A byte count as the largest unit that holds it whole (the form edits whole units). */
function splitBytes(bytes: number): { amount: string; unit: Unit } {
  if (bytes % UNITS.MiB === 0) return { amount: String(bytes / UNITS.MiB), unit: 'MiB' };
  if (bytes % UNITS.KiB === 0) return { amount: String(bytes / UNITS.KiB), unit: 'KiB' };
  return { amount: String(bytes), unit: 'B' };
}

/** The form's size in bytes, or undefined when it is not a whole number in 1 … 128 MiB. */
function formBytes(amount: string, unit: Unit): number | undefined {
  if (!/^\d{1,12}$/.test(amount.trim())) return undefined;
  const bytes = Number(amount.trim()) * UNITS[unit];
  return bytes >= 1 && bytes <= MAX_FILE_BYTES_CEILING ? bytes : undefined;
}

/** A typed extension as the policy stores it: no leading dot, lower case (ASCII). */
function normalizeExtension(text: string): string {
  // eslint-disable-next-line no-restricted-syntax -- an ASCII file extension, not text a user reads
  return text.trim().replace(/^\.+/, '').toLowerCase();
}

function sortedList(list: readonly string[]): string[] {
  // An ASCII code list, ordered as the server stores it (ordinal).
  return [...list].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

/**
 * The policy (docs/protocol.md "Dosya yönetimi (M4)"): the size limit, the blocked extensions and
 * the unscanned-download switch, each with what it means for a user. Saving reads the stored
 * policy first: if another administrator changed it since this form was loaded, nothing is
 * written and the screen says so (the route itself replaces the whole object). Turning the switch
 * on is confirmed, because it lowers protection.
 */
function PolicyForm({ files }: { readonly files: FilesApi }) {
  const t = useT(adminMessages);
  const policy = useAsync(() => files.policy(), 'policy');
  return (
    <section aria-labelledby="files-policy" className="flex flex-col gap-3">
      <h3 id="files-policy" className="text-md font-semibold">
        {t('policyHeading')}
      </h3>
      <AsyncStatus loading={policy.loading} error={policy.error} onRetry={policy.reload} />
      {policy.data === undefined ? null : (
        <PolicyEditor key={JSON.stringify(policy.data)} files={files} loaded={policy.data} />
      )}
    </section>
  );
}

function PolicyEditor({
  files,
  loaded: initial,
}: {
  readonly files: FilesApi;
  readonly loaded: FilePolicy;
}) {
  const t = useT(adminMessages);
  const f = useAdminFormat();
  const [loaded, setLoaded] = useState(initial);
  const start = splitBytes(Number(initial.maxFileBytes));
  const [amount, setAmount] = useState(start.amount);
  const [unit, setUnit] = useState<Unit>(start.unit);
  const [blocked, setBlocked] = useState<string[]>(sortedList(initial.blockedExtensions));
  const [allow, setAllow] = useState(initial.unscannedDownloadAllowed);
  const [draft, setDraft] = useState('');
  const [draftError, setDraftError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [conflict, setConflict] = useState<FilePolicy | null>(null);
  const [saved, setSaved] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<FilePolicy | null>(null);
  const sizeId = useId();
  const unitId = useId();
  const addId = useId();

  const bytes = formBytes(amount, unit);
  const next: FilePolicy | undefined =
    bytes === undefined
      ? undefined
      : {
          maxFileBytes: String(bytes),
          blockedExtensions: sortedList(blocked),
          unscannedDownloadAllowed: allow,
        };
  const changed = next !== undefined && !samePolicy(next, loaded);
  const raised = bytes !== undefined && bytes > Number(loaded.maxFileBytes);
  /** A limit under 1 MiB refuses nearly every file: most likely a wrong unit. */
  const lowered =
    bytes !== undefined && bytes < Number(loaded.maxFileBytes) && bytes < UNITS.MiB;
  const isDefault = samePolicy(
    { ...loaded, blockedExtensions: blocked },
    { ...loaded, blockedExtensions: DEFAULT_BLOCKED_EXTENSIONS },
  );

  const write = async (policy: FilePolicy): Promise<string> => {
    const stored = await files.setPolicy(policy);
    setLoaded(stored);
    const split = splitBytes(Number(stored.maxFileBytes));
    setAmount(split.amount);
    setUnit(split.unit);
    setBlocked(sortedList(stored.blockedExtensions));
    setAllow(stored.unscannedDownloadAllowed);
    const text = t('policySaved');
    setSaved(text);
    return text;
  };

  /**
   * Reads the stored policy again: if another administrator wrote since this form was loaded, the
   * conflict banner shows and the caller writes nothing (the route replaces the whole object).
   */
  const changedElsewhere = async (): Promise<boolean> => {
    const stored = await files.policy();
    if (samePolicy(stored, loaded)) return false;
    setConflict(stored);
    announce(t('policyConflictTitle'), 'assertive');
    return true;
  };

  const save = async () => {
    if (next === undefined) return;
    setBusy(true);
    setProblem(null);
    setSaved(null);
    try {
      if (await changedElsewhere()) return;
      if (next.unscannedDownloadAllowed && !loaded.unscannedDownloadAllowed) {
        setConfirming(next);
        return;
      }
      announce(await write(next));
    } catch (error) {
      const text = adminProblem(t, error, true);
      setProblem(text);
      announce(text, 'assertive');
    } finally {
      setBusy(false);
    }
  };

  const addDraft = () => {
    const extension = normalizeExtension(draft);
    if (!isValidExtension(extension)) {
      setDraftError(t('extensionInvalid'));
      return;
    }
    if (blocked.includes(extension)) {
      setDraftError(t('extensionDuplicate', { extension }));
      return;
    }
    if (blocked.length >= MAX_BLOCKED_EXTENSIONS) {
      setDraftError(t('extensionTooMany', { max: MAX_BLOCKED_EXTENSIONS }));
      return;
    }
    setBlocked(sortedList([...blocked, extension]));
    setDraft('');
    setDraftError(null);
  };

  return (
    <form
      className="flex max-w-3xl flex-col gap-4 rounded-md border border-line bg-surface p-3"
      onSubmit={(event) => {
        event.preventDefault();
        void save();
      }}
    >
      {conflict === null ? null : (
        <Banner
          tone="warning"
          title={t('policyConflictTitle')}
          action={
            <Button
              size="sm"
              onClick={() => {
                setLoaded(conflict);
                const split = splitBytes(Number(conflict.maxFileBytes));
                setAmount(split.amount);
                setUnit(split.unit);
                setBlocked(sortedList(conflict.blockedExtensions));
                setAllow(conflict.unscannedDownloadAllowed);
                setConflict(null);
              }}
            >
              {t('policyReload')}
            </Button>
          }
        >
          {t('policyConflictBody', {
            size: f.bytes(conflict.maxFileBytes),
            count: conflict.blockedExtensions.length,
            unscanned: f.yesNo(conflict.unscannedDownloadAllowed),
          })}
        </Banner>
      )}

      <fieldset className="flex flex-col gap-1">
        <legend className="text-sm font-semibold">{t('policySize')}</legend>
        <p className="text-sm text-fg-muted">{t('policySizeMeaning')}</p>
        <div className="flex flex-wrap items-end gap-2">
          <div className="flex flex-col gap-1">
            <label htmlFor={sizeId} className="text-sm">
              {t('policySizeAmount')}
            </label>
            <input
              id={sizeId}
              inputMode="numeric"
              value={amount}
              aria-invalid={bytes === undefined ? true : undefined}
              aria-describedby={`${sizeId}-now`}
              className="h-(--yk-size-control-md) w-32 rounded-md border border-line-strong bg-surface px-2 text-md aria-invalid:border-danger"
              onChange={(event) => {
                setAmount(event.currentTarget.value);
              }}
            />
          </div>
          <div className="flex flex-col gap-1">
            <label htmlFor={unitId} className="text-sm">
              {t('policySizeUnit')}
            </label>
            <select
              id={unitId}
              value={unit}
              className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md"
              onChange={(event) => {
                const nextUnit = event.currentTarget.value as Unit;
                // The size stays what it was when it is whole in the new unit (100 MiB never
                // silently becomes 100 B); otherwise the typed number is read in the new unit.
                const typed = /^\d{1,12}$/.test(amount.trim())
                  ? Number(amount.trim()) * UNITS[unit]
                  : undefined;
                if (typed !== undefined && typed % UNITS[nextUnit] === 0) {
                  setAmount(String(typed / UNITS[nextUnit]));
                }
                setUnit(nextUnit);
              }}
            >
              {(Object.keys(UNITS) as Unit[]).map((value) => (
                <option key={value} value={value}>
                  {value}
                </option>
              ))}
            </select>
          </div>
        </div>
        <p id={`${sizeId}-now`} className="text-sm text-fg-muted">
          {bytes === undefined
            ? t('policySizeInvalid', { max: f.bytes(MAX_FILE_BYTES_CEILING) })
            : t('policySizeIs', { size: f.bytes(bytes), bytes: f.number(bytes) })}
        </p>
        {raised ? (
          <Banner tone="warning" title={t('policyRaisedTitle')}>
            {t('policyRaisedBody')}
          </Banner>
        ) : null}
        {lowered ? (
          <Banner tone="warning" title={t('policyLoweredTitle')}>
            {t('policyLoweredBody', { size: f.bytes(bytes) })}
          </Banner>
        ) : null}
      </fieldset>

      <fieldset className="flex flex-col gap-2">
        <legend className="text-sm font-semibold">{t('policyBlocked')}</legend>
        <p className="text-sm text-fg-muted">{t('policyBlockedMeaning')}</p>
        {blocked.length === 0 ? (
          <p className="text-sm">{t('policyBlockedNone')}</p>
        ) : (
          <ul aria-label={t('policyBlocked')} className="flex flex-wrap gap-1">
            {blocked.map((extension) => (
              <li
                key={extension}
                className="flex items-center gap-0.5 rounded-md border border-line bg-sunken ps-2 text-sm"
              >
                <code>{extension}</code>
                <IconButton
                  icon={<X aria-hidden />}
                  size="sm"
                  label={t('extensionRemove', { extension })}
                  onClick={() => {
                    setBlocked(blocked.filter((item) => item !== extension));
                  }}
                />
              </li>
            ))}
          </ul>
        )}
        <div className="flex flex-wrap items-end gap-2">
          <div className="flex flex-col gap-1">
            <label htmlFor={addId} className="text-sm">
              {t('extensionAdd')}
            </label>
            <input
              id={addId}
              value={draft}
              autoComplete="off"
              spellCheck={false}
              aria-invalid={draftError === null ? undefined : true}
              aria-describedby={draftError === null ? undefined : `${addId}-error`}
              className="h-(--yk-size-control-md) w-48 rounded-md border border-line-strong bg-surface px-2 font-mono text-sm aria-invalid:border-danger"
              onChange={(event) => {
                setDraft(event.currentTarget.value);
                setDraftError(null);
              }}
              onKeyDown={(event) => {
                if (event.key === 'Enter') {
                  event.preventDefault();
                  addDraft();
                }
              }}
            />
          </div>
          <Button size="md" onClick={addDraft} disabled={draft.trim() === ''}>
            {t('extensionAddButton')}
          </Button>
          <Button
            size="md"
            disabled={isDefault}
            onClick={() => {
              setBlocked(sortedList(DEFAULT_BLOCKED_EXTENSIONS));
            }}
          >
            {t('extensionDefaults')}
          </Button>
        </div>
        {draftError === null ? null : (
          <p id={`${addId}-error`} className="text-sm text-danger-fg">
            {draftError}
          </p>
        )}
        <details className="text-sm">
          <summary className="cursor-pointer">
            {t('extensionDefaultList', { count: DEFAULT_BLOCKED_EXTENSIONS.length })}
          </summary>
          <p className="mt-1 font-mono text-xs break-words">
            {DEFAULT_BLOCKED_EXTENSIONS.join(', ')}
          </p>
        </details>
      </fieldset>

      <fieldset className="flex flex-col gap-2">
        <legend className="text-sm font-semibold">{t('policyUnscanned')}</legend>
        <Switch
          label={t('policyUnscannedLabel')}
          description={t('policyUnscannedMeaning')}
          checked={allow}
          onCheckedChange={setAllow}
        />
        {allow ? <Banner tone="warning">{t('policyUnscannedOn')}</Banner> : null}
      </fieldset>

      <div className="flex flex-wrap items-center gap-3">
        <Button type="submit" variant="primary" disabled={!changed || busy}>
          {t('policySave')}
        </Button>
        {busy ? <Spinner size="sm" label={t('working')} /> : null}
        {!changed && next !== undefined ? (
          <span className="text-sm text-fg-muted">{t('policyUnchanged')}</span>
        ) : null}
      </div>
      {problem === null ? null : <Banner tone="danger">{problem}</Banner>}
      {saved === null ? null : <Banner tone="info">{saved}</Banner>}
      <p className="text-sm text-fg-muted">{t('policyReach')}</p>

      {confirming === null ? null : (
        <ConfirmAction
          open
          onOpenChange={(open) => {
            if (!open) setConfirming(null);
          }}
          title={t('policyUnscannedConfirmTitle')}
          description={t('policyUnscannedConfirmBody')}
          confirm={t('policyUnscannedConfirm')}
          onConfirm={async () => {
            // The dialog can stay open for any length of time: read again before the write.
            if (await changedElsewhere()) return t('policyConflictTitle');
            return write(confirming);
          }}
        />
      )}
    </form>
  );
}

const STATES: readonly AdminFileState[] = ['harmful', 'failed', 'not-scanned'];
const STATE_KEY = {
  harmful: 'filesState_harmful',
  failed: 'filesState_failed',
  'not-scanned': 'filesState_notScanned',
} as const;
const STATE_HINT = {
  harmful: 'filesStateHint_harmful',
  failed: 'filesStateHint_failed',
  'not-scanned': 'filesStateHint_notScanned',
} as const;

/**
 * The lists: who sent a file, in which conversation and message, when, its kind and size, never
 * its name. From a harmful file's row bound to a message, the administrator can remove that
 * message (the M3 moderation route); the other lists offer nothing (docs/admin-api.md K11 (a):
 * removal elsewhere starts from a link a participant copies).
 */
function FileLists({ files }: { readonly files: FilesApi }) {
  const t = useT(adminMessages);
  const f = useAdminFormat();
  const api = useAdminApi();
  const [state, setState] = useState<AdminFileState>('harmful');
  const [round, setRound] = useState(0);
  const [removing, setRemoving] = useState<AdminFile | null>(null);
  const list = usePaged<AdminFile>(
    `files:${state}:${String(round)}`,
    (page) => files.files(state, page),
    100,
  );
  return (
    <section aria-labelledby="files-lists" className="flex flex-col gap-2">
      <h3 id="files-lists" className="text-md font-semibold">
        {t('filesListsHeading')}
      </h3>
      <RadioGroup<AdminFileState>
        legend={t('filesListState')}
        value={state}
        onValueChange={setState}
        options={STATES.map((value) => ({
          value,
          label: t(STATE_KEY[value]),
          description: t(STATE_HINT[value]),
        }))}
      />
      <p className="text-sm text-fg-muted">{t('filesListHint')}</p>
      <PagedStatus paged={list}>
        <DataTable<AdminFile>
          caption={t(STATE_KEY[state])}
          rows={list.items}
          rowKey={(row) => row.id}
          columns={[
            { header: t('colCompletedAt'), cell: (row) => f.time(row.createdAt) },
            { header: t('colSender'), cell: (row) => <UserCell userId={row.uploaderId} /> },
            {
              header: t('colWhere'),
              cell: (row) => (
                <span className="flex flex-col">
                  <code className="text-xs">{row.conversationId}</code>
                  {row.messageId === undefined ? (
                    <span className="text-xs text-fg-muted">{t('fileUnsent')}</span>
                  ) : (
                    <code className="text-xs text-fg-muted">
                      {t('fileMessage', { message: row.messageId })}
                    </code>
                  )}
                </span>
              ),
            },
            { header: t('colMediaType'), cell: (row) => <code>{row.mediaType}</code> },
            { header: t('colSize'), numeric: true, cell: (row) => f.bytes(row.size) },
            { header: t('colStateAt'), cell: (row) => f.time(row.scannedAt) },
            {
              header: t('colContent'),
              cell: (row) =>
                row.contentDeleted === true
                  ? t('fileContentDeleted')
                  : state === 'harmful'
                    ? t('fileContentPending')
                    : t('fileContentKept'),
            },
            {
              header: t('colSha256'),
              cell: (row) =>
                row.sha256 === undefined ? (
                  t('none')
                ) : (
                  <code className="text-xs break-all">{row.sha256}</code>
                ),
            },
            // Removal only where it is the point: a message that carried a harmful file.
            ...(state === 'harmful'
              ? [
                  {
                    header: t('colActions'),
                    cell: (row: AdminFile) =>
                      row.messageId === undefined ? null : (
                        <Button
                          size="sm"
                          variant="danger"
                          onClick={() => {
                            setRemoving(row);
                          }}
                        >
                          {t('removeMessage')}
                        </Button>
                      ),
                  },
                ]
              : []),
          ]}
        />
      </PagedStatus>
      {removing?.messageId === undefined ? null : (
        <ConfirmAction
          open
          onOpenChange={(open) => {
            if (!open) setRemoving(null);
          }}
          title={t('removeMessageConfirmTitle')}
          description={t('removeFileMessageConfirmBody')}
          confirm={t('removeMessage')}
          onConfirm={async () => {
            const answer = await api.removeMessage(
              removing.conversationId,
              removing.messageId ?? '',
            );
            setRound((value) => value + 1);
            return t('messageRemoved', { rev: answer.rev.toString() });
          }}
        />
      )}
    </section>
  );
}

/** The five file series over the last 24 hours, one series at a time, one chart per node. */
function FileNumbers() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const [series, setSeries] = useState<FileSeries>('files.verdicts{outcome=harmful}');
  const [end] = useState(() => Date.now());
  const range = { from: end - DAY, to: end };
  const rows = useAsync(
    () => readWindow((from) => api.metrics(series, { from, to: range.to }, 10_000), range.from),
    `files-series:${series}`,
  );
  const selectId = useId();
  const distribution = (rows.data?.rows ?? []).some(
    (row) => row.p99 !== undefined && row.p99 !== null,
  );
  const statistic: Statistic = distribution ? 'p99' : 'sum';
  const byNode = new Map<string, AdminMetricRow[]>();
  for (const row of rows.data?.rows ?? []) {
    const list = byNode.get(row.nodeId) ?? [];
    list.push(row);
    byNode.set(row.nodeId, list);
  }
  return (
    <section aria-labelledby="files-numbers" className="flex flex-col gap-2">
      <h3 id="files-numbers" className="text-md font-semibold">
        {t('filesNumbersHeading')}
      </h3>
      <div className="flex flex-col gap-1">
        <label htmlFor={selectId} className="text-sm font-semibold">
          {t('series')}
        </label>
        <select
          id={selectId}
          value={series}
          className="h-(--yk-size-control-md) max-w-md rounded-md border border-line-strong bg-surface px-2 text-md"
          onChange={(event) => {
            setSeries(event.currentTarget.value as FileSeries);
          }}
        >
          {FILE_SERIES.map((value) => (
            <option key={value} value={value}>
              {seriesLabel(t, value)}
            </option>
          ))}
        </select>
      </div>
      <p className="text-sm text-fg-muted">{seriesHint(t, series)}</p>
      <AsyncStatus loading={rows.loading} error={rows.error} onRetry={rows.reload} />
      {rows.data !== undefined && byNode.size === 0 ? (
        <p className="text-sm text-fg-muted">{t('filesNumbersEmpty')}</p>
      ) : null}
      {[...byNode.entries()].map(([nodeId, list]) => (
        <Chart
          key={nodeId}
          name={series}
          nodeId={nodeId}
          rows={list}
          statistic={statistic}
          range={range}
        />
      ))}
    </section>
  );
}

/** The words of each file series (catalog keys). */
const SERIES_TEXT = {
  'files.verdicts{outcome=harmful}': { label: 'seriesHarmful', hint: 'seriesHarmfulHint' },
  'files.verdicts{outcome=failed}': { label: 'seriesFailed', hint: 'seriesFailedHint' },
  'files.check_ms': { label: 'seriesCheck', hint: 'seriesCheckHint' },
  'http.request_ms{route=/api/v1/uploads/{id}/parts/{part}}': {
    label: 'seriesUploadPart',
    hint: 'seriesUploadPartHint',
  },
  'files.sweep_stopped': { label: 'seriesSweep', hint: 'seriesSweepHint' },
} as const satisfies Record<FileSeries, { label: string; hint: string }>;

function seriesLabel(t: AdminTranslate, series: FileSeries): string {
  return t(SERIES_TEXT[series].label);
}

function seriesHint(t: AdminTranslate, series: FileSeries): string {
  return t(SERIES_TEXT[series].hint);
}
