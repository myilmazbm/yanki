import { create } from '@bufbuild/protobuf';
import {
  DeleteMessageSchema,
  FocusSchema,
  MarkReadSchema,
  PresenceSubscribeSchema,
  TypingSchema,
} from '@yanki/protocol/v1';
import type { HttpFetch } from '../auth/http.js';
import { createChatApi } from '../api/client.js';
import type { ChatApi } from '../api/client.js';
import type { AddMembersResult, CreatedConversation, MembersResult } from '../api/types.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import { Outbox } from '../outbox/outbox.js';
import type { SendLimits } from '../outbox/validate.js';
import { DEFAULT_SEND_LIMITS } from '../outbox/validate.js';
import type { MessageQuery, Storage, StoredMessage } from '../storage/Storage.js';
import { createChatStore } from '../store/store.js';
import type { ChatStore } from '../store/store.js';
import { systemTimerHost } from '../time.js';
import type { TimerHost } from '../time.js';
import { createUuidV7 } from '../uuid.js';
import { createWsClient } from '../ws/client.js';
import type { ClientDescriptor, WsClient, WsClientOptions } from '../ws/types.js';
import type { WebSocketFactory } from '../ws/WebSocketLike.js';
import { SyncEngine } from './engine.js';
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
  /** Further WebSocket client options (timeouts, backoff). */
  ws?: Pick<
    WsClientOptions,
    'requestTimeoutMs' | 'pongTimeoutMs' | 'backoff' | 'retryOnAuthFailure'
  >;
}

/**
 * The Yanki client: one WebSocket session, the chat HTTP API, the sync engine (the single write
 * path), the durable outbox and the subscribable store, wired together.
 */
export interface ChatClient {
  readonly ws: WsClient;
  readonly api: ChatApi;
  readonly engine: SyncEngine;
  readonly outbox: Outbox;
  readonly store: ChatStore;
  /** Open the store, resume the outbox and connect. */
  start(): Promise<void>;
  /** Close the session (Bye) and stop every timer. The store keeps what was committed. */
  stop(): void;

  /** Queue a message; resolves with its `clientMsgId` once durable. */
  send(conversationId: string, body: string, metadata?: string): Promise<string>;
  retrySend(clientMsgId: string): Promise<void>;
  discardSend(clientMsgId: string): Promise<void>;
  /** Delete an own message (K5). Rejects with the server's error. */
  deleteMessage(conversationId: string, messageId: string): Promise<void>;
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

  const api = createChatApi({
    baseUrl: options.baseUrl,
    fetch: options.fetch,
    getToken: options.getToken,
    ...(options.credentials === undefined ? {} : { credentials: options.credentials }),
  });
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
  const store = createChatStore({ engine, outbox, ws, timers });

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
    const announced = welcome.limits;
    limits = {
      maxBodyLength:
        announced !== undefined && announced.maxBodyLength > 0
          ? announced.maxBodyLength
          : DEFAULT_SEND_LIMITS.maxBodyLength,
      maxMetadataBytes:
        announced !== undefined && announced.maxMetadataBytes > 0
          ? announced.maxMetadataBytes
          : DEFAULT_SEND_LIMITS.maxMetadataBytes,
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

    send: (conversationId, body, metadata = '') =>
      outbox.send(lower(conversationId), body, metadata),
    retrySend: (clientMsgId) => outbox.retry(clientMsgId),
    discardSend: (clientMsgId) => outbox.discard(clientMsgId),

    async deleteMessage(conversationId, messageId) {
      const cid = lower(conversationId);
      const mid = lower(messageId);
      const ack = await ws.request({
        case: 'deleteMessage',
        value: create(DeleteMessageSchema, { conversationId: cid, messageId: mid }),
      });
      await engine.applyDeleteAck(cid, mid, ack.rev);
    },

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
