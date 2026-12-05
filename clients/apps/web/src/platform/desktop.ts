// The desktop shell's bridge (clients/apps/desktop, docs/m4-plan.md T7): native notifications, the tray counter
// and taskbar mark, and external links in the system's browser. This part is in the first load and only decides:
// inside the shell (Tauri's internals are present) it loads desktopBridge.ts; in a browser every function here does
// nothing and the application behaves exactly as in a browser tab.
import type * as Bridge from './desktopBridge.ts';

/** Dispatched on `window` when the bridge becomes usable (the notification permission is read again). */
export const DESKTOP_EVENT = 'yanki:desktop';

let bridge: typeof Bridge | undefined;
let loading = false;
let unread = 0;

/** Starts the bridge when the page runs inside the shell; `open` follows a path the shell asks for. */
export function startDesktop(open: (path: string) => void): void {
  if (loading || !('__TAURI_INTERNALS__' in window)) return;
  loading = true;
  void import('./desktopBridge.ts').then((module) => {
    bridge = module;
    module.start(open, unread, () => dispatchEvent(new Event(DESKTOP_EVENT)));
  });
}

export function desktopActive(): boolean {
  return bridge?.isActive() ?? false;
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
