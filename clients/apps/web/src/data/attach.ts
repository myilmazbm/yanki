// The chat data layer's attachment to the app (P17 (g)): `main.tsx` imports this module before the
// first render; everything below registers through `platform/lifecycle.ts`.
import {
  createAuthClient,
  createChatClient,
  createOpsApi,
  systemTimerHost,
  uuidv7,
} from '@yanki/core';
import type { KvStore } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { getLocale } from '@yanki/i18n/web';
import { IdbStorage } from '@yanki/storage-idb';
import { createElement } from 'react';
import type { ReactNode } from 'react';
import {
  endSession,
  getSessionState,
  registerConnectionSource,
  registerShellGate,
  registerSignInStep,
  registerSignOutStep,
  subscribeSession,
} from '../platform/lifecycle.ts';
import {
  appOrigin,
  browserFetch,
  browserNetwork,
  clientDescriptor,
  consoleLogger,
  deviceId,
  realtimeUrl,
} from '../platform/webPlatform.ts';
import { TabLock } from './activeTab.ts';
import type { ChannelLike, LockManagerLike } from './activeTab.ts';
import { DataLayer } from './controller.ts';
import { DataGate } from './Gate.tsx';
import { LocalData } from './localData.ts';
import type { SmallStore } from './localData.ts';
import { dataMessages } from './messages.ts';
import { ErrorReporter, watchErrors } from './reporter.ts';

const browserStore: SmallStore = {
  get(key) {
    try {
      return window.localStorage.getItem(key);
    } catch {
      return null;
    }
  },
  set(key, value) {
    try {
      window.localStorage.setItem(key, value);
    } catch {
      // Storage refused (private mode, quota): the browser's own list of databases still helps.
    }
  },
};

function memoryKv(): KvStore {
  const data = new Map<string, string>();
  return {
    get: (key) => Promise.resolve(data.get(key)),
    set: (key, value) => {
      data.set(key, value);
      return Promise.resolve();
    },
    delete: (key) => {
      data.delete(key);
      return Promise.resolve();
    },
    keys: (prefix = '') =>
      Promise.resolve([...data.keys()].filter((key) => key.startsWith(prefix))),
  };
}

const locks = (navigator as Navigator & { locks?: LockManagerLike }).locks;
const channel: ChannelLike | undefined =
  typeof BroadcastChannel === 'undefined' ? undefined : new BroadcastChannel('yanki.tabs');

export const dataLayer = new DataLayer({
  lock: new TabLock({ locks, channel, tabId: uuidv7() }),
  local: new LocalData({
    store: browserStore,
    host: {
      list: async () => {
        if (typeof indexedDB.databases !== 'function') return undefined;
        return (await indexedDB.databases()).flatMap((info) =>
          info.name === undefined ? [] : [info.name],
        );
      },
      destroy: (name, onBlocked) => new IdbStorage({ name, onBlocked }).destroy(),
    },
  }),
  createStorage: (name, onBlocked) => new IdbStorage({ name, onBlocked }),
  createClient: ({ session, services, storage }) =>
    createChatClient({
      endpoints: [realtimeUrl()],
      baseUrl: services.origin,
      fetch: services.fetch,
      getToken: () => services.auth.getToken(),
      deviceId: deviceId(),
      userId: session.userId,
      client: clientDescriptor(getLocale()),
      storage,
      logger: consoleLogger,
      credentials: 'include',
      checkSession: () => services.auth.checkSession(),
    }),
  createReporter: (services) => {
    const ops = createOpsApi({
      baseUrl: services.origin,
      fetch: services.fetch,
      getToken: () => services.auth.getToken(),
      credentials: 'include',
    });
    return new ErrorReporter({
      send: (report) => ops.reportClientError(report),
      appVersion: __YANKI_WEB_VERSION__,
      origin: appOrigin(),
    });
  },
  // The app's own check ran in the router and its answer is not reachable from here (no services
  // without a session): ask once more, only when local data exists.
  checkSessionAtLoad: () =>
    createAuthClient({
      baseUrl: appOrigin(),
      fetch: browserFetch,
      store: memoryKv(),
      delivery: 'cookie',
    }).checkSession(),
  confirmFallback: () => window.confirm(createTranslator(dataMessages, getLocale())('pendingBody')),
  endSession,
  registerConnectionSource,
  network: browserNetwork,
  timers: systemTimerHost,
  logger: consoleLogger,
});

function Gate({ children }: { readonly children: ReactNode }) {
  return createElement(DataGate, { layer: dataLayer, children });
}

registerSignInStep(dataLayer.signInStep);
// The warning may cancel, so it runs before the step that tears down (lifecycle.ts).
registerSignOutStep(dataLayer.confirmStep);
registerSignOutStep(dataLayer.teardownStep);
registerShellGate(Gate);
subscribeSession(() => {
  dataLayer.onSessionState(getSessionState());
});
watchErrors(window, () => dataLayer.currentReporter());
