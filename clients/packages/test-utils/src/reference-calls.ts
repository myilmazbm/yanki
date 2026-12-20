import type { FlowMediaEvent } from './flow.js';

/**
 * M5: the calls of the reference server (docs/protocol.md "M5: aramalar, toplantılar, push", from
 * "Arama modeli" to "Arama hata kodları (M5)"), taken literally and kept in memory: the state
 * machine and its races, the per-person hint and the conversation hint, the ring deadline, the
 * seat and the request that holds it, the media pair, the call card, the link meeting and the host
 * controls. Like the rest of the reference server it is synchronous and deterministic: the ring
 * never ends by itself (`ring-expire`), media events come only from `media-event`, the server's
 * re-announcement only from {@link ReferenceCalls.reannounce}.
 *
 * Not modelled: LiveKit itself (the pair is an opaque address and a made-up token; a host's mute is
 * only checked), the call request bucket (`CallRequestsPerSecond`: no flow sets it), the
 * reconciliation job, and the push rule.
 */

type Json = Record<string, unknown>;

type Kind = 'direct' | 'group' | 'meeting';
type State = 'ringing' | 'active' | 'ended';
type Outcome = 'completed' | 'missed' | 'declined' | 'cancelled' | 'failed';
type RowState = 'ringing' | 'joined' | 'left' | 'declined' | 'missed' | 'removed';
type Role = 'participant' | 'host' | 'cohost' | 'viewer';

const KIND_NAME: Record<Kind, string> = {
  direct: 'CALL_KIND_DIRECT',
  group: 'CALL_KIND_GROUP',
  meeting: 'CALL_KIND_MEETING',
};
const STATE_NAME: Record<State, string> = {
  ringing: 'CALL_STATE_RINGING',
  active: 'CALL_STATE_ACTIVE',
  ended: 'CALL_STATE_ENDED',
};
const OUTCOME_NAME: Record<Outcome, string> = {
  completed: 'CALL_OUTCOME_COMPLETED',
  missed: 'CALL_OUTCOME_MISSED',
  declined: 'CALL_OUTCOME_DECLINED',
  cancelled: 'CALL_OUTCOME_CANCELLED',
  failed: 'CALL_OUTCOME_FAILED',
};
const ROW_NAME: Record<RowState, string> = {
  ringing: 'CALL_PARTICIPANT_STATE_RINGING',
  joined: 'CALL_PARTICIPANT_STATE_JOINED',
  left: 'CALL_PARTICIPANT_STATE_LEFT',
  declined: 'CALL_PARTICIPANT_STATE_DECLINED',
  missed: 'CALL_PARTICIPANT_STATE_MISSED',
  removed: 'CALL_PARTICIPANT_STATE_REMOVED',
};

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const NIL = '00000000-0000-0000-0000-000000000000';
/** Unannounced M5 constants (`CallContract`). */
const SECRET_LENGTH = 43;
const MAX_TITLE_LENGTH = 200;

/** The default media nodes of a reference node (two, so that a test can move a room). */
export const REFERENCE_MEDIA_NODES: readonly string[] = ['media-1', 'media-2'];

/** An HTTP refusal of a call route: the status and the protocol's `code`. */
export class CallHttpError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
  ) {
    super(message);
  }
}

const fail = (status: number, code: string, message: string): CallHttpError =>
  new CallHttpError(status, code, message);
const notFound = (): CallHttpError => fail(404, 'not_found', 'Call not found.');
const badRequest = (message: string): CallHttpError => fail(400, 'bad_request', message);
const forbidden = (message: string): CallHttpError => fail(403, 'forbidden', message);
const ended = (): CallHttpError => fail(409, 'call_ended', 'The call has ended.');
const removed = (): CallHttpError => fail(403, 'call_removed', 'You were removed from the call.');
const seatMoved = (): CallHttpError => fail(409, 'seat_moved', 'Another request holds your seat.');
const full = (): CallHttpError => fail(422, 'call_full', 'The call is full.');
const noMedia = (): CallHttpError =>
  fail(503, 'media_unavailable', 'No healthy media node is available.');

/** What the reference server lends the calls: its clock, ids, conversations, fan-out and bucket. */
export interface ReferenceCallsHost {
  now(): number;
  newId(): string;
  readonly limits: {
    ringSeconds: number;
    ringMaxMembers: number;
    maxCallParticipants: number;
  };
  /** The conversation as `userId` sees it; `undefined` when not a member (or none). */
  conversationOf(
    conversationId: string,
    userId: string,
  ): { type: 'dm' | 'group' | 'channel'; archived: boolean; memberIds: string[] } | undefined;
  /** The conversation's current members. */
  memberIds(conversationId: string): string[];
  /** A hint frame to every open connection of `userIds` ("İpuçları (M3)"). */
  hint(frame: Json, userIds: Iterable<string>): void;
  /** Write the call card into its conversation and publish it ("Arama kartı", T10). */
  writeCard(conversationId: string, senderId: string, card: Json): void;
  /** The start bucket (`429` with its wait when empty). */
  takeStartToken(userId: string): void;
}

interface Row {
  userId: string;
  state: RowState;
  role: Role;
  /** The request that holds the seat (while `joined`). */
  seat?: string;
  /** The session (token) the seat was taken from (P1). */
  session?: string;
  /** P48: the seat's media session left and no new one came yet (the seat still waits). */
  mediaGone?: boolean;
}

interface Call {
  id: string;
  conversationId?: string;
  kind: Kind;
  state: State;
  outcome?: Outcome;
  version: number;
  startedBy: string;
  startedAt: number;
  answeredAt?: number;
  endedAt?: number;
  ringDeadline?: number;
  webinar: boolean;
  title?: string;
  secret?: string;
  node: string;
  rows: Map<string, Row>;
}

/** The calls of one reference node. */
export class ReferenceCalls {
  private readonly calls = new Map<string, Call>();
  /** `${starter}|${requestId}` → call (the start's idempotency key). */
  private readonly starts = new Map<string, string>();
  /** Configured media nodes → healthy. Empty: no media configured (`callsEnabled` absent). */
  private readonly nodes = new Map<string, boolean>();
  /** Every media pair handed out, newest last: a test can see the seats' addresses. */
  readonly pairs: { callId: string; userId: string; url: string }[] = [];

  constructor(
    private readonly host: ReferenceCallsHost,
    nodes: readonly string[] = REFERENCE_MEDIA_NODES,
  ) {
    for (const node of nodes) this.nodes.set(node, true);
  }

  /** At least one media node is configured (`Welcome.limits.callsEnabled`). */
  get configured(): boolean {
    return this.nodes.size > 0;
  }

  /** Test hook: a media node's health as the node's probe sees it. */
  setNodeHealthy(node: string, healthy: boolean): void {
    if (!this.nodes.has(node)) throw new Error(`unknown media node ${node}`);
    this.nodes.set(node, healthy);
  }

  /** The node a call is placed on (test oracle). */
  nodeOf(callId: string): string | undefined {
    return this.calls.get(callId)?.node;
  }

  /**
   * The person who started call `callId` of conversation `conversationId`, for the push
   * notification's content ("Cihazlar ve web push (T15)": the caller's name); `undefined` when the
   * call does not exist or belongs to another conversation. Membership is the caller's to check.
   */
  starterOf(conversationId: string, callId: string): string | undefined {
    const call = this.calls.get(callId.toLowerCase());
    return call?.conversationId === conversationId ? call.startedBy : undefined;
  }

  // ---------------------------------------------------------------------------------------
  // Routes
  // ---------------------------------------------------------------------------------------

  /**
   * Route a call request; `undefined` when the route is not a call route. `token` is the caller's
   * session (the seat remembers it, P1).
   */
  route(
    userId: string,
    token: string,
    method: string,
    segments: readonly string[],
    body: unknown,
  ): { status: number; json: Json } | undefined {
    const [resource, a, b, c, d] = segments;
    if (resource === 'meetings' && method === 'POST' && a === undefined)
      return this.createMeeting(userId, token, body);
    if (resource === 'conversations' && b === 'calls' && c === undefined && method === 'POST')
      return this.start(userId, token, a, body);
    if (resource !== 'calls') return undefined;
    if (a === undefined) {
      if (method === 'GET') return { status: 200, json: this.list(userId) };
      return undefined;
    }
    const call = this.visible(userId, a, method === 'POST' && b === 'join' ? body : undefined);
    const ok = (json: Json): { status: number; json: Json } => ({ status: 200, json });
    if (b === undefined && method === 'GET') return ok(this.answer(call, userId, true));
    if (b === 'participants' && c !== undefined) {
      if (d === 'mute' && method === 'POST') return ok(this.mute(call, userId, c));
      if (d === 'cohost' && method === 'PUT') return ok(this.cohost(call, userId, c, body));
      if (d === undefined && method === 'DELETE') return ok(this.remove(call, userId, c));
      return undefined;
    }
    if (method !== 'POST' || c !== undefined) return undefined;
    switch (b) {
      case 'accept':
        return ok(this.accept(call, userId, token, this.requestId(body)));
      case 'join':
        return ok(this.join(call, userId, token, this.requestId(body)));
      case 'locate':
        return ok(this.locate(call, userId, this.requestId(body)));
      case 'decline':
        return ok(this.decline(call, userId));
      case 'cancel':
        return ok(this.cancel(call, userId));
      case 'leave':
        return ok(this.leave(call, userId));
      case 'end':
        return ok(this.end(call, userId));
      case undefined:
      default:
        return undefined;
    }
  }

  private requestId(body: unknown): string {
    const value = isObject(body) ? body.requestId : undefined;
    const id = typeof value === 'string' && UUID.test(value) ? value.toLowerCase() : null;
    if (id === null || id === NIL) throw badRequest('requestId must be a UUID.');
    return id;
  }

  /** Whoever may see the call ("Arama uçları"); everybody else gets the same 404. */
  private visible(userId: string, rawId: string, joinBody?: unknown): Call {
    const call = UUID.test(rawId) ? this.calls.get(rawId.toLowerCase()) : undefined;
    if (call === undefined) throw notFound();
    if (call.conversationId !== undefined) {
      if (this.host.conversationOf(call.conversationId, userId) === undefined) throw notFound();
      return call;
    }
    if (call.rows.has(userId)) return call;
    const secret = isObject(joinBody) ? joinBody.secret : undefined;
    if (joinBody !== undefined && typeof secret === 'string' && secret === call.secret) return call;
    throw notFound();
  }

  // ---------------------------------------------------------------------------------------
  // Starting
  // ---------------------------------------------------------------------------------------

  private start(
    userId: string,
    token: string,
    rawConversationId: string | undefined,
    body: unknown,
  ): { status: number; json: Json } {
    if (!isObject(body)) throw badRequest('The body must be an object.');
    const requestId = this.requestId(body);
    const mode = body.mode;
    if (mode !== 'ring' && mode !== 'meeting') throw badRequest('mode must be ring or meeting.');
    if (body.webinar !== undefined && typeof body.webinar !== 'boolean')
      throw badRequest('webinar must be a boolean.');
    if (body.webinar === true && mode === 'ring') throw badRequest('A ring has no webinar.');
    const conversationId = rawConversationId?.toLowerCase() ?? '';
    const conversation = this.host.conversationOf(conversationId, userId);
    if (conversation === undefined) throw notFound();
    if (conversation.archived) throw forbidden('The conversation is archived.');
    if (!this.configured) throw noMedia();
    const repeated = this.starts.get(`${userId}|${requestId}`);
    if (repeated !== undefined) {
      const call = this.require(repeated);
      this.expireIfDue(call);
      if (call.state === 'ended') throw ended();
      return { status: 200, json: this.seated(call, userId) };
    }
    // A ring past its deadline ends first (MISSED); the conversation then has no live call.
    for (const c of [...this.calls.values()])
      if (c.conversationId === conversationId) this.expireIfDue(c);
    const live = [...this.calls.values()].find(
      (c) => c.conversationId === conversationId && c.state !== 'ended',
    );
    if (live !== undefined) {
      // P3: a start in a conversation with a live call answers with that call: an accept when the
      // caller rings in it, a join otherwise (their own steps).
      return { status: 200, json: this.takeSeat(live, userId, token, requestId, true) };
    }
    if (
      mode === 'ring' &&
      (conversation.type === 'channel' ||
        (conversation.type === 'group' &&
          conversation.memberIds.length > this.host.limits.ringMaxMembers))
    ) {
      throw fail(422, 'ring_not_allowed', 'This conversation cannot be rung.');
    }
    this.host.takeStartToken(userId);
    const node = this.pickNode();
    const now = this.host.now();
    const call: Call = {
      id: this.host.newId(),
      conversationId,
      kind: mode === 'meeting' ? 'meeting' : conversation.type === 'dm' ? 'direct' : 'group',
      state: mode === 'meeting' ? 'active' : 'ringing',
      version: 1,
      startedBy: userId,
      startedAt: now,
      webinar: body.webinar === true,
      node,
      rows: new Map(),
    };
    call.rows.set(userId, {
      userId,
      state: 'joined',
      role: mode === 'meeting' ? 'host' : 'participant',
      seat: requestId,
      session: token,
    });
    if (mode === 'meeting') {
      call.answeredAt = now;
    } else {
      call.ringDeadline = now + this.host.limits.ringSeconds * 1000;
      for (const member of conversation.memberIds) {
        if (member !== userId)
          call.rows.set(member, { userId: member, state: 'ringing', role: 'participant' });
      }
    }
    this.calls.set(call.id, call);
    this.starts.set(`${userId}|${requestId}`, call.id);
    this.publish(call, [...call.rows.keys()], true);
    return { status: 201, json: this.seated(call, userId) };
  }

  private createMeeting(
    userId: string,
    token: string,
    body: unknown,
  ): { status: number; json: Json } {
    if (!isObject(body)) throw badRequest('The body must be an object.');
    const requestId = this.requestId(body);
    const title = body.title;
    if (title !== undefined && (typeof title !== 'string' || title === ''))
      throw badRequest('title must be a non-empty string.');
    if (body.webinar !== undefined && typeof body.webinar !== 'boolean')
      throw badRequest('webinar must be a boolean.');
    if (
      typeof title === 'string' &&
      title.replace(/[\uD800-\uDBFF][\uDC00-\uDFFF]/g, '_').length > MAX_TITLE_LENGTH
    )
      throw fail(422, 'limit_exceeded', 'The title is too long.');
    if (!this.configured) throw noMedia();
    const repeated = this.starts.get(`${userId}|${requestId}`);
    if (repeated !== undefined) {
      const call = this.require(repeated);
      this.expireIfDue(call);
      if (call.state === 'ended') throw ended();
      return { status: 200, json: this.seated(call, userId) };
    }
    this.host.takeStartToken(userId);
    const node = this.pickNode();
    const now = this.host.now();
    const call: Call = {
      id: this.host.newId(),
      kind: 'meeting',
      state: 'active',
      version: 1,
      startedBy: userId,
      startedAt: now,
      answeredAt: now,
      webinar: body.webinar === true,
      secret: this.secret(),
      node,
      rows: new Map([
        [userId, { userId, state: 'joined', role: 'host', seat: requestId, session: token }],
      ]),
    };
    if (typeof title === 'string') call.title = title;
    this.calls.set(call.id, call);
    this.starts.set(`${userId}|${requestId}`, call.id);
    this.publish(call, [userId], true);
    return { status: 201, json: this.seated(call, userId) };
  }

  private secret(): string {
    const hex = (this.host.newId() + this.host.newId()).replace(/-/g, '');
    return Buffer.from(hex, 'hex')
      .toString('base64url')
      .slice(0, SECRET_LENGTH)
      .padEnd(SECRET_LENGTH, 'A');
  }

  // ---------------------------------------------------------------------------------------
  // Seats
  // ---------------------------------------------------------------------------------------

  private accept(call: Call, userId: string, token: string, requestId: string): Json {
    return this.takeSeat(call, userId, token, requestId, false);
  }

  private join(call: Call, userId: string, token: string, requestId: string): Json {
    return this.takeSeat(call, userId, token, requestId, true);
  }

  /**
   * Accept and join ("Arama uçları", "Durum makinesi ve yarışlar"): the first accept wins the seat
   * and a second request gets `409 seat_moved`; only a join takes a seat over.
   */
  private takeSeat(
    call: Call,
    userId: string,
    token: string,
    requestId: string,
    takeOver: boolean,
  ): Json {
    const row = call.rows.get(userId);
    if (row?.state === 'removed') throw removed();
    this.expireIfDue(call);
    if (call.state === 'ended') throw ended();
    if (row?.state === 'joined') {
      if (row.seat === requestId) return this.seated(call, userId);
      if (!takeOver) throw seatMoved();
      this.requireNode(call);
      row.seat = requestId;
      row.session = token;
      delete row.mediaGone;
      this.transition(call, [userId]);
      return this.seated(call, userId);
    }
    if (this.seats(call) >= this.host.limits.maxCallParticipants) throw full();
    this.requireNode(call);
    const wasRinging = call.state === 'ringing';
    const next: Row = row ?? { userId, state: 'joined', role: this.joinRole(call) };
    next.state = 'joined';
    next.seat = requestId;
    next.session = token;
    delete next.mediaGone;
    call.rows.set(userId, next);
    if (wasRinging) {
      call.state = 'active';
      call.answeredAt = this.host.now();
    }
    this.transition(call, [userId], wasRinging);
    return this.seated(call, userId);
  }

  private joinRole(call: Call): Role {
    return call.kind === 'meeting' && call.webinar ? 'viewer' : 'participant';
  }

  private locate(call: Call, userId: string, requestId: string): Json {
    const row = call.rows.get(userId);
    if (row?.state === 'removed') throw removed();
    this.expireIfDue(call);
    if (call.state === 'ended') throw ended();
    if (row?.state !== 'joined' || row.seat !== requestId) throw seatMoved();
    if (this.nodes.get(call.node) !== true) {
      // T6: the first locate moves the room to a healthy node; the others get the same node.
      call.node = this.pickNode();
    }
    return this.seated(call, userId);
  }

  private decline(call: Call, userId: string): Json {
    // "Ret ile çalma bitişi" (P17): a decline at or after the deadline finds the row MISSED (the
    // deadline is applied first, in the same update) and changes nothing.
    this.expireIfDue(call);
    const row = call.rows.get(userId);
    if (row?.state === 'ringing') this.declineRow(call, row);
    return this.answer(call, userId);
  }

  /** A ringing row declines before its deadline (the caller applied the deadline first). */
  private declineRow(call: Call, row: Row): void {
    row.state = 'declined';
    const ringing = [...call.rows.values()].some((r) => r.state === 'ringing');
    if (call.state === 'ringing' && (call.kind === 'direct' || !ringing)) {
      this.finish(call, 'declined');
      return;
    }
    this.transition(call, [row.userId]);
  }

  private cancel(call: Call, userId: string): Json {
    if (call.startedBy !== userId) throw forbidden('Only the caller may cancel.');
    this.expireIfDue(call);
    if (call.state === 'ringing') this.finish(call, 'cancelled');
    return this.answer(call, userId);
  }

  private leave(call: Call, userId: string): Json {
    // A ringing row past its deadline is MISSED first; the leave then changes nothing.
    this.expireIfDue(call);
    const row = call.rows.get(userId);
    if (row?.state === 'ringing') this.declineRow(call, row);
    else if (row?.state === 'joined') this.leaveRow(call, row);
    return this.answer(call, userId);
  }

  /** A seated person goes ("ayrılış"; the session's end, the media's leave). */
  private leaveRow(call: Call, row: Row): void {
    if (call.state === 'ringing' && call.startedBy === row.userId) {
      this.finish(call, 'cancelled');
      return;
    }
    row.state = 'left';
    delete row.seat;
    delete row.session;
    delete row.mediaGone;
    const seated = this.seats(call) > 0;
    if (call.state === 'active' && (call.kind === 'direct' || !seated)) {
      this.finish(call, 'completed');
      return;
    }
    this.transition(call, [row.userId]);
  }

  private end(call: Call, userId: string): Json {
    const role = call.rows.get(userId)?.role;
    const allowed =
      call.kind === 'direct'
        ? call.startedBy === userId
        : call.kind === 'meeting' && (role === 'host' || role === 'cohost');
    if (!allowed) throw forbidden('You may not end this call for everyone.');
    this.expireIfDue(call);
    if (call.state !== 'ended')
      this.finish(
        call,
        call.kind === 'direct' && call.state === 'ringing' ? 'cancelled' : 'completed',
      );
    return this.answer(call, userId);
  }

  // ---------------------------------------------------------------------------------------
  // Host controls
  // ---------------------------------------------------------------------------------------

  private hostControl(call: Call, userId: string, hostOnly: boolean): void {
    const role = call.rows.get(userId)?.role;
    if (call.kind !== 'meeting') throw forbidden('A ringing call has no host controls.');
    if (role !== 'host' && (hostOnly || role !== 'cohost')) throw forbidden('Hosts only.');
  }

  private target(call: Call, rawUserId: string): Row {
    const row = call.rows.get(rawUserId.toLowerCase());
    if (row === undefined) throw notFound();
    return row;
  }

  private mute(call: Call, userId: string, rawTarget: string): Json {
    this.hostControl(call, userId, false);
    this.target(call, rawTarget);
    return this.answer(call, userId);
  }

  private remove(call: Call, userId: string, rawTarget: string): Json {
    this.hostControl(call, userId, false);
    const target = this.target(call, rawTarget);
    if (target.role === 'host' || target.userId === userId) throw forbidden('Not this person.');
    if (target.state !== 'removed') {
      target.state = 'removed';
      delete target.seat;
      delete target.session;
      if (call.state !== 'ended' && this.seats(call) === 0) this.finish(call, 'completed');
      else this.transition(call, [target.userId]);
    }
    return this.answer(call, userId);
  }

  private cohost(call: Call, userId: string, rawTarget: string, body: unknown): Json {
    if (!isObject(body) || typeof body.cohost !== 'boolean')
      throw badRequest('cohost must be a boolean.');
    this.hostControl(call, userId, true);
    const target = this.target(call, rawTarget);
    if (target.userId === userId) throw forbidden('Not yourself.');
    if (target.state === 'removed') throw notFound();
    const role: Role = body.cohost ? 'cohost' : call.webinar ? 'viewer' : 'participant';
    if (target.role !== role) {
      target.role = role;
      this.transition(call, [target.userId]);
    }
    return this.answer(call, userId);
  }

  // ---------------------------------------------------------------------------------------
  // Server side: the ring's deadline, the media node, the session's end
  // ---------------------------------------------------------------------------------------

  /** `ring-expire` ("M5 ekleri"): the ring of `callId` (of every ringing call) reaches its deadline. */
  ringExpire(callId?: string): void {
    for (const call of [...this.calls.values()]) {
      if (callId !== undefined && call.id !== callId.toLowerCase()) continue;
      if (call.ringDeadline === undefined) continue;
      call.ringDeadline = Math.min(call.ringDeadline, this.host.now());
      this.expireIfDue(call);
    }
  }

  /** Every event that finds rings past their deadline applies the deadline first. */
  private expireIfDue(call: Call): void {
    if (call.ringDeadline === undefined || this.host.now() < call.ringDeadline) return;
    const changed: string[] = [];
    for (const row of call.rows.values())
      if (row.state === 'ringing') {
        row.state = 'missed';
        changed.push(row.userId);
      }
    if (changed.length === 0) return;
    if (call.state === 'ringing') this.finish(call, 'missed');
    else this.transition(call, changed);
  }

  /** `media-event` ("M5 ekleri"): the call's media node reports an event. */
  mediaEvent(event: FlowMediaEvent, callId: string, userId?: string): void {
    const call = this.calls.get(callId.toLowerCase());
    if (call === undefined) return;
    this.expireIfDue(call);
    if (call.state === 'ended') return;
    if (event === 'room-finished') {
      // Only a seat whose media is there was lost; a seat whose media had gone was waited for.
      const lost = [...call.rows.values()].some(
        (r) => r.state === 'joined' && r.mediaGone !== true,
      );
      this.finish(call, lost ? 'failed' : 'completed');
      return;
    }
    // A media departure is not a leave (P48): the seat stays joined and waits 45 s for a new session
    // of the same seat (the real server's reconciliation, which this server does not run, finds it
    // left after that); no client-visible state changes.
    const row = userId === undefined ? undefined : call.rows.get(userId);
    if (row?.state === 'joined') row.mediaGone = event === 'participant-left';
  }

  /** P1: the session behind seats ended (sign-out, revocation): the server takes them out. */
  sessionEnded(token: string): void {
    for (const call of [...this.calls.values()]) {
      if (![...call.rows.values()].some((r) => r.state === 'joined' && r.session === token))
        continue;
      this.expireIfDue(call);
      if (call.state === 'ended') continue;
      for (const row of [...call.rows.values()])
        if (row.state === 'joined' && row.session === token) this.leaveRow(call, row);
    }
  }

  /**
   * The server's re-announcement (T1 d (i)): every live call with a ringing row is announced again
   * to its ringing people, with the same version and the ring's time left now. A ring whose deadline
   * has passed is not announced again (the real server's ring pass ends it instead; nothing
   * announces a ring whose time is over): it waits for the deadline's own transition.
   */
  reannounce(): void {
    const now = this.host.now();
    for (const call of this.calls.values()) {
      if (call.state === 'ended') continue;
      if (call.ringDeadline !== undefined && now >= call.ringDeadline) continue;
      const ringing = [...call.rows.values()].filter((r) => r.state === 'ringing');
      for (const row of ringing) this.host.hint(this.hintFrame(call, row), [row.userId]);
    }
  }

  // ---------------------------------------------------------------------------------------
  // Transitions and hints
  // ---------------------------------------------------------------------------------------

  private finish(call: Call, outcome: Outcome): void {
    const now = this.host.now();
    for (const row of call.rows.values()) {
      if (row.state === 'joined') {
        row.state = 'left';
        delete row.seat;
        delete row.session;
      } else if (row.state === 'ringing') row.state = 'missed';
    }
    call.state = 'ended';
    call.outcome = outcome;
    call.endedAt = now;
    delete call.ringDeadline;
    this.transition(call, [], true);
    if (call.conversationId !== undefined) {
      const card: Json = {
        callId: call.id,
        kind: KIND_NAME[call.kind],
        outcome: OUTCOME_NAME[outcome],
        startedAt: new Date(call.startedAt).toISOString(),
      };
      if (call.answeredAt !== undefined) {
        const seconds = Math.floor((now - call.answeredAt) / 1000);
        if (seconds > 0) card.durationSeconds = seconds;
      }
      this.host.writeCard(call.conversationId, call.startedBy, card);
    }
  }

  /**
   * One committed transition: the version goes up by one, the ring's deadline is dropped once no
   * row rings, then the hints go: a state change to everyone with a row (and the conversation
   * hint), another transition to the people whose row changed.
   */
  private transition(call: Call, changed: readonly string[], stateChanged = false): void {
    call.version += 1;
    if (![...call.rows.values()].some((r) => r.state === 'ringing')) delete call.ringDeadline;
    this.publish(call, stateChanged ? [...call.rows.keys()] : changed, stateChanged);
  }

  private publish(call: Call, userIds: readonly string[], stateChanged: boolean): void {
    for (const userId of new Set(userIds)) {
      const row = call.rows.get(userId);
      if (row !== undefined) this.host.hint(this.hintFrame(call, row), [userId]);
    }
    if (!stateChanged || call.conversationId === undefined) return;
    this.host.hint({ callHint: this.hintBody(call) }, this.host.memberIds(call.conversationId));
  }

  private hintBody(call: Call): Json {
    const hint: Json = {
      callId: call.id,
      kind: KIND_NAME[call.kind],
      state: STATE_NAME[call.state],
      version: call.version.toString(),
      startedBy: call.startedBy,
    };
    if (call.conversationId !== undefined) hint.conversationId = call.conversationId;
    if (call.outcome !== undefined) hint.outcome = OUTCOME_NAME[call.outcome];
    const left = this.ringLeft(call);
    if (left !== undefined && left > 0) hint.ringRemainingMs = left;
    return hint;
  }

  private hintFrame(call: Call, row: Row): Json {
    const hint = this.hintBody(call);
    hint.ownState = ROW_NAME[row.state];
    if (row.state === 'joined' && row.seat !== undefined) hint.seatRequestId = row.seat;
    return { callHint: hint };
  }

  private ringLeft(call: Call): number | undefined {
    if (call.ringDeadline === undefined) return undefined;
    if (![...call.rows.values()].some((r) => r.state === 'ringing')) return undefined;
    return Math.max(0, call.ringDeadline - this.host.now());
  }

  // ---------------------------------------------------------------------------------------
  // Reads
  // ---------------------------------------------------------------------------------------

  /** `GET /api/v1/calls`: my ringing and live calls and the live calls of my conversations. */
  private list(userId: string): Json {
    const calls: Json[] = [];
    for (const call of this.calls.values()) {
      if (call.state === 'ended') continue;
      const row = call.rows.get(userId);
      const member =
        call.conversationId !== undefined &&
        this.host.conversationOf(call.conversationId, userId) !== undefined;
      if (!member && (row === undefined || row.state === 'removed')) continue;
      calls.push(this.callJson(call, userId, false));
    }
    return { calls, serverTime: new Date(this.host.now()).toISOString() };
  }

  private answer(call: Call, userId: string, participants = false): Json {
    return {
      call: this.callJson(call, userId, participants),
      serverTime: new Date(this.host.now()).toISOString(),
    };
  }

  /** An answer with the seat's new media pair. */
  private seated(call: Call, userId: string): Json {
    this.requireNode(call);
    const url = `wss://reference.invalid/media/${call.node}/rtc`;
    this.pairs.push({ callId: call.id, userId, url });
    return {
      call: this.callJson(call, userId, false),
      media: { url, token: `reference-media-${this.host.newId()}` },
      serverTime: new Date(this.host.now()).toISOString(),
    };
  }

  private callJson(call: Call, userId: string, participants: boolean): Json {
    const iso = (ms: number): string => new Date(ms).toISOString();
    const json: Json = {
      id: call.id,
      kind: KIND_NAME[call.kind],
      state: STATE_NAME[call.state],
      version: call.version.toString(),
      startedBy: call.startedBy,
      startedAt: iso(call.startedAt),
    };
    if (call.conversationId !== undefined) json.conversationId = call.conversationId;
    if (call.outcome !== undefined) json.outcome = OUTCOME_NAME[call.outcome];
    if (call.answeredAt !== undefined) json.answeredAt = iso(call.answeredAt);
    if (call.endedAt !== undefined) json.endedAt = iso(call.endedAt);
    if (this.ringLeft(call) !== undefined && call.ringDeadline !== undefined)
      json.ringDeadline = iso(call.ringDeadline);
    if (call.webinar) json.webinar = true;
    if (call.title !== undefined) json.title = call.title;
    const row = call.rows.get(userId);
    if (call.secret !== undefined && row !== undefined && row.state !== 'removed')
      json.secret = call.secret;
    if (row !== undefined) {
      const seat: Json = { state: ROW_NAME[row.state], role: row.role };
      if (row.state === 'joined' && row.seat !== undefined) seat.requestId = row.seat;
      json.seat = seat;
    }
    if (participants) {
      json.participants = [...call.rows.values()].map((r) => ({
        userId: r.userId,
        state: ROW_NAME[r.state],
        role: r.role,
      }));
    }
    return json;
  }

  // ---------------------------------------------------------------------------------------
  // Helpers
  // ---------------------------------------------------------------------------------------

  private require(callId: string): Call {
    const call = this.calls.get(callId);
    if (call === undefined) throw new Error(`unknown call ${callId}`);
    return call;
  }

  private seats(call: Call): number {
    return [...call.rows.values()].filter((r) => r.state === 'joined').length;
  }

  /** A healthy node for a new room: the one with the fewest live calls (T6). */
  private pickNode(): string {
    let best: { node: string; load: number } | undefined;
    for (const [node, healthy] of this.nodes) {
      if (!healthy) continue;
      const load = [...this.calls.values()].filter(
        (c) => c.state !== 'ended' && c.node === node,
      ).length;
      if (best === undefined || load < best.load) best = { node, load };
    }
    if (best === undefined) throw noMedia();
    return best.node;
  }

  private requireNode(call: Call): void {
    if (this.nodes.get(call.node) !== true && ![...this.nodes.values()].some(Boolean))
      throw noMedia();
    if (this.nodes.get(call.node) !== true) call.node = this.pickNode();
  }
}

function isObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
