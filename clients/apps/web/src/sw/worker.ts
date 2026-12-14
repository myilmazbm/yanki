// The service worker of the Yankı web application (docs/m5-plan.md T15 d), built on its own into
// `dist/sw.js` (vite.config.ts `serviceWorker`), outside the first load. Exactly two events: a push
// and a click on a notification. It intercepts no request (no `fetch` handler), caches nothing and
// has no part in loading the application: a worker that fails or is absent changes nothing else.
// It is registered only by the page's push module, and only when the server announced web push.
//
// The application's sources are checked with the DOM's types; the few worker types used here are
// written out below instead of a second TypeScript project.
import { handleClick, handlePush } from './handlers.ts';
import type { ShownNotification, WindowClientLike, WorkerDeps } from './handlers.ts';
import { readWorkerPrefs } from './prefs.ts';

interface ExtendableEventLike extends Event {
  waitUntil(promise: Promise<unknown>): void;
}

interface PushEventLike extends ExtendableEventLike {
  readonly data: { json(): unknown } | null;
}

interface NotificationEventLike extends ExtendableEventLike {
  readonly notification: { readonly data: unknown; close(): void };
}

interface WorkerScope {
  readonly registration: {
    showNotification(title: string, options?: NotificationOptions): Promise<void>;
    getNotifications(filter?: { tag?: string }): Promise<ShownNotification[]>;
  };
  readonly clients: {
    matchAll(options: {
      type: 'window';
      includeUncontrolled: boolean;
    }): Promise<WindowClientLike[]>;
    openWindow(url: string): Promise<unknown>;
  };
  readonly indexedDB: IDBFactory;
  readonly navigator: { readonly languages: readonly string[] };
  readonly location: { readonly origin: string };
  fetch(input: string, init: RequestInit): Promise<Response>;
  addEventListener(type: 'push', listener: (event: PushEventLike) => void): void;
  addEventListener(
    type: 'notificationclick',
    listener: (event: NotificationEventLike) => void,
  ): void;
}

const scope = self as unknown as WorkerScope;

const deps: WorkerDeps = {
  readPrefs: () => readWorkerPrefs(scope.indexedDB),
  post: (path, body, signal) =>
    scope.fetch(scope.location.origin + path, {
      method: 'POST',
      headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
      body,
      // The browser's session cookie, on our own origin only; no token is stored anywhere.
      credentials: 'same-origin',
      cache: 'no-store',
      signal,
    }),
  show: (title, options) => scope.registration.showNotification(title, options),
  notifications: (tag) => scope.registration.getNotifications({ tag }),
  windows: () => scope.clients.matchAll({ type: 'window', includeUncontrolled: true }),
  openWindow: (url) => scope.clients.openWindow(url),
  languages: scope.navigator.languages,
  sleep: (ms) =>
    new Promise((resolve) => {
      setTimeout(resolve, ms);
    }),
};

function payloadOf(event: PushEventLike): unknown {
  try {
    return event.data?.json();
  } catch {
    return undefined; // Not JSON: the general sentence.
  }
}

scope.addEventListener('push', (event) => {
  event.waitUntil(handlePush(payloadOf(event), deps));
});

scope.addEventListener('notificationclick', (event) => {
  event.waitUntil(handleClick(event.notification, deps));
});
