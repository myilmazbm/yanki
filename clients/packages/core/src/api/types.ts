import type {
  ChannelVisibility,
  ConversationRole,
  ConversationType,
  NotifyLevel,
  StoredMessage,
  ThreadSummary,
} from '../storage/Storage.js';
import type { components } from './gen/openapi.js';

/**
 * Parsed results of the chat HTTP API (docs/protocol.md "HTTP API (M2)"). The wire shapes are
 * the generated OpenAPI types in `./gen/openapi.ts`; here every `int64` is a `bigint` and every
 * time is epoch milliseconds.
 *
 * A message as it arrived (HTTP page or WebSocket frame): the stored form of
 * `yanki.v1.ChatMessage` plus the root's thread summary, which is not part of the `rev` state and
 * so never stored on {@link StoredMessage}. The single write path merges `thread` into
 * `StoredMessageLocal.threadBase` (P8, higher `lastReplySeq` wins) and stores the rest; it never
 * writes `thread` into the message store.
 */
export interface ChatMessageRecord extends StoredMessage {
  /**
   * M3 (T1, P8): the root's summary. Absent = the source carried none (a reply, an M2 node, a
   * live frame without it); the wire's `{}` is `{replyCount: 0, lastReplySeq: 0n}`.
   */
  thread?: ThreadSummary;
}

/** One row of `GET /api/v1/sync`: a conversation as the caller sees it. */
export interface SyncConversation {
  id: string;
  type: ConversationType;
  role: ConversationRole;
  title?: string;
  dmPeerId?: string;
  lastSeq: bigint;
  lastRev: bigint;
  lastReadSeq: bigint;
  visibleFromSeq: bigint;
  membersRev: bigint;
  lastMessageAt?: number;

  // M3 fields (docs/protocol.md "HTTP API (M3)", the `/sync` row table): absent = the "Yoksa"
  // column's value. `role` is the STORED channel role; the effective one comes from the team.
  teamId?: string;
  visibility?: ChannelVisibility;
  general?: boolean;
  topic?: string;
  archived?: boolean;
  /** JSON number on the wire (32 bit). */
  mentionCount?: number;
  lastEveryoneSeq?: bigint;
  muted?: boolean;
  notifyLevel?: NotifyLevel;
  /** M4 (T16): when the caller's current membership began (epoch ms); absent below level 4. */
  joinedAt?: number;
}

export interface SyncResult {
  /** Every current membership of the caller. A conversation not listed is not the caller's. */
  conversations: SyncConversation[];
  serverTime: number;
  /** The line of history the server serves (opaque); absent from an older server. */
  lineage?: string;
}

/** Query of `GET /api/v1/conversations/{id}/messages`: at most one of the two cursors. */
export interface HistoryQuery {
  beforeSeq?: bigint;
  afterSeq?: bigint;
  /** 1–100; the server's default (50) when absent. */
  limit?: number;
}

/** A history page with its authoritative range: every visible `seq` in `[rangeFrom, rangeTo]` is in it. */
export interface MessagePage {
  /** `seq` ascending; roots carry `thread` when the server sent it. */
  messages: ChatMessageRecord[];
  rangeFrom: bigint;
  rangeTo: bigint;
  hasMore: boolean;
  /** M3: the page's `myReactions` envelope; absent from an M2 node. */
  myReactions?: MyReactionsByMessage;
}

/** A change page with its authoritative `rev` range. */
export interface ChangesPage {
  /** Current state, `rev` ascending. */
  changes: ChatMessageRecord[];
  rangeFromRev: bigint;
  rangeToRev: bigint;
  hasMore: boolean;
  /** M3: the page's `myReactions` envelope; absent from an M2 node. */
  myReactions?: MyReactionsByMessage;
}

export interface ConversationMember {
  userId: string;
  role: ConversationRole;
}

export interface MembersResult {
  membersRev: bigint;
  members: ConversationMember[];
}

/** Result of creating a DM or a group: `created` is `false` for an existing one (`200`). */
export interface CreatedConversation {
  created: boolean;
  conversation: SyncConversation;
}

export interface CreateGroupRequest {
  /** Idempotency key; the same on every retry of one creation. */
  requestId: string;
  memberUserIds: readonly string[];
  title?: string;
}

export interface AddMembersResult {
  membersRev: bigint;
  added: string[];
}

// ---- M3 (docs/protocol.md "HTTP API (M3)" and the sections it names) -----------------------------

/**
 * The `myReactions` envelope of a history, change or thread page: `messageId →` every emoji the
 * caller has on that message (exact at the page's rev), for the page's messages whose summary has
 * an incomplete entry. Messages with a complete summary have no key.
 */
export type MyReactionsByMessage = ReadonlyMap<string, readonly string[]>;

/** Query of a thread page: the same cursors and `limit` (1–100) as a history page. */
export type ThreadQuery = HistoryQuery;

/**
 * `GET …/threads/{rootId}`. The range is authoritative for this root's replies only, and the page
 * moves no watermark ("Thread (T1)").
 */
export interface ThreadPage {
  /**
   * Absent when the root is below the caller's visibility (the app shows a placeholder); when
   * present it carries `thread`.
   */
  root?: ChatMessageRecord;
  /** Replies, `seq` ascending. */
  replies: ChatMessageRecord[];
  rangeFrom: bigint;
  rangeTo: bigint;
  hasMore: boolean;
  myReactions: MyReactionsByMessage;
}

/** `limit` and the opaque `cursor` of the M3 list endpoints ("Sayfalama"). */
export interface PageQuery {
  limit?: number;
  /** The previous page's `nextCursor`; valid for the same endpoint and query only. */
  cursor?: string;
}

/** One page of a list endpoint; `nextCursor` is absent on the last page. */
export interface Page<T> {
  items: T[];
  nextCursor?: string;
}

/** `GET …/messages/{messageId}/reactions?emoji=`: the full user list of one emoji, paged. */
export interface ReactionUsersPage {
  emoji: string;
  userIds: string[];
  nextCursor?: string;
}

/** `GET …/audit?fromSeq&toSeq` ("Kayıp denetimi özeti (T12)"). */
export interface AuditDigest {
  fromSeq: bigint;
  /** `min(toSeq, lastSeq)`. */
  toSeq: bigint;
  /** The conversation's `lastRev` in the same snapshot. */
  lastRev: bigint;
  count: number;
  /** 64 lowercase hex characters. */
  digest: string;
}

/** The caller's role in a team. */
export type TeamRole = 'member' | 'owner';

/** A team as the caller sees it (`GET /api/v1/teams`). */
export interface Team {
  id: string;
  name: string;
  description?: string;
  /** The caller's team role. */
  role: TeamRole;
  generalChannelId: string;
}

export interface TeamMember {
  userId: string;
  role: TeamRole;
}

/**
 * A channel object (`GET …/channels`, `PATCH /channels/{id}`): no field of the caller's
 * membership (cursor, counters, `lastSeq`); a team owner who is not a member sees it too.
 */
export interface Channel {
  id: string;
  teamId: string;
  /** Absent on the General channel only. */
  title?: string;
  topic?: string;
  visibility: ChannelVisibility;
  general: boolean;
  archived: boolean;
  /** The stored owner; absent on a channel left without members. */
  ownerId?: string;
  memberCount: number;
  /** The caller's channel membership. */
  isMember: boolean;
}

export interface CreateTeamRequest {
  /** Idempotency key; the same on every retry of one creation. */
  requestId: string;
  name: string;
  description?: string;
}

/** `POST /api/v1/teams`: `created` is `false` for a retry (`200`). */
export interface CreatedTeam {
  created: boolean;
  team: Team;
  /** The General channel's sync row. */
  general: SyncConversation;
}

/** `PATCH /api/v1/teams/{teamId}`; an empty `description` removes it. */
export interface UpdateTeamRequest {
  name?: string;
  description?: string;
}

export interface CreateChannelRequest {
  /** Idempotency key; the same on every retry of one creation. */
  requestId: string;
  title: string;
  visibility: ChannelVisibility;
  topic?: string;
}

/** `PATCH /api/v1/channels/{id}`; an empty `topic` removes it. Visibility never changes. */
export interface UpdateChannelRequest {
  title?: string;
  topic?: string;
  archived?: boolean;
}

/** `PUT /api/v1/conversations/{id}/settings`. */
export interface ConversationSettings {
  muted?: boolean;
  notifyLevel?: NotifyLevel;
}

/** A user of the directory ("Kullanıcı dizini (T7, K11 b)"). */
export interface DirectoryUser {
  id: string;
  displayName: string;
  /** Absent when the source has none. */
  upn?: string;
  active: boolean;
}

/** `GET /api/v1/search` parameters ("Arama (M3, T10)"). */
export interface SearchQuery {
  /** Plain terms and double-quoted phrases; not a query language. */
  q?: string;
  /** Sender ids (at most 20). */
  from?: readonly string[];
  /** One conversation id. */
  in?: string;
  /** Epoch ms: `after ≤ createdAt`. */
  after?: number;
  /** Epoch ms: `createdAt < before`. */
  before?: number;
  /** M4: `file`, only messages with files. */
  has?: 'file';
  /** 1–50; the server's default (20) when absent. */
  limit?: number;
  cursor?: string;
}

/** A `[start, end)` range in UTF-16 units of a snippet. */
export interface SearchHighlight {
  start: number;
  end: number;
}

export interface SearchResult {
  messageId: string;
  conversationId: string;
  seq: bigint;
  senderId: string;
  createdAt: number;
  /** Present on replies only. */
  parentId?: string;
  /** Plain text from the index; never rendered as Markdown. Empty for a file without a caption. */
  snippet: string;
  highlights: SearchHighlight[];
  /** M4: the message's files in position order; absent when it has none. */
  attachments?: SearchResultFile[];
}

/** M4: one file of a search result (no scan state: the timeline shows it). */
export interface SearchResultFile {
  name: string;
  mediaType: string;
  size: bigint;
  /** `[start, end)` ranges in UTF-16 units of `name` that matched the query. */
  highlights: SearchHighlight[];
}

export interface SearchPage {
  /** In the server's order (newest first). */
  results: SearchResult[];
  nextCursor?: string;
}

/**
 * The closed set of client error kinds (`POST /api/v1/client-errors`; the server's
 * `ClientErrorKinds`).
 */
export type ClientErrorKind =
  | 'unhandled'
  | 'ws_close'
  | 'operation_failed'
  | 'audit_mismatch'
  | 'audit_completed'
  | 'csp_violation'
  | 'chunk_load';

/** The counts of a finished loss audit (T12, P17 c). */
export interface AuditCompletion {
  conversationsChecked: number;
  mismatches: number;
  failedOperations: number;
}

/**
 * One client error report. Nothing a user wrote, no name and no token goes in here: `message`
 * and `context` are technical (ids, seqs, codes); the server scrubs again.
 */
export interface ClientErrorReport {
  kind: ClientErrorKind;
  message: string;
  /** The client's clock, epoch ms. */
  occurredAt: number;
  platform?: Schemas['DevicePlatform'];
  appVersion?: string;
  stack?: string;
  context?: Readonly<Record<string, unknown>>;
  /** Required with `audit_completed`, refused with every other kind. */
  audit?: AuditCompletion;
}

// Admin panel data (wave 2): the wire shapes as generated, unparsed (times are RFC 3339 strings,
// `int64` values decimal strings). Not sync state (T14).
type Schemas = components['schemas'];
export type AdminNode = Schemas['AdminNodeDto'];
export type AdminSearchNode = Schemas['AdminSearchNodeDto'];
export type AdminMetricRow = Schemas['AdminMetricRowDto'];
export type AdminClientError = Schemas['AdminClientErrorDto'];
export type AdminLossAudit = Schemas['AdminLossAuditResponse'];
export type AdminLossAuditRow = Schemas['AdminLossAuditRowDto'];
export type AdminAuditLogEntry = Schemas['AdminAuditLogDto'];
export type AdminJob = Schemas['AdminJobDto'];
export type AdminJobState = Schemas['JobState'];
export type AdminTeam = Schemas['AdminTeamDto'];
// Identity sources and sessions (K10: part of admin panel v1; routes of M1, docs/admin-api.md).
export type AdminIdentitySource = Schemas['IdentitySourceResponse'];
export type AdminCreateIdentitySource = Schemas['CreateIdentitySourceRequest'];
export type AdminUpdateIdentitySource = Schemas['UpdateIdentitySourceRequest'];
export type AdminSyncRequested = Schemas['SyncRequestedResponse'];
export type AdminSession = Schemas['SessionResponse'];
export type AdminSessionsRevoked = Schemas['SessionsRevokedResponse'];

/** A time window of an admin read, epoch ms. */
export interface AdminTimeRange {
  from?: number;
  to?: number;
}
