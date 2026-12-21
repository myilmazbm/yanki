/**
 * One active tab (T13): only the tab holding the Web Lock opens the local store and runs the
 * engine; every other tab of the profile shows the "open in another tab" screen.
 *
 * - **Page load, several tabs at once.** Each tab asks for the lock without waiting
 *   (`ifAvailable`); the browser grants it to exactly one. The others show the screen.
 * - **The tab loads a new document** (F5, a typed or pasted address of the app). A mitigation for a
 *   lock that outlives the document it was granted to. A document that goes while its own ask is
 *   open can be granted the lock as it goes, and the browser frees it a moment later: observed with a
 *   bare page in Edge here (17 of 700 replacing documents found it held; free again within 0.3 to
 *   13 ms). That the CI failures of 2026-12-20 were this, with a release slower than the app's own
 *   ask on a busy runner, is inferred: the app itself never showed it here. So every document
 *   records in the tab's session storage (only this tab's documents read it) that it asks, before
 *   it asks and again when granted, and removes the record when it lets go in order or is refused.
 *   A first ask that finds the lock held: with no record, another tab holds it and the screen shows
 *   at once. With a record, the holder may be this tab's previous document: the new document queues
 *   a real request (granted only once the holder lets go, so two engines never run) for at most 3 s
 *   and asks the holder whether it is alive (`yanki.who-holds`). A live holder answers
 *   (`yanki.holder`) and the screen shows at once: a duplicate, or any tab whose record was copied
 *   from the holder's session storage, gets the screen after one round trip on the channel. A
 *   holder whose page has gone (`pagehide`, not restored by a persisted `pageshow`) does not answer,
 *   and the one seen with the bare page never runs script again: the lock arrives and the new
 *   document is active. Only these wait out the 3 s before the screen: a frozen holder, a holder of
 *   an older version (it does not know the question), and a browser with Web Locks but no
 *   `BroadcastChannel` (nobody can answer). A document that asks again while its first ask is open
 *   shares it.
 * - **"Use here".** The tab queues a waiting request for the lock and asks the holder, over a
 *   `BroadcastChannel`, to let go. The holder stops its engine, closes its store and only then
 *   releases the lock; the browser grants it to the waiting tab after that. So the new tab opens
 *   the store only once the old one has closed it. The request is repeated every second while
 *   waiting, so a holder that was itself still starting answers once it can.
 * - **Two tabs press "use here" at once.** Both requests queue on the lock and the browser grants
 *   them one after the other: the first becomes active, then answers the second's repeated
 *   request like any holder and goes back to the screen. One tab is active at every moment.
 * - **The active tab crashes or is closed.** The browser releases its lock with the tab; a tab
 *   waiting after "use here" gets it at once (a tab only showing the screen stays there until the
 *   user presses the button). IndexedDB aborts what the dead tab had in flight: each write is one
 *   transaction, so the store holds whole batches only.
 * - **The active tab hangs** (frozen, not closed): it neither answers nor releases. The waiting
 *   tab keeps waiting and the screen tells the user to close the other tab; the lock is never
 *   stolen, so two engines never write the same store.
 * - **No Web Locks** (an old browser, an insecure context): there is no guard; every tab is
 *   active, as in M2. The app is served over https by `yanki.exe`, where the API exists.
 * - **A tab of an older version** (its page loaded before the server was upgraded). From M4 on a
 *   request names the requesting tab's store schema. A holder whose own schema is lower hands over
 *   exactly as for any request, then knows it is out of date (the gate offers the reload). A
 *   request without the number (an M3 tab's) or with the same number is answered as before. A
 *   request with a lower number is never answered, by a holder still starting or started: it may
 *   have been sent before the holder's start upgraded the store and arrive after it. And "use
 *   here" looks first, before every request: a store on disk that is newer than the tab's code
 *   ({@link newerOnDisk}) means no request is sent and the wait ends, so an out-of-date tab never
 *   takes the app from a working one.
 * - **A call runs in the active tab** (M5, `docs/m5-plan.md` T13). Taking the app over would cut
 *   the call. From M5 on a request says that the requesting tab can ask its person (`asks`); a
 *   holder in a call does not hand over to it but answers `yanki.in-call` to that tab, which stops
 *   waiting and asks the person; on yes it asks again with `confirmed`, and the holder leaves the
 *   call and hands over as for any request. A request without `asks` (an M4 tab's) is not answered
 *   while the call runs: that tab keeps waiting (it repeats its request every second and says the
 *   other tab does not respond) and gets the app once the call is over; it never gets it silently
 *   in the middle of a call. A call that only rings needs no question (the new tab reads the ring).
 */

/** What this module uses of `navigator.locks`. */
export interface LockManagerLike {
  request(
    name: string,
    options: { ifAvailable?: boolean; signal?: AbortSignal },
    callback: (lock: unknown) => Promise<void>,
  ): Promise<unknown>;
}

/** What this module uses of a `BroadcastChannel`. */
export interface ChannelLike {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
  removeEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
  close(): void;
}

export interface TabLockOptions {
  /** `navigator.locks`; `undefined` where the browser has none (no guard then). */
  locks: LockManagerLike | undefined;
  /** A channel shared by the tabs of the profile; `undefined` where none exists. */
  channel: ChannelLike | undefined;
  /** This tab's id in the channel's messages. */
  tabId: string;
  /**
   * This tab's local store schema (`STORAGE_SCHEMA_VERSION`), named in its requests and compared
   * with the requester's. Absent: not named, and no request makes this tab out of date.
   */
  schema?: number;
  /** How often a waiting tab repeats its request. Default 1 s. */
  repeatMs?: number;
  setInterval?: (run: () => void, ms: number) => () => void;
  /**
   * The tab's own storage, kept across its documents (`sessionStorage`); absent: no record, and a
   * document that replaces the active one in the same tab is treated as any other tab.
   */
  tabStore?: TabStoreLike;
  /** How long a document waits for a lock its tab's record says may be its predecessor's. Default 3 s. */
  predecessorWaitMs?: number;
  setTimeout?: (run: () => void, ms: number) => () => void;
}

/** What this module uses of the tab's `sessionStorage` (each call may throw: storage disabled). */
export interface TabStoreLike {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

export const ACTIVE_TAB_LOCK = 'yanki.active-tab';

/** The tab's record: the id of the document of this tab that asked for or holds the lock. */
export const TAB_RECORD_KEY = 'yanki.web.activeTabDocument';

/** M5 on: a document whose first ask found the lock held asks the holder who it is. */
interface WhoHolds {
  readonly type: 'yanki.who-holds';
  readonly from: string;
}

/** M5 on: the holder's answer: its own id (`from`). */
interface HolderAnswer {
  readonly type: 'yanki.holder';
  readonly from: string;
  readonly to: string;
}

interface ReleaseRequest {
  readonly type: 'yanki.release';
  readonly from: string;
  /** The requesting tab's store schema (M4 on; an M3 tab's request has none and reads only the two above). */
  readonly schema?: number;
  /** M5 on: the requesting tab asks its person when the holder answers that a call runs there. */
  readonly asks?: true;
  /** M5 on: the person said yes to ending the call that runs in the holder. */
  readonly confirmed?: true;
}

/** M5 on: the holder's answer to a request with `asks` while a call runs in it. */
interface InCallAnswer {
  readonly type: 'yanki.in-call';
  readonly from: string;
  readonly to: string;
}

/** What a release request says besides the schema (M5 on; an older tab's says neither). */
export interface ReleaseRequestInfo {
  /** The requesting tab. */
  readonly from: string;
  /** It can ask its person about a call running here (`yanki.in-call`). */
  readonly asks: boolean;
  /** Its person said yes to ending the call running here. */
  readonly confirmed: boolean;
}

/** How a waiting tab asks (`acquire`). */
export interface AcquireOptions {
  /** The person already said yes to ending a call running in the holder. */
  readonly confirmed?: boolean;
  /** The holder answered that a call runs there (the request is still queued; abort it to stop). */
  readonly onInCall?: () => void;
}

function isInCallAnswer(data: unknown): data is InCallAnswer {
  return (
    typeof data === 'object' &&
    data !== null &&
    (data as { type?: unknown }).type === 'yanki.in-call' &&
    typeof (data as { to?: unknown }).to === 'string'
  );
}

function isMessage<T extends { type: string; from: string }>(
  data: unknown,
  type: T['type'],
): data is T {
  return (
    typeof data === 'object' &&
    data !== null &&
    (data as { type?: unknown }).type === type &&
    typeof (data as { from?: unknown }).from === 'string'
  );
}

function isReleaseRequest(data: unknown): data is ReleaseRequest {
  return (
    typeof data === 'object' &&
    data !== null &&
    (data as { type?: unknown }).type === 'yanki.release' &&
    typeof (data as { from?: unknown }).from === 'string'
  );
}

/** The store on disk is newer than this code (named as the adapter names its own refusal). */
function newerStore(): Error {
  const error = new Error('the local store is newer than this code');
  error.name = 'StorageNewerError';
  return error;
}

function toError(value: unknown): Error {
  return value instanceof Error ? value : new Error(String(value));
}

const defaultInterval = (run: () => void, ms: number): (() => void) => {
  const handle = setInterval(run, ms);
  return () => {
    clearInterval(handle);
  };
};

const defaultTimeout = (run: () => void, ms: number): (() => void) => {
  const handle = setTimeout(run, ms);
  return () => {
    clearTimeout(handle);
  };
};

/** The single active tab guard (see the module comment). */
export class TabLock {
  private readonly locks: LockManagerLike | undefined;
  private readonly channel: ChannelLike | undefined;
  private readonly tabId: string;
  private readonly schema: number | undefined;
  private readonly repeatMs: number;
  private readonly setInterval: (run: () => void, ms: number) => () => void;
  private readonly releaseListeners = new Set<
    (fromNewer: boolean, fromOlder: boolean, request: ReleaseRequestInfo) => void
  >();
  private letGo: (() => void) | null = null;
  /** While `acquire` waits: told when the holder answers that a call runs there. */
  private inCallListener: (() => void) | undefined;
  private unguarded = false;
  /** The open first ask ({@link TabLock.tryAcquire}): a second call shares it. */
  private asking: Promise<boolean> | null = null;
  private readonly tabStore: TabStoreLike | undefined;
  private readonly predecessorWaitMs: number;
  private readonly setTimeout: (run: () => void, ms: number) => () => void;
  /** While the first ask waits for a possible predecessor: told the holder's answer. */
  private holderListener: (() => void) | undefined;
  /** The page has gone (`pagehide`) and was not restored: it answers no `yanki.who-holds`. */
  private pageGone = false;

  constructor(options: TabLockOptions) {
    this.locks = options.locks;
    this.channel = options.channel;
    this.tabId = options.tabId;
    this.schema = options.schema;
    this.repeatMs = options.repeatMs ?? 1_000;
    this.setInterval = options.setInterval ?? defaultInterval;
    this.tabStore = options.tabStore;
    this.predecessorWaitMs = options.predecessorWaitMs ?? 3_000;
    this.setTimeout = options.setTimeout ?? defaultTimeout;
    this.channel?.addEventListener('message', this.onMessage);
  }

  /** This tab holds the lock (or there is no guard and it has acquired). */
  get held(): boolean {
    return this.letGo !== null || this.unguarded;
  }

  /** Becomes the active tab if no other tab is; resolves whether it did. */
  tryAcquire(): Promise<boolean> {
    const locks = this.locks;
    if (locks === undefined) {
      this.unguarded = true;
      return Promise.resolve(true);
    }
    if (this.held) return Promise.resolve(true);
    // A second call while the first ask is open shares it: asking again would be refused by this
    // document's own pending ask (two sign-in step runs at once, a session change mid-ask).
    if (this.asking !== null) return this.asking;
    const asking = this.ask(locks).finally(() => {
      if (this.asking === asking) this.asking = null;
    });
    this.asking = asking;
    return asking;
  }

  private ask(locks: LockManagerLike): Promise<boolean> {
    // What the tab's previous document recorded, then this document's own record, written before
    // the request: a document that goes while its ask is open may still be granted the lock.
    const recorded = this.readRecord() !== null;
    this.writeRecord();
    return new Promise<boolean>((resolve, reject) => {
      locks
        .request(ACTIVE_TAB_LOCK, { ifAvailable: true }, (lock) => {
          if (lock !== null) {
            return this.hold(() => {
              resolve(true);
            });
          }
          const refused = () => {
            this.clearRecord();
            resolve(false);
          };
          if (!recorded) refused();
          else
            void this.awaitPredecessor(locks).then((got) => {
              if (got) resolve(true);
              else refused();
            });
          return Promise.resolve();
        })
        .catch(reject);
    });
  }

  /**
   * The first ask found the lock held and the tab's record names a document: perhaps this tab's own
   * previous one, going. Waits for the lock (a real request, granted only once the holder lets go)
   * at most `predecessorWaitMs`, and asks the holder who it is: a live holder with another id is
   * another tab, so the wait ends at once. Resolves whether this document got the lock.
   */
  private awaitPredecessor(locks: LockManagerLike): Promise<boolean> {
    const waiting = new AbortController();
    const stop = this.setTimeout(() => {
      waiting.abort();
    }, this.predecessorWaitMs);
    // Any answer is a live holder: another tab, even one whose record this tab copied.
    this.holderListener = () => {
      waiting.abort();
    };
    this.channel?.postMessage({ type: 'yanki.who-holds', from: this.tabId } satisfies WhoHolds);
    return new Promise<boolean>((resolve) => {
      locks
        .request(ACTIVE_TAB_LOCK, { signal: waiting.signal }, () => {
          stop();
          this.holderListener = undefined;
          return this.hold(() => {
            resolve(true);
          });
        })
        .catch(() => {
          stop();
          this.holderListener = undefined;
          resolve(false);
        });
    });
  }

  private readRecord(): string | null {
    try {
      return this.tabStore?.getItem(TAB_RECORD_KEY) ?? null;
    } catch {
      return null;
    }
  }

  private writeRecord(): void {
    try {
      this.tabStore?.setItem(TAB_RECORD_KEY, this.tabId);
    } catch {
      // Storage refused: the tab's next document asks as any tab does.
    }
  }

  /** Removes the record when it is this document's (it let go in order, or it was refused). */
  private clearRecord(): void {
    try {
      if (this.tabStore?.getItem(TAB_RECORD_KEY) === this.tabId)
        this.tabStore.removeItem(TAB_RECORD_KEY);
    } catch {
      // Storage refused: nothing was recorded either.
    }
  }

  /**
   * Waits until this tab holds the lock, asking the holder to release it (repeatedly, see the
   * module comment). Rejects with the signal's reason when aborted. `mayAsk`, when given, runs
   * before every request, the first included: when it answers `false` (the store on disk is newer
   * than this code) nothing more is asked, the wait ends and the promise rejects with a
   * `StorageNewerError`. Every request says this tab can ask its person about a call
   * (`options.onInCall` is told when the holder answers that one runs there) and, with
   * `options.confirmed`, that the person said yes to ending it.
   */
  async acquire(
    signal: AbortSignal,
    mayAsk?: () => Promise<boolean>,
    options: AcquireOptions = {},
  ): Promise<void> {
    const locks = this.locks;
    if (locks === undefined || this.held) {
      this.unguarded = locks === undefined;
      return;
    }
    if (mayAsk !== undefined && !(await mayAsk().catch(() => true))) throw newerStore();
    signal.throwIfAborted();
    const waiting = new AbortController();
    const stopWaiting = () => {
      waiting.abort(signal.reason);
    };
    signal.addEventListener('abort', stopWaiting, { once: true });
    let granted = false;
    let checking = false;
    let refused = false;
    const post = () => {
      this.channel?.postMessage({
        type: 'yanki.release',
        from: this.tabId,
        ...(this.schema === undefined ? {} : { schema: this.schema }),
        asks: true,
        ...(options.confirmed === true ? { confirmed: true } : {}),
      } satisfies ReleaseRequest);
    };
    const ask = () => {
      if (mayAsk === undefined) {
        post();
        return;
      }
      if (checking || granted || refused) return;
      checking = true;
      void mayAsk()
        .catch(() => true)
        .then((ok) => {
          checking = false;
          if (granted || refused || waiting.signal.aborted) return;
          if (ok) {
            post();
          } else {
            refused = true;
            waiting.abort(newerStore());
          }
        });
    };
    this.inCallListener = options.onInCall;
    post();
    const stop = this.setInterval(ask, this.repeatMs);
    try {
      await new Promise<void>((resolve, reject) => {
        locks
          .request(ACTIVE_TAB_LOCK, { signal: waiting.signal }, () => {
            granted = true;
            stop();
            return this.hold(resolve);
          })
          .catch((error: unknown) => {
            stop();
            if (refused) reject(newerStore());
            else if (signal.aborted) reject(toError(signal.reason));
            else reject(toError(error));
          });
      });
    } finally {
      this.inCallListener = undefined;
      signal.removeEventListener('abort', stopWaiting);
    }
  }

  /** M5 on: tells the tab `to` (whose request said `asks`) that a call runs in this one. */
  tellInCall(to: string): void {
    this.channel?.postMessage({
      type: 'yanki.in-call',
      from: this.tabId,
      to,
    } satisfies InCallAnswer);
  }

  /** The page goes (`pagehide`): from now on it does not answer a replacing document's question. */
  pageHidden(): void {
    this.pageGone = true;
  }

  /** The page came back from the back-forward cache (`pageshow`, persisted): it answers again. */
  pageRestored(): void {
    this.pageGone = false;
  }

  /** Lets go of the lock (after the store is closed). */
  release(): void {
    this.unguarded = false;
    const letGo = this.letGo;
    this.letGo = null;
    if (letGo !== null) this.clearRecord();
    letGo?.();
  }

  /**
   * `listener` runs when another tab asks the holder to release; `fromNewer` when that tab's store
   * schema is above this tab's (this tab is out of date once it has handed over), `fromOlder` when
   * it is below (that tab repeats its request and looks at the store before each repeat); `request`
   * says whether that tab can ask its person about a call and whether the person said yes.
   */
  onReleaseRequest(
    listener: (fromNewer: boolean, fromOlder: boolean, request: ReleaseRequestInfo) => void,
  ): () => void {
    this.releaseListeners.add(listener);
    return () => {
      this.releaseListeners.delete(listener);
    };
  }

  dispose(): void {
    this.release();
    this.channel?.removeEventListener('message', this.onMessage);
    this.channel?.close();
    this.releaseListeners.clear();
  }

  /** Keeps the lock until {@link TabLock.release}: the callback's promise is the lock's life. */
  private hold(granted: () => void): Promise<void> {
    return new Promise<void>((done) => {
      this.letGo = done;
      this.writeRecord();
      granted();
    });
  }

  private readonly onMessage = (event: { data: unknown }): void => {
    if (isMessage<WhoHolds>(event.data, 'yanki.who-holds')) {
      if (this.letGo !== null && !this.pageGone && event.data.from !== this.tabId) {
        this.channel?.postMessage({
          type: 'yanki.holder',
          from: this.tabId,
          to: event.data.from,
        } satisfies HolderAnswer);
      }
      return;
    }
    if (isMessage<HolderAnswer>(event.data, 'yanki.holder')) {
      if (event.data.to === this.tabId) this.holderListener?.();
      return;
    }
    if (isInCallAnswer(event.data)) {
      if (event.data.to === this.tabId) this.inCallListener?.();
      return;
    }
    if (!isReleaseRequest(event.data) || event.data.from === this.tabId || !this.held) return;
    const asked: unknown = event.data.schema;
    const known = typeof asked === 'number' && this.schema !== undefined;
    const fromNewer = known && asked > this.schema;
    const fromOlder = known && asked < this.schema;
    const request: ReleaseRequestInfo = {
      from: event.data.from,
      asks: event.data.asks === true,
      confirmed: event.data.confirmed === true,
    };
    for (const listener of [...this.releaseListeners]) listener(fromNewer, fromOlder, request);
  };
}

/**
 * Native IndexedDB versions per store schema: the adapter keeps schema n at n x 10
 * (`@yanki/storage-idb`; a unit test pins this copy to the adapter's refusal at the open).
 */
const NATIVE_PER_SCHEMA = 10;

/**
 * Whether the browser holds the store `name` at a schema above `schema` (the code's own), read
 * from `indexedDB.databases()` without opening it (the adapter refuses such a store the same way).
 * `false` when the store is not there; `undefined` where the browser cannot tell.
 */
export async function newerOnDisk(
  factory: { databases?: () => Promise<{ name?: string; version?: number }[]> } | undefined,
  name: string,
  schema: number,
): Promise<boolean | undefined> {
  if (typeof factory?.databases !== 'function') return undefined;
  try {
    const found = (await factory.databases()).find((info) => info.name === name);
    return (found?.version ?? 0) > schema * NATIVE_PER_SCHEMA;
  } catch {
    return undefined;
  }
}
