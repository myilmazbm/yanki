import { useCallback, useSyncExternalStore } from 'react';
import { DESKTOP_EVENT, desktopActive } from '../../platform/desktop.ts';

/**
 * A user's choice about browser notifications (P20 (bk)): whether to show them at all, and how
 * much of a message they may carry. Kept in this browser **per user** and off until that user
 * turns it on, so on a shared computer the next user does not inherit the previous one's choice
 * (the language and the theme stay per browser). The browser's own permission is separate: it is
 * asked only from the settings screen, when the user turns notifications on (never on load), and a
 * notification is shown only when both say yes.
 */
export type NotifyContent = 'full' | 'sender' | 'hidden';

export interface NotifyPrefs {
  readonly enabled: boolean;
  readonly content: NotifyContent;
}

export type NotifyPermission = NotificationPermission | 'unsupported';

const KEY_PREFIX = 'yanki.notifications.';
/** The first builds kept one choice for the whole browser; it is not read (and is removed). */
const BROWSER_WIDE_KEY = 'yanki.notifications';
const DEFAULTS: NotifyPrefs = { enabled: false, content: 'full' };
const contents: readonly string[] = ['full', 'sender', 'hidden'] satisfies NotifyContent[];

const listeners = new Set<() => void>();
const cache = new Map<string, NotifyPrefs>();

try {
  window.localStorage.removeItem(BROWSER_WIDE_KEY);
} catch {
  // Storage disabled: there is nothing to remove either.
}

function keyOf(userId: string): string {
  return `${KEY_PREFIX}${userId}`;
}

function read(userId: string): NotifyPrefs {
  try {
    const raw = window.localStorage.getItem(keyOf(userId));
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

/** The choice of a user (`null`: no one signed in, notifications off). */
export function getNotifyPrefs(userId: string | null): NotifyPrefs {
  if (userId === null) return DEFAULTS;
  let prefs = cache.get(userId);
  if (prefs === undefined) {
    prefs = read(userId);
    cache.set(userId, prefs);
  }
  return prefs;
}

/** Applies and remembers a change of the user's choice (settings screen). */
export function setNotifyPrefs(userId: string, change: Partial<NotifyPrefs>): void {
  const prefs = { ...getNotifyPrefs(userId), ...change };
  cache.set(userId, prefs);
  try {
    window.localStorage.setItem(keyOf(userId), JSON.stringify(prefs));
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
  window.addEventListener(DESKTOP_EVENT, listener);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('focus', listener);
    window.removeEventListener(DESKTOP_EVENT, listener);
  };
}

export function useNotifyPrefs(userId: string | null): NotifyPrefs {
  const get = useCallback(() => getNotifyPrefs(userId), [userId]);
  return useSyncExternalStore(subscribe, get);
}

export function getNotifyPermission(): NotifyPermission {
  // Inside the desktop shell notifications are the shell's (Windows' own settings rule them).
  if (desktopActive()) return 'granted';
  return typeof Notification === 'undefined' ? 'unsupported' : Notification.permission;
}

export function useNotifyPermission(): NotifyPermission {
  return useSyncExternalStore(subscribe, getNotifyPermission);
}

/** Asks the browser; call only from the user's own action (a click on the settings switch). */
export async function requestNotifyPermission(): Promise<NotifyPermission> {
  if (desktopActive()) return 'granted';
  if (typeof Notification === 'undefined') return 'unsupported';
  const answer = await Notification.requestPermission();
  notify();
  return answer;
}

/** Notifications may be shown to this user now: they turned them on and the browser allows them. */
export function notificationsAllowed(userId: string | null): boolean {
  return getNotifyPrefs(userId).enabled && getNotifyPermission() === 'granted';
}
