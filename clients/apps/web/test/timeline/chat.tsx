// A hand-driven chat client for the timeline and composer tests: the store, the stored messages of
// a conversation, the read cursor and the calls the screens make. Tests change it and look at what
// the screens show, send and re-render.
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import type {
  ChatClient,
  ChatState,
  ConversationView,
  MessageQuery,
  OutboxEntry,
  StoredMessage,
} from '@yanki/core';
import { ChatClientProvider, DirectoryCache, DirectoryProvider } from '@yanki/hooks';
import type { ReactNode } from 'react';
import { VirtuosoMockContext } from 'react-virtuoso';
import { UiProvider } from '../../src/ui/index.ts';

export const SELF = '0193a2b4-0000-7000-8000-00000000000a';
export const OTHER = '0193a2b4-0000-7000-8000-00000000000b';
export const CONVERSATION = '0193a2b4-0000-7000-8000-0000000000c1';
/** 2026-11-30 10:00 local time: the messages' clock. */
export const T0 = new Date(2026, 10, 30, 10, 0).getTime();

export function conversationView(patch: Partial<ConversationView> = {}): ConversationView {
  return {
    id: CONVERSATION,
    synced: true,
    type: 'dm',
    dmPeerId: OTHER,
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

export function message(seq: number, patch: Partial<StoredMessage> = {}): StoredMessage {
  return {
    id: `0193a2b4-0000-7000-9000-${String(seq).padStart(12, '0')}`,
    conversationId: CONVERSATION,
    seq: BigInt(seq),
    rev: 0n,
    senderId: OTHER,
    clientMsgId: `0193a2b4-0000-7000-a000-${String(seq).padStart(12, '0')}`,
    body: `message ${String(seq)}`,
    metadata: '',
    // A new sender group every ten messages (ten minutes apart), one minute between messages.
    createdAt: T0 + seq * 60_000,
    ...patch,
  };
}

export function pendingSend(clientMsgId: string, patch: Partial<OutboxEntry> = {}): OutboxEntry {
  return {
    clientMsgId,
    conversationId: CONVERSATION,
    body: 'on its way',
    metadata: '',
    createdAt: T0,
    order: 1,
    state: 'pending',
    ...patch,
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
  private view = conversationView();
  private readonly listeners = new Set<() => void>();
  stored: StoredMessage[] = [];
  readonly reads: bigint[] = [];
  readonly sends: string[] = [];
  readonly typings: string[] = [];
  /** While set, `send` rejects as the core does when the store cannot be written. */
  sendFails = false;
  readonly client: ChatClient;
  readonly directory = new DirectoryCache({
    resolve: (ids) =>
      Promise.resolve(ids.map((id) => ({ id, displayName: `Name ${id.slice(-2)}`, active: true }))),
  });

  constructor() {
    const store = {
      getState: () => this.state,
      subscribe: (listener: () => void) => {
        this.listeners.add(listener);
        return () => {
          this.listeners.delete(listener);
        };
      },
      conversation: (id: string) => (id === CONVERSATION ? this.view : undefined),
      dispose: () => undefined,
    };
    const client: Partial<ChatClient> = {
      store,
      listMessages: (_id: string, query: MessageQuery) => Promise.resolve(this.window(query)),
      loadOlder: () => Promise.resolve(false),
      markRead: (_id: string, seq: bigint) => {
        this.reads.push(seq);
      },
      focus: () => Promise.resolve(),
      subscribePresence: () => Promise.resolve(),
      typing: (id: string) => {
        this.typings.push(id);
      },
      send: (_id: string, body: string) => {
        if (this.sendFails) return Promise.reject(new Error('storage failed'));
        this.sends.push(body);
        return Promise.resolve('client-msg-id');
      },
      retrySend: () => Promise.resolve(),
      discardSend: () => Promise.resolve(),
    };
    this.client = client as ChatClient;
    this.directory.setEnabled(true);
  }

  /** Stores messages (a new version of the conversation's messages). */
  add(...messages: StoredMessage[]): void {
    this.stored = [...this.stored, ...messages].sort((a, b) => Number(a.seq - b.seq));
    const last = this.stored.at(-1);
    this.patch({
      lastSeq: last?.seq ?? 0n,
      messagesVersion: this.view.messagesVersion + 1,
    });
  }

  patch(patch: Partial<ConversationView>): void {
    this.view = { ...this.view, ...patch };
    this.publish({ conversations: [this.view] });
  }

  publish(partial: Partial<ChatState>): void {
    this.state = { ...this.state, ...partial };
    for (const listener of [...this.listeners]) listener();
  }

  private window(query: MessageQuery): StoredMessage[] {
    const all = this.stored;
    if (query.afterSeq !== undefined) {
      const after = query.afterSeq;
      return all.filter((m) => m.seq > after).slice(0, query.limit);
    }
    const before = query.beforeSeq;
    const below = before === undefined ? all : all.filter((m) => m.seq < before);
    return below.slice(Math.max(0, below.length - query.limit));
  }
}

/**
 * The providers of a signed-in screen, with a virtual list that renders in jsdom: the viewport holds
 * every row of a test, so no row leaves or enters the rendered range while a test looks.
 */
export function providers(chat: FakeChat) {
  return function Providers({ children }: { children: ReactNode }) {
    return (
      <UiProvider>
        <ChatClientProvider client={chat.client}>
          <DirectoryProvider cache={chat.directory}>
            <VirtuosoMockContext value={{ viewportHeight: 4000, itemHeight: 40 }}>
              {children}
            </VirtuosoMockContext>
          </DirectoryProvider>
        </ChatClientProvider>
      </UiProvider>
    );
  };
}
