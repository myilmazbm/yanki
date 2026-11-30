// The chat data layer's attachment to the app (P17 (g)): `main.tsx` imports this module before the
// first render; everything below registers through `platform/lifecycle.ts`.
import { createAuthClient, systemTimerHost, uuidv7 } from '@yanki/core';
import type { KvStore } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { getLocale } from '@yanki/i18n/web';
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
import { appOrigin, browserFetch, browserNetwork, consoleLogger } from '../platform/webPlatform.ts';
import { TabLock } from './activeTab.ts';
import type { ChannelLike, LockManagerLike } from './activeTab.ts';
import { DataLayer } from './controller.ts';
import type * as EngineModuleNs from './engine.ts';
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

// The engine and the IndexedDB adapter: a chunk of its own, fetched from the start (in parallel
// with the session check) and awaited by the sign-in step.
type EngineModule = typeof EngineModuleNs;
let loaded: EngineModule | null = null;
let loading: Promise<void> | null = null;
function load(): Promise<void> {
  const attempt = import('./engine.ts').then(
    (module) => {
      loaded = module;
    },
    (error: unknown) => {
      // The next `ready()` tries again (the network may be back); the step that awaited this
      // one reports it (a chunk error gets the shell's reload offer).
      if (loading === attempt) loading = null;
      throw error;
    },
  );
  loading = attempt;
  return attempt;
}
// A failed load is the sign-in step's to report; not an unhandled rejection at load.
load().catch(() => undefined);
const ready = (): Promise<void> => loading ?? (loaded === null ? load() : Promise.resolve());
function engineModule(): EngineModule {
  if (loaded === null) throw new Error('the engine chunk is not loaded yet');
  return loaded;
}

const locks = (navigator as Navigator & { locks?: LockManagerLike }).locks;
const channel: ChannelLike | undefined =
  typeof BroadcastChannel === 'undefined' ? undefined : new BroadcastChannel('yanki.tabs');

export const dataLayer = new DataLayer({
  ready,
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
      destroy: async (name, onBlocked) => {
        await ready();
        await engineModule().destroyDatabase(name, onBlocked);
      },
    },
  }),
  createStorage: (name, onBlocked) => engineModule().openStorage(name, onBlocked),
  createClient: (context) => engineModule().createClient(context),
  createReporter: (services) =>
    new ErrorReporter({
      send: async (report) => {
        await ready();
        await engineModule().sendReport(services, report);
      },
      appVersion: __YANKI_WEB_VERSION__,
      origin: appOrigin(),
    }),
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
