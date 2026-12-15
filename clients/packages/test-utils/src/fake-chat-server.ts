import type { ErrorCodeJson, ServerFrameJson } from '@yanki/protocol/v1';
import { seededRandom } from './frames.js';
import { ReferenceServer } from './reference-server.js';
import type {
  ReferenceHttpResponse,
  ReferenceLimits,
  ReferenceServerOptions,
  RequestKind,
} from './reference-server.js';
import type { CloseEventLike, MessageEventLike, WebSocketFactory, WebSocketLike } from './types.js';

/**
 * The stateful fake chat server of the client package: the {@link ReferenceServer} (seq, rev,
 * membership, replay, HTTP, and the whole M3 behaviour a client observes — the protocol taken
 * literally) behind in-process sockets and a `fetch`, with a fault injector on the live path.
 *
 * The fault model follows the real system. Within one WebSocket connection nothing is lost (it is
 * TCP): replies, the replay and `ReplayComplete` arrive, and in the order they were sent among
 * themselves, unless the node's outbound queue overflows (below). The live path crosses the node
 * mesh and is best effort (T3): a live event or hint may be lost, duplicated (sometimes under a
 * fresh event id, as SQL-sourced copies are) or delayed past later frames. Because the request's own events reach the connection through the mesh, there
 * is no order between a reply and live frames ("Gönderim", "Tepki": "sıra garantisi yoktur"): the
 * `ackLate` knob holds a reply back until after the next live frames, never dropping it. A frame
 * may also overflow the connection's outbound queue ("Sınırlar ve hız", P5): a durable live frame
 * (message events, `ReadUpdated`, `MembershipChanged`, `OwnReactionsUpdated`,
 * `ConversationUpdated`) is replaced by `ResyncRequired{conversationIds:[C]}`, or now and then the
 * queue is emptied and `ResyncRequired{full: true}` sent, which drops the replies still queued
 * (held by `ackLate`) too; an ephemeral one (`TeamUpdated`, typing) just disappears; a replay frame
 * of C is replaced by `ResyncRequired{[C]}` and C's further replay frames are dropped, so the
 * client sees the resync before `ReplayComplete` and its cursor for C. A whole-queue overflow
 * during a replay ends the replay: `ReplayComplete` then carries only the cursors of the
 * conversations finished before it, or does not come at all ("Çıkış kuyruğu taşması").
 * A node may send frames the client does not know (P1). Connections can be dropped abruptly at any
 * time, which loses whatever was in flight, replies included. HTTP calls can fail with 503. The
 * node's choice the text leaves open, whether a live root event carries its thread summary, is
 * the `liveThread` knob.
 *
 * Reproducible: ids come from a source seeded with `seed`, fault decisions from `random` (default
 * a PRNG seeded with `seed`), time from `now` (default frozen). The same seed and the same client
 * behaviour give the same frames in the same order. The knobs added in M3 (`httpFailure`,
 * `overflow`, `unknownFrames`, `ackLate`, `liveThread`) draw no random number while they are 0, so
 * a run that does not use them keeps its M2 decisions. The M2 knobs do draw at 0, unchanged from
 * M2 so that M2 seeds still reproduce: `loss`, `reorder` and `duplicate` draw once each for every
 * live frame that reaches them, and every pump draws once per frame the reorder fault holds. So
 * turning one of those on, or a frame being held, shifts every later decision of the run.
 */

export interface FakeChatChaos {
  /** Probability that a live frame is dropped. */
  loss?: number;
  /** Probability that a live frame is delivered twice. */
  duplicate?: number;
  /** Probability that a live frame is held back and released after later frames. */
  reorder?: number;
  /** Probability that an HTTP call answers 503 without reaching the server. */
  httpFailure?: number;
  /**
   * Probability that a frame overflows the outbound queue. A durable live frame is replaced by
   * `ResyncRequired{conversationIds:[C]}`, or (one overflow in five) the queue is emptied: the
   * frames the reorder fault holds and the replies `ackLate` holds (queued replies, never sent
   * again) are dropped and `ResyncRequired{full: true}` is sent. An ephemeral live frame is
   * dropped without a trace. A replay frame of C is replaced by `ResyncRequired{[C]}` and the rest
   * of C's replay is dropped, `ReplayComplete` still coming after the resync; or (one in five)
   * it empties the queue as above. A whole-queue overflow during a replay drops every further
   * replay frame; then (one draw, even odds) `ReplayComplete` comes with only the cursors of the
   * conversations finished before the overflow, or never comes (it was in the emptied queue).
   */
  overflow?: number;
  /**
   * Probability that a reply (an `Ack` or `Error` with a rid) is held back until after the next
   * one or two live frames on its socket (the request's own event or hint, typically). Replies
   * keep their order among themselves and before any other non-live frame; a held reply is
   * released at the end of the pump that queued it at the latest, so it is never lost.
   */
  ackLate?: number;
  /**
   * Probability that a live root event (`MessageAppended` of a new root, `MessageChanged` of a
   * root) carries the root's thread summary read from the store ("Thread (T1)": either is allowed).
   */
  liveThread?: number;
  /**
   * Probability that, before a live frame, the node sends something the client does not know: a
   * frame with an unknown body, a frame with no body, an `Error` without `rid` whose code name no
   * `ErrorCode` has (by name, as the server writes enums), or (instead of an extra frame) the live
   * frame itself with an unknown field.
   */
  unknownFrames?: number;
}

export interface FakeChatServerOptions {
  /**
   * Called synchronously with every fault decision (whether or not `trace` is on), before its
   * effect reaches the client: a test can look at the client's state at that instant.
   */
  onFault?: (event: FakeChatEvent) => void;
  /** Seeds the id source and, unless `random` is given, the fault decisions. Default `0x5eed`. */
  seed?: number;
  /** Uniform source in `[0, 1)` for every fault decision. Default: a PRNG seeded with `seed`. */
  random?: () => number;
  /** Virtual time in epoch ms (timestamps, rate buckets, the edit window). Default: frozen. */
  now?: () => number;
  limits?: Partial<ReferenceLimits>;
  chaos?: FakeChatChaos;
  /** The node's feature level (default `REFERENCE_FEATURE_LEVEL`, 5); see {@link FakeChatServer.setFeatureLevel}. */
  featureLevel?: number;
  /** The reference server's other switches. */
  server?: Pick<
    ReferenceServerOptions,
    'allowDeleteOwnMessage' | 'createTeamsRestrictedToAdmins' | 'lossAuditEnabled'
  >;
  /** Record every fault decision in {@link FakeChatServer.events}. */
  trace?: boolean;
}

/** Counters of what the fault injector did. */
export interface FakeChatStats {
  delivered: number;
  lost: number;
  duplicated: number;
  reordered: number;
  httpFailures: number;
  drops: number;
  overflowed: number;
  unknownFrames: number;
  /** Replies held back behind live frames by `ackLate`. */
  lateReplies: number;
  /** Queued replies a whole-queue overflow dropped (never sent; the request times out). */
  droppedReplies: number;
}

/** One fault decision, recorded when `trace` is on: what happened to which kind of frame. */
export interface FakeChatEvent {
  fault:
    | 'lost'
    | 'duplicated'
    | 'reordered'
    | 'overflowed'
    | 'overflowed-full'
    | 'unknown-frame'
    | 'http-failure'
    | 'drop'
    | 'late-reply'
    | 'dropped-reply'
    | 'replay-complete-void'
    | 'replay-complete-absent';
  /**
   * The frame's body case (`messageAppended`, `teamUpdated`, …) or the HTTP path. For
   * `dropped-reply`, the body case of the request the dropped reply answered (`editMessage`, …).
   */
  subject: string;
}

/** Subset of the WHATWG `Response` that `@yanki/core`'s `HttpFetch` reads. */
export interface FakeHttpResponse {
  readonly status: number;
  readonly headers: { get(name: string): string | null };
  text(): Promise<string>;
}

export interface FakeHttpInit {
  method: string;
  headers: Record<string, string>;
  body?: string;
}

/** M4: the request of `@yanki/core/uploads`' `UploadFetch` (a binary body, an abort signal). */
export interface FakeUploadInit {
  method: string;
  headers: Record<string, string>;
  body?: string | Uint8Array;
  signal?: { readonly aborted: boolean };
}

/** One upload-route request the fake server saw (`cut`: what the network did to it). */
export interface FakeUploadRequest {
  method: string;
  /** The path without the origin, e.g. `/api/v1/uploads/{id}/parts/2`. */
  path: string;
  /** Bytes of a part body. */
  bytes: number;
  /** HTTP status the server answered, when it was reached. */
  status?: number;
  cut?: FakeUploadCut;
}

/**
 * A network cut on the upload path (docs/m4-plan.md exit line 2): `before`, the request never
 * reaches the server (the connection broke while the body was on its way); `after`, the server
 * applies it and the answer is lost. Either way the client sees no response.
 */
export type FakeUploadCut = 'before' | 'after';

/** A message as the server holds it (proto3 JSON of `ChatMessage`, defaults omitted). */
export interface FakeMessageJson {
  id: string;
  conversationId: string;
  seq: string;
  rev?: string;
  senderId: string;
  clientMsgId: string;
  body?: string;
  metadata?: string;
  createdAt?: string;
  deletedAt?: string;
  /** M3: absent on a root and below feature level 3. */
  parentId?: string;
  /** The `MessageKind` name; absent for text (only {@link FakeSendOptions.kind} writes one). */
  kind?: string;
  editedAt?: string;
  mentions?: { userIds?: string[]; everyone?: boolean };
  reactions?: { emoji: string; count: number; userIds?: string[] }[];
  /** M3: a root's thread summary (`{}` without replies). */
  thread?: { replyCount?: number; lastReplySeq?: string; lastReplyAt?: string };
  deletedByModerator?: boolean;
}

/**
 * What the server holds for one user, read the way that user may read it.
 *
 * Not every field is something a correct client must equal:
 * - `myReactions` is the server's exact set. The protocol does not promise the client knows it
 *   ("Benim tepkim": an incomplete entry that does not list the user says nothing, and a missed
 *   `OwnReactionsUpdated` may leave older knowledge in place). Judge the client's
 *   `yes | no | unknown` with {@link allowedMyReaction}, not by equality.
 * - A root's `thread` is the stored summary. The client keeps a base and shows a value derived
 *   from it and the replies it holds ("Thread (T1)", rules 1 and 3); when `b < H` it shows only the
 *   base. Compare the derived value, under that rule, not the base.
 * - After {@link FakeChatServer.setFeatureLevel} below 3, the truth hides the M3 fields (an M2
 *   node does not read them), while the client keeps what it stored and does not mark the source
 *   ("Duyuru ve sürüm uyumu (T8)"). The M3 fields are not compared then; seq, rev, body and
 *   deletion still are.
 */
export interface FakeTruth {
  /** The `/sync` rows (with the M3 fields at level 3). */
  conversations: Record<string, unknown>[];
  /** `conversationId → messages, seq ascending` (every message the user may see). */
  messages: Map<string, FakeMessageJson[]>;
  /**
   * `messageId → the user's own emojis` for every listed message (`[]` when none): the server's
   * exact set, not an equality target (see {@link allowedMyReaction}).
   */
  myReactions: Map<string, string[]>;
  /** `GET /api/v1/teams` (empty below feature level 3). */
  teams: Record<string, unknown>[];
}

/** The client's "my reaction" state for one message and emoji ("Benim tepkim"). */
export type MyReactionState = 'yes' | 'no' | 'unknown';

/**
 * Which "my reaction" states the rule allows a converged client to show for `emoji` on
 * `message`, the message as the server holds it at the rev the client holds (feature level 3).
 * The summary at that rev is a source at the highest rev, so it decides wherever it says
 * something: emoji not in the summary → `no`; complete entry (`userIds.length === count`) →
 * `yes` if it lists `userId`, else `no`; incomplete entry listing `userId` → `yes`. An incomplete
 * entry that does not list `userId` says nothing: the client may hold an exact answer (a page's
 * `myReactions`, a hint, its ack), older knowledge from a lower rev, or none, so every state is
 * allowed. Pending operations of the client are outside this rule.
 */
export function allowedMyReaction(
  message: FakeMessageJson,
  userId: string,
  emoji: string,
): ReadonlySet<MyReactionState> {
  const entry = message.reactions?.find((group) => group.emoji === emoji);
  if (entry === undefined) return new Set(['no']);
  const listed = entry.userIds ?? [];
  if (listed.includes(userId)) return new Set(['yes']);
  if (listed.length === entry.count) return new Set(['no']);
  return new Set(['yes', 'no', 'unknown']);
}

/** A request an actor made was refused; `code` is the `ErrorCode` (or a number no code names). */
export class FakeChatRefusal extends Error {
  constructor(readonly code: string | number) {
    super(`actor request failed: ${String(code)}`);
  }
}

const CONNECTING = 0;
const OPEN = 1;
const CLOSING = 2;
const CLOSED = 3;

type Json = Record<string, unknown>;

/** How the live path treats a frame (`docs/protocol.md` "İpuçları (M3)", "Sınırlar ve hız (T7)"). */
interface FrameClass {
  /** Crosses the mesh: may be lost, duplicated, reordered, may overflow. */
  live: boolean;
  /** Overflow turns it into `ResyncRequired{[conversationId]}`; otherwise it just disappears. */
  durable: boolean;
  conversationId?: string;
  /** The body case, for the trace. */
  subject: string;
  /** A message event of the replay (`DELIVERY_PATH_REPLAY`): queued, may overflow, never lost. */
  replay?: boolean;
  /** A reply to a request (`Ack`, or `Error` with a rid): `ackLate` may hold it behind live frames. */
  reply?: boolean;
}

function classify(frame: ServerFrameJson): FrameClass {
  const message = frame.messageAppended ?? frame.messageChanged;
  if (message !== undefined) {
    const subject = frame.messageAppended !== undefined ? 'messageAppended' : 'messageChanged';
    const live = message.path !== 'DELIVERY_PATH_REPLAY';
    const result: FrameClass = { live, durable: true, subject };
    if (!live) result.replay = true;
    if (message.message?.conversationId !== undefined)
      result.conversationId = message.message.conversationId;
    return result;
  }
  if (frame.ack !== undefined) return { live: false, durable: false, subject: 'ack', reply: true };
  if (frame.error !== undefined && (frame.error.rid ?? '') !== '')
    return { live: false, durable: false, subject: 'error', reply: true };
  const scoped = (
    subject: string,
    conversationId: string | undefined,
    durable: boolean,
  ): FrameClass => {
    const result: FrameClass = { live: true, durable, subject };
    if (conversationId !== undefined) result.conversationId = conversationId;
    return result;
  };
  if (frame.readUpdated !== undefined)
    return scoped('readUpdated', frame.readUpdated.conversationId, true);
  if (frame.membershipChanged !== undefined)
    return scoped('membershipChanged', frame.membershipChanged.conversationId, true);
  if (frame.ownReactionsUpdated !== undefined)
    return scoped('ownReactionsUpdated', frame.ownReactionsUpdated.conversationId, true);
  if (frame.conversationUpdated !== undefined)
    return scoped('conversationUpdated', frame.conversationUpdated.conversationId, true);
  // M5 ("Arama ipucu (T1)", Sınıf): a call hint crosses the mesh like every hint; bound to a
  // conversation it is durable (an overflow turns it into that conversation's resync), a link
  // meeting's is ephemeral.
  if (frame.callHint !== undefined) {
    const c = frame.callHint.conversationId;
    return scoped('callHint', c, c !== undefined);
  }
  if (frame.teamUpdated !== undefined) return scoped('teamUpdated', undefined, false);
  if (frame.typingIndicator !== undefined) return scoped('typingIndicator', undefined, false);
  const subject = Object.keys(frame).find((key) => key !== 'id') ?? 'empty';
  return { live: false, durable: false, subject };
}

/** Whether a client frame is a Hello with a non-empty `since` or `sinceRev` (a replay follows). */
function asksForReplay(data: string): boolean {
  let parsed: unknown;
  try {
    parsed = JSON.parse(data);
  } catch {
    return false;
  }
  const hello = (parsed as { hello?: { since?: object; sinceRev?: object } } | null)?.hello;
  if (hello === undefined) return false;
  return Object.keys(hello.since ?? {}).length + Object.keys(hello.sinceRev ?? {}).length > 0;
}

/** The rid and body case of a client request (a frame with a rid), or `undefined`. */
function requestOf(data: string): { rid: string; kind: string } | undefined {
  let parsed: unknown;
  try {
    parsed = JSON.parse(data);
  } catch {
    return undefined;
  }
  if (typeof parsed !== 'object' || parsed === null) return undefined;
  const frame = parsed as Json;
  const rid = frame.rid;
  if (typeof rid !== 'string' || rid === '') return undefined;
  return { rid, kind: Object.keys(frame).find((key) => key !== 'rid') ?? 'empty' };
}

/** The rid of a reply (`Ack`, or `Error` with a rid), or `undefined`. */
function replyRid(text: string): string | undefined {
  const frame = JSON.parse(text) as ServerFrameJson;
  const rid = frame.ack?.rid ?? frame.error?.rid;
  return rid === undefined || rid === '' ? undefined : rid;
}

class FakeChatSocket implements WebSocketLike {
  readyState = CONNECTING;
  onopen: ((event: unknown) => void) | null = null;
  onmessage: ((event: MessageEventLike) => void) | null = null;
  onclose: ((event: CloseEventLike) => void) | null = null;
  onerror: ((event: unknown) => void) | null = null;
  /** Live frames held back by the reorder fault. */
  readonly held: string[] = [];
  /** Replies held back by `ackLate`, with the non-live frames queued behind them, in order. */
  readonly late: string[] = [];
  /** Live frames still to be delivered before {@link late} is released. */
  lateCountdown = 0;
  /** `rid → body case` of the requests sent on this socket (to name a dropped reply). */
  readonly requests = new Map<string, string>();
  /** The Hello carried `since` or `sinceRev`: a replay follows its Welcome. */
  replayExpected = false;
  /** From the Welcome of a Hello that asked for a replay (or the first replay frame) to `ReplayComplete`. */
  replaying = false;
  /** Conversations whose replay overflowed: their further replay frames are dropped. */
  readonly replayDropped = new Set<string>();
  /** The conversation of the last replay frame seen (its replay may not have finished). */
  replayCurrent: string | undefined;
  /**
   * Set by a whole-queue overflow during a replay: every further replay frame is dropped, and
   * `ReplayComplete` keeps only the cursors before this conversation's (or does not come).
   */
  replayEmptied: { cutoff: string | undefined } | undefined;
  readonly refId: number;

  constructor(
    readonly url: string,
    private readonly server: FakeChatServer,
  ) {
    this.refId = server.reference.connect();
    queueMicrotask(() => {
      if (this.readyState !== CONNECTING) return;
      this.readyState = OPEN;
      this.onopen?.(undefined);
      server.pump();
    });
  }

  send(data: string): void {
    if (this.readyState !== OPEN) throw new Error('FakeChatSocket.send: the socket is not open');
    if (!this.replayExpected) this.replayExpected = asksForReplay(data);
    const request = requestOf(data);
    if (request !== undefined) this.requests.set(request.rid, request.kind);
    queueMicrotask(() => {
      if (this.readyState !== OPEN) return;
      this.server.reference.receive(this.refId, data);
      this.server.pump();
    });
  }

  close(code = 1000, reason = ''): void {
    if (this.readyState === CLOSING || this.readyState === CLOSED) return;
    this.readyState = CLOSING;
    queueMicrotask(() => {
      this.server.reference.drop(this.refId);
      this.finish(code, reason);
      this.server.pump();
    });
  }

  deliver(text: string): void {
    queueMicrotask(() => {
      // A frame queued before a close still arrives, as over TCP.
      if (this.readyState === CLOSED) return;
      this.onmessage?.({ data: text });
    });
  }

  /** The server closed (with a close frame) or the link died (1006, no frame). */
  serverClose(code: number, reason: string): void {
    if (this.readyState === CLOSED || this.readyState === CLOSING) return;
    this.readyState = CLOSING;
    this.forget();
    queueMicrotask(() => {
      this.finish(code, reason);
    });
  }

  /** What was in flight is lost with the connection. */
  private forget(): void {
    this.held.length = 0;
    this.late.length = 0;
    this.lateCountdown = 0;
    this.replayExpected = false;
    this.replaying = false;
    this.replayDropped.clear();
    this.replayCurrent = undefined;
    this.replayEmptied = undefined;
  }

  private finish(code: number, reason: string): void {
    if (this.readyState === CLOSED) return;
    this.readyState = CLOSED;
    this.forget();
    this.onclose?.({ code, reason, wasClean: code !== 1006 });
  }
}

/** Options of an actor's send (M3 fields are ignored by a node below feature level 3). */
export interface FakeSendOptions {
  parentId?: string;
  /**
   * The `MessageKind` name the message is written with (a test hook: no request carries a kind).
   * A name no client knows is how a newer node's kind reaches a client (P1).
   */
  kind?: string;
  /** User ids listed in `mentions.userIds`. */
  mentions?: string[];
  everyone?: boolean;
  metadata?: string;
}

/**
 * Another user, speaking the protocol directly to the server: no faults, no client. A refused
 * request throws {@link FakeChatRefusal} with the error code. After a node restart
 * ({@link FakeChatServer.setFeatureLevel}) the actor reconnects on its next request.
 */
export class FakeChatActor {
  private connectionId: number;

  constructor(
    private readonly server: FakeChatServer,
    readonly userId: string,
    readonly token: string,
  ) {
    this.connectionId = this.open();
  }

  /** Send a message; returns the Ack's id and seq. */
  send(
    conversationId: string,
    body: string,
    options: FakeSendOptions = {},
  ): { id: string; seq: number } {
    const send: Json = { conversationId, clientMsgId: this.server.reference.newId(), body };
    if (options.parentId !== undefined) send.parentId = options.parentId;
    if (options.metadata !== undefined) send.metadata = options.metadata;
    if (options.mentions !== undefined || options.everyone === true) {
      const mentions: Json = {};
      if (options.mentions !== undefined) mentions.userIds = [...options.mentions];
      if (options.everyone === true) mentions.everyone = true;
      send.mentions = mentions;
    }
    if (options.kind !== undefined)
      this.server.reference.setNextMessageKind(this.userId, options.kind);
    const ack = this.ask({ sendMessage: send });
    return { id: String(ack.id), seq: Number(ack.seq) };
  }

  /** Delete a message (own, or as a channel moderator); returns the Ack's rev. */
  delete(conversationId: string, messageId: string): number {
    return Number(this.ask({ deleteMessage: { conversationId, messageId } }).rev ?? 0);
  }

  /** Edit an own message (the mention list is replaced); returns the Ack's rev. */
  edit(
    conversationId: string,
    messageId: string,
    body: string,
    options: Pick<FakeSendOptions, 'mentions' | 'everyone'> = {},
  ): number {
    const edit: Json = { conversationId, messageId, body };
    if (options.mentions !== undefined || options.everyone === true) {
      const mentions: Json = {};
      if (options.mentions !== undefined) mentions.userIds = [...options.mentions];
      if (options.everyone === true) mentions.everyone = true;
      edit.mentions = mentions;
    }
    return Number(this.ask({ editMessage: edit }).rev ?? 0);
  }

  /** Add a reaction; returns the Ack's rev (the current rev when nothing changed). */
  react(conversationId: string, messageId: string, emoji: string): number {
    return Number(this.ask({ addReaction: { conversationId, messageId, emoji } }).rev ?? 0);
  }

  /** Remove a reaction; returns the Ack's rev. */
  unreact(conversationId: string, messageId: string, emoji: string): number {
    return Number(this.ask({ removeReaction: { conversationId, messageId, emoji } }).rev ?? 0);
  }

  markRead(conversationId: string, seq: number): void {
    this.ask({ markRead: { conversationId, seq: seq.toString() } });
  }

  /** Drop this actor's connection and open a new one (a node restart, a network change). */
  reconnect(): void {
    this.server.reference.drop(this.connectionId);
    this.connectionId = this.open();
  }

  private open(): number {
    const id = this.server.reference.connect();
    this.server.reference.receive(
      id,
      JSON.stringify({
        rid: this.server.reference.newId(),
        hello: { protoVersion: 1, token: this.token, deviceId: this.server.reference.newId() },
      }),
    );
    let welcomed = false;
    for (let item = this.server.reference.take(id); item !== undefined;) {
      if ('frame' in item && item.frame.welcome !== undefined) welcomed = true;
      item = this.server.reference.take(id);
    }
    this.server.pump();
    if (!welcomed) throw new Error('actor got no Welcome');
    return id;
  }

  /** One request with a rid; its Ack, or a {@link FakeChatRefusal} with the Error's code. */
  private ask(body: Json): Json {
    if (!this.server.reference.isOpen(this.connectionId)) this.connectionId = this.open();
    const rid = this.server.reference.newId();
    this.server.reference.receive(this.connectionId, JSON.stringify({ rid, ...body }));
    let reply: Json | undefined;
    let refusal: FakeChatRefusal | undefined;
    for (;;) {
      const item = this.server.reference.take(this.connectionId);
      if (item === undefined) break;
      if (!('frame' in item)) continue;
      const frame = item.frame as Json;
      const ack = frame.ack as Json | undefined;
      if (ack?.rid === rid) reply = ack;
      const error = frame.error as Json | undefined;
      if (error?.rid === rid) refusal = new FakeChatRefusal(error.code as string | number);
    }
    this.server.pump();
    if (refusal !== undefined) throw refusal;
    if (reply === undefined) throw new Error('actor request got no reply');
    return reply;
  }
}

export class FakeChatServer {
  readonly reference: ReferenceServer;
  readonly webSocketFactory: WebSocketFactory;
  readonly seed: number;
  chaos: FakeChatChaos;
  readonly stats: FakeChatStats = {
    delivered: 0,
    lost: 0,
    duplicated: 0,
    reordered: 0,
    httpFailures: 0,
    drops: 0,
    overflowed: 0,
    unknownFrames: 0,
    lateReplies: 0,
    droppedReplies: 0,
  };
  /** Every fault decision, in order, when `trace` is on. */
  readonly events: FakeChatEvent[] = [];
  private readonly random: () => number;
  private readonly trace: boolean;
  private readonly onFault: ((event: FakeChatEvent) => void) | undefined;
  private readonly sockets: FakeChatSocket[] = [];
  private readonly actors: FakeChatActor[] = [];
  private readonly tokens = new Map<string, string>(); // userId → token

  constructor(options: FakeChatServerOptions = {}) {
    this.seed = options.seed ?? 0x5eed;
    const serverOptions: ReferenceServerOptions = { ...options.server, seed: this.seed };
    if (options.now !== undefined) serverOptions.now = options.now;
    if (options.featureLevel !== undefined) serverOptions.featureLevel = options.featureLevel;
    serverOptions.liveThread = () => this.chance(this.chaos.liveThread);
    this.reference = new ReferenceServer(options.limits ?? {}, serverOptions);
    // A different stream than the id source's, so ids and faults do not shift each other.
    this.random = options.random ?? seededRandom(this.seed ^ 0x9e3779b9);
    this.trace = options.trace ?? false;
    this.onFault = options.onFault;
    this.chaos = { ...options.chaos };
    this.webSocketFactory = (url) => {
      const socket = new FakeChatSocket(url, this);
      this.sockets.push(socket);
      return socket;
    };
  }

  /** Create a user; returns its id. */
  addUser(name: string): string {
    return this.reference.addUser(name);
  }

  /** A session token of the user (one per user, created on first use). */
  token(userId: string): string {
    let token = this.tokens.get(userId);
    if (token === undefined) {
      token = this.reference.issueToken(userId);
      this.tokens.set(userId, token);
    }
    return token;
  }

  /** Another user's direct protocol connection. */
  actor(userId: string): FakeChatActor {
    const actor = new FakeChatActor(this, userId, this.reference.issueToken(userId));
    this.actors.push(actor);
    return actor;
  }

  /** An HTTP call as `userId`, without faults. */
  httpAs(userId: string, method: string, path: string, body?: unknown): ReferenceHttpResponse {
    const response = this.reference.http(this.token(userId), method, path, body);
    this.pump();
    return response;
  }

  /** {@link httpAs} that throws unless the answer is 2xx; returns the JSON body. */
  httpOk(userId: string, method: string, path: string, body?: unknown): Json {
    const response = this.httpAs(userId, method, path, body);
    if (response.status < 200 || response.status > 299) {
      throw new Error(
        `${method} ${path} answered ${response.status.toString()} ${JSON.stringify(response.json)}`,
      );
    }
    return response.json as Json;
  }

  /** Create a group as `ownerId`; returns its id. */
  createGroup(ownerId: string, memberUserIds: readonly string[], title?: string): string {
    const body: Json = { requestId: this.reference.newId(), memberUserIds: [...memberUserIds] };
    if (title !== undefined) body.title = title;
    const response = this.httpAs(ownerId, 'POST', '/api/v1/conversations/group', body);
    const conversation = (response.json as Json).conversation as Json | undefined;
    if (response.status !== 201 || conversation === undefined) {
      throw new Error(`createGroup answered ${response.status.toString()}`);
    }
    return String(conversation.id);
  }

  /** `actorId` adds users to a group (K7: `includeHistory` decides their visibility). */
  addMembers(
    actorId: string,
    conversationId: string,
    userIds: readonly string[],
    includeHistory = false,
  ): void {
    this.httpOk(actorId, 'POST', `/api/v1/conversations/${conversationId}/members`, {
      userIds: [...userIds],
      includeHistory,
    });
  }

  /** `actorId` (the owner, or the user itself) removes `userId` from a group. */
  removeMember(actorId: string, conversationId: string, userId: string): void {
    this.httpOk(actorId, 'DELETE', `/api/v1/conversations/${conversationId}/members/${userId}`);
  }

  /** Create a team as `ownerId` with `memberIds`; returns its id and its General channel's. */
  createTeam(
    ownerId: string,
    name: string,
    memberIds: readonly string[] = [],
  ): { teamId: string; generalId: string } {
    const created = this.httpOk(ownerId, 'POST', '/api/v1/teams', {
      requestId: this.reference.newId(),
      name,
    });
    const team = created.team as Json;
    const teamId = String(team.id);
    if (memberIds.length > 0)
      this.httpOk(ownerId, 'POST', `/api/v1/teams/${teamId}/members`, {
        userIds: [...memberIds],
      });
    return { teamId, generalId: String(team.generalChannelId) };
  }

  /** Create a channel of `teamId` as `ownerId`; returns its id. */
  createChannel(
    ownerId: string,
    teamId: string,
    title: string,
    visibility: 'public' | 'private' = 'public',
  ): string {
    const created = this.httpOk(ownerId, 'POST', `/api/v1/teams/${teamId}/channels`, {
      requestId: this.reference.newId(),
      title,
      visibility,
    });
    return String((created.conversation as Json).id);
  }

  /**
   * Restart the node at another feature level: an upgrade, or a rollback below 3. Every client
   * connection drops (1006) and every actor reconnects, so the next Welcome announces the level.
   */
  setFeatureLevel(level: number): void {
    this.reference.setFeatureLevel(level);
    this.dropClients();
    for (const actor of this.actors) actor.reconnect();
    this.pump();
  }

  /**
   * The next WebSocket request of `userId` is answered with `Error{code, rid}` and changes
   * nothing. The server writes codes by name: a name no `ErrorCode` has (for example
   * `ERROR_CODE_FROM_THE_FUTURE`) is an unknown code (P1: permanent for that request); a number
   * stays possible where a test wants that form.
   * With `options.kind`, only the next request of that kind is refused (for example an
   * `editMessage`, so that the client's automatic `markRead` or `focus` does not take it).
   */
  rejectNext(
    userId: string,
    code: ErrorCodeJson | `ERROR_CODE_${string}` | number,
    options: { kind?: RequestKind } = {},
  ): void {
    this.reference.rejectNextRequest(userId, code, options.kind);
  }

  /** The `HttpFetch` of `@yanki/core`, answering from the reference server. */
  readonly fetch = (url: string, init: FakeHttpInit): Promise<FakeHttpResponse> => {
    const respond = (
      status: number,
      json: unknown,
      headers: Record<string, string>,
    ): FakeHttpResponse => ({
      status,
      headers: { get: (name) => headers[name.toLowerCase()] ?? null },
      text: () => Promise.resolve(JSON.stringify(json)),
    });
    return new Promise<FakeHttpResponse>((resolve) => {
      queueMicrotask(() => {
        const parsed = new URL(url);
        if (this.chance(this.chaos.httpFailure)) {
          this.stats.httpFailures += 1;
          this.record('http-failure', parsed.pathname);
          resolve(
            respond(
              503,
              { title: 'Service Unavailable', status: 503, code: 'unavailable' },
              { 'content-type': 'application/problem+json' },
            ),
          );
          return;
        }
        const authorization = init.headers.Authorization ?? init.headers.authorization ?? '';
        const token = authorization.startsWith('Bearer ') ? authorization.slice(7) : undefined;
        const body = init.body === undefined ? undefined : (JSON.parse(init.body) as unknown);
        const response = this.reference.http(
          token,
          init.method,
          parsed.pathname + parsed.search,
          body,
        );
        this.pump();
        resolve(respond(response.status, response.json, response.headers));
      });
    });
  };

  /** M4: every request of {@link uploadFetch}, in order. */
  readonly uploads: FakeUploadRequest[] = [];
  /** M4: decides whether the next upload-route request is cut (and how); `undefined` = not. */
  cutUpload: ((request: FakeUploadRequest) => FakeUploadCut | undefined) | undefined;

  /**
   * M4: the `UploadFetch` of `@yanki/core/uploads`, answering from the reference server: binary
   * bodies and headers pass through ({@link ReferenceServer.request}), an aborted signal rejects,
   * {@link cutUpload} cuts a request before or after the server applies it, a binary answer (a
   * download) is read back as text. Not subject to the live-path chaos.
   */
  readonly uploadFetch = (url: string, init: FakeUploadInit): Promise<FakeHttpResponse> =>
    new Promise<FakeHttpResponse>((resolve, reject) => {
      queueMicrotask(() => {
        if (init.signal?.aborted === true) {
          reject(new Error('aborted'));
          return;
        }
        const parsed = new URL(url);
        const binary = init.body instanceof Uint8Array ? init.body : undefined;
        const seen: FakeUploadRequest = {
          method: init.method,
          path: parsed.pathname,
          bytes: binary?.length ?? 0,
        };
        this.uploads.push(seen);
        const cut = this.cutUpload?.(seen);
        if (cut !== undefined) seen.cut = cut;
        if (cut === 'before') {
          reject(new Error('network cut'));
          return;
        }
        const authorization = init.headers.Authorization ?? init.headers.authorization ?? '';
        const headers: Record<string, string> = {};
        for (const [name, value] of Object.entries(init.headers))
          headers[name.toLowerCase()] = value;
        const response = this.reference.request(
          authorization.startsWith('Bearer ') ? authorization.slice(7) : undefined,
          {
            method: init.method,
            path: parsed.pathname + parsed.search,
            headers,
            ...(binary !== undefined ? { body: binary } : {}),
            ...(typeof init.body === 'string' ? { json: JSON.parse(init.body) as unknown } : {}),
          },
        );
        seen.status = response.status;
        this.pump();
        if (cut === 'after') {
          reject(new Error('network cut'));
          return;
        }
        const text =
          response.bytes !== undefined
            ? new TextDecoder().decode(response.bytes)
            : response.json === undefined
              ? ''
              : JSON.stringify(response.json);
        resolve({
          status: response.status,
          headers: { get: (name) => response.headers[name.toLowerCase()] ?? null },
          text: () => Promise.resolve(text),
        });
      });
    });

  /** Abruptly drop every open client connection (the client sees 1006). */
  dropClients(): void {
    for (const socket of this.sockets) {
      if (socket.readyState !== OPEN && socket.readyState !== CONNECTING) continue;
      this.reference.drop(socket.refId);
      socket.serverClose(1006, '');
      this.stats.drops += 1;
      this.record('drop', socket.url);
    }
  }

  /** Deliver every frame the reorder fault is holding. */
  releaseHeld(): void {
    for (const socket of this.sockets) this.release(socket, 1);
  }

  /** Number of client sockets that are open. */
  get openSockets(): number {
    return this.sockets.filter((socket) => socket.readyState === OPEN).length;
  }

  /** Move what the reference server queued onto the sockets, through the fault injector. */
  pump(): void {
    for (const socket of this.sockets) {
      if (socket.readyState === CLOSED) continue;
      this.release(socket, 0.5);
      for (;;) {
        const item = this.reference.take(socket.refId);
        if (item === undefined) break;
        if ('close' in item) {
          // The close frame follows every frame queued before it, held replies included.
          this.releaseLate(socket);
          socket.serverClose(item.close.code, item.close.reason);
          break;
        }
        this.route(socket, item.frame);
      }
      // A held reply never outlives the pump that queued it.
      this.releaseLate(socket);
    }
  }

  /**
   * What the server holds for `userId`, read through the HTTP API as that user (membership and
   * visibility apply, and so does the feature level): the `/sync` rows, every visible message,
   * the user's own emojis on each and its teams. Reading consumes no test hook.
   */
  truth(userId: string): FakeTruth {
    const token = this.token(userId);
    const sync = this.reference.probe(token, '/api/v1/sync').json as { conversations: Json[] };
    const messages = new Map<string, FakeMessageJson[]>();
    const myReactions = new Map<string, string[]>();
    for (const row of sync.conversations) {
      const id = String(row.id);
      const all: FakeMessageJson[] = [];
      let after = '0';
      for (;;) {
        const page = this.reference.probe(
          token,
          `/api/v1/conversations/${id}/messages?afterSeq=${after}&limit=100`,
        ).json as { messages: FakeMessageJson[]; hasMore: boolean; rangeTo: string };
        all.push(...page.messages);
        if (!page.hasMore) break;
        after = page.rangeTo;
      }
      messages.set(id, all);
      for (const message of all)
        myReactions.set(message.id, this.reference.ownReactions(userId, message.id));
    }
    const teamsResponse = this.reference.probe(token, '/api/v1/teams');
    const teams =
      teamsResponse.status === 200 ? (teamsResponse.json as { teams: Json[] }).teams : [];
    return { conversations: sync.conversations, messages, myReactions, teams };
  }

  /** A fault decision: never draws when the knob is 0 or absent. */
  private chance(probability: number | undefined): boolean {
    if (probability === undefined || probability <= 0) return false;
    return this.random() < probability;
  }

  private record(fault: FakeChatEvent['fault'], subject: string): void {
    if (this.trace) this.events.push({ fault, subject });
    this.onFault?.({ fault, subject });
  }

  private route(socket: FakeChatSocket, frame: ServerFrameJson): void {
    const text = JSON.stringify(frame);
    const kind = classify(frame);
    if (socket.readyState !== OPEN || !kind.live) {
      this.routeQueued(socket, frame, kind, text);
      return;
    }
    let live = text;
    if (this.chance(this.chaos.unknownFrames)) {
      this.stats.unknownFrames += 1;
      this.record('unknown-frame', kind.subject);
      const unknown = this.unknownFrame(frame, kind);
      if (unknown.replaces) live = unknown.text;
      else this.send(socket, unknown.text);
    }
    if (this.chance(this.chaos.overflow)) {
      this.stats.overflowed += 1;
      if (kind.durable && kind.conversationId !== undefined) {
        // "atılacak C çerçevesi yoksa": the queue is emptied and the resync is full. The fake
        // keeps no queue, so this case is a seeded share.
        if (this.random() < 0.2) {
          this.record('overflowed-full', kind.subject);
          this.emptyQueue(socket);
        } else {
          this.record('overflowed', kind.subject);
          this.sendLive(
            socket,
            JSON.stringify({
              id: this.reference.newId(),
              resyncRequired: { conversationIds: [kind.conversationId] },
            }),
          );
        }
      } else {
        this.record('overflowed', kind.subject);
      }
      return;
    }
    if (this.random() < (this.chaos.loss ?? 0)) {
      this.stats.lost += 1;
      this.record('lost', kind.subject);
      return;
    }
    if (this.random() < (this.chaos.reorder ?? 0)) {
      this.stats.reordered += 1;
      this.record('reordered', kind.subject);
      socket.held.push(live);
    } else {
      this.sendLive(socket, live);
    }
    if (this.random() < (this.chaos.duplicate ?? 0)) {
      this.stats.duplicated += 1;
      this.record('duplicated', kind.subject);
      // Half of the copies carry a fresh event id, as SQL-sourced frames do.
      const copy =
        this.random() < 0.5
          ? JSON.stringify({ ...(JSON.parse(live) as Json), id: this.reference.newId() })
          : live;
      socket.held.push(copy);
    }
  }

  /**
   * Something the client does not know (P1, T8): an unknown body, an empty body, a rid-less Error
   * with a code no ErrorCode names, or the frame itself with an unknown field.
   */
  private unknownFrame(
    frame: ServerFrameJson,
    kind: FrameClass,
  ): { text: string; replaces: boolean } {
    const id = this.reference.newId();
    const variant = Math.floor(this.random() * 4);
    switch (variant) {
      case 0: {
        const hint: Json = { seq: '9' };
        if (kind.conversationId !== undefined) hint.conversationId = kind.conversationId;
        return { text: JSON.stringify({ id, futureHint: hint }), replaces: false };
      }
      case 1:
        return { text: JSON.stringify({ id }), replaces: false };
      case 2:
        return {
          text: JSON.stringify({
            id,
            error: { code: 'ERROR_CODE_FROM_THE_FUTURE', message: 'A future error.' },
          }),
          replaces: false,
        };
      default:
        return { text: JSON.stringify({ ...frame, futureField: { level: 9 } }), replaces: true };
    }
  }

  private release(socket: FakeChatSocket, probability: number): void {
    if (socket.held.length === 0) return;
    const keep: string[] = [];
    for (const text of socket.held.splice(0)) {
      if (this.random() < probability) this.send(socket, text);
      else keep.push(text);
    }
    socket.held.push(...keep);
  }

  /**
   * A frame that does not cross the mesh: a reply, the Welcome, the replay and its
   * `ReplayComplete`, a resync. Never lost; a reply may be held by `ackLate`; a replay frame may
   * overflow. Order among these frames is kept.
   */
  private routeQueued(
    socket: FakeChatSocket,
    frame: ServerFrameJson,
    kind: FrameClass,
    text: string,
  ): void {
    let out = text;
    if (socket.readyState === OPEN) {
      if (frame.welcome !== undefined && socket.replayExpected) socket.replaying = true;
      if (kind.replay === true && kind.conversationId !== undefined) {
        socket.replaying = true;
        // The queue was emptied during the replay: the replay is over on this connection.
        if (socket.replayEmptied !== undefined) return;
        // C's replay overflowed: the rest of it was in the emptied queue.
        if (socket.replayDropped.has(kind.conversationId)) return;
        socket.replayCurrent = kind.conversationId;
        if (this.chance(this.chaos.overflow)) {
          this.stats.overflowed += 1;
          if (this.random() < 0.2) {
            this.record('overflowed-full', kind.subject);
            this.emptyQueue(socket);
            return;
          }
          this.record('overflowed', kind.subject);
          socket.replayDropped.add(kind.conversationId);
          this.releaseLate(socket);
          this.send(
            socket,
            JSON.stringify({
              id: this.reference.newId(),
              resyncRequired: { conversationIds: [kind.conversationId] },
            }),
          );
          return;
        }
      }
      if (frame.replayComplete !== undefined) {
        const emptied = socket.replayEmptied;
        socket.replayExpected = false;
        socket.replaying = false;
        socket.replayDropped.clear();
        socket.replayCurrent = undefined;
        socket.replayEmptied = undefined;
        if (emptied !== undefined) {
          // Queued before the overflow and dropped with it, or queued after it with the
          // cursors of the conversations finished before it (void by rule 2 either way).
          if (this.random() < 0.5) {
            this.record('replay-complete-absent', 'replayComplete');
            return;
          }
          const cursors = frame.replayComplete.cursors ?? [];
          const cut = cursors.findIndex((c) => c.conversationId === emptied.cutoff);
          const kept = cut < 0 ? [] : cursors.slice(0, cut);
          out = JSON.stringify({ ...frame, replayComplete: { cursors: kept } });
          this.record('replay-complete-void', 'replayComplete');
        }
      }
      if (kind.reply === true) {
        if (socket.late.length > 0) {
          socket.late.push(out);
          return;
        }
        if (this.chance(this.chaos.ackLate)) {
          this.stats.lateReplies += 1;
          this.record('late-reply', kind.subject);
          socket.late.push(out);
          socket.lateCountdown = this.random() < 0.5 ? 1 : 2;
          return;
        }
      }
    }
    this.releaseLate(socket);
    this.send(socket, out);
  }

  /**
   * A whole-queue overflow ("Çıkış kuyruğu taşması"): what the queue held is dropped, the frames
   * the reorder fault holds and the replies `ackLate` holds included (a dropped reply is never
   * sent again; the client's reply timeout ends that request), and `ResyncRequired{full: true}`
   * takes its place. During a replay the replay is over on this connection.
   */
  private emptyQueue(socket: FakeChatSocket): void {
    socket.held.length = 0;
    for (const text of socket.late) {
      const rid = replyRid(text);
      if (rid === undefined) continue;
      this.stats.droppedReplies += 1;
      this.record('dropped-reply', socket.requests.get(rid) ?? 'unknown');
    }
    socket.late.length = 0;
    socket.lateCountdown = 0;
    if (socket.replaying) socket.replayEmptied = { cutoff: socket.replayCurrent };
    this.send(
      socket,
      JSON.stringify({ id: this.reference.newId(), resyncRequired: { full: true } }),
    );
  }

  /** A frame on the live path's slot: counts toward releasing held replies. */
  private sendLive(socket: FakeChatSocket, text: string): void {
    this.send(socket, text);
    if (socket.late.length === 0) return;
    socket.lateCountdown -= 1;
    if (socket.lateCountdown <= 0) this.releaseLate(socket);
  }

  /** Deliver the replies `ackLate` holds (and what queued behind them), in order. */
  private releaseLate(socket: FakeChatSocket): void {
    socket.lateCountdown = 0;
    if (socket.late.length === 0) return;
    for (const text of socket.late.splice(0)) this.send(socket, text);
  }

  private send(socket: FakeChatSocket, text: string): void {
    this.stats.delivered += 1;
    socket.deliver(text);
  }
}

/** Start a fake chat server. */
export function startFakeChatServer(options: FakeChatServerOptions = {}): FakeChatServer {
  return new FakeChatServer(options);
}
