import type { Ack, ResyncRequired, ServerFrame, Welcome } from '@yanki/protocol/v1';
import type { YankiWsError } from '../errors.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import type { NetworkMonitor } from '../platform/Platform.js';
import type { TimerHost } from '../time.js';
import type { BackoffOptions } from './backoff.js';
import type { ClientFrameBody } from './codec.js';
import type { WebSocketFactory } from './WebSocketLike.js';

/**
 * Connection lifecycle.
 *
 * ```text
 * idle ──connect()──► connecting ──socket open──► authenticating ──Welcome──► open
 *   ▲                     ▲                             │                      │
 *   │                     └────────── timer ────── reconnecting ◄──── drop ────┘
 *   └──────────────────── close() / fatal ──────────► closed
 * ```
 *
 * A drop starts when the client asks the socket to close (a missed `Pong`, a `Reconnect` frame), not
 * when the socket reports it: `open` means that a request can be written. The one window left is a
 * close the other side started: a request made then rejects with `disconnected`.
 */
export type WsClientState =
  'idle' | 'connecting' | 'authenticating' | 'open' | 'reconnecting' | 'closed';

/** `ClientInfo.platform` values understood by the server. */
export type ClientPlatform = 'web' | 'desktop' | 'ios' | 'android';

/** Static description of the host application, sent in `Hello.client`. */
export interface ClientDescriptor {
  platform: ClientPlatform;
  appVersion: string;
  os: string;
  /** BCP-47 tag, e.g. `tr-TR`. */
  locale: string;
}

/** Why a reconnect was scheduled. */
export type ReconnectReason = 'close' | 'transport' | 'server-reconnect' | 'token';

/** Payload of the `reconnectScheduled` event. */
export interface ReconnectScheduled {
  /** 1-based retry number within the current backoff run; `0` for a server-driven reconnect. */
  attempt: number;
  /** Delay actually chosen, jitter included. */
  delayMs: number;
  reason: ReconnectReason;
  /** WebSocket close code that triggered it, when the trigger was a close. */
  closeCode: number | undefined;
}

/** Events emitted by a {@link WsClient}. */
export interface WsClientEvents extends Record<string, unknown[]> {
  /** Session is usable: `Welcome` has been received and `state` is `'open'`. */
  open: [];
  /** The `Welcome` payload, emitted immediately before `open`. */
  welcome: [welcome: Welcome];
  /** Every server frame that survived de-duplication, before it is routed internally. */
  frame: [frame: ServerFrame];
  /** Any error that is not the rejection of a specific in-flight request. */
  error: [error: YankiWsError];
  /** Fired on every transition; `previous` is the state being left. */
  stateChange: [state: WsClientState, previous: WsClientState];
  /** The server could not replay the gap — the app must call `GET /api/v1/sync`. */
  resyncRequired: [resync: ResyncRequired];
  /** A reconnect attempt has been armed. */
  reconnectScheduled: [info: ReconnectScheduled];
  /**
   * The server evicted this connection because a newer connection of the same user is live
   * (`Reconnect{reason:"too_many_connections"}`). The client is `closed` and will not retry;
   * the app decides (typically "signed in on another device").
   */
  evicted: [reason: string];
  /** A fresh round-trip-time sample, in milliseconds. */
  rtt: [rttMs: number];
}

/**
 * Resume cursors for one `Hello` (docs/protocol.md "Resume (M2)"): the contiguous `seq` and `rev`
 * watermarks of each conversation. The union of the keys of both maps holds at most 50
 * conversations; the client truncates a larger union.
 */
export interface ResumeCursors {
  since?: Record<string, bigint | string>;
  sinceRev?: Record<string, bigint | string>;
}

/** Options for {@link createWsClient}. Exactly one of `endpoints` and `url` is required. */
export interface WsClientOptions {
  /**
   * The endpoint list from configuration: one or more absolute `ws://` / `wss://` URLs, e.g.
   * `wss://node1.corp.example/ws`. The first connection picks one uniformly at random; every
   * further attempt goes to the next one, wrapping around (docs/protocol.md "Uç listesi ve ilk
   * deneme").
   */
  endpoints?: readonly string[];
  /** A one-endpoint list. */
  url?: string;
  /**
   * Resolves the session token for `Hello.token`. Called before **every** connection attempt,
   * so a refreshed token is picked up automatically on reconnect. Cookie-authenticated web
   * clients may resolve an empty string.
   */
  getToken: () => Promise<string>;
  /** Stable per-install device id (UUID). */
  deviceId: string;
  client: ClientDescriptor;
  /** Protocol major version. Only `1` exists today. */
  protoVersion?: 1;
  /** Transport factory. Defaults to the ambient global `WebSocket`. */
  webSocketFactory?: WebSocketFactory;
  /** Clock seam. Defaults to `setTimeout`/`Date.now`. */
  timers?: TimerHost;
  /** Uniform random source in `[0, 1)`. Defaults to `Math.random`. */
  random?: () => number;
  /**
   * Resume cursors, read synchronously when building each `Hello`. The sync engine supplies
   * them. Takes precedence over `getSince`.
   */
  getResume?: () => ResumeCursors;
  /**
   * `since` only: `conversationId → seq watermark`. Called when building each `Hello`.
   * At most 50 entries are sent (protocol limit); the rest is reconciled over REST.
   */
  getSince?: () => Record<string, bigint | string>;
  logger?: Logger;
  /** Default timeout for {@link WsClient.request}. Default 15 000 ms. */
  requestTimeoutMs?: number;
  /** How long to wait for a `Pong` before declaring the link dead. Default 10 000 ms. */
  pongTimeoutMs?: number;
  /** Reconnect backoff. Defaults to the protocol values (0.5 s → ×2 → 30 s, ±20 %). */
  backoff?: Partial<BackoffOptions>;
  /**
   * Keep retrying after the server rejected the handshake with `Error{UNAUTHENTICATED}` or a bare
   * close code 1008. Default `false`: a bad token is not something a retry loop can fix, so the
   * client stops and lets the app re-authenticate. `Error{HELLO_REQUIRED}` + 1008 does not depend
   * on this option: it means the Hello arrived after the server's timeout, and the client always
   * reconnects with backoff.
   */
  retryOnAuthFailure?: boolean;
  /** LRU capacity of the built-in `id` de-duplicator. Default 2048. */
  dedupeCapacity?: number;
  /**
   * The platform's network signal, when the host has one (docs/protocol.md "Yeniden bağlanma ve
   * resume"). While it says there is no network, reconnect attempts are made only at the backoff's
   * maximum interval and the backoff does not climb; when it says the network is back, a pending
   * attempt moves to a uniform moment in [0, 2 s). While open, every change of the signal probes
   * the link with one more `Ping`. Without it the client behaves as it always did.
   */
  network?: NetworkMonitor;
}

/** Per-call overrides for {@link WsClient.request}. */
export interface RequestOptions {
  /** Overrides `WsClientOptions.requestTimeoutMs` for this call. */
  timeoutMs?: number;
}

/**
 * Yanki realtime client.
 *
 * One instance owns one logical session: it connects, performs the `Hello`/`Welcome`
 * handshake, keeps the link alive, reconnects with backoff and resumes with a `since` cursor.
 */
export interface WsClient extends EventSubscriber<WsClientEvents> {
  /** Current lifecycle state. */
  readonly state: WsClientState;
  /** Most recent round-trip-time sample in milliseconds, or `null` before the first `Pong`. */
  readonly rttMs: number | null;
  /** The `Welcome` of the current session, or `null` while not open. */
  readonly welcome: Welcome | null;
  /** The endpoint of the current (or last) connection attempt, or `null` before the first. */
  readonly endpoint: string | null;

  /**
   * Start connecting (and re-enable reconnection after a {@link WsClient.close}).
   *
   * Idempotent while already connecting or open. When called during a scheduled reconnect it
   * cancels the timer and attempts immediately.
   */
  connect(): void;

  /**
   * Send `Bye`, close with code 1000 and disable reconnection.
   *
   * In-flight requests reject with `reason: 'closed'`.
   */
  close(reason?: string): void;

  /**
   * Fire-and-forget send. The frame carries an empty `rid`.
   *
   * @throws {YankiWsError} with `reason: 'disconnected'` when the session is not open.
   */
  send(body: ClientFrameBody): void;

  /**
   * Send a frame with a fresh UUIDv7 `rid` and wait for its reply.
   *
   * Resolves with the matching `Ack`; rejects with a `YankiWsError` on a matching `Error`
   * frame (`reason: 'protocol'`), on timeout (`reason: 'timeout'`), or when the connection
   * drops first (`reason: 'disconnected'`).
   */
  request(body: ClientFrameBody, options?: RequestOptions): Promise<Ack>;
}

/** Resolved, non-optional view of {@link WsClientOptions}. */
export interface ResolvedWsClientOptions {
  endpoints: readonly string[];
  getToken: () => Promise<string>;
  deviceId: string;
  client: ClientDescriptor;
  protoVersion: number;
  webSocketFactory: WebSocketFactory;
  timers: TimerHost;
  random: () => number;
  getResume: () => ResumeCursors;
  logger: Logger;
  requestTimeoutMs: number;
  pongTimeoutMs: number;
  backoff: BackoffOptions;
  retryOnAuthFailure: boolean;
  dedupeCapacity: number;
  network: NetworkMonitor | undefined;
}

/** Re-exported so callers can name the resolved `Ack` type without a protocol import. */
export type { Ack };
