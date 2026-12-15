import type { AdminJob, AdminJobState, AdminNode, AdminSearchNode } from '@yanki/core';
import { useId, useState } from 'react';
import { usePaged } from '../../data/paged.ts';
import { useT } from '../../ui/index.ts';
import { useAdminApi } from '../api.ts';
import { adminMessages } from '../messages.ts';
import {
  AsyncStatus,
  DataTable,
  PagedStatus,
  ScreenHeader,
  useAdminFormat,
  useAsync,
} from '../parts.tsx';

/** `GET /admin/nodes`: the live nodes (a heartbeat in the last 15 s) and their versions. */
export function NodesScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const nodes = useAsync(() => api.nodes(), 'nodes');
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader title={t('nodesTitle')} description={t('nodesHint')} onRefresh={nodes.reload} />
      <AsyncStatus loading={nodes.loading} error={nodes.error} onRetry={nodes.reload} />
      {nodes.data === undefined ? null : (
        <DataTable<AdminNode>
          caption={t('nodesTitle')}
          rows={nodes.data}
          rowKey={(node) => node.nodeId}
          columns={[
            { header: t('colNode'), cell: (node) => <code>{node.nodeId}</code> },
            { header: t('colHost'), cell: (node) => node.hostName },
            { header: t('colVersion'), cell: (node) => node.version },
            { header: t('colRoles'), cell: (node) => node.roles.join(', ') },
            { header: t('colStarted'), cell: (node) => f.time(node.startedAt) },
            { header: t('colLastSeen'), cell: (node) => f.time(node.lastSeenAt) },
          ]}
        />
      )}
    </section>
  );
}

/** `GET /admin/search/status`: each search node's index (never its content). */
export function SearchIndexScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const status = useAsync(() => api.searchStatus(), 'search');
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('searchTitle')}
        description={t('searchHint')}
        onRefresh={status.reload}
      />
      <AsyncStatus loading={status.loading} error={status.error} onRetry={status.reload} />
      {status.data === undefined ? null : (
        <DataTable<AdminSearchNode>
          caption={t('searchTitle')}
          rows={status.data}
          rowKey={(node) => node.nodeId}
          columns={[
            { header: t('colNode'), cell: (node) => <code>{node.nodeId}</code> },
            { header: t('colReady'), cell: (node) => f.yesNo(node.ready) },
            {
              header: t('colDocuments'),
              numeric: true,
              cell: (node) => t('valueDocuments', { value: f.number(node.documentCount) }),
            },
            { header: t('colLag'), numeric: true, cell: (node) => f.ms(node.feedLagMs) },
            { header: t('colIndexSize'), numeric: true, cell: (node) => f.bytes(node.indexBytes) },
            { header: t('colUpdated'), cell: (node) => f.time(node.updatedAt) },
            {
              header: t('colRebuild'),
              cell: (node) =>
                node.rebuildStartedAt === undefined || node.rebuildStartedAt === null
                  ? t('none')
                  : t('rebuildRange', {
                      started: f.time(node.rebuildStartedAt),
                      completed:
                        node.rebuildCompletedAt === undefined || node.rebuildCompletedAt === null
                          ? t('rebuildRunning')
                          : f.time(node.rebuildCompletedAt),
                      documents: f.number(node.rebuildDocumentCount),
                    }),
            },
            {
              header: t('colChangeCursor'),
              numeric: true,
              cell: (node) => f.number(node.changeCursor),
            },
          ]}
        />
      )}
    </section>
  );
}

const JOB_STATES: readonly AdminJobState[] = [
  'pending',
  'running',
  'succeeded',
  'dead',
  'cancelled',
];

/**
 * The call jobs' two chains each keep one row that never completes while they run
 * (docs/operations.md 20, P41 (3)): an old creation time (the chain's start) and a large attempt
 * count that is a count of passes, not of failures. The push rule holds one pending or running row
 * too, but completes it every half minute and enqueues a new one, so its completed rows pile up
 * for the completed jobs' retention and are not marked. A pending or running row of these types is marked as
 * standing work; its other states (completed, dead) read as any job's.
 */
const STANDING_JOBS: Record<string, 'passes' | 'claims'> = {
  'call-ring': 'passes',
  'call-reconcile': 'passes',
  'push-rule': 'claims',
};

function standing(job: AdminJob): 'passes' | 'claims' | undefined {
  return job.state === 'pending' || job.state === 'running' ? STANDING_JOBS[job.type] : undefined;
}

/** `GET /admin/jobs`: background jobs, newest first (a directory sync among them); never the payload. */
export function JobsScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [state, setState] = useState<AdminJobState | ''>('');
  const selectId = useId();
  const jobs = usePaged<AdminJob>(
    `jobs:${state}`,
    (page) => api.jobs({ ...page, ...(state === '' ? {} : { state }) }),
    100,
  );
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader title={t('jobsTitle')} description={t('jobsHint')} onRefresh={jobs.refresh} />
      {jobs.items.some((job) => standing(job) !== undefined) ? (
        <p className="text-sm text-fg-muted">{t('jobStandingHint')}</p>
      ) : null}
      <div className="flex flex-col gap-1">
        <label htmlFor={selectId} className="text-sm font-semibold">
          {t('colState')}
        </label>
        <select
          id={selectId}
          value={state}
          className="h-(--yk-size-control-md) w-64 rounded-md border border-line-strong bg-surface px-2 text-md"
          onChange={(event) => {
            setState(event.currentTarget.value as AdminJobState | '');
          }}
        >
          <option value="">{t('allStates')}</option>
          {JOB_STATES.map((value) => (
            <option key={value} value={value}>
              {t(`job_${value}`)}
            </option>
          ))}
        </select>
      </div>
      <PagedStatus paged={jobs}>
        <DataTable<AdminJob>
          caption={t('jobsTitle')}
          rows={jobs.items}
          rowKey={(job) => job.id}
          columns={[
            {
              header: t('colType'),
              cell: (job) => (
                <span className="flex flex-wrap items-baseline gap-x-2">
                  <code>{job.type}</code>
                  {standing(job) === undefined ? null : (
                    <span className="rounded-md border border-line px-1 text-xs text-fg-muted">
                      {t('jobStanding')}
                    </span>
                  )}
                </span>
              ),
            },
            { header: t('colState'), cell: (job) => t(`job_${job.state}`) },
            {
              header: t('colAttempts'),
              numeric: true,
              cell: (job) => {
                const kind = standing(job);
                return kind === undefined
                  ? t('attemptsOf', {
                      value: f.number(job.attempts),
                      max: f.number(job.maxAttempts),
                    })
                  : t(kind === 'passes' ? 'jobPasses' : 'jobClaims', {
                      value: f.number(job.attempts),
                    });
              },
            },
            { header: t('colCreated'), cell: (job) => f.time(job.createdAt) },
            { header: t('colRunAt'), cell: (job) => f.time(job.runAt) },
            { header: t('colCompleted'), cell: (job) => f.time(job.completedAt) },
            { header: t('colLastError'), cell: (job) => job.lastError ?? t('none') },
          ]}
        />
      </PagedStatus>
    </section>
  );
}
