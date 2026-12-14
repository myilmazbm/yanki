// The desktop shell's bridge, loaded only inside the shell (desktop.ts decides; a browser never fetches this
// chunk). The shell grants the bridge to the origin it pinned (T1 (a)) after the page loaded: until its ready event
// every call here is refused and nothing is sent.
import { DESKTOP_PRESENCE_EVENT } from './desktop.ts';

interface Bridge {
  invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown>;
  transformCallback(callback: (event: { payload?: unknown }) => void): number;
}

/** The shell dispatches this once it confirmed the origin and granted the bridge. */
const READY_EVENT = 'yanki-desktop-ready';
/** The only paths the shell asks the page to open (a notice was clicked, a `yanki://` link was opened). */
const APP_PATH = /^\/(chat|teams)\/(\w{8}(-\w{4}){3}-\w{12})(\?seq=\d+)?$/;

/**
 * How often the page's work in hand is looked at besides its changes (the updater looks at the shell's copy once a
 * minute): the backstop for work the client's store does not show (files handed over and not yet sent).
 */
const PENDING_CHECK_MS = 5_000;

let active = false;
let unread = 0;
let openPath: (path: string) => void = () => undefined;
let onActive: () => void = () => undefined;
let pendingOf: () => boolean = () => false;
/** The shell's word: the person can see and use the window (`undefined` until it answered). */
let looked: boolean | undefined;
/** The number of the word applied last: the event and a command's answer can overtake each other. */
let lookedSeq = -1;
let reported: boolean | undefined;
/** What the shell said it can do in its hello (bridge version; 1 is an M4 shell, 2 has the ring). */
let version = 0;
let screenShare = false;
/** This device is in a call (desktopCall.ts): work in hand for the updater, like an upload. */
let inCall = false;
/**
 * How long a lazy part waits for the hello inside the shell before it treats the page as having no shell (desktopCall.ts):
 * the shell grants the bridge after the page loaded, and a ring asked for before that must not be rung by a hidden page
 * when the shell could ring it. Bounded, because a page on an origin the shell did not pin is never granted.
 */
const READY_WAIT_MS = 5_000;
let readyNow: () => void = () => undefined;
const helloDone = new Promise<void>((resolve) => {
  readyNow = resolve;
});
let readyBounded: Promise<void> | undefined;

/** Applies the shell's word `{ active, seq }` unless an older one than the last applied. */
function setPresence(word: unknown): void {
  const { active: value, seq } = (word ?? {}) as { active?: unknown; seq?: unknown };
  if (typeof value !== 'boolean' || typeof seq !== 'number' || seq < lookedSeq) return;
  lookedSeq = seq;
  if (value === looked) return;
  looked = value;
  dispatchEvent(new Event(DESKTOP_PRESENCE_EVENT));
}

/** Tells the shell whether the page has work in hand (`force`: also when unchanged); its answer is the presence. */
function reportPending(force = false): void {
  if (!active) return;
  const now = pendingOf() || inCall;
  if (!force && now === reported) return;
  reported = now;
  bridge()
    ?.invoke('desktop_set_pending', { pending: now })
    .then(setPresence)
    .catch(() => undefined);
}

let pendingQueued = false;

/** The page's work in hand may have changed: looked at once the current task ends (several changes, one look). */
export function pendingChanged(): void {
  if (!active || pendingQueued) return;
  pendingQueued = true;
  queueMicrotask(() => {
    pendingQueued = false;
    reportPending();
  });
}

function bridge(): Bridge | undefined {
  return (window as unknown as { __TAURI_INTERNALS__?: Bridge }).__TAURI_INTERNALS__;
}

function call(cmd: string, args?: Record<string, unknown>): void {
  if (active)
    bridge()
      ?.invoke(cmd, args)
      .catch(() => undefined);
}

async function hello(): Promise<void> {
  const shell = bridge();
  if (shell === undefined || active) return;
  let hello: unknown;
  try {
    hello = await shell.invoke('desktop_hello');
  } catch {
    // Not granted (yet): the shell dispatches its ready event once it is.
    return;
  }
  active = true;
  const said = (hello ?? {}) as { version?: unknown; screenShare?: unknown };
  version = typeof said.version === 'number' ? said.version : 1;
  screenShare = said.screenShare === true;
  readyNow();
  setPresence(hello);
  const handler = shell.transformCallback((event) => {
    const path = (event.payload as { path?: unknown } | undefined)?.path;
    if (typeof path === 'string' && APP_PATH.test(path)) openPath(path);
  });
  shell
    .invoke('plugin:event|listen', { event: 'desktop://open', target: { kind: 'Any' }, handler })
    .catch(() => undefined);
  // Whether the person sees the window: every change, and once more when the listener is in place (a change between
  // the hello and the listener would be missed otherwise); the answer to the pending report carries it.
  const presenceHandler = shell.transformCallback((event) => {
    setPresence(event.payload);
  });
  shell
    .invoke('plugin:event|listen', {
      event: 'desktop://presence',
      target: { kind: 'Any' },
      handler: presenceHandler,
    })
    .then(() => {
      reportPending(true);
    })
    .catch(() => undefined);
  setInterval(reportPending, PENDING_CHECK_MS);
  document.addEventListener('visibilitychange', () => {
    reportPending();
  });
  call('desktop_set_unread', { count: unread });
  watchUpdates(shell);
  onActive();
}

/**
 * The updater's state (T5): read once, then followed through the shell's event. The note's own chunk is loaded only
 * when there is something to show. The page never asks the shell to look here: the shell looks on its own schedule.
 */
function watchUpdates(shell: Bridge): void {
  const show = (status: unknown) => {
    if (!isUpdateStatus(status)) return;
    // Nothing to show and nothing shown yet: the note's chunk is not fetched.
    if (!noteLoaded && !SHOWN_UPDATE_STATES.has(status.state)) return;
    noteLoaded = true;
    void import('./update/DesktopUpdate.tsx').then((m) => {
      m.showDesktopUpdate(status);
    });
  };
  const handler = shell.transformCallback((event) => {
    show(event.payload);
  });
  shell
    .invoke('plugin:event|listen', { event: 'desktop://update', target: { kind: 'Any' }, handler })
    .catch(() => undefined);
  shell
    .invoke('desktop_update_status')
    .then(show)
    .catch(() => undefined);
}

const SHOWN_UPDATE_STATES = new Set([
  'available',
  'downloading',
  'ready',
  'restarting',
  'updated',
  'failed',
]);
let noteLoaded = false;

interface UpdateStatusShape {
  state: string;
  currentVersion: string;
  version?: string;
}

function isUpdateStatus(value: unknown): value is UpdateStatusShape {
  if (typeof value !== 'object' || value === null) return false;
  const v = value as Record<string, unknown>;
  return (
    typeof v.state === 'string' &&
    typeof v.currentVersion === 'string' &&
    (v.version === undefined || typeof v.version === 'string')
  );
}

/** A link that would open a new window goes to the system's browser instead (the shell opens no second window). */
function onClick(event: MouseEvent): void {
  if (!active || event.defaultPrevented || event.button !== 0) return;
  const target = event.target;
  const link = target instanceof Element ? target.closest('a[target="_blank"]') : null;
  if (!(link instanceof HTMLAnchorElement) || !/^(https?|mailto):/i.test(link.href)) return;
  event.preventDefault();
  call('desktop_open_external', { url: link.href });
}

/**
 * Starts using the bridge: `open` follows a path the shell asks for, `count` is the page's counter so far, `ready`
 * runs once the bridge answers, `pending` says whether the page has work in hand (the updater's restart waits).
 */
export function start(
  open: (path: string) => void,
  count: number,
  ready: () => void,
  pending: () => boolean,
): void {
  openPath = open;
  unread = count;
  onActive = ready;
  pendingOf = pending;
  addEventListener(READY_EVENT, () => void hello());
  document.addEventListener('click', onClick, true);
  void hello();
}

export function isActive(): boolean {
  return active;
}

/** The shell's word on whether the person can see and use the window; `undefined` until it gave one. */
export function presence(): boolean | undefined {
  return looked;
}

/** Shows a native notification; `false` when there is no bridge (the caller uses the browser's). */
export function notify(tag: string, title: string, body: string, conversationId?: string): boolean {
  if (!active) return false;
  call('desktop_notify', { notice: { tag, title, body, conversationId } });
  return true;
}

export function clearNotifications(): void {
  call('desktop_clear_notifications');
}

/** The number the page title shows, for the tray counter and the taskbar mark. */
export function setUnread(count: number): void {
  unread = count;
  call('desktop_set_unread', { count });
}

/** What the shell can do, once its bridge answered (`undefined` before, or outside the shell). */
export function shellInfo(): { version: number; screenShare: boolean } | undefined {
  return active ? { version, screenShare } : undefined;
}

/**
 * Resolves once the bridge answered its hello, at once outside the shell (no Tauri internals), and at the latest
 * `READY_WAIT_MS` after the first wait inside a shell that never grants the bridge (`shellInfo` stays `undefined` then).
 */
export function whenReady(): Promise<void> {
  if (active || bridge() === undefined) return Promise.resolve();
  readyBounded ??= Promise.race([
    helloDone,
    new Promise<void>((resolve) => {
      setTimeout(resolve, READY_WAIT_MS);
    }),
  ]);
  return readyBounded;
}

/** A command of the bridge's; refused before the grant (and outside the shell). */
export function invokeShell(cmd: string, args?: Record<string, unknown>): Promise<unknown> {
  const shell = bridge();
  if (!active || shell === undefined) return Promise.reject(new Error('no desktop bridge'));
  return shell.invoke(cmd, args);
}

/** Listens to one of the shell's events; resolves once the listener is in place. */
export function listenShell(event: string, listener: (payload: unknown) => void): Promise<void> {
  const shell = bridge();
  if (!active || shell === undefined) return Promise.reject(new Error('no desktop bridge'));
  const handler = shell.transformCallback((e) => {
    listener(e.payload);
  });
  return shell
    .invoke('plugin:event|listen', { event, target: { kind: 'Any' }, handler })
    .then(() => undefined);
}

/**
 * The call counts as work in hand (the updater's restart waits, also in an M4 shell): told at once, or with the first
 * report after the hello when the bridge has not answered yet.
 */
export function setInCall(value: boolean): void {
  inCall = value;
  pendingChanged();
}
