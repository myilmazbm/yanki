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
 * The fault model follows the real system. Within one WebSocket connection nothing is lost or
 * reordered (it is TCP), so replies, the replay and `ReplayComplete` arrive exactly as sent.
 * The live path crosses the node mesh and is best effort (T3): a live event or hint may be lost,
 * duplicated (sometimes under a fresh event id, as SQL-sourced copies are) or delayed past later
 * frames. A live frame may also overflow the connection's outbound queue; what then happens
 * depends on the frame's class ("İpuçları (M3)", P5): a durable frame (message events,
 * `ReadUpdated`, `MembershipChanged`, `OwnReactionsUpdated`, `ConversationUpdated`) is replaced by
 * `ResyncRequired{conversationIds:[C]}`, an ephemeral one (`TeamUpdated`, typing) just disappears.
 * A node may send frames the client does not know (P1). Connections can be dropped abruptly at any
 * time, which loses whatever was in flight, replies included. HTTP calls can fail with 503.
 *
 * Reproducible: ids come from a source seeded with `seed`, fault decisions from `random` (default
 * a PRNG seeded with `seed`), time from `now` (default frozen). The same seed and the same client
 * behaviour give the same frames in the same order. A fault knob left at 0 draws no random
 * number, so adding a knob does not shift the decisions of a run that does not use it.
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
   * Probability that a live frame overflows the outbound queue: a durable frame is replaced by
   * `ResyncRequired{conversationIds:[C]}`, an ephemeral one is dropped without a trace.
   */
  overflow?: number;
  /**
   * Probability that, before a live frame, the node sends something the client does not know: a
   * frame with an unknown body, a frame with no body, an `Error` without `rid` whose code no
   * `ErrorCode` names, or (instead of an extra frame) the live frame itself with an unknown field.
   */
  unknownFrames?: number;
}

export interface FakeChatServerOptions {
  /** Seeds the id source and, unless `random` is given, the fault decisions. Default `0x5eed`. */
  seed?: number;
  /** Uniform source in `[0, 1)` for every fault decision. Default: a PRNG seeded with `seed`. */
  random?: () => number;
  /** Virtual time in epoch ms (timestamps, rate buckets, the edit window). Default: frozen. */
  now?: () => number;
  limits?: Partial<ReferenceLimits>;
  chaos?: FakeChatChaos;
  /** The node's feature level (default 3); see {@link FakeChatServer.setFeatureLevel}. */
  featureLevel?: number;
  /** The reference server's other switches. */
  server?: Pick<ReferenceServerOptions, 'allowDeleteOwnMessage' | 'createTeamsRestrictedToAdmins'>;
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
}

/** One fault decision, recorded when `trace` is on: what happened to which kind of frame. */
export interface FakeChatEvent {
  fault:
    'lost' | 'duplicated' | 'reordered' | 'overflowed' | 'unknown-frame' | 'http-failure' | 'drop';
  /** The frame's body case (`messageAppended`, `teamUpdated`, …) or the HTTP path. */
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
  editedAt?: string;
  mentions?: { userIds?: string[]; everyone?: boolean };
  reactions?: { emoji: string; count: number; userIds?: string[] }[];
  /** M3: a root's thread summary (`{}` without replies). */
  thread?: { replyCount?: number; lastReplySeq?: string; lastReplyAt?: string };
  deletedByModerator?: boolean;
}

/** What the server holds for one user, read the way that user may read it. */
export interface FakeTruth {
  /** The `/sync` rows (with the M3 fields at level 3). */
  conversations: Record<string, unknown>[];
  /** `conversationId → messages, seq ascending` (every message the user may see). */
  messages: Map<string, FakeMessageJson[]>;
  /** `messageId → the user's own emojis` for every listed message (`[]` when none). */
  myReactions: Map<string, string[]>;
  /** `GET /api/v1/teams` (empty below feature level 3). */
  teams: Record<string, unknown>[];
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
}

function classify(frame: ServerFrameJson): FrameClass {
  const message = frame.messageAppended ?? frame.messageChanged;
  if (message !== undefined) {
    const subject = frame.messageAppended !== undefined ? 'messageAppended' : 'messageChanged';
    const live = message.path !== 'DELIVERY_PATH_REPLAY';
    const result: FrameClass = { live, durable: true, subject };
    if (message.message?.conversationId !== undefined)
      result.conversationId = message.message.conversationId;
    return result;
  }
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
  if (frame.teamUpdated !== undefined) return scoped('teamUpdated', undefined, false);
  if (frame.typingIndicator !== undefined) return scoped('typingIndicator', undefined, false);
  const subject = Object.keys(frame).find((key) => key !== 'id') ?? 'empty';
  return { live: false, durable: false, subject };
}

class FakeChatSocket implements WebSocketLike {
  readyState = CONNECTING;
  onopen: ((event: unknown) => void) | null = null;
  onmessage: ((event: MessageEventLike) => void) | null = null;
  onclose: ((event: CloseEventLike) => void) | null = null;
  onerror: ((event: unknown) => void) | null = null;
  /** Live frames held back by the reorder fault. */
  readonly held: string[] = [];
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
    this.held.length = 0;
    queueMicrotask(() => {
      this.finish(code, reason);
    });
  }

  private finish(code: number, reason: string): void {
    if (this.readyState === CLOSED) return;
    this.readyState = CLOSED;
    this.held.length = 0;
    this.onclose?.({ code, reason, wasClean: code !== 1006 });
  }
}

/** Options of an actor's send (M3 fields are ignored by a node below feature level 3). */
export interface FakeSendOptions {
  parentId?: string;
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
  };
  /** Every fault decision, in order, when `trace` is on. */
  readonly events: FakeChatEvent[] = [];
  private readonly random: () => number;
  private readonly trace: boolean;
  private readonly sockets: FakeChatSocket[] = [];
  private readonly actors: FakeChatActor[] = [];
  private readonly tokens = new Map<string, string>(); // userId → token

  constructor(options: FakeChatServerOptions = {}) {
    this.seed = options.seed ?? 0x5eed;
    const serverOptions: ReferenceServerOptions = { ...options.server, seed: this.seed };
    if (options.now !== undefined) serverOptions.now = options.now;
    if (options.featureLevel !== undefined) serverOptions.featureLevel = options.featureLevel;
    this.reference = new ReferenceServer(options.limits ?? {}, serverOptions);
    // A different stream than the id source's, so ids and faults do not shift each other.
    this.random = options.random ?? seededRandom(this.seed ^ 0x9e3779b9);
    this.trace = options.trace ?? false;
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
   * nothing. A number no `ErrorCode` names is an unknown code (P1: permanent for that request).
   * With `options.kind`, only the next request of that kind is refused (for example an
   * `editMessage`, so that the client's automatic `markRead` or `focus` does not take it).
   */
  rejectNext(
    userId: string,
    code: ErrorCodeJson | number,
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
          socket.serverClose(item.close.code, item.close.reason);
          break;
        }
        this.route(socket, item.frame);
      }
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
  }

  private route(socket: FakeChatSocket, frame: ServerFrameJson): void {
    const text = JSON.stringify(frame);
    const kind = classify(frame);
    if (socket.readyState !== OPEN || !kind.live) {
      this.send(socket, text);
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
      this.record('overflowed', kind.subject);
      if (kind.durable && kind.conversationId !== undefined) {
        this.send(
          socket,
          JSON.stringify({
            id: this.reference.newId(),
            resyncRequired: { conversationIds: [kind.conversationId] },
          }),
        );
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
      this.send(socket, live);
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
          text: JSON.stringify({ id, error: { code: 4242, message: 'A future error.' } }),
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

  private send(socket: FakeChatSocket, text: string): void {
    this.stats.delivered += 1;
    socket.deliver(text);
  }
}

/** Start a fake chat server. */
export function startFakeChatServer(options: FakeChatServerOptions = {}): FakeChatServer {
  return new FakeChatServer(options);
}
