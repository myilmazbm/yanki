/**
 * `@yanki/tokens/web`: the theme of a browser page (web app, desktop webview). DOM only.
 *
 * The page follows the system theme until the user chooses one; the choice is kept in this
 * browser's local storage and applied as `data-theme` on `<html>`, which the generated stylesheet
 * reads. Call `initTheme()` once before the first render; the settings screen calls
 * `setThemePreference`; `subscribeTheme` serves `useSyncExternalStore`.
 */
import type { ThemeName, ThemePreference } from '../index.js';

const STORAGE_KEY = 'yanki.theme';
const listeners = new Set<() => void>();
let preference: ThemePreference = 'system';
let systemQuery: MediaQueryList | undefined;

function readStored(): ThemePreference {
  try {
    const value = window.localStorage.getItem(STORAGE_KEY);
    return value === 'light' || value === 'dark' ? value : 'system';
  } catch {
    // Storage can be disabled by policy; the system theme still applies.
    return 'system';
  }
}

function apply(): void {
  const root = document.documentElement;
  if (preference === 'system') root.removeAttribute('data-theme');
  else root.setAttribute('data-theme', preference);
}

function notify(): void {
  for (const listener of listeners) listener();
}

/** Reads the stored choice, applies it and starts following system theme changes. */
export function initTheme(): void {
  preference = readStored();
  apply();
  if (systemQuery === undefined && typeof window.matchMedia === 'function') {
    systemQuery = window.matchMedia('(prefers-color-scheme: dark)');
    systemQuery.addEventListener('change', notify);
  }
}

export function getThemePreference(): ThemePreference {
  return preference;
}

/** The theme in effect: the user's choice, or the system's when the choice is `system`. */
export function getResolvedTheme(): ThemeName {
  if (preference !== 'system') return preference;
  return systemQuery?.matches === true ? 'dark' : 'light';
}

/** Applies and remembers the user's choice (settings screen). */
export function setThemePreference(next: ThemePreference): void {
  preference = next;
  try {
    if (next === 'system') window.localStorage.removeItem(STORAGE_KEY);
    else window.localStorage.setItem(STORAGE_KEY, next);
  } catch {
    // Not remembered across reloads; still applied to this page.
  }
  apply();
  notify();
}

/** Called when the preference or the system theme changes. Returns the unsubscribe function. */
export function subscribeTheme(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}
