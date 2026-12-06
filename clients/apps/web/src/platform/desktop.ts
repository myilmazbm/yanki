// The desktop shell's bridge (clients/apps/desktop, docs/m4-plan.md T7): native notifications, the tray counter
// and taskbar mark, and external links in the system's browser. This part is in the first load and only decides:
// inside the shell (Tauri's internals are present) it loads desktopBridge.ts; in a browser every function here does
// nothing and the application behaves exactly as in a browser tab.
import type * as Bridge from './desktopBridge.ts';

/** Dispatched on `window` when the bridge becomes usable (the notification permission is read again). */
export const DESKTOP_EVENT = 'yanki:desktop';
/** Dispatched on `window` when the shell's word on whether the person sees the window changes. */
export const DESKTOP_PRESENCE_EVENT = 'yanki:desktop-presence';

let bridge: typeof Bridge | undefined;
let loading = false;
let unread = 0;
let pending: () => boolean = () => false;

/** Starts the bridge when the page runs inside the shell; `open` follows a path the shell asks for. */
export function startDesktop(open: (path: string) => void): void {
  if (loading || !('__TAURI_INTERNALS__' in window)) return;
  loading = true;
  void import('./desktopBridge.ts').then((module) => {
    bridge = module;
    module.start(
      open,
      unread,
      () => dispatchEvent(new Event(DESKTOP_EVENT)),
      () => pending(),
    );
  });
}

export function desktopActive(): boolean {
  return bridge?.isActive() ?? false;
}

/**
 * Inside the shell, once its bridge answered: whether the person can see and use the window (the shell
 * decides: the engine's own focus stays "focused" in a window hidden to the tray). `undefined` in a
 * browser, or before the shell's first word.
 */
export function desktopPresence(): boolean | undefined {
  return bridge?.presence();
}

/** What the page has in hand for the updater's restart to wait for (the data layer registers it). */
export function setDesktopPending(source: () => boolean): void {
  pending = source;
}

/** The page's work in hand may have changed: told to the shell at once if it did (nothing in a browser). */
export function desktopPendingChanged(): void {
  bridge?.pendingChanged();
}

/** Shows a native notification; `false` when there is no bridge (the caller uses the browser's). */
export function desktopNotify(
  tag: string,
  title: string,
  body: string,
  conversationId?: string,
): boolean {
  return bridge?.notify(tag, title, body, conversationId) ?? false;
}

export function desktopClearNotifications(): void {
  bridge?.clearNotifications();
}

/** The number the page title shows, for the tray counter and the taskbar mark. */
export function desktopSetUnread(count: number): void {
  unread = count;
  bridge?.setUnread(count);
}
