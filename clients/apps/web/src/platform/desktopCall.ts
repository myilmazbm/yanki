// A call and the desktop shell (bridge version 2; docs/m5-plan.md K7, T14; clients/apps/desktop/README.md, "Arama").
// For lazy parts only (the incoming-call box, the call screen): nothing of the first load imports this module, so its
// code and the bridge's chunk stay out of the first load. Inside the shell every function first waits for the bridge's
// hello (bounded: desktopBridge.ts, `whenReady`), so a ring asked for during start-up or right after a reload is still
// decided by the shell; in a browser every function answers "the page rings" / "no shell" at once and never throws.
import { invokeShell, listenShell, setInCall, shellInfo, whenReady } from './desktopBridge.ts';

/** What the shell can do; `null` without a shell (a browser) or before its bridge answered. */
export interface DesktopShell {
  /** The bridge's version: 1 is an M4 shell (no ring, no call), 2 has both. */
  readonly version: number;
  /** The shell rings (`desktopRing` can answer "shell"). */
  readonly ring: boolean;
  /**
   * Screen sharing can be offered: false in a shell whose WebView2 runtime is too old for the shell to keep a capture to
   * the page (and in an M4 shell, which does not say). Without a shell the browser's own support decides.
   */
  readonly screenShare: boolean;
}

export function desktopShell(): DesktopShell | null {
  const info = shellInfo();
  if (info === undefined) return null;
  const v2 = info.version >= 2;
  return { version: info.version, ring: v2, screenShare: v2 && info.screenShare };
}

/** One ring, with every text in the person's language: the shell shows these and adds none of its own. */
export interface DesktopRingRequest {
  readonly callId: string;
  /** The first line (who calls). */
  readonly title: string;
  /** The second line (audio or video call); may be empty. */
  readonly body: string;
  /** The buttons' labels. */
  readonly answer: string;
  readonly decline: string;
  readonly video: boolean;
  /** What is left of the ring by the server's deadline (ms). Windows takes the notification away a little after it. */
  readonly remainingMs: number;
}

/** Who rings this call: the shell's notification, or the page itself (its box and sound). */
export type DesktopRingOwner = 'shell' | 'page';

export interface DesktopRingAnswer {
  readonly owner: DesktopRingOwner;
  /**
   * Why: `no-shell` (a browser, or a shell whose bridge did not answer in time), `version-1` (an M4 shell), `error`
   * (the command failed), or the shell's own: `active` (the window is in front), `raised`, `repeat` (this call is known:
   * `shell` only while its notification still rings; `page` once it was not shown, dismissed or pressed, which the page
   * was told by `onDesktopCall`), `failed` and `disabled-*` (Windows will not show it), `busy`.
   */
  readonly reason: string;
}

const PAGE = (reason: string): DesktopRingAnswer => ({ owner: 'page', reason });

/**
 * The ring commands of one call reach the shell in the order the page gave them: an end asked for while its ring still
 * waits for the bridge (or for the shell's answer) is sent after that ring, never before it (a notification would ring on
 * with nobody to end it).
 */
const queues = new Map<string, Promise<unknown>>();

function inOrder<T>(callId: string, op: () => Promise<T>): Promise<T> {
  const next = (queues.get(callId) ?? Promise.resolve()).then(op, op);
  const tail = next.catch(() => undefined);
  queues.set(callId, tail);
  void tail.then(() => {
    if (queues.get(callId) === tail) queues.delete(callId);
  });
  return next;
}

/**
 * Asks the shell to ring `request.callId` and says who rings: exactly one of the two, for the whole ring. With
 * `shell`, the page plays no sound of its own (it may show its box silently); with `page`, it rings as in a browser.
 * Call once per ring: a repeat rings nothing more and answers who rings now (`reason: 'repeat'`). The page keeps the
 * ring's time and ends it with `desktopRingEnd`; the shell never times a ring.
 */
export function desktopRing(request: DesktopRingRequest): Promise<DesktopRingAnswer> {
  return inOrder(request.callId, async () => {
    await whenReady();
    const shell = desktopShell();
    if (shell === null) return PAGE('no-shell');
    if (!shell.ring) return PAGE('version-1');
    try {
      // The listener first: an event of this ring cannot come before it is in place.
      await ensureListening();
      const answer = (await invokeShell('desktop_ring', { ring: { ...request } })) as {
        owner?: unknown;
        reason?: unknown;
      } | null;
      const owner = answer?.owner === 'shell' ? 'shell' : 'page';
      return { owner, reason: typeof answer?.reason === 'string' ? answer.reason : 'error' };
    } catch {
      return PAGE('error');
    }
  });
}

export type DesktopRingEndReason =
  'answered' | 'answered-elsewhere' | 'declined' | 'cancelled' | 'timeout' | 'ended';

/** Ends a ring (also one the page rang: harmless); the shell withdraws its notification. */
export function desktopRingEnd(callId: string, reason: DesktopRingEndReason): void {
  void inOrder(callId, async () => {
    await whenReady();
    if (desktopShell()?.ring !== true) return;
    await invokeShell('desktop_ring_end', { callId, reason }).catch(() => undefined);
  });
}

/**
 * What the shell tells the page about a call: `answer` / `open` (the person pressed Answer or the notification's body;
 * the window is coming up), `decline`, `dismissed` (`reason`: `user`: the person closed it; `timeout`, `hidden`,
 * `other`: the notification no longer rings and the shell does not ring the call again; whether the page then rings is
 * not this module's to say, and `user` is the person's own act), `not-shown` (Windows did not show it: the page rings
 * from now on), `leave` (`reason`: `quit`, `session-end`: the application ends in a moment; leave the call).
 */
export interface DesktopCallEvent {
  readonly callId: string;
  readonly action: 'answer' | 'open' | 'decline' | 'dismissed' | 'not-shown' | 'leave';
  readonly reason?: string;
}

const ACTIONS = new Set(['answer', 'open', 'decline', 'dismissed', 'not-shown', 'leave']);
const listeners = new Set<(event: DesktopCallEvent) => void>();
let listening: Promise<void> | undefined;

function ensureListening(): Promise<void> {
  listening ??= listenShell('desktop://call', (payload) => {
    const p = (payload ?? {}) as Record<string, unknown>;
    if (typeof p.callId !== 'string' || typeof p.action !== 'string' || !ACTIONS.has(p.action))
      return;
    const event = {
      callId: p.callId,
      action: p.action as DesktopCallEvent['action'],
      ...(typeof p.reason === 'string' ? { reason: p.reason } : {}),
    };
    for (const listener of listeners) listener(event);
  }).catch(() => {
    listening = undefined;
  });
  return listening;
}

/** Follows the shell's call events; returns the unsubscribe. Nothing ever comes without a shell of version 2. */
export function onDesktopCall(listener: (event: DesktopCallEvent) => void): () => void {
  listeners.add(listener);
  if (desktopShell()?.ring === true) void ensureListening();
  return () => {
    listeners.delete(listener);
  };
}

let wantedCall: string | null = null;
/** What the shell was last told (`null` is also its state at start). */
let sentCall: string | null = null;
let inCallSent: Promise<void> = Promise.resolve();

/**
 * The call this device is in (`null`: none), on joining and on leaving. The updater's restart waits while there is one
 * (through the page's "work in hand", so an M4 shell waits too); with a shell of version 2 the tray's Quit asks first,
 * and every way out sends `leave` before the application ends. Before the bridge answered the value is kept and sent
 * once it did; only the latest value is sent, in order.
 */
export function desktopSetInCall(callId: string | null): void {
  if (!('__TAURI_INTERNALS__' in window)) return;
  setInCall(callId !== null);
  wantedCall = callId;
  inCallSent = inCallSent.then(async () => {
    await whenReady();
    const value = wantedCall;
    if (desktopShell()?.ring !== true || value === sentCall) return;
    if (value !== null) void ensureListening();
    try {
      await invokeShell('desktop_set_in_call', { callId: value });
      sentCall = value;
    } catch {
      // The shell refused it (not granted): nothing to do; the next change tries again.
    }
  });
}
