import { create } from '@bufbuild/protobuf';
import {
  DeleteMessageSchema,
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
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import { notImplemented, notImplementedAsync } from '../notImplemented.js';
import { isM3Send } from '../outbox/operations.js';
import type { MessageRef, OperationFailure, SendExtras } from '../outbox/operations.js';
import { Outbox } from '../outbox/outbox.js';
import type { SendLimits } from '../outbox/validate.js';
import { DEFAULT_SEND_LIMITS, messageLimitsFrom } from '../outbox/validate.js';
import type {
  ActivityQuery,
  ChannelVisibility,
  MessageMentions,
  MessageQuery,
  Storage,
  StoredMessage,
  ValueSpan,
} from '../storage/Storage.js';
import { createChatStore } from '../store/store.js';
import type { ActivityView, ChatStore, MessageView, TimelineItem } from '../store/store.js';
import { systemTimerHost } from '../time.js';
import type { TimerHost } from '../time.js';
import { createUuidV7 } from '../uuid.js';
import { createWsClient } from '../ws/client.js';
import type { ClientDescriptor, WsClient, WsClientOptions } from '../ws/types.js';
import type { WebSocketFactory } from '../ws/WebSocketLike.js';
import { SyncEngine } from './engine.js';
import { CLIENT_FEATURE_LEVEL, gateFeatureLevel } from './featureLevel.js';
import type { LossAuditOptions, LossAuditResult } from './lossAudit.js';
import { OneShotTimer } from './timer.js';
import type { SyncTuning } from './engine.js';

/** The package that fills the M3 members of the chat client (docs/m3-plan.md §4). */
const ENGINE_OWNER = 'm3-client-engine';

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
  /** Further WebSocket client options (timeouts, backoff). */
  ws?: Pick<
    WsClientOptions,
    'requestTimeoutMs' | 'pongTimeoutMs' | 'backoff' | 'retryOnAuthFailure'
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
   * The operation queue holds something not answered by the server (a send, edit, delete or
   * reaction, pending or failed): signing out now would lose it (T13 warns).
   */
  hasPendingOperations(): boolean;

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
   *
   * Until `m3-client-engine` fills it, the string form still runs M2's body (sent at once,
   * rejected with the server's error) and the {@link MessageRef} form throws
   * `YankiNotImplementedError`; that interim behaviour is not the contract.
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
  /** Move the read cursor; sent at most once a second per conversation. */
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
  /** M3: the caller's `muted` / `notifyLevel`; the returned row is applied before this resolves. */
  updateConversationSettings(
    conversationId: string,
    settings: ConversationSettings,
  ): Promise<SyncConversation>;

  /**
   * M3: run the loss audit (T12) over the conversations changed since the last completed run,
   * within the day's budget, and report mismatches and completion through the client error intake.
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
const TYPING_INTERVAL_MS = 3_000;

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
    createChatApi({
      baseUrl: options.baseUrl,
      fetch: options.fetch,
      getToken: options.getToken,
      ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
    }),
    'ChatApi',
    () => effectiveLevel(),
    ['thread', 'reactionUsers', 'auditDigest'],
  );
  // `engine` is created before the WebSocket client reads its resume cursors (on socket open).
  const engine = new SyncEngine({
    storage: options.storage,
    api,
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

  let limits: SendLimits = { ...DEFAULT_SEND_LIMITS };
  const outbox = new Outbox({
    engine,
    ws,
    timers,
    random,
    logger,
    newId,
    limits: () => limits,
  });
  const store = createChatStore({
    engine,
    outbox,
    ws,
    timers,
    supportedFeatureLevel: options.supportedFeatureLevel ?? CLIENT_FEATURE_LEVEL,
  });
  // The one gate (docs/m3-plan.md P19 g): the modules of the M3 HTTP routes refuse locally while
  // the effective level is below 3. The M2 members of `api` are passed through unchanged.
  const effectiveLevel = (): number => store.getState().featureLevel;
  const apiOptions: ApiOptions = {
    baseUrl: options.baseUrl,
    fetch: options.fetch,
    getToken: options.getToken,
    ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
  };
  // M3: the client's events; m3-client-engine emits them.
  const events = createEmitter<ChatClientEvents>();

  // Connection-scoped state the client re-establishes after every reconnect.
  let focusSet: string[] = [];
  const focusAcked = new Set<string>();
  let presenceSet: string[] | null = null;
  const lastTyping = new Map<string, number>();
  const reads = new Map<string, { sentAt: number; pending: bigint | null; timer: OneShotTimer }>();

  function requestFocus(ids: readonly string[]): Promise<void> {
    return ws
      .request({ case: 'focus', value: create(FocusSchema, { conversationIds: [...ids] }) })
      .then(() => {
        focusAcked.clear();
        for (const id of ids) focusAcked.add(id);
      });
  }

  function requestPresence(ids: readonly string[]): Promise<void> {
    return ws
      .request({
        case: 'presenceSubscribe',
        value: create(PresenceSubscribeSchema, { userIds: [...ids] }),
      })
      .then(() => undefined);
  }

  function flushRead(conversationId: string): void {
    const state = reads.get(conversationId);
    if (state?.pending == null) return;
    const now = timers.now();
    const due = state.sentAt + MARK_READ_INTERVAL_MS;
    if (ws.state !== 'open') return;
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
    ws.request({ case: 'markRead', value: create(MarkReadSchema, { conversationId, seq }) }).catch(
      (error: unknown) => {
        logger.debug('markRead failed', { error });
      },
    );
  }

  ws.on('frame', (frame) => {
    engine.handleFrame(frame);
  });
  ws.on('welcome', (welcome) => {
    const announced = messageLimitsFrom(welcome.limits);
    limits = {
      maxBodyLength: announced.maxBodyLength,
      maxMetadataBytes: announced.maxMetadataBytes,
    };
    engine
      .handleOpen(welcome)
      .then(() => {
        if (ws.state !== 'open') return;
        outbox.handleOpen();
        if (focusSet.length > 0) requestFocus(focusSet).catch(() => undefined);
        if (presenceSet !== null) requestPresence(presenceSet).catch(() => undefined);
        for (const id of reads.keys()) flushRead(id);
      })
      .catch((error: unknown) => {
        logger.warn('session start failed', { error });
      });
  });
  ws.on('stateChange', (state, previous) => {
    if (previous === 'open' && state !== 'open') {
      engine.handleDisconnect();
      focusAcked.clear();
    }
  });
  engine.on('outboxResolved', (ids) => {
    outbox.handleResolved(ids);
  });
  engine.on('reset', () => {
    outbox.handleReset();
  });

  return {
    ws,
    api,
    engine,
    outbox,
    store,
    teamsApi: gateFeatureLevel(createTeamsApi(apiOptions), 'TeamsApi', effectiveLevel),
    directoryApi: gateFeatureLevel(createDirectoryApi(apiOptions), 'DirectoryApi', effectiveLevel),
    searchApi: gateFeatureLevel(createSearchApi(apiOptions), 'SearchApi', effectiveLevel),
    opsApi: createOpsApi(apiOptions),

    on: (event, listener) => events.on(event, listener),
    once: (event, listener) => events.once(event, listener),
    off: (event, listener) => {
      events.off(event, listener);
    },
    listenerCount: (event) => events.listenerCount(event),

    async start() {
      const entries = await engine.open(options.userId);
      outbox.load(entries);
      ws.connect();
    },

    stop() {
      ws.close('client-close');
      engine.dispose();
      outbox.dispose();
      store.dispose();
      for (const state of reads.values()) state.timer.clear();
      reads.clear();
    },

    shutdown: () => notImplementedAsync('ChatClient.shutdown', ENGINE_OWNER),

    // The M2 queue is the outbox (pending and failed sends); m3-client-engine adds the operations.
    hasPendingOperations: () => outbox.list().length > 0,

    send(conversationId, body, metadata = '', extras) {
      if (isM3Send(extras)) {
        return notImplementedAsync('ChatClient.send (M3 extras)', ENGINE_OWNER);
      }
      return outbox.send(lower(conversationId), body, metadata);
    },
    retrySend: (clientMsgId) => outbox.retry(clientMsgId),
    discardSend: (clientMsgId) => outbox.discard(clientMsgId),

    async deleteMessage(conversationId, message) {
      if (typeof message !== 'string')
        notImplemented('ChatClient.deleteMessage (M3)', ENGINE_OWNER);
      const cid = lower(conversationId);
      const mid = lower(message);
      const ack = await ws.request({
        case: 'deleteMessage',
        value: create(DeleteMessageSchema, { conversationId: cid, messageId: mid }),
      });
      await engine.applyDeleteAck(cid, mid, ack.rev);
    },

    editMessage: () => notImplementedAsync('ChatClient.editMessage', ENGINE_OWNER),
    addReaction: () => notImplementedAsync('ChatClient.addReaction', ENGINE_OWNER),
    removeReaction: () => notImplementedAsync('ChatClient.removeReaction', ENGINE_OWNER),

    markRead(conversationId, seq) {
      const cid = lower(conversationId);
      const known = engine.conversation(cid);
      if (known !== undefined && seq <= known.lastReadSeq) return;
      void engine.markReadLocal(cid, seq).catch(() => undefined);
      let state = reads.get(cid);
      if (state === undefined) {
        state = {
          sentAt: Number.NEGATIVE_INFINITY,
          pending: null,
          timer: new OneShotTimer(timers),
        };
        reads.set(cid, state);
      }
      state.pending = state.pending === null || seq > state.pending ? seq : state.pending;
      flushRead(cid);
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
      lastTyping.set(cid, now);
      ws.send({ case: 'typing', value: create(TypingSchema, { conversationId: cid }) });
    },

    async subscribePresence(userIds) {
      const ids = userIds.map(lower);
      presenceSet = ids;
      await requestPresence(ids);
    },

    listMessages: (conversationId, query) => engine.listMessages(lower(conversationId), query),
    loadOlder: (conversationId, limit) => engine.loadOlder(lower(conversationId), limit),
    reconcile: () => engine.reconcile(),

    messageViews: () => notImplementedAsync('ChatClient.messageViews', ENGINE_OWNER),
    messageView: () => notImplementedAsync('ChatClient.messageView', ENGINE_OWNER),
    threadViews: () => notImplementedAsync('ChatClient.threadViews', ENGINE_OWNER),
    loadThread: () => notImplementedAsync('ChatClient.loadThread', ENGINE_OWNER),
    loadAround: () => notImplementedAsync('ChatClient.loadAround', ENGINE_OWNER),
    timelineViews: () => notImplementedAsync('ChatClient.timelineViews', ENGINE_OWNER),
    activityViews: () => notImplementedAsync('ChatClient.activityViews', ENGINE_OWNER),

    refreshTeams: () => notImplementedAsync('ChatClient.refreshTeams', ENGINE_OWNER),
    createTeam: () => notImplementedAsync('ChatClient.createTeam', ENGINE_OWNER),
    createChannel: () => notImplementedAsync('ChatClient.createChannel', ENGINE_OWNER),
    joinChannel: () => notImplementedAsync('ChatClient.joinChannel', ENGINE_OWNER),
    updateConversationSettings: () =>
      notImplementedAsync('ChatClient.updateConversationSettings', ENGINE_OWNER),

    runLossAudit: () => notImplementedAsync('ChatClient.runLossAudit', ENGINE_OWNER),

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
}
