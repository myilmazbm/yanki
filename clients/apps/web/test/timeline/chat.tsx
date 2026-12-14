// A hand-driven chat client for the timeline and composer tests: the store, the stored messages of
// a conversation, the read cursor and the calls the screens make. Tests change it and look at what
// the screens show, send and re-render.
import { createEmitter, DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import type {
  ActivityView,
  AroundDirection,
  ChatClient,
  ChatClientEvents,
  ConversationMember,
  MessageMentions,
  ChatState,
  ConversationView,
  MessageQuery,
  MessageRef,
  MessageView,
  OutboxEntry,
  StoredMessage,
  ValueSpan,
} from '@yanki/core';
import {
  ChatClientProvider,
  DirectoryCache,
  DirectoryProvider,
  DraftProvider,
  DraftStore,
} from '@yanki/hooks';
import type { ReactNode } from 'react';
import { VirtuosoMockContext } from 'react-virtuoso';
import { mentionPickerPart } from '../../src/features/composer/parts.ts';
import { groupDetailsPart } from '../../src/features/people/parts.ts';
import { preloadReactionParts } from '../../src/features/reactions/parts.ts';
import { preloadTimelineParts } from '../../src/features/timeline/parts.ts';
import {
  messageEditorPart,
  messageListPart,
  reactButtonPart,
  threadPanelPart,
} from '../../src/shell/conversationParts.ts';
import { UiProvider } from '../../src/ui/index.ts';

export const SELF = '0193a2b4-0000-7000-8000-00000000000a';
export const OTHER = '0193a2b4-0000-7000-8000-00000000000b';
export const CONVERSATION = '0193a2b4-0000-7000-8000-0000000000c1';
export const OTHER_CONVERSATION = '0193a2b4-0000-7000-8000-0000000000c2';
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
    featureLevelKnown: true,
    limits: DEFAULT_MESSAGE_LIMITS,
    teams: [],
    activityVersion: 0,
    listSynced: false,
  };
  /** The conversations the store knows; `CONVERSATION` unless a test adds or drops one. */
  private readonly views = new Map([[CONVERSATION, conversationView()]]);
  private readonly listeners = new Set<() => void>();
  stored: StoredMessage[] = [];
  readonly reads: bigint[] = [];
  readonly sends: string[] = [];
  readonly typings: string[] = [];
  /** While set, `send` rejects as the core does when the store cannot be written. */
  sendFails = false;
  /** While set, `loadOlder` and `loadAround` reject as the core does when offline. */
  loadOlderFails = false;
  /** Messages only the server holds: `loadOlder` and `loadAround` store them. */
  serverOnly: StoredMessage[] = [];
  /** The history frontier `H`: the live window holds every message above it. */
  frontier = 0n;
  /** What `reconcile` (a `/sync`) waits for; a test may hold it. */
  synced: Promise<void> = Promise.resolve();
  /** Every `loadAround` call: `[seq, direction]`. */
  readonly arounds: [bigint, AroundDirection][] = [];
  /** The user's local store (`Storage.kv`) and the drafts kept in it. */
  readonly kv = new Map<string, string>();
  readonly kvStore = {
    get: (key: string) => Promise.resolve(this.kv.get(key)),
    set: (key: string, value: string) => {
      this.kv.set(key, value);
      return Promise.resolve();
    },
    delete: (key: string) => {
      this.kv.delete(key);
      return Promise.resolve();
    },
  };
  readonly drafts = new DraftStore({ kv: this.kvStore, saveDelayMs: 0 });
  /** The client's events (`operationFailed`, …): a test emits them. */
  readonly events = createEmitter<ChatClientEvents>();
  /** What a test lays over the view of a message (thread summary, "my reaction", the layer). */
  readonly viewPatches = new Map<string, Partial<MessageView>>();
  /** Every queued change: `[kind, messageId or clientMsgId, detail]`. */
  readonly changes: [string, string, string][] = [];
  /** Every send with its extras: `[body, parentId, mentions]`. */
  readonly sendsWith: [string, string | undefined, MessageMentions | undefined][] = [];
  /** Every thread page read: `[rootId, beforeSeq]`. */
  readonly threadReads: [string, bigint | undefined][] = [];
  /** What the next thread page read does (stores `threadPage` and answers). */
  threadPage: { hasMore: boolean; rootVisible: boolean; replies: StoredMessage[] } = {
    hasMore: false,
    rootVisible: true,
    replies: [],
  };
  /** The conversation's members (`client.members`). */
  members: ConversationMember[] = [];
  /** The Activity log's views, newest first. */
  activity: ActivityView[] = [];
  /** Every reply noted as seen (`client.noteRepliesSeen`), in order. */
  readonly seenNotes: string[] = [];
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
      conversation: (id: string) => this.views.get(id),
      dispose: () => undefined,
    };
    const client: Partial<ChatClient> = {
      store,
      // A connection that sent no `Welcome` (calls are not announced; nothing is decided about them).
      ws: { welcome: null, on: () => () => undefined } as unknown as ChatClient['ws'],
      engine: {
        conversation: () => ({ historyFrontier: this.frontier, visibleFromSeq: 1n }),
      } as unknown as ChatClient['engine'],
      listMessages: (id: string, query: MessageQuery) => Promise.resolve(this.window(id, query)),
      messageViews: (id: string, query: MessageQuery) =>
        Promise.resolve(this.window(id, query).map((m) => this.viewOf(m))),
      messageView: (id: string, ref: MessageRef) => {
        const found = this.stored.find(
          (m) =>
            m.conversationId === id &&
            ('messageId' in ref ? m.id === ref.messageId : m.clientMsgId === ref.clientMsgId),
        );
        return Promise.resolve(found === undefined ? undefined : this.viewOf(found));
      },
      threadViews: (id: string, rootId: string, query: MessageQuery) => {
        const replies = this.stored.filter((m) => m.conversationId === id && m.parentId === rootId);
        return Promise.resolve(
          replies.slice(Math.max(0, replies.length - query.limit)).map((m) => this.viewOf(m)),
        );
      },
      loadThread: (_id: string, rootId: string, query?: { beforeSeq?: bigint }) => {
        this.threadReads.push([rootId, query?.beforeSeq]);
        const page = this.threadPage;
        if (page.replies.length > 0) this.add(...page.replies);
        return Promise.resolve({ hasMore: page.hasMore, rootVisible: page.rootVisible });
      },
      editMessage: (_id: string, ref: MessageRef, body: string) => {
        this.changes.push(['edit', refText(ref), body]);
        return Promise.resolve();
      },
      deleteMessage: (_id: string, ref: string | MessageRef) => {
        this.changes.push(['delete', typeof ref === 'string' ? ref : refText(ref), '']);
        return Promise.resolve();
      },
      addReaction: (_id: string, ref: MessageRef, emoji: string) => {
        this.changes.push(['addReaction', refText(ref), emoji]);
        return Promise.resolve();
      },
      removeReaction: (_id: string, ref: MessageRef, emoji: string) => {
        this.changes.push(['removeReaction', refText(ref), emoji]);
        return Promise.resolve();
      },
      members: () => Promise.resolve({ membersRev: 1n, members: this.members }),
      activityViews: () => Promise.resolve(this.activity),
      noteRepliesSeen: (ids: readonly string[]) => {
        this.seenNotes.push(...ids);
      },
      on: (event, listener) => this.events.on(event, listener),
      off: (event, listener) => {
        this.events.off(event, listener);
      },
      // A `/sync` that answers sets the flag; one a test rejects leaves it unset.
      reconcile: () =>
        this.synced.then(() => {
          this.publish({ listSynced: true });
        }),
      loadOlder: (id: string, limit = 50) => {
        if (this.loadOlderFails) return Promise.reject(new Error('offline'));
        const below = this.serverOnly.filter((m) => m.seq <= this.frontier);
        const page = below.slice(Math.max(0, below.length - limit));
        this.serverOnly = this.serverOnly.filter((m) => !page.includes(m));
        this.frontier = page.length === below.length ? 0n : (page.at(0)?.seq ?? 1n) - 1n;
        if (page.length > 0) this.add(...page);
        else this.patch({}, id);
        return Promise.resolve(this.frontier > 0n);
      },
      loadAround: (id: string, seq: bigint, direction: AroundDirection = 'around', limit = 50) => {
        this.arounds.push([seq, direction]);
        if (this.loadOlderFails) return Promise.reject(new Error('offline'));
        const half = BigInt(Math.floor(limit / 2));
        const from =
          direction === 'newer' ? seq + 1n : seq - (direction === 'older' ? 2n * half : half);
        const to =
          direction === 'older' ? seq - 1n : seq + (direction === 'newer' ? 2n * half : half);
        const page = this.serverOnly.filter((m) => m.seq >= from && m.seq <= to);
        this.serverOnly = this.serverOnly.filter((m) => !page.includes(m));
        const view = this.views.get(id) ?? conversationView({ id });
        let ranges: ValueSpan[] = [...view.detachedRanges, { from: from < 1n ? 1n : from, to }];
        ranges.sort((a, b) => Number(a.from - b.from));
        ranges = ranges.reduce<ValueSpan[]>((out, range) => {
          const last = out.at(-1);
          if (last !== undefined && last.to + 1n >= range.from) {
            out[out.length - 1] = { from: last.from, to: range.to > last.to ? range.to : last.to };
          } else out.push(range);
          return out;
        }, []);
        // A range that reaches the live window merges into it.
        const top = ranges.at(-1);
        if (top !== undefined && top.to >= this.frontier) {
          this.frontier = top.from - 1n;
          ranges = ranges.slice(0, -1);
        }
        this.stored = [...this.stored, ...page].sort((a, b) => Number(a.seq - b.seq));
        this.patch({ detachedRanges: ranges, messagesVersion: view.messagesVersion + 1 }, id);
        return Promise.resolve({
          hasOlder: this.serverOnly.some((m) => m.seq < from),
          hasNewer: this.serverOnly.some((m) => m.seq > to && m.seq <= this.frontier),
        });
      },
      markRead: (_id: string, seq: bigint) => {
        this.reads.push(seq);
      },
      focus: () => Promise.resolve(),
      subscribePresence: () => Promise.resolve(),
      typing: (id: string) => {
        this.typings.push(id);
      },
      send: (
        _id: string,
        body: string,
        _metadata?: string,
        extras?: { parentId?: string; mentions?: MessageMentions },
      ) => {
        if (this.sendFails) return Promise.reject(new Error('storage failed'));
        this.sends.push(body);
        this.sendsWith.push([body, extras?.parentId, extras?.mentions]);
        return Promise.resolve('client-msg-id');
      },
      retrySend: () => Promise.resolve(),
      discardSend: () => Promise.resolve(),
    };
    this.client = client as ChatClient;
    this.directory.setEnabled(true);
  }

  /** Stores messages of one conversation (a new version of its messages). */
  add(...messages: StoredMessage[]): void {
    const id = messages.at(0)?.conversationId ?? CONVERSATION;
    this.stored = [...this.stored, ...messages].sort((a, b) => Number(a.seq - b.seq));
    const last = this.stored.filter((m) => m.conversationId === id).at(-1);
    this.patch(
      {
        lastSeq: last?.seq ?? 0n,
        messagesVersion: (this.views.get(id)?.messagesVersion ?? 0) + 1,
      },
      id,
    );
  }

  /** Changes a conversation's view; one the store did not know is added. */
  patch(patch: Partial<ConversationView>, id: string = CONVERSATION): void {
    this.views.set(id, { ...(this.views.get(id) ?? conversationView({ id })), ...patch });
    this.publish({ conversations: [...this.views.values()] });
  }

  /** The store drops a conversation (the user was removed from it). */
  drop(id: string): void {
    this.views.delete(id);
    this.publish({ conversations: [...this.views.values()] });
  }

  publish(partial: Partial<ChatState>): void {
    this.state = { ...this.state, ...partial };
    for (const listener of [...this.listeners]) listener();
  }

  /** A stored message's view with the test's patch laid over it. */
  viewOf(message: StoredMessage): MessageView {
    return { ...viewOf(message), ...this.viewPatches.get(message.id) };
  }

  private window(id: string, query: MessageQuery): StoredMessage[] {
    const all = this.stored.filter(
      (m) => m.conversationId === id && (query.roots !== true || m.parentId === undefined),
    );
    if (query.afterSeq !== undefined) {
      const after = query.afterSeq;
      return all.filter((m) => m.seq > after).slice(0, query.limit);
    }
    const before = query.beforeSeq;
    const below = before === undefined ? all : all.filter((m) => m.seq < before);
    return below.slice(Math.max(0, below.length - query.limit));
  }
}

function refText(ref: MessageRef): string {
  return 'messageId' in ref ? ref.messageId : ref.clientMsgId;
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
    ...(message.mentions === undefined ? {} : { displayMentions: message.mentions }),
    ...(message.attachments === undefined ? {} : { attachments: message.attachments }),
    displayReactions: message.reactions ?? [],
    myReactions: new Map(),
    pending: [],
    failed: false,
  };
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
            <DraftProvider drafts={chat.drafts}>
              <VirtuosoMockContext value={{ viewportHeight: 4000, itemHeight: 40 }}>
                {children}
              </VirtuosoMockContext>
            </DraftProvider>
          </DirectoryProvider>
        </ChatClientProvider>
      </UiProvider>
    );
  };
}

/**
 * Loads the code of every lazy part a conversation's rows, fields and dialogs draw, so a test that
 * renders one waits for its load itself, not for a query's time limit (a busy machine can take
 * longer than a second to transform a chunk).
 */
export async function loadParts(): Promise<void> {
  const loaded = await Promise.all([
    preloadTimelineParts(),
    preloadReactionParts(),
    mentionPickerPart.preload(),
    reactButtonPart.preload(),
    messageEditorPart.preload(),
    messageListPart.preload(),
    threadPanelPart.preload(),
    groupDetailsPart.preload(),
  ]);
  if (!loaded.every(Boolean)) throw new Error('a lazy part did not load');
}
