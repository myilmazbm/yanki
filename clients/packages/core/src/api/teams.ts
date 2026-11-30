import { notImplementedAsync } from '../notImplemented.js';
import { API_OWNER } from './client.js';
import type { ApiOptions } from './client.js';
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

/** Creates a {@link TeamsApi}. (Stub: every call rejects until `m3-client-model`.) */
export function createTeamsApi(_options: ApiOptions): TeamsApi {
  const stub =
    <T>(name: string) =>
    (): Promise<T> =>
      notImplementedAsync(`TeamsApi.${name}`, API_OWNER);
  return {
    list: stub('list'),
    create: stub('create'),
    get: stub('get'),
    update: stub('update'),
    members: stub('members'),
    addMembers: stub('addMembers'),
    removeMember: stub('removeMember'),
    setRole: stub('setRole'),
    channels: stub('channels'),
    createChannel: stub('createChannel'),
    joinChannel: stub('joinChannel'),
    leaveChannel: stub('leaveChannel'),
    addChannelMembers: stub('addChannelMembers'),
    removeChannelMember: stub('removeChannelMember'),
    setChannelRole: stub('setChannelRole'),
    updateChannel: stub('updateChannel'),
    updateSettings: stub('updateSettings'),
  };
}
