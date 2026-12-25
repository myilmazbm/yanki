import { create } from '@bufbuild/protobuf';
import {
  CallHintSchema,
  MembershipChangedSchema,
  ResyncRequiredSchema,
  ServerFrameSchema,
  WelcomeSchema,
} from '@yanki/protocol/v1';
import type { Welcome } from '@yanki/protocol/v1';
import { createFakeClock } from '@yanki/test-utils';
import type { FakeClock } from '@yanki/test-utils';
import { createCallsClient } from '../../src/calls/index.js';
import type { CallMedia, CallMediaPort, CallsClient } from '../../src/calls/index.js';
import { createEmitter } from '../../src/events.js';
import type {
  ChatClient,
  ChatClientEvents,
  WsClientEvents,
  WsClientState,
} from '../../src/index.js';

/**
 * A calls client on a stub connection and a scripted HTTP server, on a virtual clock: the tests of
 * the client rules decide every frame, its order and every answer.
 */

export const ME = '0190f0a1-0000-7000-8000-0000000000b1';
export const CALLER = '0190f0a1-0000-7000-8000-0000000000a1';
export const DM = '0190f0a1-0000-7000-8000-0000000000c1';
export const CALL = '0190f0a1-0000-7000-8000-0000000000d1';

/** The fields of a `CallHint`, enums as their wire numbers (a later level's value included). */
export interface HintInit {
  callId: string;
  conversationId: string;
  kind: number;
  state: number;
  outcome: number;
  version: bigint;
  ringRemainingMs: number;
  startedBy: string;
  ownState: number;
  seatRequestId: string;
}

/** One request the calls client made: its route and JSON body. */
export interface SeenRequest {
  method: string;
  path: string;
  body?: Record<string, unknown>;
}

/**
 * A scripted answer: status and JSON, made from the request when a function (to echo its request
 * id), or `'drop'`: the request fails without an answer.
 */
export type Scripted =
  | { status: number; json?: unknown }
  | ((request: SeenRequest) => { status: number; json?: unknown })
  | 'drop';

/** A media port that records what it was told (the address only; tokens are not kept). */
export class RecordingPort implements CallMediaPort {
  readonly connects: string[] = [];
  disconnects = 0;
  connect(media: CallMedia): void {
    this.connects.push(media.url);
  }
  disconnect(): void {
    this.disconnects += 1;
  }
}

export interface Stub {
  calls: CallsClient;
  clock: FakeClock;
  requests: SeenRequest[];
  port: RecordingPort;
  /** Answer the next request of `route` (`METHOD /path`) with this; otherwise `fallback`. */
  answer(route: string, ...answers: Scripted[]): void;
  /** The list `GET /api/v1/calls` answers when nothing is scripted. */
  list: unknown[];
  /** The `serverTime` of every answer (the server's clock, not the device's). */
  serverTime: string;
  hint(init: Partial<HintInit>): void;
  /** A `MembershipChanged` of `DM`. */
  membership(change: { added?: string[]; removed?: string[] }): void;
  welcome(level?: number, callsEnabled?: boolean): void;
  resync(): void;
  drop(): void;
  sessionEnded(): void;
  settle(): Promise<void>;
  advance(ms: number): Promise<void>;
}

export interface StubOptions {
  /** The device's wall clock is this far off (timers.now()); the monotonic clock is not. */
  wallClockOffsetMs?: number;
  /** The connection is open with this Welcome when the client is created. */
  openWith?: { level: number; callsEnabled: boolean };
}

function welcomeOf(level: number, callsEnabled: boolean): Welcome {
  return create(WelcomeSchema, {
    sessionId: '0190f0a1-0000-7000-8000-0000000000e1',
    userId: ME,
    featureLevel: level,
    limits: { ringSeconds: 30, ringMaxMembers: 8, maxCallParticipants: 50, callsEnabled },
  });
}

/** The CallDto of a ringing 1:1 call to `ME` (version and ring as given). */
export function ringingDto(version: number, deadline: string, extra: Record<string, unknown> = {}) {
  return {
    id: CALL,
    kind: 'CALL_KIND_DIRECT',
    state: 'CALL_STATE_RINGING',
    version: version.toString(),
    startedBy: CALLER,
    startedAt: '2026-12-14T10:00:00.000Z',
    conversationId: DM,
    ringDeadline: deadline,
    seat: { state: 'CALL_PARTICIPANT_STATE_RINGING', role: 'participant' },
    ...extra,
  };
}

export function createStub(options: StubOptions = {}): Stub {
  const clock = createFakeClock();
  const ws = createEmitter<WsClientEvents>();
  const chatEvents = createEmitter<ChatClientEvents>();
  let state: WsClientState = options.openWith === undefined ? 'connecting' : 'open';
  let welcome: Welcome | null =
    options.openWith === undefined
      ? null
      : welcomeOf(options.openWith.level, options.openWith.callsEnabled);
  const chat = {
    ws: {
      on: (...args: Parameters<typeof ws.on>) => ws.on(...args),
      get state() {
        return state;
      },
      get welcome() {
        return welcome;
      },
    },
    on: (...args: Parameters<typeof chatEvents.on>) => chatEvents.on(...args),
    // The effective level of a client that supports 5: the announced one.
    store: { getState: () => ({ featureLevel: welcome?.featureLevel ?? 0 }) },
  } as unknown as Pick<ChatClient, 'ws' | 'on' | 'store'>;
  const requests: SeenRequest[] = [];
  const scripted = new Map<string, Scripted[]>();
  const port = new RecordingPort();
  const stub: Stub = {
    calls: undefined as unknown as CallsClient,
    clock,
    requests,
    port,
    list: [],
    serverTime: '2026-12-14T10:00:00.000Z',
    answer(route, ...answers) {
      scripted.set(route, [...(scripted.get(route) ?? []), ...answers]);
    },
    hint(init) {
      // Assigned, not initialised: a test may send a number no enum member has (a later level).
      const value = Object.assign(create(CallHintSchema), {
        callId: CALL,
        conversationId: DM,
        kind: 1,
        state: 1,
        startedBy: CALLER,
        ...init,
      });
      ws.emit('frame', create(ServerFrameSchema, { id: 'f', body: { case: 'callHint', value } }));
    },
    membership({ added = [], removed = [] }) {
      const value = create(MembershipChangedSchema, {
        conversationId: DM,
        membersRev: 2n,
        addedUserIds: added,
        removedUserIds: removed,
      });
      ws.emit(
        'frame',
        create(ServerFrameSchema, { id: 'f', body: { case: 'membershipChanged', value } }),
      );
    },
    welcome(level = 5, callsEnabled = true) {
      const previous = state;
      state = 'open';
      welcome = welcomeOf(level, callsEnabled);
      ws.emit('welcome', welcome);
      ws.emit('stateChange', 'open', previous);
    },
    resync() {
      ws.emit('resyncRequired', create(ResyncRequiredSchema, { full: true }));
    },
    drop() {
      const previous = state;
      state = 'reconnecting';
      ws.emit('stateChange', 'reconnecting', previous);
    },
    sessionEnded() {
      const previous = state;
      state = 'closed';
      ws.emit('stateChange', 'closed', previous);
      chatEvents.emit('sessionEnded', 'revoked');
    },
    async settle() {
      for (let i = 0; i < 10; i += 1) await new Promise<void>((r) => setImmediate(r));
    },
    async advance(ms) {
      await clock.advanceAsync(ms);
      await stub.settle();
    },
  };
  const offset = options.wallClockOffsetMs ?? 0;
  stub.calls = createCallsClient({
    chat,
    baseUrl: 'https://yanki.corp.example',
    getToken: () => Promise.resolve('session-token'),
    timers: {
      setTimeout: (handler, ms) => clock.setTimeout(handler, ms),
      clearTimeout: (handle) => {
        clock.clearTimeout(handle);
      },
      now: () => clock.now() + offset,
    },
    clock: () => clock.time,
    random: () => 0.5,
    fetch: (url, init) => {
      const path = new URL(url).pathname;
      const seen: SeenRequest = { method: init.method, path };
      if (init.body !== undefined) seen.body = JSON.parse(init.body) as Record<string, unknown>;
      requests.push(seen);
      const route = `${init.method} ${path}`;
      const queue = scripted.get(route);
      const scriptedNext = queue?.shift();
      const next: Scripted =
        (typeof scriptedNext === 'function' ? scriptedNext(seen) : scriptedNext) ??
        (route === 'GET /api/v1/calls'
          ? { status: 200, json: { calls: stub.list, serverTime: stub.serverTime } }
          : { status: 404, json: { status: 404, code: 'not_found' } });
      if (next === 'drop') return Promise.reject(new Error('no answer'));
      return Promise.resolve({
        status: next.status,
        headers: { get: () => null },
        text: () => Promise.resolve(next.json === undefined ? '' : JSON.stringify(next.json)),
      });
    },
  });
  stub.calls.attachMedia(port);
  return stub;
}
