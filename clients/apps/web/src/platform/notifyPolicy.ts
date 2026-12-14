// The person's notification choice, for features other than the one that owns it (M5: the calls'
// ring and missed call, `features/calls`). `features/settings` owns the choice and the browser's
// permission (`notifyPrefs.ts`) and registers them here from its notifications part, which the
// tab loads in its first idle period (a feature does not import another feature, and neither the
// choice nor this registry is in the first load).

/** What another feature may ask about notifications. */
export interface NotifyPolicy {
  /** The person turned notifications on and the browser (or the desktop shell) allows them. */
  allowed(userId: string | null): boolean;
  /** How much a notification may carry: everything, the sender only, or nothing personal. */
  content(userId: string | null): 'full' | 'sender' | 'hidden';
}

let policy: NotifyPolicy | null = null;
const waiting = new Set<(policy: NotifyPolicy) => void>();

/** `features/settings` registers the policy when its notifications part loads. */
export function registerNotifyPolicy(registered: NotifyPolicy): void {
  policy = registered;
  for (const resolve of [...waiting]) resolve(registered);
  waiting.clear();
}

/** The policy, once registered (a notification waits for it). */
export function loadNotifyPolicy(): Promise<NotifyPolicy> {
  if (policy !== null) return Promise.resolve(policy);
  return new Promise((resolve) => {
    waiting.add(resolve);
  });
}

/** A notification shown through the service worker's registration, as `getNotifications` gives it. */
export interface RegisteredNotification {
  readonly tag?: string;
  readonly data?: unknown;
  close(): void;
}

/** What another feature may do with the service worker's registration (a slice of the browser's). */
export interface NoticeRegistration {
  showNotification(title: string, options?: NotificationOptions): Promise<void>;
  getNotifications(filter?: GetNotificationOptions): Promise<readonly RegisteredNotification[]>;
}

let registration: () => NoticeRegistration | null = () => null;

/**
 * `features/settings` registers where web push's registration is (its push part, which loads with
 * the notifications part): while push is on, a call's notification is shown through it, so that a
 * push for the same call replaces it instead of standing beside it (docs/m5-plan.md P38 c; the
 * browser keeps a page's own notifications and a worker's apart).
 */
export function registerNoticeRegistration(source: () => NoticeRegistration | null): void {
  registration = source;
}

/** The registration to show a notification through now; `null` while web push is not on. */
export function noticeRegistration(): NoticeRegistration | null {
  return registration();
}
