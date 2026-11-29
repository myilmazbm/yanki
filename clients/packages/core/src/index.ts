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
export type { ChatClient, ChatClientOptions } from './sync/chat.js';
export { DEFAULT_SYNC_TUNING, SyncEngine } from './sync/engine.js';
export type {
  PresenceChange,
  SyncChange,
  SyncEngineEvents,
  SyncEngineOptions,
  SyncTuning,
} from './sync/engine.js';
export { Outbox } from './outbox/outbox.js';
export type { OutboxEvents, OutboxOptions } from './outbox/outbox.js';
export { DEFAULT_SEND_LIMITS, isYankiSendError, YankiSendError } from './outbox/validate.js';
export type { SendLimits, YankiSendErrorReason } from './outbox/validate.js';
export { createChatStore } from './store/store.js';
export type { ChatState, ChatStore, ChatStoreOptions, ConversationView } from './store/store.js';
export { createChatApi } from './api/client.js';
export type { ChatApi, ChatApiOptions } from './api/client.js';
export { isYankiApiError, YankiApiError } from './api/errors.js';
export type { ChatProblemCode, YankiApiErrorInit, YankiApiErrorReason } from './api/errors.js';
export type {
  AddMembersResult,
  ChangesPage,
  ChatMessageRecord,
  ConversationMember,
  CreatedConversation,
  CreateGroupRequest,
  HistoryQuery,
  MembersResult,
  MessagePage,
  SyncConversation,
  SyncResult,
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
  SessionDelivery,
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
export { createEmitter } from './events.js';
export type { Emitter, EventMap, EventSubscriber, Listener } from './events.js';

// Clock, ids, logging
export { systemTimerHost } from './time.js';
export type { TimerHandle, TimerHost } from './time.js';
export { createUuidV7, isUuidV7, uuidv7, UUID_V7_PATTERN } from './uuid.js';
export type { UuidV7Deps } from './uuid.js';
export { noopLogger } from './logger.js';
export type { Logger, LogFields } from './logger.js';

// Persistence and host contracts
export { MemoryStorage } from './storage/MemoryStorage.js';
export type {
  ConversationRole,
  ConversationType,
  KvStore,
  MessageQuery,
  OutboxEntry,
  OutboxState,
  Storage,
  StoredConversation,
  StoredMessage,
  ValueSpan,
  WriteBatch,
} from './storage/Storage.js';
export type {
  LocalNotification,
  NetworkMonitor,
  NotificationSink,
  Platform,
} from './platform/Platform.js';
