/**
 * The chat engine's life in the web app (T13, K11 (d), P18 (b), P20 (h)): which tab runs it, when it
 * starts and stops, and what happens to the local data when a session ends.
 *
 * | How the session ends | Engine | Local data |
 * |---|---|---|
 * | The user signs out | stopped | deleted (the user is asked first when the operation queue is not empty, and may cancel) |
 * | Revoked while connected (`sessionEnded`) | stopped | deleted at once |
 * | Revoked, found at page load (the 401 says `revoked`) | never started | deleted at once |
 * | Expired (while connected, or found at page load) | stopped | kept until the next sign-in |
 * | Next sign-in by the same user | started | resumed |
 * | Next sign-in by another user | started after the deletion | the other user's deleted first |
 * | A sign-in step fails | not started | kept as it was |
 *
 * A deletion that does not complete is owed (`localData.ts`): the sign-in page says so (after a
 * sign-out: the clean-up did not finish; after a revoked session or at a page load: data of the
 * previous session is still on this device), and the next sign-in pays the debt before the engine
 * starts, or fails visibly.
 *
 * The engine is stopped through `ChatClient.shutdown` in every path (sign-out, end of session,
 * hand-over to another tab, a failed start), and an ended session is learnt from the engine's
 * `sessionEnded`; nothing here polls the session. The loss audit's schedule (`lossAudit.ts`) is
 * started with the engine and stopped with it in each of those paths (the wiring).
 */
import { FEATURE_LEVEL_M3, uuidv7 } from '@yanki/core';
import type {
  ChatClient,
  CurrentSessionResponse,
  KvStore,
  Logger,
  NetworkMonitor,
  SessionEndReason,
  Storage,
  TimerHost,
} from '@yanki/core';
import { DirectoryCache, DraftStore, failureLogOf } from '@yanki/hooks';
import type { DirectoryRecord } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { createStore } from 'zustand/vanilla';
import type { StoreApi } from 'zustand/vanilla';
import type { ConnectionSource } from '../platform/connection.ts';
import type {
  EndSessionOptions,
  NoSessionCheck,
  SessionState,
  SignInContext,
} from '../platform/lifecycle.ts';
import { SignInStepError } from '../platform/lifecycle.ts';
import type { AppServices } from '../platform/services.tsx';
import type { ReleaseRequestInfo, TabLock } from './activeTab.ts';
import type { LocalData } from './localData.ts';
import { databaseName, DeletionFailedError } from './localData.ts';
import { dataMessages } from './messages.ts';
import type { ErrorReporter } from './reporter.ts';

/**
 * - `idle`: no session in this tab (or it is being left);
 * - `starting`: deleting what must go, opening the store, starting the engine;
 * - `active`: the engine runs in this tab, the shell shows;
 * - `other-tab`: another tab is the active one;
 * - `taking-over`: "use here" was pressed: waiting for the other tab to close its store;
 * - `stopping`: the engine is being stopped and the store closed.
 */
export type DataPhase = 'idle' | 'starting' | 'active' | 'other-tab' | 'taking-over' | 'stopping';

/**
 * Why the engine stops (the stopping hooks' second argument): the user signs out; this tab hands
 * the app to another tab; the session ended (revoked or expired; the server takes a call's seat out
 * itself, P1); a newer version took the store over.
 */
export type StopReason = 'sign-out' | 'hand-over' | 'session-end' | 'outdated';

export interface DataState {
  readonly phase: DataPhase;
  /** The running client while `active`. */
  readonly client: ChatClient | null;
  readonly directory: DirectoryCache | null;
  /** The writing fields' drafts while `active` (in the user's local store, `@yanki/hooks`). */
  readonly drafts: DraftStore | null;
  /** The user's local key/value area while `active` (the file uploads remember unfinished sets there). */
  readonly kv: KvStore | null;
  /** Opening the store waits for another tab's connection (P20 h: tell the user to close it). */
  readonly blocked: boolean;
  /** "Use here" has waited a while: the other tab does not answer (frozen); tell the user. */
  readonly takeoverWaiting: boolean;
  /** The last "use here" could not start the engine. */
  readonly takeoverFailed: boolean;
  /**
   * "Use here" found a call running in the active tab (M5, T13): nothing was taken; the gate asks
   * the person whether to end that call ({@link DataLayer.confirmTakeOver}) or to stay
   * ({@link DataLayer.dismissCallQuestion}).
   */
  readonly callElsewhere: boolean;
  /** The sign-out waits for the user's answer to the pending-operations warning. */
  readonly confirmingSignOut: boolean;
  /**
   * This tab's code is older than the local store's: the gate says it is out of date and offers the
   * reload. While `active`: a newer version took the store over under it (its upgrade closed the
   * store); the engine is stopped, the shell stays as it was (what was typed can still be read and
   * copied). While `other-tab`: it handed the app to a tab of a newer schema, or its "use here"
   * found the store newer (`newerOnDisk`, or the open refused it); it holds no lock and offers no
   * "use here".
   */
  readonly outdated: boolean;
}

export interface DataLayerDeps {
  /** Resolves once the code behind `createStorage` and `createClient` is loaded (a lazy chunk). */
  ready?: () => Promise<void>;
  lock: TabLock;
  local: LocalData;
  /**
   * A store over the named database; opened by the client's `start()`. `onVersionChange`: a newer
   * schema's upgrade closed it (another version of the app took it over).
   */
  createStorage: (name: string, onBlocked: () => void, onVersionChange: () => void) => Storage;
  createClient: (context: {
    session: CurrentSessionResponse;
    services: AppServices;
    storage: Storage;
  }) => ChatClient;
  /**
   * Starts the loss audit's schedule beside the running client (`lossAudit.ts`, in the lazy chunk
   * like `createClient`); the returned function stops it when the client stops. Absent: no audit.
   */
  scheduleLossAudit?: (context: {
    client: ChatClient;
    kv: Storage['kv'];
    sessionId: string;
    timers: TimerHost;
    network: NetworkMonitor;
    logger: Logger;
  }) => () => void;
  /**
   * Whether this user's store on disk was written by a newer schema than this code's
   * (`newerOnDisk`); `undefined` where the browser cannot tell. Absent: never asked.
   */
  storeIsNewer?: (name: string) => Promise<boolean | undefined>;
  /** The session's error reporter (reports need a session). */
  createReporter: (services: AppServices) => ErrorReporter;
  /** The warning without the shell's dialog (a sign-out from an error screen). */
  confirmFallback: () => boolean;
  endSession: (reason: SessionEndReason, options?: EndSessionOptions) => void;
  /** While signed out: a deletion is owed; the sign-in page says so. */
  markCleanupIncomplete: () => void;
  registerConnectionSource: (source: ConnectionSource) => () => void;
  network: NetworkMonitor;
  timers: TimerHost;
  logger: Logger;
  /**
   * `listener` runs when the page is hidden or left (`visibilitychange` to hidden, `pagehide`):
   * the drafts written in the last moments go to the store then; `leaving` on `pagehide`. Returns
   * the unsubscribe.
   */
  onPageHide?: (listener: (leaving: boolean) => void) => () => void;
  /**
   * The drafts' copy in this browser tab across a reload or a navigation (A10): a write to the
   * store started while the page goes does not finish, so the leaving page also puts what it holds
   * here, synchronously, and the next page of the tab takes it at its first start. It is bound to
   * the store it came from (a token in the store's `kv`, deleted with the local data), and only the
   * page load that took it may use it.
   */
  draftCopy?: {
    /** The copy the previous page of this tab left; once (later calls: `undefined`). */
    take: () => string | undefined;
    /** Writes the copy (the page is going). */
    put: (text: string) => void;
  };
  /** How long a blocked open may wait before the sign-in step says why. Default 2 s. */
  blockedGraceMs?: number;
  /** How long "use here" waits before telling the user to close the other tab. Default 5 s. */
  takeoverWaitMs?: number;
}

/** `kv` key of the token the drafts' copy is bound to (deleted with the database). */
const DRAFT_COPY_TOKEN_KEY = 'yanki.web.draftCopyToken';

/** `kv` key of the persisted directory answers (deleted with the database). */
const DIRECTORY_KEY = 'yanki.web.directory';
const DIRECTORY_PERSIST_MS = 5_000;
const DIRECTORY_PERSIST_MAX = 2_000;

function stepError(
  message: string,
  key: 'storageFailed' | 'storageBlocked' | 'cleanupBlocked' | 'cleanupFailed',
  cause?: unknown,
): SignInStepError {
  return new SignInStepError(
    message,
    (locale) => createTranslator(dataMessages, locale)(key, { product: brand.name }),
    cause === undefined ? undefined : { cause },
  );
}

const INITIAL: DataState = {
  phase: 'idle',
  client: null,
  directory: null,
  drafts: null,
  kv: null,
  blocked: false,
  takeoverWaiting: false,
  takeoverFailed: false,
  callElsewhere: false,
  confirmingSignOut: false,
  outdated: false,
};

export class DataLayer {
  readonly state: StoreApi<DataState> = createStore<DataState>()(() => INITIAL);
  private readonly deps: DataLayerDeps;
  private readonly blockedGraceMs: number;
  private readonly takeoverWaitMs: number;
  private session: CurrentSessionResponse | null = null;
  private services: AppServices | null = null;
  private sawSession = false;
  private storage: Storage | null = null;
  private starting: Promise<void> | null = null;
  private blockedWaiters = new Set<() => void>();
  private blockedTimer: unknown = null;
  private wiring: (() => void)[] = [];
  private releaseAfterStart = false;
  /** A release asked for while starting came from a tab of a newer schema. */
  private releaseToNewer = false;
  /** A sign-out keeps the lock until the app is signed out (see teardownStep). */
  private releaseOnSignedOut = false;
  /** The page load's clean-up (P18 (b)), once started. */
  private loadCleanUp: Promise<void> | null = null;
  private ending = false;
  private takeover: AbortController | null = null;
  private reporter: ErrorReporter | null = null;
  private gates = 0;
  private answer: ((ok: boolean) => void) | null = null;
  private readonly stopping = new Set<(cancel: boolean, why: StopReason) => Promise<void>>();
  /** Whether a call runs in this tab (M5: the calls part registers it); none until then. */
  private callRunning: () => boolean = () => false;

  constructor(deps: DataLayerDeps) {
    this.deps = deps;
    this.blockedGraceMs = deps.blockedGraceMs ?? 2_000;
    this.takeoverWaitMs = deps.takeoverWaitMs ?? 5_000;
    deps.lock.onReleaseRequest((fromNewer, fromOlder, request) => {
      this.onReleaseRequest(fromNewer, fromOlder, request);
    });
  }

  /**
   * `hook` runs when the engine stops, before the store closes (M4 T12: the file uploads stop;
   * `cancel` when the user signs out: they are also removed on the server and forgotten; otherwise
   * their record stays for the next engine, which removes them and names the files); `why` says
   * which way it stops (M5: a call is left first on a sign-out and a hand-over). Returns the
   * unregister.
   */
  onStopping(hook: (cancel: boolean, why: StopReason) => Promise<void>): () => void {
    this.stopping.add(hook);
    return () => this.stopping.delete(hook);
  }

  /**
   * Registers whether a call runs in this tab (M5, T13): while it does, another tab's "use here"
   * is not answered by handing over (see `activeTab.ts`). Returns the unregister.
   */
  setCallCheck(running: () => boolean): () => void {
    this.callRunning = running;
    return () => {
      if (this.callRunning === running) this.callRunning = () => false;
    };
  }

  /** The session's error reporter; `null` without a session. */
  currentReporter(): ErrorReporter | null {
    return this.reporter;
  }

  // ---- Lifecycle registry (platform/lifecycle.ts) ------------------------------------------

  /**
   * The sign-in step: becomes the active tab if no other tab is, deletes what must go (another
   * user's data, owed deletions), opens this user's store and starts the engine. Without the
   * lock it resolves at once and the gate shows the other-tab screen.
   */
  readonly signInStep = async ({ session, services, signal }: SignInContext): Promise<void> => {
    this.session = session;
    this.services = services;
    this.sawSession = true;
    this.reporter ??= this.deps.createReporter(services);
    const { phase } = this.state.getState();
    if (phase === 'active' || phase === 'other-tab' || phase === 'taking-over') return;
    if (this.starting === null) {
      if (!(await this.deps.lock.tryAcquire())) {
        // Another tab was active meanwhile and may have changed the drafts: the copy is stale.
        this.deps.draftCopy?.take();
        this.set({ phase: 'other-tab' });
        return;
      }
      this.starting = this.activate(session, services, signal);
    }
    await this.waitForStart(this.starting);
  };

  /** First sign-out step: the warning about a non-empty operation queue (may cancel). */
  readonly confirmStep = async (): Promise<'continue' | 'cancel'> => {
    const { client } = this.state.getState();
    if (client?.hasPendingOperations() !== true) return 'continue';
    const ok =
      this.gates > 0
        ? await new Promise<boolean>((resolve) => {
            this.answer = resolve;
            this.set({ confirmingSignOut: true });
          })
        : this.deps.confirmFallback();
    return ok ? 'continue' : 'cancel';
  };

  /**
   * Second sign-out step: stop the engine, delete every local chat database of this browser.
   *
   * The lock stays held through the deletion and until the app is signed out, which happens after
   * the server ended the session (`signOut` in `platform/session.ts`, then
   * {@link DataLayer.onSessionState}): a tab waiting after "use here" gets it only when its
   * session check can no longer answer `active`, so it never opens the store being deleted nor
   * starts again on the session being ended.
   */
  readonly teardownStep = async (): Promise<'continue'> => {
    this.takeover?.abort();
    this.releaseOnSignedOut = true;
    let failure: unknown;
    try {
      await this.deactivate(true, true, 'sign-out');
    } catch (error) {
      failure = error;
    }
    this.set({ ...INITIAL });
    this.stopReporting();
    try {
      await this.deps.local.purge(null);
    } catch (error) {
      failure ??= error;
    }
    if (failure !== undefined) {
      // The sign-in page says the clean-up did not finish; the debt is paid at the next sign-in.
      this.deps.logger.error('sign-out clean-up incomplete', { error: describe(failure) });
      throw failure instanceof Error ? failure : new Error('sign-out clean-up incomplete');
    }
    return 'continue';
  };

  /**
   * Every change of the app's session state (`subscribeSession`). A page load that found no
   * session (`signed-out` with the session check's answer, before any sign-in in this page)
   * applies P18 (b) to the data left in this browser, by the reason that answer carries (no second
   * request); a later check that found no session says an owed deletion again; a session that
   * ended some other way stops the engine here.
   */
  readonly onSessionState = (state: SessionState): void => {
    if (state.status !== 'signed-out') return;
    // No session: a copy of drafts the previous page left is not kept (K11 (d), P18 (b)).
    this.deps.draftCopy?.take();
    if (this.releaseOnSignedOut) {
      // The sign-out held the lock until now (see teardownStep).
      this.releaseOnSignedOut = false;
      this.deps.lock.release();
    }
    const { phase } = this.state.getState();
    if (phase !== 'idle') {
      // Ended by someone else (an `endSession` this layer did not call): leave as that reason says.
      void this.leave(state.ended ?? 'expired', false);
      return;
    }
    this.stopReporting();
    if (state.ended !== undefined || state.check === undefined) return;
    if (!this.sawSession && this.loadCleanUp === null) {
      this.loadCleanUp = this.cleanUpAtLoad(state.check);
    } else if (state.cleanupIncomplete !== true) {
      // A later check that found no session (a sign-in endpoint answered without creating one):
      // the state was asked for afresh and no longer says what is owed; say it again.
      const loadCleanUp = this.loadCleanUp;
      void (async () => {
        await loadCleanUp;
        await this.markIfOwed();
      })();
    }
  };

  // ---- The gate (Gate.tsx) -------------------------------------------------------------------

  /**
   * "Use here" on the other-tab screen. It looks at the store on disk first: when that is newer
   * than this code, nothing is asked of the working tab and this tab says it is out of date.
   */
  readonly takeOver = (): void => {
    this.startTakeOver(false);
  };

  /** The person said yes to ending the call that runs in the active tab: "use here" again. */
  readonly confirmTakeOver = (): void => {
    if (!this.state.getState().callElsewhere) return;
    this.startTakeOver(true);
  };

  /** The person keeps the call in the active tab: the question goes, this tab stays as it is. */
  readonly dismissCallQuestion = (): void => {
    this.set({ callElsewhere: false });
  };

  private startTakeOver(confirmed: boolean): void {
    const { session, services } = this;
    const { phase, outdated } = this.state.getState();
    if (phase !== 'other-tab' || outdated || session === null || services === null) return;
    const controller = new AbortController();
    this.takeover = controller;
    // The holder answered that a call runs there: the wait ends and the gate asks the person.
    const asked = { inCall: false };
    this.set({
      phase: 'taking-over',
      takeoverFailed: false,
      takeoverWaiting: false,
      callElsewhere: false,
    });
    const waiting = this.deps.timers.setTimeout(() => {
      if (this.takeover === controller) this.set({ takeoverWaiting: true });
    }, this.takeoverWaitMs);
    void (async () => {
      try {
        // Looked at before the first request and again before every repeat: a store that became
        // newer while this tab waited (a newer tab upgraded it) ends the wait as out of date.
        const storeIsNewer = this.deps.storeIsNewer;
        const name = databaseName(session.userId);
        await this.deps.lock.acquire(
          controller.signal,
          storeIsNewer === undefined
            ? undefined
            : async () => (await storeIsNewer(name).catch(() => undefined)) !== true,
          {
            confirmed,
            onInCall: () => {
              if (this.takeover !== controller || controller.signal.aborted) return;
              asked.inCall = true;
              controller.abort();
            },
          },
        );
        this.deps.timers.clearTimeout(waiting);
        this.set({ takeoverWaiting: false });
        // The session may have ended while this tab waited (signed out or revoked elsewhere).
        const check = await services.auth.checkSession().catch(() => null);
        if (check?.status === 'none') {
          this.deps.lock.release();
          await this.leave(check.reason ?? 'expired', true);
          return;
        }
        // The cookie is shared: another user may have signed in in another tab meanwhile. This
        // tab's session is over then; nothing starts under it (its purge would keep the wrong
        // user's database and delete the signed-in user's). The sign-in page asks again.
        if (check !== null && check.session.sessionId !== session.sessionId) {
          this.deps.lock.release();
          await this.leave('expired', true);
          return;
        }
        this.starting = this.activate(session, services, controller.signal);
        await this.starting;
      } catch (error) {
        this.deps.timers.clearTimeout(waiting);
        if (asked.inCall && this.state.getState().phase === 'taking-over') {
          // Nothing was taken; the person decides (the gate's question).
          this.set({ phase: 'other-tab', takeoverWaiting: false, callElsewhere: true });
        } else if (controller.signal.aborted) {
          // Left or signed out meanwhile: nothing to say here.
        } else if (isNewerStore(error)) {
          // Found newer on disk before a request (nothing was asked of the working tab), or at the
          // open (no `databases()` to look first; the lock went with the failed start).
          this.becomeOutdated('use here: the local store is newer; this tab is out of date');
        } else {
          this.deps.logger.warn('use here failed', { error: describe(error) });
          this.set({ phase: 'other-tab', takeoverFailed: true, takeoverWaiting: false });
        }
      } finally {
        if (this.takeover === controller) this.takeover = null;
      }
    })();
  }

  /** The gate is mounted (the warning can be a dialog). Returns the unmount function. */
  gateMounted(): () => void {
    this.gates += 1;
    return () => {
      this.gates -= 1;
    };
  }

  /** The user's answer to the pending-operations warning. */
  readonly answerSignOut = (ok: boolean): void => {
    const answer = this.answer;
    this.answer = null;
    this.set({ confirmingSignOut: false });
    answer?.(ok);
  };

  /**
   * A render error a route's error component caught (`platform/errors.ts`); dropped without a
   * session.
   */
  reportRenderError(error: unknown): void {
    this.reporter?.report(error, 'render');
  }

  // ---- Engine ------------------------------------------------------------------------------

  private async activate(
    session: CurrentSessionResponse,
    services: AppServices,
    signal: AbortSignal,
  ): Promise<void> {
    this.set({ phase: 'starting', blocked: false });
    let client: ChatClient | null = null;
    let storage: Storage | null = null;
    try {
      // When the engine's chunk does not load (a new version replaced it, or no network), its
      // error goes out as it is, so the error screen offers the shell's reload
      // (`isChunkLoadError`); a retry of the step loads it again.
      await this.deps.ready?.();
      const name = databaseName(session.userId);
      // The page load's clean-up (it never throws) finishes before this start deletes or opens
      // anything, so it cannot delete the store this start opens.
      await this.loadCleanUp;
      // K11 (d), P18 (b): another user's data, and data whose deletion is owed, go before the
      // engine starts.
      try {
        await this.deps.local.purge(name);
      } catch (error) {
        const blocked = error instanceof DeletionFailedError && error.blocked;
        throw stepError(
          'local data clean-up failed',
          blocked ? 'cleanupBlocked' : 'cleanupFailed',
          error,
        );
      }
      signal.throwIfAborted();
      this.deps.local.remember(name);
      const opened = this.deps.createStorage(
        name,
        () => {
          this.onStorageBlocked();
        },
        () => {
          this.onStorageTakenOver(opened);
        },
      );
      storage = opened;
      client = this.deps.createClient({ session, services, storage });
      // The log of refused edits, deletes and reactions listens from the engine's start: an
      // operation queued in an earlier session may be refused right after the connection comes
      // up, before any conversation screen renders (it lives and goes with the client).
      failureLogOf(client);
      try {
        await client.start();
      } catch (error) {
        throw stepError('local store could not be opened', 'storageFailed', error);
      }
      signal.throwIfAborted();
      this.storage = storage;
      // Drafts are local data of the user: in the user's store, read before the shell shows.
      const drafts = new DraftStore({ kv: storage.kv, timers: this.deps.timers });
      await drafts.load();
      const copy = this.deps.draftCopy?.take();
      const copyToken = await this.draftCopyToken(storage);
      if (copy !== undefined && copyToken !== undefined) {
        const parsed = parseDraftCopy(copy);
        if (parsed?.token === copyToken) drafts.restore(parsed.drafts);
      }
      // The names kept from earlier sessions, read before the shell shows like the drafts: the
      // rows draw them at once, and only the ids not held fresh are asked for.
      const names = await storage.kv.get(DIRECTORY_KEY).catch(() => undefined);
      signal.throwIfAborted();
      const directory = this.createDirectory(client, storage, names);
      this.wire(client);
      // The loss audit (T12) runs only beside this engine: it stops with the wiring.
      const offAudit = this.deps.scheduleLossAudit?.({
        client,
        kv: storage.kv,
        sessionId: session.sessionId,
        timers: this.deps.timers,
        network: this.deps.network,
        logger: this.deps.logger,
      });
      if (offAudit !== undefined) this.wiring.push(offAudit);
      // A draft waits a moment before it is written; a reload or a closed tab must not drop it.
      const offPageHide = this.deps.onPageHide?.((leaving) => {
        void drafts.flush();
        if (leaving && copyToken !== undefined) {
          this.deps.draftCopy?.put(JSON.stringify({ token: copyToken, drafts: drafts.snapshot() }));
        }
      });
      if (offPageHide !== undefined) this.wiring.push(offPageHide);
      this.set({
        phase: 'active',
        client,
        directory,
        drafts,
        kv: storage.kv,
        blocked: false,
        takeoverWaiting: false,
        takeoverFailed: false,
      });
    } catch (error) {
      // The lock goes with the failure, and with it any hand-over asked for meanwhile: a later
      // start must not give the lock away for a request this one already answered.
      this.releaseAfterStart = false;
      this.releaseToNewer = false;
      if (client !== null) await client.shutdown().catch(() => undefined);
      await storage?.close().catch(() => undefined);
      this.storage = null;
      this.deps.lock.release();
      this.set({ phase: 'idle', blocked: false });
      throw error;
    } finally {
      this.starting = null;
      this.clearBlocked();
    }
    if (this.releaseAfterStart) {
      const toNewer = this.releaseToNewer;
      this.releaseAfterStart = false;
      this.releaseToNewer = false;
      this.onReleaseRequest(toNewer);
    }
  }

  /** The store's drafts-copy token, made once per store; `undefined` when the store refuses. */
  private async draftCopyToken(storage: Storage): Promise<string | undefined> {
    if (this.deps.draftCopy === undefined) return undefined;
    try {
      const held = await storage.kv.get(DRAFT_COPY_TOKEN_KEY);
      if (held !== undefined) return held;
      const token = uuidv7();
      await storage.kv.set(DRAFT_COPY_TOKEN_KEY, token);
      return token;
    } catch {
      return undefined;
    }
  }

  /** Waits for the start; a store that stays blocked makes the step say why (P20 h). */
  private async waitForStart(starting: Promise<void>): Promise<void> {
    let resolveBlocked: (value: 'blocked') => void = () => undefined;
    const blocked = new Promise<'blocked'>((resolve) => {
      resolveBlocked = resolve;
    });
    const unblock = () => {
      resolveBlocked('blocked');
    };
    this.blockedWaiters.add(unblock);
    // A retry while the open is still blocked: IndexedDB reports the block once, so wait the
    // grace period again and say so again unless the start finishes meanwhile.
    const again = this.state.getState().blocked
      ? this.deps.timers.setTimeout(unblock, this.blockedGraceMs)
      : null;
    try {
      const outcome = await Promise.race([starting.then(() => 'started' as const), blocked]);
      if (outcome === 'blocked') {
        // The start goes on; a retry of the step waits for the same start.
        throw stepError('local store open is blocked by another tab', 'storageBlocked');
      }
    } finally {
      this.blockedWaiters.delete(unblock);
      if (again !== null) this.deps.timers.clearTimeout(again);
    }
  }

  private onStorageBlocked(): void {
    if (this.blockedTimer !== null) return;
    this.blockedTimer = this.deps.timers.setTimeout(() => {
      this.blockedTimer = null;
      if (this.starting === null) return;
      this.set({ blocked: true });
      for (const waiter of [...this.blockedWaiters]) waiter();
    }, this.blockedGraceMs);
  }

  private clearBlocked(): void {
    if (this.blockedTimer !== null) this.deps.timers.clearTimeout(this.blockedTimer);
    this.blockedTimer = null;
  }

  /**
   * A newer version's upgrade closed the store of the running engine. Every later write would
   * fail, and a retry or a new `open` cannot succeed (the schema on disk is newer than this code):
   * the engine stops for good, nothing is queued any more, and the gate offers the reload. The
   * shell stays drawn over the stopped client. The tab lock is kept, so the other path of an
   * upgrade (a new tab waits for the lock and takes over) stays as it is; a release request is
   * answered by releasing the lock only.
   */
  private onStorageTakenOver(storage: Storage): void {
    const state = this.state.getState();
    if (this.storage !== storage || state.phase !== 'active' || state.outdated) return;
    this.deps.logger.warn('local store taken over by a newer version; this tab is out of date');
    this.set({ outdated: true });
    for (const off of this.wiring.splice(0)) off();
    const { client, drafts } = state;
    void (async () => {
      try {
        for (const hook of this.stopping) await hook(false, 'outdated').catch(() => undefined);
        await drafts?.close();
        await client?.shutdown();
        await storage.close();
      } catch (error) {
        this.deps.logger.warn('engine stop after the store was taken over failed', {
          error: describe(error),
        });
      }
    })();
  }

  private wire(client: ChatClient): void {
    const { network } = this.deps;
    // Added to what is there: the directory's wiring (`createDirectory`) was pushed before.
    this.wiring.push(
      this.deps.registerConnectionSource({
        getState: () => {
          if (!network.online) return 'offline';
          return client.ws.state === 'open' ? 'online' : 'connecting';
        },
        subscribe: (listener) => {
          const offWs = client.ws.on('stateChange', () => {
            listener();
          });
          const offNetwork = network.subscribe(() => {
            listener();
          });
          return () => {
            offWs();
            offNetwork();
          };
        },
      }),
      // The engine has stopped and asked the server why (revoked or expired).
      client.on('sessionEnded', (reason) => {
        void this.leave(reason, true);
      }),
    );
  }

  private createDirectory(
    client: ChatClient,
    storage: Storage,
    names: string | undefined,
  ): DirectoryCache {
    const directory = new DirectoryCache({
      resolve: (ids) => client.directoryApi.resolve(ids),
      timers: this.deps.timers,
    });
    if (names !== undefined) directory.importEntries(parseRecords(names));
    // Open at feature level 3 once a connection of this client's lifetime opened: at a level
    // remembered from an earlier page load (P20 ct) a resolve sent before that fails offline and
    // would hold the names back for the directory's retry wait after the connection comes up.
    let connected = false;
    const open = () => {
      const state = client.store.getState();
      if (state.connection === 'open') connected = true;
      return connected && state.featureLevel >= FEATURE_LEVEL_M3;
    };
    directory.setEnabled(open());
    let persistTimer: unknown = null;
    const persist = () => {
      persistTimer = null;
      const records = directory.exportEntries().slice(-DIRECTORY_PERSIST_MAX);
      storage.kv.set(DIRECTORY_KEY, JSON.stringify(records)).catch(() => undefined);
    };
    // A connection that opens again ends the directory's wait after a resolve sent offline.
    let connection = client.store.getState().connection;
    const offStore = client.store.subscribe(() => {
      directory.setEnabled(open());
      const now = client.store.getState().connection;
      if (now === connection) return;
      connection = now;
      if (now === 'open') directory.connectionOpened();
    });
    const offChange = directory.onChange(() => {
      persistTimer ??= this.deps.timers.setTimeout(persist, DIRECTORY_PERSIST_MS);
    });
    this.wiring.push(() => {
      offStore();
      offChange();
      if (persistTimer !== null) {
        this.deps.timers.clearTimeout(persistTimer);
        persist();
      }
      directory.dispose();
    });
    return directory;
  }

  /**
   * Stops the engine and closes the store, then lets another tab have the lock, unless
   * `keepLock`: the caller still deletes the store and releases the lock itself afterwards.
   */
  private async deactivate(keepLock: boolean, cancel: boolean, why: StopReason): Promise<void> {
    const { client } = this.state.getState();
    if (client === null) {
      if (!keepLock) this.deps.lock.release();
      return;
    }
    const { drafts } = this.state.getState();
    this.set({ phase: 'stopping' });
    // The wiring goes first: the close this causes is not a session end.
    for (const off of this.wiring.splice(0)) off();
    try {
      for (const hook of this.stopping) await hook(cancel, why).catch(() => undefined);
      // What was typed last is written before the store closes (an expired session keeps it).
      await drafts?.close();
      await client.shutdown();
      await this.storage?.close();
    } finally {
      this.storage = null;
      if (!keepLock) this.deps.lock.release();
      this.set({ client: null, directory: null, drafts: null, kv: null });
    }
  }

  /**
   * Another tab asked for the app; `fromNewer`: its store schema is above this tab's, `fromOlder`:
   * below it; `request`: whether that tab can ask its person about a call, and whether the person
   * said yes (absent: a request kept while this tab started, when no call can run here yet).
   */
  private onReleaseRequest(
    fromNewer: boolean,
    fromOlder = false,
    request?: ReleaseRequestInfo,
  ): void {
    const { phase, outdated } = this.state.getState();
    if (outdated) {
      // Nothing runs here any more; the shell stays until the user reloads.
      this.deps.lock.release();
      return;
    }
    // A tab of a lower schema is not answered, starting or started: the start may be the upgrade
    // that makes it out of date, and a started holder has opened the store at its own schema, which
    // that tab's code cannot open. Its request may have been sent before the upgrade and arrive
    // after it (the channel delivers later). It repeats its request, and only while the store on
    // disk is still not newer than its code; once it is, it is out of date.
    if (fromOlder) return;
    if (phase === 'starting') {
      this.releaseAfterStart = true;
      this.releaseToNewer ||= fromNewer;
      return;
    }
    if (phase !== 'active') return;
    // M5 (T13): a call runs here. Handing over would cut it: only the person's yes in the asking
    // tab does. A tab that can ask is told; an older one is not answered and keeps waiting until
    // the call is over (its next request is answered then).
    if (request !== undefined && !request.confirmed && this.callRunning()) {
      if (request.asks) this.deps.lock.tellInCall(request.from);
      return;
    }
    if (fromNewer) {
      this.deps.logger.warn('handing over to a tab of a newer version; this tab is out of date');
    }
    // The uploads stop and keep their record (not cancelled here): the tab that takes over cancels
    // them on the server and says which files to add again, as after a reload (M4 T12).
    void this.deactivate(false, false, 'hand-over')
      .catch((error: unknown) => {
        this.deps.logger.error('hand-over to another tab failed', { error: describe(error) });
      })
      .finally(() => {
        if (this.state.getState().phase !== 'stopping') return;
        // Handed to a newer version: this tab's code cannot open its store any more.
        this.set(fromNewer ? { phase: 'other-tab', outdated: true } : { phase: 'other-tab' });
      });
  }

  /** Not active and out of date: the gate offers the reload instead of "use here". */
  private becomeOutdated(line: string): void {
    this.deps.logger.warn(line);
    this.set({ phase: 'other-tab', outdated: true, takeoverFailed: false, takeoverWaiting: false });
  }

  /**
   * The session is over for this tab: stop the engine, delete the local data when it was revoked
   * (keep it when it expired, K11 (d)), and, when `announce`, leave the shell (`endSession`).
   */
  private async leave(reason: SessionEndReason, announce: boolean): Promise<void> {
    if (this.ending) return;
    this.ending = true;
    let incomplete = false;
    try {
      this.takeover?.abort();
      // Revoked: the lock is kept until the store is deleted, so no waiting tab opens it meanwhile.
      try {
        await this.deactivate(reason === 'revoked', false, 'session-end');
      } catch (error) {
        this.deps.logger.error('engine stop failed', { error: describe(error) });
      }
      if (reason === 'revoked') {
        try {
          await this.deps.local.purge(null);
        } catch (error) {
          // Owed: the next sign-in in this browser deletes it before anything starts; the sign-in
          // page says the data is still here.
          incomplete = true;
          this.deps.logger.error('local data deletion after revocation failed', {
            error: describe(error),
          });
        }
      }
    } finally {
      if (reason === 'revoked') this.deps.lock.release();
      this.ending = false;
      this.stopReporting();
      this.set({ ...INITIAL });
      if (announce) {
        this.deps.endSession(reason, incomplete ? { cleanupIncomplete: true } : {});
      } else if (incomplete) {
        this.deps.markCleanupIncomplete();
      }
    }
  }

  /**
   * P18 (b) at a page load without a session, by the reason of the app's own session check. A
   * sign-in that follows at once (a silent Negotiate sign-in after the 401) waits for this in
   * {@link DataLayer.activate} before it deletes or opens anything, so the revoked data is gone
   * first, also when the same user signs in again. A deletion still owed afterwards (this one
   * failed, or an earlier one) is said on the sign-in page.
   */
  private async cleanUpAtLoad(check: NoSessionCheck): Promise<void> {
    if (check.reason === 'revoked') {
      try {
        await this.deps.local.purge(null);
      } catch (error) {
        this.deps.logger.error('local data deletion at load failed', { error: describe(error) });
      }
    }
    await this.markIfOwed();
  }

  /** While signed out: the sign-in page says so when a deletion is owed and its data still here. */
  private async markIfOwed(): Promise<void> {
    if ((await this.deps.local.owedOnDevice()).length > 0) this.deps.markCleanupIncomplete();
  }

  private stopReporting(): void {
    this.reporter = null;
    this.session = null;
    this.services = null;
  }

  private set(partial: Partial<DataState>): void {
    this.state.setState(partial);
  }
}

function isRecord(value: unknown): value is DirectoryRecord {
  if (!Array.isArray(value) || value.length !== 3) return false;
  const [id, user, fetchedAt] = value as unknown[];
  return (
    typeof id === 'string' &&
    typeof fetchedAt === 'number' &&
    (user === null || typeof (user as { displayName?: unknown }).displayName === 'string')
  );
}

function parseRecords(text: string): DirectoryRecord[] {
  try {
    const parsed: unknown = JSON.parse(text);
    return Array.isArray(parsed) ? parsed.filter(isRecord) : [];
  } catch {
    return [];
  }
}

/**
 * The store on disk was written by a newer schema (`StorageNewerError` from the adapter's open, by
 * name so the class stays out of the first load), found along the error's causes.
 */
function isNewerStore(error: unknown): boolean {
  for (let cause = error, depth = 0; cause instanceof Error && depth < 4; depth += 1) {
    if (cause.name === 'StorageNewerError') return true;
    cause = cause.cause;
  }
  return false;
}

/** An error for a log line: its type and message, never data. */
function describe(error: unknown): string {
  return error instanceof Error ? `${error.name}: ${error.message}` : typeof error;
}

/** A drafts' copy as the leaving page wrote it; `undefined` when damaged. */
function parseDraftCopy(text: string): { token: string; drafts: string } | undefined {
  try {
    const parsed = JSON.parse(text) as { token?: unknown; drafts?: unknown } | null;
    if (typeof parsed?.token !== 'string' || typeof parsed.drafts !== 'string') return undefined;
    return { token: parsed.token, drafts: parsed.drafts };
  } catch {
    return undefined;
  }
}
