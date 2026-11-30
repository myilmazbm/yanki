/**
 * `@yanki/i18n/web`: the language of a browser page (web app, desktop webview). DOM only.
 *
 * The page uses the browser's preferred language until the user chooses one; the choice is kept
 * in this browser's local storage. `<html lang>` follows, so screen readers pronounce the page
 * correctly. Call `initLocale()` once before the first render; the settings screen calls
 * `setLocalePreference`; `subscribeLocale` serves `useSyncExternalStore`.
 */
import { isLocale, negotiateLocale } from '../locale.js';
import type { Locale, LocalePreference } from '../locale.js';

const STORAGE_KEY = 'yanki.locale';
const listeners = new Set<() => void>();
let preference: LocalePreference = 'system';
let locale: Locale = negotiateLocale([]);

function readStored(): LocalePreference {
  try {
    const value = window.localStorage.getItem(STORAGE_KEY);
    return isLocale(value) ? value : 'system';
  } catch {
    // Storage can be disabled by policy; the browser's language still applies.
    return 'system';
  }
}

function resolve(): void {
  locale = preference === 'system' ? negotiateLocale(navigator.languages) : preference;
  document.documentElement.lang = locale;
}

function onBrowserLanguageChange(): void {
  if (preference !== 'system') return;
  resolve();
  for (const listener of listeners) listener();
}

let started = false;

/** Reads the stored choice and applies the resulting language to the document. */
export function initLocale(): Locale {
  preference = readStored();
  resolve();
  if (!started) {
    started = true;
    window.addEventListener('languagechange', onBrowserLanguageChange);
  }
  return locale;
}

/** The language in effect. */
export function getLocale(): Locale {
  return locale;
}

export function getLocalePreference(): LocalePreference {
  return preference;
}

/** Applies and remembers the user's choice (settings screen). */
export function setLocalePreference(next: LocalePreference): void {
  preference = next;
  try {
    if (next === 'system') window.localStorage.removeItem(STORAGE_KEY);
    else window.localStorage.setItem(STORAGE_KEY, next);
  } catch {
    // Not remembered across reloads; still applied to this page.
  }
  resolve();
  for (const listener of listeners) listener();
}

/** Called when the language in effect may have changed. Returns the unsubscribe function. */
export function subscribeLocale(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}
