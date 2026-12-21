// The chat data layer's attachment to the app (P17 (g)): `main.tsx` imports this module before the
// first render; everything below registers through `platform/lifecycle.ts`.
import { STORAGE_SCHEMA_VERSION, systemTimerHost, uuidv7 } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { getLocale } from '@yanki/i18n/web';
import { createElement } from 'react';
import type { ReactNode } from 'react';
import {
  endSession,
  getSessionState,
  markCleanupIncomplete,
  registerConnectionSource,
  registerRenderErrorReporter,
  registerShellGate,
  registerSignInStep,
  registerSignOutStep,
  subscribeSession,
} from '../platform/lifecycle.ts';
import { desktopPendingChanged, setDesktopPending } from '../platform/desktop.ts';
import {
  appOrigin,
  browserNetwork,
  consoleLogger,
  reportedPlatform,
} from '../platform/webPlatform.ts';
import { newerOnDisk, TabLock } from './activeTab.ts';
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

// The first builds of the writing field kept drafts in the browser's plain storage; they live in
// the user's local store now (`DraftStore`, deleted with the local data). The old key goes.
try {
  window.localStorage.removeItem('yanki.composer.drafts');
} catch {
  // Storage disabled: there is nothing to remove either.
}

// The drafts' copy across a reload (`DataLayerDeps.draftCopy`): the tab's session storage holds
// it only from the leaving page's `pagehide` to the next page's start, which takes it out at once.
const DRAFT_COPY_KEY = 'yanki.web.draftCopy';
function sessionStore(): globalThis.Storage | undefined {
  try {
    return window.sessionStorage;
  } catch {
    return undefined; // Storage disabled: no copy (the store's own write still runs).
  }
}
let draftCopy: string | undefined;
try {
  draftCopy = sessionStore()?.getItem(DRAFT_COPY_KEY) ?? undefined;
  sessionStore()?.removeItem(DRAFT_COPY_KEY);
} catch {
  draftCopy = undefined;
}
// A page that goes before its start took the copy (a reload right after a reload) passes it on.
window.addEventListener('pagehide', () => {
  if (draftCopy === undefined) return;
  try {
    sessionStore()?.setItem(DRAFT_COPY_KEY, draftCopy);
  } catch {
    // Quota or storage disabled: lost with this page.
  }
});
// A page kept in the back-forward cache comes back running, with its drafts in memory: the copy it
// left on the way out is not kept.
window.addEventListener('pageshow', (event) => {
  if (!event.persisted) return;
  try {
    sessionStore()?.removeItem(DRAFT_COPY_KEY);
  } catch {
    // Nothing to remove.
  }
});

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

const tabStore = sessionStore();
// The store schema is the engine's own number (`@yanki/core`), named in this tab's requests; the
// tab's session storage carries the record that tells a replacing document of a predecessor.
const tabLock = new TabLock({
  locks,
  channel,
  tabId: uuidv7(),
  schema: STORAGE_SCHEMA_VERSION,
  ...(tabStore === undefined ? {} : { tabStore }),
});
// A page that has gone no longer answers a replacing document's question; a restored one does.
window.addEventListener('pagehide', () => {
  tabLock.pageHidden();
});
window.addEventListener('pageshow', (event) => {
  if (event.persisted) tabLock.pageRestored();
});

export const dataLayer = new DataLayer({
  ready,
  lock: tabLock,
  storeIsNewer: (name) => newerOnDisk(indexedDB, name, STORAGE_SCHEMA_VERSION),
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
  createStorage: (name, onBlocked, onVersionChange) =>
    engineModule().openStorage(name, onBlocked, onVersionChange),
  createClient: (context) => engineModule().createClient(context),
  scheduleLossAudit: (context) => engineModule().scheduleClientLossAudit(context),
  createReporter: (services) =>
    new ErrorReporter({
      send: async (report) => {
        await ready();
        await engineModule().sendReport(services, report);
      },
      appVersion: __YANKI_WEB_VERSION__,
      platform: reportedPlatform(),
      origin: appOrigin(),
    }),
  confirmFallback: () => window.confirm(createTranslator(dataMessages, getLocale())('pendingBody')),
  endSession,
  markCleanupIncomplete,
  registerConnectionSource,
  network: browserNetwork,
  timers: systemTimerHost,
  logger: consoleLogger,
  // Hidden comes first and also covers a tab sent to the background that is then discarded;
  // `pagehide` covers a reload or a navigation where no hidden state is reported first.
  onPageHide: (listener) => {
    const onVisibility = () => {
      if (document.visibilityState === 'hidden') listener(false);
    };
    const onPageHide = () => {
      listener(true);
    };
    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('pagehide', onPageHide);
    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('pagehide', onPageHide);
    };
  },
  draftCopy: {
    take: () => {
      const copy = draftCopy;
      draftCopy = undefined;
      return copy;
    },
    put: (text) => {
      try {
        sessionStore()?.setItem(DRAFT_COPY_KEY, text);
      } catch {
        // Quota or storage disabled: the store's own write is all there is.
      }
    },
  },
});

// Inside the desktop shell the updater's restart waits while the page has work in hand: what the
// sign-out warning counts (a send not answered, an upload in flight, a set of files waiting). A
// change of the client's store (a send queued or answered) is told at once; the bridge also looks
// every few seconds and when the page is hidden.
setDesktopPending(() => dataLayer.state.getState().client?.hasPendingOperations() === true);
let pendingWatched: unknown = null;
let offPendingWatch: (() => void) | undefined;
dataLayer.state.subscribe((state) => {
  const running = state.client;
  if (running === pendingWatched) return;
  pendingWatched = running;
  offPendingWatch?.();
  offPendingWatch = running?.store.subscribe(desktopPendingChanged);
  desktopPendingChanged();
});

function Gate({ children }: { readonly children: ReactNode }) {
  return createElement(DataGate, { layer: dataLayer, children });
}

registerSignInStep(dataLayer.signInStep);
// The warning may cancel, so it runs before the step that tears down (lifecycle.ts).
registerSignOutStep(dataLayer.confirmStep);
registerSignOutStep(dataLayer.teardownStep);
registerShellGate(Gate);
// Render errors are caught by the router's error components; it hands each one over here.
registerRenderErrorReporter((error) => {
  dataLayer.reportRenderError(error);
});
subscribeSession(() => {
  dataLayer.onSessionState(getSessionState());
});
watchErrors(window, () => dataLayer.currentReporter());
