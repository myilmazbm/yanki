import { useMemo } from 'react';
import { useUserName } from '../../data/index.ts';
import { usePaged } from '../../data/paged.ts';
import { useServices } from '../../platform/services.tsx';
import { useT } from '../../ui/index.ts';
import { createMediaApi } from '../media-api.ts';
import type { LiveCall, MediaNode } from '../media-api.ts';
import { adminMessages } from '../messages.ts';
import type { AdminTranslate } from '../messages.ts';
import {
  AsyncStatus,
  DataTable,
  PagedStatus,
  ScreenHeader,
  useAdminFormat,
  useAsync,
} from '../parts.tsx';
import { UserCell } from './records.tsx';

function useMediaApi() {
  const services = useServices();
  return useMemo(() => createMediaApi(services), [services]);
}

const FAILURE_KEYS: Record<
  string,
  | 'mediaFailure_unreachable'
  | 'mediaFailure_key_refused'
  | 'mediaFailure_key_missing'
  | 'mediaFailure_server_error'
  | 'mediaFailure_not_livekit'
> = {
  unreachable: 'mediaFailure_unreachable',
  key_refused: 'mediaFailure_key_refused',
  key_missing: 'mediaFailure_key_missing',
  server_error: 'mediaFailure_server_error',
  not_livekit: 'mediaFailure_not_livekit',
};

/**
 * A node's health in words: what the answering server's last probe found, never more. A node
 * that is not healthy says why, from the closed reason of its last failed probe; a reason this
 * panel does not know (a newer server) is said as a failed probe.
 */
function health(t: AdminTranslate, node: MediaNode): string {
  if (node.healthy) return t('mediaHealthy');
  if (node.checkedAt === undefined || node.checkedAt === null) return t('mediaNotProbed');
  const reason = typeof node.failure === 'string' ? FAILURE_KEYS[node.failure] : undefined;
  return reason === undefined ? t('mediaUnhealthy') : t(reason);
}

/**
 * `GET /admin/media/nodes`: every configured media node by name, healthy or not by this server's
 * last probe (behind a load balancer another server may have probed differently; the screen says
 * so), with the live calls placed on it and their seated people from the records. A node that is
 * not healthy says why, from the reason the answer carries (P47 b).
 */
export function MediaNodesScreen() {
  const t = useT(adminMessages);
  const media = useMediaApi();
  const f = useAdminFormat();
  const nodes = useAsync(() => media.nodes(), 'mediaNodes');
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('mediaNodesTitle')}
        description={t('mediaNodesHint')}
        onRefresh={nodes.reload}
      />
      <AsyncStatus loading={nodes.loading} error={nodes.error} onRetry={nodes.reload} />
      {nodes.data === undefined ? null : nodes.data.length === 0 ? (
        <p className="text-sm text-fg-muted">{t('mediaNoNodes')}</p>
      ) : (
        <>
          <DataTable<MediaNode>
            caption={t('mediaNodesTitle')}
            rows={nodes.data}
            rowKey={(node) => node.name}
            columns={[
              { header: t('colNode'), cell: (node) => <code>{node.name}</code> },
              {
                header: t('colHealth'),
                cell: (node) => (
                  <span className={node.healthy ? undefined : 'font-semibold text-danger-fg'}>
                    {health(t, node)}
                  </span>
                ),
              },
              { header: t('colChecked'), cell: (node) => f.time(node.checkedAt) },
              { header: t('colLiveCalls'), numeric: true, cell: (node) => f.number(node.rooms) },
              {
                header: t('colSeated'),
                numeric: true,
                cell: (node) => f.number(node.participants),
              },
            ]}
          />
          {nodes.data.some((node) => !node.healthy) ? (
            <p className="text-sm text-fg-muted">{t('mediaUnhealthyNote')}</p>
          ) : null}
        </>
      )}
    </section>
  );
}

const KIND_KEYS: Record<string, 'callKind_direct' | 'callKind_group' | 'callKind_meeting'> = {
  CALL_KIND_DIRECT: 'callKind_direct',
  CALL_KIND_GROUP: 'callKind_group',
  CALL_KIND_MEETING: 'callKind_meeting',
};

const SEAT_KEYS: Record<
  string,
  'seat_ringing' | 'seat_joined' | 'seat_left' | 'seat_declined' | 'seat_missed' | 'seat_removed'
> = {
  CALL_PARTICIPANT_STATE_RINGING: 'seat_ringing',
  CALL_PARTICIPANT_STATE_JOINED: 'seat_joined',
  CALL_PARTICIPANT_STATE_LEFT: 'seat_left',
  CALL_PARTICIPANT_STATE_DECLINED: 'seat_declined',
  CALL_PARTICIPANT_STATE_MISSED: 'seat_missed',
  CALL_PARTICIPANT_STATE_REMOVED: 'seat_removed',
};

const ROLE_KEYS: Record<string, 'callRole_host' | 'callRole_cohost' | 'callRole_viewer'> = {
  host: 'callRole_host',
  cohost: 'callRole_cohost',
  viewer: 'callRole_viewer',
};

/** Who removed a person, by name as the other names are resolved (P47 b). */
function RemovedBy({ userId }: { readonly userId: string }) {
  const t = useT(adminMessages);
  const name = useUserName(userId);
  return <span className="text-fg-muted">{t('seatRemovedBy', { name })}</span>;
}

/**
 * `GET /admin/media/calls`: the live calls, newest first, paged as the endpoint pages: kind,
 * state, since when, the people by name with their state and role, the conversation, the media
 * node. A call placed on a node that is not among the configured ones is marked: the server leaves
 * such a call alone (P45) and this list is where an operator finds it. Read-only.
 */
export function LiveCallsScreen() {
  const t = useT(adminMessages);
  const media = useMediaApi();
  const f = useAdminFormat();
  const nodes = useAsync(() => media.nodes(), 'mediaNodes');
  const calls = usePaged<LiveCall>('liveCalls', (page) => media.calls(page), 50);
  const configured = nodes.data === undefined ? null : new Set(nodes.data.map((n) => n.name));
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader
        title={t('liveCallsTitle')}
        description={t('liveCallsHint')}
        onRefresh={() => {
          nodes.reload();
          calls.refresh();
        }}
      />
      {nodes.error === undefined ? null : (
        // Without the configured names no call can be marked: say so instead of showing none.
        <p className="text-sm text-fg-muted">{t('liveCallsNodesUnread')}</p>
      )}
      <PagedStatus paged={calls}>
        {calls.status === 'ready' && calls.items.length === 0 ? (
          <p className="text-sm text-fg-muted">{t('liveCallsNone')}</p>
        ) : (
          <DataTable<LiveCall>
            caption={t('liveCallsTitle')}
            rows={calls.items}
            rowKey={(call) => call.id}
            columns={[
              {
                header: t('colKind'),
                cell: (call) => {
                  const kind = KIND_KEYS[call.kind];
                  return kind === undefined ? call.kind : t(kind);
                },
              },
              {
                header: t('colState'),
                cell: (call) =>
                  t(call.state === 'CALL_STATE_RINGING' ? 'callState_ringing' : 'callState_active'),
              },
              { header: t('colSince'), cell: (call) => f.time(call.startedAt) },
              {
                header: t('colPeople'),
                cell: (call) => (
                  <ul className="flex flex-col gap-1">
                    {call.participants.map((person) => {
                      const seat = SEAT_KEYS[person.state];
                      const role = ROLE_KEYS[person.role];
                      return (
                        <li key={person.userId} className="flex flex-wrap items-baseline gap-x-2">
                          <UserCell userId={person.userId} />
                          <span className="text-fg-muted">
                            {seat === undefined ? person.state : t(seat)}
                            {role === undefined ? null : ` · ${t(role)}`}
                          </span>
                          {person.state === 'CALL_PARTICIPANT_STATE_REMOVED' &&
                          typeof person.removedBy === 'string' ? (
                            <RemovedBy userId={person.removedBy} />
                          ) : null}
                        </li>
                      );
                    })}
                  </ul>
                ),
              },
              {
                header: t('colConversation'),
                cell: (call) =>
                  call.conversationId === undefined || call.conversationId === null ? (
                    t('linkMeeting')
                  ) : (
                    <code className="text-xs">{call.conversationId}</code>
                  ),
              },
              {
                header: t('colMediaNode'),
                cell: (call) =>
                  call.node === undefined || call.node === null ? (
                    t('notPlaced')
                  ) : (
                    <span className="flex flex-col">
                      <code>{call.node}</code>
                      {configured !== null && !configured.has(call.node) ? (
                        <span className="text-xs font-semibold text-danger-fg">
                          {t('nodeNotConfigured')}
                        </span>
                      ) : null}
                    </span>
                  ),
              },
            ]}
          />
        )}
      </PagedStatus>
    </section>
  );
}

/**
 * `GET /admin/push`: whether push is on in this server's settings, how the inner servers send
 * (directly or through the relay), and how many devices and web push subscriptions are
 * registered. Where push is off it says so and shows no numbers. Whether push works (the contact,
 * the key, the relay) is `yanki doctor`'s, and the screen says that too.
 */
export function PushScreen() {
  const t = useT(adminMessages);
  const media = useMediaApi();
  const f = useAdminFormat();
  const push = useAsync(() => media.push(), 'push');
  const state = push.data;
  return (
    <section className="flex flex-col gap-3">
      <ScreenHeader title={t('pushTitle')} description={t('pushHint')} onRefresh={push.reload} />
      <AsyncStatus loading={push.loading} error={push.error} onRetry={push.reload} />
      {state === undefined ? null : !state.enabled ? (
        <p className="text-md">{t('pushOff')}</p>
      ) : (
        <div className="flex flex-col gap-2">
          <p className="text-md">{t(state.direct ? 'pushOnDirect' : 'pushOnRelay')}</p>
          <dl className="flex flex-col gap-1 text-sm">
            <div className="flex gap-2">
              <dt className="text-fg-muted">{t('pushDevices')}</dt>
              <dd className="tabular-nums">{f.number(state.devices)}</dd>
            </div>
            <div className="flex gap-2">
              <dt className="text-fg-muted">{t('pushSubscriptions')}</dt>
              <dd className="tabular-nums">{f.number(state.subscriptions)}</dd>
            </div>
          </dl>
          <p className="text-sm text-fg-muted">{t('pushDoctor')}</p>
        </div>
      )}
    </section>
  );
}
