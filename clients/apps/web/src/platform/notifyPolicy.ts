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
