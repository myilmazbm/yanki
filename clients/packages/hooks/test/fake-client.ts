// A hand-driven stand-in for the parts of ChatClient the hooks read: the store, the stored
// messages of a conversation and the read cursor. Tests change it and watch what re-renders.
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import type {
  ChatClient,
  ChatState,
  ConversationView,
  MessageQuery,
  MessageView,
  OutboxEntry,
  StoredMessage,
} from '@yanki/core';

export const SELF = '0193a2b4-0000-7000-8000-00000000000a';
export const OTHER = '0193a2b4-0000-7000-8000-00000000000b';

export function conversationView(
  id: string,
  patch: Partial<ConversationView> = {},
): ConversationView {
  return {
    id,
    synced: true,
    lastSeq: 0n,
    lastReadSeq: 0n,
    unread: 0n,
    membersStale: false,
    messagesVersion: 0,
    outbox: [],
    mentionCount: 0,
    everyoneMention: false,
    detachedRanges: [],
    ...patch,
  };
}

export function message(conversationId: string, seq: number, senderId = OTHER): StoredMessage {
  return {
    id: `m-${String(seq)}`,
    conversationId,
    seq: BigInt(seq),
    rev: 0n,
    senderId,
    clientMsgId: `c-${String(seq)}`,
    body: `body ${String(seq)}`,
    metadata: '',
    createdAt: seq,
  };
}

export function outboxEntry(
  conversationId: string,
  clientMsgId: string,
  order: number,
): OutboxEntry {
  return {
    clientMsgId,
    conversationId,
    body: 'pending',
    metadata: '',
    createdAt: order,
    order,
    state: 'pending',
  };
}

export class FakeChat {
  private state: ChatState = {
    connection: 'open',
    userId: SELF,
    conversations: [],
    typing: new Map(),
    presence: new Map(),
    featureLevel: 3,
    limits: DEFAULT_MESSAGE_LIMITS,
    teams: [],
    activityVersion: 0,
  };
  private readonly views = new Map<string, ConversationView>();
  private readonly listeners = new Set<() => void>();
  /** Stored messages per conversation, `seq` ascending. */
  readonly stored = new Map<string, StoredMessage[]>();
  /** What `loadOlder` brings from the "server", per conversation, `seq` ascending. */
  readonly server = new Map<string, StoredMessage[]>();
  readonly reads: [string, bigint][] = [];
  /** Every `focus` request, in order. */
  readonly focused: (readonly string[])[] = [];
  /** While set, `focus` is refused (`NOT_FOUND`, not connected). */
  focusFails = false;
  readonly client: ChatClient;

  constructor() {
    const store = {
      getState: () => this.state,
      subscribe: (listener: () => void) => {
        this.listeners.add(listener);
        return () => {
          this.listeners.delete(listener);
        };
      },
      conversation: (id: string) => this.views.get(id),
      dispose: () => undefined,
    };
    const client: Partial<ChatClient> = {
      store,
      // H: the live window holds every message above the lowest stored one (no detached range).
      engine: {
        conversation: (id: string) => {
          const lowest = this.stored.get(id)?.at(0)?.seq;
          const below = (this.server.get(id)?.length ?? 0) > 0;
          return {
            historyFrontier: below && lowest !== undefined ? lowest - 1n : 0n,
            visibleFromSeq: 1n,
          };
        },
      } as unknown as ChatClient['engine'],
      listMessages: (id: string, query: MessageQuery) => Promise.resolve(this.window(id, query)),
      messageViews: (id: string, query: MessageQuery) =>
        Promise.resolve(this.window(id, query).map(viewOf)),
      reconcile: () => Promise.resolve(),
      loadOlder: (id: string, limit = 50) => {
        const older = this.server.get(id) ?? [];
        const page = older.splice(Math.max(0, older.length - limit));
        this.stored.set(id, [...page, ...(this.stored.get(id) ?? [])]);
        return Promise.resolve(older.length > 0);
      },
      markRead: (id: string, seq: bigint) => {
        this.reads.push([id, seq]);
      },
      focus: (ids: readonly string[]) => {
        this.focused.push([...ids]);
        return this.focusFails ? Promise.reject(new Error('refused')) : Promise.resolve();
      },
      subscribePresence: () => Promise.resolve(),
    };
    this.client = client as ChatClient;
  }

  /** Replaces (or adds) one conversation's view; the others keep their objects. */
  put(view: ConversationView): void {
    this.views.set(view.id, view);
    this.publish({});
  }

  patch(id: string, patch: Partial<ConversationView>): void {
    const view = this.views.get(id);
    if (view === undefined) throw new Error(`no view ${id}`);
    this.put({ ...view, ...patch });
  }

  publish(partial: Partial<ChatState>): void {
    const conversations = [...this.views.values()].sort(
      (a, b) => (b.lastMessageAt ?? 0) - (a.lastMessageAt ?? 0),
    );
    this.state = { ...this.state, conversations, ...partial };
    for (const listener of [...this.listeners]) listener();
  }

  private window(id: string, query: MessageQuery): StoredMessage[] {
    const all = (this.stored.get(id) ?? []).filter(
      (m) => query.roots !== true || m.parentId === undefined,
    );
    if (query.afterSeq !== undefined) {
      const after = query.afterSeq;
      return all
        .filter((m) => m.seq > after)
        .slice(0, query.limit)
        .map((m) => ({ ...m }));
    }
    const below =
      query.beforeSeq === undefined ? all : all.filter((m) => m.seq < (query.beforeSeq ?? 0n));
    return below.slice(Math.max(0, below.length - query.limit)).map((m) => ({ ...m }));
  }
}

/** A stored message as its view shows it (no pending layer). */
export function viewOf(message: StoredMessage): MessageView {
  return {
    conversationId: message.conversationId,
    clientMsgId: message.clientMsgId,
    id: message.id,
    seq: message.seq,
    stored: message,
    displayBody: message.body,
    displayReactions: [],
    myReactions: new Map(),
    pending: [],
    failed: false,
  };
}
