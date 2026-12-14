// The call notifications of the page (docs/m5-plan.md T13, P13): "X is calling" while the page
// rings and the person does not see it, and the missed call. Through the application's existing
// notification path and permission (the person's choice and the browser's permission, owned by
// `features/settings` and reached through `platform/notifyPolicy.ts`; inside the desktop shell its
// native notification): no new question is asked.
import { desktopNotify } from '../../../platform/desktop.ts';
import type { NotifyPolicy } from '../../../platform/notifyPolicy.ts';

/** A notification shown (or nothing to close, inside the shell). */
export interface Shown {
  close(): void;
}

export interface Notice {
  readonly title: string;
  readonly body: string;
  /**
   * The call's id: a later notification for the same call (a push, the missed call) replaces this
   * one instead of standing beside it.
   */
  readonly tag: string;
  /** No sound of its own (a silent ring, K8, and the missed call). */
  readonly silent: boolean;
  /** A click: the tab comes forward (nothing is answered). */
  readonly onClick: () => void;
}

const NOTHING: Shown = { close: () => undefined };

/**
 * The application's path: the person's choice and the browser's permission (no policy: nothing
 * is shown), then the shell's notification or the browser's. `null` when nothing was shown.
 */
export function showNotice(
  policy: NotifyPolicy | null,
  userId: string | null,
  notice: Notice,
): Shown | null {
  if (policy?.allowed(userId) !== true) return null;
  // Known gap, not settled: inside the shell this is a message notification. The page cannot
  // close it, the shell's end of a ring does not withdraw it, and it has Windows' default sound
  // (`silent` is not carried). Only a later notification with the same tag replaces it.
  if (desktopNotify(notice.tag, notice.title, notice.body)) return NOTHING;
  if (typeof Notification === 'undefined') return null;
  let shown: Notification;
  try {
    shown = new Notification(notice.title, {
      body: notice.body,
      tag: notice.tag,
      silent: notice.silent,
    });
  } catch {
    return null;
  }
  shown.onclick = () => {
    shown.close();
    notice.onClick();
  };
  return shown;
}
