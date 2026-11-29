import { fromJson, toJson } from '@bufbuild/protobuf';
import type { JsonValue } from '@bufbuild/protobuf';
import { ClientFrameSchema, ServerFrameSchema } from '@yanki/protocol/v1';
import type { ClientFrameJson, ErrorCodeJson, ServerFrameJson } from '@yanki/protocol/v1';
import type { FlowFixture, FlowLimitKey, FlowSeedConversation } from './flow.js';
import { testUuidV7 } from './frames.js';

/**
 * The minimal reference server of docs/protocol.md (M2).
 *
 * It exists to execute every golden flow once and keep the fixtures honest: it tracks seq, rev,
 * membership (with the visibility boundary), read cursors, focus and presence in memory, and
 * implements the wire rules (validation order, duplicates, replay plan and gate, error mapping)
 * literally. It is single-threaded and synchronous: a request's effects are queued before the
 * call returns, so a flow step can read them immediately. It is NOT the stateful fake chat
 * server of the client package and NOT a model of the real server's concurrency.
 */

export interface ReferenceLimits {
  userSendBurst: number;
  userSendPerSecond: number;
  replayLiveBufferCapacity: number;
  /** UTF-16 code units; 0 = not enforced. Owner decision pending: K10. */
  maxBodyLength: number;
  maxMetadataBytes: number;
  maxFocus: number;
  maxPresenceSubscriptions: number;
  maxPresenceSubscriptionsPerUser: number;
  maxGroupMembers: number;
  maxResumeConversations: number;
  replayPerConversation: number;
  replayTotal: number;
}

export const DEFAULT_REFERENCE_LIMITS: Readonly<ReferenceLimits> = {
  userSendBurst: Number.POSITIVE_INFINITY,
  userSendPerSecond: Number.POSITIVE_INFINITY,
  replayLiveBufferCapacity: 128,
  maxBodyLength: 4000,
  maxMetadataBytes: 4096,
  maxFocus: 5,
  maxPresenceSubscriptions: 200,
  maxPresenceSubscriptionsPerUser: 1000,
  maxGroupMembers: 250,
  maxResumeConversations: 50,
  replayPerConversation: 500,
  replayTotal: 2000,
};

/** What the reference server queued for a connection: a frame or the close it performed. */
export type ReferenceOutbound =
  { frame: ServerFrameJson } | { close: { code: number; reason: string } };

export interface ReferenceHttpResponse {
  status: number;
  headers: Record<string, string>;
  json: unknown;
}

type ConversationType = 'dm' | 'group' | 'channel';
type Role = 'member' | 'admin' | 'owner';
type Json = Record<string, unknown>;

interface RefMessage {
  id: string;
  conversationId: string;
  seq: number;
  rev: number;
  senderId: string;
  clientMsgId: string;
  body: string;
  metadata: string;
  createdAt: number;
  deletedAt?: number;
}

interface RefMember {
  userId: string;
  role: Role;
  visibleFromSeq: number;
  lastReadSeq: number;
  joinOrder: number;
}

interface RefConversation {
  id: string;
  type: ConversationType;
  title?: string;
  lastSeq: number;
  lastRev: number;
  membersRev: number;
  messages: RefMessage[];
  members: Map<string, RefMember>;
  lastMessageAt?: number;
  dmPeers?: [string, string];
}

interface ReplayEntry {
  conversationId: string;
  inSince: boolean;
  inSinceRev: boolean;
  from: number;
  sinceRev: number;
  abandoned: boolean;
}

interface BufferedEvent {
  conversationId: string;
  frame: ServerFrameJson;
  seq?: number;
  rev?: number;
}

interface ReplayState {
  entries: ReplayEntry[];
  gates: Set<string>;
  buffer: BufferedEvent[];
  paused: boolean;
  /** Pause once, after the first replayed conversation's bounds are read (test hook). */
  pauseAfterBound: boolean;
  /** Index of the entry being replayed (the replay can pause in the middle). */
  next: number;
  /** Bounds of `entries[next]` once read. */
  bound?: { throughSeq: number; throughRev: number };
  cursors: Json[];
}

type ReplayPause = 'none' | 'before-read' | 'after-bound';

interface RefConnection {
  id: number;
  out: ReferenceOutbound[];
  state: 'new' | 'open' | 'closed';
  userId?: string;
  token?: string;
  focus: Set<string>;
  subscriptions: string[];
  replay?: ReplayState;
  lastTypingAt: number;
}

interface Session {
  userId: string;
  revoked: boolean;
  pauseNextReplay: ReplayPause;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NIL = '00000000-0000-0000-0000-000000000000';
const NOT_FOUND_MESSAGE = 'Conversation not found.';
/** Group title limit in Unicode code points (docs/protocol.md, POST /conversations/group). */
const MAX_GROUP_TITLE_LENGTH = 200;

function canonicalUuid(value: unknown): string | null {
  if (typeof value !== 'string' || !UUID.test(value)) return null;
  const lower = value.toLowerCase();
  return lower === NIL ? null : lower;
}

/** Length in Unicode code points (the unit of the group title limit). */
function codePointLength(text: string): number {
  let length = 0;
  for (let i = 0; i < text.length; i += 1) {
    const unit = text.charCodeAt(i);
    // A high surrogate followed by a low surrogate is one code point.
    if (unit >= 0xd800 && unit <= 0xdbff && i + 1 < text.length) {
      const next = text.charCodeAt(i + 1);
      if (next >= 0xdc00 && next <= 0xdfff) i += 1;
    }
    length += 1;
  }
  return length;
}

function iso(ms: number): string {
  return new Date(ms).toISOString();
}

function int64(value: unknown): number | null {
  if (typeof value === 'number' && Number.isInteger(value)) return value;
  if (typeof value === 'string' && /^-?\d+$/.test(value)) return Number(value);
  if (value === undefined) return 0;
  return null;
}

function isJsonObjectText(text: string): boolean {
  try {
    const parsed: unknown = JSON.parse(text);
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed);
  } catch {
    return false;
  }
}

function canonicalCompare(a: string, b: string): number {
  if (a < b) return -1;
  return a > b ? 1 : 0;
}

class RequestError extends Error {
  constructor(
    readonly code: ErrorCodeJson,
    message: string,
    readonly retryAfterMs?: number,
  ) {
    super(message);
  }
}

const HTTP_OF: Partial<Record<ErrorCodeJson, { status: number; title: string; code: string }>> = {
  ERROR_CODE_UNAUTHENTICATED: { status: 401, title: 'Unauthorized', code: 'unauthenticated' },
  ERROR_CODE_INVALID_FRAME: { status: 400, title: 'Bad Request', code: 'bad_request' },
  ERROR_CODE_FORBIDDEN: { status: 403, title: 'Forbidden', code: 'forbidden' },
  ERROR_CODE_NOT_FOUND: { status: 404, title: 'Not Found', code: 'not_found' },
  ERROR_CODE_CONFLICT: { status: 409, title: 'Conflict', code: 'conflict' },
  ERROR_CODE_LIMIT_EXCEEDED: { status: 422, title: 'Unprocessable Entity', code: 'limit_exceeded' },
  ERROR_CODE_RATE_LIMITED: { status: 429, title: 'Too Many Requests', code: 'rate_limited' },
  ERROR_CODE_UNAVAILABLE: { status: 503, title: 'Service Unavailable', code: 'unavailable' },
  ERROR_CODE_INTERNAL: { status: 500, title: 'Internal Server Error', code: 'internal' },
};

/** The ids a seeded flow refers to by name. */
export interface ReferenceSeedIds {
  users: Map<string, string>;
  conversations: Map<string, string>;
  messages: Map<string, string>;
}

export class ReferenceServer {
  readonly limits: ReferenceLimits;
  private readonly users = new Map<string, string>(); // id → name
  private readonly devUsers = new Map<string, string>(); // name → id
  private readonly sessions = new Map<string, Session>(); // token → session
  private readonly conversations = new Map<string, RefConversation>();
  private readonly dmIndex = new Map<string, string>();
  /** `${creatorId}|${requestId}` → group id (POST /conversations/group idempotency, T10). */
  private readonly groupByRequestId = new Map<string, string>();
  private readonly byClientMsgId = new Map<string, RefMessage>();
  private readonly connections = new Map<number, RefConnection>();
  private readonly buckets = new Map<string, { tokens: number; at: number }>();
  private nextConnectionId = 1;
  private joinCounter = 0;
  private draining = false;

  constructor(limits: Partial<ReferenceLimits> = {}) {
    this.limits = { ...DEFAULT_REFERENCE_LIMITS, ...limits };
  }

  /** Build a server configured with a flow's `limits`. */
  static forFlow(fixture: FlowFixture): ReferenceServer {
    const limits: Partial<ReferenceLimits> = {};
    for (const [key, value] of Object.entries(fixture.limits) as [FlowLimitKey, number][]) {
      limits[key] = value;
    }
    return new ReferenceServer(limits);
  }

  // ---------------------------------------------------------------------------------------
  // Seeding and identities
  // ---------------------------------------------------------------------------------------

  addUser(name: string): string {
    const id = testUuidV7();
    this.users.set(id, name);
    return id;
  }

  /** A fresh session token for `userId` (each actor gets its own session). */
  issueToken(userId: string): string {
    const token = `ref-${testUuidV7()}`;
    this.sessions.set(token, { userId, revoked: false, pauseNextReplay: 'none' });
    return token;
  }

  /**
   * The next Hello authenticated with `token` holds its replay until {@link resumeReplay}:
   * `before-read` before the first read (`pause-replay`), `after-bound` after the first
   * replayed conversation's bounds are read and before its first frame
   * (`pause-replay-after-bound`).
   */
  pauseReplay(token: string, at: 'before-read' | 'after-bound' = 'before-read'): void {
    const session = this.sessions.get(token);
    if (session === undefined) throw new Error('pause-replay: unknown token');
    session.pauseNextReplay = at;
  }

  seed(fixture: FlowFixture): ReferenceSeedIds {
    const ids: ReferenceSeedIds = {
      users: new Map(),
      conversations: new Map(),
      messages: new Map(),
    };
    for (const name of fixture.seed.users) ids.users.set(name, this.addUser(name));
    for (const seed of fixture.seed.conversations) this.seedConversation(seed, ids);
    return ids;
  }

  private seedConversation(seed: FlowSeedConversation, ids: ReferenceSeedIds): void {
    const userId = (name: string): string => {
      const id = ids.users.get(name);
      if (id === undefined) throw new Error(`seed: unknown user ${name}`);
      return id;
    };
    const conversation = this.createConversation(seed.type, seed.title);
    if (seed.type === 'dm') {
      const [a, b] = seed.members.map((m) => userId(m.user));
      if (a === undefined || b === undefined) throw new Error('seed: a dm needs two members');
      conversation.dmPeers = [a, b];
      this.dmIndex.set(this.dmKey(a, b), conversation.id);
    }
    for (const member of seed.members) {
      const role: Role = member.role ?? (member.user === seed.owner ? 'owner' : 'member');
      this.addMember(conversation, userId(member.user), role, member.visibleFromSeq ?? 1);
    }
    conversation.membersRev = 1;
    ids.conversations.set(seed.name, conversation.id);
    for (const batch of seed.messages) {
      for (let i = 0; i < batch.count; i += 1) {
        const seq = conversation.lastSeq + 1;
        const message = this.appendMessage(
          conversation,
          userId(batch.sender),
          testUuidV7(),
          `seed ${seq.toString()}`,
          '',
        );
        ids.messages.set(`${seed.name}:${seq.toString()}`, message.id);
      }
    }
    for (const seq of seed.deleted) {
      const message = conversation.messages[seq - 1];
      if (message === undefined) throw new Error('seed: deleted seq out of range');
      this.deleteMessage(conversation, message);
    }
    for (const [name, seq] of Object.entries(seed.lastRead)) {
      const member = conversation.members.get(userId(name));
      if (member !== undefined)
        member.lastReadSeq = Math.max(member.lastReadSeq, Math.min(seq, conversation.lastSeq));
    }
  }

  private createConversation(type: ConversationType, title?: string): RefConversation {
    const conversation: RefConversation = {
      id: testUuidV7(),
      type,
      lastSeq: 0,
      lastRev: 0,
      membersRev: 0,
      messages: [],
      members: new Map(),
    };
    if (title !== undefined) conversation.title = title;
    this.conversations.set(conversation.id, conversation);
    return conversation;
  }

  private addMember(
    conversation: RefConversation,
    userId: string,
    role: Role,
    visibleFromSeq: number,
    lastReadSeq = visibleFromSeq - 1,
  ): void {
    this.joinCounter += 1;
    conversation.members.set(userId, {
      userId,
      role,
      visibleFromSeq,
      lastReadSeq,
      joinOrder: this.joinCounter,
    });
  }

  private appendMessage(
    conversation: RefConversation,
    senderId: string,
    clientMsgId: string,
    body: string,
    metadata: string,
  ): RefMessage {
    conversation.lastSeq += 1;
    const now = Date.now();
    const message: RefMessage = {
      id: testUuidV7(),
      conversationId: conversation.id,
      seq: conversation.lastSeq,
      rev: 0,
      senderId,
      clientMsgId,
      body,
      metadata,
      createdAt: now,
    };
    conversation.messages.push(message);
    conversation.lastMessageAt = now;
    this.byClientMsgId.set(`${senderId}|${clientMsgId}`, message);
    const sender = conversation.members.get(senderId);
    if (sender !== undefined) sender.lastReadSeq = Math.max(sender.lastReadSeq, message.seq);
    return message;
  }

  private deleteMessage(conversation: RefConversation, message: RefMessage): void {
    conversation.lastRev += 1;
    message.rev = conversation.lastRev;
    message.body = '';
    message.metadata = '';
    message.deletedAt = Date.now();
  }

  private dmKey(a: string, b: string): string {
    return canonicalCompare(a, b) <= 0 ? `${a}|${b}` : `${b}|${a}`;
  }

  // ---------------------------------------------------------------------------------------
  // Connections
  // ---------------------------------------------------------------------------------------

  connect(): number {
    const connection: RefConnection = {
      id: this.nextConnectionId,
      out: [],
      state: 'new',
      focus: new Set(),
      subscriptions: [],
      lastTypingAt: Number.NEGATIVE_INFINITY,
    };
    this.nextConnectionId += 1;
    this.connections.set(connection.id, connection);
    if (this.draining) this.close(connection, 1013, 'draining');
    return connection.id;
  }

  /** Next queued item of a connection, or `undefined` when nothing is queued. */
  take(connectionId: number): ReferenceOutbound | undefined {
    return this.connection(connectionId).out.shift();
  }

  /** The client dropped the connection without a close handshake. */
  drop(connectionId: number): void {
    const connection = this.connection(connectionId);
    if (connection.state === 'closed') return;
    this.markClosed(connection);
  }

  private connection(connectionId: number): RefConnection {
    const connection = this.connections.get(connectionId);
    if (connection === undefined) throw new Error(`unknown connection ${connectionId.toString()}`);
    return connection;
  }

  private emit(connection: RefConnection, frame: Json): void {
    if (connection.state === 'closed') return;
    connection.out.push({ frame: this.canonical(frame) });
  }

  private emitShared(connection: RefConnection, frame: ServerFrameJson): void {
    if (connection.state === 'closed') return;
    connection.out.push({ frame });
  }

  /** Validate a server frame against the schema and return its canonical proto3 JSON. */
  private canonical(frame: Json): ServerFrameJson {
    const withId = { id: testUuidV7(), ...frame };
    const message = fromJson(ServerFrameSchema, withId as JsonValue, {
      ignoreUnknownFields: false,
    });
    return toJson(ServerFrameSchema, message);
  }

  private close(connection: RefConnection, code: number, reason: string): void {
    if (connection.state === 'closed') return;
    connection.out.push({ close: { code, reason } });
    this.markClosed(connection);
  }

  private markClosed(connection: RefConnection): void {
    const wasOpen = connection.state === 'open';
    connection.state = 'closed';
    if (wasOpen && connection.userId !== undefined) {
      const userId = connection.userId;
      if (!this.isOnline(userId)) this.presenceTransition(userId, 'PRESENCE_STATUS_OFFLINE');
    }
  }

  private openConnections(): RefConnection[] {
    return [...this.connections.values()].filter((c) => c.state === 'open');
  }

  private connectionsOf(userId: string): RefConnection[] {
    return this.openConnections().filter((c) => c.userId === userId);
  }

  private isOnline(userId: string): boolean {
    return this.connectionsOf(userId).length > 0;
  }

  private error(
    connection: RefConnection,
    code: ErrorCodeJson,
    rid: string | undefined,
    message: string,
    retryAfterMs?: number,
  ): void {
    const error: Json = { code, message };
    if (rid !== undefined && rid !== '') error.rid = rid;
    if (retryAfterMs !== undefined) error.retryAfterMs = retryAfterMs;
    this.emit(connection, { error });
  }

  // ---------------------------------------------------------------------------------------
  // Server actions
  // ---------------------------------------------------------------------------------------

  drain(): void {
    this.draining = true;
    for (const connection of this.openConnections()) {
      this.emit(connection, { reconnect: { delayMs: 10_000, reason: 'draining' } });
      this.close(connection, 1001, 'draining');
    }
  }

  revokeSession(connectionId: number): void {
    const connection = this.connection(connectionId);
    if (connection.token !== undefined) {
      const session = this.sessions.get(connection.token);
      if (session !== undefined) session.revoked = true;
    }
    for (const other of this.openConnections().filter((c) => c.token === connection.token)) {
      this.emit(other, {
        error: { code: 'ERROR_CODE_UNAUTHENTICATED', message: 'The session has been revoked.' },
      });
      this.close(other, 1008, 'Unauthenticated');
    }
  }

  resumeReplay(token: string): void {
    const connection = this.openConnections().find(
      (c) => c.token === token && c.replay?.paused === true,
    );
    if (connection?.replay === undefined)
      throw new Error('resume-replay: no paused replay for this actor');
    connection.replay.paused = false;
    this.runReplay(connection, connection.replay);
  }

  // ---------------------------------------------------------------------------------------
  // Inbound frames
  // ---------------------------------------------------------------------------------------

  receive(connectionId: number, text: string): void {
    const connection = this.connection(connectionId);
    if (connection.state === 'closed') return;
    let frame: ClientFrameJson;
    try {
      const parsed = fromJson(ClientFrameSchema, JSON.parse(text) as JsonValue, {
        ignoreUnknownFields: true,
      });
      frame = toJson(ClientFrameSchema, parsed);
    } catch {
      this.error(
        connection,
        'ERROR_CODE_INVALID_FRAME',
        undefined,
        'The frame could not be parsed.',
      );
      this.close(connection, 1003, 'InvalidFrame');
      return;
    }
    const rid = frame.rid;
    if (connection.state === 'new') {
      if (frame.hello === undefined) {
        this.error(connection, 'ERROR_CODE_HELLO_REQUIRED', rid, 'Hello is required first.');
        this.close(connection, 1008, 'HelloRequired');
        return;
      }
      this.handshake(connection, frame);
      return;
    }
    if (frame.ping !== undefined) {
      this.emit(connection, { pong: { ts: frame.ping.ts ?? '0', serverTime: iso(Date.now()) } });
      return;
    }
    if (frame.bye !== undefined) {
      this.close(connection, 1000, 'bye');
      return;
    }
    if (frame.hello !== undefined) {
      this.error(connection, 'ERROR_CODE_ALREADY_AUTHENTICATED', rid, 'Already authenticated.');
      return;
    }
    if (frame.typing !== undefined) {
      this.typing(connection, frame.typing.conversationId);
      return;
    }
    const isRequest =
      frame.sendMessage !== undefined ||
      frame.deleteMessage !== undefined ||
      frame.markRead !== undefined ||
      frame.focus !== undefined ||
      frame.presenceSubscribe !== undefined;
    if (!isRequest) {
      this.error(connection, 'ERROR_CODE_INVALID_FRAME', rid, 'Unknown frame body.');
      return;
    }
    if (rid === undefined || rid === '') {
      this.error(connection, 'ERROR_CODE_INVALID_FRAME', undefined, 'A request needs a rid.');
      return;
    }
    try {
      if (frame.sendMessage !== undefined) this.sendMessage(connection, rid, frame.sendMessage);
      else if (frame.deleteMessage !== undefined)
        this.deleteMessageRequest(connection, rid, frame.deleteMessage);
      else if (frame.markRead !== undefined) this.markRead(connection, rid, frame.markRead);
      else if (frame.focus !== undefined)
        this.focus(connection, rid, frame.focus.conversationIds ?? []);
      else if (frame.presenceSubscribe !== undefined)
        this.presenceSubscribe(connection, rid, frame.presenceSubscribe.userIds ?? []);
    } catch (caught) {
      if (!(caught instanceof RequestError)) throw caught;
      this.error(connection, caught.code, rid, caught.message, caught.retryAfterMs);
    }
  }

  private resolveToken(token: string | undefined): Session | null {
    if (token === undefined || token === '') return null;
    const session = this.sessions.get(token);
    if (session !== undefined) return session.revoked ? null : session;
    if (token.startsWith('dev:') && token.length > 4) {
      const name = token.slice(4);
      let userId = this.devUsers.get(name);
      if (userId === undefined) {
        userId = this.addUser(name);
        this.devUsers.set(name, userId);
      }
      const devSession: Session = { userId, revoked: false, pauseNextReplay: 'none' };
      this.sessions.set(token, devSession);
      return devSession;
    }
    return null;
  }

  private handshake(connection: RefConnection, frame: ClientFrameJson): void {
    const hello = frame.hello ?? {};
    if (hello.protoVersion !== 1) {
      this.error(
        connection,
        'ERROR_CODE_PROTOCOL_VERSION_UNSUPPORTED',
        frame.rid,
        'Protocol version 1 is required.',
      );
      this.close(connection, 1002, 'ProtocolVersionUnsupported');
      return;
    }
    const session = this.resolveToken(hello.token);
    if (session === null) {
      this.error(connection, 'ERROR_CODE_UNAUTHENTICATED', frame.rid, 'The token was rejected.');
      this.close(connection, 1008, 'Unauthenticated');
      return;
    }
    const wasOnline = this.isOnline(session.userId);
    connection.state = 'open';
    connection.userId = session.userId;
    connection.token = hello.token ?? '';
    const limits: Json = {
      maxMetadataBytes: this.limits.maxMetadataBytes,
      maxFocus: this.limits.maxFocus,
      maxPresenceSubscriptions: this.limits.maxPresenceSubscriptions,
      maxResumeConversations: this.limits.maxResumeConversations,
    };
    if (this.limits.maxBodyLength > 0) limits.maxBodyLength = this.limits.maxBodyLength;
    this.emit(connection, {
      welcome: {
        sessionId: testUuidV7(),
        userId: session.userId,
        nodeId: 'reference',
        serverTime: iso(Date.now()),
        heartbeatIntervalMs: 25_000,
        serverVersion: 'reference',
        limits,
      },
    });
    if (!wasOnline) this.presenceTransition(session.userId, 'PRESENCE_STATUS_ONLINE');
    const since = hello.since ?? {};
    const sinceRev = hello.sinceRev ?? {};
    if (Object.keys(since).length === 0 && Object.keys(sinceRev).length === 0) return;
    const pause = session.pauseNextReplay;
    session.pauseNextReplay = 'none';
    this.planReplay(connection, since, sinceRev, pause);
  }

  // ---------------------------------------------------------------------------------------
  // Resume (docs/protocol.md "Resume (M2)")
  // ---------------------------------------------------------------------------------------

  private planReplay(
    connection: RefConnection,
    since: Record<string, string | number>,
    sinceRev: Record<string, string | number>,
    pause: ReplayPause,
  ): void {
    const userId = connection.userId ?? '';
    // Keys are canonicalised before the union and the cap; within one map the lower value of
    // colliding keys counts; negative values count as 0.
    const plan = new Map<string, { since?: number; sinceRev?: number }>();
    const collect = (map: Record<string, string | number>, field: 'since' | 'sinceRev'): void => {
      for (const [key, raw] of Object.entries(map)) {
        const canonical = canonicalUuid(key) ?? `raw:${key}`;
        const value = Math.max(0, int64(raw) ?? 0);
        const item = plan.get(canonical) ?? {};
        const current = item[field];
        item[field] = current === undefined ? value : Math.min(current, value);
        plan.set(canonical, item);
      }
    };
    collect(since, 'since');
    collect(sinceRev, 'sinceRev');
    if (plan.size > this.limits.maxResumeConversations) {
      this.emit(connection, { resyncRequired: { full: true } });
      this.emit(connection, { replayComplete: {} });
      return;
    }
    const resync: string[] = [];
    const candidates: (ReplayEntry & { estimate: number })[] = [];
    for (const [key, item] of plan) {
      const conversation = key.startsWith('raw:') ? undefined : this.conversations.get(key);
      const member = conversation?.members.get(userId);
      if (conversation === undefined || member === undefined) continue; // silently skipped
      const inSince = item.since !== undefined;
      const inSinceRev = item.sinceRev !== undefined;
      const sinceSeq = item.since ?? 0;
      const sinceRevValue = item.sinceRev ?? 0;
      if (
        (inSince && sinceSeq > conversation.lastSeq) ||
        (inSinceRev && sinceRevValue > conversation.lastRev)
      ) {
        resync.push(conversation.id);
        continue;
      }
      const from = Math.max(sinceSeq, member.visibleFromSeq - 1);
      const estimate =
        (inSince ? conversation.lastSeq - from : 0) +
        (inSinceRev ? conversation.lastRev - sinceRevValue : 0);
      candidates.push({
        conversationId: conversation.id,
        inSince,
        inSinceRev,
        from,
        sinceRev: sinceRevValue,
        abandoned: false,
        estimate,
      });
    }
    candidates.sort(
      (a, b) => a.estimate - b.estimate || canonicalCompare(a.conversationId, b.conversationId),
    );
    const entries: ReplayEntry[] = [];
    let total = 0;
    let overflowed = false;
    for (const candidate of candidates) {
      if (
        overflowed ||
        candidate.estimate > this.limits.replayPerConversation ||
        total + candidate.estimate > this.limits.replayTotal
      ) {
        if (candidate.estimate <= this.limits.replayPerConversation) overflowed = true;
        resync.push(candidate.conversationId);
        continue;
      }
      total += candidate.estimate;
      const { estimate: _estimate, ...entry } = candidate;
      entries.push(entry);
    }
    if (resync.length > 0) {
      this.emit(connection, {
        resyncRequired: { conversationIds: [...resync].sort(canonicalCompare) },
      });
    }
    const state: ReplayState = {
      entries,
      gates: new Set(entries.map((e) => e.conversationId)),
      buffer: [],
      paused: pause === 'before-read',
      pauseAfterBound: pause === 'after-bound',
      next: 0,
      cursors: [],
    };
    connection.replay = state;
    if (!state.paused) this.runReplay(connection, state);
  }

  private runReplay(connection: RefConnection, state: ReplayState): void {
    const userId = connection.userId ?? '';
    for (; state.next < state.entries.length; state.next += 1) {
      const entry = state.entries[state.next];
      const conversation =
        entry === undefined ? undefined : this.conversations.get(entry.conversationId);
      const member = conversation?.members.get(userId);
      if (
        entry === undefined ||
        entry.abandoned ||
        conversation === undefined ||
        member === undefined
      ) {
        delete state.bound;
        continue;
      }
      // Both upper bounds are read in one statement when this conversation's replay starts.
      if (state.bound === undefined) {
        state.bound = { throughSeq: conversation.lastSeq, throughRev: conversation.lastRev };
        if (state.pauseAfterBound) {
          state.pauseAfterBound = false;
          state.paused = true;
          return;
        }
      }
      const { throughSeq, throughRev } = state.bound;
      delete state.bound;
      if (entry.inSince) {
        for (const message of conversation.messages) {
          if (message.seq > entry.from && message.seq <= throughSeq) {
            this.emit(connection, {
              messageAppended: { message: this.messageJson(message), path: 'DELIVERY_PATH_REPLAY' },
            });
          }
        }
      }
      if (entry.inSinceRev) {
        const changed = conversation.messages
          .filter(
            (m) => m.rev > entry.sinceRev && m.rev <= throughRev && m.seq >= member.visibleFromSeq,
          )
          .sort((a, b) => a.rev - b.rev);
        for (const message of changed) {
          this.emit(connection, {
            messageChanged: { message: this.messageJson(message), path: 'DELIVERY_PATH_REPLAY' },
          });
        }
      }
      // Open the gate: buffered events above the bound go out in order, the rest were in the
      // replay. A stream that is not replayed for this conversation has no bound.
      state.gates.delete(conversation.id);
      const pending = state.buffer.filter((b) => b.conversationId === conversation.id);
      state.buffer = state.buffer.filter((b) => b.conversationId !== conversation.id);
      for (const item of pending) {
        const keepSeq = item.seq !== undefined && (!entry.inSince || item.seq > throughSeq);
        const keepRev = item.rev !== undefined && (!entry.inSinceRev || item.rev > throughRev);
        if (keepSeq || keepRev) this.emitShared(connection, item.frame);
      }
      const cursor: Json = { conversationId: conversation.id };
      if (entry.inSince) cursor.throughSeq = throughSeq.toString();
      if (entry.inSinceRev) cursor.throughRev = throughRev.toString();
      state.cursors.push(cursor);
    }
    this.emit(connection, { replayComplete: { cursors: state.cursors } });
    delete connection.replay;
  }

  /** Deliver a message event to one connection, through the replay gate when it is closed. */
  private deliverMessageEvent(connection: RefConnection, event: BufferedEvent): void {
    const state = connection.replay;
    if (state?.gates.has(event.conversationId) !== true) {
      this.emitShared(connection, event.frame);
      return;
    }
    if (state.buffer.length < this.limits.replayLiveBufferCapacity) {
      state.buffer.push(event);
      return;
    }
    // Overflow: drop C's buffered events (and this one), abandon C's replay, open C's gate.
    state.buffer = state.buffer.filter((b) => b.conversationId !== event.conversationId);
    state.gates.delete(event.conversationId);
    for (const entry of state.entries)
      if (entry.conversationId === event.conversationId) entry.abandoned = true;
    this.emit(connection, { resyncRequired: { conversationIds: [event.conversationId] } });
  }

  // ---------------------------------------------------------------------------------------
  // Fan-out
  // ---------------------------------------------------------------------------------------

  private messageJson(message: RefMessage): Json {
    const json: Json = {
      id: message.id,
      conversationId: message.conversationId,
      seq: message.seq.toString(),
      rev: message.rev.toString(),
      senderId: message.senderId,
      clientMsgId: message.clientMsgId,
      body: message.body,
      metadata: message.metadata,
      createdAt: iso(message.createdAt),
    };
    if (message.deletedAt !== undefined) json.deletedAt = iso(message.deletedAt);
    return json;
  }

  private publishMessage(
    conversation: RefConversation,
    message: RefMessage,
    kind: 'appended' | 'changed',
    path?: string,
  ): void {
    const body: Json = { message: this.messageJson(message) };
    if (path !== undefined) body.path = path;
    const frame = this.canonical(
      kind === 'appended' ? { messageAppended: body } : { messageChanged: body },
    );
    for (const connection of this.openConnections()) {
      const member =
        connection.userId === undefined ? undefined : conversation.members.get(connection.userId);
      if (member === undefined || message.seq < member.visibleFromSeq) continue;
      const event: BufferedEvent = { conversationId: conversation.id, frame };
      if (kind === 'appended') event.seq = message.seq;
      else event.rev = message.rev;
      this.deliverMessageEvent(connection, event);
    }
  }

  private publishMembership(
    conversation: RefConversation,
    added: string[],
    removed: string[],
  ): void {
    const frame = this.canonical({
      membershipChanged: {
        conversationId: conversation.id,
        membersRev: conversation.membersRev.toString(),
        addedUserIds: added,
        removedUserIds: removed,
      },
    });
    const recipients = new Set([...conversation.members.keys(), ...removed]);
    for (const connection of this.openConnections()) {
      if (connection.userId !== undefined && recipients.has(connection.userId))
        this.emitShared(connection, frame);
    }
  }

  private presenceTransition(
    userId: string,
    status: 'PRESENCE_STATUS_ONLINE' | 'PRESENCE_STATUS_OFFLINE',
  ): void {
    const subscribers = this.openConnections().filter((c) => c.subscriptions.includes(userId));
    if (subscribers.length === 0) return;
    const frame = this.canonical({ presenceUpdate: { entries: [{ userId, status }] } });
    for (const connection of subscribers) this.emitShared(connection, frame);
  }

  // ---------------------------------------------------------------------------------------
  // Requests
  // ---------------------------------------------------------------------------------------

  private takeSendToken(userId: string): void {
    const { userSendBurst: burst, userSendPerSecond: rate } = this.limits;
    if (!Number.isFinite(burst)) return;
    const now = Date.now();
    const bucket = this.buckets.get(userId) ?? { tokens: burst, at: now };
    bucket.tokens = Math.min(burst, bucket.tokens + ((now - bucket.at) / 1000) * rate);
    bucket.at = now;
    if (bucket.tokens < 1) {
      this.buckets.set(userId, bucket);
      throw new RequestError(
        'ERROR_CODE_RATE_LIMITED',
        'Send rate exceeded.',
        Math.ceil(((1 - bucket.tokens) / rate) * 1000),
      );
    }
    bucket.tokens -= 1;
    this.buckets.set(userId, bucket);
  }

  private memberConversation(
    userId: string,
    conversationId: string | null,
  ): { conversation: RefConversation; member: RefMember } {
    const conversation =
      conversationId === null ? undefined : this.conversations.get(conversationId);
    const member = conversation?.members.get(userId);
    if (conversation === undefined || member === undefined) {
      throw new RequestError('ERROR_CODE_NOT_FOUND', NOT_FOUND_MESSAGE);
    }
    return { conversation, member };
  }

  private requireUuid(value: unknown, field: string): string {
    const id = canonicalUuid(value);
    if (id === null) throw new RequestError('ERROR_CODE_INVALID_FRAME', `${field} must be a UUID.`);
    return id;
  }

  private sendMessage(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['sendMessage']>,
  ): void {
    const userId = connection.userId ?? '';
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const clientMsgId = this.requireUuid(request.clientMsgId, 'clientMsgId');
    const body = request.body ?? '';
    const metadata = request.metadata ?? '';
    if (body === '') throw new RequestError('ERROR_CODE_INVALID_FRAME', 'body must not be empty.');
    if (metadata !== '' && !isJsonObjectText(metadata)) {
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'metadata must be a JSON object.');
    }
    if (this.limits.maxBodyLength > 0 && body.length > this.limits.maxBodyLength) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'body is too long.');
    }
    if (new TextEncoder().encode(metadata).length > this.limits.maxMetadataBytes) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'metadata is too large.');
    }
    this.takeSendToken(userId);
    const existing = this.byClientMsgId.get(`${userId}|${clientMsgId}`);
    if (existing !== undefined) {
      if (existing.conversationId !== conversationId) {
        throw new RequestError(
          'ERROR_CODE_CONFLICT',
          'clientMsgId was used in another conversation.',
        );
      }
      this.emit(connection, {
        ack: {
          rid,
          id: existing.id,
          seq: existing.seq.toString(),
          createdAt: iso(existing.createdAt),
        },
      });
      // Re-broadcast only while the sender is still a member (a removed sender gets the Ack only).
      const conversation = this.conversations.get(existing.conversationId);
      if (conversation?.members.has(userId) === true)
        this.publishMessage(conversation, existing, 'appended', 'DELIVERY_PATH_REBROADCAST');
      return;
    }
    const { conversation } = this.memberConversation(userId, conversationId);
    const message = this.appendMessage(conversation, userId, clientMsgId, body, metadata);
    this.emit(connection, {
      ack: { rid, id: message.id, seq: message.seq.toString(), createdAt: iso(message.createdAt) },
    });
    this.publishMessage(conversation, message, 'appended');
  }

  private deleteMessageRequest(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['deleteMessage']>,
  ): void {
    const userId = connection.userId ?? '';
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const messageId = this.requireUuid(request.messageId, 'messageId');
    this.takeSendToken(userId);
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const message = conversation.messages.find((m) => m.id === messageId);
    if (message === undefined || message.seq < member.visibleFromSeq) {
      throw new RequestError('ERROR_CODE_NOT_FOUND', 'Message not found.');
    }
    if (message.senderId !== userId)
      throw new RequestError('ERROR_CODE_FORBIDDEN', 'Only the sender may delete a message.');
    if (message.deletedAt !== undefined) {
      this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
      return;
    }
    this.deleteMessage(conversation, message);
    this.emit(connection, { ack: { rid, id: message.id, rev: message.rev.toString() } });
    this.publishMessage(conversation, message, 'changed');
  }

  private markRead(
    connection: RefConnection,
    rid: string,
    request: NonNullable<ClientFrameJson['markRead']>,
  ): void {
    const userId = connection.userId ?? '';
    const conversationId = this.requireUuid(request.conversationId, 'conversationId');
    const seq = int64(request.seq);
    if (seq === null || seq < 0)
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'seq must be a non-negative integer.');
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const next = Math.max(member.lastReadSeq, Math.min(seq, conversation.lastSeq));
    const increased = next > member.lastReadSeq;
    member.lastReadSeq = next;
    this.emit(connection, { ack: { rid } });
    if (!increased) return;
    const frame = this.canonical({
      readUpdated: { conversationId: conversation.id, lastReadSeq: next.toString() },
    });
    for (const own of this.connectionsOf(userId)) this.emitShared(own, frame);
  }

  private focus(connection: RefConnection, rid: string, ids: string[]): void {
    const userId = connection.userId ?? '';
    const conversationIds = ids.map((id) => this.requireUuid(id, 'conversationIds'));
    if (new Set(conversationIds).size > this.limits.maxFocus) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many focused conversations.');
    }
    for (const id of conversationIds) this.memberConversation(userId, id);
    connection.focus = new Set(conversationIds);
    this.emit(connection, { ack: { rid } });
  }

  private typing(connection: RefConnection, rawConversationId: string | undefined): void {
    const userId = connection.userId ?? '';
    const conversationId = canonicalUuid(rawConversationId);
    if (conversationId === null || !connection.focus.has(conversationId)) return;
    const conversation = this.conversations.get(conversationId);
    if (conversation?.members.has(userId) !== true) return;
    const now = Date.now();
    if (now - connection.lastTypingAt < 1000) return;
    connection.lastTypingAt = now;
    const frame = this.canonical({ typingIndicator: { conversationId, userId } });
    for (const other of this.openConnections()) {
      if (other.userId === undefined || other.userId === userId) continue;
      if (!conversation.members.has(other.userId) || !other.focus.has(conversationId)) continue;
      this.emitShared(other, frame);
    }
  }

  private presenceSubscribe(connection: RefConnection, rid: string, ids: string[]): void {
    const userIds = [...new Set(ids.map((id) => this.requireUuid(id, 'userIds')))];
    if (userIds.length > this.limits.maxPresenceSubscriptions) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many presence subscriptions.');
    }
    const others = this.connectionsOf(connection.userId ?? '')
      .filter((c) => c !== connection)
      .reduce((n, c) => n + c.subscriptions.length, 0);
    if (others + userIds.length > this.limits.maxPresenceSubscriptionsPerUser) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many presence subscriptions.');
    }
    connection.subscriptions = userIds;
    this.emit(connection, { ack: { rid } });
    this.emit(connection, {
      presenceUpdate: {
        entries: userIds.map((userId) => ({
          userId,
          status: this.isOnline(userId) ? 'PRESENCE_STATUS_ONLINE' : 'PRESENCE_STATUS_OFFLINE',
        })),
      },
    });
  }

  // ---------------------------------------------------------------------------------------
  // HTTP (docs/protocol.md "HTTP API (M2)")
  // ---------------------------------------------------------------------------------------

  http(
    token: string | undefined,
    method: string,
    path: string,
    body?: unknown,
  ): ReferenceHttpResponse {
    try {
      const session = this.resolveToken(token);
      if (session === null)
        throw new RequestError('ERROR_CODE_UNAUTHENTICATED', 'Unauthenticated.');
      return this.route(session.userId, method, path, body);
    } catch (caught) {
      if (!(caught instanceof RequestError)) throw caught;
      const mapped = HTTP_OF[caught.code] ?? {
        status: 500,
        title: 'Internal Server Error',
        code: 'internal',
      };
      const json: Json = { title: mapped.title, status: mapped.status, code: mapped.code };
      const headers: Record<string, string> = { 'content-type': 'application/problem+json' };
      if (caught.retryAfterMs !== undefined) {
        json.retryAfterMs = caught.retryAfterMs;
        headers['retry-after'] = Math.ceil(caught.retryAfterMs / 1000).toString();
      }
      return { status: mapped.status, headers, json };
    }
  }

  private route(
    userId: string,
    method: string,
    rawPath: string,
    body: unknown,
  ): ReferenceHttpResponse {
    const url = new URL(rawPath, 'http://reference.invalid');
    const segments = url.pathname.split('/').filter((s) => s !== '');
    const ok = (status: number, json: unknown): ReferenceHttpResponse => ({
      status,
      headers: { 'content-type': 'application/json' },
      json,
    });
    const [api, version, resource, idSegment, sub, subId] = segments;
    if (api !== 'api' || version !== 'v1')
      throw new RequestError('ERROR_CODE_NOT_FOUND', 'No such endpoint.');
    if (resource === 'sync' && segments.length === 3 && method === 'GET')
      return ok(200, this.syncBody(userId));
    if (resource !== 'conversations')
      throw new RequestError('ERROR_CODE_NOT_FOUND', 'No such endpoint.');
    if (segments.length === 4 && idSegment === 'dm' && method === 'POST')
      return this.createDm(userId, body, ok);
    if (segments.length === 4 && idSegment === 'group' && method === 'POST')
      return this.createGroup(userId, body, ok);
    const conversationId = canonicalUuid(idSegment);
    if (segments.length === 5 && sub === 'messages' && method === 'GET') {
      return ok(200, this.historyPage(userId, conversationId, url.searchParams));
    }
    if (segments.length === 5 && sub === 'changes' && method === 'GET') {
      return ok(200, this.changesPage(userId, conversationId, url.searchParams));
    }
    if (segments.length === 5 && sub === 'members' && method === 'GET') {
      const { conversation } = this.memberConversation(userId, conversationId);
      return ok(200, {
        membersRev: conversation.membersRev.toString(),
        members: [...conversation.members.values()].map((m) => ({
          userId: m.userId,
          role: m.role,
        })),
      });
    }
    if (segments.length === 5 && sub === 'members' && method === 'POST') {
      return ok(200, this.addMembers(userId, conversationId, body));
    }
    if (segments.length === 6 && sub === 'members' && method === 'DELETE') {
      return ok(200, this.removeMember(userId, conversationId, subId));
    }
    throw new RequestError('ERROR_CODE_NOT_FOUND', 'No such endpoint.');
  }

  private syncRow(conversation: RefConversation, userId: string): Json {
    const member = conversation.members.get(userId);
    const row: Json = {
      id: conversation.id,
      type: conversation.type,
      lastSeq: conversation.lastSeq.toString(),
      lastRev: conversation.lastRev.toString(),
      lastReadSeq: (member?.lastReadSeq ?? 0).toString(),
      visibleFromSeq: (member?.visibleFromSeq ?? 1).toString(),
      membersRev: conversation.membersRev.toString(),
      role: member?.role ?? 'member',
    };
    if (conversation.title !== undefined) row.title = conversation.title;
    if (conversation.dmPeers !== undefined)
      row.dmPeerId = conversation.dmPeers.find((p) => p !== userId) ?? userId;
    if (conversation.lastMessageAt !== undefined)
      row.lastMessageAt = iso(conversation.lastMessageAt);
    return row;
  }

  private syncBody(userId: string): Json {
    const conversations = [...this.conversations.values()]
      .filter((c) => c.members.has(userId))
      .map((c) => this.syncRow(c, userId));
    return { conversations, serverTime: iso(Date.now()) };
  }

  private limitParam(params: URLSearchParams, fallback: number): number {
    const raw = params.get('limit');
    if (raw === null) return fallback;
    const value = Number(raw);
    if (!Number.isInteger(value) || value < 1 || value > 100)
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'limit is out of range.');
    return value;
  }

  private seqParam(params: URLSearchParams, name: string): number | undefined {
    const raw = params.get(name);
    if (raw === null) return undefined;
    if (!/^\d+$/.test(raw))
      throw new RequestError('ERROR_CODE_INVALID_FRAME', `${name} must be a non-negative integer.`);
    return Number(raw);
  }

  private historyPage(
    userId: string,
    conversationId: string | null,
    params: URLSearchParams,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const before = this.seqParam(params, 'beforeSeq');
    const after = this.seqParam(params, 'afterSeq');
    if (before !== undefined && after !== undefined)
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'beforeSeq and afterSeq are exclusive.');
    const limit = this.limitParam(params, 50);
    const visibleFrom = member.visibleFromSeq;
    const visible = conversation.messages.filter((m) => m.seq >= visibleFrom);
    let selected: RefMessage[];
    let rangeFrom: number;
    let rangeTo: number;
    let hasMore: boolean;
    if (after !== undefined) {
      const candidates = visible.filter((m) => m.seq > after);
      selected = candidates.slice(0, limit);
      hasMore = candidates.length > limit;
      rangeFrom = Math.max(after + 1, visibleFrom);
      rangeTo = hasMore ? (selected.at(-1)?.seq ?? conversation.lastSeq) : conversation.lastSeq;
    } else {
      const upper =
        before === undefined ? conversation.lastSeq : Math.min(before - 1, conversation.lastSeq);
      const candidates = visible.filter((m) => m.seq <= upper);
      selected = candidates.slice(Math.max(0, candidates.length - limit));
      hasMore = candidates.length > limit;
      rangeTo = upper;
      rangeFrom = hasMore ? (selected[0]?.seq ?? visibleFrom) : visibleFrom;
    }
    return {
      messages: selected.map((m) => this.httpMessage(m)),
      rangeFrom: rangeFrom.toString(),
      rangeTo: rangeTo.toString(),
      hasMore,
    };
  }

  private changesPage(
    userId: string,
    conversationId: string | null,
    params: URLSearchParams,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    const sinceRev = this.seqParam(params, 'sinceRev');
    if (sinceRev === undefined)
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'sinceRev is required.');
    const limit = this.limitParam(params, 100);
    const candidates = conversation.messages
      .filter((m) => m.rev > sinceRev && m.seq >= member.visibleFromSeq)
      .sort((a, b) => a.rev - b.rev);
    const selected = candidates.slice(0, limit);
    const hasMore = candidates.length > limit;
    const rangeToRev = hasMore
      ? (selected.at(-1)?.rev ?? conversation.lastRev)
      : conversation.lastRev;
    return {
      changes: selected.map((m) => this.httpMessage(m)),
      rangeFromRev: (sinceRev + 1).toString(),
      rangeToRev: rangeToRev.toString(),
      hasMore,
    };
  }

  /** The proto3 JSON of a ChatMessage (default values omitted), as the HTTP API returns it. */
  private httpMessage(message: RefMessage): unknown {
    const frame = this.canonical({ messageAppended: { message: this.messageJson(message) } });
    return frame.messageAppended?.message;
  }

  private requireBodyObject(body: unknown): Json {
    if (typeof body !== 'object' || body === null || Array.isArray(body)) {
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'A JSON object body is required.');
    }
    return body as Json;
  }

  /** Format only: an array of well-formed ids, duplicates removed. No user lookup. */
  private parseUserIds(value: unknown): string[] {
    if (!Array.isArray(value))
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'A user id list is required.');
    return [...new Set(value.map((v) => this.requireUuid(v, 'userIds')))];
  }

  private requireKnownUsers(ids: string[]): void {
    for (const id of ids) {
      if (!this.users.has(id)) throw new RequestError('ERROR_CODE_NOT_FOUND', 'User not found.');
    }
  }

  private createDm(
    userId: string,
    body: unknown,
    ok: (status: number, json: unknown) => ReferenceHttpResponse,
  ): ReferenceHttpResponse {
    const peer = this.requireUuid(this.requireBodyObject(body).userId, 'userId');
    if (peer === userId)
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'A direct message needs another user.');
    if (!this.users.has(peer)) throw new RequestError('ERROR_CODE_NOT_FOUND', 'User not found.');
    const key = this.dmKey(userId, peer);
    const existing = this.dmIndex.get(key);
    if (existing !== undefined) {
      const conversation = this.conversations.get(existing);
      if (conversation !== undefined)
        return ok(200, { conversation: this.syncRow(conversation, userId) });
    }
    const conversation = this.createConversation('dm');
    conversation.dmPeers = [userId, peer];
    this.dmIndex.set(key, conversation.id);
    this.addMember(conversation, userId, 'member', 1);
    this.addMember(conversation, peer, 'member', 1);
    conversation.membersRev = 1;
    this.publishMembership(conversation, [userId, peer], []);
    return ok(201, { conversation: this.syncRow(conversation, userId) });
  }

  private createGroup(
    userId: string,
    body: unknown,
    ok: (status: number, json: unknown) => ReferenceHttpResponse,
  ): ReferenceHttpResponse {
    // Order: body format → retry of a known requestId → title limit → (rate) → cap by list
    // length → user lookup.
    const request = this.requireBodyObject(body);
    const requestId = this.requireUuid(request.requestId, 'requestId');
    const listed = this.parseUserIds(request.memberUserIds ?? []);
    const title = request.title;
    if (title !== undefined && (typeof title !== 'string' || title === '')) {
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'title must be a non-empty string.');
    }
    const requestKey = `${userId}|${requestId}`;
    const existing = this.groupByRequestId.get(requestKey);
    if (existing !== undefined) {
      // The first request wins; a retry by a creator who is no longer a member is a non-member.
      const { conversation } = this.memberConversation(userId, existing);
      return ok(200, { conversation: this.syncRow(conversation, userId) });
    }
    if (typeof title === 'string' && codePointLength(title) > MAX_GROUP_TITLE_LENGTH)
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'title is too long.');
    const members = [userId, ...listed.filter((id) => id !== userId)];
    if (members.length > this.limits.maxGroupMembers)
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many members.');
    this.requireKnownUsers(listed);
    const conversation = this.createConversation('group', title);
    this.groupByRequestId.set(requestKey, conversation.id);
    for (const member of members)
      this.addMember(conversation, member, member === userId ? 'owner' : 'member', 1);
    conversation.membersRev = 1;
    this.publishMembership(conversation, members, []);
    return ok(201, { conversation: this.syncRow(conversation, userId) });
  }

  private addMembers(userId: string, conversationId: string | null, body: unknown): Json {
    const { conversation } = this.memberConversation(userId, conversationId);
    if (conversation.type !== 'group')
      throw new RequestError('ERROR_CODE_INVALID_FRAME', 'Members can only be added to a group.');
    // Order: membership → type → body format → (rate) → cap by list length → user lookup → total cap.
    const request = this.requireBodyObject(body);
    const ids = this.parseUserIds(request.userIds);
    if (ids.length > this.limits.maxGroupMembers)
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many members.');
    this.requireKnownUsers(ids);
    const includeHistory = request.includeHistory === true;
    const added = ids.filter((id) => !conversation.members.has(id));
    if (conversation.members.size + added.length > this.limits.maxGroupMembers) {
      throw new RequestError('ERROR_CODE_LIMIT_EXCEEDED', 'Too many members.');
    }
    if (added.length > 0) {
      for (const id of added)
        this.addMember(
          conversation,
          id,
          'member',
          includeHistory ? 1 : conversation.lastSeq + 1,
          conversation.lastSeq,
        );
      conversation.membersRev += 1;
      this.publishMembership(conversation, added, []);
    }
    return { membersRev: conversation.membersRev.toString(), added };
  }

  private removeMember(
    userId: string,
    conversationId: string | null,
    rawTarget: string | undefined,
  ): Json {
    const { conversation, member } = this.memberConversation(userId, conversationId);
    if (conversation.type !== 'group')
      throw new RequestError(
        'ERROR_CODE_INVALID_FRAME',
        'Members can only be removed from a group.',
      );
    // A malformed target is treated like a well-formed id of no user: "target not a member".
    const target = canonicalUuid(rawTarget) ?? '';
    if (target !== userId && member.role !== 'owner')
      throw new RequestError('ERROR_CODE_FORBIDDEN', 'Only the owner removes others.');
    const removed = conversation.members.get(target);
    if (removed === undefined) return { membersRev: conversation.membersRev.toString() };
    conversation.members.delete(target);
    if (removed.role === 'owner') {
      const heir = [...conversation.members.values()].sort(
        (a, b) => a.joinOrder - b.joinOrder || canonicalCompare(a.userId, b.userId),
      )[0];
      if (heir !== undefined) heir.role = 'owner';
    }
    conversation.membersRev += 1;
    for (const connection of this.connectionsOf(target)) connection.focus.delete(conversation.id);
    this.publishMembership(conversation, [], [target]);
    return { membersRev: conversation.membersRev.toString() };
  }
}
