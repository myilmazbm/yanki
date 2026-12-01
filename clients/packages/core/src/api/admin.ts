import type { ApiOptions } from './client.js';
import type { components } from './gen/openapi.js';
import { createHttpCaller, segment, withQuery } from './http.js';
import {
  BodyError,
  nextCursor,
  parseChannel,
  parseRole,
  requireArray,
  requireId,
  requireInt64,
  requireRecord,
} from './parse.js';
import type {
  AdminAuditLogEntry,
  AdminClientError,
  AdminCreateIdentitySource,
  AdminIdentitySource,
  AdminJob,
  AdminJobState,
  AdminLossAudit,
  AdminLossAuditRow,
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
  ConversationMember,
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
  /**
   * `day`: a UTC day `YYYY-MM-DD`; when absent, the cursor's day, or the server's today without a
   * cursor. One page of the day's rows (by session id); `nextCursor` on the answer reads the next
   * page of the same day, with or without `day`.
   */
  lossAudit(day?: string, page?: PageQuery): Promise<AdminLossAudit>;
  auditLog(
    query: PageQuery & { action?: string; targetType?: string; targetId?: string },
  ): Promise<Page<AdminAuditLogEntry>>;
  jobs(query: PageQuery & { state?: AdminJobState }): Promise<Page<AdminJob>>;
  teams(page?: PageQuery): Promise<Page<AdminTeam>>;
  teamChannels(teamId: string, page?: PageQuery): Promise<Page<Channel>>;
  /**
   * `GET /api/v1/admin/teams/{teamId}/members`: the team's members (`role` the team role, `owner`
   * or `member`) or, with `channelId`, one public channel's (the stored channel role). A private
   * channel's list is closed to the administrator (`403`); the order is the canonical user id.
   */
  members(
    teamId: string,
    query?: PageQuery & { channelId?: string },
  ): Promise<Page<ConversationMember>>;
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

type Schemas = components['schemas'];

/**
 * Creates an {@link AdminApi}. The reads hand back the generated wire shapes after checking the
 * envelope (the list is a list, each item an object); their fields are the panel's to format.
 * `int64` values stay decimal strings there, times RFC 3339 strings. The moderation results that
 * the core itself reads (`removeMessage`'s `rev`) and the channel objects are parsed.
 */
export function createAdminApi(options: ApiOptions): AdminApi {
  const http = createHttpCaller(options);
  const iso = (ms: number | undefined): string | undefined =>
    ms === undefined ? undefined : new Date(ms).toISOString();
  /** The list under `name`, each item an object, as the generated type. */
  const list =
    <T>(name: string) =>
    (body: Record<string, unknown>): T[] =>
      requireArray(body, name).map((item) => requireRecord(item, name) as T);
  const page =
    <T>(name: string) =>
    (body: Record<string, unknown>): Page<T> => {
      const items = list<T>(name)(body);
      const cursor = nextCursor(body);
      return cursor === undefined ? { items } : { items, nextCursor: cursor };
    };
  const bare = <T>(body: unknown[]): T[] => body.map((item) => requireRecord(item, 'an item') as T);
  const sourcePath = (id: string): string => `/api/v1/admin/identity-sources/${segment(id)}`;

  return {
    nodes: () => http.object('GET', '/api/v1/admin/nodes', [200], list<AdminNode>('nodes')),

    searchStatus: () =>
      http.object('GET', '/api/v1/admin/search/status', [200], list<AdminSearchNode>('nodes')),

    metrics: (name, range, limit) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/metrics', {
          name,
          from: iso(range.from),
          to: iso(range.to),
          limit,
        }),
        [200],
        list<AdminMetricRow>('rows'),
      ),

    metricNames: (range) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/metrics/names', { from: iso(range.from), to: iso(range.to) }),
        [200],
        (body) =>
          requireArray(body, 'names').map((name) => {
            if (typeof name !== 'string') throw new BodyError('a metric name is not a string');
            return name;
          }),
      ),

    clientErrors: (query) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/client-errors', {
          kind: query.kind,
          from: iso(query.from),
          to: iso(query.to),
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        page<AdminClientError>('errors'),
      ),

    lossAudit: (day, query = {}) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/loss-audit', {
          day,
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        (body) => {
          list<AdminLossAuditRow>('rows')(body);
          return body as AdminLossAudit;
        },
      ),

    auditLog: (query) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/audit-log', {
          action: query.action,
          targetType: query.targetType,
          targetId: query.targetId,
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        page<AdminAuditLogEntry>('rows'),
      ),

    jobs: (query) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/jobs', {
          state: query.state ?? undefined,
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        page<AdminJob>('jobs'),
      ),

    teams: (query = {}) =>
      http.object(
        'GET',
        withQuery('/api/v1/admin/teams', { limit: query.limit, cursor: query.cursor }),
        [200],
        page<AdminTeam>('teams'),
      ),

    teamChannels: (teamId, query = {}) =>
      http.object(
        'GET',
        withQuery(`/api/v1/admin/teams/${segment(teamId)}/channels`, {
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        (body): Page<Channel> => {
          const items = requireArray(body, 'channels').map(parseChannel);
          const cursor = nextCursor(body);
          return cursor === undefined ? { items } : { items, nextCursor: cursor };
        },
      ),

    members: (teamId, query = {}) =>
      http.object(
        'GET',
        withQuery(`/api/v1/admin/teams/${segment(teamId)}/members`, {
          channelId: query.channelId,
          limit: query.limit,
          cursor: query.cursor,
        }),
        [200],
        (body): Page<ConversationMember> => {
          const items = requireArray(body, 'members').map((raw): ConversationMember => {
            const member = requireRecord(raw, 'a member');
            return { userId: requireId(member, 'userId'), role: parseRole(member.role) };
          });
          const cursor = nextCursor(body);
          return cursor === undefined ? { items } : { items, nextCursor: cursor };
        },
      ),

    setChannelArchived: (channelId, archived) => {
      const wire: Schemas['AdminSetArchivedRequest'] = { archived };
      return http.none('PUT', `/api/v1/admin/channels/${segment(channelId)}/archived`, [200], wire);
    },

    removeChannelMember: (channelId, userId) =>
      http.none(
        'DELETE',
        `/api/v1/admin/channels/${segment(channelId)}/members/${segment(userId)}`,
        [200],
      ),

    removeTeamMember: (teamId, userId) =>
      http.none(
        'DELETE',
        `/api/v1/admin/teams/${segment(teamId)}/members/${segment(userId)}`,
        [200],
      ),

    assignTeamOwner: (teamId, userId) => {
      const wire: Schemas['AdminAssignOwnerRequest'] = { userId };
      return http.none('PUT', `/api/v1/admin/teams/${segment(teamId)}/owner`, [200], wire);
    },

    removeMessage: (conversationId, messageId) =>
      http.object(
        'DELETE',
        `/api/v1/admin/conversations/${segment(conversationId)}/messages/${segment(messageId)}`,
        [200],
        (body) => ({ rev: requireInt64(body, 'rev') }),
      ),

    identitySources: () =>
      http.array('GET', '/api/v1/admin/identity-sources', [200], bare<AdminIdentitySource>),

    identitySource: (id) =>
      http.object('GET', sourcePath(id), [200], (body) => body as AdminIdentitySource),

    createIdentitySource: (request) =>
      http.object(
        'POST',
        '/api/v1/admin/identity-sources',
        [201],
        (body) => body as AdminIdentitySource,
        request,
      ),

    updateIdentitySource: (id, request) =>
      http.object('PUT', sourcePath(id), [200], (body) => body as AdminIdentitySource, request),

    deleteIdentitySource: (id) => http.none('DELETE', sourcePath(id), [204]),

    syncIdentitySource: (id) =>
      http.object('POST', `${sourcePath(id)}/sync`, [202], (body) => body as AdminSyncRequested),

    userSessions: (userId) =>
      http.array(
        'GET',
        `/api/v1/admin/users/${segment(userId)}/sessions`,
        [200],
        bare<AdminSession>,
      ),

    revokeUserSessions: (userId) =>
      http.object(
        'DELETE',
        `/api/v1/admin/users/${segment(userId)}/sessions`,
        [200],
        (body) => body as AdminSessionsRevoked,
      ),

    revokeSession: (sessionId) =>
      http.none('DELETE', `/api/v1/admin/sessions/${segment(sessionId)}`, [204]),
  };
}
