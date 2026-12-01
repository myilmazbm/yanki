import { useSyncExternalStore } from 'react';

/**
 * The user's choice about browser notifications, kept in this browser (like the language and the
 * theme): whether to show them at all, and how much of a message they may carry. The browser's
 * own permission is separate: it is asked only from the settings screen, when the user turns
 * notifications on (never on load), and a notification is shown only when both say yes.
 */
export type NotifyContent = 'full' | 'sender' | 'hidden';

export interface NotifyPrefs {
  readonly enabled: boolean;
  readonly content: NotifyContent;
}

export type NotifyPermission = NotificationPermission | 'unsupported';

const STORAGE_KEY = 'yanki.notifications';
const DEFAULTS: NotifyPrefs = { enabled: false, content: 'full' };
const contents: readonly string[] = ['full', 'sender', 'hidden'] satisfies NotifyContent[];

const listeners = new Set<() => void>();
let prefs: NotifyPrefs | null = null;

function read(): NotifyPrefs {
  try {
    const raw = window.localStorage.getItem(STORAGE_KEY);
    if (raw === null) return DEFAULTS;
    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed !== 'object' || parsed === null) return DEFAULTS;
    const record = parsed as Record<string, unknown>;
    return {
      enabled: record.enabled === true,
      content:
        typeof record.content === 'string' && contents.includes(record.content)
          ? (record.content as NotifyContent)
          : DEFAULTS.content,
    };
  } catch {
    // Storage disabled by policy or a damaged value: notifications stay off.
    return DEFAULTS;
  }
}

export function getNotifyPrefs(): NotifyPrefs {
  prefs ??= read();
  return prefs;
}

/** Applies and remembers a change (settings screen). */
export function setNotifyPrefs(change: Partial<NotifyPrefs>): void {
  prefs = { ...getNotifyPrefs(), ...change };
  try {
    window.localStorage.setItem(STORAGE_KEY, JSON.stringify(prefs));
  } catch {
    // Not remembered across reloads; still applied to this page.
  }
  notify();
}

function notify(): void {
  for (const listener of [...listeners]) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  // The permission can change in the browser's own settings; look again when the page returns.
  window.addEventListener('focus', listener);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('focus', listener);
  };
}

export function useNotifyPrefs(): NotifyPrefs {
  return useSyncExternalStore(subscribe, getNotifyPrefs);
}

export function getNotifyPermission(): NotifyPermission {
  return typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
}

export function useNotifyPermission(): NotifyPermission {
  return useSyncExternalStore(subscribe, getNotifyPermission);
}

/** Asks the browser; call only from the user's own action (a click on the settings switch). */
export async function requestNotifyPermission(): Promise<NotifyPermission> {
  if (typeof Notification === 'undefined') return 'unsupported';
  const answer = await Notification.requestPermission();
  notify();
  return answer;
}

/** Notifications may be shown now: the user turned them on and the browser allows them. */
export function notificationsAllowed(): boolean {
  return getNotifyPrefs().enabled && getNotifyPermission() === 'granted';
}
