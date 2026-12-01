import { isYankiApiError, systemTimerHost } from '@yanki/core';
import type { DirectoryUser, TimerHost } from '@yanki/core';
import { createContext, use, useCallback, useEffect, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { normalizeId } from './equality.js';

/**
 * What the directory cache knows of a user id: the user, `null` when the server said there is no
 * such user, `undefined` while unknown (not asked yet, asking, or the directory is closed).
 */
export type DirectoryLookup = DirectoryUser | null | undefined;

export interface DirectoryCacheOptions {
  /** `DirectoryApi.resolve` (1–200 ids; an unknown id is missing from the answer). */
  resolve: (userIds: readonly string[]) => Promise<DirectoryUser[]>;
  timers?: TimerHost;
  /** Lookups made within this window go out as one request. Default 16 ms (a frame). */
  batchDelayMs?: number;
  /** Ids per request; the server takes at most 200. */
  maxBatch?: number;
  /** An answer older than this is asked again the next time a screen needs it. Default 30 min. */
  staleAfterMs?: number;
  /** Wait after a failed request (unless the server said how long). Default 30 s. */
  retryAfterMs?: number;
  /** Entries kept (the least recently answered go first). Default 5,000. */
  maxEntries?: number;
}

interface Entry {
  readonly value: DirectoryUser | null;
  readonly fetchedAt: number;
}

/** One entry of {@link DirectoryCache.exportEntries}: `[id, user or null, answered at]`. */
export type DirectoryRecord = readonly [id: string, user: DirectoryUser | null, fetchedAt: number];

function sameUser(a: DirectoryUser | null, b: DirectoryUser | null): boolean {
  if (a === null || b === null) return a === b;
  return a.displayName === b.displayName && a.upn === b.upn && a.active === b.active;
}

/**
 * Names by user id (docs/m3-plan.md T7): the screens ask for the ids they show, the cache asks
 * the server for the ones it does not hold, in batches, one request at a time, and never twice
 * for an id it holds fresh or is asking for. A stale answer stays shown while it is asked again.
 * While the directory is closed ({@link DirectoryCache.setEnabled}: the effective feature level
 * is below 3) lookups wait. A failed request is retried after a pause; the screens keep their
 * placeholder meanwhile, never an error. The pause after a request that got no answer (offline)
 * ends when the connection is open again ({@link DirectoryCache.connectionOpened}); the pause
 * after a server's refusal (a rate limit, a passing failure) always runs out.
 */
export class DirectoryCache {
  private readonly entries = new Map<string, Entry>();
  private readonly wanted = new Set<string>();
  private readonly inFlight = new Set<string>();
  private readonly listeners = new Map<string, Set<() => void>>();
  private readonly timers: TimerHost;
  private readonly batchDelayMs: number;
  private readonly maxBatch: number;
  private readonly staleAfterMs: number;
  private readonly retryAfterMs: number;
  private readonly maxEntries: number;
  private readonly changeListeners = new Set<() => void>();
  /** The batch timer's opaque handle, meaningful while `armed`. */
  private timer: unknown = null;
  private armed = false;
  private blockedUntil = 0;
  /** The current pause follows a request that got no answer (`transport`), not a refusal. */
  private offlineWait = false;
  /** Counts {@link connectionOpened}; a request that fails offline after one does not pause. */
  private openings = 0;
  private enabled = false;
  private disposed = false;

  constructor(private readonly options: DirectoryCacheOptions) {
    this.timers = options.timers ?? systemTimerHost;
    this.batchDelayMs = options.batchDelayMs ?? 16;
    this.maxBatch = Math.min(200, Math.max(1, options.maxBatch ?? 200));
    this.staleAfterMs = options.staleAfterMs ?? 30 * 60_000;
    this.retryAfterMs = options.retryAfterMs ?? 30_000;
    this.maxEntries = options.maxEntries ?? 5_000;
  }

  get(userId: string): DirectoryLookup {
    return this.entries.get(normalizeId(userId))?.value;
  }

  /** Calls `listener` when the entry of `userId` changes. */
  subscribe(userId: string, listener: () => void): () => void {
    const id = normalizeId(userId);
    let set = this.listeners.get(id);
    if (set === undefined) {
      set = new Set();
      this.listeners.set(id, set);
    }
    set.add(listener);
    return () => {
      set.delete(listener);
      if (set.size === 0) this.listeners.delete(id);
    };
  }

  /** Calls `listener` after any entry changed (persisting the cache). */
  onChange(listener: () => void): () => void {
    this.changeListeners.add(listener);
    return () => {
      this.changeListeners.delete(listener);
    };
  }

  /** The screen shows these users: ask for the ones not held fresh and not being asked for. */
  request(userIds: Iterable<string>): void {
    if (this.disposed) return;
    const now = this.timers.now();
    for (const raw of userIds) {
      const id = normalizeId(raw);
      if (id === '' || this.inFlight.has(id)) continue;
      const entry = this.entries.get(id);
      if (entry !== undefined && now - entry.fetchedAt < this.staleAfterMs) continue;
      this.wanted.add(id);
    }
    this.schedule();
  }

  /** Users another call returned (a directory search): stored as fresh answers. */
  remember(users: readonly DirectoryUser[]): void {
    const now = this.timers.now();
    for (const user of users) this.store(normalizeId(user.id), user, now);
    this.trim();
    this.changed();
  }

  /** Opens or closes the directory (the effective feature level reached 3, or fell below). */
  setEnabled(enabled: boolean): void {
    this.enabled = enabled;
    this.schedule();
  }

  /**
   * The connection to the server is open again: a pause that followed a request with no answer
   * ends, and what is pending is asked at once. A pause after a refusal is kept (it protects a
   * server that is up).
   */
  connectionOpened(): void {
    this.openings++;
    if (!this.offlineWait) return;
    this.offlineWait = false;
    this.blockedUntil = 0;
    if (this.armed) {
      this.timers.clearTimeout(this.timer);
      this.armed = false;
    }
    this.schedule();
  }

  /** The entries, for persisting them with the rest of the local data. */
  exportEntries(): DirectoryRecord[] {
    return [...this.entries].map(([id, entry]) => [id, entry.value, entry.fetchedAt] as const);
  }

  /** Entries persisted earlier; they keep their age (stale ones are asked again when shown). */
  importEntries(records: readonly DirectoryRecord[]): void {
    for (const [id, value, fetchedAt] of records) {
      if (!this.entries.has(id)) this.store(id, value, fetchedAt);
    }
    this.trim();
  }

  dispose(): void {
    this.disposed = true;
    if (this.armed) this.timers.clearTimeout(this.timer);
    this.armed = false;
    this.listeners.clear();
    this.changeListeners.clear();
  }

  private store(id: string, value: DirectoryUser | null, fetchedAt: number): void {
    const old = this.entries.get(id);
    // Re-inserted: the map's order is the age order `trim` cuts from.
    this.entries.delete(id);
    this.entries.set(id, { value, fetchedAt });
    if (old === undefined || !sameUser(old.value, value)) {
      for (const listener of [...(this.listeners.get(id) ?? [])]) listener();
    }
  }

  private trim(): void {
    for (const id of this.entries.keys()) {
      if (this.entries.size <= this.maxEntries) break;
      if (this.listeners.has(id)) continue;
      this.entries.delete(id);
    }
  }

  private changed(): void {
    for (const listener of [...this.changeListeners]) listener();
  }

  private schedule(): void {
    if (
      this.disposed ||
      !this.enabled ||
      this.armed ||
      this.inFlight.size > 0 ||
      this.wanted.size === 0
    ) {
      return;
    }
    const delay = Math.max(this.batchDelayMs, this.blockedUntil - this.timers.now());
    this.armed = true;
    this.timer = this.timers.setTimeout(() => {
      this.armed = false;
      this.flush();
    }, delay);
  }

  private flush(): void {
    if (this.disposed || !this.enabled) return;
    const batch: string[] = [];
    for (const id of this.wanted) {
      if (batch.length >= this.maxBatch) break;
      batch.push(id);
    }
    if (batch.length === 0) return;
    for (const id of batch) {
      this.wanted.delete(id);
      this.inFlight.add(id);
    }
    const openings = this.openings;
    this.options
      .resolve(batch)
      .then((users) => {
        if (this.disposed) return;
        const now = this.timers.now();
        const found = new Map(users.map((user) => [normalizeId(user.id), user]));
        for (const id of batch) this.store(id, found.get(id) ?? null, now);
        this.trim();
        this.changed();
      })
      .catch((error: unknown) => {
        // Asked again later (a closed directory, a rate limit, no network). The screens keep
        // their placeholder; a name is never shown as an error.
        for (const id of batch) this.wanted.add(id);
        const offline = isYankiApiError(error) && error.reason === 'transport';
        // No answer, and the connection opened again while it was out: asked again at once
        // (once: a second failure under an open connection pauses).
        if (offline && openings !== this.openings) return;
        const wait =
          isYankiApiError(error) && error.retryAfterMs !== undefined
            ? error.retryAfterMs
            : this.retryAfterMs;
        this.blockedUntil = this.timers.now() + wait;
        this.offlineWait = offline;
      })
      .finally(() => {
        for (const id of batch) this.inFlight.delete(id);
        this.schedule();
      });
  }
}

const DirectoryContext = createContext<DirectoryCache | null>(null);

export function DirectoryProvider({
  cache,
  children,
}: {
  readonly cache: DirectoryCache;
  readonly children: ReactNode;
}) {
  return <DirectoryContext value={cache}>{children}</DirectoryContext>;
}

/** The directory cache of the running session. Throws outside a {@link DirectoryProvider}. */
export function useDirectoryCache(): DirectoryCache {
  const cache = use(DirectoryContext);
  if (cache === null) throw new Error('useDirectoryCache outside DirectoryProvider');
  return cache;
}

/**
 * A user by id for display, asked for when first shown: `undefined` until known (render a
 * placeholder), `null` when no such user exists. Re-renders only when this user's entry changes.
 */
export function useDirectoryUser(userId: string | undefined): DirectoryLookup {
  const cache = useDirectoryCache();
  const id = userId === undefined ? '' : normalizeId(userId);
  useEffect(() => {
    if (id !== '') cache.request([id]);
  }, [cache, id]);
  const subscribe = useCallback(
    (listener: () => void) => (id === '' ? () => undefined : cache.subscribe(id, listener)),
    [cache, id],
  );
  const getSnapshot = useCallback(() => (id === '' ? undefined : cache.get(id)), [cache, id]);
  return useSyncExternalStore(subscribe, getSnapshot);
}
