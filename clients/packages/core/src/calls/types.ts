import type { HttpFetch } from '../auth/http.js';
import type { Logger } from '../logger.js';
import type { ChatClient } from '../sync/chat.js';
import type { TimerHost } from '../time.js';

/**
 * The public shapes of `@yanki/core/calls` (docs/client-core.md "Aramalar (M5)"). Everything an
 * interface needs to draw a call is here, already decided: whether it rings, whether the ring is
 * silent, whether this device holds the seat, what the person may do. An interface never times a
 * ring, never compares versions and never decides a call is over by itself.
 */

/** `CallKind` as an interface draws it; `unknown` is a later level's kind (never rings). */
export type CallKindName = 'direct' | 'group' | 'meeting' | 'unknown';
/** `CallState`; `unknown` is a later level's state (never rings). */
export type CallStateName = 'ringing' | 'active' | 'ended' | 'unknown';
/** `CallOutcome`, once the call ended. */
export type CallOutcomeName = 'completed' | 'missed' | 'declined' | 'cancelled' | 'failed';
/** The person's own place in the call (their participant row); `none`: no row. */
export type CallPlace = 'none' | 'ringing' | 'joined' | 'left' | 'declined' | 'missed' | 'removed';
/** A participant's role (`CallRoleDto`). */
export type CallRole = 'participant' | 'host' | 'cohost' | 'viewer';

/** One call as an interface draws it. */
export interface CallView {
  readonly id: string;
  /** Absent for a meeting opened by a link. */
  readonly conversationId?: string;
  readonly kind: CallKindName;
  readonly state: CallStateName;
  /** Only once the call ended. */
  readonly outcome?: CallOutcomeName;
  /** The caller, or the meeting's creator (resolve the name from the directory). */
  readonly startedBy: string;
  readonly startedByMe: boolean;
  /** The person's own place. */
  readonly me: CallPlace;
  readonly role?: CallRole;
  /**
   * It rings for this person now: ring (sound or, when {@link silent}, only visually). Turns false
   * by itself when the server's time has passed, when another device answers, when the person
   * declines, when the call ends.
   */
  readonly ringing: boolean;
  /** The person is in another live call (K8): show the ring without sound. */
  readonly silent: boolean;
  /** This device holds the person's seat. */
  readonly here: boolean;
  /** The person's seat is held by another of their devices ("continued on another device"). */
  readonly elsewhere: boolean;
  /** "Join" (or "answer" while it rings, "bring it here" when {@link elsewhere}) is possible. */
  readonly canJoin: boolean;
  /** The caller may cancel: it still rings and nobody answered. */
  readonly canCancel: boolean;
  /** The person may end it for everyone (a 1:1 caller; a meeting's host or cohost). */
  readonly canEnd: boolean;
  readonly webinar: boolean;
  /** A link meeting's title. */
  readonly title?: string;
  /** A link meeting's secret, only for a person inside it (build the link from it). */
  readonly secret?: string;
  /** RFC 3339; known once the call was read over HTTP (a hint does not carry it). */
  readonly startedAt?: string;
  /** RFC 3339; when it became active, once read over HTTP. */
  readonly answeredAt?: string;
}

/** Why this device is out of the call it was in (until {@link CallsClient.dismiss}). */
export type CallOutReason =
  /** The call ended. */
  | 'ended'
  /**
   * The server ended the seat because its media was away too long; the call goes on. Joining again
   * is the person's own act (`join`); if the call ends, or the person joins on another device,
   * before the note is dismissed, the reason changes to that.
   */
  | 'dropped'
  /** The person is no longer a member of the call's conversation. */
  | 'not-member'
  /** Another device of the person took the seat ("continued on another device"). */
  | 'elsewhere'
  /** A host removed the person. */
  | 'removed'
  /** The session ended (sign-out, revocation, expiry) or the connection was closed for good. */
  | 'signed-out';

/**
 * How this device took its seat in the call: `ring` (the person started it with "call"), `answer`
 * (the person answered its ring), `join` (a live call joined, or the seat brought here from another
 * device), `meeting` (a meeting started or opened). A call that rang (`ring`, `answer`) connects at
 * once; the check before joining is for the others (docs/m5-plan.md P40 c).
 */
export type CallEntry = 'ring' | 'answer' | 'join' | 'meeting';

/** The call this device is in. */
export interface CurrentCall {
  readonly call: CallView;
  readonly via: CallEntry;
  /** Set once this device is out of it; the media has been released. */
  readonly out?: CallOutReason;
  /** The media is being re-placed (T6): show "reconnecting". */
  readonly locating: boolean;
  /**
   * When the call began (its `answeredAt`, else its `startedAt`) on the entry's monotonic clock
   * ({@link CallsClientOptions.clock}: `performance.now()` by default), worked out from the server's
   * own time in each answer, so the device's wall clock plays no part: the call's length is
   * `clock() - beganAt`. Absent until the call was read over HTTP (a hint does not carry it).
   */
  readonly beganAt?: number;
}

/** The limits of `Welcome` (docs/protocol.md "Sınırlar (M5)"). */
export interface CallLimits {
  readonly ringSeconds: number;
  readonly ringMaxMembers: number;
  readonly maxCallParticipants: number;
}

/** One consistent picture of the person's calls. */
export interface CallsState {
  /**
   * The node speaks level 5 and has media (`callsEnabled`): offer call buttons. While `false` no
   * call request is sent and nothing rings.
   */
  readonly available: boolean;
  readonly limits?: CallLimits;
  /** Every live call held: the person's own and the live calls of their conversations (T11). */
  readonly calls: readonly CallView[];
  /** The calls ringing for the person now, oldest first. */
  readonly ringing: readonly CallView[];
  /** The call this device is in, or was in until {@link CallsClient.dismiss}. */
  readonly current: CurrentCall | null;
}

/**
 * Why a request did not do what was asked. Never thrown: every request resolves with a
 * {@link CallResult}.
 */
export type CallProblem =
  /** Not on this node: below level 5, no media configured, or the client is disposed. Not sent. */
  | 'unavailable'
  /** No such call or conversation for this person (a 404 never says which). */
  | 'not-found'
  /** Not allowed (not the caller, not a host, an archived conversation). */
  | 'forbidden'
  /** The call ended meanwhile (`call_ended`). */
  | 'ended'
  /** Another device of the person holds the seat (`seat_moved`): "answered elsewhere". */
  | 'answered-elsewhere'
  /** A host removed the person (`call_removed`). */
  | 'removed'
  /** No free seat (`call_full`); the person may try again. */
  | 'full'
  /** No healthy media node now (`media_unavailable`): calls are out, chat goes on. */
  | 'media-unavailable'
  /** This conversation cannot be rung (`ring_not_allowed`): offer a meeting. */
  | 'ring-not-allowed'
  /** Too many calls or requests (`429`). */
  | 'rate-limited'
  /** No answer after the retries (the same request id is used again on the next try). */
  | 'network'
  /** Anything else (a malformed request, a server fault). */
  | 'failed';

export type CallResult =
  | { readonly ok: true; readonly call: CallView }
  | { readonly ok: false; readonly problem: CallProblem };

/**
 * Where and with what the media library connects: handed over at once (held at most 20 s while no
 * port is attached), never stored, never logged.
 */
export interface CallMedia {
  readonly url: string;
  readonly token: string;
}

/**
 * The narrow port between this entry and the media library (wrapped by the web's media chunk).
 * The entry calls `connect` with every new address and token (a seat taken, a room moved, a
 * connection gone) and `disconnect` when this device leaves the call (left, ended, removed,
 * continued elsewhere, signed out). It tells the entry what the library reports through
 * {@link CallsClient.mediaSignal}. A port attached while a pair is in place on another port gets a
 * fresh pair (the earlier port's connection went with it).
 */
export interface CallMediaPort {
  connect(media: CallMedia): void;
  disconnect(): void;
}

/**
 * What the media library reports (T6, T1 e, P40 a):
 * - `lost`: the signal connection dropped and the library is trying (its "signal reconnecting"):
 *   after two seconds the entry asks where the call is; the same address is waited on;
 * - `back`: the signal connection works again (reconnected). Not owed after a `connect`: handing
 *   over a new pair ends the locating, and the new connection's own events start the rule again;
 * - `reconnecting`: the library itself began a full reconnect: the entry asks at once;
 * - `gone`: this connection is over and the library will not try again, while the seat's fate is
 *   open (the server dropped it: removed from the room, room deleted, server shutting down; the
 *   join was refused or timed out; the library gave up). The entry asks where the call is and
 *   hands over the next pair it gets whatever its address (one pair per report), asking again at
 *   its usual pace until a pair is placed or the call says the person is out;
 * - `closed`: this device is out (another device took the seat): the entry reads the call (if the
 *   read still shows this device's seat, it is taken as `gone`).
 */
export type CallMediaSignal = 'lost' | 'back' | 'reconnecting' | 'gone' | 'closed';

export interface CallsClientEvents extends Record<string, unknown[]> {
  /** The state changed: read {@link CallsClient.getState}. */
  changed: [];
  /** The person's own row ended missed (P13): a missed call for them (one event per call). */
  missed: [call: CallView];
}

/** Options of {@link createCallsClient}. */
export interface CallsClientOptions {
  /**
   * The chat client: its connection (frames, `Welcome`, `ResyncRequired`), its session end, and its
   * store's effective feature level (calls are available only while it is at least 5).
   */
  chat: Pick<ChatClient, 'ws' | 'on' | 'store'>;
  /** HTTP origin of the API, as `ChatClientOptions.baseUrl`. */
  baseUrl: string;
  fetch: HttpFetch;
  /** `''` for a cookie session. */
  getToken: () => Promise<string>;
  credentials?: 'include' | 'omit';
  /** Timers; default the platform's. */
  timers?: TimerHost;
  /**
   * A monotonic clock in milliseconds (ring deadlines are counted on it, never on the wall clock).
   * Default `performance.now()` whenever the platform has it, whatever `timers` is; `timers.now()`
   * only where it does not.
   */
  clock?: () => number;
  random?: () => number;
  logger?: Logger;
}
