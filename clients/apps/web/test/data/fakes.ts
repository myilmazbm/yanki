// Fakes for the data layer's seams: the browser's lock manager and tab channel, IndexedDB's
// databases, the chat client. Each tab of a test is one DataLayer over the shared fakes.
import { systemTimerHost } from '@yanki/core';
import type {
  ChatClient,
  CurrentSessionResponse,
  SessionCheck,
  SessionEndReason,
  Storage,
} from '@yanki/core';
import { MemoryStorage, STORAGE_SCHEMA_VERSION, StorageNewerError } from '@yanki/core';
import { TabLock } from '../../src/data/activeTab.ts';
import type { ChannelLike, LockManagerLike } from '../../src/data/activeTab.ts';
import { DataLayer } from '../../src/data/controller.ts';
import { LocalData } from '../../src/data/localData.ts';
import type { SmallStore } from '../../src/data/localData.ts';
import { ErrorReporter } from '../../src/data/reporter.ts';
import type { EndSessionOptions } from '../../src/platform/lifecycle.ts';
import type { AppServices } from '../../src/platform/services.tsx';

export function session(userId: string): CurrentSessionResponse {
  return {
    sessionId: `0193a2b4-0000-7000-8000-${userId.slice(-12)}`,
    userId,
    homeDomain: 'corp.example',
    displayName: 'Test User',
    isOrgAdmin: false,
  };
}

export const ALICE = '0193a2b4-0000-7000-8000-0000000000a1';
export const BOB = '0193a2b4-0000-7000-8000-0000000000b2';

interface Request {
  readonly callback: (lock: unknown) => Promise<void>;
  readonly resolve: (value: unknown) => void;
  readonly reject: (error: unknown) => void;
}

/** `navigator.locks` for one lock name, with the browser's queue and a tab crash. */
export class FakeLocks implements LockManagerLike {
  private holder: Request | null = null;
  private readonly queue: Request[] = [];

  request(
    _name: string,
    options: { ifAvailable?: boolean; signal?: AbortSignal },
    callback: (lock: unknown) => Promise<void>,
  ): Promise<unknown> {
    return new Promise((resolve, reject) => {
      const request: Request = { callback, resolve, reject };
      // As the browser: not available while it is held or others wait for it.
      if ((this.holder !== null || this.queue.length > 0) && options.ifAvailable === true) {
        callback(null).then(resolve, reject);
        return;
      }
      options.signal?.addEventListener('abort', () => {
        const index = this.queue.indexOf(request);
        if (index >= 0) {
          this.queue.splice(index, 1);
          reject(new Error('lock request aborted'));
        }
      });
      this.queue.push(request);
      this.next();
    });
  }

  /** The holding tab died: the browser releases its lock. */
  crash(): void {
    this.holder = null;
    this.next();
  }

  private next(): void {
    if (this.holder !== null) return;
    const request = this.queue.shift();
    if (request === undefined) return;
    this.holder = request;
    request.callback({}).then(
      (value) => {
        if (this.holder === request) {
          this.holder = null;
          this.next();
        }
        request.resolve(value);
      },
      (error: unknown) => {
        if (this.holder === request) {
          this.holder = null;
          this.next();
        }
        request.reject(error);
      },
    );
  }
}

/**
 * `BroadcastChannel` between the tabs of a test (delivery is asynchronous, as in browsers). A test
 * that needs a message to arrive at a chosen moment holds the deliveries ({@link FakeBus.hold}) and
 * hands them over itself ({@link FakeBus.deliver}): a message in flight while the receiver changes.
 */
export class FakeBus {
  private readonly channels = new Set<FakeChannel>();
  /** Every message any tab posted, in order. */
  readonly posted: unknown[] = [];
  private held: (() => void)[] | null = null;
  channel(): ChannelLike {
    const channel = new FakeChannel(this.channels, this.posted, (send) => {
      if (this.held === null) setTimeout(send, 0);
      else this.held.push(send);
    });
    this.channels.add(channel);
    return channel;
  }

  /** From now on messages stay in flight until {@link FakeBus.deliver}. */
  hold(): void {
    this.held ??= [];
  }

  /** Delivers every message held, now and in order, and stops holding. */
  deliver(): void {
    const held = this.held ?? [];
    this.held = null;
    for (const send of held) send();
  }
}

class FakeChannel implements ChannelLike {
  private readonly listeners = new Set<(event: { data: unknown }) => void>();
  constructor(
    private readonly all: Set<FakeChannel>,
    private readonly posted: unknown[],
    private readonly schedule: (send: () => void) => void,
  ) {}
  postMessage(message: unknown): void {
    this.posted.push(message);
    for (const other of this.all) {
      if (other === this) continue;
      this.schedule(() => {
        for (const listener of other.listeners) listener({ data: message });
      });
    }
  }
  addEventListener(_type: 'message', listener: (event: { data: unknown }) => void): void {
    this.listeners.add(listener);
  }
  removeEventListener(_type: 'message', listener: (event: { data: unknown }) => void): void {
    this.listeners.delete(listener);
  }
  close(): void {
    this.all.delete(this);
  }
}

/** IndexedDB's databases: which exist, how many connections are open, deletions that block. */
export class FakeDatabases {
  readonly existing = new Set<string>();
  readonly open = new Map<string, number>();
  readonly log: string[] = [];
  /** While set, deleting this database blocks (a frozen tab keeps it open). */
  blockDelete: string | null = null;
  private readonly waiting = new Map<string, () => void>();
  maxOpen = 0;
  /** Each database's key/value area: kept across opens, gone with the database. */
  private readonly kvAreas = new Map<string, MemoryStorage>();
  /** The open connections' `onVersionChange`, by database. */
  private readonly upgradeListeners = new Map<string, Set<() => void>>();

  storage(name: string, tab: string, onVersionChange?: () => void): Storage {
    const memory = new MemoryStorage();
    let area = this.kvAreas.get(name);
    if (area === undefined) {
      area = new MemoryStorage();
      this.kvAreas.set(name, area);
    }
    const opened = { value: false };
    if (onVersionChange !== undefined) {
      const listeners = this.upgradeListeners.get(name) ?? new Set();
      listeners.add(onVersionChange);
      this.upgradeListeners.set(name, listeners);
    }
    // Only what the data layer and the fake client call: open, close and the key/value area.
    return {
      kv: area.kv,
      open: async () => {
        await memory.open();
        if (opened.value) return;
        opened.value = true;
        this.existing.add(name);
        this.open.set(name, (this.open.get(name) ?? 0) + 1);
        this.maxOpen = Math.max(this.maxOpen, this.open.get(name) ?? 0);
        this.log.push(`${tab}:open`);
      },
      close: async () => {
        await memory.close();
        if (!opened.value) return;
        opened.value = false;
        this.open.set(name, (this.open.get(name) ?? 1) - 1);
        this.log.push(`${tab}:close`);
      },
    } as unknown as Storage;
  }

  destroy(name: string, onBlocked: () => void): Promise<void> {
    if (this.blockDelete === name) {
      onBlocked();
      return new Promise((resolve) => {
        this.waiting.set(name, () => {
          this.existing.delete(name);
          this.kvAreas.delete(name);
          resolve();
        });
      });
    }
    this.existing.delete(name);
    this.kvAreas.delete(name);
    return Promise.resolve();
  }

  /** A newer version's upgrade: every open connection closes itself and is told so. */
  upgradeElsewhere(name: string): void {
    for (const listener of this.upgradeListeners.get(name) ?? []) listener();
  }

  unblock(): void {
    this.blockDelete = null;
    for (const done of this.waiting.values()) done();
    this.waiting.clear();
  }
}

export function memoryStore(): SmallStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return {
    data,
    get: (key) => data.get(key) ?? null,
    set: (key, value) => {
      data.set(key, value);
    },
  };
}

type Listener = (...args: never[]) => void;

/** The parts of a ChatClient the data layer uses, driven by the test. */
export interface FakeClient {
  readonly client: ChatClient;
  pending: boolean;
  /** Stopped through `shutdown` (the only way the data layer stops a client). */
  stopped: boolean;
  emit(event: string, ...args: unknown[]): void;
  setWsState(state: string): void;
}

/** `startFails`: the start throws (`'newer'`: as the adapter does on a store of a newer schema). */
export function fakeClient(
  storage: Storage,
  startFails: boolean | 'newer' = false,
  startWaits?: Promise<void>,
): FakeClient {
  const listeners = new Map<string, Set<Listener>>();
  const on = (event: string, listener: Listener) => {
    let set = listeners.get(event);
    if (set === undefined) {
      set = new Set();
      listeners.set(event, set);
    }
    set.add(listener);
    return () => {
      set.delete(listener);
    };
  };
  const emit = (event: string, ...args: unknown[]) => {
    for (const listener of [...(listeners.get(event) ?? [])]) {
      (listener as (...a: unknown[]) => void)(...args);
    }
  };
  const ws = {
    state: 'idle',
    on: (event: string, listener: Listener) => on(`ws:${event}`, listener),
  };
  const fake: FakeClient = {
    pending: false,
    stopped: false,
    emit,
    setWsState(state) {
      const previous = ws.state;
      ws.state = state;
      emit('ws:stateChange', state, previous);
    },
    client: {
      ws,
      store: {
        getState: () => ({ featureLevel: 2 }),
        subscribe: () => () => undefined,
      },
      directoryApi: { resolve: () => Promise.resolve([]) },
      on,
      start: async () => {
        if (startFails === 'newer') throw new StorageNewerError(0);
        if (startFails) throw new Error('quota exceeded');
        await startWaits;
        await storage.open();
        fake.setWsState('open');
      },
      shutdown: () => {
        fake.stopped = true;
        ws.state = 'closed';
        return Promise.resolve();
      },
      // The data layer stops a client through `shutdown` only (it waits for the writes in flight).
      stop: () => {
        throw new Error('ChatClient.stop called instead of shutdown');
      },
      hasPendingOperations: () => fake.pending,
    } as unknown as ChatClient,
  };
  return fake;
}

export interface Tab {
  readonly layer: DataLayer;
  /** The stores this tab created, in order. */
  readonly storages: Storage[];
  /** The page is hidden (`visibilitychange`), or left when `leaving` (`pagehide`). */
  hidePage(leaving?: boolean): void;
  /** The tab stops running code (frozen): it hears nothing on the channel any more. */
  freeze(): void;
  readonly clients: FakeClient[];
  readonly ended: SessionEndReason[];
  /** The options of each `endSession`, in the order of {@link Tab.ended}. */
  readonly endOptions: EndSessionOptions[];
  /** How often the layer said, while signed out, that a deletion is owed. */
  marked: number;
  /** Requests to the session endpoint (`checkSession`) made by the layer. */
  checks: number;
  readonly sent: unknown[];
  confirm: boolean;
  check: SessionCheck;
}

export function services(check: () => SessionCheck): AppServices {
  return {
    origin: 'http://localhost',
    fetch: () => Promise.reject(new Error('no network in this test')),
    auth: { checkSession: () => Promise.resolve(check()) },
  } as unknown as AppServices;
}

export interface World {
  readonly locks: FakeLocks;
  readonly bus: FakeBus;
  readonly dbs: FakeDatabases;
  readonly store: ReturnType<typeof memoryStore>;
}

export function world(): World {
  return {
    locks: new FakeLocks(),
    bus: new FakeBus(),
    dbs: new FakeDatabases(),
    store: memoryStore(),
  };
}

/** One browser tab of `w`. */
export function tab(
  w: World,
  name: string,
  options: {
    startFails?: boolean | 'newer';
    sessionCopy?: { value: string | undefined };
    /** The tab's store schema (default today's; `null`: named nowhere, as an M3 tab). */
    schema?: number | null;
    /** What "use here" reads of the store on disk (absent: not asked). */
    storeIsNewer?: () => Promise<boolean | undefined>;
    /** The engine's start waits for this (a slow start, an upgrade under way). */
    startWaits?: Promise<void>;
  } = {},
): Tab {
  const clients: FakeClient[] = [];
  const ended: SessionEndReason[] = [];
  const endOptions: EndSessionOptions[] = [];
  const sent: unknown[] = [];
  const storages: Storage[] = [];
  const pageHide = new Set<(leaving: boolean) => void>();
  // The tab's session storage: the page takes the drafts' copy out when it loads.
  const sessionCopy = options.sessionCopy ?? { value: undefined };
  let heldCopy = sessionCopy.value;
  sessionCopy.value = undefined;
  const channel = w.bus.channel();
  const result: Tab = {
    storages,
    hidePage: (leaving = false) => {
      for (const listener of pageHide) listener(leaving);
    },
    freeze: () => {
      channel.close();
    },
    clients,
    ended,
    endOptions,
    marked: 0,
    checks: 0,
    sent,
    confirm: true,
    check: { status: 'active', session: session(ALICE) },
    layer: new DataLayer({
      lock: new TabLock({
        locks: w.locks,
        channel,
        tabId: name,
        repeatMs: 10,
        ...(options.schema === null ? {} : { schema: options.schema ?? STORAGE_SCHEMA_VERSION }),
      }),
      ...(options.storeIsNewer === undefined ? {} : { storeIsNewer: options.storeIsNewer }),
      local: new LocalData({
        store: w.store,
        host: {
          list: () => Promise.resolve([...w.dbs.existing]),
          destroy: (db, onBlocked) => w.dbs.destroy(db, onBlocked),
        },
        blockedGraceMs: 20,
      }),
      createStorage: (db, _onBlocked, onVersionChange) => {
        const storage = w.dbs.storage(db, name, onVersionChange);
        storages.push(storage);
        return storage;
      },
      createClient: ({ storage }) => {
        const fake = fakeClient(storage, options.startFails, options.startWaits);
        clients.push(fake);
        return fake.client;
      },
      createReporter: () =>
        new ErrorReporter({
          platform: 'web',
          send: (report) => {
            sent.push(report);
            return Promise.resolve();
          },
          appVersion: 'test',
          origin: 'http://localhost',
        }),
      confirmFallback: () => result.confirm,
      endSession: (reason, options = {}) => {
        ended.push(reason);
        endOptions.push(options);
      },
      markCleanupIncomplete: () => {
        result.marked += 1;
      },
      registerConnectionSource: () => () => undefined,
      network: { online: true, subscribe: () => () => undefined },
      timers: systemTimerHost,
      logger: {
        debug: () => undefined,
        info: () => undefined,
        warn: () => undefined,
        error: () => undefined,
      },
      blockedGraceMs: 20,
      takeoverWaitMs: 50,
      draftCopy: {
        take: () => {
          const copy = heldCopy;
          heldCopy = undefined;
          return copy;
        },
        put: (text) => {
          sessionCopy.value = text;
        },
      },
      onPageHide: (listener) => {
        pageHide.add(listener);
        return () => {
          pageHide.delete(listener);
        };
      },
    }),
  };
  return result;
}

/** Runs the sign-in step of `t` for `userId`. */
export function signIn(t: Tab, userId: string): Promise<void> {
  return t.layer.signInStep({
    session: session(userId),
    services: services(() => {
      t.checks += 1;
      return t.check;
    }),
    signal: new AbortController().signal,
  });
}
