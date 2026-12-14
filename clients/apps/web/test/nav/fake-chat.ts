// A hand-driven stand-in for the parts of ChatClient the navigation screens read: the store, the
// stored messages, the directory search and the conversation creation. `@yanki/test-utils` is not
// a dependency of the web app (the lockfile is frozen), so the screens' tests drive this instead.
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import type {
  ChatClient,
  ChatState,
  ConversationView,
  DirectoryUser,
  MessageQuery,
  MessageView,
  StoredMessage,
} from '@yanki/core';
import { DirectoryCache } from '@yanki/hooks';

export const SELF = '0193a2b4-0000-7000-8000-00000000000a';
export const OTHER = '0193a2b4-0000-7000-8000-00000000000b';

export function view(id: string, patch: Partial<ConversationView> = {}): ConversationView {
  return {
    id,
    synced: true,
    type: 'group',
    title: `Group ${id}`,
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

export function message(
  conversationId: string,
  seq: number,
  patch: Partial<StoredMessage> = {},
): StoredMessage {
  return {
    id: `m-${conversationId}-${String(seq)}`,
    conversationId,
    seq: BigInt(seq),
    rev: 0n,
    senderId: OTHER,
    clientMsgId: `c-${String(seq)}`,
    body: `body ${String(seq)}`,
    metadata: '',
    createdAt: seq,
    ...patch,
  };
}

/** A stored message as its view shows it; `patch` adds a pending layer. */
export function viewOf(message: StoredMessage, patch: Partial<MessageView> = {}): MessageView {
  return {
    conversationId: message.conversationId,
    clientMsgId: message.clientMsgId,
    id: message.id,
    seq: message.seq,
    stored: message,
    displayBody: message.body,
    ...(message.mentions === undefined ? {} : { displayMentions: message.mentions }),
    ...(message.attachments === undefined ? {} : { attachments: message.attachments }),
    displayReactions: [],
    myReactions: new Map(),
    pending: [],
    failed: false,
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
    featureLevelKnown: true,
    limits: DEFAULT_MESSAGE_LIMITS,
    teams: [],
    activityVersion: 0,
    listSynced: true,
  };
  private readonly views = new Map<string, ConversationView>();
  private readonly listeners = new Set<() => void>();
  readonly stored = new Map<string, StoredMessage[]>();
  /** A pending layer per message id (an own edit or delete in the queue). */
  readonly layers = new Map<string, Partial<MessageView>>();
  readonly searches: string[] = [];
  searchResult: DirectoryUser[] = [];
  readonly dmRequests: string[] = [];
  readonly groupRequests: { members: readonly string[]; title?: string; requestId?: string }[] = [];
  /** The connection's `Welcome` (`client.ws.welcome`); `null`: not open. Calls are not announced. */
  welcome: ChatClient['ws']['welcome'] = null;
  readonly client: ChatClient;
  readonly directory = new DirectoryCache({ resolve: () => Promise.resolve([]) });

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
    // eslint-disable-next-line @typescript-eslint/no-this-alias -- the getter reads the field
    const self = this;
    const client: Partial<ChatClient> = {
      store,
      ws: {
        get welcome() {
          return self.welcome;
        },
      } as ChatClient['ws'],
      listMessages: (id: string, query: MessageQuery) => {
        let all = this.stored.get(id) ?? [];
        const before = query.beforeSeq;
        if (before !== undefined) all = all.filter((m) => m.seq < before);
        return Promise.resolve(all.slice(Math.max(0, all.length - query.limit)));
      },
      messageViews: (id: string, query: MessageQuery) => {
        let all = (this.stored.get(id) ?? []).filter(
          (m) => query.roots !== true || m.parentId === undefined,
        );
        const before = query.beforeSeq;
        if (before !== undefined) all = all.filter((m) => m.seq < before);
        return Promise.resolve(
          all
            .slice(Math.max(0, all.length - query.limit))
            .map((m) => viewOf(m, this.layers.get(m.id))),
        );
      },
      subscribePresence: () => Promise.resolve(),
      focus: () => Promise.resolve(),
      directoryApi: {
        resolve: () => Promise.resolve([]),
        search: (query: string) => {
          this.searches.push(query);
          return Promise.resolve(this.searchResult);
        },
      },
      createDm: (userId: string) => {
        this.dmRequests.push(userId);
        const created = view(`dm-${userId}`, { type: 'dm', dmPeerId: userId });
        this.put(created);
        return Promise.resolve({
          created: true,
          conversation: { id: created.id } as never,
        });
      },
      createGroup: (members: readonly string[], title?: string, requestId?: string) => {
        this.groupRequests.push({
          members,
          ...(title === undefined ? {} : { title }),
          ...(requestId === undefined ? {} : { requestId }),
        });
        return Promise.reject(new Error('lost answer'));
      },
    };
    this.client = client as ChatClient;
    this.directory.setEnabled(true);
  }

  put(next: ConversationView): void {
    this.views.set(next.id, next);
    this.publish({});
  }

  /** The store drops a conversation (the user left it, here or elsewhere). */
  drop(id: string): void {
    this.views.delete(id);
    this.publish({});
  }

  patch(id: string, patch: Partial<ConversationView>): void {
    const current = this.views.get(id);
    if (current === undefined) throw new Error(`no view ${id}`);
    this.put({ ...current, ...patch });
  }

  publish(partial: Partial<ChatState>): void {
    const conversations = [...this.views.values()].sort(
      (a, b) => (b.lastMessageAt ?? 0) - (a.lastMessageAt ?? 0),
    );
    this.state = { ...this.state, conversations, ...partial };
    for (const listener of [...this.listeners]) listener();
  }
}
