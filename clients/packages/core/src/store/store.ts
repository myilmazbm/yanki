import type { ServerFrame } from '@yanki/protocol/v1';
import type { Team } from '../api/types.js';
import type { OperationKind } from '../outbox/operations.js';
import type { Outbox } from '../outbox/outbox.js';
import type {
  ChannelVisibility,
  ConversationRole,
  ConversationType,
  MessageMentions,
  NotifyLevel,
  OutboxEntry,
  ReactionGroup,
  StoredConversation,
  StoredMessage,
  ThreadSummary,
} from '../storage/Storage.js';
import type { PresenceChange, SyncChange, SyncEngine } from '../sync/engine.js';
import type { TimerHandle, TimerHost } from '../time.js';
import type { WsClient, WsClientState } from '../ws/types.js';
import type { MessageLimits } from '../outbox/validate.js';
import { DEFAULT_MESSAGE_LIMITS, messageLimitsFrom } from '../outbox/validate.js';

/** A conversation as the UI shows it. */
export interface ConversationView {
  id: string;
  /** `false` until a `/sync` listed it (an event arrived first). */
  synced: boolean;
  type?: ConversationType;
  role?: ConversationRole;
  title?: string;
  dmPeerId?: string;
  lastSeq: bigint;
  lastReadSeq: bigint;
  /**
   * The client's unread count (docs/protocol.md "Okunmamış sayısı (istemci)"):
   * `max(0, (L − lastReadSeq) − |X|)` with `L = max(lastSeq, W)` and `X` the held messages above
   * the cursor that are replies or the user's own. Until `m3-client-engine` derives it, it is
   * M2's `lastSeq − lastReadSeq` (never negative), which is only an upper bound.
   */
  unread: bigint;
  lastMessageAt?: number;
  membersStale: boolean;
  /**
   * Grows whenever any view of this conversation's messages may have changed: the stored
   * messages, the pending layer (an operation queued, acknowledged or failed), "my reaction"
   * facts, thread bases and other local facts (`StoredMessageLocal`). `messageViews`,
   * `messageView` and `threadViews` are pull-only: re-read them when it grows, and only then.
   */
  messagesVersion: number;
  /** Sends of this conversation not stored as messages yet (pending or failed), send order. */
  outbox: readonly OutboxEntry[];

  // ---- M3 (docs/protocol.md "HTTP API (M3)", "Mention ve sayaçlar (T4)", "Thread (T1)")
  teamId?: string;
  visibility?: ChannelVisibility;
  general?: boolean;
  topic?: string;
  archived?: boolean;
  muted?: boolean;
  notifyLevel?: NotifyLevel;
  /**
   * The effective role in a team channel: the stored role, or `owner` when the caller owns the
   * team (P4). Absent outside team channels and before the teams are read.
   */
  effectiveRole?: ConversationRole;
  /**
   * The mention counter by the client's formula `B + |marked above Bs|` (T4). 0 below feature
   * level 3, where no message carries mentions.
   */
  mentionCount: number;
  /**
   * The everyone indicator: `E > lastReadSeq`, unless the message at `E` is the caller's own.
   * `false` below feature level 3.
   */
  everyoneMention: boolean;
}

/**
 * The caller's "my reaction" state for one emoji ("Benim tepkim"): `unknown` when no source said
 * anything yet; the app shows it as not reacted (pressing sends an idempotent `AddReaction`).
 */
export type MyReactionState = 'yes' | 'no' | 'unknown';

/**
 * A message as the UI shows it (docs/protocol.md "İstemci görünümünün sözlüğü"): the stored state
 * (rev rule applied, no layer) plus what the client derives and the pending layer (rule 7).
 */
export interface MessageView {
  conversationId: string;
  clientMsgId: string;
  /** Absent for a send whose `Ack` has not arrived (the message is the outbox entry). */
  id?: string;
  /** Absent for a send whose `Ack` has not arrived. */
  seq?: bigint;
  /** The stored state; absent for a send whose `Ack` has not arrived. */
  stored?: StoredMessage;
  /** The body with the pending layer applied (an edit in the queue or awaiting its state). */
  displayBody: string;
  /** The mention list with the pending layer applied. */
  displayMentions?: MessageMentions;
  /** The reaction summary with the pending layer applied (added or removed own reactions). */
  displayReactions: readonly ReactionGroup[];
  /** "My reaction" per emoji of `displayReactions` and of the layer. */
  myReactions: ReadonlyMap<string, MyReactionState>;
  /**
   * A root's shown thread summary ("Thread (T1)" rule 3); absent without a base. When
   * `threadStale`, it is the base alone (`b < H`): read the root or the thread page when shown.
   */
  thread?: ThreadSummary;
  threadStale?: boolean;
  /** Kinds of the operations on this message in the queue or awaiting their state, in order. */
  pending: readonly OperationKind[];
  /** The send or an operation on this message failed permanently. */
  failed: boolean;
}

/**
 * A team with the channels the caller is a member of (the sidebar's team tree): General first,
 * then by folded title (`foldName`), ties by id. Channels the caller is not in are read with
 * `TeamsApi.channels` when the channel browser opens (P5).
 */
export interface TeamView {
  team: Team;
  /** Conversation ids of {@link ConversationView}s with this `teamId`. */
  channelIds: readonly string[];
}

/** One immutable snapshot of the client state. A new object after every change. */
export interface ChatState {
  connection: WsClientState;
  userId: string | null;
  /** Newest message first; conversations without messages last. */
  conversations: readonly ConversationView[];
  /** `conversationId → users typing there`. */
  typing: ReadonlyMap<string, readonly string[]>;
  /** `userId → online`, for the subscribed users. */
  presence: ReadonlyMap<string, boolean>;
  /**
   * `featureLevel` of the latest `Welcome` (0 before the first and from an M2 node). M3 views and
   * actions are open only at `FEATURE_LEVEL_M3` or above (T8). Open for the lead (seams review C8):
   * whether this becomes the effective level `min(Welcome, CLIENT_FEATURE_LEVEL)`, which one gate
   * the web packages share, and whether the user directory waits for the level raise.
   */
  featureLevel: number;
  /**
   * The limits of the latest `Welcome` (`messageLimitsFrom`; {@link DEFAULT_MESSAGE_LIMITS} before
   * the first): the composer counter, the edit window, the mention and reaction caps. The same
   * values the core's own checks apply.
   */
  limits: Readonly<MessageLimits>;
  /** The caller's teams (`GET /api/v1/teams`); empty below feature level 3. */
  teams: readonly TeamView[];
}

/**
 * A subscribable plain store (T11: the core has no runtime dependency; the web app binds it to
 * Zustand or `useSyncExternalStore`). `getState()` returns the same object until something
 * changes.
 */
export interface ChatStore {
  getState(): ChatState;
  /** `listener` runs after every change. Returns the unsubscribe function. */
  subscribe(listener: () => void): () => void;
  /** The view of one conversation. */
  conversation(id: string): ConversationView | undefined;
  dispose(): void;
}

export interface ChatStoreOptions {
  engine: SyncEngine;
  outbox: Outbox;
  ws: WsClient;
  timers: TimerHost;
  /** A typing indicator disappears this long after the last one (docs/protocol.md). Default 5 s. */
  typingTtlMs?: number;
}

const TYPING_TTL_MS = 5_000;

function compareViews(a: ConversationView, b: ConversationView): number {
  const ta = a.lastMessageAt ?? Number.NEGATIVE_INFINITY;
  const tb = b.lastMessageAt ?? Number.NEGATIVE_INFINITY;
  if (ta !== tb) return tb - ta;
  return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

/** Creates the store and subscribes it to the engine, the outbox and the WebSocket client. */
export function createChatStore(options: ChatStoreOptions): ChatStore {
  const { engine, outbox, ws, timers } = options;
  const typingTtlMs = options.typingTtlMs ?? TYPING_TTL_MS;
  const listeners = new Set<() => void>();
  const versions = new Map<string, number>();
  const views = new Map<string, ConversationView>();
  /** `conversationId → userId → expiry timer`. */
  const typingTimers = new Map<string, Map<string, TimerHandle>>();
  const presence = new Map<string, boolean>();
  let outboxByConversation = new Map<string, OutboxEntry[]>();
  let state: ChatState = {
    connection: ws.state,
    userId: engine.currentUserId,
    conversations: [],
    typing: new Map(),
    presence: new Map(),
    featureLevel: 0,
    limits: DEFAULT_MESSAGE_LIMITS,
    teams: [],
  };

  function viewOf(c: StoredConversation): ConversationView {
    const view: ConversationView = {
      id: c.id,
      synced: c.synced,
      lastSeq: c.lastSeq,
      lastReadSeq: c.lastReadSeq,
      unread: c.lastSeq > c.lastReadSeq ? c.lastSeq - c.lastReadSeq : 0n,
      membersStale: c.membersStale,
      messagesVersion: versions.get(c.id) ?? 0,
      outbox: outboxByConversation.get(c.id) ?? [],
      // No message carries a mention below feature level 3; m3-client-engine derives both (T4).
      mentionCount: 0,
      everyoneMention: false,
    };
    if (c.type !== undefined) view.type = c.type;
    if (c.role !== undefined) view.role = c.role;
    if (c.title !== undefined) view.title = c.title;
    if (c.dmPeerId !== undefined) view.dmPeerId = c.dmPeerId;
    if (c.lastMessageAt !== undefined) view.lastMessageAt = c.lastMessageAt;
    return view;
  }

  function refresh(ids: Iterable<string>): void {
    for (const id of ids) {
      const c = engine.conversation(id);
      if (c === undefined) views.delete(id);
      else views.set(id, viewOf(c));
    }
  }

  function typingSnapshot(): ReadonlyMap<string, readonly string[]> {
    const snapshot = new Map<string, readonly string[]>();
    for (const [conversationId, users] of typingTimers) {
      if (users.size > 0) snapshot.set(conversationId, [...users.keys()]);
    }
    return snapshot;
  }

  function publish(partial: Partial<ChatState>): void {
    state = {
      ...state,
      conversations: [...views.values()].sort(compareViews),
      userId: engine.currentUserId,
      ...partial,
    };
    for (const listener of [...listeners]) {
      try {
        listener();
      } catch {
        // A UI listener must not break the client.
      }
    }
  }

  function stopTyping(conversationId: string, userId: string): boolean {
    const users = typingTimers.get(conversationId);
    const timer = users?.get(userId);
    if (users === undefined || timer === undefined) return false;
    timers.clearTimeout(timer);
    users.delete(userId);
    if (users.size === 0) typingTimers.delete(conversationId);
    return true;
  }

  function onTyping(conversationId: string, userId: string): void {
    stopTyping(conversationId, userId);
    let users = typingTimers.get(conversationId);
    if (users === undefined) {
      users = new Map();
      typingTimers.set(conversationId, users);
    }
    users.set(
      userId,
      timers.setTimeout(() => {
        if (stopTyping(conversationId, userId)) publish({ typing: typingSnapshot() });
      }, typingTtlMs),
    );
    publish({ typing: typingSnapshot() });
  }

  function onFrame(frame: ServerFrame): void {
    // The indicator goes away as soon as that user's message arrives.
    if (frame.body.case !== 'messageAppended' || frame.body.value.message === undefined) return;
    const message = frame.body.value.message;
    if (stopTyping(message.conversationId.toLowerCase(), message.senderId.toLowerCase())) {
      publish({ typing: typingSnapshot() });
    }
  }

  function onChanged(change: SyncChange): void {
    for (const id of change.messages) versions.set(id, (versions.get(id) ?? 0) + 1);
    for (const id of change.removed) {
      versions.delete(id);
      for (const userId of [...(typingTimers.get(id)?.keys() ?? [])]) stopTyping(id, userId);
    }
    refresh(new Set([...change.conversations, ...change.messages]));
    publish({ typing: typingSnapshot() });
  }

  function onPresence(entries: readonly PresenceChange[]): void {
    for (const entry of entries) presence.set(entry.userId, entry.online);
    publish({ presence: new Map(presence) });
  }

  function onOutbox(): void {
    const next = new Map<string, OutboxEntry[]>();
    for (const entry of outbox.list()) {
      const list = next.get(entry.conversationId) ?? [];
      list.push(entry);
      next.set(entry.conversationId, list);
    }
    const touched = new Set([...outboxByConversation.keys(), ...next.keys()]);
    outboxByConversation = next;
    refresh(touched);
    publish({});
  }

  const unsubscribers = [
    engine.on('changed', onChanged),
    engine.on('typing', onTyping),
    engine.on('presence', onPresence),
    engine.on('reset', () => {
      views.clear();
      versions.clear();
      publish({});
    }),
    outbox.on('changed', onOutbox),
    ws.on('frame', onFrame),
    ws.on('stateChange', (connection) => {
      publish({ connection });
    }),
    ws.on('welcome', (welcome) => {
      const limits = messageLimitsFrom(welcome.limits);
      const same = (Object.keys(limits) as (keyof MessageLimits)[]).every(
        (key) => limits[key] === state.limits[key],
      );
      if (welcome.featureLevel !== state.featureLevel || !same)
        publish({ featureLevel: welcome.featureLevel, limits: same ? state.limits : limits });
    }),
  ];
  onOutbox();
  refresh(engine.conversations().map((c) => c.id));
  publish({});

  return {
    getState: () => state,
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    conversation: (id) => views.get(id),
    dispose() {
      for (const unsubscribe of unsubscribers) unsubscribe();
      for (const [conversationId, users] of typingTimers) {
        for (const userId of [...users.keys()]) stopTyping(conversationId, userId);
      }
      listeners.clear();
    },
  };
}
