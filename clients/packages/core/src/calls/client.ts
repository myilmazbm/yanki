import type { CallHint, ServerFrame, Welcome } from '@yanki/protocol/v1';
import type { HttpResponseLike } from '../auth/http.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import { noopLogger } from '../logger.js';
import { FEATURE_LEVEL_M5 } from '../sync/featureLevel.js';
import { OneShotTimer } from '../sync/timer.js';
import { systemTimerHost } from '../time.js';
import { createUuidV7 } from '../uuid.js';
import type {
  CallEntry,
  CallKindName,
  CallLimits,
  CallMedia,
  CallMediaPort,
  CallMediaSignal,
  CallOutReason,
  CallOutcomeName,
  CallPlace,
  CallProblem,
  CallResult,
  CallRole,
  CallsClientEvents,
  CallsClientOptions,
  CallsState,
  CallStateName,
  CallView,
  CurrentCall,
} from './types.js';

/**
 * The calls entry of the client core (docs/m5-plan.md T12; docs/protocol.md "Arama ipucu (T1)",
 * "Arama uçları"). It listens to the call hints on the chat connection, reads the list after
 * every `Welcome` and `ResyncRequired`, makes the call requests with their request ids, times the
 * rings on a monotonic clock, re-places the media when the library loses its node (T6) or its
 * connection is gone while the seat stays (P40 a), and ends the device's call with the session
 * (T12). It knows no browser and no media library.
 */
export interface CallsClient extends EventSubscriber<CallsClientEvents> {
  getState(): CallsState;
  /** Called on every change; returns the unsubscribe function. */
  subscribe(listener: () => void): () => void;

  /** Ring a 1:1 or small group conversation (`ring`) or start a meeting in it (`meeting`). */
  start(
    conversationId: string,
    mode: 'ring' | 'meeting',
    options?: { webinar?: boolean },
  ): Promise<CallResult>;
  /** Open a meeting bound to no conversation (`POST /api/v1/meetings`). */
  createMeeting(options?: { title?: string; webinar?: boolean }): Promise<CallResult>;
  /** Answer a ringing call on this device. */
  accept(callId: string): Promise<CallResult>;
  /** Decline: this device stops ringing at once; the other devices stop with the hint. */
  decline(callId: string): Promise<CallResult>;
  /** The caller gives up while nobody answered. */
  cancel(callId: string): Promise<CallResult>;
  /** Leave (a ringing row: decline). Releases this device's media. */
  leave(callId: string): Promise<CallResult>;
  /** End for everyone (`canEnd`). */
  end(callId: string): Promise<CallResult>;
  /** Join a live call, or bring the person's seat to this device; `secret` for a link meeting. */
  join(callId: string, options?: { secret?: string }): Promise<CallResult>;
  /** Read one call with its participants (`GET /api/v1/calls/{id}`). */
  read(callId: string): Promise<CallResult & { participants?: CallParticipant[] }>;
  /**
   * Read the person's list of calls now (`GET /api/v1/calls`, applied as after a `Welcome`): each
   * call with the person's own seat and role, no participants (P53: a meeting's page after its
   * media session connected or the media server signalled a role change). Never throws.
   */
  refresh(): Promise<void>;
  /** Host controls (meetings). */
  mute(callId: string, userId: string): Promise<CallResult>;
  remove(callId: string, userId: string): Promise<CallResult>;
  setCohost(callId: string, userId: string, cohost: boolean): Promise<CallResult>;

  /**
   * Attach the media library's port; returns the detach function. A port attached after the pair
   * went to another port gets a fresh pair (located for the same seat).
   */
  attachMedia(port: CallMediaPort): () => void;
  /** What the media library reports (T6). */
  mediaSignal(signal: CallMediaSignal): void;
  /** Forget the call this device is out of (`current.out`). */
  dismiss(): void;
  /**
   * Stop: every ring stops, the media is released, nothing more is sent. `leave: true` (sign-out,
   * a tab handing the app over) first leaves the call this device is in.
   */
  dispose(options?: { leave?: boolean }): Promise<void>;
}

/** One participant row as `read` gives it. */
export interface CallParticipant {
  readonly userId: string;
  readonly state: CallPlace;
  readonly role: CallRole;
}

/** The level from which a node speaks M5 (docs/protocol.md "Düzey 5 (T16)"). */
export const CALLS_FEATURE_LEVEL = FEATURE_LEVEL_M5;

/** T6: how long the signal may stay lost before the entry asks where the call is. */
export const LOCATE_AFTER_MS = 2_000;
/** T6: while the signal stays lost (or the library reconnects), the entry asks again this often. */
export const LOCATE_REPEAT_MS = 3_000;
/**
 * A locate refused for now (`503 media_unavailable`, `429`, no answer, another 5xx) is asked again
 * with backoff ("Hata kodları": `locate` "geri çekilmeyle yinelenir"): `LOCATE_REPEAT_MS`, doubling,
 * up to this, each wait ±20 %; the pace returns to `LOCATE_REPEAT_MS` with the next answer.
 */
const LOCATE_BACKOFF_MAX_MS = 30_000;
/** "Arama ipucu" rule 6: the read after `ResyncRequired` waits uniformly in `[0, this]`. */
const RESYNC_JITTER_MS = 1_000;
/** A request without an answer, or answered 5xx, is sent again with the same id this many times. */
const REQUEST_RETRIES = 2;
const RETRY_BASE_MS = 500;
/** The list read retries a transient failure from 1 s, doubling, up to this. */
const READ_RETRY_MAX_MS = 30_000;
/** A media pair waiting for the port is dropped after this (token included); a locate fetches a new one. */
const PAIR_FRESH_MS = 20_000;
/**
 * P40 (a): after the port's connection is gone the entry asks at once, but never sooner than this
 * after its previous question: a token refused for two seconds after a demotion (P28) is asked for
 * again once a second ("Medya nesnesi").
 */
const GONE_RETRY_MS = 1_000;
/** A connection gone this soon after a pair handed over for a gone one counts as a failed join. */
const GONE_QUICK_MS = 5_000;
/** After this many failed joins in a row the questions go at the usual pace (`LOCATE_REPEAT_MS`). */
const GONE_QUICK_LIMIT = 3;
/**
 * A ring whose end passed without the hint that settles it (the server re-announces a ringing call
 * at least every 5 s, `CallContract.MaxReannounceSeconds`) is read once after this much more.
 */
const RING_SETTLE_MS = 5_000;
/** How long `dispose({leave: true})` waits for the leave's answer. */
const LEAVE_WAIT_MS = 3_000;
/** Ended calls remembered so that a late, older hint cannot bring them back. */
const TOMBSTONES = 256;

// Wire values (frames.proto) and their HTTP names: index = value.
const KINDS = ['CALL_KIND_UNSPECIFIED', 'CALL_KIND_DIRECT', 'CALL_KIND_GROUP', 'CALL_KIND_MEETING'];
const STATES = [
  'CALL_STATE_UNSPECIFIED',
  'CALL_STATE_RINGING',
  'CALL_STATE_ACTIVE',
  'CALL_STATE_ENDED',
];
const OUTCOMES = [
  'CALL_OUTCOME_UNSPECIFIED',
  'CALL_OUTCOME_COMPLETED',
  'CALL_OUTCOME_MISSED',
  'CALL_OUTCOME_DECLINED',
  'CALL_OUTCOME_CANCELLED',
  'CALL_OUTCOME_FAILED',
];
const PLACES = [
  'CALL_PARTICIPANT_STATE_UNSPECIFIED',
  'CALL_PARTICIPANT_STATE_RINGING',
  'CALL_PARTICIPANT_STATE_JOINED',
  'CALL_PARTICIPANT_STATE_LEFT',
  'CALL_PARTICIPANT_STATE_DECLINED',
  'CALL_PARTICIPANT_STATE_MISSED',
  'CALL_PARTICIPANT_STATE_REMOVED',
];
const KIND_NAMES: CallKindName[] = ['unknown', 'direct', 'group', 'meeting'];
const STATE_NAMES: CallStateName[] = ['unknown', 'ringing', 'active', 'ended'];
const OUTCOME_NAMES: (CallOutcomeName | undefined)[] = [
  undefined,
  'completed',
  'missed',
  'declined',
  'cancelled',
  'failed',
];
const PLACE_NAMES: CallPlace[] = [
  'none',
  'ringing',
  'joined',
  'left',
  'declined',
  'missed',
  'removed',
];
const ROLES: readonly string[] = ['participant', 'host', 'cohost', 'viewer'];
const DIRECT = 1;
const GROUP = 2;
const MEETING = 3;
const S_RINGING = 1;
const S_ENDED = 3;
const P_RINGING = 1;
const P_JOINED = 2;
const P_LEFT = 3;
const P_MISSED = 5;
const P_REMOVED = 6;

/** HTTP problem codes and the {@link CallProblem} each one is. */
const PROBLEMS: Record<string, CallProblem> = {
  seat_moved: 'answered-elsewhere',
  call_ended: 'ended',
  call_removed: 'removed',
  call_full: 'full',
  media_unavailable: 'media-unavailable',
  ring_not_allowed: 'ring-not-allowed',
  rate_limited: 'rate-limited',
  not_found: 'not-found',
  forbidden: 'forbidden',
};

type Json = Record<string, unknown>;

/** One call as this entry holds it: the server's fields by the version rule, and the device's. */
interface Held {
  id: string;
  version: bigint;
  conversationId?: string;
  kind: number;
  state: number;
  outcome: number;
  startedBy: string;
  /** The person's own place (0: unknown or none) and the request holding their seat. */
  own: number;
  seat?: string;
  role?: CallRole;
  /** When the ring ends, on the monotonic clock; absent: no ring time. */
  ringEnds?: number;
  /** Arrival order (the ringing list is oldest first). */
  order: number;
  /** This device stopped ringing on its own (declined, or an answer was refused). */
  quiet: boolean;
  /** A seat request of this device not settled yet: its id is used again on every retry. */
  attempt?: string;
  webinar?: boolean;
  title?: string;
  secret?: string;
  startedAt?: string;
  answeredAt?: string;
  /** The version a read for an unknown kind or state was made at (one read per version). */
  readAt?: bigint;
  /** The version a read after the ring's end was made at (one read per version). */
  settledAt?: bigint;
  /** When the call began on the monotonic clock, and the server's time it was worked out from. */
  began?: Began;
}

/** `at`: the call's start on the monotonic clock; `from`: the `answeredAt`/`startedAt` it is of. */
interface Began {
  from: string;
  at: number;
}

/** The call this device is in. */
interface Current {
  id: string;
  /** The request id holding this device's seat. */
  mine: string;
  via: CallEntry;
  out?: CallOutReason;
  /** The last view of the call (kept once the call is no longer held). */
  last?: CallView;
}

/** An HTTP answer: `status` 0 when none arrived. */
interface Answer {
  status: number;
  body?: Json;
  code?: string;
}

/** Whether this device is out of the call (read through a function: it changes across awaits). */
const gone = (c: Current): boolean => c.out !== undefined;
/** In the call, or told the seat was lost while the call goes on: what the call does still counts. */
const open = (c: Current): boolean => c.out === undefined || c.out === 'dropped';
const isObject = (value: unknown): value is Json =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
const str = (value: unknown): string | undefined =>
  typeof value === 'string' && value !== '' ? value : undefined;
const indexOf = (names: readonly string[], value: unknown): number => {
  const i = typeof value === 'string' ? names.indexOf(value) : -1;
  return i < 0 ? 0 : i;
};

/** Create the calls client of a chat client (`@yanki/core/calls`). */
export function createCallsClient(options: CallsClientOptions): CallsClient {
  const timers = options.timers ?? systemTimerHost;
  const performance = (globalThis as { performance?: { now(): number } }).performance;
  // Rule 4: rings are timed on a monotonic clock; a host's `now()` is usually the wall clock.
  const clock =
    options.clock ??
    (performance !== undefined ? (): number => performance.now() : (): number => timers.now());
  const random = options.random ?? ((): number => Math.random());
  const logger = options.logger ?? noopLogger;
  const newId = createUuidV7({ now: () => timers.now(), random });
  const origin = /^https?:\/\/[^/?#]+/i.exec(options.baseUrl.trim())?.[0] ?? '';
  const { chat } = options;
  const events = createEmitter<CallsClientEvents>();

  const held = new Map<string, Held>();
  /** The calls forgotten, with the version each had then and whether it had ended. */
  const tombstones = new Map<string, { readonly version: bigint; readonly ended: boolean }>();
  let order = 0;
  let current: Current | null = null;
  let level = 0;
  let callsEnabled = false;
  let limits: CallLimits | undefined;
  let userId = '';
  let disposed = false;
  let port: CallMediaPort | null = null;
  /** A pair that arrived while no port was attached (dropped after `PAIR_FRESH_MS`). */
  let waiting: CallMedia | null = null;
  /** This device holds a seat but the port has no pair for it: locate until one is handed over. */
  let needsPair = false;
  /**
   * P40 (a): the port's connection is gone (`gone`, or a new port attached): the next pair a locate
   * returns is handed over whatever its address; locate until it is.
   */
  let dropped = false;
  /**
   * The seat's fate is open (its row left, the list without the call, a locate refused for the
   * seat): the call is read before the interface is told why this device is out.
   */
  let doubt = false;
  /** The address the port was last told to connect to (no token), the port, and when. */
  let placedAt: string | undefined;
  let placedPort: CallMediaPort | null = null;
  let placedTime = 0;
  /** The pair in place was handed over after a connection was gone. */
  let placedAfterGone = false;
  /** When the last locate was sent (monotonic), and the failed joins in a row since. */
  let lastLocate: number | undefined;
  let quickGones = 0;
  /** Locates refused in a row (the backoff's step); 0 after an answer. */
  let locateFailures = 0;
  let signalLost = false;
  let reconnecting = false;
  let locating = false;
  let readGeneration = 0;
  let readFailures = 0;
  let snapshot: CallsState | null = null;
  const ringTimer = new OneShotTimer(timers);
  const readTimer = new OneShotTimer(timers);
  const locateTimer = new OneShotTimer(timers);
  const waitingTimer = new OneShotTimer(timers);
  const waits = new Set<() => void>();
  /** Seat requests of this device not settled yet, by call (or start): their ids are reused. */
  const pendingSeats = new Map<string, string>();

  /**
   * The core's one gate (featureLevel.ts): the chat client's effective level, min(announced,
   * supported), as the engine's P12 rule reads it; never above this connection's own `Welcome`.
   */
  const effectiveLevel = (): number => Math.min(level, chat.store.getState().featureLevel);
  const available = (): boolean =>
    !disposed && effectiveLevel() >= CALLS_FEATURE_LEVEL && callsEnabled;

  // -------------------------------------------------------------------------------------------
  // The picture
  // -------------------------------------------------------------------------------------------

  function inOtherCall(id: string): boolean {
    for (const h of held.values())
      if (h.id !== id && h.own === P_JOINED && h.state !== S_ENDED) return true;
    return false;
  }

  /** "Arama ipucu" rule 3 and 4: the person's ring, on this device, now. */
  function rings(h: Held, now: number): boolean {
    return (
      (h.kind === DIRECT || h.kind === GROUP) &&
      h.own === P_RINGING &&
      (h.state === S_RINGING || h.state === 2) &&
      !h.quiet &&
      h.ringEnds !== undefined &&
      now < h.ringEnds
    );
  }

  function view(h: Held, now: number): CallView {
    const here = current !== null && current.id === h.id && current.out === undefined;
    const live = h.state === S_RINGING || h.state === 2;
    const kind = KIND_NAMES[h.kind] ?? 'unknown';
    const ringing = rings(h, now);
    const v: {
      -readonly [K in keyof CallView]: CallView[K];
    } = {
      id: h.id,
      kind,
      state: STATE_NAMES[h.state] ?? 'unknown',
      startedBy: h.startedBy,
      startedByMe: h.startedBy === userId,
      me: PLACE_NAMES[h.own] ?? 'none',
      ringing,
      silent: ringing && inOtherCall(h.id),
      here,
      // A seat request of this device still in flight is not "another device".
      elsewhere:
        !here &&
        h.own === P_JOINED &&
        h.seat !== undefined &&
        ![...pendingSeats.values()].includes(h.seat),
      canJoin: live && kind !== 'unknown' && h.own !== P_REMOVED && !here,
      canCancel: h.state === S_RINGING && kind !== 'meeting' && h.startedBy === userId,
      canEnd:
        live &&
        ((h.kind === DIRECT && h.startedBy === userId) ||
          (h.kind === MEETING && (h.role === 'host' || h.role === 'cohost'))),
      webinar: h.webinar === true,
    };
    if (h.conversationId !== undefined) v.conversationId = h.conversationId;
    const outcome = OUTCOME_NAMES[h.outcome];
    if (outcome !== undefined) v.outcome = outcome;
    if (h.role !== undefined) v.role = h.role;
    if (h.title !== undefined) v.title = h.title;
    if (h.secret !== undefined) v.secret = h.secret;
    if (h.startedAt !== undefined) v.startedAt = h.startedAt;
    if (h.answeredAt !== undefined) v.answeredAt = h.answeredAt;
    return v;
  }

  function getState(): CallsState {
    if (snapshot !== null) return snapshot;
    const now = clock();
    const sorted = [...held.values()].sort((a, b) => a.order - b.order);
    const calls = sorted.map((h) => view(h, now));
    let cur: CurrentCall | null = null;
    if (current !== null) {
      const h = held.get(current.id);
      const call = h === undefined ? current.last : view(h, now);
      if (call !== undefined) {
        cur = { call, via: current.via, locating: locating || locateTimer.armed };
        if (h?.began !== undefined) cur = { ...cur, beganAt: h.began.at };
        if (current.out !== undefined) cur = { ...cur, out: current.out, locating: false };
      }
    }
    const state: { -readonly [K in keyof CallsState]: CallsState[K] } = {
      available: available(),
      calls,
      ringing: calls.filter((c) => c.ringing),
      current: cur,
    };
    if (limits !== undefined) state.limits = limits;
    snapshot = state;
    return state;
  }

  /** Something changed: a new snapshot, the ring timer re-armed, the listeners told. */
  function changed(): void {
    snapshot = null;
    if (current !== null) {
      const h = held.get(current.id);
      if (h !== undefined) current.last = view(h, clock());
    }
    armRingTimer();
    for (const cause of events.emit('changed')) logger.error('a calls listener threw', { cause });
  }

  /** Whether the call waits for the end of a ring to settle it (the call's, or the person's). */
  const unsettled = (h: Held): boolean =>
    h.ringEnds !== undefined &&
    h.settledAt !== h.version &&
    (h.state === S_RINGING || (h.own === P_RINGING && !h.quiet));

  /**
   * The ring timer fires when the earliest ring ends (rule 4: no hint or read needed), and when a
   * ring that ended was not settled by a hint in time: then the call is read once, so that a lost
   * final hint leaves no call drawn as ringing or cancellable and still gives the missed call (P13).
   */
  function armRingTimer(): void {
    const now = clock();
    let next: number | undefined;
    for (const h of [...held.values()]) {
      if (h.ringEnds === undefined) continue;
      let at: number | undefined;
      if (rings(h, now)) at = h.ringEnds;
      else if (unsettled(h)) {
        at = h.ringEnds + RING_SETTLE_MS;
        if (at <= now) {
          h.settledAt = h.version;
          void read(h.id);
          continue;
        }
      }
      if (at !== undefined && (next === undefined || at < next)) next = at;
    }
    if (next === undefined) ringTimer.clear();
    else ringTimer.arm(next - now, changed);
  }

  // -------------------------------------------------------------------------------------------
  // The version rule ("Arama ipucu", the client's rules 1, 2, 4, 5)
  // -------------------------------------------------------------------------------------------

  interface Incoming {
    id: string;
    version: bigint;
    conversationId?: string;
    kind: number;
    state: number;
    outcome: number;
    startedBy: string;
    /** Ring time left, ms, at `arrived` (0: none). */
    ringLeft: number;
    arrived: number;
    /** The person's own fields, only when the source carries them. */
    own?: { place: number; seat?: string; role?: CallRole };
    extra?: Json;
    began?: Began;
  }

  function apply(next: Incoming): Held | undefined {
    const tomb = tombstones.get(next.id);
    if (tomb !== undefined && next.version <= tomb.version) {
      // A call that only left this person's sight (taken out of its conversation) goes on, and its
      // version says nothing of them: an answer that shows it again brings it back, a hint does not.
      if (tomb.ended || next.extra === undefined || next.version < tomb.version) return undefined;
    }
    let h = held.get(next.id);
    if (h !== undefined && next.version < h.version) return h; // rule 1: older, ignored
    const newer = h === undefined || next.version > h.version;
    const endsAt = next.ringLeft > 0 ? next.arrived + next.ringLeft : undefined;
    const before = h?.own ?? 0;
    if (h === undefined) {
      h = {
        id: next.id,
        version: next.version,
        kind: next.kind,
        state: next.state,
        outcome: next.outcome,
        startedBy: next.startedBy,
        own: 0,
        order: (order += 1),
        quiet: false,
      };
      held.set(h.id, h);
    }
    if (newer) {
      h.version = next.version;
      h.kind = next.kind;
      h.state = next.state;
      h.outcome = next.outcome;
      h.startedBy = next.startedBy;
      if (next.conversationId === undefined) delete h.conversationId;
      else h.conversationId = next.conversationId;
      if (endsAt === undefined) delete h.ringEnds;
      else h.ringEnds = endsAt;
    } else if (endsAt !== undefined) {
      // Rule 4: the same version may bring the end forward, never push it back.
      h.ringEnds = h.ringEnds === undefined ? endsAt : Math.min(h.ringEnds, endsAt);
    } else if (next.own?.place === P_RINGING && h.ringEnds !== undefined) {
      // Rule 4: an own RINGING without time left means the ring is over (an old or foreign sender).
      h.ringEnds = Math.min(h.ringEnds, next.arrived);
    }
    if (next.own !== undefined) {
      // Rule 2: the person's own fields only from a source that carries them.
      h.own = next.own.place;
      if (next.own.seat === undefined) delete h.seat;
      else h.seat = next.own.seat;
      if (next.own.role !== undefined) h.role = next.own.role;
      if (h.own !== P_RINGING) h.quiet = false;
    }
    if (next.extra !== undefined) readExtras(h, next.extra);
    if (next.began !== undefined) {
      // Each answer's estimate is late by the time the answer travelled: the earliest is the best.
      h.began =
        h.began?.from === next.began.from
          ? { from: h.began.from, at: Math.min(h.began.at, next.began.at) }
          : next.began;
    }
    afterApply(h, before, next);
    return held.get(next.id) === undefined ? undefined : h;
  }

  function readExtras(h: Held, dto: Json): void {
    if (dto.webinar === true) h.webinar = true;
    const title = str(dto.title);
    if (title !== undefined) h.title = title;
    const secret = str(dto.secret);
    if (secret !== undefined) h.secret = secret;
    const startedAt = str(dto.startedAt);
    if (startedAt !== undefined) h.startedAt = startedAt;
    const answeredAt = str(dto.answeredAt);
    if (answeredAt !== undefined) h.answeredAt = answeredAt;
  }

  /** What a change of the call or of the person's place means for this device. */
  function afterApply(h: Held, before: number, next: Incoming): void {
    if (h.own === P_MISSED && before !== P_MISSED) {
      const missed = view(h, clock());
      for (const cause of events.emit('missed', missed))
        logger.error('a calls listener threw', { cause });
    }
    if (current?.id === h.id && open(current)) {
      const answered = next.extra !== undefined; // an HTTP answer carries the call as it is
      if (answered) doubt = false;
      if (h.state === S_ENDED) out('ended');
      else if (h.own === P_REMOVED) out('removed');
      else if (
        h.own === P_JOINED &&
        h.seat !== undefined &&
        h.seat !== current.mine &&
        // A seat request of this device in flight (a start that finds this call) is not another.
        ![...pendingSeats.values()].includes(h.seat)
      )
        out('elsewhere'); // rule 5
      else if (h.own !== P_JOINED && h.own !== 0) {
        if (h.kind === DIRECT || h.own !== P_LEFT) out('ended');
        else if (answered) out('dropped');
        // A hint: the media was away too long (P48), or the person left the conversation (P19).
        // The read tells which, and the media is let go with its answer: let go before, the
        // window would be back at its check. The server drops the person from the room itself.
        else if (!gone(current) && !doubt) verify();
      }
    }
    if (h.state === S_ENDED) forget(h);
    else if (
      (h.kind < DIRECT || h.kind > MEETING || h.state < S_RINGING || h.state > S_ENDED) &&
      h.readAt !== h.version
    ) {
      // Rule 3: a kind or state of a later level does not ring; the call is read.
      h.readAt = h.version;
      void read(h.id);
    }
  }

  /** The call is over for this person: dropped, remembered against late hints. */
  function forget(h: Held): void {
    held.delete(h.id);
    tombstones.set(h.id, { version: h.version, ended: h.state === S_ENDED });
    if (tombstones.size > TOMBSTONES) {
      const oldest = tombstones.keys().next().value;
      if (oldest !== undefined) tombstones.delete(oldest);
    }
  }

  function fromHint(hint: CallHint, arrived: number): Incoming {
    const next: Incoming = {
      id: hint.callId.toLowerCase(),
      version: hint.version,
      kind: hint.kind,
      state: hint.state,
      outcome: hint.outcome,
      startedBy: hint.startedBy.toLowerCase(),
      ringLeft: hint.ringRemainingMs,
      arrived,
    };
    if (hint.conversationId !== '') next.conversationId = hint.conversationId.toLowerCase();
    const place: number = hint.ownState;
    if (place !== 0) {
      next.own = { place };
      if (hint.seatRequestId !== '') next.own.seat = hint.seatRequestId.toLowerCase();
    }
    return next;
  }

  /** A `CallDto` of an HTTP answer as the same fields ("okuma ... bir ipucu gibi uygulanır"). */
  function fromDto(dto: unknown, serverTime: unknown, arrived: number): Incoming | undefined {
    if (!isObject(dto)) return undefined;
    const id = str(dto.id);
    const version = str(dto.version);
    if (id === undefined || version === undefined || !/^\d+$/.test(version)) return undefined;
    const deadline = str(dto.ringDeadline);
    const now = str(serverTime);
    const left =
      deadline === undefined || now === undefined ? 0 : Date.parse(deadline) - Date.parse(now);
    const next: Incoming = {
      id: id.toLowerCase(),
      version: BigInt(version),
      kind: indexOf(KINDS, dto.kind),
      state: indexOf(STATES, dto.state),
      outcome: indexOf(OUTCOMES, dto.outcome),
      startedBy: (str(dto.startedBy) ?? '').toLowerCase(),
      ringLeft: Number.isFinite(left) && left > 0 ? left : 0,
      arrived,
      extra: dto,
    };
    const conversationId = str(dto.conversationId);
    if (conversationId !== undefined) next.conversationId = conversationId.toLowerCase();
    // P40 (b): the call's start against the server's own time, placed on the monotonic clock.
    const from = str(dto.answeredAt) ?? str(dto.startedAt);
    const lasted =
      from === undefined || now === undefined ? NaN : Date.parse(now) - Date.parse(from);
    if (from !== undefined && Number.isFinite(lasted))
      next.began = { from, at: arrived - Math.max(0, lasted) };
    if (isObject(dto.seat)) {
      next.own = { place: indexOf(PLACES, dto.seat.state) };
      const seat = str(dto.seat.requestId);
      if (seat !== undefined) next.own.seat = seat.toLowerCase();
      const role = dto.seat.role;
      if (typeof role === 'string' && ROLES.includes(role)) next.own.role = role as CallRole;
    }
    return next;
  }

  // -------------------------------------------------------------------------------------------
  // The connection: hints, Welcome, ResyncRequired, the session's end
  // -------------------------------------------------------------------------------------------

  function onFrame(frame: ServerFrame): void {
    if (!available()) return;
    const arrived = clock();
    if (frame.body.case === 'callHint') {
      apply(fromHint(frame.body.value, arrived));
      changed();
    } else if (frame.body.case === 'callList') {
      // Reserved ("Arama ipucu" rule 7): each entry is applied as a hint.
      for (const hint of frame.body.value.calls) apply(fromHint(hint, arrived));
      changed();
    } else if (frame.body.case === 'membershipChanged') {
      // Nothing else tells an added person of a call already running (T11), nor a removed one to
      // forget it: the list is read, once for several of these.
      const { addedUserIds, removedUserIds } = frame.body.value;
      if ([...addedUserIds, ...removedUserIds].some((id) => id.toLowerCase() === userId))
        onResync();
    }
  }

  function onWelcome(welcome: Welcome): void {
    if (disposed) return;
    level = welcome.featureLevel;
    callsEnabled = welcome.limits?.callsEnabled === true;
    userId = welcome.userId.toLowerCase();
    const l = welcome.limits;
    if (available() && l !== undefined) {
      limits = {
        ringSeconds: l.ringSeconds,
        ringMaxMembers: l.ringMaxMembers,
        maxCallParticipants: l.maxCallParticipants,
      };
    } else {
      limits = undefined;
    }
    readTimer.clear();
    readFailures = 0;
    if (!available()) {
      // A node below level 5 (or without media) gets no call request and rings nothing.
      clearAll('ended');
      return;
    }
    // Rule 6: after every Welcome, at once.
    void refresh();
  }

  function onResync(): void {
    if (!available() || readTimer.armed) return;
    readTimer.arm(random() * RESYNC_JITTER_MS, () => void refresh());
  }

  /**
   * Rule 6: the list read. Every call in it is applied like a hint; a call held before the read was
   * sent and absent from the list is over for this person (the one this device is in is read first:
   * a link's meeting leaves the list with the seat, and goes on). The one place the reserved `callList`
   * choice would change ("Arama ipucu" rule 7).
   */
  async function refresh(): Promise<void> {
    if (!available()) return;
    readGeneration += 1;
    const generation = readGeneration;
    const before = new Set(held.keys());
    const answer = await send('GET', '/api/v1/calls', undefined, 0);
    if (generation !== readGeneration || !available()) return;
    if (answer.status !== 200 || answer.body === undefined || !Array.isArray(answer.body.calls)) {
      if (answer.status === 0 || answer.status === 429 || answer.status >= 500) {
        // Transient: read again, from 1 s doubling up to 30 s, while nothing newer started.
        readFailures += 1;
        const wait = Math.min(1000 * 2 ** (readFailures - 1), READ_RETRY_MAX_MS);
        readTimer.arm(wait * (0.5 + random() / 2), () => void refresh());
      }
      logger.warn('call list read failed', { status: answer.status });
      return;
    }
    readFailures = 0;
    const arrived = clock();
    const listed = new Set<string>();
    for (const dto of answer.body.calls) {
      const next = fromDto(dto, answer.body.serverTime, arrived);
      if (next === undefined) continue;
      listed.add(next.id);
      apply(next);
    }
    const outcomes: string[] = [];
    for (const id of before) {
      const h = held.get(id);
      if (h === undefined || listed.has(id)) continue;
      if (current?.id === id && open(current)) {
        if (h.kind !== DIRECT) {
          if (gone(current)) outcomes.push(id);
          else verify();
          continue;
        }
        out('ended');
      }
      // A ring of the person's that ended unseen: its outcome is read once (a missed call, P13).
      if (h.own === P_RINGING && !h.quiet) outcomes.push(id);
      forget(h);
    }
    changed();
    for (const id of outcomes) void read(id);
  }

  function clearAll(reason: CallOutReason): void {
    readTimer.clear();
    locateTimer.clear();
    if (current !== null && current.out === undefined) out(reason);
    for (const h of [...held.values()]) forget(h);
    changed();
  }

  const offs = [
    chat.ws.on('frame', onFrame),
    chat.ws.on('welcome', onWelcome),
    chat.ws.on('resyncRequired', onResync),
    chat.ws.on('stateChange', (state) => {
      // The connection closed for good (sign-out, eviction, a permanent refusal): calls end here.
      if (state === 'closed') shutdown();
    }),
    // T12: the session ended (revoked, expired): the device leaves its call and stops every ring.
    // The server takes the seat out itself (P1); no request is sent with a dead session.
    chat.on('sessionEnded', () => {
      shutdown();
    }),
  ];

  // -------------------------------------------------------------------------------------------
  // Requests
  // -------------------------------------------------------------------------------------------

  function sleep(ms: number): Promise<void> {
    return new Promise<void>((resolve) => {
      const done = (): void => {
        waits.delete(done);
        resolve();
      };
      waits.add(done);
      timers.setTimeout(done, ms);
    });
  }

  /**
   * One request; no answer and a 5xx other than `media_unavailable` are retried `retries` times
   * with the same body (the same request id). Never throws; logs only the route's shape and status.
   */
  async function send(
    method: string,
    path: string,
    payload: unknown,
    retries: number,
  ): Promise<Answer> {
    for (let attempt = 0; ; attempt += 1) {
      let answer: Answer;
      try {
        const token = await options.getToken();
        const headers: Record<string, string> = { Accept: 'application/json' };
        if (token !== '') headers.Authorization = `Bearer ${token}`;
        if (payload !== undefined) headers['Content-Type'] = 'application/json';
        const response: HttpResponseLike = await options.fetch(origin + path, {
          method,
          headers,
          ...(payload === undefined ? {} : { body: JSON.stringify(payload) }),
          credentials: options.credentials ?? 'omit',
        });
        let body: unknown;
        try {
          const text = await response.text();
          body = text === '' ? undefined : (JSON.parse(text) as unknown);
        } catch {
          body = undefined;
        }
        answer = { status: response.status };
        if (isObject(body)) {
          answer.body = body;
          const code = str(body.code);
          if (code !== undefined) answer.code = code;
        }
      } catch {
        answer = { status: 0 };
      }
      const transient =
        answer.status === 0 || (answer.status >= 500 && answer.code !== 'media_unavailable');
      if (!transient || attempt >= retries || disposed) {
        if (answer.status === 0 || answer.status >= 400) {
          const shape = path.replace(/[0-9a-f-]{36}/gi, '{id}');
          logger.debug('call request refused', {
            route: `${method} ${shape}`,
            status: answer.status,
          });
        }
        return answer;
      }
      await sleep(RETRY_BASE_MS * 2 ** attempt);
    }
  }

  function problemOf(answer: Answer): CallProblem {
    if (answer.status === 0 || answer.status >= 500) {
      return answer.code === 'media_unavailable' ? 'media-unavailable' : 'network';
    }
    if (answer.status === 429) return 'rate-limited';
    return (answer.code === undefined ? undefined : PROBLEMS[answer.code]) ?? 'failed';
  }

  const refused = (problem: CallProblem): CallResult => ({ ok: false, problem });

  /** A successful answer's call, applied; the result the caller gets. */
  function settle(answer: Answer): CallResult {
    const next = fromDto(answer.body?.call, answer.body?.serverTime, clock());
    if (next === undefined) return refused('failed');
    const h = apply(next);
    changed();
    const now = clock();
    if (h !== undefined) return { ok: true, call: view(h, now) };
    // The call ended with this answer: the view of what was last known.
    return {
      ok: true,
      call: current?.id === next.id && current.last !== undefined ? current.last : endedView(next),
    };
  }

  function endedView(next: Incoming): CallView {
    const h: Held = {
      id: next.id,
      version: next.version,
      kind: next.kind,
      state: next.state,
      outcome: next.outcome,
      startedBy: next.startedBy,
      own: next.own?.place ?? 0,
      order: 0,
      quiet: true,
    };
    if (next.conversationId !== undefined) h.conversationId = next.conversationId;
    return view(h, clock());
  }

  /** A request that takes or holds a seat on this device: start, meeting, accept, join. */
  async function seat(
    via: CallEntry,
    path: string,
    body: (requestId: string) => Json,
    attemptOf: () => { get(): string | undefined; set(id: string | undefined): void },
    callId?: string,
  ): Promise<CallResult> {
    if (!available()) return refused('unavailable');
    // Already in this call on this device: nothing to ask (a join would take the seat from itself).
    if (callId !== undefined && current?.id === callId && current.out === undefined) {
      const h = held.get(callId);
      if (h !== undefined) return { ok: true, call: view(h, clock()) };
    }
    // The device is in one call at a time, but it leaves the current one only once the new seat
    // is granted: a refused or lost request costs nothing.
    const previous = current !== null && current.out === undefined ? current : null;
    const slot = attemptOf();
    const requestId = slot.get() ?? newId();
    slot.set(requestId);
    const answer = await send('POST', path, body(requestId), REQUEST_RETRIES);
    if (disposed) return refused('unavailable');
    if (answer.status === 200 || answer.status === 201) {
      slot.set(undefined);
      const next = fromDto(answer.body?.call, answer.body?.serverTime, clock());
      if (next === undefined) return refused('failed');
      // The attached port serves the call held before (in it, or showing why it is out).
      const portOfAnother = current !== null && current.id !== next.id;
      if (previous !== null && current === previous && !gone(previous) && previous.id !== next.id) {
        // Another call: the previous one's media goes now, its leave is sent behind.
        release();
        current = null;
        void act('POST', callPath(previous.id, 'leave'));
      }
      if (portOfAnother) {
        // That port is the previous call's window: the new call's pair waits for its own window's
        // port (`PAIR_FRESH_MS` at most) instead of connecting a session about to be thrown away.
        port = null;
        placedPort = null;
      }
      current = { id: next.id, mine: requestId, via };
      const result = settle(answer);
      const media = answer.body?.media;
      if (isObject(media) && typeof media.url === 'string' && typeof media.token === 'string')
        place({ url: media.url, token: media.token });
      return result;
    }
    const problem = problemOf(answer);
    // A permanent refusal settles the attempt; a lost answer keeps its id for the next try.
    if (problem !== 'network') slot.set(undefined);
    if (callId !== undefined) {
      const h = held.get(callId);
      if (h !== undefined && problem !== 'network' && problem !== 'rate-limited') h.quiet = true;
      if (problem === 'ended' || problem === 'not-found') void read(callId);
      changed();
    }
    return refused(problem);
  }

  /** The seat-attempt slot of a held call (or of a call not held yet). */
  function slotFor(
    key: string,
  ): () => { get(): string | undefined; set(id: string | undefined): void } {
    return () => ({
      get: () => pendingSeats.get(key),
      set: (id) => {
        if (id === undefined) pendingSeats.delete(key);
        else pendingSeats.set(key, id);
      },
    });
  }

  const callPath = (callId: string, action?: string): string =>
    `/api/v1/calls/${encodeURIComponent(callId)}${action === undefined ? '' : `/${action}`}`;

  /** A request about a call that hands out no seat (decline, cancel, leave, end, host controls). */
  async function act(method: string, path: string, payload?: Json): Promise<CallResult> {
    if (!available()) return refused('unavailable');
    const answer = await send(method, path, payload, REQUEST_RETRIES);
    if (disposed) return refused('unavailable');
    if (answer.status === 200) return settle(answer);
    return refused(problemOf(answer));
  }

  async function read(callId: string): Promise<CallResult & { participants?: CallParticipant[] }> {
    if (!available()) return refused('unavailable');
    const id = callId.toLowerCase();
    const answer = await send('GET', callPath(id), undefined, REQUEST_RETRIES);
    if (answer.status === 200) {
      const result = settle(answer);
      const list = isObject(answer.body?.call) ? answer.body.call.participants : undefined;
      if (!result.ok || !Array.isArray(list)) return result;
      const participants: CallParticipant[] = [];
      for (const p of list) {
        if (!isObject(p) || typeof p.userId !== 'string') continue;
        const role =
          typeof p.role === 'string' && ROLES.includes(p.role)
            ? (p.role as CallRole)
            : 'participant';
        participants.push({
          userId: p.userId.toLowerCase(),
          state: PLACE_NAMES[indexOf(PLACES, p.state)] ?? 'none',
          role,
        });
      }
      return { ...result, participants };
    }
    if (answer.status === 404) {
      // The person can no longer see the call: it is over for them.
      unseen(id);
      changed();
    }
    return refused(problemOf(answer));
  }

  /** A 404: a link's meeting is over; a call of a conversation, only its members see. */
  function unseen(id: string): void {
    const h = held.get(id);
    if (current?.id === id && open(current))
      out(
        h?.kind !== DIRECT && (h ?? current.last)?.conversationId !== undefined
          ? 'not-member'
          : 'ended',
      );
    if (h !== undefined) forget(h);
  }

  async function leave(callId: string): Promise<CallResult> {
    const id = callId.toLowerCase();
    if (current?.id === id) {
      // The person's own action: the media goes at once and nothing is reported as "out".
      release();
      current = null;
      changed();
    }
    return act('POST', callPath(id, 'leave'));
  }

  // -------------------------------------------------------------------------------------------
  // Media (T6)
  // -------------------------------------------------------------------------------------------

  /** Hand a pair to the media library, or keep it (briefly) until the port is attached. */
  function place(media: CallMedia): void {
    if (current === null || current.out !== undefined) return;
    placedAt = media.url;
    needsPair = false;
    placedAfterGone = dropped;
    dropped = false;
    if (port === null) {
      waiting = media;
      waitingTimer.arm(PAIR_FRESH_MS, () => {
        // Too old to trust, and not kept: the attach asks for a fresh pair for the same seat.
        waiting = null;
        placedAt = undefined;
        needsPair = true;
      });
      return;
    }
    waiting = null;
    waitingTimer.clear();
    // A new connection: the old one's loss is over, and the library's events about the new one
    // start T6's rule again (the port owes no 'back' after a connect).
    signalLost = false;
    reconnecting = false;
    locateTimer.clear();
    placedPort = port;
    placedTime = clock();
    port.connect(media);
  }

  function release(): void {
    const placed = placedAt !== undefined && waiting === null;
    waiting = null;
    waitingTimer.clear();
    needsPair = false;
    dropped = false;
    doubt = false;
    placedAt = undefined;
    placedPort = null;
    quickGones = 0;
    locateFailures = 0;
    signalLost = false;
    reconnecting = false;
    locateTimer.clear();
    if (placed) port?.disconnect();
  }

  function out(reason: CallOutReason): void {
    if (current === null || !open(current)) return;
    const h = held.get(current.id);
    if (h !== undefined) current.last = view(h, clock());
    release();
    current.out = reason;
    if (current.last !== undefined) current.last = { ...current.last, here: false };
  }

  /** Read through a function: it changes across awaits. */
  const inDoubt = (): boolean => doubt;

  /** The entry still owes the port a pair, or waits on a connection that is not working. */
  const asking = (): boolean => signalLost || reconnecting || needsPair || dropped || doubt;

  /**
   * T6: ask where the call is; the same place waits, another place is connected to. P40 (a): after
   * the connection is gone the pair is handed over whatever its address.
   */
  async function locate(): Promise<void> {
    locateTimer.clear();
    const cur = current;
    if (cur === null || cur.out !== undefined || !asking() || !available()) return;
    locating = true;
    lastLocate = clock();
    changed();
    let problem: CallProblem | undefined;
    if (!doubt) {
      const answer = await send('POST', callPath(cur.id, 'locate'), { requestId: cur.mine }, 0);
      // The request crossed an await: the call may have been left, ended or moved meanwhile.
      if (current === cur && !gone(cur) && !disposed) {
        if (answer.status === 200) {
          settle(answer);
          const media = answer.body?.media;
          if (
            current === cur &&
            !gone(cur) &&
            !inDoubt() &&
            isObject(media) &&
            typeof media.url === 'string' &&
            typeof media.token === 'string' &&
            (dropped || media.url !== placedAt)
          ) {
            place({ url: media.url, token: media.token });
          }
        } else {
          problem = problemOf(answer);
          if (problem === 'removed') out('removed');
          else if (problem === 'ended') out('ended');
          else if (problem === 'not-found') unseen(cur.id);
          else if (problem === 'answered-elsewhere') {
            // `seat_moved`: another device holds the seat, or nobody does (P48).
            if (held.get(cur.id)?.kind === DIRECT) out('elsewhere');
            else doubt = true;
          }
        }
      }
    }
    // The read applies its answer: the call as it is says whether, and why, this device is out.
    if (current === cur && !gone(cur) && !disposed && inDoubt()) {
      const result = await read(cur.id);
      problem = result.ok ? undefined : result.problem;
    }
    locating = false;
    if (current !== cur || gone(cur) || disposed) {
      changed();
      // Another call meanwhile, whose own question waited for this one.
      if (inDoubt()) void locate();
      return;
    }
    // 503 (no media node now) and 429 are not the end: asked again, with backoff.
    locateFailures = problem === undefined ? 0 : locateFailures + 1;
    if (current === cur && !gone(cur) && asking())
      locateTimer.arm(nextLocateIn(), () => void locate());
    changed();
  }

  /** The seat may be gone: the call is read (the locate loop asks until an answer settles it). */
  function verify(): void {
    doubt = true;
    if (!locating) void locate();
  }

  /** T6's pace after an answer; after refusals in a row, the backoff (jittered: not in step). */
  function nextLocateIn(): number {
    if (locateFailures === 0) return LOCATE_REPEAT_MS;
    const wait = Math.min(LOCATE_REPEAT_MS * 2 ** (locateFailures - 1), LOCATE_BACKOFF_MAX_MS);
    return wait * (0.8 + random() * 0.4);
  }

  /**
   * P40 (a): the port's connection is gone while the seat may stay: the next pair is handed over
   * whatever its address. Asked at once, but not sooner than `GONE_RETRY_MS` after the previous
   * question (`LOCATE_REPEAT_MS` once joins keep failing); a question in flight places its answer.
   */
  function relocate(): void {
    if (current === null || current.out !== undefined) return;
    const now = clock();
    // A connection that goes soon after a pair handed over for a gone one: a join that failed.
    quickGones =
      placedAfterGone && placedPort !== null && now - placedTime < GONE_QUICK_MS
        ? quickGones + 1
        : 0;
    dropped = true;
    signalLost = false;
    reconnecting = false;
    // A question in flight places its answer; one waiting out a backoff keeps its time.
    if (locating || (locateFailures > 0 && locateTimer.armed)) return;
    const gap = quickGones >= GONE_QUICK_LIMIT ? LOCATE_REPEAT_MS : GONE_RETRY_MS;
    const wait = lastLocate === undefined ? 0 : lastLocate + gap - now;
    if (wait <= 0) void locate();
    else locateTimer.arm(wait, () => void locate());
  }

  function mediaSignal(signal: CallMediaSignal): void {
    if (disposed || current === null || current.out !== undefined) return;
    switch (signal) {
      case 'lost':
        if (!signalLost) {
          signalLost = true;
          if (!locateTimer.armed && !locating)
            locateTimer.arm(LOCATE_AFTER_MS, () => void locate());
        }
        break;
      case 'reconnecting':
        reconnecting = true;
        if (!locating) void locate();
        break;
      case 'back':
        signalLost = false;
        reconnecting = false;
        // A pair still owed (a connection gone, a port without one) is asked for regardless.
        if (!asking()) locateTimer.clear();
        break;
      case 'gone':
        relocate();
        break;
      case 'closed': {
        // T1 (e): the media is the second witness; the call is read. A read that still shows this
        // device's seat means the connection went without the seat: it is taken as gone.
        const cur = current;
        void read(cur.id).then(() => {
          const h = held.get(cur.id);
          if (current === cur && !gone(cur) && h?.own === P_JOINED && h.seat === cur.mine) {
            relocate();
            changed();
          }
        });
        break;
      }
    }
    changed();
  }

  // -------------------------------------------------------------------------------------------
  // The end
  // -------------------------------------------------------------------------------------------

  function shutdown(): void {
    if (disposed) return;
    if (current !== null && current.out === undefined) out('signed-out');
    disposed = true;
    for (const off of offs) off();
    readTimer.clear();
    ringTimer.clear();
    locateTimer.clear();
    waitingTimer.clear();
    waiting = null;
    for (const done of [...waits]) done();
    for (const h of [...held.values()]) forget(h);
    changed();
  }

  const client: CallsClient = {
    on: (event, listener) => events.on(event, listener),
    once: (event, listener) => events.once(event, listener),
    off: (event, listener) => {
      events.off(event, listener);
    },
    listenerCount: (event) => events.listenerCount(event),
    getState,
    subscribe: (listener) => events.on('changed', listener),

    start(conversationId, mode, extra) {
      const c = conversationId.toLowerCase();
      return seat(
        mode,
        `/api/v1/conversations/${encodeURIComponent(c)}/calls`,
        (requestId) => ({ requestId, mode, ...(extra?.webinar === true ? { webinar: true } : {}) }),
        slotFor(`start|${c}|${mode}`),
      );
    },
    createMeeting(extra) {
      return seat(
        'meeting',
        '/api/v1/meetings',
        (requestId) => ({
          requestId,
          ...(extra?.title === undefined ? {} : { title: extra.title }),
          ...(extra?.webinar === true ? { webinar: true } : {}),
        }),
        slotFor('meeting'),
      );
    },
    accept(callId) {
      const id = callId.toLowerCase();
      return seat(
        'answer',
        callPath(id, 'accept'),
        (requestId) => ({ requestId }),
        slotFor(`seat|${id}`),
        id,
      );
    },
    join(callId, extra) {
      const id = callId.toLowerCase();
      return seat(
        'join',
        callPath(id, 'join'),
        (requestId) => ({
          requestId,
          ...(extra?.secret === undefined ? {} : { secret: extra.secret }),
        }),
        slotFor(`seat|${id}`),
        id,
      );
    },
    decline(callId) {
      const id = callId.toLowerCase();
      const h = held.get(id);
      if (h !== undefined && !h.quiet) {
        h.quiet = true; // this device stops at once
        changed();
      }
      return act('POST', callPath(id, 'decline'));
    },
    cancel(callId) {
      const id = callId.toLowerCase();
      if (current?.id === id) {
        // The caller's own action: like a leave, nothing is reported as "out".
        release();
        current = null;
        changed();
      }
      return act('POST', callPath(id, 'cancel'));
    },
    leave,
    end(callId) {
      const id = callId.toLowerCase();
      if (current?.id === id) {
        release();
        current = null;
        changed();
      }
      return act('POST', callPath(id, 'end'));
    },
    read,
    refresh,
    mute(callId, user) {
      return act(
        'POST',
        `${callPath(callId.toLowerCase(), 'participants')}/${encodeURIComponent(user)}/mute`,
      );
    },
    remove(callId, user) {
      return act(
        'DELETE',
        `${callPath(callId.toLowerCase(), 'participants')}/${encodeURIComponent(user)}`,
      );
    },
    setCohost(callId, user, cohost) {
      return act(
        'PUT',
        `${callPath(callId.toLowerCase(), 'participants')}/${encodeURIComponent(user)}/cohost`,
        {
          cohost,
        },
      );
    },

    attachMedia(next) {
      port = next;
      if (waiting !== null) {
        const pair = waiting;
        waiting = null;
        place(pair);
      } else if (
        placedPort !== null &&
        placedPort !== next &&
        current !== null &&
        current.out === undefined
      ) {
        // The pair went to an earlier port (a window mounted again, or the previous call's window
        // that was still attached when a new seat was granted): this one gets a fresh pair.
        placedPort = null;
        relocate();
        changed();
      } else if (needsPair && current !== null && current.out === undefined && !locating) {
        // The pair was dropped unused: ask for a fresh one for the same seat, until one arrives.
        void locate();
      }
      return () => {
        if (port === next) port = null;
      };
    },
    mediaSignal,
    dismiss() {
      if (current?.out === undefined) return;
      current = null;
      changed();
    },
    async dispose(extra) {
      if (disposed) return;
      const cur = current;
      if (extra?.leave === true && cur !== null && cur.out === undefined && available()) {
        release();
        current = null;
        await Promise.race([
          send('POST', callPath(cur.id, 'leave'), undefined, 0),
          sleep(LEAVE_WAIT_MS),
        ]);
      }
      shutdown();
    },
  };

  // Created after the connection opened (the entry is loaded lazily): that Welcome counts.
  const welcome = chat.ws.state === 'open' ? chat.ws.welcome : null;
  if (welcome !== null) onWelcome(welcome);
  return client;
}
