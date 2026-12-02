import type { ServerFrame } from '@yanki/protocol/v1';
import type { Team } from '../api/types.js';
import type { OperationKind } from '../outbox/operations.js';
import type { Outbox } from '../outbox/outbox.js';
import type {
  ChannelVisibility,
  ConversationRole,
  KvStore,
  ConversationType,
  MessageMentions,
  NotifyLevel,
  OutboxEntry,
  ReactionGroup,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  ThreadSummary,
  ValueSpan,
} from '../storage/Storage.js';
import type { PresenceChange, SyncChange, SyncEngine } from '../sync/engine.js';
import type { TimerHandle, TimerHost } from '../time.js';
import type { WsClient, WsClientState } from '../ws/types.js';
import type { MessageLimits } from '../outbox/validate.js';
import { DEFAULT_MESSAGE_LIMITS, messageLimitsFrom } from '../outbox/validate.js';
import { CLIENT_FEATURE_LEVEL, effectiveFeatureLevel } from '../sync/featureLevel.js';
import { foldName } from '../text/foldName.js';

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
   * `max(0, (L − lastReadSeq) − |X|)` with `L = max(lastSeq, W)` and `X` the messages above the
   * cursor held in the contiguous window (`H < seq ≤ W`) that are replies or the user's own; a
   * detached range or a thread page changes nothing here (P19 f). `L` is `max(W, Bs)` with `Bs`
   * the mention base's `seq`: the last `/sync` row's `lastSeq`, or a reset point at or below the
   * cursor, which gives the same count.
   */
  unread: bigint;
  lastMessageAt?: number;
  /**
   * Local time this device learned of the conversation, while it has no message: present only for
   * a conversation that arrived after the device's first `/sync` (created here or on another
   * device, or the user was added to it). The list sorts it by this time until its first message
   * (docs/m3-plan.md P20 (gy) 4). Kept on the device, never sent.
   */
  learnedAt?: number;
  membersStale: boolean;
  /**
   * Grows whenever any view of this conversation's messages may have changed: the stored
   * messages, the pending layer (an operation queued, acknowledged or gone), "my reaction"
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
  /**
   * The detached ranges held for this conversation (`StoredConversation.detachedRanges`, P19 f),
   * sorted by `from`, as plain spans; empty when none. They are below the live window, which the
   * history frontier and `lastSeq` bound.
   */
  detachedRanges: readonly ValueSpan[];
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
  /**
   * The send of this message failed permanently (the entry waits for retry or discard). A failed
   * edit, delete or reaction leaves the queue and is reported once through `operationFailed`;
   * the message then shows its stored state again, not as failed.
   */
  failed: boolean;
}

/**
 * One item of a timeline read (`ChatClient.timelineViews`, docs/m3-plan.md P19 f), `seq`
 * ascending: a message, or a gap between two held ranges (the live window and the detached
 * ranges) whose messages this device does not hold. Scrolling into a gap fills it from both
 * sides: `ChatClient.loadAround(conversationId, gap.from − 1, 'newer')` from below,
 * `loadAround(conversationId, gap.to + 1, 'older')` (or `loadOlder` when the upper side is the
 * live window) from above; ranges that come to touch are merged by the engine and the gap is
 * gone at the next read. A gap is never reported below `visibleFromSeq` or inside a held range.
 */
export type TimelineItem =
  | { kind: 'message'; view: MessageView }
  | {
      kind: 'gap';
      /** Lowest `seq` not held (the seq after the range below). */
      from: bigint;
      /** Highest `seq` not held (the seq before the range above). */
      to: bigint;
    };

/**
 * An item of the Activity view (docs/m3-plan.md P19 h): the stored item and its message's current
 * view when the message is still held (absent once evicted or when its conversation is gone).
 */
export interface ActivityView {
  item: StoredActivity;
  message?: MessageView;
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
  /**
   * Newest message first; a conversation without messages by {@link ConversationView.learnedAt}
   * among them, the others without messages last.
   */
  conversations: readonly ConversationView[];
  /** `conversationId → users typing there`. */
  typing: ReadonlyMap<string, readonly string[]>;
  /** `userId → online`, for the subscribed users; empty while `connection` is not `open`. */
  presence: ReadonlyMap<string, boolean>;
  /**
   * The effective feature level (docs/m3-plan.md P19 g as amended by P20 ct): `min(latest
   * Welcome.featureLevel, the level this client supports)`, where the latest `Welcome` is the one
   * this signed-in user last received on this device: until the first `Welcome` of a client's
   * lifetime (a page load, or offline from it) the level remembered from the last one is used, and
   * every `Welcome` replaces it (a node that announces a lower level lowers it). With nothing
   * remembered it is 0 and {@link ChatState.featureLevelKnown} is `false`. M3 views and actions
   * are open only at `FEATURE_LEVEL_M3` or above (T8). The core holds the one gate: the modules of
   * the M3 HTTP routes on `ChatClient` (teams and channels, the user directory, search, the thread
   * page, the reaction detail, the loss audit) reject with `YankiFeatureLevelError` while this is
   * below 3, without sending; at a remembered level they are called and fail like any read while
   * offline. M3 requests on the realtime connection follow the connection's own `Welcome` instead
   * (rule 6: they wait in the queue until a connection announced 3). Web packages read this field
   * to show a view closed or empty; they do not gate calls themselves.
   */
  featureLevel: number;
  /**
   * `false` while no level is known: nothing remembered for this user on this device and no
   * `Welcome` received yet (a first load; `featureLevel` is 0). A screen shows no M3 control then
   * and no reason either; "the server is not updated yet" is true only when this is `true` and
   * `featureLevel` is below 3 (a node announced the lower level, now or the last time).
   */
  featureLevelKnown: boolean;
  /**
   * The limits of the latest `Welcome` (`messageLimitsFrom`; {@link DEFAULT_MESSAGE_LIMITS} before
   * the first): the composer counter, the edit window, the mention and reaction caps. The same
   * values the core's own checks apply.
   */
  limits: Readonly<MessageLimits>;
  /** The caller's teams (`GET /api/v1/teams`); empty below feature level 3. */
  teams: readonly TeamView[];
  /**
   * Grows whenever the Activity log changes (P19 h); `ChatClient.activityViews` is pull-only:
   * re-read it when this grows. The engine's write path raises it.
   */
  activityVersion: number;
  /**
   * `true` once a `/sync` of this client's lifetime answered and was applied (not persisted): the
   * conversation list is the server's, so a conversation missing from it is unknown, not on its
   * way. A failed `/sync` leaves it as it was; another user's sign-in on the device clears it.
   */
  listSynced: boolean;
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
  /** The level this client supports, for {@link ChatState.featureLevel}. Default `CLIENT_FEATURE_LEVEL`. */
  supportedFeatureLevel?: number;
}

const TYPING_TTL_MS = 5_000;

function compareViews(a: ConversationView, b: ConversationView): number {
  const ta = a.lastMessageAt ?? a.learnedAt ?? Number.NEGATIVE_INFINITY;
  const tb = b.lastMessageAt ?? b.learnedAt ?? Number.NEGATIVE_INFINITY;
  if (ta !== tb) return tb - ta;
  return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

/** The store with the control the chat client wires (not part of the public surface). */
export interface ChatStoreInternal extends ChatStore {
  /**
   * The level announced by the last `Welcome` this user received on this device (read back from
   * local storage at start): used as the announced level until the first `Welcome` of this store's
   * lifetime arrives, then ignored.
   */
  remember(announced: number): void;
}

/** Creates the store and subscribes it to the engine, the outbox and the WebSocket client. */
export function createChatStore(options: ChatStoreOptions): ChatStore {
  return createChatStoreInternal(options);
}

/** What the chat client gives its store besides {@link ChatStoreOptions} (not public). */
export interface ChatStoreSeams {
  /** Where {@link ConversationView.learnedAt} is kept on the device; without it, in memory only. */
  kv?: KvStore;
}

/** {@link createChatStore} with the chat client's control ({@link ChatStoreInternal}). */
export function createChatStoreInternal(
  options: ChatStoreOptions,
  seams: ChatStoreSeams = {},
): ChatStoreInternal {
  const { engine, outbox, ws, timers } = options;
  const typingTtlMs = options.typingTtlMs ?? TYPING_TTL_MS;
  const supportedFeatureLevel = options.supportedFeatureLevel ?? CLIENT_FEATURE_LEVEL;
  const listeners = new Set<() => void>();
  const versions = new Map<string, number>();
  const views = new Map<string, ConversationView>();
  /** `conversationId → userId → expiry timer`. */
  const typingTimers = new Map<string, Map<string, TimerHandle>>();
  const presence = new Map<string, boolean>();
  let outboxByConversation = new Map<string, OutboxEntry[]>();
  /** `teamId → the caller's team role`, from the last `GET /api/v1/teams`. */
  const teamRoles = new Map<string, Team['role']>();
  /** A `Welcome` arrived in this store's lifetime: a remembered level no longer applies. */
  let welcomed = false;
  const learned = createLearnedTimes(
    seams.kv,
    () => engine.currentUserId,
    (id) => engine.conversation(id)?.lastMessageAt === undefined,
    timers,
  );
  let state: ChatState = {
    connection: ws.state,
    userId: engine.currentUserId,
    conversations: [],
    typing: new Map(),
    presence: new Map(),
    featureLevel: 0,
    featureLevelKnown: false,
    limits: DEFAULT_MESSAGE_LIMITS,
    teams: [],
    activityVersion: 0,
    listSynced: false,
  };

  function viewOf(c: StoredConversation): ConversationView {
    // docs/protocol.md "Okunmamış sayısı (istemci)" and "Mention ve sayaçlar (T4)".
    const bs = c.mentionBase?.seq ?? 0n;
    const end = c.seqWatermark > bs ? c.seqWatermark : bs;
    const upper = end > c.lastReadSeq ? end - c.lastReadSeq : 0n;
    const excluded = BigInt(engine.unreadExclusions(c.id, c.lastReadSeq, end));
    const marks = (c.mentionSeqs ?? []).filter((s) => s > bs).length;
    const lastEveryone = c.lastEveryoneSeq ?? 0n;
    const everyone = (c.everyoneSeq ?? 0n) > lastEveryone ? (c.everyoneSeq ?? 0n) : lastEveryone;
    const view: ConversationView = {
      id: c.id,
      synced: c.synced,
      lastSeq: c.lastSeq,
      lastReadSeq: c.lastReadSeq,
      unread: upper > excluded ? upper - excluded : 0n,
      membersStale: c.membersStale,
      messagesVersion: versions.get(c.id) ?? 0,
      outbox: outboxByConversation.get(c.id) ?? [],
      mentionCount: (c.mentionBase?.count ?? 0) + marks,
      everyoneMention: everyone > c.lastReadSeq && !engine.isOwnSeq(c.id, everyone),
      detachedRanges: (c.detachedRanges ?? []).map((r) => ({ from: r.from, to: r.to })),
    };
    if (c.type !== undefined) view.type = c.type;
    if (c.role !== undefined) view.role = c.role;
    if (c.title !== undefined) view.title = c.title;
    if (c.dmPeerId !== undefined) view.dmPeerId = c.dmPeerId;
    if (c.lastMessageAt !== undefined) view.lastMessageAt = c.lastMessageAt;
    else {
      const at = learned.at(c.id);
      if (at !== undefined) view.learnedAt = at;
    }
    if (c.teamId !== undefined) view.teamId = c.teamId;
    if (c.visibility !== undefined) view.visibility = c.visibility;
    if (c.general !== undefined) view.general = c.general;
    if (c.topic !== undefined) view.topic = c.topic;
    if (c.archived !== undefined) view.archived = c.archived;
    if (c.muted !== undefined) view.muted = c.muted;
    if (c.notifyLevel !== undefined) view.notifyLevel = c.notifyLevel;
    // P4: the team's owner is the owner of its channels; known once the teams are read.
    const team = c.teamId === undefined ? undefined : teamRoles.get(c.teamId);
    if (team !== undefined && c.role !== undefined)
      view.effectiveRole = team === 'owner' ? 'owner' : c.role;
    return view;
  }

  /** The team tree: General first, then by folded title, ties by id. */
  function teamViews(): TeamView[] {
    const byTeam = new Map<string, ConversationView[]>();
    for (const view of views.values()) {
      if (view.teamId === undefined) continue;
      const list = byTeam.get(view.teamId) ?? [];
      list.push(view);
      byTeam.set(view.teamId, list);
    }
    const key = (v: ConversationView): string =>
      v.general === true ? '' : foldName(v.title ?? '');
    return engine.teams.map((team) => ({
      team,
      channelIds: (byTeam.get(team.id) ?? [])
        .sort((a, b) => {
          if ((a.general === true) !== (b.general === true)) return a.general === true ? -1 : 1;
          const ka = key(a);
          const kb = key(b);
          if (ka !== kb) return ka < kb ? -1 : 1;
          return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
        })
        .map((v) => v.id),
    }));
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
      teams: teamViews(),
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
    // Conversations this store has no view of yet (the engine's load at open is not an arrival).
    learned.arrived(
      change.conversations.filter((id) => !views.has(id) && engine.conversation(id) !== undefined),
    );
    learned.removed(change.removed);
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
      learned.reset();
      publish({ listSynced: false });
    }),
    engine.on('synced', () => {
      learned.synced();
      if (!state.listSynced) publish({ listSynced: true });
    }),
    engine.on('teams', (teams) => {
      teamRoles.clear();
      for (const team of teams) teamRoles.set(team.id, team.role);
      refresh(views.keys());
      publish({});
    }),
    engine.on('activity', () => {
      publish({ activityVersion: state.activityVersion + 1 });
    }),
    outbox.on('changed', onOutbox),
    ws.on('frame', onFrame),
    ws.on('stateChange', (connection) => {
      // P20 (fk): while this client's own connection is not open, others' presence is unknown,
      // not the last value heard; the snapshot of the subscription re-sent after the next
      // `Welcome` fills it again.
      if (connection !== 'open' && presence.size > 0) {
        presence.clear();
        publish({ connection, presence: new Map() });
        return;
      }
      publish({ connection });
    }),
    ws.on('welcome', (welcome) => {
      const limits = messageLimitsFrom(welcome.limits);
      const same = (Object.keys(limits) as (keyof MessageLimits)[]).every(
        (key) => limits[key] === state.limits[key],
      );
      const featureLevel = effectiveFeatureLevel(welcome.featureLevel, supportedFeatureLevel);
      welcomed = true;
      if (featureLevel !== state.featureLevel || !state.featureLevelKnown || !same)
        publish({ featureLevel, featureLevelKnown: true, limits: same ? state.limits : limits });
    }),
  ];
  onOutbox();
  refresh(engine.conversations().map((c) => c.id));
  publish({});
  learned.load((ids) => {
    refresh(ids);
    publish({});
  });

  return {
    getState: () => state,
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    conversation: (id) => views.get(id),
    remember(announced) {
      if (welcomed) return;
      const featureLevel = effectiveFeatureLevel(announced, supportedFeatureLevel);
      if (featureLevel !== state.featureLevel || !state.featureLevelKnown)
        publish({ featureLevel, featureLevelKnown: true });
    },
    dispose() {
      learned.dispose();
      for (const unsubscribe of unsubscribers) unsubscribe();
      for (const [conversationId, users] of typingTimers) {
        for (const userId of [...users.keys()]) stopTyping(conversationId, userId);
      }
      listeners.clear();
    },
  };
}

/** The device's record of {@link ConversationView.learnedAt} (one key of the key/value area). */
const LEARNED_KEY = 'yanki.store.learned';

interface LearnedRecord {
  /** The user whose store this describes. */
  user: string;
  /** A `/sync` was applied on this device for this user: later arrivals are new to it. */
  baseline: boolean;
  /** `conversationId → local time learned`, for conversations still without a message. */
  at: Record<string, number>;
}

function parseLearned(text: string | undefined): LearnedRecord | undefined {
  if (text === undefined) return undefined;
  try {
    const value = JSON.parse(text) as {
      user?: unknown;
      baseline?: unknown;
      at?: unknown;
    } | null;
    if (
      value === null ||
      typeof value.user !== 'string' ||
      typeof value.baseline !== 'boolean' ||
      typeof value.at !== 'object' ||
      value.at === null
    )
      return undefined;
    const at: Record<string, number> = {};
    for (const [id, time] of Object.entries(value.at)) if (typeof time === 'number') at[id] = time;
    return { user: value.user, baseline: value.baseline, at };
  } catch {
    return undefined;
  }
}

/**
 * When this device learned of each conversation that arrived after its first `/sync` (P20 (gy) 4).
 * A conversation already there at that sync has no time and keeps its place below the ones with
 * messages. "Arrived" is a conversation the store had no view of: the engine's load at open is not
 * one (the engine sets its user before it announces that load, so the first change seen with a
 * user is the load). The record is read once at start; arrivals and a sync before that are held
 * and settled by it. It is written whole (a few entries: a conversation leaves it with its first
 * message or when it is gone) when something changes; a failed write is not retried (the order is
 * a convenience, nothing else depends on it).
 */
function createLearnedTimes(
  kv: KvStore | undefined,
  currentUser: () => string | null,
  stillEmpty: (id: string) => boolean,
  timers: TimerHost,
) {
  const times = new Map<string, number>();
  let baseline = false;
  /** The user the times and the baseline belong to; `null` while unknown. */
  let owner: string | null = null;
  let ready = kv === undefined;
  let disposed = false;
  /** The engine announced its load (or was open when the store was made). */
  let loaded = currentUser() !== null;
  /** Arrivals before the record was read, and whether a sync came before them. */
  const held: { id: string; at: number; afterSync: boolean }[] = [];
  let syncedEarly = false;
  let writing: Promise<void> = Promise.resolve();

  /** Makes the state the current user's; another user's record is dropped. True when dropped. */
  function adopt(): boolean {
    const user = currentUser();
    if (user === null || owner === user) return false;
    const other = owner !== null;
    owner = user;
    if (other) {
      baseline = false;
      times.clear();
    }
    return other;
  }

  function persist(): void {
    if (kv === undefined || !ready || disposed) return;
    const user = currentUser();
    if (user === null) return;
    owner = user;
    for (const id of [...times.keys()]) if (!stillEmpty(id)) times.delete(id);
    const record: LearnedRecord = { user, baseline, at: Object.fromEntries(times) };
    const text = JSON.stringify(record);
    writing = writing.then(() => kv.set(LEARNED_KEY, text).catch(() => undefined));
  }

  return {
    at: (id: string): number | undefined => times.get(id),

    /** Conversations the store had no view of until this change (called for every change). */
    arrived(ids: readonly string[]): void {
      if (!loaded) {
        // The engine's load at open: what the device held already.
        if (currentUser() === null) return;
        loaded = true;
        if (ready && adopt()) persist();
        return;
      }
      if (ids.length === 0) return;
      const now = timers.now();
      if (!ready) {
        for (const id of ids) held.push({ id, at: now, afterSync: syncedEarly });
        return;
      }
      if (!baseline) return;
      for (const id of ids) times.set(id, now);
      persist();
    },

    removed(ids: readonly string[]): void {
      let changed = false;
      for (const id of ids) changed = times.delete(id) || changed;
      if (changed) persist();
    },

    /** A `/sync` was applied: from now on an arrival is new to the device. */
    synced(): void {
      if (!ready) {
        syncedEarly = true;
        return;
      }
      if (baseline) return;
      baseline = true;
      persist();
    },

    /** The engine dropped every conversation (another user): the next sync is a first one. */
    reset(): void {
      times.clear();
      baseline = false;
      owner = null;
      persist();
    },

    /** Reads the record; `settled` gets the conversations it gave a time. */
    load(settled: (ids: readonly string[]) => void): void {
      if (kv === undefined) return;
      void kv
        .get(LEARNED_KEY)
        .catch(() => undefined)
        .then((text) => {
          if (disposed) return;
          const record = parseLearned(text);
          if (record !== undefined) {
            owner = record.user;
            baseline = record.baseline;
            for (const [id, time] of Object.entries(record.at)) times.set(id, time);
          }
          ready = true;
          if (loaded) adopt();
          for (const item of held.splice(0))
            if (baseline || item.afterSync) times.set(item.id, item.at);
          if (syncedEarly) baseline = true;
          if (times.size > 0) settled([...times.keys()]);
          if (syncedEarly || times.size > 0) persist();
        });
    },

    dispose(): void {
      disposed = true;
    },
  };
}
