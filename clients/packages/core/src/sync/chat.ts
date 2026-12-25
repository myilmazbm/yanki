import { create } from '@bufbuild/protobuf';
import {
  ErrorCode,
  FocusSchema,
  MarkReadSchema,
  PresenceSubscribeSchema,
  TypingSchema,
} from '@yanki/protocol/v1';
import type { HttpFetch } from '../auth/http.js';
import type { SessionCheck, SessionEndReason } from '../auth/types.js';
import { createChatApi } from '../api/client.js';
import type { ApiOptions, ChatApi } from '../api/client.js';
import { createDirectoryApi } from '../api/directory.js';
import type { DirectoryApi } from '../api/directory.js';
import { createOpsApi } from '../api/ops.js';
import type { OpsApi } from '../api/ops.js';
import { createSearchApi } from '../api/search.js';
import type { SearchApi } from '../api/search.js';
import { createTeamsApi } from '../api/teams.js';
import type { TeamsApi } from '../api/teams.js';
import type {
  AddMembersResult,
  ConversationSettings,
  CreatedConversation,
  CreatedTeam,
  MembersResult,
  SyncConversation,
  ThreadQuery,
} from '../api/types.js';
import type { YankiWsError } from '../errors.js';
import { isYankiWsError } from '../errors.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import type { MessageRef, OperationFailure, SendExtras } from '../outbox/operations.js';
import { Outbox } from '../outbox/outbox.js';
import type {
  ActivityQuery,
  ChannelVisibility,
  MessageMentions,
  MessageQuery,
  Storage,
  StoredMessage,
  ValueSpan,
} from '../storage/Storage.js';
import { createChatStoreInternal } from '../store/store.js';
import type { ActivityView, ChatStore, MessageView, TimelineItem } from '../store/store.js';
import { buildMessageView, viewsOf } from '../store/views.js';
import { runLossAudit } from './auditRun.js';
import { systemTimerHost } from '../time.js';
import type { TimerHost } from '../time.js';
import { createUuidV7 } from '../uuid.js';
import { createWsClient } from '../ws/client.js';
import type { ClientDescriptor, WsClient, WsClientOptions } from '../ws/types.js';
import type { WebSocketFactory } from '../ws/WebSocketLike.js';
import { SyncEngine } from './engine.js';
import {
  CLIENT_FEATURE_LEVEL,
  effectiveFeatureLevel,
  FEATURE_LEVEL_M4,
  gateFeatureLevel,
} from './featureLevel.js';
import type { LossAuditOptions, LossAuditResult } from './lossAudit.js';
import { OneShotTimer } from './timer.js';
import type { SyncTuning } from './engine.js';

/** Options for {@link createChatClient}. */
export interface ChatClientOptions {
  /** WebSocket endpoint list from configuration (docs/protocol.md "Uç listesi ve ilk deneme"). */
  endpoints: readonly string[];
  /** HTTP origin of the API, e.g. `https://yanki.corp.example`. */
  baseUrl: string;
  fetch: HttpFetch;
  /** Bearer token for both the WebSocket `Hello` and HTTP; `''` for a cookie session. */
  getToken: () => Promise<string>;
  deviceId: string;
  /**
   * The signed-in user (`SignedInSession.userId`). A store left by another user is cleared in
   * `start()`, before anything of it is loaded into the mirror or the outbox, shown or sent; the
   * check after every `Welcome` stays as a backstop.
   */
  userId: string;
  client: ClientDescriptor;
  storage: Storage;
  webSocketFactory?: WebSocketFactory;
  timers?: TimerHost;
  random?: () => number;
  logger?: Logger;
  /** HTTP credentials mode; `include` for a cookie session. */
  credentials?: 'include' | 'omit';
  tuning?: Partial<SyncTuning>;
  /** Further WebSocket client options (timeouts, backoff, the platform's network signal). */
  ws?: Pick<
    WsClientOptions,
    'requestTimeoutMs' | 'pongTimeoutMs' | 'backoff' | 'retryOnAuthFailure' | 'network'
  >;
  /**
   * M3: asks the server whether the session still exists (`AuthClient.checkSession`). When the
   * realtime connection is refused or closed as unauthenticated, the client asks it to tell a
   * revoked session from an expired one for {@link ChatClientEvents.sessionEnded}; without it
   * the reason is `expired`.
   */
  checkSession?: () => Promise<SessionCheck>;
  /**
   * M3 (docs/m3-plan.md P19 g): the feature level this client supports, the upper bound of the
   * effective level `ChatState.featureLevel`. Default `CLIENT_FEATURE_LEVEL`. The product never
   * sets it; tests of other packages set 3 to open the M3 routes against a server that announces 3
   * before `m3-client-engine` raises the constant.
   */
  supportedFeatureLevel?: number;
}

/** Events of a {@link ChatClient} (M3). */
export interface ChatClientEvents extends Record<string, unknown[]> {
  /**
   * The server ended the session this client runs on (T13, K11 (d)): the client has stopped. The
   * app handles its local data by the reason (`revoked`: delete at once) and leaves the shell.
   */
  sessionEnded: [reason: SessionEndReason];
  /** An operation failed permanently ("İşlem kuyruğu (T14)" rule 5): tell the user. */
  operationFailed: [failure: OperationFailure];
  /**
   * M4 (T12, docs/protocol.md "Depolama sürümü v3"): `start()` found a local store written by a
   * NEWER client (after a server rollback) and rejected with `StorageNewerError`; nothing was
   * loaded or sent. Ask the user, then call {@link ChatClient.wipeNewerStore}. `pendingSends`: the
   * queued sends that wiping loses (say so when it is above 0; `undefined`: unknown).
   */
  storeNewer: [pendingSends: number | undefined];
}

/** A new channel's fields (`TeamsApi.createChannel` without the idempotency key). */
export interface NewChannel {
  title: string;
  visibility: ChannelVisibility;
  topic?: string;
}

/** What a thread page read left in the store (the page moves no watermark). */
export interface ThreadLoad {
  /** More replies exist beyond the page in the direction read. */
  hasMore: boolean;
  /** `false`: the root is below the caller's visibility; show a placeholder in its place. */
  rootVisible: boolean;
}

/**
 * Which page {@link ChatClient.loadAround} reads (P19 f): `around` the target (default), or the
 * page `older` than / `newer` than it, to grow a detached range from its edge.
 */
export type AroundDirection = 'around' | 'older' | 'newer';

/** What a {@link ChatClient.loadAround} left in the store. */
export interface AroundLoad {
  /**
   * The detached range that now holds the target, after merging; absent when the target belongs
   * to the live window (above the history frontier, or merged into it by this read).
   */
  range?: ValueSpan;
  /** Visible messages exist below the range (not below `visibleFromSeq`). */
  hasOlder: boolean;
  /** Visible messages exist between the range and the next held range or the live window. */
  hasNewer: boolean;
}

/**
 * The Yanki client: one WebSocket session, the chat HTTP API, the sync engine (the single write
 * path), the durable outbox and the subscribable store, wired together.
 */
export interface ChatClient extends EventSubscriber<ChatClientEvents> {
  /**
   * The realtime client. Its `state` and `stateChange` event are the connection state an app
   * shows (`connecting`/`authenticating`/`reconnecting` = connecting, `open` = online).
   */
  readonly ws: WsClient;
  readonly api: ChatApi;
  readonly engine: SyncEngine;
  readonly outbox: Outbox;
  readonly store: ChatStore;
  /** M3 HTTP modules, on the same origin, fetch and credentials as {@link ChatClient.api}. */
  readonly teamsApi: TeamsApi;
  readonly directoryApi: DirectoryApi;
  readonly searchApi: SearchApi;
  readonly opsApi: OpsApi;
  /** Open the store, resume the outbox and connect. */
  start(): Promise<void>;
  /** Close the session (Bye) and stop every timer. The store keeps what was committed. */
  stop(): void;
  /**
   * M3: {@link ChatClient.stop}, then resolves once no storage write of this client is in flight,
   * so the app may delete the database (`Storage.destroy`, sign-out and revoked session, T13).
   */
  shutdown(): Promise<void>;
  /**
   * The operation queue holds something signing out now would lose (T13 warns): a send, pending
   * or failed (a failed send waits for the user's retry or discard), or an edit, delete or
   * reaction not answered yet. A failed edit, delete or reaction has left the queue (reported
   * through `operationFailed`); an acknowledged one waiting only for its state does not count.
   */
  hasPendingOperations(): boolean;
  /**
   * M4 (T12): count more work as pending for {@link ChatClient.hasPendingOperations} (the sign-out
   * warning, the tab take-over): the upload module registers its uploads in flight. Returns the
   * function that removes the registration.
   */
  addPendingWork(pending: () => boolean): () => void;
  /**
   * M4 (T12): the user agreed to wipe a store that a newer client wrote (`storeNewer`): the local
   * database is deleted with everything in it, the key/value area included, then the client starts
   * as on a first sign-in and synchronises again. Rejects like `start()`.
   */
  wipeNewerStore(): Promise<void>;

  /**
   * Queue a message; resolves with its `clientMsgId` once durable. `extras` with a reply's root or
   * a non-empty mention list ({@link SendExtras}) make it an M3 request, held in the queue while
   * the connection's level is below 3; an empty mention list does not.
   *
   * @throws {YankiSendError} when the server would reject it permanently.
   */
  send(
    conversationId: string,
    body: string,
    metadata?: string,
    extras?: SendExtras,
  ): Promise<string>;
  retrySend(clientMsgId: string): Promise<void>;
  discardSend(clientMsgId: string): Promise<void>;
  /**
   * Delete a message (an own one, or as a moderator in a channel, K5): a queued operation
   * ("İşlem kuyruğu (T14)"); a {@link MessageRef} names a send not acknowledged yet. The contract,
   * the same for both argument forms and every feature level: it resolves once the operation is
   * durable, and a permanent failure (`FORBIDDEN`, `NOT_FOUND`, …) arrives only through the
   * `operationFailed` event, never as a rejection. It rejects only when the operation cannot be
   * queued (storage failure). Write the UI against the event.
   */
  deleteMessage(conversationId: string, message: string | MessageRef): Promise<void>;
  /**
   * M3: queue an edit of an own message (the full new mention list; absent = empty). Resolves
   * once durable; shown as a pending layer until its state arrives (rule 7).
   *
   * @throws {YankiSendError} when the server would reject it permanently.
   */
  editMessage(
    conversationId: string,
    message: MessageRef,
    body: string,
    mentions?: MessageMentions,
  ): Promise<void>;
  /** M3: queue an own reaction (idempotent on the server). Resolves once durable. */
  addReaction(conversationId: string, message: MessageRef, emoji: string): Promise<void>;
  /** M3: queue the removal of an own reaction. Resolves once durable. */
  removeReaction(conversationId: string, message: MessageRef, emoji: string): Promise<void>;
  /**
   * Move the read cursor; sent at most once a second per conversation, and again after a lost
   * connection or a timeout. A value this process already asked for, or one the local cursor
   * already reached, is not sent; a read the server never got (a crash between the local move and
   * the Ack) is sent again by the engine when a `/sync` row shows the server's cursor behind.
   */
  markRead(conversationId: string, seq: bigint): void;
  /** Replace the connection's focus set (re-sent after every reconnect). */
  focus(conversationIds: readonly string[]): Promise<void>;
  /** Typing in a focused conversation; sent at most every 3 s and only after its Focus Ack. */
  typing(conversationId: string): void;
  /** Replace the presence subscription (re-sent after every reconnect). */
  subscribePresence(userIds: readonly string[]): Promise<void>;

  /** Stored messages of a conversation, `seq` ascending. */
  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]>;
  /** Load the page below the history frontier; resolves with `hasMore`. */
  loadOlder(conversationId: string, limit?: number): Promise<boolean>;
  /** `/sync` now and fill every hole. */
  reconcile(): Promise<void>;

  /**
   * M3: the message views of a window (the {@link MessageQuery} rules over stored messages),
   * with the pending layer, the thread summary and "my reaction" ("İstemci görünümünün sözlüğü").
   * Sends not acknowledged yet are in `ConversationView.outbox` (or {@link ChatClient.messageView}).
   */
  messageViews(conversationId: string, query: MessageQuery): Promise<MessageView[]>;
  /** M3: one message's view, by id or by the `clientMsgId` of a send; `undefined` when unknown. */
  messageView(conversationId: string, message: MessageRef): Promise<MessageView | undefined>;
  /** M3: the views of a root's replies held here, `seq` ascending ({@link MessageQuery} rules). */
  threadViews(conversationId: string, rootId: string, query: MessageQuery): Promise<MessageView[]>;
  /**
   * M3: read a thread page and store what it carries by the rev rule; no watermark moves and the
   * thread panel sends no `MarkRead` ("Thread (T1)").
   */
  loadThread(conversationId: string, rootId: string, query?: ThreadQuery): Promise<ThreadLoad>;

  /**
   * M3 (docs/m3-plan.md P19 f): jump to a `seq` (a search result, a reply to an old root, an
   * Activity item). Reads the history page around `seq` (`around`: `beforeSeq = seq + 1` and
   * `afterSeq = seq`, half of `limit` each, default 50 in all; `older`: `beforeSeq = seq`;
   * `newer`: `afterSeq = seq`) and stores it through the single write path by the rev rule.
   *
   * - A target at or below the history frontier `H` is stored as a detached range
   *   (`StoredConversation.detachedRanges`, `DetachedRange`): its authoritative range is the
   *   union of the pages' ranges. A target above `H` belongs to the live window: the page fills
   *   that window's holes and no range is recorded.
   * - A detached range is not part of the contiguous watermark: `H`, `W`, `Wr` and `seqApplied`
   *   do not move, the read cursor and the unread count do not change, and no `MarkRead` is sent.
   * - Ranges that touch or overlap merge into one; a range that reaches the live window merges
   *   into it (`H` drops to its lower end).
   * - At most `MAX_DETACHED_RANGES` per conversation: storing one more evicts the least recently
   *   used (`usedAt`) in the same write, messages included; the range just read is never evicted.
   * - Views: {@link ChatClient.timelineViews} gives the held ranges with a gap item between them;
   *   a gap is filled from both sides (`newer` from the range below, `older` or `loadOlder` from
   *   above).
   *
   * Storage: `m3-client-model`; engine: `m3-client-engine`; use: `m3-web-chat`.
   */
  loadAround(
    conversationId: string,
    seq: bigint,
    direction?: AroundDirection,
    limit?: number,
  ): Promise<AroundLoad>;
  /**
   * M3 (P19 f): the timeline of a conversation over every held range (the live window and the
   * detached ranges): the {@link MessageQuery} window rules over the held messages (with `roots`,
   * the main timeline), `seq` ascending, with a gap item ({@link TimelineItem}) wherever two held
   * ranges inside the window do not touch. Pull-only like `messageViews`: re-read when
   * `ConversationView.messagesVersion` grows.
   */
  timelineViews(conversationId: string, query: MessageQuery): Promise<TimelineItem[]>;

  /**
   * M3 (docs/m3-plan.md P19 h): a page of the Activity view, newest first (`StoredActivity`: at
   * most `ACTIVITY_LOG_LIMIT` items on the device, added by the engine's single write path by the
   * rule written there: a mention by name always adds an item; an everyone-mention only at
   * `notifyLevel` `all` or `mentions` in a conversation that is not muted; a thread reply only in a
   * conversation that is not muted and whose `notifyLevel` is not `none`; no server endpoint;
   * deleted with the local data). Re-read when
   * `ChatState.activityVersion` grows. Storage: `m3-client-model`; engine: `m3-client-engine`;
   * screen: `m3-web-features`.
   */
  activityViews(query: ActivityQuery): Promise<ActivityView[]>;
  /**
   * M3 (docs/m3-plan.md P20 (hc)): the user saw these replies on this device (the thread panel
   * drew them, or their Activity item was opened). An Activity item marked "passed unseen"
   * (`StoredActivity.unseen`) loses the mark, and this device's read report passing one of them
   * later in this session sets none. Memory and local store only: nothing is sent.
   */
  noteRepliesSeen(messageIds: readonly string[]): void;

  /** M3: read `GET /api/v1/teams` now (also done with every `/sync`, "İpuçları (M3)"). */
  refreshTeams(): Promise<void>;
  /** M3: `requestId` makes a retry return the same team; generated when absent. */
  createTeam(name: string, description?: string, requestId?: string): Promise<CreatedTeam>;
  /** M3: `requestId` makes a retry return the same channel; generated when absent. */
  createChannel(
    teamId: string,
    channel: NewChannel,
    requestId?: string,
  ): Promise<CreatedConversation>;
  /** M3: join an open channel; its sync row is applied before this resolves. */
  joinChannel(channelId: string): Promise<SyncConversation>;
  /**
   * M4 (T16, "Grup adı"): rename a group (any member may); the returned row is applied before this
   * resolves. Feature level 4 (refused locally below it, like the M3 routes below 3).
   */
  renameGroup(conversationId: string, title: string): Promise<SyncConversation>;
  /** M3: the caller's `muted` / `notifyLevel`; the returned row is applied before this resolves. */
  updateConversationSettings(
    conversationId: string,
    settings: ConversationSettings,
  ): Promise<SyncConversation>;

  /**
   * M3: run the loss audit (T12) over the conversations changed since the last completed run,
   * within the day's budget, and report mismatches and completion through the client error intake.
   * Only when the latest `Welcome` announced it (`ChatState.limits.lossAuditEnabled`); otherwise
   * it sends nothing and resolves with `disabled: true`.
   */
  runLossAudit(options?: LossAuditOptions): Promise<LossAuditResult>;

  createDm(userId: string): Promise<CreatedConversation>;
  /** `requestId` makes a retry return the same group; generated when absent. */
  createGroup(
    memberUserIds: readonly string[],
    title?: string,
    requestId?: string,
  ): Promise<CreatedConversation>;
  addMembers(
    conversationId: string,
    userIds: readonly string[],
    includeHistory?: boolean,
  ): Promise<AddMembersResult>;
  removeMember(conversationId: string, userId: string): Promise<{ membersRev: bigint }>;
  members(conversationId: string): Promise<MembersResult>;
}

const MARK_READ_INTERVAL_MS = 1_000;

/** A `MarkRead` failure worth sending again: no answer, a lost connection, a busy server. */
function transientReadFailure(error: unknown): boolean {
  if (!isYankiWsError(error)) return false;
  if (error.reason !== 'protocol') return error.reason !== 'evicted';
  return (
    error.code === ErrorCode.RATE_LIMITED ||
    error.code === ErrorCode.UNAVAILABLE ||
    error.code === ErrorCode.INTERNAL
  );
}
const TYPING_INTERVAL_MS = 3_000;
/**
 * The wait before a failed `Focus` or `PresenceSubscribe` goes again when the refusal names none:
 * doubled after each failure in a row, up to {@link SET_RETRY_MAX_MS} (the error table's back-off).
 */
const SET_RETRY_FALLBACK_MS = 1_000;
const SET_RETRY_MAX_MS = 30_000;

/**
 * A `Focus` or `PresenceSubscribe` failure after which the server's set is unknown and nothing
 * else would correct it on this connection: no answer (a flushed full queue drops the `Ack`;
 * docs/protocol.md "Çıkış kuyruğu taşması"), `RATE_LIMITED`, `UNAVAILABLE`, `INTERNAL`. A lost
 * connection is not one: the next `Welcome` sends the set again.
 */
function transientSetFailure(error: unknown): error is YankiWsError {
  if (!isYankiWsError(error)) return false;
  if (error.reason === 'timeout') return true;
  return (
    error.reason === 'protocol' &&
    (error.code === ErrorCode.RATE_LIMITED ||
      error.code === ErrorCode.UNAVAILABLE ||
      error.code === ErrorCode.INTERNAL)
  );
}
/** The WebSocket close code of a refused or ended session (docs/protocol.md "Oturumun sona ermesi"). */
const AUTH_CLOSE_CODE = 1008;
/** Recent messages searched for a send's `clientMsgId` once it is acknowledged. */
const CLIENT_MSG_SCAN = 500;

/**
 * The key/value entry that remembers the level of the last `Welcome` on this device (P20 ct):
 * `{"u": userId, "l": announced level}`. One entry: another user's sign-in finds no level of its
 * own (unknown) and replaces it at its first `Welcome`.
 */
const FEATURE_LEVEL_KEY = 'yanki.chat.featureLevel';

/** The announced level remembered for `userId`, or `undefined` (none, another user's, unreadable). */
function parseRememberedLevel(text: string | undefined, userId: string): number | undefined {
  if (text === undefined) return undefined;
  try {
    const value = JSON.parse(text) as { u?: unknown; l?: unknown };
    if (value.u !== userId || typeof value.l !== 'number') return undefined;
    return Number.isInteger(value.l) && value.l >= 0 ? value.l : undefined;
  } catch {
    return undefined;
  }
}

/** Creates a {@link ChatClient}. Inert until {@link ChatClient.start}. */
export function createChatClient(options: ChatClientOptions): ChatClient {
  const timers = options.timers ?? systemTimerHost;
  const random = options.random ?? ((): number => Math.random());
  const logger = options.logger ?? noopLogger;
  const newId = createUuidV7({ now: () => timers.now(), random });
  const lower = (id: string): string => id.toLowerCase();

  // The M3 members of the chat API (thread page, reaction detail, loss audit) behind the one gate
  // (P19 g; `effectiveLevel` below): the engine and the app see the same gated object.
  const api = gateFeatureLevel(
    gateFeatureLevel(
      createChatApi({
        baseUrl: options.baseUrl,
        fetch: options.fetch,
        getToken: options.getToken,
        ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
      }),
      'ChatApi',
      () => effectiveLevel(),
      ['thread', 'reactionUsers', 'auditDigest'],
    ),
    'ChatApi',
    () => effectiveLevel(),
    ['renameGroup'],
    FEATURE_LEVEL_M4,
  );
  const apiOptions: ApiOptions = {
    baseUrl: options.baseUrl,
    fetch: options.fetch,
    getToken: options.getToken,
    ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
  };
  const teamsApi = gateFeatureLevel(createTeamsApi(apiOptions), 'TeamsApi', () => effectiveLevel());
  // `engine` is created before the WebSocket client reads its resume cursors (on socket open).
  const engine = new SyncEngine({
    storage: options.storage,
    api,
    teamsApi,
    featureLevel: () => effectiveLevel(),
    timers,
    random,
    logger,
    ...(options.tuning === undefined ? {} : { tuning: options.tuning }),
  });
  const ws = createWsClient({
    ...options.ws,
    endpoints: options.endpoints,
    getToken: options.getToken,
    deviceId: options.deviceId,
    client: options.client,
    timers,
    random,
    logger,
    getResume: () => engine.resume(),
    ...(options.webSocketFactory === undefined
      ? {}
      : { webSocketFactory: options.webSocketFactory }),
  });

  const outbox = new Outbox({
    engine,
    ws,
    timers,
    random,
    logger,
    newId,
    limits: () => store.getState().limits,
    // Rule 6 ("Duyuru ve sürüm uyumu (T8)"): M3 requests go only on a connection whose own
    // `Welcome` announced 3, never on a remembered level (P20 ct).
    level: () => connectionLevel(),
  });
  const supportedLevel = options.supportedFeatureLevel ?? CLIENT_FEATURE_LEVEL;
  const store = createChatStoreInternal(
    {
      engine,
      outbox,
      ws,
      timers,
      supportedFeatureLevel: supportedLevel,
    },
    // Where the list keeps the time it learned of a new conversation (P20 (gy) 4).
    { kv: options.storage.kv },
  );
  // The one gate (docs/m3-plan.md P19 g): the modules of the M3 HTTP routes refuse locally while
  // the effective level is below 3. The M2 members of `api` are passed through unchanged.
  const effectiveLevel = (): number => store.getState().featureLevel;
  /** The level of the open connection's `Welcome`; 0 while no connection is open. */
  const connectionLevel = (): number => {
    const welcome = ws.state === 'open' ? ws.welcome : null;
    return welcome === null ? 0 : effectiveFeatureLevel(welcome.featureLevel, supportedLevel);
  };
  /** The announced level stored on the device for this user (`undefined`: none yet). */
  let rememberedLevel: number | undefined;
  const opsApi = createOpsApi(apiOptions);
  const events = createEmitter<ChatClientEvents>();
  const emit = <K extends keyof ChatClientEvents & string>(
    event: K,
    ...args: ChatClientEvents[K]
  ): void => {
    for (const cause of events.emit(event, ...args)) {
      logger.error('a chat client listener threw', { event, cause });
    }
  };

  // Connection-scoped state the client re-establishes after every reconnect.
  let focusSet: string[] = [];
  const focusAcked = new Set<string>();
  let presenceSet: string[] | null = null;
  const lastTyping = new Map<string, number>();
  /**
   * `MarkRead` per conversation in this process: the last send, the value waiting for the
   * interval or a connection's first `/sync`, the highest value asked for and the highest one not
   * yet answered.
   */
  const reads = new Map<
    string,
    {
      sentAt: number;
      pending: bigint | null;
      asked: bigint;
      inFlight: bigint | null;
      timer: OneShotTimer;
    }
  >();
  let stopped = false;
  let authRefused = false;
  /** M4: work outside the queue that counts as pending (`addPendingWork`). */
  const pendingWork = new Set<() => boolean>();

  /**
   * A request that replaces a connection-scoped set (`Focus`, `PresenceSubscribe`). When one fails
   * transiently ({@link transientSetFailure}: `RATE_LIMITED`, `UNAVAILABLE`, `INTERNAL`, no answer)
   * and no newer one was made since, the then-current set is sent once more (P20 fj, like the read
   * cursor; the error table): after `retryAfterMs` when the refusal names it, otherwise after a
   * back-off from 1 s that doubles with each failure in a row up to 30 s. The server kept its old
   * set (or its answer was lost), and nothing else would correct it. A newer request (the app's,
   * the re-send after `Welcome`) replaces a pending retry; a retry that falls while no connection
   * is open waits for the `Welcome` re-send. The caller's promise still rejects.
   */
  function replacingRequest(
    current: () => readonly string[] | null,
    send: (ids: readonly string[]) => Promise<void>,
  ): { request: (ids: readonly string[]) => Promise<void>; cancel: () => void } {
    const retry = new OneShotTimer(timers);
    let generation = 0;
    /** Transient failures in a row (the back-off's exponent); an answer resets it. */
    let failures = 0;
    const request = (ids: readonly string[]): Promise<void> => {
      retry.clear();
      generation += 1;
      const mine = generation;
      return send(ids).then(
        () => {
          failures = 0;
        },
        (error: unknown) => {
          if (!stopped && mine === generation && transientSetFailure(error)) {
            failures += 1;
            const backOff = Math.min(SET_RETRY_FALLBACK_MS * 2 ** (failures - 1), SET_RETRY_MAX_MS);
            retry.arm(error.retryAfterMs ?? backOff, () => {
              const ids = current();
              if (stopped || ws.state !== 'open' || ids === null) return;
              request(ids).catch(() => undefined);
            });
          }
          throw error;
        },
      );
    };
    return {
      request,
      cancel: () => {
        retry.clear();
        failures = 0;
      },
    };
  }

  const focusRequests = replacingRequest(
    () => focusSet,
    (ids) =>
      ws
        .request({ case: 'focus', value: create(FocusSchema, { conversationIds: [...ids] }) })
        .then(() => {
          // An answer that comes while the socket is closing says nothing about the next connection.
          if (ws.state !== 'open') return;
          focusAcked.clear();
          for (const id of ids) focusAcked.add(id);
        }),
  );
  const requestFocus = focusRequests.request;

  const presenceRequests = replacingRequest(
    () => presenceSet,
    (ids) =>
      ws
        .request({
          case: 'presenceSubscribe',
          value: create(PresenceSubscribeSchema, { userIds: [...ids] }),
        })
        .then(() => undefined),
  );
  const requestPresence = presenceRequests.request;

  function flushRead(conversationId: string): void {
    const state = reads.get(conversationId);
    if (state?.pending == null) return;
    const now = timers.now();
    const due = state.sentAt + MARK_READ_INTERVAL_MS;
    // Not before the connection's first `/sync` (its `synced` flushes): on another line of history
    // (rule 6) the seq names a message this user never saw.
    if (ws.state !== 'open' || !engine.syncedSinceOpen) return;
    if (now < due) {
      if (!state.timer.armed) {
        state.timer.arm(due - now, () => {
          flushRead(conversationId);
        });
      }
      return;
    }
    const seq = state.pending;
    state.pending = null;
    state.sentAt = now;
    if (state.inFlight === null || seq > state.inFlight) state.inFlight = seq;
    ws.request({ case: 'markRead', value: create(MarkReadSchema, { conversationId, seq }) })
      .finally(() => {
        if (state.inFlight === seq) state.inFlight = null;
      })
      // The Ack: the cursor is there, a reset point of the mention counter (T4).
      .then(() => engine.markReadAcked(conversationId, seq))
      .catch((error: unknown) => {
        logger.debug('markRead failed', { error });
        // The local cursor already moved: a request lost with its connection, unanswered or
        // refused for a moment goes again (idempotent, the server keeps the maximum), after the
        // next `/sync` or the interval; a permanent refusal (no longer a member) does not.
        if (!transientReadFailure(error) || stopped) return;
        const current = reads.get(conversationId);
        if (current === undefined) return;
        if (current.pending === null || current.pending < seq) current.pending = seq;
        // A rate limit names its wait: the next send is due no earlier than `retryAfterMs` from
        // now (T14 rule 5; the error table's RATE_LIMITED), not after the usual interval.
        if (
          isYankiWsError(error) &&
          error.code === ErrorCode.RATE_LIMITED &&
          error.retryAfterMs !== undefined
        ) {
          const notBefore = timers.now() + error.retryAfterMs - MARK_READ_INTERVAL_MS;
          if (notBefore > current.sentAt) current.sentAt = notBefore;
        }
        flushRead(conversationId);
      });
  }

  /** Queue `MarkRead{seq}` (the interval and the connection decide when it goes). */
  function requestRead(conversationId: string, seq: bigint): void {
    let state = reads.get(conversationId);
    if (state === undefined) {
      state = {
        sentAt: Number.NEGATIVE_INFINITY,
        pending: null,
        asked: seq,
        inFlight: null,
        timer: new OneShotTimer(timers),
      };
      reads.set(conversationId, state);
    }
    if (seq > state.asked) state.asked = seq;
    if (state.pending === null || seq > state.pending) state.pending = seq;
    flushRead(conversationId);
  }

  function stop(): void {
    stopped = true;
    ws.close('client-close');
    engine.dispose();
    outbox.dispose();
    store.dispose();
    for (const state of reads.values()) state.timer.clear();
    reads.clear();
    focusRequests.cancel();
    presenceRequests.cancel();
  }

  /** The session behind the connection ended (T13, K11 d): stop and tell the app why. */
  async function endSession(): Promise<void> {
    let reason: SessionEndReason = 'expired';
    if (options.checkSession !== undefined) {
      try {
        const check = await options.checkSession();
        if (check.status === 'none' && check.reason === 'revoked') reason = 'revoked';
      } catch (error) {
        logger.debug('session check failed', { error });
      }
    }
    if (!stopped) stop();
    emit('sessionEnded', reason);
  }

  ws.on('frame', (frame) => {
    engine.handleFrame(frame);
  });
  ws.on('welcome', (welcome) => {
    authRefused = false;
    // P20 ct: the next start uses this level until its own first `Welcome`. Written only when it
    // changed; a failed write leaves the old one, which this `Welcome` already overrides here.
    const announced = welcome.featureLevel;
    const owner = welcome.userId.toLowerCase();
    if (announced !== rememberedLevel || owner !== lower(options.userId)) {
      rememberedLevel = announced;
      options.storage.kv
        .set(FEATURE_LEVEL_KEY, JSON.stringify({ u: owner, l: announced }))
        .catch((error: unknown) => {
          logger.debug('feature level not remembered', { error });
        });
    }
    engine
      .handleOpen(welcome)
      .then(() => {
        if (ws.state !== 'open') return;
        outbox.handleOpen();
        if (focusSet.length > 0) requestFocus(focusSet).catch(() => undefined);
        if (presenceSet !== null) requestPresence(presenceSet).catch(() => undefined);
      })
      .catch((error: unknown) => {
        logger.warn('session start failed', { error });
      });
  });
  ws.on('error', (error) => {
    if (
      (error.reason === 'protocol' && error.code === ErrorCode.UNAUTHENTICATED) ||
      error.closeCode === AUTH_CLOSE_CODE
    ) {
      authRefused = true;
    }
  });
  ws.on('stateChange', (state, previous) => {
    if (previous === 'open' && state !== 'open') {
      engine.handleDisconnect();
      focusAcked.clear();
      // The next `Welcome` sends both sets again; a retry for the old connection is moot.
      focusRequests.cancel();
      presenceRequests.cancel();
    }
    if (state === 'closed' && authRefused && !stopped) void endSession();
  });
  engine.on('outboxResolved', (ids) => {
    outbox.handleResolved(ids);
  });
  engine.on('reset', () => {
    outbox.handleReset();
  });
  // The reads that waited for the connection's first `/sync` (`flushRead`).
  engine.on('synced', () => {
    for (const id of reads.keys()) flushRead(id);
  });
  engine.on('restored', () => {
    for (const state of reads.values()) state.timer.clear();
    reads.clear();
  });
  // A read the server never got ("Okundu"): sent again through the same path and limits, unless
  // a request carrying as much is waiting or unanswered (its failure path sends it again).
  engine.on('readBehind', (conversationId, seq) => {
    if (stopped) return;
    const state = reads.get(conversationId);
    if (state !== undefined && ((state.pending ?? -1n) >= seq || (state.inFlight ?? -1n) >= seq))
      return;
    requestRead(conversationId, seq);
  });
  outbox.on('failed', (failure) => {
    emit('operationFailed', failure);
  });

  const userId = (): string => engine.currentUserId ?? lower(options.userId);

  /** A message by id, or the send of a `clientMsgId` (its entry, or the stored message). */
  async function findView(
    conversationId: string,
    ref: MessageRef,
  ): Promise<MessageView | undefined> {
    if ('messageId' in ref) {
      const [stored] = await engine.getMessages([lower(ref.messageId)]);
      if (stored === undefined) return undefined;
      return (await viewsOf(engine, conversationId, [stored], outbox.list(), userId()))[0];
    }
    const clientMsgId = lower(ref.clientMsgId);
    const entry = outbox.list().find((e) => e.clientMsgId === clientMsgId);
    if (entry !== undefined) {
      return buildMessageView(
        {
          conversationId,
          entry,
          operations: outbox.operations().filter((op) => op.clientMsgId === clientMsgId),
        },
        userId(),
      );
    }
    const recent = await engine.listMessages(conversationId, { limit: CLIENT_MSG_SCAN });
    const stored = recent.find((m) => m.clientMsgId === clientMsgId);
    if (stored === undefined) return undefined;
    return (await viewsOf(engine, conversationId, [stored], [], userId()))[0];
  }

  /** The held ranges of a conversation: the detached ones and the live window, ascending. */
  function heldRanges(conversationId: string): ValueSpan[] {
    const c = engine.conversation(conversationId);
    if (c === undefined) return [];
    const ranges: ValueSpan[] = (c.detachedRanges ?? []).map((r) => ({ from: r.from, to: r.to }));
    ranges.push({ from: c.historyFrontier + 1n, to: BigInt(Number.MAX_SAFE_INTEGER) ** 2n });
    return ranges;
  }

  const client: ChatClient = {
    ws,
    api,
    engine,
    outbox,
    store,
    teamsApi,
    directoryApi: gateFeatureLevel(createDirectoryApi(apiOptions), 'DirectoryApi', effectiveLevel),
    searchApi: gateFeatureLevel(createSearchApi(apiOptions), 'SearchApi', effectiveLevel),
    opsApi,

    on: (event, listener) => events.on(event, listener),
    once: (event, listener) => events.once(event, listener),
    off: (event, listener) => {
      events.off(event, listener);
    },
    listenerCount: (event) => events.listenerCount(event),

    async start() {
      let entries;
      try {
        entries = await engine.open(options.userId);
      } catch (error) {
        // `StorageNewerError`, by name: the class stays out of the chat client's bundle.
        const newer = error as { name?: unknown; pendingSends?: number };
        if (newer.name === 'StorageNewerError') emit('storeNewer', newer.pendingSends);
        throw error;
      }
      // P20 ct: the level of this user's last `Welcome` on the device, until this connection's.
      const text = await options.storage.kv.get(FEATURE_LEVEL_KEY).catch(() => undefined);
      const remembered = parseRememberedLevel(text, lower(options.userId));
      if (remembered !== undefined) {
        rememberedLevel = remembered;
        store.remember(remembered);
      }
      outbox.load(entries);
      ws.connect();
    },

    stop,

    async shutdown() {
      if (!stopped) stop();
      await engine.flush();
    },

    hasPendingOperations: () => outbox.hasPending() || [...pendingWork].some((f) => f()),
    addPendingWork(pending) {
      pendingWork.add(pending);
      return () => pendingWork.delete(pending);
    },
    async wipeNewerStore() {
      await options.storage.destroy();
      await client.start();
    },

    send: (conversationId, body, metadata = '', extras) =>
      outbox.send(lower(conversationId), body, metadata, extras),
    retrySend: (clientMsgId) => outbox.retry(lower(clientMsgId)),
    discardSend: (clientMsgId) => outbox.discard(lower(clientMsgId)),

    deleteMessage: (conversationId, message) =>
      outbox.remove(
        lower(conversationId),
        typeof message === 'string' ? { messageId: message } : message,
      ),
    editMessage: (conversationId, message, body, mentions) =>
      outbox.edit(lower(conversationId), message, body, mentions),
    addReaction: (conversationId, message, emoji) =>
      outbox.react(lower(conversationId), message, emoji, true),
    removeReaction: (conversationId, message, emoji) =>
      outbox.react(lower(conversationId), message, emoji, false),

    markRead(conversationId, seq) {
      const cid = lower(conversationId);
      const state = reads.get(cid);
      if (state !== undefined && seq <= state.asked) return;
      // A local cursor already there needs no request: the server's is there too, or a read was
      // lost before its Ack, and the next `/sync` row shows it behind (the engine's readBehind).
      const known = engine.conversation(cid);
      if (known !== undefined && seq <= known.lastReadSeq) return;
      void engine.markReadLocal(cid, seq).catch(() => undefined);
      requestRead(cid, seq);
    },

    async focus(conversationIds) {
      const ids = conversationIds.map(lower);
      focusSet = ids;
      focusAcked.clear();
      await requestFocus(ids);
    },

    typing(conversationId) {
      const cid = lower(conversationId);
      if (!focusAcked.has(cid) || ws.state !== 'open') return;
      const now = timers.now();
      if (now - (lastTyping.get(cid) ?? Number.NEGATIVE_INFINITY) < TYPING_INTERVAL_MS) return;
      try {
        ws.send({ case: 'typing', value: create(TypingSchema, { conversationId: cid }) });
      } catch {
        // The server started a close: the socket refuses while `state` still says open. A hint, dropped.
        return;
      }
      lastTyping.set(cid, now);
    },

    async subscribePresence(userIds) {
      const ids = userIds.map(lower);
      presenceSet = ids;
      await requestPresence(ids);
    },

    listMessages: (conversationId, query) => engine.listMessages(lower(conversationId), query),
    loadOlder: (conversationId, limit) => engine.loadOlder(lower(conversationId), limit),
    reconcile: () => engine.reconcile().then(() => undefined),

    async messageViews(conversationId, query) {
      const cid = lower(conversationId);
      return viewsOf(engine, cid, await engine.listMessages(cid, query), outbox.list(), userId());
    },
    messageView: (conversationId, message) => findView(lower(conversationId), message),
    async threadViews(conversationId, rootId, query) {
      const cid = lower(conversationId);
      const replies = await engine.listThread(cid, lower(rootId), query);
      return viewsOf(engine, cid, replies, outbox.list(), userId());
    },
    async loadThread(conversationId, rootId, query) {
      const cid = lower(conversationId);
      const page = await api.thread(cid, lower(rootId), query);
      await engine.applyThreadPage(cid, page);
      return { hasMore: page.hasMore, rootVisible: page.root !== undefined };
    },

    async loadAround(conversationId, seq, direction, limit) {
      const result = await engine.loadAround(lower(conversationId), seq, direction, limit);
      const load: AroundLoad = { hasOlder: result.hasOlder, hasNewer: result.hasNewer };
      if (result.range !== undefined) load.range = result.range;
      return load;
    },
    async timelineViews(conversationId, query) {
      const cid = lower(conversationId);
      const c = engine.conversation(cid);
      if (c === undefined) return [];
      const ranges = heldRanges(cid);
      const rangeOf = (seq: bigint): number =>
        ranges.findIndex((r) => r.from <= seq && seq <= r.to);
      const held = (await engine.listMessages(cid, query)).filter((m) => rangeOf(m.seq) >= 0);
      const views = await viewsOf(engine, cid, held, outbox.list(), userId());
      const items: TimelineItem[] = [];
      let previous = -1;
      for (const view of views) {
        const index = rangeOf(view.seq ?? 0n);
        const below = ranges[index - 1];
        // A gap between the range below and this one (never below visibleFromSeq).
        if (previous >= 0 && index > previous && below !== undefined) {
          const from = below.to + 1n;
          const to = (ranges[index]?.from ?? from) - 1n;
          if (from <= to && to >= c.visibleFromSeq) {
            items.push({
              kind: 'gap',
              from: from > c.visibleFromSeq ? from : c.visibleFromSeq,
              to,
            });
          }
        }
        previous = index;
        items.push({ kind: 'message', view });
      }
      return items;
    },

    async activityViews(query) {
      const items = await engine.listActivity(query);
      const views: ActivityView[] = [];
      const stored = await engine.getMessages(items.map((item) => item.messageId));
      for (const [index, item] of items.entries()) {
        const message = stored[index];
        const view: ActivityView = { item };
        if (message !== undefined) {
          const [built] = await viewsOf(engine, item.conversationId, [message], [], userId());
          if (built !== undefined) view.message = built;
        }
        views.push(view);
      }
      return views;
    },
    noteRepliesSeen: (messageIds) => {
      engine.noteRepliesSeen(messageIds.map(lower));
    },

    refreshTeams: () => engine.refreshTeams(),
    async createTeam(name, description, requestId) {
      const created = await teamsApi.create({
        requestId: requestId ?? newId(),
        name,
        ...(description === undefined ? {} : { description }),
      });
      await engine.applyConversationRow(created.general);
      // The new team shows at once; the TeamUpdated hint would read it again within 10 s.
      void engine.refreshTeams().catch(() => undefined);
      return created;
    },
    async createChannel(teamId, channel, requestId) {
      const created = await teamsApi.createChannel(lower(teamId), {
        requestId: requestId ?? newId(),
        ...channel,
      });
      await engine.applyConversationRow(created.conversation);
      return created;
    },
    async joinChannel(channelId) {
      const row = await teamsApi.joinChannel(lower(channelId));
      await engine.applyConversationRow(row);
      return row;
    },
    async renameGroup(conversationId, title) {
      const row = await api.renameGroup(lower(conversationId), title);
      await engine.applyConversationRow(row);
      return row;
    },
    async updateConversationSettings(conversationId, settings) {
      const row = await teamsApi.updateSettings(lower(conversationId), settings);
      await engine.applyConversationRow(row);
      return row;
    },

    runLossAudit: (auditOptions) =>
      runLossAudit(
        {
          engine,
          api,
          ops: opsApi,
          kv: options.storage.kv,
          timers,
          logger,
          // Failed sends: a failed edit, delete or reaction leaves the queue (T14 rule 5).
          failedOperations: () => outbox.list().filter((e) => e.state === 'failed').length,
          // The latest Welcome of this client lifetime (T12): no audit on a node that did not ask.
          announced: () => store.getState().limits.lossAuditEnabled,
          client: options.client,
        },
        auditOptions,
      ),

    async createDm(userId) {
      const result = await api.createDm(lower(userId));
      await engine.applyConversationRow(result.conversation);
      return result;
    },

    async createGroup(memberUserIds, title, requestId) {
      const result = await api.createGroup({
        requestId: requestId ?? newId(),
        memberUserIds: memberUserIds.map(lower),
        ...(title === undefined ? {} : { title }),
      });
      await engine.applyConversationRow(result.conversation);
      return result;
    },

    addMembers: (conversationId, userIds, includeHistory) =>
      api.addMembers(lower(conversationId), userIds.map(lower), includeHistory),

    removeMember: (conversationId, userId) =>
      api.removeMember(lower(conversationId), lower(userId)),

    async members(conversationId) {
      const cid = lower(conversationId);
      const result = await api.members(cid);
      await engine.noteMembersRead(cid, result.membersRev);
      return result;
    },
  };
  return client;
}
