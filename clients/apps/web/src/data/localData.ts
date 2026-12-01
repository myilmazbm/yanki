/**
 * The local chat databases of this browser profile and the rule for deleting them (T13, K11 (d),
 * P18 (b)).
 *
 * Every signed-in user has an IndexedDB database of their own, named after their user id. What
 * this code may have to delete later is remembered in `localStorage` (the names it created, and
 * the deletions it still owes after one failed), so the rule holds even where the browser cannot
 * list its databases. A deletion is owed from the moment it starts until IndexedDB confirms it:
 * a tab closed half way, a frozen tab that keeps the database open or a browser error leaves the
 * debt, and the next sign-in pays it before any engine starts.
 */
import { normalizeId } from '@yanki/hooks';

/** `localStorage` with its failures (private mode, blocked site data) already handled. */
export interface SmallStore {
  get(key: string): string | null;
  set(key: string, value: string): void;
}

/** IndexedDB as this module needs it. */
export interface DatabaseHost {
  /** Database names (`IDBFactory.databases`), `undefined` where the browser cannot list them. */
  list(): Promise<string[] | undefined>;
  /**
   * Delete a database and everything in it (`IdbStorage.destroy`); `onBlocked` when another
   * connection keeps it open. Resolves once it is gone.
   */
  destroy(name: string, onBlocked: () => void): Promise<void>;
}

export const DATABASE_PREFIX = 'yanki-chat-';
const KNOWN_KEY = 'yanki.data.databases';
const OWED_KEY = 'yanki.data.owedDeletions';

/** The database of a user's local chat data. */
export function databaseName(userId: string): string {
  return `${DATABASE_PREFIX}${normalizeId(userId)}`;
}

/** A deletion kept waiting by another connection beyond the grace period (a frozen tab). */
export class DeletionBlockedError extends Error {
  override readonly name = 'DeletionBlockedError';
}

/** The databases a purge could not delete; each is still owed. */
export class DeletionFailedError extends Error {
  override readonly name = 'DeletionFailedError';
  constructor(
    readonly names: readonly string[],
    readonly blocked: boolean,
    options?: ErrorOptions,
  ) {
    super(`${String(names.length)} local database(s) could not be deleted`, options);
  }
}

export interface LocalDataOptions {
  store: SmallStore;
  host: DatabaseHost;
  /**
   * How long a deletion may wait on another connection after IndexedDB said it is blocked before
   * it counts as failed (the request itself stays queued and completes when that connection
   * closes). Default 3 s.
   */
  blockedGraceMs?: number;
  /** Timer seam (tests). */
  setTimer?: (run: () => void, ms: number) => () => void;
}

function readList(store: SmallStore, key: string): string[] {
  try {
    const parsed: unknown = JSON.parse(store.get(key) ?? '[]');
    return Array.isArray(parsed)
      ? parsed.filter((item): item is string => typeof item === 'string')
      : [];
  } catch {
    return [];
  }
}

const defaultTimer = (run: () => void, ms: number): (() => void) => {
  const handle = setTimeout(run, ms);
  return () => {
    clearTimeout(handle);
  };
};

export class LocalData {
  private readonly store: SmallStore;
  private readonly host: DatabaseHost;
  private readonly blockedGraceMs: number;
  private readonly setTimer: (run: () => void, ms: number) => () => void;

  constructor(options: LocalDataOptions) {
    this.store = options.store;
    this.host = options.host;
    this.blockedGraceMs = options.blockedGraceMs ?? 3_000;
    this.setTimer = options.setTimer ?? defaultTimer;
  }

  /** Called before a database is created: it must be found again to be deleted. */
  remember(name: string): void {
    this.update(KNOWN_KEY, (names) => names.add(name));
  }

  /** Deletions that failed or did not finish. */
  owed(): string[] {
    return readList(this.store, OWED_KEY);
  }

  /**
   * The owed deletions whose database is still on this device. A blocked deletion that counted as
   * failed stays queued in IndexedDB and completes once the other connection closes: where the
   * browser lists its databases, an owed name it no longer lists is gone and stops being owed.
   * Where it cannot list them, every owed name counts.
   */
  async owedOnDevice(): Promise<string[]> {
    const owed = this.owed();
    if (owed.length === 0) return owed;
    let listed: string[] | undefined;
    try {
      listed = await this.host.list();
    } catch {
      return owed;
    }
    if (listed === undefined) return owed;
    const present = new Set(listed);
    const gone = owed.filter((name) => !present.has(name));
    if (gone.length > 0) {
      this.update(OWED_KEY, (names) => {
        for (const name of gone) names.delete(name);
      });
    }
    return owed.filter((name) => present.has(name));
  }

  /**
   * Deletes every local chat database except `keep`'s, unless a deletion of `keep` is owed (a
   * revoked session whose data could not be deleted then). Throws {@link DeletionFailedError}
   * with what is still owed; the rest is deleted.
   */
  async purge(keep: string | null): Promise<void> {
    const owed = new Set(this.owed());
    const names = (await this.candidates()).filter((name) => name !== keep || owed.has(name));
    const failed: string[] = [];
    let blocked = false;
    let cause: unknown;
    for (const name of names) {
      try {
        await this.deleteOne(name);
      } catch (error) {
        failed.push(name);
        blocked ||= error instanceof DeletionBlockedError;
        cause ??= error;
      }
    }
    if (failed.length > 0) throw new DeletionFailedError(failed, blocked, { cause });
  }

  private async candidates(): Promise<string[]> {
    const names = new Set([...readList(this.store, KNOWN_KEY), ...this.owed()]);
    try {
      for (const name of (await this.host.list()) ?? []) {
        if (name.startsWith(DATABASE_PREFIX)) names.add(name);
      }
    } catch {
      // The browser's list is a help, not the record.
    }
    return [...names];
  }

  private async deleteOne(name: string): Promise<void> {
    // Owed from now on: whatever happens before IndexedDB confirms, the next sign-in retries.
    this.update(OWED_KEY, (names) => names.add(name));
    let cancelGrace: (() => void) | null = null;
    try {
      await new Promise<void>((resolve, reject) => {
        this.host
          .destroy(name, () => {
            cancelGrace ??= this.setTimer(() => {
              reject(new DeletionBlockedError('local database deletion is blocked by another tab'));
            }, this.blockedGraceMs);
          })
          .then(resolve, reject);
      });
    } finally {
      (cancelGrace as (() => void) | null)?.();
    }
    this.update(OWED_KEY, (names) => {
      names.delete(name);
    });
    this.update(KNOWN_KEY, (names) => {
      names.delete(name);
    });
  }

  private update(key: string, change: (names: Set<string>) => void): void {
    const names = new Set(readList(this.store, key));
    change(names);
    this.store.set(key, JSON.stringify([...names]));
  }
}
