import { create } from '@bufbuild/protobuf';
import type { Ack, ServerFrame, Welcome } from '@yanki/protocol/v1';
import {
  ByeSchema,
  ClientInfoSchema,
  ErrorCode,
  HelloSchema,
  PingSchema,
} from '@yanki/protocol/v1';
import { YankiWsError } from '../errors.js';
import { createEmitter } from '../events.js';
import { noopLogger } from '../logger.js';
import { systemTimerHost } from '../time.js';
import type { TimerHandle } from '../time.js';
import { createUuidV7 } from '../uuid.js';
import { backoffDelayMs, DEFAULT_BACKOFF } from './backoff.js';
import type { ClientFrameBody } from './codec.js';
import { clientFrame, decodeServerFrame, encodeClientFrame } from './codec.js';
import { createFrameDeduper } from './dedupe.js';
import type { WebSocketLike } from './WebSocketLike.js';
import { defaultWebSocketFactory, WS_OPEN } from './WebSocketLike.js';
import type {
  ReconnectReason,
  RequestOptions,
  ResolvedWsClientOptions,
  ResumeCursors,
  WsClient,
  WsClientEvents,
  WsClientOptions,
  WsClientState,
} from './types.js';

/** Fallback when `Welcome.heartbeatIntervalMs` is absent or zero. */
const DEFAULT_HEARTBEAT_MS = 25_000;
/** Protocol cap on the key union of `Hello.since` and `Hello.sinceRev`. */
const MAX_RESUME_CONVERSATIONS = 50;
/** First attempt after an uncontrolled drop: uniform in `[0, this]` ms, to the next endpoint. */
const UNCONTROLLED_DROP_WINDOW_MS = 2_000;
/** How long to wait for the server's own close after it sent a fatal `Error`. */
const FATAL_CLOSE_GRACE_MS = 5_000;
/** How long to wait for `onclose` after *we* asked the socket to close. */
const CLOSE_WATCHDOG_MS = 3_000;
/** How long to wait for `onclose` after the socket reported `onerror`. */
const ERROR_CLOSE_WATCHDOG_MS = 3_000;
/**
 * How long the `Pong` of the probe sent when the network signal changes may take before the open
 * connection counts as dropped (docs/protocol.md, the heartbeat table).
 */
const NETWORK_PROBE_TIMEOUT_MS = 3_000;
/** Synthetic close code used when a watchdog has to fabricate a close event. */
const CLOSE_ABNORMAL = 1006;
/** The only close code this client ever *sends*; the reason string carries the detail. */
const CLOSE_NORMAL = 1000;

/**
 * Close codes after which reconnecting cannot possibly help.
 *
 * 1002 (`PROTOCOL_VERSION_UNSUPPORTED`) and 1003 are permanent disagreements about the
 * contract; 1008 is handled separately: after `Error{HELLO_REQUIRED}` it is a timing failure
 * and always retried with backoff, otherwise `retryOnAuthFailure` decides.
 */
const PERMANENT_CLOSE_CODES: ReadonlySet<number> = new Set([1002, 1003]);
const AUTH_CLOSE_CODE = 1008;
/** `Reconnect.reason` sent when `MaxConnectionsPerUser` evicted this connection. */
const EVICTION_REASON = 'too_many_connections';

type TimerName =
  | 'heartbeat'
  | 'pong'
  | 'reconnect'
  | 'handshake'
  | 'closeWatchdog'
  | 'errorWatchdog'
  | 'fatalGrace'
  | 'networkProbe';

interface PendingRequest {
  resolve: (ack: Ack) => void;
  reject: (error: YankiWsError) => void;
  timer: TimerHandle;
}

function resolveOptions(options: WsClientOptions): ResolvedWsClientOptions {
  const endpoints = [...(options.endpoints ?? (options.url === undefined ? [] : [options.url]))];
  if (endpoints.length === 0) {
    throw new TypeError('WsClientOptions needs a non-empty endpoints list (or url).');
  }
  const getSince = options.getSince;
  const getResume =
    options.getResume ??
    ((): ResumeCursors => (getSince === undefined ? {} : { since: getSince() }));
  return {
    endpoints,
    getToken: options.getToken,
    deviceId: options.deviceId,
    client: options.client,
    protoVersion: options.protoVersion ?? 1,
    webSocketFactory: options.webSocketFactory ?? defaultWebSocketFactory,
    timers: options.timers ?? systemTimerHost,
    random: options.random ?? ((): number => Math.random()),
    getResume,
    logger: options.logger ?? noopLogger,
    requestTimeoutMs: options.requestTimeoutMs ?? 15_000,
    pongTimeoutMs: options.pongTimeoutMs ?? 10_000,
    backoff: { ...DEFAULT_BACKOFF, ...options.backoff },
    retryOnAuthFailure: options.retryOnAuthFailure ?? false,
    dedupeCapacity: options.dedupeCapacity ?? 2048,
    network: options.network,
  };
}

class YankiWsClient implements WsClient {
  private readonly options: ResolvedWsClientOptions;
  private readonly emitter = createEmitter<WsClientEvents>();
  private readonly deduper;
  private readonly newId: () => string;
  private readonly pending = new Map<string, PendingRequest>();
  private readonly timers = new Map<TimerName, TimerHandle>();

  private currentState: WsClientState = 'idle';
  private socket: WebSocketLike | null = null;
  /** Bumped for every connection attempt so stale socket callbacks can be ignored. */
  private connectionId = 0;
  private closedByUser = false;
  private attempt = 0;
  private heartbeatIntervalMs = DEFAULT_HEARTBEAT_MS;
  private lastRttMs: number | null = null;
  private currentWelcome: Welcome | null = null;
  /**
   * Set when the server asked an open session to reconnect (drain); overrides the backoff for
   * one attempt.
   */
  private serverReconnectDelayMs: number | null = null;
  /** Set when a fatal `Error` frame arrived and we are waiting for the server to close. */
  private fatalPending = false;
  /**
   * Set when that fatal `Error` was `HELLO_REQUIRED`: the Hello reached the server after its Hello
   * timeout (suspended app, frozen tab). The close that follows is retried with backoff.
   */
  private helloLate = false;
  /** Set when the server evicted this connection in favour of a newer one of the same user. */
  private evictionReason: string | null = null;
  /** Index into the endpoint list of the current attempt; `-1` before the first. */
  private endpointIndex = -1;
  /** Whether the current connection completed its handshake (an uncontrolled drop needs one). */
  private reachedOpen = false;
  /** The network signal's last word (`true` without a signal). */
  private networkOnline = true;
  /** Unsubscribes from the network signal; `null` while not watching it. */
  private networkWatch: (() => void) | null = null;
  /** When the armed reconnect attempt fires (the timer clock), `null` while none is armed. */
  private reconnectDueAt: number | null = null;
  /** The `Ping.ts` of the network probe awaiting its `Pong`, `null` while none is out. */
  private probeTs: bigint | null = null;

  constructor(options: WsClientOptions) {
    this.options = resolveOptions(options);
    this.deduper = createFrameDeduper(this.options.dedupeCapacity);
    this.newId = createUuidV7({
      now: () => this.options.timers.now(),
      random: this.options.random,
    });
  }

  // ---------------------------------------------------------------------------
  // Public surface
  // ---------------------------------------------------------------------------

  get state(): WsClientState {
    return this.currentState;
  }

  get rttMs(): number | null {
    return this.lastRttMs;
  }

  get welcome(): Welcome | null {
    return this.currentWelcome;
  }

  get endpoint(): string | null {
    return this.endpointIndex < 0 ? null : (this.options.endpoints[this.endpointIndex] ?? null);
  }

  on: WsClient['on'] = (event, listener) => this.emitter.on(event, listener);
  once: WsClient['once'] = (event, listener) => this.emitter.once(event, listener);
  off: WsClient['off'] = (event, listener) => {
    this.emitter.off(event, listener);
  };
  listenerCount: WsClient['listenerCount'] = (event) => this.emitter.listenerCount(event);

  connect(): void {
    this.closedByUser = false;
    this.watchNetwork();
    // With a socket still there the client is authenticating, open, or closing it: the close decides.
    if (this.currentState === 'connecting' || this.socket !== null) return;
    this.clearTimer('reconnect');
    this.attempt = 0;
    void this.openConnection();
  }

  close(reason = 'client-close'): void {
    if (this.currentState === 'closed') return;
    this.closedByUser = true;
    this.clearTimer('reconnect');
    this.clearTimer('fatalGrace');
    this.serverReconnectDelayMs = null;

    const socket = this.socket;
    if (socket === null) {
      this.rejectPending(new YankiWsError({ reason: 'closed', message: 'client closed' }));
      this.setState('closed');
      return;
    }
    if (socket.readyState === WS_OPEN) {
      try {
        this.writeFrame(clientFrame({ case: 'bye', value: create(ByeSchema, {}) }));
      } catch (error) {
        this.options.logger.debug('bye could not be sent', { error });
      }
    }
    this.initiateClose(reason);
  }

  send(body: ClientFrameBody): void {
    this.writeFrame(clientFrame(body));
  }

  request(body: ClientFrameBody, requestOptions?: RequestOptions): Promise<Ack> {
    const timeoutMs = requestOptions?.timeoutMs ?? this.options.requestTimeoutMs;
    const rid = this.newId();
    return new Promise<Ack>((resolve, reject) => {
      if (this.currentState !== 'open') {
        reject(
          new YankiWsError({
            reason: this.closedByUser ? 'closed' : 'disconnected',
            message: `cannot send a request while the client is '${this.currentState}'`,
            rid,
          }),
        );
        return;
      }
      const timer = this.options.timers.setTimeout(() => {
        this.pending.delete(rid);
        reject(
          new YankiWsError({
            reason: 'timeout',
            message: `no reply within ${timeoutMs.toString()} ms`,
            rid,
          }),
        );
      }, timeoutMs);
      this.pending.set(rid, { resolve, reject, timer });
      try {
        this.writeFrame(clientFrame(body, rid));
      } catch (error) {
        this.pending.delete(rid);
        this.options.timers.clearTimeout(timer);
        reject(
          error instanceof YankiWsError
            ? error
            : new YankiWsError({ reason: 'transport', message: 'send failed', rid, cause: error }),
        );
      }
    });
  }

  // ---------------------------------------------------------------------------
  // Connection lifecycle
  // ---------------------------------------------------------------------------

  private async openConnection(): Promise<void> {
    if (this.closedByUser) return;
    // Leftovers of an earlier connection must never steer how this one ends.
    this.evictionReason = null;
    this.serverReconnectDelayMs = null;
    this.reachedOpen = false;
    this.setState('connecting');
    this.connectionId += 1;
    const id = this.connectionId;
    // The first connection picks a random endpoint; every later attempt takes the next one.
    const count = this.options.endpoints.length;
    this.endpointIndex =
      this.endpointIndex < 0
        ? Math.min(count - 1, Math.floor(this.options.random() * count))
        : (this.endpointIndex + 1) % count;
    const url = this.options.endpoints[this.endpointIndex] ?? '';

    let token: string;
    try {
      token = await this.options.getToken();
    } catch (error) {
      if (this.isSuperseded(id)) return;
      this.emitError(
        new YankiWsError({ reason: 'transport', message: 'getToken() rejected', cause: error }),
      );
      // An error listener may have called close() (or close() and connect()).
      if (this.isSuperseded(id)) return;
      this.scheduleBackoffReconnect('token', undefined);
      return;
    }
    if (this.isSuperseded(id)) return;

    let socket: WebSocketLike;
    try {
      socket = this.options.webSocketFactory(url);
    } catch (error) {
      this.emitError(
        new YankiWsError({ reason: 'transport', message: 'could not open a socket', cause: error }),
      );
      if (this.isSuperseded(id)) return;
      this.scheduleBackoffReconnect('transport', undefined);
      return;
    }

    this.socket = socket;
    socket.onopen = () => {
      this.handleSocketOpen(id, token);
    };
    socket.onmessage = (event) => {
      this.handleSocketMessage(id, event.data);
    };
    socket.onclose = (event) => {
      this.handleClose(id, event.code, event.reason);
    };
    socket.onerror = (event) => {
      this.handleSocketError(id, event);
    };
  }

  private handleSocketOpen(id: number, token: string): void {
    if (this.connectionId !== id) return;
    this.setState('authenticating');
    const rid = this.newId();
    try {
      const { since, sinceRev } = this.buildResume();
      this.writeFrame(
        clientFrame(
          {
            case: 'hello',
            value: create(HelloSchema, {
              protoVersion: this.options.protoVersion,
              token,
              deviceId: this.options.deviceId,
              client: create(ClientInfoSchema, this.options.client),
              since,
              sinceRev,
            }),
          },
          rid,
        ),
      );
    } catch (error) {
      this.emitError(
        new YankiWsError({ reason: 'transport', message: 'Hello could not be sent', cause: error }),
      );
      this.initiateClose('hello-failed');
      return;
    }
    // The server answers a valid Hello with Welcome. If nothing arrives the link is useless.
    this.setTimer(
      'handshake',
      () => {
        if (this.currentState !== 'authenticating') return;
        this.emitError(
          new YankiWsError({
            reason: 'timeout',
            message: `no Welcome within ${this.options.requestTimeoutMs.toString()} ms`,
          }),
        );
        this.initiateClose('handshake-timeout');
      },
      this.options.requestTimeoutMs,
    );
  }

  private handleSocketError(id: number, event: unknown): void {
    if (this.connectionId !== id) return;
    this.emitError(
      new YankiWsError({ reason: 'transport', message: 'socket error', cause: event }),
    );
    // Every conforming implementation fires `close` right after `error`; the watchdog covers
    // the ones that do not, so the client can never get stuck without a live connection.
    this.setTimer(
      'errorWatchdog',
      () => {
        this.handleClose(id, CLOSE_ABNORMAL, 'error-without-close');
      },
      ERROR_CLOSE_WATCHDOG_MS,
    );
  }

  private handleSocketMessage(id: number, data: unknown): void {
    if (this.connectionId !== id) return;
    if (typeof data !== 'string') {
      this.emitError(
        new YankiWsError({
          reason: 'decode',
          message: 'protocol v1 carries proto3 JSON in text frames; got a non-string payload',
        }),
      );
      return;
    }
    let frame: ServerFrame;
    try {
      frame = decodeServerFrame(data);
    } catch (error) {
      this.emitError(
        new YankiWsError({ reason: 'decode', message: 'malformed server frame', cause: error }),
      );
      return;
    }
    this.handleFrame(frame);
  }

  private handleFrame(frame: ServerFrame): void {
    if (!this.deduper.acceptId(frame.id)) {
      this.options.logger.debug('dropping duplicate frame', { id: frame.id });
      return;
    }
    this.emitSafe('frame', frame);

    switch (frame.body.case) {
      case 'welcome':
        this.handleWelcome(frame.body.value);
        return;
      case 'pong': {
        this.clearTimer('pong');
        if (this.probeTs !== null && frame.body.value.ts >= this.probeTs) {
          this.probeTs = null;
          this.clearTimer('networkProbe');
        }
        const rtt = this.options.timers.now() - Number(frame.body.value.ts);
        this.lastRttMs = rtt;
        this.emitSafe('rtt', rtt);
        return;
      }
      case 'ack':
        this.handleAck(frame.body.value);
        return;
      case 'error':
        this.handleErrorFrame(frame.body.value);
        return;
      case 'resyncRequired':
        this.emitSafe('resyncRequired', frame.body.value);
        return;
      case 'reconnect':
        this.handleReconnectFrame(frame.body.value.delayMs, frame.body.value.reason);
        return;
      // Chat events and hints reach the sync engine through the 'frame' event above. A frame
      // whose body this client does not know (an empty or unknown oneof) is ignored silently:
      // no state change, no error event (docs/protocol.md "Duyuru ve sürüm uyumu (T8)"). M5: the
      // call hint and the reserved call list reach the call entry the same way.
      case 'messageAppended':
      case 'messageChanged':
      case 'readUpdated':
      case 'membershipChanged':
      case 'typingIndicator':
      case 'presenceUpdate':
      case 'replayComplete':
      case 'ownReactionsUpdated':
      case 'conversationUpdated':
      case 'teamUpdated':
      case 'callHint':
      case 'callList':
      case undefined:
        return;
    }
  }

  private handleWelcome(welcome: Welcome): void {
    this.clearTimer('handshake');
    this.currentWelcome = welcome;
    this.heartbeatIntervalMs =
      welcome.heartbeatIntervalMs > 0 ? welcome.heartbeatIntervalMs : DEFAULT_HEARTBEAT_MS;
    // A completed handshake is the only thing that proves the endpoint is healthy, so it is
    // the only thing that resets the backoff.
    this.attempt = 0;
    this.reachedOpen = true;
    this.setState('open');
    this.emitSafe('welcome', welcome);
    this.emitSafe('open');
    this.scheduleHeartbeat();
  }

  private handleAck(ack: Ack): void {
    const entry = this.pending.get(ack.rid);
    if (entry === undefined) {
      this.options.logger.debug('Ack for an unknown rid', { rid: ack.rid });
      return;
    }
    this.pending.delete(ack.rid);
    this.options.timers.clearTimeout(entry.timer);
    entry.resolve(ack);
  }

  private handleErrorFrame(frame: {
    rid: string;
    code: ErrorCode;
    message: string;
    retryAfterMs: number;
  }): void {
    const error = new YankiWsError({
      reason: 'protocol',
      code: frame.code,
      message: frame.message === '' ? `server error ${ErrorCode[frame.code]}` : frame.message,
      rid: frame.rid,
      retryAfterMs: frame.retryAfterMs === 0 ? undefined : frame.retryAfterMs,
    });

    const entry = frame.rid === '' ? undefined : this.pending.get(frame.rid);
    if (entry !== undefined) {
      this.pending.delete(frame.rid);
      this.options.timers.clearTimeout(entry.timer);
      entry.reject(error);
      return;
    }

    this.emitError(error);

    // A handshake rejection is terminal: the server closes right after, and retrying with the
    // same token or protocol version would just spin. We follow the server's close instead of
    // racing it, but arm a grace timer in case it never arrives.
    if (this.isFatalErrorCode(frame.code)) {
      this.fatalPending = true;
      this.helloLate = frame.code === ErrorCode.HELLO_REQUIRED;
      this.setTimer(
        'fatalGrace',
        () => {
          this.initiateClose('protocol-error');
        },
        FATAL_CLOSE_GRACE_MS,
      );
    }
  }

  private handleReconnectFrame(delayMs: number, reason: string): void {
    if (reason === EVICTION_REASON) {
      // `docs/protocol.md`: a newer connection of the same user is live. Reconnecting would
      // evict *that* one and the two devices would take turns forever. Stop and tell the app.
      this.evictionReason = reason;
      this.options.logger.warn('server evicted this connection', { reason });
      this.initiateClose('evicted');
      return;
    }
    // `docs/protocol.md`: reconnect after a random delay in [0, delayMs] so a draining node
    // does not get a thundering herd back. The delay is honoured only for an open session; a
    // Reconnect during the handshake (a node refusing new connections) goes through the normal
    // backoff so the attempt counter keeps growing.
    if (this.currentState === 'open') {
      this.serverReconnectDelayMs = Math.max(0, Math.floor(this.options.random() * delayMs));
    }
    this.options.logger.info('server asked for a reconnect', {
      delayMs,
      delay: this.serverReconnectDelayMs,
      reason,
    });
    this.initiateClose('server-reconnect');
  }

  private isFatalErrorCode(code: ErrorCode): boolean {
    if (code === ErrorCode.PROTOCOL_VERSION_UNSUPPORTED) return true;
    // `docs/protocol.md` handshake step 1: this client always sends Hello first, so HELLO_REQUIRED only means the
    // Hello arrived after the server's Hello timeout. The server still closes; handleClose retries.
    if (code === ErrorCode.HELLO_REQUIRED) return true;
    if (code === ErrorCode.UNAUTHENTICATED) return !this.options.retryOnAuthFailure;
    return false;
  }

  /** Whether this connection attempt has been overtaken by a newer one, or by `close()`. */
  private isSuperseded(id: number): boolean {
    return this.connectionId !== id || this.closedByUser;
  }

  private isPermanentCloseCode(code: number): boolean {
    if (PERMANENT_CLOSE_CODES.has(code)) return true;
    return code === AUTH_CLOSE_CODE && !this.options.retryOnAuthFailure;
  }

  private handleClose(id: number, code: number, reason: string): void {
    if (this.connectionId !== id) return;
    this.clearTimer('closeWatchdog');
    this.clearTimer('errorWatchdog');
    this.clearTimer('heartbeat');
    this.clearTimer('pong');
    this.clearTimer('handshake');
    this.clearTimer('fatalGrace');
    this.clearTimer('networkProbe');
    this.probeTs = null;
    this.detachSocket();
    this.currentWelcome = null;

    const wasFatalFrame = this.fatalPending;
    this.fatalPending = false;
    const helloLate = this.helloLate;
    this.helloLate = false;

    this.rejectPending(
      new YankiWsError({
        reason: this.closedByUser ? 'closed' : 'disconnected',
        message: `connection closed (${code.toString()}${reason === '' ? '' : `: ${reason}`})`,
        closeCode: code,
      }),
    );

    if (this.closedByUser) {
      this.setState('closed');
      return;
    }

    const evictionReason = this.evictionReason;
    this.evictionReason = null;
    if (evictionReason !== null) {
      this.options.logger.warn('connection evicted; not reconnecting', { code, evictionReason });
      this.setState('closed');
      this.emitSafe('evicted', evictionReason);
      this.emitError(
        new YankiWsError({
          reason: 'evicted',
          message: `server evicted this connection (${evictionReason}); a newer connection of the same user is live`,
          closeCode: code,
        }),
      );
      return;
    }

    if (wasFatalFrame && helloLate) {
      this.options.logger.info('Hello reached the server after its timeout; reconnecting', {
        code,
      });
      this.scheduleBackoffReconnect('close', code);
      return;
    }

    if (wasFatalFrame || this.isPermanentCloseCode(code)) {
      if (!wasFatalFrame) {
        this.emitError(
          new YankiWsError({
            reason: 'protocol',
            message: `server closed the connection with code ${code.toString()}; not retrying`,
            closeCode: code,
          }),
        );
      }
      this.options.logger.warn('connection closed permanently', { code, reason });
      this.setState('closed');
      return;
    }

    const serverDelay = this.serverReconnectDelayMs;
    this.serverReconnectDelayMs = null;
    if (serverDelay !== null) {
      this.armReconnect(serverDelay, 'server-reconnect', code);
      return;
    }
    const trigger: ReconnectReason = code === CLOSE_ABNORMAL ? 'transport' : 'close';
    if (this.reachedOpen) {
      // docs/protocol.md "Uç listesi ve ilk deneme": an established connection closed without a
      // Reconnect frame (node died, link lost, pong timeout). The first attempt goes to the next
      // endpoint after a uniform delay in [0, 2 s], so the clients of a dead node spread out
      // over the survivors; later attempts follow the normal backoff.
      this.reachedOpen = false;
      if (!this.networkOnline) {
        // No network by the signal: the counter stays where it stood (it was reset by Welcome).
        this.armReconnect(this.offlineDelayMs(), trigger, code);
        return;
      }
      this.attempt += 1;
      this.armReconnect(
        Math.floor(this.options.random() * UNCONTROLLED_DROP_WINDOW_MS),
        trigger,
        code,
      );
      return;
    }
    this.scheduleBackoffReconnect(trigger, code);
  }

  private scheduleBackoffReconnect(reason: ReconnectReason, closeCode: number | undefined): void {
    if (!this.networkOnline) {
      // docs/protocol.md "Yeniden bağlanma ve resume": while the signal says there is no network,
      // try only at the maximum interval (the signal can be wrong) and do not climb.
      this.armReconnect(this.offlineDelayMs(), reason, closeCode);
      return;
    }
    const delay = backoffDelayMs(this.attempt, this.options.backoff, this.options.random);
    this.attempt += 1;
    this.armReconnect(delay, reason, closeCode);
  }

  /** The backoff's maximum interval with its jitter, whatever the attempt number. */
  private offlineDelayMs(): number {
    const { maxMs, jitter } = this.options.backoff;
    const spread = maxMs * jitter;
    return Math.max(0, Math.round(maxMs - spread + this.options.random() * spread * 2));
  }

  private armReconnect(
    delayMs: number,
    reason: ReconnectReason,
    closeCode: number | undefined,
  ): void {
    // Arm the timer before telling anyone, so a listener that calls connect() synchronously
    // cancels it instead of racing it.
    this.setReconnectTimer(delayMs);
    this.setState('reconnecting');
    this.emitSafe('reconnectScheduled', { attempt: this.attempt, delayMs, reason, closeCode });
  }

  private setReconnectTimer(delayMs: number): void {
    this.reconnectDueAt = this.options.timers.now() + delayMs;
    this.setTimer(
      'reconnect',
      () => {
        this.reconnectDueAt = null;
        void this.openConnection();
      },
      delayMs,
    );
  }

  // ---------------------------------------------------------------------------
  // Network signal
  // ---------------------------------------------------------------------------

  /** Follows the network signal from the first `connect()` until the client is closed. */
  private watchNetwork(): void {
    const network = this.options.network;
    if (network === undefined || this.networkWatch !== null) return;
    this.networkOnline = network.online;
    this.networkWatch = network.subscribe((online) => {
      this.onNetworkChange(online);
    });
  }

  private unwatchNetwork(): void {
    const unsubscribe = this.networkWatch;
    if (unsubscribe === null) return;
    this.networkWatch = null;
    this.networkOnline = true;
    unsubscribe();
  }

  private onNetworkChange(online: boolean): void {
    if (online === this.networkOnline) return;
    this.networkOnline = online;
    if (this.currentState === 'open') {
      // The link may have died with the change (or survived it): probe it at once instead of
      // waiting for the heartbeat's own deadline.
      this.probeLink();
      return;
    }
    if (!online || this.currentState !== 'reconnecting' || this.reconnectDueAt === null) return;
    // The network is back and an attempt is pending: move it to a uniform moment in [0, 2 s) (the
    // window of an uncontrolled drop), unless it is due sooner. The counter does not move, so a
    // failed attempt goes on backing off from where it stood.
    const delay = Math.floor(this.options.random() * UNCONTROLLED_DROP_WINDOW_MS);
    if (this.options.timers.now() + delay >= this.reconnectDueAt) return;
    this.setReconnectTimer(delay);
  }

  /** One more `Ping`; without its `Pong` within 3 s the connection counts as dropped. */
  private probeLink(): void {
    if (this.timers.has('networkProbe')) return;
    const ts = BigInt(Math.trunc(this.options.timers.now()));
    try {
      this.writeFrame(clientFrame({ case: 'ping', value: create(PingSchema, { ts }) }));
    } catch (error) {
      this.options.logger.debug('probe ping could not be sent', { error });
    }
    this.probeTs = ts;
    const id = this.connectionId;
    this.setTimer(
      'networkProbe',
      () => {
        this.onProbeTimeout(id);
      },
      NETWORK_PROBE_TIMEOUT_MS,
    );
  }

  private onProbeTimeout(id: number): void {
    if (this.connectionId !== id || this.currentState !== 'open') return;
    this.emitError(
      new YankiWsError({
        reason: 'heartbeat',
        message: `no Pong within ${NETWORK_PROBE_TIMEOUT_MS.toString()} ms of a network change; treating the link as dead`,
      }),
    );
    // The uncontrolled-drop path at once: a dead link would hold a close handshake until the
    // close watchdog, and the connection is to leave the open state now.
    const socket = this.socket;
    try {
      socket?.close(CLOSE_NORMAL, 'network-probe-timeout');
    } catch (error) {
      this.options.logger.debug('socket.close() threw', { error });
    }
    // A transport that reported the close synchronously has been handled already.
    if (this.socket !== socket) return;
    this.handleClose(id, CLOSE_ABNORMAL, 'network-probe-timeout');
  }

  /**
   * Ask the socket to close. The client only ever sends close code 1000; `reason` carries the
   * detail (`client-close`, `pong-timeout`, `server-reconnect`, `protocol-error`, …).
   *
   * An open client leaves the open state here, not at `onclose`: the socket takes nothing more, and
   * on a dead link the close comes only from the watchdog. The app's own `close()` keeps `open`
   * until the socket is gone: `closed` is its end, and nothing reconnects.
   */
  private initiateClose(reason: string): void {
    const socket = this.socket;
    const id = this.connectionId;
    if (socket === null) {
      this.handleClose(id, CLOSE_NORMAL, reason);
      return;
    }
    if (this.currentState === 'open' && !this.closedByUser) {
      this.currentWelcome = null;
      this.setState('reconnecting');
    }
    try {
      socket.close(CLOSE_NORMAL, reason);
    } catch (error) {
      this.options.logger.debug('socket.close() threw', { error });
    }
    this.setTimer(
      'closeWatchdog',
      () => {
        this.handleClose(id, CLOSE_ABNORMAL, `${reason}:close-watchdog`);
      },
      CLOSE_WATCHDOG_MS,
    );
  }

  private detachSocket(): void {
    const socket = this.socket;
    if (socket === null) return;
    socket.onopen = null;
    socket.onmessage = null;
    socket.onclose = null;
    socket.onerror = null;
    this.socket = null;
  }

  // ---------------------------------------------------------------------------
  // Heartbeat
  // ---------------------------------------------------------------------------

  private scheduleHeartbeat(): void {
    this.setTimer(
      'heartbeat',
      () => {
        this.onHeartbeatTick();
      },
      this.heartbeatIntervalMs,
    );
  }

  private onHeartbeatTick(): void {
    if (this.currentState !== 'open') return;
    const now = this.options.timers.now();
    try {
      this.writeFrame(
        clientFrame({ case: 'ping', value: create(PingSchema, { ts: BigInt(Math.trunc(now)) }) }),
      );
    } catch (error) {
      this.options.logger.debug('ping could not be sent', { error });
      return;
    }
    // An armed deadline belongs to an earlier Ping; re-arming it would let a short heartbeat
    // interval postpone the deadline forever on a dead link.
    if (!this.timers.has('pong')) {
      this.setTimer(
        'pong',
        () => {
          this.onPongTimeout();
        },
        this.options.pongTimeoutMs,
      );
    }
    this.scheduleHeartbeat();
  }

  private onPongTimeout(): void {
    this.emitError(
      new YankiWsError({
        reason: 'heartbeat',
        message: `no Pong within ${this.options.pongTimeoutMs.toString()} ms; treating the link as dead`,
      }),
    );
    this.initiateClose('pong-timeout');
  }

  // ---------------------------------------------------------------------------
  // Plumbing
  // ---------------------------------------------------------------------------

  /**
   * The `since` / `sinceRev` maps of the next `Hello`. The key union is capped at 50
   * conversations (docs/protocol.md "Yeniden bağlanma ve resume"); keys are taken in the order
   * the supplier lists them, `since` first.
   */
  private buildResume(): { since: Record<string, bigint>; sinceRev: Record<string, bigint> } {
    const raw = this.options.getResume();
    const since: Record<string, bigint> = {};
    const sinceRev: Record<string, bigint> = {};
    const keys = new Set<string>();
    const overflow = { truncated: false };
    const take = (
      source: Record<string, bigint | string> | undefined,
      target: Record<string, bigint>,
    ): void => {
      for (const [conversationId, value] of Object.entries(source ?? {})) {
        if (!keys.has(conversationId) && keys.size >= MAX_RESUME_CONVERSATIONS) {
          overflow.truncated = true;
          continue;
        }
        try {
          target[conversationId] = typeof value === 'bigint' ? value : BigInt(value);
          keys.add(conversationId);
        } catch (error) {
          this.options.logger.warn('dropping an unparsable resume entry', { error });
        }
      }
    };
    take(raw.since, since);
    take(raw.sinceRev, sinceRev);
    if (overflow.truncated) {
      this.options.logger.warn('resume cursors truncated to the protocol maximum', {
        limit: MAX_RESUME_CONVERSATIONS,
      });
    }
    return { since, sinceRev };
  }

  private writeFrame(frame: Parameters<typeof encodeClientFrame>[0]): void {
    const socket = this.socket;
    if (socket?.readyState !== WS_OPEN) {
      throw new YankiWsError({
        reason: this.closedByUser ? 'closed' : 'disconnected',
        message: `cannot send while the client is '${this.currentState}'`,
      });
    }
    socket.send(encodeClientFrame(frame));
  }

  private rejectPending(error: YankiWsError): void {
    if (this.pending.size === 0) return;
    const entries = [...this.pending.values()];
    this.pending.clear();
    for (const entry of entries) {
      this.options.timers.clearTimeout(entry.timer);
      entry.reject(error);
    }
  }

  private setState(next: WsClientState): void {
    if (this.currentState === next) return;
    const previous = this.currentState;
    this.currentState = next;
    if (next !== 'reconnecting') this.reconnectDueAt = null;
    if (next === 'closed') this.unwatchNetwork();
    this.emitSafe('stateChange', next, previous);
  }

  private setTimer(name: TimerName, handler: () => void, delayMs: number): void {
    this.clearTimer(name);
    const handle = this.options.timers.setTimeout(() => {
      this.timers.delete(name);
      handler();
    }, delayMs);
    this.timers.set(name, handle);
  }

  private clearTimer(name: TimerName): void {
    const handle = this.timers.get(name);
    if (handle === undefined) return;
    this.timers.delete(name);
    this.options.timers.clearTimeout(handle);
  }

  /** Emit without ever letting an app listener throw into the socket loop. */
  private emitSafe<K extends keyof WsClientEvents & string>(
    event: K,
    ...args: WsClientEvents[K]
  ): void {
    const thrown = this.emitter.emit(event, ...args);
    for (const cause of thrown) {
      if (event === 'error') {
        // Never recurse: an `error` listener that throws is only logged.
        this.options.logger.error('an error listener threw', { cause });
        continue;
      }
      this.emitError(
        new YankiWsError({
          reason: 'handler',
          message: `a listener for '${event}' threw`,
          cause,
        }),
      );
    }
  }

  private emitError(error: YankiWsError): void {
    if (this.emitter.listenerCount('error') === 0) {
      this.options.logger.warn('unobserved client error', {
        reason: error.reason,
        message: error.message,
      });
      return;
    }
    this.emitSafe('error', error);
  }
}

/**
 * Create a Yanki realtime client.
 *
 * The client is inert until {@link WsClient.connect} is called.
 *
 * ```ts
 * const client = createWsClient({
 *   url: 'wss://yanki.local/ws',
 *   getToken: async () => session.token,
 *   deviceId,
 *   client: { platform: 'web', appVersion: '0.1.0', os: 'Windows 11', locale: 'tr-TR' },
 *   getSince: () => store.lastAppliedSeqByConversation(),
 * });
 * client.on('resyncRequired', (r) => void sync.backfill(r));
 * client.connect();
 * ```
 */
export function createWsClient(options: WsClientOptions): WsClient {
  return new YankiWsClient(options);
}
