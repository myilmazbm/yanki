/**
 * `@yanki/core` — the platform-agnostic Yanki client.
 *
 * Everything here runs unchanged on the React web app, the Tauri desktop shell and React
 * Native: there is no DOM, no Node built-in and no UI framework anywhere in this package.
 * Host specifics arrive through injected seams ({@link WebSocketFactory}, {@link TimerHost},
 * {@link Storage}, {@link Platform}).
 *
 * @see docs/client-core.md
 * @see docs/protocol.md — the normative behaviour this package implements.
 */

// Realtime client
export { createWsClient } from './ws/client.js';
export type {
  Ack,
  ClientDescriptor,
  ClientPlatform,
  ReconnectReason,
  ReconnectScheduled,
  RequestOptions,
  ResumeCursors,
  WsClient,
  WsClientEvents,
  WsClientOptions,
  WsClientState,
} from './ws/types.js';

// The chat client: sync engine (single write path), outbox, store, HTTP API
export { createChatClient } from './sync/chat.js';
export type {
  AroundDirection,
  AroundLoad,
  ChatClient,
  ChatClientEvents,
  ChatClientOptions,
  NewChannel,
  ThreadLoad,
} from './sync/chat.js';
export {
  CLIENT_FEATURE_LEVEL,
  effectiveFeatureLevel,
  FEATURE_LEVEL_M3,
  gateFeatureLevel,
  isYankiFeatureLevelError,
  YankiFeatureLevelError,
} from './sync/featureLevel.js';
export { auditDigest, auditDigestText, DEFAULT_LOSS_AUDIT_BUDGET } from './sync/lossAudit.js';
export type {
  AuditDigestRow,
  LossAuditBudget,
  LossAuditOptions,
  LossAuditResult,
} from './sync/lossAudit.js';
export { DEFAULT_SYNC_TUNING, SyncEngine } from './sync/engine.js';
export type {
  AroundResult,
  PresenceChange,
  SyncChange,
  SyncEngineEvents,
  SyncEngineOptions,
  SyncTuning,
} from './sync/engine.js';
export { Outbox } from './outbox/outbox.js';
export type { OutboxEvents, OutboxOptions, QueueLimits } from './outbox/outbox.js';
export {
  DEFAULT_MESSAGE_LIMITS,
  DEFAULT_SEND_LIMITS,
  isYankiSendError,
  messageLimitsFrom,
  YankiSendError,
} from './outbox/validate.js';
export type { MessageLimits, SendLimits, YankiSendErrorReason } from './outbox/validate.js';
export type {
  MessageRef,
  OperationFailure,
  OperationKind,
  SendExtras,
} from './outbox/operations.js';
export { isM3Send } from './outbox/operations.js';
export { createChatStore } from './store/store.js';
export type {
  ActivityView,
  ChatState,
  ChatStore,
  ChatStoreOptions,
  ConversationView,
  MessageView,
  TimelineItem,
  MyReactionState,
  TeamView,
} from './store/store.js';
export { createChatApi } from './api/client.js';
export type { ApiOptions, ChatApi, ChatApiOptions } from './api/client.js';
export { createTeamsApi } from './api/teams.js';
export type { TeamsApi } from './api/teams.js';
export { createDirectoryApi } from './api/directory.js';
export type { DirectoryApi } from './api/directory.js';
export { createSearchApi, parseSearchInput } from './api/search.js';
export type {
  ParsedSearchInput,
  SearchApi,
  SearchFilterName,
  SearchInputResolvers,
} from './api/search.js';
export { createOpsApi } from './api/ops.js';
export type { OpsApi } from './api/ops.js';
export { createAdminApi } from './api/admin.js';
export type { AdminApi } from './api/admin.js';
export { foldName } from './text/foldName.js';
export { STANDARD_EMOJI, isStandardEmoji } from './text/emoji.js';
export { isYankiApiError, YankiApiError } from './api/errors.js';
// The kind of a message this client does not know: show it as "unsupported" in its place.
export { UNKNOWN_MESSAGE_KIND } from './api/message.js';
export type { ChatProblemCode, YankiApiErrorInit, YankiApiErrorReason } from './api/errors.js';
export type {
  AddMembersResult,
  AdminAuditLogEntry,
  AdminClientError,
  AdminJob,
  AdminJobState,
  AdminLossAudit,
  AdminLossAuditRow,
  AdminMetricRow,
  AdminNode,
  AdminSearchNode,
  AdminTeam,
  AdminTimeRange,
  AdminIdentitySource,
  AdminCreateIdentitySource,
  AdminUpdateIdentitySource,
  AdminSyncRequested,
  AdminSession,
  AdminSessionsRevoked,
  AuditCompletion,
  AuditDigest,
  ChangesPage,
  Channel,
  ChatMessageRecord,
  ClientErrorKind,
  ClientErrorReport,
  ConversationMember,
  ConversationSettings,
  CreateChannelRequest,
  CreatedConversation,
  CreatedTeam,
  CreateGroupRequest,
  CreateTeamRequest,
  DirectoryUser,
  HistoryQuery,
  MembersResult,
  MessagePage,
  MyReactionsByMessage,
  Page,
  PageQuery,
  ReactionUsersPage,
  SearchHighlight,
  SearchPage,
  SearchQuery,
  SearchResult,
  SearchResultFile,
  SyncConversation,
  SyncResult,
  Team,
  TeamMember,
  TeamRole,
  ThreadPage,
  ThreadQuery,
  UpdateChannelRequest,
  UpdateTeamRequest,
} from './api/types.js';

// HTTP sign-in, session and sign-out
export { createAuthClient, DEFAULT_SESSION_KEY, SESSION_DELIVERY_HEADER } from './auth/client.js';
export type { AuthClient, AuthClientOptions } from './auth/client.js';
export { isYankiAuthError, YankiAuthError } from './auth/errors.js';
export type { YankiAuthErrorInit, YankiAuthErrorReason } from './auth/errors.js';
export type { HttpFetch, HttpRequestInitLike, HttpResponseLike } from './auth/http.js';
export type {
  CurrentSessionResponse,
  LdapSignInRequest,
  ProblemDetails,
  SessionCheck,
  SessionDelivery,
  SessionEndReason,
  SignedInSession,
  SignInResponse,
} from './auth/types.js';

// Transport seam
export {
  defaultWebSocketFactory,
  WS_CLOSED,
  WS_CLOSING,
  WS_CONNECTING,
  WS_OPEN,
} from './ws/WebSocketLike.js';
export type {
  WebSocketCloseEventLike,
  WebSocketFactory,
  WebSocketLike,
  WebSocketMessageEventLike,
} from './ws/WebSocketLike.js';

// Wire codec
export { clientFrame, decodeServerFrame, encodeClientFrame } from './ws/codec.js';
export type { ClientFrameBody, ServerFrameBody } from './ws/codec.js';

// Reconnect + de-duplication primitives
export { backoffDelayMs, DEFAULT_BACKOFF } from './ws/backoff.js';
export type { BackoffOptions } from './ws/backoff.js';
export { createFrameDeduper } from './ws/dedupe.js';
export type { DedupeKeyable, FrameDeduper } from './ws/dedupe.js';

// Errors and events
export { isYankiWsError, YankiWsError } from './errors.js';
export type { YankiWsErrorInit, YankiWsErrorReason } from './errors.js';
export { isYankiNotImplementedError, YankiNotImplementedError } from './notImplemented.js';
export { createEmitter } from './events.js';
export type { Emitter, EventMap, EventSubscriber, Listener } from './events.js';

// Clock, ids, logging
export { devicePlatform } from './platform/devicePlatform.js';
export { systemTimerHost } from './time.js';
export type { TimerHandle, TimerHost } from './time.js';
export { createUuidV7, isUuidV7, uuidv7, UUID_V7_PATTERN } from './uuid.js';
export type { UuidV7Deps } from './uuid.js';
export { noopLogger } from './logger.js';
export type { Logger, LogFields } from './logger.js';

// Persistence and host contracts
export { MemoryStorage } from './storage/MemoryStorage.js';
export {
  ACTIVITY_LOG_LIMIT,
  MAX_DETACHED_RANGES,
  STORAGE_SCHEMA_VERSION,
  StorageNewerError,
} from './storage/Storage.js';
export type {
  ActivityKind,
  AttachmentStateValue,
  ActivityQuery,
  ChannelVisibility,
  ConversationRole,
  ConversationType,
  DetachedRange,
  KvStore,
  MessageMentions,
  MessageQuery,
  MessageSpan,
  MyReactionFact,
  NotifyLevel,
  OutboxEntry,
  OutboxState,
  ReactionGroup,
  Storage,
  StoredActivity,
  StoredAttachment,
  StoredCallCard,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  StoredOperationKind,
  StoredOperationState,
  ThreadSummary,
  ValueSpan,
  WriteBatch,
} from './storage/Storage.js';
export type {
  LocalNotification,
  NetworkMonitor,
  NotificationSink,
  Platform,
} from './platform/Platform.js';
