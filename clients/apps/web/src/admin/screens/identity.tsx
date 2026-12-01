import type { AdminIdentitySource, AdminSession, DirectoryUser } from '@yanki/core';
import { useState } from 'react';
import { UserPicker } from '../../data/people/UserPicker.tsx';
import { announce, Banner, Button, useT } from '../../ui/index.ts';
import { isYankiApiError } from '@yanki/core';
import { adminProblem, useAdminApi } from '../api.ts';
import { adminMessages } from '../messages.ts';
import {
  AsyncStatus,
  ConfirmAction,
  DataTable,
  ScreenHeader,
  useAdminFormat,
  useAsync,
} from '../parts.tsx';

/**
 * Only an enabled Active Directory source has a directory to synchronise: the server's trigger
 * refuses every other kind and a disabled source with 404 (docs/identity-directory.md "Sync").
 */
function syncable(source: AdminIdentitySource): boolean {
  return source.kind === 'active-directory' && source.enabled;
}

/**
 * `GET /admin/identity-sources` and the directory sync of each (`POST …/{id}/sync`, a queued job:
 * its progress is in the Jobs screen; a sync already pending or running answers with its job).
 * Secrets are never returned; the redacted configuration is shown as the server gives it.
 */
export function IdentitySourcesScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const sources = useAsync(() => api.identitySources(), 'sources');
  const [result, setResult] = useState<{ tone: 'info' | 'danger'; text: string } | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  function sync(source: AdminIdentitySource) {
    setBusy(source.id);
    setResult(null);
    api.syncIdentitySource(source.id).then(
      (answer) => {
        setBusy(null);
        const text = t('syncQueued', { name: source.name, job: answer.jobId });
        setResult({ tone: 'info', text });
        announce(text);
      },
      (error: unknown) => {
        setBusy(null);
        // 404: the source was deleted or disabled since the list was read; the list is read again.
        const gone = isYankiApiError(error) && error.reason === 'http' && error.status === 404;
        const text = gone ? t('syncGone', { name: source.name }) : adminProblem(t, error, true);
        if (gone) sources.reload();
        setResult({ tone: 'danger', text });
        announce(text, 'assertive');
      },
    );
  }

  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('sourcesTitle')}
        description={t('sourcesHint')}
        onRefresh={sources.reload}
      />
      <AsyncStatus loading={sources.loading} error={sources.error} onRetry={sources.reload} />
      {result === null ? null : <Banner tone={result.tone}>{result.text}</Banner>}
      {sources.data === undefined ? null : (
        <DataTable<AdminIdentitySource>
          caption={t('sourcesTitle')}
          rows={sources.data}
          rowKey={(source) => source.id}
          columns={[
            { header: t('colName'), cell: (source) => source.name },
            { header: t('colKind'), cell: (source) => <code>{source.kind}</code> },
            { header: t('colDomain'), cell: (source) => source.homeDomain },
            { header: t('colEnabled'), cell: (source) => f.yesNo(source.enabled) },
            { header: t('colUpdated'), cell: (source) => f.time(source.updatedAt) },
            {
              header: t('colConfig'),
              cell: (source) =>
                source.config === null || source.config === undefined ? (
                  t('none')
                ) : (
                  <details>
                    <summary className="cursor-pointer">{t('showConfig')}</summary>
                    <pre className="max-h-64 max-w-md overflow-auto font-mono text-xs whitespace-pre-wrap">
                      {JSON.stringify(source.config, null, 2)}
                    </pre>
                  </details>
                ),
            },
            {
              header: t('colActions'),
              cell: (source) => (
                <Button
                  size="sm"
                  disabled={busy === source.id || !syncable(source)}
                  title={
                    source.kind !== 'active-directory'
                      ? t('syncNoDirectory')
                      : source.enabled
                        ? undefined
                        : t('syncDisabled')
                  }
                  onClick={() => {
                    sync(source);
                  }}
                >
                  {t('syncNow')}
                </Button>
              ),
            },
          ]}
        />
      )}
    </section>
  );
}

type Ending = { kind: 'one'; session: AdminSession } | { kind: 'all'; count: number };

/**
 * A user's active sessions (`GET /admin/users/{id}/sessions`, newest first) and ending one or all
 * of them: the user's connections drop within a second and the app on that device deletes its
 * local data (K11 (d)).
 */
export function SessionsScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [user, setUser] = useState<readonly DirectoryUser[]>([]);
  const chosen = user.at(0);
  const sessions = useAsync(
    () => (chosen === undefined ? Promise.resolve([]) : api.userSessions(chosen.id)),
    `sessions:${chosen?.id ?? ''}`,
  );
  const [ending, setEnding] = useState<Ending | null>(null);
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('sessionsTitle')}
        description={t('sessionsHint')}
        {...(chosen === undefined ? {} : { onRefresh: sessions.reload })}
      />
      <div className="max-w-md">
        <UserPicker label={t('sessionsUser')} selected={user} onSelectedChange={setUser} single />
      </div>
      {chosen === undefined ? null : (
        <>
          <AsyncStatus
            loading={sessions.loading}
            error={sessions.error}
            onRetry={sessions.reload}
          />
          {sessions.data === undefined ? null : (
            <>
              <div className="flex items-center gap-2">
                <p className="min-w-0 flex-1 text-sm">
                  {t('sessionsCount', {
                    name: chosen.displayName,
                    count: f.number(sessions.data.length),
                  })}
                </p>
                {sessions.data.length > 0 ? (
                  <Button
                    size="sm"
                    variant="danger"
                    onClick={() => {
                      setEnding({ kind: 'all', count: sessions.data?.length ?? 0 });
                    }}
                  >
                    {t('endAllSessions')}
                  </Button>
                ) : null}
              </div>
              <DataTable<AdminSession>
                caption={t('sessionsTitle')}
                rows={sessions.data}
                rowKey={(session) => session.id}
                columns={[
                  { header: t('colIssued'), cell: (session) => f.time(session.issuedAt) },
                  { header: t('colLastSeen'), cell: (session) => f.time(session.lastSeenAt) },
                  { header: t('colExpires'), cell: (session) => f.time(session.expiresAt) },
                  { header: t('colMethod'), cell: (session) => <code>{session.authMethod}</code> },
                  { header: t('colAddress'), cell: (session) => session.ipAddress ?? t('none') },
                  {
                    header: t('colAgent'),
                    cell: (session) => (
                      <span className="line-clamp-2 max-w-xs break-all text-xs">
                        {session.userAgent ?? t('none')}
                      </span>
                    ),
                  },
                  {
                    header: t('colActions'),
                    cell: (session) => (
                      <Button
                        size="sm"
                        onClick={() => {
                          setEnding({ kind: 'one', session });
                        }}
                      >
                        {t('endSession')}
                      </Button>
                    ),
                  },
                ]}
              />
            </>
          )}
        </>
      )}
      {ending === null || chosen === undefined ? null : (
        <ConfirmAction
          open
          onOpenChange={(open) => {
            if (!open) setEnding(null);
          }}
          title={
            ending.kind === 'one'
              ? t('endSessionTitle')
              : t('endAllTitle', { name: chosen.displayName })
          }
          description={
            ending.kind === 'one'
              ? t('endSessionBody', {
                  name: chosen.displayName,
                  issued: f.time(ending.session.issuedAt),
                })
              : t('endAllBody', { name: chosen.displayName, count: f.number(ending.count) })
          }
          confirm={ending.kind === 'one' ? t('endSession') : t('endAllSessions')}
          onConfirm={async () => {
            if (ending.kind === 'one') {
              await api.revokeSession(ending.session.id);
              sessions.reload();
              return t('sessionEnded');
            }
            const answer = await api.revokeUserSessions(chosen.id);
            sessions.reload();
            return t('sessionsEnded', { count: f.number(answer.revoked) });
          }}
        />
      )}
    </section>
  );
}
