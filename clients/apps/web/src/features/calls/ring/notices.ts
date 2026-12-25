// The call notifications of the page (docs/m5-plan.md T13, P13): "X is calling" while the page
// rings and the person does not see it, the missed call, and a meeting that started in a
// conversation (`starts/`). Through the application's existing
// notification path and permission (the person's choice and the browser's permission, owned by
// `features/settings` and reached through `platform/notifyPolicy.ts`; inside the desktop shell its
// native notification): no new question is asked.
//
// Inside the desktop shell a ring raises no notification of the page (the lead's decision on
// m5-web-ring): the shell's message notification cannot be withdrawn when the ring ends and plays
// Windows' sound. There the shell's own incoming-call notification is the notification, and a ring
// the page owns is its box and its sound. The missed call still goes through the shell.
//
// While web push is on (P38 c), both are shown through the service worker's registration, as the
// page's message notifications are: the browser keeps a page's own notifications and a worker's
// apart, so a push for the same call (same tag) replaces the page's box instead of standing beside
// it. Such a notification's click is the worker's: an open tab comes forward (and, for a missed
// call whose conversation is known, opens it); nothing is answered. Such a ring box outlives its
// tab, so it carries when it was shown and when the ring is over at the latest: the next page whose
// push turns on closes an earlier page's ring box, and the worker closes one whose ring is over at
// its next push (`sw/shared.ts` `closeStaleRings`).
import { desktopActive, desktopNotify } from '../../../platform/desktop.ts';
import { noticeRegistration } from '../../../platform/notifyPolicy.ts';
import type { NoticeRegistration, NotifyPolicy } from '../../../platform/notifyPolicy.ts';
import type { NotificationData } from '../../../sw/handlers.ts';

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
  /** No sound of its own (a silent ring, K8, and the missed call; a meeting's start has one). */
  readonly silent: boolean;
  /** A ring's notification (not a missed call's): never raised inside the desktop shell. */
  readonly ring: boolean;
  /** Not a ring and not a missed call: an ordinary notification (a meeting started). */
  readonly kind?: 'message';
  /** A click: the tab comes forward (nothing is answered). */
  readonly onClick: () => void;
  /**
   * The call's conversation: a missed call's notification shown by the desktop shell or through the
   * worker's registration opens it on a click (neither can run `onClick`).
   */
  readonly conversationId?: string;
  /**
   * A ring: the latest moment it can still ring (epoch ms). Shown through the worker's
   * registration, the notification outlives its tab: past this moment the worker closes it at its
   * next push (`closeStaleRings`).
   */
  readonly ringEndsAt?: number;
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
  if (notice.ring && desktopActive()) return null;
  // The missed call, inside the shell: a message notification (a later one with the same tag
  // replaces it); the shell opens the conversation on a click (`onClick` does not reach it).
  if (desktopNotify(notice.tag, notice.title, notice.body, notice.conversationId)) return NOTHING;
  const registration = noticeRegistration();
  if (registration !== null) return throughRegistration(registration, notice);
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

/**
 * Shown through the worker's registration (web push is on). Closing closes only this kind of
 * notification of the call: when a push's missed call has already replaced the ring's (same tag),
 * the ring's end leaves it standing; a push's incoming call that replaced the page's ring box is
 * closed with it.
 */
function throughRegistration(registration: NoticeRegistration, notice: Notice): Shown {
  const kind = notice.ring ? 'incoming_call' : (notice.kind ?? 'missed_call');
  const data: Partial<NotificationData> = {
    kind,
    callId: notice.tag,
    ...(notice.conversationId === undefined ? {} : { conversationId: notice.conversationId }),
    // A ring's box outlives its tab: the stamps let the worker and the next page close it.
    ...(notice.ring
      ? {
          shownAt: Date.now(),
          ...(notice.ringEndsAt === undefined ? {} : { ringEndsAt: notice.ringEndsAt }),
        }
      : {}),
  };
  const showing = registration
    .showNotification(notice.title, {
      body: notice.body,
      tag: notice.tag,
      silent: notice.silent,
      data,
    })
    .then(
      () => true,
      () => false,
    );
  let closed = false;
  return {
    close: () => {
      if (closed) return;
      closed = true;
      void showing
        .then(async (shown) => {
          if (!shown) return;
          for (const open of await registration.getNotifications({ tag: notice.tag })) {
            const openKind = (open.data as Partial<NotificationData> | null | undefined)?.kind;
            if (open.tag === notice.tag && openKind === kind) open.close();
          }
        })
        .catch(() => undefined);
    },
  };
}
