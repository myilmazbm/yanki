import type { ServerFrameJson } from '@yanki/protocol/v1';
import { testUuidV7 } from './frames.js';
import { ReferenceServer } from './reference-server.js';
import type { ReferenceLimits } from './reference-server.js';
import type { CloseEventLike, MessageEventLike, WebSocketFactory, WebSocketLike } from './types.js';

/**
 * The stateful fake chat server of the client package: the {@link ReferenceServer} (seq, rev,
 * membership, replay, HTTP — the protocol taken literally) behind in-process sockets and a
 * `fetch`, with a fault injector on the live path.
 *
 * The fault model follows the real system. Within one WebSocket connection nothing is lost or
 * reordered (it is TCP), so replies, the replay and `ReplayComplete` arrive exactly as sent.
 * The live path crosses the node mesh and is best effort (T3): a live event may be lost,
 * duplicated (sometimes under a fresh event id, as SQL-sourced copies are) or delayed past later
 * frames. Connections can be dropped abruptly at any time, which loses whatever was in flight,
 * replies included. HTTP calls can fail with 503.
 */

export interface FakeChatChaos {
  /** Probability that a live event is dropped. */
  loss?: number;
  /** Probability that a live event is delivered twice. */
  duplicate?: number;
  /** Probability that a live event is held back and released after later frames. */
  reorder?: number;
  /** Probability that an HTTP call answers 503 without reaching the server. */
  httpFailure?: number;
}

export interface FakeChatServerOptions {
  /** Uniform source in `[0, 1)` for every fault decision. Default `Math.random`. */
  random?: () => number;
  limits?: Partial<ReferenceLimits>;
  chaos?: FakeChatChaos;
}

/** Counters of what the fault injector did. */
export interface FakeChatStats {
  delivered: number;
  lost: number;
  duplicated: number;
  reordered: number;
  httpFailures: number;
  drops: number;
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
}

/** What the server holds for one user: the `/sync` rows and every visible message. */
export interface FakeTruth {
  conversations: Record<string, unknown>[];
  /** `conversationId → messages, seq ascending`. */
  messages: Map<string, FakeMessageJson[]>;
}

const CONNECTING = 0;
const OPEN = 1;
const CLOSING = 2;
const CLOSED = 3;

type Json = Record<string, unknown>;

/** Frames of the live path: the ones the mesh may lose, duplicate or reorder. */
function isLiveEvent(frame: ServerFrameJson): boolean {
  const message = frame.messageAppended ?? frame.messageChanged;
  if (message !== undefined) return message.path !== 'DELIVERY_PATH_REPLAY';
  return (
    frame.readUpdated !== undefined ||
    frame.membershipChanged !== undefined ||
    frame.typingIndicator !== undefined
  );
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

/** Another user, speaking the protocol directly to the server (no faults, no client). */
export class FakeChatActor {
  private readonly connectionId: number;

  constructor(
    private readonly server: FakeChatServer,
    readonly userId: string,
    readonly token: string,
  ) {
    this.connectionId = server.reference.connect();
    this.request({ hello: { protoVersion: 1, token, deviceId: testUuidV7() } }, 'welcome');
  }

  /** Send a message; returns the Ack's id and seq. */
  send(conversationId: string, body: string): { id: string; seq: number } {
    const ack = this.request(
      { sendMessage: { conversationId, clientMsgId: testUuidV7(), body } },
      'ack',
    );
    return { id: String(ack.id), seq: Number(ack.seq) };
  }

  /** Delete an own message; returns the Ack's rev. */
  delete(conversationId: string, messageId: string): number {
    const ack = this.request({ deleteMessage: { conversationId, messageId } }, 'ack');
    return Number(ack.rev ?? 0);
  }

  markRead(conversationId: string, seq: number): void {
    this.request({ markRead: { conversationId, seq: seq.toString() } }, 'ack');
  }

  private request(body: Json, expect: 'ack' | 'welcome'): Json {
    const rid = testUuidV7();
    this.server.reference.receive(this.connectionId, JSON.stringify({ rid, ...body }));
    let reply: Json | undefined;
    for (;;) {
      const item = this.server.reference.take(this.connectionId);
      if (item === undefined) break;
      if (!('frame' in item)) continue;
      const frame = item.frame as Json;
      const value = frame[expect] as Json | undefined;
      if (value !== undefined && (expect === 'welcome' || value.rid === rid)) reply = value;
      const error = frame.error as Json | undefined;
      if (error?.rid === rid) {
        throw new Error(`actor request failed: ${String(error.code)}`);
      }
    }
    this.server.pump();
    if (reply === undefined) throw new Error(`actor request got no ${expect}`);
    return reply;
  }
}

export class FakeChatServer {
  readonly reference: ReferenceServer;
  readonly webSocketFactory: WebSocketFactory;
  chaos: FakeChatChaos;
  readonly stats: FakeChatStats = {
    delivered: 0,
    lost: 0,
    duplicated: 0,
    reordered: 0,
    httpFailures: 0,
    drops: 0,
  };
  private readonly random: () => number;
  private readonly sockets: FakeChatSocket[] = [];
  private readonly tokens = new Map<string, string>(); // userId → token

  constructor(options: FakeChatServerOptions = {}) {
    this.reference = new ReferenceServer(options.limits ?? {});
    this.random = options.random ?? ((): number => Math.random());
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
    return new FakeChatActor(this, userId, this.reference.issueToken(userId));
  }

  /** Create a group as `ownerId`; returns its id. */
  createGroup(ownerId: string, memberUserIds: readonly string[], title?: string): string {
    const body: Json = { requestId: testUuidV7(), memberUserIds: [...memberUserIds] };
    if (title !== undefined) body.title = title;
    const response = this.reference.http(
      this.token(ownerId),
      'POST',
      '/api/v1/conversations/group',
      body,
    );
    this.pump();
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
    const response = this.reference.http(
      this.token(actorId),
      'POST',
      `/api/v1/conversations/${conversationId}/members`,
      { userIds: [...userIds], includeHistory },
    );
    this.pump();
    if (response.status !== 200)
      throw new Error(`addMembers answered ${response.status.toString()}`);
  }

  /** `actorId` (the owner, or the user itself) removes `userId` from a group. */
  removeMember(actorId: string, conversationId: string, userId: string): void {
    const response = this.reference.http(
      this.token(actorId),
      'DELETE',
      `/api/v1/conversations/${conversationId}/members/${userId}`,
    );
    this.pump();
    if (response.status !== 200)
      throw new Error(`removeMember answered ${response.status.toString()}`);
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
        if (this.random() < (this.chaos.httpFailure ?? 0)) {
          this.stats.httpFailures += 1;
          resolve(
            respond(
              503,
              { title: 'Service Unavailable', status: 503, code: 'unavailable' },
              { 'content-type': 'application/problem+json' },
            ),
          );
          return;
        }
        const parsed = new URL(url);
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
   * What the server holds for `userId`: the `/sync` rows and every visible message, read through
   * the HTTP API as that user (so membership and visibility apply).
   */
  truth(userId: string): FakeTruth {
    const token = this.token(userId);
    const sync = this.reference.http(token, 'GET', '/api/v1/sync').json as {
      conversations: Json[];
    };
    const messages = new Map<string, FakeMessageJson[]>();
    for (const row of sync.conversations) {
      const id = String(row.id);
      const all: FakeMessageJson[] = [];
      let after = '0';
      for (;;) {
        const page = this.reference.http(
          token,
          'GET',
          `/api/v1/conversations/${id}/messages?afterSeq=${after}&limit=100`,
        ).json as { messages: FakeMessageJson[]; hasMore: boolean; rangeTo: string };
        all.push(...page.messages);
        if (!page.hasMore) break;
        after = page.rangeTo;
      }
      messages.set(id, all);
    }
    return { conversations: sync.conversations, messages };
  }

  private route(socket: FakeChatSocket, frame: ServerFrameJson): void {
    const text = JSON.stringify(frame);
    if (socket.readyState !== OPEN || !isLiveEvent(frame)) {
      this.send(socket, text);
      return;
    }
    if (this.random() < (this.chaos.loss ?? 0)) {
      this.stats.lost += 1;
      return;
    }
    if (this.random() < (this.chaos.reorder ?? 0)) {
      this.stats.reordered += 1;
      socket.held.push(text);
    } else {
      this.send(socket, text);
    }
    if (this.random() < (this.chaos.duplicate ?? 0)) {
      this.stats.duplicated += 1;
      // Half of the copies carry a fresh event id, as SQL-sourced frames do.
      const copy = this.random() < 0.5 ? JSON.stringify({ ...frame, id: testUuidV7() }) : text;
      socket.held.push(copy);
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
