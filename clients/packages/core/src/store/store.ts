import type { ServerFrame } from '@yanki/protocol/v1';
import type { Outbox } from '../outbox/outbox.js';
import type {
  ConversationRole,
  ConversationType,
  OutboxEntry,
  StoredConversation,
} from '../storage/Storage.js';
import type { PresenceChange, SyncChange, SyncEngine } from '../sync/engine.js';
import type { TimerHandle, TimerHost } from '../time.js';
import type { WsClient, WsClientState } from '../ws/types.js';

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
  /** `lastSeq − lastReadSeq`, never negative. */
  unread: bigint;
  lastMessageAt?: number;
  membersStale: boolean;
  /** Grows whenever this conversation's stored messages change; re-read them then. */
  messagesVersion: number;
  /** Sends of this conversation not stored as messages yet (pending or failed), send order. */
  outbox: readonly OutboxEntry[];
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
