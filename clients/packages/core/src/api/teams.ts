import type { ApiOptions } from './client.js';
import type { components } from './gen/openapi.js';
import { createHttpCaller, segment, withQuery } from './http.js';
import {
  nextCursor,
  parseChannel,
  parseConversation,
  parseIds,
  parseTeam,
  parseTeamRole,
  requireArray,
  requireId,
  requireInt64,
  requireRecord,
} from './parse.js';
import type {
  AddMembersResult,
  Channel,
  ConversationSettings,
  CreateChannelRequest,
  CreatedConversation,
  CreatedTeam,
  CreateTeamRequest,
  Page,
  PageQuery,
  SyncConversation,
  Team,
  TeamMember,
  TeamRole,
  UpdateChannelRequest,
  UpdateTeamRequest,
} from './types.js';

/**
 * The team and channel calls of the HTTP API (docs/protocol.md "HTTP API (M3)", "Takımlar ve
 * kanallar"). No retry and no state, like {@link ChatApi}: a call that returns a sync row does not
 * apply it; `ChatClient` wraps the ones whose result the engine must apply. Every call needs
 * feature level 3: `ChatClient.teamsApi` rejects with `YankiFeatureLevelError` while
 * `ChatState.featureLevel` is below 3 (the core's one gate, docs/m3-plan.md P19 g).
 *
 * Errors: {@link YankiApiError} with the protocol's status and `code` (`404` for a team or channel
 * the caller may not see, `403` for a role that is not enough, `422` for a length or count limit,
 * `429` with `retryAfterMs` for the management or creation bucket).
 */
export interface TeamsApi {
  /** `GET /api/v1/teams`: the caller's teams. */
  list(): Promise<Team[]>;
  /** `POST /api/v1/teams` (`201`, or `200` for the same `requestId`). */
  create(request: CreateTeamRequest): Promise<CreatedTeam>;
  get(teamId: string): Promise<Team>;
  update(teamId: string, request: UpdateTeamRequest): Promise<Team>;
  /** `GET …/members`, paged (`limit` 1–1000). */
  members(teamId: string, page?: PageQuery): Promise<Page<TeamMember>>;
  /** At most 250 ids after de-duplication; resolves with the ids actually added. */
  addMembers(teamId: string, userIds: readonly string[]): Promise<string[]>;
  /** Removes a member, or leaves when `userId` is the caller. */
  removeMember(teamId: string, userId: string): Promise<void>;
  setRole(teamId: string, userId: string, role: TeamRole): Promise<void>;
  /** `GET …/channels`, paged (`limit` 1–200): General first, then by folded title. */
  channels(teamId: string, page?: PageQuery): Promise<Page<Channel>>;
  /** `POST …/channels` (`201`, or `200` for the same `requestId`). */
  createChannel(teamId: string, request: CreateChannelRequest): Promise<CreatedConversation>;
  /** `POST /api/v1/channels/{id}/join`: the caller's sync row of the channel. */
  joinChannel(channelId: string): Promise<SyncConversation>;
  leaveChannel(channelId: string): Promise<void>;
  addChannelMembers(channelId: string, userIds: readonly string[]): Promise<AddMembersResult>;
  removeChannelMember(channelId: string, userId: string): Promise<{ membersRev: bigint }>;
  /** `admin` or `member`; ownership is never handed over by hand. */
  setChannelRole(
    channelId: string,
    userId: string,
    role: 'admin' | 'member',
  ): Promise<{ membersRev: bigint }>;
  updateChannel(channelId: string, request: UpdateChannelRequest): Promise<Channel>;
  /** `PUT /api/v1/conversations/{id}/settings` (any conversation type): the caller's sync row. */
  updateSettings(conversationId: string, settings: ConversationSettings): Promise<SyncConversation>;
}

type Schemas = components['schemas'];

/** Creates a {@link TeamsApi}. */
export function createTeamsApi(options: ApiOptions): TeamsApi {
  const http = createHttpCaller(options);
  const teamPath = (teamId: string): string => `/api/v1/teams/${segment(teamId)}`;
  const channelPath = (channelId: string): string => `/api/v1/channels/${segment(channelId)}`;
  const membersRev = (body: Record<string, unknown>): { membersRev: bigint } => ({
    membersRev: requireInt64(body, 'membersRev'),
  });

  return {
    list: () =>
      http.object('GET', '/api/v1/teams', [200], (body) =>
        requireArray(body, 'teams').map(parseTeam),
      ),

    create: (request) => {
      const wire: Schemas['CreateTeamRequest'] = {
        requestId: request.requestId,
        name: request.name,
        ...(request.description === undefined ? {} : { description: request.description }),
      };
      return http.object(
        'POST',
        '/api/v1/teams',
        [200, 201],
        (body, status) => ({
          created: status === 201,
          team: parseTeam(body.team),
          general: parseConversation(body.general),
        }),
        wire,
      );
    },

    get: (teamId) => http.object('GET', teamPath(teamId), [200], (body) => parseTeam(body.team)),

    update: (teamId, request) => {
      const wire: Schemas['UpdateTeamRequest'] = {
        ...(request.name === undefined ? {} : { name: request.name }),
        ...(request.description === undefined ? {} : { description: request.description }),
      };
      return http.object('PATCH', teamPath(teamId), [200], (body) => parseTeam(body.team), wire);
    },

    members: (teamId, page = {}) =>
      http.object(
        'GET',
        withQuery(`${teamPath(teamId)}/members`, { limit: page.limit, cursor: page.cursor }),
        [200],
        (body) => {
          const items = requireArray(body, 'members').map((raw) => {
            const member = requireRecord(raw, 'a member');
            return { userId: requireId(member, 'userId'), role: parseTeamRole(member.role) };
          });
          const cursor = nextCursor(body);
          return cursor === undefined ? { items } : { items, nextCursor: cursor };
        },
      ),

    addMembers: (teamId, userIds) => {
      const wire: Schemas['AddUsersRequest'] = { userIds: [...userIds] };
      return http.object(
        'POST',
        `${teamPath(teamId)}/members`,
        [200],
        (body) => parseIds(requireArray(body, 'added')),
        wire,
      );
    },

    removeMember: (teamId, userId) =>
      http.none('DELETE', `${teamPath(teamId)}/members/${segment(userId)}`, [200]),

    setRole: (teamId, userId, role) => {
      const wire: Schemas['SetTeamRoleRequest'] = { role };
      return http.none('PUT', `${teamPath(teamId)}/members/${segment(userId)}/role`, [200], wire);
    },

    channels: (teamId, page = {}) =>
      http.object(
        'GET',
        withQuery(`${teamPath(teamId)}/channels`, { limit: page.limit, cursor: page.cursor }),
        [200],
        (body) => {
          const items = requireArray(body, 'channels').map(parseChannel);
          const cursor = nextCursor(body);
          return cursor === undefined ? { items } : { items, nextCursor: cursor };
        },
      ),

    createChannel: (teamId, request) => {
      const wire: Schemas['CreateChannelRequest'] = {
        requestId: request.requestId,
        title: request.title,
        visibility: request.visibility,
        ...(request.topic === undefined ? {} : { topic: request.topic }),
      };
      return http.object(
        'POST',
        `${teamPath(teamId)}/channels`,
        [200, 201],
        (body, status) => ({
          created: status === 201,
          conversation: parseConversation(body.conversation),
        }),
        wire,
      );
    },

    joinChannel: (channelId) =>
      http.object('POST', `${channelPath(channelId)}/join`, [200], (body) =>
        parseConversation(body.conversation),
      ),

    leaveChannel: (channelId) => http.none('POST', `${channelPath(channelId)}/leave`, [200]),

    addChannelMembers: (channelId, userIds) => {
      const wire: Schemas['AddUsersRequest'] = { userIds: [...userIds] };
      return http.object(
        'POST',
        `${channelPath(channelId)}/members`,
        [200],
        (body) => ({
          membersRev: requireInt64(body, 'membersRev'),
          added: parseIds(requireArray(body, 'added')),
        }),
        wire,
      );
    },

    removeChannelMember: (channelId, userId) =>
      http.object(
        'DELETE',
        `${channelPath(channelId)}/members/${segment(userId)}`,
        [200],
        membersRev,
      ),

    setChannelRole: (channelId, userId, role) => {
      const wire: Schemas['SetChannelRoleRequest'] = { role };
      return http.object(
        'PUT',
        `${channelPath(channelId)}/members/${segment(userId)}/role`,
        [200],
        membersRev,
        wire,
      );
    },

    updateChannel: (channelId, request) => {
      const wire: Schemas['UpdateChannelRequest'] = {
        ...(request.title === undefined ? {} : { title: request.title }),
        ...(request.topic === undefined ? {} : { topic: request.topic }),
        ...(request.archived === undefined ? {} : { archived: request.archived }),
      };
      return http.object(
        'PATCH',
        channelPath(channelId),
        [200],
        (body) => parseChannel(body.channel),
        wire,
      );
    },

    updateSettings: (conversationId, settings) => {
      const wire: Schemas['ConversationSettingsRequest'] = {
        ...(settings.muted === undefined ? {} : { muted: settings.muted }),
        ...(settings.notifyLevel === undefined ? {} : { notifyLevel: settings.notifyLevel }),
      };
      return http.object(
        'PUT',
        `/api/v1/conversations/${segment(conversationId)}/settings`,
        [200],
        (body) => parseConversation(body.conversation),
        wire,
      );
    },
  };
}
