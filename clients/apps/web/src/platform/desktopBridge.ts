// The desktop shell's bridge, loaded only inside the shell (desktop.ts decides; a browser never fetches this
// chunk). The shell grants the bridge to the origin it pinned (T1 (a)) after the page loaded: until its ready event
// every call here is refused and nothing is sent.
interface Bridge {
  invoke(cmd: string, args?: Record<string, unknown>): Promise<unknown>;
  transformCallback(callback: (event: { payload?: unknown }) => void): number;
}

/** The shell dispatches this once it confirmed the origin and granted the bridge. */
const READY_EVENT = 'yanki-desktop-ready';
/** The only paths the shell asks the page to open (a notice was clicked, a `yanki://` link was opened). */
const APP_PATH = /^\/(chat|teams)\/(\w{8}(-\w{4}){3}-\w{12})(\?seq=\d+)?$/;

let active = false;
let unread = 0;
let openPath: (path: string) => void = () => undefined;
let onActive: () => void = () => undefined;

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
  try {
    await shell.invoke('desktop_hello');
  } catch {
    // Not granted (yet): the shell dispatches its ready event once it is.
    return;
  }
  active = true;
  const handler = shell.transformCallback((event) => {
    const path = (event.payload as { path?: unknown } | undefined)?.path;
    if (typeof path === 'string' && APP_PATH.test(path)) openPath(path);
  });
  shell
    .invoke('plugin:event|listen', { event: 'desktop://open', target: { kind: 'Any' }, handler })
    .catch(() => undefined);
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
 * runs once the bridge answers.
 */
export function start(open: (path: string) => void, count: number, ready: () => void): void {
  openPath = open;
  unread = count;
  onActive = ready;
  addEventListener(READY_EVENT, () => void hello());
  document.addEventListener('click', onClick, true);
  void hello();
}

export function isActive(): boolean {
  return active;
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
