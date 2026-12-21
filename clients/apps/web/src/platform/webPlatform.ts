import { defaultWebSocketFactory, devicePlatform, systemTimerHost, uuidv7 } from '@yanki/core';
import type {
  ClientDescriptor,
  ClientPlatform,
  HttpFetch,
  Logger,
  NetworkMonitor,
  NotificationSink,
  Platform,
  Storage,
} from '@yanki/core';
import type { Locale } from '@yanki/i18n';

/** BCP-47 tag sent to the server in `Hello.client.locale`. */
export function localeTag(locale: Locale): string {
  return locale === 'tr' ? 'tr-TR' : 'en-US';
}

/** `localStorage` key of the per-browser device id. */
const DEVICE_ID_KEY = 'yanki.deviceId';

/** The app's origin; HTTP and the WebSocket go to it (yanki.exe serves the app, T13). */
export function appOrigin(): string {
  return window.location.origin;
}

/** `ws(s)://<host>/ws` of the app's origin. */
export function realtimeUrl(): string {
  const scheme = window.location.protocol === 'https:' ? 'wss' : 'ws';
  return `${scheme}://${window.location.host}/ws`;
}

/** The browser's `fetch` behind core's HTTP seam. */
export const browserFetch: HttpFetch = (url, init) => window.fetch(url, init);

/** Whether the page runs inside the desktop shell (Tauri's internals are present). */
export function inDesktopShell(): boolean {
  return '__TAURI_INTERNALS__' in window;
}

/**
 * The one place the page says what it is: a browser tab, or the desktop application's window. Every
 * statement of the platform to the server (`Hello`, the loss audit, error reports, the device of a
 * push subscription) comes from here.
 */
function pagePlatform(): ClientPlatform {
  return inDesktopShell() ? 'desktop' : 'web';
}

/** {@link pagePlatform} in the HTTP API's set (`windows` inside the shell). */
export function reportedPlatform() {
  return devicePlatform(pagePlatform());
}

/** `Hello.client` of the web app; the version is the web application's, also inside the shell. */
export function clientDescriptor(locale: Locale): ClientDescriptor {
  return {
    platform: pagePlatform(),
    appVersion: __YANKI_WEB_VERSION__,
    os: browserOs(),
    locale: localeTag(locale),
  };
}

/** A coarse operating system name (client hints where the browser has them, else the user agent). */
function browserOs(): string {
  const hinted = (navigator as Navigator & { userAgentData?: { platform?: string } }).userAgentData
    ?.platform;
  if (hinted !== undefined && hinted !== '') return hinted.slice(0, 64);
  const agent = navigator.userAgent;
  if (/Windows/i.test(agent)) return 'Windows';
  if (/Android/i.test(agent)) return 'Android';
  if (/iPhone|iPad|iPod/i.test(agent)) return 'iOS';
  if (/Mac OS X|Macintosh/i.test(agent)) return 'macOS';
  if (/Linux/i.test(agent)) return 'Linux';
  return 'unknown';
}

/**
 * Stable id of this browser profile, kept in `localStorage`. A browser that refuses storage gets a
 * fresh id per page load, which only costs the server a device row per session.
 */
export function deviceId(): string {
  try {
    const stored = window.localStorage.getItem(DEVICE_ID_KEY);
    if (stored !== null && stored !== '') return stored;
    const created = uuidv7();
    window.localStorage.setItem(DEVICE_ID_KEY, created);
    return created;
  } catch {
    return uuidv7();
  }
}

/**
 * Console logger. Core's log fields never carry user content (`Logger`); debug lines appear only
 * in a development build.
 */
export const consoleLogger: Logger = {
  debug(message, fields) {
    if (import.meta.env.DEV) console.info(`[yanki] ${message}`, fields ?? '');
  },
  info(message, fields) {
    console.info(`[yanki] ${message}`, fields ?? '');
  },
  warn(message, fields) {
    console.warn(`[yanki] ${message}`, fields ?? '');
  },
  error(message, fields) {
    console.error(`[yanki] ${message}`, fields ?? '');
  },
};

/** `navigator.onLine` and the `online`/`offline` events. */
export const browserNetwork: NetworkMonitor = {
  get online() {
    return navigator.onLine;
  },
  subscribe(listener) {
    const online = () => {
      listener(true);
    };
    const offline = () => {
      listener(false);
    };
    window.addEventListener('online', online);
    window.addEventListener('offline', offline);
    return () => {
      window.removeEventListener('online', online);
      window.removeEventListener('offline', offline);
    };
  },
};

/**
 * The Notification API. Shows nothing unless the user granted permission; asking for it is the
 * settings screen's decision (m3-web-nav), never a side effect of a message arriving.
 */
export const browserNotifications: NotificationSink = {
  show(notification) {
    if (typeof Notification === 'undefined' || Notification.permission !== 'granted') {
      return Promise.resolve();
    }
    const shown = new Notification(notification.title, {
      body: notification.body,
      ...(notification.data === undefined ? {} : { data: notification.data }),
    });
    shown.onclick = () => {
      window.focus();
    };
    return Promise.resolve();
  },
};

/**
 * The web `Platform`. Storage is passed in: opening the IndexedDB store belongs to the single
 * active tab guard (m3-web-data), which hands the opened `IdbStorage` over.
 */
export function createWebPlatform(options: { storage: Storage; locale: Locale }): Platform {
  return {
    info: clientDescriptor(options.locale),
    deviceId: deviceId(),
    storage: options.storage,
    timers: systemTimerHost,
    logger: consoleLogger,
    createWebSocket: defaultWebSocketFactory,
    network: browserNetwork,
    notifications: browserNotifications,
  };
}
