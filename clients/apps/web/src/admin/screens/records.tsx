import type {
  AdminAuditLogEntry,
  AdminClientError,
  AdminLossAudit,
  AdminLossAuditRow,
  ClientErrorKind,
  Page,
} from '@yanki/core';
import { useId, useState } from 'react';
import { useUserName } from '../../data/index.ts';
import { usePaged } from '../../data/paged.ts';
import { Button, TextField, useT } from '../../ui/index.ts';
import { useAdminApi } from '../api.ts';
import { adminMessages } from '../messages.ts';
import { DataTable, PagedStatus, ScreenHeader, useAdminFormat } from '../parts.tsx';

/** The closed set of the error intake (`ClientErrorKinds`). */
const ERROR_KINDS: readonly ClientErrorKind[] = [
  'unhandled',
  'ws_close',
  'operation_failed',
  'audit_mismatch',
  'audit_completed',
  'csp_violation',
  'chunk_load',
];
const ERROR_WINDOWS = { day: 86_400_000, week: 604_800_000, month: 2_592_000_000 } as const;
type ErrorWindow = keyof typeof ERROR_WINDOWS;

/** A user id shown by name (the directory), the id itself for the operator beside it. */
export function UserCell({ userId }: { readonly userId: string | null | undefined }) {
  const t = useT(adminMessages);
  const name = useUserName(userId ?? undefined);
  if (userId === null || userId === undefined) return <>{t('none')}</>;
  return (
    <span className="flex flex-col">
      <span>{name}</span>
      <code className="text-xs text-fg-muted">{userId}</code>
    </span>
  );
}

/** `GET /admin/client-errors`: reports as stored (scrubbed at intake: no token, body or name). */
export function ClientErrorsScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [kind, setKind] = useState<ClientErrorKind | ''>('');
  const [windowName, setWindowName] = useState<ErrorWindow>('day');
  const [end, setEnd] = useState(() => Date.now());
  const kindId = useId();
  const windowId = useId();
  const errors = usePaged<AdminClientError>(
    `errors:${kind}:${windowName}:${String(end)}`,
    (page) =>
      api.clientErrors({
        ...page,
        from: end - ERROR_WINDOWS[windowName],
        to: end,
        ...(kind === '' ? {} : { kind }),
      }),
    100,
  );
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('errorsTitle')}
        description={t('errorsHint')}
        onRefresh={() => {
          setEnd(Date.now());
        }}
      />
      <div className="flex flex-wrap gap-4">
        <div className="flex flex-col gap-1">
          <label htmlFor={kindId} className="text-sm font-semibold">
            {t('colKind')}
          </label>
          <select
            id={kindId}
            value={kind}
            className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md"
            onChange={(event) => {
              setKind(event.currentTarget.value as ClientErrorKind | '');
            }}
          >
            <option value="">{t('allKinds')}</option>
            {ERROR_KINDS.map((value) => (
              <option key={value} value={value}>
                {value}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={windowId} className="text-sm font-semibold">
            {t('window')}
          </label>
          <select
            id={windowId}
            value={windowName}
            className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md"
            onChange={(event) => {
              setWindowName(event.currentTarget.value as ErrorWindow);
              setEnd(Date.now());
            }}
          >
            {(Object.keys(ERROR_WINDOWS) as ErrorWindow[]).map((value) => (
              <option key={value} value={value}>
                {t(`errorWindow_${value}`)}
              </option>
            ))}
          </select>
        </div>
      </div>
      <PagedStatus paged={errors}>
        <DataTable<AdminClientError>
          caption={t('errorsTitle')}
          rows={errors.items}
          rowKey={(row) => row.id}
          columns={[
            { header: t('colReceived'), cell: (row) => f.time(row.receivedAt) },
            { header: t('colOccurred'), cell: (row) => f.time(row.occurredAt) },
            { header: t('colKind'), cell: (row) => <code>{row.kind}</code> },
            { header: t('colPlatform'), cell: (row) => row.platform ?? t('none') },
            { header: t('colVersion'), cell: (row) => row.appVersion ?? t('none') },
            { header: t('colUser'), cell: (row) => <UserCell userId={row.userId} /> },
            {
              header: t('colMessage'),
              cell: (row) => (
                <div className="flex max-w-xl flex-col gap-1">
                  <span className="break-words">{row.message}</span>
                  {row.stack === undefined && row.context === undefined ? null : (
                    <details>
                      <summary className="cursor-pointer text-fg-muted">
                        {t('errorDetails')}
                      </summary>
                      <pre className="max-h-64 overflow-auto font-mono text-xs whitespace-pre-wrap">
                        {[row.context, row.stack]
                          .filter((part) => part !== null && part !== undefined)
                          .join('\n\n')}
                      </pre>
                    </details>
                  )}
                </div>
              ),
            },
          ]}
        />
      </PagedStatus>
    </section>
  );
}

/** Today's UTC day, `YYYY-MM-DD`. */
function utcToday(): string {
  return new Date().toISOString().slice(0, 10);
}

/**
 * A row's verdict against exit criterion 8 (docs/m3-plan.md §1.3 line 8): the server's `complete`
 * (at least one finished audit and no mismatch) does not count the sends left in a permanent
 * failure, which also fail the day; the result column says which of the three failed.
 */
type LossVerdict = 'lossComplete' | 'lossIncomplete' | 'lossMismatch' | 'lossFailedOperations';

function lossVerdict(row: AdminLossAuditRow): LossVerdict {
  if (Number(row.auditsCompleted) === 0) return 'lossIncomplete';
  if (!row.complete || Number(row.mismatches) > 0) return 'lossMismatch';
  if (Number(row.failedOperations) > 0) return 'lossFailedOperations';
  return 'lossComplete';
}

/**
 * `GET /admin/loss-audit`: the pilot's loss evidence (T12, exit criterion 8): one row per (UTC day,
 * session), paged by session id. A row is clean with at least one finished audit, no mismatch and
 * no send left in a permanent failure. No conversation id and no digest is shown (the API returns
 * none). The row's "last seen (at least)" is not shown: it is the later of the first sighting and
 * the last completion (P20 az), so it repeats one of the two shown columns and, on a row without a
 * completion, reads as if the session had lived a moment.
 */
export function LossAuditScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [day, setDay] = useState(utcToday);
  const [round, setRound] = useState(0);
  const [meta, setMeta] = useState<{ day: string; enabled: boolean } | null>(null);
  const dayId = useId();
  const rows = usePaged<AdminLossAuditRow>(
    `loss:${day}:${String(round)}`,
    async (page): Promise<Page<AdminLossAuditRow>> => {
      const answer: AdminLossAudit = await api.lossAudit(day === '' ? undefined : day, page);
      setMeta({ day: answer.day, enabled: answer.enabled });
      return answer.nextCursor === undefined || answer.nextCursor === null
        ? { items: answer.rows }
        : { items: answer.rows, nextCursor: answer.nextCursor };
    },
    200,
  );
  const incomplete = rows.items.filter((row) => lossVerdict(row) !== 'lossComplete').length;
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('lossTitle')}
        description={t('lossHint')}
        onRefresh={() => {
          setRound((value) => value + 1);
        }}
      />
      <div className="flex flex-col gap-1">
        <label htmlFor={dayId} className="text-sm font-semibold">
          {t('lossDay')}
        </label>
        <input
          id={dayId}
          type="date"
          value={day}
          className="h-(--yk-size-control-md) w-48 rounded-md border border-line-strong bg-surface px-2 text-md"
          onChange={(event) => {
            setDay(event.currentTarget.value);
          }}
        />
      </div>
      {meta === null ? null : (
        <p className="text-sm">
          {t(meta.enabled ? 'lossEnabled' : 'lossDisabled', { day: meta.day })}{' '}
          {t('lossLoaded', {
            count: f.number(rows.items.length),
            incomplete: f.number(incomplete),
          })}
        </p>
      )}
      <PagedStatus paged={rows}>
        <DataTable<AdminLossAuditRow>
          caption={t('lossTitle')}
          rows={rows.items}
          rowKey={(row) => row.sessionId}
          columns={[
            {
              header: t('colComplete'),
              cell: (row) => {
                const verdict = lossVerdict(row);
                return (
                  <span
                    className={verdict === 'lossComplete' ? '' : 'font-semibold text-danger-fg'}
                  >
                    {t(verdict)}
                  </span>
                );
              },
            },
            { header: t('colUser'), cell: (row) => <UserCell userId={row.userId} /> },
            {
              header: t('colSession'),
              cell: (row) => <code className="text-xs">{row.sessionId}</code>,
            },
            { header: t('colPlatform'), cell: (row) => row.platform ?? t('none') },
            { header: t('colVersion'), cell: (row) => row.appVersion ?? t('none') },
            { header: t('colFirstSeen'), cell: (row) => f.time(row.firstSeenAt) },
            { header: t('colLastCompleted'), cell: (row) => f.time(row.lastCompletedAt) },
            {
              header: t('colAudits'),
              numeric: true,
              cell: (row) =>
                t('lossAudits', {
                  audits: f.number(row.auditsCompleted),
                  requests: f.number(row.requests),
                }),
            },
            {
              header: t('colConversationsChecked'),
              numeric: true,
              cell: (row) => f.number(row.conversationsChecked),
            },
            { header: t('colMismatches'), numeric: true, cell: (row) => f.number(row.mismatches) },
            {
              header: t('colFailedOperations'),
              numeric: true,
              cell: (row) => f.number(row.failedOperations),
            },
          ]}
        />
      </PagedStatus>
    </section>
  );
}

/** `GET /admin/audit-log`: who did what, newest first (ids or a command's account name; never addresses). */
export function AuditLogScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [draft, setDraft] = useState({ action: '', targetType: '', targetId: '' });
  const [filter, setFilter] = useState(draft);
  const [round, setRound] = useState(0);
  const log = usePaged<AdminAuditLogEntry>(
    `audit:${JSON.stringify(filter)}:${String(round)}`,
    (page) =>
      api.auditLog({
        ...page,
        ...(filter.action === '' ? {} : { action: filter.action }),
        ...(filter.targetType === '' ? {} : { targetType: filter.targetType }),
        ...(filter.targetType === '' || filter.targetId === ''
          ? {}
          : { targetId: filter.targetId }),
      }),
    100,
  );
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('auditTitle')}
        description={t('auditHint')}
        onRefresh={() => {
          setRound((value) => value + 1);
        }}
      />
      <form
        className="flex flex-wrap items-end gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          setFilter({
            action: draft.action.trim(),
            targetType: draft.targetType.trim(),
            targetId: draft.targetId.trim(),
          });
        }}
      >
        <TextField
          label={t('auditAction')}
          hint={t('auditActionHint')}
          value={draft.action}
          onChange={(event) => {
            setDraft({ ...draft, action: event.currentTarget.value });
          }}
        />
        <TextField
          label={t('colTargetType')}
          value={draft.targetType}
          onChange={(event) => {
            setDraft({ ...draft, targetType: event.currentTarget.value });
          }}
        />
        <TextField
          label={t('colTargetId')}
          hint={t('auditTargetHint')}
          value={draft.targetId}
          onChange={(event) => {
            setDraft({ ...draft, targetId: event.currentTarget.value });
          }}
        />
        <Button type="submit" className="mb-6">
          {t('apply')}
        </Button>
      </form>
      <PagedStatus paged={log}>
        <DataTable<AdminAuditLogEntry>
          caption={t('auditTitle')}
          rows={log.items}
          rowKey={(row) => row.id}
          columns={[
            { header: t('colAt'), cell: (row) => f.time(row.at) },
            { header: t('colAction'), cell: (row) => <code>{row.action}</code> },
            {
              header: t('colActor'),
              // A row without a user is the system's, or a command run on a node: the desktop update
              // commands write the Windows account that ran them (docs/data-model.md, audit_logs).
              cell: (row) =>
                row.actorId !== null && row.actorId !== undefined ? (
                  <UserCell userId={row.actorId} />
                ) : row.actorName !== null &&
                  row.actorName !== undefined &&
                  row.actorName !== '' ? (
                  <span className="flex flex-col">
                    <span>{row.actorName}</span>
                    <span className="text-xs text-fg-muted">{t('actorAccount')}</span>
                  </span>
                ) : (
                  t('actorSystem')
                ),
            },
            { header: t('colTargetType'), cell: (row) => row.targetType ?? t('none') },
            {
              header: t('colTargetId'),
              cell: (row) => <code className="text-xs">{row.targetId ?? t('none')}</code>,
            },
            {
              header: t('colData'),
              cell: (row) => <code className="text-xs break-all">{row.data ?? t('none')}</code>,
            },
          ]}
        />
      </PagedStatus>
    </section>
  );
}
