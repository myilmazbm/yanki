import { notImplementedAsync } from '../notImplemented.js';
import { API_OWNER } from './client.js';
import type { ApiOptions } from './client.js';
import type {
  AdminAuditLogEntry,
  AdminClientError,
  AdminCreateIdentitySource,
  AdminIdentitySource,
  AdminJob,
  AdminJobState,
  AdminLossAudit,
  AdminMetricRow,
  AdminNode,
  AdminSearchNode,
  AdminSession,
  AdminSessionsRevoked,
  AdminSyncRequested,
  AdminTeam,
  AdminTimeRange,
  AdminUpdateIdentitySource,
  Channel,
  Page,
  PageQuery,
} from './types.js';

/**
 * The admin panel's calls (`docs/admin-api.md`; every route needs `org_admin`, `403` otherwise).
 * Reads return the generated wire shapes ({@link AdminNode} …); the moderation calls change data
 * and are written to the audit log by the server. Not sync state (T14).
 */
export interface AdminApi {
  nodes(): Promise<AdminNode[]>;
  searchStatus(): Promise<AdminSearchNode[]>;
  /** `GET /api/v1/admin/metrics?name&from&to&limit` (`metrics_1m` rows of one series). */
  metrics(name: string, range: AdminTimeRange, limit?: number): Promise<AdminMetricRow[]>;
  metricNames(range: AdminTimeRange): Promise<string[]>;
  clientErrors(
    query: AdminTimeRange & PageQuery & { kind?: string },
  ): Promise<Page<AdminClientError>>;
  /** `day`: a UTC day `YYYY-MM-DD`; the server's today when absent. */
  lossAudit(day?: string): Promise<AdminLossAudit>;
  auditLog(
    query: PageQuery & { action?: string; targetType?: string; targetId?: string },
  ): Promise<Page<AdminAuditLogEntry>>;
  jobs(query: PageQuery & { state?: AdminJobState }): Promise<Page<AdminJob>>;
  teams(page?: PageQuery): Promise<Page<AdminTeam>>;
  teamChannels(teamId: string, page?: PageQuery): Promise<Page<Channel>>;
  setChannelArchived(channelId: string, archived: boolean): Promise<void>;
  removeChannelMember(channelId: string, userId: string): Promise<void>;
  removeTeamMember(teamId: string, userId: string): Promise<void>;
  assignTeamOwner(teamId: string, userId: string): Promise<void>;
  /** The organisation administrator's removal (K11 (a)): the same result as a moderator delete. */
  removeMessage(conversationId: string, messageId: string): Promise<{ rev: bigint }>;

  // Identity sources and sessions (K10; the M1 routes, docs/admin-api.md). Secrets are write-only.
  /** `GET /api/v1/admin/identity-sources`. */
  identitySources(): Promise<AdminIdentitySource[]>;
  /** `GET /api/v1/admin/identity-sources/{id}`. */
  identitySource(id: string): Promise<AdminIdentitySource>;
  /** `POST /api/v1/admin/identity-sources` (`201`). */
  createIdentitySource(request: AdminCreateIdentitySource): Promise<AdminIdentitySource>;
  /** `PUT /api/v1/admin/identity-sources/{id}`; kind and home domain cannot change. */
  updateIdentitySource(
    id: string,
    request: AdminUpdateIdentitySource,
  ): Promise<AdminIdentitySource>;
  /** `DELETE /api/v1/admin/identity-sources/{id}` (`204`). */
  deleteIdentitySource(id: string): Promise<void>;
  /** `POST /api/v1/admin/identity-sources/{id}/sync` (`202`): a directory sync is queued. */
  syncIdentitySource(id: string): Promise<AdminSyncRequested>;
  /** `GET /api/v1/admin/users/{userId}/sessions`. */
  userSessions(userId: string): Promise<AdminSession[]>;
  /** `DELETE /api/v1/admin/users/{userId}/sessions`: every session of the user. */
  revokeUserSessions(userId: string): Promise<AdminSessionsRevoked>;
  /** `DELETE /api/v1/admin/sessions/{sessionId}` (`204`). */
  revokeSession(sessionId: string): Promise<void>;
}

/** Creates an {@link AdminApi}. (Stub: every call rejects until `m3-client-model`.) */
export function createAdminApi(_options: ApiOptions): AdminApi {
  const stub =
    <T>(name: string) =>
    (): Promise<T> =>
      notImplementedAsync(`AdminApi.${name}`, API_OWNER);
  return {
    nodes: stub('nodes'),
    searchStatus: stub('searchStatus'),
    metrics: stub('metrics'),
    metricNames: stub('metricNames'),
    clientErrors: stub('clientErrors'),
    lossAudit: stub('lossAudit'),
    auditLog: stub('auditLog'),
    jobs: stub('jobs'),
    teams: stub('teams'),
    teamChannels: stub('teamChannels'),
    setChannelArchived: stub('setChannelArchived'),
    removeChannelMember: stub('removeChannelMember'),
    removeTeamMember: stub('removeTeamMember'),
    assignTeamOwner: stub('assignTeamOwner'),
    removeMessage: stub('removeMessage'),
    identitySources: stub('identitySources'),
    identitySource: stub('identitySource'),
    createIdentitySource: stub('createIdentitySource'),
    updateIdentitySource: stub('updateIdentitySource'),
    deleteIdentitySource: stub('deleteIdentitySource'),
    syncIdentitySource: stub('syncIdentitySource'),
    userSessions: stub('userSessions'),
    revokeUserSessions: stub('revokeUserSessions'),
    revokeSession: stub('revokeSession'),
  };
}
